# Codex research, 2026-12-07 evening: Vector vs Cozmo on docking, desk navigation, maps and pickup

Read-only research by Codex (operator-relayed). Authority 6 for anything from Vector (`victor-ref`, a local reading aid;
nothing copied). It compared Vector revision 669ec749 with Cozmo main 1a32ac18 and the 2026-12-07 robot captures.

**Checked by the manager:** the firmware docking timeouts below, from `Robot.Trace` in bundle 20261207-191816-LLM-SESSION.

## Docking: Cozmo's firmware tolerates half the gap Vector's does
- **Vector:** its controller stops approaching after 1000 ms without a correction and gives up after 2000 ms.
- **Cozmo, measured:** `DockingController.APPROACH_FOR_DOCK.TooLongWithoutErrorSignal [42920, 42415]` gives 505 ms.
  `LOOKING_FOR_BLOCK.TooLongWithoutErrorSignal [45715, 44710]` gives 1005 ms.
- **The gaps on 2026-12-07:** 8 of 9 docking attempts had a gap over 500 ms between outgoing DockingErrorSignals. In one
  attempt from a square start about 20 cm out, there were 6 distinct corrections in 5.78 s, with a 1.08 s gap.
- **Not latency:** each correction's image timestamp is a median 160 ms behind the newest robot state the host had, on
  12-06 (109 corrections) and on 12-07 (157).
- **Open:** why individual marker frames stopped producing corrections.
- **First to trace:**
  - **The baseline VisuallyVerifyObject failure.** The verifier was active for only 0.89 s. In that window there were 10
    processed-image reports and one charger report (object 0). The public report is queued, but the verifier listens to
    a separate synchronous delivery, so the trace must show whether the sighting arrived after the verifier subscribed.
  - **Then the frames inside the 1.08 s gap.** Was the marker undetected, or detected and dropped?
  - **The MarkerExpectedOutsideFOV / InsideFOV flips** against the image, the head angle, the lift position and Cozmo's
    lift-occlusion model. Vector checks that both marker edges fit between the lift posts.

## Reverse onto the charger
- **Vector steers with its left and right rear cliff sensors** while climbing.
- **Cozmo has only one cliff reading in use.** In 40,958 robot-state messages, the other three stayed 0, so Vector's
  correction has no input on Cozmo.
- **Cozmo's last flat-ground chance is the end of the 180° turn.** Measure the sideways offset and heading there, before
  the reverse begins.

## The desk edge
- The last threshold sent was 400.
- Across samples 30 ms apart, the cliff reading went 887 → 457 → 22, with the treads still at 201/196 mm/s.
- 30 ms later both treads were reversing.
- Pitch reached −25° by the falling event.
- The whole change from floor to well below threshold happened within 60 ms. Route choice and speed near edges matter
  more than the threshold does.

## Explore
`ChooseExploreLeg` prefers legs of about 600 mm, checks them only against known obstacles, and accepts an endpoint that is
unknown and unlooked. Nothing requires the route to be observed as supporting floor. On a desk with 300–400 mm open, it hit
the mug and drove over the edge. (Since 2026-12-07, explore is off by default.)

## Maps after a pickup
- **Vector** clears located objects on delocalization, starts a fresh map, and uses the charger as a landmark within the
  current frame. Its source says cross-origin relocalization was abandoned after frame-merging problems.
- **Cozmo** rejoins frames through cubes.
- **On 12-07,** re-seeing the charger restored the saved surface boundary, but saved places did not appear. That is open:
  how places attach to the recovered charger frame.

## Collisions
- Vector and Cozmo follow the same pattern: restore the pose to where the slip began, keep the orientation, and add an
  obstacle on the inferred side.
- **A check from the mug encounters:** did the obstacle land where the mug was, and did the next route avoid it? That
  separates a pose error from a memory or routing error.

## Pickup
- **Cube pickup and put-down have passed.** The 12-07 failures were with the custom light, and both were correctly
  reported `held: unconfirmed`.
  - Try 1: excessive docking error. That is the shared docking-feedback problem above.
  - Try 2: lifted, then lost. That is physical retention of that object.
- **Vector's verification** can return success when it sees an object of the same type at the original pickup pose.
  Copying that would raise the reported success rate without improving the grip.
