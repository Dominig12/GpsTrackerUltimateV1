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

var dmm="""
"a" = (/obj/item/test{name = "test, item"; vals = list(1,2)},/turf/red,/area/lab)
"b" = (/turf/blue,/area/lab)
(1,1,1) = {"
ab
ba
"}
(1,1,2) = {"
ba
ab
"}
""";
var tiles=DmmTileIndex.Parse(dmm,1);
Check(tiles.Width==2&&tiles.Height==2,"DMM dimensions");
Check(tiles.At(1,2).Count==3&&tiles.At(1,2)[0].Label=="test, item","DMM nested vars and name override");
Check(tiles.At(1,1)[0].TypePath=="/turf/blue","north/south orientation");
Check(DmmTileIndex.Parse(dmm,2).At(1,2)[0].TypePath=="/turf/blue","local Z");
Check(tiles.At(0,1).Count==0,"outside map");
var tgm="""
//MAP CONVERTED
"aa" = (/turf/red,/area/lab)
"bb" = (/turf/blue,/area/lab)
(1,1,1) = {"
aa
bb
"}
(2,1,1) = {"
bb
aa
"}
""";
var columns=DmmTileIndex.Parse(tgm,1);
Check(columns.Width==2&&columns.Height==2&&columns.At(2,1)[0].TypePath=="/turf/red","TGM columns");
Check(MapZoomMath.CorrectOffset(100,300,200,1000)==200,"zoom anchor compensation");
Check(MapZoomMath.CorrectOffset(100,20,200,1000)==0,"zoom clamp left");
Check(MapZoomMath.CorrectOffset(100,500,200,250)==250,"zoom clamp right");
