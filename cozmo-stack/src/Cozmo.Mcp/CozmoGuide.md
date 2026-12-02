# Cozmo operating guide

## Connecting over HTTP

Start the bridge in its own terminal with the usual options and `--http-port 8787`. Register it once with `claude mcp add --transport http cozmo http://127.0.0.1:8787/mcp`. Keep the terminal open. The supervisor restarts a failed worker on the same port and keeps each workerâ€™s evidence in a separate directory. After a restart, read fresh state before deciding whether an interrupted command needs another attempt. The stdio launch command remains available.

## Speaking with expression

For a warm hello, use `say-text` with `NamedFaceInitialGreeting`. Try `CodeLabWondering` for a question or `AcknowledgeFaceNamed` for recognition. Their shipped clips contain the speech playback event. Other triggers can play their own sounds without speaking the supplied words. The engine selects the clip using its normal mood and cooldown rules. Optionally set `tracksToLock` to a sum of head (1), lift (2), and body (4). Direct speech remains available with `--baseline` or when automatic expression abstains. With `C2:speech-expression`, the speech command temporarily holds the FacePositionUpdated reaction lock while speaking. On the charger platform it additionally suppresses the canned animation body track (mask 4) and holds PlacedOnCharger until speech ends so a contact blip cannot cut the sentence short. The native contact reports still arrive; cliff and safety reactions remain available.

With normal MCP defaults, `C2:speech-expression` chooses a shipped gesture for sufficiently expressive sentences without calling the LLM. An explicit trigger always takes priority. The reply reports the selected trigger (or none), similarity, margin and reason. The C2-only automatic path adds the native speech event to a private copy of a gesture that lacks it, retaining authored keyframes and the normal engine clip selection. The baseline and explicit-trigger path never modify clips. Install the model once with `scripts/install-speech-expression-model.ps1` from the repository root; set `COZMO_SPEECH_EXPRESSION_MODEL` if installed elsewhere. If the weights are absent or inference fails, plain direct speech is used and the reason is logged. The pinned Apache-2.0 all-MiniLM-L6-v2 quantized CPU ONNX model is 23,046,789 bytes plus a 231,508-byte vocabulary. Ten CodeLab gestures cover joy, celebration, curiosity, excitement, frustration, boredom, fear, surprise, sadness and winning. Selection requires cosine similarity at least 0.52 and a 0.10 margin over both the next emotion and the nearest neutral example; this is a deliberately conservative heuristic, not a probability.

If Cozmo is holding an unmarked object, call `set-carrying` with `enabled:true` and an optional note. The C2 carry guard holds animation lift tracks (not direct lift commands), without disabling any reactions. Look at `carryGuard` in state/context; the native `isCarrying` and `carriedObjectId` still describe known marked objects. It clears when the robot detects being picked up, on an explicit put-down request, or when you turn it off. Disabled with `--baseline`.

For visual steering, `turn-toward-image-point` reports `expectedPixel` from the measured final body/head angles; this is an angular prediction only, not a depth or parallax estimate. Returned image IDs with a stamped exposure pose remain usable for 60 seconds after delivery, even after another image is returned; a changed origin or missing exposure pose is refused. The aim uses that imageâ€™s heading and head angle, not the cameraâ€™s current direction. `approach-image-point` takes a returned image ID, x, optional y, and a positive `distanceMm`; it turns then drives at most 200 mm at 50 mm/s, with native cliff and unexpected-movement handling left enabled. Choose a short, visibly clear route. It stops on a cliff/pickup/unexpected movement and returns the stop reason, its native result, and a fresh image ID if one arrives within two seconds after the drive. Call `get_camera_image` to inspect it; if no fresh frame arrived, do not treat the old frame as fresh. `ground-distance` estimates a pixel on the flat floor (origin z=0) using the returned imageâ€™s calibration and full exposure camera pose. It reports the world point plus current and image-time distance/bearing and one-pixel sensitivity. Above-horizon or >500 mm estimates are refused. One vertical pixel is roughly 1 mm at 100 mm, 8 mm at 300 mm and 20 mm at 500 mm with nominal geometry; a one-degree floor/pose error can exceed 100 mm near the range limit. This is not object depth or obstacle detection. For a clear floor pixel supply `y` and `stopShortMm` instead of (or together with) `distanceMm` to `approach-image-point`; it turns toward the measured world point and drives the remaining range minus that margin, capped at 200 mm and any supplied distanceMm. The head is unchanged in this mode.

## Working together

Call `get_context` at the start of each turn. Pass the previous cursor to read new significant events, and check gap, truncated and sighting ages before relying on old positions. `limit` caps each context list, `omitted` counts items left out, and the cursor resumes remaining significant events (8 KiB context budget).

