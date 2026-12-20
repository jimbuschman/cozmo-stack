# Project hand-off: state, issues and open questions (2026-12-20)

Written for a reviewer picking this up cold. It covers the project's goal, how the pieces fit, where each area stands, the issues on the robot, code and workflow sides, and what is still unknown. Docking gets the most detail because it is the current blocker, not because it is the goal. Statements are marked **[measured]** when they come from logs, frames or trials, and **[unverified]** when they are a hypothesis.

## 1. The goal

**A body for an AI.** The point is not to recreate Cozmo. An outside LLM mind (cozmo-mind) should live in the robot:
- it is in charge and makes the decisions, with real intelligence;
- it knows and remembers its space, the people in it and itself;
- it solves its own problems, including looking after its own battery;
- the operator doesn't have to babysit it.

Cozmo's engine and Vector are starting points, not the ceiling: where their design doesn't serve the AI, it gets improved. Standing principles from the operator:
- **The bridge informs, the LLM decides.** Tools give the mind information and abilities. The bridge must not refuse, reroute or decide on the mind's behalf; only stock safety reflexes such as cliffs are exempt.
- **The mind gets everything.** Full state and full reports, never trimmed views.
- **Learn, don't configure.** No hand-fed measurements; he learns his space himself.
- **No arbitrary limits.** No "dark = stay put" or "N minutes = go home" rules; report the facts and let the mind decide.
- **No narrowing the goal.** A checklist of "4–5 things he can do" is "creating Cozmo all over again".
- Hardware will grow: an on-robot XIAO ESP32-S3 camera is being built, LED headlights are planned, and so is a companion robot.

## 2. The pieces

- **`cozmo-stack`** (this repo, github.com/jimbuschman/cozmo-stack, branch `room-localization-docking`; about 5,170 commits since 2026-09-18). A C# reimplementation of Anki's Cozmo engine, from the transport and protocol up to vision, planning, behaviours, animation and audio, reverse-engineered from the app. Projects in `cozmo-stack/src/`:
  - `Cozmo.Transport`, `Cozmo.Protocol`: the Wi-Fi link and message catalogue;
  - `Cozmo.Robot`: the engine port plus our extensions. These are called **C2 features** and are switched with `--c2-on` / `--c2-off`; `--baseline` turns all of them off;
  - `Cozmo.Room`: the room layer. A room frame anchored at the charger, a localizer with uncertainty, visual keyframes for relocalization, an occupancy grid written only while localized, and a planner;
  - `Cozmo.Bridge`, `Cozmo.Mcp`: the HTTP/MCP server exposing the robot to the mind as tools (`get_state`, `get_camera_image`, `get-room-map`, `go-home`, `go-to-room-point`, `explore-room`, `relocalize`, motion, animation and speech tools, and others), plus an event stream;
  - `Cozmo.Conformance`: a hardware and replay test harness.
- **`cozmo-mind`** (`~/Documents/Codex/cozmo-mind`, local git only, no remote). A layered Python mind:
  - reflexes in the engine;
  - skills in the bridge;
  - an executive: goals, retries, idle life, self-care, a watchdog, sleep and attention;
  - the mind itself: one LLM decision per turn, using a local Ollama model or OpenRouter.

  It has 35 goals (looking, moving, people, play, learning, self-care), SQLite memory (episodes, lessons, people, places), a perception step, a replay tool and the trial harness (`trials.py`). **The mind is switched off** until the basics pass on the scorecard (docking from random spots, then explore and get home).
- **Robot:** Cozmo `Cozmo_544A52`, on the living-room hardwood floor since 2026-12-15, after earlier falls from a desk. The operator has added a light on his lift. Another robot, `Cozmo_110CDC`, exists; don't switch to it.

## 3. Where each area stands

