namespace GpsTrackerUltimateV1;

public record struct Point3(int X,int Y,int Z);
public record struct Jump(int Bearing,int Elevation,int Power,Point3 Landing);
public record struct Calibration(int BearingOffset,int PowerOffset);
public record struct Aim(int Bearing,int Elevation,int Power,int Sector);
public sealed record CalibrationPlan(Aim Aim,int MinX,int MaxX,int MinY,int MaxY);
public static class TelepadMath
{
    public static readonly int[] Powers = [5,10,20,25,30,40,50,80,100];
    private static double Rad(double degrees) => degrees*Math.PI/180;
    public static Point3 Predict(Point3 origin,Aim aim,Calibration offset)
    {
        double power=Math.Clamp(aim.Power+offset.PowerOffset,1,1000);
        double distance=power*power/10*Math.Sin(Rad(2*aim.Elevation));
        double bearing=Rad(aim.Bearing+offset.BearingOffset);
        return new((int)Math.Floor(origin.X+distance*Math.Sin(bearing)+0.5),
            (int)Math.Floor(origin.Y+distance*Math.Cos(bearing)+0.5),aim.Sector);
    }
    private static double Deg(double r)=>r*180/Math.PI;
    private static double Wrap(double d)=>Math.IEEERemainder(d,360);
    private static int Lower(double d)=>(int)Math.Ceiling(d-1e-8);
    private static int Upper(double d)=>(int)Math.Floor(d+1e-8);
    private record struct Bounds(double Min,double Max,double Bearing,double Low,double High);
    private static Bounds GetBounds(Point3 origin,Point3 landing)
    {
        double x=(double)landing.X-origin.X,y=(double)landing.Y-origin.Y;
        double nx=Math.Max(0,Math.Abs(x)-0.5),ny=Math.Max(0,Math.Abs(y)-0.5);
        double fx=Math.Abs(x)+0.5,fy=Math.Abs(y)+0.5;
        double min=Math.Sqrt(nx*nx+ny*ny),max=Math.Sqrt(fx*fx+fy*fy);
        if(x==0&&y==0)return new(min,max,0,-180,180);
        double b=Deg(Math.Atan2(x,y));
        double[] a=[Wrap(Deg(Math.Atan2(x-0.5,y-0.5))-b),Wrap(Deg(Math.Atan2(x-0.5,y+0.5))-b),
            Wrap(Deg(Math.Atan2(x+0.5,y-0.5))-b),Wrap(Deg(Math.Atan2(x+0.5,y+0.5))-b)];
        return new(min,max,b,a.Min(),a.Max());
    }
    private static Calibration[] Invert(Point3 origin,Jump jump)
    {
        if(jump.Bearing is <-900 or >900||jump.Elevation is <1 or >=90||!Powers.Contains(jump.Power)||jump.Landing.Z is <5 or >15)
            throw new ArgumentException("Invalid calibration jump.");
        var r=GetBounds(origin,jump.Landing);
        if(r.Min==0)throw new ArgumentException("Zero displacement cannot determine bearing.");
        double sin=Math.Sin(Rad(2*jump.Elevation));
        int p0=Math.Max(-4,Lower(Math.Sqrt(10*r.Min/sin)-jump.Power));
        int p1=Math.Min(0,Upper(Math.Sqrt(10*r.Max/sin)-jump.Power));
        double b=Wrap(r.Bearing-jump.Bearing);
        int b0=Math.Max(-10,Lower(b+r.Low)),b1=Math.Min(10,Upper(b+r.High));
        var result=new List<Calibration>();
        for(int p=p0;p<=p1;p++)for(int a=b0;a<=b1;a++)
        {
            var offset=new Calibration(a,p);
            if(Predict(origin,new(jump.Bearing,jump.Elevation,jump.Power,jump.Landing.Z),offset)==jump.Landing)
                result.Add(offset);
        }
        return result.ToArray();
    }
    // Analytic inverse with a forward check of only the integer values inside
    // the observed tile's uncertainty intervals. One informative jump suffices.
    public static Calibration[] Fit(Point3 origin,IReadOnlyList<Jump> jumps)
    {
        if(jumps.Count==0)throw new ArgumentException("Enter one observed jump.");
        var result=Invert(origin,jumps[0]);
        foreach(var jump in jumps.Skip(1))result=result.Intersect(Invert(origin,jump)).ToArray();
        return result;
    }

    // Offline experiment design: certify distinct outcomes before spending a jump.
    // No calls to the game or attempts to teleport are made here.
    public static CalibrationPlan? PlanCalibration(Point3 origin,int width,int height,IEnumerable<int> available)
    {
        if(origin.X<1||origin.X>width||origin.Y<1||origin.Y>height||origin.Z is <5 or >15)return null;
        double center=Deg(Math.Atan2((width+1)/2.0-origin.X,(height+1)/2.0-origin.Y));
        var bearings=Enumerable.Range(0,360).OrderBy(b=>Math.Abs(Wrap(b-center))).ToArray();
        foreach(int power in available.Intersect(Powers).Order())
            for(int elevation=45;elevation>=1;elevation--)
            {
                double radius=(power-4)*(power-4)/10.0*Math.Sin(Rad(2*elevation));
                // Conservative necessary condition: the 20-degree arc must cross
                // enough grid lines to contain 21 distinct rounded positions.
                if(Math.Sqrt(2)*radius*Rad(20)+4<20)continue;
                foreach(int bearing in bearings)
                {
                    var aim=new Aim(bearing,elevation,power,origin.Z);
                    var points=new HashSet<Point3>();bool valid=true;
                    for(int po=-4;po<=0&&valid;po++)for(int bo=-10;bo<=10;bo++)
                    {
                        var point=Predict(origin,aim,new(bo,po));
                        if(point.X<=1||point.X>=width||point.Y<=1||point.Y>=height||point==origin||!points.Add(point))
                        {valid=false;break;}
                    }
                    if(valid)return new(aim,points.Min(q=>q.X),points.Max(q=>q.X),points.Min(q=>q.Y),points.Max(q=>q.Y));
                }
            }
        return null;
    }
    public static Aim? Solve(Point3 origin,Point3 destination,Calibration offset,IEnumerable<int> available)
    {
        if(destination.Z is <5 or >15)return null;
        var r=GetBounds(origin,destination);
        foreach(int power in available.Intersect(Powers).Order())
        {
            double actual=Math.Clamp(power+offset.PowerOffset,1,1000),max=actual*actual/10;
            if(r.Min>max+1e-8)continue;
            double low=Deg(Math.Asin(Math.Clamp(r.Min/max,0,1)))/2;
            double high=Deg(Math.Asin(Math.Clamp(r.Max/max,0,1)))/2;
            var ranges=new[]{(Math.Max(1,Lower(low)),Math.Min(90,Upper(high))),
                (Math.Max(1,Lower(90-high)),Math.Min(90,Upper(90-low)))};
            int b0=Lower(r.Bearing-offset.BearingOffset+r.Low),b1=Upper(r.Bearing-offset.BearingOffset+r.High);
            foreach(var (e0,e1) in ranges)
                for(int e=e0;e<=e1;e++)for(int b=b0;b<=b1;b++)
                {
                    Aim aim=new((b%360+360)%360,e,power,destination.Z);
                    if(Predict(origin,aim,offset)==destination)return aim;
                }
        }
        return null;
    }
}
