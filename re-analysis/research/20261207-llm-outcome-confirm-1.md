# LLM-OUTCOME-CONFIRM-1 — visual evidence in driver receipts

New C2 presentation feature, no native engine changes. The native action result
and result code are preserved. Default MCP enables C2:outcome-confirm; baseline
and individual opt-out do not add the fields or wait for additional evidence.

December 6 private bundle 20261206-091628-LLM-SESSION: MCP response ID 48
at 555266ms returned SUCCESS, carriedObjectId 2 and holdConfirmed true based on
engine pickup alone. At 559825ms the native pose confirmer cleared object 2
(0x00505F5A..0x00505FBC, UnSetCarryObject 0x00633F6C..0x00633F86).
The native result was not a visual hold result. Frame 15713 was subsequently
delivered to the driver with the light marker visible on the ground.

Read signals, not new engine behavior:
- Native RobotProcessedImage timestamp 0x006549A2..0x00654A1C; exact camera
  frame's committed raw marker list in VisionProcessed. The carried-object
  filter 0x00620D20..0x00620DE6 is why the ordinary located-object report
  cannot confirm a carried marker. The existing calibrated lift coverage
  projection reads historical camera/lift transform at 0x0065652A,
  applies and projects at 0x0065653E..0x00656550.
- Native carrying object state 0x00633F88. The C2 predicate requires current
  owner, same origin, target carried identity and a matching raw marker in
  the exact lift region after native pickup. No unique identity (e.g. a
  non-unique custom marker) means no confirmation. It uses the already
  captured explicit custom inspection frame when available. If no such
  evidence arrives within the host's 2000 ms window, the reply says
  held: unconfirmed; SUCCESS remains SUCCESS.
- Release 0x006333D4 / AddRobotRelativeObservation 0x00633458 leaves a Dirty
  target pose. Snapshot it before waiting, compare a subsequent current-origin
  Known visual match using native ObjectPoseConfirmer::IsSameAs tolerances
  at 0x005069FC, not just the release or carrying bit. If no Dirty target
  survives to the receipt, report engine-only instead of inventing a target.
- Native confirmer last visual match getter 0x00507824, native observed
  object's timestamp 0x00621146, count/pose update 0x00506A26..0x00506ACC.
  Recent Known current-origin object matching both timestamps, not a stale
  remembered Known pose, supports object seen within 2000 ms. This is not
  evidence that a roll, flip or wheelie physically occurred. CUBE-UNOBSERVED-1
  native unobserved candidate selection is unchanged.
- FaceWorld current-origin query 0x004F59EE..0x004F5A6E and existing
  find-person/search-for-face reported tracking identity; only a fresh match.
- No tool initiates extra robot motion for this field. Engine-only is explicit
  in compact replies. Unknown, refused and owner-retired results do not
  become failed or successful because of the new evidence.

Remaining check: actual carried marker in the camera field of view and
re-sighting placed object on operator's robot. Conservative engine-only
receipts are expected when pose/marker/timestamp evidence is absent.
