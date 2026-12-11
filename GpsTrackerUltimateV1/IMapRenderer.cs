using System.Windows.Media.Imaging;

namespace GpsTrackerUltimateV1;

public interface IMapRenderer
{
    const int Tile = 32;
    const int Chunk = 16;
    const int MaxLod = 3;

    int Width { get; }
    int Height { get; }
    string Description { get; }
    BitmapSource Render(int cx, int cy, int lod = 0);
}
