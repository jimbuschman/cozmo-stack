# DOCK-POSE-AMBIGUITY-2 — contact-anchor camera measurement, image-window replay

2026-12-09, Codex. Scope: operator's late 20261208-231501-LLM-SESSION (8e523d84) and 193128 comparison. The result is an **interim C2 selection**, not a solved physical calibration or a stock camera change. No live hardware initiated.

## Camera inputs, contact ground truth

* Engine SetOnCharger 0x005119AA..0x00511B4C calls Charger::GetDockPoseRelativeToRobot 0x004EA304..0x004EA35A; AddRobotRelativeObservation 0x00506B70..0x00506C48. Robot docked pose 0x004EA1A0 is yaw pi about Z, (30,0,0) in charger coordinates; native SetPoseOnCharger 0x00516870..0x00516A04 uses the inverse. Stack M13-040 Sensors.cs:794/1234 -> BlockWorld.ObserveChargerFromContacts -> ChargerGeometry.DockPoseRelativeToRobot -> AddContactChargerObservation is this anchor. All 14,394 captured F0 poses in the late session report origin 1; initial robot (0,0,0), heading ~0. The contact-derived nominal charger is consequently (30,0,0), yaw pi. Marker 0x004E9BD6/0x004E9BE2 is (86,0,22) in charger coordinates; size 27x20 at 0x004E9C22/0x004E9C2C. In origin 1 its nominal centre is (-56,0,22); corners (-56,-13.5,32), (-56,-13.5,12), (-56,13.5,32), (-56,13.5,12). Contact anchor is subject to odometry; same origin alone is not proof of accurate XY after a turn, later movement, or physical handling.
* Re-read head/pose path from preceding extraction: F0 state+0x28 directly -> SetHeadAngle 0x00512956..0x0051295A; calibrated live clamp/store 0x00513358..0x0051340E. D1 handler 0x00536BAE..0x00536C0E supplies only ID/started/auto-started flags, no numeric zero. Late session recorded robot trace HeadController.CalibratedWhileApplyingPower at host 4538.375ms before all exposures. Hardware motor-zero internals are not shipped. Historical yaw-only pose 0x00512C3E..0x00512C9C (pitch is not used); interpolation 0x00530698..0x00530766; historical raw interpolated head 0x00513AD0..0x00513AF6, negative rotation about Y, precompose neck 0x00513B02..0x00513B0E, parent 0x00513B16. Neck (-13,0,49), camera (17.52,0,-8) at 0x0050FF7C..0x0050FFBA, optical basis matrix 0x00C4A854 ([0,-.0698,.9976;-1,0,0;0,-.9976,-.0698]) initialized 0x004D6DA4..0x004D6DB6. Native image-time pose admission 0x00652C22..0x00652D1A/0x00654D76..0x00654DF4. No missing head-zero field or body pitch rotation in stock path. See 20261208-dock-pose-ambiguity-1.md for complete prior trace.
* Captured NV 0x80000001 (CD size 69, payload length 56) has fx=294.716431 fy=294.899353 cx=143.162918 cy=117.454437, 320x240, skew=0. 0x0065AB68..0x0065AE80 reads intrinsics; 0x0065AD54..0x0065AD9C zeros distortion for this body-hardware version. There is no extrinsic field. No stock mismatch demonstrated.
* Vector design comparison: the requested local Downloads/victor-ref/victor checkout is absent on this machine; Downloads/Vector contains no reference source. Existing manager comparison 20261204-vector-docking-compare.md and 20261207-codex-vector-dock-map-research.md cover docking/pose updates and firmware signal timeouts, not Vector's camera-to-head transform. I cannot assert an unobserved Vector calibration design. No external copy acquired.

## Fit against fixed contact anchor

Raw pixels: recover all 4,806 timestamped charger sightings by decoding incoming F2 images with the native-aligned detector; check the ten failed verifier exposures separately. Fit uses all four ordered corners, actual two bracketing F0 samples (linear XYZ/head, unwrapped yaw interpolation), not live pose or adjusted C2 outputs. For a robot pose (P,yaw), intercepted head h and parameters (head-zero e, camera-pitch p, optical roll r, camera-height z), in degrees/mm:

    H = Ry(-h-e)
    Q = Rz(yaw) H Ry(-p) R0 Rz(r)
    C = P + Rz(yaw) ((-13,0,49) + H (17.52,0,-8+z))
    uv = K project(Q^T (corner-C))

