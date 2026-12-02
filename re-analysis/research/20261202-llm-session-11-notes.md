# LLM session 11: session 10 fix checks (2026-12-02)

**Operator:** present. **Driver:** Claude, over stdio MCP. Bundle kept local.

Pass/fail follows engine signals. Everything else is an observation.

## Results

| Check | Result | Evidence |
|---|---|---|
| a. Dock from 15–20 cm, square | **FAIL** (better than session 10) | Try 1: the viewing approach planned and followed a path (N2's planning failure is gone). Then `C2:charger-dock: timed out re-observing charger: not square-on: view 13.0 deg, heading 7.5 deg, last sighting 13.3 deg`. Try 2 (after Claude centred on the marker): `FAILED_TRAVERSING_PATH` (0x04000002), after "Planner returned a path with obstacles, using fallback planner instead". Then a manual dock (below). |
| b. Speech with gesture on the charger | **PASS** | say-text `trigger: CodeLabWondering`. `tracksToLock` defaulted to 4 (body). `anim_meetcozmo_sayname_01` played in full, SUCCESS, no off-charger event, no cut-off. Fixes N1. |
| c. say-text trigger in the schema | **PASS** | The client tool list shows `trigger` and `tracksToLock`. Fixes E1. |
| d. Look-around | **PASS** | One call returned 6 colour PNGs with imageIds, measured headings within about 1° of requested, pose metadata, and a return to the start heading. It found the operator, the monitors and the charger in one call. |
| e. Floor distance, stop short | **PASS** | `ground-distance` 133.1 mm, ±1.3 mm per pixel. `approach-image-point stopShortMm 60` commanded 73.3 mm, SUCCESS. Used again at the dock (73.7 mm). |
| f. Quiet replies, colour | **PASS** | `colorMode: color` from the start, shown in get_context. Default replies carry a one-line `summary`. **But** `detail: true` (say-text, go-home) still lists every face-seen and charger-seen event in full, with landmarks. That reply was about 20k characters truncated on go-home. |

## Manual dock (after try 2)

- **Approach and line-up.** Claude centred on the marker by eye, then used approach-image-point with stop-short to get about 8 cm out. Using charger memory (x 26.7, y 7.1, heading 3.053), Claude computed that he was 31 mm off the charger axis. He moved onto the axis at 10 cm, checked by eye (marker about 20 px left of centre), turned exactly to −0.089 rad (tolerance 0.01), and reversed 180 mm.
- **First reverse stalled on the ramp.** UnexpectedMovement fired with both treads at about −6 mm/s, and there was no on-charger signal.
- **A wiggle finished the dock.** The operator said he was in. One wiggle (+0.08 rad, −15 mm) gave `on-charger`, then ReactToOnCharger and going-to-sleep. The next wiggle was correctly refused, with the hint "call wake".

## Findings for the code side

- **D2. The charger pose estimate is too noisy up close for the squareness check and the axis.**
  - Within one approach, the charger memory moved laterally y 7 → 17 → 12 mm, against y ≈ 0 at the session-start dock, and its heading moved 3.053 → 3.112 rad.
  - In the viewing pose, sightings carried pitch/roll of about 10° (q1 around −0.09…−0.10), while z was ±4 mm.
  - The squareness check then reads "view 13°" from a robot the camera showed was nearly square.
  - Suggestions:
    - reject or downweight sightings with large pitch/roll;
    - average several fresh sightings before judging squareness;
    - or judge squareness from the marker's image symmetry or position, which is what Claude's eye used.
- **D3. FAILED_TRAVERSING_PATH on a short viewing approach still happens** (as in session 10, try 2). The planner logs "path with obstacles, using fallback planner" first. Check what obstacle sits between the robot and the viewing pose: the charger's own padded footprint, or remembered edges.
- **D4. The back-in stalls at the ramp lip without seating.** A small yaw wiggle seats him. A C2 "seat" step could do the same: on a stall in the last 20 mm with no contacts, turn ±0.08 rad and reverse 15 mm, up to N times. The same stall happened in sessions 8 and 9.
- **Q1. `detail: true` is still unbounded** for event-heavy actions. Group repeated sightings in `during` (count + last payload), as compact mode does.
- **Face 4.** An unrecognised face 0.65 m away during the on-charger speech (probably the operator, not matched to Jim). This is T1 again: ID churn or recognition at an angle.

## Carried over

- Bridge worker restart in HTTP mode: still not run.
- The free-driving list from session 10 (L1–L6).

## Appendix: the driver's own summary after the session (relayed by the operator)

What feels good now:
- Look-around is the biggest change: one call gives the whole room instead of a dozen turn-and-look rounds. "It finally feels like looking around rather than peering through a keyhole."
- Floor distance with stop-short: point at a floor spot, "go there, stop 6 cm before", and it lands.
- Lighter replies: one-line summaries and the compact context leave attention for the robot instead of JSON.
- His personality holds up: a real speech gesture that doesn't knock him off the charger, colour from the start, reactions that say why they block. "It feels like working with Cozmo, not around him."

What still feels clumsy:
- Docking: the charger looks square but he thinks it is 13 deg off; the driver ends up doing the trigonometry and asking the operator to confirm he is on the ramp. It is the most common thing he does, so it matters most.
- Long distances: in the living room the driver relied on the operator for directions and the map drifted. Look-around helps to see, not yet to remember where things were or get back to them.
- `detail: true` is still a firehose.

Overall: "at the start it felt like operating a remote-control car through a fax machine. Now it's closer to riding along with him." What is missing is a reliable dock and a map to trust after a bump; with those he could run an afternoon on his own.
