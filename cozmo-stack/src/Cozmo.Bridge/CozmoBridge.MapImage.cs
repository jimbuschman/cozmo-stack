using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Robot.Vision;
using StbImageWriteSharp;

namespace Cozmo.Bridge;

// C2:map-image (operator 2026-11-26: mapping is a main improvement area). Host-only drawing for the LLM,
// not engine behaviour: it draws only state get_map has already read (the native memory map cells of
// MapComponent::GetCurrentMemoryMapHelper 0x0067EA5C..0x0067EA88, located objects, the face world, and the
// C2 charger/room/hazard memories). Nothing is measured, stored or sent to the robot. With the switch off,
// get_map's render keeps the original 192 x 192 drawing (RenderMap).
public sealed partial class CozmoBridge
{
    private sealed record MapFace(int FaceId, string? Name, double XMm, double YMm, uint LastObservedTimestamp);

    private const int C2MapSize = 384, C2PanelSize = 128, C2MaxPanels = C2MapSize / C2PanelSize;
    private const uint C2Background = 0x1D1D1D, C2StripBackground = 0x16191E;
    private const uint C2RobotColor = 0xFFFFFF, C2CubeColor = 0xF4E4FF, C2ChargerColor = 0x56E8FF, C2FaceColor = 0xFFA640;
    private const uint C2HazardFill = 0xB0302A, C2HazardEdge = 0xFF4D3D, C2XAxis = 0xFF5A5A, C2YAxis = 0x5AFF7A, C2Label = 0xC8CCD2;
    private const uint C2PlaceColor=0x73FFB0, C2LookedColor=0x26D4BB;
    private const double C2FadedAlpha = 0.45;

    private static uint RegionColor(MemoryMapContentType type) => type switch
    {
        MemoryMapContentType.Unknown => 0x303741,
        MemoryMapContentType.ClearOfObstacle or MemoryMapContentType.ClearOfCliff or
            MemoryMapContentType.ObstacleChargerRemoved => 0x5C6874,
        MemoryMapContentType.Cliff => 0xF16B5C,
        MemoryMapContentType.ObstacleCharger => 0x4EB5D0,
        MemoryMapContentType.InterestingEdge or MemoryMapContentType.NotInterestingEdge => 0xF0C467,
        _ => 0xA88BDD,
    };