Use `look-around` for one scan of 4â€“8 headings (default 6). It uses native turn completion, returns a PNG and stamped world/relative heading, head angle and pose per heading, and can return to the start heading (`returnToStart`, default true). `headRadians` is optional; a low head angle helps see the floor. All returned image IDs remain usable for 60 seconds from the scan reply. A safety stop ends the scan with a reason and partial images. Use this to find a person visually when the native recognizer cannot see a distant or backlit face. Look with `get_camera_image` first. You can often recognize a charger, cube or person before Cozmo reports one.
In the November 20 run he first registered the charger at about 15 cm and saw cubes farther away [dock-arrival].
His map records detected markers and cliffs. Remember landmarks and check each new view for desk edges and clutter [map-content].

If you see the target, use `turn-toward-image-point` with the returned imageId and pixel x (optionally y).
Take a short drive along a clear path and look again after each step. Once a charger-seen, cube-seen or face-seen
event identifies the target, hand over to `mount-charger`, `pickup` or `turn-to-face`.
His marker-based docking, pickup, face turns and reactions handle the close-range work.
Use `go-home` or `explore` to search when neither of you can see the target.
While steering, turn Freeplay off or hold a named reaction lock (never cliff protection); restore control after handover. Turn Freeplay off before starting drive-off-charger: sending freeplay false during the drive-off cancels that behavior. Freeplay can re-enable after drive-off-charger/wake.

## Working with him

- Read `get_state` and check `connection.connected` and `connection.ready` before an action. `pose` gives x, y and z in millimeters, heading in radians, the current `originId` and `poseFrameId`, and the object Cozmo is localized to when one is known. `robotTimestamp` and `ageMs` describe the last odometry estimate applied in that frame. They can be null after a frame change until fresh odometry arrives.
- Use `get_map` for Cozmo's current memory map. The default window extends 500 mm in each direction around him. Set `radiusMm` or `limit` to refine the request. Bounds are `[minX,minY,maxX,maxY]` in millimeters. Robot-relative bounds enclose the same cell with forward as +X and left as +Y. `Unknown` means the map has no content for that cell. Compare origin IDs before using older coordinates. `truncated` and `omitted` describe the bounded metadata: 64 nearest regions by default, at most 16 nearest hazard/object/landmark details and layer summaries (or fewer with `limit` or the 16 KiB metadata budget). Per-layer counts include omitted items; anchored hazards are ordered by proximity, unanchored details have no comparable distance. Set `render: true` for a 192 Ãƒâ€” 192 world-aligned PNG of the requested window with Cozmo's heading and located objects. Red marks cliffs, blue marks the charger, yellow marks edges, and purple marks other obstacles.
- The map and planner see the locations derived from recognized markers and detected cliffs, with other map content only when the engine has a corresponding detection. Desk cables and other unmarked clutter can be absent from the map [map-content]. Use the camera to pre-position Cozmo for a clear, short approach before pickup, stacking or mounting the charger near clutter.
- Look with `get_camera_image` before moving or manipulating an object. `annotate` adds matching face/object boxes. This reads the existing camera stream; it does not enable a different vision mode. With `annotate`, the returned image can be older than the newest received frame. Empty boxes mean there were no matching reports for the returned image.
- Use the current `worldObjectId` from `knownCubes` or `knownChargers` for object actions. `factoryId` and `radioObjectId` identify different things. Face actions use the signed `faceId` from state/events; follow `face-id-changed` updates.
- Read the entire action result, including `detail`, `report`, `during` and any `why`. Then check fresh state or camera observations for the physical result.
- Read `outcome` for the submitted intent, admission, terminal engine result and physical observation. A native success can leave the physical outcome unverified. Evidence includes its source and age when available. A track-face receipt and its terminal action-completed event share an intentId. A lost link, closed session or gap in event history makes the outcome unknown. Look again before deciding whether to send a new command.
- While a call is pending, other state, camera and event calls remain available. Use `read_events` with the last returned `cursor` as `since`. Set `waitMs` up to 30000 to wait for matching events. Set `significantOnly: true` to wait for events marked significant in the selected view. Choose `types` to include or `excludeTypes` to exclude named event types. `limit` counts matching events before compaction and defaults to 100. Reuse the new cursor even if a page has fewer than 100 events. An empty page after waiting is a timeout. `gap=true` means older events were evicted [senses].
- Use `request-behavior` with a shipped BehaviorID (e.g. `VC_SearchForFace`, `VC_ComeHere`, `VC_HowAreYouDoing_AllGood`, `Hiking_LookInPlace360`, `SparksLookInPlace`, `EarnedSparks`). It submits one native Selection run; the engine decides readiness, reactions and whether it runs. Watch behavior-change events, not the submitted reply. If the native selection gate declines it, `behavior-request-not-runnable` reports the readiness reason; the request stays selected and may run when the condition changes. If Freeplay was enabled, the activity returns after that run is spent.
- `request-spark` takes the exact shipped Spark name: BuildPyramid, CozmoSings, FireTruckAlarm, FistBump, SparksGatherCubes, KnockOverThreeCubeStack, PeekABoo, PickupCube, PopAWheelieAction, PounceOnMotionAction, RollCube, StackTwoCubes, TrackLaser, Workout. Count cancels. It enables Freeplay if needed and gives the raw requested Spark to the engine; admission is not a claim that it ran.
- `play-arbitrary-anim` takes a shipped AnimationTrigger and requests one PlayArbitraryAnim behavior run; unlike a direct animation action, it runs the configured behavior.
- Native reactions and activity changes can interrupt an admitted action. Use `during` to see those events before choosing another command. `track-face` returns on admission with `report.actionTag`; tracking continues until the native action ends or is cancelled. Read `activeActions` in `get_state` and call `cancel-action` with that tag to end it. Read the matching `action-completed` event for the native result.
- Before a multi-step task like stacking or enrolling a face, use `lock-reactions` with a task-specific ID and the reaction triggers you need to suppress. For example, lock `["CubeMoved","ObjectPositionUpdated"]` while stacking. Trigger names are case-sensitive. `"all"` disables every mapped trigger while the lock is held. Use `unlock-reactions` with the same ID when the task ends. Other IDs continue to hold their locks.

