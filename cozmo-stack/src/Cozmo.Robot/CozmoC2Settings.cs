using Cozmo.Robot.Behavior;
using Cozmo.Protocol;

namespace Cozmo.Robot;

/// <summary>Operator-approved extensions beyond the original engine. Native conformance callers
/// default to Baseline; the MCP executable opts into McpDefaults unless --baseline is supplied.</summary>
public sealed record CozmoC2Settings
{
    public const string TiltStopName = "C2:tilt-stop";
    public bool TiltStop { get; init; }
    public const string CliffHoldStillName = "C2:cliff-hold-still";
    public const string ChargerMemoryName = "C2:charger-memory";
    public const string ChargerDockName = "C2:charger-dock";
    public const string ChargerFlatName = "C2:charger-flat";
    public bool ChargerFlat { get; init; }
    public const string ChargerLocalizeName = "C2:charger-localize";
    /// <summary>Room frame above the engine's origins (operator plan, 2026-12-13). Observes only; sends nothing to the robot.</summary>
    public const string RoomFrameName = "C2:room-frame";
    public bool RoomFrame { get; init; }
    public const string HeadingScaleName = "C2:heading-scale";
    public bool HeadingScale { get; init; }
    public bool ChargerLocalize { get; init; }
    public const string ChargerAwakeName = "C2:charger-awake";
    public bool ChargerAwake { get; init; }
    public const string ActivityRequestName = "C2:activity-request";
    public bool ActivityRequest { get; init; }
    public const string TemperamentName = "C2:temperament";
    public bool Temperament { get; init; }
    /// <summary>C2:keep-lift (our design; no engine counterpart): animations play without their lift moves, so the lift stays
    /// where it was put. For a light worn on the lift: on 2026-12-23 every bump played anim_reacttocliff_huh_01, which ends with
    /// the lift at the bottom, as do the frustration and many explore animations; his light then stuck out in front, lit his
    /// own camera and met the next obstacle first.</summary>
    public const string KeepLiftName = "C2:keep-lift";
    public bool KeepLift { get; init; }
    public const string MarkerGrayName = "C2:marker-gray";
    public bool MarkerGray { get; init; }
    public const string ExposureMarkersName = "C2:exposure-markers";
    public bool ExposureMarkers { get; init; }
    /// <summary>
    /// C2:marker-plain-retry (our design; no engine counterpart). The engine runs marker detection on the CLAHE image
    /// whenever a frame is dark (DetectMarkersWithCLAHE 0x006B47A8..0x006B47B4, dark test 0x006B451A..0x006B457E). In a
    /// dim room at maximum exposure, CLAHE turns the marker's white margin dark and the quad stage loses the marker
    /// (2026-12-09 robot session). When the CLAHE pass finds no marker, this also runs the detector on the plain frame.
    /// </summary>
    public const string MarkerPlainRetryName = "C2:marker-plain-retry";
    public bool MarkerPlainRetry { get; init; }
    /// <summary>While a native dock runs, a processed frame with no marker still gets the engine's own docking error signal
    /// (UpdateDockingErrorSignal 0x0063BE80: stored dock marker pose relative to the robot's pose history), for at most
    /// 1000 ms after the last frame that saw a marker. Vector's docking controller keeps approaching for 1000 ms without a
    /// correction (research 2026-12-07); Cozmo's firmware gives up after 505 ms. The engine sends only on frames with
    /// markers (0x00654D60). Robot session 2026-12-09: the marker went undetected close in, in dim light, and every
    /// line-up ended with TooLongWithoutErrorSignal.</summary>
    public const string DockGapBridgeName = "C2:dock-gap-bridge";
    public bool DockGapBridge { get; init; }
    /// <summary>Operator decision 2026-12-09 ("why are we caring if he tips when docking? that shouldn't even matter"): during
    /// a C2 charger-dock reverse, the engine's pitch stop (BackupOntoChargerAction::CheckIfDone 0x0054E7C2..0x0054E7DE,
    /// below -15 deg gives 0x0400000A) is not applied; the contacts-first success, the drive distance and the timeout stay.
    /// On the operator's charger the ramp crest read -15.0 to -16.0 deg in 7 of 15 reverses that day.</summary>
    public const string DockIgnorePitchName = "C2:dock-ignore-pitch";
    public bool DockIgnorePitch { get; init; }
    /// <summary>Docking plan revision F1 (2026-12-21, docs/docking-plan-revision-2026-12-20.md): the back-on is one continuous
    /// reverse with a 240 mm budget (the engine's 120 mm main plus the extended back-on), ending on the contacts. A reverse
    /// that ends without contacts ends the attempt where he stands: no extended back-on, no seat wiggles, no forward
    /// recovery off the ramp; the caller goes back to the staging spot by the normal route. The reverse stops when his tilt
    /// from where it began passes -25 deg (rearing). N4 over 66 recorded attempts: no 120 mm main back-on closed the
    /// contacts; every seat came from a follow-up, and four attempts on the ramp were driven forward off it.</summary>
    public const string DockBackUntilContactName = "C2:dock-back-until-contact";
    public bool DockBackUntilContact { get; init; }
    /// <summary>Under C2:charger-flat, choose the IPPE branch nearest a multi-view consensus yaw instead of the frame's
    /// lower-RMS branch (C2ChargerBranchConsensus, 2026-12-09; our design). Robot session 2026-12-09: against the seated
    /// heading the consensus was 3.6..5.6 deg off (mean 4.6) and the last lower-RMS frame 2.4, but every multi-frame
    /// estimate was about 4.5 off, so part of that gap is heading drift between line-up and seat; with the consensus
    /// off, the per-frame yaw jittered and the C2 axis check refused the turn three times in a row. On at MCP startup
    /// (as before this switch existed), off in baseline; --c2-off charger-consensus for the per-frame branch.</summary>
    /// <summary>Scale only the charger dock's blind turn (ConfigureTurnAndMount 0x0054E458, atan2f 0x0054E536) by the
    /// robot's saved heading-scale factor (calibrate-heading; physical turn / gyro turn), so the commanded gyro turn lands on
    /// the engine's physical dock heading. Our design: the engine trusts the gyro here. Unlike C2:heading-scale it rewrites no
    /// pose, so no camera frame is dropped. Robot session 2026-12-09: factor 1.0278 measured, about 5 deg on the 180 deg dock
    /// turn; with C2:heading-scale's re-posing the dock lost its charger sightings (OriginMismatch) and failed.</summary>
    /// <summary>Refuse the charger dock's blind turn when the robot's bearing from the dock point is more than 7.5 deg off the
    /// charger's axis (the native pre-action angle tolerance, 0x3E060A92, applied to a position bearing). Our design, added
    /// 2026-11-30 inside C2:charger-dock; neither Cozmo's ConfigureTurnAndMount (0x0054E458) nor Vector's
    /// TurnToAlignWithCharger has such a check: both turn toward the dock point and reverse. Robot session 2026-12-09: most
    /// refusals were at 7.8..9.5 deg after a firmware align that ended within about 6 mm and 2 deg of the marker, so it is
    /// split out and off at MCP startup until a robot run shows it helps. The reach check (dock point beyond the reverse
    /// distance) stays with C2:charger-dock.</summary>
    public const string DockAxisCheckName = "C2:dock-axis-check";
    /// <summary>Inside the engine's own pre-dock box (CubePreActionPoses.DistanceThresholdMm at the C2 drive tolerance), turn in
    /// place to the pre-dock heading before the C2 drive-to and instead of the restore-view path. Vector's design (a turn in
    /// place lines up with the charger, TurnToAlignWithChargerAction); the box test is the engine's. Robot session 2026-12-09:
    /// the native planner reached a heading-only correction by a loop of 346..392 deg, which the gyro's 2.78% under-read turned
    /// into about 10 deg of heading error at the charger. Off at MCP startup and in baseline.</summary>
    public const string DockNearTurnName = "C2:dock-near-turn";
    public bool DockNearTurn { get; init; }
    /// <summary>C2:dock-square-up (robot session 2026-12-16): close in front of the charger with a fresh sighting, still-look
    /// moves do the approach instead of the planned drive to the viewing pose. Off in baseline.</summary>
    public const string DockSquareUpName = "C2:dock-square-up";
    public bool DockSquareUp { get; init; }
    /// <summary>C2:rewind-recent (robot trials 2026-12-16): an unexpected-movement rewind goes back only to the last state
    /// where his wheels and gyro agreed, not to the first mismatch of a count that never decayed. Stock B8 neither adds nor
    /// takes away on an agreeing straight-driving state, so one stray mismatch kept its start time: on the floor the rewind
    /// threw away 19 cm of real driving (1.95 s) in each of three trials, and he was lost from there. Off in baseline.</summary>
    public const string RewindRecentName = "C2:rewind-recent";
    public bool RewindRecent { get; init; }
    public bool DockAxisCheck { get; init; }
    public const string DockTurnScaleName = "C2:dock-turn-scale";
    public bool DockTurnScale { get; init; }
    public const string ChargerConsensusName = "C2:charger-consensus";
    public bool ChargerConsensus { get; init; }
    public const string EnergyBatteryName = "C2:energy-battery";
    public bool EnergyBattery { get; init; }
    public bool CliffHoldStill { get; init; }
    public const string CliffTipoverName = "C2:cliff-tipover";
    public bool CliffTipover { get; init; }
    public bool ChargerMemory { get; init; }
    public const string ChargerDriveOffName = "C2:charger-drive-off";
    public const string SlopePutdownName = "C2:slope-putdown";
    public const string PersonFollowName = "C2:person-follow";
    public const string MapFreshOriginName = "C2:map-fresh-origin";
    public bool MapFreshOrigin { get; init; }
    public const string MapReanchorName = "C2:map-reanchor";
    public const string ObstacleMemoryName = "C2:map-obstacle-memory";
    public const string MapPlacesName = "C2:map-places";
    public bool MapPlaces { get; init; }
    public const string CrossObstacleName = "C2:cross-obstacle";
    public bool CrossObstacle { get; init; }
    public const string WorldFactsName = "C2:world-facts";
    public bool WorldFacts { get; init; }
    public const string QuietStateName = "C2:quiet-state";
    public bool QuietState { get; init; }
    public const string SurfaceBoundaryName = "C2:surface-boundary";
    public bool SurfaceBoundary { get; init; }
    public const string OutcomeConfirmName = "C2:outcome-confirm";
    public bool OutcomeConfirm { get; init; }
    public const string MarkGoneName = "C2:mark-gone";
    public bool MarkGone { get; init; }
    public const string CustomObjectsName = "C2:custom-objects";
    public bool CustomObjects { get; init; }
    /// <summary>A unique marker custom object (the light) localizes him and rejoins an old map, as a cube does (2026-12-10).</summary>
    public const string CustomLocalizeName = "C2:custom-localize";
    public bool CustomLocalize { get; init; }
    public const string CustomPickupName = "C2:custom-pickup";
    public bool CustomPickup { get; init; }
    public const string MapSaveName = "C2:map-save";
    public const string GoHomeName = "C2:go-home";
    public const string LinkReconnectName = "C2:link-reconnect";
    public bool LinkReconnect { get; init; }
    public const string FaceRequestsName = "C2:face-requests";
    public bool FaceRequests { get; init; }
    public const string MapExploreName = "C2:map-explore";
    public bool MapExplore { get; init; }
    /// <summary>
    /// EXPLORE-STOCK-1 (operator 2026-12-08): the explore tool runs Cozmo's own Hiking activity (shipped
    /// activities/freeplay/hiking.json: LookInPlaceMemoryMap, VisitInterestingEdge and the rest) for the requested
    /// time and reports what he did. It issues no motion of its own and changes no engine behaviour. Replaces the
    /// retired C2:map-explore frontier legs, which are used only if that switch is turned on.
    /// </summary>
    public const string ExploreHikingName = "C2:explore-hiking";
    public bool ExploreHiking { get; init; }
    /// <summary>
    /// The explore tool roams the way Vector's BehaviorExploring does (goals sampled within 0.5 m, preferring
    /// unknown ground, 120 mm/s, remembered cliffs and seen edges rejected, within 2 m of the charger), with
    /// Cozmo's forward-drive ray on each goal. Operator 2026-12-10: stock Hiking only circled nearby edges.
    /// Takes precedence over C2:explore-hiking when both are on.
    /// </summary>
    public const string ExploreRoamName = "C2:explore-roam";
    public bool ExploreRoam { get; init; }
    /// <summary>
    /// Learn a desk edge from one cliff hit and keep paths off it (operator 2026-12-10: "shouldn't he learn where the
    /// edge is, and then avoid it?"). Each stock cliff insert also marks Vector's edge strip, 200 mm each side along
    /// the edge and 20 mm deep (victor mapComponent.cpp kEdgeLineLengthToInsert_mm, kVisionCliffPadding_mm; the edge
    /// direction here is the stop heading, without Vector's camera refinement), and the planner treats remembered cliff
    /// cells as hard obstacles. Cozmo's stock planner avoids only cubes (0x004FDF18).
    /// </summary>
    public const string CliffEdgeName = "C2:cliff-edge";
    public bool CliffEdge { get; init; }
    /// <summary>
    /// Edges his camera has seen are walls for every planned path (operator 2026-12-10: "shouldn't he know or see the
    /// edge there?"; explore drove off a seen desk edge twice that day). Our design: InterestingEdge and
    /// NotInterestingEdge map cells become hard planner obstacles, except cells under his current footprint so he can
    /// always drive away. Cozmo's stock planner avoids only cubes (0x004FDF18).
    /// </summary>
    public const string EdgeWallsName = "C2:edge-walls";
    public bool EdgeWalls { get; init; }
    // C2 host policy, millimetres. Not native engine parameters.
    public float ExploreMinimumLegMm {get;init;}=150;
    public float ExplorePreferredFrontierMm {get;init;}=600;
    public bool GoHome { get; init; }
    public const string MapImageName = "C2:map-image";
    public bool MapImage { get; init; }
    public const string SpeechExpressionName = "C2:speech-expression";
    public bool SpeechExpression { get; init; }
    public const string PetVerificationName = "C2:pet-verification";
    public bool PetVerification { get; init; }
    public const string CarryGuardName = "C2:carry-guard";
    public bool CarryGuard { get; init; }
    public bool MapSave { get; init; }
    public bool ObstacleMemory { get; init; }
    public const string VisitEdgeBackoffName = "C2:visit-edge-backoff";
    public bool VisitEdgeBackoff { get; init; }
    public bool MapReanchor { get; init; }
    public bool PersonFollow { get; init; }
    public bool SlopePutdown { get; init; }
    public bool ChargerDriveOff { get; init; }
    public bool ChargerDock { get; init; }
    public static CozmoC2Settings Baseline { get; } = new();
    public static CozmoC2Settings McpDefaults { get; } = new() { EdgeWalls = true, CliffEdge = true, ExploreRoam = true, ExploreHiking = true, TiltStop = true, CliffHoldStill = true, CliffTipover = true, ChargerMemory = true, ChargerDock = true, ChargerFlat = true, ChargerLocalize = true, HeadingScale = true, ChargerDriveOff = true, SlopePutdown = true, PersonFollow = true, MapReanchor = true, MapFreshOrigin = true, ObstacleMemory = true, MapSave = true, GoHome = true, LinkReconnect = true, FaceRequests = true, MapExplore = true, MapImage = true, SpeechExpression = true, PetVerification = true, CarryGuard = true, VisitEdgeBackoff = true, MapPlaces = true, CustomObjects = true, CustomLocalize = true, CustomPickup = true, MarkGone = true, OutcomeConfirm = true, SurfaceBoundary = true, QuietState = true, WorldFacts = true, CrossObstacle = true, ChargerAwake = true, ActivityRequest = true, Temperament = true, MarkerGray = true, ExposureMarkers = true, MarkerPlainRetry = true, DockGapBridge = true, DockIgnorePitch = true, DockBackUntilContact = true, ChargerConsensus = true, DockTurnScale = true, DockAxisCheck = true, DockNearTurn = true, DockSquareUp = true, EnergyBattery = true, RoomFrame = true, RewindRecent = true };
    /// <summary>
    /// A copy with the named extensions switched off (operator, 2026-12-04: test one extension against the engine path
    /// without turning every other extension off). Names are the logged ones, with or without the "C2:" prefix.
    /// </summary>
    public CozmoC2Settings Without(IEnumerable<string> names) => Set(names, false);
    /// <summary>A copy with the named extensions switched on (cozmo-mcp --c2-on).</summary>
    public CozmoC2Settings With(IEnumerable<string> names) => Set(names, true);

