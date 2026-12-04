using System.Net;
using System.Net.Sockets;
using Tropa.Core.Compatibility;
using Tropa.Core.Generation;
using Tropa.Core.Model;

namespace Tropa.Core.Testing;

/// <summary>
/// Выбор резервного сервера (ADR-075). Резерв нужен на случай, когда выбранный сервер перестал отвечать, поэтому
/// важнее всего, чтобы он не «умер» вместе с ним: сервер на том же адресе — только если других нет совсем (у
/// провайдеров с одним входом-relay и разными выходами на портах других и не бывает, ADR-076), на том же /24 или
/// в том же домене второго уровня — раньше него. При прочих равных — другой протокол или транспорт (блокируют
/// обычно что-то одно), потом меньшая задержка.
/// </summary>
public static class StandbyPicker
{
    /// <param name="active">Выбранный сервер.</param>
    /// <param name="candidates">Серверы с последней проверкой (скрытые и удалённые провайдером сюда не передаются).</param>
    /// <param name="pinned">Закреплённый пользователем резерв; берётся, если он есть и это не выбранный сервер.</param>
    /// <param name="exclude">Серверы, которые недавно не ответили: в резерв их не ставим.</param>
    public static Profile? Pick(Profile active, IEnumerable<(Profile Profile, ServerTestResult? Result)> candidates, Guid? pinned, DateTimeOffset now,
        IReadOnlySet<Guid>? exclude = null)
    {
        ArgumentNullException.ThrowIfNull(active);
        ArgumentNullException.ThrowIfNull(candidates);
        var list = candidates.Where(c => c.Profile.Id != active.Id && Runnable(c.Profile)).ToList();

        if (pinned is { } id && list.FirstOrDefault(c => c.Profile.Id == id) is { Profile: { } p })
            return p;

        var scored = list
            .Where(c => exclude?.Contains(c.Profile.Id) != true && c.Result is not null)
            .Select(c => (c.Profile, Status: ServerHealth.Classify(c.Result), Fresh: now - c.Result!.At < ServerHealth.ResultLifetime,
                Delay: c.Result.DelayMs ?? int.MaxValue, Rank: DiversityRank(active, c.Profile)))
            .Where(c => c.Status is HealthStatus.Working or HealthStatus.Slow)
            .OrderBy(c => c.Rank == 3 ? 1 : 0)
            .ThenBy(c => c.Fresh ? 0 : 1)
            .ThenBy(c => c.Status == HealthStatus.Working ? 0 : 1)
            .ThenBy(c => c.Rank)
            .ThenBy(c => c.Delay)
            .ToList();
        return scored.Count > 0 ? scored[0].Profile : null;
    }

    /// <summary>Сервер, который Тропа может запустить: без несовместимых опций и не XHTTP без проверки сертификата.</summary>
    public static bool Runnable(Profile p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return ProfileCompat.Issues(p).Count == 0 && !(CorePlan.XrayRefuses(p) && p.Transport.Type == TransportType.Xhttp);
    }

    /// <summary>
    /// 0 — другая сеть и другой протокол или транспорт, 1 — другая сеть, 2 — та же сеть (/24 или домен второго уровня),
    /// 3 — тот же адрес (другой порт: например, один relay и разные выходы).
    /// </summary>
    public static int DiversityRank(Profile active, Profile candidate)
    {
        ArgumentNullException.ThrowIfNull(active);
        ArgumentNullException.ThrowIfNull(candidate);
        if (SameHost(active, candidate))
            return 3;
        if (Network(active.Address) == Network(candidate.Address))
            return 2;
        return active.Protocol != candidate.Protocol || active.Transport.Type != candidate.Transport.Type ? 0 : 1;
    }

    public static bool SameHost(Profile a, Profile b) =>
        string.Equals(a.Address.Trim().TrimEnd('.'), b.Address.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    /// <summary>«Сеть» адреса: /24 для IPv4, /48 для IPv6, домен второго уровня для имени.</summary>
    public static string Network(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var a = address.Trim().TrimEnd('.').Trim('[', ']').ToLowerInvariant();
        if (IPAddress.TryParse(a, out var ip))
        {
            var bytes = ip.GetAddressBytes();
            return ip.AddressFamily == AddressFamily.InterNetwork
                ? $"{bytes[0]}.{bytes[1]}.{bytes[2]}.0/24"
                : Convert.ToHexString(bytes, 0, 6) + "/48";
        }

        var labels = a.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return labels.Length <= 2 ? a : labels[^2] + "." + labels[^1];
    }
}

/// <summary>Что делать после очередной проверки выбранного сервера.</summary>
public enum FailoverVerdict
{
    /// <summary>Всё в порядке (или рано решать).</summary>
    None,

    /// <summary>Сервер не ответил несколько раз подряд — проверить резерв и, если он жив, перейти.</summary>
    Outage,

    /// <summary>Сервер долго тормозит, а резерв заметно быстрее — перейти.</summary>
    Lag,
}

/// <summary>
/// Решение «пора ли на резерв» (ADR-075) — без сети и таймеров, только по замерам, чтобы покрыть тестами.
/// Замер — задержка HTTP-запроса через конкретный сервер (Clash API /proxies/{tag}/delay); null — не ответил.
/// </summary>
public sealed class FailoverPolicy(FailoverMode mode, TimeProvider time)
{
    /// <summary>Как часто проверять рабочий сервер, когда всё спокойно.</summary>
    public static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(15);

