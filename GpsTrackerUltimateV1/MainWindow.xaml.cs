using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using Interceptor.Core;
using Interceptor.Core.Actions;
using Interceptor.Core.Datasets;
using Interceptor.Sdk;

namespace GpsTrackerUltimateV1;
public partial class MainWindow : Window
{
    private IMapRenderer? map;
    private int visibleLod=-1;
    private CancellationTokenSource? mapLoad, connection;
    private readonly Dictionary<(int,int),Image> chunks=new();
    private bool rendering, renderAgain, busy;
    private Point? pan;
    private HttpClient? http;
    private InterceptorClient? client;
    private DatasetCacheView<GpsReading>? gps;
    private DatasetCacheView<TelescienceReading>? telesci;
    private Calibration? calibration;
    private CalibrationPlan? jumpPlan;
    private ActionTarget? planTarget;
    private Point3? planOrigin;
    private long planGpsRevision;
    private StreamIdentity? planGpsIdentity;
    private long planGpsGeneration;
    private long calibrationRevision;
    private string? lastCalibrationMessage;
    private bool updatingGpsChoices, refreshingTargets, updatingTargets;
    private static bool SameTarget(ActionTarget? a,ActionTarget? b)=>a is not null&&b is not null&&a.Identity==b.Identity&&a.Generation==b.Generation;
    private ActionTarget? SelectedTarget= null;
    private void InvalidateCalibration(string reason)
    {
        calibration=null; jumpPlan=null; planTarget=null; planOrigin=null;planGpsIdentity=null;
        if(CalibrationStatus is not null)CalibrationStatus.Text=reason;
        if(PlanStatus is not null)PlanStatus.Text="";
    }
    private Point3? selected;
    private sealed record Source<T>(DatasetRecord<T> Record,string Label) { public override string ToString()=>Label; }
    private sealed record ConsoleChoice(ActionTarget Target) { public override string ToString()=>Target.Identity.SourceId+" / "+Target.WindowKey; }
    private sealed record SignalChoice(string Tag,Point3 Position) { public override string ToString()=>$"{Tag}  {Position.X}, {Position.Y}, {Position.Z}"; }
    public MainWindow(){InitializeComponent();Closed+=(_,_)=>{mapLoad?.Cancel();connection?.Cancel();http?.Dispose();};}
    private static Point3 Parse(string value)
    {
        var v=value.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
        if(v.Length!=3||v.Any(x=>x<1))throw new FormatException("Expected positive X Y Z.");
        return new(v[0],v[1],v[2]);
    }
    private int Level=>int.TryParse(MapZ?.Text,out int z)?z:-1;
    private async void LoadMap(object sender,RoutedEventArgs e)
    {
        var dme=new OpenFileDialog{Filter="BYOND project|*.dme"};if(dme.ShowDialog()!=true)return;
        var dmm=new OpenFileDialog{Filter="BYOND map|*.dmm",InitialDirectory=System.IO.Path.GetDirectoryName(dme.FileName)};if(dmm.ShowDialog()!=true)return;
        bool legacy=Backend.SelectedIndex==1;
        string? exe=null;
        if(!legacy){
            exe=SpacemanDmmMap.FindExecutable();
            if(exe is null){
                var picker=new OpenFileDialog{Title="Select SpacemanDMM dmm-tools.exe (or run tools/install-spacemandmm.ps1)",Filter="dmm-tools|dmm-tools.exe"};
                if(picker.ShowDialog()!=true)return;exe=picker.FileName;
            }
        }
        if(!int.TryParse(DmmLayer.Text,out int layer)||layer<1||legacy&&layer!=1){MapStatus.Text="Invalid DMM layer (IKVM supports layer 1).";return;}
        mapLoad?.Cancel();var token=(mapLoad=new()).Token;
        map=null;visibleLod=-1;chunks.Clear();Tiles.Children.Clear();Markers.Children.Clear();MapStatus.Text="Compiling map assets...";
        try {
            IMapRenderer result=legacy
                ?await Task.Run(()=>MapRenderer.Open(dme.FileName,dmm.FileName),token)
                :await Task.Run(()=>SpacemanDmmMap.OpenAsync(exe!,dme.FileName,dmm.FileName,layer,token),token);
            if(token.IsCancellationRequested)return;
            map=result;Surface.Width=result.Width*MapRenderer.Tile;Surface.Height=result.Height*MapRenderer.Tile;
            MapStatus.Text=$"{result.Width} × {result.Height} — {result.Description}";DrawMarkers();await RenderVisible();
        }catch(Exception ex){if(!token.IsCancellationRequested)MapStatus.Text=ex.Message;}
    }
    private async Task RenderVisible()
    {
        if(rendering){renderAgain=true;return;}rendering=true;
        try {
            do {
                renderAgain=false;var current=map;if(current is null)return;
                double size=IMapRenderer.Chunk*IMapRenderer.Tile,scale=Scale.ScaleX;
                int lod=current is SpacemanDmmMap?Math.Clamp((int)Math.Floor(Math.Log2(1/scale)),0,3):0;
                if(lod!=visibleLod){chunks.Clear();Tiles.Children.Clear();visibleLod=lod;}
                var x0=Math.Max(0,(int)(Viewport.HorizontalOffset/scale/size)-1);
                var y0=Math.Max(0,(int)(Viewport.VerticalOffset/scale/size)-1);
                var x1=Math.Min((current.Width-1)/MapRenderer.Chunk,(int)((Viewport.HorizontalOffset+Viewport.ViewportWidth)/scale/size)+1);
                var y1=Math.Min((current.Height-1)/MapRenderer.Chunk,(int)((Viewport.VerticalOffset+Viewport.ViewportHeight)/scale/size)+1);
                foreach(var key in chunks.Keys.Where(k=>k.Item1<x0||k.Item1>x1||k.Item2<y0||k.Item2>y1).ToArray())
                {Tiles.Children.Remove(chunks[key]);chunks.Remove(key);}
                for(int y=y0;y<=y1&&!renderAgain;y++)for(int x=x0;x<=x1&&!renderAgain;x++){
                    if(chunks.ContainsKey((x,y)))continue;
                    var bitmap=await Task.Run(()=>current.Render(x,y,lod));
                    if(map!=current){renderAgain=true;break;}
                    var image=new Image{Source=bitmap,Width=Math.Min(size,current.Width*IMapRenderer.Tile-x*size),Height=Math.Min(size,current.Height*IMapRenderer.Tile-y*size),Stretch=Stretch.Fill};
                    RenderOptions.SetBitmapScalingMode(image,BitmapScalingMode.NearestNeighbor);
                    Canvas.SetLeft(image,x*size);Canvas.SetTop(image,y*size);Tiles.Children.Add(image);chunks[(x,y)]=image;
                }
            }while(renderAgain);
        }catch(Exception ex){MapStatus.Text=ex.Message;}finally{rendering=false;}
    }
    private async void ViewportChanged(object sender,ScrollChangedEventArgs e)=>await RenderVisible();
    private void Zoom(double factor){Scale.ScaleX=Scale.ScaleY=Math.Clamp(Scale.ScaleX*factor,0.125,4);_=RenderVisible();}
    private void ZoomIn(object s,RoutedEventArgs e)=>Zoom(1.25);
    private void ZoomOut(object s,RoutedEventArgs e)=>Zoom(0.8);
    private void MapWheel(object s,MouseWheelEventArgs e){Zoom(e.Delta>0?1.25:0.8);e.Handled=true;}
    private void StartPan(object s,MouseButtonEventArgs e){pan=e.GetPosition(Viewport);Surface.CaptureMouse();e.Handled=true;}
    private void EndPan(object s,MouseButtonEventArgs e){pan=null;Surface.ReleaseMouseCapture();}
    private void Pan(object s,MouseEventArgs e){if(pan is not Point old||e.RightButton!=MouseButtonState.Pressed)return;var p=e.GetPosition(Viewport);Viewport.ScrollToHorizontalOffset(Viewport.HorizontalOffset+old.X-p.X);Viewport.ScrollToVerticalOffset(Viewport.VerticalOffset+old.Y-p.Y);pan=p;}
    private void PickPoint(object s,MouseButtonEventArgs e)
    {
        if(map is null||Level<1)return;var p=e.GetPosition(Surface);
        int x=(int)Math.Floor(p.X/32)+1,y=map.Height-(int)Math.Floor(p.Y/32);
        if(x<1||x>map.Width||y<1||y>map.Height)return;
        Select(new(x,y,Level));
    }
    private void Select(Point3 p){selected=p;Destination.Text=$"{p.X} {p.Y} {p.Z}";DrawMarkers();}
    private void MapZChanged(object s,TextChangedEventArgs e){if(Markers is not null)DrawMarkers();}
    private void DrawMarkers()
    {
        if(Markers is null)return;Markers.Children.Clear();if(map is null)return;
        void Mark(Point3 p,string label,Brush color){
            if(p.Z!=Level||p.X<1||p.X>map.Width||p.Y<1||p.Y>map.Height)return;
            var dot=new Ellipse{Width=22,Height=22,Fill=color,Stroke=Brushes.Black,StrokeThickness=2};
            double x=(p.X-0.5)*32,y=(map.Height-p.Y+0.5)*32;
            Canvas.SetLeft(dot,x-11);Canvas.SetTop(dot,y-11);Markers.Children.Add(dot);
            var text=new TextBlock{Text=label,Foreground=Brushes.White,Background=Brushes.Black,FontSize=22};
            Canvas.SetLeft(text,x+12);Canvas.SetTop(text,y-12);Markers.Children.Add(text);
        }
        if(SelectedGps() is {} source){
            var value=source.Value;
            if(value.Powered==true&&value.Position is {} own)Mark(new(own.X,own.Y,own.Z),value.Tag??"GPS",Brushes.Cyan);
            if(value.Powered==true)foreach(var signal in value.Signals??[])if(signal.Position is {} pos)Mark(new(pos.X,pos.Y,pos.Z),signal.Tag??"GPS",Brushes.Lime);
        }
        if(selected is {} point)Mark(point,"Target",Brushes.Orange);
    }
    private async void Connect(object s,RoutedEventArgs e)
    {
        if(busy)return;connection?.Cancel();http?.Dispose();client=null;gps=null;telesci=null;Targets.ItemsSource=null;GpsSources.ItemsSource=null;InvalidateCalibration("Recalibrate after reconnect.");
        var token=(connection=new()).Token;
        try{
            http=new(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false,UseCookies=false}){BaseAddress=new Uri(Endpoint.Text),Timeout=Timeout.InfiniteTimeSpan};
            var current=client=new(http,ReadKey.Password,string.IsNullOrWhiteSpace(ActionKey.Password)?null:ActionKey.Password);
            ConnectionStatus.Text="Connecting...";
            _=WatchGps(current,token);_=WatchConsole(current,token);
            _=RefreshLoop(current,token);
            await Task.CompletedTask;
        }catch(Exception ex){if(!token.IsCancellationRequested)ConnectionStatus.Text=ex.Message;}
    }
    private async Task WatchGps(InterceptorClient current,CancellationToken ct)
    {
        try{await foreach(var view in current.WatchDatasetCacheAsync(DatasetKeys.Gps,ct)){
            if(ct.IsCancellationRequested)return;gps=view;
            if(!view.IsSynchronized){jumpPlan=null;planGpsIdentity=null;if(PlanStatus is not null)PlanStatus.Text="GPS disconnected; plan again or enter observed landing manually.";}
            var previous=(GpsSources.SelectedItem as Source<GpsReading>)?.Record.Identity;
            Source<GpsReading>[] records=view.IsSynchronized?view.Records.Select(r=>new Source<GpsReading>(r,$"{r.Value.Tag} / {r.Identity.SourceId} / {r.Identity.StreamId}")).ToArray():[];
            var old=GpsSources.ItemsSource as Source<GpsReading>[];
            if(old is null||!old.Select(x=>(x.Record.Identity,x.Record.Generation,x.Label)).SequenceEqual(records.Select(x=>(x.Record.Identity,x.Record.Generation,x.Label))))
            {
                updatingGpsChoices=true;
                try{GpsSources.ItemsSource=records;GpsSources.SelectedItem=records.FirstOrDefault(x=>x.Record.Identity==previous)??records.FirstOrDefault();}
                finally{updatingGpsChoices=false;}
            }
            UpdateGpsPresentation();
            ConnectionStatus.Text=view.IsSynchronized?$"GPS synchronized • {records.Length} sources":"GPS disconnected / synchronizing";
        }}catch(Exception ex){if(!ct.IsCancellationRequested){gps=null;GpsSources.ItemsSource=null;ConnectionStatus.Text=ex.Message;UpdateGpsPresentation();}}
    }
    private async Task WatchConsole(InterceptorClient current,CancellationToken ct)
    {
        try{await foreach(var view in current.WatchDatasetCacheAsync(DatasetKeys.Telescience,ct)){
            if(ct.IsCancellationRequested)return;telesci=view;
            UpdateConsolePresentation();
        }}catch(Exception ex){if(!ct.IsCancellationRequested){telesci=null;InvalidateCalibration("Console feed lost.");ConsoleStatus.Text=ex.Message;}}
    }
    private DatasetRecord<TelescienceReading>? CurrentRecord()
    {
        var target=(Targets.SelectedItem as ConsoleChoice)?.Target;
        return target is not null&&telesci?.IsSynchronized==true?telesci.Records.FirstOrDefault(r=>r.Identity==target.Identity&&r.Generation==target.Generation):null;
    }
    private TelescienceReading? CurrentReading()=>CurrentRecord()?.Value;
    private void UpdateConsolePresentation()
    {
        var record=CurrentRecord();
        var data=record?.Value;
        ConsoleStatus.Text=data is null?"Console unavailable":$"Bearing {data.BearingDegrees}; elevation {data.ElevationDegrees}; Z {data.Sector}; "+string.Join(" ",data.Messages??[]);
        if(data?.TelepadLinked!=true){InvalidateCalibration("Console disconnected or unlinked.");lastCalibrationMessage=null;return;}
        string message=string.Join(" ",data.Messages??[]);
        bool requires=message.Contains("Calibration required.",StringComparison.OrdinalIgnoreCase);
        bool recalibrated=message.Contains("Calibration successful.",StringComparison.OrdinalIgnoreCase);
        // A persistent notification is not a new recalibration on each feed frame.
        if(requires||(recalibrated&&message!=lastCalibrationMessage&&record!.Revision>calibrationRevision))
            InvalidateCalibration("Console calibration changed.");
        lastCalibrationMessage=message;
    }
    private async Task RefreshLoop(InterceptorClient c,CancellationToken ct)
    {
        if(!c.CanSubmitActions){ActionStatus.Text="Read-only: action key not configured.";return;}
        try{
            while(!ct.IsCancellationRequested){
                if(!busy)try{await FindTargets(c,ct);}catch(Exception ex) when(!ct.IsCancellationRequested){
                    ActionStatus.Text="Console discovery: "+ex.Message;
                    InvalidateCalibration("Console discovery failed.");Targets.ItemsSource=null;
                }
                await Task.Delay(TimeSpan.FromSeconds(2),ct);
            }
        }catch(OperationCanceledException) when(ct.IsCancellationRequested){}
    }
    private async Task FindTargets(InterceptorClient c,CancellationToken ct)
    {
        if(!c.CanSubmitActions||refreshingTargets)return;
        refreshingTargets=true;
        try{
            var choices=(await c.Actions.GetTargetsAsync(ct)).Where(t=>t.InterfaceName=="Telesci").Select(t=>new ConsoleChoice(t)).ToArray();
            if(ct.IsCancellationRequested||busy)return;
            var previous=(Targets.SelectedItem as ConsoleChoice)?.Target;
            var old=Targets.ItemsSource as ConsoleChoice[];
            if(old is not null&&old.Length==choices.Length&&old.Zip(choices).All(x=>SameTarget(x.First.Target,x.Second.Target)&&x.First.Target.Actions.SequenceEqual(x.Second.Target.Actions)))return;
            updatingTargets=true;
            try{Targets.ItemsSource=choices;Targets.SelectedItem=choices.FirstOrDefault(x=>SameTarget(x.Target,previous))??(choices.Length==1?choices[0]:null);}
            finally{updatingTargets=false;}
            ApplyTargetSelection();
        }finally{refreshingTargets=false;}
    }
    private async void RefreshTargets(object s,RoutedEventArgs e){if(busy||client is null||connection is null)return;try{await FindTargets(client,connection.Token);}catch(Exception ex){ActionStatus.Text=ex.Message;}}
    private DatasetRecord<GpsReading>? SelectedGps()
    {
        var id=(GpsSources?.SelectedItem as Source<GpsReading>)?.Record.Identity;
        return id is not null&&gps?.IsSynchronized==true?gps.Records.FirstOrDefault(x=>x.Identity==id):null;
    }
    private void GpsChanged(object s,SelectionChangedEventArgs e)
    {
        if(!updatingGpsChoices)UpdateGpsPresentation();
    }
    private void UpdateGpsPresentation()
    {
        var source=SelectedGps()?.Value;
        var items=source?.Powered==true?(source.Signals??[]).Where(x=>x.Position is not null).Select(x=>new SignalChoice(x.Tag??"GPS",new(x.Position!.X,x.Position.Y,x.Position.Z))).ToArray():[];
        var old=Signals.SelectedItem as SignalChoice;
        if(Signals.ItemsSource is not SignalChoice[] previous||!previous.SequenceEqual(items))
        {
            // Do not move the selected teleport target as a side effect of live updates.
            updatingGpsChoices=true;
            try{Signals.ItemsSource=items;Signals.SelectedItem=items.FirstOrDefault(x=>x==old);}
            finally{updatingGpsChoices=false;}
        }
        GpsPosition.Text=source?.Powered==true&&source.Position is {} own?$"GPS {source.Tag}: {own.X}, {own.Y}, {own.Z} — {source.Area}":"No current GPS position";
        DrawMarkers();
    }
    private void SignalSelected(object s,SelectionChangedEventArgs e){if(!updatingGpsChoices&&Signals.SelectedItem is SignalChoice signal)Select(signal.Position);}
    private void TargetChanged(object s,SelectionChangedEventArgs e){if(!updatingTargets)ApplyTargetSelection();}
    private void ApplyTargetSelection()
    {
        var target=(Targets.SelectedItem as ConsoleChoice)?.Target;
        if(!SameTarget(SelectedTarget,target)){InvalidateCalibration("Calibrate selected console.");lastCalibrationMessage=null;}
        SelectedTarget=target;
        if(ConsoleStatus is not null)UpdateConsolePresentation();
    }
    private void CalibrationChanged(object s,TextChangedEventArgs e)
    {
        calibration=null;
        if(s==Origin){jumpPlan=null;planTarget=null;planOrigin=null;if(PlanStatus is not null)PlanStatus.Text="";}
        if(CalibrationStatus is not null)CalibrationStatus.Text="Calibration needs calculation.";
    }
    private void SetOriginFromGps(object s,RoutedEventArgs e)
    {
        if(SelectedGps()?.Value is {Powered:true,Position:{} pos})Origin.Text=$"{pos.X} {pos.Y} {pos.Z}";
        else CalibrationStatus.Text="No powered GPS position.";
    }
    private void CaptureLanding(object s,RoutedEventArgs e)
    {
        var source=SelectedGps();
        if(jumpPlan is not {} plan||!SameTarget(planTarget,(Targets.SelectedItem as ConsoleChoice)?.Target)||planOrigin is null)
        {CalibrationStatus.Text="Plan a manual jump first.";return;}
        if(source?.Value is not {Powered:true,Position:{} pos}||source.Revision<=planGpsRevision||source.Identity!=planGpsIdentity||source.Generation!=planGpsGeneration)
        {CalibrationStatus.Text="Wait for a new powered GPS reading after the manual jump.";return;}
        var data=CurrentReading();
        if(data?.BearingDegrees!=plan.Aim.Bearing||data.ElevationDegrees!=plan.Aim.Elevation||data.Sector!=plan.Aim.Sector||
            data.PowerOptions?.Any(p=>p.Power==plan.Aim.Power&&p.State==2)!=true)
        {CalibrationStatus.Text="Console settings differ from the planned jump; use actual observed settings manually.";return;}
        if(pos.Z!=plan.Aim.Sector||pos.X<plan.MinX||pos.X>plan.MaxX||pos.Y<plan.MinY||pos.Y>plan.MaxY)
        {CalibrationStatus.Text="GPS landing outside the predicted calibration area.";return;}
        var aim=plan.Aim;
        Jumps.Text=$"{aim.Bearing} {aim.Elevation} {aim.Power} {pos.X} {pos.Y} {pos.Z}";
        Calibrate(s,e);
    }
    private async void PlanJump(object s,RoutedEventArgs e)
    {
        try{
            var current=map??throw new InvalidOperationException("Load the origin sector map.");
            var origin=Parse(Origin.Text);
            if(origin.Z!=Level)throw new InvalidOperationException("Load the origin sector.");
            var chosen=(Targets.SelectedItem as ConsoleChoice)?.Target;
            var gpsAtStart=SelectedGps();
            var reading=CurrentReading();
            if(reading?.TelepadLinked!=true)throw new InvalidOperationException("Select a synchronized linked console first.");
            var powers=(reading.PowerOptions??[]).Where(p=>p.State is 1 or 2).Select(p=>p.Power).ToArray();
            PlanStatus.Text="Calculating an informative manual jump...";
            var plan=await Task.Run(()=>TelepadMath.PlanCalibration(origin,current.Width,current.Height,powers));
            if(map!=current||Parse(Origin.Text)!=origin||Level!=origin.Z||!SameTarget(chosen,(Targets.SelectedItem as ConsoleChoice)?.Target))throw new InvalidOperationException("Origin or map changed; plan again.");
            if(plan is null){PlanStatus.Text="No guaranteed one-jump setting found. Try a larger safe area or more available power.";return;}
            jumpPlan=plan;planTarget=chosen;planOrigin=origin;planGpsRevision=gpsAtStart?.Revision??0;planGpsIdentity=gpsAtStart?.Identity;planGpsGeneration=gpsAtStart?.Generation??0;
            var aim=plan.Aim;
            PlanStatus.Text=$"Manual jump: bearing {aim.Bearing}, elevation {aim.Elevation}, power {aim.Power}, Z {aim.Sector}. Possible landing X {plan.MinX}–{plan.MaxX}, Y {plan.MinY}–{plan.MaxY}. Verify the whole area is safe before jumping. Enter actual landing below.";
        }catch(Exception ex){PlanStatus.Text=ex.Message;}
    }
    private void Calibrate(object s,RoutedEventArgs e)
    {
        calibration=null;
        try{
            if(CurrentReading()?.TelepadLinked!=true)throw new InvalidOperationException("Select a synchronized linked console first.");
            var origin=Parse(Origin.Text);
            var jumps=Jumps.Text.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Select(line=>{
                var v=line.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
                if(v.Length!=6||v[0] is <-900 or >900||v[1] is <1 or >=90||!TelepadMath.Powers.Contains(v[2])||v[3]<1||v[4]<1||v[5] is <5 or >15)throw new FormatException("Invalid jump.");
                return new Jump(v[0],v[1],v[2],new(v[3],v[4],v[5]));
            }).ToArray();
            if(map is null||jumps.Any(j=>j.Landing.Z!=Level||j.Landing.X<=1||j.Landing.X>=map.Width||j.Landing.Y<=1||j.Landing.Y>=map.Height))throw new InvalidOperationException("Load the landing sector map; edge/clamped jumps cannot calibrate reliably.");
            var candidates=TelepadMath.Fit(origin,jumps);
            if(candidates.Length==1){calibration=candidates[0];calibrationRevision=CurrentRecord()?.Revision??0;CalibrationStatus.Text=$"Bearing offset {calibration.Value.BearingOffset}; power offset {calibration.Value.PowerOffset}";}
            else CalibrationStatus.Text=candidates.Length==0?"Inconsistent jump: verify origin, controls and observed landing.":$"{candidates.Length} offsets remain possible due to tile rounding. Plan an informative jump or add an independent observation.";
        }catch(Exception ex){CalibrationStatus.Text=ex.Message;}
    }
    private async Task<Aim> Calculate()
    {
        var offset=calibration??throw new InvalidOperationException("Manual calibration required.");
        var origin=Parse(Origin.Text);var destination=Parse(Destination.Text);
        var reading=CurrentReading();
        if(reading?.TelepadLinked!=true)throw new InvalidOperationException("No synchronized linked console.");
        var powers=(reading.PowerOptions??[]).Where(p=>p.State is 1 or 2).Select(p=>p.Power).ToArray();
        var result=await Task.Run(()=>TelepadMath.Solve(origin,destination,offset,powers));
        var aim=result??throw new InvalidOperationException("No exact solution with available integer controls.");
        AimStatus.Text=$"Bearing {aim.Bearing}°, elevation {aim.Elevation}°, power {aim.Power}, sector {aim.Sector}";
        return aim;
    }
    private async void Preview(object s,RoutedEventArgs e){try{await Calculate();}catch(Exception ex){AimStatus.Text=ex.Message;}}
    private async void Send(object s,RoutedEventArgs e)=>await Execute(true);
    private async void Receive(object s,RoutedEventArgs e)=>await Execute(false);
    private async Task Execute(bool send)
    {
        if(busy)return;busy=true;SendButton.IsEnabled=ReceiveButton.IsEnabled=false;
        try{
            var c=client??throw new InvalidOperationException("Connect first.");
            var target=(Targets.SelectedItem as ConsoleChoice)?.Target??throw new InvalidOperationException("Select a console.");
            var ct=connection!.Token;var origin=Origin.Text;var destination=Destination.Text;var offset=calibration;
            var aim=await Calculate();
            if(MessageBox.Show(this,$"{(send?"Send to":"Receive from")} {destination}?\\nBearing {aim.Bearing}, elevation {aim.Elevation}, power {aim.Power}.","Confirm teleport",MessageBoxButton.OKCancel)!=MessageBoxResult.OK)return;
            void Verify(){
                ct.ThrowIfCancellationRequested();
                if(!SameTarget((Targets.SelectedItem as ConsoleChoice)?.Target,target)||Origin.Text!=origin||Destination.Text!=destination||calibration!=offset||CurrentReading()?.TelepadLinked!=true)
                    throw new InvalidOperationException("Target/calibration changed; aborted.");
            }
            var workflow=new TeleportWorkflow(c, target, ()=>CurrentReading(), Verify);
            await workflow.ConfigureAsync(aim,ct);
            Verify();
            var before=CurrentRecord()!;
            var receipt=await workflow.DispatchAsync(aim,send,ct);
            if(receipt.State!="dispatched"){ActionStatus.Text=$"{receipt.State}: {receipt.Detail}. Verify console before retrying.";return;}
            ActionStatus.Text="Dispatched — waiting for new console result.";
            using var outcomeDeadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            outcomeDeadline.CancelAfter(TimeSpan.FromSeconds(30));
            try{
                while(true){
                    var record=CurrentRecord();
                    if(record is null||!SameTarget(target,(Targets.SelectedItem as ConsoleChoice)?.Target))break;
                    if(record.Revision>before.Revision){
                        var message=string.Join(" ",record.Value.Messages??[]);
                        var oldMessage=string.Join(" ",before.Value.Messages??[]);
                        var changed=message!=oldMessage||!(record.Value.LastTeleportation??[]).SequenceEqual(before.Value.LastTeleportation??[]);
                        if(changed&&(message.Contains("Teleport successful.",StringComparison.OrdinalIgnoreCase)||message.Contains("ERROR",StringComparison.OrdinalIgnoreCase)||message.Contains("Calibration required.",StringComparison.OrdinalIgnoreCase)||message.Contains("recharging",StringComparison.OrdinalIgnoreCase)||message.Contains("in use",StringComparison.OrdinalIgnoreCase))){
                            ActionStatus.Text="Console: "+message+" (verify actual landing with GPS).";return;
                        }
                    }
                    await Task.Delay(200,outcomeDeadline.Token);
                }
            }catch(OperationCanceledException) when(!ct.IsCancellationRequested){}
            ActionStatus.Text="Dispatched; outcome unconfirmed. Verify game state; no automatic retry.";
        }catch(Exception ex){ActionStatus.Text=ex.Message+" — verify console before retrying.";}finally{busy=false;SendButton.IsEnabled=ReceiveButton.IsEnabled=true;}
    }
}
