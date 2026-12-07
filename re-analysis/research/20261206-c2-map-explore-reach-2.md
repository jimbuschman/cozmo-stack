# C2-MAP-EXPLORE-REACH-2 — reaction admission recovery

December 6 private session 20261206-091628-LLM-SESSION stack-log:
40491 leg 1 (263,-542), 41263 TURNED_BUT_STOPPED,
41265 native collision obstacle in front; 41300 terminal CANCELLED
02000000, 41302/41306 new goal attempts and 41304/41308 both
"External actions are disabled by a reaction", 41309 three failed legs.
Second run 41841, 42022..42024, 42064 cancelled, 42066..42072 same
admission refusals, 42073 stopped. No motion was admitted for legs 2/3.

Native queue gate 0x0053D94C..0x0053D970 reads Robot+0x2C7,
checks both external-tag intervals, discard path 0x0053D982 onward.
BehaviorManager::SetRunningAndResumeInfo 0x005A20AA..0x005A20D6
broadcasts 0x88 old/new before 0x005A20EC..0x005A2110 flag writes;
MC direct-drive byte +D4 then Robot +2C7. Gate remains set across
reaction-to-reaction transitions; clear only when returning to None.
C2 waits on the same event signal as waitAdmittedMs, takes event snapshot
before owner lease, reads real gate under owner lease, rechecks safety and
origin each wake. Explore deadline/cancellation bound the wait. A race
between wait and queue admission can still yield a refusal; exact host
result (admitted false, no engine result, owner current, reaction detail)
does not advance failed/visited frontier counters, and the next selection
uses the then-current pose/map. Other refusals end with their real detail.
Physical safety reactions remain interrupts, no lock/unlock override.

Native unexpected movement response 0x0063E87E relocates robot,
0x0063E8C4..0x0063E8CC constructs side-specific obstacle in root and
0x0063E916 inserts it in BlockWorld; no extra native map obstacle introduced.
C2 chooser also avoids the failed heading sector near the stopping point
(half of 45-degree frontier sampling interval; existing minimum-leg length
as locality limit) and retains the failed frontier in visited list. Native
collision rays and planner checks remain. No change to native reaction or
back-off; no unsourced change to speed/distance.

Tests model the admitted leg terminal callback, 0x88 transition and flag
write, two actual native admission refusals while gate held, release,
and a different next admitted frontier; count only driven failure. Existing
three-failure limit remains for real driven failures. Robot acceptance:
60 seconds on open floor covers >1m; no physical test run by Codex.