## Optional improvements (C2)

The MCP executable enables the named C2 host extensions by default. Start with `--baseline` to disable all of them and retain original engine behavior. In `get_state`, `c2Extensions` lists the enabled names and `cliffHoldActive` indicates whether animation body motion is currently held.

- `C2:cliff-hold-still`: after the native cliff stop or a detected CliffEvent, hold the animation body track; head, lift, face, sound and other tracks continue. Already unsent body and turn-to-recorded-heading messages are discarded; the device's animation body mask is held too. The original engine's retreat decision and direct backup remain available. Release after Undetected and the pending native cliff reaction's retreat/finish decision. This does not establish that the robot is physically safe at an edge; do not direct it to drive until it has safe clearance.

- `C2:charger-memory`: `chargerMemory` in `get_state` and `get_map` retains the unique charger's flat ground-plane position and circular heading average across distinct accepted sightings. Near, square-on observations carry more weight than distant/oblique ones. `sightings` counts the observations contributing to that estimate; `unanchoredSightings` counts retained evidence in other coordinate roots. Only `anchored: true` is in the current origin. When unanchored, remember the charger but do not use its old coordinates; a verified native re-localization can rejoin them. In the map, `fusedCharger` replaces the drawn position while `chargerEstimate` remains the latest original sighting's diagnostic tilt. `memoryOnly: true` is remembered, not a commandable native object; use IDs in `knownChargers` for native object commands. Memory for unrelated roots is not averaged by numeric ID alone.
- `C2:map-save` writes charger, cube and hazard maps on worker shutdown under the stack settings folder, keyed by robot body serial. At the next connection all saved layers start unanchored. A fresh charger sighting or a matching cube factory ID can rejoin them. Saved world object IDs cannot be used as live command targets.
- `C2:map-image` changes `get_map` with `render: true` to a 384 Ã— 384 world-aligned picture of the requested window: +X right, +Y up (arrows bottom left), a scale bar bottom right, and a grey cross at the world origin when in view. Cozmo is a white disc whose line points along his heading. The charger is cyan, cubes are lavender (outline only means remembered, not currently located), faces are orange discs, and remembered hazards are red polygons; region cells keep the colours above. Layers whose offset from the current map is unknown (after a pickup, or loaded by `C2:map-save`) are drawn faded in 128 px panels below the map, each in its own coordinates and labelled `?<origin>`; do not read positions across panels. `image` in the result gives the pixel scale, the legend, the drawn faces and each panel's origin and scale. The PNG uses the full map within its viewport; the text lists can omit details to stay bounded.
- `C2:map-obstacle-memory` retains observed hazards for 24 hours. `get_map.rememberedHazards` lists their age in milliseconds, original polygon and current polygon when anchored. Rejoined cliffs and edges block ray queries and enter the lattice planner as hard obstacles. Other remembered obstacles use the native obstacle penalty.
- `C2:map-reanchor` keeps observed charger and cube poses in their original map. In `get_map.roomMaps`, disconnected layers have `anchored=false`. Seeing the charger or a known cube joins the frames. `toCurrent` transforms local coordinates to the active map and `rejoinedAt` records when the connection was made. Memory-only objects are map evidence. Use a live world ID for commands.
- `C2:pet-verification` requires two detector scores of at least 900 for the same pet in distinct images within one second before ReactToPet can interrupt. An overlapping face observed within 250 ms vetoes the reaction. During deliberate face work, hold a named `PetInitialDetection` reaction lock and release it afterwards.
- `C2:person-follow` lets a commanded `track-face` follow explicit ID changes and reacquire a nearby face in the same origin after a gap of 0.25 to 3 seconds. The nearest sighting must be within 80 mm and at least 40 mm closer than any competing candidate. Temporary IDs need two observations. A fresh observation of the enrolled target in the same origin takes priority over a temporary or session-only ID. An unknown target still requires a unique nearby observation, and a different enrolled identity is excluded. Reaction and cancellation rules still apply.
- `C2:slope-putdown` gives a put-down up to 10 seconds to settle. The extra slope check requires fresh nonzero pitch, on-treads posture and the engine's quiet gyro interval. If ReturnedToTreads recalibrates the head, it waits for the calibration completion and restored pitch rather than consuming the check during the reset. It runs once and logs its decision; the native (10, 55) degree gate is unchanged.
- `C2:link-reconnect` keeps this MCP session open after a Wi-Fi receive timeout. Watch for `link-lost`, `link-still-lost` (once per minute) and `reconnected`. Failed readiness gates retry after 5 seconds until the session ends. Scheduled charger sleep also reports link-lost (SleepPlacedOnCharger); use connect only when you want to reconnect. Sleep does not trigger automatic retries. Explicit operator reaction locks are restored after reconnect and listed in reconnected. Outstanding actions, the live map origin, and face IDs expire. After reconnection read fresh state before issuing a command. Disabled with `--baseline`.
- `C2:face-requests` uses face poses observed in the current origin within two seconds. `search-for-face` scans when only stale faces remain. `come-here` finds a fresh face and submits the native approach. `face-directed-response` turns to the fresh face and plays the shipped all-good response. Inspect the returned face ID and outcome. Disabled with `--baseline`.
- `C2:map-explore` enables `explore`. It looks around in place and requests short planned legs until the time limit, preferring unknown ground and avoiding mapped hazards. During each opening look-around it holds only the FacePositionUpdated reaction lock so acknowledgment cannot interrupt the scan, and releases it before the drive leg. Safety reactions stay enabled. Set `maxSeconds` (1Ã¢â‚¬â€œ120, default 30), or cancel the MCP request to stop early. A cliff or pickup ends the command. Planner refusals record the blocked goal and select a different leg. A front obstruction permits a native back-off only when the rear corridor is clear. The report lists the stopping reason, blocked legs, completed legs, observed charger, cube and face IDs, and newly remembered hazards. `limit` caps the report lists (default 16, 8 KiB report budget), and `omitted` counts hidden entries. Disabled with `--baseline`.
- `go-home` uses charger memory, rejoins a remembered map by looking around in place, approaches the viewing pose, then mounts using a live charger ID. Read `report.stages` and check fresh charger contact. Disabled with `--baseline`. It searches low with bounded in-place turns; after a NOT_ON_CHARGER result it waits 500 ms for contacts before retrying. Native result remains separate from observed contacts. A planner refusal includes `plannerContext` (8 KiB max): local native-cell and remembered-hazard counts by type, omitted counts, and at most 16 nearest blocking-first details shared among start, requested approach and pre-dock points. Remembered details carry bounding boxes, not full polygons.
- `C2:charger-drive-off`: use `drive-off-charger` while Cozmo is on the platform, including during ReactToOnCharger. It cancels pending charger sleep and requests one shipped drive-off behavior. Watch behavior events and charger state to confirm departure. Use `mount-charger` with a located charger ID for the return trip. Disabled with `--baseline`.
- `C2:charger-dock`: `mount-charger` requires three distinct sightings of the requested live charger, current-origin fused flat pose, heading confidence >= 0.95, a sighting within 2 seconds and square-on alignment within 7.5 degrees. If needed it approaches the native pre-dock viewing pose and waits up to 5 seconds for a fresh sighting. A close-in view within 200 mm, within the native 30-degree pose-match angle, passing the native align pre-action check and with no mapped cliff, edge or other obstacle in the padded approach corridor, can go directly to the native marker-alignment stage without a pre-dock path. A completed viewing path that missed the native arrival tolerance may proceed this way only if the independently refreshed view meets those same checks. The final approach and turn use the fresh native charger pose, not the remembered weighted estimate. After the native close alignment the charger must still have a fresh observation, the dock point must be in the native reverse span, and the robot must reach the selected heading within the native 2-degree turn tolerance before reverse starts. It retries a failed native mount up to twice, re-observing before each retry. The UnexpectedMovement reaction alone is locked through docking; cliff protection is never disabled by this extension. A refusal or failed attempt provides a reason. Use the current ID from knownChargers.

