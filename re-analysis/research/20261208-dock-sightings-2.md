# DOCK-SIGHTINGS-2 — December 8 stock dock replay

Private input: `20261208-052815-LLM-SESSION`; no bundle or pixels are committed. The offline regression reads it via `COZMO_DEC8_DOCK_SIGHTINGS_BUNDLE`. This is a comparison at the failure, not a claim that the robot now docks.

## Camera metering

`VisionSystem::CheckImageQuality` 0x006B2D4C..0x006B30FC constructs the detection-rectangle mask: no detections or combined rectangle area >= half image uses the entire image; otherwise outside weight is trunc(area * 255 / imageArea), inside is its byte complement, rectangles clipped to image. `ImagingPipeline::SetExposureParameters` 0x0085F374..0x0085F4AA, wrapper 0x006B1858..0x006B18DC and config loading 0x006B08DA..0x006B0A36: shipped `config/engine/vision_config.json` supplies target 115, percentile .5, change limit .8, subsampling 2, metering from detections. `ComputeExposureAdjustment` 0x0085F748..0x0085F918 resets histogram, calls weighted/unweighted fill (0x008731FC/0x008733EC), computes percentile (0x00873624), clamps target/median to [1-.8,1+.8]; no gamma transform. The caller darkens by reducing exposure before gain, brightens by increasing gain before exposure, then clamps (0x006B2D4C..0x006B30FC); 10 ms quantization is only with mode bit 14. Default limits from C8 (native receiver 0x00657CA8..0x00657E00): max 67 ms, max gain 3.984375. Min exposure 1 ms. No changes to these values proposed.

Stack `NativeQualityRectangles`, `ImageQualityProcessor`, `ExposurePipeline` agree with these branches, including weighted mask. Offline reconstruction on all 62 processed quality frames selected in robot-time 72000..136000: marker rectangles (no inferred face/pet rectangles), prior 0x2F and actual 0x2F proposal, 62/62 equal time and gain. Examples (robot timestamp, whole/weighted median, exposure proposal): 78795 45/75 67 ms; 86020 81/117 66 ms; 88050 99/133 54 ms; 95155 52/52 63 ms; 135385 78/78 67 ms. Gain 3.984375. The failing scene does not meet the shipped target even at maximum. Room lighting is not evidence of sufficient light at the camera. This is evidence for the failing interval, not a proof of unrelated camera modes.

## Marker pose

Native charger constructor 0x004E9B6C..0x004E9C90: rotated -pi/2 about Z, marker translation (86,0,22), dimensions 27 x 20 mm. KnownMarker canonical X/Z corner initialization 0x004DD7D8, marker ctor 0x004E9636. Calibration from CD tag 0x80000001: fx 294.716431, fy 294.899353, cx 143.162918, cy 117.454437; engine clears distortion for body hardware <=6 (0x0065AD5A..0x0065AD9C). Robot constructor 0x0050FF26..0x0050FFBA: neck (-13,0,49), camera (17.52,0,-8), optical rotation 0x00C4A854. `GetCameraPose` 0x00510FFC..0x00511064 rotates the cam by negative historical head angle about neck Y. Historical camera pose 0x00513AB8..0x00513B16 uses state at image timestamp, not the current head angle. Selected still-standing raw F0 nearest states have stable head and body; this replay is not a test of moving-state interpolation. Native camera helper 0x0085D77E..0x0085D8E8 uses float input points, calibration, zero distortion, iterative `cv::solvePnP`, float output. ClampPoseToFlat 0x00877330..0x008774EC writes rotation only, leaves translation unchanged. A flat report is not necessarily z=0.

Independent native detector oracle (`emu_marker_detector.py`: actual ApplyCLAHE 0x006B44E0, pick 0x006B47A8..0x006B47B4, Detect 0x008753B6) and shipped OpenCV PnP oracle (`emu_solvepnp.py`, using returned binary32 corners) evaluated the decoded bundle frames. Apply the historical head/neck rigid transform to native returned camera-relative pose. Native values versus stack raw reconstructed pose:

| robot ts | head rad | native z mm | native tilt deg | stack z/tilt |
| --- | --- | --- | --- | --- |
| 75080 | -.142753 | -2.285 | 5.849 | -2.28 / 5.87 |
| 75550 | -.142753 | 6.695 | 11.605 | 6.70 / 11.62 |
| 75960 | -.142753 | -5.070 | 4.029 | -5.07 / 4.06 |
| 78120 | -.142753 | .104 | 7.414 | .11 / 7.43 |
| 129370 | -.065971 | 9.098 | 12.829 | 9.10 / 12.84 |
| 129640 | -.065971 | 12.017 | 14.595 | 12.02 / 14.60 |
| 130115 | -.065971 | 12.244 | 14.698 | 12.25 / 14.71 |
| 133495 | -.065971 | 13.534 | 15.494 | 13.54 / 15.50 |
| 134775 | -.065971 | 10.784 | 13.782 | 10.78 / 13.79 |
| 134845 | -.065971 | 11.847 | 14.409 | 11.85 / 14.42 |
| 134910 | -.065971 | 12.240 | 14.667 | 12.24 / 14.68 |