    /// <summary>
    /// Operator reset, 2026-12-07: the motion, map, position and docking extensions made navigation, edges, docking
    /// and localization worse on the robot. The MCP server now starts with them off; each comes back only with
    /// --c2-on, one at a time, done the Cozmo or Vector way. The safety stops, LLM tools and expression stay on.
    /// </summary>
    public static IReadOnlyList<string> StockResetOff { get; } =
    [
        ChargerLocalizeName, HeadingScaleName,
        MapReanchorName, MapFreshOriginName, ObstacleMemoryName, MapSaveName, MapExploreName,
        VisitEdgeBackoffName, SurfaceBoundaryName, CrossObstacleName, SlopePutdownName, EnergyBatteryName,
        MarkerGrayName, ExposureMarkersName,
    ];
    /// <summary>
    /// The docking set brought back at MCP startup (operator, 2026-12-09) after robot runs showed it helps: 2026-12-09
    /// evening, four angled starts on both sides all seated with it, where angled starts had failed before. Each one was
    /// first switched on alone with --c2-on and is still switched off with --c2-off.
    /// </summary>
    public static IReadOnlyList<string> DockingBroughtBack { get; } =
    [
        ChargerDockName, ChargerMemoryName, MarkerPlainRetryName, DockGapBridgeName, DockIgnorePitchName, DockBackUntilContactName,
        ChargerConsensusName, DockTurnScaleName, DockAxisCheckName, DockNearTurnName, DockSquareUpName,
    ];
    /// <summary>What cozmo-mcp runs by default: McpDefaults without StockResetOff.</summary>
    public static CozmoC2Settings McpStartup { get; } = McpDefaults.Without(StockResetOff);