    private (byte[] Png, object Info) RenderC2Map(WorldPose pose, double radiusMm, MemoryMapCell[] cells, List<MapObject> objects,
        List<MapFace> faces, MappedHazard[]? hazards, RoomLayer[]? rooms, C2ChargerEstimate? charger,MappedPlace[]? places,DriftObservation? drift,LookedLayer[] looked)
    {
        // Layers whose transform to the current map is unknown cannot be placed in it. Each is drawn faded
        // in its own panel, in its own coordinates, and reported with offsetUnknown.
        var detached = new Dictionary<RoomOrigin, (List<RoomLandmark> Landmarks, List<MappedHazard> Hazards, C2ChargerEstimate? Charger,List<RoomPlace> Places,List<LookedCell> Looked)>();
        (List<RoomLandmark>, List<MappedHazard>, C2ChargerEstimate?,List<RoomPlace>,List<LookedCell>) Entry(RoomOrigin key) =>
            detached.TryGetValue(key, out var entry) ? entry : detached[key] = (new List<RoomLandmark>(), new List<MappedHazard>(), null,new List<RoomPlace>(),new List<LookedCell>());
        foreach (var layer in rooms ?? [])
            if (!layer.Anchored && layer.Landmarks.Length > 0) Entry(layer.Origin).Item1.AddRange(layer.Landmarks);
        foreach (var hazard in hazards ?? [])
            if (hazard.CurrentPolygon is null && hazard.LocalPolygon.Length > 1) Entry(hazard.Origin).Item2.Add(hazard);
        if (charger is { Anchored: false })
        {
            var key = new RoomOrigin(charger.OwnerEpoch, charger.OriginId);
            var entry = Entry(key);
            detached[key] = (entry.Item1, entry.Item2, charger,entry.Item4,entry.Item5);
        }
        foreach(var place in places??[])if(!place.Anchored)Entry(place.Origin).Item4.Add(place.Place);
        foreach(var layer in looked)if(!layer.Anchored)Entry(layer.Origin).Item5.AddRange(layer.Local);
        var panels = detached.OrderByDescending(p => p.Value.Landmarks.Count + p.Value.Hazards.Count + p.Value.Places.Count + (p.Value.Looked.Count>0?1:0) + (p.Value.Charger is null ? 0 : 1))
            .ThenBy(p => p.Key.Id).ToArray();
        var shown = panels.Take(C2MaxPanels).ToArray();

        int height = C2MapSize + (shown.Length > 0 ? C2PanelSize : 0);
        var canvas = new MapCanvas(C2MapSize, height, C2Background);
        double mmPerPixel = radiusMm * 2 / C2MapSize;
        double scale = 1 / mmPerPixel;
        double PX(double x) => (x - pose.XMm) * scale + C2MapSize / 2.0;
        double PY(double y) => C2MapSize / 2.0 - (y - pose.YMm) * scale;

        foreach (var cell in cells)
            canvas.FillRect((int)Math.Floor(PX(cell.Bounds.MinX)), (int)Math.Floor(PY(cell.Bounds.MaxY)),
                (int)Math.Ceiling(PX(cell.Bounds.MaxX)) - 1, (int)Math.Ceiling(PY(cell.Bounds.MinY)) - 1,
                RegionColor(cell.Type), 1, 0, 0, C2MapSize - 1, C2MapSize - 1);

        // Geometric looked shade is below native hazard/object marks.
        foreach(var cell in CurrentLooked(looked))
        {
            double x=cell.X*C2RoomMap.LookedCellMm,y=cell.Y*C2RoomMap.LookedCellMm,step=C2RoomMap.LookedCellMm;
            canvas.FillRect((int)Math.Floor(PX(x)),(int)Math.Floor(PY(y+step)),
                (int)Math.Ceiling(PX(x+step))-1,(int)Math.Ceiling(PY(y))-1,C2LookedColor,.25,0,0,C2MapSize-1,C2MapSize-1);
        }

        int anchoredHazards = 0;
        foreach (var hazard in hazards ?? [])
        {
            if (hazard.CurrentPolygon is not { Length: > 1 } polygon) continue;
            anchoredHazards++;
            var points = polygon.Select(p => (PX(p.X), PY(p.Y))).ToArray();
            canvas.FillPolygon(points, C2HazardFill, hazard.PlanningEligible ? 0.6 : 0.18, C2MapSize);
            canvas.Outline(points, C2HazardEdge, !hazard.PlanningEligible ? .25 : hazard.LowConfidence ? .6 : 1, C2MapSize);
        }

        // World origin, when it is in view.
        double ox = PX(0), oy = PY(0);
        if (ox is >= 0 and < C2MapSize && oy is >= 0 and < C2MapSize)
        {
            canvas.Line(ox - 5, oy, ox + 5, oy, C2Label, 1, C2MapSize);
            canvas.Line(ox, oy - 5, ox, oy + 5, C2Label, 1, C2MapSize);
        }

        foreach (var item in objects)
        {
            double half = Math.Max(3, (item.Label is not null ? Math.Max(item.WidthMm??44,item.DepthMm??44)/2 : item.Charger ? 40 : 22) * scale);
            uint color = item.Label is not null?0xD49EFF:item.Charger ? C2ChargerColor : C2CubeColor;
            double x = PX(item.XMm), y = PY(item.YMm);
            if (item.MemoryOnly) canvas.Outline([(x - half, y - half), (x + half, y - half), (x + half, y + half), (x - half, y + half)], color, 1, C2MapSize, width: 2);
            else canvas.FillRect((int)Math.Round(x - half), (int)Math.Round(y - half), (int)Math.Round(x + half), (int)Math.Round(y + half), color, 1, 0, 0, C2MapSize - 1, C2MapSize - 1);
            if(item.Label is {} customLabel)canvas.Text(customLabel.ToUpperInvariant(),(int)x+4,(int)y+4,color,C2MapSize);
        }

        foreach (var face in faces)
            canvas.Disc(PX(face.XMm), PY(face.YMm), 5, C2FaceColor, 1, C2MapSize);

        // Diagnostic trail since last anchor, corrected by an explicit C2 hint.
        // It is not collision geometry or a verified route.
        var trail=drift is { } d && d.OriginId==pose.OriginId?d.Trail:Array.Empty<RoomPose>();
        for(int i=1;i<trail.Length;i++)
        {
            var a=trail[i-1];var b=trail[i];
            if(Math.Abs(a.XMm-pose.XMm)<=radiusMm&&Math.Abs(a.YMm-pose.YMm)<=radiusMm&&Math.Abs(b.XMm-pose.XMm)<=radiusMm&&Math.Abs(b.YMm-pose.YMm)<=radiusMm)
                canvas.Line(PX(a.XMm),PY(a.YMm),PX(b.XMm),PY(b.YMm),0xC0D0E0,.75,C2MapSize);
        }
        double cx = PX(pose.XMm), cy = PY(pose.YMm);
        var (sin, cos) = Math.SinCos(pose.HeadingRad);
        canvas.Disc(cx, cy, 6, C2RobotColor, 1, C2MapSize);
        canvas.Line(cx, cy, cx + 20 * cos, cy - 20 * sin, C2RobotColor, 1, C2MapSize, width: 2);

        var drawnPlaces=new List<object>();
        foreach(var place in places??[])
        {
            if(place.CurrentPose is not { } p)continue;
            double x=PX(p.XMm),y=PY(p.YMm);
            if(x<0||y<0||x>=C2MapSize||y>=C2MapSize)continue;
            if(place.Place.KeepOut && place.Place.KeepOutRadiusMm is double radius)
            {
                var points=new C2KeepOutZone(place.Place.PlaceId,place.Place.Name,new Vec2(p.XMm,p.YMm),radius).Polygon()
                    .Select(q=>(PX(q.X),PY(q.Y))).ToArray();
                canvas.FillPolygon(points,C2HazardFill,place.KeepOutActive ? .35 : .12,C2MapSize);
                canvas.Outline(points,C2HazardEdge,place.KeepOutActive?1:.25,C2MapSize);
            }
            DrawPlaceLabel(canvas,place.Place.Name,x,y,1,0,0,C2MapSize-1,C2MapSize-1);
            drawnPlaces.Add(new {place.Place.Name,place.Origin,xMm=p.XMm,yMm=p.YMm,place.Place.KeepOut,place.Place.KeepOutRadiusMm,place.KeepOutActive});
        }
        // World axes (+X right, +Y up), bottom left.
        const int axisX = 14, axisY = C2MapSize - 14, axisLength = 30;
        canvas.Line(axisX, axisY, axisX + axisLength, axisY, C2XAxis, 1, C2MapSize, width: 2);
        canvas.Line(axisX + axisLength, axisY, axisX + axisLength - 5, axisY - 4, C2XAxis, 1, C2MapSize, width: 2);
        canvas.Line(axisX + axisLength, axisY, axisX + axisLength - 5, axisY + 4, C2XAxis, 1, C2MapSize, width: 2);
        canvas.Text("X", axisX + axisLength + 4, axisY - 5, C2XAxis, C2MapSize);
        canvas.Line(axisX, axisY, axisX, axisY - axisLength, C2YAxis, 1, C2MapSize, width: 2);
        canvas.Line(axisX, axisY - axisLength, axisX - 4, axisY - axisLength + 5, C2YAxis, 1, C2MapSize, width: 2);
        canvas.Line(axisX, axisY - axisLength, axisX + 4, axisY - axisLength + 5, C2YAxis, 1, C2MapSize, width: 2);
        canvas.Text("Y", axisX - 3, axisY - axisLength - 14, C2YAxis, C2MapSize);

        // Scale bar, bottom right.
        double scaleBarMm = ScaleBarLength(mmPerPixel);
        int barPixels = (int)Math.Round(scaleBarMm * scale);
        int barRight = C2MapSize - 12, barLeft = barRight - barPixels, barY = C2MapSize - 12;
        canvas.FillRect(barLeft, barY - 1, barRight, barY + 1, C2Label, 1, 0, 0, C2MapSize - 1, C2MapSize - 1);
        canvas.FillRect(barLeft, barY - 5, barLeft + 1, barY + 5, C2Label, 1, 0, 0, C2MapSize - 1, C2MapSize - 1);
        canvas.FillRect(barRight - 1, barY - 5, barRight, barY + 5, C2Label, 1, 0, 0, C2MapSize - 1, C2MapSize - 1);
        string label = $"{scaleBarMm:0}MM";
        canvas.Text(label, barRight - MapCanvas.TextWidth(label), barY - 18, C2Label, C2MapSize);

        var panelInfo = new List<object>();
        if (shown.Length > 0)
        {
            canvas.FillRect(0, C2MapSize, C2MapSize - 1, height - 1, C2StripBackground, 1, 0, 0, C2MapSize - 1, height - 1);
            for (int i = 0; i < shown.Length; i++)
                panelInfo.Add(DrawDetachedPanel(canvas, i * C2PanelSize, C2MapSize, shown[i].Key, shown[i].Value));
        }

        using var output = new MemoryStream();
        new ImageWriter().WritePng(canvas.Rgb, canvas.Width, canvas.Height, ColorComponents.RedGreenBlue, output);
        Robot.Engine.EmitStackLog($"{CozmoC2Settings.MapImageName}: rendered {canvas.Width}x{canvas.Height} map, {objects.Count} objects, " +
            $"{faces.Count} faces, {anchoredHazards} remembered hazards, {shown.Length} unanchored layers drawn faded" +
            (panels.Length > shown.Length ? $" ({panels.Length - shown.Length} not drawn)" : ""));

        var info = new
        {
            extension = CozmoC2Settings.MapImageName,
            widthPx = canvas.Width,
            heightPx = canvas.Height,
            map = new
            {
                xPx = 0, yPx = 0, sizePx = C2MapSize, mmPerPixel,
                centerWorldMm = new[] { pose.XMm, pose.YMm },
                axes = "world-aligned: +X right, +Y up; arrows bottom left; grey cross is the world origin when in view",
            },
            scaleBarMm,
            legend = new
            {
                robot = "white disc; the line points along his heading",
                charger = "cyan square; outline only = remembered, not currently located",
                cube = "lavender square; outline only = remembered, not currently located",
                face = "orange disc",
                rememberedHazard = "red polygon (C2:map-obstacle-memory); faded = display-only, not a planning obstacle",
                place = "mint marker and uppercase label (C2:map-places); faded in detached maps",
                looked = "teal shade: geometric delivered-camera floor footprint (25 mm cells, 500 mm range); not verified safe or unobstructed",
                driftTrail = "pale line since last anchor, corrected by explicit hints; not a verified route",
                regions = "cells use the get_map colours: grey clear, dark grey unknown, red cliff, blue charger, yellow edge, purple other obstacle",
                unanchored = "faded panels below the map: layers whose offset from the current map is unknown, each in its own coordinates (+X right, +Y up)",
            },
            places = drawnPlaces,
            driftTrailSamples=trail.Length,
            faces = faces.Select(f => new { f.FaceId, f.Name, f.XMm, f.YMm, f.LastObservedTimestamp }),
            unanchoredLayers = panelInfo,
            unanchoredLayersNotDrawn = panels.Length - shown.Length,
        };
        return (output.ToArray(), info);
    }

