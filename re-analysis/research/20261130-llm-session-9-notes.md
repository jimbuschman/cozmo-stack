# LLM session 9: session 8 fixes and new teamwork tools (2026-11-30)

**Operator:** present. **Driver:** Claude, over HTTP MCP.

**Bundles** (kept local):
- `re-analysis/acceptance/hardware/20261130-080855-LLM-SESSION/`: before `/mcp` (14:09–14:13 UTC).
- `re-analysis/acceptance/hardware/20261130-081327-LLM-SESSION/`: the rest of the session.

**Head:** 1ac7df0e.

Pass/fail follows engine signals. Everything else is an observation.

## Results against the operator's checklist

| Item | Result | Evidence |
|---|---|---|
| Go home G1 (false NOT_ON_CHARGER) | PASS | No early failure report. Physical contact was rechecked before each retry. |
| Go home G2 (planner refuses all routes) | PASS | The planner planned and followed paths on every attempt. |
| Go home G3 (head-down search) | PASS (search) / see C1, D1 | 8×45° low-head sweep. The `help` bearing hint was accurate twice (−156°, 1°). |
| Go home docking | FAIL | 7 native mount attempts, 0 docked (LAST_PICK_AND_PLACE_FAILED / NOT_ON_CHARGER). See D1. |
| Explore E1/E1b/E2 | FAIL (not reached) | The opening scan timed out at 30 s, 0 legs. AcknowledgeFace interrupted the scan animation (14:35:47). See X1. |
| Follow up close (P2) | PASS | Log: `1 → -3 → 1`, `1 → -4 → 1`, `1 → -6 → 1 (fresh observation of the enrolled target)`. A stray −7 at 37° was ignored. The operator confirmed it was following. |
| Slope (S1) | PASS | `pitch 8.0 degrees, slope check False` (below 10°), then `CalibratingHead: 15.36` / `pitch 16.3 degrees, slope check True`, then ReactToPlacedOnSlope fired. Fired again on a repeat. |
| False pets (F3) | PASS | No ReactToPet during about 30 min of face work. |
| Sleep + connect | PASS | `robot-disconnected SleepPlacedOnCharger` 14:34:27 (sleep at 14:28:57 + 330 s). The session stayed open. `connect` 14:34:30, `reconnected` 14:34:32 with `restoredReactionLocks:["persist-test"]`. |
| Wi-Fi drop | PASS | Claude disconnected the PC's Cozmo adapter (`netsh wlan disconnect interface="Wi-Fi 2"`, 14:40:31). `robot-disconnected WifiTimeout` and `link-lost` came at 14:40:36. The log shows repeated `reconnect-attempt` / `handshake returned ConnectionRejected, retrying`. `link-still-lost` at 14:41:36 (+60 s). Wi-Fi was restored at 14:41:41, and `reconnected` came at 14:41:48 with `persist-test` restored, connected and ready. No `/mcp`. |
| Bridge worker restart | NOT RUN (needs HTTP mode) | The session runs over stdio from `.mcp.json`: claude.exe 7804 → supervisor 98044 → worker 111364. The restart guarantee is HTTP-only, so it wasn't tested. The `/mcp` reconnect at 14:13 was a client reconnect, not a worker kill. |
| Steer to charger | PASS | turn-toward-image-point landed within about 10 px of `expectedPixel`. approach-image-point turned and drove the requested distance, then handed over. See V1. |
| Outcomes | PASS | turn-to-face with no visible face: `SUCCESS` + `physical: not verified because no target face pose was available`, `endReason: face-pose-unavailable`. |
| get_context | PASS | Used at turn starts. Compact. Stale sightings were flagged. |
| Map picture | PASS (image) / FAIL (size) | The 384 px render is correct (robot on charger, faded unanchored layers). The text exceeded 25k tokens and was truncated. See M1. |
| Carry guard | PASS | `set-carrying` on with the lamp. `PetDetectionShort` played with `useSafeLiftMotion:false`. The lift stayed up (operator confirmed). The direct lift command still lowered it. |
| Say with named animation | NOT TESTABLE | The client's `say-text` schema exposes only `text`. See E1. |
| Auto expression | PARTIAL | "Hello Jim! It's so good to see you!" gave CodeLabHappy (0.61/0.30, played anim_meetcozmo_celebration_02). Neutral lines gave none. "Hmm, I wonder where my cube went?" scored 0.25: no CodeLabWondering. See E2. |
| Re-check drive-off | PASS | (The first try was cancelled by Claude's own concurrent `freeplay false`; see O1.) |
| Re-check come here | PASS | VC_ComeHere ran, drove, tracked, and ended normally. The first try timed out with no frontal face in 30 s. |
| Re-check look for me | PASS | |
| Re-check cliff hold | **FAIL: robot tipped over the edge** | See K1. |

## Findings for the code side (priority order)

- **K1. The cliff stop leaves him tipping over the edge, then the pickup reaction locks out recovery (safety).**
  - Sequence:
    - Drive forward at 30 mm/s toward a diagonal desk edge.
    - `StoppingDueToCliff`, `C2:cliff-hold-still: holding animation body` (line 280725 of 081327).
    - `HandleCliffEvent.Detected … DetectedFlags = 0x03`.
    - About 0.8 s later, `RobotPickedUp` (off-treads InAir). The robot had tipped forward over the edge.
    - The operator reported "still over the cliff".
  - While RobotPickedUp ran, every action was refused (`External actions are disabled by a reaction`, ActionQueue 0x0053D94C..0x0053D9A2), including Claude's reverse.
  - Recovery only came when the robot fell back onto its treads (14:38:19).
  - The log also shows `Stopping movement … BODY_TRACK, [DriveStraight][3000497]` at the stop. Check whether that DriveStraight was still commanding forward motion after the cliff stop.
  - The session 8 pass was at a square edge. This one was diagonal.
- **C1. Charger marker detection stops after docking once.**
  - The last charger-seen was 14:19:19, about 27 s before the dock at 14:19:46.
  - None afterwards, including the charger straight on at about 15 cm, and the annotated frames with the marker plainly visible (e.g. imageId 18934).
  - Face detection still worked afterwards (Jim recognised 14:25, 14:35, 14:37).
  - Also check whether the charger marker is suppressed while on the charger and not restored after drive-off / wake / pickup.
  - Separately: at session start he did not register the marker beyond about 17–20 cm (guide says about 15 cm), so the low-head sweep can't find a charger 20–25 cm away. The hint is what made it findable.
- **D1. Native charger mount fails repeatedly; the charger heading wobbles.**
  - The charger yaw estimate varied by about ±6° between sightings (−1.23, −1.26, −1.41 rad), close to the 7.5° docking tolerance.
  - One mount attempt had the left tread stalled (6 UnexpectedMovement, left 0 mm/s, right −60…−85 mm/s).
  - What worked (operator-guided):
    - visually centre on the marker about 10 cm from the opening;
    - read the distance;
    - turn exactly 180° with `toleranceRadians 0.01`;
    - reverse about 175 mm from a 99 mm charger reading. The engine stopped on contact.
  - The operator's diagnosis: an early turn-around plus a long reverse lets a small heading error drift him off the ramp. Turn around closer and check the heading before reversing.
  - Also: C2 `chargerMemory` and the engine's own charger pose disagreed by about 6 cm at one point (memory 97 mm/−6°, engine 159 mm/0°).
- **X1. Explore never reaches its leg logic.**
  - The opening look-around uses the face-search animation set. A face recognition fired AcknowledgeFace mid-scan, and the scan then timed out at 30 s.
  - Explore should lock FacePositionUpdated during its scan, or use a scan that isn't the face search.
  - The reply was also huge (all hazards), like M1.
- **M1. get_map / explore replies are unbounded.**
  - `rememberedHazards` lists every remembered edge from every archived layer and ignores `limit`.
  - One `get_map render:true` exceeded 25k tokens.
  - Needs a cap, or per-layer counts with a nearest-N list.
- **V1. The image-point tools' pose window is too short for an LLM.**
  - Refused with "outside the pose history window" 4–7 s after the frame, three times.
  - An LLM takes several seconds to look at an image and decide.
  - Suggest a window of at least 15 s, or a fresh-image auto-retry when the target is still in view.
- **S2. Speech is cut off by AcknowledgeFace.**
  - "Hmm, I wonder where my cube went?" was cancelled mid-sentence when Jim was recognised (14:21:06).
  - Lock FacePositionUpdated while `say-text` runs, or document that the LLM should.
- **E1.** The client's `say-text` schema has only `text`: no trigger parameter, though the guide describes one. Check the tool registration.
- **E2.** The expression classifier missed an obvious "wondering" question (0.25). Probably needs more example lines per trigger.
- **A1. `anim_reacttoblock_stuckonblock_01` (ReactToPlacedOnSlope) played silent.** The engine logged `Audio is not needed right now` (empty selected event vector, 0x0059A0BA..0x0059A118). Other animations had sound. Check whether the shipped clip really has no audio events.
- **O1. Calling `freeplay false` during `drive-off-charger` cancels the drive-off.**
  - Also: after a `/mcp` reconnect, Freeplay was enabled again, and `wake` then drove him off the charger.
  - Document: turn Freeplay off first, then drive off.

## Notes for the next driver

- Call image-point tools immediately after `get_camera_image`, with no deliberation in between.
- Docking that worked:
  - centre the marker about 10 cm out;
  - turn 180° with tight tolerance;
  - reverse about 175 mm from a 99 mm `knownChargers.relative` distance.
- Lock FacePositionUpdated during speech, scans and follow.
- Use the go-home `help` bearing when the sweep fails. It was accurate.
