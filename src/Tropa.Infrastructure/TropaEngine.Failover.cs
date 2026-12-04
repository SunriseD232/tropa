using Tropa.Core.Generation;
using Tropa.Core.Model;
using Tropa.Core.Telemetry;
using Tropa.Core.Testing;
using Tropa.Infrastructure.Net;

namespace Tropa.Infrastructure;

/// <summary>
/// Резервный сервер (ADR-075). Резерв стоит в конфиге рядом с выбранным сервером, «proxy» — группа selector из двух.
/// Тропа сама проверяет оба через Clash API и, когда рабочий перестал отвечать (или долго тормозит — по настройке),
/// переключает группу на резерв без перезапуска ядра: TUN, прокси Windows и kill switch не трогаются.
/// Выбранный сервер в настройках не меняется — переход действует до отключения или выбора другого сервера,
/// поэтому выбор администратора подписки (ADR-048) не перебивается.
/// </summary>
public sealed partial class TropaEngine
{
    /// <summary>Сколько ждать ответа сервера при проверке.</summary>
    private static readonly TimeSpan FailoverProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Сервер, который не ответил, не ставим в резерв при следующем подключении столько времени.</summary>
    private static readonly TimeSpan FailedServerMemory = TimeSpan.FromMinutes(10);

    /// <summary>В этом подключении Тропа перешла с выбранного сервера Main на резерв Standby. Переживает переподключение ядра.</summary>
    private (Guid Main, Guid Standby)? _onStandby;

    private readonly Dictionary<Guid, DateTimeOffset> _failedServers = [];
    private FailoverPolicy? _failover;
    private string? _failoverCurrentTag;
    private TaskCompletionSource _failoverNudge = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Резерв текущего подключения; null — резерва нет.</summary>
    public Profile? StandbyServer { get; private set; }

    /// <summary>Сейчас трафик идёт через резерв, а не через выбранный сервер.</summary>
    public bool OnStandby { get; private set; }

    /// <summary>Сменился резерв или Тропа перешла на него / вернулась.</summary>
    public event EventHandler? FailoverChanged;

    /// <summary>Внутреннее — для тестов: интервалы проверок вместо 15 / 2 / 60 секунд.</summary>
    internal (TimeSpan Active, TimeSpan Fast, TimeSpan Standby)? FailoverIntervalsOverride { get; set; }

    /// <summary>
    /// Резерв для подключения к <paramref name="active"/>: прежний, если Тропа уже перешла на него в этом подключении,
    /// иначе — закреплённый пользователем или подобранный <see cref="StandbyPicker"/>.
    /// </summary>
    private (Profile? Standby, bool StartOnStandby) ChooseStandby(Profile active, AppSettings effective)
    {
        if (effective.Connection.Failover == FailoverMode.Off)
        {
            _onStandby = null;
            return (null, false);
        }

        var usable = State.Profiles.Where(p => !p.Hidden && p.RemovedByProvider is null).ToList();
        if (_onStandby is { } on && on.Main == active.Id && usable.FirstOrDefault(p => p.Profile.Id == on.Standby)?.Profile is { } kept && StandbyPicker.Runnable(kept))
            return (kept, true);
        _onStandby = null;

        var now = _now();
        lock (_failedServers)
        {
            foreach (var id in _failedServers.Where(kv => now - kv.Value > FailedServerMemory).Select(kv => kv.Key).ToList())
                _failedServers.Remove(id);
            var exclude = _failedServers.Keys.ToHashSet();
            return (StandbyPicker.Pick(active, usable.Select(p => (p.Profile, p.LastTest)), effective.Connection.FailoverServerId, now, exclude), false);
        }
    }

    private void StartFailover(ClashApi api, Profile active, Profile? standby, bool startOnStandby, FailoverMode mode, string testUrl, FailoverProbePorts probes, CancellationToken ct)
    {
        StandbyServer = standby;
        OnStandby = standby is not null && startOnStandby;
        FailoverChanged?.Invoke(this, EventArgs.Empty);
        if (standby is null)
        {
            api.Dispose();
            if (mode != FailoverMode.Off)
            {
                Log?.Invoke(this, "Резервный сервер: подходящего нет — проверьте серверы (нужен рабочий сервер на другом адресе).");
                Rec(Ev.FailoverStuck, ("why", "noStandby"));
            }

            return;
        }

        Log?.Invoke(this, $"Резервный сервер: «{standby.Name}».");
        _ = FailoverLoopAsync(api, active, standby, startOnStandby, mode, testUrl, probes, ct);
    }

    /// <summary>Ошибка соединения в журнале ядра через рабочий сервер — проверить его, не дожидаясь очереди.</summary>
    private void OnLogForFailover(string line)
    {
        if (_failover is not { } policy || _failoverCurrentTag is not { } tag || !line.Contains("[" + tag + "]", StringComparison.Ordinal))
            return;
        if (NetLogClassifier.Classify(line)?.Code is NetLogClassifier.Timeout or NetLogClassifier.Refused or NetLogClassifier.Reset
            or NetLogClassifier.Tls or NetLogClassifier.Reality or NetLogClassifier.Unreachable)
        {
            policy.Suspect();
            _failoverNudge.TrySetResult();
        }
    }