    private static object DrawDetachedPanel(MapCanvas canvas, int left, int top, RoomOrigin origin,
        (List<RoomLandmark> Landmarks, List<MappedHazard> Hazards, C2ChargerEstimate? Charger,List<RoomPlace> Places,List<LookedCell> Looked) layer)
    {
        var points = layer.Landmarks.Select(l => (l.Pose.XMm, l.Pose.YMm))
            .Concat(layer.Hazards.SelectMany(h => h.LocalPolygon.Select(p => (p.X, p.Y))))
            .Concat(layer.Places.Select(p=>(p.Pose.XMm,p.Pose.YMm)))
            .Concat(layer.Looked.Select(c=>(c.Center.X,c.Center.Y)))
            .Concat(layer.Charger is { } c ? [(c.XMm, c.YMm)] : Array.Empty<(double, double)>()).ToArray();
        double minX = points.Min(p => p.Item1), maxX = points.Max(p => p.Item1);
        double minY = points.Min(p => p.Item2), maxY = points.Max(p => p.Item2);
        double span = Math.Max(300, Math.Max(maxX - minX, maxY - minY) * 1.2);
        double mmPerPixel = span / (C2PanelSize - 16);
        double midX = (minX + maxX) / 2, midY = (minY + maxY) / 2;
        double PX(double x) => left + C2PanelSize / 2.0 + (x - midX) / mmPerPixel;
        double PY(double y) => top + C2PanelSize / 2.0 - (y - midY) / mmPerPixel;
        int right = left + C2PanelSize - 1, bottom = top + C2PanelSize - 1;

        foreach(var cell in layer.Looked)
        {
            double x=cell.X*C2RoomMap.LookedCellMm,y=cell.Y*C2RoomMap.LookedCellMm,step=C2RoomMap.LookedCellMm;
            canvas.FillRect((int)Math.Floor(PX(x)),(int)Math.Floor(PY(y+step)),
                (int)Math.Ceiling(PX(x+step))-1,(int)Math.Ceiling(PY(y))-1,C2LookedColor,.25*C2FadedAlpha,left,top,right,bottom);
        }
        foreach (var hazard in layer.Hazards)
        {
            var polygon = hazard.LocalPolygon.Select(p => (PX(p.X), PY(p.Y))).ToArray();
            canvas.FillPolygon(polygon, C2HazardFill, 0.6 * C2FadedAlpha, canvas.Width, left, top, right, bottom);
            canvas.Outline(polygon, C2HazardEdge, C2FadedAlpha, canvas.Width, left, top, right, bottom);
        }
        foreach (var item in layer.Landmarks)
        {
            bool isCharger = item.Type == ObjectType.Charger_Basic;
            double half = Math.Max(3, (isCharger ? 40 : 22) / mmPerPixel), x = PX(item.Pose.XMm), y = PY(item.Pose.YMm);
            canvas.Outline([(x - half, y - half), (x + half, y - half), (x + half, y + half), (x - half, y + half)],
                isCharger ? C2ChargerColor : item.ExternalId is not null?0xD49EFF:C2CubeColor, C2FadedAlpha, canvas.Width, left, top, right, bottom, width: 2);
        }
        if (layer.Charger is { } estimate)
        {
            double half = Math.Max(3, 40 / mmPerPixel), x = PX(estimate.XMm), y = PY(estimate.YMm);
            canvas.Outline([(x - half, y - half), (x + half, y - half), (x + half, y + half), (x - half, y + half)],
                C2ChargerColor, C2FadedAlpha, canvas.Width, left, top, right, bottom, width: 2);
        }
        foreach(var place in layer.Places)
            DrawPlaceLabel(canvas,place.Name,PX(place.Pose.XMm),PY(place.Pose.YMm),C2FadedAlpha,left,top,right,bottom);
        for (int i = 0; i < C2PanelSize; i += 6)
        {
            canvas.FillRect(left + i, top, left + i + 2, top, C2Label, C2FadedAlpha, left, top, right, bottom);
            canvas.FillRect(left + i, bottom, left + i + 2, bottom, C2Label, C2FadedAlpha, left, top, right, bottom);
            canvas.FillRect(left, top + i, left, top + i + 2, C2Label, C2FadedAlpha, left, top, right, bottom);
            canvas.FillRect(right, top + i, right, top + i + 2, C2Label, C2FadedAlpha, left, top, right, bottom);
        }
        canvas.Text("?" + origin.Id, left + 4, top + 4, C2Label, canvas.Width);
        return new
        {
            originId = origin.Id,
            archived = origin.ArchiveId != Guid.Empty,
            offsetUnknown = true,
            xPx = left, yPx = top, sizePx = C2PanelSize, mmPerPixel,
            centerLocalMm = new[] { midX, midY },
            landmarks = layer.Landmarks.Count,
            hazards = layer.Hazards.Count,
            chargerEstimate = layer.Charger is not null,
            places=layer.Places.Count,
            lookedCells=layer.Looked.Count,
        };
    }

