using System.Text.Json;
using Tropa.Core.Generation;
using Tropa.Core.Security;
using Tropa.Infrastructure.Cores;
using Tropa.Infrastructure.SystemIntegration;
using Tropa.Ipc;

namespace Tropa.Service;

/// <summary>
/// Держит ядро запущенным (docs/03-architecture.md, §1): повторно проверяет конфиг, проверяет хэши,
/// перезапускает ядро при сбое (не больше 3 раз за минуту) и возвращает систему в исходное
/// состояние при остановке.
/// </summary>
internal sealed class CoreSupervisor(ServiceOptions options, Action<StatusEvent> onStatus, Action<string> onLog) : IAsyncDisposable
{
    private const int MaxRestarts = 3;
    private static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StaleTunRetryDelay = TimeSpan.FromSeconds(1);

    internal static bool IsStaleTunAdapter(string message) =>
        message.Contains("create adapter", StringComparison.Ordinal)
        && message.Contains("already exists", StringComparison.Ordinal);

    /// <summary>
    /// Адаптер исчез, пока ядро его настраивало: «configure tun interface: set ipv4 address: Element not found»
    /// (журнал разработчика, 2026-11-27). Обычно его в этот момент удаляет Windows после прошлого запуска.
    /// </summary>
    internal static bool IsTunVanished(string message) =>
        message.Contains("configure tun interface", StringComparison.Ordinal)
        && !message.Contains("create adapter", StringComparison.Ordinal)
        && (message.Contains("Element not found", StringComparison.Ordinal)
            // Windows 10 (журнал 2026-12-04, ADR-076): «open interface take too much time to finish!» и через 15 с
            // «configure tun interface: The system cannot find the file specified» — тот же адаптер, удаляемый Windows.
            || message.Contains("cannot find the file specified", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Адрес TUN уже занят чужим туннелем (Hiddify и другие клиенты на sing-box берут тот же 172.19.0.1):
    /// «configure tun interface: set ipv4 address: The object already exists» (ADR-070).
    /// </summary>
    internal static bool IsTunAddressConflict(string message) =>
        message.Contains("already exists", StringComparison.Ordinal)
        && (message.Contains("set ipv4 address", StringComparison.Ordinal) || message.Contains("set ipv6 address", StringComparison.Ordinal));

    /// <summary>Конфиг sing-box с другими адресами у входа TUN; остальное не трогаем.</summary>
    internal static string WithTunAddress(string json, IReadOnlyList<string> cidrs)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject root
            || root["inbounds"] is not System.Text.Json.Nodes.JsonArray inbounds)
            return json;
        var changed = false;
        foreach (var ib in inbounds.OfType<System.Text.Json.Nodes.JsonObject>())
        {
            if ((string?)ib["type"] == "tun")
            {
                var list = new System.Text.Json.Nodes.JsonArray();
                foreach (var c in cidrs)
                    ((ICollection<System.Text.Json.Nodes.JsonNode?>)list).Add(System.Text.Json.Nodes.JsonValue.Create(c));
                ib["address"] = list;
                changed = true;
            }
        }

        return changed ? root.ToJsonString() : json;
    }

    /// <summary>
    /// Запасной адрес TUN для этого процесса службы: однажды столкнувшись с чужим туннелем, дальше берём
    /// его сразу — чужой клиент обычно так и работает рядом.
    /// </summary>
    private bool _tunAddressAlt;

    private System.Net.IPAddress TunAddress => _tunAddressAlt ? Core.Diagnostics.Diagnosis.OwnTunAddressAlt : Core.Diagnostics.Diagnosis.OwnTunAddress;

    private string TunConfig(string json, string name)
    {
        var named = WithTunName(json, name);
        return _tunAddressAlt ? WithTunAddress(named, Core.Diagnostics.Diagnosis.OwnTunCidrsAlt) : named;
    }

