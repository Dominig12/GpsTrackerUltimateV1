using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using System.Drawing;
using io.github.spair.byond.dme;
using io.github.spair.byond.dme.parser;
using io.github.spair.byond.dmm;
using io.github.spair.byond.dmm.drawer;
using io.github.spair.dmm.io;
using io.github.spair.dmm.io.reader;
using java.awt.image;
using java.io;
using javax.imageio;
using File = System.IO.File;
using List = java.util.List;

namespace GpsTrackerUltimateV1;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    
    private const int CoordMax = 255;   // размер карты
    private const int TileSize = 32;    // размер тайла
    private const int BatchSize = 10;   // размер батча (10x10 тайлов)

    private int totalBatches;
    private int completedBatches;

    public MainWindow()
    {
        InitializeComponent();

        Dme dme = DmeParser.parse(
            dmeFile : new java.io.File(
                pathname :
                "C:\\Users\\DaniilAliskandarov\\Documents\\GitHub\\MOLOT-BlueMoon-Station\\tgstation.dme" ) );
        
        DmmData data = DmmReader.readMap(
            mapFile : new java.io.File(
                pathname :
                "C:\\Users\\DaniilAliskandarov\\Documents\\GitHub\\MOLOT-BlueMoon-Station\\_maps\\map_files\\BoxStation\\BoxStation.dmm" ) );
        Dmm dmm = new Dmm(dmmData : data as DmmData, dme : dme as Dme);
        
        Tile? tile = dmm.getTile(
            100,
            100 );
        
        List? tileItems = tile.getTileItems();
        
        BufferedImage? bufImage = DmmDrawer.drawMap( dmm, MapRegion.of(1, 1, dmm.getMaxX(), dmm.getMaxY()), FilterMode.IGNORE, "/area");
        
        ByteArrayOutputStream baos = new ByteArrayOutputStream();
        ImageIO.write(bufImage, "png", baos);
        byte[] imageBytes = baos.toByteArray();
        
        BitmapImage bitmapImage = new BitmapImage();
        bitmapImage.BeginInit();
        bitmapImage.StreamSource = new MemoryStream(buffer : imageBytes);
        bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
        bitmapImage.EndInit();
        bitmapImage.Freeze();
        
        MyImage.Source = bitmapImage;

        // _ = Task.Run(() =>
        // {
        //    RunRenderer();
        // });
        
    }
    
    private async void RunRenderer()
    {
        Dme dme = DmeParser.parse(
            dmeFile : new java.io.File(
                pathname :
                "C:\\Users\\DaniilAliskandarov\\Documents\\GitHub\\MOLOT-BlueMoon-Station\\tgstation.dme" ) );
        
        DmmData data = DmmReader.readMap(
            mapFile : new java.io.File(
                pathname :
                "C:\\Users\\DaniilAliskandarov\\Documents\\GitHub\\MOLOT-BlueMoon-Station\\_maps\\map_files\\BoxStation\\BoxStation.dmm" ) );
        Dmm dmm = new Dmm(dmmData : data as DmmData, dme : dme as Dme);
        
        var tasks = new List<Task<(Int32Rect rect, BitmapSource bmp)>>();

        totalBatches = (int)Math.Ceiling((double)CoordMax / BatchSize)
                     * (int)Math.Ceiling((double)CoordMax / BatchSize);

        for (int x = 1; x <= CoordMax; x += BatchSize)
        {
            for (int y = 1; y <= CoordMax; y += BatchSize)
            {
                int x1 = x;
                int y1 = y;
                int x2 = Math.Min(CoordMax, x + BatchSize - 1);
                int y2 = Math.Min(CoordMax, y + BatchSize - 1);

                tasks.Add(Task.Run(() =>
                {
                    BitmapSource bmp = RenderRegionToBitmap(dmm: dmm, x1, y1, x2, y2);

                    int width = bmp.PixelWidth;
                    int height = bmp.PixelHeight;
                    var rect = new Int32Rect((x1 - 1) * TileSize, (y1 - 1) * TileSize, width, height);

                    int done = Interlocked.Increment(ref completedBatches);
                    UpdateProgress(done, totalBatches);

                    return (rect, bmp);
                }));
            }
        }

        var results = await Task.WhenAll(tasks);

        int finalWidth = CoordMax * TileSize;
        int finalHeight = CoordMax * TileSize;
        var finalBitmap = new WriteableBitmap(finalWidth, finalHeight, 96, 96, PixelFormats.Bgra32, null);

        foreach (var (rect, bmp) in results)
        {
            int stride = bmp.PixelWidth * (bmp.Format.BitsPerPixel / 8);
            byte[] pixels = new byte[stride * bmp.PixelHeight];
            bmp.CopyPixels(pixels, stride, 0);
            finalBitmap.WritePixels(rect, pixels, stride, 0);
        }

        using (var fs = new FileStream("final.png", FileMode.Create))
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(finalBitmap));
            encoder.Save(fs);
        }

        UpdateLabel("Рендер завершён! Сохранено в final.png");
    }
    
    private void UpdateProgress(int done, int total)
    {
        string text = $"Прогресс: {done}/{total} ({(done * 100) / total}%)";
        UpdateLabel(text);
    }

    private void UpdateLabel(string text)
    {
        Dispatcher.Invoke(() =>
        {
            ProgressLabel.Content = text;
        });
    }
    
    private BitmapSource RenderRegionToBitmap(Dmm dmm, int x1, int y1, int x2, int y2)
    {
        BufferedImage? bufImage = DmmDrawer.drawMap( dmm, MapRegion.of(x1, y1, x2, y2), FilterMode.IGNORE, "/area");

        ByteArrayOutputStream baos = new ByteArrayOutputStream();
        ImageIO.write(bufImage, "png", baos);
        byte[] imageBytes = baos.toByteArray();

        WriteableBitmap wb = new WriteableBitmap(MainWindow.TileSize * MainWindow.BatchSize, MainWindow.TileSize * MainWindow.BatchSize, 96, 96, PixelFormats.Bgra32, null);

        wb.WritePixels(new Int32Rect(0, 0, MainWindow.TileSize * MainWindow.BatchSize, MainWindow.TileSize * MainWindow.BatchSize), imageBytes, MainWindow.TileSize * MainWindow.BatchSize * 4, 0);
        return wb;
    }

}
