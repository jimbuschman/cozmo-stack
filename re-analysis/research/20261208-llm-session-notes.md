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

## 7. Docking handoff, 2026-12-09 early (Claude, live)

Builds on main 879bafea plus two uncommitted C2 changes (below). Same desk, room light only, good robot (3.9-4.0 V off the charger). Bundles 20261209-005407, 005840 and 011217-LLM-SESSION. **Result: 1 dock of 4 tries.**

**Change 1, branch consensus under C2:charger-flat (our design; the shipped solver 0x0085D89E keeps one solution).** Each frame takes the IPPE branch nearer a running multi-view yaw estimate: the candidate yaw minimising the sum over sightings of the distance to the nearer branch. History resets when the origin changes. Tests: `C2ChargerBranchConsensusTests` (4). Offline on 231501: branch jumps fell from 321 to 33. Live: on 12-09 dock 1 and dock A below the branch held through the line-up, but see "Still open".

**Finding: dim frames lose the marker in the engine's CLAHE path.** When a frame's sampled mean is below 80 (0x006B451A..0x006B457E), the engine detects on CLAHE(4x4, clip 32) plus a 3x3 box filter (0x006B44EC, 0x006B4686). Our CLAHE matches OpenCV 5 within 1 grey level. On these frames the CLAHE output turns the marker's white margin dark, so its border merges with the black charger body and fails the hollow test. Codex's ARM replay of the 12-08 verify frames (`20261209-dock-pose-ambiguity-2.md`) found zero quads there too, so the engine fails the same way. Frame mean depends on head angle: level (0 deg), more dark background is in view and the mean drops under 80. The engine raises the head to 0 deg for VisuallyVerifyObject and the approach, which is when sightings stopped (12-09 005840: the 18 verify frames had means of 70-72, 0 detections; the plain frames found the charger in all 18). Exposure is already at its ceiling (67 ms, gain 3.98).

**Change 2, `C2:marker-plain-retry` (our design; no engine counterpart).** When a dark frame's CLAHE pass finds no marker, detection also runs on the plain frame. Off in baseline and at MCP startup; on for this run with `--c2-on marker-plain-retry`. Test: `C2MarkerPlainRetryTests` (4, recorded dark frame as fixture). Live: the charger is seen with the head level; 19 frames rescued during the first dock.

**Docks (011217):**
- **A, 23 cm: docked** (isOnCharger and isCharging, 4.52 V). The action itself ended CANCELLED_WHILE_RUNNING: UnexpectedMovement (wheels -45/-17 mm/s, count 11) fired during the final reverse onto the contacts. The firmware report said DockingController.Update.Success.
- **B, 16 cm: LAST_PICK_AND_PLACE_FAILED, result 6.** Two sighting gaps (72815-73560 and 73765-74805). Every frame in them is motion-blurred while the firmware steered hard (wheels 68/-4, then -13/80); at 67 ms exposure any turn smears the marker. The stored branch also changed close in: y -57 at the start, y -36..-44 near the charger.
- **C, 11 cm at -25 deg: DID_NOT_REACH_PREACTION_POSE**, 8 mm outside on X. Freeplay had turned itself on after DriveOffCharger and drove him around between docks; the charger estimate had moved from about (248,-57) to (195,-77) by odometry.
- **D, 16 cm, freeplay off: DID_NOT_REACH_PREACTION_POSE**, 24 mm outside on Y. The consensus flipped to branch A (yaw -0.23 against -0.09 before); 0.15 rad at the pre-dock distance is about 24 mm.

**Still open:**
1. Consensus history spans every dock in the origin (377 samples) while odometry moves the charger estimate 5 cm; old views from a drifted pose decide new frames. It needs a window over the current approach, or a reset when the charger pose jumps.
2. Motion blur at maximum exposure during firmware steering (result 6). The firmware gives up after about 0.5 s without a 0x48 correction.
3. UnexpectedMovement fires on the final reverse onto the charger; the dock completed anyway.
4. DriveOffCharger leaves freeplay running; for docking tests it must be off.

## 8. Docking, 2026-12-09 afternoon (Claude, live)

Same desk and room light. Bundles 20261209-121308 through 153121-LLM-SESSION. Committed as 0f1faf7b and b9afdf70.
**Result: about 2 docks in 3.** 6 of 9 standard docks (drive off, turn, mount) on the committed setup, 18-21 s each when
they work; recoveries from wherever a failed dock left him mostly worked too. 0 of 3 before these changes.

