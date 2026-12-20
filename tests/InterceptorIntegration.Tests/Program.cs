using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GpsTrackerUltimateV1;
using Interceptor.Core;
using Interceptor.Core.Actions;
using Interceptor.Core.Datasets;
using Interceptor.Sdk;

static void Check(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine("PASS "+label);}
var id=new StreamIdentity("source","session","stream");
using var handler=new Fixture(id);
using var http=new HttpClient(handler){BaseAddress=new Uri("http://127.0.0.1:5000/"),Timeout=Timeout.InfiniteTimeSpan};
var client=new InterceptorClient(http,"read","action");
using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(30));
await using(var feed=client.WatchDatasetCacheAsync(DatasetKeys.Gps,ct.Token).GetAsyncEnumerator())
{
    var followed = new GpsTrackedTarget(new CapturedWindow(id,1), isSignal: true, "BEACON");
    var own = new GpsTrackedTarget(new CapturedWindow(id,1), isSignal: false, null);
    Check(await feed.MoveNextAsync()&&!feed.Current.IsSynchronized,"baseline hidden");
    Check(await feed.MoveNextAsync()&&feed.Current.IsSynchronized&&feed.Current.Records.Single().Value.Position==new Coordinates(120,120,5),"GPS baseline");
    Check(followed.Locate(feed.Current.Records.Single()).Position == new Point3(120, 121, 5), "remote GPS selected by unique tag");
    Check(await feed.MoveNextAsync()&&feed.Current.Records.Single().Value.Position==new Coordinates(166,169,5),"GPS live update");
    var moved = feed.Current.Records.Single();
    Check(own.Locate(moved).Position == new Point3(166, 169, 5), "source GPS follows its own coordinates");
    Check(followed.Locate(moved).Position == new Point3(167, 168, 9), "remote GPS follows across live Z sectors");
    Check(await feed.MoveNextAsync()&&!feed.Current.IsSynchronized&&feed.Current.Records.Count==0,"GPS disconnect clears state");
    Check(followed.Locate(null).State == GpsTrackingState.SourceUnavailable, "following waits through feed disconnect");
    Check(followed.Locate(moved with { Identity = id with { StreamId = "other" } }).Position is null,
        "following does not jump to another GPS stream");
    Check(followed.Locate(moved with { Generation = 2 }).State == GpsTrackingState.SourceUnavailable,
        "reopened GPS generation cannot inherit following");
    Check(followed.Locate(moved with { Value = moved.Value with { Signals = [] } }).State == GpsTrackingState.SignalUnavailable,
        "following waits through a missing beacon");
    Check(followed.Locate(moved).Position == new Point3(167, 168, 9), "following resumes when its beacon is visible again");
    Check(followed.Locate(moved with
    {
        Value = moved.Value with
        {
            Signals = [new("BEACON", new(167, 168, 9), null), new("BEACON", new(40, 100, 8), null)],
        },
    }).State == GpsTrackingState.AmbiguousTag, "GPS tag collisions stop automatic following");
    Check(followed.Locate(moved).State == GpsTrackingState.AmbiguousTag, "tag collisions require an explicit reselection");
}
await using(var feed=client.WatchDatasetCacheAsync(DatasetKeys.Telescience,ct.Token).GetAsyncEnumerator())
{
    Check(await feed.MoveNextAsync()&&!feed.Current.IsSynchronized,"console baseline hidden");
    Check(await feed.MoveNextAsync()&&feed.Current.IsSynchronized&&feed.Current.Records.Single().Value.TelepadLinked==true,"console dataset");
}
var target=(await client.Actions.GetTargetsAsync(ct.Token)).Single();
var workflow=new TeleportWorkflow(client,target,()=>handler.Reading,()=>{});
var aim=new Aim(80,40,30,6);
await workflow.ConfigureAsync(aim,ct.Token);
Check(handler.Posts.SequenceEqual(new[]{"setRotation","setAngle","set_power","setSector"}),"ordered settings confirmed");
var receipt=await workflow.DispatchAsync(aim,true,ct.Token);
Check(receipt.State=="dispatched"&&handler.Posts.Last()=="send","send dispatch");
await workflow.ConfigureAsync(aim,ct.Token);
Check(handler.Posts.Count==5,"already confirmed parameters not resent");
receipt=await workflow.DispatchAsync(aim,false,ct.Token);
Check(receipt.State=="dispatched"&&handler.Posts.Last()=="receive","receive dispatch");
handler.Reading=handler.Reading with{Crystals=0};
try{await workflow.DispatchAsync(aim,true,ct.Token);throw new Exception("Teleport without crystals accepted");}
catch(InvalidOperationException){}
Check(handler.Posts.Count==6,"missing crystals prevent teleport");
handler.Reading=handler.Reading with{Crystals=8};
try{await workflow.ConfigureAsync(aim with{Bearing=0,Power=50},ct.Token);throw new Exception("Unavailable power accepted");}
catch(InvalidOperationException){}
Check(handler.Posts.Count==6,"unavailable power prevents partial settings writes");
handler.Reading=handler.Reading with{Sector=5};
try{await workflow.DispatchAsync(aim,true,ct.Token);throw new Exception("Stale settings accepted");}
catch(InvalidOperationException){}
Check(handler.Posts.Count==6,"stale settings prevent send");
handler.RejectNext=true;
try{await workflow.ConfigureAsync(aim,ct.Token);throw new Exception("Rejected command accepted");}
catch(InvalidOperationException){}
Check(handler.Posts.Count==7&&handler.Posts.Last()=="setSector","rejected action not retried");
// Full identity is required even if two windows share a TGUI slot and stream ID.
var otherId = id with { SessionId = "other-session" };
var first = new CapturedWindow(id, 1);
var second = new CapturedWindow(otherId, 1);
var reopened = new CapturedWindow(id, 2);
var selection = new WindowSelection();
selection.Reconcile([first, second], true);
Check(selection.Selected is null, "multiple initial windows require explicit selection");
selection.Choose(first);
selection.Reconcile([second, first], true);
Check(selection.Selected == first, "list reorder keeps selected window");
selection.Reconcile([], false);
Check(selection.Selected == first, "temporary unsynchronized feed retains selection");
selection.Reconcile([second, reopened], true);
Check(selection.Selected is null, "new generation invalidates selection without fallback");
selection.Reconcile([second], true);
Check(selection.Selected is null, "remaining neighbor is not automatically chosen");
selection.Reset();
selection.Reconcile([second], true);
Check(selection.Selected == second, "first single window is selected automatically");

