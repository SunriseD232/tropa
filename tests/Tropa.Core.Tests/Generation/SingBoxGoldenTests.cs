using Tropa.Core.Generation;
using Tropa.Core.Model;
using Tropa.Core.Tests.Cores;
using static Tropa.Core.Tests.Parsing.ShareLinkTests;

namespace Tropa.Core.Tests.Generation;

/// <summary>
/// Эталонные конфиги sing-box (docs/05-config-generation.md, §4).
/// Обновить эталоны после осознанного изменения генератора:
/// <c>TROPA_UPDATE_GOLDEN=1 dotnet test</c>, затем просмотреть diff.
/// Каждый эталон дополнительно проверяется настоящим «sing-box check» в Tropa.Integration.Tests.
/// </summary>
public sealed class SingBoxGoldenTests
{
    /// <summary>Каталог гео-баз в эталонах; интеграционный тест подменяет его на временный.</summary>
    public const string GeoDir = @"C:\tropa-test-geo";

    private static readonly LocalAuth Auth = new("tropa-user", "tropa-pass");

    private static Profile WithId(Profile p, int n) => p with { Id = new Guid(n, 0, 0, new byte[8]) };

    private static readonly Profile Reality = WithId(Ok(VlessReality), 1);
    private static readonly Profile VmessWsProfile = WithId(Ok(VmessWs), 2);
    private static readonly Profile Trojan = WithId(Ok("trojan://pw@fi.example.com:443?sni=fi.example.com&alpn=h2,http/1.1#Helsinki"), 3);
    private static readonly Profile Relay = WithId(Ok($"vless://{Uuid}@relay.example.ru:443?security=reality&sni=ya.ru&pbk={Pbk}&sid=01#Relay RU"), 4);
    private static readonly Profile Grpc = WithId(Ok($"vless://{Uuid}@us.example.com:443?type=grpc&serviceName=svc&security=tls&sni=us.example.com#NY"), 5);

    internal static readonly Profile Xhttp = WithId(Ok($"vless://{Uuid}@de.example.com:443?type=xhttp&path=%2Fx&mode=packet-up&security=reality&sni=www.example.org&fp=firefox&pbk={Pbk}&sid=a1b2#DE%20XHTTP"), 6);
    private static readonly LocalAuth XrayAuth = new("xray-user", "xray-pass");

    internal static readonly Profile Ss2022 = WithId(Ok("ss://2022-blake3-aes-128-gcm:AAECAwQFBgcICQoLDA0ODw%3D%3D@ss.example.com:8388#SS-2022"), 14);
    internal static readonly Profile Hy2 = WithId(Ok("hysteria2://hy2pass@hy.example.com:443?sni=hy.example.com&obfs=salamander&obfs-password=obfspw#HY2"), 15);

    // Эталоны сняты с маршрутом «Всё, кроме российского» и с FakeIP (с ADR-073 он выключен по умолчанию,
    // но включённый — самый сложный DNS); сценарии с другим маршрутом задают его явно. Сценарий 13 —
    // настоящие значения по умолчанию, без FakeIP.
    private static readonly AppSettings Defaults = new()
    {
        Routing = new RoutingSettings { Preset = RoutePreset.ExceptRu },
        Dns = new DnsSettings { Fakeip = true },
    };

    public static TheoryData<string> Scenarios => new(All.Keys);

