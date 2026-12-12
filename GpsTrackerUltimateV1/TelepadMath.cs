namespace GpsTrackerUltimateV1;

public readonly record struct Point3(int X, int Y, int Z);
public readonly record struct Jump(int Bearing, int Elevation, int Power, Point3 Landing);
public readonly record struct Calibration(int BearingOffset, int PowerOffset);
public readonly record struct Aim(int Bearing, int Elevation, int Power, int Sector);
public sealed record CalibrationPlan(Aim Aim, int MinX, int MaxX, int MinY, int MaxY);

public static class TelepadMath
{
    public const int FirstTargetSector = 5;
    public const int LastTargetSector = 15;
    public static readonly int[] Powers = [5, 10, 20, 25, 30, 40, 50, 80, 100];

    private static readonly Calibration[] PossibleCalibrations =
        (from power in Enumerable.Range(-4, 5)
         from bearing in Enumerable.Range(-10, 21)
         select new Calibration(bearing, power)).ToArray();

    public static bool IsReachableSector(int z) => z is >= FirstTargetSector and <= LastTargetSector;

    public static Point3 ParseTrialLanding(string text, int trialSector)
    {
        var fields = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length is < 2 or > 3 ||
            !int.TryParse(fields[0], out int x) || x < 1 ||
            !int.TryParse(fields[1], out int y) || y < 1)
            throw new FormatException("Введите координаты попадания X Y или X Y Z.");
        if (!IsReachableSector(trialSector) ||
            (fields.Length == 3 && (!int.TryParse(fields[2], out int z) || z != trialSector)))
            throw new FormatException($"Для этой пробы ожидается попадание в Z {trialSector}.");
        return new(x, y, trialSector);
    }

    public static bool IsValidAim(Aim aim) =>
        aim.Bearing is >= -900 and <= 900 && aim.Elevation is >= 1 and <= 90 &&
        Powers.Contains(aim.Power) && IsReachableSector(aim.Sector);

    private static double Rad(double degrees) => degrees * Math.PI / 180;
    private static double Deg(double radians) => radians * 180 / Math.PI;
    private static double Wrap(double degrees) => Math.IEEERemainder(degrees, 360);
    private static int Lower(double value) => (int)Math.Ceiling(value);
    private static int Upper(double value) => (int)Math.Floor(value);

    public static Point3 Predict(Point3 origin, Aim aim, Calibration offset)
    {
        var (x, y) = Project(origin, aim, offset);
        return new(RoundTile(x), RoundTile(y), aim.Sector);
    }

    private static int RoundTile(float position) => (int)Math.Floor((double)position + 0.5);

    private static (float X, float Y) Project(Point3 origin, Aim aim, Calibration offset)
    {
        // Preserve the DM calculation order and single-precision intermediates.
        // Using the double-angle identity in double precision changes half-tile landings.
        int power = Math.Clamp(aim.Power + offset.PowerOffset, 1, 1000);
        double elevation = Rad(Math.Clamp(aim.Elevation, 1, 90));
        float velocityX = power * (float)Math.Cos(elevation);
        float velocityY = power * (float)Math.Sin(elevation);
        float time = 2 * velocityY / 10;
        float range = time * velocityX;
        double bearing = Rad(aim.Bearing + offset.BearingOffset);
        float shiftX = range * (float)Math.Sin(bearing);
        float shiftY = range * (float)Math.Cos(bearing);
        return (origin.X + shiftX, origin.Y + shiftY);
    }

    private readonly record struct Bounds(double Min, double Max, double Bearing, double Low, double High);

    private static Bounds GetBounds(Point3 origin, Point3 landing)
    {
        double x = (double)landing.X - origin.X;
        double y = (double)landing.Y - origin.Y;
        // Widen the analytic search intervals to include single-precision rounding.
        // Predict verifies each candidate against the actual tile.
        double halfTile = 0.5005 + Math.Max(landing.X, landing.Y) * 2e-7;
        double nearX = Math.Max(0, Math.Abs(x) - halfTile);
        double nearY = Math.Max(0, Math.Abs(y) - halfTile);
        double farX = Math.Abs(x) + halfTile;
        double farY = Math.Abs(y) + halfTile;
        double min = Math.Sqrt(nearX * nearX + nearY * nearY);
        double max = Math.Sqrt(farX * farX + farY * farY);
        if (x == 0 && y == 0) return new(min, max, 0, -180, 180);

        double bearing = Deg(Math.Atan2(x, y));
        double[] corners =
        [
            Wrap(Deg(Math.Atan2(x - halfTile, y - halfTile)) - bearing),
            Wrap(Deg(Math.Atan2(x - halfTile, y + halfTile)) - bearing),
            Wrap(Deg(Math.Atan2(x + halfTile, y - halfTile)) - bearing),
            Wrap(Deg(Math.Atan2(x + halfTile, y + halfTile)) - bearing)
        ];
        return new(min, max, bearing, corners.Min(), corners.Max());
    }

    public static Calibration[] Fit(Point3 origin, IReadOnlyList<Jump> jumps)
    {
        if (jumps.Count == 0) throw new ArgumentException("Введите хотя бы одно измерение.");

        var observed = new (Aim Aim, Point3 Landing)[jumps.Count];
        for (int index = 0; index < jumps.Count; index++)
        {
            var jump = jumps[index];
            var aim = new Aim(jump.Bearing, jump.Elevation, jump.Power, jump.Landing.Z);
            if (!IsValidAim(aim))
                throw new ArgumentException("Проверьте параметры пробы и координаты приземления.");
            observed[index] = (aim, jump.Landing);
        }

        return PossibleCalibrations.Where(offset =>
            observed.All(jump => Predict(origin, jump.Aim, offset) == jump.Landing)).ToArray();
    }

    public static CalibrationPlan? PlanCalibration(Point3 origin, int width, int height,
        IEnumerable<int> available, int? trialSector = null)
    {
        int sector = trialSector ?? origin.Z;
        if (origin.X < 1 || origin.Y < 1 || width < 3 || height < 3 || !IsReachableSector(sector))
            return null;

        double center = Deg(Math.Atan2((width + 1) / 2.0 - origin.X, (height + 1) / 2.0 - origin.Y));
        var bearings = Enumerable.Range(0, 360).OrderBy(b => Math.Abs(Wrap(b - center))).ToArray();
        foreach (int power in available.Intersect(Powers).Order())
        {
            for (int elevation = 45; elevation >= 1; elevation--)
            {
                double radius = (power - 4) * (power - 4) / 10.0 * Math.Sin(Rad(2 * elevation));
                // The shortest 20° arc must have room for 21 distinct rounded positions.
                if (Math.Sqrt(2) * radius * Rad(20) + 4 < 20) continue;

                var points = new HashSet<Point3>();
                foreach (int bearing in bearings)
                {
                    points.Clear();
                    var aim = new Aim(bearing, elevation, power, sector);
                    foreach (var offset in PossibleCalibrations)
                    {
                        var point = Predict(origin, aim, offset);
                        if (point.X <= 1 || point.X >= width || point.Y <= 1 || point.Y >= height ||
                            point == origin || !points.Add(point))
                            break;
                    }
                    if (points.Count == PossibleCalibrations.Length)
                        return new(aim, points.Min(q => q.X), points.Max(q => q.X), points.Min(q => q.Y), points.Max(q => q.Y));
                }
            }
        }
        return null;
    }

    public static Aim? Solve(Point3 origin, Point3 destination, Calibration offset, IEnumerable<int> available)
    {
        if (!IsReachableSector(destination.Z)) return null;

        var bounds = GetBounds(origin, destination);
        foreach (int power in available.Intersect(Powers).Order())
        {
            double actualPower = Math.Clamp(power + offset.PowerOffset, 1, 1000);
            double maxRadius = actualPower * actualPower / 10;
            if (bounds.Min > maxRadius) continue;

            double low = Deg(Math.Asin(Math.Clamp(bounds.Min / maxRadius, 0, 1))) / 2;
            double high = Deg(Math.Asin(Math.Clamp(bounds.Max / maxRadius, 0, 1))) / 2;
            (int Start, int End)[] elevations =
            [
                (Math.Max(1, Lower(low)), Math.Min(90, Upper(high))),
                (Math.Max(1, Lower(90 - high)), Math.Min(90, Upper(90 - low)))
            ];
            int minBearing = Lower(bounds.Bearing - offset.BearingOffset + bounds.Low);
            int maxBearing = Upper(bounds.Bearing - offset.BearingOffset + bounds.High);
            Aim? bestAim = null;
            double bestDeviation = double.PositiveInfinity;
            foreach (var (start, end) in elevations)
            {
                for (int elevation = start; elevation <= end; elevation++)
                {
                    for (int bearing = minBearing; bearing <= maxBearing; bearing++)
                    {
                        int normalized = (bearing % 360 + 360) % 360;
                        var aim = new Aim(normalized, elevation, power, destination.Z);
                        var (x, y) = Project(origin, aim, offset);
                        if (RoundTile(x) != destination.X || RoundTile(y) != destination.Y)
                            continue;

                        // Minimize the distance to the center on the worse axis. This
                        // maximizes the margin before either axis rounds to a neighbor.
                        double deviation = Math.Max(Math.Abs((double)x - destination.X), Math.Abs((double)y - destination.Y));
                        if (deviation < bestDeviation)
                        {
                            bestAim = aim;
                            bestDeviation = deviation;
                        }
                        if (deviation == 0)
                            return aim;
                    }
                }
            }
            if (bestAim is not null)
                return bestAim;
        }
        return null;
    }
}
