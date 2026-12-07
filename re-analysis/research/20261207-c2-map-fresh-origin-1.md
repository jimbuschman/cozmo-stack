# C2-MAP-FRESH-ORIGIN-1: operator-approved fresh-origin policy (2026-12-07)

The native trace below is from the shipped ARMv7 libcozmoEngine.so, not a Vector implementation.
Vector comparison is authority 6; this is deliberately a C2 operator policy, not a fidelity
upgrade or a native bug fix. Baseline and switching map-fresh-origin off retain native behavior.

## Native decision points (M11-069, M11-070, M11-043, M11-044, M13-030)

- Robot::Delocalize 0x00510A24: saves old ID (0x00510A5E..64), AddNewOrigin at
  0x00510A66, gets current origin at 0x00510A70, sets new pose, clears confirmer,
  and reparents the carried objects before calling OnRobotDelocalized at
  0x00510D5A..62 (PLT 0x004A7A08, body 0x006249C4).
  DeleteObjectsFromZombieOrigins 0x00620920: 0x00620948..52 compares old bucket ID to
  current robot ID, 0x00620954 keeps current, 0x00620958 calls AnyRemainingLocalizableObjects,
  0x0062095E keeps a non-zombie older bucket if the result is 1. 0x006249D6 creates the
  localized memory map; the current ID and attempted map ID differ only on failed AddOrigin.
  C2 substitutes the delete-old-bucket decision only on successful fresh origin allocation.
  Already-reparented carried objects and connected identity records remain; old native memory
  maps become zombie maps through the existing CreateLocalizedMemoryMap predicate.
- Unique-object match: FindObjectMatchForObservation 0x005063CC checks current candidates
  at 0x00506498, pending confirmer at 0x005064E0..0x00506502, then NotInRobotFrame
  at 0x00506524..40 (call 0x0050653C), finally connected identity at 0x0050669C.
  C2 drops the old located candidate, not connected identity. For direct stale callers,
  LocalizeToObject 0x005154B0 has a root split at 0x0051583C..50 (call 0x0051584A;
  nonzero branches to same-root 0x005159B6). Cross-root proceeds through origin rejigger
  0x0051590C, UpdateObjectOrigins call 0x00515992 (PLT 0x004A8044, body 0x00620534),
  map origins 0x0051599E, faces 0x005159A8 and Flatten 0x005159B2. C2 refuses that
  cross-root case before S2/history writes, rather than making half a native localization.
  No source claim or change to the same-origin path.
- Current charger's pose is not intrinsically localizable (0x004EA66E returns false).
  Native assignment at 0x00620C4E..5A chooses match ID or allocates; C2 remembers the
  last charger ID of a dropped origin and reuses it at that assignment or the contacts
  creation branch without retaining pose/confirmer. 0x005119AA..0x00511BB0 updates Known
  contacts charger before contact event; 0x00512AAC..B4 calls SetOnCharger before
  the native treads-delocalize 0x00512B88..BA6. C2 repeats just the contact observation
  in the new root when returning to treads on contacts after InAir, not the contact event.
  Contacts are not camera evidence; accepted visual observations at 0x00621146..DC
  mark the new charger anchor. C2 charger-localize same-origin behavior stays in place.

## Extension interaction

- map-reanchor: cross-root joins (native or inferred, including manual detached landmark
  and detached position hints) superseded. Current-origin position hint/drift retained.
  C2-MAP-REJOIN-GUARD-1 and cross-origin cube-moved-from-memory comparisons are superseded
  for the fresh mode only, not deleted. Same-origin native cube movement is unchanged.
- map-obstacle-memory: current-root local C2 memory retained; archival hazard footprints
  remain display-only with CurrentPolygon=null and PlanningEligible=false. Looked coverage
  and explore frontier queries see only the current root. Native cliff and obstacle writers
  remain unchanged. Explicit keep-out labels and the saved charger-relative surface boundary
  are separate operator geometry, not a transferred native hazard.
- charger-memory: current-origin fusion and docking samples unchanged; earlier fused estimate
  may be reported as Anchored=false, never as a drive target. No cross-root fusion. ID
  preservation is within the robot lifetime, like native IDs; reconnect allocates fresh native IDs.
- map-save: C2MapSession still reads/writes serial-specific room-maps JSON; Capture/Restore
  preserve landmarks, hazards, labels, looked cells and historical saved edges. Snapshot,
  map metadata and map-image use them as detached historical panels. Live PathsTo is
  current-root only; no new live join edge. Charger-relative labels are the exception for
  label coordinates only: old layer containing its own accepted charger observation plus
  current accepted charger observation yields a label transform, not a graph join. If
  a historical layer did not itself observe the charger, no reliable independent reference
  exists and the label stays unanchored; do not use questionable prior joins as evidence.
  SurfaceBoundary already waits for a fresh visual charger in the new origin. Custom object
  definitions and world facts retain map-free persistence; previous custom sightings retain
  only historical origin metadata, never a current pose or navigation target.
- get_state (full and driver compact) and get_map show freshMap since/reason/origin and
  chargerAnchorRefound, captured under the same owner/pose gates. Baseline reply shape unchanged.

No fidelity-manifest classifications changed. Hardware remains pending operator validation.