| Area | State |
|---|---|
| Engine port | Broad and mostly faithful: the native behaviours, vision, planner and mount run. Large test suite (about 9,720 tests). |
| Bridge / MCP | Rich tool set and event stream. History of the bridge deciding for the mind (see 6.2); now cleaner. |
| Room layer | Works with good light and a clean start. Fragile otherwise: few obstacles recorded, keyframes fail in evening light, pose uncertainty grows fast. |
| Docking | **Current blocker.** See sections 4–5. |
| Explore / navigation | Earlier work on a desk ended in falls. Not re-tested in earnest on the floor since the basics stalled. |
| Mind | Built and tested offline (scripted bridge). Switched off until the basics pass. Earlier runs showed the LLM barely in the loop ("it's like the llm isn't even being used"). |
| Hardware add-ons | On-robot XIAO camera in progress; an ESP32 room camera exists at 192.168.0.244. The operator declined room-mounted localization aids such as an overhead camera with tags, or UWB. |

## 4. Docking: setup and how it works

- **Where:** living-room hardwood floor. The room and the charger have not moved (operator, 2026-12-20). The lift light can be on or off; the room lights are ordinary household lights.
- **How docking works:**
  1. The room frame is the charger frame. The seat is at (30, 0) with heading 180°. The staging spot is (-170, 0), facing the charger.
  2. Go-home (`src/Cozmo.Bridge/GoHomePlan.cs`, plan in `docs/go-home-plan.md`, rules in `docs/docking-design.md`): the room map drives him to the staging spot, he looks for the charger marker, the mount docks him, and any failure sends him back to the staging spot. He reports after 3 tries.
  3. The mount is the engine's own (`NativeDriveToMountChargerRunner`). Our C2 dock layer (`C2ChargerDock.cs`, feature `charger-dock`, plus `dock-*` features) wraps it with square-up, re-observe, back-on speed, tilt stop and similar.
  4. Cozmo backs onto the charger. The camera is on the front, so the last part of every dock is blind; the line-up before the turn is everything.

### Running things

- Bridge:
  `cozmo-mcp.exe --resources <repo>/re-analysis/obb/assets/cozmo_resources --banks <repo>/re-analysis/obb/sound_meta --c2-off heading-scale,edge-walls --c2-on marker-gray --http-port 8787`
  The binary is in `cozmo-stack/src/Cozmo.Mcp/bin/Release/net9.0/`. If the robot was asleep when the bridge started, restart the bridge.
- Trials, from cozmo-mind: `uv run python -m cozmo_mind.trials dock --n 20 --seed S`. Each trial starts on the charger, drives a random distance away, then calls go-home. Records go to `runs/trials.jsonl`.
- Session logs: `re-analysis/acceptance/hardware/<stamp>-LLM-SESSION/stack-log.txt`, with `messages.jsonl` and `frames.jsonl` for raw frames. These stay local; they are several GB each.
- Tests: `dotnet test cozmo-stack/tests/Cozmo.Protocol.Tests`. That is about 9,720 tests and 47 minutes. Run focused filters before a deploy and the full suite in the background.

## 5. Docking results (2026-12-19 night to 2026-12-20 midday)

| Run | Code | Result | What ended it |
|---|---|---|---|
| seed 261 | old go-home, auto exposure, night | **5/5** | from clean starts |
| seed 271 | same | 0/3 | free play drove him off the charger between runs; started lost |
| seed 281 | free play held off | 2/6 | a 0.2 s "in the air" wiped his position; never recovered |
| seed 291 | position never wiped | **3/4** counted | lost starts (uncertainty past 250 mm), one engine planner refusal |
| seed 301 | slip calibration | 1/2 | localized at 4 cm but did not read the marker at 26 cm; map dock missed 3 times |
| seed 311 | **new 8-step go-home** | 0/2 | marker seen at staging, then dock "timed out re-observing"; partly on, ramp read as a cliff |
| native test | all our dock features off, direct `mount-charger` from staging | 0/1 | engine's own mount: `VISUAL_OBSERVATION_FAILED` |
| seed 331 | engine-stall fix | 0/2 | at staging, charger not seen (marker 15–20 px, brightness ~23) |

