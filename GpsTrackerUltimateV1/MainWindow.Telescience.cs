using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Interceptor.Core.Actions;
using Interceptor.Core.Datasets;
using Interceptor.Sdk;

namespace GpsTrackerUltimateV1;

public partial class MainWindow
{
    private readonly DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private long previewVersion;
    private DatasetCacheView<TelescienceReading>? telesci;
    private Calibration? calibration;
    private readonly List<Jump> observations = [];
    private Point3? calibrationOrigin;
    private Aim? trialAim;
    private CalibrationPlan? jumpPlan;
    private CapturedWindow? planTarget;
    private DatasetRecord<GpsReading>? trialGpsStart;
    private long planVersion;
    private bool recalibrationReported;
    private string? previewPowers;
    private bool refreshingTargets, updatingTargets;
    private CapturedWindow? observedConsole;
    private readonly WindowSelection consoleSelection = new();
    private ActionTarget[] actionTargets = [];
    private string? consoleFeedError, actionDiscoveryError;
    private ConsoleCalibrationKey? calibrationConsole;
    private Dictionary<ConsoleCalibrationKey, SavedCalibration> savedCalibrations = [];
    private bool restoringCalibration, calibrationStorageFailed;

    private CapturedWindow? CurrentConsole => consoleSelection.Selected;

    private ActionTarget? CurrentTarget => CurrentRecord() is not null && CurrentConsole is { } window
        ? window.FindAction(actionTargets, "Telesci")
        : null;

    private static bool SameTarget(ActionTarget? first, ActionTarget? second) =>
        first?.Identity == second?.Identity && first?.Generation == second?.Generation;

    private void ClearConsoleConnection()
    {
        telesci = null;
        consoleFeedError = actionDiscoveryError = null;
        actionTargets = [];
        consoleSelection.Reset();
        observedConsole = null;
        calibrationConsole = null;
        recalibrationReported = false;
        updatingTargets = true;
        try { Targets.ItemsSource = null; }
        finally { updatingTargets = false; }
        ActionStatus.Text = "";
        InvalidateCalibration("Выберите консоль теленауки.");
        UpdateConsoleChoices();
        UpdateConsolePresentation();
    }

    private static Point3 Parse(string value)
    {
        var coordinates = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (coordinates.Length != 3 ||
            !int.TryParse(coordinates[0], out int x) || x < 1 ||
            !int.TryParse(coordinates[1], out int y) || y < 1 ||
            !int.TryParse(coordinates[2], out int z) || z < 1)
            throw new FormatException("Введите три положительные координаты: X Y Z.");
        return new(x, y, z);
    }

    private static string FormatAim(Aim aim) =>
        $"Азимут {aim.Bearing}°, угол {aim.Elevation}°, мощность {aim.Power}, Z {aim.Sector}";

    private void ResetTrialGps() => trialGpsStart = null;

    private void ClearPlan()
    {
        planVersion++;
        trialAim = null;
        jumpPlan = null;
        planTarget = null;
        ResetTrialGps();
        if (PlanStatus is not null) PlanStatus.Text = "";
        if (LandingStep is not null) LandingStep.Visibility = Visibility.Collapsed;
        if (Landing is not null) Landing.Clear();
        if (PlanTrialButton is not null) PlanTrialButton.IsEnabled = true;
        UpdateTrialButton();
    }

    private void InvalidateCalibration(string reason)
    {
        calibration = null;
        calibrationOrigin = null;
        observations.Clear();
        ClearPlan();
        if (TrialStep is not null) TrialStep.Visibility = Visibility.Collapsed;
        if (ManualTrial is not null) ManualTrial.Visibility = Visibility.Collapsed;
        if (TrialParameters is not null) TrialParameters.Clear();
        if (ResetCalibrationButton is not null) ResetCalibrationButton.Visibility = Visibility.Collapsed;
        if (CalibrationStatus is not null) CalibrationStatus.Text = reason;
        DrawMarkers();
        QueuePreview();
    }

    private void QueuePreview()
    {
        if (!ready) return;
        previewVersion++;
        previewTimer.Stop();
        SendButton.IsEnabled = ReceiveButton.IsEnabled = WriteAimButton.IsEnabled = false;
        UpdateTrialButton();
        if (!busy) previewTimer.Start();
    }

