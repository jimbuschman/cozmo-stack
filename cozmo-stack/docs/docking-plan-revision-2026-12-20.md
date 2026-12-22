# Docking plan revision (proposal, 2026-12-20)

**Status: proposal.** Steps 2 and 3 change rules 1, 2 and 4 of `docs/docking-design.md` and step 5 of
`docs/go-home-plan.md`. Those pages are not edited by this proposal. The operator approves each rule change before
its code is written; the approved wording then goes into those pages first, as `docking-design.md` requires.

## Results of the checks (2026-12-20, run on the robot PC) and what replaces steps 1–3

**Steps 1, 2 and 3 below are withdrawn.** The checks disproved the readings they rested on. They stay in this file
as the record of what was proposed. No rule in `docking-design.md` or `go-home-plan.md` changes.

| Check | Result | What it disproves |
| --- | --- | --- |
| 0a | Seed 331: auto exposure was at its maximum (67 ms, gain 3.98) before the trip and through every look. No `C2:exposure-markers` lines. | "Exposure was stuck at the 16 ms default" and "the looks fell on a mid-sweep frame". Step 1 would change nothing. |
| 0c | Marker 35×25 and 31×23 px at the staging look, against 31×22 expected. He was in the right place, square on. The detector found no quad in 0 of 345 frames. | "He was too far out" and "the map was wrong". Stepping closer (step 2) does not address what failed. |
| 3a | 97 reverses, 41 seated. No line-up figure separates docks from misses (0.41–0.60 where 0.5 is a coin flip), by the marker or by carried heading. Carried heading was off by a median 5.1° against the seat, the marker by 5.4°. | "The line-up angle decides the reverse" and "carried heading is good to 1–2°". Step 3b is not built. |
| 0b | Not run: robot disconnected. | |

What the results do show:

- **Stage A is a detection failure on a marker of normal size.** In those frames the marker's bright parts are
  100–116 and everything around it is about 10; the frame mean is 23.
- **Stage B is not what loses reverses.** He starts the reverse about 8° off the axis whether it seats or not.
- **Stage C, the climb, is the open question**, as the 12-18 review said.
- Rule 3 of `docking-design.md` already records that the light on the lift made auto exposure the wrong setting and
  that about 20 ms worked. Go-home step 1 turns auto exposure on. Seed 331 ran at auto: 67 ms, gain 3.98.
  Whether that contradiction is the cause is what N2 measures.

### N1. Where does the marker die in the detector? (Opus, offline, no stack code change)

On the 345 seed-331 frames, and on an equal number of frames from a session where the marker did read at the same
distance, count how far the marker's region gets through each detector stage: binarize, connected component, size
filter, solid/sparse filter, hollow filter, quad fit, contrast gate, decode. Save the binarized image for three
frames of each set.

- **Report:** one table, stage by stage, failing set against reading set. The first stage where they part is the
  cause. No fix is proposed until that table exists.
- One thing to look at in the binarized images: whether the marker's dark border is its own closed ring, or has
  merged with the dark surroundings. **[inferred]**, not a finding.
- The ×4 result (6 of 345) is too weak to act on. Scaling 8-bit pixels also clips the bright parts, so it does not
  show an absolute-brightness threshold on its own.

### N2. Which camera setting reads the marker? (Opus, robot, about 10 minutes; includes 0b)

Robot placed by hand at the staging spot, still, room as at night with the lift light as usual. Auto exposure off.
For each of exposure 10, 20, 40, 67 ms at gain 1.0 and at gain 3.98 (8 settings): wait 2 s, take 30 frames, record
mean brightness, the marker's bright and dark values, and how many of the 30 decode the charger.

- Brightness differs between the two gains at the same exposure: gain works (answers 0b).
- One setting reads at 25 of 30 or better: go-home step 1 uses that setting when the lift light is on, as rule 3
  already asks. That is a rule-3 fix, not a rule change.
- No setting reads: N1's table decides what to do next.

### N3. What separates a seated reverse from a missed one? (Opus, offline, same 97 reverses)