## Reading results

`isError` is the MCP tool error flag. `structuredContent` contains the same JSON as the text content block.

For motion, animation and speech, `admitted` reports whether the action was accepted; `status=completed` means its attempt ended. `engineResult=0` / `SUCCESS` is the native success code [why]. Nonzero codes retain their native names. `owner-retired` means the original robot owner went away; `not-admitted` means no action was accepted. Check the specific tool's `report` and subsequent observations to interpret success.

Action tools accept optional `waitAdmittedMs` from 0 to 30000. The default of 0 makes one admission attempt. A positive value lets a reaction finish before resubmitting a refused action. An action already admitted keeps its original result, including an interruption. `admissionWait` reports `waitedMs`, the blocking `reactions`, and whether the wait `timedOut`.

For a reaction refusal, `why.snapshot.reaction` names the trigger and behavior at admission. If `ReactToOnCharger` is holding the action, call `wake` and wait for the reaction to end. When Freeplay is enabled it can choose DriveOffCharger. Sliding him off the charger leaves the sleep reaction active.

**Turn to a face:** an unknown ID can return native SUCCESS and turn nowhere. `report.facePoseAvailable=false` and `detail` identify that case [findings]. An enrolled name alone does not establish a current visible pose.

**Animation:** inspect `report.animationName`, `report.playbackTag`, `truncatedByRobot` and `playbackIssues`. A robot buffer cutoff can leave native SUCCESS while MCP `isError=true`. The issues report observed early ending/BufferFull evidence; tag/name may be null when association is unknown. A selected clip does not establish that the robot played its whole stream. Use the playback observations and what was seen/heard [budget].

