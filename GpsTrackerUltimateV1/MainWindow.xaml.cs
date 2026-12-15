using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace GpsTrackerUltimateV1;

public partial class MainWindow : Window
{
    private const double MinZoom = .01;
    private const double MaxZoom = 4;
    private const int TileSize = IMapRenderer.Tile;
    private const int ChunkSize = IMapRenderer.Chunk * TileSize;

    private IMapRenderer? map;
    private readonly Dictionary<(int X, int Y), (Image Image, int Lod)> chunks = new();
    private readonly WeightedLru<(IMapRenderer Map, int X, int Y, int Lod), BitmapSource> decoded = new(96L * 1024 * 1024);
    private bool ready;
    private bool rendering, renderAgain, busy;
    private Point? pan, panStart;
    private bool panMoved;
    private ContextMenu? tileMenu;
    private Point3? selected;

    public MainWindow()
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        previewTimer.Tick += async (_, _) =>
        {
            previewTimer.Stop();
            if (!busy)
                await RefreshPreview();
        };
        ready = true;
        InitializeMapPresentation();
        InitializeNavigation();
        Closed += (_, _) => previewTimer.Stop();
    }

    private async Task RenderVisible()
    {
        if (rendering)
        {
            renderAgain = true;
            return;
        }

        rendering = true;
        try
        {
            do
            {
                renderAgain = false;
                var current = map;
                if (current is null)
                    return;

                double scale = Scale.ScaleX;
                int lod = Math.Clamp((int)Math.Floor(Math.Log2(1 / scale)), 0, IMapRenderer.MaxLod);
                double chunkExtent = ChunkSize * scale;
                int left = Math.Max(0, (int)(Viewport.HorizontalOffset / chunkExtent) - 1);
                int top = Math.Max(0, (int)(Viewport.VerticalOffset / chunkExtent) - 1);
                int right = Math.Min((current.Width - 1) / IMapRenderer.Chunk,
                    (int)((Viewport.HorizontalOffset + Viewport.ViewportWidth) / chunkExtent) + 1);
                int bottom = Math.Min((current.Height - 1) / IMapRenderer.Chunk,
                    (int)((Viewport.VerticalOffset + Viewport.ViewportHeight) / chunkExtent) + 1);

                foreach (var key in chunks.Keys.Where(k => k.X < left || k.X > right || k.Y < top || k.Y > bottom).ToArray())
                {
                    Tiles.Children.Remove(chunks[key].Image);
                    chunks.Remove(key);
                }

                var visibleChunks = from y in Enumerable.Range(top, Math.Max(0, bottom - top + 1))
                                    from x in Enumerable.Range(left, Math.Max(0, right - left + 1))
                                    where !chunks.TryGetValue((x, y), out var drawn) || drawn.Lod != lod
                                    orderby Math.Abs(x - (left + right) / 2.0) + Math.Abs(y - (top + bottom) / 2.0)
                                    select (X: x, Y: y);

                foreach (var batch in visibleChunks.ToArray().Chunk(8))
                {
                    var missing = batch.Where(k => !decoded.TryGet((current, k.X, k.Y, lod), out _)).ToArray();
                    if (missing.Length > 0)
                    {
                        var loaded = await Task.Run(() =>
                            missing.Select(k => (k.X, k.Y, Bitmap: current.Render(k.X, k.Y, lod))).ToArray());
                        foreach (var entry in loaded)
                        {
                            var bitmap = entry.Bitmap;
                            decoded.Put((current, entry.X, entry.Y, lod), bitmap,
                                (long)bitmap.PixelWidth * bitmap.PixelHeight * 4);
                        }
                    }

                    if (!ReferenceEquals(map, current))
                    {
                        renderAgain = true;
                        break;
                    }

                    foreach (var key in batch)
                    {
                        if (!decoded.TryGet((current, key.X, key.Y, lod), out var bitmap))
                            continue;

                        if (!chunks.TryGetValue(key, out var drawn))
                        {
                            var image = new Image
                            {
                                Width = Math.Min(ChunkSize, current.Width * TileSize - key.X * ChunkSize),
                                Height = Math.Min(ChunkSize, current.Height * TileSize - key.Y * ChunkSize),
                                Stretch = Stretch.Fill,
                            };
                            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
                            Canvas.SetLeft(image, key.X * ChunkSize);
                            Canvas.SetTop(image, key.Y * ChunkSize);
                            Tiles.Children.Add(image);
                            drawn = (image, lod);
                        }
                        drawn.Image.Source = bitmap;
                        chunks[key] = (drawn.Image, lod);
                    }

                    // Let input and layout run between batches, even when every chunk is cached.
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (renderAgain)
                        break;
                }
            } while (renderAgain);
        }
        catch (Exception ex)
        {
            MapStatus.Text = "Не удалось показать фрагмент карты.";
            MapStatus.ToolTip = ex.Message;
        }
        finally
        {
            rendering = false;
        }
    }

    private async void ViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        DrawMarkers();
        await RenderVisible();
    }

    private ScrollContentPresenter? ContentViewport()
    {
        Viewport.ApplyTemplate();
        return Viewport.Template.FindName("PART_ScrollContentPresenter", Viewport) as ScrollContentPresenter;
    }

    private void Zoom(double factor, Point? anchor = null)
    {
        if (surfaceSize.Width == 0 || ContentViewport() is not { } presenter)
            return;

        double next = Math.Clamp(Scale.ScaleX * factor, MinZoom, MaxZoom);
        if (next == Scale.ScaleX)
            return;

        Viewport.UpdateLayout();
        var screen = anchor ?? new Point(presenter.ActualWidth / 2, presenter.ActualHeight / 2);
        var world = presenter.TranslatePoint(screen, Surface);
        Scale.ScaleX = Scale.ScaleY = next;

        // ScrollViewer clamps against the old extent until layout has run.
        Viewport.UpdateLayout();
        var projected = Surface.TranslatePoint(world, presenter);
        double x = MapZoomMath.CorrectOffset(Viewport.HorizontalOffset, projected.X, screen.X, Viewport.ScrollableWidth);
        double y = MapZoomMath.CorrectOffset(Viewport.VerticalOffset, projected.Y, screen.Y, Viewport.ScrollableHeight);
        Viewport.ScrollToHorizontalOffset(x);
        Viewport.ScrollToVerticalOffset(y);
        if (FollowGps.IsChecked == true && lastFollow is { } followed)
            Center(followed);

        Viewport.UpdateLayout();
        DrawMarkers();
        _ = RenderVisible();
    }

    private void ZoomIn(object sender, RoutedEventArgs e) => Zoom(1.25);
    private void ZoomOut(object sender, RoutedEventArgs e) => Zoom(.8);

    private void MapWheel(object sender, MouseWheelEventArgs e)
    {
        if (ContentViewport() is { } presenter)
            Zoom(Math.Pow(1.25, e.Delta / 120.0), e.GetPosition(presenter));
        e.Handled = true;
    }

    private void Center(Point3 point)
    {
        if (surfaceSize.Width == 0 || point.Z != Level)
            return;

        double tileExtent = TileSize * Scale.ScaleX;
        Viewport.ScrollToHorizontalOffset((point.X - .5) * tileExtent - Viewport.ViewportWidth / 2);
        Viewport.ScrollToVerticalOffset((surfaceSize.Height - point.Y + .5) * tileExtent - Viewport.ViewportHeight / 2);
    }

    // Leave a pixel for scroll extent rounding.
    private double FitZoom() => Math.Clamp(
        Math.Min((Viewport.ActualWidth - 1) / Surface.Width, (Viewport.ActualHeight - 1) / Surface.Height),
        MinZoom, MaxZoom);

    private void FitMap(object sender, RoutedEventArgs e)
    {
        if (surfaceSize.Width > 0)
            Zoom(FitZoom() / Scale.ScaleX);
    }

    private void StartPan(object sender, MouseButtonEventArgs e)
    {
        if (surfaceSize.Width == 0)
            return;

        panStart = pan = e.GetPosition(Viewport);
        panMoved = false;
        ClearMapPointer();
        Surface.CaptureMouse();
        e.Handled = true;
    }

    private void EndPan(object sender, MouseButtonEventArgs e)
    {
        var tile = TileAt(e.GetPosition(Surface));
        bool inspect = panStart is not null && !panMoved;
        pan = panStart = null;
        Surface.ReleaseMouseCapture();
        e.Handled = true;

        if (inspect && tile is { } point)
            ShowTileMenu(point);
    }

    private void Pan(object sender, MouseEventArgs e)
    {
        if (pan is not { } previous || panStart is not { } start || e.RightButton != MouseButtonState.Pressed)
            return;

        var position = e.GetPosition(Viewport);
        if (!panMoved)
        {
            if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            panMoved = true;
            FollowGps.IsChecked = false;
        }

        Viewport.ScrollToHorizontalOffset(Viewport.HorizontalOffset + previous.X - position.X);
        Viewport.ScrollToVerticalOffset(Viewport.VerticalOffset + previous.Y - position.Y);
        pan = position;
    }

    private void PanCaptureLost(object sender, MouseEventArgs e) => pan = panStart = null;

    private Point3? TileAt(Point position)
    {
        if (!(position.X >= 0 && position.X < Surface.Width && position.Y >= 0 && position.Y < Surface.Height))
            return null;

        int x = (int)(position.X / TileSize) + 1;
        int y = surfaceSize.Height - (int)(position.Y / TileSize);
        return new Point3(x, y, Level);
    }

    private void PickPoint(object sender, MouseButtonEventArgs e)
    {
        if (TileAt(e.GetPosition(Surface)) is { } point)
            Select(point);
    }

    private void ShowTileMenu(Point3 point)
    {
        if (tileMenu is not null)
            tileMenu.IsOpen = false;

        var menu = new ContextMenu { PlacementTarget = Surface, Placement = PlacementMode.MousePoint, MaxHeight = 520 };
        tileMenu = menu;
        menu.Items.Add(new MenuItem { Header = $"Клетка {point.X}, {point.Y} · Z {point.Z}", IsEnabled = false });
        var selectItem = new MenuItem { Header = "Выбрать как цель телепортации" };
        selectItem.Click += (_, _) =>
        {
            Select(point);
            TelepadTab.IsSelected = true;
        };
        menu.Items.Add(selectItem);
        menu.Items.Add(CopyMenuItem("Копировать координаты", $"{point.X} {point.Y} {point.Z}"));
        if (tileIndexes.TryGetValue(point.Z, out var index))
        {
            menu.Items.Add(new Separator());
            var atoms = index.At(point.X, point.Y);
            if (atoms.Count == 0)
                menu.Items.Add(new MenuItem { Header = "Клетка космоса", IsEnabled = false });

            foreach (var group in atoms.GroupBy(a => a.Category).OrderBy(g => g.Key switch { "area" => 2, "turf" => 1, _ => 0 }))
            {
                string name = group.Key switch { "area" => "Область", "turf" => "Поверхность", "obj" => "Объекты", _ => group.Key };
                var category = new MenuItem { Header = $"{name} ({group.Count()})" };
                foreach (var atom in group)
                {
                    var item = new MenuItem { Header = atom.Label, ToolTip = atom.TypePath };
                    item.Items.Add(new MenuItem { Header = atom.TypePath, IsEnabled = false });
                    item.Items.Add(CopyMenuItem("Копировать путь типа", atom.TypePath));
                    if (!string.IsNullOrWhiteSpace(atom.Overrides))
                    {
                        var properties = new MenuItem { Header = "Свойства в DMM" };
                        properties.Click += (_, _) => MessageBox.Show(this, atom.Overrides, atom.TypePath);
                        item.Items.Add(properties);
                    }
                    category.Items.Add(item);
                }
                menu.Items.Add(category);
            }
        }
        else if (map is not null)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "Сведения о клетке недоступны", IsEnabled = false });
        }

        foreach (var marker in gpsMarkers.Where(m => m.Point == point))
            menu.Items.Add(new MenuItem { Header = $"GPS · {marker.Label}", IsEnabled = false });

        menu.IsOpen = true;
    }

    private MenuItem CopyMenuItem(string title, string value)
    {
        var item = new MenuItem { Header = title };
        item.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(value);
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                MapStatus.Text = "Буфер обмена недоступен.";
            }
        };
        return item;
    }

    private void Select(Point3 point) => Destination.Text = $"{point.X} {point.Y} {point.Z}";

    private void DrawMarkers()
    {
        if (!ready)
            return;

        Point3? pad = null;
        try
        {
            pad = Parse(Origin.Text);
        }
        catch (FormatException)
        {
        }

        double scale = Scale.ScaleX;
        var visible = new Rect(Viewport.HorizontalOffset / scale, Viewport.VerticalOffset / scale,
            Math.Max(0, Viewport.ViewportWidth / scale), Math.Max(0, Viewport.ViewportHeight / scale));
        GridOverlay.Update(surfaceSize.Width, surfaceSize.Height, scale, visible);
        Markers.Update(gpsMarkers, surfaceSize.Width, surfaceSize.Height, Level, scale, visible, pad, selected, jumpPlan);
        RefreshMapPointer();
    }
}
