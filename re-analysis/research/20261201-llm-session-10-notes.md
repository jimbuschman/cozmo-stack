# LLM session 10: session 9 fix checks (2026-12-01)

**Operator:** present. **Driver:** Claude, over stdio MCP.

**Bundle** (kept local): `re-analysis/acceptance/hardware/20261201-075021-LLM-SESSION/`. The 074849 bundle is the pre-`/mcp` start, when the robot was asleep and unreachable.

**Head:** d64b8db8. Build 06:33 local; bridge started 07:48.

**Setup note:** at the start, the PC's Cozmo adapter ("Wi-Fi 2") had joined the home network instead of `Cozmo_544A52`, and Cozmo's AP was not visible (asleep). The operator woke him and ran `/mcp`.

The operator's checklist for this session:
- the diagonal desk edge;
- a full dock;
- say-text while he sees your face;
- turning toward or approaching an image point a few seconds after looking;
- explore with you in view;
- get_map with the map picture.

## Results

| Check | Result | Evidence |
|---|---|---|
| Diagonal desk edge (K1) | **PASS** | About 35° approach at 20 mm/s. `StoppingDueToCliff`, `C2:cliff-hold-still: holding animation body`, `HandleCliffEvent.Detected … 0x03`, `C2:cliff-tipover: advancing native front-cliff retreat before reaction animation`, `DriveStraight [3000151]`, `Undetected`, hold released, SUCCESS. About 0.2 s from detect to retreat. No tip-over, no RobotPickedUp, reaction over in about 2 s. |
| Image point after a delay (V1) | **PASS** | imageId 3216 used 17 s after capture; accepted. The keyboard moved from x=20 to the centre (expectedPixel x 141); physical verified. approach-image-point toward the charger also worked (150 mm, 20 sightings). |
| get_map with picture (M1) | **PASS** | The reply was bounded: `limit 64`, `detailLimit 8`, `omitted: regions 315, roomMaps 17, rememberedHazards 1074`. The picture is correct: robot, charger, explored grey, edge marks, Jim's face marker about 1 m ahead, faded old layers. |
| Explore with face in view (X1) | **PASS** | `time limit reached` at 60 s, 2 legs completed, a third started. Jim was recognised mid-scan (13:52:03) with no AcknowledgeFace interruption. Charger sighted 99 times. The reply was bounded (8 hazards, 74 omitted). |
| Say-text while seeing a face (S2) | **PASS for face / NEW ISSUE** | "Hmm, I wonder where my cube went? …" picked **CodeLabWondering** (similarity 0.77; 0.25 in session 9: E2 fixed). Jim was recognised 4 s in, 67 recognitions during the speech, and no face reaction interrupted it. **But** the speech gesture `anim_meetcozmo_sayname_01` rocked him on the charger: off-charger 13:51:07.145, on-charger 13:51:07.685. That fired PlacedOnCharger / ReactToOnCharger, which cancelled the speech at about 9 s and started the sleep countdown. See N1. |
| Full dock (D1) | **FAIL** | Three tries; the C2 viewing approach failed each time, before the heading check. See N2. |
| Pet verification (bonus) | PASS (observation) | A real cat was right in front of the camera at session start. No ReactToPet. |

## Findings for the code side

- **N1. Speech gestures can rock him off and on the charger contacts, and PlacedOnCharger then cancels the speech.**
  - The speech face-lock (FacePositionUpdated) works.
  - Consider also holding PlacedOnCharger (or the charger contact debounce) while C2 speech runs on the charger, or using a lift- and body-safe gesture when on the charger.
