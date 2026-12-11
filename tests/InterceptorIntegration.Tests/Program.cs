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
    Check(await feed.MoveNextAsync()&&!feed.Current.IsSynchronized,"baseline hidden");
    Check(await feed.MoveNextAsync()&&feed.Current.IsSynchronized&&feed.Current.Records.Single().Value.Position==new Coordinates(120,120,5),"GPS baseline");
    Check(await feed.MoveNextAsync()&&feed.Current.Records.Single().Value.Position==new Coordinates(166,169,5),"GPS live update");
    Check(await feed.MoveNextAsync()&&!feed.Current.IsSynchronized&&feed.Current.Records.Count==0,"GPS disconnect clears state");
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
handler.Reading=handler.Reading with{Sector=5};
try{await workflow.DispatchAsync(aim,true,ct.Token);throw new Exception("Stale settings accepted");}
catch(InvalidOperationException){}
Check(handler.Posts.Count==6,"stale settings prevent send");
handler.RejectNext=true;
try{await workflow.ConfigureAsync(aim,ct.Token);throw new Exception("Rejected command accepted");}
catch(InvalidOperationException){}
Check(handler.Posts.Count==7&&handler.Posts.Last()=="setSector","rejected action not retried");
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
            var gps=new GpsReading("test","lab",new(120,120,5),true,true,true,[]);
            var record=new DatasetRecord<GpsReading>("navigation","gps",1,id,1,1,DateTimeOffset.UtcNow,gps);
            return Sse<DatasetFeedFrame<GpsReading>>(new("reset",1),new("snapshot",1,record),new("ready",1),new("upsert",2,record with{Revision=2,Value=gps with{Position=new(166,169,5)}}));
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
