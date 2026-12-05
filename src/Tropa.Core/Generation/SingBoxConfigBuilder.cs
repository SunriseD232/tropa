using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tropa.Core.Compatibility;
using Tropa.Core.Model;
using Tropa.Core.Routing;

namespace Tropa.Core.Generation;

/// <summary>Профиль нельзя запустить этим ядром или в таком виде.</summary>
public sealed class UnsupportedProfileException(string message) : Exception(message);

/// <summary>Логин и пароль локального прокси (генерируются случайно при установке).</summary>
public sealed record LocalAuth(string Username, string Password);

/// <summary>Всё, что нужно генератору. Генератор чистый: никаких обращений к диску и сети.</summary>
public sealed record SingBoxInput
{
    public required AppSettings Settings { get; init; }

    /// <summary>Активный профиль.</summary>
    public required Profile Active { get; init; }

    /// <summary>Все профили: нужны для цепочек и правил «через конкретный сервер».</summary>
    public IReadOnlyList<Profile> Profiles { get; init; } = [];

    /// <summary>Каталог с файлами наборов правил (*.srs).</summary>
    public required string RuleSetDirectory { get; init; }

    public LocalAuth? LocalAuth { get; init; }

    /// <summary>Порт и секрет API статистики (только 127.0.0.1). null — API выключен.</summary>
    public int? ClashApiPort { get; init; }

    public string? ClashApiSecret { get; init; }

    /// <summary>Серверы, которые обслуживает Xray: Id профиля → порт его SOCKS-входа (гибрид, CorePlan).</summary>
    public IReadOnlyDictionary<Guid, int> XrayPorts { get; init; } = new Dictionary<Guid, int>();

    /// <summary>Логин и пароль SOCKS-входов Xray.</summary>
    public LocalAuth? XrayAuth { get; init; }

    /// <summary>Путь к xray.exe: в режиме TUN его собственный трафик отправляется напрямую, иначе он зациклится в туннель.</summary>
    public string? XrayPath { get; init; }

    /// <summary>
    /// Порт служебного входа для проверки страны выхода (только 127.0.0.1, с паролем LocalAuth).
    /// Всё, что пришло в него, идёт строго через сервер — независимо от маршрута и правил. null — входа нет.
    /// </summary>
    public int? ExitProbePort { get; init; }

    /// <summary>
    /// Есть ли у компьютера настоящий IPv6 от провайдера (Diagnosis.HostHasIpv6). Нет — DNS отвечает только
    /// IPv4 даже без блокировки IPv6: иначе прямые соединения по IPv6 падают «сеть недоступна» (ADR-074).
    /// </summary>
    public bool HostIpv6 { get; init; } = true;

    /// <summary>
    /// Резервный сервер (ADR-075). Есть — «proxy» становится группой selector из выбранного и резервного, и Тропа
    /// переключает её через Clash API без перезапуска ядра. null — только выбранный сервер, как раньше.
    /// </summary>
    public Profile? Standby { get; init; }

    /// <summary>Группа начинает с резерва: в этом подключении Тропа уже перешла на него, а ядро перезапускается (смена сети, настройки).</summary>
    public bool StartOnStandby { get; init; }

    /// <summary>
    /// Порты служебных входов проверки (ADR-075, только 127.0.0.1, с паролем LocalAuth): всё, что пришло в вход,
    /// идёт строго через выбранный сервер, резерв или напрямую — мимо группы и правил. Нужны, только когда есть резерв.
    /// </summary>
    public FailoverProbePorts? FailoverProbes { get; init; }
}

/// <summary>Порты входов проверки резерва: через выбранный сервер, через резервный и напрямую.</summary>
public sealed record FailoverProbePorts(int Main, int Standby, int Direct);

/// <summary>
/// Генератор конфига sing-box (docs/05-config-generation.md). Схема сверяется с закреплённой
/// версией ядра golden-тестами и командой «sing-box check».
/// </summary>
public static class SingBoxConfigBuilder
{
    public const string ProxyTag = "proxy";

    /// <summary>Тег outbound конкретного сервера (правила «через сервер», цепочки, группа с резервом).</summary>
    public static string ServerTag(Guid id) => "srv-" + id.ToString("N")[..8];
    public const string DirectTag = "direct";
    public const string TunInboundTag = "tun-in";
    public const string MixedInboundTag = "mixed-in";
    public const string LanInboundTag = "lan-in";
    public const string ExitProbeInboundTag = "exit-probe-in";

    public const string ProbeMainInboundTag = "probe-main-in";

    public const string ProbeStandbyInboundTag = "probe-standby-in";

    public const string ProbeDirectInboundTag = "probe-direct-in";

