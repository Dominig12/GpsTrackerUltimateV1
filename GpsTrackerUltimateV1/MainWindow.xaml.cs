using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Interceptor.Core;
using Interceptor.Core.Actions;
using Interceptor.Core.Datasets;
using Interceptor.Sdk;

namespace GpsTrackerUltimateV1;
public partial class MainWindow : Window
{
    private IMapRenderer? map;
    private CancellationTokenSource? mapLoad, connection;
    private readonly Dictionary<(int,int),Image> chunks=new();
    private readonly Dictionary<(int,int),int> chunkLods=new();
    private readonly WeightedLru<(int X,int Y,int Lod),BitmapSource> decoded=new(96L*1024*1024);
    private readonly DispatcherTimer gpsTimer=new(){Interval=TimeSpan.FromMilliseconds(50)};
    private readonly DispatcherTimer previewTimer=new(){Interval=TimeSpan.FromMilliseconds(120)};
    private bool gpsDirty;
    private long previewVersion;
    private Point3? lastFollow;
    private readonly Dictionary<int,IMapRenderer> sectors=new();
    private readonly Dictionary<int,MapAssignment> assignments=new();
    private bool ready;
    private string? lastDme;
    private string? signalFilter;
    private MapMarker[] gpsMarkers=[];
    private readonly ObservableCollection<SignalChoice> signalRows=new();
    private bool rendering, renderAgain, busy;
    private Point? pan,panStart;
    private bool panMoved;
    private readonly Dictionary<int,DmmTileIndex> tileIndexes=new();
    private ContextMenu? tileMenu;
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
    private string? previewPowers;
    private bool updatingGpsChoices, refreshingTargets, updatingTargets;
    private static bool SameTarget(ActionTarget? a,ActionTarget? b)=>a is not null&&b is not null&&a.Identity==b.Identity&&a.Generation==b.Generation;
    private ActionTarget? SelectedTarget= null;
    private void InvalidateCalibration(string reason)
    {
        calibration=null; jumpPlan=null; planTarget=null; planOrigin=null;planGpsIdentity=null;
        if(CalibrationStatus is not null)CalibrationStatus.Text=reason;
        if(PlanStatus is not null)PlanStatus.Text="";
        DrawMarkers();QueuePreview();
    }
    private Point3? selected;
    private sealed record Source<T>(DatasetRecord<T> Record,string Label) { public override string ToString()=>Label; }
    private sealed record ConsoleChoice(ActionTarget Target) { public override string ToString()=>Target.Identity.SourceId+" / "+Target.WindowKey; }
    private sealed class SignalChoice(string tag,Point3 position):INotifyPropertyChanged
    {
        public string Tag {get;}=tag;
        public Point3 Position {get;private set;}=position;
        public string Label=>$"{Tag}  {Position.X}, {Position.Y}, {Position.Z}";
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Update(Point3 next){if(Position==next)return;Position=next;PropertyChanged?.Invoke(this,new(nameof(Label)));}
        public override string ToString()=>Label;
    }
    public MainWindow()
    {
        InitializeComponent();
        gpsTimer.Tick+=(_,_)=>{if(gpsDirty){gpsDirty=false;UpdateGpsChoices();UpdateGpsPresentation();}};
        previewTimer.Tick+=async (_,_)=>{previewTimer.Stop();if(!busy)await RefreshPreview();};
        ready=true;
        Signals.ItemsSource=signalRows;
        Signals.DisplayMemberPath=nameof(SignalChoice.Label);
        gpsTimer.Start();
        Loaded+=(_,_)=>RestoreMaps();
        Closed+=(_,_)=>{gpsTimer.Stop();previewTimer.Stop();mapLoad?.Cancel();connection?.Cancel();http?.Dispose();};
    }
    private static Point3 Parse(string value)
    {
        var v=value.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
        if(v.Length!=3||v.Any(x=>x<1))throw new FormatException("Expected positive X Y Z.");
        return new(v[0],v[1],v[2]);
    }
    private int Level=>int.TryParse(MapZ?.Text,out int z)?z:-1;
    private async void LoadMap(object sender,RoutedEventArgs e)
    {
        var dme=new OpenFileDialog{Filter="BYOND project|*.dme",FileName=lastDme??""};if(dme.ShowDialog()!=true)return;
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
        int liveZ=Level;
        if(liveZ<1){MapStatus.Text="Enter a valid live Z.";return;}
        var assignment=new MapAssignment(liveZ,dme.FileName,dmm.FileName,exe,legacy,layer);
        await LoadAssignedMap(assignment,true);
    }
    private void RestoreMaps()
    {
        try{
            foreach(var entry in MapCatalog.Load())assignments[entry.Z]=entry;
            lastDme=assignments.Values.FirstOrDefault()?.Dme;
            UpdateSectorChoices();
            if(assignments.ContainsKey(Level))_=SwitchSector(Level);
            else if(assignments.Count>0)MapZ.Text=assignments.Keys.Min().ToString();
        }catch(Exception ex){MapStatus.Text="Map catalog: "+ex.Message;}
    }
    private async Task LoadAssignedMap(MapAssignment assignment,bool save)
    {
        mapLoad?.Cancel();var token=(mapLoad=new()).Token;
        MapStatus.Text=$"Preparing map Z {assignment.Z}...";
        try {
            IMapRenderer result=assignment.Legacy
                ?await Task.Run(()=>MapRenderer.Open(assignment.Dme,assignment.Dmm),token)
                :await Task.Run(()=>SpacemanDmmMap.OpenAsync(assignment.Exe is {} exe&&File.Exists(exe)?exe:SpacemanDmmMap.FindExecutable()??throw new IOException("Install SpacemanDMM first."),assignment.Dme,assignment.Dmm,assignment.Layer,token),token);
            if(token.IsCancellationRequested)return;
            DmmTileIndex? index=null;
            string? inspectError=null;
            try{index=await Task.Run(()=>DmmTileIndex.Load(assignment.Dmm,assignment.Layer,token),token);}
            catch(Exception ex) when(!token.IsCancellationRequested){inspectError=ex.Message;}
            if(token.IsCancellationRequested)return;
            sectors[assignment.Z]=result;tileIndexes.Remove(assignment.Z);
            if(index is not null&&index.Width==result.Width&&index.Height==result.Height)tileIndexes[assignment.Z]=index;
            else if(index is not null)inspectError="Tile index dimensions differ from rendered map.";
            if(save){
                assignments[assignment.Z]=assignment;lastDme=assignment.Dme;
                try{MapCatalog.Save(assignments.Values);}catch(Exception ex){ActionStatus.Text="Could not save map catalog: "+ex.Message;}
            }
            if(Level==assignment.Z)ActivateMap(assignment.Z);
            else MapStatus.Text=$"Prepared Z {assignment.Z}; select it in the Z list.";
            UpdateSectorChoices();
            if(inspectError is not null)ActionStatus.Text="Tile inspector: "+inspectError;
        }catch(Exception ex){if(!token.IsCancellationRequested)MapStatus.Text=ex.Message;}
    }
    private async Task SwitchSector(int z)
    {
        // Cancel old compilation on sector change; never relabel a different map.
        mapLoad?.Cancel();ActivateMap(z);
        if(!sectors.ContainsKey(z)&&assignments.TryGetValue(z,out var entry))await LoadAssignedMap(entry,false);
    }
    private void ActivateMap(int z)
    {
        if(!sectors.TryGetValue(z,out var entry)){
            map=null;chunks.Clear();chunkLods.Clear();decoded.Clear();Tiles.Children.Clear();
            Surface.Width=Surface.Height=0;MapStatus.Text=$"No prepared map for live Z {z}";DrawMarkers();return;
        }
        if(map!=entry){
            map=entry;chunks.Clear();chunkLods.Clear();decoded.Clear();Tiles.Children.Clear();
            Surface.Width=map.Width*32;Surface.Height=map.Height*32;
        }
        MapStatus.Text=$"{map.Width} × {map.Height} — {map.Description}";
        if(FollowGps.IsChecked==true&&SelectedGps()?.Value is {Powered:true,Position:{} own}&&own.Z==z)Center(new(own.X,own.Y,own.Z));
        else if(selected is {} destination&&destination.Z==z)Center(destination);
        DrawMarkers();QueuePreview();_=RenderVisible();
    }
    private void UpdateSectorChoices()
    {
        SectorChoices.ItemsSource=assignments.Keys.Union(sectors.Keys).Order().ToArray();
        SectorChoices.SelectedItem=assignments.ContainsKey(Level)||sectors.ContainsKey(Level)?Level:null;
    }
    private void SectorSelected(object s,SelectionChangedEventArgs e)
    {
        if(ready&&SectorChoices.SelectedItem is int z&&z!=Level)MapZ.Text=z.ToString();
    }
    private void ForgetSector(object s,RoutedEventArgs e)
    {
        int z=Level;if(!assignments.ContainsKey(z)&&!sectors.ContainsKey(z))return;
        if(MessageBox.Show(this,$"Forget the map assigned to live Z {z}? (Cached images remain on disk.)","Forget map",MessageBoxButton.OKCancel)!=MessageBoxResult.OK)return;
        mapLoad?.Cancel();assignments.Remove(z);sectors.Remove(z);tileIndexes.Remove(z);ActivateMap(z);UpdateSectorChoices();
        try{MapCatalog.Save(assignments.Values);}catch(Exception ex){MapStatus.Text=ex.Message;}
    }
    private async Task RenderVisible()
    {
        if(rendering){renderAgain=true;return;}rendering=true;
        try {
            do {
                renderAgain=false;var current=map;if(current is null)return;
                double size=IMapRenderer.Chunk*IMapRenderer.Tile,scale=Scale.ScaleX;
                int lod=current is SpacemanDmmMap?Math.Clamp((int)Math.Floor(Math.Log2(1/scale)),0,3):0;
                int x0=Math.Max(0,(int)(Viewport.HorizontalOffset/scale/size)-1);
                int y0=Math.Max(0,(int)(Viewport.VerticalOffset/scale/size)-1);
                int x1=Math.Min((current.Width-1)/16,(int)((Viewport.HorizontalOffset+Viewport.ViewportWidth)/scale/size)+1);
                int y1=Math.Min((current.Height-1)/16,(int)((Viewport.VerticalOffset+Viewport.ViewportHeight)/scale/size)+1);
                foreach(var key in chunks.Keys.Where(k=>k.Item1<x0||k.Item1>x1||k.Item2<y0||k.Item2>y1).ToArray())
                {Tiles.Children.Remove(chunks[key]);chunks.Remove(key);chunkLods.Remove(key);}
                var work=(from y in Enumerable.Range(y0,Math.Max(0,y1-y0+1))
                          from x in Enumerable.Range(x0,Math.Max(0,x1-x0+1))
                          where !chunkLods.TryGetValue((x,y),out var old)||old!=lod
                          orderby Math.Abs(x-(x0+x1)/2.0)+Math.Abs(y-(y0+y1)/2.0)
                          select (X:x,Y:y)).ToArray();
                foreach(var batch in work.Chunk(8)){
                    if(map!=current){renderAgain=true;break;}
                    var missing=batch.Where(k=>!decoded.TryGet((k.X,k.Y,lod),out _)).ToArray();
                    var loaded=missing.Length==0?Array.Empty<((int X,int Y) Key,BitmapSource Image)>():
                        await Task.Run(()=>missing.Select(k=>(Key:k,Image:current.Render(k.X,k.Y,lod))).ToArray());
                    if(map!=current){renderAgain=true;break;}
                    foreach(var item in loaded)decoded.Put((item.Key.X,item.Key.Y,lod),item.Image,(long)item.Image.PixelWidth*item.Image.PixelHeight*4);
                    foreach(var k in batch){
                        if(!decoded.TryGet((k.X,k.Y,lod),out var bitmap))continue;
                        if(!chunks.TryGetValue(k,out var image)){
                            image=new Image{Width=Math.Min(size,current.Width*32-k.X*size),Height=Math.Min(size,current.Height*32-k.Y*size),Stretch=Stretch.Fill};
                            RenderOptions.SetBitmapScalingMode(image,BitmapScalingMode.NearestNeighbor);
                            Canvas.SetLeft(image,k.X*size);Canvas.SetTop(image,k.Y*size);Tiles.Children.Add(image);chunks[k]=image;
                        }
                        image.Source=bitmap;chunkLods[k]=lod;
                    }
                    // Yield even on all-cache-hit batches, and coalesce scroll requests.
                    await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
                    if(renderAgain)break;
                }
            }while(renderAgain);
        }catch(Exception ex){MapStatus.Text=ex.Message;}finally{rendering=false;}
    }
    private async void ViewportChanged(object sender,ScrollChangedEventArgs e){DrawMarkers();await RenderVisible();}
    private ScrollContentPresenter? ContentViewport()
    {
        Viewport.ApplyTemplate();
        return Viewport.Template.FindName("PART_ScrollContentPresenter",Viewport) as ScrollContentPresenter;
    }
    private void Zoom(double factor,Point? anchor=null)
    {
        if(map is null)return;
        var presenter=ContentViewport();
        if(presenter is null)return;
        var screen=anchor??new Point(presenter.ActualWidth/2,presenter.ActualHeight/2);
        // Use the actual visual transform rather than adding scroll offsets to
        // coordinates relative to the outer ScrollViewer (which includes chrome).
        Viewport.UpdateLayout();
        var world=presenter.TranslatePoint(screen,Surface);
        double next=Math.Clamp(Scale.ScaleX*factor,0.125,4);
        if(next==Scale.ScaleX)return;
        FollowGps.IsChecked=false;
        Scale.ScaleX=Scale.ScaleY=next;
        // ScrollViewer clamps against the old extent until layout has run.
        Viewport.UpdateLayout();
        var projected=Surface.TranslatePoint(world,presenter);
        double x=MapZoomMath.CorrectOffset(Viewport.HorizontalOffset,projected.X,screen.X,Viewport.ScrollableWidth);
        double y=MapZoomMath.CorrectOffset(Viewport.VerticalOffset,projected.Y,screen.Y,Viewport.ScrollableHeight);
        Viewport.ScrollToHorizontalOffset(x);Viewport.ScrollToVerticalOffset(y);
        Viewport.UpdateLayout();
        DrawMarkers();_=RenderVisible();
    }
    private void ZoomIn(object s,RoutedEventArgs e)=>Zoom(1.25);
    private void ZoomOut(object s,RoutedEventArgs e)=>Zoom(0.8);
    private void MapWheel(object s,MouseWheelEventArgs e)
    {
        if(ContentViewport() is {} presenter)Zoom(Math.Pow(1.25,e.Delta/120.0),e.GetPosition(presenter));
        e.Handled=true;
    }
    private void Center(Point3 p)
    {
        if(map is null||p.Z!=Level)return;
        double scale=Scale.ScaleX;
        Viewport.ScrollToHorizontalOffset((p.X-.5)*32*scale-Viewport.ViewportWidth/2);
        Viewport.ScrollToVerticalOffset((map.Height-p.Y+.5)*32*scale-Viewport.ViewportHeight/2);
    }
    private void FitMap(object s,RoutedEventArgs e)
    {
        if(map is null)return;
        double next=Math.Clamp(Math.Min(Viewport.ViewportWidth/(map.Width*32),Viewport.ViewportHeight/(map.Height*32)),.125,4);
        Zoom(next/Scale.ScaleX);Viewport.ScrollToHome();
    }
    private void CenterGps(object s,RoutedEventArgs e)
    {
        if(SelectedGps()?.Value is {Powered:true,Position:{} pos}){
            if(assignments.ContainsKey(pos.Z)&&Level!=pos.Z)MapZ.Text=pos.Z.ToString();
            Center(new(pos.X,pos.Y,pos.Z));
        }
    }
    private void StartPan(object s,MouseButtonEventArgs e)
    {
        if(map is null)return;
        panStart=pan=e.GetPosition(Viewport);panMoved=false;Surface.CaptureMouse();e.Handled=true;
    }
    private void EndPan(object s,MouseButtonEventArgs e)
    {
        bool click=panStart is not null&&!panMoved;
        var point=TileAt(e.GetPosition(Surface));
        pan=null;panStart=null;Surface.ReleaseMouseCapture();e.Handled=true;
        if(click&&point is {} tile)ShowTileMenu(tile);
    }
    private void Pan(object s,MouseEventArgs e)
    {
        if(pan is not Point old||panStart is not Point start||e.RightButton!=MouseButtonState.Pressed)return;
        var p=e.GetPosition(Viewport);
        if(!panMoved){
            if(Math.Abs(p.X-start.X)<SystemParameters.MinimumHorizontalDragDistance&&Math.Abs(p.Y-start.Y)<SystemParameters.MinimumVerticalDragDistance)return;
            panMoved=true;FollowGps.IsChecked=false;
        }
        Viewport.ScrollToHorizontalOffset(Viewport.HorizontalOffset+old.X-p.X);
        Viewport.ScrollToVerticalOffset(Viewport.VerticalOffset+old.Y-p.Y);pan=p;
    }
    private void PanCaptureLost(object s,MouseEventArgs e){pan=null;panStart=null;}
    private Point3? TileAt(Point p)
    {
        if(map is null||Level<1)return null;
        int x=(int)Math.Floor(p.X/32)+1,y=map.Height-(int)Math.Floor(p.Y/32);
        return x>=1&&x<=map.Width&&y>=1&&y<=map.Height?new Point3(x,y,Level):null;
    }
    private void PickPoint(object s,MouseButtonEventArgs e)
    {
        if(TileAt(e.GetPosition(Surface)) is {} point)Select(point);
    }
    private void ShowTileMenu(Point3 point)
    {
        if(tileMenu is not null)tileMenu.IsOpen=false;
        var menu=new ContextMenu{PlacementTarget=Surface,Placement=System.Windows.Controls.Primitives.PlacementMode.MousePoint,MaxHeight=520};
        tileMenu=menu;
        menu.Items.Add(new MenuItem{Header=$"Tile {point.X}, {point.Y}, {point.Z} — static DMM",IsEnabled=false});
        var selectItem=new MenuItem{Header="Set as teleport target"};
        selectItem.Click+=(_,_)=>Select(point);menu.Items.Add(selectItem);
        var copy=new MenuItem{Header="Copy coordinates"};
        copy.Click+=(_,_)=>TryCopy($"{point.X} {point.Y} {point.Z}");menu.Items.Add(copy);
        menu.Items.Add(new Separator());
        if(tileIndexes.TryGetValue(point.Z,out var index)){
            var atoms=index.At(point.X,point.Y);
            if(atoms.Count==0)menu.Items.Add(new MenuItem{Header="No static objects indexed",IsEnabled=false});
            foreach(var group in atoms.GroupBy(a=>a.Category).OrderBy(g=>g.Key=="area"?2:g.Key=="turf"?1:0)){
                var category=new MenuItem{Header=$"{group.Key} ({group.Count()})"};
                foreach(var atom in group){
                    var item=new MenuItem{Header=atom.Label,ToolTip=atom.TypePath};
                    var path=new MenuItem{Header="Copy type path"};
                    path.Click+=(_,_)=>TryCopy(atom.TypePath);item.Items.Add(path);
                    item.Items.Add(new MenuItem{Header=atom.TypePath,IsEnabled=false});
                    if(!string.IsNullOrWhiteSpace(atom.Overrides)){
                        var props=new MenuItem{Header="Show map overrides"};
                        props.Click+=(_,_)=>MessageBox.Show(this,atom.Overrides,atom.TypePath);
                        item.Items.Add(props);
                    }
                    category.Items.Add(item);
                }
                menu.Items.Add(category);
            }
        }else menu.Items.Add(new MenuItem{Header="Static tile index unavailable — reload source map",IsEnabled=false});
        var live=gpsMarkers.Where(m=>m.Point==point).ToArray();
        if(live.Length>0){menu.Items.Add(new Separator());foreach(var marker in live)menu.Items.Add(new MenuItem{Header="GPS: "+marker.Label,IsEnabled=false});}
        menu.IsOpen=true;
    }
    private void TryCopy(string text)
    {
        try{Clipboard.SetText(text);}catch(System.Runtime.InteropServices.ExternalException){ActionStatus.Text="Clipboard unavailable.";}
    }
    private void Select(Point3 p){selected=p;Destination.Text=$"{p.X} {p.Y} {p.Z}";DrawMarkers();}
    private void MapZChanged(object s,TextChangedEventArgs e)
    {
        if(!ready||Markers is null||SectorChoices is null)return;
        _=SwitchSector(Level);UpdateSectorChoices();
    }
    private void DrawMarkers()
    {
        if(!ready||Markers is null||Viewport is null||Scale is null)return;
        Point3? pad=null;
        if(Origin is not null)try{pad=Parse(Origin.Text);}catch(FormatException){}catch(OverflowException){}
        double scale=Scale.ScaleX;
        Markers.Update(gpsMarkers,map?.Width??0,map?.Height??0,Level,scale,
            new Rect(Viewport.HorizontalOffset/scale,Viewport.VerticalOffset/scale,Math.Max(0,Viewport.ViewportWidth/scale),Math.Max(0,Viewport.ViewportHeight/scale)),pad,selected,jumpPlan);
    }
    private void QueuePreview()
    {
        if(!ready||AimStatus is null||SendButton is null||ReceiveButton is null)return;
        previewVersion++;previewTimer.Stop();SendButton.IsEnabled=ReceiveButton.IsEnabled=false;
        if(!busy)previewTimer.Start();
    }
    private void DestinationChanged(object s,TextChangedEventArgs e)
    {
        if(Destination is null)return;
        try{selected=Parse(Destination.Text);}catch{selected=null;}
        DrawMarkers();QueuePreview();
    }
    private async Task RefreshPreview()
    {
        long version=previewVersion;
        try{
            var aim=await Calculate(false);
            if(version!=previewVersion||busy)return;
            AimStatus.Text=$"Bearing {aim.Bearing}°, elevation {aim.Elevation}°, power {aim.Power}, Z {aim.Sector}";
            SendButton.IsEnabled=ReceiveButton.IsEnabled=client?.CanSubmitActions==true;
        }catch(Exception ex){if(version==previewVersion&&!busy)AimStatus.Text=ex.Message;}
    }
    private async void Connect(object s,RoutedEventArgs e)
    {
        if(busy)return;connection?.Cancel();http?.Dispose();client=null;gps=null;telesci=null;gpsMarkers=[];gpsDirty=false;Targets.ItemsSource=null;GpsSources.ItemsSource=null;UpdateGpsPresentation();InvalidateCalibration("Recalibrate after reconnect.");
        var token=(connection=new()).Token;
        try{
            http=new(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false,UseCookies=false}){BaseAddress=new Uri(Endpoint.Text),Timeout=Timeout.InfiniteTimeSpan};
            var current=client=new(http,ReadKey.Password,string.IsNullOrWhiteSpace(ActionKey.Password)?null:ActionKey.Password);
            ConnectionStatus.Text="Connecting...";
            _=Task.Run(()=>WatchGps(current,token));_=WatchConsole(current,token);
            _=RefreshLoop(current,token);
            await Task.CompletedTask;
        }catch(Exception ex){if(!token.IsCancellationRequested)ConnectionStatus.Text=ex.Message;}
    }
    private async Task WatchGps(InterceptorClient current,CancellationToken ct)
    {
        try{
            await foreach(var view in current.WatchDatasetCacheAsync(DatasetKeys.Gps,ct).ConfigureAwait(false)){
                if(ct.IsCancellationRequested)return;
                // Parsing and cache snapshots stay off the UI thread; one pending
                // dispatcher operation at most. Visual refresh coalesces at 20 Hz.
                await Dispatcher.InvokeAsync(()=>{
                    if(ct.IsCancellationRequested)return;
                    gps=view;
                    if(!view.IsSynchronized){gpsDirty=false;jumpPlan=null;planGpsIdentity=null;PlanStatus.Text="GPS disconnected; plan again or enter observed landing manually.";UpdateGpsChoices();UpdateGpsPresentation();}
                    else gpsDirty=true;
                },DispatcherPriority.Background,ct);
            }
        }catch(Exception ex){if(!ct.IsCancellationRequested)await Dispatcher.InvokeAsync(()=>{
            if(ct.IsCancellationRequested)return;gps=null;GpsSources.ItemsSource=null;ConnectionStatus.Text=ex.Message;UpdateGpsPresentation();
        });}
    }
    private void UpdateGpsChoices()
    {
        var previous=(GpsSources.SelectedItem as Source<GpsReading>)?.Record.Identity;
        Source<GpsReading>[] records=gps?.IsSynchronized==true?gps.Records.Select(r=>new Source<GpsReading>(r,$"{r.Value.Tag} / {r.Identity.SourceId} / {r.Identity.StreamId}")).ToArray():[];
        var old=GpsSources.ItemsSource as Source<GpsReading>[];
        if(old is null||!old.Select(x=>(x.Record.Identity,x.Record.Generation,x.Label)).SequenceEqual(records.Select(x=>(x.Record.Identity,x.Record.Generation,x.Label)))){
            updatingGpsChoices=true;
            try{GpsSources.ItemsSource=records;GpsSources.SelectedItem=records.FirstOrDefault(x=>x.Record.Identity==previous)??records.FirstOrDefault();}
            finally{updatingGpsChoices=false;}
        }
        ConnectionStatus.Text=gps?.IsSynchronized==true?$"GPS synchronized • {records.Length} sources":"GPS disconnected / synchronizing";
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
        string signature=string.Join(",",(data.PowerOptions??[]).Where(p=>p.State is 1 or 2).Select(p=>p.Power));
        if(signature!=previewPowers){previewPowers=signature;QueuePreview();}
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
        if(Signals is null||GpsPosition is null)return;
        var source=SelectedGps()?.Value;
        var items=source?.Powered==true?(source.Signals??[]).Where(x=>x.Position is not null).Select(x=>new SignalChoice(x.Tag??"GPS",new(x.Position!.X,x.Position.Y,x.Position.Z))).ToArray():[];
        var markerList=new List<MapMarker>(items.Length+1);
        if(source?.Powered==true&&source.Position is {} ownMarker)markerList.Add(new(new(ownMarker.X,ownMarker.Y,ownMarker.Z),source.Tag??"GPS",Brushes.Cyan));
        markerList.AddRange(items.Select(x=>new MapMarker(x.Position,x.Tag,Brushes.Lime)));
        gpsMarkers=markerList.ToArray();
        if(!string.IsNullOrWhiteSpace(signalFilter))items=items.Where(x=>x.Label.Contains(signalFilter,StringComparison.OrdinalIgnoreCase)).ToArray();
        // Keep list objects stable as coordinates change. Match unique tags;
        // duplicate tags cannot be safely tracked as identities.
        var old=Signals.SelectedItem as SignalChoice;
        updatingGpsChoices=true;
        try{
            if(signalRows.Select(x=>x.Tag).SequenceEqual(items.Select(x=>x.Tag))&&items.Select(x=>x.Tag).Distinct().Count()==items.Length){
                for(int index=0;index<items.Length;index++)signalRows[index].Update(items[index].Position);
            }else if(!signalRows.Select(x=>(x.Tag,x.Position)).SequenceEqual(items.Select(x=>(x.Tag,x.Position)))){
                signalRows.Clear();
                foreach(var item in items)signalRows.Add(item);
                if(old is not null){
                    var matches=signalRows.Where(x=>x.Tag==old.Tag).ToArray();
                    Signals.SelectedItem=matches.Length==1?matches[0]:matches.FirstOrDefault(x=>x.Position==old.Position);
                }
            }
        }finally{updatingGpsChoices=false;}
        GpsPosition.Text=source?.Powered==true&&source.Position is {} own?$"GPS {source.Tag}: {own.X}, {own.Y}, {own.Z} — {source.Area}":"No current GPS position";
        if(source?.Powered==true&&source.Position is {} ownPos){
            var point=new Point3(ownPos.X,ownPos.Y,ownPos.Z);
            if(FollowGps?.IsChecked==true&&point!=lastFollow){
                if(assignments.ContainsKey(point.Z)&&Level!=point.Z)MapZ.Text=point.Z.ToString();
                Center(point);lastFollow=point;
            }
        }else lastFollow=null;
        DrawMarkers();
    }
    private void FilterSignals(object s,TextChangedEventArgs e)
    {
        if(!ready)return;signalFilter=SignalFilter.Text;UpdateGpsPresentation();
    }
    private void FollowChanged(object s,RoutedEventArgs e)
    {
        if(!ready)return;lastFollow=null;if(FollowGps.IsChecked==true)CenterGps(s,e);
    }
    private void SignalSelected(object s,SelectionChangedEventArgs e){if(!updatingGpsChoices&&Signals.SelectedItem is SignalChoice signal){FollowGps.IsChecked=false;Select(signal.Position);if(assignments.ContainsKey(signal.Position.Z)&&Level!=signal.Position.Z)MapZ.Text=signal.Position.Z.ToString();Center(signal.Position);}}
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
        DrawMarkers();QueuePreview();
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
        }catch(Exception ex){PlanStatus.Text=ex.Message;}finally{DrawMarkers();}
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
        }catch(Exception ex){CalibrationStatus.Text=ex.Message;}finally{QueuePreview();DrawMarkers();}
    }
    private async Task<Aim> Calculate(bool show=true)
    {
        var offset=calibration??throw new InvalidOperationException("Manual calibration required.");
        var origin=Parse(Origin.Text);var destination=Parse(Destination.Text);
        if(sectors.TryGetValue(destination.Z,out var sector)&&(destination.X>sector.Width||destination.Y>sector.Height))throw new InvalidOperationException("Destination outside the mapped sector.");
        var reading=CurrentReading();
        if(reading?.TelepadLinked!=true)throw new InvalidOperationException("No synchronized linked console.");
        var powers=(reading.PowerOptions??[]).Where(p=>p.State is 1 or 2).Select(p=>p.Power).ToArray();
        var result=await Task.Run(()=>TelepadMath.Solve(origin,destination,offset,powers));
        var aim=result??throw new InvalidOperationException("No exact solution with available integer controls.");
        if(show)AimStatus.Text=$"Bearing {aim.Bearing}°, elevation {aim.Elevation}°, power {aim.Power}, sector {aim.Sector}";
        return aim;
    }
    private async void Preview(object s,RoutedEventArgs e)=>await RefreshPreview();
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
            if(ConfirmJump.IsChecked!=false&&MessageBox.Show(this,$"{(send?"Send to":"Receive from")} {destination}?\\nBearing {aim.Bearing}, elevation {aim.Elevation}, power {aim.Power}.","Confirm teleport",MessageBoxButton.OKCancel)!=MessageBoxResult.OK)return;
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
        }catch(Exception ex){ActionStatus.Text=ex.Message+" — verify console before retrying.";}finally{busy=false;QueuePreview();}
    }
}
