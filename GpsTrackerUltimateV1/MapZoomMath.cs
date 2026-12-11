namespace GpsTrackerUltimateV1;
public static class MapZoomMath
{
    // After layout, measure where the original world point now appears in
    // the scroll content presenter; correct the offset by that exact delta.
    public static double CorrectOffset(double currentOffset,double projected,double anchor,double scrollable)
        =>Math.Clamp(currentOffset+projected-anchor,0,Math.Max(0,scrollable));
}
