# LLM robot session 2026-12-10 (manager, late evening)

Bundles: 20261210-000341, -000900, -001428 (all `-LLM-SESSION`). Bridge from `CozmoC2Settings.McpStartup` (docking set on).

## Results

| # | Test | Result |
|---|---|---|
| 1 | Light reached from an old sighting (CUSTOM-OBJECT-STALE-1) | **Pass** (65 s old) |
| 2 | Light moved away: marked missing, go-to-object refused | **Pass** after a fix (see 2) |
| 3 | Docking from straight, left and right | **Pass** 3 of 3; no ramp-lip stall, wiggle not exercised |
| 4 | Light pickup, hold confirmation, put-down | **Pass**; `held: confirmed` by firmware lift-load |

## 1. Old sightings

- The 2 s freshness gate on go-to-object / turn-to-object is gone. A custom object is used from its last located pose, as the
  engine's DriveToObjectAction uses a cube's (goal from the located pose, 0x005590AE).
- Robot: last seen at t=37410, go-to-object 65 s later drove to it and re-saw it on arrival.

## 2. Missing, and the camera-relation bug

- First run (-000341): the engine forgot the light on arrival (two should-be-visible misses, `MakingUnknown`), but our
  `custom-object-missing` never fired.
- Second run (-000900), with a log line added: the missing check said `IsVisible` with the light 99 degrees to his side, while
  the engine's own check on the same frame said `BehindCamera`. It fired a false missing 2 s after he turned away.
- **Cause:** the check composed `camera.Pose.Inverse()` with the marker's pose as if the camera pose were a world pose. The engine
  relates marker to camera through the pose tree (KnownMarker::IsVisibleFrom, marker wrt camera at 0x0087E504).
- **Fix:** use the owned-pose path; NOTHING_BEHIND (the last test, 0x0087E87A) counts as visible, since our check needs nothing behind.
  A side-on test case fails on the old code.
- Third run (-001428): no missing while turned away (8 s); missing 2.2 s after he faced the empty spot; go-to-object then refused.

## 3. Docking

- Dock 1 started 112 degrees off; drive-to used 2 of its 3 retries, then seated.
- Dock 2: one tread slipped near the top (wheels -1.5 / -43 mm/s); the engine's continued backup seated him.
- Dock 3: clean.
- None stalled on the ramp lip, so the wiggle (a519310d) still has one robot run (2026-12-09).

## 4. Light pickup

- `pickup` returned `held: confirmed`, `verification: firmware lift-load reported while carried`. The 12-08 gap (`held: unconfirmed`)
  is closed by the existing lift-load path. Put-down confirmed by the marker re-seen at the target.
- **Observation, not traced:** when he first re-saw the light at its new spot, the first few `object-seen` and the
  `custom-object-seen` reports carried the old pose (and an off-image rect, imageX -287); about 0.3 s later they carried the
  new pose. Possibly the engine's pose confirmer holding the located pose until the new one is confirmed. Not checked against the
  binary; matters only to a driver acting on the very first report.

## 5. Explore rebuilt on Hiking (EXPLORE-STOCK-1, built; robot check pending)

- **Cozmo's way:** the Freeplay Hiking activity. LookInPlaceMemoryMap turns in place toward unknown sectors;
  VisitInterestingEdge drives only to vantage points 105-110 mm from ground edges the camera has already seen, at 50 mm/s
  (Hiking_visitInterestingEdge.json). He does not drive into unseen ground. ReactToCliff is the backstop.
- **Vector's way, read only:** Exploring samples goals within 0.5 m, prefers unknown ground (known accepted 40%), drives at
  120 mm/s, stays within 2 m of the charger, rejects goals across a remembered cliff (hard within 100 mm, falling off to 600 mm).
  Not used: it drives into unseen ground and leans on four cliff sensors; Cozmo has one front sensor, which is how the retired
  frontier legs tipped him off the desk.
- **Build:** `explore` turns Freeplay on if off, requests Hiking for maxSeconds, watches, reports behaviours, path, displacement,
  cliffs and sightings, and turns Freeplay back off. C2:explore-hiking, on at MCP startup, off in baseline.
