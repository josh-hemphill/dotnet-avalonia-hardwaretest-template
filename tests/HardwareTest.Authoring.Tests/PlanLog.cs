using OpenTap;
using OpenTap.Diagnostic;

namespace HardwareTest.Authoring.Tests;

/// The messages that OpenTAP logs while a plan runs.
internal sealed class PlanLog : TraceListener
{
    private readonly List<string> _lines = [];

    internal static IReadOnlyList<string> Of(TestPlan plan)
    {
        var listener = new PlanLog();
        Log.AddListener(listener);
        try { _ = plan.Execute(); Log.Flush(); }
        finally { Log.RemoveListener(listener); }
        return listener._lines;
    }

    public override void Write(string? message) { }
    public override void WriteLine(string? message) { }
    public override void TraceEvents(IEnumerable<Event> events) => _lines.AddRange(events.Select(item => item.Message));
}