    private CozmoC2Settings Set(IEnumerable<string> names, bool value)
    {
        var known = typeof(CozmoC2Settings).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.EndsWith("Name", StringComparison.Ordinal))
            .ToDictionary(f => (string)f.GetRawConstantValue()!, f => typeof(CozmoC2Settings).GetProperty(f.Name[..^4])!, StringComparer.Ordinal);
        var copy = this with { };
        foreach (var raw in names)
        {
            string name = raw.StartsWith("C2:", StringComparison.Ordinal) ? raw : "C2:" + raw;
            if (!known.TryGetValue(name, out var property))
                throw new ArgumentException($"Unknown C2 extension: {raw}. Known: {string.Join(", ", known.Keys.Order(StringComparer.Ordinal))}.");
            property.SetValue(copy, value);
        }
        return copy;
    }
    public IReadOnlyList<string> ActiveExtensions
    {
        get
        {
            var active = new List<string>();
            if (TiltStop) active.Add(TiltStopName);
            if (CliffHoldStill) active.Add(CliffHoldStillName);
            if (CliffTipover) active.Add(CliffTipoverName);
            if (ChargerMemory) active.Add(ChargerMemoryName);
            if (ChargerDock) active.Add(ChargerDockName);
            if (ChargerFlat) active.Add(ChargerFlatName);
            if (ChargerLocalize) active.Add(ChargerLocalizeName);
            if (RoomFrame) active.Add(RoomFrameName);
            if (HeadingScale) active.Add(HeadingScaleName);
            if (ChargerAwake) active.Add(ChargerAwakeName);
            if (ActivityRequest) active.Add(ActivityRequestName);
            if (Temperament) active.Add(TemperamentName);
            if (KeepLift) active.Add(KeepLiftName);
            if (MarkerGray) active.Add(MarkerGrayName);
            if (ExposureMarkers) active.Add(ExposureMarkersName);
            if (MarkerPlainRetry) active.Add(MarkerPlainRetryName);
            if (DockGapBridge) active.Add(DockGapBridgeName);
            if (DockIgnorePitch) active.Add(DockIgnorePitchName);
            if (DockBackUntilContact) active.Add(DockBackUntilContactName);
            if (DockTurnScale) active.Add(DockTurnScaleName);
            if (DockAxisCheck) active.Add(DockAxisCheckName);
            if (DockNearTurn) active.Add(DockNearTurnName);
            if (DockSquareUp) active.Add(DockSquareUpName);
            if (RewindRecent) active.Add(RewindRecentName);
            if (ChargerConsensus) active.Add(ChargerConsensusName);
            if (EnergyBattery) active.Add(EnergyBatteryName);
            if (ChargerDriveOff) active.Add(ChargerDriveOffName);
            if (SlopePutdown) active.Add(SlopePutdownName);
            if (PersonFollow) active.Add(PersonFollowName);
            if (MapReanchor) active.Add(MapReanchorName);
            if (MapFreshOrigin) active.Add(MapFreshOriginName);
            if (ObstacleMemory) active.Add(ObstacleMemoryName);
            if (VisitEdgeBackoff) active.Add(VisitEdgeBackoffName);
            if (MapSave) active.Add(MapSaveName);
            if (MapPlaces) active.Add(MapPlacesName);
            if (MarkGone) active.Add(MarkGoneName);
            if (OutcomeConfirm) active.Add(OutcomeConfirmName);
            if (SurfaceBoundary) active.Add(SurfaceBoundaryName);
            if (QuietState) active.Add(QuietStateName);
            if (WorldFacts) active.Add(WorldFactsName);
            if (CustomObjects) active.Add(CustomObjectsName);
            if (CustomObjects && CustomPickup) active.Add(CustomPickupName);
            if (CustomObjects && CustomLocalize) active.Add(CustomLocalizeName);
            if (CrossObstacle) active.Add(CrossObstacleName);
            if (GoHome) active.Add(GoHomeName);
            if (LinkReconnect) active.Add(LinkReconnectName);
            if (FaceRequests) active.Add(FaceRequestsName);
            if (MapExplore) active.Add(MapExploreName);
            if (ExploreHiking) active.Add(ExploreHikingName);
            if (ExploreRoam) active.Add(ExploreRoamName);
            if (CliffEdge) active.Add(CliffEdgeName);
            if (EdgeWalls) active.Add(EdgeWallsName);
            if (MapImage) active.Add(MapImageName);
            if (SpeechExpression) active.Add(SpeechExpressionName);
            if (PetVerification) active.Add(PetVerificationName);
            if (CarryGuard) active.Add(CarryGuardName);
            return active;
        }
    }
}