`why.engineResultName` preserves the native result name. `why.snapshot` contains captured per-command comparisons/observations; `why.hint` explains them. `why.checkAvailable=false` means no applicable native failure check was captured. Earlier comparisons may have been superseded by later steps. Untagged docking observations do not by themselves establish a failure cause [why].

`during` covers the event window from invocation through completion. Compact replies keep single sightings and other events in `events`. Repeated `face-seen`, `cube-seen`, `charger-seen`, and `robot-state` observations are grouped in `sightings`, with counts, first and last timestamps, and the last payload. Compact `during` and `read_events` also group repeat `face-recognised` events by face ID and name. The counts cover the repeats. Each face's first recognition and name changes stay as individual entries. A compact face entry carries the ID, name when known, recognition flag, and distance and bearing when the latest robot pose shares its origin. Full face details include landmarks and expression, gaze and blink values. A matching animation start and end or abort in a compact action window become one entry in `during.animations`. Unmatched animation events stay in `during.events`. An oversized `during` page includes a `continuation`. Pass its `since` and `excludeTypes` to `read_events` and keep paging through `through`. When the complete compact action window fits only once, `structuredContent` carries it and the text includes the action result and identity entries with `during.detailsInStructuredContent: true`. Use event cursors to deduplicate any completion already in the action reply. Compact `behavior-changed` events include the behavior names and, when selected through a reaction or Freeplay, the trigger or activity decision that started the behavior. The action's own `cursor` still marks the end of its window.

For a host on the Cozmo machine, start the server with `--event-stream-port 8765`
and send one newline-terminated JSON subscription to `127.0.0.1:8765`, such as
`{"significantOnly":true}`. For interactive Claude Code, add `--channel` to
the MCP server arguments and enable the configured server as a development
channel. It pushes significant event pages after initialization. Reactions carry
trigger names and the names of the behaviors that started or ended. Falling and
landing after a fall are significant. Failed completions and completions from
other callers are pushed. Your own successful completions are not pushed; they
remain in ordinary tool results and `read_events`. For admission-only
`track-face`, read the matching terminal event to see success.

The channel reports a face once per approach and again on recognition or an
identity change. It can fold a new temporary ID into one nearby approach if the
last sighting was 0.3 to 10 seconds ago and its position is within 200 mm in the
same origin. After ten seconds without a sighting, the next observation starts
a new approach. This is presentation grouping of temporary tracks. Use
`face-id-changed` for the engine's identity updates. The server README has
examples for the channel and the full-record TCP and C# feeds.

Use `duringDetail: "full"` (or `detail: true`) for a detailed action window: repeated sightings are grouped by event type and face/object ID, with count, first/last times and the full last payload. The action reply targets 19,750 UTF-8 bytes (structured content plus its text echo, before the RPC wrapper). `during.omittedCount` counts retained raw events not represented in the reply; if nonzero, page `read_events` from `during.continuation.since` through `through`. Failures, recognitions of changed identities, reactions, cliffs and safety reports remain in full; if those and the action report alone exceed the budget, `budgetExceeded` is true rather than hiding evidence. `gap` still means older feed entries were evicted. On `read_events`, `detail: "full"` keeps all matching event payloads within the chosen limit. Poll during long calls if you need the raw history before the feed evicts it [senses].

