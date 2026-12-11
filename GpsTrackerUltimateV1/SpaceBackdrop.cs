using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GpsTrackerUltimateV1;

internal sealed class SpaceBackdrop
{
    private const int Size = IMapRenderer.Tile;
    private readonly ImageBrush tile;

    public SpaceBackdrop(string projectDirectory)
    {
        var image = ReadSpaceSprite(Path.Combine(projectDirectory, "icons", "turf", "space.dmi")) ?? CreateSpaceSprite();
        tile = new ImageBrush(image)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, Size, Size)
        };
        tile.Freeze();
    }

    public BitmapSource Fill(BitmapSource foreground)
    {
        int width = foreground.PixelWidth;
        int height = foreground.PixelHeight;
        var area = new Rect(0, 0, width, height);
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.Black, null, area);
            context.DrawRectangle(tile, null, area);
            context.DrawImage(foreground, area);
        }

        var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        result.Freeze();
        return result;
    }

    private static BitmapSource? ReadSpaceSprite(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var sheet = decoder.Frames[0];
            if (sheet.PixelWidth < Size || sheet.PixelHeight < Size) return null;
            // BlueMoon's default space appearance (state "0") is the first frame in its DMI.
            return new CroppedBitmap(sheet, new Int32Rect(0, 0, Size, Size));
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FormatException)
        {
            return null;
        }
    }

    private static BitmapSource CreateSpaceSprite()
    {
        var pixels = new byte[Size * Size];
        Array.Fill(pixels, (byte)21);
        pixels[4 * Size + 7] = 62;
        pixels[13 * Size + 25] = 47;
        pixels[22 * Size + 15] = 99;
        pixels[26 * Size + 3] = 55;
        return BitmapSource.Create(Size, Size, 96, 96, PixelFormats.Gray8, null, pixels, Size);
    }
}
