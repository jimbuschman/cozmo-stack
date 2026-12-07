# LLM-QUIET-STATE-1 — compact state, quiet frontier notices, event priority

Host presentation only (AGENTS improvements rule 3); no engine behavior,
native action, reaction, planner or robot message changes. MCP defaults to
C2:quiet-state; --baseline / --c2-off quiet-state retains the former full
default. Public C# GetState and internal context remain full.

Compact field list: timestampUtc, connection, pose (x/y/z mm, heading,
originId, poseFrameId, robotTimestamp, ageMs, localizedToObjectId),
localized, isCarrying, carriedObjectId, batteryVolts, isOnCharger,
isCharging, headRadians, liftHeightMm, safety, objects, omittedObjects,
boundaries, reactionLocks, lastAction. Objects merge face, cube, charger,
custom under kind/id with name/type, lastSeenAgeMs, distanceMm/bearingDeg,
pose state, location/connection and factory ID where available. Cap 16,
freshest first; null age means no timestamp/unknown, not zero. Rounding
affects presentation only. Boundaries summarize active/anchored/applied
surface, keep-out count, cliff hold and carry guard. Full via detail:"full".

Native input citations:
- F0 M2-012, published world pose 0x005180E2..0x00518160; raw lift/head,
  power/carrying and off-treads/motion flags. Native motion stores at
  0x0063E30A..0x0063E328; native charger contact threshold 0x00631B94..BD8.
- Native accepted object observation timestamp 0x00621146..0x006211DC;
  face current-origin query 0x004F59EE..0x004F5A6E; relative positions and
  age computed from the same existing bridge state and current F0 stamp.
- Last action reuses narration's owner/session-qualified receipt or latest
  native completed action result, matching action type/result. No inference
  that SUCCESS proves physical outcome.
- Frontier: state-published after native Robot::Update 0x0052F6E4..0x0052F716;
  actual motion flag and pose mark each stop. After first offer, one per
  newly observed stop, requiring cumulative 300 mm displacement OR 45 deg
  yaw since previous offer, >=120 s apart. Explore waives only the time cap.
  Unrelated origin resets movement reference rather than claiming travel.
  Existing 30s attempt cap, map/owner freshness, safety guards and bounded
  native reachability query 0x008586A0 stay intact; no new robot drive.
- Existing read_events(significantOnly:true) gains optional min_priority:
  low, normal, high. High covers safety, link/power and terminal action
  evidence, even when a custom significant-event list didn't mark them
  significant. Filter before page selection/wait, preserve cursor and
  explicit include/exclude type filters. Old no-filter view unchanged.

Private Dec 6 091628 bundle state MCP response id79, F0 timestamp 967755
at ~964020ms, previous head completion response id74. Test runs actual
projection on the captured state plus exact F0 head/lift, verifies size
below 25% and cube observation age 251420ms.
Full 11024 UTF-8 bytes; compact 1365 bytes (12.38%, 87.62% reduction), including recorded prior head action.

Affected tests: real MCP detail/opt-out, stale age, captured state size,
frontier event after actual simulated accepted motion versus idle, exact
threshold/time tests, high-priority pagination despite custom significance,
and native head completion/actual cliff event/link event.
No hardware run initiated.