    private static void DrawPlaceLabel(MapCanvas canvas,string name,double x,double y,double alpha,int left,int top,int right,int bottom)
    {
        int ix=(int)Math.Round(x),iy=(int)Math.Round(y);
        canvas.FillRect(ix-2,iy-2,ix+2,iy+2,C2PlaceColor,alpha,left,top,right,bottom);
        int capacity=(right-left+1)/8;
        string label=name.ToUpperInvariant();
        if(label.Length>capacity)label=label[..Math.Max(1,capacity-1)]+"~";
        int width=MapCanvas.TextWidth(label);
        int lx=Math.Clamp(ix+5,left,Math.Max(left,right-width+1)),ly=Math.Clamp(iy-13,top,Math.Max(top,bottom-9));
        canvas.FillRect(lx,ly,lx+width-1,ly+9,C2Background,alpha,left,top,right,bottom);
        canvas.PlaceText(label,lx,ly,C2PlaceColor,alpha,left,top,right,bottom);
    }

    private static double ScaleBarLength(double mmPerPixel)
    {
        double limit = C2MapSize * 0.3 * mmPerPixel;
        double[] lengths = [10, 20, 25, 50, 100, 200, 250, 500, 1000];
        return lengths.LastOrDefault(l => l <= limit, lengths[0]);
    }

