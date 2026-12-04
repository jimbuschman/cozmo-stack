# Vector source vs Cozmo: map aging, planning, camera exposure (2026-12-04, manager)

**Source:** the Vector source as a local reading aid only, authority 6; terms as in `20261204-vector-docking-compare.md`. Every Cozmo claim below cites `libcozmoEngine.so`.

## Map aging and planning: no new work

**Vector** (`engine/navMap/mapComponent.cpp` TimeoutObjects) times out map content every 5 s:

| Content | Timeout |
|---|---|
| unrecognized obstacles | 20 s |
| interesting / not-interesting edges | 120 s |
| proximity obstacles | 600 s |
| cliffs | 20 min |

**Cozmo 3.4** has the same aging pass. `MapComponent::Update` (0x0067DC4C..0x0067DD3D) applies a content transform with two cutoffs, now − 30000 ms and now − 120000 ms. So Cozmo ages edges at 120 s as well.

**Our C2:map-obstacle-memory** already lets only hazards no more than 120 s old into the planner (CozmoGuide). That matches both engines.

**Vector's replan logic** (`engine/components/pathComponent.cpp`) follows Cozmo's design: replan when the origin is rejiggered, fall back to another planner, and wait to match the replan origin. There is nothing new to take from it.

## Camera exposure: Vector adds two things Cozmo lacks

**Vector** (`engine/vision/visionSystem.cpp` UpdateMeteringRegions / UpdateCameraParams; `coretech/vision/engine/cameraParamsController.h`):
1. **Metering from detections, with a hold.**
   - It meters on the rectangles of recent detections: markers and faces from modes that ran.
   - When the detections disappear, it **holds** the current exposure for `kMeteringHoldTime_ms` = 2000 ms rather than snapping back to whole-frame metering.
   - In the `Markers_ChargerOnly` mode (docking), it meters from marker detections only.
2. **Exposure cycling when nothing is detected.**
   - With no detection regions, and the `AutoExp_Cycling` mode on, the controller steps through a list of target brightness values (`_cyclingTargetValues`), one per update.
   - That way, a marker that is too dark or too bright at the normal target gets frames at other exposures and can be found.
   - Once a detection appears, cycling stops and the detections drive the exposure.

**Cozmo 3.4** has `MeterFromDetections` (the shipped vision_config and the binary string). There is no cycling and no metering hold: the strings `Cycling`, `HoldingExposure` and `ChargerOnly` are absent from the binary.

## Reading

Session 13's dark still frames (VISION-EXPOSURE-1) are the case Vector's two additions were built for:
- once a marker or face is lost, the hold keeps the exposure;
- when nothing is found, cycling sweeps the exposure until something is.

Our merged C2:exposure-markers is close to Vector's metering from detections. It does not yet have the hold or the cycling.

Queued: C2-EXPOSURE-CYCLING-1.
