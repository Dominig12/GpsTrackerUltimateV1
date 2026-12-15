using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GpsTrackerUltimateV1;

// One native process per cold layer. The full composition is cropped only
// after rendering, so sprites can span chunk boundaries without seams.
public sealed class SpacemanDmmMap : IMapRenderer
{
    private const int Tile=IMapRenderer.Tile,Chunk=IMapRenderer.Chunk;
    private const string FormatVersion="spaceman-layer-v2";
    private readonly string cache;
    public int Width {get;}
    public int Height {get;}
    public string Description {get;}
    public bool CacheHit {get;}
    private sealed record Manifest(int Width,int Height,int Layer,bool ParseWarning);
    private SpacemanDmmMap(string cache,Manifest m,bool hit)
    {
        this.cache=cache;Width=m.Width;Height=m.Height;CacheHit=hit;
        Description=$"SpacemanDMM / DMM Z={m.Layer}"+(hit?" / cached":"")+(m.ParseWarning?" / parser warnings (see render.log)":"");
    }

    public static string? FindExecutable()
    {
        string? configured=Environment.GetEnvironmentVariable("DMM_TOOLS_PATH");
        if(!string.IsNullOrWhiteSpace(configured)&&File.Exists(configured))return Path.GetFullPath(configured);
        var local=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"GpsTrackerUltimate","tools","suite-1.12","dmm-tools.exe");
        if(File.Exists(local))return local;
        var bundled=Path.Combine(AppContext.BaseDirectory,"dmm-tools.exe");
        return File.Exists(bundled)?bundled:null;
    }

    private static async Task<string> Fingerprint(string exe,string dme,string dmm,int layer,string cacheRoot,CancellationToken ct)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value)=>hash.AppendData(Encoding.UTF8.GetBytes(value+"\n"));
        Add(FormatVersion);Add(dme);Add(dmm);Add(layer.ToString());
        await using(var stream=File.OpenRead(exe))hash.AppendData(await SHA256.HashDataAsync(stream,ct));
        var root=Path.GetDirectoryName(dme)!;
        var opts=new EnumerationOptions{RecurseSubdirectories=true,IgnoreInaccessible=false,
            AttributesToSkip=FileAttributes.ReparsePoint};
        string cachePrefix=Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheRoot))+Path.DirectorySeparatorChar;
        foreach(var path in Directory.EnumerateFiles(root,"*",opts).Where(x=>!x.StartsWith(cachePrefix,StringComparison.OrdinalIgnoreCase)).Where(x=>Path.GetExtension(x).ToLowerInvariant() is ".dm" or ".dme" or ".dmm" or ".dmi" or ".png" or ".toml").Append(dme).Append(dmm).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var info=new FileInfo(path);
            Add(path+"|"+info.Length+"|"+info.LastWriteTimeUtc.Ticks);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private sealed record ProcessResult(string Out,string Err);
    private static async Task<ProcessResult> Run(string exe,string root,IEnumerable<string> args,CancellationToken ct)
    {
        var psi=new ProcessStartInfo(exe){WorkingDirectory=root,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        // Рендереру карты не нужны ключи Интерцептора, переданные приложению при запуске.
        foreach (var name in psi.Environment.Keys.Where(key =>
            key.StartsWith("BM_TOOLS_", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("Interceptor:", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("Interceptor__", StringComparison.OrdinalIgnoreCase)).ToArray())
            psi.Environment.Remove(name);
        foreach(var arg in args)psi.ArgumentList.Add(arg);
        using var process=Process.Start(psi)??throw new IOException("Cannot start dmm-tools.");
        var stdout=process.StandardOutput.ReadToEndAsync();
        var stderr=process.StandardError.ReadToEndAsync();
        try{await process.WaitForExitAsync(ct);}
        catch(OperationCanceledException){
            try{if(!process.HasExited)process.Kill(entireProcessTree:true);}catch(InvalidOperationException){}
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout,stderr);throw;
        }
        var result=new ProcessResult(await stdout,await stderr);
        if(process.ExitCode!=0)throw new IOException($"dmm-tools exited {process.ExitCode}: "+Tail(result.Err,2000));
        return result;
    }
    private static string Tail(string value,int length)=>value.Length<=length?value:value[^length..];
    private static string ChunkPath(string dir,int x,int y,int lod)=>Path.Combine(dir,$"lod{lod}",$"{x}_{y}.png");
    private static Manifest? ReadManifest(string dir,int layer)
    {
        try{
            var m=JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(dir,"manifest.json")));
            if(m is null||m.Layer!=layer||m.Width<=0||m.Height<=0)return null;
            for(int y=0;y<(m.Height+Chunk-1)/Chunk;y++)
                for(int x=0;x<(m.Width+Chunk-1)/Chunk;x++)
                    for(int lod=0;lod<=IMapRenderer.MaxLod;lod++)if(!File.Exists(ChunkPath(dir,x,y,lod)))return null;
            return m;
        }catch(IOException){return null;}catch(JsonException){return null;}
    }
    public static async Task<SpacemanDmmMap> OpenAsync(string exe,string dme,string dmm,int layer,
        CancellationToken ct=default,string? cacheRoot=null)
    {
        exe=Path.GetFullPath(exe);dme=Path.GetFullPath(dme);dmm=Path.GetFullPath(dmm);
        if(layer<1)throw new ArgumentOutOfRangeException(nameof(layer));
        var root=Path.GetDirectoryName(dme)!;
        cacheRoot??=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"GpsTrackerUltimate",FormatVersion);
        Directory.CreateDirectory(cacheRoot);
        string key=await Fingerprint(exe,dme,dmm,layer,cacheRoot,ct),dir=Path.Combine(cacheRoot,key);
        if(ReadManifest(dir,layer) is {} existing)return new(dir,existing,true);
        string staging=Path.Combine(cacheRoot,key+"."+Guid.NewGuid().ToString("N")+".tmp");
        Directory.CreateDirectory(staging);
        try{
            int width, height, renderLayer = layer;
            string inputPath = dmm;
            try
            {
                var info = await Run(exe, root, ["map-info", "--json", dmm], ct);
                using var json = JsonDocument.Parse(info.Out);
                var dimensions = json.RootElement.EnumerateObject().Single().Value.GetProperty("size").EnumerateArray().Select(x => x.GetInt32()).ToArray();
                if (dimensions.Length != 3 || dimensions.Any(x => x < 1) || layer > dimensions[2])
                    throw new InvalidDataException("DMM layer outside map dimensions.");
                (width, height) = (dimensions[0], dimensions[1]);
            }
            catch (IOException ex) when (ex.Message.Contains("no value for tile (", StringComparison.Ordinal))
            {
                inputPath = Path.Combine(staging, "dense-layer.dmm");
                (width, height) = DmmTileIndex.WriteDenseLayer(dmm, inputPath, layer, ct);
                renderLayer = 1;
            }
            // Avoid an unbounded allocation from an unexpectedly large map.
            if((long)width*height*Tile*Tile>160_000_000)
                throw new InvalidDataException("Layer exceeds the 160 megapixel safety limit.");
            // Leaving base space transparent lets the backdrop show through without covering map sprites.
            var rendered=await Run(exe,root,["-e",dme,"--jobs","1","minimap","-o",staging,
                "--min",$"1,1,{renderLayer}","--max",$"{width},{height},{renderLayer}",
                "--enable","hide-space","--disable","random",inputPath],ct);
            if (inputPath != dmm) File.Delete(inputPath);
            bool warning=(rendered.Out+"\n"+rendered.Err).Contains("parsing errors",StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(Path.Combine(staging,"render.log"),rendered.Out+"\n"+rendered.Err);
            string imagePath=Path.Combine(staging,$"{Path.GetFileNameWithoutExtension(inputPath)}-{renderLayer}.png");
            var image=ReadBitmap(imagePath);
            if(image.PixelWidth!=width*Tile||image.PixelHeight!=height*Tile)
                throw new InvalidDataException("Unexpected dmm-tools output dimensions.");
            var backdrop = new SpaceBackdrop(root);
            for(int lod=0;lod<=IMapRenderer.MaxLod;lod++)Directory.CreateDirectory(Path.Combine(staging,$"lod{lod}"));
            for(int y=0;y<(height+Chunk-1)/Chunk;y++)
                for(int x=0;x<(width+Chunk-1)/Chunk;x++)
                {
                    ct.ThrowIfCancellationRequested();
                    int left=x*Chunk*Tile,top=y*Chunk*Tile;
                    var cropped=new CroppedBitmap(image,new Int32Rect(left,top,
                        Math.Min(Chunk*Tile,image.PixelWidth-left),Math.Min(Chunk*Tile,image.PixelHeight-top)));
                    var composed = backdrop.Fill(cropped);
                    for(int lod=0;lod<=IMapRenderer.MaxLod;lod++){
                        BitmapSource bitmap=lod==0?composed:new TransformedBitmap(composed,new ScaleTransform(1.0/(1<<lod),1.0/(1<<lod)));
                        using var fs=File.Create(ChunkPath(staging,x,y,lod));
                        var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(bitmap));enc.Save(fs);
                    }
                }
            File.Delete(imagePath);
            var manifest=new Manifest(width,height,layer,warning);
            File.WriteAllText(Path.Combine(staging,"manifest.json"),JsonSerializer.Serialize(manifest));
            ct.ThrowIfCancellationRequested();
            if(await Fingerprint(exe,dme,dmm,layer,cacheRoot,ct)!=key)throw new IOException("Source assets changed during rendering; reload the map.");
            // Publish only a complete cache. A concurrent successful compiler may win.
            if(Directory.Exists(dir)&&ReadManifest(dir,layer) is null)Directory.Delete(dir,true);
            try{Directory.Move(staging,dir);}
            catch(IOException) when(ReadManifest(dir,layer) is not null){}
            return new(dir,manifest,false);
        }finally{if(Directory.Exists(staging))Directory.Delete(staging,true);}
    }
    private static BitmapSource ReadBitmap(string path)
    {
        using var fs=File.OpenRead(path);
        var bitmap=new BitmapImage();
        bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;
        bitmap.StreamSource=fs;bitmap.EndInit();bitmap.Freeze();
        return bitmap;
    }
    public BitmapSource Render(int cx,int cy,int lod=0)
    {
        if(cx<0||cy<0||cx>=(Width+Chunk-1)/Chunk||cy>=(Height+Chunk-1)/Chunk)
            throw new ArgumentOutOfRangeException(nameof(cx));
        return ReadBitmap(ChunkPath(cache,cx,cy,Math.Clamp(lod,0,IMapRenderer.MaxLod)));
    }
}
