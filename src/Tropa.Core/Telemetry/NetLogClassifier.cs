using System.Text.RegularExpressions;

namespace Tropa.Core.Telemetry;

/// <summary>Строка журнала после разбора: класс (код события) и обезличенный шаблон.</summary>
public sealed record ClassifiedLine(string Code, string Template, string Source);

/// <summary>
/// Классификатор сетевых строк журнала ядер (ADR-050). Не точное совпадение текста, а «мягкие» признаки:
/// у sing-box и Xray разные формулировки одной и той же беды, и они меняются от версии к версии.
/// Из строки убирается всё, что указывает на пользователя и его сайты: адреса, домены, порты, числа,
/// метки времени — остаётся шаблон, по которому одинаковые ошибки разных людей складываются вместе.
/// </summary>
public static partial class NetLogClassifier
{
    // 9 — сетевые ошибки ядер. Порядок важен: первое совпадение побеждает (частное раньше общего).
    public const string Timeout = "9.1";
    public const string Refused = "9.2";
    public const string Reset = "9.3";
    public const string Dns = "9.4";
    public const string Tls = "9.5";
    public const string Reality = "9.6";
    public const string Unreachable = "9.7";
    public const string PortBusy = "9.8";
    public const string Tun = "9.9";
    public const string ProxyAuth = "9.10";
    public const string OtherError = "9.11";
    public const string Fatal = "9.12";
    public const string Udp = "9.13";

    public static IReadOnlyList<(string Code, string Text)> Catalog { get; } =
    [
        (Timeout, "Сеть: таймаут"),
        (Refused, "Сеть: соединение отклонено"),
        (Reset, "Сеть: соединение сброшено или оборвано"),
        (Dns, "Сеть: ошибка DNS"),
        (Tls, "Сеть: ошибка TLS"),
        (Reality, "Сеть: сервер не принял Reality/ключ"),
        (Unreachable, "Сеть: нет маршрута / сеть недоступна"),
        (PortBusy, "Сеть: порт занят"),
        (Tun, "Сеть: ошибка TUN / wintun"),
        (ProxyAuth, "Сеть: локальный прокси требует пароль (407)"),
        (OtherError, "Сеть: прочая ошибка ядра"),
        (Fatal, "Ядро: фатальная ошибка"),
        (Udp, "Сеть: ошибка UDP"),
    ];

    private static readonly (string Code, Regex Pattern)[] Rules =
    [
        // Адаптер от прошлого запуска: служба сама повторяет с другим именем, это не фатальная ошибка.
        (Tun, StaleTunRx()),
        (Fatal, FatalRx()),
        (PortBusy, PortBusyRx()),
        (Tun, TunRx()),
        (ProxyAuth, ProxyAuthRx()),
        (Reality, RealityRx()),
        (Tls, TlsRx()),
        (Dns, DnsRx()),
        (Timeout, TimeoutRx()),
        (Refused, RefusedRx()),
        (Reset, ResetRx()),
        (Unreachable, UnreachableRx()),
        (Udp, UdpRx()),
    ];

    /// <summary>Строка от ядра (sing-box или Xray), а не сообщение самой Тропы.</summary>
    public static bool IsCoreLine(string line) => Source(line) is not null;

    /// <summary>
    /// null — строка не похожа на ошибку или предупреждение (обычное сообщение Тропы, информационная
    /// строка ядра — в ней только сайты пользователя, для журнала она не нужна).
    /// </summary>
    public static ClassifiedLine? Classify(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        // Журнал соединений Xray («from … accepted … [in -> out]») — это посещения, а не ошибки.
        if (!LevelRx().IsMatch(line) || BenignRx().IsMatch(line) || XrayAccessRx().IsMatch(line))
            return null;
        var source = Source(line) ?? "tropa";
        var template = Template(line);
        foreach (var (code, pattern) in Rules)
        {
            if (pattern.IsMatch(line))
                return new ClassifiedLine(code, template, source);
        }

        return new ClassifiedLine(OtherError, template, source);
    }

    // У Xray каждая строка начинается с «2026/10/30 03:14:12», даже строки журнала соединений без уровня.
    // Исключение — две строки заставки при каждом запуске Xray (без времени): это тоже строки ядра.
    private static string? Source(string line) =>
        XrayRx().IsMatch(line) || XrayTimeRx().IsMatch(line) || XrayAccessRx().IsMatch(line) || XrayBannerRx().IsMatch(line) ? "xray"
        : SingBoxRx().IsMatch(line) ? "sing-box"
        : null;

