# LLM robot session 2026-12-07 (manager)

Bundles:
- 20261207-072720-LLM-SESSION: tests 1, 5, 6, 8, the light;
- 20261207-073910-LLM-SESSION: the refused second bridge;
- 20261207-074234-LLM-SESSION: test 9 and heading-scale.

This run checked the fixes merged on 2026-12-06/07: outcome confirm, desk edge, desk boundary, quiet state, world facts, mark gone, custom pickup, find person and heading scale.

## Results

| # | Test | Result | Evidence |
|---|---|---|---|
| 1 | Go home from 25 cm and 40 cm | **Fail** | 25 cm: PATH_PLANNING_FAILED_ABORT. Log: "planner imported 103 hard cliff/keep-out/unverified edge"; the start was in collision with unverified desk-texture edges. 13 cm: ReplanFail "path with obstacles", TIMEOUT after 30 s. Queued **C2-DESK-EDGE-2**. |
| 2 | Light: redefine, pick up, look while carrying, put down | Partly run | Redefined: box 27×44×44 (depth×width×height), 16 mm marker, change "redefined". The pickup needs the planner, so it waits on C2-DESK-EDGE-2. |
| 3 | Held: confirmed / unconfirmed | Not run | Needs the planner. |
| 4 | Desk boundary | Dropped | Operator decision: Cozmo learns the desk himself, with no hand-fed outline. Folded into C2-DESK-EDGE-2. |
| 5 | Mark gone, re-find | **Pass** | The engine cleared cube 3 itself on the cube's own motion report, and mark-gone on 3 was refused with "not located". Mark-gone on stale cube 1 (last seen 14 cm up, in the operator's hand) was confirmed after the manager looked at the empty spot. The object-pose-lost event says source driver-judgement and gives the reason. look-around then re-found cube 3 at (227, 175). |
| 6 | Find person, operator seated | **Fail** | The neutral and 40° scans ran, then not-found. At scan stop 3 the face was half out of frame (image 6983, processedModes without 4). Once centred, it was detected at once and recognised as Jim 0.2 s later. Queued **LLM-FIND-PERSON-3**. |
| 7 | Explore 60 s | Not run | Needs the planner. |
| 8 | Quiet state | **Pass** | The default get_state is about 1.3 KB; detail:"full" returns everything; no frontier-nearby event all session, including 30 s still. Gaps: the get_state schema doesn't list `detail`, and since no frontier event fired, the throttle itself wasn't seen working. |
| 9 | World fact survives restart | **Pass** | Fact c3169a45 was listed after the bridge restart. |
| — | Heading scale on (`--c2-off heading-scale` removed from .mcp.json) | **Pass** | Factor 1.028, 2 corrections. Four 90° turns came back square to the charger (marker x about 160 → 165 px), still localized, no overshoot. Two turns reported "physical not verified: fresh robot state does not confirm the requested postcondition" although the end pose matched; worth watching. |

## Other findings

- **Old bridge kept the robot after `/mcp` reconnect.**
  - The 07:27 bridge stayed alive and reconnected through link-reconnect.
  - The new bridge's first connection was refused (ConnectionRejected), and it never retried.
  - Queued **MCP-EXIT-ON-CLOSE-1**.
- **His map was off by 4–5 cm.**
  - The charger was about 13 cm away by the operator's measurement; the map said 176 mm.
- **The room camera at 192.168.0.244 refused connections** (error -138), as it did on 2026-12-06.
- **Battery (from RobotState F0 in the bundles):**
  - full on the charger: 4.74–4.76 V;
  - after leaving the charger: about 4.0 V;
  - no sign of a failing battery;
  - the 12-06 "still charging after hours" reading was a contact flicker; the charging flag had already cleared at 10:13 local.

## Operator decisions

- Cozmo learns the desk edge himself (C2-DESK-EDGE-2): edges seen only by camera are crossed slowly; cliff-sensor hits become stored edge points anchored to the charger. No manual outline; the operator is the only user.

# Evening session 2026-12-07 (manager)

