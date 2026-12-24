#pragma warning disable
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Text;

namespace Farol.Tools.Infrastructure;

internal sealed class GcDiag : EventListener
{
    public static readonly GcDiag Instance = new();
    private DateTime _last, _begin;
    private StringBuilder _line = new();

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
        {
            EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        var name = e.EventName ?? "";
        if (name.Contains("AllocationTick") || name.Contains("CreateSegment") || name.Contains("Finalize"))
        {
            return;
        }

        lock (this)
        {
            if (_line is null) return;
            if (name.StartsWith("GCSuspendEEBegin"))
            {
                _begin = _last = e.TimeStamp;
                _line.Clear();
            }

            var ms = (e.TimeStamp - _last).TotalMilliseconds;
            _last = e.TimeStamp;
            var detail = name.StartsWith("GCGlobalHeapHistory") || name.StartsWith("GCPerHeapHistory") ? "" : string.Join(',', (e.Payload ?? new([])).Select(p => Convert.ToString(p, CultureInfo.InvariantCulture)));
            _line.Append(CultureInfo.InvariantCulture, $" | +{ms:F2} {name}({detail})");
            if (name.StartsWith("GCRestartEEEnd"))
            {
                Console.Error.WriteLine($"GCDIAG {(e.TimeStamp - _begin).TotalMilliseconds:F1}{_line}");
                _line.Clear();
            }
        }
    }
}