    /// <summary>Как часто проверять после неудачи или ошибок в журнале ядра.</summary>
    public static readonly TimeSpan FastInterval = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan StandbyInterval = TimeSpan.FromSeconds(60);

    /// <summary>Сколько неудач подряд считаем обрывом.</summary>
    public const int FailuresToSwitch = 3;

    /// <summary>Сколько медленных замеров подряд (≈ минута) считаем «сильным пингом».</summary>
    public const int LagProbes = 4;

    public const int LagFactor = 3;

    public const int LagExtraMs = 300;

    /// <summary>Резерв должен быть хотя бы на 40% быстрее.</summary>
    public const double StandbyBetter = 0.6;

    /// <summary>После перехода из-за пинга следующий такой переход — не раньше.</summary>
    public static readonly TimeSpan LagCooldown = TimeSpan.FromMinutes(3);

    /// <summary>Не больше <see cref="MaxSwitches"/> переходов за <see cref="SwitchWindow"/> — дальше Тропа перестаёт переключаться.</summary>
    public const int MaxSwitches = 3;

    public static readonly TimeSpan SwitchWindow = TimeSpan.FromMinutes(10);

    private readonly Queue<DateTimeOffset> _switches = new();
    private readonly List<int> _first = [];
    private double? _baseline;
    private int _fails;
    private int _lagging;
    private bool _suspect;
    private DateTimeOffset? _lastSwitch;
    private int? _standbyMs;
    private DateTimeOffset _standbyAt;

    public FailoverMode Mode { get; } = mode;

    /// <summary>Обычная задержка рабочего сервера, мс (после первых трёх замеров).</summary>
    public int? BaselineMs => _baseline is { } b ? (int)Math.Round(b) : null;

    public int ConsecutiveFailures => _fails;

    /// <summary>Переключений слишком много — Тропа перестала переключаться до переподключения.</summary>
    public bool GaveUp { get; private set; }

    /// <summary>Резерв ответил при последней проверке.</summary>
    public bool StandbyAlive => _standbyMs is not null;

    public int? StandbyDelayMs => _standbyMs;

    /// <summary>Пауза до следующей проверки рабочего сервера.</summary>
    public TimeSpan NextActiveDelay => _fails > 0 || _suspect ? FastInterval : ActiveInterval;

    /// <summary>В журнале ядра ошибки соединения через рабочий сервер — проверить его поскорее.</summary>
    public void Suspect() => _suspect = true;

    public void OnStandbyProbe(int? delayMs)
    {
        _standbyMs = delayMs;
        _standbyAt = time.GetUtcNow();
    }

    public FailoverVerdict OnActiveProbe(int? delayMs)
    {
        _suspect = false;
        if (Mode == FailoverMode.Off || GaveUp)
            return FailoverVerdict.None;

        if (delayMs is not { } ms)
        {
            _lagging = 0;
            return ++_fails >= FailuresToSwitch ? FailoverVerdict.Outage : FailoverVerdict.None;
        }

        _fails = 0;
        if (_baseline is not { } baseline)
        {
            _first.Add(ms);
            if (_first.Count >= 3)
                _baseline = _first.Order().ElementAt(_first.Count / 2);
            return FailoverVerdict.None;
        }

        var slow = ms > Math.Max(baseline * LagFactor, baseline + LagExtraMs);
        if (!slow)
        {
            _lagging = 0;
            // Обычная задержка медленно подстраивается: сеть вечером и утром разная.
            _baseline = baseline * 0.9 + ms * 0.1;
            return FailoverVerdict.None;
        }

        if (Mode != FailoverMode.OnOutageOrLag || ++_lagging < LagProbes)
            return FailoverVerdict.None;

        var now = time.GetUtcNow();
        var standbyFresh = _standbyMs is { } sb && now - _standbyAt < StandbyInterval + StandbyInterval / 2 && sb < ms * StandbyBetter;
        var cooled = _lastSwitch is not { } last || now - last >= LagCooldown;
        return standbyFresh && cooled ? FailoverVerdict.Lag : FailoverVerdict.None;
    }

    /// <summary>
    /// Можно ли переключиться сейчас. false — переходов за последние 10 минут уже слишком много:
    /// <see cref="GaveUp"/> становится true, и до переподключения Тропа больше не переключается.
    /// </summary>
    public bool TryRegisterSwitch()
    {
        var now = time.GetUtcNow();
        while (_switches.Count > 0 && now - _switches.Peek() > SwitchWindow)
            _switches.Dequeue();
        if (_switches.Count >= MaxSwitches)
        {
            GaveUp = true;
            return false;
        }

        _switches.Enqueue(now);
        _lastSwitch = now;
        // У нового рабочего сервера своя обычная задержка: меряем заново. Роли меняются — резерв станет бывшим рабочим.
        _baseline = null;
        _first.Clear();
        _fails = 0;
        _lagging = 0;
        _standbyMs = null;
        return true;
    }

    /// <summary>Переход не состоялся (резерв тоже молчит): начинаем счёт неудач заново, чтобы не дёргать резерв каждые 2 секунды.</summary>
    public void ResetFailures()
    {
        _fails = 0;
        _lagging = 0;
    }
}
