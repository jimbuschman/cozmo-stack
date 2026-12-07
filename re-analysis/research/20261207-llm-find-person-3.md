# LLM-FIND-PERSON-3 — seated face missed at scan edge

## Recorded failure and source

Dec 7 bundle 20261207-072720-LLM-SESSION, stack log 2616:
native NV camera calibration 320 x 240, fx 294.716431, fy 294.899353,
cx 143.162918, cy 117.454437. Distortion ignored by native calibration
reader (following line 2617). M3/M11 calibration instalment at
0x0065AB68 -> 0x0065ADE0; source camera coordinates, not a guessed
nominal camera. Optical horizontal left/right half angles are
atan(cx/fx)=25.9089 deg and atan((width-cx)/fx)=30.9648 deg,
total 56.8736 deg, less than 60 deg. Even adjacent rays had a gap;
a full face near an image border needs overlap, not just ray coverage.

Find-person id 18 returned only six neutral images (6547,6563,6581,
6601,6617,6643); all six visionProcessed=false. Raised scan occurred
but was not returned. Image 6983 from the later explicit raised scan
stop at heading -0.268, head 0.6838, was truly visionProcessed=true,
modes [1,2,3,9,15], no faces. After the operator's 0.3 rad centering
turn, image 7083 modes [1,2,3,4], one native face. Both had mode 2.
The queue's mode-4 hypothesis is contradicted: VisionSystem::Update
0x006B5200 passes r1=2 to ShouldProcessVisionMode (0x006B5202,
body 0x006B5AA4), face processing follows at 0x006B521C. At
0x006B5382 r1=4 invokes overhead edge processing (0x006B53A4).
Shipped config/engine/vision_config.json enables DetectingFaces
and does NOT provide a special face schedule: default every image
(InitDefaultSchedules 0x006AEFDE, CheckTimeToProcessAndAdvance
0x006AF1F8). DetectingOverheadEdges specifically alternates
[false,true]. No face detector change or mode-4 requirement.

Native BehaviorFindFaces ctor 0x005C1914 calls inherited
ExploreLookAroundInPlace ctor at 0x005C191C; native look-up
0x005C1A3C..0x005C1B08 uses 20..40 deg (0x005C1A9A..0x005C1AC2).
The shipped freeplay/findFaces_socialize.json scan profile does
small overlapping/random steps: S1 opposite turn 10..15 deg
(0x005E28A0), S3 5..20 deg (0x005E2C34), S4 1..10 deg mini-turns
(0x005E2D10), S6 30..65 deg (0x005E3128), native body/head pause
animations. It is not a fixed six-stop coverage rule and does not
supply a geometric overlap guarantee. Keep original behavior intact.

## Host skill correction

Find-person is a host composition, not the native FindFaces behavior.
Use the smaller real optical half-angle as maximum step to guarantee
overlap and let the face approach the image centre: ceil(360/25.9089)
=14 stops for this robot (25.714 deg spacing). Bound host scan count
and reject invalid or unavailable calibration; do not change public
look-around's 4..8 heading contract or native turn profile.

After each completed native turn and still admission, require a
newer same-owner/origin image with its own committed mode 2.
Camera reports are keyed to the same exposure, native
RobotProcessedImage commit 0x006549A2..0x00654A1C; never substitute
a raw frame, a mode-4 report or another exposure. The existing
2-second bounded still wait reports interruption if no such commit
arrives, rather than claiming no face. Other camera callers retain
their permissive reporting policy. Early detection still turns via
native face action; all native reactions/cancellation remain live.

On not-found/interrupt, return both actual scan sets in chronological
order, phase-tagged and with corrected combined PNG content indices.
Publish saved exposure poses only at the final reply, not subscan
completion, so the delivered IDs receive their full 60-second host
life and success does not register unreturned images. The raised
images may show the person; for approach use a genuinely visible
floor pixel, not a guess.

No fidelity manifest status changed. Hardware seated-person check remains
operator-owned. Regression exercises the recorded calibration, a face
in the old 60-degree gap, a still wrong-mode image that cannot advance
the stop, and both returned scan image sets with true mode-2 commits.
For a required face commit, search every retained verified still exposure after the completed turn; the ordinary 500 ms relative-to-newest-image preference does not discard a valid proof of this stationary stop. The existing 2 s wait still bounds the dwell.
