namespace GpsTrackerUltimateV1;

public record struct Point3(int X,int Y,int Z);
public record struct Jump(int Bearing,int Elevation,int Power,Point3 Landing);
public record struct Calibration(int BearingOffset,int PowerOffset);
public record struct Aim(int Bearing,int Elevation,int Power,int Sector);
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
    public static Calibration[] Fit(Point3 origin,IReadOnlyList<Jump> jumps)
    {
        if(jumps.Count<2 || jumps.Select(j=>(j.Bearing,j.Elevation,j.Power)).Distinct().Count()<2)
            throw new ArgumentException("Enter two distinct observed jumps.");
        return (from bearing in Enumerable.Range(-10,21)
                from power in Enumerable.Range(-4,5)
                let offset=new Calibration(bearing,power)
                where jumps.All(j=>Predict(origin,new(j.Bearing,j.Elevation,j.Power,j.Landing.Z),offset)==j.Landing)
                select offset).ToArray();
    }
    public static Aim? Solve(Point3 origin,Point3 destination,Calibration offset,IEnumerable<int> available)
    {
        if(destination.Z is <5 or >15) return null;
        // Exact integer UI values only. Prefer low power and low flight time.
        foreach(int power in available.Intersect(Powers).Order())
        {
            double nominal=Math.Atan2(destination.X-origin.X,destination.Y-origin.Y)*180/Math.PI-offset.BearingOffset;
            // Exhaustive bearings also cover near-origin ambiguity.
            var bearings=Enumerable.Range(0,360).OrderBy(b=>Math.Abs(Math.IEEERemainder(b-nominal,360))).ToArray();
            foreach(int elevation in Enumerable.Range(1,90))
                foreach(int bearing in bearings)
                {
                    Aim aim=new(bearing,elevation,power,destination.Z);
                    if(Predict(origin,aim,offset)==destination) return aim;
                }
        }
        return null;
    }
}