The two groups are at different robot XY (121.25,0.10 vs 193.38,1.82 mm), hence the capture does not isolate head-angle effects from changed distance/view. At the *same* head angle the first group varies almost 12 mm in z. Very small corner changes of the single nearly frontal planar marker produce substantial tilt/depth variation in native PnP itself. Actual 0x44 z agrees with all selected raw replay values except 75080 (reported 0, raw -2.28). At 134845/134910 the public tilt is clamped flat but the z persists. No stack geometry discrepancy found in this failing capture; do not alter calibration, neck, or planar solver to force the charger onto the floor.

## Try 2 sighting loss: 0x42 to result 0xB8

Host interval 135590.4..136778 ms. Frame 134845 (image 2288) completes before 0x42 at 135576.15 ms; its 0x48 is sent after 0x42 at 135657.67. The one new sighting 134910 sends the second 0x48 at 135759.98. All 17 frames received during interval have every F2 chunk and 0x43 with marker mode. Native detector oracle and stack classify each identically. `dark=1` selects CLAHE; quad list at 0x00898E38, final validity before erase at 0x00899668 (validity 3 / type 39 = no valid library match). No signal is expected on a missing raw marker.

| ts | image | host complete ms | native outcome |
| --- | --- | --- | --- |
|134910|2289|135642.69|charger|
|134980|2290|135710.48|raw quad, validity 3|
|135045|2291|135778.17|no raw quad|
|135115|2292|135844.54|raw quad, validity 3|
|135180|2293|135914.31|raw quad, validity 3|
|135250|2294|135979.72|raw quad, validity 3|
|135315|2295|136049.46|CLAHE, no quad|
|135385|2296|136114.13|CLAHE, no quad; median 78, exposure/gain already max|
|135450|2297|136180.90|CLAHE, no quad|
|135520|2298|136247.89|CLAHE, no quad|
|135585|2299|136315.49|CLAHE, no quad|
|135655|2300|136381.74|CLAHE, no quad|
|135720|2301|136450.27|CLAHE, no quad|
|135790|2302|136517.33|CLAHE, no quad|
|135855|2303|136584.33|CLAHE, no quad|
|135925|2304|136651.83|CLAHE, no quad|
|135990|2305|136718.33|CLAHE, no quad|

Guard samples 134775 and 136060 are outside interval (charger and no quad, respectively). Native detector reproduces all 16 misses; the stack did not skip their marker mode, lose frame chunks or drop an emitted charger sighting. Firmware explicitly timed out without error signal after 505 ms (result 6). The original detector on these same inputs would likewise stop producing the signals. This does not prove identical physical captures from the phone.

**Decision: matches engine at the reproduced failure.** No production changes or fidelity status changes. Proposed separate improvement (operator/manager approval): collect controlled fixed-distance head-angle sweeps with diffuse light reaching marker, capture median and per-frame raw corner/pose variability; establish whether camera hardware/printed marker geometry is responsible before considering a distinct C2 pose constraint, temporal estimate or alternate exposure policy. Do not pass the 3/3 dock or 3 mm/3 deg robot criteria from offline evidence; operator must check. No hardware run launched.

## Follow-up: handheld light, 20261208-054007 (manager lead added during gate)

The later capture with good sighting rate and FAILED_TRAVERSING_PATH does not establish that the engine always flattens a charger. Re-read the binary's two clamp call sites and charger pre-action dispatch. The creation flag is tested at 0x00625548..0x0062554C, then active virtual +0xC at 0x00625550..0x00625558. Virtual +0x1C returns 5.0 for charger and active cube (0x004E024E, checked vtable in 20260929-R-VIS-verify-pre-items1-3.md); vmul at 0x00625566 converts to radians and the clamp call 0x00625578 uses **5 degrees**, not 20. Native clamp 0x00877330..0x008774EC does not reject outside tolerance; returns false without change. The observed 7–15 degree tilts can therefore survive creation. At 0x00505EA0..0x00505EA8 the confirmer compares the instance ID with the docking component ID; same-existing-instance docking path loads 0x3EB2B8C2 (20 degrees) at 0x00505F10..0x00505F16 and clamps at 0x00505F22. Different instances take SetPose directly at 0x00505ECE; ordinary updates use the observed pose at 0x00505F44..0x00505F56. The 20-degree condition is not an unconditional charger rule. Stack `CreateObjectsFromMarkers`, `UpdatePoseInInstance`, `Docking.DockTargetObjectId`, `ClampPoseToFlat` use these same conditions; 0x48 has its separate 40-degree clamp (0x0063C182..0x0063C194). None zeros z.

Charger pre-action generator 0x004E9FD4..0x004EA106 attaches the pose to the charger marker (0x004EA04A..0x004EA058), then constructs the stored element (0x004EA0FE), so existing object tilt rotates the offset into z. Base validity 0x004DF2F2..0x004DF318 accepts |R22-1| < literal 0x3E0930A4 (30 deg); charger override 0x004EA648 is a tail branch to the same body (veneer 0x008CA9BC, PLT 0x004A4360). No extra height or smaller tilt rejection there. Stack GenerateChargerStored, Compose and PreActionValidity implement these branches. Thus 13-degree tilt is acceptable before the drive, and an elevated pre-action goal is possible in the original as well. The later log's goal z 76.5 mm vs 67.7 mm tolerance is an observation from manager notes, not independently rebuilt from that second capture. It is consistent with this source path and the first bundle's native reconstruction; there is no evidence authorizing an unconditional flat-ground clamp. Proposal remains separate C2 constraints only after a controlled fixed-geometry measurement, not a stock change.
