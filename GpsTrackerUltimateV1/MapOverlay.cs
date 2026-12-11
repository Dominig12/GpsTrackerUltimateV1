using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace GpsTrackerUltimateV1;

public sealed record MapMarker(Point3 Point, string Label, Brush Color);

public sealed class MapOverlay : FrameworkElement
{
    internal static readonly Brush SignalBrush = FrozenBrush(0x77, 0xDF, 0xC4);
    internal static readonly Brush SourceBrush = FrozenBrush(0x86, 0xC7, 0xFF);
    internal static readonly Brush FollowBrush = FrozenBrush(0xF7, 0xD0, 0x76);

    private static readonly Brush TargetBrush = FrozenBrush(0xF4, 0xB1, 0x76);
    private static readonly Brush LabelBackground = FrozenBrush(0x10, 0x17, 0x20, 0xEC);
    private static readonly Brush PlanBackground = FrozenBrush(0xF7, 0xD0, 0x76, 0x35);
    private static readonly Typeface Font = new("Segoe UI");

    private MapMarker[] markers = [];
    private int width, height, level;
    private double zoom = 1;
    private Rect visible;
    private Point3? origin, target;
    private CalibrationPlan? plan;

    public void Update(MapMarker[] values, int mapWidth, int mapHeight, int z, double scale, Rect viewport,
        Point3? pad, Point3? destination, CalibrationPlan? calibration)
    {
        markers = values;
        width = mapWidth;
        height = mapHeight;
        level = z;
        zoom = Math.Max(scale, .01);
        visible = viewport;
        origin = pad;
        target = destination;
        plan = calibration;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (width <= 0 || height <= 0)
            return;

        double unit = 1 / zoom;
        if (plan is { } trial && trial.Aim.Sector == level)
        {
            var bounds = new Rect((trial.MinX - 1) * 32, (height - trial.MaxY) * 32,
                (trial.MaxX - trial.MinX + 1) * 32, (trial.MaxY - trial.MinY + 1) * 32);
            dc.DrawRectangle(PlanBackground, new Pen(FollowBrush, unit), bounds);
        }

        if (origin is { } pad && target is { } destination && OnMap(pad) && OnMap(destination))
        {
            var guide = new Pen(TargetBrush, unit) { DashStyle = DashStyles.Dash };
            dc.DrawLine(guide, ToScreen(pad), ToScreen(destination));
        }

        var extent = visible;
        extent.Inflate(160 * unit, 38 * unit);
        var visibleMarkers = new List<(MapMarker Marker, Point At)>();
        void AddMarker(MapMarker marker)
        {
            if (!OnMap(marker.Point))
                return;
            var at = ToScreen(marker.Point);
            if (extent.Contains(at))
                visibleMarkers.Add((marker, at));
        }

        foreach (var marker in markers.Where(m => m.Color == SignalBrush))
            AddMarker(marker);
        foreach (var marker in markers.Where(m => m.Color != SignalBrush))
            AddMarker(marker);
        if (origin is { } originPoint)
            AddMarker(new(originPoint, "Телепад", SourceBrush));
        if (target is { } targetPoint)
            AddMarker(new(targetPoint, "Цель", TargetBrush));

        var outline = new Pen(LabelBackground, 2 * unit);
        foreach (var (marker, at) in visibleMarkers)
        {
            double radius = (marker.Color == SignalBrush ? 4 : 6) * unit;
            dc.DrawEllipse(marker.Color, outline, at, radius, radius);
            if (marker.Color == FollowBrush || marker.Color == TargetBrush)
                dc.DrawEllipse(null, new Pen(marker.Color, unit), at, radius + 3 * unit, radius + 3 * unit);
        }

        var labels = new List<Rect>();
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (int i = visibleMarkers.Count - 1; i >= 0; i--)
        {
            var (marker, point) = visibleMarkers[i];
            if (zoom < .3 && marker.Color == SignalBrush)
                continue;

            var text = new FormattedText(marker.Label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                Font, 12 * unit, Brushes.White, dpi)
            {
                MaxTextWidth = 154 * unit,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            var at = new Point(point.X + 13 * unit, point.Y - text.Height / 2);
            var box = new Rect(at.X - 4 * unit, at.Y - 1 * unit, text.Width + 8 * unit, text.Height + 2 * unit);
            if (labels.Any(rect => rect.IntersectsWith(box)))
                continue;
            labels.Add(box);
            dc.DrawRoundedRectangle(LabelBackground, null, box, 4 * unit, 4 * unit);
            dc.DrawText(text, at);
        }
    }

    private Point ToScreen(Point3 point) => new((point.X - .5) * 32, (height - point.Y + .5) * 32);

    private bool OnMap(Point3 point) =>
        point.Z == level && point.X >= 1 && point.X <= width && point.Y >= 1 && point.Y <= height;

    private static Brush FrozenBrush(byte red, byte green, byte blue, byte alpha = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        return brush;
    }
}
