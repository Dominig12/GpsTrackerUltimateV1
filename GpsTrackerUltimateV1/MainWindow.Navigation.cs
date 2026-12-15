using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace GpsTrackerUltimateV1;

public partial class MainWindow
{
    private static readonly SectorSize DefaultBlankSectorSize = new(255, 255);
    private readonly Dictionary<int, MapAssignment> assignments = new();
    private readonly SortedSet<int> mapSlots = new();
    private readonly Dictionary<int, IMapRenderer> sectors = new();
    private readonly Dictionary<int, DmmTileIndex> tileIndexes = new();
    private readonly Dictionary<int, SectorLoad> mapLoads = new();
    private readonly Dictionary<int, MapView> mapViews = new();
    private readonly Dictionary<int, SectorSize> expandedSectorSizes = new();
    private readonly SemaphoreSlim mapRenderSlot = new(1);
    private string? projectDme;
    private string? rendererPath;
    private SectorSize surfaceSize;
    private int displayedSector;
    private bool updatingSectorChoices;

    private int Level { get; set; } = MapCatalog.DefaultSector;

    private sealed record SectorLoad(CancellationTokenSource Request, bool Replace, bool UsesProjectDme);
    private readonly record struct SectorSize(int Width, int Height);
    private sealed record MapView(double Zoom, double Left, double Top, int Height, bool Fit);
    public sealed record SectorChoice(int Z, string? MapName);

    private void RestoreMaps() => ReadMapCatalog(keepActiveSector: false);

    private void ReloadMapCatalog(object sender, RoutedEventArgs e) => ReadMapCatalog(keepActiveSector: true);

    private void ReadMapCatalog(bool keepActiveSector)
    {
        try
        {
            bool newCatalog = !File.Exists(MapCatalog.DefaultPath);
            ApplyMapConfiguration(MapCatalog.Load(), keepActiveSector);
            if (newCatalog)
                SaveMapCatalog();
            else if (keepActiveSector)
                MapEditorStatus.Text = "Настройки карт перечитаны.";
        }
        catch (Exception ex)
        {
            UpdateSectorChoices();
            MapStatus.Text = "Не удалось открыть настройки карт.";
            MapStatus.ToolTip = ex.Message;
            MapEditorStatus.Text = ex.Message;
        }
    }

    private void ApplyMapConfiguration(MapConfiguration configuration, bool keepActiveSector)
    {
        foreach (int z in mapLoads.Keys.ToArray())
            CancelMapLoad(z);
        sectors.Clear();
        tileIndexes.Clear();
        assignments.Clear();
        mapSlots.Clear();
        mapSlots.UnionWith(configuration.Sectors);
        foreach (var entry in configuration.Assignments)
            assignments[entry.Z] = entry;

        projectDme = configuration.ProjectDme;
        rendererPath = configuration.RendererPath;
        UpdateProjectDmeStatus();
        SetNextSectorInput();

        int start = keepActiveSector || assignments.ContainsKey(Level)
            ? Level
            : assignments.Count > 0 ? assignments.Keys.Min() : mapSlots.Min;
        SwitchSector(start, CurrentGpsCenter(start));
        SetMapInputs(start);
    }

    private void SelectProjectDme(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Выберите проект BYOND",
            Filter = "Проект BYOND|*.dme",
            FileName = projectDme ?? "",
        };
        if (picker.ShowDialog(this) != true)
            return;

