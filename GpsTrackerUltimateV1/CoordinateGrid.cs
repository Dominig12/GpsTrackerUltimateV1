using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace GpsTrackerUltimateV1;

public sealed class CoordinateGrid : FrameworkElement
{
    private const int Tile = IMapRenderer.Tile;
    private static readonly Typeface LabelFont = new("Consolas");
    private static readonly Brush GridColor = MakeBrush(0x24, 0x8B, 0xDD, 0xC8);
    private static readonly Brush GuideColor = MakeBrush(0x58, 0x8B, 0xDD, 0xC8);
    private static readonly Brush GuideShadow = MakeBrush(0x54, 0x09, 0x10, 0x18);
    private static readonly Brush TickColor = MakeBrush(0xB0, 0x9E, 0xE9, 0xD6);
    private static readonly Brush LabelColor = MakeBrush(0xFF, 0xD7, 0xF5, 0xED);
    private static readonly Brush LabelBackground = MakeBrush(0xDE, 0x0C, 0x17, 0x22);

    private int width, height;
    private double zoom = 1;
    private Rect visible;

    public void Update(int mapWidth, int mapHeight, double scale, Rect viewport)
    {
        if (width == mapWidth && height == mapHeight && zoom == scale && visible == viewport)
            return;

        width = mapWidth;
        height = mapHeight;
        zoom = scale;
        visible = viewport;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (width < 1 || height < 1 || zoom <= 0)
            return;

        var area = Rect.Intersect(visible, new Rect(0, 0, (double)width * Tile, (double)height * Tile));
        if (area.IsEmpty || area.Width <= 0 || area.Height <= 0)
            return;

        double unit = 1 / zoom;
        double tileSize = Tile * zoom;
        int major = GridStep(100 / tileSize);
        int minor = major;
        if (major % 5 == 0 && major * tileSize / 5 >= 25)
            minor = major / 5;
        else if (major % 2 == 0)
            minor = major / 2;

        double xMin = area.Left / Tile + .5;
        double xMax = area.Right / Tile + .5;
        // BYOND numbers rows from the bottom. The lines pass through tile centers.
        double yMin = height + .5 - area.Bottom / Tile;
        double yMax = height + .5 - area.Top / Tile;
        int[] columns = VisibleTicks(xMin, xMax, major, width).ToArray();
        int[] rows = VisibleTicks(yMin, yMax, major, height).ToArray();

        dc.PushClip(new RectangleGeometry(area));
        if (minor != major)
        {
            var faint = new Pen(GridColor, unit);
            foreach (int x in VisibleTicks(xMin, xMax, minor, width).Where(x => x % major != 0))
                DrawColumn(dc, faint, area, TileCenterX(x));
            foreach (int y in VisibleTicks(yMin, yMax, minor, height).Where(y => y % major != 0))
                DrawRow(dc, faint, area, TileCenterY(y));
        }

        var shadow = new Pen(GuideShadow, 2 * unit);
        var guide = new Pen(GuideColor, unit);
        foreach (int x in columns)
        {
            double at = TileCenterX(x);
            DrawColumn(dc, shadow, area, at);
            DrawColumn(dc, guide, area, at);
        }
        foreach (int y in rows)
        {
            double at = TileCenterY(y);
            DrawRow(dc, shadow, area, at);
            DrawRow(dc, guide, area, at);
        }

        var intersection = new Pen(TickColor, unit);
        double radius = 3 * unit;
        foreach (int y in rows)
        {
            double row = TileCenterY(y);
            foreach (int x in columns)
            {
                double column = TileCenterX(x);
                dc.DrawLine(intersection, new Point(column - radius, row), new Point(column + radius, row));
                dc.DrawLine(intersection, new Point(column, row - radius), new Point(column, row + radius));
            }
        }

        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (int x in columns)
            DrawLabel(dc, area, $"X {x}", TileCenterX(x), horizontal: true, unit, pixelsPerDip);
        foreach (int y in rows)
            DrawLabel(dc, area, $"Y {y}", TileCenterY(y), horizontal: false, unit, pixelsPerDip);
        dc.Pop();
    }

    private static void DrawColumn(DrawingContext dc, Pen pen, Rect area, double x) =>
        dc.DrawLine(pen, new Point(x, area.Top), new Point(x, area.Bottom));

    private static void DrawRow(DrawingContext dc, Pen pen, Rect area, double y) =>
        dc.DrawLine(pen, new Point(area.Left, y), new Point(area.Right, y));

    private static void DrawLabel(DrawingContext dc, Rect area, string value, double at, bool horizontal,
        double unit, double pixelsPerDip)
    {
        var text = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            LabelFont, 11 * unit, LabelColor, pixelsPerDip);
        double inset = 5 * unit;
        double padding = 4 * unit;
        double labelWidth = text.Width + padding * 2;
        double labelHeight = text.Height + 4 * unit;
        double x = horizontal ? at - labelWidth / 2 : area.Left + inset;
        double y = horizontal ? area.Top + inset : at - labelHeight / 2;
        if (!area.Contains(new Rect(x, y, labelWidth, labelHeight)) ||
            (!horizontal && y < area.Top + 25 * unit))
            return;

        dc.DrawRoundedRectangle(LabelBackground, null, new Rect(x, y, labelWidth, labelHeight), 3 * unit, 3 * unit);
        dc.DrawText(text, new Point(x + padding, y + 2 * unit));
    }

    private static double TileCenterX(int x) => (x - .5) * Tile;
    private double TileCenterY(int y) => (height - y + .5) * Tile;

    private static IEnumerable<int> VisibleTicks(double from, double to, int step, int limit)
    {
        long first = Math.Max(step, (long)Math.Ceiling(from / step) * step);
        int last = Math.Min(limit, (int)Math.Floor(to));
        for (long value = first; value <= last; value += step)
            yield return (int)value;
    }

    private static int GridStep(double minimum)
    {
        int magnitude = 1;
        while (minimum > magnitude * 10)
            magnitude *= 10;

        if (minimum <= magnitude)
            return magnitude;
        if (minimum <= magnitude * 2)
            return magnitude * 2;
        return minimum <= magnitude * 5 ? magnitude * 5 : magnitude * 10;
    }

    private static Brush MakeBrush(byte alpha, byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        return brush;
    }
}
