# Vector source vs Cozmo: localization and the map (2026-12-04, manager)

**Source:** the Vector source, a local reading aid only, authority 6. The terms are as in `20261204-vector-docking-compare.md`. Every Cozmo claim below cites `libcozmoEngine.so`.

**Question:** how does Vector keep its map, relocalize, and correct drift? Our C2 map memory keeps hitting bad rejoins (sessions 12 and 13), heading drift (3% per turn) and positions that smear.

## What Vector does (engine/blockWorld/blockWorld.cpp, engine/robot.cpp, engine/charger.cpp)

1. **It localizes to the charger, and only to the charger.**
   - `AnyRemainingLocalizableObjects` filters to `Charger_Basic` ("only allow charger").
   - In the observation update (blockWorld.cpp ~880..935), the robot localizes when all of these hold:
     - it is not localized, or it has moved since it last localized;
     - the camera is not moving and was not moving at the frame time;
     - a charger was observed.
   - If a charger already exists in the **current origin**, Vector compares the two poses with `IsSameAs` at the charger's same-pose tolerance (half its length, width and height; charger.cpp:245). If they agree, it calls `LocalizeToObject` on the existing charger. That corrects the robot's position and heading.
   - Objects seen in the same frame are re-posed relative to the corrected robot.
   - If no charger exists yet, it just records that the robot is localized to the new one.
2. **No relocalizing across origins.** The comment reads: "VIC-14462: we no longer relocalize to objects in other origins due to rejiggering bugs, and the map timing out anyway".
3. **On delocalization (pickup), it starts afresh.** `OnRobotDelocalized` clears the located objects and creates a new memory map for the new origin. A sanity check allows "at most 2 origins".
4. **Placed on the charger after a pickup, it also starts afresh.** blockWorld.cpp ~1544 (paraphrased): it could localize to the existing charger, but this probably means someone picked the robot up and put it on the charger, so the world has changed enough to start anew. Only the charger's object ID is carried over.
5. **The correction reaches the robot.** `LocalizeToObject` sets `_needToSendLocalizationUpdate`, and `SendAbsLocalizationUpdate` sends the corrected pose to the robot (robot.cpp ~1792, ~1892). It does not localize while the robot is off its treads.

## Cozmo 3.4

- **The charger cannot be used for localization.** Charger `CanBeUsedForLocalization` at 0x004EA66E is `movs r0,#0; bx lr` (`20261204-docking-session-findings.md` item 3).
- **Cozmo localizes to cubes instead,** within an origin and across origins: the stack's LocalizeToObject path, 0x005154B0, already built and settled (M11-043).
- **Delocalization keeps the other origins** so that a later cube sighting can rejoin them.
- **Our C2 map memory goes further:** it archives layers across sessions and rejoins them through the charger and saved edges. C2-MAP-REJOIN-GUARD-1 and C2-CUBE-MOVED-MEMORY-2 have bounded that.

## Reading

For Vector, Anki chose **one fixed anchor** (the charger, which does not move) **and short-lived maps**, over the rejoinable multi-origin map. They dropped rejoins because they were buggy. That is the problem we keep hitting.

**What to adopt now, under C2:**
- **Charger localization within the current origin, with Vector's gate.** Every time he sees the charger after moving, his position and heading snap back. This fixes heading drift near home, which is exactly where docking needs it, with no calibration. It complements C2-HEADING-SCALE-1 and C2-DOCK-VECTOR-1: the heading is corrected at the viewing pose, before the drive-in.

**For the operator to decide:** whether C2 map memory should move to Vector's model, or keep a persistent map with tighter rejoin rules.
- **Vector's model:** fresh maps after a pickup; only the places, custom objects and charger carry over, re-anchored to the charger.
- **A persistent map with tighter rejoins:** fixed wall markers or the charger only.

Queued: C2-CHARGER-LOCALIZE-1.