**Faces:** `teach-face` and `enroll-face` are aliases. Native success returns `faceOperation.outcome=enrolled`, face ID/name and engineResult=0. Failure returns the native reason or `no-report`; a failed save can leave a partial named record. Rename and erase return `confirmed`, with `renamed` or `erased` and the ID/name information. Their confirmations acknowledge the mutation before NV persistence or optional spoken-response completion. Erase's native report name is empty; `lastKnownName` is a labeled host snapshot. Continued sightings can register an unnamed guest, even with the same ID. After enrollment/rename, wait for a fresh named observation separately [faces].

**Settings:** `freeplay` returns `submitted` after the activity input is handled. Its reply reports the observed state. An explicit setting also supplies the mode restored on wake. Needs settings return their confirmed status, including `loaded`/`applied`; they have no native action result. `set_needs` requires real mode and loaded stored needs. Full needs mode refills and pauses native needs. Real mode resumes them. Read `needs-changed` for the reported levels, brackets and causing action, and `freeplay-sparks-awarded` for the engineÃ¢â‚¬â„¢s reward amount and display key.

**Lights**

Use `set-backpack-lights` or `set-cube-lights` with RGB hex colours and millisecond periods and transitions. Omit `ledMask` for all LEDs, or add the bits shown in the tool schema. Use a connected cube's `worldObjectId` as `objectId`. `report.leds` lists the requested pattern for every LED. `submitted` means the engine accepted the backpack pattern or queued the cube pattern for the robot. Charging and other light sources can take priority on the backpack. Freeplay can replace cube output on its next light update.

## Camera and short moves

`get_camera_image` reports `liftInView` for the returned image. When true, `liftRegion` gives the estimated pixel bounds of CozmoÃ¢â‚¬â„¢s own lift. Use the region to identify lift pixels before deciding what to approach. Null means calibration or the matching pose history was unavailable. An empty detection list only describes what the detector could report from that view.

`drive-straight` accepts `shouldPlayAnimation: false` to skip the driving animation. The shipped default is true. `turn-in-place` uses the native turn action, whose request takes angle, speed, acceleration, tolerance and absolute heading.

## Approaching the charger

Look at the charger marker, use its current world ID, and line up square before `mount-charger`. The final approach rechecks its current generated predock goal after visual verification.

A charger can be present while its marker is still too small or partial to detect. In the November 20 session it first registered at roughly 15 cm. The cube markers were visible farther away in that setup. The 27 Ãƒâ€” 20 mm charger marker has 86% of the area of a cubeÃ¢â‚¬â„¢s 25 Ãƒâ€” 25 mm marker. The detector applies the same 19-pixel component-area and 25-pixel quad cross-product gates. In the November 19 stationary replay, a partial 26 Ãƒâ€” 13 px charger contour failed corner extraction and a clearer 31 Ãƒâ€” 20 px contour passed. Range varies with pose and lighting [dock-arrival].

The recorded poses required absolute yaw error strictly below approximately 7.5 degrees and a Y offset within approximately 21 mm [charger]. The translation thresholds depend on the generated geometry; these are the recorded examples' bounds, not a universal fixed box. The comparisons in `why` use robot MAIN-parent axes. Use the captured live bounds when available and the current camera/state to plan a correction. Seeing the charger or completing a preceding turn does not establish that the final approach passed.

A `why.snapshot.pathArrival` comparison comes from DriveToPose after the firmware path completes. This earlier check compares the full goal rotation within 10 degrees and applies its XYZ tolerances. The snapshot gives the selected goal, arrival pose, and rotation error when the comparison reached it [dock-arrival].

A charger mount can be cancelled by a cliff stop or unexpected movement during the approach, reverse, or forward retry. The robot's stop packet can cancel the action before the detailed `cliff-detected` report arrives. `sensors` is a bitmask. Values 1 and 2 identify front left and front right, and 4 and 8 identify back left and back right. A value of 3 means both front sensors reported a cliff, and `stoppedForCliff` records whether firmware stopped. Check later events and the current state before deciding what happened. The report alone cannot distinguish a real edge from another surface or obstruction [charger-interruptions].

On completion, check fresh `isOnCharger` and `isCharging`. A native failure's `why` may describe the final pose comparison, backup pitch, planner state, or an unavailable check [charger, why].