**[measured]** From the staging spot at night, auto exposure, lift light off: charger detected in 8/8 frames at lift low and lift high (pre-check before seed 261).

## 6. Issues

### 6.1 Robot and environment

1. **The marker reads only in a small window. [measured]**
   - The camera is 320×240 grayscale.
   - At 175 mm the marker is about 31×22 px and decodes in about 1 frame in 3 at brightness 31–37, and in 8/8 earlier.
   - At brightness about 23 with a 15–20 px marker, it decoded in 1 of 355 frames.
   - The decode threshold cannot simply be loosened: cube marker K scores as close a match as the charger in those frames.
2. **Gain does nothing measurable; exposure is linear. [measured]**
   - At gain 1, exposure 5/20/60 ms gives brightness 10/30/87.
   - Gain 2–3.98 gives the same brightness at a fixed exposure.
   - The maximum gain is 3.984. Gain 4 is refused, and the previous setting stays.
3. **Recognising the room from keyframes fails in evening light. [measured]**
   - Evening sessions had 0 pose matches; the morning had 39–46 heading matches.
   - Frames are rejected as too dark (brightness 10–32, threshold about 33).
   - At night only the charger marker can place him.
4. **Floor hazards. [measured]**
   - Rug edges and obstacles cause front bumps (engine `TURNED_IN_OPPOSITE_DIRECTION` → reaction cancels the drive), wheel slips, cliff reactions and short off-tread moments.
   - The charger ramp edge sets off the front cliff sensors during docking.
5. **The robot's own behaviour interferes. [measured]** Free play roams, drives off the charger and moves head and lift. Hiccup and frustration reactions take over mid-dock. Bump reactions lower the lift.
6. **Sleep.** On the charger he eventually sleeps. Wi-Fi goes off and only a button press wakes him.
7. **Conditions vary.** Night or day, lift light on or off. Results were not recorded alongside light levels, so runs are hard to compare.

### 6.2 Code and design: project-wide

From the project's history (2026-12-06 onward). Each one was dealt with when it came up, but the patterns keep returning.

- **The bridge deciding for the mind.** On 2026-12-11/12 a day of unattended work added refusals, automatic turns, goal-skipping and "turn memory" to the bridge (`C2:map-guard`) to cut bump counts in the simulator. The operator reverted it: "I thought we were letting the llm drive and make the choices?" The same tendency showed up again in docking: freshness gates, "lost" refusals, rescue paths.
- **The mind kept out of the loop.** A compact state view (`C2:quiet-state`) hid known cubes, chargers and custom objects from the mind. Tool results nest their payload under `report`, and the mind once read the top level and silently got nothing. Bridge fixes were declared done before checking that the mind could actually use them. Overall the LLM has had little real control of the robot.
- **Autonomous behaviour that ignored what he knew.**
  - On the desk he drove off edges several times (2026-12-06, 12-07, 12-10 and later; last on 12-15). Causes included `go-to-pose` into unverified map areas, frontier explore legs going past the desk edge, Vector-style roam, and the stock planner ignoring remembered cliffs.
  - This led to `C2:cliff-edge` and, in the end, to moving him to the floor.
- **The room map is thin. [measured]**
  - The saved occupancy grid is about 1.5 × 1.5 m of "free" floor with almost nothing marked blocked except the charger. Bumps, furniture and cliff spots aren't on it.
  - Keyframe relocalization fails in evening light.
  - So whenever he can't see the charger, he has little to localize from.
