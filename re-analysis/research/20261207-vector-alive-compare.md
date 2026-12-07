# Vector source vs Cozmo: what makes him seem alive between commands (2026-12-07, manager; drafted by a reading agent)

**Source:** the leaked Anki Vector source, local shallow clone `Downloads/victor-ref/victor` (operator decision
2026-12-04: local reading aid only, authority 6). No code from it is copied here; paths below are relative to that
clone. The clone has **no `resources/` tree**: Vector's behaviour, mood and emotion-event JSON are not present, so
every tuning value that lives only in config (the HighLevelAI state transitions, stimulation thresholds, emotion-event
affectors) is unknown here. Only values hard-coded in C++ are quoted.

**Question.** Cozmo is now the body for an LLM. While the LLM is quiet he should still seem alive, without fighting
its commands. Which of Vector's "aliveness" systems could do that for Cozmo, given Cozmo's hardware?

**Hardware differences that matter.** Cozmo has no microphone (no sound direction), no capacitive touch sensor (no
petting), no time-of-flight proximity sensor (no hand reaction), and a lower-resolution camera. He does have the
IMU (pickup, falling, on-side), cliff sensors, cube accelerometers (taps) and the same OKAO face library, including
gaze and blink.

## 1. What Vector does

1. **Mood with a "Stimulated" axis and a simple-mood summary.**
   - Five emotions: Happy, Confident, Social, Stimulated, Trust (`clad/src/clad/types/emotionTypes.clad:10-18`).
   - Each emotion decays by its own graph every tick (`engine/moodSystem/moodManager.cpp:327-345`).
   - `GetSimpleMood` collapses mood to LowStim / Frustrated / MedStim / HighStim (`moodManager.cpp:826-847`):
     stimulated <= 0.2 is LowStim ("we don't want to annoy people"), confident < -0.29 is Frustrated (the comment says
     "this is the value used on Cozmo"), otherwise Med or High at 0.8. The simple mood feeds audio parameters
     (`moodManager.cpp:223-250, 549`) and animation-group selection.
   - Emotion events carry a repetition penalty by time since the last occurrence
     (`moodManager.cpp:606-627, 643-690`).
   - `StimulationFaceDisplay` maps an EMA of Stimulated to face saturation (`moodSystem/stimulationFaceDisplay.cpp:58-88`),
     but it is **off by default** (`kStimFace_enabled = false`, line 32). Anki did not ship it on.
2. **A high-level state machine driven by conditions.**
   - `BehaviorHighLevelAI` is an `InternalStatesBehavior` (`behaviors/behaviorHighLevelAI.cpp:60`) whose states and
     transitions come from JSON (`internalStatesBehavior.cpp:55-68`: `states`, `transitionDefinitions`,
     `stateTimerConditions`, `ensureMinStimValue`; interrupting transitions at line 262).
   - It adds code conditions such as "CloseFaceForSocializing": a known face nearer than a configured distance, with
     a per-state cooldown (`behaviorHighLevelAI.cpp:131-160`), and an "Exploring" cooldown (lines 238-260).
   - Conditions are small reusable objects (`aiComponent/beiConditions/conditions/`: EyeContact, MotionDetected,
     Emotion, BehaviorTimer, BeingHeld, FaceKnown and others). A state change is a condition becoming true, not a
     score race.
3. **Quiet "observing" behaviours.**
   - `BehaviorObservingLookAtFaces` (`behaviors/observing/behaviorObservingLookAtFaces.cpp`): turn to a recent face,
     stare at it with a TrackFace for 6 s (`kDefaultStaringTime_s`, line 35; tracking clamp period 0.2-0.7 s, timeout
     2.5 s, lines 38-41), then move on. Each face is stared at **once per run** (`ShouldStareAtFace`, 295-305), and the
     track ends with the stare (`CompoundActionParallel`, 237-257). It searches when no face is known.
   - `BehaviorObservingWithoutTurn` (`observing/behaviorObservingWithoutTurn.cpp`): an idle look that never turns the
     body. It alternates looking up and looking straight, with small head motions every `small_motion_period_s`,
     each period jittered by `small_motion_period_random_factor` (lines 29-33, 143-145).
   - `BehaviorLookAroundInPlace` only gathers what it sees for other behaviours to use (header lines 7-10).