public sealed partial class CozmoEngine
{
    internal Vision.C2RoomMap RoomMap { get; } = new();
    internal Vision.C2SurfaceBoundary SurfaceBoundary { get; } = new();
    internal Vision.C2ChargerMemory C2ChargerMemory { get; } = new();
}

public sealed partial class EngineRobot
{
    // Native origin IDs may be reused after disconnection. A distinct owner epoch
    // prevents presenting a stale remembered pose as current just because its ID matches.
    private static long s_nextC2MapOwnerEpoch;
    internal long C2MapOwnerEpoch { get; } = Interlocked.Increment(ref s_nextC2MapOwnerEpoch);
    // C2 host surface continuity: a native InAir pickup (0x0060DDCE) may
    // transport the robot to another surface. A reconnect starts unknown too.
    private sealed record RoomSurface(Guid Id);
    private RoomSurface _roomSurface = new(Guid.NewGuid());
    internal Guid C2RoomSurfaceId => Volatile.Read(ref _roomSurface).Id;
    internal bool C2RoomPickedUpSinceConnect { get; private set; }
    internal uint? C2RoomSurfaceChangedAt {get;private set;}
    internal uint? C2FreshChargerId {get;set;}
    internal bool C2FreshPickupPending {get;set;}
    internal sealed record FreshMapStatus(DateTimeOffset Since,string Reason,uint Origin);
    internal FreshMapStatus C2FreshMap {get;set;} = new(DateTimeOffset.UtcNow,"connection",0);
    internal void C2RoomPickup()
    {
        if (Engine.Options.C2.MapFreshOrigin) C2FreshPickupPending=true;
        if (Engine.Options.C2.MapFreshOrigin || Engine.Options.C2.MapReanchor || Engine.Options.C2.ObstacleMemory || Engine.Options.C2.SurfaceBoundary)
            { C2RoomPickedUpSinceConnect=true; C2RoomSurfaceChangedAt=StoredState?.Timestamp; Volatile.Write(ref _roomSurface,new RoomSurface(Guid.NewGuid())); }
    }
    // A multi-stage docking command owns the original robot until all its attempts retire.
    internal bool C2DockInFlight;

