using Interceptor.Core;
using Interceptor.Core.Actions;
using Interceptor.Core.Datasets;

namespace GpsTrackerUltimateV1;

// TGUI slot names are not unique addresses. All selection and control
// operations are bound to the complete stream identity and generation.
internal sealed record CapturedWindow(StreamIdentity Identity, long Generation)
{
    public static CapturedWindow From<T>(DatasetRecord<T> record) => new(record.Identity, record.Generation);
    public bool Matches<T>(DatasetRecord<T> record) => record.Identity == Identity && record.Generation == Generation;
    public bool Matches(ActionTarget target) => target.Identity == Identity && target.Generation == Generation;
    public DatasetRecord<T>? Find<T>(IEnumerable<DatasetRecord<T>> records) => records.SingleOrDefault(record => Matches(record));
    public ActionTarget? FindAction(IEnumerable<ActionTarget> targets, string name) =>
        targets.SingleOrDefault(t => Matches(t) && t.InterfaceName == name);

    public string Label
    {
        get
        {
            static string Tail(string value) => value.Length > 12 ? value[^12..] : value;
            return $"{Tail(Identity.SessionId)}/{Tail(Identity.StreamId)} · g{Generation}";
        }
    }
}

internal sealed class WindowSelection
{
    private bool chosen;
    public CapturedWindow? Selected { get; private set; }

    // Only the first unambiguous window is selected automatically. Once the
    // operator has chosen an identity, loss/reset never selects a neighbor.
    public void Reconcile(IEnumerable<CapturedWindow> available, bool synchronized)
    {
        if (!synchronized) return;
        var windows = available.Distinct().ToArray();
        if (Selected is not null && !windows.Contains(Selected))
            Selected = null;
        if (!chosen && windows.Length == 1)
            Choose(windows[0]);
    }

    public void Choose(CapturedWindow window)
    {
        Selected = window;
        chosen = true;
    }

    public void Reset()
    {
        Selected = null;
        chosen = false;
    }
}

internal sealed record ConsoleWindowChoice(CapturedWindow Window, string Label)
{
    public override string ToString() => Label;
}

internal static class ConsoleDiscovery
{
    public static ConsoleWindowChoice[] Choices(IEnumerable<DatasetRecord<TelescienceReading>> records,
        ActionTarget[] targets) => records.Select(record =>
    {
        var window = CapturedWindow.From(record);
        var target = window.FindAction(targets, "Telesci");
        var state = record.Value.TelepadLinked == true ? "телепад связан" : "телепад не связан";
        var access = target is not null && TeleportWorkflow.CanConfigure(target) ? "управление" : "только чтение";
        var slot = target is null ? "" : $" [{target.WindowKey}]";
        return new ConsoleWindowChoice(window, $"Telesci{slot} · {state} · {access} · {window.Label}");
    }).OrderBy(choice => choice.Window.Identity.SourceId, StringComparer.Ordinal)
        .ThenBy(choice => choice.Window.Identity.SessionId, StringComparer.Ordinal)
        .ThenBy(choice => choice.Window.Identity.StreamId, StringComparer.Ordinal)
        .ThenBy(choice => choice.Window.Generation).ToArray();
}