- **N2. The C2 charger viewing approach fails from good positions; the new heading check is never reached.**
  - Try 1: from the cliff edge. `Ready -> Failed` (PATH_PLANNING_FAILED_ABORT 0x03000013); the start is surrounded by fresh Cliff cells. Reasonable, but the failure reply was enormous (N3).
  - Try 2: from 18 cm, −4°. Path planned and followed, then `FAILED_TRAVERSING_PATH` (0x04000002) after about 5 s; no cliff or unexpected-movement event.
  - Try 3: from about 15 cm, square and centred (imageId 7674 shows an ideal view). `PathComponent.Update.Planner.Collisions.ReplanFail: Planner returned a path with obstacles, can't get valid fallback plan`, then waited 30 s, then `TIMEOUT` (0x03000018).
  - The camera showed clear desk between him and the charger. Suspect remembered obstacles near the dock (InterestingEdge from cables beside the charger, today's cliff cells, the charger footprint plus padding) blocking the viewing pose or path.
  - The charger pose in that sighting had roll/pitch noise (q1 0.14, z +8 mm), which may also skew the viewing target.
  - The session 9 change "bound retained visual edges at the dock" seems not to cover this.
  - Last-resort workaround (session 9, operator-guided): visual centring, an exact 180° turn, and a short back-in.
- **N3. go-home failure replies are still unbounded.** The `report.plannerContext` dump with every native cell exceeded 166,000 characters (truncated) on try 1. The bounding job covered map, explore and context, but not go-home/mount `plannerContext`.
- **E1 (still open).** The client's `say-text` schema still exposes only `text`, after a fresh `/mcp`. The named-trigger parameter isn't reaching the tool list.

## Free driving on the living-room floor (operator: "use it however you want")

Claude drove Cozmo across the living room, carried the LED lamp, then tried to find the operator and drive back to them. These are observations, not pass/fail checks.

**What helped:**
- The `get_map` picture. It showed the trail he had driven, which gave the route back at a glance.
- Short drives with a camera check after each one.
- The headlight in dark spots, such as under the desk.
- turn-toward-image-point, to centre the operator once Claude saw them in a frame.

**What was missing:**
- **L1. Carrying and looking up conflict.** With the lamp at full lift (92 mm), any upward head angle gives an all-black frame, so no face search is possible while carrying. Options:
  - a carry height or head range that keeps a view;
  - a "set down, look, pick up again" helper.
- **L2. No way to find a person beyond about 1 m.**
  - `search-for-face` timed out across the room; the operator was out of detection range.
  - At the operator's feet, the operator was plainly visible in the frame (backlit, about 1.5–2 m), but the engine reported no face.
  - Claude found them by eye.
  - Suggestion: a slow panorama tool that returns a few frames for the LLM to look through.
- **L3. The map drifts and never recovers.**
  - The operator moved the cable after Cozmo got stuck on it; tread slip and bumps against boxes added more.
  - Together these put the pose off by roughly 20–50 cm.
  - Following the trail back led into furniture, and the operator had to give turn directions.
  - go-to-pose back to the start: PATH_PLANNING_FAILED_ABORT. Driving was manual from then on.
- **L4. Reuse saved maps (operator idea).**
  - Archived layers are already kept (the faded panels).
  - Add a way to re-anchor one to the current map: through a known landmark (charger, cube), or through an operator or LLM hint ("you're back at the table start").
  - That would also fix L3 after a slip.
- **L5. Floor obstacles.**
  - A cable high-centred him, and UnexpectedMovement cancelled drives while he rubbed along a box (left tread 42 mm/s, right 134 mm/s).
  - Wanted: guidance or a helper for crossing low obstacles square-on, and for backing off.
- **L6. Misreads from low, dim views.** Up close, binder clips, a cart, a keyboard and a box were each mistaken for furniture or rooms. The headlight helped; colour state in `get_context` would help too.

## Carried over

- Bridge worker restart test: still not run (needs HTTP mode).
- C1 (charger detection after docking): not re-tested. Detection worked throughout today, but he never docked on his own, so the "after a dock" condition never came up.

## Appendix: the driver's own feedback after the session (relayed by the operator)

What works well:
- approach-image-point is the most natural way to drive; with a picture usable for 60 s there is time to decide.
- The colour camera makes a big difference: in grey the binder clips looked like chairs and the cart like a toy; in colour, one move closer, both were right. Make colour the default for LLM sessions.
- The infrared headlight helps with things close by in the dark.
- get_context is compact and useful.

What's missing, most useful first:
1. A look-around tool: one call returning 4-8 pictures with the heading of each. Each direction now takes two calls (turn, then picture).
2. Distances: estimating distance from where things sit in the picture is often wrong. A floor distance for a pixel, or an approach that stops 5 cm short of a point.
3. Labelled places: "remember: binder-clip box here", later "go to the cart"; labels on the map picture.
4. Explore is built for the robot's habits: on the floor it spent 45 of 60 s in face-search look-arounds with the head up and drove one leg, and returns no pictures. Look low, drive more, hand back a few pictures.
5. Too much noise: about 70% of what is read is routine action-completed chatter in replies and events. A quiet mode or a one-line summary per action.
6. The camera colour setting is not shown in get_context; after a reconnect the mode is unknown.

Overall: a room can now be explored alone; the main costs are the calls to look around and guessing distances.
