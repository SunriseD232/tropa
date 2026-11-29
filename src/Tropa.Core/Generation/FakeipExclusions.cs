namespace Tropa.Core.Generation;

/// <summary>
/// Домены, которым при включённом FakeIP всё равно отдаются настоящие адреса (ADR-073), — как фильтр
/// FakeIP в v2rayN. Сюда — только то, что в России не заблокировано: ответ берётся у локального DNS.
/// </summary>
public static class FakeipExclusions
{
    public static readonly IReadOnlyList<string> DomainSuffixes =
    [
        // Steam: загрузки и серверы клиента (steamcommunity.com заблокирован — его не трогаем).
        "steamcontent.com", "steampipe.akamaized.net", "steamserver.net", "steampowered.com", "steamstatic.com",
        // Epic Games и Battle.net: лаунчеры качают обновления часами.
        "epicgames.com", "epicgames.dev", "battle.net", "blizzard.com",
        // Обновления Windows и Microsoft Store.
        "windowsupdate.com", "update.microsoft.com", "delivery.mp.microsoft.com",
        // Проверка подключения Windows («Нет доступа к интернету» в трее) и время.
        "msftconnecttest.com", "msftncsi.com", "time.windows.com", "pool.ntp.org",
    ];
}