**Fixed:**
- **Firmware starved of corrections (`C2:dock-gap-bridge`, Vector's 1000 ms window).** Close in, the marker dropped out
  and every line-up ended `TooLongWithoutErrorSignal` (505 ms). Frames without the marker now still send the engine's
  own error signal from the stored marker pose, computing that frame's history state (`ComputeAndInsertNative`; the
  engine computes one only for marker frames, so the first build's bridge failed with "result 1" on every frame).
- **Crest past -15 deg (`C2:dock-ignore-pitch`, operator decision).** 7 of 15 reverses read -15.0..-16.0 deg at the
  ramp crest; the engine's backup stop (0x0054E7C2..0x0054E7DE) then drove him off. Contacts-first success, distance and
  timeout stay.
- **Climbed without contacts:** one more engine backup instead of the forward recovery. **Turn refused off axis:**
  re-line-up instead of driving off. **View drive ends a few mm outside the engine's tolerance** (DoneNotInPlace):
  re-observe from there.
- **`C2:charger-consensus`** is now its own switch, on at MCP startup.

**Measured: line-up heading against the seated heading** (the platform holds him square, so the seated heading is the
truth), 10 seated docks: the last lower-RMS frame before the reverse 2.4 deg mean (max 5.9); the consensus 4.6; every
multi-frame median 3.8-4.6. So his own heading drifts a few degrees between line-up and seat. With the consensus off
the per-frame yaw jittered and the C2 axis check refused three times in a row (worse), so it stays on.

**Still open: line-up precision.** Every remaining failure starts the blind reverse misaligned: heading error at the
end of the line-up ranges 1-20 deg between attempts, and a bad one backs past the ramp (pitch never changes) or into
its side (one tread stalls). Next: record what the firmware receives during the line-up (each 0x48 correction and the
robot pose) and compare with where he ends up, to tell marker-reading error from firmware following. No more tuning
until that is measured.

**Late 12-09: cause of the remaining misses (bundles 171808, 173015).** Across 31 docks the firmware align ends the same
way whether the dock works or not, and every reverse backs the full ~106 mm (an earlier "never moved" reading was a
script error). By his own camera the misses were lined up within 5 mm and a few degrees. The error comes from the blind
180 deg turn between the last sighting and the reverse. Facing the charger, one 360 deg turn moved the charger 19 mm
sideways and 7 deg in his view while odometry reported 1 mm and 0.1 deg; turning back undid most of it.
`calibrate-heading` measured 741 deg physical for 721 deg of gyro (factor 1.0278, about 5 deg per 180 deg turn; the
12-04 figure was 3%). `C2:heading-scale` as built does not help docking: it corrects the heading by re-posing him every
0.3-1 s while moving, each re-pose starts a new pose frame, images straddling it are dropped
(`VisionComponent.SetNextImage.OriginMismatch`), and the dock timed out re-observing the charger. Switched back off.
Open: apply the turn correction where the dock turns (the commanded angle) instead of re-posing; the sideways slip
(5-10 mm per half turn) is not covered by any scale factor.

**Evening 12-09: `C2:dock-turn-scale` on the robot (bundle 175959, commit 881661ab).** The blind dock turn is now
scaled by the calibrated factor at ConfigureTurnAndMount only (no re-posing). Three standard docks from about 20 cm:
3 of 3 seated, each on the first reverse. Varied starts: run A (about 30 cm) seated on its third attempt (first reverse
into the ramp side after a 10 deg turn-to-dock error, second refused at 17.8 deg axis error); run B (angled about 23 deg,
16 cm, dim room) failed: three firmware aligns gave up with `LOOKING_FOR_BLOCK/APPROACH_FOR_DOCK.TooLongWithoutErrorSignal`;
a recovery dock from straight on seated first try. Tally since the fix: 5 of 6 dock requests ended seated.

**Run B's cause: the marker decodes in about 1 frame in 5.** Replaying the recorded frames (t=526075..528515) through
the stack's detector, which is bit-exact with the shipped code under the emulator (MARKER-DETECTOR-1): every frame
yields the charger quad (31x23 px) and its nearest library row is the charger label (145) at distance 47-53, against
the engine's match threshold of 50 (0x008C098C). Exposure and gain were at their maximum (67 ms, 3.98). Decodes were
335-810 ms apart, at the edge of the firmware's ~1 s no-signal timeout. This is the engine's behaviour on that image,
not a stack defect; the threshold stays. Next to try: Cozmo's own IR headlight during the dock (not yet tested; the
robot went to sleep on the charger and dropped Wi-Fi before the run).

**Late 12-09: headlight and the axis check (bundles 190549, 191709).**
- **IR headlight makes it worse.** With the headlight on, a straight-on view at about 10 cm decoded no charger marker
  at all; within about 400 ms of turning it off the charger was seen and the dock seated first try. Leave it off for
  docking.
