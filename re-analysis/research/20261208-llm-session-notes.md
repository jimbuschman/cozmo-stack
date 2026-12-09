# LLM robot session 2026-12-08 morning (manager)

Bundles: 20261208-052815-LLM-SESSION (tests 1-3), 20261208-053927, -053948, -054007 (test 4 reconnects).
Bridge started from stock Cozmo (`CozmoC2Settings.McpStartup`, extensions in `StockResetOff` off) plus `--c2-off heading-scale`.
Room light on, as the operator's test list asked.

## Results

| # | Test | Result |
|---|---|---|
| 1 | Dock in good light, about 20 cm, square-on | **Fail** (2 tries) |
| 2 | Light pickup, carry, put down | **Pass physically**; tool says `held: unconfirmed` |
| 3 | Stock driving, pick-up/put-down, desk edge | **Pass**; one open question (origin rejoin) |
| 4 | `/mcp` three times | **Pass** (one connected bridge each time) |

## 1. Docking

- **Try 1:** MountCharger ended DID_NOT_REACH_PREACTION_POSE.
  - The pose check (`CozmoStack.DriveToObject.PoseCheck`) gave offset (8.7, 31.7) mm against thresholds (42.8, 21.4).
  - 52 charger sightings came in during the 8.6 s attempt.
- **Try 2:** I lined him up by eye at (193, 2) facing 179 deg, with the marker centred. He reached the pre-dock pose.
  - The dock started at 135.6 s (dockWithObject 0x42). Only 2 DockingErrorSignals (0x48) went out in 1.2 s.
  - The robot then logged `DockingController.APPROACH_FOR_DOCK.TooLongWithoutErrorSignal [135615, 135110]`, then `LOOKING_FOR_BLOCK...`, then `PAP.DOCKING.DockingFailed`. The result was LAST_PICK_AND_PLACE_FAILED, dockingResult 6. See stack-log lines 3790-3845.
  - Only three charger sightings were logged after dockWithObject (stack-log 3832-3838).
- **The camera was not in good light as far as it was concerned.** `SetCameraSettings` across the session:

  | Exposure | Gain | Count |
  |---|---|---|
  | 67 ms | 3.98 | 434 |
  | 37 ms | 3.98 | 32 |
  | 55-56 ms | 3.98 | 32 |

  - The gain was at its maximum the whole session. The same pattern appears on 12-04 (1130 at 67 ms / 3.98) and 12-06 (949).
  - So "bright light" never reached the camera, or the auto-exposure is metering differently from the engine.
  - DOCK-SIGHTINGS-1's conclusion (dark frames; the shipped detector also misses them) still holds. Today's check did not test it, because the frames were still dark by the camera's measure.
- **The charger pose changes with head angle while the robot stands still.** From `charger-seen` events:

  | Where | Head | Charger z | Tilt |
  |---|---|---|---|
  | 13 cm, still | -0.143 rad | about 0 | flat |
  | (193, 2), still | -0.066 rad | 10-14 mm | about 15 deg (q1 about -0.12 to -0.135) |
  | Same place, during the dock action | n/a | 11-12 mm | flat |
  | One frame while turning | n/a | 19.7 mm | tilted |

  - The charger doesn't move, so this points at the head angle or the camera calibration used for the marker pose. It is a lead for the docking line-up error, not yet a finding.

## 2. Light pickup

- He picked up object 1 (custom "light", marker 22) from 14.5 cm and carried it.
- He put it down upright: 'marker re-seen at the target after place'. Before the pickup it was at (156, -155), after the put-down at (198, -141).
- **Tool gap:** look-while-carrying returned `loadConfirmed:false`. At the 92 mm carry height the camera sees the side of the light, not its marker. So `held: confirmed` cannot happen for this object as built. This is our tool, not the engine.

## 3. Stock driving and edges

- **Pick-up and put-down:**
  - ReactToPickup, then ReactToReturnedToTreads.
  - New origin 3, with the pose reset to (0, 0).
  - The light and charger were dropped from the map, which is stock behaviour.
- **Driving:** about 35 cm with four turns. The charger was re-seen within 8 mm of its mapped position.
  - In-place turns move the reported pose on a circle about 2 cm across, the same in every scan. This looks like the pose reference point being off the turning centre, not drift.
