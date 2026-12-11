using System.IO;
using System.Text.Json;

namespace GpsTrackerUltimateV1;
public sealed record MapAssignment(int Z,string Dme,string Dmm,string? Exe,bool Legacy,int Layer);
public static class MapCatalog
{
    private static string DefaultPath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"GpsTrackerUltimate","maps.json");
    public static MapAssignment[] Load(string? path=null)
    {
        path??=DefaultPath;
        if(!File.Exists(path))return [];
        var entries=JsonSerializer.Deserialize<MapAssignment[]>(File.ReadAllText(path))??[];
        return entries.Where(x=>x.Z>0&&x.Layer>0&&!string.IsNullOrWhiteSpace(x.Dme)&&!string.IsNullOrWhiteSpace(x.Dmm))
            .GroupBy(x=>x.Z).Select(g=>g.Last()).OrderBy(x=>x.Z).ToArray();
    }
    public static void Save(IEnumerable<MapAssignment> entries,string? path=null)
    {
        path??=DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllText(temporary,JsonSerializer.Serialize(entries.OrderBy(x=>x.Z).ToArray(),new JsonSerializerOptions{WriteIndented=true}));File.Move(temporary,path,true);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
}