4. **Eyes lead the body.**
   - TurnInPlace and MoveHeadToAngle shift the eyes toward the target before the motors arrive, then remove the shift
     (`engine/actions/basicActions.cpp:313-327, 418-426, 1049-1056, 1100-1114`).
   - The tracking actions shift the eyes in proportion to the target's image offset, clipped, with a 10% outer-eye
     scale, and remove the shift once locked on (`actions/trackActionInterface.cpp:450-483, 599-648, 699-718`).
   - `BehaviorReactToMotion` glances with the eyes first (an eye-shift layer `reactToMotionEyes`), and turns only if
     the motion keeps up for `ticksInIntervalForTurn` of `turnIntervalSize` ticks. Eyes time out after
     `eyeMotionTimeout_s` (`reactions/behaviorReactToMotion.cpp:33-63, 207-221, 294-311`).
5. **Eye contact.** `EyeContact` (`coretech/vision/engine/eyeContact.cpp:22-34, 129-165`) declares eye contact from
   OKAO gaze. It needs a 6-sample history with more than 3 inliers, a mean gaze within 8° of centre (distance² < 64), the
   head turned less than 90°, a blink-amount check, and a face within 700 mm. `FaceWorld::Update` then turns on
   a keep-face-alive "focus" while contact holds (`engine/faceWorld.cpp:723-735`; the robot message
   `SetKeepFaceAliveFocus`, `components/animationComponent.cpp:1037-1046`). The eye darts calm down, so he holds
   your gaze. `ConditionEyeContact` uses a 500 ms freshness window
   (`beiConditions/conditions/conditionEyeContact.cpp:24-35`).
6. **Greeting after a long absence.** `BehaviorGreetAfterLongTime` (`behaviors/behaviorGreetAfterLongTime.cpp`)
   persists each named face's last-seen UTC time (a variable snapshot, line 114). On seeing a name it reacts "loudly"
   if the last sighting was longer ago than a cooldown. The cooldown grows with the robot's age: 30 min in the
   first day, then 1 h, 2 h and 4 h (lines 328-343). It must react within 5 s of the sighting
   (`kMaxTimerAfterSeenToReact_s`, line 43; 243-262).
7. **Attention transfer.** `AttentionTransferComponent` (`behaviorComponent/attentionTransferComponent.cpp:40-127`)
   counts occurrences of a reason with a `RecentOccurrenceTracker` (N times in T seconds). When the threshold is
   met, `BehaviorAttentionTransferIfNeeded` (`attentionTransfer/behaviorAttentionTransferIfNeeded.cpp:102-143`) plays
   LookAtDeviceGetIn / LookAtDevice / LookAtDeviceGetOut. It then broadcasts the reason to the app, and the app can ask
   later how long ago it was. Below the threshold it plays only `animsIfNotRecent`. Shipped reasons are cloud and
   wifi problems (`attentionTransferTypes.clad:17-24`), but the mechanism is general.
8. **Whiteboard memory of failures.** `AIWhiteboard::SetFailedToUse` / `DidFailToUse` (`aiComponent/aiWhiteboard.h:141-172`)
   remember failures per object, reason, pose and time. A behaviour can also leave a suggestion for what should run
   next (`OfferPostBehaviorSuggestion`, 198-204), which HighLevelAI uses for its resume state
   (`behaviorHighLevelAI.cpp:268-290`).