Minimize sum of squared pixel residuals (SciPy double precision least_squares, starting at zero, no parameter bounds, no yaw target, no discarded frames). RMS = sqrt(sum squared x/y residual / number of corners). Camera parameters expressed in degrees, not radians. Range of raw head -13.872..-1.192 deg; all 4,806 sightings in origin 1. Results:

| Subset | N | head zero deg | camera pitch deg | roll deg | height delta mm | nominal RMS px | fitted RMS px |
|---|---:|---:|---:|---:|---:|---:|---:|
| all | 4806 | -70.815 | 82.653 | 5.287 | -138.470 | 25.525 | 19.745 |
| through third verifier (t<112600) | 338 | -6.797 | 1.065 | -15.626 | 33.117 | 29.931 | 26.083 |
| later | 4468 | -71.358 | 83.633 | 5.707 | -160.240 | 25.161 | 18.892 |

All-frame Jacobian singular values 844.87,33.22,7.07,3.28, in pixel/(deg or mm) units. The near-degeneracy of separate head zero and camera pitch is expected: their orientation contributions are additive; only neck translation through H separates them. Before the third verifier the four-parameter fit's residual is still 26 px, far above individual raw image-pose error (~0.1 px). The all-frame fit has 28.559 px RMS on the early 338; the early fit has 22.757 px on late frames. Independent diagnostic one-parameter fits:

| Subset | height-only mm / RMS px | pitch-only deg / RMS px | head-zero-only deg / RMS px |
|---|---|---|---|
| all | +9.215 / 22.497 | +2.328 / 22.512 | +2.151 / 22.528 |
| first 338 | +11.948 / 26.326 | +2.742 / 26.346 | +2.559 / 26.344 |

Height-only and pitch-only are almost indistinguishable in aggregate residual. The first raw IPPE marker centre after the turn is around (-43,22,11.6), not the nominal (-56,0,22); the raw image centre mismatch has a horizontal component too (not fixed by pitch or height). The single fixed anchor plus captured wheel/gyro pose cannot explain the observed corners with any credible rigid camera correction. A narrow vertical discrepancy is consistent with either model; these observations do not uniquely establish a physical parameter. **Do not use the unphysical optimizer result or the single-variable fit as a calibration.** The evidence supports measuring physical marker centre/optical-centre height or collecting a controlled multi-angle calibration with known independently measured charger-to-robot position; it does not authorize guessing an offset or changing stock.

## Interim selection and per-frame output

As row explicitly authorizes, under C2:charger-flat only, keep both IPPE-style candidates independent of native single-solution PnP (native 0x0085D89E..0x0085D8A2). Choose by lower raw calibrated reprojection RMS, then project object +X yaw to XY (marker normal 0x004E9B6C..0x004E9C90) and set stored Z to keyed historical ground. Preserve raw XY and root/frame context. Both raw candidate errors and selected raw marker-centre Z remain logged; no post-grounding residual is represented as an image fit. No change to stock association, inputs, geometry, localization, docking signals, thresholds or timing. Manager-authorized non-stock policy, not a fidelity upgrade.

[Per-frame output (derived numeric CSV only)](20261209-dock-pose-ambiguity-2-yaws.csv): all 4,806 late and all 1,450 evening logged charger sightings, timestamp, host arrival, selected yaw, error against 180, RMS, other branch yaw/RMS, and diagnostic yaw under the rejected four-parameter transform and pitch-only fit. Independent OpenCV IPPE on the recovered corners, interpolated F0 and actual intrinsics; RMS is sqrt(sum xy-square/4), not OpenCV's per-coordinate RMS. For height-only correction selected yaw is unchanged. The rejected calibration columns are not production output. Yaw wrap represented [0,360); 180 is a reference line, not a fitted prior.

| Exposure group by host report during actions | N | selected yaw median (min..max), deg | median raw RMS px | within 3 deg of 180 |
|---|---:|---|---:|---:|
| 231501 all | 4806 | 174.216 (157.856..182.454) | .098 | 68 |
| dock 1, host 64927..69522 | 33 | 175.661 (170.007..182.454) | .073 | 12 |
| dock 2, host 94119..103181 | 23 | 172.678 (166.132..178.088) | .074 | 2 |
| dock 3, host 112119..113259 | 4 | 174.807 (174.677..174.941) | .071 | 0 |
| 193128 all | 1450 | 175.563 (73.601..181.351) | .123 | 432 |

The manager's wider pre/post action groups are not these strictly host-action windows. Lower RMS is a principled interim selection, not evidence that yaw is within 3 degrees for every frame. The actual 3/3 dock and absolute yaw checks remain operator robot acceptance.

