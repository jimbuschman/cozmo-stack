# LLM-WORLD-FACTS-1 — persistent driver notes

New host-only feature under AGENTS improvements rule 3. No driver note is
used by localization, path planning, manipulation, freeplay or any native
engine action. It is not an observation or a safety constraint.

C2:world-facts (MCP default; baseline and individual opt-out unchanged)
adds remember-fact, forget-fact and list-facts to the full MCP profile.
Text <=160 UTF-8 bytes, optional tag <=32 bytes, optional current object ID
or saved place GUID; one reference only. Maximum 24 facts per robot;
at cap refuse and preserve existing notes. List returns all; compact
get_state, get_context and initial MCP ready-session instructions preview
at most 6 newest notes with total/omitted. If the robot serial is not
yet available at initialization, point to get_context after identification.
Prose context keeps the note preview separate from robot narration.

Store world-facts/<serial:X8>.json under existing FilesPath; the serial is
the actual manufacturing-ID handshake's AcquiredSerialNumber (0x0052E3AA..0x0052E3B2), not a native
object ID (CozmoEngine.RaiseSerialNumberAcquired). Read latest, validate
schema/version/serial/count/unique IDs, atomically replace flushed temp
snapshot under a nonblocking per-serial mutex (busy file refuses; no engine-owner wait). Invalid storage remains unchanged and
reported unavailable. No robot NV storage.

Object links: use native current located identity from accepted observation
0x00621146..0x006211DC. Native object IDs may be recycled, so ordinary
references are valid only in the originating bridge session, explicitly
historical after a new session. Custom marker definitions are host
configuration already layered on the native object library
(0x0061E4A8/0x0061E5C4/0x0061E63C, DefineObject).
Add an optional host-only definition GUID to persisted custom definitions,
migrate a legacy identity only on explicit note binding, in place without retiring the live definition/pose; no change to geometry,
native IDs, marker decoding, or existing definition retirement
(0x0061C1BC..1DE/0x0061DC8C). Redefining the same label preserves identity;
forget/delete retires that identity. A new definition in the reused slot
gets a new GUID, and old facts remain orphaned. Association uses the
source-backed native located object or C2 retained custom sighting;
unavailable definition identity fails rather than guessing.
Place links use existing stable RoomPlace.PlaceId and current map archive.

Tests: restart with same serial, isolation by different serial, deletion
durability, cap refusal/no eviction, context and compact preview, C2 off,
actual rendered custom marker binding then forget/redefine/restart orphan.
No robot hardware or bundle changes.