Extend the per-reverse table with: reverse speed commanded and measured at the lip, start distance, pitch against
time (did he tilt, when, how far), wheel speeds against commanded (slip or stall), battery voltage, lift height,
which retry it was, and the miss type (never tilted, tilted with no contacts, contacts lost). Give the same
separation score for each.

- A figure scores 0.7 or above: that is the lead for stage C; bring it back to Fable.
- Nothing does: run step 5 below (the hand-placed climb test) when the robot is back.

### N1 and N3 results (2026-12-21) and the two follow-ups

**N1.** In the failing frames the marker is found as a quad in 39 of 85 and then fails to decode; the rest lose the
ring at binarize (19) or the hollow filter (19). The failing marker is dimmer (brightest 97–116, against 164–172 in
frames that read) although the frame as a whole is brighter. So the marker itself was poorly lit or poorly exposed
in seed 331; the detector is not parting from the reading set on anything but the image. The CLAHE pass found the
charger in 0 of 345 night frames that the plain and 2× passes read.

**N3.** No cause separates seated from missed. But the 97 "reverses" are not one kind of move **[code]**: the seat
stage issues wiggles of 15, 30 and 45 mm back at 100 mm/s
(`Manipulation/NativeDriveToMountChargerRunner.cs:116-117`). That matches the never-tilted reverses that end at
30 and 46 mm, and most of the 100 mm/s row. They are short by design and were counted as back-ons. Among the
60 mm/s reverses, 19 of 33 seated and only 4 never tilted; the main loss there is 10 that tilted and stopped
without contacts. Seated reverses tilt a median 14.1°, and the engine ends a back-on below −15°
(`ChargerActions.cs`, `MaxBackupPitch`).

**N4. Count by mount attempt, not by reverse (Opus, offline).** Label every reverse in `n3.csv` by what issued it,
from the log lines around it: main back-on, extended back-on, seat wiggle k of 3, back-on from the ramp edge.
Group them into mount attempts. Report:

- Main back-ons only, by commanded speed: seated, never tilted, tilted without contacts.
- For every main back-on that tilted and did not seat: what ended it (the action result code and the log line:
  pitch stop, lip stall, distance done, cancelled), its maximum tilt, and its travel.
- Seat wiggles on their own: how many attempts they rescued, and how many they left worse (twisted, off the ramp).
- Attempts that end seated out of all attempts, per day.

**N5. What differed in the frames that read? (Opus, offline).** For the 12-19 reading set and the seed-331 failing
set: exposure, gain and whether auto exposure was on (`SetCameraSettings` lines), lift height, and whether the
light on the lift was lit. For three frames of each: the marker's dark value and bright value, and the width in
pixels of the edge between them (sharpness).

N2 stays as written and is still the direct test, once the robot is connected. Run it with the lift light on and
again with it off.

### N4 and N5 results (2026-12-21): one fix and two more tables

**N4.** 66 mount attempts, 33 seated. No main back-on closed the contacts within its 120 mm: 25 seats came from
the extended back-on (contacts 300–400 ms after the main reverse ended) and 8 after the first seat wiggle. So the
main reverse is always too short for the place he starts it from, and every seat depends on a follow-up. The
follow-up is conditional **[code]** (`Manipulation/NativeDriveToMountChargerRunner.cs:220`): it runs only when
tilt passed 7.5° (`Climbed`, line 357) and the reverse ended with `RetryDriveDone`. Four attempts that were on the
ramp (tilt 6.1–18.3°) ended with `04000006` instead, got no follow-up, and were driven 120 mm forward off the ramp
at 100 mm/s. Seat wiggles after a main back-on that never tilted rescued 0 of 9. The −15° pitch limit is not
cutting climbs short (the earlier lead was wrong): the stack reverses past it, and twice he reared to −57°.

**N5.** Camera setting, auto exposure and lift height were the same in both sets. In seed 331 the marker's bright
side was 1.7× lower, its edges 0.3–0.4 px softer and the marker about 4 px smaller. Contrast was still 85 against
6. Nothing in the logs explains the difference, so the staging look is working at the margin of what reads.

