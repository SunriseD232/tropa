using Tropa.Core.Model;
using Tropa.Core.Routing;

namespace Tropa.Infrastructure;

/// <summary>
/// Подсказка «сайты напрямую не открываются» (ADR-076). Журнал 2026-12-04: у установок с маршрутом «Только
/// заблокированное» тысячи прямых соединений висят до таймаута — скорее всего, заблокированные сайты, которых нет
/// в списках. Сайты в подсказке не называем и никуда не отправляем: только число и что можно сделать.
/// </summary>
public sealed partial class TropaEngine
{
    /// <summary>Сколько таймаутов напрямую за <see cref="DirectHintWindow"/> — повод подсказать.</summary>
    internal const int DirectHintThreshold = 30;

    internal static readonly TimeSpan DirectHintWindow = TimeSpan.FromMinutes(10);

    internal const string DirectHintText =
        "Много сайтов напрямую не отвечают — возможно, они заблокированы, но их нет в списках вашего маршрута. "
        + "Попробуйте маршрут «Всё, кроме российского» или добавьте нужный сайт в свой маршрут.";

    private readonly Queue<DateTimeOffset> _directTimeouts = new();
    private bool _directHintShown;

    /// <summary>Строка ядра — таймаут прямого соединения (не DNS и не «нет сети»).</summary>
    internal static bool IsDirectTimeout(string line) =>
        line.Contains("outbound/direct[direct]", StringComparison.Ordinal)
        && line.Contains("i/o timeout", StringComparison.Ordinal)
        && line.Contains("open connection", StringComparison.Ordinal);

    private void OnLogForDirectHint(string line)
    {
        if (_directHintShown || Status.State != ConnectionState.Connected || NoNetwork || !IsDirectTimeout(line))
            return;
        if (RouteBook.Effective(State.Settings).Preset is not (RoutePreset.BlockedOnly or RoutePreset.ItemsOnly))
            return;
        var now = _now();
        lock (_directTimeouts)
        {
            _directTimeouts.Enqueue(now);
            while (_directTimeouts.Count > 0 && now - _directTimeouts.Peek() > DirectHintWindow)
                _directTimeouts.Dequeue();
            if (_directTimeouts.Count < DirectHintThreshold)
                return;
            _directHintShown = true;
            _directTimeouts.Clear();
        }

        // Важные сообщения (резерв, «нет сети», сбой сервера) не перебиваем.
        if (Status.Message is null)
            SetStatus(Status with { Message = DirectHintText });
    }

    /// <summary>Новое подключение — подсказку можно показать снова (раз за подключение).</summary>
    private void ResetDirectHint()
    {
        lock (_directTimeouts)
        {
            _directTimeouts.Clear();
            _directHintShown = false;
        }
    }
}