    private static readonly Dictionary<string, Func<SingBoxInput>> All = new()
    {
        ["01-reality-vision-tun-except-ru"] = () => Input(Defaults, Reality),

        // Новый маршрут по умолчанию и служебный вход проверки страны выхода (первым правилом — в сервер).
        ["13-default-blocked-only-exit-probe"] = () => Input(new AppSettings(), Reality) with { ExitProbePort = 19191 },

        // Нет IPv6 у провайдера, IPv6 не заблокирован (ADR-074, ADR-076): DNS только IPv4, а IPv6, что ушёл бы напрямую, — reject.
        ["19-no-host-ipv6-blocked-only"] = () => Input(new AppSettings(), Reality) with { HostIpv6 = false },

        // FakeIP только для заблокированного (ADR-077) с правкой набора: убранный домен — настоящий адрес.
        ["20-fakeip-blocked-except-ru-edited"] = () => Input(
            new AppSettings
            {
                Routing = new RoutingSettings
                {
                    Preset = RoutePreset.ExceptRu,
                    GeoEdits = [new GeoListEdit { Tag = "geosite-ru-blocked", Removed = [new(GeoEntryKind.Suffix, "unblocked.example.com")] }],
                },
            },
            Reality),

        // Hysteria2 активный, Mux включён — у Hysteria2 (QUIC) его быть не должно.
        ["12-hysteria2-no-mux"] = () => Input(
            Defaults with { Dpi = Defaults.Dpi with { Mux = true } }, Hy2, [Ss2022, Hy2]),

        // Shadowsocks-2022 активный, Mux включён — у Shadowsocks он есть.
        ["15-shadowsocks-2022-mux"] = () => Input(
            Defaults with { Dpi = Defaults.Dpi with { Mux = true } }, Ss2022, [Ss2022, Hy2]),

        ["02-reality-vision-system-proxy"] = () => Input(
            Defaults with { Connection = Defaults.Connection with { Mode = CaptureMode.SystemProxy } }, Reality),

        ["03-vmess-ws-blocked-only"] = () => Input(
            Defaults with
            {
                Routing = Defaults.Routing with { Preset = RoutePreset.BlockedOnly },
                Dns = Defaults.Dns with { LocalDnsRule = LocalDnsRule.DirectRules },
            },
            VmessWsProfile),

        ["04-trojan-app-rules-tcp-udp"] = () => Input(
            Defaults with
            {
                Routing = Defaults.Routing with
                {
                    Rules =
                    [
                        new Rule
                        {
                            Id = new Guid(10, 0, 0, new byte[8]),
                            Match = new RuleMatch { Processes = ["VALORANT.exe"] },
                            Tcp = RuleAction.Proxy,
                            Udp = RuleAction.Direct,
                        },
                        new Rule
                        {
                            Id = new Guid(11, 0, 0, new byte[8]),
                            Match = new RuleMatch { Processes = ["qbittorrent.exe"] },
                            Tcp = RuleAction.Block,
                            Udp = RuleAction.Block,
                        },
                        new Rule
                        {
                            Id = new Guid(12, 0, 0, new byte[8]),
                            Match = new RuleMatch { DomainSuffixes = ["discord.com", "discord.gg"], GeoSite = ["discord"], Ports = [PortRange.Of(443), new PortRange(50000, 65535)] },
                            Tcp = new RuleAction(RuleActionKind.Server, Reality.Id),
                            Udp = new RuleAction(RuleActionKind.Server, Reality.Id),
                        },
                        new Rule
                        {
                            Id = new Guid(13, 0, 0, new byte[8]),
                            Enabled = false,
                            Match = new RuleMatch { Domains = ["disabled.example.com"] },
                            Tcp = RuleAction.Block,
                            Udp = RuleAction.Block,
                        },
                    ],
                },
            },
            Trojan, profiles: [Trojan, Reality]),

        ["05-chain-relay"] = () => Input(Defaults, Reality with { ChainVia = Relay.Id }, profiles: [Reality, Relay]),
        ["16-server-fragment"] = () => Input(Defaults with { Dpi = Defaults.Dpi with { ServerFragment = true } }, Reality with { ChainVia = Relay.Id }, profiles: [Reality, Relay]),

        // Резервный сервер (ADR-075): «proxy» — selector из выбранного и резерва; резерв на XHTTP идёт через Xray.
        ["17-failover-standby-xray"] = () => Input(Defaults with { Connection = Defaults.Connection with { Failover = FailoverMode.OnOutage } },
            Reality, profiles: [Reality, Xhttp]) with
        {
            Standby = Xhttp,
            FailoverProbes = new FailoverProbePorts(19301, 19302, 19303),
            XrayPorts = new Dictionary<Guid, int> { [Xhttp.Id] = 31200 },
            XrayAuth = XrayAuth,
            XrayPath = @"C:\Program Files\Tropa\cores\xray.exe",
        },

        // Уже перешли на резерв (Hysteria2), ядро перезапускается — группа начинает с него; выбранный — цепочка.
        ["18-failover-on-standby-chain"] = () => Input(Defaults with { Connection = Defaults.Connection with { Failover = FailoverMode.OnOutageOrLag } },
            Reality with { ChainVia = Relay.Id }, profiles: [Reality, Relay, Hy2]) with
            {
                Standby = Hy2,
                StartOnStandby = true,
                FailoverProbes = new FailoverProbePorts(19301, 19302, 19303),
            },


        ["07-udp-direct-no-quic-block"] = () => Input(
            Defaults with
            {
                Routing = Defaults.Routing with { BlockQuic = false, UdpProxy = false, Preset = RoutePreset.All },
                General = Defaults.General with { Ipv6Block = false },
                Dns = Defaults.Dns with { Fakeip = false, Sniffing = true, LocalDnsRule = LocalDnsRule.None },
                Expert = Defaults.Expert with { SniffQuic = true, LogLevel = CoreLogLevel.Info },
            },
            Grpc),

        ["08-lan-hosts-custom-dns"] = () => Input(
            Defaults with
            {
                Connection = Defaults.Connection with { LanAllow = true, Mode = CaptureMode.SystemProxy, SocksPort = 20808 },
                General = Defaults.General with { LocalPass = true }, // в режиме прокси будет принудительно выключен (ADR-013)
                Dns = Defaults.Dns with
                {
                    RemoteDns = "https://dns.google/dns-query",
                    LocalDns = "tls://77.88.8.8",
                    Hosts = "router.local 192.168.1.1\n# комментарий\n10.0.0.5 nas.local\nbroken line here",
                    DnsCache = false,
                },
            },
            Reality, clashApi: false),

        // Гибрид: сервер с XHTTP обслуживает Xray, sing-box — фронт с TUN. Трафик xray.exe идёт напрямую.
        ["10-hybrid-xhttp-tun"] = () => Input(Defaults, Xhttp, profiles: [Xhttp, Reality]) with
        {
            XrayPorts = new Dictionary<Guid, int> { [Xhttp.Id] = 31200 },
            XrayAuth = XrayAuth,
            XrayPath = @"C:\Program Files\Tropa\cores\xray.exe",
        },

        // Правки гео-баз (ADR-039): убранное — логическим «И НЕ», добавленное — встроенным набором рядом с файлом.
        // Затронуты DNS (банки), маршрут (банки, заблокированные IP и сайты) и правило пользователя с geoip.
        ["14-geo-edits"] = () => Input(
            Defaults with
            {
                Routing = Defaults.Routing with
                {
                    Preset = RoutePreset.BlockedOnly,
                    GeoEdits =
                    [
                        new GeoListEdit { Tag = "geosite-category-bank-ru", Removed = [new(GeoEntryKind.Suffix, "bank.example.ru")] },
                        new GeoListEdit
                        {
                            Tag = "geoip-ru-blocked",
                            Added = [new(GeoEntryKind.Cidr, "203.0.113.0/24")],
                            Removed = [new(GeoEntryKind.Cidr, "1.1.1.1/32"), new(GeoEntryKind.Cidr, "2001:db8::/32")],
                        },
                        new GeoListEdit { Tag = "geosite-ru-blocked", Added = [new(GeoEntryKind.Suffix, "example.org"), new(GeoEntryKind.Domain, "www.example.net"), new(GeoEntryKind.Keyword, "linked"), new(GeoEntryKind.Regex, @"^(.+\.)?media-watch\.(ru|com)$")] },
                        // Неизвестный набор и неверная запись — отбрасываются генератором.
                        new GeoListEdit { Tag = "geosite-evil", Added = [new(GeoEntryKind.Suffix, "evil.example")] },
                        new GeoListEdit { Tag = "geoip-ru", Added = [new(GeoEntryKind.Cidr, "not-an-ip")] },
                    ],
                    Rules =
                    [
                        new Rule
                        {
                            Id = new Guid(20, 0, 0, new byte[8]),
                            Match = new RuleMatch { IpCidrs = ["198.51.100.0/24"], GeoIp = ["ru-blocked"], Ports = [PortRange.Of(443)] },
                            Tcp = RuleAction.Proxy,
                            Udp = RuleAction.Direct,
                        },
                    ],
                },
            },
            Reality),

        // Свои списки (ADR-040): домены всех списков до resolve, сети — после; выключенный список не попадает в конфиг.
        ["15-custom-lists"] = () => Input(
            Defaults with
            {
                Routing = Defaults.Routing with
                {
                    Preset = RoutePreset.BlockedOnly,
                    CustomLists =
                    [
                        new CustomGeoList
                        {
                            Id = new Guid(30, 0, 0, new byte[8]),
                            Name = "Игры",
                            Action = RuleActionKind.Proxy,
                            Entries =
                            [
                                new(GeoEntryKind.Suffix, "faceit.com"), new(GeoEntryKind.Domain, "otvet.mail.ru"),
                                new(GeoEntryKind.Suffix, "connector_openai_cocoon.web-sandbox.oaiusercontent.com"), new(GeoEntryKind.Suffix, "chatgpt"),
                                new(GeoEntryKind.Keyword, "xsolla"), new(GeoEntryKind.Regex, @"^(.+\.)?cybershoke\.net$"),
                                new(GeoEntryKind.Cidr, "91.108.4.0/22"),
                            ],
                        },
                        new CustomGeoList { Id = new Guid(31, 0, 0, new byte[8]), Name = "Напрямую", Action = RuleActionKind.Direct, Entries = [new(GeoEntryKind.Suffix, "bank.example.ru")] },
                        new CustomGeoList { Id = new Guid(32, 0, 0, new byte[8]), Name = "Выключен", Disabled = true, Action = RuleActionKind.Block, Entries = [new(GeoEntryKind.Suffix, "off.example")] },
                    ],
                },
            },
            Reality),

        // «Только заблокированное»: блок-листы через сервер с resolve перед IP-правилами, остальное напрямую.
        ["11-blocked-only-resolve"] = () => Input(
            Defaults with { Routing = Defaults.Routing with { Preset = RoutePreset.BlockedOnly } },
            Reality),

        // Вкладка «Игры» (ADR-065): игра Xbox на автонастройке (домены Xbox/Teredo + свои → настоящие адреса,
        // UDP 3544 напрямую), игра Steam с TCP через сервер и UDP напрямую, игра «как было» — без правил.
        ["17-games"] = () => Input(
            Defaults with
            {
                Games = new GamesSettings
                {
                    List =
                    [
                        new GameProfile { Exe = "ForzaHorizon6.exe", Launcher = GameLauncher.Xbox, Mode = GameMode.Auto, NeedsTeredo = true, Domains = ["forza.net", "api.forza.net"] },
                        new GameProfile { Exe = "cs2.exe", Launcher = GameLauncher.Steam, Mode = GameMode.Auto, Tcp = RuleAction.Proxy, Udp = RuleAction.Direct, Domains = ["valve.net"] },
                        new GameProfile { Exe = "other.exe", Mode = GameMode.Original, Domains = ["other.example"] },
                    ],
                },
            },
            Reality),

        // Свой маршрут (ADR-067): только пункты — 2ip.io через свой сервер, список через другой, остальное напрямую.
        ["18-custom-route-items-only"] = () => Input(EffectiveRoute(CustomRouteSettings), Reality, profiles: [Reality, Trojan, VmessWsProfile]),
    };

