# LLM session 13: C2 checks after the rebuild (2026-12-03, UTC 2026-12-04 ~00:50–02:00)

**Operator:** present. **Driver:** Claude, over stdio MCP. Camera grey (`set_camera_color false` at start). Bundles (kept local):
`re-analysis/acceptance/hardware/20261203-191050-LLM-SESSION/` (first bridge run) and `20261203-193649-LLM-SESSION/`
(after a bridge restart at 01:36:56).

Pass/fail follows engine signals. Everything else is an observation.

## Results

| # | Check | Result | Evidence |
|---|---|---|---|
| 1 | Dock (C2:marker-gray) | **FAIL ×3** | The live and remembered charger poses disagreed by 6–8 cm, and the viewing approach was planned from the stale memory. The grey switch logged only "enabled"; no per-dock line. |
| 2 | Charger sightings while still | **PASS, then FAIL** | Passed early in run 1. After the restart: 21 sightings in 2.1 s after a head move, then they stopped (01:37:16) with him still and the marker in view. After a rough pickup in run 1 (InAir→OnBack→InAir→OnTreads, 01:35:30–36): no charger sightings for more than 40 s, even after a head move and a 2 cm drive. See **V1**. |
| 3 | Still picture fresh | PASS | |
| 4 | Faces while still | PASS (early) | Later, see **V1**: no face events for about 25 s with the operator square in frame at 60–80 cm. |
| 5 | Go-to-place on the floor + 7 cm hop | Hop PASS; go-to-place FAIL | go-to-place 20 cm back: an InterestingEdge replan loop over floorboard seams (`OldPlanUnsafe`). |
| 6 | Restart, see charger, rejoin | **PASS** | After the restart, he rejoined the archived layers through the charger at 01:37:13.8, 0.7 s after the first sighting. Rejoin-guard not separately exercised. |
| 7 | Cube moved from memory fires / no false event on another table | **FAIL** | (a) A move within the same origin correctly fires no `cube-moved-from-memory`: the event is cross-origin only, and native cube-moved / object-pose-lost fired instead. (b) Cross-origin: the cube was moved during a pickup, then the bridge restarted and rejoined through the charger. The cube was re-seen at (70, 266) in origin 1, with memory at (1, 45): **about 23 cm, no event and no log line**. The second part (another table) was not run. |
| 8 | Drift estimate plausible | **FAIL** | After drive-off-charger, a cliff back-off, 2 fast full spins and ±4 cm driving, the estimate was **0.24 mm**. Re-seeing the charger moved it in the map from about (30, 0) to (57, 16) in origin 3: an error of about 31 mm. Session 12 had the opposite problem (998 mm against 29 mm). See **R1**. |
| 9 | Cube taps; stays connected; vibration doesn't cancel drive | Vibration PASS; connection **FAIL** | Two 100 mm drives completed with no false taps. But the cube (Block_LIGHTCUBE2, factoryId 605720300) **dropped and reconnected roughly every 3–8 s for the whole session**, still or moving, before and after the restart. Each outage lasted 0.5–1.5 s. Possibly a weak cube battery; check another cube before treating it as code. |
| 10 | Battery Energy (C2:energy-battery) | **PASS** | `set_needs_mode real`. On the charger the level was pinned at 1. Off the charger at 3.98 V it read 0.882, which matches the code (target 0.842, 15 s time constant from 1.0, 20 s, giving 0.884). The bracket went Full→Normal, and it was 0.809 at 3.94 V a little later. |
| 11 | Awake on charger past 5.5 min (C2:charger-awake) | **PASS (caveat)** | Placed 01:38:09; awake at 01:43:47 (camera live, no sleep events). A `going-to-sleep` event fired at placement (native ReactToOnCharger), and `sleep-cancelled` came at drive-off. Caveat: my MCP calls at about 01:38:46 and 01:42:05 held the countdown (120 s window), so it ran only part of the time. Log: held → resumed → held. |
| 12 | emotion-event | PASS | 0.83 against the expected 1.0 (observation). |
| 13 | request-activity | PASS | Needs Freeplay on and a different activity (correct refusals otherwise). |
| 14 | Carry-view / look-while-carrying | **PASS** | look-while-carrying: set down, head to 0.51, still image, restored at 45 mm with `loadConfirmed`. Head clamp: 0.9 was clamped to 0.777 at 44 mm lift ("lift view clearance"); 0.5 was left alone. |
| 15 | find-person across the table; approach-person | find-person **FAIL**; approach PASS | The operator was clearly in scan frame 1 (about 80 cm, facing him), and no native face came during the scan, so it returned not-found. Earlier on the floor, a level head missed a seated person. approach-person from that frame worked: he drove, stopped short and looked up, with `faceDetected: false`. A face arrived about 15 s later as new face 4 (unrecognised); later sightings were temporary IDs −2…−5. The operator (face 1) was never recognised this run. |
| 16 | Cable crossing / unstick | PASS with lift up | Code items: raise the lift first; count a tread stall as failure (it checks twist only, limit 0.26 rad). The unexpected-movement reaction fired on the cable. |
| 17 | Printed custom marker (C2:custom-objects) | Detection **PASS**; navigation not validly tested | `Sdk2Diamonds` on a small box (about 37 mm), defined as a cube "light". `custom-object-seen` fired straight away, and sightings kept coming while he was still. go-to-object ended `PATH_PLANNING_FAILED_ABORT` because I gave 26 mm for the marker; it's really about 22 mm, so the estimated pose kept sliding ahead as he approached. See **C2**. |
| 18 | Freeplay 10–15 min | PASS with caveats | 3 drive failures; edge visits to the floorboard seams. |
| 19 | `--tool-profile skills` | not run | Needs a relaunch. |

