using GpsTrackerUltimateV1;
static void Check(bool value,string label){if(!value)throw new Exception(label);Console.WriteLine("PASS "+label);}
var cache=new WeightedLru<int,string>(10);
cache.Put(1,"a",4);cache.Put(2,"b",4);
Check(cache.TryGet(1,out var a)&&a=="a","hit promotes");
cache.Put(3,"c",4);
Check(!cache.TryGet(2,out _)&&cache.TryGet(1,out _)&&cache.Weight==8,"least recent eviction");
cache.Put(1,"updated",6);
Check(cache.Weight==10&&cache.TryGet(1,out a)&&a=="updated","replacement weight");
cache.Put(4,"oversized",11);
Check(!cache.TryGet(4,out _)&&cache.Weight==10,"oversized ignored");
cache.Clear();Check(cache.Count==0&&cache.Weight==0,"clear");
for(int i=0;i<10000;i++){cache.Put(i,"x",3);if(cache.Weight>10)throw new Exception("unbounded cache");}
Console.WriteLine("PASS 10000 insertions remain bounded");

var folder=Path.Combine(Path.GetTempPath(),"gps-catalog-"+Guid.NewGuid().ToString("N"));
try{
    var file=Path.Combine(folder,"maps.json");
    Check(MapCatalog.Load(file).Length==0,"missing catalog");
    var a1=new MapAssignment(5,"C:/source/test.dme","C:/source/map.dmm",null,false,2);
    var a2=a1 with{Z=8,Layer=1};
    MapCatalog.Save(new[]{a2,a1},file);
    Check(MapCatalog.Load(file).SequenceEqual(new[]{a1,a2}),"map catalog roundtrip");
    MapCatalog.Save(new[]{a2},file);
    Check(MapCatalog.Load(file).SequenceEqual(new[]{a2}),"forget sector persists");
}finally{if(Directory.Exists(folder))Directory.Delete(folder,true);}