        projectDme = picker.FileName;
        foreach (int z in mapLoads.Where(entry => entry.Value.UsesProjectDme).Select(entry => entry.Key).ToArray())
            CancelMapLoad(z);
        foreach (var entry in assignments.Values.Where(entry => entry.Dme is null))
            InvalidateRenderedMap(entry.Z);
        UpdateProjectDmeStatus();
        if (assignments.TryGetValue(Level, out var assignment))
            PickRendererIfNeeded(assignment);
        if (SaveMapCatalog())
            MapEditorStatus.Text = "Проект BYOND сохранён.";
        SwitchSector(Level, CurrentGpsCenter(Level));
    }

    private void AddSector(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(MapZ.Text, out int z) || z < 1)
        {
            MapEditorStatus.Text = "Укажите положительный номер игрового Z.";
            return;
        }
        bool added = mapSlots.Add(z);
        BrowseSector(z);
        UpdateSectorChoices();
        SetMapInputs(z);
        SetNextSectorInput();
        if (!added)
            MapEditorStatus.Text = $"Сектор Z {z} уже добавлен.";
        else if (SaveMapCatalog())
            MapEditorStatus.Text = $"Добавлен пустой сектор Z {z}.";
    }

    private void LoadMap(object sender, RoutedEventArgs e)
    {
        int z = Level;
        if (!int.TryParse(DmmLayer.Text, out int layer) || layer < 1)
        {
            MapEditorStatus.Text = "Укажите положительный номер слоя DMM.";
            return;
        }

        assignments.TryGetValue(z, out var existing);
        var picker = new OpenFileDialog
        {
            Title = $"Выберите карту для Z {z}",
            Filter = "Карта BYOND|*.dmm",
            InitialDirectory = Path.GetDirectoryName(ResolveDme(existing) ?? ""),
            FileName = existing?.Dmm ?? "",
        };
        if (picker.ShowDialog(this) != true)
            return;

        var assignment = new MapAssignment(z, projectDme is null ? existing?.Dme : null, picker.FileName, null, layer);
        PickRendererIfNeeded(assignment);
        if (sectors.ContainsKey(z))
        {
            MapEditorStatus.Text = $"Проверка новой карты для Z {z}…";
            _ = PrepareMapAsync(assignment, replace: true);
            return;
        }

        assignments[z] = assignment;
        mapSlots.Add(z);
        InvalidateRenderedMap(z);

        if (SaveMapCatalog())
            MapEditorStatus.Text = ResolveDme(assignment) is null
                ? $"Карта для Z {z} назначена. Выберите проект BYOND."
                : $"Карта для Z {z} назначена.";
        if (Level == z)
        {
            SetMapInputs(z);
            SwitchSector(z, CurrentGpsCenter(z));
        }
        else
            UpdateSectorChoices();
        UpdateGpsPresentation();
    }

    private void PickRendererIfNeeded(MapAssignment assignment)
    {
        if (ResolveDme(assignment) is null || ResolveRenderer(assignment) is not null)
            return;

        var picker = new OpenFileDialog
        {
            Title = "Выберите исполняемый файл SpacemanDMM",
            Filter = "dmm-tools|dmm-tools.exe",
        };
        if (picker.ShowDialog(this) == true)
            rendererPath = picker.FileName;
    }

    private string? ResolveDme(MapAssignment? assignment) => assignment?.Dme ?? projectDme;

    private string? ResolveRenderer(MapAssignment assignment)
    {
        if (assignment.Exe is { } matching && File.Exists(matching))
            return matching;
        return rendererPath is { } configured && File.Exists(configured)
            ? configured
            : SpacemanDmmMap.FindExecutable();
    }

    private Task LoadAssignedMap(MapAssignment assignment) => PrepareMapAsync(assignment, replace: false);

    private async Task PrepareMapAsync(MapAssignment assignment, bool replace)
    {
        int z = assignment.Z;
        if (ResolveDme(assignment) is not { } dme)
            return;

        CancelMapLoad(z);
        using var request = new CancellationTokenSource();
        mapLoads[z] = new(request, replace, assignment.Dme is null);
        var token = request.Token;
        if (z == Level)
            ShowMapStatus();

        try
        {
            IMapRenderer renderer;
            DmmTileIndex? index = null;
            string? inspectError = null;
            await mapRenderSlot.WaitAsync(token);
            try
            {
                string executable = ResolveRenderer(assignment) ?? throw new IOException("Установите SpacemanDMM.");
                renderer = await Task.Run(
                    () => SpacemanDmmMap.OpenAsync(executable, dme, assignment.Dmm, assignment.Layer, token), token);
                try
                {
                    index = await Task.Run(() => DmmTileIndex.Load(assignment.Dmm, assignment.Layer, token), token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    inspectError = ex.Message;
                }
            }
            finally
            {
                mapRenderSlot.Release();
            }

            token.ThrowIfCancellationRequested();
            mapLoads.Remove(z);
            sectors[z] = renderer;
            tileIndexes.Remove(z);
            if (index is not null && index.Width == renderer.Width && index.Height == renderer.Height)
                tileIndexes[z] = index;
            else if (index is not null)
                inspectError = "Размеры индекса и изображения различаются.";

            if (replace)
            {
                assignments[z] = assignment;
                if (Level == z)
                    SetMapInputs(z);
                UpdateSectorChoices();
                if (SaveMapCatalog())
                    MapEditorStatus.Text = $"Карта для Z {z} обновлена.";
            }

            if (Level == z)
                ActivateMap(CurrentGpsCenter(z));
            UpdateGpsPresentation();
            if (inspectError is not null && Level == z)
                MapStatus.ToolTip = $"Инспектор объектов: {inspectError}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && (replace || Level == z))
            {
                if (Level == z)
                {
                    MapStatus.Text = replace
                        ? $"Не удалось заменить карту Z {z}."
                        : $"Не удалось открыть карту Z {z}.";
                    MapStatus.ToolTip = ex.Message;
                }
                MapEditorStatus.Text = replace
                    ? $"Z {z}: прежняя карта сохранена. {ex.Message}"
                    : ex.Message;
            }
        }
        finally
        {
            if (mapLoads.TryGetValue(z, out var current) && current.Request == request)
                mapLoads.Remove(z);
        }
    }

    private void CancelMapLoad(int z)
    {
        if (mapLoads.Remove(z, out var previous))
            previous.Request.Cancel();
    }

    private void InvalidateRenderedMap(int z)
    {
        CancelMapLoad(z);
        sectors.Remove(z);
        tileIndexes.Remove(z);
    }

    private void SwitchSector(int z, Point3? center = null)
    {
        if (z < 1)
            return;

        if (Level != z)
        {
            if (mapLoads.TryGetValue(Level, out var load) && !load.Replace)
                CancelMapLoad(Level);
            Level = z;
            SetMapInputs(z);
        }

        ActivateMap(center);
        UpdateSectorChoices();
        if (map is null && !mapLoads.ContainsKey(z) && assignments.TryGetValue(z, out var entry))
            _ = LoadAssignedMap(entry);
    }

    private MapView CurrentMapView() => new(Scale.ScaleX, Viewport.HorizontalOffset, Viewport.VerticalOffset,
        surfaceSize.Height, Math.Abs(Scale.ScaleX - FitZoom()) < .000001);

    private SectorSize BlankSectorSize(int z) => expandedSectorSizes.GetValueOrDefault(z, DefaultBlankSectorSize);

    private void IncludeGpsPosition(Point3 point)
    {
        var size = BlankSectorSize(point.Z);
        if (point.X > size.Width || point.Y > size.Height)
            expandedSectorSizes[point.Z] = new(Math.Max(size.Width, point.X), Math.Max(size.Height, point.Y));
    }

    private void UpdateSectorSurface()
    {
        sectors.TryGetValue(Level, out var entry);
        var size = entry is null ? BlankSectorSize(Level) : new SectorSize(entry.Width, entry.Height);
        bool sectorChanged = displayedSector != Level;
        bool rendererChanged = !ReferenceEquals(map, entry);
        if (!sectorChanged && !rendererChanged && surfaceSize == size)
            return;

        var currentView = displayedSector > 0 ? CurrentMapView() : null;
        if (sectorChanged && currentView is not null)
            mapViews[displayedSector] = currentView;
        var view = sectorChanged ? mapViews.GetValueOrDefault(Level) : currentView;

        if (rendererChanged)
        {
            map = entry;
            chunks.Clear();
            Tiles.Children.Clear();
        }

        displayedSector = Level;
        surfaceSize = size;
        Surface.Width = (double)size.Width * TileSize;
        Surface.Height = (double)size.Height * TileSize;
        bool fit = view?.Fit ?? (entry is null);
        Scale.ScaleX = Scale.ScaleY = fit ? FitZoom() : view?.Zoom ?? .5;
        Viewport.UpdateLayout();

        if (view is null || fit)
        {
            Center(new((size.Width - 1) / 2 + 1, (size.Height - 1) / 2 + 1, Level));
        }
        else
        {
            Viewport.ScrollToHorizontalOffset(view.Left);
            // BYOND Y starts at the southern edge, while the viewport measures offset from the top.
            Viewport.ScrollToVerticalOffset(view.Top + (size.Height - view.Height) * view.Zoom * TileSize);
        }
    }

    private void ActivateMap(Point3? center = null)
    {
        UpdateSectorSurface();
        if (center is { } point)
            Center(point);
        ShowMapStatus();
        DrawMarkers();
        QueuePreview();
        _ = RenderVisible();
    }

    private void ShowMapStatus()
    {
        MapStatus.ToolTip = map?.Description;
        if (mapLoads.ContainsKey(Level))
        {
            MapStatus.Text = $"Подготовка карты Z {Level}…";
            return;
        }

        if (!assignments.TryGetValue(Level, out var assignment))
        {
            MapStatus.Text = $"Z {Level} · Для добавления DMM откройте «Карты»";
            return;
        }

        string name = Path.GetFileNameWithoutExtension(assignment.Dmm);
        MapStatus.Text = map is not null
            ? $"{name} · {map.Width} × {map.Height}"
            : ResolveDme(assignment) is null ? $"{name} · выберите проект BYOND" : name;
    }

    private void SetMapInputs(int z)
    {
        var assignment = assignments.GetValueOrDefault(z);
        DmmLayer.Text = (assignment?.Layer ?? 1).ToString();
        SectorMapStatus.Text = assignment is null
            ? $"Z {z} · карта не назначена"
            : $"Z {z} · {Path.GetFileName(assignment.Dmm)}";
        SectorMapStatus.ToolTip = assignment?.Dmm;
    }

    private void SetNextSectorInput()
    {
        int next = MapCatalog.DefaultSector;
        while (mapSlots.Contains(next))
            next++;
        MapZ.Text = next.ToString();
    }

    private void UpdateProjectDmeStatus()
    {
        ProjectDmeStatus.Text = projectDme is null ? "Проект BYOND не выбран" : Path.GetFileName(projectDme);
        ProjectDmeStatus.ToolTip = projectDme;
    }

    private void UpdateSectorChoices()
    {
        SectorChoice[] choices = mapSlots.Append(Level).Distinct().Order()
            .Select(z => new SectorChoice(z, Path.GetFileNameWithoutExtension(assignments.GetValueOrDefault(z)?.Dmm)))
            .ToArray();
        updatingSectorChoices = true;
        try
        {
            if (SectorChoices.ItemsSource is SectorChoice[] previous && previous.SequenceEqual(choices))
                choices = previous;
            else
                SectorChoices.ItemsSource = choices;
            SectorChoices.SelectedItem = choices.First(entry => entry.Z == Level);
        }
        finally
        {
            updatingSectorChoices = false;
        }
    }

    private void SectorSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ready && !updatingSectorChoices && SectorChoices.SelectedItem is SectorChoice entry)
            BrowseSector(entry.Z);
    }

    private void PreviousSector(object sender, RoutedEventArgs e)
    {
        if (mapSlots.Count != 0)
            BrowseSector(mapSlots.Where(z => z < Level).DefaultIfEmpty(mapSlots.Max).Max());
    }

    private void NextSector(object sender, RoutedEventArgs e)
    {
        if (mapSlots.Count != 0)
            BrowseSector(mapSlots.Where(z => z > Level).DefaultIfEmpty(mapSlots.Min).Min());
    }

    private void BrowseSector(int z)
    {
        if (Level == z)
            return;
        FollowGps.IsChecked = false;
        SwitchSector(z);
    }

    private void ForgetSector(object sender, RoutedEventArgs e)
    {
        int z = Level;
        if (!assignments.ContainsKey(z))
        {
            MapEditorStatus.Text = $"Для Z {z} карта ещё не назначена.";
            return;
        }
        if (MessageBox.Show(this, $"Убрать карту сектора Z {z}?", "Карта сектора",
            MessageBoxButton.OKCancel) != MessageBoxResult.OK)
            return;

        assignments.Remove(z);
        InvalidateRenderedMap(z);
        if (Level == z)
        {
            SetMapInputs(z);
            ActivateMap();
        }
        UpdateSectorChoices();
        UpdateGpsPresentation();
        if (SaveMapCatalog())
            MapEditorStatus.Text = $"Сектор Z {z} оставлен пустым.";
    }

    private bool SaveMapCatalog()
    {
        try
        {
            MapCatalog.Save(new(projectDme, rendererPath, mapSlots.ToArray(), assignments.Values.ToArray()));
            return true;
        }
        catch (Exception ex)
        {
            MapEditorStatus.Text = "Не удалось сохранить настройки карт.";
            MapEditorStatus.ToolTip = ex.Message;
            return false;
        }
    }

    private Point3? CurrentGpsCenter(int z) =>
        FollowGps.IsChecked == true && lastFollow?.Z == z ? lastFollow : null;

    private void NavigateTo(Point3 point)
    {
        IncludeGpsPosition(point);
        if (Level != point.Z)
        {
            SwitchSector(point.Z, point);
            return;
        }

        UpdateSectorSurface();
        Center(point);
    }
}