var consoleA = new DatasetRecord<TelescienceReading>("research","telescience",1,id,1,1,null,handler.Reading);
var consoleB = consoleA with { Identity = otherId };
var targetA = target with { WindowKey = "same-slot" };
var targetB = targetA with { Identity = otherId };
Check(first.Find(new[] { consoleB, consoleA }) == consoleA, "selected console matches correct dataset");
Check(first.Find(new[] { consoleB, consoleA with { Generation = 2 } }) is null, "stale console generation ignored");
var allChoices = ConsoleDiscovery.Choices([consoleA, consoleB], [targetA, targetB]);
Check(allChoices.Length == 2 && allChoices[0].Label != allChoices[1].Label, "same-slot consoles remain distinguishable");
var readOnly = ConsoleDiscovery.Choices([consoleA, consoleB], [targetB]);
Check(readOnly.Length == 2 && readOnly.Single(c => c.Window == first).Label.Contains("только чтение"), "readable console listed without listener");
Check(first.FindAction([targetB, targetA with { Generation = 2 }], "Telesci") is null, "old generation cannot receive commands");
Check(second.FindAction([targetA, targetB], "Telesci") == targetB, "actions route to selected console");

var endpoint = new Uri("http://127.0.0.1:5000/");
Check(ConsoleCalibrationKey.From(endpoint, first) != ConsoleCalibrationKey.From(endpoint, second), "calibration isolated between same-slot streams");
Check(ConsoleCalibrationKey.From(endpoint, first) != ConsoleCalibrationKey.From(endpoint, reopened), "calibration isolated between generations");
string[] vars = ["BM_TOOLS_MANAGED", "BM_TOOLS_ENDPOINT", "BM_TOOLS_READ_KEY", "BM_TOOLS_ACTION_KEY"];
var original = vars.ToDictionary(k=>k,Environment.GetEnvironmentVariable);
try
{
    Environment.SetEnvironmentVariable(vars[0], "1");
    Environment.SetEnvironmentVariable(vars[1], endpoint.AbsoluteUri);
    Environment.SetEnvironmentVariable(vars[2], new string('r',32));
    Environment.SetEnvironmentVariable(vars[3], new string('a',32));
    var provisioned = TrackerPreferences.LoadConnection()!;
    Check(provisioned.Endpoint == endpoint.AbsoluteUri && provisioned.ActionKey.Length == 32, "managed launch automatically provisions credentials");
    try { TrackerPreferences.SaveConnection(provisioned); throw new Exception("Managed credentials persisted."); }
    catch (InvalidOperationException) { }
    Environment.SetEnvironmentVariable(vars[3], null);
    Check(TrackerPreferences.LoadConnection()!.ActionKey == "", "managed read-only launch supported");
}
finally { foreach(var pair in original) Environment.SetEnvironmentVariable(pair.Key,pair.Value); }
Console.WriteLine("Interceptor integration checks passed.");