    /// <summary>
    /// Файл кэша sing-box в рабочем каталоге ядра: записи fakeip «домен ↔ адрес». Переживает
    /// переподключение, а при отключении удаляется — это по сути список посещённых сайтов.
    /// </summary>
    public const string CacheFileName = "cache.db";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, IndentSize = 2, NewLine = "\n" };

    public static string Build(SingBoxInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var compat = CompatRules.Evaluate(input.Settings, input.Active);
        var s = compat.Effective;
        var ctx = new Context(input, s);

        var config = new JsonObject
        {
            ["log"] = new JsonObject
            {
                ["level"] = s.Expert.LogLevel switch
                {
                    CoreLogLevel.Debug => "debug",
                    CoreLogLevel.Info => "info",
                    _ => "warn",
                },
                ["timestamp"] = true,
            },
            ["dns"] = BuildDns(ctx),
            ["inbounds"] = BuildInbounds(ctx),
            ["outbounds"] = BuildOutbounds(ctx),
            ["route"] = BuildRoute(ctx),
        };

        var experimental = new JsonObject();
        if (input.ClashApiPort is { } port)
        {
            experimental["clash_api"] = new JsonObject
            {
                ["external_controller"] = $"127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}",
                ["secret"] = input.ClashApiSecret ?? throw new ArgumentException("Для API статистики нужен секрет.", nameof(input)),
            };
        }

        // Без сохранённых записей fakeip каждое переподключение ломает соединения программ, которые уже
        // получили поддельный адрес: «missing fakeip record» (журнал разработчика, 2026-11-01). Файл
        // без пути — cache.db в рабочем каталоге ядра (-D); при отключении его удаляют (CacheFileName).
        if (s.Dns.Fakeip || s.Dns.FakeipBlocked)
            experimental["cache_file"] = new JsonObject { ["enabled"] = true, ["store_fakeip"] = true };

        if (experimental.Count > 0)
            config["experimental"] = experimental;

        return config.ToJsonString(Indented) + "\n";
    }

    /// <summary>Сервер для временного тестового экземпляра ядра и его локальный порт.</summary>
    public sealed record TestTarget(Profile Profile, int Port);

    public const string PingInboundTag = "test-direct";

    /// <summary>
    /// Конфиг для тестов серверов (docs/07-testing-diagnostics.md, §1): у каждого сервера свой
    /// SOCKS-вход на 127.0.0.1 с паролем, весь прочий трафик отбрасывается. Текущее подключение не трогается.
    /// <paramref name="pingPort"/> — вход «напрямую» для TCP-пинга до самих серверов.
    /// Ядро выходит в сеть через физический адаптер (auto_detect_interface), а не через туннель
    /// режима «Весь компьютер» — иначе мерили бы сервер «через текущий сервер».
    /// </summary>
    /// <param name="bindInterface">
    /// Имя физического адаптера. Если на компьютере работает другой VPN со своим TUN, «интерфейс по
    /// умолчанию» может оказаться его туннелем, и проверка пойдёт через чужую программу.
    /// </param>
    public static string BuildTest(IReadOnlyList<TestTarget> targets, AppSettings settings, LocalAuth auth,
        IReadOnlyList<Profile>? allProfiles = null, int? pingPort = null, string? bindInterface = null)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(auth);
        if (targets.Count == 0 && pingPort is null)
            throw new ArgumentException("Нет серверов для теста.", nameof(targets));

        var input = new SingBoxInput
        {
            Settings = settings,
            // Active не используется тестовым конфигом, но обязателен для контекста.
            Active = targets.Count > 0 ? targets[0].Profile : PlaceholderProfile,
            Profiles = allProfiles ?? targets.Select(t => t.Profile).ToList(),
            RuleSetDirectory = "",
            LocalAuth = auth,
        };
        var ctx = new Context(input, CompatRules.Evaluate(settings).Effective);

        var inbounds = new JsonArray();
        var outbounds = new JsonArray();
        var rules = new JsonArray();
        var added = new HashSet<Guid>();

        void AddServer(Profile p)
        {
            if (!added.Add(p.Id))
                return;
            if (p.ChainVia is { } via)
                AddServer(ctx.FindProfile(via));
            outbounds.Push(Outbound(ctx, p, ctx.TagFor(p)));
        }

        foreach (var (profile, port) in targets)
        {
            AddServer(profile);
            var inTag = "test-" + ctx.TagFor(profile);
            inbounds.Push(new JsonObject
            {
                ["type"] = "socks",
                ["tag"] = inTag,
                ["listen"] = "127.0.0.1",
                ["listen_port"] = port,
                ["users"] = Users(ctx),
            });
            rules.Push(new JsonObject { ["inbound"] = StrArray([inTag]), ["action"] = "route", ["outbound"] = ctx.TagFor(profile) });
        }

        if (pingPort is { } pp)
        {
            inbounds.Push(new JsonObject
            {
                ["type"] = "socks",
                ["tag"] = PingInboundTag,
                ["listen"] = "127.0.0.1",
                ["listen_port"] = pp,
                ["users"] = Users(ctx),
            });
            rules.Push(new JsonObject { ["inbound"] = StrArray([PingInboundTag]), ["action"] = "route", ["outbound"] = DirectTag });
        }

        rules.Push(new JsonObject { ["action"] = "reject" });
        outbounds.Push(new JsonObject { ["type"] = "direct", ["tag"] = DirectTag });

        var config = new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = "warn", ["timestamp"] = true },
            ["dns"] = new JsonObject
            {
                ["servers"] = new JsonArray(DnsServer("local", ctx.S.Dns.LocalDns, detour: null)),
                ["final"] = "local",
            },
            ["inbounds"] = inbounds,
            ["outbounds"] = outbounds,
            ["route"] = new JsonObject
            {
                ["rules"] = rules,
                ["final"] = DirectTag,
                ["default_domain_resolver"] = "local",
            },
        };
        var route = (JsonObject)config["route"]!;
        if (bindInterface is { Length: > 0 })
            route["default_interface"] = bindInterface;
        else
            route["auto_detect_interface"] = true;
        return config.ToJsonString(Indented) + "\n";
    }

    private static readonly Profile PlaceholderProfile = new()
    {
        Name = "placeholder",
        Protocol = Protocol.Vless,
        Address = "127.0.0.1",
        Port = 1,
        Credential = new Security.Secret("00000000-0000-0000-0000-000000000000"),
    };

    private sealed class Context(SingBoxInput input, AppSettings settings)
    {
        public SingBoxInput Input { get; } = input;
        public AppSettings S { get; } = settings;
        public bool Tun => S.Connection.Mode == CaptureMode.Tun;
        public SortedSet<string> RuleSetTags { get; } = new(StringComparer.Ordinal);

        /// <summary>Правки гео-баз (ADR-039), уже очищенные: только известные наборы и проверенные записи.</summary>
        public Dictionary<string, GeoListEdit> Edits { get; } = GeoEdits.Sanitize(settings.Routing.GeoEdits).ToDictionary(e => e.Tag, StringComparer.Ordinal);

        /// <summary>Встроенные наборы своих списков: тег → записи.</summary>
        public Dictionary<string, IReadOnlyList<GeoEntry>> InlineSets { get; } = new(StringComparer.Ordinal);
        public Dictionary<Guid, string> ServerTags { get; } = [];

        public string TagFor(Profile p)
        {
            if (!ServerTags.TryGetValue(p.Id, out var tag))
            {
                tag = ServerTag(p.Id);
                ServerTags[p.Id] = tag;
            }

            return tag;
        }

        public Profile? TryFindProfile(Guid id) =>
            Input.Profiles.FirstOrDefault(p => p.Id == id) ?? (Input.Active.Id == id ? Input.Active : null);

        public Profile FindProfile(Guid id) =>
            Input.Profiles.FirstOrDefault(p => p.Id == id) ?? (Input.Active.Id == id
                ? Input.Active
                : throw new UnsupportedProfileException("Правило или цепочка ссылается на удалённый сервер."));
    }

    // ---------------- DNS ----------------

    private static JsonObject BuildDns(Context ctx)
    {
        var s = ctx.S;
        var servers = new JsonArray(
            DnsServer("remote", s.Dns.RemoteDns, detour: ProxyTag),
            DnsServer("local", s.Dns.LocalDns, detour: null));

        var rules = new JsonArray();
        var hosts = ParseHosts(s.Dns.Hosts);
        if (hosts.Count > 0)
        {
            var predefined = new JsonObject();
            foreach (var (domain, ip) in hosts)
                predefined[domain] = ip;
            servers.Push(new JsonObject { ["type"] = "hosts", ["tag"] = "hosts", ["predefined"] = predefined });
            rules.Push(new JsonObject { ["domain"] = StrArray(hosts.Select(h => h.Domain)), ["server"] = "hosts" });
        }

        // Адреса серверов, которые обслуживает Xray (гибрид), в режиме TUN (ADR-079). Xray узнаёт адрес сервера
        // через DNS Windows, а он перехвачен Тропой: без этого правила домен сервера спрашивался у удалённого DNS
        // через сервер, то есть через тот же Xray, — по кругу, и VLESS через Xray не работал совсем. С полным
        // FakeIP домен получал условный адрес, поэтому «работало только с FakeIP» (luwr). Ядро sing-box своим
        // серверам и так спрашивает локальный DNS (domain_resolver).
        if (ctx.Tun && s.Dns.DnsHijack && ctx.Input.XrayPorts.Count > 0)
        {
            var xrayHosts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddHost(Profile p, int depth)
            {
                if (!System.Net.IPAddress.TryParse(p.Address.Trim('[', ']'), out _) && p.Address.Length > 0)
                    xrayHosts.Add(p.Address);
                if (depth < 8 && p.ChainVia is { } via && ctx.TryFindProfile(via) is { } hop)
                    AddHost(hop, depth + 1);
            }

            foreach (var id in ctx.Input.XrayPorts.Keys)
            {
                if (ctx.TryFindProfile(id) is { } p)
                    AddHost(p, 0);
            }

            if (xrayHosts.Count > 0)
                rules.Push(new JsonObject { ["domain"] = StrArray(xrayHosts), ["server"] = "local" });
        }

        // Игры на автонастройке (ADR-065): их домены и серверы Xbox/Teredo получают настоящие адреса,
        // а не FakeIP — проверка региона, подбор игроков и квалификация Teredo с условными адресами не проходят.
        var gameDomains = GameDefaults.RealDnsDomains(s.Games);
        if (gameDomains.Count > 0)
            rules.Push(new JsonObject { ["domain_suffix"] = StrArray(gameDomains), ["server"] = "local" });

        // FakeIP только для заблокированного (ADR-077). Голос Discord (UDP без имени) и QUIC браузеров приходят
        // в ядро без домена, и правила по спискам доменов к ним не применяются: при «Только заблокированное» они
        // уходили напрямую и не работали. Условный адрес несёт домен — правило «заблокированное → сервер»
        // срабатывает. Остальные домены получают настоящие адреса, поэтому Steam, обновления Windows и прочее,
        // из-за чего FakeIP выключен по умолчанию (ADR-073), не задеты. Правило раньше локального DNS:
        // заблокированный домен в зоне .ru у DNS провайдера могли бы и подменить.
        var fakeipBlocked = !s.Dns.Fakeip && s.Dns.FakeipBlocked;
        if (fakeipBlocked)
        {
            var blockedDomains = RuleSets.Blocked.Where(t => !RuleSets.IsIpSet(t)).Append(RuleSets.GeositeAiNonCn);
            var fake = SetsMatch(ctx, blockedDomains);
            if (fake["type"] is null)
                fake["query_type"] = StrArray(["A", "AAAA"]);
            else
                fake = Logical("and", fake, new JsonObject { ["query_type"] = StrArray(["A", "AAAA"]) });
            fake["server"] = "fake";
            fake["rewrite_ttl"] = 1;
            rules.Push(fake);
        }

        // Домены, которые спрашиваем у локального DNS, почти всегда идут напрямую — через физический
        // адаптер. Без блокировки IPv6 им приходили настоящие IPv6-адреса; Windows видит IPv6 на
        // адаптере Тропы и выбирает их, а у провайдера IPv6 часто нет — «сеть недоступна», yandex.ru
        // не открывается (журнал разработчика, 2026-11-23). Им — только IPv4: он работает у всех.
        // `strategy` в правиле DNS устарел в sing-box 1.14, поэтому AAAA отвечаем пустым NOERROR
        // отдельным правилом перед основным — программа сама берёт A-запись.
        void LocalIpv4Only(Func<JsonObject> match)
        {
            var aaaa = match();
            if (aaaa["type"] is null)
                aaaa["query_type"] = StrArray(["AAAA"]);
            else // логическое правило (правки гео-баз): тип запроса — отдельным условием
                aaaa = Logical("and", aaaa, new JsonObject { ["query_type"] = StrArray(["AAAA"]) });
            aaaa["action"] = "predefined";
            aaaa["rcode"] = "NOERROR";
            rules.Push(aaaa);
            rules.Push(With(match(), "server", "local"));
        }

        switch (s.Dns.LocalDnsRule)
        {
            case LocalDnsRule.Russian:
                LocalIpv4Only(() => SetsMatch(ctx, [.. RuleSets.RussianDirect, RuleSets.GeositeCategoryRu]));
                LocalIpv4Only(() => new JsonObject { ["domain_suffix"] = StrArray(["ru", "su", "xn--p1ai"]) });
                break;
            case LocalDnsRule.DirectRules:
                // Локальный DNS — только там, где эти сайты и так идут напрямую (ADR-072).
                if (s.Routing.Preset == RoutePreset.ExceptRu)
                    LocalIpv4Only(() => SetsMatch(ctx, RuleSets.RussianDirect));
                break;
            case LocalDnsRule.None:
                break;
        }

        if (s.Dns.Fakeip)
        {
            // ADR-073, как фильтр FakeIP в v2rayN: программы, которые держат адреса часами (Steam, лаунчеры,
            // обновления Windows, проверка сети), получают настоящие адреса — иначе после переподключения
            // они стучатся в забытый условный адрес («missing fakeip record», «серверы с данными недоступны»).
            LocalIpv4Only(() => new JsonObject { ["domain_suffix"] = StrArray(FakeipExclusions.DomainSuffixes) });
        }

        if (s.Dns.Fakeip || fakeipBlocked)
        {
            servers.Push(new JsonObject
            {
                ["type"] = "fakeip",
                ["tag"] = "fake",
                ["inet4_range"] = "198.18.0.0/15",
                ["inet6_range"] = "fc00::/18",
            });
            // TTL 1 с: Windows не держит условный адрес в своём кэше дольше, чем нужно (как rewrite_ttl в v2rayN).
            // Только для заблокированного правило «→ fake» уже стоит выше, общего здесь нет.
            if (s.Dns.Fakeip)
                rules.Push(new JsonObject { ["query_type"] = StrArray(["A", "AAAA"]), ["server"] = "fake", ["rewrite_ttl"] = 1 });
        }

        // Запасные удалённые DNS (ADR-078), как в v2rayN: не ответил свой за 4 с — спрашиваем следующий. Все — через
        // сервер. «evaluate» не завершает разбор правил: нет ответа — идём дальше, есть — «respond» его отдаёт.
        var remoteTags = new List<string> { "remote" };
        var primaryHost = DnsHost(s.Dns.RemoteDns);
        foreach (var fallback in RemoteDnsFallbacks.Where(f => !string.Equals(DnsHost(f), primaryHost, StringComparison.OrdinalIgnoreCase)))
        {
            var tag = "remote-" + (remoteTags.Count + 1).ToString(CultureInfo.InvariantCulture);
            servers.Push(DnsServer(tag, fallback, detour: ProxyTag));
            remoteTags.Add(tag);
        }

        for (var i = 0; i < remoteTags.Count - 1; i++)
        {
            rules.Push(new JsonObject
            {
                ["action"] = "evaluate",
                ["server"] = remoteTags[i],
                ["tag"] = remoteTags[i],
                ["timeout"] = i == 0 ? "4s" : "3s",
            });
            rules.Push(new JsonObject { ["match_response"] = remoteTags[i], ["action"] = "respond" });
        }

        var dns = new JsonObject
        {
            ["servers"] = servers,
            ["rules"] = rules,
            ["final"] = remoteTags[^1],
        };
        if (s.General.Ipv6Block || !ctx.Input.HostIpv6)
            dns["strategy"] = "ipv4_only";
        if (!s.Dns.DnsCache)
            dns["disable_cache"] = true;
        return dns;
    }

    /// <summary>Запасные удалённые DNS по порядку (ADR-078): Google по DoH и Quad9 по DoT — оба по IP, без своего DNS.</summary>
    internal static readonly string[] RemoteDnsFallbacks = ["https://8.8.8.8/dns-query", "tls://9.9.9.9"];

    /// <summary>Адрес DNS-сервера без схемы и порта: «https://1.1.1.1/dns-query» → «1.1.1.1».</summary>
    private static string DnsHost(string address)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
            return uri.Host.Trim('[', ']');
        var host = address.Trim();
        var colon = host.LastIndexOf(':');
        return colon > 0 && !host.Contains("::", StringComparison.Ordinal) ? host[..colon] : host;
    }

    /// <summary>«https://1.1.1.1/dns-query», «tls://8.8.8.8», «77.88.8.8», «77.88.8.8:53».</summary>
    internal static JsonObject DnsServer(string tag, string address, string? detour)
    {
        JsonObject server;
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "tls" or "quic" or "h3")
        {
            server = new JsonObject { ["type"] = uri.Scheme, ["tag"] = tag, ["server"] = uri.IdnHost };
            if (!uri.IsDefaultPort && uri.Port > 0)
                server["server_port"] = uri.Port;
            if (uri.Scheme is "https" or "h3" && uri.AbsolutePath is not ("/" or "/dns-query"))
                server["path"] = uri.AbsolutePath;
            if (System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out _) is false)
                server["domain_resolver"] = "local";
        }
        else
        {
            var hostPort = address.Trim();
            int? port = null;
            var colon = hostPort.LastIndexOf(':');
            if (colon > 0 && !hostPort.Contains("::", StringComparison.Ordinal)
                && int.TryParse(hostPort[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p))
            {
                port = p;
                hostPort = hostPort[..colon];
            }

            if (!System.Net.IPAddress.TryParse(hostPort, out _))
                throw new UnsupportedProfileException($"DNS-сервер «{address}» должен быть IP-адресом или https://, tls://-адресом.");
            server = new JsonObject { ["type"] = "udp", ["tag"] = tag, ["server"] = hostPort };
            if (port is { } pp && pp != 53)
                server["server_port"] = pp;
        }

        if (detour is not null)
            server["detour"] = detour;
        return server;
    }

    internal static List<(string Domain, string Ip)> ParseHosts(string text)
    {
        var result = new List<(string, string)>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var parts = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
                continue;
            // Принимаем и «домен IP», и привычный порядок hosts-файла «IP домен».
            var (a, b) = (parts[0], parts[1]);
            if (System.Net.IPAddress.TryParse(a, out _))
                (a, b) = (b, a);
            if (System.Net.IPAddress.TryParse(b, out var ip) && a.Length <= 253)
                result.Add((a.ToLowerInvariant(), ip.ToString()));
        }

        return result;
    }

    // ---------------- Inbounds ----------------

    private static JsonArray BuildInbounds(Context ctx)
    {
        var s = ctx.S;
        var inbounds = new JsonArray();
        if (ctx.Tun)
        {
            var tun = new JsonObject
            {
                ["type"] = "tun",
                ["tag"] = TunInboundTag,
                // Постоянное имя: при перезапуске ядра Windows переиспользует тот же адаптер, а не
                // заводит рядом «tun1», и Тропа узнаёт свой адаптер даже до того, как ему выдан адрес.
                ["interface_name"] = Diagnostics.Diagnosis.OwnTunName,
                ["address"] = StrArray(Diagnostics.Diagnosis.OwnTunCidrs),
                ["mtu"] = s.Connection.Mtu,
                ["auto_route"] = true,
                ["strict_route"] = s.Connection.StrictRoute,
                ["stack"] = s.Connection.TunStack switch
                {
                    TunStackKind.Gvisor => "gvisor",
                    TunStackKind.System => "system",
                    _ => "mixed",
                },
            };
            if (s.Connection.LanBypass)
            {
                tun["route_exclude_address"] = StrArray(
                    ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "fc00::/7", "fe80::/10"]);
            }

            inbounds.Push(tun);
        }

        // Локальный порт слушает только 127.0.0.1. Для сети — отдельный порт, всегда с паролем (ADR-013).
        var mixed = new JsonObject
        {
            ["type"] = "mixed",
            ["tag"] = MixedInboundTag,
            ["listen"] = "127.0.0.1",
            ["listen_port"] = s.Connection.SocksPort,
        };
        if (s.General.LocalPass)
            mixed["users"] = Users(ctx);
        inbounds.Push(mixed);

        if (s.Connection.LanAllow)
        {
            inbounds.Push(new JsonObject
            {
                ["type"] = "mixed",
                ["tag"] = LanInboundTag,
                ["listen"] = "0.0.0.0",
                ["listen_port"] = s.Connection.LanPort,
                ["users"] = Users(ctx),
            });
        }

        if (ctx.Input.ExitProbePort is { } probePort)
        {
            inbounds.Push(new JsonObject
            {
                ["type"] = "mixed",
                ["tag"] = ExitProbeInboundTag,
                ["listen"] = "127.0.0.1",
                ["listen_port"] = probePort,
                ["users"] = Users(ctx),
            });
        }

        if (HasStandby(ctx) && ctx.Input.FailoverProbes is { } probes)
        {
            foreach (var (tag, port) in new[] { (ProbeMainInboundTag, probes.Main), (ProbeStandbyInboundTag, probes.Standby), (ProbeDirectInboundTag, probes.Direct) })
            {
                inbounds.Push(new JsonObject
                {
                    ["type"] = "mixed",
                    ["tag"] = tag,
                    ["listen"] = "127.0.0.1",
                    ["listen_port"] = port,
                    ["users"] = Users(ctx),
                });
            }
        }

        return inbounds;
    }

    private static bool HasStandby(Context ctx) => ctx.Input.Standby is { } sb && sb.Id != ctx.Input.Active.Id;

    private static JsonArray Users(Context ctx)
    {
        var auth = ctx.Input.LocalAuth ?? throw new ArgumentException("Для порта с паролем не переданы логин и пароль.", nameof(ctx));
        return new JsonArray(new JsonObject { ["username"] = auth.Username, ["password"] = auth.Password });
    }

    // ---------------- Outbounds ----------------

    private static JsonArray BuildOutbounds(Context ctx)
    {
        var s = ctx.S;
        var outbounds = new JsonArray();
        var added = new HashSet<Guid>();

        void AddServer(Profile p)
        {
            if (!added.Add(p.Id))
                return;
            if (p.ChainVia is { } via)
                AddServer(ctx.FindProfile(via));
            outbounds.Push(Outbound(ctx, p, ctx.TagFor(p)));
        }

        // Выбранный сервер: авто-выбора нет, балансировкой занимается провайдер на своей стороне (ADR-047).
        var active = ctx.Input.Active;
        if (HasStandby(ctx))
        {
            var standby = ctx.Input.Standby!;
            // Резерв (ADR-075): оба сервера под своими тегами, «proxy» — группа, которую переключает Тропа.
            // interrupt_exist_connections: соединения через сервер, с которого ушли, рвутся сразу — иначе программы
            // минутами ждут ответа от сервера, который уже не ответит.
            AddServer(active);
            AddServer(standby);
            var a = ctx.TagFor(active);
            var b = ctx.TagFor(standby);
            outbounds.Insert(0, new JsonObject
            {
                ["type"] = "selector",
                ["tag"] = ProxyTag,
                ["outbounds"] = StrArray([a, b]),
                ["default"] = ctx.Input.StartOnStandby ? b : a,
                ["interrupt_exist_connections"] = true,
            });
        }
        else
        {
            if (active.ChainVia is { } via)
                AddServer(ctx.FindProfile(via));
            added.Add(active.Id);
            ctx.ServerTags[active.Id] = ProxyTag;
            outbounds.Insert(0, Outbound(ctx, active, ProxyTag));
        }

        // Серверы, на которые ссылаются правила и списки «через конкретный сервер» (ADR-067).
        // Удалённый сервер не ломает подключение: такой пункт идёт через выбранный (Route).
        foreach (var id in RouteBook.ServerIds(s.Routing))
        {
            if (ctx.TryFindProfile(id) is { } p)
                AddServer(p);
        }

        outbounds.Push(new JsonObject { ["type"] = "direct", ["tag"] = DirectTag });
        return outbounds;
    }

    /// <summary>SOCKS-выход в локальный Xray (гибрид: sing-box — фронт, Xray — протокол).</summary>
    private static JsonObject XraySocks(Context ctx, string tag, int port)
    {
        var auth = ctx.Input.XrayAuth ?? throw new ArgumentException("Для Xray не переданы логин и пароль.", nameof(ctx));
        return new JsonObject
        {
            ["type"] = "socks",
            ["tag"] = tag,
            ["server"] = "127.0.0.1",
            ["server_port"] = port,
            ["version"] = "5",
            ["username"] = auth.Username,
            ["password"] = auth.Password,
        };
    }

    private static JsonObject Outbound(Context ctx, Profile p, string tag)
    {
        var issues = ProfileCompat.Issues(p);
        if (issues.Count > 0)
            throw new UnsupportedProfileException($"Сервер «{p.Name}» нельзя запустить: {string.Join(" ", issues)}");
        if (ctx.Input.XrayPorts.TryGetValue(p.Id, out var xrayPort))
            return XraySocks(ctx, tag, xrayPort);
        if (p.Transport.Type == TransportType.Xhttp)
            throw new UnsupportedProfileException($"Сервер «{p.Name}» использует XHTTP: для него нужно ядро Xray.");

        var ob = new JsonObject
        {
            ["type"] = p.Protocol switch
            {
                Protocol.Vless => "vless",
                Protocol.Vmess => "vmess",
                Protocol.Trojan => "trojan",
                Protocol.Shadowsocks => "shadowsocks",
                Protocol.Hysteria2 => "hysteria2",
                _ => throw new UnsupportedProfileException("Неизвестный протокол."),
            },
            ["tag"] = tag,
            ["server"] = p.Address,
            ["server_port"] = p.Port,
        };

        switch (p.Protocol)
        {
            case Protocol.Vless:
                ob["uuid"] = p.Credential.Reveal();
                if (p.Flow == VlessFlow.XtlsRprxVision)
                    ob["flow"] = "xtls-rprx-vision";
                ob["packet_encoding"] = "xudp";
                break;
            case Protocol.Vmess:
                ob["uuid"] = p.Credential.Reveal();
                ob["security"] = p.VmessCipher;
                ob["alter_id"] = 0;
                ob["packet_encoding"] = "xudp";
                break;
            case Protocol.Trojan:
                ob["password"] = p.Credential.Reveal();
                break;
            case Protocol.Shadowsocks:
                ob["method"] = p.SsMethod;
                ob["password"] = p.Credential.Reveal();
                break;
            case Protocol.Hysteria2:
                ob["password"] = p.Credential.Reveal();
                if (p.Obfs is { } obfs)
                    ob["obfs"] = new JsonObject { ["type"] = "salamander", ["password"] = obfs.Reveal() };
                // С полосой ядро включает Brutal: он не сбрасывает скорость на потерях трансграничного плеча.
                // Без неё — BBR, и на том же канале выходит ~10 Мбит/с вместо ~150.
                var (up, down) = ctx.S.Dpi.Hy2Bandwidth(p);
                if (up > 0 && down > 0)
                {
                    ob["up_mbps"] = up;
                    ob["down_mbps"] = down;
                }
                break;
        }

        if (Tls(ctx, p) is { } tls)
            ob["tls"] = tls;
        if (Transport(p) is { } transport)
            ob["transport"] = transport;
        if (p.ChainVia is { } via)
            ob["detour"] = ctx.TagFor(ctx.FindProfile(via));
        // Mux не для Vision, XHTTP и QUIC (Hysteria2): там он несовместим или уже встроен.
        if (ctx.S.Dpi.Mux && p.Flow != VlessFlow.XtlsRprxVision && p.Protocol != Protocol.Hysteria2)
        {
            ob["multiplex"] = new JsonObject
            {
                ["enabled"] = true,
                ["protocol"] = "h2mux",
                ["max_streams"] = ctx.S.Dpi.MuxConc,
            };
        }

        return ob;
    }

    private static JsonObject? Tls(Context ctx, Profile p)
    {
        var sec = p.Security;
        if (sec.Type == SecurityType.None)
            return null;

        var tls = new JsonObject
        {
            ["enabled"] = true,
            ["server_name"] = sec.Sni ?? p.Address,
        };
        if (sec.AllowInsecure)
            tls["insecure"] = true;
        if (sec.Alpn is { } alpn)
            tls["alpn"] = StrArray(alpn.Split(','));
        // uTLS — подделка TLS поверх TCP; у QUIC (Hysteria2) его нет.
        if (p.Protocol != Protocol.Hysteria2)
        {
            tls["utls"] = new JsonObject
            {
                ["enabled"] = true,
                ["fingerprint"] = sec.Fingerprint ?? ctx.S.Dpi.Utls,
            };
        }
        // Фрагментация соединения до сервера (ADR-055): TLS-рукопожатие кусками и несколькими TLS-записями.
        if (ctx.S.Dpi.ServerFragment && p.Protocol != Protocol.Hysteria2)
        {
            tls["fragment"] = true;
            tls["record_fragment"] = true;
        }
        if (sec.Type == SecurityType.Reality)
        {
            var r = sec.Reality!;
            tls["reality"] = new JsonObject
            {
                ["enabled"] = true,
                ["public_key"] = r.PublicKey,
                ["short_id"] = r.ShortId,
            };
        }

        return tls;
    }

    private static JsonObject? Transport(Profile p)
    {
        var t = p.Transport;
        switch (t.Type)
        {
            case TransportType.Tcp:
                return null;
            case TransportType.Ws:
                var ws = new JsonObject { ["type"] = "ws" };
                var (path, earlyData) = SplitEarlyData(t.Path ?? "/");
                ws["path"] = path;
                if (t.Host is { } host)
                    ws["headers"] = new JsonObject { ["Host"] = host };
                if (earlyData > 0)
                {
                    ws["max_early_data"] = earlyData;
                    ws["early_data_header_name"] = "Sec-WebSocket-Protocol";
                }

                return ws;
            case TransportType.HttpUpgrade:
                var hu = new JsonObject { ["type"] = "httpupgrade", ["path"] = t.Path ?? "/" };
                if (t.Host is { } huHost)
                    hu["host"] = huHost;
                return hu;
            case TransportType.Grpc:
                var grpc = new JsonObject { ["type"] = "grpc" };
                if (t.ServiceName is { } svc)
                    grpc["service_name"] = svc;
                return grpc;
            default:
                throw new UnsupportedProfileException("Транспорт не поддерживается ядром sing-box.");
        }
    }

    /// <summary>«/ws?ed=2048» → путь «/ws» и ранние данные 2048 байт (формат Xray-ссылок).</summary>
    internal static (string Path, int EarlyData) SplitEarlyData(string path)
    {
        var q = path.IndexOf('?', StringComparison.Ordinal);
        if (q < 0)
            return (path, 0);
        var rest = new List<string>();
        var ed = 0;
        foreach (var part in path[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("ed=", StringComparison.Ordinal)
                && int.TryParse(part[3..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 0 and <= 65536)
                ed = n;
            else
                rest.Add(part);
        }

        var basePath = path[..q];
        return (rest.Count == 0 ? basePath : basePath + "?" + string.Join('&', rest), ed);
    }

    // ---------------- Route ----------------

    private static JsonObject BuildRoute(Context ctx)
    {
        var s = ctx.S;
        var rules = new JsonArray();

        // Проверка страны выхода — первым правилом: маршрут «только заблокированное» отправил бы её напрямую.
        if (ctx.Input.ExitProbePort is not null)
            rules.Push(new JsonObject { ["inbound"] = StrArray([ExitProbeInboundTag]), ["action"] = "route", ["outbound"] = ProxyTag });

        // Проверки резерва (ADR-075) — тоже первыми: каждая идёт строго через свой выход.
        if (HasStandby(ctx) && ctx.Input.FailoverProbes is not null)
        {
            rules.Push(new JsonObject { ["inbound"] = StrArray([ProbeMainInboundTag]), ["action"] = "route", ["outbound"] = ctx.TagFor(ctx.Input.Active) });
            rules.Push(new JsonObject { ["inbound"] = StrArray([ProbeStandbyInboundTag]), ["action"] = "route", ["outbound"] = ctx.TagFor(ctx.Input.Standby!) });
            rules.Push(new JsonObject { ["inbound"] = StrArray([ProbeDirectInboundTag]), ["action"] = "route", ["outbound"] = DirectTag });
        }

        if (s.Dns.Sniffing)
        {
            var sniffers = new List<string>();
            if (s.Expert.SniffHttp)
                sniffers.Add("http");
            if (s.Expert.SniffTls)
                sniffers.Add("tls");
            if (s.Expert.SniffQuic)
                sniffers.Add("quic");
            var sniff = new JsonObject { ["action"] = "sniff" };
            if (sniffers.Count > 0)
                sniff["sniffer"] = StrArray(sniffers);
            rules.Push(sniff);
        }

        if (s.Dns.DnsHijack)
            rules.Push(new JsonObject { ["protocol"] = "dns", ["action"] = "hijack-dns" });

        // Трафик самого Xray (гибрид) в режиме TUN попадает в туннель — отпускаем его напрямую,
        // иначе соединения Xray к серверу ушли бы обратно в sing-box по кругу.
        var xrayLoopRule = ctx.Tun && ctx.Input.XrayPath is not null && ctx.Input.XrayPorts.Count > 0;
        if (xrayLoopRule)
            rules.Push(new JsonObject { ["process_path"] = StrArray([ctx.Input.XrayPath!]), ["action"] = "route", ["outbound"] = DirectTag });

        if (s.General.Ipv6Block)
            rules.Push(new JsonObject { ["ip_version"] = 6, ["action"] = "reject" });

        // Игры на автонастройке (ADR-065) — раньше блокировки QUIC и правил пользователя: вкладка «Игры»
        // главнее. Teredo (служба Windows, UDP 3544) — всегда напрямую: через сервер он не квалифицируется.
        if (ctx.Tun)
        {
            foreach (var game in s.Games.AutoGames)
            {
                var rule = new Rule { Match = new RuleMatch { Processes = [game.Exe] }, Tcp = game.Tcp, Udp = game.Udp };
                foreach (var expanded in ExpandRule(ctx, rule))
                    rules.Push(expanded);
            }

            if (s.Games.AnyAutoNeedsTeredo)
                rules.Push(new JsonObject { ["network"] = "udp", ["port"] = GameDefaults.TeredoPort, ["outbound"] = DirectTag });
        }

        if (s.Routing.BlockQuic)
            rules.Push(new JsonObject { ["network"] = "udp", ["port"] = 443, ["action"] = "reject" });

        rules.Push(new JsonObject { ["ip_is_private"] = true, ["outbound"] = DirectTag });

        // Жёсткого правила «госуслуги и банки всегда напрямую» больше нет (ADR-072): маршрут делает
        // ровно то, что в нём написано. В «Всё, кроме российского» эти наборы — часть российского.

        // «Только заблокированное» и свой маршрут «только пункты» (ADR-067): не подошло ни одно правило — напрямую.
        var final = s.Routing.Preset is RoutePreset.BlockedOnly or RoutePreset.ItemsOnly ? DirectTag : ProxyTag;

        // Соединение по домену (FakeIP, прокси Windows, определение домена) несёт только имя, и
        // правила по IP-спискам без адреса не срабатывают никогда. Перед ними ядро узнаёт адрес;
        // имя для сервера при этом сохраняется. Если иначе трафик ушёл бы на сервер — спрашиваем
        // удалённый DNS через сервер, чтобы провайдер не видел, куда вы ходите.
        var resolved = false;
        void Resolve()
        {
            if (resolved)
                return;
            resolved = true;
            rules.Push(new JsonObject { ["action"] = "resolve", ["server"] = final == ProxyTag ? "remote" : "local" });
        }

        foreach (var rule in s.Routing.Rules.Where(r => r.Enabled && !r.Match.IsEmpty))
        {
            if (rule.Match.HasProcessCondition && !ctx.Tun)
                continue; // правила по процессам работают только в TUN (CompatRules: appRules)
            if (rule.Match.HasIpCondition)
                Resolve();
            foreach (var expanded in ExpandRule(ctx, rule))
                rules.Push(expanded);
        }

        // Свои списки (ADR-040): сначала домены всех списков, затем resolve и сети — как у правил пресета.
        var custom = GeoEdits.SanitizeCustom(s.Routing.CustomLists).Where(l => !l.Disabled && l.Entries.Count > 0).ToList();
        foreach (var ipPart in new[] { false, true })
        {
            foreach (var list in custom)
            {
                var entries = list.Entries.Where(e => (e.Kind == GeoEntryKind.Cidr) == ipPart).ToList();
                if (entries.Count == 0)
                    continue;
                if (ipPart)
                    Resolve();
                var tag = GeoEdits.CustomTag(list, ipPart);
                ctx.RuleSetTags.Add(tag);
                ctx.InlineSets[tag] = entries;
                var action = list.Action == RuleActionKind.Proxy && list.ServerId is { } sid ? new RuleAction(RuleActionKind.Server, sid) : new RuleAction(list.Action);
                rules.Push(Route(ctx, new JsonObject { ["rule_set"] = StrArray([tag]) }, action));
            }
        }

        if (!s.Routing.UdpProxy)
            rules.Push(Route(ctx, new JsonObject { ["network"] = "udp" }, RuleAction.Direct));

        AddServerRoute(ctx, rules, Resolve);

        // Нет IPv6 у провайдера (ADR-074), а IPv6 не заблокирован: DNS уже отвечает только IPv4, но программы со
        // своим DNS (браузеры с DoH) всё равно идут на IPv6-адреса — у адаптера Тропы IPv6 есть. Всё, что не подошло
        // ни одному пункту и ушло бы напрямую, сразу отклоняем: программа переходит на IPv4, а ядро не засыпает журнал
        // «сеть недоступна» (журнал 2026-12-04, ADR-076). Через сервер IPv6 по-прежнему можно.
        if (final == DirectTag && !ctx.Input.HostIpv6 && !s.General.Ipv6Block)
            rules.Push(new JsonObject { ["ip_version"] = 6, ["action"] = "reject" });

        var route = new JsonObject
        {
            ["rule_set"] = BuildRuleSets(ctx),
            ["rules"] = rules,
            ["final"] = final,
            ["default_domain_resolver"] = "local",
        };
        if (ctx.Tun && xrayLoopRule)
            route["find_process"] = true;
        if (ctx.Tun)
        {
            route["auto_detect_interface"] = true;
            if (s.Routing.Rules.Any(r => r.Enabled && r.Match.HasProcessCondition) || s.Games.AutoGames.Any())
                route["find_process"] = true;
        }

        return route;
    }

    /// <summary>
    /// Правила пресета маршрута при подключении к серверу. Сначала все правила по доменам, затем
    /// <paramref name="resolve"/> и правила по IP-спискам (заблокированные адреса, российские сети).
    /// </summary>
    private static void AddServerRoute(Context ctx, JsonArray rules, Action resolve)
    {
        var s = ctx.S;
        if (s.Routing.Preset is RoutePreset.ExceptRu or RoutePreset.BlockedOnly)
        {
            // ИИ-сервисы закрыты для России их владельцами с их стороны — только через сервер.
            AddRuleSetRule(ctx, rules, RuleSets.GeositeAiNonCn, RuleAction.Proxy);
        }

        void Blocked(bool ipPart)
        {
            foreach (var tag in RuleSets.Blocked.Where(t => RuleSets.IsIpSet(t) == ipPart))
                AddRuleSetRule(ctx, rules, tag, RuleAction.Proxy);
        }

        switch (s.Routing.Preset)
        {
            case RoutePreset.ExceptRu:
                // Заблокированное — через сервер, даже если это .ru; остальное российское — напрямую.
                Blocked(ipPart: false);
                rules.Push(Route(ctx, SetsMatch(ctx, RuleSets.RussianDirect), RuleAction.Direct));
                AddRuleSetRule(ctx, rules, RuleSets.GeositeCategoryRu, RuleAction.Direct);
                rules.Push(Route(ctx, new JsonObject { ["domain_suffix"] = StrArray(["ru", "su", "xn--p1ai"]) }, RuleAction.Direct));
                resolve();
                Blocked(ipPart: true);
                AddRuleSetRule(ctx, rules, RuleSets.GeoipRu, RuleAction.Direct);
                break;
            case RoutePreset.BlockedOnly:
                Blocked(ipPart: false);
                resolve();
                Blocked(ipPart: true);
                break;
        }
    }

    private static void AddRuleSetRule(Context ctx, JsonArray rules, string tag, RuleAction action) =>
        rules.Push(Route(ctx, SetsMatch(ctx, [tag]), action));

    private const string AddedSuffix = "+added";
    private const string RemovedSuffix = "+removed";

    /// <summary>
    /// Условие «адрес из этих наборов» с правками пользователя (ADR-039). Добавленное — отдельный
    /// встроенный набор рядом с файлом; убранное — «файл И НЕ убранное» логическим правилом.
    /// Без убранного получается обычное <c>{"rule_set": [...]}</c>.
    /// </summary>
    private static JsonObject SetsMatch(Context ctx, IEnumerable<string> tags)
    {
        var plain = new List<string>();
        var trimmed = new List<JsonObject>();
        foreach (var tag in tags)
        {
            ctx.RuleSetTags.Add(tag);
            ctx.Edits.TryGetValue(tag, out var edit);
            if (edit is { Removed.Count: > 0 })
            {
                ctx.RuleSetTags.Add(tag + RemovedSuffix);
                trimmed.Add(Logical("and",
                    new JsonObject { ["rule_set"] = StrArray([tag]) },
                    new JsonObject { ["rule_set"] = StrArray([tag + RemovedSuffix]), ["invert"] = true }));
            }
            else
            {
                plain.Add(tag);
            }

            if (edit is { Added.Count: > 0 })
            {
                ctx.RuleSetTags.Add(tag + AddedSuffix);
                plain.Add(tag + AddedSuffix);
            }
        }

        if (trimmed.Count == 0)
            return new JsonObject { ["rule_set"] = StrArray(plain) };
        if (plain.Count > 0)
            trimmed.Insert(0, new JsonObject { ["rule_set"] = StrArray(plain) });
        return trimmed.Count == 1 ? trimmed[0] : Logical("or", [.. trimmed]);
    }

    private static JsonObject Logical(string mode, params JsonObject[] rules) => new()
    {
        ["type"] = "logical",
        ["mode"] = mode,
        ["rules"] = new JsonArray(rules),
    };

    private static JsonObject With(JsonObject o, string key, string value)
    {
        o[key] = value;
        return o;
    }

    private static bool IsEditTag(string tag) =>
        tag.EndsWith(AddedSuffix, StringComparison.Ordinal) || tag.EndsWith(RemovedSuffix, StringComparison.Ordinal);

    /// <summary>Встроенный набор с добавленными или убранными записями.</summary>
    private static JsonObject EditRuleSet(Context ctx, string tag)
    {
        var plus = tag.LastIndexOf('+');
        var edit = ctx.Edits[tag[..plus]];
        return InlineSet(tag, tag.EndsWith(AddedSuffix, StringComparison.Ordinal) ? edit.Added : edit.Removed);
    }

    /// <summary>Встроенный набор правил из записей гео-базы: одно правило, поля по видам записей.</summary>
    private static JsonObject InlineSet(string tag, IReadOnlyList<GeoEntry> entries)
    {
        var rule = new JsonObject();
        foreach (var (kind, key) in new[]
        {
            (GeoEntryKind.Cidr, "ip_cidr"), (GeoEntryKind.Domain, "domain"), (GeoEntryKind.Suffix, "domain_suffix"),
            (GeoEntryKind.Keyword, "domain_keyword"), (GeoEntryKind.Regex, "domain_regex"),
        })
        {
            var values = entries.Where(e => e.Kind == kind).Select(e => e.Value).ToList();
            if (values.Count > 0)
                rule[key] = StrArray(values);
        }

        return new JsonObject { ["type"] = "inline", ["tag"] = tag, ["rules"] = new JsonArray(rule) };
    }

    /// <summary>Раскрывает правило в одно (одинаковые действия) или два (TCP и UDP отдельно) правила ядра.</summary>
    private static IEnumerable<JsonObject> ExpandRule(Context ctx, Rule rule)
    {
        if (rule.Tcp == rule.Udp)
        {
            yield return Route(ctx, MatchFields(ctx, rule.Match, network: null), rule.Tcp);
            yield break;
        }

        yield return Route(ctx, MatchFields(ctx, rule.Match, "tcp"), rule.Tcp);
        yield return Route(ctx, MatchFields(ctx, rule.Match, "udp"), rule.Udp);
    }

    /// <summary>
    /// Имена и пути программ — без учёта регистра, как в Windows. process_name и process_path в sing-box
    /// сравнивают строку точно: правило «discord» (→ «discord.exe») никогда не совпадало с «Discord.exe»
    /// (журнал разработчика, 2026-10-30). Имя — последний элемент пути, путь — целиком.
    /// </summary>
    internal static List<string> ProcessRegexes(IReadOnlyList<string> names, IReadOnlyList<string> paths) =>
        [.. names.Select(n => @"(?i)(^|[\\/])" + GoRegexEscape(n) + "$"), .. paths.Select(p => "(?i)^" + GoRegexEscape(p) + "$")];

    /// <summary>RE2 (Go) не принимает «\ » и прочие экранирования не-знаков, поэтому не Regex.Escape.</summary>
    private static string GoRegexEscape(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            if (@"\.+*?()|[]{}^$".Contains(c, StringComparison.Ordinal))
                sb.Append('\\');
            sb.Append(c);
        }

        return sb.ToString();
    }

    private static JsonObject MatchFields(Context ctx, RuleMatch m, string? network)
    {
        // Группы sing-box: адрес назначения (домены, сети, наборы) — «ИЛИ» между собой, остальные — «И».
        var dest = new JsonObject();
        var rest = new JsonObject();
        static void Put(JsonObject o, string key, IReadOnlyList<string> values)
        {
            if (values.Count > 0)
                o[key] = StrArray(values);
        }

        Put(rest, "process_path_regex", ProcessRegexes(m.Processes, m.ProcessPaths));
        Put(dest, "domain", m.Domains);
        Put(dest, "domain_suffix", m.DomainSuffixes);
        Put(dest, "domain_keyword", m.DomainKeywords);
        Put(dest, "domain_regex", m.DomainRegexes);
        Put(dest, "ip_cidr", m.IpCidrs);

        var sets = m.GeoSite.Select(RuleSets.GeositeTag).Concat(m.GeoIp.Select(RuleSets.GeoipTag)).ToList();
        var setMatch = sets.Count > 0 ? SetsMatch(ctx, sets) : null;
        if (setMatch?["rule_set"] is { } plainSets)
        {
            setMatch.Remove("rule_set");
            dest["rule_set"] = plainSets;
            setMatch = null;
        }

        var single = m.Ports.Where(r => r.From == r.To).Select(r => r.From).ToList();
        var ranges = m.Ports.Where(r => r.From != r.To).Select(r => $"{r.From.ToString(CultureInfo.InvariantCulture)}:{r.To.ToString(CultureInfo.InvariantCulture)}").ToList();
        if (single.Count > 0)
            rest["port"] = new JsonArray(single.Select(p => (JsonNode)p).ToArray());
        Put(rest, "port_range", ranges);
        if (network is not null)
            rest["network"] = network;

        if (setMatch is null)
        {
            // Обычное правило: все поля одним объектом, в привычном порядке.
            var o = new JsonObject();
            foreach (var key in new[] { "process_path_regex", "domain", "domain_suffix", "domain_keyword", "domain_regex", "ip_cidr", "rule_set", "port", "port_range", "network" })
            {
                var from = dest.ContainsKey(key) ? dest : rest;
                if (from[key] is { } value)
                {
                    from.Remove(key);
                    o[key] = value;
                }
            }

            return o;
        }

        // Из набора убраны записи — условие логическое, остальные поля оборачиваются вокруг него.
        var address = dest.Count > 0 ? Logical("or", dest, setMatch) : setMatch;
        return rest.Count > 0 ? Logical("and", rest, address) : address;
    }

    private static JsonObject Route(Context ctx, JsonObject match, RuleAction action)
    {
        switch (action.Kind)
        {
            case RuleActionKind.Block:
                match["action"] = "reject";
                return match;
            case RuleActionKind.Direct:
                match["action"] = "route";
                match["outbound"] = DirectTag;
                return match;
            case RuleActionKind.Server when action.ServerId is { } id && ctx.TryFindProfile(id) is { } server:
                match["action"] = "route";
                match["outbound"] = ctx.TagFor(server);
                return match;
            default:
                match["action"] = "route";
                match["outbound"] = ProxyTag;
                return match;
        }
    }

    private static JsonArray BuildRuleSets(Context ctx)
    {
        var sets = new JsonArray();
        foreach (var tag in ctx.RuleSetTags)
        {
            if (IsEditTag(tag))
            {
                sets.Push(EditRuleSet(ctx, tag));
                continue;
            }

            if (ctx.InlineSets.TryGetValue(tag, out var own))
            {
                sets.Push(InlineSet(tag, own));
                continue;
            }

            if (tag == RuleSets.RuServices)
            {
                sets.Push(new JsonObject
                {
                    ["type"] = "inline",
                    ["tag"] = tag,
                    ["rules"] = new JsonArray(new JsonObject { ["domain_suffix"] = StrArray(RuServices.DomainSuffixes.Distinct(StringComparer.Ordinal)) }),
                });
                continue;
            }

            sets.Push(new JsonObject
            {
                ["type"] = "local",
                ["tag"] = tag,
                ["format"] = "binary",
                ["path"] = Path.Combine(ctx.Input.RuleSetDirectory, tag + ".srs"),
            });
        }

        return sets;
    }

    private static JsonArray StrArray(IEnumerable<string> values) =>
        new(values.Select(v => (JsonNode)JsonValue.Create(v)).ToArray());
}

internal static class JsonArrayExtensions
{
    // Необобщённая перегрузка: обобщённый JsonArray.Add<T> несовместим с AOT/тримингом.
    public static void Push(this JsonArray array, JsonNode node) => ((ICollection<JsonNode?>)array).Add(node);
}