    // C2:cliff-hold-still is a host safety extension, not native behavior.
    // Keep the latch on the Robot lifetime so a replacement does not inherit it.
    private volatile bool _c2CliffHoldActive;
    private bool _c2CliffDetected, _c2CliffDecisionPending, _c2CliffReactionStarted;
    private long _c2CliffEpisode;
    private bool _c2FrontStopConfirmed;
    // Host policy: a two-second correlation window covers the observed <1 s
    // stop-to-InAir sequence. It never authorizes motion while off treads.
    private const uint C2CliffTipoverWindowMs = 2000;
    private uint? _c2FrontStopAt;
    private bool _c2TipoverAnimationHold;
    internal bool C2FrontStopConfirmed(long episode) => C2Current && episode == _c2CliffEpisode && _c2FrontStopConfirmed;
    internal long C2CliffReactionStarted()
    {
        if (C2Current && _c2CliffHoldActive) _c2CliffReactionStarted = true;
        return _c2CliffEpisode;
    }
    public bool C2CliffHoldActive => _c2CliffHoldActive;

    // Native STOP handler 0x0053542E..80: the same enabled-cliff branch ends the
    // current behavior, cancels actions and raises RobotStopped. Hold before those
    // callbacks can start a new animation. The C0 event supplies the actual flag.
    internal void C2ObserveRobotStopped(CozmoRobot host)
    {
        if (!C2Current) return;
        // The next stop may interrupt an older reaction; its stop callback must
        // not release a hold belonging to this newer episode.
        _c2CliffEpisode++;
        _c2FrontStopAt = null;
        _c2FrontStopConfirmed = false;
        _c2CliffReactionStarted = false;
        _c2CliffDecisionPending = true;
        UpdateCliffHold(host, "RobotStopped while cliff detection enabled");
    }