    internal static Profile RealityProfile => Reality;

    /// <summary>Настройки со своим действующим маршрутом: пункты общих встроенных маршрутов не должны попасть в конфиг.</summary>
    private static AppSettings CustomRouteSettings => Defaults with
    {
        Routing = Defaults.Routing with
        {
            Rules = [new Rule { Id = new Guid(20, 0, 0, new byte[8]), Match = new RuleMatch { DomainSuffixes = ["shared-builtin.example"] }, Tcp = RuleAction.Block, Udp = RuleAction.Block }],
            ActiveRouteId = new Guid(30, 0, 0, new byte[8]),
            Routes =
            [
                new CustomRoute
                {
                    Id = new Guid(30, 0, 0, new byte[8]),
                    Name = "Только 2ip",
                    Base = RoutePreset.ItemsOnly,
                    Rules =
                    [
                        new Rule
                        {
                            Id = new Guid(31, 0, 0, new byte[8]),
                            Match = new RuleMatch { DomainSuffixes = ["2ip.io"] },
                            Tcp = new RuleAction(RuleActionKind.Server, Trojan.Id),
                            Udp = new RuleAction(RuleActionKind.Server, Trojan.Id),
                        },
                        new Rule
                        {
                            Id = new Guid(32, 0, 0, new byte[8]),
                            Match = new RuleMatch { DomainSuffixes = ["gone.example"] },
                            Tcp = new RuleAction(RuleActionKind.Server, new Guid(99, 0, 0, new byte[8])),
                            Udp = RuleAction.Direct,
                        },
                        Core.Routing.RouteBook.GeoSetRule(Core.Routing.RuleSets.GeositeAiNonCn, RuleAction.Proxy) with { Id = new Guid(33, 0, 0, new byte[8]) },
                    ],
                    CustomLists =
                    [
                        new CustomGeoList
                        {
                            Id = new Guid(34, 0, 0, new byte[8]),
                            Name = "Маски",
                            Action = RuleActionKind.Proxy,
                            ServerId = VmessWsProfile.Id,
                            Entries = [new GeoEntry(GeoEntryKind.Keyword, "linked"), new GeoEntry(GeoEntryKind.Domain, "only.example.com")],
                        },
                    ],
                },
            ],
        },
    };

