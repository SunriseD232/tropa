namespace Tropa.Core.Model;

/// <summary>Одноразовые переходы настроек со старых значений по умолчанию. Без IO.</summary>
public static class SettingsMigrations
{
    /// <summary>
    /// ADR-073: до 0.1.34 FakeIP был включён по умолчанию у всех, сознательно его никто не выбирал.
    /// Выключаем один раз; если пользователь потом включит его сам, ревизия уже текущая и мы не трогаем.
    /// </summary>
    public static AppSettings Apply(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Dns.FakeipDefaultRev >= DnsSettings.CurrentFakeipDefaultRev)
            return settings;
        return settings with
        {
            Dns = settings.Dns with { Fakeip = false, FakeipDefaultRev = DnsSettings.CurrentFakeipDefaultRev },
        };
    }
}