    // 0x00535548..0x005356E2: accept CliffEvent and update detected-by-event.
    // A clear report during an active cliff reaction does not release until that
    // reaction has made its native retreat/finish decision.
    internal void C2ObserveCliffEvent(CozmoRobot host, byte flags, bool stoppedForCliff)
    {
        if (!C2Current) return;
        bool detected = flags != 0;
        _c2FrontStopConfirmed = stoppedForCliff && flags == 3; // 0x007D292C: FL/FR bits 0/1.
        if (_c2FrontStopConfirmed) _c2FrontStopAt = Engine.Timer.TimeStampMs;
        if (detected && !_c2CliffHoldActive)
        {
            _c2CliffEpisode++;
            _c2CliffReactionStarted = false;
            _c2CliffDecisionPending = true;
            // A direct request could have started this reaction before a cliff report.
            if (BehaviorManagerOwner?.Current is ReactToCliffBehavior reaction)
            {
                _c2CliffReactionStarted = true;
                reaction.AdoptC2CliffEpisode(_c2CliffEpisode);
            }
        }
        _c2CliffDetected = detected;
        if (!detected && !_c2CliffReactionStarted && BehaviorManagerOwner?.Current is not ReactToCliffBehavior)
            _c2CliffDecisionPending = false;
        UpdateCliffHold(host, detected ? "CliffEvent detected" : "CliffEvent undetected");
    }

