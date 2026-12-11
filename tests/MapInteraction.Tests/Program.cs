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
    var defaults=MapCatalog.Load(file);
    Check(defaults.Assignments.Length==0&&defaults.Sectors.SequenceEqual(Enumerable.Range(1,16)),
        "default sectors Z1 through Z16");
    var dme=Path.Combine(folder,"project.dme");
    var executable=Path.Combine(folder,"dmm-tools.exe");
    var a1=new MapAssignment(5,null,Path.Combine(folder,"map.dmm"),null,2);
    var a2=a1 with{Z=8,Layer=1};
    var configuration=new MapConfiguration(dme,executable,[22,8,7,5,7],[a2,a1]);
    MapCatalog.Save(configuration,file);
    var restored=MapCatalog.Load(file);
    Check(restored.Assignments.SequenceEqual(new[]{a1,a2})&&restored.Sectors.SequenceEqual(new[]{1,5,7,8,22}),
        "custom sector config starts at Z1 and preserves mappings and slots");
    Check(restored.ProjectDme==dme&&restored.RendererPath==executable,"project DME and renderer roundtrip independently");
    MapCatalog.Save(configuration with{Assignments=[a2]},file);
    restored=MapCatalog.Load(file);
    Check(restored.Assignments.SequenceEqual(new[]{a2})&&restored.Sectors.Contains(5),"forget map leaves its sector");
    File.WriteAllText(file,"""
        [{"Z":5,"Dme":"project.dme","Dmm":"map.dmm","Exe":"dmm-tools.exe","Layer":2}]
        """);
    restored=MapCatalog.Load(file);
    Check(restored.Assignments.SequenceEqual(new[]{a1})&&restored.Sectors.SequenceEqual(Enumerable.Range(1,16)),
        "Z5 map remains assigned with fifteen empty slots starting at Z1");
    File.WriteAllText(file,"""
        [{"Z":5,"Dme":"project.dme","Dmm":"map.dmm","Exe":"dmm-tools.exe","Legacy":true,"Layer":2},
         {"Z":8,"Dme":"another.dme","Dmm":"map.dmm","Legacy":false,"Layer":1}]
        """);
    restored=MapCatalog.Load(file);
    var overridden=a2 with{Dme=Path.Combine(folder,"another.dme")};
    Check(restored.Assignments.SequenceEqual(new[]{a1,overridden})&&restored.ProjectDme==dme&&restored.RendererPath==executable,
        "legacy map array migrates project settings and preserves differing project override");
    Check(restored.Sectors[0]==1&&restored.Sectors.Except(restored.Assignments.Select(a=>a.Z)).Count()==15,
        "migration preserves fifteen fresh empty slots in addition to existing maps");
    File.WriteAllText(file,"""
        {"projectDme":"project.dme","sectors":[5],"assignments":[{"z":9,"dmm":"map.dmm","layer":2}]}
        """);
    restored=MapCatalog.Load(file);
    Check(restored.ProjectDme==dme&&restored.Assignments[0].Dmm==a1.Dmm&&restored.Sectors.SequenceEqual(new[]{1,5,9}),
        "relative config paths and inferred assigned sectors");
    MapCatalog.Save(configuration with{ProjectDme=null},file);
    restored=MapCatalog.Load(file);
    Check(restored.ProjectDme is null&&restored.Assignments.Length==2,"DMM assignments survive without a project");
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