`going-to-sleep` is a notice that the charger reaction armed the idle timers. The shipped defaults queue the sleep animation after 300 seconds and request disconnect after 330 seconds. A separate `robot-disconnected` with reason `WifiTimeout` means the engine stopped receiving datagrams for about five seconds. It can happen while the robot is already on the charger and the sleep timers are still pending [charger-interruptions].

## `get_state` fields

This is a snapshot of the latest available data. `timestampUtc` is the host read time; observation timestamps belong to the robot clock. A null/unavailable pose or reading is not a zero measurement.

| Field | Meaning |
| --- | --- |
| `timestampUtc` | Host UTC time of this snapshot. |
| `connection` | `connected`, engine `ready`, and transport `link`; readiness comes from delivered engine readiness. |
| `batteryVolts` | Latest robot battery reading, or null without a connected state. |
| `physical` | Latest F0 robot timestamp, signed `pitchRad`, `rollRad` (null: firmware sends pitch/yaw, not roll), raw `gyroRadps` (x/y/z rad/s), `accelerometerMmps2` (x/y/z mm/sÃ‚Â²), filtered acceleration and magnitude (mm/sÃ‚Â²), raw status and native motion/treads flags. `still` complements `moving`; it is not a new IMU classifier. |
| `camera` | Last accepted `EnableColorImages` and `SetHeadlight` commands (not firmware confirmation): `colorMode` is color, grayscale, or engine-default before the first send; `irHeadlightOn` is null until sent. Retained through disconnect. Non-baseline MCP starts in color and re-sends session choices on a newly connected ready robot. |
| `physicalReactionChecks` | Per configured physical reaction, current enable/interruption gates, native source reference, and last actual evaluation (null before the first check). Values can be stale while the strategy is locked or blocked by another reaction. |
| `isCarrying`, `carriedObjectId` | Carrying state and engine object ID, or unavailable/null. |
| `isOnCharger`, `isCharging` | Latest native contact/charging state, or null when unavailable. |
| `activity`, `highLevelActivity`, `behavior`, `reaction` | Latest activity and reaction observations; null when unavailable. |
| `reactionLocks` | Current named locks, each with its `id` and mapped `triggers`. Cozmo and the caller can both hold locks. |
| `needs` | `keepFull`, `loaded`, `applied`, `paused`, plus `repair`, `energy`, `play`. Loaded needs include `brackets` for all three levels. `selectedSevereNeed` follows the selected severe activity, or the current expression when that activity has ended. `expressedSevereNeed` reports the current expression, which can start or clear while the activity is still running. |
| `knownFaces` | Signed `faceId`, `name`, `lastObservedTimestamp`, `enrolled`, `relative`. Enrolled names can remain without a current sighting. |
| `knownCubes` | `factoryId`, `radioObjectId`, command `worldObjectId`, `type`, radio `connected`, `poseState`, `lastObservedTimestamp`, `relative`. A radio disconnect removes the previous pose from this list. A new sighting can provide a world ID even while the radio is disconnected. |
| `knownChargers` | Command `worldObjectId`, `poseState`, `lastObservedTimestamp`, `relative`, in the current origin. |

`physicalReactionChecks` is read-only. Slope exposes `pitchDeg`, `maxAbsGyroRadps`,
`quietForSec` and `lastPickupAgeSec` against strict (+10,+55) degrees, >0.4 s
quiet at or below the 0.01 rad/s activity threshold, and pickup or <1.5 s since the
last pickup stamp (`0x0061455C..0x00614688`). Generic reactions show whether the
behavior was runnable, the consumed latch, last event/filter outcome and its age,
and the required off-treads states. Impact (`RobotFalling`) uses the 3000 ms
falling-start latch timeout (`0x0060D838`, `0x0060F3BC..0x0060F454`) and the body
records whether a falling-stop intensity exceeded 1000 (`0x0060643C..0x0060644E`)
and calibration arrived. UnexpectedMovement also includes its latest detector
branch, count before/after, wheel-speed sum (mm/s) and checked gyro Z/mismatch
(rad/s), against its 20 mm/s, 0.1745329 rad/s, 0.2 rad/s and count >10 thresholds
(`0x0063E398..0x0063E5BA`). A null field means that check was not reached.
Read-only observations do not consume latches or run a strategy again.

For chargers in `get_map.objects`, `chargerEstimate` reports the latest stored
sighting timestamp, signed Euler `pitchDeg` and `rollDeg` of the estimated charger
pose in the current world origin. `viewingAngleDeg` is the unsigned angle
(0Ã¢â‚¬â€œ180Ã‚Â°) from the charger's front (-X) axis to the robot at the sighting, using
native pose history where retained; null if that pose is unavailable.
`currentViewingAngleDeg` uses the current robot pose. Non-chargers have null
`chargerEstimate`. These are diagnostic estimates, not proof of alignment.

