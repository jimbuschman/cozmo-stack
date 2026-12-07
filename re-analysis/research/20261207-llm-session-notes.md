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
