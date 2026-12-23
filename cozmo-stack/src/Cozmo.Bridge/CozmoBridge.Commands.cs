using System.Collections.Frozen;
using System.Text.Json;
using Cozmo.Robot;
using Cozmo.Robot.Behavior;
using static Cozmo.Bridge.Argument;

namespace Cozmo.Bridge;

internal sealed record CommandResult(string Status, bool? Admitted, uint? EngineResult, string? EngineResultName,
    string? Detail = null, bool? OwnerRetired = null, object? Report = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public object? FaceOperation { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal uint? OwnedCompletionTag { get; init; }

    internal static CommandResult Action(bool admitted, uint? code, string detail, bool retired, object? report = null) =>
        new(!admitted ? "not-admitted" : retired ? "owner-retired" : "completed", admitted, code,
            code is { } result ? Enum.GetName((NativeActionResultName)result) : null, detail, retired, report);

    internal static CommandResult Posted() => new("submitted", null, null, null);
    internal static CommandResult Confirmed(object report) => new("confirmed", null, null, null, Report: report);
    internal static CommandResult NotReady() => new("not-admitted", false, null, null, "Robot is not ready");
    internal static CommandResult NoReport() => new("no-report", null, null, null, "The engine did not send a matching report before the timeout");
}

/// <summary>JSON commands and observations for one caller-owned Cozmo robot.</summary>
public sealed partial class CozmoBridge : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static readonly Argument WorldObjectId = Integer("objectId", "Engine world object ID.", 0, int.MaxValue);
    private static readonly Argument FaceId = Integer("faceId", "Signed engine face ID.", int.MinValue, int.MaxValue);
    private static readonly Argument EnrolledFaceId = Integer("faceId", "Positive enrolled face ID.", 1, int.MaxValue);
    private static readonly Argument TurnLimit = Number("maximumTurnRadians", "Maximum turn angle in radians.");
    private static readonly Argument Angle = Number("angleRadians", "Angle in radians.");
    private static readonly Argument[] NoArguments = [];

    private static readonly BridgeCommand[] Commands =
    [
        new("turn-toward-image-point", "Centre a pixel from a returned camera image with a stamped pose, within 60 seconds and the same pose origin. Supply its imageId and x, and optionally y for head tilt. Success: engineResult=0, absolute target angles in radians and angular expectedPixel from the measured final pose (no depth/parallax estimate). Failure: read detail and get a fresh image before retrying.",
            [Integer("imageId", "ID returned by get_camera_image or look-around.", 0, uint.MaxValue), Integer("x", "Horizontal pixel.", 0, 319),
             Integer("y", "Vertical pixel. Omit to leave the head alone.", 0, 239) with { Optional = true }],
            (b, a, ct) => b.TurnToPixel(a.UInt("imageId"), a.Int("x"), a.OptionalInt("y"), ct)),
        new("ground-distance", "Estimate the flat-floor point under a pixel from a returned image ID (within 60 s, same origin), using its stamped calibrated camera pose. Success: distance and bearing from current robot, image-time distance/bearing, world point and one-pixel uncertainty. Failure: read detail for expired pose, above-horizon pixel or range beyond 500 mm. Not an obstacle or object-depth measurement.",
            [Integer("imageId", "ID returned by get_camera_image or look-around.", 0, uint.MaxValue), Integer("x", "Horizontal pixel.",0,319), Integer("y", "Vertical pixel on the floor.",0,239)],
            (b,a,ct)=>b.GroundDistance(a.UInt("imageId"),a.Int("x"),a.Int("y"),ct)),
        new("approach-image-point", "Use a point on a visibly clear forward route in a returned image (within 60 seconds, same pose origin). Not for an obstacle or cliff. Supply positive distanceMm, or y and nonnegative stopShortMm to estimate the flat-floor point and turn toward it in world coordinates, stopping at that margin (optional distanceMm is an extra cap). Native turn and drive at most 200 mm at 50 mm/s; safety reactions stay enabled. Success: engineResult=0 with no stopReason, or confirmed already within margin. Inspect freshImageId. Failure: nonzero result, not-admitted, interrupted or stopReason; do not retry blindly.",
            [Integer("imageId", "ID returned by get_camera_image or look-around.", 0, uint.MaxValue), Integer("x", "Horizontal pixel.", 0, 319),
             Integer("y", "Vertical pixel; required for stopShortMm, otherwise optional head tilt.", 0, 239) with { Optional = true },
             Number("distanceMm", "Requested positive forward distance, or optional extra cap with stopShortMm; capped at 500 mm.") with { Minimum = 1,Optional=true },
             Number("stopShortMm", "Optional nonnegative margin before the estimated flat-floor point.") with { Minimum=0,Optional=true },
             Boolean("waitForStill", "Wait for a verified still capture after motion.", false)],
            (b, a, ct) => b.ApproachPixel(a.UInt("imageId"), a.Int("x"), a.OptionalInt("y"), a.OptionalNumber("distanceMm"),a.OptionalNumber("stopShortMm"), a.Flag("waitForStill"), ct)),
        new("head", "Set the head angle in radians. C2:carry-guard may clamp the angle while carrying; report includes requested/applied angles. Success: completed with engineResult=0. Failure: isError, a nonzero engineResult, not-admitted or owner-retired; read detail, why and during.", [Number("radians", "Head angle in radians.")],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiHeadAngleAsync(a.Number("radians"), ct))),
        new("lift", "Set lift height in millimetres. Success: completed with engineResult=0. Failure: isError, a nonzero engineResult, not-admitted or owner-retired; read detail, why and during.", [Number("heightMm", "Lift height in millimetres.")],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiLiftHeightAsync(a.Number("heightMm"), ct))),
        // DriveStraight.cs defaults the trailing bool to true. The factory at 0x00529EF6Ã¢â‚¬â€œ0x00529F1A forwards it.
        new("back-on", "Back straight onto the charger: both wheels at one speed with no path steering, stopping the moment the contacts close. He must already be lined up with his back to the ramp. Blind: he has no cliff sensor at the back. Success: confirmed; report.onContacts says whether he is on, report.stoppedBy why he stopped (contacts, distance, time, rearing, off-treads). Failure: not-admitted.",
            [Number("distanceMm", "How far to back at most, 1 to 250.") with { Minimum = 1 }, Number("speedMmps", "Wheel speed, 10 to 200.", 120)],
            (b, a, ct) => b.BackOn(a.Number("distanceMm"), a.Number("speedMmps"), ct)),
        new("cross-obstacle", "Cross a small visually confirmed obstruction on a level surface. C2:cross-obstacle; provide absolute crossing headingRadians (perpendicular to obstacle line), or imageId and x from a fresh image. Up to 80 mm at 30 mm/s. Cliff and pickup protection stay enabled. On twist or failed traversal, a bounded reverse is attempted only if safe. Success: completed and report.success=true. Failure: inspect report.reason, heading change and back-off outcome.",
            [Number("headingRadians","Absolute crossing direction, radians.") with { Optional=true },
             Integer("imageId","Returned image ID.",0,uint.MaxValue) with { Optional=true },
             Integer("x","Obstacle horizontal pixel.",0,319) with { Optional=true },
             Number("distanceMm","Positive crossing distance, capped at 80 mm.") with { Minimum=1 }],
            (b,a,ct)=>b.CrossObstacle(a.OptionalNumber("headingRadians"),a.OptionalUInt("imageId"),a.OptionalInt("x"),a.Number("distanceMm"),ct)),
        new("drive-straight", "Drive a signed relative distance in millimetres. Success: native engineResult=0. Failure: nonzero engineResult, not-admitted or owner-retired; read why and during before choosing another move.",
            [Number("distanceMm", "Signed distance in millimetres."), Number("speedMmps", "Speed in millimetres per second."),
             Boolean("shouldPlayAnimation", "Play the native driving animation. Set false for a quick drive without it.", true)],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiDriveStraightAsync(a.Number("distanceMm"), a.Number("speedMmps"), a.Flag("shouldPlayAnimation"), ct))),
        // TurnInPlace.cs packs four floats and isAbsolute. The factory at 0x0052AE74Ã¢â‚¬â€œ0x0052AEBA consumes those five fields.
        new("calibrate-heading", "Measure and save the per-robot C2:heading-scale factor. Put Cozmo on level clear ground with a fixed charger or cube marker centred in view. Requires a fresh stationary sighting; turns twice 360 degrees at 0.5 rad/s and re-observes the same marker. Success: confirmed with report.factor and residualDegrees (measured before correction). Failure: read detail, no new factor saved. Cliff and pickup protection remain enabled.", NoArguments,
            (b,a,ct)=>b.CalibrateHeading(ct)),
        new("turn-in-place", "Turn the body using radians. Success: native engineResult=0; report.relocalizationCount records relocalizations. Failure: nonzero engineResult, not-admitted or owner-retired; inspect why and during.",
            [Angle, Number("speedRadPerSec", "Speed in radians per second.", 1.5f),
             Number("accelRadPerSec2", "Acceleration in radians per second squared.", 3),
             Number("toleranceRadians", "Angle tolerance in radians.", 0), Boolean("absolute", "Use an absolute heading.", false)],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiTurnInPlaceAsync(a.Number("angleRadians"), a.Number("speedRadPerSec"),
                a.Number("accelRadPerSec2"), a.Number("toleranceRadians"), a.Flag("absolute"), ct))),
        new("turn-to-face", "Turn toward a current signed face ID. Success: engineResult=0; inspect report.facePoseAvailable, faceId and requestedFaceId. report.endReason explains completion; callerCancellationRequested is a separate host observation. An unknown ID can return SUCCESS with facePoseAvailable=false and turn nowhere. Failure: nonzero engineResult, not-admitted or owner-retired; inspect detail, why and during.", [FaceId, TurnLimit],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiTurnToFaceAsync(a.Int("faceId"), a.Number("maximumTurnRadians"), ct))),
        new("turn-to-cube", "Turn toward an engine world object ID. Success: native engineResult=0. Failure: nonzero engineResult, not-admitted or owner-retired; inspect why and during and refresh the located object before retrying.", [WorldObjectId, TurnLimit],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiTurnToObjectAsync(a.UInt("objectId"), a.Number("maximumTurnRadians"), ct))),
        new("track-face", "Track the signed faceId; headOnly=true moves only the head. Success: submitted and report.actionTag mean admission, not tracking success. Read action-completed events for the native terminal result and signed final tracking ID. Use cancel-action with actionTag to stop; missing or stale observations do not end native tracking. Failure: not-admitted or owner-retired, or a nonzero terminal engineResult in the completion event.",
            [FaceId, Boolean("headOnly", "Reserve only the head track.", false)],
            (b, a, ct) => b.TrackFace(a.Int("faceId"), a.Flag("headOnly"), ct)),
        new("animation", "Play a shipped case-sensitive trigger. Success: native engineResult=0; report identifies animationName/playbackTag. Failure: isError, native failure or truncatedByRobot=true. A robot cutoff can retain SUCCESS; read playbackIssues, why and during before claiming full playback.",
            [Text("trigger", "Case-sensitive animation trigger name.", choices: Enum.GetNames<AnimationTrigger>()),
             Integer("loops", "Native animation loop count.", 0, uint.MaxValue, 1),
             Boolean("useSafeLiftMotion", "Use the native safe-lift animation action.", true),
             Boolean("ignoreBodyTrack", "Ignore the animation's body track.", false),
             Boolean("ignoreHeadTrack", "Ignore the animation's head track.", false),
             Boolean("ignoreLiftTrack", "Ignore the animation's lift track.", false)],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiAnimationAsync(Enum.Parse<AnimationTrigger>(a.Text("trigger")),
                a.UInt("loops"), a.Flag("useSafeLiftMotion"), a.Flag("ignoreBodyTrack"), a.Flag("ignoreHeadTrack"), a.Flag("ignoreLiftTrack"), ct))),
        new("say-text", "Say English text in Cozmo's voice and wait for the native action. Supply optional trigger and tracksToLock alongside text. Expressive triggers with authored speech include CodeLabWondering, NamedFaceInitialGreeting and AcknowledgeFaceNamed. Without a trigger the bridge may pick an expression for the words; it plays with the wheels held (body track locked). Some triggers drive the wheels: CodeLabExcited is a wheelie that backs ~15 cm (no rear cliff sensor), greetings up to ~8 cm, CodeLabCelebrate ~5 cm; tracksToLock 4 holds them. Success: engineResult=0. Failure: inspect detail for an unknown trigger, unavailable audio or native failure. Completion alone does not establish what was heard.",
            [Text("text", "English text to say."), Text("trigger", "Optional case-sensitive shipped AnimationTrigger name; omit for automatic expression or plain speech.") with { Optional = true },
             Integer("tracksToLock", "Optional integer 0 through 7, default 0: native track mask (head 1, lift 2, body 4) for the requested animation.", 0, 7, 0)],
            (b, a, ct) => b.SayText(a.Text("text"), a.OptionalText("trigger"), a.Int("tracksToLock"), ct), PlainSchema: true),
        new("pickup", "Use when a cube is registered and reachable. Not for distant or unregistered cubes; steer closer first. Pick up a cube or opt-in C2 prong-compatible custom object by world object ID, optionally driving to it. C2:carry-guard lowers ordinary cubes toward 45 mm; pickable custom objects retain their configured carry height (default 92 mm). Success: native engineResult=0; check fresh isCarrying/carriedObjectId. Failure: nonzero engineResult, not-admitted or owner-retired; inspect why and during, including reaction interruptions.", [WorldObjectId, Boolean("driveToObject", "Drive to the cube before pickup.", true)],
            (b, a, ct) => b.PickupWithCarryView(a.UInt("objectId"), a.Flag("driveToObject"), ct)),
        new("set-carrying", "Declare an unmarked object on Cozmo's lift (C2:carry-guard). While on, animation lift tracks are held; the stack lowers toward 45 mm when safe, clamps upward AI head requests to the calibrated lift view, and leaves direct lift commands and reactions available. It clears on robot pickup, put-down or an explicit off command. Success: submitted means the declaration and firmware animation mask were applied; check carryGuard in get_state/get_context. Failure: not-admitted if disabled, unavailable, or mask send failed.",
            [Boolean("enabled", "True declares an unmarked load; false releases the guard."), Text("note", "Optional description of the load.") with { Optional = true }],
            (b, a, ct) => b.SetCarrying(a.Flag("enabled"), a.OptionalText("note"), ct)),
        new("put-down", "Place the carried object on the ground. Success: native engineResult=0; check fresh carrying state. Failure: nonzero engineResult or an error result; inspect why and during for the actual outcome.", NoArguments,
            (b, _, ct) => b.PutDown(ct)),
        new("roll", "Drive to a cube world ID and roll it. Success: native engineResult=0. Failure: nonzero engineResult, not-admitted or owner-retired; inspect why and during. Earlier approach checks can be superseded by later native steps.", [WorldObjectId],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiRollCubeAsync(a.UInt("objectId"), ct))),
        new("stack", "Stack the carried cube on the target world cube ID. Success: native engineResult=0; check fresh object/carrying state. Failure: nonzero engineResult, not-admitted or owner-retired; inspect why and during.", [WorldObjectId],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiStackOnCubeAsync(a.UInt("objectId"), ct))),
        new("flip", "Drive to a cube world ID and flip it. Success: native engineResult=0. Failure: nonzero engineResult, not-admitted or owner-retired; inspect why and during and refresh the cube observation.", [WorldObjectId],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiFlipCubeAsync(a.UInt("objectId"), ct))),
        new("wheelie", "Drive to a cube world ID and pop a wheelie. Success: native engineResult=0. Failure: nonzero engineResult, not-admitted or owner-retired; inspect why and during and refresh the cube observation.", [WorldObjectId],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiPopAWheelieAsync(a.UInt("objectId"), ct))),
        new("go-to-pose", "Drive to x/y millimetres and a heading in radians in the current world origin. Success: native engineResult=0. Failure: nonzero engineResult, not-admitted or owner-retired; inspect why and during. Supply an established world-origin target.",
            [Number("xMm", "World x in millimetres."), Number("yMm", "World y in millimetres."), Angle],
            (b, a, ct) => FromAction(b.Robot.Motion.QueueAiGotoPoseAsync(a.Number("xMm"), a.Number("yMm"), a.Number("angleRadians"), ct))),
        new("define-custom-object","Define or replace a printed SDK marker box, cube or wall by label. Requires C2:custom-objects. Success: confirmed persisted definition and change (defined/redefined); failure: disabled, marker conflict, invalid shape or dimensions, unavailable classifier or config write. Failure: inspect detail.",
            [Text("label","Case-insensitive definition label (replaces an existing label).",64),Text("kind","Shape.",choices:["box","cube","wall"]),
             new Argument("markers","marker-array","Use one SDK marker for cube/wall, or six in front, back, left, right, top, bottom order for a box.",Choices:CustomMarkerNames),
             new Argument("sizes","custom-sizes","mm: sizeMm for cube; widthMm/heightMm for wall; depthMm/widthMm/heightMm for box; markerWidthMm and markerHeightMm always."),
             Boolean("unique","One physical instance of this type.",true),Boolean("pickable","Opt into C2 prong-compatible pickup.",false),
             Text("gripFace","Printed grip face (required for pickable).",choices:["front","back","left","right"]) with {Optional=true},
             Number("carryLiftMm","Carry height for pickable object (45–92 mm; default full lift).",92),Text("placeLabel","Optional place label linked to a unique marker object (requires C2:map-places).",64) with {Optional=true}],(b,a,ct)=>b.DefineCustomObject(a,ct)),
        new("mark-object-gone","Declare a located cube or custom object absent from its remembered spot based on your own view. Requires C2:mark-gone. Success: native pose cleared, event labelled driver judgement. Failure: recent sighting, carried/docking target, charger, disabled or unavailable; inspect detail.",
            [WorldObjectId,Text("reason","Brief reason based on the driver's view of the empty spot.",240)],(b,a,ct)=>b.MarkObjectGone(a.UInt("objectId"),a.Text("reason"),ct)),
        new("forget-custom-object","Remove a custom definition by label and retire its current sightings immediately. Requires C2:custom-objects. Success: confirmed; Failure: label not found, active navigation/carry, disabled or config write failed.",[Text("label","Existing custom object label.",64)],(b,a,ct)=>b.ForgetCustomObject(a.Text("label"),ct)),
        new("list-custom-objects","List saved custom definitions (things defined with define-custom-object) and remembered observations of them. Only custom objects: his charger and light cubes are never listed here; get_state reports those (knownChargers, knownCubes) with distance, bearing and when last seen. Requires C2:custom-objects. Success: confirmed; Failure: disabled.",[Integer("offset","First sighting index.",0,int.MaxValue,0),Integer("limit","Maximum sightings per page.",1,16,16)],(b,a,ct)=>b.ListCustomObjects(a.Int("offset"),a.Int("limit"),ct)),
        new("turn-to-object","Turn to a located engine objectId (cube, charger, custom). Requires C2:custom-objects. Success: native engineResult=0; Failure: refusal or nonzero result.",[WorldObjectId,Number("maximumTurnRadians","Maximum native turn angle.",MathF.PI)],
            (b,a,ct)=>b.NavigateObject(a.UInt("objectId"),0,true,a.Number("maximumTurnRadians"),ct)),
        new("go-to-object","Navigate toward a currently located objectId, stopping short of its centre and facing it; native path safety stays active. Requires C2:custom-objects. Success: native engineResult=0; Failure: refusal or nonzero result.",[WorldObjectId,Integer("stopShortMm","Minimum distance from object centre, default 100 mm.",0,500,100)],
            (b,a,ct)=>b.NavigateObject(a.UInt("objectId"),a.Int("stopShortMm"),false,0,ct)),
        new("remember-fact","Save a short driver note for this robot, never an engine observation or behavior input. Optional tag and one current objectId or saved placeId. Success: confirmed with factId. Failure: inspect detail for invalid reference, storage failure or 24-fact cap.",
            [Text("text","Single-line note, at most 160 UTF-8 bytes.",160),Text("tag","Optional tag, at most 32 UTF-8 bytes.",32) with {Optional=true},
                WorldObjectId with {Optional=true},Text("placeId","Optional saved place GUID.",64) with {Optional=true}],(b,a,ct)=>b.RememberFact(a,ct)),
        new("forget-fact","Delete one saved driver note using its factId. Success: confirmed removed ID. Failure: unknown ID, unavailable robot or storage failure.",
            [Text("factId","Saved fact GUID.",64)],(b,a,ct)=>b.ForgetFact(a.Text("factId"),ct)),
        new("list-facts","List this robot's saved driver notes (up to 24), including stale or orphaned links. Success: confirmed with all saved notes and cap. Failure: disabled or unavailable storage/serial.",
            NoArguments,(b,_,ct)=>b.ListFacts(ct)),
        new("surface-boundary","Inspect automatically learned native cliff-stop limits, persisted relative to a freshly seen fixed charger; no user outline is required. An optional legacy convex outline may be defined or cleared with originId and 3–32 ordered edge points in current-origin millimetres; current-origin cliff footprints trim that outline. Only stationary robot. Status reports learnedStops and learnedChargerAnchored; unanchored stored data is not projected. Native planned motion stays within the boundary and native cliff reactions remain enabled. Success: confirmed report with active, anchored and applied. Failure: inspect detail for missing charger, invalid outline or unavailable robot.",
            [Text("mode","define, status, or clear.",choices:["define","status","clear"]),Integer("originId","Current world origin ID.",0,uint.MaxValue) with {Optional=true},
                new Argument("points","surface-points","Ordered convex edge vertices, xMm and yMm.") with {Optional=true}],
            (b,a,ct)=>b.SurfaceBoundary(a,ct)),
        new("label-place", "Remember a named place at the current world pose, or at a calibrated floor pixel (imageId, x, y together). Same name within 100 mm confirms; beyond 150 mm moves an anchored place. Set keepOut:true and radiusMm to mark a hard planning exclusion (C2:map-obstacle-memory); keepOut:false clears it. Requires C2:map-places. Success: confirmed with the saved place. Failure: disabled, ambiguous, invalid point or unavailable pose; inspect detail.",
            [Text("name","Place name, up to 32 characters/64 UTF-8 bytes.",64),Text("note","Optional note, up to 240 UTF-8 bytes.",240,allowEmpty:true) with {Optional=true},
             Integer("imageId","Returned image ID for a floor point.",0,uint.MaxValue) with {Optional=true},Integer("x","Horizontal floor pixel.",0,319) with {Optional=true},Integer("y","Vertical floor pixel.",0,239) with {Optional=true},
             Boolean("keepOut","Explicitly set or clear hard keep-out zone.") with {Optional=true},new Argument("radiusMm","number","Keep-out radius in mm (required when keepOut is true).",10,1000) with {Optional=true}],
            (b,a,ct)=>b.LabelPlace(a,ct)),
        new("list-places", "List saved named places in their own map origin and, when anchored, current world coordinates. Page using nextOffset. Requires C2:map-places. Success: confirmed with places and total. Failure: disabled or unavailable robot; inspect detail.",
            [Integer("offset","First list index.",0,int.MaxValue,0),Integer("limit","Maximum places in this page.",1,16,16),Boolean("near","Only anchored places within 1 m, nearest first.",false)],(b,a,ct)=>b.ListPlaces(a.Int("offset"),a.Int("limit"),a.Flag("near"),ct)),
        new("confirm-place","Report whether you see a saved place; negative reports are significant place-missing events. This is LLM evidence, not engine detection. Success: confirmed with saved place and counts. Failure: disabled, missing/ambiguous label, invalid image or unavailable robot.",
            [Text("placeId","Saved place GUID.",64) with {Optional=true},Text("label","Saved place name.",64) with {Optional=true},Boolean("present","Whether the place is present."),Integer("imageId","Optional supporting returned image ID.",0,uint.MaxValue) with {Optional=true}],(b,a,ct)=>b.ConfirmPlace(a,ct)),
        new("forget-place", "Remove all saved labels matching this name (case-insensitive), without altering the native map. Requires C2:map-places. Success: confirmed with removed count. Failure: unknown name, disabled or unavailable robot; inspect detail.",
            [Text("name","Place name.",64)],(b,a,ct)=>b.ForgetPlace(a.Text("name"),ct)),
        new("go-to-place", "Navigate to a named anchored place using native go-to-pose. Refuse unknown, ambiguous or unanchored names. On a planning failure only, try a fresh guarded look-around and one retry. Requires C2:map-places. Success: native engineResult=0. Failure: refused, nonzero native result, or changed origin; detail says where he stopped and why.",
            [Text("name","Place name.",64),Integer("stopShortMm","Stop this far short of place (default 60 mm).",0,500,60),Boolean("faceIt","Face the place at arrival.",true)],(b,a,ct)=>b.GoToPlace(a.Text("name"),a.Int("stopShortMm"),a.Flag("faceIt"),ct)),
        new("reanchor", "Apply an explicit location hint only when stationary, no active or queued action. Requires C2:map-reanchor. Mode session-start or place (name) corrects current pose; only with C2:map-fresh-origin disabled may it join a detached map (supply headingRadians in that map or sameHeading=true). In legacy mode landmark chooses originId/archiveId, archived landmarkId and freshly observed current objectId. Success: confirmed with before/after, shift, drift reset; does not clear hard safety hazards. Failure: stale, ambiguous, moving, disabled, or incomplete hint; inspect detail.",
            [Text("mode","Choose session-start, place or landmark.",choices:["session-start","place","landmark"]),Text("name","Saved place name.",64) with {Optional=true},
             Number("headingRadians","Confirmed heading in the selected map.") with {Optional=true},Boolean("sameHeading","Confirm stored heading when joining a detached map.",false),
             Integer("originId","Archived origin ID from get_map.",0,uint.MaxValue) with {Optional=true},Text("archiveId","Archive ID GUID from get_map.",64) with {Optional=true},
             Integer("landmarkId","Landmark's archived world object ID.",0,uint.MaxValue) with {Optional=true},Integer("objectId","Freshly observed live world object ID.",0,uint.MaxValue) with {Optional=true}],(b,a,ct)=>b.Reanchor(a,ct)),
        new("approach-person", "Choose a floor pixel at the person's feet in a returned image, not the person's face. Turns and approaches through the existing calibrated ground-distance/stop-short path (default 300 mm margin, 200 mm maximum leg), raises head to 30 degrees and waits up to 2 s for a native face. Success: approached and looked up; report.faceDetected says whether a face was actually seen. Failure: invalid/horizon/out-of-range pixel, reaction, cliff, pickup, cancellation or native failure; detail explains why.",
            [Integer("imageId","Returned camera or find-person image ID.",0,uint.MaxValue),Integer("x","Horizontal floor pixel.",0,319),Integer("y","Vertical floor pixel at feet.",0,239),
             new("stopShortMm","number","Minimum requested stand-off distance in mm; default 300.",150,500,JsonSerializer.SerializeToElement(300f))],
            (b,a,ct)=>b.ApproachPerson(a.UInt("imageId"),a.Int("x"),a.Int("y"),a.Number("stopShortMm"),ct)),
        new("drive-off-charger", "Wake Cozmo on the charger and request one native DriveOffCharger run. Requires C2:charger-drive-off. Success: submitted confirms the request. Watch behavior and charger state for completion. Failure: not-admitted when disabled, off platform or blocked by another reaction.", [],
            (b, a, ct) => b.DriveOffCharger(ct)),
        new("explore", "Use when neither you nor Cozmo can see the target and you want him to cover new ground on his own. Not for approaching a target already visible in the camera. Roams the way Vector explores: repeatedly picks spots up to 0.5 m away, preferring ground he has not seen, staying within 2 m of a known charger and in its view, and avoiding remembered cliffs, seen edges and obstacles; drives there at 120 mm/s, looks around and turns. His cliff and pickup reactions stay on. Must start off the charger. Success: report gives stop reason, legs, arrivals, failures, path and displacement in mm, cliff count and what he saw. Failure: not-admitted with the reason (on charger, unsafe, already running). Cancel the request to stop early.",
            [Integer("maxSeconds", "Time limit including all scans and drives.", 1, 120, 30), Integer("limit", "Maximum entries per report list (up to 16 details, with omissions counted).", 1, 128, 16)],
            (b, a, ct) => b.Explore(a.Int("maxSeconds"), a.Int("limit"), ct)),
        new("get-room-map", "Read his room: where he is (localized, uncertain or lost, with room pose and uncertainty), how far is clear in eight directions, the charger's distance and bearing, frontiers (edges of unknown ground and areas not seen for a while, each with path length and a pose to look from), and named room places. Requires C2:room-frame. Success: confirmed with the map. Failure: not-admitted when disabled.",
            [Integer("radiusMm", "How far to look in each direction.", 200, 3000, 1500)],
            (b, a, ct) => Task.FromResult(b.RoomEnabled ? CommandResult.Confirmed(b.RoomMapView(a.Int("radiusMm"))) : new CommandResult("not-admitted", false, null, null, "C2:room-frame disabled"))),
        new("go-to-room-point", "Drive to a point in his room (millimetres from the charger, room frame as in get-room-map), planned around everything on his room map and driven in short legs by his own path follower; relocalizes on the way if he gets unsure. Requires C2:room-frame and a room. Success: completed and arrived. Failure: failed with why (no way there, lost, cliff, picked up, drive failed) and the distance covered and final room pose.",
            [Number("xMm", "Room x in millimetres."), Number("yMm", "Room y in millimetres."),
             Number("headingDeg", "Final heading in room degrees; omit to arrive facing the way he drove.") with { Optional = true },
             Boolean("allowUnknown", "Allow the route to cross ground he has not seen (costly); otherwise only floor he knows.", false)],
            (b, a, ct) => b.RoomGoToCommand(a.Number("xMm"), a.Number("yMm"), a.OptionalNumber("headingDeg"), a.Flag("allowUnknown"), ct)),
        new("relocalize", "Find where he is in his room: a slow look-around at two head angles, matching what he sees against his remembered views and the charger, until he is localized. A full look takes about 40 s; give maxSeconds 45 or more. Use when get-room-map says lost or uncertain before a long trip. Requires C2:room-frame. Success: completed (localized, or from lost at least placed). Failure: failed with why and how many views he took.",
            [Integer("maxSeconds", "Time limit. A full look is 16 views (8 headings at each of two head angles) and takes about 40 s, plus up to two short steps toward a charger he saw; a shorter limit stops partway round.", 10, 120, 60)],
            (b, a, ct) => b.RoomRelocalizeCommand(a.Int("maxSeconds"), ct)),
        new("explore-room", "Grow his room map: repeatedly drive a short way past the nearest edge of unknown ground (or an area not seen for a while), guarded by his cliff sensors and bump detection, and look around. Unsure is fine: what he sees corrects him as he goes. Lost, he does not spin: he drives short legs over open floor (35 cm, turning between them) and looks after each, mapping as he goes; the new views join his room when he recognises a place (report: lostLegs, lostDistanceMm, rejoined). Requires C2:room-frame and a room. Success: completed with the spots visited. Failure: failed with the stop reason. Cancel to stop early.",
            [Integer("maxSeconds", "Time limit.", 10, 300, 60)],
            (b, a, ct) => b.RoomExploreCommand(a.Int("maxSeconds"), ct)),
        new("label-room-place", "Name the spot where he is now in his room map (he must be localized), or forget a name. Requires C2:room-frame. Success: completed. Failure: failed with why.",
            [Text("name", "Place name.", 64), Text("action", "label or forget.", choices: ["label", "forget"]) with { Optional = true }],
            (b, a, ct) => b.RoomPlaceCommand(a.OptionalText("action") ?? "label", a.Text("name"), ct)),
        new("go-to-room-place", "Drive to a named place in his room map (see get-room-map places). Requires C2:room-frame. Success: completed and arrived. Failure: failed with why, distance and final pose.",
            [Text("name", "Place name.", 64)],
            (b, a, ct) => b.RoomGoToPlaceCommand(a.Text("name"), ct)),
        new("go-home", "Use when neither you nor Cozmo can see the charger and a remembered location may help. Not for a charger visible to you but unregistered; steer closer first. Drives on the room map to the staging spot in front of the charger, looks, and docks from the marker with the native mount; any failure goes back to the staging spot, up to 3 tries. Requires C2:go-home. Success: charger contacts. Failure: report.outcome (lost, not-seen, cliff, aborted, tries-used), report.tries and report.facts (camera, light, lift, head, position).", [],
            (b, _, ct) => b.GoHome(ct)),
        new("mount-charger", "Use when the charger is registered and reachable. Not for a distant unregistered charger; steer closer first. Do not retry more than once without repositioning him. Drive to a located charger world ID and mount it. Line up square: the recorded final check used about 7.5 degrees yaw-error tolerance and 21 mm Y-offset tolerance; geometry-dependent live bounds appear in why when captured. Success: check fresh isOnCharger/isCharging. A confirmed C2 mount can preserve a failed native engineResult when later F0 contacts verify docking. Failure: native failure, not-admitted or owner-retired; read why and during. See cozmo-guide for sources and axes.",
            [Integer("chargerId", "Engine world ID of the located charger.", 0, int.MaxValue)],
            (b, a, ct) => b.MountWithReport(a.UInt("chargerId"), ct)),
        new("search-for-face", "Use when neither of you sees a face. Not for a person visible to you but unregistered; steer closer first. Find a fresh face in the current origin. Success: confirmed with the observed faceId. Failure: detail gives the native scan or observation failure.", [],
            (b, _, ct) => b.FaceRequest(FaceRequestKind.Search, ct)),
        new("come-here", "Use when a face is registered or needs a native search. Not for a visible but unregistered person; steer closer first. Find a fresh face and request native DriveToFace. Success: submitted means the approach was requested. Watch behavior and action events. Failure: detail explains search or admission failure.", [],
            (b, _, ct) => b.FaceRequest(FaceRequestKind.ComeHere, ct)),
        new("face-directed-response", "Find a fresh face, turn toward it and play the shipped all-good response. Success: completed with engineResult=0. Failure: detail identifies the search, turn or animation outcome.", [],
            (b, _, ct) => b.FaceRequest(FaceRequestKind.Respond, ct)),
        new("teach-face", "Enroll a face under a name. Success: faceOperation.outcome=enrolled with native engineResult=0, faceId and name. Failure: failed with the native reason, not-admitted or no-report; inspect detail, why and during. A failure can leave a partial named record. Fresh sightings arrive separately.",
            [Text("name", "Enrollment name, at most 255 UTF-8 bytes.", 255),
             Integer("saveId", "Album ID to update, or zero for enrollment.", 0, int.MaxValue, 0)],
            (b, a, ct) => b.TeachFace(a.Text("name"), a.Int("saveId"), ct)),
        new("enroll-face", "Alias of teach-face. Success: faceOperation.outcome=enrolled with engineResult=0, faceId and name. Failure: failed with the native reason, not-admitted or no-report; inspect detail, why and during. A failure can leave a partial named record. Fresh sightings arrive separately.",
            [Text("name", "Enrollment name, at most 255 UTF-8 bytes.", 255),
             Integer("saveId", "Album ID to update, or zero for enrollment.", 0, int.MaxValue, 0)],
            (b, a, ct) => b.TeachFace(a.Text("name"), a.Int("saveId"), ct)),
        new("rename-face", "Rename an enrolled ID using its old and new name. Success: confirmed with faceOperation.outcome=renamed and ID/name. Failure: not-admitted, no-report or an error; inspect why and during. Confirmation does not wait for NV persistence or spoken-response completion.",
            [EnrolledFaceId, Text("oldName", "Existing name, at most 255 UTF-8 bytes.", 255, allowEmpty: true),
             Text("newName", "New name, at most 255 UTF-8 bytes.", 255, allowEmpty: true)],
            (b, a, ct) => b.RenameFace(a.Int("faceId"), a.Text("oldName"), a.Text("newName"), ct)),
        new("erase-face", "Erase face enrollment by ID. Success: confirmed with faceOperation.outcome=erased and lastKnownName; the native report name is empty. Failure: not-admitted, no-report or an error; inspect why and during. Confirmation does not wait for NV persistence; continued sightings can register an unnamed guest using the same ID.", [EnrolledFaceId],
            (b, a, ct) => b.EraseFace(a.Int("faceId"), ct)),
        new("set_camera_color", "Set the robot's camera colour flag on its existing stream. Success: confirmed reports the requested setting; use the encoding and isColor on a subsequent get_camera_image to see which format the robot sent. Failure: not-admitted when the robot is unavailable.",
            [Boolean("enabled", "True requests colour frames, false requests greyscale.")],
            (b, a, ct) => b.SetCameraColor(a.Flag("enabled"), ct)),
        new("camera-settings", "Set his camera's exposure and gain by hand, or hand them back to auto-exposure. Auto-exposure normally runs all the time; in a dim room it sits at its longest exposure and highest gain. Hand-set values stay until auto is turned back on; get_camera_image's camera field shows which is in force. Measured on this robot (2026-12-19): brightness follows exposure (5/20/60 ms gave 10/30/87 on one view), while gain from 1 to 3.98 made no visible difference. Omit both values (or set auto true) to return to auto-exposure. Success: confirmed reports what was sent, the limits the robot gave, and whether auto-exposure is on. Failure: not-admitted when the robot is unavailable or a value is outside the robot's limits.",
            [Number("exposureMs", "Exposure in milliseconds, within the robot's limits (about 1 to 67).") with { Optional = true }, Number("gain", "Gain, within the robot's limits (about 0.1 to 4).") with { Optional = true }, Boolean("auto", "True hands control back to auto-exposure.") with { Optional = true }],
            (b, a, ct) => b.CameraSettingsCommand(a.OptionalNumber("exposureMs"), a.OptionalNumber("gain"), a.OptionalFlag("auto") == true, ct)),
        new("set-headlight", "Turn the infrared headlight beside the camera on or off (invisible to people; lights the scene for the camera in the dark). While it is on he has not registered marker symbols (his charger, cubes) in robot sessions: charger sightings stop and docking fails, so turn it off before looking for markers or docking. Success: confirmed reports the requested setting; the robot does not report the light's state. Failure: not-admitted when the robot is unavailable.",
            [Boolean("enabled", "True turns the headlight on, false turns it off.")],
            (b, a, ct) => b.SetHeadlight(a.Flag("enabled"), ct)),
        new("set-backpack-lights", "Set selected backpack LEDs. Other LEDs retain this client's last requested values. Success: submitted reports the pattern sent to the engine's light layer, where normal animation and charging priorities apply. Failure: invalid arguments or robot unavailable.",
            [Integer("ledMask", "Sum the selected LED bits: 1 left, 2 front, 4 middle, 8 back, 16 right.", 1, 31, 31), ..LightPatternArguments],
            (b, a, ct) => b.SetGameLights(a, ct, null)),
        new("set-cube-lights", "Set selected LEDs on a connected cube. Other LEDs retain this client's last requested values. Success: submitted reports the pattern queued for the robot. Freeplay may replace the output on its next update. Failure: invalid arguments, robot unavailable, or cube disconnected.",
            [WorldObjectId, Integer("ledMask", "Sum the selected cube LED bits: 1, 2, 4, 8 in wire order.", 1, 15, 15), ..LightPatternArguments],
            (b, a, ct) => b.SetGameLights(a, ct, a.UInt("objectId"))),
        new("connect", "Request a connection after scheduled charger sleep (C2:link-reconnect). Success: submitted; wait for reconnected. Failure: not-admitted if recovery is unavailable or already connecting.", NoArguments,
            (b, _, ct) => Task.FromResult(b.RequestSleepReconnect?.Invoke() == true ? CommandResult.Posted() :
                CommandResult.Action(false, null, "No sleeping connection available", false))),
        new("lock-reactions", "Disable selected engine reaction triggers under a named lock. Success: confirmed shows the active locks. Failure: invalid arguments or not-admitted when the robot is unavailable.",
            [Text("id", "Lock ID to pass to unlock-reactions.", 255), Argument.ReactionSelection(Enum.GetNames<ReactionTrigger>())],
            (b, a, ct) => b.ChangeReactionLock(a.Text("id"), a.Value("triggers"), ct)),
        new("unlock-reactions", "Remove one named engine reaction lock. Success: confirmed shows the active locks. Failure: invalid arguments or not-admitted when the robot is unavailable.",
            [Text("id", "Lock ID to remove.", 255)], (b, a, ct) => b.ChangeReactionLock(a.Text("id"), null, ct)),
        new("cancel-action", "Cancel one of your current or queued engine actions by actionTag from get_state.activeActions. Success: submitted means the engine received the cancel. Read action-completed events or the original action result for native completion. Failure: not-admitted if the robot is unavailable or the action has ended or belongs to another caller.", [Integer("actionTag", "Your engine action tag.", 1, uint.MaxValue)],
            (b, a, ct) => b.CancelAction(a.UInt("actionTag"), ct)),
        new("request-behavior", "Ask the native Selection activity to run one shipped behavior by its case-sensitive BehaviorID, including VC_SearchForFace, VC_ComeHere, VC_HowAreYouDoing_* and Hiking_LookInPlace360. Success: submitted means the native request was received, not that the behavior ran; watch behavior-changed events; behavior-request-not-runnable reports the native readiness reason when blocked. Freeplay resumes after the native run count is spent if it was enabled. Failure: not-admitted for unbuilt, excluded or unavailable owners; native readiness and reactions may delay or preempt the run.",
            [Text("behavior", "Shipped behavior ID.", choices: Enum.GetNames<BehaviorID>().Where(IsRequestableBehavior).ToArray())],
            (b, a, ct) => b.RequestBehavior(a.Text("behavior"), null, ct)),
        new("emotion-event", "Fire one exact shipped mood event. Names: " + string.Join(", ",MoodModel.ShippedEventNames) + ". Success: confirmed reports the native mood state after dispatch. Failure: unknown name, disabled extension, or unavailable native owner.",
            [Text("name","Case-sensitive event name from shipped emotionevents.",80)],
            (b,a,ct)=>b.EmotionEvent(a.Text("name"),ct)),
        new("request-activity", "Request an ordinary Freeplay activity: PutDownDispatch, Socialize, Singing, PlayAlone, Hiking, NothingToDo. Optional durationS sets the requested activity ceiling, subject to native minimum. Success: submitted means accepted for the native picker, not physical completion. Failure: native cooldown, readiness, competing activity or unavailable owner.",
            [Text("name","Exact shipped activity name.",80), Number("durationS","Optional positive duration, up to 300 s; native minimum applies.") with { Optional=true,Minimum=0 }],
            (b,a,ct)=>b.RequestActivity(a.Text("name"),a.OptionalNumber("durationS"),ct)),
        new("request-spark", "Ask for a shipped Spark activity by its exact UnlockId name, or Count to cancel. Success: submitted means the native hard request was stored and Freeplay chooses the Spark normally. Failure: not-admitted for an unknown name, unavailable owner or active command bracket; engine gates still determine execution.",
            [Text("spark", "Shipped Spark UnlockId, e.g. RollCube or Workout; Count cancels.", 80)],
            (b, a, ct) => b.RequestSpark(a.Text("spark"), ct)),
        new("play-arbitrary-anim", "Supply one shipped animation trigger to the configured PlayArbitraryAnim behavior and request one native run. Success: submitted means the Selection request was received; observe behavior and action events. Failure: not-admitted when the retained owner or resources are unavailable or the behavior already runs.",
            [Text("trigger", "Case-sensitive animation trigger.", choices: Enum.GetNames<AnimationTrigger>())],
            (b, a, ct) => b.RequestBehavior("PlayArbitraryAnim", Enum.Parse<AnimationTrigger>(a.Text("trigger")), ct)),
        new("freeplay", "Enable or disable Freeplay. Success: submitted means the app activity input was handled. The reply includes the requested setting and the observed Freeplay state. Failure: not-admitted when the robot is not ready, or an error; inspect why. There is no native action result for this setting.", [Boolean("enabled", "True enables Freeplay.")],
            (b, a, ct) => b.SetFreeplay(a.Flag("enabled"), ct)),
        new("wake", "Wake Cozmo from the going-to-sleep state on the charger, as the app's sleep-dialog Cancel button did: cancels the idle timeout, removes the pause lock and resumes the requested Freeplay setting. With Freeplay enabled, Cozmo can then drive off the charger. Success: submitted, confirmed later by the sleep-cancelled event. Failure: no-sleep-pending when no going-to-sleep notice is pending, or not-admitted when the robot is not ready.", [],
            (b, a, ct) => b.Wake(ct)),
        new("set_needs_mode", "Choose full needs (refill/pause) or real native needs. Success: confirmed returns keepFull/loaded/applied/paused and levels; applied shows whether the input reached loaded needs. Failure: an error result; inspect why. This setting has no native action result.",
            [Text("mode", "Needs mode.", choices: ["full", "real"])],
            (b, a, ct) => b.SetNeedsMode(a.Text("mode"), ct)),
        new("set_needs", "Set repair/energy/play through the engine force-levels message, after selecting real mode. Success: confirmed returns native clamped levels and needs status. Failure: not-admitted or an error when full mode is selected or stored needs are not loaded; inspect detail and why. There is no native action result.",
            [new("repair", "number", "Repair level, natively clamped.", 0, 1),
             new("energy", "number", "Energy level, natively clamped.", 0, 1),
             new("play", "number", "Play level, natively clamped.", 0, 1)],
            (b, a, ct) => b.SetNeeds(a.Number("repair"), a.Number("energy"), a.Number("play"), ct)),
    ];

    private static readonly BridgeCommand[] PublishedCommands = Commands.Select(AddAdmissionWaitParameter)
        .Select(command => command with
        {
            Parameters = [..command.Parameters, Text("duringDetail", "Compact sightings or bounded detailed events (full payloads; repeated sightings grouped by object, with omissions counted). Use read_events for the raw feed.",
                choices: ["compact", "full"]) with { Default = JsonSerializer.SerializeToElement("compact") }],
        }).ToArray();
    private static readonly FrozenDictionary<string, BridgeCommand> ByName =
        PublishedCommands.ToFrozenDictionary(c => c.Name, StringComparer.Ordinal);
    private static readonly JsonElement Catalogue = JsonSerializer.SerializeToElement(PublishedCommands.Select(c => c.Describe()), Json);

    /// <summary>The supported command names and the JSON Schema for each arguments object.</summary>
    public JsonElement GetCommandCatalogue() => Catalogue;

    /// <summary>Invokes an existing Cozmo command and returns its result as JSON.</summary>
    public Task<JsonElement> ExecuteAsync(string command, JsonElement arguments, CancellationToken cancellationToken = default) =>
        ExecuteAsync(command, arguments, null, cancellationToken);

    internal async Task<JsonElement> ExecuteAsync(string command, JsonElement arguments, ReplyReceipt? receipt, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (command is null || !ByName.TryGetValue(command, out var entry))
            return Error("unknown-command", $"Unknown command '{command}'.");
        BridgeArguments parsed;
        try { parsed = entry.Parse(arguments); }
        catch (ArgumentException error) { return Error("invalid-arguments", error.Message); }
        catch (InvalidOperationException error) when (error is not ObjectDisposedException)
        {
            return Error("invalid-arguments", error.Message);
        }

        long callStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var confirmationTarget = CaptureConfirmationTarget(command, parsed);
        var intent = BeginIntent(command, parsed);
        long startCursor = intent.Cursor;
        object? previousCaller = ActionRunner.CallerContext.Value;
        ActionRunner.CallerContext.Value = eventCaller;
        var previousReply = ActionRunner.ReplyContext.Value;
        ActionRunner.ReplyContext.Value = receipt;
        try
        {
            using var capture = new ActionWhyCapture(this);
            var operation = ExecuteWithAdmissionWait(entry, parsed, capture, cancellationToken);
            await Task.WhenAny(operation, intent.Closed.Task).ConfigureAwait(false);
            if (!operation.IsCompleted)
            {
                // Loss of evidence closes the receipt. The native owner retains its action.
                // Observe a possible late fault without replaying or cancelling physical work.
                _ = operation.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                string reason = await intent.Closed.Task.ConfigureAwait(false);
                var unknown = new CommandResult("unknown", null, null, null, reason);
                lock (eventGate)
                {
                    var closed = JsonSerializer.SerializeToNode(unknown, Json)!.AsObject();
                    if(Robot.Engine.Options.C2.OutcomeConfirm && ConfirmationCommand(command)) SetConfirmation(command,closed,new("engine result only",null,null,null));
                    closed["outcome"] = DescribeOutcome(intent, unknown, closed);
                    if (!disposed) AttachDuring(closed, startCursor, parsed.Text("duringDetail") == "full", null);
                    var reply=JsonSerializer.SerializeToElement(closed, Json);
                    RecordNarrationOutcome(intent.Session,intent.Owner,command,reply);
                    return reply;
                }
            }
            var (result, admissionWait) = await operation.ConfigureAwait(false);
            if (command is "roll" or "turn-to-cube" or "turn-to-object" && result.OwnedCompletionTag is { } interactionTag)
                await WaitForOwnedCompletion(startCursor, interactionTag).ConfigureAwait(false);
            var response = System.Text.Json.JsonSerializer.SerializeToNode(result, Json)!.AsObject();
            if (admissionWait is not null) response["admissionWait"] = JsonSerializer.SerializeToNode(admissionWait, Json);
            if (command is "freeplay" or "turn-in-place" or "animation")
                response["freeplay"] = JsonSerializer.SerializeToNode(Robot.GetFreeplayObservation(), Json);
            if (command == "freeplay") response["requestedEnabled"] = parsed.Flag("enabled");
            if (command == "animation")
            {
                var details = JsonSerializer.SerializeToElement(result.Report, Json);
                byte? tag = details.ValueKind == JsonValueKind.Object && details.TryGetProperty("playbackTag", out var playbackTag) &&
                    playbackTag.ValueKind == JsonValueKind.Number ? playbackTag.GetByte() : null;
                string? name = details.ValueKind == JsonValueKind.Object && details.TryGetProperty("animationName", out var clip) ? clip.GetString() : null;
                var issues = tag is null ? [] : playbackMonitor?.IssuesSince(callStartedAt, tag, name) ?? [];
                response["truncatedByRobot"] = issues.Length != 0;
                response["playbackIssues"] = JsonSerializer.SerializeToNode(issues, Json);
            }
            if (result.Admitted == false || (result.EngineResult is > 0 && result.Status != "confirmed") || result.Status is "owner-retired" or "no-report" ||
                response["truncatedByRobot"]?.GetValue<bool>() == true)
                response["why"] = capture.Describe(result, response["truncatedByRobot"]?.GetValue<bool>() == true);
            if (response.ContainsKey("why") && command is ("go-home" or "mount-charger" or "come-here" or "search-for-face" or "explore"))
                response["help"] = JsonSerializer.SerializeToNode(FailureHelp(command, parsed), Json);
            if (confirmationTarget is not null)
                await AttachConfirmation(command, confirmationTarget, result, response, cancellationToken).ConfigureAwait(false);
            else if(Robot.Engine.Options.C2.OutcomeConfirm && ConfirmationCommand(command)) SetConfirmation(command,response,new("engine result only",null,null,null));
            var poseAfter = OutcomePose(command);
            lock (eventGate)
            {
                response["outcome"] = DescribeOutcome(intent, result, response, poseAfter: poseAfter);
                if (!disposed) AttachDuring(response, startCursor, parsed.Text("duringDetail") == "full", result.OwnedCompletionTag);
                var reply=JsonSerializer.SerializeToElement(response, Json);
                RecordRecoveryCandidate(intent,result,reply,poseAfter);
                RecordNarrationOutcome(intent.Session,intent.Owner,command,reply);
                return reply;
            }
        }
        catch (InvalidOperationException error) when (error.Message.StartsWith("MISSING:", StringComparison.Ordinal))
        {
            return Error("unavailable", error.Message);
        }
        finally
        {
            lock (eventGate) pendingIntents.Remove(intent);
            activeIntent.Value = null;
            ActionRunner.CallerContext.Value = previousCaller;
            ActionRunner.ReplyContext.Value = previousReply;
        }
    }

    private static JsonElement Error(string code, string message) =>
        JsonSerializer.SerializeToElement(new { error = new { code, message } }, Json);

    private Task<CommandResult> SetNeedsMode(string mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(CommandResult.Confirmed(Robot.Engine.SetNeedsMode(mode == "full")));
    }

    private Task<CommandResult> SetNeeds(float repair, float energy, float play, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return Task.FromResult(CommandResult.Confirmed(Robot.Engine.SetNeedsLevels(repair, energy, play))); }
        catch (InvalidOperationException error)
        { return Task.FromResult(new CommandResult("not-admitted", false, null, null, error.Message)); }
    }

    private static async Task<CommandResult> FromAction<T>(Task<T> task)
    {
        return (await task.ConfigureAwait(false)) switch
        {
            AiHeadActionResult r => CommandResult.Action(r.Admitted, r.EngineResult, r.Detail, r.OwnerRetired, r.CarryView),
            AiLiftActionResult r => CommandResult.Action(r.Admitted, r.EngineResult, r.Detail, r.OwnerRetired),
            AiDriveActionResult r => CommandResult.Action(r.Admitted, r.EngineResult, r.Detail, r.OwnerRetired),
            AiTurnActionResult r => CommandResult.Action(r.Admitted, r.EngineResult, r.Detail, r.OwnerRetired,
                new { r.RelocalizationCount }),
            AiTurnToFaceActionResult r => CommandResult.Action(r.Admitted, r.EngineResult, r.Detail, r.OwnerRetired,
                new { r.FacePoseAvailable, r.FaceId, r.RequestedFaceId, r.EndReason, r.CallerCancellationRequested }),
            AiTurnToObjectActionResult r => CommandResult.Action(r.Admitted, r.EngineResult, r.Detail, r.OwnerRetired)
                with { OwnedCompletionTag = r.PublishedCompletionTag },
            AiTrackFaceActionResult r => CommandResult.Action(r.Admitted, r.EngineResult, r.Detail, r.OwnerRetired, new { r.FaceId, r.RequestedFaceId, r.EndReason, r.CallerCancellationRequested }),
            AiAnimationActionResult r => CommandResult.Action(r.Admitted, r.EngineResult, r.Detail, r.OwnerRetired, new { r.AnimationName, r.PlaybackTag }),
            AiPickupActionResult r => CommandResult.Action(r.Admitted, r.EngineResult, r.Detail, r.OwnerRetired)
                with { OwnedCompletionTag = r.PublishedCompletionTag },
            _ => throw new InvalidOperationException("Unexpected result from a Cozmo command."),
        };
    }
}