    private async Task FailoverLoopAsync(ClashApi api, Profile active, Profile standby, bool startOnStandby, FailoverMode mode, string testUrl,
        FailoverProbePorts probes, CancellationToken ct)
    {
        var intervals = FailoverIntervalsOverride ?? (FailoverPolicy.ActiveInterval, FailoverPolicy.FastInterval, FailoverPolicy.StandbyInterval);
        var policy = new FailoverPolicy(mode, new FuncTimeProvider(_now));
        var current = startOnStandby ? standby : active;
        var other = startOnStandby ? active : standby;
        string Tag(Profile p) => SingBoxConfigBuilder.ServerTag(p.Id);
        // Через служебный вход сервера: он ведёт строго в этот сервер, мимо группы и правил.
        Task<int?> Probe(Profile p) => ProbeViaAsync(p.Id == active.Id ? probes.Main : probes.Standby, testUrl, ct);

        _failover = policy;
        _failoverCurrentTag = Tag(current);
        var nextStandbyProbe = _now();
        var bothDeadReported = false;
        using (api)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var delay = policy.NextActiveDelay == FailoverPolicy.FastInterval ? intervals.Fast : intervals.Active;
                    _failoverNudge = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    await Task.WhenAny(Task.Delay(delay, ct), _failoverNudge.Task).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (Status.State != ConnectionState.Connected || NoNetwork)
                        continue;

                    if (_now() >= nextStandbyProbe)
                    {
                        policy.OnStandbyProbe(await Probe(other).ConfigureAwait(false));
                        nextStandbyProbe = _now() + intervals.Standby;
                    }

                    var verdict = policy.OnActiveProbe(await Probe(current).ConfigureAwait(false));
                    if (verdict == FailoverVerdict.None)
                    {
                        if (policy.ConsecutiveFailures == 0)
                            bothDeadReported = false;
                        continue;
                    }

                    if (verdict == FailoverVerdict.Outage)
                    {
                        // Резерв проверяем сейчас, а не по старому замеру: переходить на мёртвый сервер незачем.
                        var standbyMs = await Probe(other).ConfigureAwait(false);
                        policy.OnStandbyProbe(standbyMs);
                        nextStandbyProbe = _now() + intervals.Standby;
                        if (standbyMs is null)
                        {
                            policy.ResetFailures();
                            // Молчат оба — скорее всего, пропал интернет, а не серверы: тогда не переключаемся и не пугаем.
                            var direct = await ProbeViaAsync(probes.Direct, testUrl, ct).ConfigureAwait(false);
                            if (direct is not null && !bothDeadReported)
                            {
                                bothDeadReported = true;
                                Rec(Ev.FailoverStuck, ("why", "bothDead"));
                                SetStatus(Status with { Message = $"Не отвечают ни «{current.Name}», ни резервный «{other.Name}». Выберите другой сервер на экране «Серверы»." });
                            }

                            continue;
                        }
                    }

                    if (!policy.TryRegisterSwitch())
                    {
                        Rec(Ev.FailoverStuck, ("why", "tooMany"));
                        SetStatus(Status with
                        {
                            Message = $"Резервный сервер: за 10 минут уже {FailoverPolicy.MaxSwitches} перехода, Тропа больше не переключается сама. Сейчас — «{current.Name}». Выберите сервер на экране «Серверы».",
                        });
                        continue;
                    }

                    try
                    {
                        await api.SelectAsync(SingBoxConfigBuilder.ProxyTag, Tag(other), ct).ConfigureAwait(false);
                    }
                    catch (HttpRequestException ex)
                    {
                        Log?.Invoke(this, "Резервный сервер: ядро не переключилось: " + Scrubber.Scrub(ex.Message));
                        continue;
                    }

                    var from = current;
                    (current, other) = (other, current);
                    _failoverCurrentTag = Tag(current);
                    if (verdict == FailoverVerdict.Outage)
                    {
                        lock (_failedServers)
                            _failedServers[from.Id] = _now();
                    }

                    OnStandby = current.Id == standby.Id;
                    _onStandby = OnStandby ? (active.Id, standby.Id) : null;
                    var why = verdict == FailoverVerdict.Outage ? "не отвечает" : "сильно тормозит";
                    Log?.Invoke(this, $"Резервный сервер: «{from.Name}» {why} — переход на «{current.Name}».");
                    Rec(Ev.Failover, [("reason", verdict.ToString()), ("back", Flag(!OnStandby)), .. ServerFields(from, "from."), .. ServerFields(current, "to.")]);
                    SetStatus(Status with
                    {
                        Message = OnStandby
                            ? $"«{from.Name}» {why} — Тропа перешла на резервный «{current.Name}». Выбранный сервер не изменился."
                            : $"Резервный «{from.Name}» {why} — Тропа вернулась на «{current.Name}».",
                    });
                    FailoverChanged?.Invoke(this, EventArgs.Empty);
                    // Страна выхода могла смениться.
                    RefreshExitRegion();
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (ReferenceEquals(_failover, policy))
                {
                    _failover = null;
                    _failoverCurrentTag = null;
                }
            }
        }
    }

    /// <summary>
    /// Задержка запроса к адресу проверки через служебный вход ядра, мс; null — не ответил за 3 секунды.
    /// Любой ответ сайта (даже 4xx) значит, что путь через сервер работает.
    /// </summary>
    private async Task<int?> ProbeViaAsync(int port, string url, CancellationToken ct)
    {
        try
        {
            using var client = Testing.ServerTester.ProbeClient(port, Auth, FailoverProbeTimeout, allowRedirect: false);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var response = await client.GetAsync(new Uri(url), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return Math.Max(1, (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UriFormatException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Пользователь отключился или выбрал другой сервер — переход на резерв забывается.</summary>
    private void ForgetFailover()
    {
        _onStandby = null;
        if (StandbyServer is null && !OnStandby)
            return;
        StandbyServer = null;
        OnStandby = false;
        FailoverChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class FuncTimeProvider(Func<DateTimeOffset> now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now();
    }
}