9. **Sensors Cozmo lacks.** Mic-direction turn (`reactions/behaviorReactToMicDirection.cpp`), petting levels
   (`victor/behaviorReactToTouchPetting.cpp`), hand/prox (`reactions/behaviorReactToHand.cpp`), held-in-palm metrics
   (`behaviorComponent/heldInPalmTracker.cpp`).
10. **Outside-controller coordination (the SDK).**
    - `SDKComponent` takes a `ControlRequest` with a priority (`components/sdkComponent.cpp:377-396`) and answers
      ControlGranted, ControlLost or ReservedControlLost (834-849).
    - The robot's own behaviour tree holds a `BehaviorSDKInterface` slot per control level. That slot "wants to be
      activated" only while the SDK wants control at that level (`sdkBehaviors/behaviorSDKInterface.cpp:149-155`).
    - So higher-priority reactions (cliff, pickup) still pre-empt the SDK, and the SDK is told it lost control.
      When the SDK releases control, his own life resumes by itself.
    - SDK requests can delegate to native behaviours (find faces, look around, go home), and those keep their own
      readiness checks (lines 140-175, 440-480).
    - The `.proto` priority names (OVERRIDE_BEHAVIORS / DEFAULT / RESERVE_CONTROL) are not in this clone; only
      RESERVE_CONTROL is referenced (sdkComponent.cpp:386).

## 2. Cozmo today

| Vector idea | Cozmo | Where |
|---|---|---|
| Mood decay, events, repetition penalty | **Native.** Nine axes (Happy, Calm, Brave, Confident, Charged, Excited, Social, Winning, WantToPlay), per-axis decay graphs, events with repetition penalty. No Stimulated axis and no simple-mood summary | `cozmo-stack/src/Cozmo.Robot/Behavior/Mood.cs:11-21`; `re-analysis/obb/assets/cozmo_resources/config/engine/mood_config.json` (decayGraphs); `.../engine/emotionevents/` |
| Slow mood baseline | **C2:temperament**: native fast decay around a 30-min moving baseline per body | `Behavior/MoodTemperament.cs:7-10`; `Cozmo.Mcp/CozmoGuide.md:46` |
| Stimulation face saturation | Lacks it, and Vector shipped it off | — |
| Condition-driven high-level states | **Native, different shape:** freeplay activities chosen by strategies, cooldowns and needs; reactions pre-empt them | `Behavior/FreeplaySystem.cs`, `Behavior/Activities.cs`; `.../behaviorSystem/activities_config.json` |
| LLM steering of activities | **C2:activity-request**, plus request-behavior and request-spark | `FreeplaySystem.cs:333-385`; `CozmoGuide.md:45-48` |
| Keep-alive blinks and darts | **Native, settled** (M5-028 EXACT_SOURCE): KeepFaceAlive 0x0058D374..0x0058D558, blink spacing 7500-30000 ms fallback | `Animation/TrackLayers.cs:130-205` |
| Live idle wiggles + LiveIdleTurn eye shift | **Native, settled** (M5-030 EXACT_SOURCE). Idle body shuffle with its turn eye shift is M7-010, still IMPLEMENTATION_GAP | `re-analysis/fidelity_manifest.json` M5-030, M7-010 |
| Eyes lead a turn or a track | **Native:** TurnInPlace eye dart (`TurnInPlaceEyeDart`), track eye shift; `ITrackAction::SetMoveEyes` 0x00564B40; `AddOrUpdateEyeShift` 0x0064F3C8 | `Vision/PanAndTiltActions.cs:596-597`; `Vision/NativeTrackGroundPointRunner.cs:248, 335` |
| Look at faces while idle | **Native in freeplay:** InteractWithFaces (track 8-15 s, clamp 0.2-0.7 s, the same numbers Vector reused), FindFaces_socialize, LookAround. Nothing runs while Freeplay is off | `.../behaviors/freeplay/interactWithFaces.json`; `Behavior/BehaviorContainer.cs:247-250, 372` |
| Acknowledge a seen face | **Native:** FacePositionUpdated -> AcknowledgeFace (AcknowledgeFaceNamed / Unnamed). Per session, no long-absence tier | `reactionTrigger_behavior_map.json:4-5`; `Behavior/Behaviors.cs:943-949`; `Behavior/FaceBehaviors.cs:843-862` |
| Greet after long absence | **Lacks it** (no persisted last-seen per name; `known.py GreetAfter` finds nothing) | — |
| Eye contact | **Lacks the detector.** OKAO gaze and blink are carried when DetectingGaze is scheduled (`Vision/VisionSystem.cs:2730`, `RobotObservedFaceReport.cs:17-18`, `Emulation/OkaoFaceAttributes.cs:15-16`). Faces.cs:53 still lists the gaze path as open. No EyeContact class (`known.py IsMakingEyeContact`: none) | `Vision/Faces.cs:44-53` |
| Motion glance | **Partial native:** motion detection runs (`Vision/NativeMotionDetector.cs`, `NativeObservedMotion.cs`) and feeds PounceOnMotion / Hiking pounce. No eyes-first glance reaction (`known.py ReactToMotion`: none) | `.../freeplay/pounceOnMotion_socialize.json`; `Behavior/NativeHikingPounce.cs` |
| Pickup / held | **Native reactions:** RobotPickedUp -> ReactToPickup, Falling, OnSide/Back/Face, Shaken. No "held calmly" state | `Behavior/ReactionTable.cs:224-242` |
| Failure memory | **Native whiteboard:** SetFailedToUse 0x004ACB80 / DidFailToUse, used by cube behaviours; frustration reactions from Confident | `Behavior/CubeGameBehaviors.cs:509-515, 663`; `ReactionTable.cs` (Frustration) |
| Attention transfer to the controller | **Lacks it** as an event to the LLM | — |
| Outside-controller arbitration | **Manual:** the LLM turns Freeplay off while steering and must restore it. Reaction locks are named, and cliff protection is never locked. C2:charger-awake already tracks "a tool call in the last 120 s" | `CozmoGuide.md:33, 70` |
| Sound direction, petting, hand prox | **Impossible on Cozmo hardware** | — |

