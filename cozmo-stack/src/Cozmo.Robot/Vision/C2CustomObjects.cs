using Cozmo.Protocol;

namespace Cozmo.Robot.Vision;

// C2 host configuration; each live owner gets a fresh native-style library.
// Native G2E tags 0x83/84/85 subscribe at 0x0061C944/0x0061CA04/0x0061CAC4
// (BlockWorld constructor 0x0061BE94..0x0061BEA6 only requires external interface).
// Pack bodies 0x0073756E, 0x007377F0, 0x007379C2: type u32, marker(s) i16,
// box 5 floats / cube 3 / wall 4, bool unique (37/19/23 bytes).
// Handlers 0x0061E4A8/0x0061E5C4/0x0061E63C invoke the factories, DefineObject,
// and DefinedCustomObject(bool). No IsInSdkMode check in these handlers.
// Native enum mapping 0x004F0350 table 0x00C48850 maps 0..15 to
// 22,26,30,34,23,27,31,35,24,28,32,36,25,29,33,37 (16 => Invalid).
// The host accepts decoder names directly; box host order is face-insertion
// order, whereas the message is front/back/top/bottom/left/right.
// CLAD type range 17..36 (IsValidCustomType 0x004EFF9C..0x004EFFA0).
internal sealed record CustomObjectDefinition(ObjectType Type,string Label,string Kind,MarkerType[] Markers,
    float DepthMm,float WidthMm,float HeightMm,float MarkerWidthMm,float MarkerHeightMm,bool Unique,
    string Source="marker",double Confidence=1.0,string? PlaceLabel=null,bool Pickable=false,BlockFace GripFace=BlockFace.Front,float CarryLiftMm=92)
{
    // Host-only note identity; never consulted by native vision or manipulation.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid DefinitionId { get; set; }
    internal static bool IsCustomType(ObjectType type)=>(uint)type is >=17 and <=36;
    internal static bool IsSdkMarker(MarkerType marker)=>(ushort)marker is >=22 and <=37;
    internal Vec3 Size=>new(DepthMm,WidthMm,HeightMm);
    internal Vec3 MatchTolerance=>new(DepthMm*.5f,WidthMm*.5f,HeightMm*.5f);
    // CustomObject::SetCanonicalCorners 0x004EFA82..0x004EFB0E.
    internal Vec3[] Corners=>new[]{
        new Vec3(-DepthMm/2,-WidthMm/2,HeightMm/2),new Vec3(DepthMm/2,-WidthMm/2,HeightMm/2),
        new Vec3(-DepthMm/2,-WidthMm/2,-HeightMm/2),new Vec3(DepthMm/2,-WidthMm/2,-HeightMm/2),
        new Vec3(-DepthMm/2,WidthMm/2,HeightMm/2),new Vec3(DepthMm/2,WidthMm/2,HeightMm/2),
        new Vec3(-DepthMm/2,WidthMm/2,-HeightMm/2),new Vec3(DepthMm/2,WidthMm/2,-HeightMm/2)};
    // C2 grip contract: the native engine rejects CustomObject as non-actionable
    // (IDockAction dynamic_cast 0x005515C0..0x005515CA). Only an explicitly
    // configured prong-compatible face borrows the native cube geometry.
    internal float GripWidthMm=>GripFace is BlockFace.Front or BlockFace.Back?WidthMm:DepthMm;
    internal bool ValidGrip=>Pickable && Kind is "box" or "cube" &&
        GripFace is BlockFace.Front or BlockFace.Back or BlockFace.Left or BlockFace.Right &&
        GripWidthMm is >=42 and <=46 && HeightMm is >=42 and <=46 &&
        CarryLiftMm is >=45 and <=92 && float.IsFinite(CarryLiftMm) &&
        MarkerWidthMm<=GripWidthMm && MarkerHeightMm<=HeightMm;
    internal bool Valid => (!Pickable||ValidGrip)&& IsCustomType(Type)&&!string.IsNullOrWhiteSpace(Label)&&Label==Label.Trim()&&Label.Length<=32&&
        !Label.Any(char.IsControl)&&(PlaceLabel is null||Unique&&new RoomPlace(PlaceLabel,null,default,default).Valid)&&Source=="marker"&&Confidence is >=0 and <=1&&
        Markers is not null&&Markers.All(IsSdkMarker)&&
        new[]{DepthMm,WidthMm,HeightMm,MarkerWidthMm,MarkerHeightMm}.All(n=>float.IsFinite(n)&&n>0&&n<=1000)&&
        (Kind switch
        {
            "box"=>((Pickable&&Markers.Length==1)||(Markers.Length==6&&Markers.Distinct().Count()==6))&&
                (Pickable&&Markers.Length==1?MarkerWidthMm<=GripWidthMm&&MarkerHeightMm<=HeightMm:
                    MarkerWidthMm<=Math.Min(DepthMm,WidthMm)&&MarkerHeightMm<=Math.Min(HeightMm,Math.Min(DepthMm,WidthMm))),
            "cube"=>Markers.Length==1&&DepthMm==WidthMm&&DepthMm==HeightMm&&MarkerWidthMm<=DepthMm&&MarkerHeightMm<=DepthMm,
            "wall"=>Markers.Length==1&&DepthMm==10&&MarkerWidthMm<=WidthMm&&MarkerHeightMm<=HeightMm,
            _=>false,
        });

    // CustomObject cube constructor 0x004EF904..0x004EF9BA supplies six
    // unsigned permutation matrices at 0x00C48710..0x00C487C4 and abs=true.
    // RotationAmbiguities::IsRotationSame 0x0084B4D6..0x0084B504 takes
    // the absolute rotation matrix before comparison. Its 24 proper signed
    // permutations all represent the same cube; choose the upright member
    // for C2 presentation, not a native active-object flat clamp.
    private static readonly Rotation3d[] CubeSymmetries=BuildCubeSymmetries();
    private static Rotation3d[] BuildCubeSymmetries()
    {
        int[][] permutations=[[0,1,2],[1,0,2],[1,2,0],[2,1,0],[2,0,1],[0,2,1]];
        var result=new List<Rotation3d>();
        foreach(var perm in permutations)
        {
            int parity=((perm[0]>perm[1]?1:0)+(perm[0]>perm[2]?1:0)+(perm[1]>perm[2]?1:0))%2==0?1:-1;
            foreach(int a in new[]{1,-1})foreach(int b in new[]{1,-1})
            {
                int c=parity*a*b;
                double[] matrix=new double[9];matrix[perm[0]]=a;matrix[3+perm[1]]=b;matrix[6+perm[2]]=c;
                result.Add(Rotation3d.FromMatrix(new Mat3(matrix)));
            }
        }
        return result.ToArray();
    }

    internal static Rotation3d UprightCubeRotation(Rotation3d observed,Rotation3d? prior=null)
    {
        var up=new Vec3(0,0,1);
        // Retain the observed translation and measured tilt: this only changes
        // the equivalent choice of object axes. Prior pose breaks a yaw tie;
        // otherwise choose the least rotation from the solved pose.
        return CubeSymmetries.Select(s=>observed*s)
            .OrderByDescending(r=>Math.Round(r.Rotate(up).Z,3))
            .ThenBy(r=>(prior??observed).AngleDiff(r)).First();
    }
    // Native CreateBox 0x004F0054 verifies six distinct face markers;
    // CreateCube 0x004F0286 repeats one, CreateWall 0x004F0200 uses front/back
    // and fixed 10 mm depth. Constructor 0x004EF83A..0x004EF872 inserts
    // Front, Back, Left, Right, Top, Bottom. Face poses from AddFace
    // 0x004EFBAC..0x004EFE06; marker width/height 0x004EFE12.
    // Definition Markers order is front, back, left, right, top, bottom.
    internal KnownMarker[] MakeMarkers()
    {
        double angle=BitConverter.UInt32BitsToSingle(0x40060A92),axis=BitConverter.UInt32BitsToSingle(0x3F13CD3A);
        double halfPi=BitConverter.UInt32BitsToSingle(0x3FC90FDB),pi=BitConverter.UInt32BitsToSingle(0x40490FDB);
        var faces=new (BlockFace Face,double Angle,Vec3 Axis,Vec3 At)[]
        {
            (BlockFace.Front,-halfPi,new(0,0,1),new(-DepthMm/2,0,0)),
            (BlockFace.Back,halfPi,new(0,0,1),new(DepthMm/2,0,0)),
            (BlockFace.Left,pi,new(0,0,1),new(0,WidthMm/2,0)),
            (BlockFace.Right,0,new(0,0,1),new(0,-WidthMm/2,0)),
            (BlockFace.Top,angle,new(-axis,axis,-axis),new(0,0,HeightMm/2)),
            (BlockFace.Bottom,angle,new(axis,-axis,-axis),new(0,0,-HeightMm/2)),
        };
        if(Pickable&&Markers.Length==1)
        {
            var f=faces.Single(x=>x.Face==GripFace);
            return [new KnownMarker(Markers[0],f.Face,new Pose3d(f.Angle,f.Axis,f.At),MarkerWidthMm){HeightMm=MarkerHeightMm}];
        }
        return faces.Take(Kind=="wall"?2:6).Select((f,i)=>new KnownMarker(
            Markers[Kind=="box"?i:0],f.Face,new Pose3d(f.Angle,f.Axis,f.At),MarkerWidthMm){HeightMm=MarkerHeightMm}).ToArray();
    }
}

