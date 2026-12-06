# C2-CUSTOM-PICKUP-2 source and December 6 observations

Native Block front marker at 0x004E54EA uses -pi/2 about Z, offset
(-depth/2,0,0); native CustomObject::AddFace 0x004EFBAC..0x004EFE06
has the same face normal and center. The native cube constructor adds
six unsigned axis-permutation matrices (0x004EF904..0x004EF9BA);
RotationAmbiguities::IsRotationSame 0x0084B4D6..0x0084B504 compares
absolute matrix elements. Nonpickable C2 cubes already choose the upright
equivalent; a one-marker grip must not change the physical grip face.
C2 now ranks both 0 and 180-degree printed corner orientations while keeping
the same face geometry. Native canonical order 0x004DD7D8 is TL,BL,TR,BR,
so the half-turn correspondence is 3,2,1,0. Marker center, normal, measured
tilt, calibrated dimensions and native pre-action pose generation stay
unchanged. Six-face box validation remains unchanged; a C2 single grip
uses its own face width and height.

Private December 6 session stack-log: at line 48260 native pose confirmer
cleared object 2 after it was set carried. Source: 0x00505F5A..0x00505FBC
invokes CarryingComponent::UnSetCarryObject at 0x00633F6C..0x00633F86.
The pickup completion alone is not evidence of physical retention. C2
post-pickup inspection uses native MoveHeadToAngle constructor clip
0x00547F44..0x0054803A and Init 0x00548534..0x005485C8; ordinary head
requests retain clear-view clamping. Dedicated inspection keeps the lift at
configured height, has normal owner/safety/cancellation checks, and waits for
a fresh still (native camera-moving 0x00642802, per-frame commit
0x006549A2..0x00654A1C). It does not claim held if native carry state clears
or if the unique grip marker is not in the exact exposure's lift region.
Raw markers used because native carried-object observation filter
0x00620D20..0x00620DE6 may discard the object report.

Shipped resource config/engine/AnkiLogStringTables.json formatTable 638:
vert:%f hort:%f rel_x:%f rel_y:%f t:%d. Decode first 4 signed words as
IEEE single, final word integer. Stack-log line 48185 missed pickup:
vert -5.096, hort 0.556, rel_x 59.269, rel_y -14.710, t 980.
Known successful 16mm configuration pickups at lines 181217/182540:
(-4.520,5.496,30.237,2.319,355), (-5.045,0.073,29.134,0.578,335).
Earlier missed run line 46693/46695: FinishedPathButErrorSignalTooLarge_2
and Hanns maneuver. The result was a firmware success, not held evidence.
Wrong physical marker size: 27mm / 16mm = 1.6875; captured 359mm / estimated
210mm = 1.71, consistent with scaled projection distance. Correct 16mm sizing
was physically confirmed by operator. Consider warning on same-origin
stationary target range-vs-odometry inconsistency; cannot distinguish wrong
size from actual object motion or odometry/localization error with this
capture alone. No unsourced threshold or automatic calibration is imposed.

Remaining uncertainty: physical grip orientation and visual lift coverage on
the actual robot. Test both marker print orientations and 28mm marker on a
44x27x44 face; native tracking and actual pickup/put-down on operator's lamp.
