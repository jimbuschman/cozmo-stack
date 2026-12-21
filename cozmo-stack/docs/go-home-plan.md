# Go-home plan (for the operator to approve before any code)

The map gets him to the staging spot; the marker does the dock. Any failure sends him back to the staging spot. After a few tries he tells the mind what happened. No hidden fallbacks, and no docking from wherever he happens to be.

**Staging spot:** 17 cm straight out in front of the charger, facing it. Tonight he saw the marker from there 8 times out of 8.

## The sequence

1. **Get ready.** He holds Freeplay and the mood reactions for the whole trip, and turns auto exposure on (if someone set the camera by hand, he leaves it and says so).
   *Worked:* the first report line gives the camera setting.

2. **Where am I?**
   - **On the charger already:** reports docked.
   - **Placed** (room position known within 25 cm): goes to step 4.
   - **Unsure or lost:** goes to step 3.

   His room position is never wiped, only widened (rule 7).

3. **Lost: one look.** He turns once around where he stands, looking for the charger. If the room is bright enough, he also looks for places he knows.
   *Worked:* he is placed again; goes to step 4.
   *Fails:* he reports "lost", with how he got lost and the camera facts. No spinning at several spots.

4. **Drive to the staging spot** using the room map.
   *Worked:* he is there, facing the charger.
   *Fails (blocked, bump, no route):* that counts as one try; back to step 2.

5. **Stop and look.** He puts the head level and raises the lift only if it is in the camera's view. Then he looks straight ahead, then 25° and 50° to each side.
   *Worked:* he sees the marker; goes to step 6.
   *Fails:* he steps closer along the charger's axis, 30 mm at a time and at most 60 mm (no closer than 11 cm), looking the same way after each step. Seen: goes to step 6 from where he stands. Still not seen: he backs out to the staging spot and that counts as one try; back to step 2. Every look goes in the report with its distance, brightness, exposure, gain, lift height, whether the lift is in view, head angle and how sure he is of his position. He never backs on blind. (Added 2026-12-20, `docs/docking-plan-revision-2026-12-20.md` step 2. This is not the deleted "crossing toward the charger on a best guess": it starts only here, after the full look, and moves at most 6 cm.)

6. **Dock from the marker.** The engine's own mount runs from the staging spot: square up, turn, back on, check the contacts.
   *Worked:* the contacts close; reports docked.
   *Fails (lost sight, missed the ramp, bump, timeout):* that counts as one try; back to step 4.

7. **A cliff stop on the way:** he waits for the cliff reaction to finish (up to 20 s). If it left him seated, that counts as docked. Otherwise he goes on, or reports the cliff if it is still there.

8. **After 3 tries:** he reports each try and what ended it, how sure he was of his position, and the camera facts. The mind decides what next.

## What this does to today's go-home

**Deleted:**
- Docking from the map, which backs on from wherever the map says he is (tonight: off-axis from (-218, 56) and (-153, 130)).
- Handing over to the marker in the middle of a map dock. That happened 3 cm from the ramp, where the marker can't be read, and gave the "timed out re-observing" failures.
- The look from up to 4 spots, at two head heights.
- "Charger in sight: go straight to it" from wherever he is.
- Crossing toward the charger on a best guess and looking again.

**Kept:**
- Auto exposure for the trip.
- Lift raised only when it is in the camera's view.
- Head put back level.
- Freeplay and mood reactions held.
- His position never wiped.
- Waiting out a cliff stop.
- The engine's own marker mount and its retries.
- The planner's details in the report when a route is refused.

**Changed:**
- Every failure goes back to the staging spot, up to 3 tries. Today, failures fall through to the map dock.
- "Not seen" is judged only at the staging spot, with a 25–50° look. Today it is judged wherever he is, with up to 75°.
- When lost, one look. Places he knows are used only in enough light.
- Reports always include the camera facts.

**Open question:** at the staging spot, sure of his position to within about 5 cm but unable to see the marker, should he back on from the map from exactly there, or only report? This plan only reports.