    private void UpdateTrialButton()
    {
        if (WriteTrialButton is not null)
        {
            WriteTrialButton.Visibility = trialAim is null ? Visibility.Collapsed : Visibility.Visible;
            WriteTrialButton.IsEnabled = !busy && trialAim is not null && CanWriteConsole();
        }
    }

    private bool CanWriteConsole() =>
        client?.CanSubmitActions == true &&
        CurrentTarget is { } target && TeleportWorkflow.CanConfigure(target) &&
        CurrentReading()?.TelepadLinked == true;

    private void DestinationChanged(object s, TextChangedEventArgs e)
    {
        if (Destination is null) return;
        try { selected = Parse(Destination.Text); }
        catch (FormatException) { selected = null; }
        DrawMarkers();
        QueuePreview();
    }

    private async Task RefreshPreview()
    {
        long version = previewVersion;
        try
        {
            var aim = await CalculateAim();
            if (version != previewVersion || busy) return;
            AimStatus.Text = FormatAim(aim);
            var target = CurrentTarget;
            WriteAimButton.IsEnabled = CanWriteConsole();
            bool canTeleport = WriteAimButton.IsEnabled && CurrentReading()?.Crystals is > 0;
            SendButton.IsEnabled = canTeleport && target!.Actions.Contains("send");
            ReceiveButton.IsEnabled = canTeleport && target!.Actions.Contains("receive");
        }
        catch (Exception ex)
        {
            if (version == previewVersion && !busy) AimStatus.Text = ex.Message;
        }
    }

