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