## Third dock: verification window matches engine

Native VisuallyVerifyObject::Init 0x005687D6..0x00568864 creates lift and WaitForImages(mode 1, 10 frames, after=0) parallel; callback subscription to RobotObservedObject 0x44 at 0x00568B96..0x00568BAC and ID check 0x0056992E..0x00569952; CheckIfDone 0x00568968 checks seen then parallel. WaitForImages checks requested mode and strict timestamp 0x0054DD88, subscription 0x0054CC1C. Marker report dispatch in native image processing 0x00513C76 precedes processed-image notification 0x005140BC; external delivery may lag local action. Host logs: five charger sightings exposure 111440..111710, host 112119.40..112358.89, were after DriveToObject start but **before** verifier init 112598.68 and waiter init 112598.73. Next charger 112730 delivered host 113379.53, after failure. Waiter succeeds host 113258.95, verifier fails host 113259.02. Nine public processed reports lie strictly inside that host interval; the tenth exposure is public at 113259.76 after the local completion; all are marker-mode reports. Actual ten exposures (robot ms): 111980,112045,112115,112180,112250,112315,112385,112450,112520,112590. None has a charger sighting.

Decoded those exact ten frames, replayed both stack detector and **shipped ARM detector under Unicorn**, CLAHE enabled: every case returns dark=1, quads=[], final=[], markers=[]; no exception or nonzero return. The observed failure is not a stale object counter, subscriber race, timestamp rejection of visible markers or threshold mismatch. The marker is not detected by either pipeline on those images. **Matches the engine.** Keep window unchanged. Proposal for future improvement, separate from stock fidelity: after this native verification failure, a higher-level retry can reacquire the charger using the same native look/turn/verify action, bounded by the existing action result and operator's approved retry policy; no changes to existing ten-image admission, detector or costs in this job.

## Second dock: firmware failure and actual wire data

Native DockingResult string function 0x007C0C40 bounds-checks index <=8 and indexes pointer table 0x01034960. Entry 6, 0x01034978 -> 0x00C2064D: DOCK_FAILURE_TOO_LONG_WITHOUT_BLOCKPOSE. Native Docking::DockWithObject 0x0063BA44..0x0063BC7A, UpdateDockingErrorSignal 0x0063BE80 onward, HandlePickAndPlaceResult 0x00533780..0x005337B4. Firmware code itself is not in the shipped library. The observed firmware result is not the prior pre-action-pose error.

At host 100626.7073, outgoing 0x42 body (hex 42000000000000f041000048430000fa430a00000000 including tag): unused=0, speed=30 mm/s, accel=200, decel=500 mm/s², DockAction=10, Field5=false, Field6=0, DockingMethod=0, Field8=false. Exactly six outgoing 0x48 corrections before the result (timestamp, marker-relative x/y/z and angle rad; trailing flags both false):

| Host ms | Robot timestamp | X | Y | Z | Angle |
|---:|---:|---:|---:|---:|---:|
|100794.511|100090|153.5508|12.2168|22|.006954|
|100930.505|100160|153.4902|12.2127|22|.012598|
|100964.516|100225|154.0797|12.2232|22|.005845|
|101739.434|101035|142.1021|-55.8627|22|-.193984|
|101805.259|101105|142.1831|-55.8483|22|-.205010|
|101873.665|101170|142.3440|-55.8663|22|-.200110|

0xB8 received host 103146.907, hex b837900100000600: timestamp 102455, success false, dockingResult 6, trailing 0. No more 0x48 between last correction and result (1273.242ms); 774.918ms mid-gap (host), exposure gap 810ms between third and fourth, then the final 0x48 robot timestamp 101170 to result timestamp 102455 is 1285ms. Prior measured Cozmo firmware timeouts in Vector comparison were 505/1005ms, not a newly recovered firmware implementation. This trace establishes a long correction gap, matching result-6 name, not a basis to invent a different cadence. Keep native docking path unchanged.

## Regression and handoff

C2ChargerFlatTests analytic exact-corner cases, still capture replay through production world path and independent IPPE reference; DockPoseAmbiguityRecordedTests retain binary detector/native iterative/independent pair comparisons and now compare actual selected branch, not the rejected upright result; DockPoseAmbiguityLateRecordedTests recovers all late C2 marker sightings and verifies ten raw misses. 11 affected tests clean. Full-suite result and gate key recorded in queue handoff after completion. Existing fidelity record classifications unchanged. Hardware bundles are not committed; derived CSV contains numeric observations only.