- **Where the line-up goes wrong.** Recorded 0x48 corrections against the robot heading: when the drive-to arrives well
  lined up (first reading y=-2 mm, 0.2 deg) the firmware align ends at y=-3.6 mm, 0.2 deg and he seats. When it arrives
  off (y=-36 mm, -14 deg) the firmware overshoots to y=+35 and is still converging (y=24 mm) when the align ends.
- **The axis check is now its own switch, `C2:dock-axis-check`** (commit fe696853). Most of today's refusals were at
  7.8-9.5 deg, and the original engine and Vector have no such check, so it was tried off. Off, one dock turned with
  a 23.4 deg axis error and reversed into the side of the ramp (pitch -3 deg, NOT_ON_CHARGER). So the check stops real
  misses; it is back on through `--c2-on dock-axis-check`. Whether 7.5 deg is too strict is open: refusals at 8-9.5 deg
  have no known outcome.
- **Tally tonight with dock-turn-scale:** 12 dock requests, 8 seated: 3 standard; run A on its third attempt; 4
  recovery or angled starts, including one from 18 cm at 73 deg off. 4 failed: run B (borderline marker decodes), the
  headlight run, one angled start whose line-ups were refused at 18 and 9.3 deg, and the 23.4 deg miss with the check off.

Open: the drive-to's arrival from an angled start (10-14 deg, 30+ mm off). The firmware align cannot remove that in
the distance it has. Next: measure why the arrival is off (charger pose from an oblique view vs. the drive's own
odometry) before changing anything.

**Evening 12-09: why angled starts arrive off, and the fixes (bundles 20261209-2020xx..203509).**
- **Cause of the angled arrival.** Inside the engine's pre-dock "in position" box (CubePreActionPoses.DistanceThresholdMm,
  0x005500B8..0x005501A8; |dx| <= 85 mm, |dy| <= 42.5 mm here) but with the heading out of tolerance, the native planner
  plans a near-full loop to fix the heading (measured 346, 361 and 392 deg of turning). The gyro under-reads by 2.78 %,
  so a loop that size ends about 10 deg off, 30+ mm to the side, which the firmware align cannot remove.
- **`C2:dock-near-turn`** (commits 4c664a5f, e88493d9): inside that box, with the heading off, he turns in place to the
  pre-dock heading instead of driving the planned loop (Vector's design for small corrections; no engine counterpart).
  It fired on robot runs at 25.3, 5.7 and 1.4 deg off and each line-up then succeeded.
- **Seating after a ramp-lip stall** (commit b11971ff). The operator watched him get up onto the ramp and stop: the first
  seat reverse ran only the engine's leftover distance plus 15 mm, which wheel slip had already used up. It now runs the
  engine's full 120 mm backup (0x0054E7A8), which ends on contacts. A seat that still fails no longer ends the dock: he
  does the engine's forward retry drive (0x0054E3D4..0x0054E3E8), turns back and lines up again within the retry budget.
- **Result:** after the change, 4 angled starts (both sides, 5-8 cm off axis, about 20-30 deg) all seated, one request
  each. Two needed in-request retries (axis refusals at 33 deg, a lost marker). The lip-stall seat path was not hit
  in those four; before the change it failed three times out of three.

Open: the 33 deg axis refusals came after a drive-to that ended inside the box with dy = 27 mm; the box allows that,
the turn would not reach the ramp from there, and the re-line-up fixed it. Watch whether it repeats.

**Late 12-09: seating at the ramp lip (commits 1a343295, a519310d).**
- **The docking set is on at MCP startup** (charger-dock, charger-memory, marker-plain-retry, dock-gap-bridge,
  dock-ignore-pitch, charger-consensus, dock-turn-scale, dock-axis-check, dock-near-turn); each stays `--c2-off`-able.
- **The lip stall is a push problem, not a distance problem.** With one tread nearly stopped at the lip, a 120 mm reverse
  at the engine's 30 mm/s spun the wheels (full distance by odometry, no contacts). The operator saw him almost on; his
  cliff reaction's quick back-up then seated him. Cliff detection stays on during docking by design.
- **Fix, Vector's design:** BehaviorWiggleOntoChargerContacts (back 15 mm at 100 mm/s, done on contacts; forward 6 mm at
  120 mm/s), up to three times, then the engine's forward retry and a fresh line-up. Drive-to retries 3 (Vector goHome).
- **Robot:** two angled starts seated, one request each; the second stalled at the lip (0.8 mm of the reverse left) and
  the first wiggle seated him. Tonight's total since the near-turn fix: 6 of 6 angled starts seated.
