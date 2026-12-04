# Docking robot session, 2026-12-04: findings

Sessions: `acceptance/hardware/20261204-110142-LLM-SESSION` (all MCP C2 defaults) and
`acceptance/hardware/20261204-112646-LLM-SESSION` (`--c2-off charger-dock`). Desk, dim room
(auto exposure at its 67 ms limit, gain 3.98, from the first minute of the session).

## Results

- With C2:charger-dock on: 12 native mount attempts, 1 on the charger (its engine result was NOT_ON_CHARGER; the contacts
  confirmed it). 5 x BAD_POSE (the C2 guard refused the turn: "dock point 61.2 mm away, axis error 14.6 deg", "60.3 mm, 23.2 deg"),
  6 x NO_PREACTION_POSES (reason not logged then; see the logging change below).
- With C2:charger-dock off: the engine's own DriveToObject+MountCharger failed once with DID_NOT_REACH_PREACTION_POSE.
  New PreActionCheck lines: start robot (120.1, 0.3), charger (38.9, 11.2) yaw 3.052; pre-dock goal (200.9, -2.9).
  The robot reached (199.0, 8.8); the re-check saw the charger at (47.3, 53.4) yaw 2.919, so the recomputed goal's yaw
  differed by 9.5 deg (limit 7.5 deg).

## What the measurements show

1. **Vision is consistent on a straight drive.** At (199.0, 8.8) the charger was 157.0 mm ahead, 25.5 mm right; after a
   100 mm straight drive (robot at (98.0, 14.5)) it was 54.4 ahead, 28.3 right: 102.6 mm closer, within 3 mm sideways.
2. **The robot's own heading loses several degrees per turn.** During a commanded 360 deg turn in place, the robot's
   RobotState (0xF0) pose angle changed by 360.03 deg and the stack reported the same value; the integrated gyro z from
   the same messages was 365.5 deg; the charger marker, fully in view before (centre x about 250), ended cut off at the
   right edge (centre x about 305 or more), about 10 deg. The stack passes the robot's heading through unchanged.
3. **The original never localizes to the charger.** The Charger's CanBeUsedForLocalization slot 0x004EA66E is
   `movs r0,#0; bx lr` (cited in BlockWorld.cs CanBeUsedForLocalization). So heading error built up in turns is not
   corrected by seeing the charger, in the original as here.
4. **Retries.** DID_NOT_REACH_PREACTION_POSE is 0x04000001, a category-4 result that IActionRunner::Update retries while
   RetriesRemain > 0 (0x00540370..; IActionRunner.Finish). The stack's native mount (Motion.QueueAiMountChargerNativeAsync)
   is queued with 0 retries, so one not-in-position check ends it.

## Open (not established)

- Which engine caller mounts the charger in normal running (the go-home / drive-to-charger behaviour and the app's
  request), and with how many retries. If the original queues MountCharger with retries, the stack's 0 is the gap.
- Whether 5-10 deg per revolution is normal for this robot's gyro or a hardware fault.
- Why the robot's DockingController final approach ended 15-23 deg off axis in the C2 runs.

## Changes made this session (not committed)

- `DriveActions.cs` / `PreActionPose.cs`: every pre-action check trace line also goes to the stack log as
  `PreActionCheck: ...`, with new lines for the R22 tilt rejection, the approach-angle filter, an uncomposable element
  and the stored-element/obstacle count. Host diagnostic only. 461/461 affected tests pass.
- `CozmoC2Settings.Without` and `cozmo-mcp --c2-off <extension,...>`; `C2SettingsWithoutTests` (3 tests).
- `.mcp.json` now starts the bridge with `--c2-off charger-dock` (revert to restore the MCP defaults).

## Follow-up the same day

- Retry test (mount-charger called again after each failure, as an engine retry would): 1st DID_NOT_REACH_PREACTION_POSE
  (9.5 deg), 2nd reached BackupOntoCharger and stopped on pitch -15.9 deg (cutoff -15.0, 0x0054E7A8), 3rd
  DID_NOT_REACH_PREACTION_POSE (14.8 deg). The charger's map pose crept (39,11) yaw 175 -> (47,53) 167 -> (54,67) ->
  (56,90) 142 deg without the charger moving. Retries alone do not fix it.
- Slow turn: 360 deg at 0.5 rad/s against a fixed box edge: the edge moved 70 px (about 12 deg). The extra rotation does
  not depend on speed, so it is the robot's heading scale (about 3% under-read), not tread slip.
- Queued: C2-HEADING-SCALE-1 (trial-m13/QUEUE.md).

## cozmo-mind runs (same day, bundle 20261204-114627)

- Local qwen3.5-cozmo 9B (5.7 min, 1.1 min of it disconnected by a Wi-Fi timeout) and DeepSeek v4.1 flash via OpenRouter
  (19.5 min). DeepSeek reasoned better (adapted after failures, followed the operator's hints, named a place) but averaged
  10.4 s per decision (p90 17.9) with 11 of 52 decisions rejected as invalid; qwen averaged 7.4 s with 0 rejected and
  fixated on stale memory ("Jim gone 11 hours").
- Docking from cozmo-mind: C2:charger-dock lined up (9 fresh sightings, square-on, heading checked), then the reverse
  failed UNEXPECTED_PITCH_ANGLE and the retry was refused for want of a fresh sighting. Queued C2-DOCK-RAMP-1.
- Explore covered under 50 cm per call and ended on the first drive failure. Queued C2-MAP-EXPLORE-REACH-1.
- "Pickup failed but I'm carrying something": Freeplay (between cozmo-mind goals) picked the cube up (engine pickup
  3000376 SUCCESS); the mind's pickup then failed BAD_OBJECT. Fixed in cozmo-mind (already-held counts as picked up).