## Findings for the code side

### V1. Vision detections stop while he is still (main issue; carried from session 12)

- **What happens:**
  - Charger sightings stop about 2–3.5 s after motion ends. After a rough pickup they stopped altogether, even after a head move and a 2 cm drive.
  - Faces: no face events for tens of seconds with a face filling the frame.
  - The native AcknowledgeObject verify and the put-down verify ended `VISUAL_OBSERVATION_FAILED` (0x0300001D) several times.
- **New evidence, the IMU rotation gate is ruled out:** `VisionComponent.RotationGateDropsPerMinute` (warning in stack-log) shows `marker no bracket=0, marker rotating=1..6, face no bracket=0, face rotating=0` per minute across both runs. So the session 12 suspect (`NativeMarkerRotatingTooFast` with no IMU bracket) is not what drops them. Two `WasHeadRotatingTooFast.NoIMUData` warnings appeared once, after the rough pickup only.
- **Custom markers keep going:** custom-marker sightings (test 17) kept arriving while he was still. Worth comparing: what differs between the custom-marker path and charger/cube markers and faces? A possibility is a still-frame or "unchanged image" skip, or a vision-mode schedule.
- `get_camera_image` always reports `visionProcessed: false` and `observationReportsAvailable: false`.
- **Next:** trace which frames reach the marker and face detectors while still (vision-mode scheduling and frame skipping) against the engine.

### M1. Map-layer rejoins and cube memory

- **Test 7, no event:** the cross-origin move produced no `cube-moved-from-memory`, and no log line says which guard rejected it. The candidates are in `C2RoomCubeNovelty.CompareMemoryCube`: no verified non-hint path; `SameSurface`; the factory already in `CheckedMemoryFactories`; or the tie/legacy-time branch. **Add a diagnostic line for the reject reason.**
- **Rejoins:**
  - After the restart, about 70 archived layers rejoined at once through the single charger landmark (01:37:13.8).
  - At 01:45:30 an unverified archived layer (5dc669fc…) rejoined with an odd transform: (204, 389, −63°).
  - The memory-only cube at (1, 45) came from one of these.

### R1. Drift estimate

The estimate was 0.24 mm against an observed error of about 31 mm. The formula counts only the wheel/gyro mismatch in on-treads intervals with a wheel sum of at least 20. The drive-off ramp, the cliff reaction back-off and fast in-place turns barely register. In session 12 it was too large instead (998 against 29). Note also: after re-seeing the charger, the engine moved the charger in his map rather than correcting his own pose (`localizedToObjectId: null`).

### D1. Docking (test 1)

The viewing approach is planned from the remembered charger pose, which was 6–8 cm off the live one. V1 also starves the native dock of fresh sightings. Fix V1 first.

### C1. Cube radio flapping

The cube disconnected and reconnected every 3–8 s for the whole session, including after the restart. Check with another cube before treating it as a code issue. Also seen: cube-tapped events while the cube was untouched during the dock.

### C2. Custom objects can't be corrected

- **No way to remove or redefine:** once `define-custom-object` succeeds there's no tool to remove it or redefine it with new sizes. Redefining the same label gives "Custom object label already defined", and the definition is persisted. An LLM that mis-sizes a marker is stuck. Suggest `forget-custom-object` or redefine-by-label.
- **Stale entry:** "light" (Sdk2Diamonds, 37 mm cube, marker 26 mm, wrong) is now in the saved config. It needs removing by hand, or redefining once a tool exists. The real marker is about 22 mm.
- **Pose oddity:** the box pose had a roughly 90° roll (q1 ≈ −0.69, q3 ≈ 0.71) and z = 12.7 mm, where about 18.5 mm is expected. Check the marker-to-face orientation for custom cubes.

### Others

- **P1, floor go-to-place:** InterestingEdge replans on floorboard seams (`C2:map-obstacle-memory`), as in session 12.
- **Pickup next to an unmapped obstacle:** two pickups ran into the white box beside the cube. Each time the unexpected-movement reaction cancelled it (one straight-on stall, then a turn stall), followed by native ReactToFrustrationMinor. The third pickup was cancelled by native AcknowledgeObject. A fourth with `waitAdmittedMs` succeeded once the cube was moved into the open.
- **carry-guard report:** after a successful pickup and after look-while-carrying, it says `carrying: false`.
- **Head clamp check:** a clamped head move reports `physical: not verified` because the postcondition check compares against the requested angle, not the applied one.
- **Drive-off on the desk:** it ran straight into the desk edge (cliff, both front sensors), 17 cm off the charger. The native cliff reaction handled it.
- **Freeplay switching on:** Freeplay turned itself on when he came off the charger (activity Socialize). Expected?
- **Place uncertainty:** a place's uncertainty stays at 0.1 mm despite drift. The "orange box" place from session 12 still reports `uncertaintyMm 291`.
- **Pickup → Falling:** carried and put down, then InAir → Falling → OnTreads and ReactToImpact. Seen again.

## Carried over

- Test 19 (`--tool-profile skills`).
- Test 7 part 2 (cube to another table) and a re-run of part 1 with the reject-reason diagnostic.
- go-to-object with a correctly sized custom object.
- Test 11 cleanly, with no MCP calls during the 5.5 min.
- Test 2 again, after V1 work.
