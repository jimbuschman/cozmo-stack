namespace Cozmo.Robot.Vision;

internal readonly record struct LookedCell(int X,int Y)
{
    internal bool Valid=>Math.Abs((long)X)<=C2RoomMap.LookedCoordinateLimit && Math.Abs((long)Y)<=C2RoomMap.LookedCoordinateLimit;
    internal Vec2 Center=>new((X+.5)*C2RoomMap.LookedCellMm,(Y+.5)*C2RoomMap.LookedCellMm);
    internal static LookedCell At(double x,double y)=>new((int)Math.Floor(x/C2RoomMap.LookedCellMm),(int)Math.Floor(y/C2RoomMap.LookedCellMm));
}
internal sealed record LookedLayer(RoomOrigin Origin,bool Anchored,LookedCell[] Local,LookedCell[]? Current);

internal sealed partial class C2RoomMap
{
    // Host-only C2 geometry. No occupancy/traversability claim. Quantize floor
    // centres, bound per-origin memory, and transform via the existing joins
    // (native root join 0x00515992..0x005159B2).
    internal const int LookedCellMm=25,LookedRangeMm=500,LookedCellCap=32768,LookedCoordinateLimit=40000;

    internal static LookedCell[] FloorFootprint(CameraCalibration calibration,Vec3 cameraPosition,
        Rotation3d rotation,Vec3 robotPosition)
    {
        if(!(cameraPosition.Z>0)||!double.IsFinite(cameraPosition.Z)||!double.IsFinite(robotPosition.X)||
            !double.IsFinite(robotPosition.Y)||Math.Abs(robotPosition.X)>LookedCellMm*(LookedCoordinateLimit-100)||
            Math.Abs(robotPosition.Y)>LookedCellMm*(LookedCoordinateLimit-100))return [];
        // Exposure-camera pose 0x00510FFC..0x00511050, historical join
        // 0x00513AB8..0x00513B16; calibration installed 0x0065ADE0.
        // Project3dPoint 0x0085E264..0x0085E41C defines pinhole/distortion;
        // this is a host geometric estimate, not an exact native visibility gate.
        // Rasterize the calibrated frustum/floor intersection at z=0 by
        // projecting each cell centre. Range is host policy, not measured depth.
        using var pose=new Pose3d(rotation,cameraPosition);
        using var inverse=pose.Inverse();
        var model=new CameraModel(calibration,pose);
        var a=LookedCell.At(robotPosition.X-LookedRangeMm,robotPosition.Y-LookedRangeMm);
        var b=LookedCell.At(robotPosition.X+LookedRangeMm,robotPosition.Y+LookedRangeMm);
        var result=new List<LookedCell>();
        for(int x=a.X;x<=b.X;x++)for(int y=a.Y;y<=b.Y;y++)
        {
            var cell=new LookedCell(x,y);var c=cell.Center;
            if((c-new Vec2(robotPosition.X,robotPosition.Y)).LengthSq>LookedRangeMm*LookedRangeMm)continue;
            var pixel=model.ProjectCameraPoint(inverse.Apply(new Vec3(c.X,c.Y,0)));
            if(pixel is {} q&&double.IsFinite(q.X)&&double.IsFinite(q.Y)&&q.X>=0&&q.X<calibration.Columns&&q.Y>=0&&q.Y<calibration.Rows)
                result.Add(cell);
        }
        return result.ToArray();
    }

    internal int RecordLooked(EngineRobot owner,uint origin,LookedCell[] cells)
    {
        if(!owner.Engine.Options.C2.MapImage||owner.Lifetime.Destroying||!ReferenceEquals(owner.Engine.Robot,owner)||
            owner.CurrentOriginId!=origin||cells.Length==0)return 0;
        lock(_gate)
        {
            var layer=GetLayer(new(owner.C2MapOwnerEpoch,origin));
            int previous=layer.Looked.Count;
            foreach(var c in cells)
            {
                if(layer.Looked.Count>=LookedCellCap)break;
                if(c.Valid)layer.Looked.Add(c);
            }
            return layer.Looked.Count-previous;
        }
    }

    internal bool HasLooked(EngineRobot owner)
    {
        lock(_gate)return _layers.Any(p=>p.Key.Epoch==owner.C2MapOwnerEpoch&&p.Value.Looked.Count>0);
    }

    internal LookedLayer[] LookedLayers(EngineRobot? owner)
    {
        if(owner is null||owner.Lifetime.Destroying||!owner.Engine.Options.C2.MapImage)return [];
        lock(_gate)
        {
            var current=new RoomOrigin(owner.C2MapOwnerEpoch,owner.CurrentOriginId);
            var paths=PathsTo(current,freshOnly:owner.Engine.Options.C2.MapFreshOrigin);
            return _layers.Where(p=>p.Key.Epoch==current.Epoch&&p.Value.Looked.Count>0).Select(p=>
            {
                bool anchored=paths.TryGetValue(p.Key,out var path);
                var local=p.Value.Looked.OrderBy(c=>c.X).ThenBy(c=>c.Y).ToArray();
                var mapped=anchored?local.Select(c=>
                {
                    var q=path.Pose.Apply(new(c.Center.X,c.Center.Y,0));
                    return LookedCell.At(q.XMm,q.YMm);
                }).Where(c=>c.Valid).Distinct().ToArray():null;
                return new LookedLayer(p.Key,anchored,local,mapped);
            }).ToArray();
        }
    }
}
