using Interceptor.Core.Actions;
using Interceptor.Core.Datasets;
using Interceptor.Sdk;

namespace GpsTrackerUltimateV1;

public sealed class TeleportWorkflow(
    InterceptorClient client,
    ActionTarget target,
    Func<TelescienceReading?> read,
    Action verify)
{
    public static bool CanConfigure(ActionTarget target) =>
        target.Actions.Contains("setRotation") && target.Actions.Contains("setAngle") &&
        target.Actions.Contains("set_power") && target.Actions.Contains("setSector");

    public static bool Matches(TelescienceReading? reading, Aim aim) =>
        reading?.TelepadLinked == true &&
        reading.BearingDegrees == aim.Bearing &&
        reading.ElevationDegrees == aim.Elevation &&
        reading.Sector == aim.Sector &&
        IsSelectedPower(reading, aim.Power);

    public async Task ConfigureAsync(Aim aim, CancellationToken ct)
    {
        if (!CanConfigure(target))
            throw new InvalidOperationException("Interceptor не предоставил все команды настройки телепада.");
        if (!TelepadMath.IsValidAim(aim))
            throw new ArgumentOutOfRangeException(nameof(aim), "Параметры выходят за пределы настроек телепада.");
        if (GetReading(ct).PowerOptions?.Any(p => p.Power == aim.Power && p.State is 1 or 2) != true)
            throw new InvalidOperationException("Выбранная мощность недоступна на консоли.");

        await StepAsync(token => client.SetBearingAsync(target, aim.Bearing, token),
            r => r.BearingDegrees == aim.Bearing, ct);
        await StepAsync(token => client.SetElevationAsync(target, aim.Elevation, token),
            r => r.ElevationDegrees == aim.Elevation, ct);
        await StepAsync(token => client.SetPowerAsync(target, aim.Power, token),
            r => IsSelectedPower(r, aim.Power), ct);
        await StepAsync(token => client.SetSectorAsync(target, aim.Sector, token),
            r => r.Sector == aim.Sector, ct);
        CheckFinal(aim, ct);
    }

    public Task<ActionReceipt> DispatchAsync(Aim aim, bool send, CancellationToken ct)
    {
        var reading = CheckFinal(aim, ct);
        if (reading.Crystals is not > 0)
            throw new InvalidOperationException("Для телепортации нужен хотя бы один кристалл.");
        if (!target.Actions.Contains(send ? "send" : "receive"))
            throw new InvalidOperationException("Команда телепортации недоступна на выбранной консоли.");
        return SubmitAsync(token => send ? client.SendAsync(target, token) : client.ReceiveAsync(target, token), ct);
    }

    private static bool IsSelectedPower(TelescienceReading reading, int power) =>
        reading.PowerOptions?.Any(p => p.Power == power && p.State == 2) == true;

    private TelescienceReading GetReading(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        verify();
        return read() is { TelepadLinked: true } reading
            ? reading
            : throw new InvalidOperationException("Консоль недоступна.");
    }

    private TelescienceReading CheckFinal(Aim aim, CancellationToken ct)
    {
        var reading = GetReading(ct);
        return Matches(reading, aim) ? reading : throw new InvalidOperationException("Настройки консоли изменились.");
    }

    private async Task<ActionReceipt> SubmitAsync(Func<CancellationToken, Task<ActionReceipt>> call, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            return await client.Actions.WaitAsync(await call(deadline.Token), deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Interceptor не подтвердил доставку команды. Проверьте состояние консоли в игре.");
        }
    }

    private async Task StepAsync(Func<CancellationToken, Task<ActionReceipt>> call,
        Func<TelescienceReading, bool> confirmed, CancellationToken ct)
    {
        if (confirmed(GetReading(ct))) return;

        var receipt = await SubmitAsync(call, ct);
        if (receipt.State != "dispatched")
            throw new InvalidOperationException($"Ответ Interceptor: {receipt.State}. {receipt.Detail}");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            while (!confirmed(GetReading(deadline.Token)))
                await Task.Delay(150, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Консоль не подтвердила настройку. Проверьте её в игре.");
        }
    }
}