- **The camera's limits are the floor's limits.** 320×240 grayscale, gain ineffective, and at night exposure is maxed out. Marker reading and place recognition degrade together. Hardware add-ons (on-robot camera, LED headlights) are the operator's planned answer; software should report conditions, not hard-code "too dark" rules.
- **Two codebases, loosely tied.** Changes to the bridge's response shapes, defaults or features need matching changes in the mind. cozmo-mind had no version control until 2026-12-20.
- **Process churn.** An earlier multi-agent "fidelity" process (manager, extractor, implementer and verifier roles, queue gates) was archived on 2026-12-13 because it steered work away from the goal (`archive/process-2026/`). The current loop is one assistant plus a delegated agent; its problems are in 6.4.

### 6.3 Code and design: docking

#### Fixed (committed in 44406dfb)

- **Fallback pile-up.** Map dock (back on from wherever the map says), 4-spot search, "charger in sight, go straight there" and cross-on-best-guess. Each was added for one failure. Together they meant docking from off-axis positions 20–26 cm away. Replaced by the 8-step plan (`GoHomePlan.cs`); the deleted paths are listed in `docs/go-home-plan.md`.
- **Contradicting rules.** 5 s versus 2 s sighting-freshness checks, sightings dropped as repeats, refusals that decided for the mind. Cleaned up against `docs/docking-design.md`.
- **Position wiped.** Any pick-up (including a 0.2 s off-treads blip) deleted the room pose; being unsure made go-home discard the map. Now the pose is never wiped, only widened (rule 7).
- **Uncertainty growth.**
  - Heading doubt was about 10× too pessimistic (after 400–700° of turning: real error 0.1–2.2°, model 13–19°). `YawPerRad` 0.012 → 0.006.
  - Slips the engine had already rewound were counted in full; they now count 10%.
  - Position growth (10–18% of distance) is calibrated, but sigma is a cautious bound: on average it overestimates real error 5–10×.
- **Engine stalls. [measured]** The room localizer re-optimized its map while holding a lock the engine thread waited on: a 1–2.4 s stall after almost every accepted fix (94/96 in one session), dropping about 30 camera frames and discarding the sightings that arrived. All room events now run on a worker thread.
- **Go-home setup not protected.** Head, lift and free play were changed mid-trip. They are now held, restored before each look, and the lift is raised only when it is in the camera's view.
- **Camera handling.** `get_camera_image` now reports exposure, gain and auto; go-home turns auto exposure on unless someone hand-set it.

#### Still open

1. **The close re-check of the marker fails in both docking paths. [measured]**
   - Our layer: "timed out re-observing charger", partly caused by the stalls (now fixed); untested since.
   - The engine's own mount: `VISUAL_OBSERVATION_FAILED` (marker too dark or small at its check distance). The engine mount lowers the lift for this check.
2. **Where he ends up at the "staging spot". [unverified]**
   - In seed 331 the marker was 15–20 px wide from what the map called the staging spot. At the real staging spot (175 mm) it is about 31 px. That suggests he was about twice as far out, at a map sigma of only 62 mm.
   - The operator confirms the charger and room did not move.
   - So either the room map's charger pose is wrong, or the pose estimate is wrong despite its small sigma, or the frames analysed were not taken at the staging spot. **This is the most important thing to check next.**
3. **Ramp reads as a cliff when partly on.** The dock is refused right there; a little more reverse or a wiggle would likely have seated him (operator watched it).
4. **Planner refuses to route from half on the charger** ("no way there on his map after 0 mm"): the start is inside the charger's footprint.
5. **The night and evening light limit** for both the marker and keyframes.
6. **Go-home with `charger-dock` off** used to refuse; it now runs, but the native-mount comparison through go-home has not been run.

### 6.4 Workflow

#### The assistant (Claude Code, Opus) running the sessions

- **Patching failure by failure** instead of checking the whole flow against the design. The operator called this out repeatedly, and it recurred after each promise to stop.
- **Unverified claims that sent the work the wrong way:**
  - "the room is too dark, wait for daylight": it was the assistant's own hand-set exposure (`camera-settings 20 ms / gain 2`, sent before every trial run, never switched back to auto);
  - "the original engine can't see with the light on": untested;
  - "a 10 mm slip doubles sigma": wrong;
  - "vision stopped": wrong.
