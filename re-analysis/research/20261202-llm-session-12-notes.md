# LLM session 12: C2 checks on the desk and floor (2026-12-02, UTC 2026-12-03 ~01:50–02:35)

**Operator:** present. **Driver:** Claude, over stdio MCP. Bundle: `re-analysis/acceptance/hardware/20261202-201355-LLM-SESSION/` (kept local).

Pass/fail follows engine signals. Everything else is an observation.

## Results

| # | Check | Result | Evidence |
|---|---|---|---|
| 1 | Dock from 15–20 cm, square; wiggle to seat | **FAIL** | Try 1: native mount `LAST_PICK_AND_PLACE_FAILED` (docking result 6), then `C2:charger-dock: timed out re-observing charger: no new charger observation after the viewing approach`. Try 2 (after a bridge restart): 3 native mounts, all `VISUAL_OBSERVATION_FAILED` (0x0300001D), with only 18 charger sightings in 37 s. Root cause **V1** below. The wiggle step was never reached. |
| 2 | Picture only once still | **PASS** | `movingAtCapture: false`, age 100 ms. |
| 3 | get_context narrate, every sentence true | **PASS** | Each sentence checked against state. The drift of 68 mm was labelled as a heuristic. |
| 4 | `detail: true` on go-home has a sensible size | **PASS** | About 10 KB, within the 19,750-byte budget, with 62 omissions counted. Fixes Q1 from session 11. |
| 5 | Freeplay 10–15 min, no F4 edge-visit/frustration loop | **PARTIAL** | Watched only 02:22:58–02:26:44 (4 min) on the floor. Activities: Socialize, then Hiking (FirstLookIntro, ThinkAboutBeacons, PounceOnMotion, LookInPlaceForUnknown). No Wait ↔ VisitInterestingEdge cycling and no frustration reactions. **But** all 3 VisitInterestingEdge tries ended `PATH_PLANNING_FAILED_ABORT` (02:23:37, 02:24:14, 02:25:34). See **P1**. |
| 6 | Labelled place: go-to-place arrives facing it; place-nearby, place-moved | **FAIL** | label-place "orange box" at (107, 117) from image 11059 px (212, 60); this agreed with ground-distance (133 mm, 1.7 mm/px). But the place's uncertaintyMm was 291 and place-nearby fired on creation. go-to-place: `PATH_PLANNING_FAILED_ABORT` ×4, from both 33 cm and 10 cm away. Relocalizing to cube 1 moved that cube from (149, 190) to (149, 89), leaving the place about 5 cm from the cube's padding. Native ReactToFrustrationMinor played after the failures (expected). |
| 7 | Re-anchor after a bump; drift estimate | **PARTIAL** | go-to-place "floor start" from 7 cm: `PATH_PLANNING_FAILED_ABORT` ×2 (P1). The driver then drove him back by hand, and `reanchor mode=place` was confirmed: shift (26.8, −11.6) mm, drift reset to 0. **But** the drift estimate before the hint was about 998 mm, against a correction of 29 mm (observation; true error unmeasured). The first reanchor call was correctly refused straight after a drive ("no running or queued actions"). |
| 8 | find-person close / across the room; approach-person | **PASS (close only)** | Try 1 with the operator's head sideways on the table: a full scan, 6 still images, `not-found` (correct: no native face during the scan). Try 2, operator upright at 67 cm: `completed`, turned to the face. The across-the-room part and approach-person were not run (he was on a table). |
| 9 | Cable crossing, unstick | not run | |
| 10 | Looked-at shading; frontier-nearby only reachable | **PASS** | Teal shading; coverage 65% within 50 cm; frontier-nearby events marked reachable. |
| 11 | Cube moved from memory (>10 cm) reported | **FAIL** | The operator moved the working cube (Block_LIGHTCUBE2, world ID 1) out of view. **The event fired instead for the battery-less cube** (Block_LIGHTCUBE1, ID 3), which no one touched: old pose (4, −203) from 02:20:50 in origin 1, new pose (−47, −255) in origin 7, `distanceMm 73.5`, `headingChange 2.52 rad`. It is a map offset between origins, not a real move (see **M1**). Cube 1 was not re-seen. |
| 12 | Printed-marker custom objects | not run | |
| 13 | `--tool-profile skills` | not run | (local harness) |

## Findings for the code side

### V1. Marker detection stops while he is still (the main root cause)