Bundles:
- 20261207-191816-LLM-SESSION: test 1 with heading-scale on;
- 20261207-192123-LLM-SESSION: the main run, heading-scale off;
- 20261207-194109-LLM-SESSION: the refused baseline bridge;
- 20261207-194308-LLM-SESSION: the baseline mount.

## Results

| # | Test | Result | Evidence |
|---|---|---|---|
| 1 | Go home from 25 / 40 cm | **Fail** | No more walling-in: planning worked. Docking failed every time. With heading-scale on, pose writes landed mid-path and mid-dock (C2-HEADING-SCALE-3). With it off, the 180° mount turn ended 10.2° off and he backed into the side of the charger (pitch min -6.6°). From a clean square start 20 cm out, the line-up starved and failed twice: 6 signals in 5.8 s. **DOCK-SIGHTINGS-1.** |
| 2 | Light pickup, held confirmed, look while carrying, put down | **Fail** | Two tries, both NOT_CARRYING_OBJECT_RETRY. Try 1: FinishedPathButErrorSignalTooLarge_2, then TooManyDockingFails. Try 2: Hanns manoeuvre, lifted, then lost the light. He pushed the light 3-7 cm each time. Same docking cause. |
| 3 | Missed pickup says unconfirmed | **Half pass** | Both misses reported `held: unconfirmed`. The confirmed half needs a successful pickup. |
| 4 | Explore 60 s on the desk | **Fail, robot fell** | Run 1: legs aimed 400-700 mm into an unmarked mug and were stopped by UnexpectedMovement. Run 2: a leg toward an unlooked frontier went over the edge. The cliff was detected 150 ms before he started falling; he landed on his face and the operator picked him up. **C2-EXPLORE-DESK-1.** It was also the manager's mistake to run explore on this desk; it won't be run there again. |
| 5 | Desk edge, slow drive | Not run | Held after the fall. |
| 6 | Find person, seated | Not run | |
| 7 | `/mcp` twice gives one bridge | **Pass**, then fail later | Passed early in the evening. At 19:41 the 19:21 bridge survived `/mcp` and the new bridge was refused. **MCP-EXIT-ON-CLOSE-2.** |
| 8 | Fresh map, saved places return | **Partly** | C2:map-fresh-origin started fresh origins on leaving and returning to treads. After re-seeing the charger, `chargerAnchorRefound` was true and the saved surface boundary was anchored and applied. Saved places were not listed. |

## Docking: what was measured

- **Corrections are starved in every session, not just tonight.**
  - The robot gives up after 0.5 s with no DockingErrorSignal (0x48).
  - Measured signals per second, between dockWithObject and PickAndPlaceResult:

    | Session | Signals per second | Longest gap |
    |---|---|---|
    | 12-04 | 1.5-7.2 | 1.26 s |
    | 12-06 (8 docks lined up) | 0.9-8.0 | 0.91 s |
    | 12-07 evening | 0.5-7.7 | 1.16 s |

  - So the line-up stage was equally flaky on the good days.
- **With `--baseline` (all C2 off), from a clean square start 18 cm out, the native MountCharger also failed.** It failed earlier: VisuallyVerifyObject returned VISUAL_OBSERVATION_FAILED while 18 charger-seen events arrived in the same 6 s.
- **The Vector comparison's main cause doesn't apply tonight.** It proposed position corrections landing mid-dock. Heading-scale was off all evening, and no 0x45 landed inside a robot-side dock; one did go out 0.03-1.8 s before every charger dock. Kept as hygiene: C2-DOCK-NO-CORRECTION-1.
- **Not the cause:**
  - camera exposure, which is maxed (67 ms, gain 3.98) in every session, good and bad;
  - the obstacle-memory log flood, which 12-06 had more of;
  - start position alone, since the clean start also failed.

## Manager errors this session (corrected)

- Fired go-home, mount, pickup and explore from poor positions and repeated them without repositioning. That is against the bridge's own instructions.
- Claimed a second charger on the desk. There is one; the operator corrected it.
- Claimed tonight's sightings were worse than 12-06. The measurement above shows they were not.

## Other

- **Battery:** 3.98 V off the charger at 19:21, 3.87 V at 19:43. No sign of a bad battery.
- **Room camera:** 192.168.0.244 still refuses connections (-138).