- **Test tooling that caused failures:**
  - the hand-set camera;
  - the trial script's "on the ramp" check treated 40 cm *behind* the charger as on the ramp and drove him forward into obstacles;
  - the run's closing `wake` call re-enabled free play;
  - a 10-trial "native" run started without checking that go-home ran with the dock features off (it refused every time).
- **Daylight wasted** on small bugs that should have been caught on paper; the real tests then ran at night.
- **Initially ran the full 47-minute suite before every deploy.**
- **Narrowing the goal.** The assistant repeatedly shrank the target to checklists and per-failure fixes, and offered to stop or switch features off instead of fixing them. The operator has had to restate the vision several times.
- **Things that should have been known from the design,** like "go back in front of the charger and look before docking", had to be explained by the operator.
- **Other earlier slips:** declaring bridge fixes ready without checking the mind side; leaving stale bridges holding the robot; asking the operator to move things or change hardware instead of working with the scene; replying to routine events instead of summarizing.
- **A week of work sat uncommitted.** cozmo-mind had no git at all. Fixed 2026-12-20.

#### The delegated agent (Fable)

- Its log and frame analysis was mostly right and found the real causes: camera, stalls, calibration, marker size.
- It worked failure by failure because it was briefed that way, until the operator required a written plan first (`docs/go-home-plan.md`, approved).
- It undid one change by rebuilding a file from transcript memory (risky; the file has since been rewritten).

#### Tests

- About 9,720 unit and replay tests pass while docking fails on the robot. They check logic, not whether he docks.
- Hardware trials are the only real measure. They have been small (2–8 counted trials) and under uncontrolled conditions.

## 7. Suggested next steps

**Project level**
- Review the architecture against the goal in section 1: is the mind really in charge? What does it see? What does the bridge still decide for it?
- Decide how the room layer should localize when the charger is out of sight and the light is poor. Options include more landmarks in the map, recording obstacles, and the on-robot camera.
- Re-enable the mind once docking and getting home pass, and measure how much of its time it actually directs (cozmo-mind's run summaries record this).

**Docking (the current blocker)**

1. **Check the staging-spot position against reality.** Put him at the map's staging spot and measure his true distance and angle from the charger, or compare the marker's size and offset in the frame with the map's prediction. Explain the 15–20 px versus 31 px gap.
2. **Measure the marker-read window once:** a grid of distance (100–300 mm), angle (0–40°) and light (day, night with lights), recording decode rate. Put the staging spot well inside it.
3. **Record light, exposure, brightness and the staging-spot marker size on every trial,** so each failure shows its cause.
4. **Then compare the two mounts** (our layer vs the engine's own) from the verified staging spot, 10 trials each, same conditions.
5. **Fix one thing at a time** against `docs/go-home-plan.md`, with a short hardware trial after each, not bundled changes.

## 8. Evidence locations

- Plan and rules: `cozmo-stack/docs/go-home-plan.md`, `cozmo-stack/docs/docking-design.md`.
- Mind design and layout: `~/Documents/Codex/cozmo-mind/README.md`; mind runs in `runs/<stamp>/` (`mind.jsonl`, `executive.jsonl`, `summary.json`).
- Research notes: `re-analysis/research/` (including `20261218-reviews-and-plan.md`).
- Archived earlier process: `archive/process-2026/`.
- Trials: `~/Documents/Codex/cozmo-mind/runs/trials.jsonl` (151 records; the latest runs are seeds 261–331).
- Frames analysed: `cozmo-stack/.scratch/s301/look`, `.scratch/s311/native/out`, `.scratch/s311/ours/out`, `.scratch/s321/look` (local only).
- Saved room map: `%LOCALAPPDATA%/cozmo-stack/room/0240E889.*`: a grid of about 1.5 × 1.5 m of free floor with almost no obstacles marked, 334 keyframes and 635 graph nodes.