    private static AppSettings EffectiveRoute(AppSettings s) => s with { Routing = Core.Routing.RouteBook.Effective(s) };


    private static SingBoxInput Input(AppSettings settings, Profile active, IReadOnlyList<Profile>? profiles = null,
        bool clashApi = true) => new()
    {
        Settings = settings,
        Active = active,
        Profiles = profiles ?? [active],
        RuleSetDirectory = GeoDir,
        LocalAuth = Auth,
        ClashApiPort = clashApi ? 19090 : null,
        ClashApiSecret = clashApi ? "test-secret" : null,
    };

    public static string GoldenDirectory =>
        Path.Combine(CoresLockTests.RepoRoot(), "tests", "Tropa.Core.Tests", "Generation", "Golden");

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void Matches_golden(string scenario) => AssertGolden(scenario, SingBoxConfigBuilder.Build(All[scenario]()));

    [Fact]
    public void Test_instance_matches_golden()
    {
        var json = SingBoxConfigBuilder.BuildTest(
            [new(Reality with { ChainVia = Relay.Id }, 31001), new(VmessWsProfile, 31002), new(Trojan, 31003)],
            Defaults, Auth, [Reality, Relay, VmessWsProfile, Trojan], pingPort: 31000);
        AssertGolden("09-test-instance", json);
    }

