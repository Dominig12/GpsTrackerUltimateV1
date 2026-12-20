using Interceptor.Core;
using Interceptor.Core.Datasets;

namespace GpsTrackerUltimateV1;

internal enum GpsTrackingState
{
    SourceUnavailable,
    SignalUnavailable,
    AmbiguousTag,
    MissingTag,
    Located,
}

internal sealed class GpsTrackedTarget(CapturedWindow source, bool isSignal, string? tag)
{
    private bool ambiguous;

    public bool IsSignal { get; } = isSignal;
    public string? Tag { get; } = tag;

    public (GpsTrackingState State, Point3? Position) Locate(DatasetRecord<GpsReading>? reading)
    {
        if (reading is null || !source.Matches(reading) || reading.Value.Powered != true)
            return (GpsTrackingState.SourceUnavailable, null);

        if (!IsSignal)
            return GetPosition(reading.Value.Position) is { } own
                ? (GpsTrackingState.Located, own)
                : (GpsTrackingState.SignalUnavailable, null);

        if (string.IsNullOrWhiteSpace(Tag))
            return (GpsTrackingState.MissingTag, null);

        // The game publishes remote tags and coordinates without a device ID.
        // After a collision the original device must be selected again.
        var matches = (reading.Value.Signals ?? []).Where(x => x.Tag == Tag).Take(2).ToArray();
        ambiguous |= matches.Length > 1;
        if (ambiguous)
            return (GpsTrackingState.AmbiguousTag, null);

        return matches.Length == 1 && GetPosition(matches[0].Position) is { } position
            ? (GpsTrackingState.Located, position)
            : (GpsTrackingState.SignalUnavailable, null);
    }

    public static Point3? GetPosition(Coordinates? value) =>
        value is { X: > 0, Y: > 0, Z: > 0 } ? new(value.X, value.Y, value.Z) : null;
}

