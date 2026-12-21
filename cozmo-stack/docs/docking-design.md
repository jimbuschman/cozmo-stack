# Docking design

The one-page shape of how Cozmo gets home. Every docking change is checked against this **before** it is made.
A change that contradicts a rule here is wrong until this page is deliberately changed (with the operator).
Written 2026-12-19 after a week of failure-by-failure patches produced contradictory rules.

## Rules

1. **The map gets him to the staging spot; the marker docks him.** The room frame is built from the charger
   (seat (30, 0) heading 180°, staging spot (-170, 0) facing it). The map's only docking job is to drive him to the
   staging spot. He never backs on from the map (operator 2026-12-20: back-ons from off-axis map line-ups, e.g.
   (-218, 56), are "docking from far away").
2. **Stage, look, dock from the marker; any failure goes back to the staging spot.** Drive to the staging spot, stop,
   look (straight ahead, 25° and 50° either side), and only on seeing the marker run the native mount from there.
   Lost sight, missed ramp, bump, timeout, staging spot not reached: back to the staging spot, up to 3 tries, then
   report. Not seen from the staging spot, he steps closer along the charger's axis (30 mm at a time, at most 60 mm,
   no closer than 110 mm), looking after each step; still not seen, he backs out to the staging spot and that is one
   try. He never backs on without having seen the marker. The full sequence is docs/go-home-plan.md
   (operator-approved 2026-12-20; the step closer added the same day, the operator leaving the call to the reviewer:
   docs/docking-plan-revision-2026-12-20.md step 2).
3. **Set the camera up to see before looking.** Lift high enough that anything mounted on it (the operator's light)
   is clear of the camera and lights forward; exposure the marker can be read at (the light saturates the marker at
   auto exposure; ~20 ms worked). Restore whatever a reaction (bump animation) changed before each look.
4. **Use the best information available, never wait on one source.** Line up from the marker when it reads cleanly
   (the two pose answers agree, or one fits ≥3× better), otherwise from the map. No rule may demand a newer sighting
   than an earlier step was allowed to fall back from (the 5 s re-look vs 2 s freshness contradiction).
5. **Back on with enough speed to climb** (60 mm/s, faster after a miss), check charging, and if not seated, back
   out to the staging spot and retry. A miss is information for the next attempt, not a reason to give up.
6. **Report, don't decide.** Every stage says what it used (marker / map / last sighting), how sure it was
   (map sigma, sighting age) and why it failed, so the mind (and the operator) can see it.
7. **His room position is never discarded, only widened and corrected.** No event wipes it: not a tip, a tread off
   a rug edge, a slide, or a real pick-up and carry. The engine starts a new origin when he leaves his treads (native
   behaviour for a robot with no room map); the room layer does not inherit that. Back on his treads within a
   moment he is where he left them, a little less sure; after seconds in the air (carried) the pose where he left
   them stays his best guess with wide uncertainty (about a metre, heading unknown). Past the "lost" line he does not
   dock from that guess (rule 1: trustworthy); he places himself again by looking — the charger, or views he knows —
   from more than one spot, and reports how he came to be unsure (rule 6). (Seed 281, 2026-12-19: 0.2 s in the air
   off a rug edge wiped his pose and every later trip failed "no room-map pose".)

## Before any docking change

- Which rule does it serve? Does it contradict any rule? If it adds a refusal or a wait, which rule allows it?
- Is it a fix for one observed failure, or does the failure show the design is missing something? If the latter,
  change this page first.
- Measure it: frame regression test (`MarkerFrameRegressionTests`) for vision, unattended trials for docking,
  with a one-minute check first that he can see the charger.
