# CUBE-UNOBSERVED-1 — native Known cube with empty background

December 6 capture 20261206-091628-LLM-SESSION. Stack-log 183788
last Known cube 3 (-47.81,47.84,28.02), rounded yaw -85 degrees,
LightCubeI_Back, last sighting robot t=1010525. events.jsonl 228032
image 24268 robot t=1140170, visionProcessed=true, objects=[], still,
head -0.115653634, liftInView=false; events 228172 state t=1144155
MAIN (12.629909,-64.559387,12.031384), origin 3, cube relative
(126.887,-13.618,15.990), distance 127.616 mm, bearing -6.126 deg,
Known, disconnected, not carried, no active action. Raw F0 bracketing
image t=1140165/1140195 has still wheels, yaw 2.171695/2.171691,
head -0.115653634, lift -0.207360327, pitch ~0.01115 rad. Calibration
logged 2606 fx=294.716431 fy=294.899353 cx=143.162918 cy=117.454437,
320x240; next line IgnoringDistCoeffs (native 0x0065AD5A..9C).
Raw F4 frame 24268 Y/Z rates <0.001 rad/s; native ImageImuHistory
association, not treating imageId as robot timestamp, was checked in
the private replay.

Native 0x00621C7C..0x00621CFA requires on-treads, !WasMoving and
!WasRotatingTooFast with 0x3E32B8C2 each axis (head/body); absence of a
bracket is conservative. 0x00621D64..68 reads the confirmer's timestamp
(GET 0x00507824..3A), not last observed field; 0x00621D70..78 excludes
carried; 0x00621D54..0x00621E80 excludes docking target and charger.
For each candidate 0x00621EE8 marks empty marker list skip, 0x00621F36..
0x006220DA computes pad with camera-relative distance and first marker
dimensions, 0x006220E2..0x00622102 calls IsVisibleFrom(45deg,40px,pads,...).
The out-parameter overload at 0x00876774 sets requireSomethingBehind=1
(0x0087679C). KnownMarker::IsVisibleFrom 0x0087E4A8 tests positive
depth, face alignment, both diagonal lengths, border pads, corner
occlusion. Finally 0x0087E83E..0x0087E87A tests something behind via
mean of four depths; 0x008783C8 requires a strictly deeper intersecting
rectangle. No behind object in the empty frame: reason 8 NothingBehind.
Empty-list frame 0x00625020..0x00625052 clears occluders and adds lift
only. 0x00622106..0x00622128 / 0x00622130..0x0062218E marks unobserved
only if visible or NothingBehind AND Dirty (state=2). Known is retained
even when there is no object in the expected spot. This is not an
absence of cube radio or vision detector malfunction. MarkObjectUnobserved
0x00506FBC, old-miss >=1 branch 0x00506FDE -> MarkObjectUnknown 0x0050702E.

Reconstructed capture pose with rounded yaw and actual calibration/MAIN
produces NothingBehind in owned marker pose empty-list path; Known
remains. Independent 130 mm Known cube with a deeper overlapping
occluder reaches MarkObjectUnobserved and is removed on second miss.
Native and stack match for this gate. No threshold or behaviour change.
Added host debug line for each IsVisibleFrom candidate with timestamp,
pose state, confirmer timestamp, computed pads, reason, flag and
occluder count. Full quaternion/camera pose at each captured exposure
was not logged; reconstruction uses rounded cube yaw. No stronger
claim about every other frame in this window.

Proposal (do not change native gate): driver can request MarkObjectUnknown
through the native recipient when its own image judgment says the old
spot is empty (LLM-MARK-GONE-1); do not label this as vision confirmation.
