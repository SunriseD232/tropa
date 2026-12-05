using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tropa.Core.Compatibility;
using Tropa.Core.Model;
using Tropa.Core.Parsing;
using Tropa.Infrastructure;
using Tropa.Infrastructure.SystemIntegration;
using V = Tropa.Core.Model.SettingsValidation;

namespace Tropa.App.ViewModels;

/// <summary>
/// Экран «Настройки» (docs/06-features.md, §5). Показаны только работающие пункты; у каждого «i»,
/// недоступные выключены с причиной из CompatRules. Изменения сохраняются сразу, а если Тропа
/// подключена — предлагается переподключиться.
/// </summary>
internal sealed partial class SettingsViewModel : ObservableObject
{
    private readonly TropaEngine _engine;
    private readonly UpdatesViewModel _updates;
    private readonly InfoViewModel _info;
    private readonly Action<string> _navigate;

    public SettingsViewModel(TropaEngine engine, InfoViewModel info, Action<string> navigate, UpdatesViewModel updates)
    {
        _engine = engine;
        _info = info;
        _updates = updates;
        _navigate = navigate;
        Sections =
        [
            General(),
            Subscriptions(),
            Connection(),
            Dns(),
            Dpi(),
            CoresSection(),
            Friends(),
            TelemetrySection(),
            Expert(),
        ];
        foreach (var row in Sections.SelectMany(s => s.Rows))
        {
            row.Commit = Commit;
            row.ShowInfo = (key, reason) => _info.Show(key, reason);
        }

        Current = Sections[0];
        engine.StateChanged += (_, _) => Dispatcher.UIThread.Post(Load);
        engine.ServiceChanged += (_, _) => Dispatcher.UIThread.Post(Load);
        engine.AdminPublishStatusChanged += (_, _) => Dispatcher.UIThread.Post(Load);
        if (engine.Telemetry is { } telemetry)
            telemetry.StatusChanged += (_, _) => Dispatcher.UIThread.Post(Load);
        engine.StatusChanged += (_, s) => Dispatcher.UIThread.Post(() =>
        {
            if (s.State != ConnectionState.Connected)
                NeedsApply = false;
        });
        Load();
    }

    public IReadOnlyList<SettingsSection> Sections { get; }

    [ObservableProperty]
    public partial SettingsSection Current { get; set; }

    [ObservableProperty]
    public partial bool NeedsApply { get; set; }

    [ObservableProperty]
    public partial string? Message { get; set; }

    [ObservableProperty]
    public partial bool MessageIsError { get; set; }

    [ObservableProperty]
    public partial string? ConfigPreview { get; set; }

    /// <summary>Файл настроек: экспорт и импорт делает вид (диалог выбора файла).</summary>
    public event EventHandler? ExportRequested;

    public event EventHandler? ImportRequested;

    /// <summary>Плитки разделов (вход в настройки) или открытый раздел со списком слева (ADR-072).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSection))]
    public partial bool IsOverview { get; set; } = true;

    public bool IsSection => !IsOverview;

    [RelayCommand]
    private void Select(SettingsSection section)
    {
        Current = section;
        IsOverview = false;
        SearchText = null;
    }

    [RelayCommand]
    private void ShowOverview()
    {
        IsOverview = true;
        foreach (var s in Sections)
            s.UpdateSummary();
    }

    /// <summary>Открыть раздел по ключу (меню вида v2rayN, «Ядра и обновления» с главной).</summary>
    public void ShowSection(string key)
    {
        if (Sections.FirstOrDefault(s => s.Key == key) is { } section)
            Select(section);
    }