    /// <summary>A small RGB raster with alpha blending, used only by the C2 map image.</summary>
    private sealed class MapCanvas
    {
        internal readonly int Width, Height;
        internal readonly byte[] Rgb;

        internal MapCanvas(int width, int height, uint background)
        {
            Width = width; Height = height;
            Rgb = new byte[width * height * 3];
            for (int i = 0; i < width * height; i++)
            {
                Rgb[i * 3] = (byte)(background >> 16); Rgb[i * 3 + 1] = (byte)(background >> 8); Rgb[i * 3 + 2] = (byte)background;
            }
        }

        private void Pixel(int x, int y, uint color, double alpha, int minX, int minY, int maxX, int maxY)
        {
            if (x < minX || y < minY || x > maxX || y > maxY || (uint)x >= Width || (uint)y >= Height) return;
            int p = (y * Width + x) * 3;
            Blend(p, (byte)(color >> 16), alpha); Blend(p + 1, (byte)(color >> 8), alpha); Blend(p + 2, (byte)color, alpha);
        }

        private void Blend(int index, byte value, double alpha) =>
            Rgb[index] = alpha >= 1 ? value : (byte)Math.Round(Rgb[index] + (value - Rgb[index]) * alpha);

        internal void FillRect(int x0, int y0, int x1, int y1, uint color, double alpha, int minX, int minY, int maxX, int maxY)
        {
            for (int y = Math.Max(y0, minY); y <= Math.Min(y1, maxY); y++)
                for (int x = Math.Max(x0, minX); x <= Math.Min(x1, maxX); x++)
                    Pixel(x, y, color, alpha, minX, minY, maxX, maxY);
        }

