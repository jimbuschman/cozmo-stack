using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using StbImageWriteSharp;

namespace Cozmo.Bridge;

public sealed partial class CozmoBridge
{
    private sealed record WorldPose(float XMm, float YMm, float ZMm, float HeadingRad, uint OriginId,
        uint? LocalizedToObjectId, uint PoseFrameId, uint? RobotTimestamp, double? AgeMs);
    internal sealed record MapReply(JsonElement Metadata, byte[]? Png);
    private sealed record MapObject(uint WorldObjectId, string Type, double XMm, double YMm, bool Charger, ChargerEstimate? ChargerEstimate,
        C2ChargerEstimate? FusedCharger = null, bool MemoryOnly = false,string? Label=null,double? WidthMm=null,double? DepthMm=null,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Source=null,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] double? Confidence=null,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ExternalId=null,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] uint FactoryId=0);

    // Caller holds the engine owner and world pose gates. Use the same current pose
    // supplier as Robot::GetRobotState 0x005180E2..0x00518160, including world yaw.
    private WorldPose? ReadWorldPose()
    {
        if (Robot.Engine.ConnectionState != 2 || Robot.Engine.Robot is not { FirstFullStateHandled: true } owner ||
            owner.Lifetime.Destroying || owner.CurrentOriginId == 0) return null;

        var pose = Robot.Sensors.PublicationPose();
        float heading = CozmoEngine.PublicationAngle(pose);
        if (!float.IsFinite(pose.X) || !float.IsFinite(pose.Y) || !float.IsFinite(pose.Z) || !float.IsFinite(heading))
            return null;

        var odometry = owner.LastOdometryPose;
        bool currentSample = odometry is { } sample && sample.Origin == pose.OriginId && sample.Frame == owner.PoseFrameId;
        return new(pose.X, pose.Y, pose.Z, heading, pose.OriginId, Robot.LocalizationWorld.LocalizedToObjectId,
            owner.PoseFrameId, currentSample ? odometry!.Value.Timestamp : null,
            currentSample ? Math.Max(0, Robot.Engine.Timer.Nanoseconds - odometry!.Value.ReceivedNs) / 1e6 : null);
    }

    // Host response policy only: retain the complete engine and C2 map for
    // planning/rendering. Metadata is a bounded view, with a configurable
    // region limit and nearest 16 detailed landmarks/hazards by default.
    internal const int MapDetailLimit = 16;
    internal const int MapMetadataByteLimit = 16 * 1024;
    internal const int MapMaximumPolygonVertices = 64;

    private static double HazardDistance(MappedHazard hazard,WorldPose? pose)
    {
        if(pose is null || hazard.CurrentPolygon is not { Length:>0 } polygon)return double.PositiveInfinity;
        return polygon.Min(v=>(v.X-pose.XMm)*(v.X-pose.XMm)+(v.Y-pose.YMm)*(v.Y-pose.YMm));
    }

    private JsonElement BoundedMapMetadata(WorldPose? pose,double radiusMm,int limit,SourceQuadBounds root,
        MemoryMapCell[] cells,MappedHazard[]? hazards,RoomLayer[]? rooms,C2ChargerEstimate? chargerMemory,
        List<MapObject> objects,object? image,bool available,LookedCoverage? coverage=null,FreshMapView? freshMap=null)
    {
        var orderedHazards=(hazards??[]).OrderBy(h=>HazardDistance(h,pose)).ThenBy(h=>h.AgeMs).ToArray();
        var hazardCounts=orderedHazards.GroupBy(h=>h.Origin).ToDictionary(g=>g.Key,g=>g.Count());
        var orderedRooms=(rooms??[]).OrderByDescending(l=>l.Anchored && l.Origin.Id==pose?.OriginId)
            .ThenByDescending(l=>l.Anchored).ThenBy(l=>l.Origin.Id).ToArray();
        var orderedObjects=objects.OrderBy(o=>pose is null?0:Math.Pow(o.XMm-pose.XMm,2)+Math.Pow(o.YMm-pose.YMm,2)).ToArray();
        var orderedCells=pose is null?Array.Empty<MemoryMapCell>():cells.OrderBy(c=>DistanceSquared(c.Bounds,pose)).ToArray();
        JsonObject? imageInfo=image is null?null:JsonSerializer.SerializeToNode(image,Json)?.AsObject();
        int detail=Math.Min(limit,MapDetailLimit),regionLimit=limit;
        while(true)
        {
            // A polygon is an indivisible geometric observation. Do not send a
            // clipped polygon as if it were its original footprint.
            var shownHazards=orderedHazards.Where(h=>h.LocalPolygon.Length<=MapMaximumPolygonVertices &&
                (h.CurrentPolygon?.Length??0)<=MapMaximumPolygonVertices).Take(detail).ToArray();
            int remaining=detail;
            var shownRooms=orderedRooms.Take(detail).Select(layer=>
            {
                var landmarks=layer.Landmarks.OrderBy(l=>pose is null || layer.ToCurrent is not { } transform
                    ?double.PositiveInfinity:Math.Pow(transform.Apply(l.Pose).XMm-pose.XMm,2)+Math.Pow(transform.Apply(l.Pose).YMm-pose.YMm,2))
                    .Take(remaining).ToArray();
                remaining-=landmarks.Length;
                int hazardCount=hazardCounts.GetValueOrDefault(layer.Origin);
                return new { layer.Origin,layer.Anchored,layer.ToCurrent,layer.RejoinedAt,layer.HintAnchored,layer.Verified,layer.TwoLandmarks,landmarks,
                    landmarkCount=layer.Landmarks.Length,landmarksOmitted=layer.Landmarks.Length-landmarks.Length,
                    hazardCount,hazardsOmitted=hazardCount-shownHazards.Count(h=>h.Origin==layer.Origin) };
            }).ToArray();
            var shownObjects=orderedObjects.Take(detail).ToArray();
            var selected=orderedCells.Take(regionLimit).Select(c=>new { type=c.Type.ToString(),worldBoundsMm=Bounds(c.Bounds),robotBoundsMm=RelativeBounds(c.Bounds,pose!) }).ToArray();
            var boundedImage=imageInfo?.DeepClone().AsObject();
            if(boundedImage is not null)
            {
                foreach(string name in new[]{"faces","unanchoredLayers","places"})
                    if(imageInfo![name] is JsonArray all)
                    {
                        var shown=new JsonArray(all.Take(detail).Select(n=>n?.DeepClone()).ToArray());
                        boundedImage[name]=shown;
                        boundedImage[name+"Omitted"]=all.Count-shown.Count;
                    }
            }
            var omitted=new { regions=cells.Length-selected.Length,roomMaps=orderedRooms.Length-shownRooms.Length,
                landmarks=orderedRooms.Sum(l=>l.Landmarks.Length)-shownRooms.Sum(l=>l.landmarks.Length),
                rememberedHazards=orderedHazards.Length-shownHazards.Length,objects=objects.Count-shownObjects.Length };
            var metadata=JsonSerializer.SerializeToElement(new { available,pose,radiusMm,
                rootBoundsMm=available?Bounds(root):null,
                viewportWorldBoundsMm=available?new[]{pose!.XMm-radiusMm,pose.YMm-radiusMm,pose.XMm+radiusMm,pose.YMm+radiusMm}:null,
                regionCount=cells.Length,truncated=omitted.regions+omitted.roomMaps+omitted.landmarks+omitted.rememberedHazards+omitted.objects>0,
                limit,detailLimit=detail,omitted,regions=selected,chargerMemory,
                roomMaps=rooms is null?null:shownRooms,rememberedHazards=hazards is null?null:shownHazards,
                objects=shownObjects,image=boundedImage },Json);
            if(coverage is not null)
            {
                var withCoverage=JsonNode.Parse(metadata.GetRawText())!.AsObject();
                withCoverage["lookedCoverage"]=JsonSerializer.SerializeToNode(coverage,Json);
                metadata=JsonSerializer.SerializeToElement(withCoverage,Json);
            }
            metadata=AttachFreshMap(metadata,freshMap); if(Encoding.UTF8.GetByteCount(metadata.GetRawText())<=MapMetadataByteLimit)return metadata;
            // Deterministically shorten detail and region prefixes, preserving
            // counts and closest entries. PNG is independent of this cap.
            if(detail>0)detail/=2;
            else if(regionLimit>0)regionLimit/=2;
            else throw new InvalidOperationException("Map metadata exceeds its fixed response budget.");
        }
    }

    internal MapReply GetMap(double radiusMm, int limit, bool render)
    {
        ThrowIfDisposed();
        if (!double.IsFinite(radiusMm) || radiusMm is < 50 or > 2000)
            throw new ArgumentOutOfRangeException(nameof(radiusMm), "Map radius must be between 50 and 2000 mm.");
        if (limit is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(limit), "Map region limit must be between 1 and 128.");

        WorldPose? pose;
        SourceQuadBounds root;
        MemoryMapCell[] cells;
        MappedHazard[]? rememberedHazards;
        RoomLayer[]? roomMaps;
        C2ChargerEstimate? chargerMemory;
        var objects = new List<MapObject>();
        // C2:map-image draws recent faces too; read them under the same gates as get_state.
        bool c2Image = render && Robot.Engine.Options.C2.MapImage;
        var faces = new List<MapFace>();
        MappedPlace[]? places=null;
        DriftObservation? drift=null;
        LookedLayer[] looked=[];
        FreshMapView? freshMap;
        object? clearance = null, bumps = null;
        using (Robot.Engine.EnterSynchronousOwner())
        {
            var world = Robot.LocalizationWorld;
            using var poseRead = world.EnterPoseMutation();
            pose = ReadWorldPose();
            freshMap=ReadFreshMap(pose is null?null:Robot.Engine.Robot);
            if(Robot.Engine.Options.C2.MapImage&&pose is not null)looked=Robot.Engine.RoomMap.LookedLayers(Robot.Engine.Robot);
            if(c2Image && Robot.Engine.Options.C2.MapReanchor && Robot.Engine.Robot is { } driftOwner)drift=driftOwner.C2Drift.Snapshot();
            if(c2Image && Robot.Engine.Options.C2.MapPlaces)places=Robot.Engine.RoomMap.Places(Robot.Engine.Robot);
            rememberedHazards = Robot.Engine.Options.C2.ObstacleMemory ? Robot.Engine.RoomMap.Hazards(Robot.Engine.Robot) : null;
            roomMaps = (Robot.Engine.Options.C2.MapReanchor || Robot.Engine.Options.C2.MapFreshOrigin) ? Robot.Engine.RoomMap.Snapshot(pose is null ? null : Robot.Engine.Robot) : null;
            chargerMemory = Robot.Engine.Options.C2.ChargerMemory ? Robot.Engine.C2ChargerMemory.Get(pose is null ? null : Robot.Engine.Robot) : null;
            // MapComponent::GetCurrentMemoryMapHelper 0x0067EA5C..0x0067EA88.
            if (pose is null || world.Maps.CurrentOrigin != pose.OriginId || world.Maps.Current is not { } map)
                return new(BoundedMapMetadata(pose,radiusMm,limit,default,[],rememberedHazards,roomMaps,chargerMemory,objects,null,false,Robot.Engine.Options.C2.MapImage&&pose is not null?Coverage(pose,radiusMm,looked):null,freshMap),null);

            (root, cells) = map.Tree.CaptureCells(pose.XMm, pose.YMm, radiusMm);
            if (Robot.Engine.Options.C2.MapGuard) { clearance = Clearance(); bumps = BumpList(pose, radiusMm); }
            if (Robot.Engine.Robot!.TryGetNativeOriginOwner(pose.OriginId, out var origin) && origin is not null)
            {
                using var relative = new Pose3d();
                foreach (var item in world.LocatedObjects)
                {
                    if (item.OriginId != pose.OriginId || item.Family == ObjectFamily.MarkerlessObject ||
                        !Pose3d.GetWithRespectTo(item.NativePose, origin, relative)) continue;
                    bool isCharger = item.Type == ObjectType.Charger_Basic;
                    var fused = isCharger && chargerMemory is { Anchored:true } ? chargerMemory : null;
                    var point = fused is not null ? new Vec3(fused.XMm,fused.YMm,0) : relative.Translation;
                    if (Math.Abs(point.X - pose.XMm) <= radiusMm && Math.Abs(point.Y - pose.YMm) <= radiusMm)
                        objects.Add(new(item.ObjectId, item.Type.ToString(), point.X, point.Y, isCharger,
                            isCharger ? ReadChargerEstimate(item, relative, Robot.Engine.Robot!) : null,fused,Label:item.CustomDefinition?.Label,WidthMm:item.CustomDefinition?.WidthMm,DepthMm:item.CustomDefinition?.DepthMm,
                            Source:Robot.Engine.Options.C2.MapReanchor||item.CustomDefinition is not null?item.CustomDefinition?.Source??"marker":null,
                            Confidence:Robot.Engine.Options.C2.MapReanchor||item.CustomDefinition is not null?item.CustomDefinition?.Confidence??1:null,FactoryId:Robot.Engine.Options.C2.MapReanchor?item.FactoryId:0));
                }
            }
            if (c2Image && Robot.Engine.Robot!.TryGetNativeOriginOwner(pose.OriginId, out var faceOrigin) && faceOrigin is not null)
            {
                var observed = Robot.Vision.Faces.Faces;
                var mutations = SnapshotFaceMutations(observed);
                using var relative = new Pose3d();
                foreach (var face in observed)
                {
                    string? name = face.Name;
                    if (mutations.TryGetValue(face.Id, out var mutation))
                    {
                        if (mutation is null) continue;
                        name = mutation;
                    }
                    if (!Pose3d.GetWithRespectTo(face.HeadPose, faceOrigin, relative)) continue;
                    var t = relative.Translation;
                    if (double.IsFinite(t.X) && double.IsFinite(t.Y))
                        faces.Add(new(face.Id, name, t.X, t.Y, face.LastObservedTimestamp));
                }
            }
            // An anchored, forgotten charger still belongs on the map. Mark it
            // as memory only; its historical ID is not a native command target.
            if (chargerMemory is { Anchored:true } remembered && !objects.Any(o=>o.Charger) &&
                Math.Abs(remembered.XMm-pose.XMm)<=radiusMm && Math.Abs(remembered.YMm-pose.YMm)<=radiusMm)
                objects.Add(new(remembered.WorldObjectId,ObjectType.Charger_Basic.ToString(),remembered.XMm,remembered.YMm,
                    true,null,remembered,MemoryOnly:true,Source:"marker",Confidence:1));
            if(Robot.Engine.Options.C2.CustomObjects)
                foreach(var seen in Robot.Engine.Robot!.C2CustomSightings)
                    if(seen.OriginId==pose.OriginId&&!objects.Any(o=>o.WorldObjectId==seen.ObjectId)&&
                        Math.Abs(seen.Pose.XMm-pose.XMm)<=radiusMm&&Math.Abs(seen.Pose.YMm-pose.YMm)<=radiusMm)
                        objects.Add(new(seen.ObjectId,seen.Definition.Type.ToString(),seen.Pose.XMm,seen.Pose.YMm,false,null,
                            MemoryOnly:true,Label:seen.Definition.Label,WidthMm:seen.Definition.WidthMm,DepthMm:seen.Definition.DepthMm,Source:seen.Definition.Source,Confidence:seen.Definition.Confidence));
            if (roomMaps is not null)
            {
                foreach (var (layer,item) in roomMaps.Where(layer=>layer.Anchored)
                    .SelectMany(layer=>layer.Landmarks.Select(item=>(layer,item)))
                    .OrderByDescending(pair=>pair.layer.Origin.ArchiveId==Guid.Empty && pair.layer.Origin.Id==pose.OriginId)
                    .ThenByDescending(pair=>pair.item.ObservedAt))
                {
                    bool charger = item.Type == ObjectType.Charger_Basic;
                    if (CubeGeometry.IsCube(item.Type) && !layer.Verified) continue;
                    // Current-world IDs have priority even when the archived type differs.
                    // Factory IDs dedupe across renumbering; an unknown-ID same-type
                    // memory is not a second live physical unit.
                    if (objects.Any(o => item.ExternalId is not null ? o.ExternalId==item.ExternalId :
                        o.ExternalId is null && (charger && o.Charger || o.WorldObjectId==item.WorldObjectId ||
                            item.FactoryId!=0&&item.FactoryId==o.FactoryId || CubeGeometry.IsCube(item.Type)&&
                            o.Type==item.Type.ToString()&&(item.FactoryId==0||o.FactoryId==0)))) continue;
                    var point = layer.ToCurrent!.Value.Apply(item.Pose);
                    if (Math.Abs(point.XMm - pose.XMm) <= radiusMm && Math.Abs(point.YMm - pose.YMm) <= radiusMm)
                        objects.Add(new(item.WorldObjectId, item.Type.ToString(), point.XMm, point.YMm, charger, null, MemoryOnly:true,Label:item.Label,Source:item.Source,Confidence:item.Confidence,ExternalId:item.ExternalId,FactoryId:item.FactoryId));
                }
            }
        }

        byte[]? png = null;
        object? image = null;
        if (c2Image) (png, image) = RenderC2Map(pose, radiusMm, cells, objects, faces, rememberedHazards, roomMaps, chargerMemory,places,drift,looked);
        else if (render) png = RenderMap(pose, radiusMm, cells, objects);
        var metadata=BoundedMapMetadata(pose,radiusMm,limit,root,cells,rememberedHazards,roomMaps,chargerMemory,objects,image,true,Robot.Engine.Options.C2.MapImage?Coverage(pose,radiusMm,looked):null,freshMap);
        if (clearance is not null)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(metadata.GetRawText())!.AsObject();
            node["clearance"] = JsonSerializer.SerializeToNode(clearance, Json);
            node["bumps"] = JsonSerializer.SerializeToNode(bumps, Json);
            metadata = JsonSerializer.SerializeToElement(node, Json);
        }
        if(looked.Length>0)ScheduleFrontierOffer();
        return new(metadata, png);
    }

    private static float[] Bounds(SourceQuadBounds b) => [b.MinX, b.MinY, b.MaxX, b.MaxY];

    private static double DistanceSquared(SourceQuadBounds bounds, WorldPose pose)
    {
        double dx = pose.XMm - Math.Clamp(pose.XMm, bounds.MinX, bounds.MaxX);
        double dy = pose.YMm - Math.Clamp(pose.YMm, bounds.MinY, bounds.MaxY);
        return dx * dx + dy * dy;
    }

    private static double[] RelativeBounds(SourceQuadBounds b, WorldPose pose)
    {
        var (sin, cos) = Math.SinCos(pose.HeadingRad);
        double x = (b.MinX + (double)b.MaxX) / 2 - pose.XMm;
        double y = (b.MinY + (double)b.MaxY) / 2 - pose.YMm;
        double halfX = (b.MaxX - (double)b.MinX) / 2, halfY = (b.MaxY - (double)b.MinY) / 2;
        double centerX = x * cos + y * sin, centerY = -x * sin + y * cos;
        double extentX = halfX * Math.Abs(cos) + halfY * Math.Abs(sin);
        double extentY = halfX * Math.Abs(sin) + halfY * Math.Abs(cos);
        return [Math.Round(centerX - extentX, 2), Math.Round(centerY - extentY, 2),
            Math.Round(centerX + extentX, 2), Math.Round(centerY + extentY, 2)];
    }

    private static byte[] RenderMap(WorldPose pose, double radiusMm, MemoryMapCell[] cells, List<MapObject> objects)
    {
        const int size = 192;
        var rgb = new byte[size * size * 3];
        Array.Fill(rgb, (byte)29);
        double scale = size / (radiusMm * 2);
        int X(double x) => (int)Math.Floor((x - pose.XMm) * scale + size / 2);
        int Y(double y) => size - 1 - (int)Math.Floor((y - pose.YMm) * scale + size / 2);
        void Pixel(int x, int y, uint color)
        {
            if ((uint)x >= size || (uint)y >= size) return;
            int p = (y * size + x) * 3;
            rgb[p] = (byte)(color >> 16);
            rgb[p + 1] = (byte)(color >> 8);
            rgb[p + 2] = (byte)color;
        }

        foreach (var cell in cells)
        {
            uint color = cell.Type switch
            {
                MemoryMapContentType.Unknown => 0x303741,
                MemoryMapContentType.ClearOfObstacle or MemoryMapContentType.ClearOfCliff or
                    MemoryMapContentType.ObstacleChargerRemoved => 0x5C6874,
                MemoryMapContentType.Cliff => 0xF16B5C,
                MemoryMapContentType.ObstacleCharger => 0x4EB5D0,
                MemoryMapContentType.InterestingEdge or MemoryMapContentType.NotInterestingEdge => 0xF0C467,
                _ => 0xA88BDD,
            };
            for (int y = Math.Max(0, Y(cell.Bounds.MaxY)); y <= Math.Min(size - 1, Y(cell.Bounds.MinY)); y++)
                for (int x = Math.Max(0, X(cell.Bounds.MinX)); x <= Math.Min(size - 1, X(cell.Bounds.MaxX)); x++)
                    Pixel(x, y, color);
        }

        foreach (var item in objects)
            for (int dy = -3; dy <= 3; dy++)
                for (int dx = -3; dx <= 3; dx++)
                    Pixel(X(item.XMm) + dx, Y(item.YMm) + dy, item.Charger ? 0x56E8FFu : 0xF4E4FFu);

        int cx = X(pose.XMm), cy = Y(pose.YMm);
        for (int dy = -3; dy <= 3; dy++)
            for (int dx = -3; dx <= 3; dx++)
                Pixel(cx + dx, cy + dy, 0xFFFFFF);
        var (sin, cos) = Math.SinCos(pose.HeadingRad);
        for (int i = 1; i <= 11; i++) Pixel(cx + (int)Math.Round(i * cos), cy - (int)Math.Round(i * sin), 0xFFFFFF);

        using var output = new MemoryStream();
        new ImageWriter().WritePng(rgb, size, size, ColorComponents.RedGreenBlue, output);
        return output.ToArray();
    }
}