**F1. Back on until the contacts close (Opus builds; rule 5, no rule change).** One switch, `C2:dock-back-until-contact`,
off in `--baseline`. With it on:

- The main back-on is one continuous reverse with a 240 mm budget (today's main plus extended), ending on contacts.
  The separate extended back-on is not used.
- A reverse that ends on the ramp (tilt passed 5° at any point, or the platform flag set) is never followed by the
  forward recovery. It ends the attempt where he stands, and the attempt goes back to the staging spot by the
  normal route.
- No seat wiggles after a main back-on that never tilted: the attempt ends and goes back to the staging spot.
- The reverse stops when tilt passes −25° (he is rearing).
- The `reverse summary` log line gains the distance travelled when the contacts closed.

**Pass:** runner unit tests for each of the four cases above, replaying the wheel, pitch and contact traces of one
recorded attempt of each kind from `n4.csv`. On the robot: 20 attempts from the staging spot; seated attempts out
of 20 against the 55% of 12-18/12-19, and no forward drive off the ramp in the logs.

**N6. Where do whole trips end? (Opus, offline).** One row per go-home trial in `trials.jsonl` since the 8-step
plan (2026-12-20) and, separately, for the week before: tries used; what ended each try (staging not reached,
not seen, mount missed and how); final outcome. Three tries at 50% each would seat 7 trips in 8, so the table says
whether trips are lost in the back-on or in getting back for another try.

**N7. How big must the marker be to read? (Opus, offline).** From every recorded frame with the charger marker
whole in view at night settings (template match, as in N1), whether or not it decoded: decode rate by marker width
in 3 px bins from 20 to 50 px, and by the marker's bright value in bins of 25. If the rate climbs steeply between
31 and 40 px, the staging spot sits on that slope.

### N7 result and the F1 review (2026-12-22)

**N7.** 48,225 night frames. Decode rate by marker width: 6% at 20–23 px, 41% at 23–26, 65% at 26–29, 83% at
29–32, 95% or more from 32 px up. The staging spot (33 px at 170 mm) is just above the slope. The slope is within
his arrival tolerance: "arrived" is within 60 mm by his own estimate (`CozmoBridge.RoomNav.cs:535`), and 60 mm
further out is 230 mm, about 23 px. Marker bright value: 90–98% at 125–174, 60–71% at 75–124, and 0–23% above 225
(overexposed; 3,681 frames). Seed 331 (33 px, bright value 72–88, 0 of 85) is not explained by either table; on
12-20 as a whole, frames at that size read at 98%. No change is made from N7 until N6 says how many trips end at
"not seen".

**F1 as built (`c2840b6f`) differs from the plan in one place, and the plan was wrong in another.**

1. *Seat wiggles.* The plan dropped them only after a back-on that never tilted. The build drops all of them. N4:
   wiggles after a back-on that tilted seated 8 of 15, which is 8 of the 33 seats. Whether one 240 mm reverse at
   the same speed gets over a lip where the wheels stalled is not known. **Change:** when the F1 reverse ends
   without contacts, on the ramp, not rearing and `SeatSafe()`, run the existing seat wiggles (they end on
   contacts). After them, still no contacts: end the attempt where he stands, as now. Never tilted or rearing: no
   wiggles, as built. Add a test from a recorded lip-stall attempt that seated on wiggle 1.
2. *Rearing stop.* The plan said −25° from the start of the reverse. The code already recorded that a stop at −25°
   was too late (`ChargerActions.cs`, session 093151: −27.5° at the stop, then past −40°). Good climbs reach 13–19°.
   **Change:** `C2RearingTiltRad` to −22°.

The rest of F1 is as planned: one 240 mm reverse ending on contacts, no extended back-on, no forward recovery,
the new fields on the `reverse summary` line.

### Seeing comes first: S1 (2026-12-22)

**N6 as reported:** "not seen" ended 54 of 135 trips in the week before the new plan and 3 of 8 since. That is
the largest single loss, and it happens before the reverse. F1 does nothing for it. The 20-attempt F1 check and
the two F1 changes above wait until S1 is done.

**What the code already has, switched off.** `C2:exposure-markers` (`Vision/C2ExposureMarkers.cs`,
`VisionImageQuality.cs:32`) does what Vector does when it looks for its charger
(`behaviorRobustChargerObservation.cpp`, `visionSystem.cpp:572-623`): with no marker found it steps the exposure
target through a list (115, 70, 160, 90, 135) instead of holding the whole-frame setting, and once a marker is
found it sets exposure from the marker region and holds it. The staging look already asks for it
(`CozmoBridge.GoHome.cs:167`, `BeginC2Exposure(owner, docking: true)`), but that call returns null because the
switch is in `StockResetOff` (`CozmoC2Settings.cs:216-222`, off at startup since 2026-12-07) and was not in the
docking set brought back on 12-09. This is why check 0a found no `C2:exposure-markers` lines. So every staging
look since 12-07 has used whole-frame auto exposure, which in a dark room sits at 67 ms / gain 3.98 whatever the
marker looks like.

One thing to know before testing: the cycle advances once per exposure update (every 15 processed images), and
each step is limited by the configured maximum change. The staging look pauses 1.1 s per angle
(`CozmoBridge.GoHome.cs:28`). That is about one step per angle, so the look as written is probably too short for
the cycle to reach a setting that reads. Vector waits for a full cycle before it gives up on a view.

**S1 (robot, about 15 minutes, no code change).** Hand-place him on the staging spot facing the charger, room as
it is at night. Four conditions: his light on / off, each with cozmo-mcp started normally and started with
`--c2-on exposure-markers`. In each, hold still for 20 s and record: frames, frames that decoded the charger
marker, seconds to the first decode, marker bright value at start and end, exposure and gain at start and end,
and the `C2:exposure-markers` log lines. Repeat each condition 3 times, moving him off and back between repeats.
This replaces N2.

**What S1 decides.**

- Switch on reads the marker in every repeat within some time T, in at least one light condition: the fix is S2 =
  switch it on at startup, make each staging look wait long enough for the cycle (T, measured), and set his light
  the way that read. Small change, inside the approved go-home rules.
- Switch on makes no difference, or the exposure does not move: report the log lines. The next step is then a
  fixed exposure for the staging look, taken from the brightness the marker needs (bright value 125–174, N7).
- Reads fine in all four conditions: the staging look is not the problem when he is on the spot, and the loss is
  in where he stops (the 60 mm arrival tolerance, N7).

No fallback if S1 shows none of these: report what happened.

### S1 result and the fix S2 (2026-12-22, code pushed)

**S1.** Exposure 67 ms / gain 3.98 in every hold. Light off: marker bright value 94–103, 11 reads in 1,822 frames,
switch on or off. Light on: marker at 249–255, 0 reads in 1,876 frames, switch on or off. The cycle never stepped,
and could not have helped: its lowest target (70) is above the frame median (10–29), so it only ever asks for more.
So `C2:exposure-markers` is not the fix and stays off.

What S1 does show: with his light on, the marker is lit and overexposed, and nothing in the stack turns exposure
down for a bright subject in a dark frame. The approved design page already says so (rule 3: "the light saturates
the marker at auto exposure; ~20 ms worked"), but go-home was set to auto exposure on 12-19 because a hand-set
20 ms was too dark without the light. The code has gone back and forth between those two fixed choices.

**S2 (built in `CozmoBridge.GoHome.cs`, `LookAtStagingAsync`).** At each staging view, if the automatic setting
shows no marker, try three darker fixed settings (40, 20, 10 ms at gain 2.0; 1/3, 1/7, 1/13 of the maximum),
900 ms each, and stop at the first that shows the marker. Auto exposure is handed back afterwards from the setting
in force; with the marker in view the engine meters from the marker. A caller's hand-set exposure is left alone.
No switch: it only acts when the look would otherwise have failed. Builds here with 0 errors; not run on a robot.

**For Opus.**

1. Count this morning's recordings with his light on at the 8 fixed settings (offline): reads per setting and
   marker bright value. If the settings that read are not among 40/20/10 ms at gain 2.0, change
   `StagingLookExposures` to the ones that do, and say so. If none of the 8 read, stop and report; do not run trips.
2. Run the unit tests, restart the bridge, and run go-home trips with his light on, from wherever he is, as
   normal trips. Record per trip: outcome, and the stage line that says how the marker was seen (automatic or
   which fixed setting). 10 trips.
3. Pass: "not seen" ends at most 1 of 10 (it ended 54 of 135 before). If it fails, report the stage lines.

F1's two changes and its 20 attempts come after this.

### Trip 1 with S2, and the fix S3 (2026-12-22, code pushed)

**Trip 1.** The staging look worked on all three tries: not seen at 67 ms, seen at 10 ms. Then auto exposure
climbed while he drove in (10, 18, 32, 58, 67 ms in about 5 s), the marker was last seen at 18–23 ms, and each try
ended "no fresh current-origin charger sighting for turn-to-dock". From right in front of the charger the marker
was a solid white rectangle.

**Why it climbed.** S2 assumed the engine's meter would hold the marker. It does not: it takes a weighted median
over the detection, and on a marker that is half black in a dark room the median lands on dark pixels, so it asks
for more exposure while the white side clips. That assumption in S2 was wrong.

**S3 (built).** From the moment the staging look sees the marker until the mount ends, exposure follows the
marker's bright side (`Vision/C2MarkerHold`, applied in `VisionSystem.cs` next to the quality check, lease in
`C2ExposureScope.cs`, taken in `LookAtStagingAsync` and released at the end of `DockFromMarkerAsync`):

- Marker in view: the 90th-percentile pixel inside the marker is kept at 110–190 (N7: 90–98% decode at 125–174).
  Above that the exposure comes down (to 60% per step at most, then gain once exposure is at 1 ms); below it,
  gain then exposure go up. At most one change every 200 ms.
- Marker not in view: the setting is kept. It never climbs. If 0.5% or more of the frame is clipped white (the
  lit marker up close, not detected), it comes down by a quarter per step.
- The engine's own proposal still runs on its schedule and keeps its quality report; its exposure and gain are
  replaced by the held ones.

Each change logs `C2:go-home: marker hold: ...`. `StagingLookExposures` is now 10 ms then 20 ms at gain 2.0, as
Opus found; discard the local copy of that change before pulling. Unit tests: `C2MarkerHoldTests` (5), run here
with the go-home and exposure tests, 48 of 48 pass. Not run on a robot.

**For Opus.** Pull, run the full suite, restart the bridge, and run the 10 go-home trips with his light on and the
lift as go-home sets it. Per trip: outcome, tries, how the marker was seen, and the `marker hold` lines for one
try. If a trip fails with the marker lost on the way in, stop after that trip and report the `marker hold` lines
and the exposure at the last sighting. Pass is unchanged: "not seen" or "marker lost on the way in" ends at most
1 of 10.

### 10 trips with S3, and what follows (2026-12-22, code pushed)

**Result.** Docked 6 of 10. The marker was found and held in all 8 trips that started with a good position
(7 at 10 ms, 1 at 20 ms, never at 67 ms). Seeing from the staging spot is fixed for the light-on case.

What ended the other four:

- Trips 4 and 9: right tread stalled on the back-on (−95/−17 and −99/−18 mm/s, tilt −8°), then lost.
- Trips 5 and 10: started lost after those misses. The lost look-round ran at 67 ms only, and before trip 10
  the room map did not use 24 charger sightings, with no log line saying why.

Of the 6 that docked, 4 were seated by the cliff reaction after a lip stall and 2 by the extended back-on. So the
back-on is now the largest loss, as N4 said it would be once he could see.

**Built in this commit (S4).**

1. *Look-round uses the darker settings* (`LookOnceAsync`): each of the 8 views is judged at the automatic
   setting, then at 10 ms and 20 ms, as the staging look does.
2. *Marker hold steps were too large and too quick* (trip 8: raised twice on a bright side of 101–102 before the
   first change showed, lost the marker, then stepped down four times the same way). Band 90–200 (was 110–190),
   steps limited to 0.7–1.25 (was 0.6–1.5), 400 ms between changes (was 200).
3. *Ignored charger sightings say why* (`RoomLocalizer.ChargerSeen`): `charger-ignored` with "while moving",
   "past 700 mm" or "repeats the last charger pose". No behaviour change; the next case like trip 10 explains
   itself.

Tests run here: hold, go-home, room and exposure, 162 of 162. Not run on a robot.

**For Opus, in this order.**

1. Make the two F1 changes from "N7 result and the F1 review" above (seat wiggles kept after an on-ramp end;
   rearing stop −22°), with the added test. Add a third from these trips: a back-on where one tread is stalled
   and the other is driving (trips 4 and 9: `oneTreadStopped`, tilt about −8°) ends the reverse at once, and the
   try goes back to the staging spot like any other failed mount. Do not let it run on into the extended back-on.
   Use the trip 4 trace as the test.
2. Pull, full suite, switch F1 on, restart the bridge, and run 10 go-home trips, light on, same four starts.
3. Report as before, plus per trip: how he was seated (main reverse, seat wiggle, cliff reaction), and any
   `charger-ignored` lines.

Compare against this run: 6 of 10 docked, 2 of 6 seated without the cliff reaction.

---

## The original proposal (2026-12-20, before the checks)

Written from a code and notes review on a PC with no robot, no session logs and no trial records. Every claim is
marked **[code]** (read in the source), **[notes]** (from a research note or the hand-off) or **[inferred]**.
Nothing here was measured for this proposal.

## What the review found

Docking is three separate stages. They have been measured only end to end, so a fix to one could not be told from
luck in another.

| Stage | What goes wrong | Evidence |
| --- | --- | --- |
| A. Reach a place where the marker reads | He drives on the map to a spot at the edge of reading range and quits there | [code] `GoHomePlan.cs:71-72`; `CozmoBridge.GoHome.cs:28, 208`; `CozmoBridge.RoomNav.cs:535` |
| B. Line up | The charger's angle comes from the marker, which cannot give it at that range | [code] `C2ChargerDock.cs:71-78`; [notes] 12-18 review, 107 reverses |
| C. Climb | About half of reverses seat; speed at the lip matters | [notes] 12-18 review |

**Stage A.** The marker is 27×20 mm, about 31 px wide at the 170 mm staging spot. He counts as placed with position
sigma up to 250 mm, and as arrived within 60 mm of the spot by his own estimate. Each look lasts 1.1 s. A miss ends
the trip. Seed 331 is this case: the marker was in frame at 15–20 px and he reported "not seen".

**Stage B.** From about 20 cm the two mirror-image pose answers for the marker put him 46–48 mm either side of the
axis and differ by 6–7°. Across 107 reverses the line-up "as he sees it" was the same for docks that worked and
docks that failed. About ten `dock-*` features work around this one cause. The marker does give range and bearing
well. He already carries his heading in the charger's frame from the gyro, measured at 0.1–2.2° of error after
400–700° of turning (`RoomLocalizer.cs:37`).

**Camera.** The hand-off says gain does nothing. The stack packs `SetCameraParams` as the engine does: f32 gain,
u16 exposure, bool false (record M3-021, `Camera.cs:744`) **[code]**. So there is no encoding fault on this side.
If gain truly has no effect, the cause is in the robot. That matters for a second reason: the engine's auto exposure
raises gain to its maximum before it touches exposure (`ImageQuality.cs:146-154`) **[code]**. With a dead gain, its
first updates in a dim room change nothing, and it updates only every 15 processed frames.

## Step 0. Three checks before any code (Opus, about 30 minutes, no code change)

**0a. Was exposure moving in seed 331?** In that trial's `stack-log.txt`, list every
`VisionComponent.SetCameraSettings Exp:…ms Gain:…` and `C2:exposure-markers` line from the start of the drive to
the staging spot until the "not seen" report.

- Exposure reaches 40 ms or more during the look: auto exposure worked; the dim image has another cause.
- Exposure stays at 16 ms, or only gain changes: auto exposure was stuck or spending its steps on gain.
- Exposure is still changing during the 1.1 s looks: the looks are too short for the camera to settle.

**0b. Does gain change the image?** One fixed scene, robot still, auto exposure off, hand-set exposure 30 ms. Set
gain 0.5, 1.0, 2.0, 3.9 in turn. After each, wait 2 s and record the mean brightness of three frames.

- Brightness rises with gain: the hand-off's claim is wrong. A dim room has up to four times more brightness
  available than the trials used.
- Brightness is flat across all four: gain is dead on this robot. Then auto exposure should raise exposure first
  (step 1).

**0c. Was he far away or at an angle in seed 331?** In the frames where the marker was 15–20 px wide, measure its
height in pixels too.

- Height is also about half of normal (normal at 170 mm is about 22 px): he was about twice as far out as the map
  said, with sigma 62 mm. The map was confidently wrong, which is a localizer fault to chase separately.
- Height is near normal and only the width is small: he was at a steep angle to the charger face, and the map's
  distance may have been right.

Report the three results before starting step 1.

## Step 1. Let the camera settle before judging "not seen" (Opus)

No rule change: this serves rule 3 ("set the camera up to see before looking").

- In `LookAtStagingAsync` (`CozmoBridge.GoHome.cs`), the first look waits until exposure and gain have not changed
  for two auto-exposure updates, or 4 s, whichever comes first. Later angles keep the 1.1 s pause.
- The report's camera facts include the exposure and gain in force at each look.
- Only if 0b shows gain is dead: add a switchable `C2:exposure-first` that makes brightening raise exposure before
  gain. It is off in `--baseline`.

**Pass:** unit test with a fake camera shows the look waits for a settled exposure. In trials, the exposure reported
at each look is not the 16 ms connect default in a dim room.

## Step 2. "Not seen" steps closer instead of ending the trip (Opus; needs operator approval)

**Rule change asked for.** Rule 2 and go-home step 5 say "not seen from the staging spot is reported". The proposed
wording: *not seen from the staging spot, he steps closer along the charger's axis, looking after each step. He
never backs on without having seen the marker.*

The operator deleted "crossing toward the charger on a best guess and looking again" on 2026-12-20. This is a
smaller thing, and the operator should decide whether it is different enough:

- It starts only from the staging spot, after the full 0/±25/±50° look has failed.
- It moves at most 60 mm in total, in 30 mm steps, straight along the axis the map gives, to no closer than 110 mm.
- After each step he looks again (same angles).
- Marker seen: step 6 runs from where he stands. The engine's mount drives him to its own pre-dock pose from there.
- Still not seen at 110 mm: he backs out to the staging spot and that counts as one try, not the end of the trip.
  After 3 tries he reports, with the camera facts and the distance of every look.

Code:

- `GoHomePlan.cs:71-72`: a miss adds to `missed` and continues, in place of `return End("not-seen", …)`. The final
  report kind stays `not-seen` when every try ended that way.
- `IGoHomeSteps`: one new step, `StepCloserAndLookAsync`, called between steps 5 and 6.
- `CozmoBridge.RoomNav.cs:535`: the end-of-plan arrival exit also checks heading, like the exit at line 507.

**Pass:** `GoHomePlan` unit tests with fake steps cover: seen at staging; seen after one step; never seen (three
tries, then report); cliff during a step. In trials, each report says at which distance the marker first read.

## Step 3. Charger axis from his carried heading, position from the marker (Fable designs and reviews; Opus runs)

**Rule change asked for.** Rule 4 says "line up from the marker when it reads cleanly, otherwise from the map".
Proposed wording: *the marker gives where the charger is; his carried heading gives which way it faces. The marker's
own angle is used only close in, where it reads cleanly, and as a check that the charger has not been moved.*

**3a. Check it against trials already recorded, before writing robot code (Opus).** Every charger sighting already
logs both pose answers: `C2:charger-flat: … yawA=… rmsA=… yawB=… rmsB=… choice=…` (`Vision/C2ChargerFlat.cs:58`).
For each past trial with a room pose, at the moment the mount turned to back on:

1. Take the charger position from the logged sighting.
2. Take the charger's facing from his room heading at that time (formula below), not from `yawA`/`yawB`.
3. Work out his sideways offset from the charger's axis and his angle to it.
4. Compare with the outcome (docked, missed the ramp, up the ramp with no contacts).

- The offset computed this way separates docks from misses where the marker's own figure did not: build 3b.
- It separates them no better: stop and bring the table back to Fable. The line-up is then not the main cause of
  missed reverses, and stage C (the climb) is.

**3b. The change.** One seam: `C2FlattenObservedCharger` (`Vision/C2ChargerFlat.cs:33`) calls
`C2ChargerGroundFit.Solve`, which today picks the pose answer nearest a multi-view consensus. Every later user of
the charger pose (`C2CopyLiveDockPose`, the native mount, go-home) reads the result, so fixing it here fixes all of
them.

- `Cozmo.Robot` does not reference `Cozmo.Room`. The bridge supplies a delegate returning the expected charger yaw
  in the current engine origin and its sigma, or nothing:
  `chargerYawInOrigin = robotYawInOrigin − robotHeadingInRoom + ChargerRoom.Theta`.
- With a prior whose sigma is 5° or less: fix the yaw to the prior and solve for position only. Log both free
  answers, the prior and the result.
- No prior, sigma above 5°, or a pick-up since the last seat (rule 7 has widened it): today's behaviour, unchanged.
- Moved-charger check: at 130 mm or closer, when one free answer fits at least 3× better (`C2SquareRmsRatio`) and
  disagrees with the prior by more than 8° on three sightings in a row, use the marker's angle, say so in the report,
  and let the room layer re-anchor.
- **No feedback loop.** A sighting whose yaw came from the prior must reach the room localizer as position only.
  Otherwise his heading would confirm itself through `ChargerSeen` (`RoomLocalizer.cs:346`).
- Behind a new switch, `C2:dock-heading-axis`, off in `--baseline`.

**Pass:** `MarkerFrameRegressionTests` still pass. New tests: with a prior, the stored yaw equals the prior and the
position stays within 5 mm of the better free answer; with the charger rotated 15° in a close-in frame set, the
check fires. In trials, the per-frame charger yaw spread at staging range drops from 6–7° to under 2°.

## Step 4. Retire the workarounds one at a time (Opus runs; Fable decides each)

With `C2:dock-heading-axis` on and at least 10 trials as the baseline, turn off one feature, run 10 trials, keep it
off if the dock rate holds. Order: `charger-consensus`, `dock-square-up`, `dock-axis-check`, `dock-near-turn`,
`dock-turn-scale`. Delete a feature's code only after it has stayed off for two rounds.

## Step 5. Measure the climb on its own (Opus)

Stage C needs its own number. From a hand-placed start, square on the axis 120 mm out, run only the reverse 20
times: 10 at 60 mm/s and 10 at 90 mm/s. This says how often a good line-up still fails to seat, which caps what
steps 2–4 can achieve.

## Trial record

Every trial records one line per stage, so the three stages can be counted separately:

- A: distance and look angle at which the marker first read, or "never"; exposure, gain and brightness at each look.
- B: his offset from the axis and angle to it at the turn, by the marker and by his heading.
- C: reverse speed, whether he tilted, whether the contacts closed and held.

## If a step fails its check

Stop and report the numbers. Do not add a fallback, a retry or a new `dock-*` feature to get past it. A failed
check means this plan's reading of the problem is wrong somewhere, and that is a design question.