    // 0x00605318..0x006053A0: native back-up selection. Do not lock the
    // action-arbitration body track: its DriveStraight(-60,100,true) must run.
    // On native stop/quit, the pending reaction has ended without a retreat.
    internal void C2CliffReactionDecision(CozmoRobot host, long episode, string reason)
    {
        if (!C2Current || episode != _c2CliffEpisode) return;
        _c2CliffDecisionPending = false;
        _c2FrontStopConfirmed = false;
        _c2CliffReactionStarted = false;
        UpdateCliffHold(host, reason);
    }

    // 0x0060DDCE admits pickup for InAir with no cliff exception; the fallback
    // animation at 0x00607958..0x00607970 has tracksToLock=0. Preserve pickup
    // admission, but extend the separate body-motion hold through this episode.
    internal void C2ObserveCliffOffTreads(CozmoRobot host, OffTreadsState from, OffTreadsState to)
    {
        if (!C2Current || !Engine.Options.C2.CliffTipover) return;
        if (from == OffTreadsState.OnTreads && to == OffTreadsState.InAir &&
            _c2FrontStopAt is uint at && unchecked(Engine.Timer.TimeStampMs - at) <= C2CliffTipoverWindowMs)
        {
            _c2TipoverAnimationHold = true;
            UpdateCliffHold(host, "front-cliff InAir episode");
            if (C2Current) Engine.EmitStackLog($"{CozmoC2Settings.CliffTipoverName}: InAir after front cliff; suppressing animation body until returned to treads");
        }
        else if (to == OffTreadsState.OnTreads)
        {
            _c2FrontStopAt = null;
            if (!_c2TipoverAnimationHold) return;
            _c2TipoverAnimationHold = false;
            UpdateCliffHold(host, "returned to treads after front-cliff InAir episode");
            if (C2Current) Engine.EmitStackLog($"{CozmoC2Settings.CliffTipoverName}: off-treads body hold ended");
        }
    }

    private bool C2Current => Engine.Options.C2.CliffHoldStill && !Lifetime.Destroying
        && ReferenceEquals(Engine.Robot, this);

    private void UpdateCliffHold(CozmoRobot host, string reason)
    {
        bool hold = _c2CliffDetected || _c2CliffDecisionPending || _c2TipoverAnimationHold;
        if (_c2CliffHoldActive == hold) return;
        _c2CliffHoldActive = hold;
        // 0x0057CA48..7A: body and recorded-heading turn enter the streamer FIFO.
        // Drop only unsent animation motion; do not disturb audio/face/lift/head.
        int discarded = hold ? host.Animations.Scheduler.Stream.DiscardAnimationBodyMotion() : 0;
        // 0x006400D0..0x00640188 / 0x0063FF96: firmware animation track masks.
        // This separate overlay protects motion already streamed to the device,
        // without taking a native action lock that would reject the backup.
        bool sent = host.Motion.SetC2CliffAnimationTrack(this, hold);
        Engine.EmitStackLog($"{CozmoC2Settings.CliffHoldStillName}: {(hold ? "holding" : "released")} animation body; {reason}; discarded {discarded} buffered motion messages; firmware mask {(sent ? "applied or already locked" : "send failed")}");
    }
}
