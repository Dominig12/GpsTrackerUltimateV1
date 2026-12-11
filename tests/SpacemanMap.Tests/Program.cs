using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using GpsTrackerUltimateV1;
static void Check(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine("PASS "+label);}
var root=Path.GetFullPath(args[0]);
var exe=SpacemanDmmMap.FindExecutable()??throw new Exception("dmm-tools not installed");
var cache=Path.Combine(root,"cache");
if(Directory.Exists(cache))Directory.Delete(cache,true);
var dme=Path.Combine(root,"fixture.dme");
var dmm=Path.Combine(root,"fixture.dmm");
var a=await SpacemanDmmMap.OpenAsync(exe,dme,dmm,1,cacheRoot:cache);
Check(!a.CacheHit&&a.Width==17&&a.Height==2,"cold render dimensions");
var first=a.Render(0,0);var edge=a.Render(1,0);
Check(first.PixelWidth==512&&first.PixelHeight==64&&edge.PixelWidth==32,"edge chunk dimensions");
static (byte R,byte B) Pixel(BitmapSource bitmap,int x,int y){
    var format=new FormatConvertedBitmap(bitmap,PixelFormats.Bgra32,null,0);
    var bytes=new byte[4];format.CopyPixels(new System.Windows.Int32Rect(x,y,1,1),bytes,4,0);return(bytes[2],bytes[0]);
}
Check(Pixel(first,16,16)==(255,0)&&Pixel(first,16,48)==(0,255),"inherited DMI states and north/south");
Check(Pixel(edge,16,16)==(255,0),"edge tile color");
Check(a.Render(0,0,3).PixelWidth==64&&a.Render(1,0,3).PixelWidth==4,"LOD");
var warm=await SpacemanDmmMap.OpenAsync(exe,dme,dmm,1,cacheRoot:cache);
Check(warm.CacheHit,"warm cache");
var b=await SpacemanDmmMap.OpenAsync(exe,dme,dmm,2,cacheRoot:cache);
Check(!b.CacheHit&&Pixel(b.Render(0,0),16,16)==(0,255),"second local z");
File.SetLastWriteTimeUtc(Path.Combine(root,"fixture.dm"),DateTime.UtcNow.AddSeconds(3));
var changed=await SpacemanDmmMap.OpenAsync(exe,dme,dmm,1,cacheRoot:cache);
Check(!changed.CacheHit,"source invalidation");
try{await SpacemanDmmMap.OpenAsync(exe,dme,dmm,3,cacheRoot:cache);throw new Exception("invalid layer accepted");}catch(InvalidDataException){}
Console.WriteLine("Native map checks passed.");