public sealed partial class ObservableObject
{
    internal CustomObjectDefinition? CustomDefinition {get;init;}
    internal bool C2Pickable(EngineRobot? owner)=>owner is not null&&owner.Engine.Options.C2 is {CustomObjects:true,CustomPickup:true}&&
        CustomDefinition is {ValidGrip:true};
    // The cube rule (2026-12-10): pickup admits a remembered sighting, as a cube's does; the approach turns to the grip
    // marker and docking verifies it. A 2 s freshness gate refused the light in a dark room (cozmo-mind run 20261210-203227).
    internal bool C2FreshGrip(EngineRobot owner)=>C2Pickable(owner)&&C2GripMarker is not null&&
        owner.C2CustomSightings.Any(s=>s.ObjectId==ObjectId&&s.OriginId==owner.CurrentOriginId&&!s.Missing&&ReferenceEquals(s.Definition,CustomDefinition));
    internal KnownMarker? C2GripMarker=>CustomDefinition is {ValidGrip:true} d?Markers.SingleOrDefault(m=>m.Face==d.GripFace):null;
    internal static ObservableObject FromCustomDefinition(CustomObjectDefinition definition)
    {
        var markers=definition.MakeMarkers();
        try{return new ObservableObject(definition.Type,markers){CustomDefinition=definition};}
        finally{foreach(var marker in markers)marker.PoseOnObject.Dispose();}
    }
    // The per-frame host frustum probe is not inserted in BlockWorld and
    // owns these temporary pose nodes; release them before returning.
    internal void DisposeCustomTemporary()
    {
        foreach(var marker in Markers)marker.PoseOnObject.Dispose();
        _publicPose?.Dispose();_pose.Dispose();
    }
}
