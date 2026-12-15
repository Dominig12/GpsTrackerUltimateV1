using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BmTools;
using Interceptor.Core;
using Interceptor.Core.Datasets;
using Interceptor.Sdk;

namespace GpsTrackerUltimateV1;

public partial class MainWindow
{
    private readonly DispatcherTimer gpsTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly ObservableCollection<SignalChoice> signalRows = new();
    private CancellationTokenSource? connection;
    private HttpClient? http;
    private InterceptorClient? client;
    private DatasetCacheView<GpsReading>? gps;
    private StreamIdentity? selectedGpsIdentity;
    private GpsTrackedTarget? trackedGps;
    private Point3? lastFollow;
    private MapMarker[] gpsMarkers = [];
    private bool gpsDirty;
    private bool updatingGpsChoices;

    private sealed record GpsSource(StreamIdentity Identity, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed class SignalChoice(string? tag, Point3 position) : INotifyPropertyChanged
    {
        public string? Tag { get; } = tag;
        public Point3 Position { get; private set; } = position;
        public string Name => string.IsNullOrWhiteSpace(Tag) ? "GPS без метки" : Tag;
        public string Label => $"{Name}   {Position.X}, {Position.Y} · Z {Position.Z}";

        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(Point3 next)
        {
            if (Position == next)
                return;
            Position = next;
            PropertyChanged?.Invoke(this, new(nameof(Position)));
            PropertyChanged?.Invoke(this, new(nameof(Label)));
        }

        public override string ToString() => Label;
    }

    private void InitializeNavigation()
    {
        if (TrackerPreferences.IsManaged)
        {
            ImportProfile.Visibility = ConnectionFields.Visibility = Visibility.Collapsed;
            ProfileHint.Text = "Адрес и ключи переданы Интерцептором. Измените подключение в нём и запустите трекер заново.";
        }
        bool autoConnect = false;
        try
        {
            if (TrackerPreferences.LoadConnection() is { } saved)
            {
                if (!TrackerPreferences.IsManaged)
                    FillConnectionFields(saved);
                autoConnect = !string.IsNullOrWhiteSpace(saved.Endpoint) && !string.IsNullOrWhiteSpace(saved.ReadKey);
            }
        }
        catch (Exception)
        {
            CredentialStatus.Text = TrackerPreferences.IsManaged
                ? "Проверьте параметры запуска в Интерцепторе."
                : "Не удалось восстановить сохранённые ключи.";
        }
        LoadCalibrationPreferences();
        gpsTimer.Tick += (_, _) =>
        {
            if (!gpsDirty)
                return;
            gpsDirty = false;
            UpdateGpsChoices();
            UpdateGpsPresentation();
        };
        Signals.ItemsSource = signalRows;
        gpsTimer.Start();
        Loaded += (_, _) =>
        {
            RestoreMaps();
            if (autoConnect && connection is null)
                ConnectToInterceptor(saveCredentials: false);
        };
        Closed += (_, _) =>
        {
            gpsTimer.Stop();
            foreach (int z in mapLoads.Keys.ToArray())
                CancelMapLoad(z);
            CloseConnection();
        };
    }

    private void FillConnectionFields(SavedConnection settings)
    {
        Endpoint.Text = settings.Endpoint;
        ReadKey.Password = settings.ReadKey;
        ActionKey.Password = settings.ActionKey;
    }

    private void OpenConnection(object sender, RoutedEventArgs e) => ConnectionButton.IsChecked = true;

    private void ImportConnection(object sender, RoutedEventArgs e)
    {
        if (TrackerPreferences.IsManaged) return;
        try
        {
            var profile = BmToolsProfile.Load();
            FillConnectionFields(new(profile.BaseAddress, profile.ReadKey, profile.ActionKey));
            CredentialStatus.Text = profile.ActionKey.Length == 0
                ? "Профиль для чтения загружен. Нажмите «Подключить»."
                : "Профиль с ключом действий загружен. Нажмите «Подключить».";
        }
        catch (Exception)
        {
            CredentialStatus.Text = "Профиль недоступен. В настройках Интерцептора нажмите «Сохранить профиль».";
        }
    }

    private void CloseConnection()
    {
        connection?.Cancel();
        connection?.Dispose();
        connection = null;
        http?.Dispose();
        http = null;
        client = null;
    }

    private void ClearReadings()
    {
        ResetTrialGps();
        gps = null;
        telesci = null;
        gpsDirty = false;
        Targets.ItemsSource = null;
        ActionStatus.Text = "";
        UpdateConsolePresentation();
        UpdateGpsChoices();
        UpdateGpsPresentation();
    }

    private void Disconnect(object sender, RoutedEventArgs e)
    {
        if (busy)
        {
            CredentialStatus.Text = "Дождитесь завершения операции с телепадом.";
            return;
        }
        CloseConnection();
        FollowGps.IsChecked = false;
        ClearReadings();
        CredentialStatus.Text = "Связь отключена. Автоподключение при запуске сохранено.";
        DisconnectButton.Visibility = Visibility.Collapsed;
    }

    private void Connect(object sender, RoutedEventArgs e) =>
        ConnectToInterceptor(saveCredentials: !TrackerPreferences.IsManaged);

    private void ConnectToInterceptor(bool saveCredentials)
    {
        if (busy)
        {
            CredentialStatus.Text = "Дождитесь завершения операции с телепадом.";
            return;
        }
        SavedConnection settings;
        Uri endpoint;
        try
        {
            settings = TrackerPreferences.IsManaged
                ? TrackerPreferences.LoadConnection()!
                : new(Endpoint.Text.Trim(), ReadKey.Password.Trim(), ActionKey.Password.Trim());
            endpoint = settings.Validate();
        }
        catch (InvalidOperationException ex)
        {
            CredentialStatus.Text = ex.Message;
            return;
        }
        if (client is null || http?.BaseAddress != endpoint)
        {
            FollowGps.IsChecked = false;
            selectedGpsIdentity = null;
            calibrationConsole = null;
            InvalidateCalibration("Выберите консоль теленауки.");
        }

        CloseConnection();
        ClearReadings();
        var token = (connection = new CancellationTokenSource()).Token;
        try
        {
            http = new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                UseCookies = false,
            })
            {
                BaseAddress = endpoint,
                Timeout = Timeout.InfiniteTimeSpan,
            };
            var current = client = new(http, settings.ReadKey,
                string.IsNullOrWhiteSpace(settings.ActionKey) ? null : settings.ActionKey);
            CredentialStatus.Text = current.CanSubmitActions ? "Указаны оба ключа." : "Режим чтения. Телепад недоступен.";
            if (saveCredentials)
            {
                try
                {
                    TrackerPreferences.SaveConnection(settings with { Endpoint = endpoint.AbsoluteUri });
                }
                catch (Exception)
                {
                    CredentialStatus.Text = "Не удалось сохранить ключи на этом компьютере.";
                }
            }
            DisconnectButton.Visibility = Visibility.Visible;
            ShowConnection("Подключение…", "TargetBrush");
            _ = Task.Run(() => WatchGps(current, token), token);
            _ = WatchConsole(current, token);
            _ = RefreshLoop(current, token);
        }
        catch (Exception)
        {
            CloseConnection();
            DisconnectButton.Visibility = Visibility.Collapsed;
            ShowConnection("Ошибка подключения", "ErrorBrush");
            CredentialStatus.Text = "Проверьте адрес и ключи Интерцептора.";
        }
    }

    private void ShowConnection(string status, string color)
    {
        ConnectionStatus.Text = status;
        ConnectionLight.Fill = (Brush)FindResource(color);
        ConnectButton.Content = connection is null ? "Подключить" : "Переподключить";
        SetupButton.Visibility = gps?.IsSynchronized == true ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task WatchGps(InterceptorClient current, CancellationToken token)
    {
        try
        {
            await foreach (var view in current.WatchDatasetCacheAsync(DatasetKeys.Gps, token).ConfigureAwait(false))
            {
                if (token.IsCancellationRequested)
                    return;

                // Cache decoding stays on the worker, while the UI presents the latest view at 20 Hz.
                await Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested)
                        return;
                    gps = view;
                    gpsDirty = view.IsSynchronized;
                    if (!view.IsSynchronized)
                    {
                        ResetTrialGps();
                        UpdateGpsChoices();
                        UpdateGpsPresentation();
                    }
                }, DispatcherPriority.Background, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                await Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested)
                        return;
                    gps = null;
                    gpsDirty = false;
                    ResetTrialGps();
                    UpdateGpsChoices();
                    UpdateGpsPresentation();
                    ShowConnection(ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
                        ? "Ключ чтения отклонён" : "Поток GPS недоступен", "ErrorBrush");
                });
        }
    }

    private void UpdateGpsChoices()
    {
        GpsSource[] sources = gps?.IsSynchronized == true
            ? gps.Records.Select(r => new GpsSource(r.Identity,
                $"{r.Value.Tag ?? "GPS"} · {r.Identity.SourceId} / {r.Identity.StreamId}")).ToArray()
            : [];
        selectedGpsIdentity ??= sources.FirstOrDefault()?.Identity;

        updatingGpsChoices = true;
        try
        {
            if (GpsSources.ItemsSource is not GpsSource[] old || !old.SequenceEqual(sources))
                GpsSources.ItemsSource = sources;
            if (GpsSources.ItemsSource is GpsSource[] displayed)
                GpsSources.SelectedItem = displayed.FirstOrDefault(r => r.Identity == selectedGpsIdentity);
        }
        finally
        {
            updatingGpsChoices = false;
        }

        if (connection is null)
            ShowConnection("Нет подключения", "MutedBrush");
        else if (gps?.IsSynchronized != true)
            ShowConnection("Ожидание связи…", "TargetBrush");
        else
            ShowConnection(sources.Length == 0 ? "Подключено · GPS не открыт" : $"Подключено · GPS {sources.Length}", "AccentBrush");
    }

    private DatasetRecord<GpsReading>? SelectedGps() =>
        selectedGpsIdentity is not null && gps?.IsSynchronized == true
            ? gps.Records.FirstOrDefault(x => x.Identity == selectedGpsIdentity)
            : null;

    private void GpsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updatingGpsChoices || GpsSources.SelectedItem is not GpsSource selectedSource)
            return;
        selectedGpsIdentity = selectedSource.Identity;
        updatingGpsChoices = true;
        try
        {
            Signals.SelectedItem = null;
        }
        finally
        {
            updatingGpsChoices = false;
        }

        trackedGps = null;
        lastFollow = null;
        UpdateGpsPresentation();
    }

    private void UpdateGpsPresentation()
    {
        var source = SelectedGps();
        var reading = source?.Value;
        var own = reading?.Powered == true ? GpsTrackedTarget.GetPosition(reading.Position) : null;
        SignalChoice[] signals = reading?.Powered == true
            ? (reading.Signals ?? [])
                .Select(s => (s.Tag, Position: GpsTrackedTarget.GetPosition(s.Position)))
                .Where(s => s.Position.HasValue)
                .Select(s => new SignalChoice(s.Tag, s.Position!.Value))
                .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray()
            : [];

        if (own is { } ownPosition)
            IncludeGpsPosition(ownPosition);
        foreach (var signal in signals)
            IncludeGpsPosition(signal.Position);
        UpdateSectorSurface();
        UpdateSignalRows(signals);
        var trackedPosition = UpdateFollow(source);
        var markers = new List<MapMarker>(signals.Length + 1);
        if (own is { } ownMarker)
            markers.Add(new(ownMarker, reading?.Tag ?? "GPS",
                trackedGps?.IsSignal == false && trackedPosition is not null ? MapOverlay.FollowBrush : MapOverlay.SourceBrush));
        markers.AddRange(signals.Select(s => new MapMarker(s.Position, s.Name,
            trackedGps?.IsSignal == true && trackedGps.Tag == s.Tag && trackedPosition == s.Position
                ? MapOverlay.FollowBrush
                : MapOverlay.SignalBrush)));
        gpsMarkers = markers.ToArray();

        NoSignals.Text = gps?.IsSynchronized != true
            ? connection is null ? "Для приёма сигналов GPS подключите Интерцептор." : "Проверьте, что Интерцептор запущен и доступен."
            : signals.Length > 0 ? "По фильтру ничего не найдено."
            : reading is null ? "Откройте GPS в игре и выберите приёмник."
            : reading.Powered != true ? "Включите приёмник в игре."
            : "Нет сигналов в пределах видимости. Для других секторов включите MAXIMUM.";
        GpsPosition.Text = own is { } position
            ? $"{FormatPosition(position)}{(string.IsNullOrWhiteSpace(reading?.Area) ? "" : $" · {reading.Area}")}"
            : gps?.IsSynchronized != true ? "Ожидание координат"
            : selectedGpsIdentity is null
                ? "Откройте GPS в игре."
                : reading is null ? "Выбранный GPS недоступен." : "Нет координат выбранного GPS.";
        DrawMarkers();
    }

    private void UpdateSignalRows(SignalChoice[] signals)
    {
        string filter = SignalFilter.Text.Trim();
        if (filter.Length != 0)
            signals = signals.Where(s => s.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();

        // Retain row instances when only coordinates change so keyboard selection stays stable.
        if (signalRows.Select(s => s.Tag).SequenceEqual(signals.Select(s => s.Tag)) &&
            signals.Select(s => s.Tag).Distinct().Count() == signals.Length)
        {
            for (int i = 0; i < signals.Length; i++)
                signalRows[i].Update(signals[i].Position);
            return;
        }

        if (signalRows.Select(s => (s.Tag, s.Position)).SequenceEqual(signals.Select(s => (s.Tag, s.Position))))
            return;

        var previous = Signals.SelectedItem as SignalChoice;
        updatingGpsChoices = true;
        try
        {
            signalRows.Clear();
            foreach (var signal in signals)
                signalRows.Add(signal);

            if (previous is not null || trackedGps?.IsSignal == true)
            {
                var matching = signals.Where(s => s.Tag == (previous is null ? trackedGps!.Tag : previous.Tag)).ToArray();
                Signals.SelectedItem = matching.Length == 1
                    ? matching[0]
                    : matching.FirstOrDefault(s => s.Position == previous?.Position);
            }
        }
        finally
        {
            updatingGpsChoices = false;
        }
    }

    private void FilterSignals(object sender, TextChangedEventArgs e)
    {
        if (ready)
            UpdateGpsPresentation();
    }

    private void FollowChanged(object sender, RoutedEventArgs e)
    {
        if (!ready)
            return;

        trackedGps = null;
        lastFollow = null;
        UpdateGpsPresentation();
    }

    private Point3? UpdateFollow(DatasetRecord<GpsReading>? source)
    {
        if (FollowGps.IsChecked != true)
        {
            FollowStatus.Text = "";
            return null;
        }

        if (trackedGps is null && selectedGpsIdentity is { } identity)
        {
            var signal = Signals.SelectedItem as SignalChoice;
            trackedGps = new(identity, signal is not null, signal?.Tag);
        }

        var (state, position) = trackedGps?.Locate(source) ?? (GpsTrackingState.SourceUnavailable, null);
        if (position is { } point)
        {
            if (lastFollow != point || Level != point.Z)
                NavigateTo(point);
            string label = trackedGps?.IsSignal == true ? trackedGps.Tag! : source?.Value.Tag ?? "GPS";
            FollowStatus.Text = $"{label} · {FormatPosition(point)}";
        }
        else
        {
            FollowStatus.Text = state switch
            {
                GpsTrackingState.AmbiguousTag => $"Метка «{trackedGps?.Tag}» неоднозначна. Выберите сигнал с уникальной меткой.",
                GpsTrackingState.MissingTag => "Для сопровождения у GPS должна быть метка.",
                GpsTrackingState.SignalUnavailable when trackedGps?.IsSignal == true && source?.Value.GlobalRange == false
                    => $"Сигнал «{trackedGps.Tag}» отсутствует. Для других секторов включите в GPS режим MAXIMUM.",
                GpsTrackingState.SignalUnavailable when trackedGps?.IsSignal == true
                    => $"Ожидание сигнала «{trackedGps.Tag}».",
                GpsTrackingState.SignalUnavailable => "Ожидание координат GPS.",
                _ => "Ожидание выбранного источника GPS.",
            };
        }

        lastFollow = position;
        return position;
    }

    private void SignalSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updatingGpsChoices || Signals.SelectedItem is not SignalChoice signal)
            return;
        if (FollowGps.IsChecked == true)
        {
            trackedGps = null;
            lastFollow = null;
            UpdateGpsPresentation();
        }
        else
            NavigateTo(signal.Position);
    }

    private void ClearSignalSelection(object sender, RoutedEventArgs e)
    {
        Signals.SelectedItem = null;
        trackedGps = null;
        lastFollow = null;
        UpdateGpsPresentation();
    }

    private void CenterGps(object sender, RoutedEventArgs e)
    {
        if (FollowGps.IsChecked == true && lastFollow is { } followed)
            NavigateTo(followed);
        else if (FollowGps.IsChecked != true && Signals.SelectedItem is SignalChoice signal)
            NavigateTo(signal.Position);
        else if (FollowGps.IsChecked != true && SelectedGps()?.Value is { Powered: true } reading &&
            GpsTrackedTarget.GetPosition(reading.Position) is { } own)
            NavigateTo(own);
    }

    private void SetSignalAsTarget(object sender, RoutedEventArgs e)
    {
        if (Signals.SelectedItem is not SignalChoice signal)
            return;

        Select(signal.Position);
        TelepadTab.IsSelected = true;
    }

    private static string FormatPosition(Point3 point) => $"{point.X}, {point.Y} · Z {point.Z}";
}