    /// <summary>Поиск по названиям и подсказкам всех пунктов (ADR-072).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearching))]
    public partial string? SearchText { get; set; }

    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchText);

    [ObservableProperty]
    public partial IReadOnlyList<SettingRow> SearchResults { get; set; } = [];

    partial void OnSearchTextChanged(string? value)
    {
        var q = value?.Trim();
        SearchResults = string.IsNullOrEmpty(q) ? []
            : Sections.SelectMany(s => s.Rows.Where(r =>
                    r.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (r.Hint?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                    || s.Title.Contains(q, StringComparison.OrdinalIgnoreCase)))
                .ToList();
    }

    partial void OnCurrentChanged(SettingsSection value)
    {
        foreach (var s in Sections)
            s.IsCurrent = ReferenceEquals(s, value);
    }

    private void Load()
    {
        // Без службы «Весь компьютер» недоступен — пункты TUN показываем выключенными с причиной.
        var settings = _engine.State.Settings;
        var effective = !_engine.TunAvailable && settings.Connection.Mode == CaptureMode.Tun
            ? settings with { Connection = settings.Connection with { Mode = CaptureMode.SystemProxy } }
            : settings;
        var compat = CompatRules.Evaluate(effective, _engine.State.ActiveProfile);
        if (!ReferenceEquals(effective, settings))
        {
            // Режим выбран, но служба не установлена — так и пишем, а не «работает только в режиме…».
            var tunOnly = CompatRules.Evaluate(settings with { Connection = settings.Connection with { Mode = CaptureMode.SystemProxy } }).Disabled
                .Where(kv => kv.Value.Contains("«Весь компьютер»", StringComparison.Ordinal)).Select(kv => kv.Key).ToHashSet();
            compat = compat with
            {
                Disabled = compat.Disabled.ToDictionary(kv => kv.Key,
                    kv => tunOnly.Contains(kv.Key) ? "нужна служба Тропы — без неё режим «Весь компьютер» не работает" : kv.Value),
            };
        }
        foreach (var row in Sections.SelectMany(s => s.Rows))
            row.Load(_engine.State.Settings, compat);
        foreach (var section in Sections)
            section.UpdateSummary();
    }

    private void Commit(Func<AppSettings, AppSettings> change)
    {
        _engine.UpdateSettings(change);
        NeedsApply = _engine.Status.State == ConnectionState.Connected;
    }

    [RelayCommand]
    private async Task ApplyAsync()
    {
        NeedsApply = false;
        await _engine.ApplyIfConnectedAsync();
    }

    private void Report(string? text, bool error = false)
    {
        Message = text;
        MessageIsError = error;
    }

    // ---------------- Разделы ----------------

    private static string[] Opts(params string[] o) => o;

    private SettingsSection General() => new("general", "Общие", null,
    [
        new ActionRow("Автонастройка", "autoSetup", "Включает рекомендуемые значения всех базовых пунктов. Правила, серверы, тема и горячая клавиша не меняются.",
            ("Включить рекомендуемые", new RelayCommand(ApplyRecommended))),
        new ToggleRow("Запускать вместе с Windows", "autostart", s => s.General.Autostart, (s, v) =>
        {
            if (SyncAutostart(v) is { } error)
                Dispatcher.UIThread.Post(() => Report(error, error: true));
            return s with { General = s.General with { Autostart = v } };
        }, hint: Infrastructure.Service.PortableMode.IsPortable
            ? "При входе в Windows Тропа откроется через Планировщик заданий с правами администратора, без окна UAC, и «Весь компьютер» будет доступен сразу."
            : null)
        {
            ForcedDisabledReason = AutostartAllowed ? null
                : "портативная Тропа запущена без прав администратора. Перезапустите её от имени администратора (пункт «Права администратора» ниже) — тогда автозапуск можно включить или выключить.",
        },
        new ToggleRow("Подключаться сразу после запуска", "autoconnect", s => s.General.Autoconnect, (s, v) => s with { General = s.General with { Autoconnect = v } }),
        new ToggleRow("Запускаться свёрнутой в трей", "startMin", s => s.General.StartMin, (s, v) => s with { General = s.General with { StartMin = v } }),
        new ToggleRow("Ждать сеть перед подключением", "waitNet", s => s.General.WaitNet, (s, v) => s with { General = s.General with { WaitNet = v } }, hint: "До 30 секунд после входа в Windows."),
        new ToggleRow("Переподключаться после сна и смены сети", "reconnect", s => s.General.Reconnect, (s, v) => s with { General = s.General with { Reconnect = v } }),
        new ToggleRow("Аварийная блокировка (kill switch)", "killSwitch", s => s.General.KillSwitch, (s, v) => s with { General = s.General with { KillSwitch = v } }),
        new ToggleRow("Блокировать IPv6 мимо сервера", "ipv6Block", s => s.General.Ipv6Block, (s, v) => s with { General = s.General with { Ipv6Block = v } }),
        new ToggleRow("Показывать страну выхода", "showExitRegion", s => !s.General.HideExitRegion, (s, v) => s with { General = s.General with { HideExitRegion = !v } },
            hint: "Рядом с кнопкой подключения. Раз в минуту — короткий запрос к Cloudflare через сервер."),
        new ToggleRow("Пароль на локальный прокси", "localPass", s => s.General.LocalPass, (s, v) => s with { General = s.General with { LocalPass = v } }),
        new TextRow("Горячая клавиша подключения", "hotkey", s => s.General.Hotkey, (s, v) =>
        {
            var error = App.RegisterHotkey(v);
            if (error is not null)
                Dispatcher.UIThread.Post(() => Report(error, error: true));
            return s with { General = s.General with { Hotkey = v } };
        }, V.Hotkey, placeholder: "Ctrl+Alt+P"),
        new ChoiceRow("Тема", "theme", Opts("Тёмная", "Светлая", "Как в Windows"),
            s => s.General.Theme switch { AppTheme.Light => 1, AppTheme.System => 2, _ => 0 },
            (s, i) =>
            {
                var theme = i switch { 1 => AppTheme.Light, 2 => AppTheme.System, _ => AppTheme.Dark };
                App.ApplyTheme(theme);
                return s with { General = s.General with { Theme = theme } };
            }),
        new ChoiceRow("Вид окна", "layout", Opts("Тропа", "Как в v2rayN"),
            s => s.General.Layout == WindowLayout.V2rayN ? 1 : 0,
            (s, i) => s with { General = s.General with { Layout = i == 1 ? WindowLayout.V2rayN : WindowLayout.Tropa } },
            hint: "Меняется сразу. Серверы, настройки и подключение те же — другое только расположение."),
        new ToggleRow("Прежний экран «Правила»", "classicRoutes", s => s.General.ClassicRoutes,
            (s, v) => s with { General = s.General with { ClassicRoutes = v } },
            hint: "Вместо списка маршрутов — прежний экран: основа из трёх вариантов и правила. Свои маршруты сохраняются, но не действуют, пока экран прежний."),
        new ActionRow("Права администратора", "runAsAdmin",
            Services.Elevation.IsAdmin
                ? "Тропа запущена от имени администратора. Чтобы вернуться к обычным правам, закройте её (Выход в трее) и запустите снова."
                : Infrastructure.Service.PortableMode.IsPortable
                    ? "Портативная Тропа без прав администратора работает только как системный прокси. Для режима «Весь компьютер» перезапустите её с правами — она сама запустит службу из своей папки."
                    : "Тропа запущена с правами обычного пользователя — так и рекомендуется: всё системное делает служба.",
            ("Перезапустить от имени администратора", new AsyncRelayCommand(async () =>
            {
                if (await App.RestartElevatedAsync() is { } reason)
                    Report(reason, error: true);
            }))),
        .. (Infrastructure.Service.PortableMode.IsPortable
            ? new SettingRow[]
            {
                new ActionRow("Настройки из установленной Тропы", "portableImport",
                    Infrastructure.Storage.PortableImport.InstalledDataExists(Infrastructure.Storage.AppPaths.Roaming)
                        ? "Серверы, подписки, ключи, правила и настройки установленной Тропы заменят здешние (прежние сохранятся в папке data). Тропа перезапустится."
                        : "Установленная Тропа на этом компьютере не найдена.",
                    ("Перенести", new AsyncRelayCommand(async () =>
                    {
                        if (!Infrastructure.Storage.PortableImport.InstalledDataExists(Infrastructure.Storage.AppPaths.Roaming))
                        {
                            Report("Установленная Тропа на этом компьютере не найдена.", error: true);
                            return;
                        }

                        if (await App.RestartForImportAsync() is { } reason)
                            Report(reason, error: true);
                    }))),
            }
            : []),
        new ActionRow("Резервная копия настроек и правил", "backup", "Серверы, подписки и ключи в файл не попадают — им можно поделиться.",
            ("Сохранить в файл…", new RelayCommand(() => ExportRequested?.Invoke(this, EventArgs.Empty))),
            ("Загрузить из файла…", new RelayCommand(() => ImportRequested?.Invoke(this, EventArgs.Empty)))),
    ]);

    private static SettingsSection Subscriptions() => new("subs", "Подписки", "Значения для подписок. Обновить вручную можно на экране «Серверы».",
    [
        new ChoiceRow("Обновлять подписки", "subUpdate", Opts("Каждые 15 минут", "Каждые 6 часов", "Каждые 12 часов", "Раз в сутки", "Только вручную", "Свой интервал"),
            s => s.Subscriptions.CustomInterval ? 5
                : s.Subscriptions.UpdateMinutes > 0 ? 0 : s.Subscriptions.UpdateHours switch { 6 => 1, 12 => 2, 24 => 3, _ => 4 },
            (s, i) => s with
            {
                Subscriptions = i == 5
                    // «Свой интервал»: оставляем уже свой, иначе начинаем с часа — дальше число в поле ниже.
                    ? s.Subscriptions.CustomInterval ? s.Subscriptions : s.Subscriptions with { UpdateMinutes = 60 }
                    : s.Subscriptions with
                    {
                        UpdateMinutes = i == 0 ? 15 : 0,
                        UpdateHours = i switch { 0 => s.Subscriptions.UpdateHours, 1 => 6, 2 => 12, 3 => 24, _ => 0 },
                    },
            },
            hint: "Подписку от администратора Тропа проверяет так часто, как он задал (обычно раз в 5 минут), и сразу после подключения."),
        TextRow.Number("Свой интервал, минут", "subInterval",
            s => s.Subscriptions.Interval is { } every ? (int)every.TotalMinutes : 0,
            (s, v) => s with { Subscriptions = s.Subscriptions with { UpdateMinutes = v } },
            v => v is >= SubscriptionDefaults.MinCustomMinutes and <= SubscriptionDefaults.MaxCustomMinutes
                ? null
                : $"От {SubscriptionDefaults.MinCustomMinutes} до {SubscriptionDefaults.MaxCustomMinutes} (неделя).",
            compatKey: "subInterval", hint: "Например, 30 — раз в полчаса, 180 — раз в 3 часа."),
        new ToggleRow("Обновлять через подключение", "subViaProxy", s => s.Subscriptions.SubViaProxy, (s, v) => s with { Subscriptions = s.Subscriptions with { SubViaProxy = v } }),
        new ChoiceRow("Представляться провайдеру как", "subUA", Opts("Тропа", "v2rayN", "sing-box", "Свой"),
            s => (int)s.Subscriptions.SubUA, (s, i) => s with { Subscriptions = s.Subscriptions with { SubUA = (UserAgentMode)i } }),
        new TextRow("Свой User-Agent", "subUA", s => s.Subscriptions.SubUACustom, (s, v) => s with { Subscriptions = s.Subscriptions with { SubUACustom = v } },
            V.UserAgent, compatKey: "subUACustom"),
        new ToggleRow("Отправлять идентификатор устройства (HWID)", "hwid", s => s.Subscriptions.Hwid, (s, v) => s with { Subscriptions = s.Subscriptions with { Hwid = v } }),
    ]);

    private SettingsSection Connection() => new("connection", "Подключение", null,
    [
        new ChoiceRow("Что пускать через Тропу", "mode", Opts("Весь компьютер (TUN)", "Только браузеры (прокси Windows)", "Только порты (без изменений в системе)"),
            s => (int)s.Connection.Mode, (s, i) => s with
            {
                // «Только браузеры» — это и есть «Установить системный прокси» (ADR-056).
                Connection = s.Connection with
                {
                    Mode = (CaptureMode)i,
                    SystemProxy = (CaptureMode)i == CaptureMode.SystemProxy ? SystemProxyChoice.Set : s.Connection.SystemProxy,
                },
            }),
        new ChoiceRow("Системный прокси (когда TUN выключен)", "sysProxyMode",
            Opts("Установить системный прокси", "Очистить системный прокси", "Не менять системный прокси"),
            s => (int)s.Connection.SystemProxy, (s, i) => s with { Connection = s.Connection with { SystemProxy = (SystemProxyChoice)i } },
            hint: "Как в v2rayN. Здесь только сохраняется выбор; на главной и в строке состояния он применяется сразу."),
        new ChoiceRow("Сетевой стек TUN", "tunStack", Opts("Смешанный (рекомендуется)", "gVisor", "Системный"),
            s => (int)s.Connection.TunStack, (s, i) => s with { Connection = s.Connection with { TunStack = (TunStackKind)i } }),
        TextRow.Number("MTU", "mtu", s => s.Connection.Mtu, (s, v) => s with { Connection = s.Connection with { Mtu = v } }, V.Mtu),
        new ToggleRow("Строгий маршрут", "strictRoute", s => s.Connection.StrictRoute, (s, v) => s with { Connection = s.Connection with { StrictRoute = v } }),
        new ToggleRow("Локальная сеть напрямую", "lanBypass", s => s.Connection.LanBypass, (s, v) => s with { Connection = s.Connection with { LanBypass = v } }),
        new TextRow("Исключения прокси Windows", "sysBypass", s => s.Connection.SysBypass, (s, v) => s with { Connection = s.Connection with { SysBypass = v } }, V.SysBypass),
        new ActionRow("Приложения из Microsoft Store", "uwpLoopback", "Выбираются на экране «Маршруты».",
            ("Открыть «Маршруты»", new RelayCommand(() => _navigate("rules")))),
        TextRow.Number("Порт прокси (SOCKS5 и HTTP)", "ports", s => s.Connection.SocksPort, (s, v) => s with { Connection = s.Connection with { SocksPort = v } },
            v => V.Port(v, _engine.State.Settings.Connection.LanPort), hint: "Только 127.0.0.1."),
        new ToggleRow("Случайный порт при каждом подключении", "ports", s => s.Connection.RandomPorts, (s, v) => s with { Connection = s.Connection with { RandomPorts = v } },
            compatKey: "randomPorts", hint: "Программы с вручную заданным портом тогда не подключатся."),
        new ToggleRow("Пускать устройства из локальной сети", "lanAllow", s => s.Connection.LanAllow, (s, v) => s with { Connection = s.Connection with { LanAllow = v } }),
        TextRow.Number("Порт для локальной сети", "ports", s => s.Connection.LanPort, (s, v) => s with { Connection = s.Connection with { LanPort = v } },
            v => V.Port(v, _engine.State.Settings.Connection.SocksPort), compatKey: "lanPort", hint: "Всегда с паролем."),
        new TextRow("Адрес проверки задержки", "testUrl", s => s.Connection.TestUrl, (s, v) => s with { Connection = s.Connection with { TestUrl = v } },
            v => V.HttpUrl(v, httpsOnly: false)),
        new TextRow("Адрес теста скорости", "speedTest", s => s.Connection.SpeedUrl, (s, v) => s with { Connection = s.Connection with { SpeedUrl = v } },
            v => V.HttpUrl(v, httpsOnly: true)),
        new ChoiceRow("Объём теста скорости", "speedTest", Opts("1 МБ", "10 МБ", "25 МБ"),
            s => s.Connection.SpeedSizeMb switch { 1 => 0, 25 => 2, _ => 1 },
            (s, i) => s with { Connection = s.Connection with { SpeedSizeMb = i switch { 0 => 1, 2 => 25, _ => 10 } } }),
        new ToggleRow("Проверять UDP", "udpTest", s => s.Connection.UdpTestOn, (s, v) => s with { Connection = s.Connection with { UdpTestOn = v } }),
        new TextRow("STUN-сервер для проверки UDP", "udpTest", s => s.Connection.StunServer, (s, v) => s with { Connection = s.Connection with { StunServer = v } },
            V.HostPort, compatKey: "stunServer"),
        new ChoiceRow("Резервный сервер", "failover", Opts("Выключен", "Только при обрыве", "При обрыве и сильном пинге"),
            s => (int)s.Connection.Failover, (s, i) => s with { Connection = s.Connection with { Failover = (FailoverMode)i } },
            hint: "Второй сервер ждёт рядом с выбранным. Если выбранный перестал отвечать, Тропа переходит на резерв за несколько секунд, без переподключения."),
        new ChoiceRow("Какой сервер держать в резерве", "failoverServer", Opts(FailoverAuto),
            s => s.Connection.FailoverServerId is { } id ? _failoverIds.IndexOf(id) + 1 : 0,
            (s, i) => s with { Connection = s.Connection with { FailoverServerId = i > 0 && i <= _failoverIds.Count ? _failoverIds[i - 1] : null } },
            hint: "Автоматически — самый быстрый из проверенных, лучше на другом адресе: сервер на том же адресе обычно блокируют вместе с выбранным.",
            liveOptions: FailoverOptions),
        new ChoiceRow("Проверять серверов одновременно", "parallel", Opts("2", "5", "10"),
            s => s.Connection.Parallel switch { 2 => 0, 10 => 2, _ => 1 },
            (s, i) => s with { Connection = s.Connection with { Parallel = i switch { 0 => 2, 2 => 10, _ => 5 } } }),
    ]);

    private const string FailoverAuto = "Автоматически (рекомендуется)";

    /// <summary>Серверы в выпадающем списке резерва — в том же порядке, что варианты после «Автоматически».</summary>
    private List<Guid> _failoverIds = [];

    private IReadOnlyList<string> FailoverOptions()
    {
        var servers = _engine.State.Profiles
            .Where(p => !p.Hidden && p.RemovedByProvider is null && Tropa.Core.Testing.StandbyPicker.Runnable(p.Profile))
            .OrderBy(p => p.Order)
            .ToList();
        _failoverIds = servers.Select(p => p.Profile.Id).ToList();
        return [FailoverAuto, .. servers.Select(p => p.Profile.Name)];
    }

    private SettingsSection Dns() => new("dns", "DNS", null,
    [
        new TextRow("Удалённый DNS (через сервер)", "remoteDns", s => s.Dns.RemoteDns, (s, v) => s with { Dns = s.Dns with { RemoteDns = v } }, V.Dns,
            placeholder: "https://1.1.1.1/dns-query"),
        new TextRow("Локальный DNS (напрямую)", "localDns", s => s.Dns.LocalDns, (s, v) => s with { Dns = s.Dns with { LocalDns = v } }, V.Dns,
            placeholder: "77.88.8.8"),
        new ChoiceRow("Что спрашивать у локального DNS", "localDnsRule", Opts("Российские домены", "Всё, что идёт напрямую", "Ничего"),
            s => (int)s.Dns.LocalDnsRule, (s, i) => s with { Dns = s.Dns with { LocalDnsRule = (LocalDnsRule)i } }),
        new ToggleRow("FakeIP для заблокированного", "fakeipBlocked", s => s.Dns.FakeipBlocked, (s, v) => s with { Dns = s.Dns with { FakeipBlocked = v } }),
        new ToggleRow("FakeIP для всех доменов", "fakeip", s => s.Dns.Fakeip, (s, v) => s with { Dns = s.Dns with { Fakeip = v } }),
        new ToggleRow("Определять домен по трафику (sniffing)", "sniffing", s => s.Dns.Sniffing, (s, v) => s with { Dns = s.Dns with { Sniffing = v } }),
        new ToggleRow("Перехватывать DNS программ", "dnsHijack", s => s.Dns.DnsHijack, (s, v) => s with { Dns = s.Dns with { DnsHijack = v } }),
        new ToggleRow("Отключать умное разрешение имён Windows", "smartNameRes", s => s.Dns.SmartNameRes, (s, v) => s with { Dns = s.Dns with { SmartNameRes = v } }),
        new ToggleRow("Кэш DNS", "dnsCache", s => s.Dns.DnsCache, (s, v) => s with { Dns = s.Dns with { DnsCache = v } }),
        new TextRow("Свои адреса (hosts)", "hosts", s => s.Dns.Hosts, (s, v) => s with { Dns = s.Dns with { Hosts = v } }, V.Hosts,
            multiline: true, placeholder: "router.lan 192.168.1.1"),
        new ActionRow("Проверка домена", "dnsCheck", "Сравнивает ответ DNS провайдера и ответ через туннель.",
            ("Открыть «Диагностику»", new RelayCommand(() => _navigate("diagnostics")))),
    ]);

    private static SettingsSection Dpi() => new("dpi", "Обход блокировок", "Как выглядит само подключение к серверу.",
    [
        new ChoiceRow("Отпечаток браузера (uTLS)", "utls", Opts("Chrome", "Firefox", "Edge", "Safari", "Случайный"),
            s => s.Dpi.Utls switch { "firefox" => 1, "edge" => 2, "safari" => 3, "random" or "randomized" => 4, _ => 0 },
            (s, i) => s with { Dpi = s.Dpi with { Utls = i switch { 1 => "firefox", 2 => "edge", 3 => "safari", 4 => "random", _ => "chrome" } } }),
        new ToggleRow("Предупреждать о серверах без проверки сертификата", "allowInsecureWarn", s => s.Dpi.AllowInsecureWarn,
            (s, v) => s with { Dpi = s.Dpi with { AllowInsecureWarn = v } }),
        new ToggleRow("Фрагментация соединения с сервером", "serverFragment", s => s.Dpi.ServerFragment,
            (s, v) => s with { Dpi = s.Dpi with { ServerFragment = v } }, compatKey: "serverFragment",
            hint: "Как «Включить фрагментацию» в v2rayN. Режется только подключение к VPN-серверу, сайты напрямую не затрагиваются."),
        new ToggleRow("Mux (несколько соединений в одном)", "mux", s => s.Dpi.Mux, (s, v) => s with { Dpi = s.Dpi with { Mux = v } }),
        TextRow.Number("Соединений в одном Mux", "muxConc", s => s.Dpi.MuxConc, (s, v) => s with { Dpi = s.Dpi with { MuxConc = v } },
            v => v is >= 1 and <= 128 ? null : "От 1 до 128."),
        TextRow.Number("Hysteria2: отдача по умолчанию, Мбит/с", "hy2Bandwidth", s => s.Dpi.Hy2UpMbps,
            (s, v) => s with { Dpi = s.Dpi with { Hy2UpMbps = v } }, v => v is >= 1 and <= ShareLink.MaxMbps ? null : $"От 1 до {ShareLink.MaxMbps}.",
            hint: "Для серверов Hysteria2, где скорость не задана своя."),
        TextRow.Number("Hysteria2: загрузка по умолчанию, Мбит/с", "hy2Bandwidth", s => s.Dpi.Hy2DownMbps,
            (s, v) => s with { Dpi = s.Dpi with { Hy2DownMbps = v } }, v => v is >= 1 and <= ShareLink.MaxMbps ? null : $"От 1 до {ShareLink.MaxMbps}."),
    ]);

    private SettingsSection CoresSection() => new("cores", "Ядра и обновления", null,
    [
        new LabelRow("Версии", "cores", () => $"Тропа {TropaEngine.AppVersion.ToString(3)} · {_engine.CoreVersions}"),
        new ActionRow("Обновления Тропы и ядер", "appUpdate", "Новая версия показывается на главной полоской; проверить можно и сейчас.",
            ("Проверить обновления", _updates.CheckCommand)),
        new LabelRow("Что умеют ядра", "coreMatrix", () => "sing-box: TUN, правила, DNS · Xray: XHTTP, шум"),
        new LabelRow("Списки сайтов и адресов", "geoBases", () => "Обновляются вместе с ядрами по подписанному манифесту"),
        new ChoiceRow("Какое ядро использовать", "coreChoice", Opts("Автоматически (рекомендуется)", "Всегда sing-box", "Всегда Xray"),
            s => (int)s.Cores.CoreChoice, (s, i) => s with { Cores = s.Cores with { CoreChoice = (CoreChoice)i } }),
        new ToggleRow("Проверять новые ядра и списки сайтов", "geoUpdate", s => s.Cores.GeoUpdate, (s, v) => s with { Cores = s.Cores with { GeoUpdate = v } }),
        new ToggleRow("Скачивать обновления через подключение", "geoViaProxy", s => s.Cores.GeoViaProxy, (s, v) => s with { Cores = s.Cores with { GeoViaProxy = v } }),
        new ToggleRow("Сообщать о новой версии Тропы", "appUpdate", s => s.Cores.AppCheck, (s, v) => s with { Cores = s.Cores with { AppCheck = v } }),
        new CoreVersionsRow(_engine),
        new ToggleRow("Показывать preview-версии ядер", "previewCores", s => s.Cores.PreviewCores, (s, v) => s with { Cores = s.Cores with { PreviewCores = v } },
            hint: "Beta и rc: новые функции раньше, но возможны сбои."),
        new ToggleRow("Версии ядер прямо с GitHub (без проверки владельцем)", "githubCores", s => s.Cores.GitHubCores, (s, v) => s with { Cores = s.Cores with { GitHubCores = v } },
            hint: "Любой выпуск sing-box и Xray из их официальных репозиториев. Хэш сверяет служба по данным GitHub, но владелец Тропы эту версию не проверял."),
    ]);

    /// <summary>Тексты для буфера обмена — только по нажатию кнопки (docs/02-security.md, правило 8).</summary>
    public event EventHandler<string>? CopyRequested;

    // Администратор (ADR-048): «Мои» серверы, выбранный сервер и правила уходят друзьям сами.
    private SettingsSection Friends() => new("friends", "Для друзей", "Если вы раздаёте серверы друзьям: Тропа публикует ваши «Мои» серверы, выбранный сервер и правила, а Тропа друзей подхватывает их сама.",
    [
        new ToggleRow("Публиковать для друзей", "adminPublish", s => s.Admin.Enabled, (s, v) => s with { Admin = s.Admin with { Enabled = v } },
            hint: "После каждого изменения серверов, выбора сервера или правил — через 3 секунды."),
        new TextRow("Адрес публикации", "adminUrl", _ => _engine.AdminUrlMasked, (s, v) =>
            {
                _engine.SetAdminUrl(v);
                return s;
            },
            v => v.Contains('•', StringComparison.Ordinal) || v.Trim().Length == 0 ? null : Infrastructure.Net.AdminPublisher.ValidateUrl(v),
            placeholder: "https://ваш-сервер/tropa/friends", hint: "Этот же адрес друзья добавляют как подписку. Адрес — секрет: в нём ваши серверы."),
        new TextRow("Название для друзей", "adminPublish", s => s.Admin.Title, (s, v) => s with { Admin = s.Admin with { Title = v } },
            v => v.Length <= 60 ? null : "Не длиннее 60 символов.", placeholder: "Например: Серверы от Васи"),
        new ChoiceRow("Как часто Тропа друзей проверяет", "adminRefresh", Opts("Каждые 5 минут", "Каждые 15 минут", "Раз в час"),
            s => s.Admin.RefreshMinutes switch { 15 => 1, 60 => 2, _ => 0 },
            (s, i) => s with { Admin = s.Admin with { RefreshMinutes = i switch { 1 => 15, 2 => 60, _ => 5 } } }),
        new ToggleRow("Отправлять и правила", "adminRules", s => s.Admin.PublishRules, (s, v) => s with { Admin = s.Admin with { PublishRules = v } },
            hint: "Приложения и сайты встроенных маршрутов с экрана «Маршруты». Свои правила друга главнее ваших."),
        new LabelRow("Состояние", "adminPublish", () => _engine.AdminPublishStatus
            ?? (_engine.HasAdminUrl ? $"Ещё не публиковали. Серверов для друзей: {_engine.FriendsServerCount}." : "Укажите адрес публикации.")),
        new ActionRow("Публикация", "adminPublish", null,
            ("Опубликовать сейчас", new AsyncRelayCommand(async () =>
            {
                var error = await _engine.PublishForFriendsAsync();
                Report(error ?? "Опубликовано.", error: error is not null);
            })),
            ("Скопировать ссылку для друзей", new RelayCommand(() => Copy(_engine.RevealAdminUrl(), "Ссылка для друзей скопирована. Отправьте её другу — он вставит её в Тропу как подписку.")))),
        new TextRow("Ключ публикации", "adminKey", _ => _engine.AdminKeyMasked, (s, v) =>
            {
                _engine.SetAdminKey(v);
                return s;
            },
            TropaEngine.ValidateAdminKey, placeholder: "Ключ с сервера публикации", hint: "Ключ нужен серверу публикации, друзьям — нет. После сохранения виден только маской."),
    ]);

    private SettingsSection TelemetrySection() => new("telemetry", "Журнал для разработчика",
        "Помогает разработчику находить причины обрывов и ошибок подключения. Без ключей, адресов серверов и сайтов.",
    [
        new ToggleRow("Отправлять журнал работы", "telemetry", s => !s.Telemetry.Off, (s, v) => s with { Telemetry = s.Telemetry with { Off = !v } },
            hint: "Настройки, нажатые кнопки, подключения, сбои и сетевые ошибки ядер по видам. Выключите — неотправленное сотрётся."),
        new TextRow("Ваше имя для разработчика", "telemetry", s => s.Telemetry.Name,
            (s, v) => s with { Telemetry = s.Telemetry with { Name = Core.Security.NameSanitizer.Sanitize(v, "") } },
            v => v.Trim().Length <= 40 ? null : "Не длиннее 40 символов.", placeholder: "Необязательно — например, Вася"),
        new ToggleRow("Названия игр в журнале", "hideGameNames", s => !s.Telemetry.HideGameNames, (s, v) => s with { Telemetry = s.Telemetry with { HideGameNames = !v } },
            hint: "Какие игры найдены и где включена автонастройка — по названию программы (ADR-065). Выключено — вместо названия «игра»."),
        new LabelRow("Состояние", "telemetry", TelemetryState),
        new ActionRow("Отправка", "telemetry", null,
            ("Отправить сейчас", new AsyncRelayCommand(async () =>
            {
                if (_engine.Telemetry is not { Active: true } t)
                {
                    Report("Журнал выключен.", error: true);
                    return;
                }

                var ok = await Task.Run(() => t.FlushAsync());
                Report(ok ? "Журнал отправлен." : t.LastResult ?? "Не удалось отправить.", error: !ok);
            }))),
    ]);

    private string TelemetryState()
    {
        if (!_engine.TelemetryConfigured || _engine.Telemetry is not { } t)
            return "В этой сборке сервер журнала не задан — ничего не отправляется.";
        if (!t.Active)
            return "Выключено.";
        return $"Ваш номер: {t.InstallId[..8]}. Ждут отправки: {t.Pending}. {t.LastResult ?? "Ещё не отправляли."}";
    }

    private void Copy(string? text, string done)
    {
        if (string.IsNullOrEmpty(text))
        {
            Report("Сначала укажите адрес публикации.", error: true);
            return;
        }

        CopyRequested?.Invoke(this, text);
        Report(done);
    }

    private SettingsSection Expert() => new("expert", "Для экспертов", "Обычно менять не нужно.",
    [
        new ToggleRow("Определять HTTP", "sniffProto", s => s.Expert.SniffHttp, (s, v) => s with { Expert = s.Expert with { SniffHttp = v } }),
        new ToggleRow("Определять TLS", "sniffProto", s => s.Expert.SniffTls, (s, v) => s with { Expert = s.Expert with { SniffTls = v } }),
        new ToggleRow("Определять QUIC", "sniffProto", s => s.Expert.SniffQuic, (s, v) => s with { Expert = s.Expert with { SniffQuic = v } }),
        new ChoiceRow("Подробность журнала ядер", "logLevel", Opts("Только ошибки и предупреждения", "Информация", "Отладка"),
            s => (int)s.Expert.LogLevel, (s, i) => s with { Expert = s.Expert with { LogLevel = (CoreLogLevel)i } },
            hint: "Отладка сильно замедляет ядро — включайте ненадолго."),
        new ActionRow("Импорт списка сайтов", "siteImport", "Списки из v2rayN, Clash, файла hosts или просто по строке — одним правилом.",
            ("Открыть", new RelayCommand(() => SiteImportOpen = true))),
        new ActionRow("Сгенерированный конфиг", "genConfig", "Ключи и пароли скрыты.",
            ("Показать", new RelayCommand(ShowConfig)), ("Скрыть", new RelayCommand(() => ConfigPreview = null))),
        new ActionRow("Сбросить экспертные настройки", "genConfig", null,
            ("Сбросить", new RelayCommand(() => Commit(s => s with { Expert = new ExpertSettings() })))),
    ]);

    private void ApplyRecommended()
    {
        Commit(s => KeepAutostartIfNotAllowed(s, RecommendedSettings.Apply(s)));
        if (AutostartAllowed)
            SyncAutostart(true);
        Report("Включены рекомендуемые настройки." + (_engine.Status.State == ConnectionState.Connected ? " Нажмите «Применить сейчас», чтобы они заработали." : ""));
    }

    private void ShowConfig()
    {
        try
        {
            ConfigPreview = _engine.PreviewConfig();
            Report(null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Core.Generation.UnsupportedProfileException)
        {
            Report(ex.Message, error: true);
        }
    }

    /// <summary>
    /// Портативная Тропа меняет автозапуск только с правами администратора (решение владельца, ADR-063): автозапуск
    /// портативной версии — задача Планировщика с наивысшими правами, а без прав её не создать и не убрать.
    /// </summary>
    internal static bool AutostartAllowed => !Infrastructure.Service.PortableMode.IsPortable || Infrastructure.Service.PortableMode.IsAdmin;

    /// <summary>Рекомендуемые настройки и первая настройка не трогают автозапуск, если его сейчас нельзя менять.</summary>
    internal static AppSettings KeepAutostartIfNotAllowed(AppSettings before, AppSettings after) =>
        AutostartAllowed ? after : after with { General = after.General with { Autostart = before.General.Autostart } };

    /// <summary>null — готово (или не нужно); иначе что показать человеку.</summary>
    internal static string? SyncAutostart(bool enabled)
    {
        if (Environment.ProcessPath is not { } exe)
            return null;
        try
        {
            // Портативная Тропа (ADR-063): с правами — задача Планировщика «при входе, с наивысшими правами», как в v2rayN.
            if (Infrastructure.Service.PortableMode.Directory is { } portable)
            {
                return PortableAutostart.Sync(enabled, exe, Infrastructure.Service.PortableMode.IsAdmin,
                    Path.Combine(portable, Infrastructure.Service.PortableMode.DataFolder, "local"), new RegistryRunKey());
            }

            if (Autostart.IsInstalledCopy(exe))
                new Autostart(new RegistryRunKey()).Sync(enabled, exe);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return "Не удалось изменить автозапуск: " + ex.Message;
        }

        return null;
    }

    // ---------------- Импорт списка сайтов ----------------

    [ObservableProperty]
    public partial bool SiteImportOpen { get; set; }

    [ObservableProperty]
    public partial string SiteImportText { get; set; } = "";

    /// <summary>0 — через сервер, 1 — напрямую, 2 — блокировать.</summary>
    [ObservableProperty]
    public partial int SiteImportAction { get; set; }

    [ObservableProperty]
    public partial string? SiteImportPreview { get; set; }

    public IReadOnlyList<string> SiteImportActions { get; } = ["Через сервер", "Напрямую", "Блокировать"];

    private Core.Routing.SiteList? _siteList;

    public event EventHandler? SiteFileRequested;

    partial void OnSiteImportTextChanged(string value)
    {
        _siteList = string.IsNullOrWhiteSpace(value) ? null : Core.Routing.SiteListImport.Parse(value);
        SiteImportPreview = _siteList is null ? null
            : $"Найдено: доменов {_siteList.DomainSuffixes.Count + _siteList.Domains.Count}, ключевых слов {_siteList.Keywords.Count}, IP-сетей {_siteList.IpCidrs.Count}."
              + (_siteList.Skipped > 0 ? $" Не разобрано строк: {_siteList.Skipped}." : "")
              + (_siteList.Warnings.Count > 0 ? " " + string.Join(" ", _siteList.Warnings) : "");
    }

    [RelayCommand]
    private void ShowInfo(string key) => _info.Show(key);

    [RelayCommand]
    private void PickSiteFile() => SiteFileRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void CancelSiteImport()
    {
        SiteImportOpen = false;
        SiteImportText = "";
    }

    [RelayCommand]
    private void ConfirmSiteImport()
    {
        if (_siteList is not { Count: > 0 } list)
        {
            Report("В списке не нашлось ни одного адреса.", error: true);
            return;
        }

        var action = SiteImportAction switch { 1 => RuleAction.Direct, 2 => RuleAction.Block, _ => RuleAction.Proxy };
        var label = $"Импорт: {list.Count} адр. ({DateTime.Now:dd.MM HH:mm})";
        Commit(s => s with { Routing = s.Routing with { Rules = [.. s.Routing.Rules, list.ToRule(label, action, action)] } });
        Report($"Добавлено правило «{label}» — оно в «Маршрутах», в пунктах встроенных маршрутов: там его можно выключить или удалить.");
        CancelSiteImport();
    }

    // ---------------- Резервная копия ----------------

    public string ExportText() => SettingsBackup.Export(_engine.State.Settings, DateTimeOffset.Now);

    public void ImportText(string json)
    {
        try
        {
            var known = _engine.State.Profiles.Select(p => p.Profile.Id).ToHashSet();
            var (settings, warnings) = SettingsBackup.Import(json, _engine.State.Settings, known);
            Commit(_ => settings);
            App.ApplyTheme(settings.General.Theme);
            Report(warnings.Count == 0 ? "Настройки и правила загружены." : "Загружено с замечаниями: " + string.Join(" ", warnings), error: warnings.Count > 0);
        }
        catch (InvalidDataException ex)
        {
            Report(ex.Message, error: true);
        }
    }

    public void ReportExported(string fileName) => Report("Сохранено: " + fileName);
}