    /// <summary>Другое из двух имён адаптера TUN.</summary>
    internal static string OtherTunName(string? name) =>
        string.Equals(name, Core.Diagnostics.Diagnosis.OwnTunNameAlt, StringComparison.OrdinalIgnoreCase)
            ? Core.Diagnostics.Diagnosis.OwnTunName
            : Core.Diagnostics.Diagnosis.OwnTunNameAlt;

    /// <summary>Конфиг sing-box с другим именем адаптера у входа TUN; остальное не трогаем.</summary>
    internal static string WithTunName(string json, string name)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject root
            || root["inbounds"] is not System.Text.Json.Nodes.JsonArray inbounds)
            return json;
        var changed = false;
        foreach (var ib in inbounds.OfType<System.Text.Json.Nodes.JsonObject>())
        {
            if ((string?)ib["type"] == "tun")
            {
                ib["interface_name"] = name;
                changed = true;
            }
        }

        return changed ? root.ToJsonString() : json;
    }

    /// <summary>Имя адаптера TUN для этого процесса службы; null — ещё не выбрано.</summary>
    private string? _tunName;

    private string TunNamePath => Path.Combine(options.DataDirectory, "tun-name.txt");

    /// <summary>
    /// Имя адаптера для очередного запуска TUN. Windows 10 удаляет адаптер остановленного ядра секунды, а то и
    /// десятки секунд: с тем же именем ядро 15 с ждёт и падает (журнал 2026-12-04 — подключение по 20–40 с почти
    /// каждый раз). Поэтому каждый запуск берёт не то имя, что в прошлый раз (в том числе в прошлом сеансе службы —
    /// из файла; файла нет — прошлые версии брали «Tropa»), а если адаптер с ним ещё есть, а с другим нет — другое.
    /// </summary>
    private string NextTunName()
    {
        var last = _tunName;
        if (last is null)
        {
            try
            {
                if (File.Exists(TunNamePath))
                    last = File.ReadAllText(TunNamePath).Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return UseTunName(PickTunName(last ?? Core.Diagnostics.Diagnosis.OwnTunNameAlt, AdapterExists));
    }

    /// <summary>Не прошлое имя; если адаптер с ним ещё не удалён, а с прошлым уже удалён — прошлое.</summary>
    internal static string PickTunName(string last, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(exists);
        var next = OtherTunName(last);
        var other = OtherTunName(next);
        return exists(next) && !exists(other) ? other : next;
    }

    private static bool AdapterExists(string name)
    {
        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Any(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            return false;
        }
    }

    private string UseTunName(string name)
    {
        _tunName = name;
        try
        {
            Infrastructure.Storage.AtomicFile.WriteAllText(TunNamePath, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Не запомнили — в худшем случае после перезагрузки снова сработает повтор с другим именем.
        }

        return name;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTimeOffset> _restarts = new();
    private CoreProcess? _core;
    private CoreProcess? _xray;
    private StartRequest? _request;
    private SecretScrubber _scrubber = SecretScrubber.PatternsOnly;
    private DnsClientPolicy? _dnsPolicy;
    private LoopbackExemption? _loopback;
    private IKillSwitch? _killSwitch;
    private List<string> _killSwitchApps = [];

    public StatusEvent Status { get; private set; } = new(ServiceState.Idle, null, null);

    private CoreLocations? _locations;

    /// <summary>
    /// Файлы ядер и правил: последнее установленное обновление или файлы установщика, а вместо ядер
    /// выпуска — версии, выбранные пользователем (ADR-058).
    /// </summary>
    public CoreLocations Locations => _locations ??= Picks.Apply(new Infrastructure.Updates.UpdateStore(options.UpdatesDirectory, options.Updates).Load(options.Cores));

    private CorePickStore Picks => new(options.CorePicksDirectory);

    /// <summary>Установленные по выбору пользователя версии — для приветствия интерфейсу.</summary>
    public IReadOnlyList<CorePickDto> PickList()
    {
        var state = Picks.Load();
        return [.. state.Installed.Select(p => new CorePickDto(p.Core, p.Version, p.Source == CorePickSource.Manifest ? CoreSourceDto.Manifest : CoreSourceDto.GitHub,
            p.Preview, state.Selected.GetValueOrDefault(p.Core) == p.Version, state.Previous.GetValueOrDefault(p.Core) == p.Version))];
    }

    /// <summary>
    /// Устанавливает и выбирает версию ядра. Хэш берётся только из подписанного манифеста или у GitHub —
    /// не от интерфейса: иначе программа, захватившая интерфейс, заставила бы службу запустить свой exe.
    /// Применяется при следующем подключении.
    /// </summary>
    public async Task<string?> InstallCoreAsync(InstallCoreRequest request, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var work = Path.Combine(options.CorePicksDirectory, $"work-{Guid.NewGuid():N}");
        try
        {
            if (!Path.IsPathFullyQualified(request.FilesDirectory) || !Directory.Exists(request.FilesDirectory))
                return "Каталог с файлами ядра не найден.";
            var repo = Tropa.Core.Cores.CoreReleases.For(request.Core);
            var version = Tropa.Core.Cores.CoreReleases.RequireVersion(request.Version);
            PrepareDirectories();
            Tropa.Core.Cores.CoreEntry entry;
            bool preview;
            string exe;
            if (request.Source == CoreSourceDto.Manifest)
            {
                var m = Infrastructure.Updates.VerifiedManifest.Verify(Convert.FromBase64String(request.ManifestBase64 ?? ""),
                    Convert.FromBase64String(request.SignatureBase64 ?? ""), options.Updates).Manifest;
                var extra = m.ExtraCores.FirstOrDefault(x => x.Entry.Name == repo.Core && x.Entry.Version == version);
                var main = m.Cores.Get(repo.Core);
                entry = extra?.Entry ?? (main.Version == version ? main : throw new IntegrityException($"Версии {repo.Core} {version} нет в манифесте."));
                preview = extra?.Preview ?? false;
                exe = Path.Combine(request.FilesDirectory, entry.Files[0].Target);
            }
            else
            {
                using var http = options.GitHubHttp();
                var release = await new CoreReleaseClient(http).GetReleaseAsync(repo.Core, version, ct).ConfigureAwait(false);
                entry = CoreReleaseClient.ExtractExe(repo.Core, version, Path.Combine(request.FilesDirectory, repo.AssetName(version)), release.ArchiveSha256!, work);
                preview = release.Preview;
                exe = Path.Combine(work, repo.ExeTarget);
            }

            Picks.Install(entry, request.Source == CoreSourceDto.Manifest ? CorePickSource.Manifest : CorePickSource.GitHub, preview, exe, DateTimeOffset.Now);
            _locations = null;
            onLog($"Выбрана версия {repo.Core} {version} ({(request.Source == CoreSourceDto.Manifest ? "из манифеста" : "с GitHub")}). Применится при следующем подключении.");
            return null;
        }
        catch (Exception ex) when (ex is IntegrityException or InvalidDataException or IOException or UnauthorizedAccessException or FormatException
            or InvalidOperationException or HttpRequestException or TaskCanceledException or KeyNotFoundException)
        {
            return ex.Message;
        }
        finally
        {
            try
            {
                if (Directory.Exists(work))
                    Directory.Delete(work, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Временный каталог удалим в следующий раз.
            }

            _gate.Release();
        }
    }

    private readonly SemaphoreSlim _teredoGate = new(1, 1);

    /// <summary>
    /// Teredo для игр (ADR-065): состояние, включить (прежнее — в журнал, возврат при удалении Тропы)
    /// или перезапустить iphlpsvc. Подключение не трогает — отдельный замок, не <c>_gate</c>.
    /// </summary>
    public async Task<ServerMessage> TeredoAsync(TeredoRequest request)
    {
        if (options.TeredoHost is not { } host)
            return new Reply(request.Id, false, "Управлять Teredo может только служба Тропы с правами администратора.");
        await _teredoGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(options.DataDirectory);
            var control = new TeredoControl(host, new ChangeJournal(options.JournalPath));
            var status = await Task.Run(() => request.Action switch
            {
                TeredoAction.Enable => control.Enable(DateTimeOffset.UtcNow),
                TeredoAction.Restart => control.Restart(),
                _ => control.Read(),
            }).ConfigureAwait(false);
            if (request.Action != TeredoAction.Status)
                onLog(request.Action == TeredoAction.Enable ? "Teredo включён для игр (сервер Microsoft)." : "Служба IP Helper перезапущена: Teredo проверяется заново.");
            return status is null
                ? new Reply(request.Id, false, "Не удалось прочитать состояние Teredo.")
                : new TeredoReply(request.Id, status.Type, status.Server, status.State, status.Nat, status.Error);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception or IOException or ArgumentException
            or System.ServiceProcess.TimeoutException)
        {
            return new Reply(request.Id, false, "Teredo: " + ex.Message);
        }
        finally
        {
            _teredoGate.Release();
        }
    }

    /// <summary>Выбирает уже установленную версию ядра или (null) версию выпуска.</summary>
    public async Task<string?> SelectCoreAsync(SelectCoreRequest request)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (request.Version is not null)
                Tropa.Core.Cores.CoreReleases.RequireVersion(request.Version);
            PrepareDirectories();
            Picks.Select(request.Core, request.Version);
            _locations = null;
            onLog(request.Version is null
                ? $"Для {request.Core} снова версия выпуска. Применится при следующем подключении."
                : $"Выбрана версия {request.Core} {request.Version}. Применится при следующем подключении.");
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return ex.Message;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Устанавливает обновление ядер и правил. Применяется при следующем подключении.</summary>
    public async Task<string?> InstallUpdateAsync(InstallUpdateRequest request)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Path.IsPathFullyQualified(request.FilesDirectory) || !Directory.Exists(request.FilesDirectory))
                return "Каталог с файлами обновления не найден.";
            PrepareDirectories();
            _locations = Picks.Apply(new Infrastructure.Updates.UpdateStore(options.UpdatesDirectory, options.Updates).Install(
                Convert.FromBase64String(request.ManifestBase64), Convert.FromBase64String(request.SignatureBase64), request.FilesDirectory, Locations));
            onLog($"Установлено обновление №{_locations.Sequence}: {_locations.Versions}. Применится при следующем подключении.");
            return null;
        }
        catch (Exception ex) when (ex is IntegrityException or InvalidDataException or IOException or UnauthorizedAccessException or FormatException or InvalidOperationException)
        {
            return ex.Message;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Откат изменений, оставшихся после аварийного завершения службы.</summary>
    public void RecoverAfterCrash()
    {
        Directory.CreateDirectory(options.DataDirectory);
        if (options.DnsRegistry is { } registry)
            new DnsClientPolicy(registry, new ChangeJournal(options.JournalPath)).Restore();
        if (options.LoopbackStore is { } loopback)
            new LoopbackExemption(loopback, new ChangeJournal(options.JournalPath)).Restore();
        // Фильтры kill switch восстанавливать не нужно: динамический сеанс WFP закрылся вместе с упавшей службой.
        // Конфиги с ключами, оставшиеся от прерванного запуска, удаляем.
        if (Directory.Exists(options.RunDirectory))
        {
            foreach (var f in Directory.GetFiles(options.RunDirectory, "config-*.json"))
                File.Delete(f);
        }

        DeleteCoreCache();
    }

    /// <summary>
    /// Кэш fakeip (домены, которые открывались) нужен только между переподключениями: при отключении
    /// его удаляем. Переподключение — это Start без Stop, его кэш не трогает.
    /// </summary>
    private void FlushDnsCache()
    {
        if (options.Privileged && !DnsCacheFlush.TryFlush())
            onLog("Не удалось сбросить DNS-кэш Windows: программы могут ещё недолго обращаться к старым адресам.");
    }

    /// <summary>Кэш не удалился при отключении — удалить перед следующим запуском ядра (ADR-074).</summary>
    private bool _cacheDeletePending;

    /// <summary>
    /// Ядро держит cache.db отображённым в память ещё мгновения после выхода процесса — удаление сразу
    /// падало «Access denied» (журнал разработчика, 2 установки, 2026-11-30), и список сайтов оставался
    /// на диске. Теперь несколько повторов, а если не вышло — удаляем перед следующим запуском ядра.
    /// </summary>
    private void DeleteCoreCache()
    {
        var path = Path.Combine(options.RunDirectory, SingBoxConfigBuilder.CacheFileName);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                _cacheDeletePending = false;
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 9)
                {
                    Thread.Sleep(200);
                    continue;
                }

                _cacheDeletePending = true;
                onLog("Не удалось удалить кэш ядра, удалю перед следующим подключением: " + ex.Message);
                return;
            }
        }
    }

    /// <summary>
    /// Прокси LocalSystem/LocalService/NetworkService, оставшийся от закрытого клиента обхода (ADR-064): службы
    /// Windows с ним висят на каждом соединении. Ошибка здесь подключению не мешает.
    /// </summary>
    private void DisableDeadServiceAccountProxies()
    {
        if (options.ServiceAccountProxyStore is not { } store)
            return;
        try
        {
            foreach (var item in new ServiceAccountProxies(store).DisableDead(ServiceAccountProxies.IsListening))
                onLog($"Выключен оставшийся прокси служб Windows ({item}): на этом порту никто не слушает, службы вроде «Служб игр» Xbox с ним не работали.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException
            or System.Net.NetworkInformation.NetworkInformationException)
        {
            onLog("Не удалось проверить прокси служб Windows: " + ex.Message);
        }
    }

    /// <summary>null — ядро запущено; иначе понятная причина отказа.</summary>
    public async Task<string?> StartAsync(StartRequest request, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wantKillSwitch = request.KillSwitch && request.Mode == CaptureModeDto.Tun;
            // При переподключении блокировку не снимаем: иначе между остановкой и запуском трафик ушёл бы напрямую.
            await StopCoreAsync(keepKillSwitch: wantKillSwitch).ConfigureAwait(false);

            if (request.Mode == CaptureModeDto.Tun && !options.Privileged)
                return "Режим «Весь компьютер» требует службу Тропы с правами системы. Установите службу или выберите «Только браузеры».";

            var violations = ConfigGuard.CheckSingBox(request.SingBoxConfig, new GuardPolicy
            {
                AllowedDirectories = [options.GeoDirectory, options.RunDirectory],
                AllowLanInbound = request.AllowLanInbound,
            });
            if (violations.Count > 0)
                return "Конфиг не прошёл проверку безопасности службы: " + violations[0];
            if (request.XrayConfig is { } xrayConfig)
            {
                var xrayViolations = XrayConfigGuard.Check(xrayConfig);
                if (xrayViolations.Count > 0)
                    return "Конфиг Xray не прошёл проверку безопасности службы: " + xrayViolations[0];
                if (request.XrayReadinessPort is < 1 or > 65535)
                    return "Неверный порт готовности Xray.";
            }
            if (request.ReadinessPort is < 1 or > 65535)
                return "Неверный порт готовности.";
            if (request.LoopbackSids is { } sids && sids.Any(sid => !LoopbackExemption.IsAppContainerSid(sid)))
                return "Неверный идентификатор приложения Store.";
            if (wantKillSwitch && options.KillSwitchFactory is null)
                return "Kill switch недоступен: служба работает без прав системы.";

            SetStatus(new StatusEvent(ServiceState.Starting, null, null));
            PrepareDirectories();
            PinnedFiles.EnsureGeoInstalled(Locations.Geo, Locations.GeoSourceDirectory, options.GeoDirectory);
            PinnedFiles.VerifyGeo(Locations.Geo, options.GeoDirectory);

            _request = request;
            _scrubber = new SecretScrubber(ExtractSecrets(request.SingBoxConfig).Concat(request.XrayConfig is { } xc ? ExtractSecrets(xc) : []));
            _restarts.Clear();
            // Блокировка включается ДО запуска ядра: ядра в ней разрешены по пути к exe.
            if (wantKillSwitch)
            {
                // Пути к ядрам могли смениться после обновления: новую блокировку ставим раньше, чем снимаем старую.
                var apps = AllowedApps();
                if (_killSwitch is null || !apps.SequenceEqual(_killSwitchApps))
                {
                    var fresh = options.KillSwitchFactory!(apps, request.KillSwitchAllowLan);
                    _killSwitch?.Dispose();
                    _killSwitch = fresh;
                    _killSwitchApps = apps;
                }
            }
            else
                DisposeKillSwitch();
            await LaunchAsync(ct).ConfigureAwait(false);

            // ADR-073: условные адреса FakeIP из прошлого подключения не должны пережить его в кэше Windows.
            if (request.Mode == CaptureModeDto.Tun)
                FlushDnsCache();

            if (request.Mode == CaptureModeDto.Tun && request.DisableSmartNameResolution && options.DnsRegistry is { } registry)
            {
                _dnsPolicy = new DnsClientPolicy(registry, new ChangeJournal(options.JournalPath));
                _dnsPolicy.Apply(DateTimeOffset.Now);
            }

            if (request.Mode == CaptureModeDto.SystemProxy && request.LoopbackSids is { Count: > 0 } loopbackSids && options.LoopbackStore is { } store)
            {
                _loopback = new LoopbackExemption(store, new ChangeJournal(options.JournalPath));
                _loopback.Apply(loopbackSids, DateTimeOffset.Now);
            }

            DisableDeadServiceAccountProxies();

            SetStatus(new StatusEvent(ServiceState.Running, null, DateTimeOffset.Now));
            return null;
        }
        catch (Exception ex) when (ex is CoreStartException or IntegrityException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or ArgumentException or PlatformNotSupportedException or InvalidOperationException)
        {
            // Не удалось запустить: блокировка остаётся, если пользователь её включил, — так и задумано.
            await StopCoreAsync(keepKillSwitch: request.KillSwitch && request.Mode == CaptureModeDto.Tun).ConfigureAwait(false);
            var message = _scrubber.Scrub(ex.Message);
            if (ex is CoreStartException && Locations.PickedDirectories.Count > 0)
                message += " Запущена выбранная вами версия ядра — если она не работает, верните прежнюю: Настройки → Ядра и обновления.";
            SetStatus(new StatusEvent(ServiceState.Failed, message, null, Blocking: _killSwitch is not null));
            return message;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <param name="keepBlocking">
    /// Интерфейс пропал (закрыт или упал): ядро останавливаем, но включённую блокировку держим —
    /// для этого она и нужна. Снимает её команда «Отключить» или «Аварийно вернуть настройки сети».
    /// </param>
    public async Task StopAsync(bool keepBlocking = false)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Status.State is ServiceState.Idle && _killSwitch is null)
                return;
            SetStatus(new StatusEvent(ServiceState.Stopping, null, null));
            var wasTun = _request?.Mode == CaptureModeDto.Tun;
            await StopCoreAsync(keepKillSwitch: keepBlocking).ConfigureAwait(false);
            DeleteCoreCache();
            if (wasTun)
                FlushDnsCache();
            SetStatus(_killSwitch is null
                ? new StatusEvent(ServiceState.Idle, null, null)
                : new StatusEvent(ServiceState.Idle, "Интернет заблокирован аварийной блокировкой: Тропа закрылась, не отключившись.", null, Blocking: true));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>«Аварийно вернуть настройки сети»: всё остановить и откатить, даже если состояние непонятное.</summary>
    /// <param name="reason">«update» или «uninstall» — откат перед установкой новой версии или удалением; иначе — пользователь.</param>
    public async Task RollbackAllAsync(string? reason = null)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync(keepKillSwitch: false).ConfigureAwait(false);
            RecoverAfterCrash();
            // Teredo возвращается только при удалении Тропы (ADR-065): при «красной кнопке» и обновлении
            // возврат снова сломал бы игры.
            if (reason == "uninstall" && options.TeredoHost is { } teredo)
            {
                try
                {
                    new TeredoControl(teredo, new ChangeJournal(options.JournalPath)).Restore();
                }
                catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception or IOException or ArgumentException)
                {
                    onLog("Не удалось вернуть прежнюю настройку Teredo: " + ex.Message);
                }
            }

            SetStatus(reason switch
            {
                "update" => new StatusEvent(ServiceState.Idle, "Тропа обновляется: подключение остановлено.", null, StopReason: "update"),
                "uninstall" => new StatusEvent(ServiceState.Idle, "Тропа удаляется: настройки сети возвращены.", null, StopReason: "uninstall"),
                _ => new StatusEvent(ServiceState.Idle, "Настройки сети возвращены.", null),
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<string> AllowedApps() =>
        [CoreProcess.ExecutablePath(Locations, "sing-box"), CoreProcess.ExecutablePath(Locations, "xray")];

    private void DisposeKillSwitch()
    {
        _killSwitch?.Dispose();
        _killSwitch = null;
    }

    private void PrepareDirectories()
    {
        if (options.SecureDataDirectory)
            SecureDirectory.Ensure(options.DataDirectory);
        Directory.CreateDirectory(options.DataDirectory);
        Directory.CreateDirectory(options.RunDirectory);
        Directory.CreateDirectory(options.GeoDirectory);
    }

    private async Task LaunchAsync(CancellationToken ct)
    {
        var request = _request ?? throw new InvalidOperationException("Нет конфига для запуска.");
        if (_cacheDeletePending)
            DeleteCoreCache();
        // Xray первым: sing-box сразу отправляет в него трафик гибридных серверов.
        if (request.XrayConfig is { } xrayConfig)
        {
            _xray = await CoreProcess.StartXrayAsync(Locations, xrayConfig, request.XrayReadinessPort,
                options.RunDirectory, _scrubber, onLog, ct).ConfigureAwait(false);
            _xray.Exited += OnCoreExited;
        }

        var tun = request.Mode == CaptureModeDto.Tun;
        try
        {
            if (!tun)
            {
                _core = await CoreProcess.StartSingBoxAsync(Locations, request.SingBoxConfig, request.ReadinessPort,
                    options.RunDirectory, _scrubber, onLog, ct).ConfigureAwait(false);
            }
            else
            {
                var name = NextTunName();
                var staleRetries = 0;
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        _core = await CoreProcess.StartSingBoxAsync(Locations, TunConfig(request.SingBoxConfig, name), request.ReadinessPort,
                            options.RunDirectory, _scrubber, onLog, ct, CoreProcess.TunStartTimeout).ConfigureAwait(false);
                        break;
                    }
                    catch (CoreStartException ex) when (attempt < 4 && staleRetries < 3 && (IsStaleTunAdapter(ex.Message) || IsTunVanished(ex.Message)))
                    {
                        // Адаптер Wintun от убитого ядра (выключение Windows, остановка службы при обновлении) Windows
                        // удаляет не сразу: «create adapter: … already exists | open existing adapter: Element not found».
                        // GUID адаптера sing-box выводит из имени — с другим именем столкновения нет. Бывает, что
                        // застряли оба имени (журнал 2026-11-27): тогда чередуем их и ждём дольше — 1, 3, 5 с (ADR-074).
                        staleRetries++;
                        name = UseTunName(OtherTunName(_tunName));
                        onLog(IsTunVanished(ex.Message)
                            ? $"Адаптер туннеля пропал во время настройки, повтор с именем {name}…"
                            : $"Адаптер туннеля от прошлого запуска ещё не удалён Windows, повтор с именем {name}…");
                        await Task.Delay(StaleTunRetryDelay * (2 * staleRetries - 1), ct).ConfigureAwait(false);
                    }
                    catch (CoreStartException ex) when (attempt < 2 && !_tunAddressAlt && IsTunAddressConflict(ex.Message))
                    {
                        _tunAddressAlt = true;
                        onLog($"Адрес туннеля занят другим VPN-клиентом (например, Hiddify), повтор с адресом {Core.Diagnostics.Diagnosis.OwnTunAddressAlt}…");
                        await Task.Delay(StaleTunRetryDelay, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (CoreStartException ex) when (tun)
        {
            // В журнал разработчика: застряло ли ядро на создании адаптера или уже после него.
            var adapter = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Any(n => n.Name.Equals(_tunName, StringComparison.OrdinalIgnoreCase));
            throw new CoreStartException(ex.Message + (adapter ? " Адаптер туннеля создан." : " Адаптер туннеля не появился."));
        }

        _core.Exited += OnCoreExited;

        // После каждого запуска у TUN может быть новый интерфейс: разрешаем трафик именно через него.
        if (_killSwitch is not null)
        {
            var luid = await options.FindTunLuid(TunAddress, ct).ConfigureAwait(false)
                ?? throw new CoreStartException("Интерфейс туннеля не появился, интернет заблокирован аварийной блокировкой.");
            _killSwitch.AllowTunInterface(luid);
        }
    }

    private void OnCoreExited(object? sender, int exitCode) => _ = Task.Run(async () =>
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(sender, _core) && !ReferenceEquals(sender, _xray))
                return;
            // Упало любое из ядер — перезапускаем оба: гибрид работает только парой.
            await DisposeCoresAsync().ConfigureAwait(false);

            var now = DateTimeOffset.Now;
            while (_restarts.Count > 0 && now - _restarts.Peek() > RestartWindow)
                _restarts.Dequeue();
            if (_restarts.Count >= MaxRestarts)
            {
                await StopCoreAsync(keepKillSwitch: true).ConfigureAwait(false);
                SetStatus(new StatusEvent(ServiceState.Failed,
                    $"Ядро падает слишком часто (последний код {exitCode}). Подключение остановлено"
                        + (_killSwitch is null ? "." : ", интернет мимо туннеля заблокирован. Нажмите «Отключить», чтобы снять блокировку."),
                    null, Blocking: _killSwitch is not null));
                return;
            }

            _restarts.Enqueue(now);
            onLog($"Ядро завершилось с кодом {exitCode}, перезапуск ({_restarts.Count} из {MaxRestarts})…");
            try
            {
                await LaunchAsync(CancellationToken.None).ConfigureAwait(false);
                SetStatus(new StatusEvent(ServiceState.Running, "Ядро перезапущено после сбоя.", Status.Since ?? now));
            }
            catch (Exception ex) when (ex is CoreStartException or IntegrityException or IOException or System.ComponentModel.Win32Exception)
            {
                await StopCoreAsync(keepKillSwitch: true).ConfigureAwait(false);
                SetStatus(new StatusEvent(ServiceState.Failed, _scrubber.Scrub(ex.Message), null, Blocking: _killSwitch is not null));
            }
        }
        finally
        {
            _gate.Release();
        }
    });

    private async Task StopCoreAsync(bool keepKillSwitch = false)
    {
        await DisposeCoresAsync().ConfigureAwait(false);
        _dnsPolicy?.Restore();
        _dnsPolicy = null;
        _loopback?.Restore();
        _loopback = null;
        _request = null;
        if (!keepKillSwitch)
            DisposeKillSwitch();
    }

    private async Task DisposeCoresAsync()
    {
        foreach (var core in new[] { _core, _xray })
        {
            if (core is null)
                continue;
            core.Exited -= OnCoreExited;
            await core.DisposeAsync().ConfigureAwait(false);
        }

        _core = null;
        _xray = null;
    }

    private void SetStatus(StatusEvent status)
    {
        Status = status;
        onStatus(status);
    }

    /// <summary>Значения, которые нельзя показывать в журнале: ключи из самого конфига.</summary>
    internal static IEnumerable<string> ExtractSecrets(string json)
    {
        var result = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            Walk(doc.RootElement);
        }
        catch (JsonException)
        {
        }

        return result;

        void Walk(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.String
                            && p.Name is "uuid" or "password" or "public_key" or "short_id" or "secret" or "username"
                                or "id" or "pass" or "user" or "publicKey" or "shortId")
                            result.Add(p.Value.GetString()!);
                        Walk(p.Value);
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (var item in e.EnumerateArray())
                        Walk(item);
                    break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            DeleteCoreCache();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