        internal void Line(double x0, double y0, double x1, double y1, uint color, double alpha, int clipSize, int width = 1) =>
            Line(x0, y0, x1, y1, color, alpha, 0, 0, Width - 1, clipSize - 1, width);

        private void Line(double x0, double y0, double x1, double y1, uint color, double alpha, int minX, int minY, int maxX, int maxY, int width)
        {
            int steps = (int)Math.Ceiling(Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0)));
            var drawn = new HashSet<(int, int)>();
            for (int i = 0; i <= steps; i++)
            {
                double t = steps == 0 ? 0 : (double)i / steps;
                int x = (int)Math.Round(x0 + (x1 - x0) * t), y = (int)Math.Round(y0 + (y1 - y0) * t);
                for (int dy = 0; dy < width; dy++)
                    for (int dx = 0; dx < width; dx++)
                        if (drawn.Add((x + dx, y + dy))) Pixel(x + dx, y + dy, color, alpha, minX, minY, maxX, maxY);
            }
        }

        internal void Outline((double X, double Y)[] points, uint color, double alpha, int clipSize, int width = 1) =>
            Outline(points, color, alpha, clipSize, 0, 0, Width - 1, clipSize - 1, width);

        internal void Outline((double X, double Y)[] points, uint color, double alpha, int clipSize, int minX, int minY, int maxX, int maxY, int width = 1)
        {
            for (int i = 0; i < points.Length; i++)
            {
                var a = points[i]; var b = points[(i + 1) % points.Length];
                Line(a.X, a.Y, b.X, b.Y, color, alpha, minX, minY, maxX, maxY, width);
            }
        }

        internal void FillPolygon((double X, double Y)[] points, uint color, double alpha, int clipSize) =>
            FillPolygon(points, color, alpha, clipSize, 0, 0, Width - 1, clipSize - 1);

        internal void FillPolygon((double X, double Y)[] points, uint color, double alpha, int clipSize, int minX, int minY, int maxX, int maxY)
        {
            if (points.Length < 3) return;
            int y0 = Math.Max(minY, (int)Math.Floor(points.Min(p => p.Y))), y1 = Math.Min(maxY, (int)Math.Ceiling(points.Max(p => p.Y)));
            int x0 = Math.Max(minX, (int)Math.Floor(points.Min(p => p.X))), x1 = Math.Min(maxX, (int)Math.Ceiling(points.Max(p => p.X)));
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    if (Inside(points, x + 0.5, y + 0.5)) Pixel(x, y, color, alpha, minX, minY, maxX, maxY);
        }

        private static bool Inside((double X, double Y)[] polygon, double x, double y)
        {
            bool inside = false;
            for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
                if ((polygon[i].Y > y) != (polygon[j].Y > y) &&
                    x < (polygon[j].X - polygon[i].X) * (y - polygon[i].Y) / (polygon[j].Y - polygon[i].Y) + polygon[i].X)
                    inside = !inside;
            return inside;
        }

        internal void Disc(double cx, double cy, double radius, uint color, double alpha, int clipSize)
        {
            for (int y = (int)Math.Floor(cy - radius); y <= (int)Math.Ceiling(cy + radius); y++)
                for (int x = (int)Math.Floor(cx - radius); x <= (int)Math.Ceiling(cx + radius); x++)
                    if ((x + 0.5 - cx) * (x + 0.5 - cx) + (y + 0.5 - cy) * (y + 0.5 - cy) <= radius * radius)
                        Pixel(x, y, color, alpha, 0, 0, Width - 1, clipSize - 1);
        }

        // 3 x 5 glyphs, drawn at 2x.
        private static readonly Dictionary<char, string> Glyphs = new()
        {
            ['0'] = "111101101101111", ['1'] = "010110010010111", ['2'] = "111001111100111", ['3'] = "111001111001111",
            ['4'] = "101101111001001", ['5'] = "111100111001111", ['6'] = "111100111101111", ['7'] = "111001001001001",
            ['8'] = "111101111101111", ['9'] = "111101111001111", ['M'] = "101111111101101", ['X'] = "101101010101101",
            ['Y'] = "101101010010010", ['?'] = "111001011000010",
            ['A']="010101111101101",['B']="110101110101110",['C']="111100100100111",['D']="110101101101110",
            ['E']="111100110100111",['F']="111100110100100",['G']="111100101101111",['H']="101101111101101",
            ['I']="111010010010111",['J']="001001001101111",['K']="101101110101101",['L']="100100100100111",
            ['N']="101111111111101",['O']="111101101101111",['P']="110101110100100",['Q']="111101101111001",
            ['R']="110101110101101",['S']="111100111001111",['T']="111010010010010",['U']="101101101101111",
            ['V']="101101101101010",['W']="101101111111101",['Z']="111001010100111",['-']="000000111000000",
            ['_']="000000000000111",['~']="000011110000000",[' ']="000000000000000",
        };
        internal static int TextWidth(string text) => text.Length * 8 - 2;

        internal void PlaceText(string text,int left,int top,uint color,double alpha,int minX,int minY,int maxX,int maxY)
        {
            for(int c=0;c<text.Length;c++)
            {
                string glyph=Glyphs.GetValueOrDefault(text[c],Glyphs['?']);
                for(int row=0;row<5;row++)for(int col=0;col<3;col++)
                    if(glyph[row*3+col]=='1')FillRect(left+c*8+col*2,top+row*2,left+c*8+col*2+1,top+row*2+1,color,alpha,minX,minY,maxX,maxY);
            }
        }

        internal void Text(string text, int left, int top, uint color, int clipSize)
        {
            for (int c = 0; c < text.Length; c++)
            {
                if (!Glyphs.TryGetValue(text[c], out var glyph)) continue;
                for (int row = 0; row < 5; row++)
                    for (int col = 0; col < 3; col++)
                        if (glyph[row * 3 + col] == '1')
                            FillRect(left + c * 8 + col * 2, top + row * 2, left + c * 8 + col * 2 + 1, top + row * 2 + 1,
                                color, 1, 0, 0, Width - 1, Height - 1);
            }
        }
    }
}
