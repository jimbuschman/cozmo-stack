namespace Cozmo.Robot.Vision;

// C2 host policy. The source Quality path (0x006B2D4C..0x006B30FC)
// meters a weighted median in the current detection vector, whole image if
// empty. It runs mode 7 every 15 processed images (shipped vision_config.json).
// Preserve its schedule, quality result, manual disable, and parameter limits.
// A darker still-image subject is allowed a bounded increase instead of a
// whole-frame brightness reduction. No claim is made beyond the reported
// sensor exposure/gain ceiling (session 13 already reaches both limits).
internal static class C2ExposureMarkers
{
    internal const int SubjectTarget=90, SaturatedPixel=245;
    internal static ImageQualityProposal Adjust(GrayImage image,IReadOnlyList<ImageQualityRectangle> rectangles,
        ImageQualityProcessor processor,CameraSettings.QualityCameraState state,int modes,
        ImageQualityProposal native,bool stationary,Action<string>? log=null)
    {
        if(!stationary || processor.Pipeline is not ExposurePipeline {Configured:true} pipeline)return native;
        var regions=rectangles.Count==0
            ? new[]{new ImageQualityRectangle(image.Width/4,image.Height/4,image.Width/2,image.Height/2)}
            : rectangles;
        uint darkest=256;bool usable=false;
        foreach(var region in regions)
        {
            var r=NativeQualityRectangles.Intersect(region,image.Width,image.Height);
            if(r.Width<4 || r.Height<4)continue;
            var hist=new ImageBrightnessHistogram();
            int saturated=0;
            for(int y=r.Y;y<r.Y+r.Height;y+=2)
                for(int x=r.X;x<r.X+r.Width;x+=2)
                {
                    byte pixel=image[x,y];hist.Bins[pixel]++;hist.Total++;
                    if(pixel>=SaturatedPixel)saturated++;
                }
            if(hist.Total==0 || saturated*5>=hist.Total)continue; // avoid blowing out an already clipped subject
            usable=true;darkest=Math.Min(darkest,hist.Percentile(.25f));
        }
        if(!usable || darkest>=SubjectTarget)return native;
        float factor=Math.Min(1+pipeline.MaxChange,SubjectTarget/(float)Math.Max(1u,darkest));
        // Native proposal (0x006B2F5A..0x006B30FC) owns gain-first brightening,
        // exposure bounds, and the mode-14 quantization. Keep its quality byte.
        var adjusted=processor.Propose(factor,state,modes,pipeline.ComputePercentile) with { Quality=native.Quality };
        if(adjusted.Exposure*adjusted.Gain<=native.Exposure*native.Gain)return native;
        log?.Invoke(FormattableString.Invariant($"subject p25={darkest} target={SubjectTarget}, regions={rectangles.Count}, native={native.Exposure}ms/{native.Gain:F3}, C2={adjusted.Exposure}ms/{adjusted.Gain:F3}"));
        return adjusted;
    }
}

/// <summary>Host C2 policy, not native behaviour. One proposal per native mode-7
/// update; uses native max-change and Propose (0x006B2F5A..0x006B30FC).</summary>
internal sealed class C2ExposureCycle
{
    internal const uint HoldMs=2000;
    private static readonly byte[] Targets=[115,70,160,90,135]; // shipped 115 plus approved C2 sweep
    private int _next;
    private uint? _lastDetection;
    private bool? _docking;

    internal void Observe(uint timestamp,bool detected,bool docking)
    {
        if(_docking!=docking){_lastDetection=null;_next=0;_docking=docking;}
        if(detected){_lastDetection=timestamp;_next=0;}
    }