- **Open question:** seeing the charger again in origin 3 placed it, but did not rejoin origin 1 (the light stayed "not located"). Whether the engine rejoins origins on the charger, or only on cubes, has not been checked against the binary.
- **Manager error:** I drove into the keyboard corner. UnexpectedMovement fired with left -22 and right 57 mm/s. The dark shape was visible at the top left of the frame before the drive.
- **Desk edge, straight drives head-on, the operator's hand at the edge:**

  | Speed | Stop point compared with 20 mm/s | Firmware report |
  |---|---|---|
  | 20 mm/s | reference | `cliff-detected sensors=3 stoppedForCliff=true` |
  | 50 mm/s | +2 mm | same |
  | 100 mm/s | about 0 | same |
  | 150 mm/s | +4 mm | same |

  - Each time ReactToCliff backed him off. He never went over.
- **Last night's fall, compared** (bundle 20261207-192123):
  - Explore leg 2 was a planned path (actionType 12) to (-410, 665).
  - `reaction-changed CliffDetected` came at 01:31:06.046, then a stop action (type 51) at 06.507.
  - `off-treads Falling -> OnTreads` came at 06.570 and ReactToImpact followed.
  - No firmware `stoppedForCliff` report appears in that bundle. It is unknown whether that event type existed in that build.
  - So straight drives are caught at 150 mm/s, but a path-following drive was not.

## 4. /mcp reconnect

| Reconnect | Bridge started | Result |
|---|---|---|
| 1 | 05:39:27 | One bridge pair, connected and ready |
| 2 | 05:39:48 | One bridge pair, connected and ready |
| 3 | 05:40:07 | One bridge pair, connected and ready |

- MCP-EXIT-ON-CLOSE-2 robot check: **pass**.

## 5. Docking after the operator moved the light

- **A lamp shining straight down on the charger made things worse.** At about 20 cm, square-on and still, there were 0 sightings in 10 s. Glare on the glossy marker washed out the inner glyph. Without the lamp, from the same distance earlier, it was 21 of 21 frames.
- **The operator holding a light over the charger, without glare:** 260 sightings in 31 s, then 300 in 25 s (8-12 per second, no gaps). Correction, operator 2026-12-08: this was a handheld light, not room light. In room light alone at the start of the session there were 21 of 21 frames at 13-20 cm and 52 sightings during the first dock.
- **The still charger pose moved as the handheld light moved:**

  | Light | z | Tilt |
  |---|---|---|
  | First | -1.6 mm | about 7 deg |
  | Changed | 9.4 mm | about 13 deg |

- **The MountCharger try failed on that tilt** (bundle 20261208-054007, handheld light). The tilt also appeared in room light alone (section 1: z 10-14 mm, about 15 deg, robot still). The result was FAILED_TRAVERSING_PATH.
  - The robot arrived within (2.5, 5.1) mm of the pre-dock goal in x and y.
  - But the goal had z 76.5 mm, against a z tolerance of 67.7.
  - A tilted charger pose puts its pre-dock pose in the air. This is the strongest docking lead so far; it was added to DOCK-SIGHTINGS-2.

## Other

- **Battery:** 4.71 V on the charger, then 4.05 V off it, falling to 3.94 V over 12 minutes of driving. Normal.
- **Room camera:** 192.168.0.244 still refuses connections (-138).

## 6. Late docking test on main 8e523d84 (tilt-fixed charger fit)

Bundle 20261208-231501-LLM-SESSION. The lamp was off to the side. He drove off the charger, turned 180 deg and made three docks from 13-20 cm, square-on. **Result: 0 of 3.**

- Dock 1: DID_NOT_REACH_PREACTION_POSE. He ended 39 mm sideways against a 21 mm limit; the fit put the charger yaw at 165.9 deg.
- Dock 2: passed the pre-dock check, then LAST_PICK_AND_PLACE_FAILED (firmware dockingResult 6).
- Dock 3: VISUAL_OBSERVATION_FAILED after about 1.2 s, while charger sightings were still arriving.

Two things are now fixed: the raw height no longer flips into the stored pose, and the fit's yaw holds steady while he's still. But the fit's yaw is 6-17 deg away from about 180 deg. The charger was not turned: he drove straight off it. The fit's error is about 4 times the better raw solution's, and the raw B yaw (175-178 deg) is closer to the truth. Queued as DOCK-POSE-AMBIGUITY-2. Battery: 4.74 V on the charger, then 4.02-4.04 V off it.
