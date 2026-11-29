# LLM and robot as a team: what Reachy Mini shows, applied to Cozmo

Research, 2026-11-28. Authority 6 (background reading); it settles nothing.
Question (operator): how should an LLM and a robot with his own autonomy work together? Concrete complaint: in
sessions the LLM calls go-home with the charger far out of sight, although Cozmo's marker detector only registers the
charger at about 15 cm, instead of using its own camera view to steer him close and then handing over.

Sources read (not run):
- `reachy_mini_conversation_app` at 622a3a6 (cited as `app:`), `reachy_mini` SDK at a4e5fca (cited as `sdk:`).
- Cozmo stack at b5351866: CozmoGuide.md, CozmoBridge.Commands.cs, CozmoMcpServer.cs, GoHome/Explore/FaceRequests,
  session notes 3–7, QUEUE.md rows LLM-TEAMWORK-1, LLM-OUTCOMES-1, LLM-TURN-CONTEXT-1.

## The short answer

Reachy does not solve our problem. It is a fixed-base head with no map, no navigation, no docking and no
marker-range limit, so it never has to decide "steer him closer first, then hand over". What it does show well:

1. the model's standing instructions sit in the session prompt itself, not in a document it may not open;
2. every tool description says *when* to use it, not only what success looks like;
3. tools run in the background and the model keeps talking; their results arrive later;
4. the robot keeps its own low-level life (breathing, face tracking, speech gestures), the model only toggles it.

Cozmo's gap is mostly the first two. His guide and tool texts describe mechanics and result codes in detail, but
nowhere say "he is the body, you are the eyes and judgement; his goal actions need him close; get him there". The
queued LLM-TEAMWORK-1 already targets this; this report adds where it should go further.

## 1. Division of labour

**Reachy, on its own (no model involved):**
- Breathing idle: an endless BreathingMove starts after a short inactivity unless listening
  (app:`moves.py:8-9`, `moves.py:502-518`).
- Face tracking runs in the daemon: detect, ease the head toward the face, hold through short gaps, recentre after
  2 s of loss (sdk:`daemon/backend/abstract.py:357`, `:775-812`).
- Tracking is paused while the robot speaks, once a face is locked (app:`moves.py:456-472`).
- Speech gestures: a small local MiniLM model picks a gesture from what the user said and what the robot says
  (app:`gestures.py:19-21`; triggered at app:`huggingface_realtime.py:1130`, `:1138-1140`). A reply that moves the
  robot through a tool gets no gesture on top (`:1133-1135`).
- Local idle choice after 180 s without conversation, without asking the model: 60% do nothing, 16% dance,
  16% emotion, 8% head move (app:`conversation_handler.py:42`, `:115-131`; `idle_policy.py:1-11`, `:60-65`).
  Idle results are not sent to the model (app:`huggingface_realtime.py:890`).
- "Safety" means smooth motion only: interpolation and blends, slow settle while listening (app:`moves.py:20-24`).
- One move queue, primary moves mutually exclusive, single control point (app:`moves.py:3-6`).

**The model drives:** which dance or emotion, head direction, whether tracking is on, when to take a picture, sleep.
The SDK's own guidance states the split: "The LLM doesn't control motors directly … LLM decides → Tool call → Queue
move → Control loop executes smoothly" (sdk:`skills/ai-integration.md:23-32`).

**How the prompt states the split:** barely. The default profile says only "The head can move
(left/right/up/down/front)" and "Enable head tracking when looking at a person; disable otherwise"
(app:`profiles/default/profile.md:68`, `:70`). Nothing tells the model what the robot does by itself.

## 2. Tool shape

Default profile tools (app:`profiles/default/profile.md:3-23`), plus the system tools task_status/task_cancel:

| Tool | Granularity | Note |
|---|---|---|
| dance / stop_dance | goal (named move, repeat count) | "Non-blocking" (app:`tools/dance.py:41`) |
| play_emotion / stop_emotion | goal (emotional intent) | (app:`tools/play_emotion.py:233`) |
| camera | sense, with a required `question` | (app:`tools/camera.py:15-36`) |
| move_head | coarse primitive: 5 fixed directions, ±40° yaw / ±30° pitch | (app:`tools/move_head.py:18-38`) |
| sweep_look | fixed scan routine, 14 s | (app:`tools/sweep_look.py:17-20`, `:103-105`) |
| head_tracking | toggle of a robot-side skill | (app:`tools/head_tracking.py:13-27`) |
| idle_do_nothing, go_to_sleep, volume_control, robot_status, remember, forget | misc | |
| task_status / task_cancel | background-task control | (app:`tools/task_status.py:21-35`, `task_cancel.py:20-35`) |

- No continuous motion parameters, and no look-at-point tool, although the SDK has `look_at_image(u, v)` using the
  camera matrix and distortion (sdk:`reachy_mini.py:775-831`). The app never exposes it.
- Descriptions steer with "Use when…" and "Do not use for…": camera (app:`tools/camera.py:15-22`, including "do not
  ask for clarification, call this tool"), head_tracking (`tools/head_tracking.py:14-16`), go_to_sleep
  (`tools/go_to_sleep.py:15-18`), idle_do_nothing (`tools/idle_do_nothing.py:14-17`).
- No guidance on combining tools into a sequence anywhere. No multi-step tool besides fixed routines (sweep_look).
- Background: every model tool call starts as a background task and the conversation continues
  (app:`huggingface_realtime.py:1204-1222`; `tools/background_tool_manager.py:1-6`). `needs_response = False` lets a
  tool skip the spoken follow-up (app:`tools/core_tools.py:66-71`). Progress reporting exists in the manager
  (`background_tool_manager.py:196-222`) but no shipped tool uses it.

## 3. Vision for the model

- The model gets an image only when it calls `camera`. The JPEG is attached as a user-message `input_image` after the
  function result (app:`huggingface_realtime.py:929-950`); the text result just says `image_attached`
  (`:424-431`). No streaming frames.
- The model cannot point at image locations: there is no pixel output and no tool that takes one. Vision is for
  describing ("never invent details", app:`profiles/default/profile.md:67`).
- Motion from vision is entirely robot-side: the daemon tracker follows faces; the model only switches it on
  (app:`moves.py:441-455`). Model vision and robot perception never meet.
- So Reachy has nothing on "the model sees the target, steers the robot until the robot's own perception takes
  over". The SDK's `look_at_image` is the only piece, and it is unused by the app.

## 4. Keeping the model in the loop

- Completion: when a background tool finishes, its result is sent as `function_call_output` and, if the tool wants a
  response or failed, a new model response is requested once all parallel calls are in
  (app:`huggingface_realtime.py:889-918`, `:967-975`). Errors are always surfaced (`:968-970`).
- But "finished" means the move was *queued*: move_head returns `looking left` right after queueing
  (app:`tools/move_head.py:73-76`); sweep_look returns its planned total duration (`tools/sweep_look.py:103-105`).
  No physical confirmation anywhere.
- Status: task_status lists running tasks with elapsed time and optional progress (app:`tools/task_status.py:73-106`);
  task_cancel stops one (`tools/task_cancel.py:56-74`). Tasks time out after one day (`background_tool_manager.py:105`).
- When the robot cannot do it: the tool returns `{"error": …}` (e.g. `tools/move_head.py:78-80`) and the profile
  says "Admit mistakes briefly and correct them" (app:`profiles/default/profile.md:59-60`). No help or next step.

Cozmo is already ahead here: his actions wait for the native result and return `why`, `during` and reports.

## 5. Prompting

The profile is the session instruction (app:`prompts.py:36-71`); memory is prepended. Relevant lines of the default
(app:`profiles/default/profile.md`):
- "You are Reachy Mini: a friendly, compact robot assistant…" (27)
- "If unsure, admit it briefly and offer help" (42)
- "Use tools only when helpful and summarize results briefly." (64)
- "Whenever the user asks to show or express an emotion … call play_emotion in that turn; prior calls and speech do
  not perform it." (65) — a rule against claiming an action without calling the tool.
- "Use the camera for real visuals only — never invent details." (67)
- "The head can move (left/right/up/down/front)." / "Enable head tracking when looking at a person; disable
  otherwise." (68, 70)

The tedai profile describes the body in three lines (app:`profiles/tedai/profile.md:20-22`) and adds "Never describe
or comment on your own actions, tools, or process" (`:32`). No profile tells the model it is the robot's mind working
alongside the robot's own reflexes. The prompts are about voice and character, not teamwork.

## 6. Mapping to Cozmo, ranked by effect on the complaint

What Cozmo has now, in brief:
- The MCP `instructions` string, the only text a client is sure to show the model, is mechanics only: "Read the
  cozmo-guide resource … Check get_state readiness and get_camera_image before acting. Use world object IDs, inspect
  during/why…" (`cozmo-stack/src/Cozmo.Mcp/CozmoMcpServer.cs:125-127`).
- The guide opens with state, map, IDs and events (`CozmoGuide.md:3-16`). The one teamwork hint is buried: "Use the
  camera to pre-position Cozmo for a clear, short approach…" (`:7`). The 15 cm charger fact is at `:94`, far down.
- Tool descriptions say only Success/Failure. go-home reads as a do-everything goal: "Return to the remembered
  charger, scanning in place to rejoin its map when needed" (`CozmoBridge.Commands.cs:98`). No "needs" or "use
  instead" for go-home, explore, mount-charger, search-for-face or come-here (`:95-106`).
- go-home with no anchored memory runs a full 360° look-around and then fails with only a reason and stage list
  (`CozmoBridge.GoHome.cs:33-37`, `:50-54`). The scan cannot help if the charger is beyond marker range.
- The sessions already proved the pattern works: the LLM docked by hand with turns and drives from one good
  sighting (`20261120-llm-session-3-notes.md:140-154`); "drive the robot by hand in short drives, each checked on
  camera … Only then call pickup/stack/mount. Every action done that way succeeded"
  (`20261123-llm-session-5-notes.md:63-68`); "nothing detected does not mean nothing there"
  (`20261120-llm-session-4-notes.md:91-94`).
- Retrying his goal action has a cost in his personality: repeated mount failures triggered ReactToFrustrationMajor,
  which drove him away mid-retry (`20261126-llm-session-6-track-face-notes.md:79-80`).

### Rank 1. Put the teamwork rule where the model always sees it (extends LLM-TEAMWORK-1 part 1)

Reachy puts its behaviour rules in the session prompt itself (app:`prompts.py:36-71`). Cozmo's guide is a resource
the model has to choose to read. TEAMWORK-1 adds a "Working together" section to the guide; that is right but not
enough. Also add three sentences to the MCP `instructions` string (`CozmoMcpServer.cs:125`), for example:

> You are Cozmo's eyes and judgement; he is the body and has his own reflexes and personality. His own perception is
> short-range: he registers the charger only within about 15 cm, cubes a little farther. When you can see a target
> in get_camera_image that he has not reported, steer him toward it with short turn-in-place and drive-straight
> steps, looking after each, and hand over to his own action (mount-charger, pickup, turn-to-face) once he reports it.

Keep the guide section as TEAMWORK-1 specifies; make it the first section (before `CozmoGuide.md:3`).

### Rank 2. Tool descriptions that say when, and when not (new; not in any queued row)

Copy Reachy's "Use when … Do not use for …" pattern (app:`tools/camera.py:15-22`, `tools/go_to_sleep.py:15-18`) into
the goal tools, keeping the existing Success/Failure text after it:
- go-home: "Use when the charger is in chargerMemory with anchored=true, or when you cannot see it either. If the
  charger is visible in your camera image but not in knownChargers, steer him to within about 15 cm first, then call
  mount-charger."
- mount-charger: "Use once knownChargers lists it from a fresh sighting, square-on and close. Do not retry more than
  once without moving him: repeated failures raise his frustration and he may drive off."
- explore: "Use to map unknown ground when you have no target in view. Not for reaching something you can see."
- search-for-face / come-here: "Use when no face is in your image. If you can see the person, turn him toward them
  first."
- pickup / roll / stack: "Pre-position square to the cube's marked face with short moves when clutter is near."

These texts are host-side LLM wording, no engine behaviour; every number quoted is already sourced in the guide
(`CozmoGuide.md:94`, `:96`, `:35`).

### Rank 3. go-home refuses fast with help instead of a blind 360 (extends LLM-TEAMWORK-1 part 3)

TEAMWORK-1 adds a `help` object on failure. Extend: when go-home has no anchored charger goal at start
(`GoHome.cs:53`), offer the LLM the choice before spending a long scan. Option A (preferred, least change): keep the
scan but cap the reported `help` to say "his scan finds the charger only within about 15 cm; look with
get_camera_image and steer". Option B: a `scan: false` argument that returns the help immediately. Same for explore's
`interrupted` result (`CozmoBridge.Explore.cs:89-97`). Help values stay from existing state only, as TEAMWORK-1 says.

### Rank 4. Turn toward an image point (LLM-TEAMWORK-1 part 2, confirmed and extended)

Reachy's SDK has the exact primitive, `look_at_image(u, v)` from the camera matrix and distortion
(sdk:`reachy_mini.py:775-831`), which supports TEAMWORK-1's design. Reachy's app never exposes it, so there is no
evidence on how well a model uses it. Two extensions worth a later row, not this one:
- Return, with the angles, the expected new pixel position of the point, so the model can check its own aim on the
  next image.
- An `approach-image-point` (turn, then drive a capped distance toward a floor pixel, from the exposure head angle
  `headAngleRad` and the camera pose) would turn three or four tool calls per step into one. It needs the engine's
  camera height and calibration cited before building; it is a C2 host extension, never an engine change.

### Rank 5. Don't block the model during long goal actions (new, from Reachy's background tools)

Reachy starts every tool as a background task and injects the result when it ends
(app:`huggingface_realtime.py:1204-1222`, `:889-975`). Cozmo's go-home and explore hold the MCP call for up to
minutes, and the session-6 notes show the LLM cannot reach anything while its own call blocks
(`20261126-llm-session-6-track-face-notes.md:37-39`). track-face already returns on admission. Proposal: publish
go-home's existing stage strings (`GoHome.cs:28-32`) and explore's leg results as significant events, so the channel
and `read_events` show progress, and the LLM can cancel and take over (for example on "looking around in place" when
it can already see the charger). Converting go-home to return on admission is a larger change; events first.

### Rank 6. Who owns the body while the LLM steers (new, guide text)

Reachy only runs its idle when nothing else moves and after 180 s quiet (app:`conversation_handler.py:121-124`).
Cozmo's Freeplay and reactions can take the body mid-steer (frustration drive-off, session 6 above). Add one guide
line: while steering him step by step, hold a named `lock-reactions` for the triggers that fight the task, or turn
Freeplay off, and give them back after handover. Do not lock cliff protection.

### Points where Reachy has nothing to add

- Outcomes (LLM-OUTCOMES-1): Reachy reports a move as done when it is queued (app:`tools/move_head.py:73-76`). Cozmo
  already waits for the native result. No change to that row.
- Turn context (LLM-TURN-CONTEXT-1): Reachy gives the model no state summary at turn start, only memory facts
  (app:`prompts.py:68-71`). No change to that row; its guide line should sit in the new first section.
- Handover between model vision and robot perception: none in Reachy.

### What does not transfer to a mobile robot

- Stewart-platform head poses, body yaw blending, antennas, breathing, speech-gesture model: Reachy body specifics.
  Cozmo has Freeplay, idle animations and reactions for that.
- Random idle tool policy: Cozmo's Freeplay is the engine's own and must stay in charge.
- "Safety" as smooth interpolation: a mobile robot's safety is cliffs, falls and unexpected movement, which Cozmo's
  engine owns. Reachy has no equivalent.
- sweep_look as a head-only scan: Cozmo must turn his body; Hiking_LookInPlace360 is his native scan.
- Daemon face tracking as a new subsystem: Cozmo's engine already tracks faces natively (track-face).

## Full system architecture

Added 2026-11-28 at the operator's request: the whole Reachy stack, audio included, and what it means for Cozmo.
Third clone: `huggingface/speech-to-speech` at 654f626 (cited as `s2s:`).

### A. Processes and where they run

| Component | Where | What it does | Evidence |
|---|---|---|---|
| Robot daemon, hardware backend | robot computer | motor control loop at 50 Hz, hardware error check at 1 Hz, stall detection | sdk:`daemon/backend/robot/backend.py:40`, `:70-74`, `:149` |
| Daemon move player | robot computer | evaluates a queued Move at 100 Hz by default | sdk:`daemon/backend/abstract.py:883-913` |
| Daemon state push | robot computer | pose push at about 30 Hz; mic-array direction of arrival read at about 10 Hz | sdk:`daemon/backend/abstract.py:1565-1566`, `:1583`, `:1632` |
| Daemon face tracker | robot computer, own thread, lowest priority | YuNet on the newest frame only (leaky one-buffer queue), downscaled to 320 px wide | sdk:`vision/face_tracking.py:1`, `:27-28`, `:248-285` |
| SDK client (`ReachyMini`) | inside the app process | commands to the daemon (set_target, goto_target, head tracking on/off, look_at_image) | sdk:`reachy_mini.py:274-294`, `:674`, `:775-831` |
| Conversation app | on the robot for the Wireless version (the README configures the backend URL "on the robot") | movement manager at 60 Hz, local VAD, gestures, tools, idle policy, realtime client | app:`moves.py:49`; app:`README.md:147-166` |
| Realtime backend, `deployed` (default) | Hugging Face servers, allocated through a Space proxy | OpenAI-Realtime-compatible speech-to-speech session | app:`config.py:96-113`; app:`README.md:110`, `:132-138` |
| Realtime backend, `local` | user's own machine (laptop, LAN or SSH tunnel) | the speech-to-speech server on `ws://…:8765/v1/realtime` | app:`README.md:110-111`, `:140-166` |
| Web UI | app process, FastAPI/uvicorn on port 7860 | settings, personalities, tools, transcript, VAD monitor | app:`main.py:14`, `:317-320`; app:`README.md:39`, `:126` |
| MCP client | app process | calls tools on Hugging Face Spaces via their Gradio MCP endpoint only (search, weather, time, docs) | app:`README.md:226`, `:235`, `:375`; app:`mcp_client.py:74-93` |

### B. Models, tier and what each decides without the LLM

| Model | Runs | Input → decision | Evidence |
|---|---|---|---|
| Silero VAD v6.2.1 (app, local) | robot CPU, ONNX Runtime, SHA-256-pinned download | 32 ms chunks of 16 kHz mic audio → "user is speaking". Speech at p ≥ 0.6 (0.45 while a barge-in candidate), at least 160 ms; holds through 400 ms silence. Decides the listening pose and ducking. | app:`audio/local_vad.py:25-33`, `:104`; app:`README.md:109`, `:124`, `:128` |
| Gesture classifier (MiniLM, fine-tuned) | robot CPU, ONNX int8, one thread, about 200 MB RAM; tens of ms per sentence | Text → one recorded emotion move or none. Two trained heads: `react` (what the user said) and `say` (each sentence the robot says). | app:`gestures.py:19-25`, `:56-93`, `:112-143`; app:`README.md:107-108`; timing app:`huggingface_realtime.py:292` |
| YuNet face detector | robot CPU (daemon), score ≥ 0.6, NMS 0.3 | Frame → face boxes → head aim. Never seen by the LLM. | sdk:`vision/face_detector.py:1-12`, `:60-80` |
| Server VAD | backend | Turn start/stop; `interrupt_response=True` lets the backend cut its own reply | app:`huggingface_realtime.py:493`, `:1032-1043` |
| STT | backend. Deployed: Qwen3-ASR (named in the language list). Local default: Parakeet TDT 0.6b-v3 | Audio → transcript | app:`config.py:76`; s2s:`README.md:19`, `:245`; s2s:`arguments_classes/module_arguments.py:80` |
| End-of-turn model (local backend) | Smart Turn v3.2, CPU ONNX, on by default | Checks Silero's end of speech by content and prosody; incomplete turns wait 600 ms, output stays speculative up to 2 s; 800 ms reopen window | s2s:`VAD/smart_turn.py:1-24`; s2s:`arguments_classes/vad_arguments.py:144-147`; s2s:`README.md:860-870` |
| Local backend VAD | Silero, threshold 0.6, min speech 384 ms, min silence 64 ms, pad 500 ms | Segments the turn | s2s:`arguments_classes/vad_arguments.py:6-101` |
| LLM | backend. Local default Qwen/Qwen3.5-4B (MLX 4-bit on macOS). Deployed model: not named in any clone | Words, tool calls, and the camera image when `camera` is called | s2s:`arguments_classes/language_model_base_arguments.py:8`; s2s:`arguments_classes/language_model_arguments.py:5`; app:`README.md:37` |
| TTS | backend. Qwen3-TTS-12Hz-1.7B-CustomVoice (deployed voice list; local default) | Text → voice ("Aiden" default) | app:`config.py:52-56`, `:112`; s2s:`arguments_classes/qwen3_tts_arguments.py:8` |
| Vision | the realtime backend's LLM. No separate vision model in the app | Image → description | app:`README.md:37`, `:214`; app:`huggingface_realtime.py:929-950` |

The app sends `gpt-4o-transcribe` as the transcription model name (app:`huggingface_realtime.py:490`). How the HF
server maps that name is not shown in the clones.

**Gesture classifier detail.** It embeds the text (mean-pooled, normalised, keeps the last 62 tokens, "the feeling
they landed on"), then applies the chosen head's linear layer (app:`gestures.py:95-110`, `:121-125`). The best
non-"none" move plays if its probability reaches the level threshold, even when "none" is likelier: when_necessary
0.8, when_sure 0.4 (default), when_unsure and every_sentence 0.05 (app:`gestures.py:28-32`, `:115-130`;
app:`config.py:154-157`). every_sentence fills gestureless sentences with a nod or a thinking look, unless the robot
already reacted to the user (app:`gestures.py:33`, `:145-148`; app:`huggingface_realtime.py:305-309`).
- Gestures are cut to 3 s and slowed to a stop over 0.5 s (app:`gestures.py:27`, `:34`, `:39-53`).
- `react` fires on the user's final transcript (app:`huggingface_realtime.py:1127-1130`). `say` fires on each
  assistant sentence, delayed until queued audio ahead of it has played (`:1132-1140`).
- A reply that moves the robot through a tool gets no gesture (`:1133-1135`). One gesture at a time; at every_sentence
  a confident `say` may follow a `react` (`:261-263`, `:300-304`).
- Gestures go through the movement manager's `play_gesture`, which skips them if a non-breathing move is playing or
  queued (app:`moves.py:301-307`). The model loads only after the first reply finishes, because loading freezes
  Python threads for most of a second (app:`huggingface_realtime.py:242-259`).

### C. Rule-based layers (no model)

- **Idle policy.** After 180 s with no conversation activity, if no model response is active and the movement manager
  is idle, pick one weighted local tool: 60% nothing, 16% dance, 16% emotion, 8% head (app:`conversation_handler.py:42`,
  `:115-131`; app:`huggingface_realtime.py:508-510`; app:`idle_policy.py:60-65`). The LLM never sees it (`:890`).
- **Move queue and blending.** One worker thread, single `set_target` call point; primary moves run one at a time;
  breathing starts when idle and not listening; listening freezes the antennas, then blends back over 0.4 s; a pose
  cut off while listening settles slowly to rest (app:`moves.py:3-24`, `:54-62`, `:276`, `:335-345`, `:502-518`).
- **Head tracking.** Daemon eases toward the face with alpha 0.15 per step, holds through short gaps, recentres after
  2 s of loss (sdk:`daemon/backend/abstract.py:356-357`, `:775-812`). A centre filter smooths the face position
  (alpha 0.3, or 0.6 for fast movement) (sdk:`vision/face_tracking.py:44-71`). The app pauses tracking (weight 0)
  while the robot speaks, once a face is locked (app:`moves.py:456-472`).
- **Barge-in.** While the robot plays audio, a local Silero speech candidate ducks playback to 25%. Playback stops only
  when server VAD confirms the user's turn. A rejected candidate restores volume after 64 ms of silence
  (app:`huggingface_realtime.py:1332-1346`; app:`audio/local_vad.py:33`; app:`README.md:126`). On a stop, the app
  cancels gestures, zeroes the gain, cancels the response and discards its late audio (app:`huggingface_realtime.py:389-422`).
- **Listening state** is local OR server VAD. Either freezes the antennas and suppresses idle movement
  (app:`huggingface_realtime.py:332-342`; app:`README.md:124`).

### D. Data flow

```mermaid
flowchart LR
  subgraph Robot["Robot computer"]
    MIC[Mic 16 kHz] --> VAD[Silero VAD<br/>32 ms]
    CAM[Camera] --> YU[YuNet tracker<br/>320 px, low priority]
    YU --> TRK[Daemon head aim<br/>alpha 0.15, recentre 2 s]
    MM[Movement manager 60 Hz<br/>queue, breathing, blends] --> DMN[Daemon motor loop 50 Hz]
    TRK --> DMN
    VAD -->|listening| MM
    VAD -->|candidate: duck 25%| PB[Playback]
    GES[MiniLM gesture heads<br/>say / react] -->|play_gesture| MM
    IDLE[Idle policy, 180 s] --> MM
    TOOLS[Tools: dance, emotion,<br/>move_head, camera, head_tracking] --> MM
    TOOLS -->|on / off| TRK
  end
  subgraph Backend["Realtime backend (HF or local)"]
    SVAD[Server VAD / Smart Turn] --> STT[STT]
    STT --> LLM[LLM]
    LLM --> TTS[TTS]
  end
  MIC -->|audio stream| SVAD
  STT -->|user transcript| GES
  TTS -->|audio + sentence text| PB
  TTS -->|sentence text| GES
  LLM -->|tool calls| TOOLS
  TOOLS -->|results, camera JPEG| LLM
  SVAD -->|turn confirmed: stop| PB
```

### E. Who decides what, and how fast

| Decision | Owner | Latency tier |
|---|---|---|
| Motor targets, interpolation | daemon | 10–20 ms (50–100 Hz) |
| Blend, breathing, settle | app movement manager | 17 ms (60 Hz) |
| Where the head looks at a face | daemon YuNet + easing | one detector frame plus easing; never the LLM |
| "Someone is speaking": listen pose, duck | Silero in the app | 32 ms chunks, 160 ms minimum |
| End of the user's turn, stop playback | server VAD (+ Smart Turn locally) | hundreds of ms |
| Which gesture fits a sentence | MiniLM classifier | tens of ms |
| What to say, which tool, what the image shows | LLM | seconds |
| Idle action | rule + random weights | 180 s |

### F. Mapping to Cozmo, tier by tier

Cozmo cannot run models on the robot. Every new tier runs on the PC beside the stack, over the same Wi-Fi link.
Cozmo has no microphone, so any "hear" tier needs a PC microphone.

| Tier | Reachy | Cozmo now | Gap |
|---|---|---|---|
| Motors, safety stops | daemon 50 Hz | firmware + engine motion, firmware cliff stop | none |
| Reflexes | face tracking only | engine reactions (cliff, pickup, on back/side/face, shaken, cube moved, pet…), track-face, marker detection, map (SCOPE.md B) | none; Cozmo is far richer |
| Personality loop | random idle every 180 s | Freeplay activities and behaviours, needs, mood (`cozmo-stack/src/Cozmo.Robot/Behavior/Mood.cs:61`, `:302`); animation groups pick a clip by Happy/Sad/Default mood, weight and cooldown (`Animation/AnimationLibrary.cs:6-16`) | none; Cozmo is far richer |
| **Middle tier: fast local decisions about speech and timing** | Silero listen pose, barge-in, gesture classifier, idle gating | **nothing**. say-text speaks plain text (`Cozmo.Bridge/CozmoBridge.ActionResults.cs:182-190`); Freeplay runs whatever Claude is doing | the main gap |
| Mind | realtime LLM, voice | Claude through MCP, text only | voice in the loop needs STT/TTS work (earlier report) |

Ranked changes for the middle tier (none changes engine behaviour; each would be a named C2 host extension):

1. **Hold Freeplay while Claude is mid-task (no mic).** Reachy's idle runs only when nothing else moves and the
   conversation has been quiet (app:`conversation_handler.py:121-124`). Cozmo's Freeplay and reactions can take the
   body between Claude's steps; repeated mount failures set off a frustration drive-off
   (`20261126-llm-session-6-track-face-notes.md:79-80`). A host rule: while Claude's commands keep arriving, hold a
   named reaction lock for the task-breaking triggers and pause Freeplay. Release after a stated quiet period, or when
   Claude says it's done. Never lock cliff protection. Directly helps the steering pattern of the main report.
2. **Speech with a gesture, using the engine's own path (no mic).** The engine's SayTextAction already carries a canned
   AnimationTrigger played with the speech (`Cozmo.Robot/Animation/SayTextAction.cs:22`, `:36-37`), set by native
   behaviours (`Behavior/CliffPickupBehaviors.cs:610`, `NativeRespondToRenameFace.cs:73`,
   `Vision/NativeLastFaceRunner.cs:298`). The bridge's say-text does not expose it (`CozmoBridge.Commands.cs:76-77`).
   Step one: an optional `trigger` on say-text, chosen by Claude. The engine's animation group then picks the clip by
   his mood, so the personality stays his.
3. **A local "say" classifier (no mic).** Like Reachy's `say` head: map each sentence Claude gives him to one
   AnimationTrigger or none, so Claude doesn't spend tokens on it. Reachy's weights are trained on Reachy's move
   labels and cannot be reused. Cozmo needs his own label set: a curated subset of shipped triggers. A starting point
   without training is sentence embeddings compared with a short written description of each trigger, with a
   threshold like Reachy's. That design is unmeasured.
4. **Listening pose (needs mic).** PC microphone + Silero VAD. When someone speaks, play the shipped `VC_Listening`
   trigger (`Cozmo.Robot/Behavior/AnimationTrigger.g.cs:565`; the original app's voice-command feature) and hold
   Freeplay movement, as Reachy freezes its antennas and suppresses idle. The original's sequencing of VC_Listening is
   not read yet. Extract it from the binary and app code before building.
5. **Barge-in (needs mic).** Speech while he talks cancels the say-text action (cancel-action exists). Reachy's rule
   to copy: duck on a local candidate, stop only on a confirmed turn. Cozmo's speech goes through the robot speaker,
   so "duck" may not be available. Stopping is.
6. **React to what he hears (needs mic and STT).** Reachy's `react` head on the user's transcript, mapped to Cozmo's
   reaction triggers (or VC_Refuse_* when needs are low; shipped at `AnimationTrigger.g.cs:555-580`).
7. **Local routines instead of Claude per step (no mic; largest, unproven).** A host loop that steers him toward a
   target until his own detector registers it would need a local detector that recognises the charger or a cube
   beyond marker range. Cozmo has only marker detection, and Reachy only has a face detector, so nothing here is
   proven. Keep Claude per step (LLM-TEAMWORK-1) until sessions show the per-step cost matters.

Does not transfer: Reachy's 180 s random idle (Freeplay is Cozmo's own and better); daemon face tracking (the engine
has track-face); antenna and breathing motion; and ducking a speaker the robot owns.

## Uncertainty

- No session has yet tested whether text in the `instructions` string changes Claude's choices more than the guide
  does; the next LLM session should compare.
- The 15 cm figure comes from one setup (`CozmoGuide.md:94`); range varies with pose and light.
- Reachy findings are from source only; neither robot was run.
