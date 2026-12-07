# LLM-FIND-PERSON-2 — raised scan and selected-face recognition

December 6 private session 20261206-091628-LLM-SESSION: neutral head
scan missed seated operator, raised head subsequently detected face.
Native E2G 0x47 evidence in events.jsonl line 220786 old -1 -> 4 at
15:32:28.366 UTC, line 221504 old 4 -> 1 at 15:32:45.403 UTC,
17.04 seconds apart. The 20-second bounded host recognition wait is
chosen from this observation, not a recovered native constant.

Native BehaviorFindFaces::TransitionToLookUp 0x005C1A3C..0x005C1B08,
0x005C1A9A loads 0x41A00000=20f, 0x005C1AA2 loads 0x42200000=40f,
stores both 0x005C1AA6/0x005C1AAA and calls 0x005C1AC2. C2 person
search is a host skill, using the top of that native angle range for
the retry scan, not changing native detector or action semantics. Neutral
scan remains first and its six floor-view PNGs are the failure fallback;
raised scan metadata is available in detailed report without returning
unusable raised-view floor targets. Both scans use native head, in-place
turn and timestamped still (0x00547F44..0x0054803A, 0x00545D50,
0x0054642C, exposure 0x0051879C).

Named search prefers an exact fresh matching name, otherwise an unnamed
fresh pose. It turns to that pose, retains its SmartFaceID across native
FaceWorld::ChangeFaceID (0x004F4000 writes entry ID, native 0x47 remap),
and holds the selected view while waiting on native face events. Current
origin lookup 0x004F597E and fresh face queries 0x004F59EE..0x004F5A6E.
Only the followed identity with the requested name and fresh native pose
counts as success. A different recognized name or deadline is not-found.
Scope cancellation, physical safety, owner/origin and native action
admission remain unchanged. No autonomous body motion during recognition
wait. Existing 30-degree approach-person head and 2s anonymous face wait
remain independent.

Tests: neutral face scan success and not-found floor images; raised-only
detector yields real turn; named search holds an unnamed tracking identity,
native remap to correct name succeeds, wrong name does not. Hardware
acceptance still pending.
