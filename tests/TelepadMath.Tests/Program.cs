using GpsTrackerUltimateV1;
static void Check(bool condition,string name){if(!condition)throw new Exception(name);}
var origin=new Point3(120,120,5);
var offset=new Calibration(7,-3);
var a=new Aim(80,45,30,5);
var b=new Aim(190,35,40,5);
var c=new Aim(290,25,25,5);
var jumps=new[]{a,b,c}.Select(x=>new Jump(x.Bearing,x.Elevation,x.Power,TelepadMath.Predict(origin,x,offset))).ToArray();
Check(TelepadMath.Fit(origin,jumps).SequenceEqual(new[]{offset}),"unique calibration");
var landing=TelepadMath.Predict(origin,a,offset);
var aim=TelepadMath.Solve(origin,landing,offset,new[]{30});
Check(aim.HasValue && TelepadMath.Predict(origin,aim.Value,offset)==landing,"exact solution");
Check(TelepadMath.Solve(origin,new(100,100,1),offset,TelepadMath.Powers)==null,"invalid sector");
Check(TelepadMath.Solve(origin,landing,offset,Array.Empty<int>())==null,"no power");
Check(TelepadMath.Predict(origin,new(0,45,10,5),new(0,0))==new Point3(120,130,5),"north");
Check(TelepadMath.Predict(origin,new(90,45,10,5),new(0,0))==new Point3(130,120,5),"east");
// Verified against DreamDaemon 516: the server lands on Y98 with this half-tile trajectory.
var halfTile=new Aim(240,15,30,6);
var halfTileLanding=new Point3(81,98,6);
Check(TelepadMath.Predict(origin,halfTile,new(0,0))==halfTileLanding,"BYOND half-tile rounding");
// DreamDaemon also verified this boundary-sensitive trajectory with both calibration offsets applied.
Check(TelepadMath.Predict(origin,new(-4,59,25,6),new(10,-3))==new Point3(124,163,6),
    "BYOND rounding with signed bearing and power offset");
var nearTile = new Point3(120,122,6);
Check(TelepadMath.Solve(origin,nearTile,new(0,0),[5,10])==new Aim(0,27,5,6),
    "maximum rounding margin among exact settings at the lowest available power");
var crossSector=TelepadMath.Solve(origin,halfTileLanding,new(0,0),new[]{30});
Check(crossSector is {} crossAim&&TelepadMath.Predict(origin,crossAim,new(0,0))==halfTileLanding,"exact cross-sector landing");
Check(TelepadMath.PlanCalibration(new(120,120,4),255,255,TelepadMath.Powers,6)?.Aim.Sector==6,"trial in sector different from pad");
var externalPad = new Point3(120, 120, 4);
var planned = TelepadMath.PlanCalibration(externalPad, 255, 255, TelepadMath.Powers, 9)!;
var observedHit = TelepadMath.Predict(externalPad, planned.Aim, offset);
var enteredHit = TelepadMath.ParseTrialLanding($"{observedHit.X} {observedHit.Y}", planned.Aim.Sector);
Check(enteredHit == observedHit && enteredHit.Z == 9, "manual X Y uses the trial sector");
Check(TelepadMath.ParseTrialLanding($"{observedHit.X} {observedHit.Y} 9", 9) == observedHit, "manual X Y Z accepted");
try { TelepadMath.ParseTrialLanding($"{observedHit.X} {observedHit.Y} 4", 9); throw new Exception("Wrong landing sector accepted"); }
catch (FormatException) { }
Check(TelepadMath.Fit(externalPad, [new(planned.Aim.Bearing, planned.Aim.Elevation, planned.Aim.Power, enteredHit)])
    .SequenceEqual(new[] { offset }), "calibrate from manually entered cross-sector hit");
var anotherSector = TelepadMath.Predict(externalPad, new(80, 45, 30, 11), offset);
Check(TelepadMath.Solve(externalPad, anotherSector, offset, [30]) is { Sector: 11 } solved &&
    TelepadMath.Predict(externalPad, solved, offset) == anotherSector, "calibration supports another destination sector");
foreach(var pad in new[]{origin,new Point3(15,20,5),new Point3(240,240,5)})
{
    var plan=TelepadMath.PlanCalibration(pad,255,255,TelepadMath.Powers);
    Check(plan is not null,"one-jump plan");
    var points=new HashSet<Point3>();
    for(int p=-4;p<=0;p++)for(int bearing=-10;bearing<=10;bearing++)
    {
        var expected=new Calibration(bearing,p);
        var target=TelepadMath.Predict(pad,plan!.Aim,expected);
        Check(points.Add(target),"unique observation");
        Check(target.X>1&&target.X<255&&target.Y>1&&target.Y<255,"no clamp");
        Check(TelepadMath.Fit(pad,new[]{new Jump(plan.Aim.Bearing,plan.Aim.Elevation,plan.Aim.Power,target)}).SequenceEqual(new[]{expected}),"single jump inverse");
    }
}
Check(TelepadMath.PlanCalibration(origin,255,255,new[]{5}) is null,"insufficient information");
var ambiguousLanding=TelepadMath.Predict(origin,new(0,45,10,5),new(0,0));
Check(TelepadMath.Fit(origin,new[]{new Jump(0,45,10,ambiguousLanding)}).Length>1,"short jump ambiguity");
Check(TelepadMath.Fit(origin,new[]{new Jump(0,90,30,origin)}).Length==105,"stationary trial leaves calibration ambiguous");
Console.WriteLine("Telepad math checks passed.");