    /// <summary>
    /// Обезличенный шаблон: без времени, адресов, доменов, портов, чисел и идентификаторов соединений.
    /// Остаются только слова ядра — «outbound/vless[proxy]: dial tcp &lt;addr&gt;: i/o timeout».
    /// </summary>
    public static string Template(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var s = line;
        s = TimestampRx().Replace(s, "");
        s = UrlRx().Replace(s, "<url>");
        // Порт важен только у прямых соединений (что именно не открывается); у сервера он лишь дробит шаблоны.
        var ports = line.Contains("[direct]", StringComparison.Ordinal);
        s = Ipv6Rx().Replace(s, m => AddressToken(m.Value, ports));
        s = Ipv4Rx().Replace(s, m => AddressToken(m.Value, ports));
        s = DomainRx().Replace(s, m => DomainToken(m.Value, ports));
        s = PortRx().Replace(s, m => "<addr>" + (ports ? PortToken(m.Value[(m.Value.LastIndexOf(':') + 1)..]) : ""));
        s = HexRx().Replace(s, "<id>");
        s = NumberRx().Replace(s, "N");
        s = SpacesRx().Replace(s, " ").Trim();
        return s.Length > 300 ? s[..300] + "…" : s;
    }

    // ADR-074: чтобы по журналу было видно, какой DNS не отвечает и куда идут прямые соединения, в шаблоне
    // остаются три грубых признака — ни один не указывает на сайт или пользователя:
    //  • публичный DNS по названию («<dns-yandex>») — только из этого списка, DNS провайдера остаётся «<addr>»;
    //  • российская зона домена («<addr.ru>»): такие сайты спрашиваются у локального DNS и идут напрямую;
    //  • известный порт (:https, :http, :dns, :dot), остальные порты по-прежнему скрыты.
    private static readonly Dictionary<string, string> PublicDns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["77.88.8.8"] = "yandex", ["77.88.8.1"] = "yandex", ["77.88.8.88"] = "yandex", ["77.88.8.2"] = "yandex",
        ["1.1.1.1"] = "cloudflare", ["1.0.0.1"] = "cloudflare", ["2606:4700:4700::1111"] = "cloudflare",
        ["8.8.8.8"] = "google", ["8.8.4.4"] = "google", ["2001:4860:4860::8888"] = "google",
        ["9.9.9.9"] = "quad9", ["149.112.112.112"] = "quad9",
        ["94.140.14.14"] = "adguard", ["94.140.15.15"] = "adguard",
        ["208.67.222.222"] = "opendns", ["208.67.220.220"] = "opendns",
    };

    private static string PortToken(string port) => port switch
    {
        "443" => ":https",
        "80" => ":http",
        "53" => ":dns",
        "853" => ":dot",
        _ => "",
    };

    private static (string Host, string Port) SplitPort(string value)
    {
        var v = value.Trim('[', ']');
        if (value.StartsWith('[') && value.Contains("]:", StringComparison.Ordinal))
        {
            var close = value.IndexOf("]:", StringComparison.Ordinal);
            return (value[1..close], value[(close + 2)..]);
        }

        // IPv4 или домен с портом; у голого IPv6 двоеточий больше одного — порта нет.
        var colon = value.LastIndexOf(':');
        if (colon > 0 && value.IndexOf(':') == colon)
            return (value[..colon], value[(colon + 1)..]);
        return (v, "");
    }

    private static string AddressToken(string value, bool ports)
    {
        var (host, port) = SplitPort(value);
        var name = PublicDns.TryGetValue(host, out var dns) ? "<dns-" + dns + ">" : "<addr>";
        return name + (ports ? PortToken(port) : "");
    }

    private static string DomainToken(string value, bool ports)
    {
        var (host, port) = SplitPort(value);
        var tld = host[(host.LastIndexOf('.') + 1)..].ToLowerInvariant();
        return (tld is "ru" or "su" or "xn--p1ai" ? "<addr.ru>" : "<addr>") + (ports ? PortToken(port) : "");
    }

    /// <summary>Мягкое обезличивание обычных строк Тропы: адреса и домены прячутся, числа (порты, коды) остаются.</summary>
    public static string Anonymize(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var s = UrlRx().Replace(line, "<url>");
        s = Ipv6Rx().Replace(s, "<addr>");
        s = Ipv4Rx().Replace(s, "<addr>");
        s = DomainRx().Replace(s, "<addr>");
        return s;
    }

    // Источник и уровень
    [GeneratedRegex(@"\[(Warning|Error|Info|Debug)\]|app/proxyman|transport/internet|proxy/(vless|vmess|trojan|freedom|socks|http)", RegexOptions.IgnoreCase)]
    private static partial Regex XrayRx();

    [GeneratedRegex(@"\b(inbound|outbound|router|dns|connection)/[\w-]+\[|\b(ERROR|WARN|FATAL)\b\s*\[", RegexOptions.None)]
    private static partial Regex SingBoxRx();

    [GeneratedRegex(@"\b(ERROR|FATAL|WARN(ING)?|PANIC)\b|\[(Warning|Error)\]|\bfailed\b", RegexOptions.IgnoreCase)]
    private static partial Regex LevelRx();

    [GeneratedRegex(@"^\s*\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}")]
    private static partial Regex XrayTimeRx();

    [GeneratedRegex(@"\bfrom (tcp|udp):\S+ (accepted|rejected) ", RegexOptions.IgnoreCase)]
    private static partial Regex XrayAccessRx();

    // «Xray 26.9.30 (Xray, Penetrates Everything.) b26a91d (go1.27.1 windows/amd64)» и «A unified platform for anti-censorship.»
    [GeneratedRegex(@"^\s*(Xray \d+\.\d+\.\d+\S* \(Xray,|A unified platform for anti-censorship)")]
    private static partial Regex XrayBannerRx();

    // Xray пишет запуск с уровнем Warning — это не ошибка.
    [GeneratedRegex(@"core: Xray \S+ started|\bsing-box started\b", RegexOptions.IgnoreCase)]
    private static partial Regex BenignRx();

    // Классы
    [GeneratedRegex(@"\b(FATAL|PANIC)\b|start service|failed to start|failed to load config|decode config|parse config", RegexOptions.IgnoreCase)]
    private static partial Regex FatalRx();

    [GeneratedRegex(@"create adapter:.*already exists", RegexOptions.IgnoreCase)]
    private static partial Regex StaleTunRx();

    [GeneratedRegex(@"address already in use|only one usage of each socket address|bind: |listen (tcp|udp)", RegexOptions.IgnoreCase)]
    private static partial Regex PortBusyRx();

    [GeneratedRegex(@"\btun\b.*(fail|error)|wintun|configure tun|create tun|auto[-_ ]route|strict[-_ ]route", RegexOptions.IgnoreCase)]
    private static partial Regex TunRx();

    // Только наш вход: отказ в пароле от сервера (outbound, например Hysteria2) — это класс Reality/ключ.
    [GeneratedRegex(@"\b407\b|proxy authentication|Proxy-Authorization|inbound/[\w-]+\[[^\]]*\]:.*(authentication failed|unauthorized|socks5? auth)", RegexOptions.IgnoreCase)]
    private static partial Regex ProxyAuthRx();

    [GeneratedRegex(@"reality|invalid (user|uuid|password)|not a valid user|processed invalid|auth(entication)? (failed|error)", RegexOptions.IgnoreCase)]
    private static partial Regex RealityRx();

    [GeneratedRegex(@"\btls\b|handshake|x509|certificate|\bsni\b|utls|alert", RegexOptions.IgnoreCase)]
    private static partial Regex TlsRx();

    [GeneratedRegex(@"\bdns\b|lookup|resolve|no such host|exchange|NXDOMAIN|SERVFAIL", RegexOptions.IgnoreCase)]
    private static partial Regex DnsRx();

    [GeneratedRegex(@"timeout|timed out|deadline exceeded|did not properly respond", RegexOptions.IgnoreCase)]
    private static partial Regex TimeoutRx();

    [GeneratedRegex(@"refused|actively refused|forcibly rejected", RegexOptions.IgnoreCase)]
    private static partial Regex RefusedRx();

    [GeneratedRegex(@"reset by peer|forcibly closed|connection reset|\bEOF\b|broken pipe|closed pipe|use of closed|aborted", RegexOptions.IgnoreCase)]
    private static partial Regex ResetRx();

    [GeneratedRegex(@"unreachable|no route|network is down|no buffer space|host is down", RegexOptions.IgnoreCase)]
    private static partial Regex UnreachableRx();

    [GeneratedRegex(@"\budp\b|packet|quic|hysteria", RegexOptions.IgnoreCase)]
    private static partial Regex UdpRx();

    // Обезличивание
    [GeneratedRegex(@"^[+-]\d{4}\s+|\d{4}[-/]\d{2}[-/]\d{2}[ T]\d{2}:\d{2}:\d{2}(\.\d+)?|\[\d+\s+[\d.]+m?s\]")]
    private static partial Regex TimestampRx();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.-]*://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRx();

    [GeneratedRegex(@"\[?\b(?:[0-9a-f]{1,4}:){2,7}[0-9a-f]{0,4}\b\]?(:\d{1,5})?", RegexOptions.IgnoreCase)]
    private static partial Regex Ipv6Rx();

    [GeneratedRegex(@"\b\d{1,3}(\.\d{1,3}){3}(:\d{1,5})?\b")]
    private static partial Regex Ipv4Rx();

    // Домен: метки через точку и зона из букв — у ядер слов с точками внутри почти нет (кроме имён файлов).
    [GeneratedRegex(@"\b(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?!(?:go|json|exe|dll|srs|db)\b)[a-z]{2,24}\b(:\d{1,5})?", RegexOptions.IgnoreCase)]
    private static partial Regex DomainRx();

    [GeneratedRegex(@"<addr>:\d{1,5}")]
    private static partial Regex PortRx();

    [GeneratedRegex(@"\b[0-9a-f]{8,}\b", RegexOptions.IgnoreCase)]
    private static partial Regex HexRx();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRx();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacesRx();
}