    internal ImageQualityProposal Adjust(uint timestamp,GrayImage image,IReadOnlyList<ImageQualityRectangle> regions,
        ImageQualityProcessor processor,CameraSettings.QualityCameraState state,int modes,ImageQualityProposal native,
        bool eligible,bool docking,Action<string>? log=null)
    {
        Observe(timestamp,regions.Count>0,docking);
        if(processor.Pipeline is not ExposurePipeline {Configured:true} pipeline)return native;
        if(regions.Count!=0)
        {
            // Preserve the native quality report; when docking the host proposal
            // uses marker regions only (no face/pet contribution).
            var proposal=native;
            if(processor.TryCheck(image,regions,state,modes,out var status,out var markerProposal) && status==0)
                proposal=markerProposal with {Quality=native.Quality};
            return C2ExposureMarkers.Adjust(image,regions,processor,state,modes,proposal,eligible,log);
        }
        if(_lastDetection is uint last && unchecked(timestamp-last)<HoldMs)
        {
            log?.Invoke($"hold exposure: detection last seen {unchecked(timestamp-last)}ms ago");
            return native with {Exposure=state.Exposure,Gain=state.Gain};
        }
        if(!eligible)return native;
        // No detection: whole-frame native histogram, with a host-selected target.
        // The low targets must be allowed to darken the image, not overridden by p25.
        var histogram=new ImageBrightnessHistogram();
        histogram.Fill(BrightnessImage.From(image),pipeline.SubSample);
        if(histogram.Total==0)return native;
        var target=Targets[_next];_next=(_next+1)%Targets.Length;
        uint median=histogram.Percentile(pipeline.MidPercentile);
        float factor=median==0?1+pipeline.MaxChange:Math.Clamp(target/(float)median,1-pipeline.MaxChange,1+pipeline.MaxChange);
        var result=processor.Propose(factor,state,modes,histogram.Percentile) with {Quality=native.Quality};
        log?.Invoke(FormattableString.Invariant($"cycle target={target} median={median}, exposure={result.Exposure}ms/{result.Gain:F3}"));
        return result;
    }
}

/// <summary>
/// Host policy for the trip home, not native behaviour (go-home S3, 2026-12-22). Once the staging look has found the
/// charger marker, exposure follows the marker's bright side until the mount ends. The native meter is a weighted
/// median over the detection: on a marker (half black) in a dark room it lands on dark pixels and climbs back to the
/// maximum while the marker is still being read (trip 1: 10, 18, 32, 58, 67 ms in 5 s, marker lost at 18-23 ms).
/// Decode rate by marker bright value (N7): 90-98% at 125-174, 0-23% above 225.
/// </summary>
internal static class C2MarkerHold
{
    // 10 trips, 2026-12-22 (trip 8): with Low 110, steps to 0.6/1.5 and 200 ms between them, it raised twice on a
    // bright side of 101-102 before the first change showed in a frame, lost the marker, then stepped down four times
    // the same way. Wider band (75-124 still decodes 60-71%), smaller steps, longer wait.
    internal const int Target=150, Low=90, High=200, Clipped=245;
    /// <summary>Least time between changes: the camera takes a new setting within a few frames.</summary>
    internal const uint StepMs=400;
    /// <summary>Gain the hold raises to before it lengthens the exposure again (the staging settings use 2.0).</summary>
    internal const float RaiseGain=2f;

    /// <summary>The next setting, or null to keep the current one. With no marker in the frame the setting is kept,
    /// unless part of the frame is clipped white (the lit marker up close): then it is turned down.</summary>
    internal static (int Exposure,float Gain)? Step(GrayImage image,IReadOnlyList<ImageQualityRectangle> markers,
        CameraSettings.QualityCameraState s,out string why)
    {
        float factor;
        var hist=new int[256];int total=0;
        foreach(var region in markers)
        {
            var r=NativeQualityRectangles.Intersect(region,image.Width,image.Height);
            if(r.Width<4 || r.Height<4)continue;
            for(int y=r.Y;y<r.Y+r.Height;y++)for(int x=r.X;x<r.X+r.Width;x++){hist[image[x,y]]++;total++;}
        }
        if(total>0)
        {
            int need=total-total/10,seen=0,bright=255;
            for(int v=0;v<256;v++){seen+=hist[v];if(seen>=need){bright=v;break;}}
            if(bright>=Low && bright<=High){why="";return null;}
            factor=bright>=Clipped?0.7f:Math.Clamp(Target/(float)Math.Max(1,bright),0.7f,1.25f);
            why=FormattableString.Invariant($"marker bright side {bright}");
        }
        else
        {
            int clipped=0,count=0;
            for(int y=0;y<image.Height;y+=2)for(int x=0;x<image.Width;x+=2){count++;if(image[x,y]>=Clipped)clipped++;}
            if(count==0 || clipped*200<count){why="";return null;} // under 0.5% clipped: keep the setting
            factor=0.75f;
            why=FormattableString.Invariant($"no marker, {clipped*100.0/count:F1}% of the frame clipped white");
        }
        int e=s.Exposure;float g=s.Gain;
        if(factor<1)
        {
            if(e>s.MinExposure)e=Math.Max(s.MinExposure,Math.Min(e-1,(int)MathF.Floor(e*factor+0.01f)));
            else g=Math.Max(s.MinGain,g*factor);
        }
        else
        {
            float ceiling=Math.Min(RaiseGain,s.MaxGain);
            if(g<ceiling)g=Math.Min(ceiling,g*factor);
            else e=Math.Min(s.MaxExposure,(int)MathF.Ceiling(e*factor));
        }
        return e==s.Exposure && g==s.Gain?null:(e,g);
    }
}