    private static void AssertGolden(string scenario, string actual)
    {
        var path = Path.Combine(GoldenDirectory, scenario + ".singbox.json");
        if (Environment.GetEnvironmentVariable("TROPA_UPDATE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(GoldenDirectory);
            File.WriteAllText(path, actual);
            return;
        }

        Assert.True(File.Exists(path), $"Нет эталона {path}. Запустите тесты с TROPA_UPDATE_GOLDEN=1.");
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Xhttp_requires_xray()
    {
        var xhttp = Ok($"vless://{Uuid}@de.example.com:443?type=xhttp&path=%2Fx&security=tls&sni=de.example.com#de");
        var ex = Assert.Throws<UnsupportedProfileException>(() => SingBoxConfigBuilder.Build(Input(Defaults, xhttp)));
        Assert.Contains("Xray", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Incompatible_profile_is_refused()
    {
        var bad = Ok($"vless://{Uuid}@a.example.com:443?flow=xtls-rprx-vision&type=ws&security=tls&sni=a.example.com#x");
        Assert.Throws<UnsupportedProfileException>(() => SingBoxConfigBuilder.Build(Input(Defaults, bad)));
    }

    [Fact]
    public void Process_rules_are_skipped_outside_tun()
    {
        var settings = Defaults with
        {
            Connection = Defaults.Connection with { Mode = CaptureMode.SystemProxy },
            Routing = Defaults.Routing with
            {
                Rules = [new Rule { Match = new RuleMatch { Processes = ["Discord.exe"] }, Tcp = RuleAction.Block, Udp = RuleAction.Block }],
            },
        };
        var json = SingBoxConfigBuilder.Build(Input(settings, Reality));
        Assert.DoesNotContain("Discord.exe", json, StringComparison.Ordinal);
        Assert.DoesNotContain("find_process", json, StringComparison.Ordinal);
    }

    private static List<System.Text.Json.Nodes.JsonObject> DnsRules(AppSettings settings) =>
        System.Text.Json.Nodes.JsonNode.Parse(SingBoxConfigBuilder.Build(Input(settings, Reality)))!["dns"]!["rules"]!
            .AsArray().Select(r => r!.AsObject()).ToList();

    // ADR-077 (журнал luwr, 2026-12-01): без FakeIP голос Discord и QUIC шли напрямую при «Только заблокированное».
    // По умолчанию условные адреса только у заблокированного и ИИ-сервисов, общего правила «всё → fake» нет.
    [Fact]
    public void Fakeip_for_blocked_only_by_default()
    {
        var rules = DnsRules(new AppSettings());
        var fake = Assert.Single(rules, r => (string?)r["server"] == "fake");
        Assert.Equal(1, (int?)fake["rewrite_ttl"]);
        var sets = fake["rule_set"]!.AsArray().Select(x => (string?)x).ToList();
        Assert.Equal(["geosite-ru-blocked", "geosite-category-ai-noncn"], sets);
        // Раньше локального DNS: заблокированный .ru не спрашиваем у провайдера.
        Assert.True(rules.IndexOf(fake) < rules.FindIndex(r => (string?)r["server"] == "local"));
    }

    // ADR-078, как в v2rayN: не ответил свой удалённый DNS — запасные через сервер; свой адрес в запасных не повторяется.
    [Theory]
    [InlineData("https://1.1.1.1/dns-query", "8.8.8.8,9.9.9.9")]
    [InlineData("https://8.8.8.8/dns-query", "9.9.9.9")]
    [InlineData("8.8.8.8", "9.9.9.9")]
    public void Remote_dns_has_fallbacks_through_server(string remote, string fallbacks)
    {
        var s = new AppSettings();
        var dns = System.Text.Json.Nodes.JsonNode.Parse(SingBoxConfigBuilder.Build(Input(s with { Dns = s.Dns with { RemoteDns = remote } }, Reality)))!["dns"]!;
        var servers = dns["servers"]!.AsArray().Select(x => x!.AsObject()).Where(x => ((string?)x["tag"])!.StartsWith("remote", StringComparison.Ordinal)).ToList();
        Assert.All(servers, x => Assert.Equal("proxy", (string?)x["detour"]));
        Assert.Equal(fallbacks.Split(','), servers.Skip(1).Select(x => (string?)x["server"]));
        var rules = dns["rules"]!.AsArray().Select(r => r!.AsObject()).ToList();
        var evaluated = rules.Where(r => (string?)r["action"] == "evaluate").Select(r => (string?)r["server"]).ToList();
        Assert.Equal(servers.SkipLast(1).Select(x => (string?)x["tag"]), evaluated);
        Assert.Equal((string?)servers[^1]["tag"], (string?)dns["final"]);
        // Каждый evaluate — с ответом сразу следом.
        foreach (var (rule, i) in rules.Select((r, i) => (r, i)).Where(x => (string?)x.r["action"] == "evaluate"))
            Assert.Equal((string?)rule["tag"], (string?)rules[i + 1]["match_response"]);
    }

    // ADR-079: Xray узнаёт адрес сервера через DNS Windows, перехваченный Тропой. Без правила «→ local» домен сервера
    // спрашивался у удалённого DNS через тот же Xray — по кругу; VLESS через Xray работал только с FakeIP (luwr, Bitvis).
    [Theory]
    [InlineData(CaptureMode.Tun, true)]
    [InlineData(CaptureMode.SystemProxy, false)]
    public void Xray_server_domain_is_resolved_by_local_dns_in_tun(CaptureMode mode, bool expected)
    {
        var s = new AppSettings();
        s = s with { Connection = s.Connection with { Mode = mode } };
        var input = Input(s, Xhttp, profiles: [Xhttp, Reality]) with
        {
            XrayPorts = new Dictionary<Guid, int> { [Xhttp.Id] = 31200 },
            XrayAuth = XrayAuth,
            XrayPath = @"C:\Program Files\Tropa\cores\xray.exe",
        };
        var rules = System.Text.Json.Nodes.JsonNode.Parse(SingBoxConfigBuilder.Build(input))!["dns"]!["rules"]!.AsArray().Select(r => r!.AsObject()).ToList();
        var index = rules.FindIndex(r => r["domain"] is { } d && d.AsArray().Any(x => (string?)x == "de.example.com"));
        Assert.Equal(expected, index >= 0);
        if (index >= 0)
        {
            Assert.Equal("local", (string?)rules[index]["server"]);
            // Раньше любых правил с условными адресами и удалённым DNS.
            Assert.True(index < rules.FindIndex(r => (string?)r["server"] == "fake" || (string?)r["action"] == "evaluate"));
        }
    }

    [Fact]
    public void Quic_is_sniffed_by_default() =>
        Assert.Contains("\"quic\"", SingBoxConfigBuilder.Build(Input(new AppSettings(), Reality)), StringComparison.Ordinal);

    [Fact]
    public void Fakeip_for_all_replaces_blocked_only()
    {
        var rules = DnsRules(Defaults);
        var fake = Assert.Single(rules, r => (string?)r["server"] == "fake");
        Assert.Null(fake["rule_set"]);
    }

    [Theory]
    [InlineData(CaptureMode.SystemProxy, RoutePreset.BlockedOnly, true)]
    [InlineData(CaptureMode.Tun, RoutePreset.All, true)]
    [InlineData(CaptureMode.Tun, RoutePreset.BlockedOnly, false)]
    public void Fakeip_for_blocked_needs_tun_hijack_and_blocked_route(CaptureMode mode, RoutePreset preset, bool hijackOn)
    {
        var s = new AppSettings();
        s = s with
        {
            Connection = s.Connection with { Mode = mode },
            Routing = s.Routing with { Preset = preset },
            Dns = s.Dns with { DnsHijack = hijackOn },
        };
        var json = SingBoxConfigBuilder.Build(Input(s, Reality));
        Assert.DoesNotContain("\"fakeip\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("cache_file", json, StringComparison.Ordinal);
    }

    // Журнал разработчика, 2026-11-23: без блокировки IPv6 yandex.ru получал настоящий IPv6-адрес
    // от локального DNS и не открывался у пользователя без IPv6 у провайдера.
    [Theory]
    [InlineData(LocalDnsRule.Russian)]
    [InlineData(LocalDnsRule.DirectRules)]
    public void Local_dns_answers_are_ipv4_only_even_without_ipv6_block(LocalDnsRule localRule)
    {
        var settings = Defaults with
        {
            General = Defaults.General with { Ipv6Block = false },
            Dns = Defaults.Dns with { LocalDnsRule = localRule },
        };
        var dns = System.Text.Json.Nodes.JsonNode.Parse(SingBoxConfigBuilder.Build(Input(settings, Reality)))!["dns"]!;
        Assert.Null(dns["strategy"]);
        var rules = dns["rules"]!.AsArray().Select(r => r!.AsObject()).ToList();
        var local = rules.Select((r, i) => (r, i)).Where(x => (string?)x.r["server"] == "local").ToList();
        Assert.NotEmpty(local);
        foreach (var (rule, i) in local)
        {
            // Прямо перед правилом «local» — то же условие для AAAA с пустым ответом.
            var aaaa = rules[i - 1];
            Assert.Equal("predefined", (string?)aaaa["action"]);
            Assert.Equal("NOERROR", (string?)aaaa["rcode"]);
            Assert.Equal("AAAA", (string?)aaaa["query_type"]![0]);
            aaaa.Remove("action");
            aaaa.Remove("rcode");
            aaaa.Remove("query_type");
            var match = rule.DeepClone().AsObject();
            match.Remove("server");
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(match, aaaa));
        }
    }

    // Журнал разработчика, 2026-11-30: без блокировки IPv6 и без IPv6 у провайдера прямые соединения по IPv6
    // падали «unreachable network» (~45 тыс. за неделю). Нет IPv6 у компьютера — DNS отвечает только IPv4 (ADR-074).
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Dns_is_ipv4_only_when_host_has_no_ipv6(bool hostIpv6, bool ipv4Only)
    {
        var settings = Defaults with { General = Defaults.General with { Ipv6Block = false } };
        var dns = System.Text.Json.Nodes.JsonNode.Parse(SingBoxConfigBuilder.Build(Input(settings, Reality) with { HostIpv6 = hostIpv6 }))!["dns"]!;
        Assert.Equal(ipv4Only ? "ipv4_only" : null, (string?)dns["strategy"]);
    }

    [Theory]
    [InlineData("/ws?ed=2048", "/ws", 2048)]
    [InlineData("/ws?ed=2048&x=1", "/ws?x=1", 2048)]
    [InlineData("/ws", "/ws", 0)]
    [InlineData("/ws?ed=abc", "/ws?ed=abc", 0)]
    public void Early_data_is_split_from_path(string input, string path, int ed) =>
        Assert.Equal((path, ed), SingBoxConfigBuilder.SplitEarlyData(input));
}