The `hiccups-started` event reports one train start, with `source` equal to
`scheduled` or `overfeeding-notification` (`gameToEngineTag` 164 for the latter,
otherwise null). The native occurrence timer can start a train without food or
Freeplay; no extra hiccup or engine event is generated by reading the report.
`relative` has `xMm`, `yMm`, `zMm` in robot MAIN axes, planar `distanceMm`, and `bearingDeg` positive to the robot's left. Null means the pose could not be expressed relative to the robot, or no observed pose is available. `go-to-pose` instead takes an established target in the current world origin [senses].

Use `set_camera_color` with `enabled: true` to request colour on the camera's current stream. Use `enabled: false` to request greyscale again. The tool confirms the requested setting. Check `isColor` on a newer frame to see what the robot sent. The same vision modes keep supplying face and marker detections from the grey image derived from each colour frame.

Use `set-headlight` with `enabled: true` to turn on the infrared light beside the camera when the room is dark. People cannot see it, but the camera can. Turn it off with `enabled: false`. The robot does not report the light's state, so the tool only confirms what it sent.

`get_camera_image` returns PNG image content and metadata: `imageId`, `robotTimestamp`, `receivedUtc`, dimensions, `isColor`, `encoding` (effective image encoding after parsing the first chunk), exposure-time `headAngleRad`, `annotated`, matching `faces`/`objects`, and `observationReportsAvailable`. `visionProcessed` tells whether vision consumed the returned frame. `latestReceivedImageId` lets you see when annotation selected an earlier processed frame. Exposure head angle can be null [senses].

`list_animations` returns `loaded`, case-sensitive `triggers`, and `clips`; it reads the catalogue without selecting/playing a clip.

## Sources for the operating details

These are repository handoffs for the behavior already built; hardware acceptance stays with the operator.

- [charger] `re-analysis/jobs/trial-m13/HANDOFF-MOUNT-CHARGER-LLM-1.md`: geometry-dependent bounds and strict heading comparison. Recorded Y threshold 21.423 mm, heading limit 7.499427 degrees; rounded above for operating guidance.
- [dock-arrival] `re-analysis/jobs/trial-m13/HANDOFF-DOCK-CHARGER-POSE-1.md` covers the captured charger pose and the native DriveToPose verdict.
- [charger-interruptions] `re-analysis/jobs/trial-m13/HANDOFF-CHARGER-MOUNT-CLIFF-1.md` covers the two firmware stops, the motion reaction, and the separate Wi-Fi timeout.
- [why] `re-analysis/jobs/trial-m13/HANDOFF-MCP-ACTION-WHY-1.md`: unchanged native result, captured comparisons, MAIN-parent axes and unknown checks.
- [findings] `re-analysis/jobs/trial-m13/HANDOFF-LLM-SESSION-FINDINGS-1.md`: unknown-face SUCCESS with no turn and `FacePoseAvailable`.
- [budget] `re-analysis/jobs/trial-m13/HANDOFF-ANIM-BUDGET-FIRMWARE-1.md`: robot cutoff reporting while preserving native SUCCESS.
- [senses] `re-analysis/jobs/trial-m13/HANDOFF-LLM-SENSES-1.md`: camera metadata, coordinates, `during`, cursors and waitMs bounds. State field names follow `CozmoBridge.GetState` / `HostNeedsStatus`.
- [faces] `re-analysis/jobs/trial-m13/HANDOFF-LLM-TEACH-FACE-1.md`: enrolled/renamed/erased outcomes and separate persistence/observation timing.

[map-content]: BlockWorld marker updates at 0x00624F16Ã¢â‚¬â€œ0x00625220, cliff insertion at 0x00502612Ã¢â‚¬â€œ0x00502650, and proximity-object insertion at 0x00622646Ã¢â‚¬â€œ0x006226C6.

### Reply verbosity

MCP starts in quiet mode. Use `set-verbosity` with `verbosity: "normal"` for the original result format, or add `detail: true` to an action call for its detailed report with a bounded event window. Quiet replies include a one-line summary and preserve failure and safety evidence; routine acknowledged successful completions are omitted from the same sessionâ€™s `get_context`. `read_events` still exposes the original feed.

### Settled images

By default MCP image-producing calls use `waitForStill: true`: a frame must have been captured after the wheel/head/lift motion ended, with matching RobotState history. The wait is bounded at two seconds and reports a reason on timeout; it never invents a still image. Set false for the original immediate read or fresh post-action frame. Each image has `captureRobotTimestamp` (robot milliseconds), `ageMs` estimated using the latest robot timestamp and host elapsed time, and `movingAtCapture` (null when native state history is unavailable). Annotation never substitutes an older moving frame for the selected still frame.