sealed class Fixture(StreamIdentity id):HttpMessageHandler
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private ActionReceipt? pending;
    public List<string> Posts {get;}=[];
    public bool RejectNext {get;set;}
    public TelescienceReading Reading {get;set;}=new(true,false,0,45,5,8,[new(5,2),new(30,1)],[],[]);
    private static HttpResponseMessage Sse<T>(params T[] items)=>new(HttpStatusCode.OK){
        Content=new StringContent(string.Concat(items.Select(x=>"data: "+JsonSerializer.Serialize(x,Json)+"\n\n")),Encoding.UTF8,"text/event-stream")};
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
    {
        string path=req.RequestUri!.AbsolutePath;
        if(path=="/api/v1/datasets/navigation/gps/feed"){
            if(req.Headers.Authorization?.Parameter!="read")throw new Exception("GPS read key");
            var gps=new GpsReading("test","lab",new(120,120,5),true,true,true,[new("BEACON",new(120,121,5),null)]);
            var record=new DatasetRecord<GpsReading>("navigation","gps",1,id,1,1,DateTimeOffset.UtcNow,gps);
            return Sse<DatasetFeedFrame<GpsReading>>(new("reset",1),new("snapshot",1,record),new("ready",1),
                new("upsert",2,record with{Revision=2,Value=gps with
                {
                    Position=new(166,169,5),Signals=[new("BEACON",new(167,168,9),null)],
                }}));
        }
        if(path=="/api/v1/datasets/research/telescience/feed"){
            if(req.Headers.Authorization?.Parameter!="read")throw new Exception("console read key");
            var record=new DatasetRecord<TelescienceReading>("research","telescience",1,id,1,1,DateTimeOffset.UtcNow,Reading);
            return Sse<DatasetFeedFrame<TelescienceReading>>(new("reset",1),new("snapshot",1,record),new("ready",1));
        }
        if(req.Headers.Authorization?.Parameter!="action")throw new Exception("action key");
        if(path=="/api/v1/actions/targets")return new(HttpStatusCode.OK){Content=JsonContent.Create(new[]{new ActionTarget(id,1,"Telesci","w",["setRotation","setAngle","set_power","setSector","send","receive"])})};
        if(path=="/api/v1/actions"&&req.Method==HttpMethod.Post){
            var action=await req.Content!.ReadFromJsonAsync<ActionRequest>(cancellationToken:ct)??throw new Exception("missing action");
            if(action.Identity!=id||action.Generation!=1)throw new Exception("incorrect target");
            Posts.Add(action.Action);
            if(RejectNext){RejectNext=false;return new(HttpStatusCode.Conflict){Content=JsonContent.Create(new ActionReceipt(action.Id,"rejected","fixture",DateTimeOffset.UtcNow,DateTimeOffset.UtcNow.AddSeconds(10)))};}
            switch(action.Action){
                case "setRotation":Reading=Reading with{BearingDegrees=action.Parameters.GetProperty("ref").GetInt32()};break;
                case "setAngle":Reading=Reading with{ElevationDegrees=action.Parameters.GetProperty("ref").GetInt32()};break;
                case "set_power":if(action.Parameters.GetProperty("power").GetInt32()!=30)throw new Exception("power");Reading=Reading with{PowerOptions=[new(5,1),new(30,2)]};break;
                case "setSector":Reading=Reading with{Sector=action.Parameters.GetProperty("ref").GetInt32()};break;
                case "send":case "receive":break;
                default:throw new Exception("unexpected action "+action.Action);
            }
            pending=new(action.Id,"queued",null,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow.AddSeconds(10));
            return new(HttpStatusCode.Accepted){Content=JsonContent.Create(pending)};
        }
        if(pending is not null&&path=="/api/v1/actions/"+pending.Id.ToString("D")+"/feed")return Sse(pending with{State="dispatched"});
        throw new Exception("Unexpected route "+path);
    }
}

