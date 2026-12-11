using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace GpsTrackerUltimateV1;

public sealed record MapMarker(Point3 Point,string Label,Brush Color);

// A single WPF visual for the dynamic overlay rather than one UI element
// and layout tree for every dot and label on every GPS update.
public sealed class MapOverlay : FrameworkElement
{
    private MapMarker[] markers=[];
    private int width,height,level;
    private double zoom=1;
    private Rect visible;
    private Point3? origin,target;
    private CalibrationPlan? plan;
    private static readonly Typeface Font=new("Segoe UI");
    public void Update(MapMarker[] values,int mapWidth,int mapHeight,int z,double scale,Rect viewport,
        Point3? pad,Point3? destination,CalibrationPlan? calibration)
    {
        markers=values;width=mapWidth;height=mapHeight;level=z;zoom=Math.Max(scale,0.01);visible=viewport;
        origin=pad;target=destination;plan=calibration;InvalidateVisual();
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if(width<=0||height<=0)return;
        Point P(Point3 p)=>new((p.X-.5)*32,(height-p.Y+.5)*32);
        bool OnMap(Point3 p)=>p.Z==level&&p.X>=1&&p.X<=width&&p.Y>=1&&p.Y<=height;
        double radius=7/zoom;
        if(plan is {} cp&&cp.Aim.Sector==level){
            var bounds=new Rect((cp.MinX-1)*32,(height-cp.MaxY)*32,(cp.MaxX-cp.MinX+1)*32,(cp.MaxY-cp.MinY+1)*32);
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(35,251,191,36)),new Pen(Brushes.Gold,2/zoom),bounds);
        }
        if(origin is {} a&&target is {} b&&OnMap(a)&&OnMap(b))
            dc.DrawLine(new Pen(Brushes.Orange,1.5/zoom){DashStyle=DashStyles.Dash},P(a),P(b));
        IEnumerable<MapMarker> DrawOrder(){
            foreach(var marker in markers)yield return marker;
            if(origin is {} pad)yield return new(pad,"Telepad",Brushes.DeepSkyBlue);
            if(target is {} dest)yield return new(dest,"Target",Brushes.Orange);
        }
        foreach(var m in DrawOrder()){
            if(!OnMap(m.Point))continue;
            var point=P(m.Point);
            var extent=visible;extent.Inflate(160/zoom,40/zoom);
            if(!extent.Contains(point))continue;
            dc.DrawEllipse(m.Color,new Pen(Brushes.Black,1.5/zoom),point,radius,radius);
            if(zoom<.3&&m.Color==Brushes.Lime)continue;
            var text=new FormattedText(m.Label,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,Font,12/zoom,Brushes.White,VisualTreeHelper.GetDpi(this).PixelsPerDip);
            var at=new Point(point.X+radius+3/zoom,point.Y-text.Height/2);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(200,12,19,28)),null,new Rect(at.X-2/zoom,at.Y,text.Width+4/zoom,text.Height),2/zoom,2/zoom);
            dc.DrawText(text,at);
        }
    }
}