- **Charger:** after motion, charger-seen sightings arrive for only about 3.5 s (37 in 3.4 s after a 20 mm drive), then stop. With the marker in clear view and the robot still, there were 0 sightings in 10–15 s. Extra light didn't help, and it persists after a bridge restart.
- **Camera replies:** `visionProcessed: false` and `observationReportsAvailable: false` on every get_camera_image. The waitForStill picture was stale (~1.7 s old, 23 frames behind the newest).
- **Cube (test 11):** cube 3 was in plain view at −0.25 rad head. There was no cube-seen while still or after a 0.1 rad turn; it was reported only after a 20 mm drive (02:32:39).
- **Native reaction:** AcknowledgeObject at 02:30:47 ended `VISUAL_OBSERVATION_FAILED` (0x0300001D). The native verify step didn't see the marker it had turned to.
- **Faces:** the operator, sitting 40–100 cm away, got a new temporary face ID at every sighting (−1 … −10 over about 2 min) before being recognised as Jim (face 1) at 02:29:48. Face 5 (unnamed) was created at the same spot as a duplicate. The track does not survive between sparse frames, so recognition is slow. This is T1 from earlier sessions, probably the same cause.
- **Suspect, not proven:** `VisionSystem.cs` `NativeMarkerRotatingTooFast` (~l.141–160) returns "too fast" (marker dropped) when `NativeImageImuHistory.TryBracket` fails, logging the Info key `VisionComponent.VisionComponent.WasHeadRotatingTooFast.NoIMUData`. The same no-data → true path exists in `NativeWorldRotatingTooFast`, `NativeDockingRotatingTooFast` (~l.196) and the face gates. If the IMU history has no sample after the frame time while the robot is still, every marker is dropped. Info isn't kept in stack-log.txt, so the bundle cannot confirm it.
- **Next step:** read the engine's `WasHeadRotatingTooFast` / IMU-history bracketing (what the original does with no sample after the frame), and the stack's frame/IMU timestamp feed while still. The bundle has 160 SetCameraSettings entries; check whether exposure changes reset anything.

### M1. Archived map layers rejoined into today's map

- At the first charger sighting after the restart (02:14:41), 4 archived layers were rejoined through the charger landmark. InterestingEdge hazards 22.5 h old (archive c7e522e3) were projected into today's desk map and boxed the planner in.
- Test 11's false cube-moved event is the same pattern: a cube pose from origin 1 (02:20:50, desk) compared with origin 7 after he was carried desk → floor → table.
- The map also showed duplicate cube identities: the same worldObjectId 1 with two cube types (memory-only vs live). Cube-moved-from-memory must not trust an identity or transform that rests on that.
- Likely also behind D3 (session 11) and F4.

### P1. His own edge markings block the planner in a fresh map

- On the floor, origin 5 already held 175 hazards after 4 min, including InterestingEdge segments 50–75 mm around the robot.
- go-to-place over 7 cm and all three VisitInterestingEdge tries failed `PATH_PLANNING_FAILED_ABORT`. No archived layer was involved, so M1 alone does not explain it.
- Check how the engine pads and ages InterestingEdge cells for planning, against what `C2:map-obstacle-memory` / `C2:visit-edge-backoff` keep.

### Others

- **C1. Cube radio state is inconsistent.** At 02:31:31 cube-tapped arrived for worldObjectId 1 with `connected: true` while being picked up and moved, but with `moving: false` and no object-moved event. get_state then showed it `connected: false`, and set-cube-lights was refused ("No connected cube with world ID 1"). Earlier, cube 1 (untouched) reported taps from driving vibration, and one of them cancelled a drive. After a bridge/robot restart (02:49), the same cube reported `cube-moved` normally (02:49:06). So the missing move event points at a stale connection state before the restart, not a missing event path.
- **R1. Drift estimate is inflated.** 998 mm estimated against a 29 mm correction. The wheel-mismatch term may be accumulating during in-place turns or Freeplay animations.
- **F1. find-person summary for an unnamed face** reads "Cozmo found  and turned toward the face" (empty name). It should say something like "found a face".
- **Pickup → Falling.** Putting him down gave InAir → Falling (0.2 s) → OnTreads and ReactToImpact (02:27:54), as earlier in this session when carried. Possibly the engine's own behaviour; needs checking against the off-treads thresholds before calling it a bug.
- **Seen earlier in the session:** duplicate object-pose-lost events; unexpected-movement on a sidestep (left 66 mm/s vs right 49); look-around interrupted by the native AcknowledgeObject reaction.

## Carried over

- Tests 8 (far + approach-person), 9, 12, 13; Freeplay for the full 10–15 min.
- Operator's view of docking: it may need a rewrite rather than more tuning. Fix V1 first, since every native dock depends on fresh marker sightings.
