# LLM-MARK-GONE-1 — explicit driver judgment

Host tool, no original tool counterpart. CUBE-UNOBSERVED-1 demonstrated
native Known cube retention when NothingBehind. This tool is a deliberate
driver observation of an empty spot, not a claim that the engine's detector
reported absence. C2:mark-gone defaults on in MCP, off in baseline, and can
be disabled individually. No change to ordinary frame behavior.

Native CheckForUnobservedObjects 0x00621C6C reads confirmer last matched
time 0x00621D64 (getter 0x00507824..0x0050783A), excludes carried/dock/charger,
and routes two qualified misses through MarkObjectUnobserved 0x00506FBC
to MarkObjectUnknown 0x0050702E. Tool refuses both a recent confirmer match or
recent actual observed timestamp (<=1000ms, host threshold), carried primary
or on-top (native IsCarryingObject 0x00633F88), current docking target,
charger, another origin, unsupported family, expired owner/intent,
and active custom navigation. No fake vision frames or miss counts.

Native MarkObjectUnknown 0x00507128 inserts target ID at 0x0050715E.
Explicit one-object judgment selects the existing propagate=false branch
0x00507162..0x00507164 -> 0x00507322; it does not assert the other stacked
objects are gone. The broadcast at 0x005073AA..0x005073B8 is native 0x52;
DeleteLocatedObjects 0x005073F4 reaches existing ClearLocatedObjectHelper
and map/pose/state/LocatedObjectDeleted notifications (0x0061D5C8).
Clear helper clears selected/localized state, and its original top walk
0x00625E1A remains unchanged. Never writes pose fields or removes from
the located dictionary in the bridge. Native report body and ordinary
native event shape unchanged; host receipt metadata adds
source=driver-judgement and reason to that report only. Log reason
C2:mark-gone object=<id> reason=<driver reason>. Custom definition
persists: old native location invalidated, later sighting can locate anew.
Native ownership/pose lock held from validation to recipient.

Tests: old known light cube clears native location, confirmer and sends
native pose unknown/deletion notifications; driver event provenance; recent,
carried, docking, charger and baseline refusal; custom marker retains its
definition and can be observed again. No hardware run by Codex.
