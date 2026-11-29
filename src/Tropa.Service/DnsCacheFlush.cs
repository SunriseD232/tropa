using System.Runtime.InteropServices;

namespace Tropa.Service;

/// <summary>
/// Сброс DNS-кэша Windows (то же, что «ipconfig /flushdns»), ADR-073. Условные адреса FakeIP из прошлого
/// подключения иначе живут в кэше Windows, и программы получают адрес, которого новое ядро не знает.
/// Это не изменение системы: кэш просто заполняется заново, журнал изменений и откат не нужны.
/// </summary>
internal static partial class DnsCacheFlush
{
    /// <summary>true — кэш сброшен. Ошибка подключению не мешает, поэтому только сообщаем о ней.</summary>
    public static bool TryFlush()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            return DnsFlushResolverCache();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [LibraryImport("dnsapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DnsFlushResolverCache();
}
