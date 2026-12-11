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
    private string? invalidatedObservations;
    private CalibrationPlan? jumpPlan;
    private ActionTarget? planTarget;
    private Point3? planOrigin;
    private DatasetRecord<GpsReading>? trialGpsStart;
    private long planVersion;
    private bool recalibrationReported;
    private string? previewPowers;
    private bool refreshingTargets, updatingTargets;
    private ActionTarget? selectedConsole;

    private sealed record ConsoleChoice(ActionTarget Target)
    {
        public override string ToString() => $"{Target.Identity.SourceId} / {Target.WindowKey}";
    }

    private ActionTarget? CurrentTarget => (Targets?.SelectedItem as ConsoleChoice)?.Target;

    private static bool SameTarget(ActionTarget? first, ActionTarget? second) =>
        first?.Identity == second?.Identity && first?.Generation == second?.Generation;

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
        jumpPlan = null;
        planTarget = null;
        planOrigin = null;
        ResetTrialGps();
        if (PlanStatus is not null) PlanStatus.Text = "";
        UpdateTrialButton();
    }

    private void InvalidateCalibration(string reason)
    {
        calibration = null;
        if (Jumps is not null && !string.IsNullOrWhiteSpace(Jumps.Text))
            invalidatedObservations = Jumps.Text;
        ClearPlan();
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
            WriteTrialButton.IsEnabled = !busy && jumpPlan is not null && CanWriteConsole();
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
                telesci = view;
                UpdateConsolePresentation();
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            telesci = null;
            InvalidateCalibration("Потеряно подключение к консоли.");
            ConsoleStatus.Text = ex.Message;
        }
    }

    private DatasetRecord<TelescienceReading>? CurrentRecord()
    {
        var target = CurrentTarget;
        return target is not null && telesci?.IsSynchronized == true
            ? telesci.Records.FirstOrDefault(r => r.Identity == target.Identity && r.Generation == target.Generation)
            : null;
    }

    private TelescienceReading? CurrentReading() => CurrentRecord()?.Value;

    private void UpdateConsolePresentation()
    {
        var data = CurrentReading();
        ConsoleStatus.Text = data is null
            ? "Откройте игровую консоль теленауки и выберите её."
            : $"Азимут {data.BearingDegrees}° · угол {data.ElevationDegrees}° · Z {data.Sector}\n{string.Join(" ", data.Messages ?? [])}";
        if (data?.TelepadLinked != true)
        {
            InvalidateCalibration(data is null ? "Ожидание данных консоли." : "Консоль ещё не связана с площадкой.");
            recalibrationReported = false;
            previewPowers = null;
            return;
        }

        bool reset = data.Messages?.Contains("Calibration successful.") == true;
        bool expired = data.Messages?.Contains("Calibration required.") == true;
        if ((expired || (reset && !recalibrationReported)) && (calibration is not null || jumpPlan is not null))
            InvalidateCalibration("Калибровка консоли изменилась. Сделайте новую пробу.");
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
            ActionStatus.Text = "Добавьте Action key для подключения к телепаду.";
            return;
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!busy)
                {
                    try { await FindTargets(c, ct); }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        // An in-flight query may finish after a command starts.
                        if (!busy)
                        {
                            ActionStatus.Text = "Поиск консоли · " + ex.Message;
                            Targets.ItemsSource = null;
                            InvalidateCalibration("Не удалось обновить список консолей.");
                        }
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task FindTargets(InterceptorClient c, CancellationToken ct)
    {
        if (!c.CanSubmitActions || refreshingTargets) return;
        refreshingTargets = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var targets = await c.Actions.GetTargetsAsync(deadline.Token);
            if (ct.IsCancellationRequested || busy) return;
            var choices = targets.Where(t => t.InterfaceName == "Telesci").Select(t => new ConsoleChoice(t)).ToArray();
            var previous = CurrentTarget;
            var old = Targets.ItemsSource as ConsoleChoice[];
            if (old is not null && old.Length == choices.Length &&
                old.Zip(choices).All(x => SameTarget(x.First.Target, x.Second.Target) &&
                    x.First.Target.Actions.SequenceEqual(x.Second.Target.Actions)))
                return;

            updatingTargets = true;
            try
            {
                Targets.ItemsSource = choices;
                Targets.SelectedItem = choices.FirstOrDefault(x => SameTarget(x.Target, previous)) ??
                    (choices.Length == 1 ? choices[0] : null);
            }
            finally { updatingTargets = false; }
            ApplyTargetSelection();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Interceptor не ответил на запрос списка консолей.");
        }
        finally { refreshingTargets = false; }
    }

    private async void RefreshTargets(object s, RoutedEventArgs e)
    {
        if (busy || client is null || connection is null) return;
        var ct = connection.Token;
        try { await FindTargets(client, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { ActionStatus.Text = ex.Message; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void TargetChanged(object s, SelectionChangedEventArgs e)
    {
        if (!updatingTargets) ApplyTargetSelection();
    }

    private void ApplyTargetSelection()
    {
        var target = CurrentTarget;
        if (!SameTarget(selectedConsole, target))
        {
            InvalidateCalibration("Откалибруйте выбранную консоль.");
            recalibrationReported = false;
        }
        selectedConsole = target;
        if (ConsoleStatus is not null) UpdateConsolePresentation();
        QueuePreview();
    }

    private void CalibrationChanged(object s, TextChangedEventArgs e)
    {
        calibration = null;
        if (s == Origin)
        {
            if (Jumps is not null && !string.IsNullOrWhiteSpace(Jumps.Text))
                invalidatedObservations = Jumps.Text;
            ClearPlan();
        }
        if (CalibrationStatus is not null) CalibrationStatus.Text = "Нужно рассчитать калибровку.";
        DrawMarkers();
        QueuePreview();
    }

    private void SetOriginFromGps(object s, RoutedEventArgs e)
    {
        if (SelectedGps()?.Value is { Powered: true, Position: { } pos })
            Origin.Text = $"{pos.X} {pos.Y} {pos.Z}";
        else
            CalibrationStatus.Text = "У выбранного GPS нет текущей позиции.";
    }

    private void RememberTrialGps(Point3 origin)
    {
        var gpsSource = SelectedGps();
        trialGpsStart = gpsSource?.Value is { Powered: true, Position: { } pos } &&
            new Point3(pos.X, pos.Y, pos.Z) == origin ? gpsSource : null;
    }

    private void CaptureLanding(object s, RoutedEventArgs e)
    {
        if (jumpPlan is not { } plan || !SameTarget(planTarget, CurrentTarget))
        {
            CalibrationStatus.Text = "Сначала подготовьте пробный прыжок.";
            return;
        }
        if (trialGpsStart is not { } baseline)
        {
            CalibrationStatus.Text = "Для захвата выберите GPS на площадке до пробы. Измерение можно ввести вручную.";
            return;
        }
        var source = SelectedGps();
        if (source?.Value is not { Powered: true, Position: { } pos } ||
            source.Revision <= baseline.Revision || source.Identity != baseline.Identity || source.Generation != baseline.Generation)
        {
            CalibrationStatus.Text = "Дождитесь обновления того же GPS после пробы.";
            return;
        }
        if (!TeleportWorkflow.Matches(CurrentReading(), plan.Aim))
        {
            CalibrationStatus.Text = "Параметры на консоли изменились. Введите фактическое измерение вручную.";
            return;
        }
        if (pos.Z != plan.Aim.Sector || pos.X < plan.MinX || pos.X > plan.MaxX || pos.Y < plan.MinY || pos.Y > plan.MaxY)
        {
            CalibrationStatus.Text = "GPS ещё не в пределах расчётной зоны пробы.";
            return;
        }

        var aim = plan.Aim;
        invalidatedObservations = null;
        Jumps.Text = $"{aim.Bearing} {aim.Elevation} {aim.Power} {pos.X} {pos.Y} {pos.Z}";
        Calibrate(s, e);
    }

    private async void PlanJump(object s, RoutedEventArgs e)
    {
        if (busy) return;
        ClearPlan();
        DrawMarkers();
        long revision = planVersion;
        try
        {
            var current = map ?? throw new InvalidOperationException("Откройте карту сектора для пробного прыжка.");
            var origin = Parse(Origin.Text);
            int sector = Level;
            if (!TelepadMath.IsReachableSector(sector))
                throw new InvalidOperationException("Откройте для пробы сектор от Z5 до Z15.");
            var chosen = CurrentTarget;
            var reading = CurrentReading();
            if (reading?.TelepadLinked != true)
                throw new InvalidOperationException("Выберите подключённую консоль с телепадом.");

            var powers = AvailablePowers(reading);
            PlanStatus.Text = "Расчёт пробного прыжка…";
            var plan = await Task.Run(() => TelepadMath.PlanCalibration(origin, current.Width, current.Height, powers, sector));
            if (revision != planVersion) return;
            if (map != current || Level != sector || !SameTarget(chosen, CurrentTarget) ||
                CurrentReading() is not { TelepadLinked: true } latest || !AvailablePowers(latest).SequenceEqual(powers))
                throw new InvalidOperationException("Сектор или консоль изменились. Подготовьте пробу заново.");
            if (plan is null)
            {
                PlanStatus.Text = "Одной пробы с доступной мощностью недостаточно. Введите несколько измерений вручную.";
                return;
            }

            jumpPlan = plan;
            planTarget = chosen;
            planOrigin = origin;
            RememberTrialGps(origin);
            PlanStatus.Text = $"{FormatAim(plan.Aim)}\nЗона пробы: X {plan.MinX}–{plan.MaxX}, Y {plan.MinY}–{plan.MaxY}. " +
                "Проверьте зону на карте и выполните пробное отправление на игровой консоли.";
        }
        catch (Exception ex)
        {
            if (revision == planVersion) PlanStatus.Text = ex.Message;
        }
        finally
        {
            DrawMarkers();
            UpdateTrialButton();
        }
    }

    private void Calibrate(object s, RoutedEventArgs e)
    {
        calibration = null;
        try
        {
            if (CurrentReading()?.TelepadLinked != true)
                throw new InvalidOperationException("Выберите подключённую консоль с телепадом.");
            if (Jumps.Text == invalidatedObservations)
                throw new InvalidOperationException("Проведите новую пробу и обновите измерения.");
            var origin = Parse(Origin.Text);
            var jumps = Jumps.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(ParseJump).ToArray();

            foreach (var jump in jumps)
            {
                var landing = jump.Landing;
                if (!sectors.TryGetValue(landing.Z, out var landingMap))
                    throw new InvalidOperationException($"Откройте карту места приземления Z{landing.Z}.");
                if (landing.X <= 1 || landing.X >= landingMap.Width || landing.Y <= 1 || landing.Y >= landingMap.Height)
                    throw new InvalidOperationException("Для калибровки нужно приземление внутри карты. Игра ограничивает координаты на краю.");
            }

            var candidates = TelepadMath.Fit(origin, jumps);
            if (candidates.Length == 1)
            {
                calibration = candidates[0];
                CalibrationStatus.Text = $"Калибровка готова · поправка азимута {calibration.Value.BearingOffset:+0;-0;0}° · " +
                    $"поправка мощности {calibration.Value.PowerOffset:+0;-0;0}";
            }
            else
            {
                CalibrationStatus.Text = candidates.Length == 0
                    ? "Проверьте координаты телепада, настройки пробы и место приземления."
                    : $"Возможных пар поправок: {candidates.Length}. Добавьте ещё одно измерение.";
            }
        }
        catch (Exception ex) { CalibrationStatus.Text = ex.Message; }
        finally
        {
            QueuePreview();
            DrawMarkers();
        }
    }

    private static Jump ParseJump(string line)
    {
        var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 6 || !fields.All(f => int.TryParse(f, out _)))
            throw new FormatException("Формат измерения: азимут угол мощность X Y Z.");
        var values = fields.Select(int.Parse).ToArray();
        return new(values[0], values[1], values[2], new(values[3], values[4], values[5]));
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
        if (jumpPlan is not { } plan || planOrigin is not { } origin || !SameTarget(planTarget, CurrentTarget)) return;
        await RunConsoleOperation(
            () => ReferenceEquals(jumpPlan, plan),
            async (workflow, verify, ct) =>
            {
                await workflow.ConfigureAsync(plan.Aim, ct);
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
                ActionStatus.Text = outcome is null ? "Команда передана. Игра не подтвердила результат." : "Консоль · " + outcome;
            });
    }

    private async Task RunConsoleOperation(Func<bool> currentInput,
        Func<TeleportWorkflow, Action, CancellationToken, Task> operation)
    {
        if (busy) return;
        busy = true;
        QueuePreview();
        try
        {
            var interceptor = client ?? throw new InvalidOperationException("Подключите Interceptor.");
            var target = CurrentTarget ?? throw new InvalidOperationException("Выберите игровую консоль.");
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
