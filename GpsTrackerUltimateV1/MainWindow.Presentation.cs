using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace GpsTrackerUltimateV1;

public partial class MainWindow
{
    private const string NoTileCoordinates = "X —   Y —   Z —";
    private readonly DispatcherTimer tileHoverTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(240),
    };
    private Point3? hoveredTile;

    private void InitializeMapPresentation()
    {
        tileHoverTimer.Tick += ShowTileTooltip;
        Deactivated += (_, _) => ClearMapPointer();
        Closed += (_, _) => tileHoverTimer.Stop();
    }

    private void MapPointerMoved(object sender, MouseEventArgs e) => RefreshMapPointer();

    private void MapPointerLeft(object sender, MouseEventArgs e) => ClearMapPointer();

    private void RefreshMapPointer()
    {
        if (!IsActive || !Viewport.IsMouseOver || panStart is not null || tileMenu?.IsOpen == true ||
            TileAt(Mouse.GetPosition(Surface)) is not { } tile)
        {
            ClearMapPointer();
            return;
        }

        if (hoveredTile != tile)
        {
            hoveredTile = tile;
            var coordinates = $"X {tile.X}   Y {tile.Y}   Z {tile.Z}";
            CursorPosition.Text = coordinates;
            TileTooltipText.Text = coordinates;
        }

        if (TileTooltip.Visibility == Visibility.Visible)
            PlaceTileTooltip();
        else if (!tileHoverTimer.IsEnabled)
            tileHoverTimer.Start();
    }

    private void ShowTileTooltip(object? sender, EventArgs e)
    {
        tileHoverTimer.Stop();
        if (hoveredTile is null || !Viewport.IsMouseOver)
            return;

        TileTooltip.Visibility = Visibility.Visible;
        RefreshMapPointer();
    }

    private void PlaceTileTooltip()
    {
        const double offset = 13;
        const double margin = 4;
        var pointer = Mouse.GetPosition(MapHoverLayer);
        TileTooltip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = TileTooltip.DesiredSize;
        double right = MapHoverLayer.ActualWidth - size.Width - margin;
        double bottom = MapHoverLayer.ActualHeight - size.Height - margin;
        double left = pointer.X + offset > right ? pointer.X - offset - size.Width : pointer.X + offset;
        double top = pointer.Y + offset > bottom ? pointer.Y - offset - size.Height : pointer.Y + offset;
        Canvas.SetLeft(TileTooltip, Math.Clamp(left, margin, Math.Max(margin, right)));
        Canvas.SetTop(TileTooltip, Math.Clamp(top, margin, Math.Max(margin, bottom)));
    }

    private void ClearMapPointer()
    {
        if (hoveredTile is null)
            return;

        hoveredTile = null;
        tileHoverTimer.Stop();
        TileTooltip.Visibility = Visibility.Collapsed;
        CursorPosition.Text = NoTileCoordinates;
    }
}