- **Known stock behaviour to watch for:** VISIT-EDGE-LOOP-1 (12-02) saw VisitInterestingEdge start and end four times in a second
  with no engine cooldown; C2:visit-edge-backoff is off since the stock reset. And Pounce outscores edge visits when it sees motion
  (hiking.json 3.1 vs 1.25), so a short run may be mostly looking.
- **Robot check:** floor first, 60 s, covers ground with no fall; then the desk with the operator there.

## Evening: explore on the desk, edges as walls

- **Roam (C2:explore-roam)** replaced Hiking as `explore` (operator: Hiking "spin in circles"; no human driver to pick floor or desk).
- **Two falls off the desk** with roam. Both: the cliff sensor stopped him, then he tipped onto his face during the stock cliff reaction. The first was a path that swung back over an edge he had just hit: Cozmo's planner avoids only cubes.
- **Built:** C2:cliff-edge (one hit marks 200 mm of edge each side; planner treats it as a wall); C2:edge-walls (camera-seen edge runs of 60 mm or more are planner walls for every drive; specks and cells under him are not); roam picks only spots reachable without crossing a wall, and its stop reason counts why spots were rejected; the straight-line goal check was dropped.
- **Seen on the robot, not yet fixed:** "unexpected movement" fires when he hits something beside or behind him mid-turn (rotation stops dead, wheels keep driving), which cancels the drive and adds an obstacle in front.
- **Operator direction:** the goal is a body for the AI, not desk roaming or a Cozmo recreation. Next: run cozmo-mind with him and fix what it actually hits.

## Night: cozmo-mind on the floor with the light (operator present)

Operator direction, restated: the goal is an autonomous AI body, not a recreation of Cozmo; no narrowing to a
checklist; the mind must be in charge and must have the map; the operator should not have to supervise.

What failed, and the cause found in each run's logs:
- **Light not pickable by the mind:** the mind's pickup goals took only cube IDs. Fixed in cozmo-mind.
- **Pickup refused, "fresh grip-marker observation":** a 2 s freshness gate. Fixed by admitting a remembered sighting, as a cube's is (f9c2a41c).
- **Light marked missing seconds after being seen:** the C2 missing check used no image-border pads, while the
  engine's own check (CheckForUnobservedObjects, pads 24 px) said OutsideFieldOfView. Fixed (7a9a87e3).
- **Mind never knew what the light was:** list-custom-objects nests its answer under `report` and the mind read the
  top level. list-places had the same bug. Both fixed in cozmo-mind.
- **"Carry" set the light straight back down:** cozmo-mind now keeps holding a custom object on carry.
- **He flipped over holding the light:** the speech expression's anim_reacttocliff_wheely_03 drove him backwards and
  his pitch went to -70 deg. Animations now lock the body and lift tracks while carrying (C2:carry-guard, 9c707d5d).
- **He drove into the same spot repeatedly:**
  - the mind never read the map (nothing called get_map);
  - approach-image-point and drive-straight ignored the memory map;
  - the map reset 4 times in one run.
  The mind now gets a per-direction map summary each turn. Straight drives stop short of known obstacles and drops
  (C2:map-guard, d2ce4cda, 742e49ac). The light is a localization landmark, so an old map is kept and rejoined
  (C2:custom-localize, d5c7cd35).
- **He spun in circles:** repeated full-turn scans. cozmo-mind no longer turns again at the same spot within 3 min,
  and drops a want after 4 tries that get nowhere.
- **He sat idle after finishing a want:** the idle turn came after 120 s. It now comes after 20 s and asks for a new
  want of his own.
- **The mind could only pick from a fixed goal menu:** cozmo-mind now has use_body, so it can call any body tool
  directly in its own order and see each result. Its prompt lists the tools and their required arguments.

Not yet robot-tested: all of the above after f9c2a41c. The charger is still not a cross-origin landmark (deliberately
same-origin only in C2:charger-localize).
