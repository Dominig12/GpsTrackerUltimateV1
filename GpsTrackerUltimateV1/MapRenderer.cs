using System.IO;
using io.github.spair.byond.dme;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using io.github.spair.byond.dme.parser;
using io.github.spair.byond.dmm;
using io.github.spair.byond.dmm.drawer;
using io.github.spair.dmm.io;
using io.github.spair.dmm.io.reader;
using javax.imageio;

namespace GpsTrackerUltimateV1;

// All Java renderer access is serialized: its internal caches are not assumed thread safe.
public sealed class MapRenderer : IMapRenderer
{
    public const int Tile=32, Chunk=16;
    private readonly Dmm map;
    private readonly string cache;
    public int Width {get;}
    public int Height {get;}
    public string Description=>"IKVM legacy";
    private MapRenderer(Dmm map,string cache)
    {
        this.map=map; this.cache=cache;
        Width=map.getMaxX(); Height=map.getMaxY();
        Directory.CreateDirectory(cache);
    }
    public static MapRenderer Open(string dmePath,string dmmPath)
    {
        // Metadata fingerprint for source assets, not merely DMM modification time.
        var root=Path.GetDirectoryName(dmePath)!;
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach(var path in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories)
            .Where(x=>Path.GetExtension(x).ToLowerInvariant() is ".dm" or ".dmi" or ".dme" or ".dmm" or ".png")
            .Append(dmmPath).Distinct().Order(StringComparer.Ordinal))
        {
            var info=new FileInfo(path);
            hash.AppendData(Encoding.UTF8.GetBytes(path+"|"+info.Length+"|"+info.LastWriteTimeUtc.Ticks+"\n"));
        }
        var key=Convert.ToHexString(hash.GetHashAndReset());
        var dme=DmeParser.parse(new java.io.File(dmePath));
        var data=DmmReader.readMap(new java.io.File(dmmPath));
        return new(new Dmm(data as DmmData,dme),Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"GpsTrackerUltimate","map-v1",key,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dmmPath)))));
    }
    public BitmapSource Render(int cx,int cy,int lod=0)
    {
        lock(map)
        {
            var path=Path.Combine(cache,$"{cx}_{cy}.png");
            if(System.IO.File.Exists(path))
            {
                try { return Decode(System.IO.File.ReadAllBytes(path)); }
                catch(IOException) { System.IO.File.Delete(path); }
                catch(NotSupportedException) { System.IO.File.Delete(path); }
            }
            int x1=cx*Chunk+1,x2=Math.Min(Width,x1+Chunk-1);
            int y2=Height-cy*Chunk,y1=Math.Max(1,y2-Chunk+1);
            var image=DmmDrawer.drawMap(map,MapRegion.of(x1,y1,x2,y2),FilterMode.IGNORE,"/area");
            var buffer=new java.io.ByteArrayOutputStream();
            ImageIO.write(image,"png",buffer);
            byte[] bytes=buffer.toByteArray();
            var result=Decode(bytes);
            var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try { System.IO.File.WriteAllBytes(temp,bytes);System.IO.File.Move(temp,path,true); }
            finally { if(System.IO.File.Exists(temp))System.IO.File.Delete(temp); }
            return result;
        }
    }
    private static BitmapSource Decode(byte[] bytes)
    {
        using var stream=new MemoryStream(bytes);
        var bitmap=new BitmapImage();
        bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;
        bitmap.StreamSource=stream;bitmap.EndInit();bitmap.Freeze();
        return bitmap;
    }
}