    private async Task WatchConsole(InterceptorClient current, CancellationToken ct)
    {
        try
        {
            await foreach (var view in current.WatchDatasetCacheAsync(DatasetKeys.Telescience, ct))
            {
                if (ct.IsCancellationRequested) return;
                bool lost = telesci?.IsSynchronized == true && !view.IsSynchronized;
                telesci = view;
                consoleFeedError = null;
                if (lost) ClearPlan();
                UpdateConsoleChoices();
                UpdateConsolePresentation();
                UpdateConnectionIndicator();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            telesci = null;
            consoleFeedError = ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
                ? "ReadKey отклонён" : "поток теленауки недоступен";
            actionTargets = [];
            ClearPlan();
            UpdateConsoleChoices();
            UpdateConsolePresentation();
            UpdateConnectionIndicator();
        }
    }

    private DatasetRecord<TelescienceReading>? CurrentRecord()
    {
        return CurrentConsole is { } window && telesci?.IsSynchronized == true
            ? window.Find(telesci.Records)
            : null;
    }

    private TelescienceReading? CurrentReading() => CurrentRecord()?.Value;

    private void LoadCalibrationPreferences()
    {
        try { savedCalibrations = TrackerPreferences.LoadCalibrations(); }
        catch (Exception)
        {
            calibrationStorageFailed = true;
            CalibrationStatus.Text = "Не удалось прочитать сохранённую калибровку.";
        }
    }

    private void SaveCalibrationPreferences()
    {
        try
        {
            TrackerPreferences.SaveCalibrations(savedCalibrations.Values);
            calibrationStorageFailed = false;
        }
        catch (Exception) { calibrationStorageFailed = true; }
    }

    private void ForgetCurrentCalibration()
    {
        if (calibrationConsole is { } key && savedCalibrations.Remove(key))
            SaveCalibrationPreferences();
    }

    private void RestoreCalibration()
    {
        if (calibrationOrigin is not null || calibrationConsole is not { } key ||
            !savedCalibrations.TryGetValue(key, out var saved))
            return;

        calibrationOrigin = saved.Origin;
        calibration = saved.Offsets;
        restoringCalibration = true;
        try { Origin.Text = $"{saved.Origin.X} {saved.Origin.Y} {saved.Origin.Z}"; }
        finally { restoringCalibration = false; }
        ResetCalibrationButton.Visibility = Visibility.Visible;
        CalibrationStatus.Text = "Восстановлена сохранённая калибровка.";
        DrawMarkers();
        QueuePreview();
    }

    private void UpdateConsolePresentation()
    {
        var data = CurrentReading();
        ConsoleStatus.Text = data is null
            ? "Откройте игровую консоль теленауки и выберите её."
            : $"Азимут {data.BearingDegrees}° · угол {data.ElevationDegrees}° · Z {data.Sector}\n" +
              $"Кристаллы: {data.Crystals?.ToString() ?? "—"} · {(CanWriteConsole() ? "Управление доступно" : "Только чтение")}\n" +
              string.Join(" ", data.Messages ?? []);
        if (data is null)
        {
            previewPowers = null;
            QueuePreview();
            return;
        }
        if (data.TelepadLinked != true)
        {
            if (data.TelepadLinked == false) ForgetCurrentCalibration();
            InvalidateCalibration("Консоль ещё не связана с площадкой.");
            previewPowers = null;
            return;
        }

        bool reset = data.Messages?.Contains("Calibration successful.") == true;
        bool expired = data.Messages?.Contains("Calibration required.") == true;
        if (expired || (reset && !recalibrationReported))
        {
            ForgetCurrentCalibration();
            InvalidateCalibration(expired
                ? "Сначала выполните перекалибровку игровой консоли."
                : "Калибровка консоли изменилась. Сделайте новую пробу.");
        }
        else
            RestoreCalibration();
        recalibrationReported = reset;

        string signature = $"{data.Crystals}:{string.Join(",", AvailablePowers(data))}";
        if (signature != previewPowers)
        {
            previewPowers = signature;
            QueuePreview();
        }
    }

    private async Task RefreshLoop(InterceptorClient c, CancellationToken ct)
    {
        if (!c.CanSubmitActions)
        {
            UpdateConsoleChoices();
            return;
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await FindTargets(c, ct);
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static string TargetError(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
            "ActionKey отклонён. Проверьте ключ действий.",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } =>
            "Канал действий отключён. Включите управление в Интерцепторе.",
        OperationCanceledException => "Интерцептор не ответил на запрос списка команд.",
        HttpRequestException => "Канал действий недоступен. Повторяем подключение…",
        _ => "Не удалось получить список доступных команд."
    };

    private async Task FindTargets(InterceptorClient c, CancellationToken ct)
    {
        if (!c.CanSubmitActions)
        {
            UpdateConsoleChoices();
            return;
        }
        if (refreshingTargets) return;
        refreshingTargets = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var targets = await c.Actions.GetTargetsAsync(deadline.Token);
            if (ct.IsCancellationRequested || client != c) return;
            var prior = CurrentTarget;
            actionTargets = targets.Where(t => t.InterfaceName == "Telesci").ToArray();
            actionDiscoveryError = null;
            UpdateConsoleChoices();
            UpdateConsolePresentation();
            var current = CurrentTarget;
            if (!SameTarget(prior, current) ||
                (prior is not null && current is not null && !prior.Actions.SequenceEqual(current.Actions)))
                QueuePreview();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (client != c) return;
            actionTargets = [];
            actionDiscoveryError = TargetError(ex);
            UpdateConsoleChoices();
            UpdateConsolePresentation();
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally { refreshingTargets = false; }
    }

    private void UpdateConsoleChoices()
    {
        bool synchronized = telesci?.IsSynchronized == true;
        var choices = synchronized ? ConsoleDiscovery.Choices(telesci!.Records, actionTargets) : [];
        var previous = CurrentConsole;
        consoleSelection.Reconcile(choices.Select(c => c.Window), synchronized);
        updatingTargets = true;
        bool listChanged;
        try
        {
            listChanged = Targets.ItemsSource is not ConsoleWindowChoice[] old || !old.SequenceEqual(choices);
            if (listChanged) Targets.ItemsSource = choices;
            if (Targets.ItemsSource is ConsoleWindowChoice[] displayed)
                Targets.SelectedItem = displayed.FirstOrDefault(c => c.Window == CurrentConsole);
        }
        finally { updatingTargets = false; }
        if (previous != CurrentConsole || observedConsole != CurrentConsole) ApplyTargetSelection();
        else if (listChanged) QueuePreview();

        string access = client is null ? "" : !client.CanSubmitActions
            ? " Только чтение: для команд запустите трекер с доступом к действиям."
            : actionDiscoveryError is not null ? " " + actionDiscoveryError
            : CurrentConsole is not null && CurrentTarget is null ? " У выбранного окна нет активного слушателя действий."
            : "";
        ConsoleDiscoveryStatus.Text = consoleFeedError ?? (telesciAllowed == false && choices.Length == 0
            ? "Модуль Telesci отключён. Включите его в настройках Интерцептора."
            : synchronized ? choices.Length == 0 ? "Откройте консоль в игре." :
                $"Консолей: {choices.Length}." + (CurrentConsole is null ? " Выберите нужную." : "")
            : "Ожидание теленауки…") + access;
    }

    private async void RefreshTargets(object s, RoutedEventArgs e)
    {
        if (client is null || connection is null) return;
        await FindTargets(client, connection.Token);
    }

    private void TargetChanged(object s, SelectionChangedEventArgs e)
    {
        if (!ready || updatingTargets || Targets.SelectedItem is not ConsoleWindowChoice choice) return;
        consoleSelection.Choose(choice.Window);
        ApplyTargetSelection();
        UpdateConsoleChoices();
    }

    private void ApplyTargetSelection()
    {
        var window = CurrentConsole;
        if (window != observedConsole)
        {
            observedConsole = window;
            recalibrationReported = false;
            calibrationConsole = ConsoleCalibrationKey.From(http?.BaseAddress, window);
            InvalidateCalibration(window is null
                ? "Выберите консоль теленауки."
                : "Откалибруйте выбранную консоль.");
        }
        if (ConsoleStatus is not null) UpdateConsolePresentation();
        QueuePreview();
    }

    private void CalibrationChanged(object sender, TextChangedEventArgs e)
    {
        if (ready && !restoringCalibration)
        {
            if (CurrentConsole is not null || calibrationOrigin is not null) ForgetCurrentCalibration();
            InvalidateCalibration("Подтвердите координаты телепада.");
        }
    }

    private void RestartCalibration(object sender, RoutedEventArgs e)
    {
        ForgetCurrentCalibration();
        InvalidateCalibration("Подтвердите координаты телепада.");
    }

    private void SetOriginFromGps(object sender, RoutedEventArgs e)
    {
        if (SelectedGps()?.Value is { Powered: true, Position: { } pos })
            Origin.Text = $"{pos.X} {pos.Y} {pos.Z}";
        else
            CalibrationStatus.Text = "У выбранного GPS нет текущей позиции.";
    }

    private void ConfirmOrigin(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        try
        {
            if (CurrentReading() is not { TelepadLinked: true } reading)
                throw new InvalidOperationException("Выберите подключённую консоль с телепадом.");
            if (reading.Messages?.Contains("Calibration required.") == true)
                throw new InvalidOperationException("Сначала выполните перекалибровку игровой консоли.");
            var origin = Parse(Origin.Text);
            if (calibrationOrigin == origin) return;

            calibrationOrigin = origin;
            TrialSector.ItemsSource ??= Enumerable.Range(TelepadMath.FirstTargetSector,
                TelepadMath.LastTargetSector - TelepadMath.FirstTargetSector + 1).ToArray();
            TrialSector.SelectedItem = TelepadMath.IsReachableSector(origin.Z) ? origin.Z : TelepadMath.FirstTargetSector;
            TrialStep.Visibility = ResetCalibrationButton.Visibility = Visibility.Visible;
            CalibrationStatus.Text = "";
            TrialSector.Focus();
        }
        catch (Exception ex) { CalibrationStatus.Text = ex.Message; }
    }

    private void TrialSectorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        ClearPlan();
        DrawMarkers();
    }

    private void ShowManualTrial(object sender, RoutedEventArgs e)
    {
        ClearPlan();
        DrawMarkers();
        ManualTrial.Visibility = Visibility.Visible;
        TrialParameters.Focus();
    }

    private void ManualTrialChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready || trialAim is null || jumpPlan is not null) return;
        ClearPlan();
        DrawMarkers();
    }

    private void ConfirmManualTrial(object sender, RoutedEventArgs e)
    {
        if (busy || calibrationOrigin is not { } origin || TrialSector.SelectedItem is not int sector)
            return;

        var fields = TrialParameters.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 3 || !int.TryParse(fields[0], out int bearing) ||
            !int.TryParse(fields[1], out int elevation) || !int.TryParse(fields[2], out int power) ||
            !TelepadMath.IsValidAim(new(bearing, elevation, power, sector)))
        {
            PlanStatus.Text = "Проверьте азимут, угол и мощность пробы.";
            return;
        }

        ShowLandingStep(new(bearing, elevation, power, sector), origin);
    }

    private void ShowLandingStep(Aim aim, Point3 origin)
    {
        trialAim = aim;
        planTarget = CurrentConsole;
        RememberTrialGps(origin);
        PlanStatus.Text = FormatAim(aim);
        if (jumpPlan is { } plan)
            PlanStatus.Text += $"\nЗона пробы: X {plan.MinX}–{plan.MaxX}, Y {plan.MinY}–{plan.MaxY}. Проверьте участок перед прыжком.";
        LandingHint.Text = $"Выполните отправление в игре и введите фактические X Y. Приложение подставит Z {aim.Sector}.";
        LandingStep.Visibility = Visibility.Visible;
        UpdateTrialButton();
    }

    private void RememberTrialGps(Point3 origin)
    {
        var gpsSource = SelectedGps();
        trialGpsStart = gpsSource?.Value is { Powered: true, Position: { } pos } &&
            new Point3(pos.X, pos.Y, pos.Z) == origin ? gpsSource : null;
    }

    private void CaptureLanding(object sender, RoutedEventArgs e)
    {
        if (trialAim is not { } aim || planTarget != CurrentConsole) return;
        if (trialGpsStart is not { } baseline)
        {
            CalibrationStatus.Text = "Выберите GPS на площадке до пробы или введите попадание вручную.";
            return;
        }
        var source = SelectedGps();
        if (source?.Value is not { Powered: true, Position: { } pos } ||
            source.Revision <= baseline.Revision || source.Identity != baseline.Identity || source.Generation != baseline.Generation)
        {
            CalibrationStatus.Text = "Дождитесь обновления того же GPS после пробы.";
            return;
        }
        if (!TeleportWorkflow.Matches(CurrentReading(), aim))
        {
            CalibrationStatus.Text = "Параметры на консоли изменились. Введите фактическое попадание вручную.";
            return;
        }
        if (pos.Z != aim.Sector || (jumpPlan is { } plan &&
            (pos.X < plan.MinX || pos.X > plan.MaxX || pos.Y < plan.MinY || pos.Y > plan.MaxY)))
        {
            CalibrationStatus.Text = "GPS ещё не в пределах расчётной зоны пробы.";
            return;
        }

        Landing.Text = $"{pos.X} {pos.Y} {pos.Z}";
        CalibrationStatus.Text = "";
    }

    private async void PlanJump(object sender, RoutedEventArgs e)
    {
        if (busy || calibrationOrigin is not { } origin || TrialSector.SelectedItem is not int sector) return;
        ClearPlan();
        ManualTrial.Visibility = Visibility.Collapsed;
        DrawMarkers();
        long revision = planVersion;
        PlanTrialButton.IsEnabled = false;
        try
        {
            var chosen = CurrentConsole;
            var reading = CurrentReading();
            if (reading?.TelepadLinked != true)
                throw new InvalidOperationException("Выберите подключённую консоль с телепадом.");

            var targetMap = sectors.GetValueOrDefault(sector);
            var (width, height) = targetMap is null
                ? (DefaultBlankSectorSize.Width, DefaultBlankSectorSize.Height)
                : (targetMap.Width, targetMap.Height);
            var powers = AvailablePowers(reading);
            PlanStatus.Text = "Расчёт пробного прыжка…";
            var plan = await Task.Run(() => TelepadMath.PlanCalibration(origin, width, height, powers, sector));
            if (revision != planVersion) return;
            if (chosen != CurrentConsole || CurrentReading() is not { TelepadLinked: true } latest ||
                !AvailablePowers(latest).SequenceEqual(powers))
                throw new InvalidOperationException("Консоль или доступная мощность изменились. Подготовьте пробу заново.");
            if (plan is null)
            {
                PlanStatus.Text = "Не удалось подобрать одну однозначную пробу. Введите параметры своих проб по очереди.";
                return;
            }

            jumpPlan = plan;
            ShowLandingStep(plan.Aim, origin);
        }
        catch (Exception ex)
        {
            if (revision == planVersion) PlanStatus.Text = ex.Message;
        }
        finally
        {
            if (revision == planVersion)
            {
                PlanTrialButton.IsEnabled = true;
                DrawMarkers();
                UpdateTrialButton();
            }
        }
    }

    private void Calibrate(object sender, RoutedEventArgs e)
    {
        if (busy || calibrationOrigin is not { } origin || trialAim is not { } aim) return;
        try
        {
            if (CurrentReading()?.TelepadLinked != true || planTarget != CurrentConsole)
                throw new InvalidOperationException("Выберите подключённую консоль с телепадом.");
            var landing = TelepadMath.ParseTrialLanding(Landing.Text, aim.Sector);
            var landingMap = sectors.GetValueOrDefault(landing.Z);
            var (width, height) = landingMap is null
                ? (DefaultBlankSectorSize.Width, DefaultBlankSectorSize.Height)
                : (landingMap.Width, landingMap.Height);
            if (landing.X <= 1 || landing.X >= width || landing.Y <= 1 || landing.Y >= height)
                throw new InvalidOperationException("Для калибровки нужно попадание внутри сектора. Игра ограничивает координаты на краю.");

            var jump = new Jump(aim.Bearing, aim.Elevation, aim.Power, landing);
            if (observations.Contains(jump))
                throw new InvalidOperationException("Это измерение уже добавлено. Проведите пробу с другими параметрами.");

            var candidates = TelepadMath.Fit(origin, [..observations, jump]);
            if (candidates.Length == 0)
                throw new InvalidOperationException("Попадание не согласуется с параметрами пробы. Проверьте координаты и настройки.");

            observations.Add(jump);
            ClearPlan();
            ManualTrial.Visibility = Visibility.Collapsed;
            TrialParameters.Clear();
            if (candidates.Length == 1)
            {
                calibration = candidates[0];
                if (calibrationConsole is { } key)
                {
                    savedCalibrations[key] = new(key, origin, calibration.Value);
                    SaveCalibrationPreferences();
                }
                TrialStep.Visibility = Visibility.Collapsed;
                CalibrationStatus.Text = $"Калибровка готова · поправка азимута {calibration.Value.BearingOffset:+0;-0;0}° · " +
                    $"поправка мощности {calibration.Value.PowerOffset:+0;-0;0}";
                if (calibrationStorageFailed)
                    CalibrationStatus.Text += "\nНе удалось сохранить калибровку на этом компьютере.";
            }
            else
            {
                CalibrationStatus.Text = $"Измерений: {observations.Count}. Возможных пар поправок: {candidates.Length}. " +
                    "Подготовьте следующую пробу с другими параметрами.";
            }
        }
        catch (Exception ex) { CalibrationStatus.Text = ex.Message; }
        finally
        {
            QueuePreview();
            DrawMarkers();
        }
    }
    private static int[] AvailablePowers(TelescienceReading reading) =>
        (reading.PowerOptions ?? []).Where(p => p.State is 1 or 2).Select(p => p.Power).Order().ToArray();

    private async Task<Aim> CalculateAim()
    {
        var offset = calibration ?? throw new InvalidOperationException("Сначала откалибруйте телепад.");
        var origin = Parse(Origin.Text);
        var destination = Parse(Destination.Text);
        if (!TelepadMath.IsReachableSector(destination.Z))
            throw new InvalidOperationException("Телепад работает с целями от Z5 до Z15.");
        if (sectors.TryGetValue(destination.Z, out var sector) && (destination.X > sector.Width || destination.Y > sector.Height))
            throw new InvalidOperationException("Цель за пределами карты сектора.");
        var reading = CurrentReading();
        if (reading?.TelepadLinked != true) throw new InvalidOperationException("Консоль недоступна.");
        var powers = AvailablePowers(reading);
        return await Task.Run(() => TelepadMath.Solve(origin, destination, offset, powers))
            ?? throw new InvalidOperationException("Доступные настройки не попадают точно в выбранный тайл.");
    }

    private async void WriteTrial(object s, RoutedEventArgs e)
    {
        if (trialAim is not { } aim || calibrationOrigin is not { } origin || planTarget != CurrentConsole) return;
        long revision = planVersion;
        await RunConsoleOperation(
            () => planVersion == revision && trialAim == aim,
            async (workflow, verify, ct) =>
            {
                await workflow.ConfigureAsync(aim, ct);
                verify();
                RememberTrialGps(origin);
                ActionStatus.Text = "Параметры пробы подтверждены консолью. Выполните пробу в игре.";
            });
    }

    private async void WriteAim(object s, RoutedEventArgs e) => await RunAim(null);
    private async void Send(object s, RoutedEventArgs e) => await RunAim(true);
    private async void Receive(object s, RoutedEventArgs e) => await RunAim(false);

    private Task RunAim(bool? direction)
    {
        string origin = Origin.Text;
        string destination = Destination.Text;
        var offset = calibration;
        return RunConsoleOperation(
            () => Origin.Text == origin && Destination.Text == destination && calibration == offset,
            async (workflow, verify, ct) =>
            {
                var aim = await CalculateAim();
                verify();
                if (direction is bool send && ConfirmJump.IsChecked == true)
                {
                    string prompt = send ? $"Отправить с площадки в точку {destination}?" : $"Забрать из точки {destination} на площадку?";
                    if (MessageBox.Show(this, $"{prompt}\n{FormatAim(aim)}", "Подтверждение телепортации",
                            MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                    {
                        ActionStatus.Text = "Действие отменено.";
                        return;
                    }
                }

                await workflow.ConfigureAsync(aim, ct);
                if (direction is not bool dispatchSend)
                {
                    ActionStatus.Text = "Параметры подтверждены консолью.";
                    return;
                }

                verify();
                var before = CurrentRecord()!;
                var receipt = await workflow.DispatchAsync(aim, dispatchSend, ct);
                if (receipt.State != "dispatched")
                {
                    ActionStatus.Text = $"Ответ Interceptor: {receipt.State}. {receipt.Detail}";
                    return;
                }

                ActionStatus.Text = "Команда передана. Ожидание ответа игры…";
                string? outcome = await ObserveTeleport(before, ct);
                ActionStatus.Text = outcome switch
                {
                    null => "Команда передана. Игра не подтвердила результат.",
                    _ when outcome.Contains("Teleport successful.", StringComparison.Ordinal) =>
                        "Консоль подтвердила срабатывание. Фактическое положение можно проверить по GPS.",
                    _ => "Консоль · " + outcome,
                };
            });
    }

    private async Task RunConsoleOperation(Func<bool> currentInput,
        Func<TeleportWorkflow, Action, CancellationToken, Task> operation)
    {
        if (busy) return;
        busy = true;
        Targets.IsEnabled = GpsSources.IsEnabled = false;
        QueuePreview();
        try
        {
            var interceptor = client ?? throw new InvalidOperationException("Подключите Interceptor.");
            var target = CurrentTarget ?? throw new InvalidOperationException("Выберите консоль с доступом к управлению в Интерцепторе.");
            var ct = connection!.Token;
            void Verify()
            {
                ct.ThrowIfCancellationRequested();
                if (!SameTarget(target, CurrentTarget) || !currentInput())
                    throw new InvalidOperationException("Цель, консоль или калибровка изменились.");
                if (CurrentReading()?.TelepadLinked != true)
                    throw new InvalidOperationException("Пропала связь с телепадом.");
            }
            Verify();
            ActionStatus.Text = "Подготовка настроек консоли…";
            var workflow = new TeleportWorkflow(interceptor, target, CurrentReading, Verify);
            await operation(workflow, Verify, ct);
        }
        catch (Exception ex) { ActionStatus.Text = ex.Message; }
        finally
        {
            busy = false;
            Targets.IsEnabled = GpsSources.IsEnabled = true;
            QueuePreview();
        }
    }

    private async Task<string?> ObserveTeleport(DatasetRecord<TelescienceReading> before, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (true)
            {
                var record = CurrentRecord();
                if (record is null || record.Identity != before.Identity || record.Generation != before.Generation)
                    return null;
                if (record.Revision > before.Revision)
                {
                    var messages = record.Value.Messages ?? [];
                    bool changed = !messages.SequenceEqual(before.Value.Messages ?? []) ||
                        !(record.Value.LastTeleportation ?? []).SequenceEqual(before.Value.LastTeleportation ?? []);
                    if (changed && messages.Any(line => line is not null &&
                        (line == "Teleport successful." || line == "Calibration required." ||
                        line.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("recharging", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("in use", StringComparison.OrdinalIgnoreCase))))
                        return string.Join(" ", messages);
                }
                await Task.Delay(150, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }
}