**Reading.** Cozmo already has most of Vector's face-level aliveness: Vector's keep-alive, eye shifts and face-tracking
numbers are Cozmo's own. What Cozmo lacks is the layer *around* it:
- an automatic hand-back between the outside controller and his own life (Vector's SDK control slots);
- quiet, head-only observing that needs no Freeplay;
- eye contact;
- long-absence greetings;
- a way to tell the controller "I keep failing at this".

In LLM sessions Freeplay is often off, so between commands he only blinks and darts.

## 3. Candidates (ranked)

1. **C2:control-lease: his own life comes back when the LLM goes quiet.**
   - *What:* when the LLM turns Freeplay off to steer, the stack holds a lease. After N seconds with no well-formed
     tool call (reuse the C2:charger-awake 120 s tool-call clock), Freeplay is restored to the operator's setting,
     logged `C2:control-lease`. The next steering call takes the lease back the native way (freeplay false).
   - A `hold` flag on the freeplay tool stands in for Vector's RESERVE_CONTROL: it keeps him still with no lease
     expiry.
   - Report `control-returned` / `control-taken` events, as Vector's ControlGranted/ControlLost.
   - *Engine:* no change. It only drives the app-side Freeplay input that the stack already supplies
     (COMPATIBILITY_POLICY input; the wake-restore path is cited at `CozmoGuide.md:33`). Brand-new host policy.
   - *Size:* small. *Personality risk:* low. It gives him back his native behaviour; the main risk is resuming
     during a long LLM think, so keep the lease generous and visible in `get_context`.
2. **C2:quiet-observe: head-only observing while the LLM holds control and is idle.**
   - *What:* the window before the lease expires, or under `hold`. Pattern: Vector's ObservingLookAtFaces +
     ObservingWithoutTurn. He tracks a fresh face for a few seconds with the native TrackFace (eyes lead), once per
     face per window, and otherwise makes small jittered head look-up / look-straight moves.
   - No driving, no lift. Any tool call or reaction cancels it at once. Logged `C2:quiet-observe`.
   - *Engine:* brand-new composition of native actions (TrackFaceAction 0x565ADC, MoveHeadToAngle). Their own
     paths are unchanged. Cite the face ages from `NativeTrackFaceRunner` / FaceWorld.
   - *Size:* medium. *Risk:* low-moderate. It must not overlap the LLM's own camera reads: pause during `get_image`
     and look tools.
3. **C2:motion-glance: eyes-first glance toward motion.**
   - *What:* when idle (no action running, Freeplay off or in a calm activity), apply an eye shift toward the native
     observed-motion centroid. Remove it on a timeout. Turn the head only if motion persists (Vector's tick-interval
     rule).
   - Emit a compact `motion-seen` event so the LLM can decide whether to look.
   - *Engine:* the motion detector is native and unchanged. The glance is brand-new and uses the native eye-shift
     layer API (0x0064F3C8). It must not run while PounceOnMotion owns motion.
   - *Size:* small-medium. *Risk:* low with eyes only. Gate it off during tracks and the native turn eye shifts.
4. **LLM-ATTENTION-1: "I keep failing" event (attention transfer), plus a look-at-you animation.**
   - *What:* count repeated failures of the same kind within a window: dock or mount failures, pickup
     DID_NOT_REACH_PREACTION_POSE, cliff holds, unstick failures, native SetFailedToUse records.
   - At the threshold, emit `needs-help {reason, count, windowS}` to the LLM, and optionally play a shipped
     look-up-at-user style trigger (choose from the shipped AnimationTrigger list, not a Vector name).
   - *Engine:* brand-new and read-only on engine state (whiteboard and action results). Choosing to play an
     animation is the only behaviour change, and it should be switchable.
   - *Size:* small. *Risk:* low. Native frustration reactions stay as they are.
5. **C2:long-absence-greet: persisted last-seen per named face.**
   - *What:* store each enrolled name's last-seen UTC on the PC, per body serial, like temperament.
   - On recognition after a long gap (Vector's age-scaled 30 min to 4 h, or a single host value), emit
     `greet-opportunity {name, lastSeenAgo}` to the LLM. Optionally play the shipped `NamedFaceInitialGreeting`
     once, within 5 s of the sighting.
   - *Engine:* the native AcknowledgeFace reaction already acts on recognition, so trace it first, then add the
     greeting after it, never in its place.
   - *Size:* small-medium. *Risk:* a double greeting. Suppress if AcknowledgeFace just played, and keep the
     animation part off by default.
6. **C2:eye-contact: hold his gaze when you look at him.**
   - *What:* build an eye-contact detector from the OKAO gaze, blink and head angles already carried
     (Vector's criterion: gaze history, centre threshold, head cone, distance <= 700 mm, 500 ms freshness).
   - While contact holds, quieten KeepFaceAlive darts (Vector's focus). Emit `eye-contact` start and end to the LLM.
   - *Engine:* the dart suppression changes native KeepFaceAlive (M5-028, 0x0058D374..0x0058D558), so it needs that
     trace and a switch. The detector itself is brand-new. Needs DetectingGaze scheduled, which adds vision cost.
     The gaze path is still listed open in `Faces.cs:53`.
   - *Size:* medium-large. *Risk:* low to personality. The main risk is noisy gaze on Cozmo's camera; tune
     only from session evidence.

**Not recommended:**
- stimulation face saturation (Vector shipped it off);
- mic, petting and prox reactions (Cozmo has no such hardware);
- a Vector-style HighLevelAI rewrite. Cozmo's native freeplay is his personality and already does this job.
