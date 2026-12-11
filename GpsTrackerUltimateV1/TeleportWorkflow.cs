using Interceptor.Core.Actions;
using Interceptor.Core.Datasets;
using Interceptor.Sdk;

namespace GpsTrackerUltimateV1;

// A single command sequence. No retries for input. A receipt is transport
// confirmation only; subsequent observed console state confirms settings.
public sealed class TeleportWorkflow(InterceptorClient client,ActionTarget target,
    Func<TelescienceReading?> read,Action verify)
{
    public async Task ConfigureAsync(Aim aim,CancellationToken ct)
    {
        await Step(()=>client.SetBearingAsync(target,aim.Bearing,ct),r=>r.BearingDegrees==aim.Bearing,ct);
        await Step(()=>client.SetElevationAsync(target,aim.Elevation,ct),r=>r.ElevationDegrees==aim.Elevation,ct);
        await Step(()=>client.SetPowerAsync(target,aim.Power,ct),r=>r.PowerOptions?.Any(p=>p.Power==aim.Power&&p.State==2)==true,ct);
        await Step(()=>client.SetSectorAsync(target,aim.Sector,ct),r=>r.Sector==aim.Sector,ct);
        CheckFinal(aim,ct);
    }
    private void CheckFinal(Aim aim,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();verify();
        var final=read();
        if(final?.TelepadLinked!=true||final.BearingDegrees!=aim.Bearing||final.ElevationDegrees!=aim.Elevation||
            final.Sector!=aim.Sector||final.PowerOptions?.Any(p=>p.Power==aim.Power&&p.State==2)!=true)
            throw new InvalidOperationException("Console settings changed.");
    }
    public async Task<ActionReceipt> DispatchAsync(Aim aim,bool send,CancellationToken ct)
    {
        CheckFinal(aim,ct);
        return await client.Actions.WaitAsync(await (send?client.SendAsync(target,ct):client.ReceiveAsync(target,ct)),ct);
    }
    private async Task Step(Func<Task<ActionReceipt>> call,Func<TelescienceReading,bool> confirmed,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();verify();
        var existing=read();
        if(existing?.TelepadLinked!=true)throw new InvalidOperationException("Console unavailable.");
        if(confirmed(existing))return;
        var receipt=await client.Actions.WaitAsync(await call(),ct);
        if(receipt.State!="dispatched")throw new InvalidOperationException($"{receipt.State}: {receipt.Detail}");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while(true){
            deadline.Token.ThrowIfCancellationRequested();verify();
            var data=read();
            if(data?.TelepadLinked!=true)throw new InvalidOperationException("Console unavailable.");
            if(confirmed(data))return;
            await Task.Delay(150,deadline.Token);
        }
    }
}
