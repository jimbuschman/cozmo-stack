# C2-DESK-BOUNDARY-1 — persistent charger-relative surface boundary

Driver feedback 2026-12-06; distinct from immediate desk-edge planner fix.
This is an explicitly new host design (AGENTS improvements rule 3).
It does not change firmware cliff thresholds, native map content enums,
reaction behavior, native localization, or the native motion profile.

MCP surface-boundary modes define (also replaces), status and clear.
Define requires stationary on-treads current owner, current origin ID and
3–32 ordered convex boundary points, mm in that origin, and a fresh
current-origin Known charger sighting. Reject concave/self-crossing polygons
rather than expanding them using a convex hull. The explicit outline is the
driver's evidence; it is not a learned claim that the floor is safe.
Current-origin cliff footprints can only trim the supplied polygon: take the
closest footprint vertex to the robot and retain the half-plane containing
the robot, perpendicular to that ray. This is conservative host geometry;
it is not a measured physical edge orientation. An impossible trim or
outline without robot footprint clearance is refused.

Native source data and insertion points:
- Cliff insertion MemoryMap.UpdateRobotPose 0x0067E224..0x0067E486,
  MemoryMap::Insert 0x006817C6..0x006817E0, CliffMapData; C2 memory already
  preserves source footprints. Original source aging 0x006808F4 remains.
- Current-origin charger measurement: native acceptance 0x00621146..
  0x006211DC, after native confirmed observation; confirmer stamp getter
  0x00507824 and current-root pose transform. Re-anchor on actual fresh
  (<=2000ms) Known charger, not a remembered ID or stale pose. Store
  charger-relative vertices to surface-boundaries/<robot-serial>.json
  via atomic replacement in the existing host FilesPath. Serial source
  manufacturer handshake (CozmoEngine.RaiseSerialNumberAcquired).
- Owner epoch and origin plus C2RoomSurfaceId prevent reapplying old
  world coordinates. InAir pickup 0x0060DDCE resets surface continuity.
  A new observation after pickup is required. User must keep the charger
  in the same physical location relative to this desk, or redefine.
  Unanchored is explicitly shown and not applied; native cliff protection
  remains in force. Repeated sightings within the same anchored origin
  do not move the saved surface.
- Native footprint wheel/body quad 0x00514D74, native robot/obstacle
  padding in LatticeEnvironment. Host clearance is the circumscribed
  padded footprint radius; no angle-specific loophole at the desk lip.
- Native go-to-pose 0x0052A128..0x0052A196 and common planner selection
  0x0064ACC4 refuse an off-boundary start or goal (including native drive
  center offset). If a multi-goal set includes an out-of-boundary goal,
  refuse the set rather than re-index its native completion.
- Lattice checks import the immutable current surface snapshot alongside
  obstacle map at 0x004FDF18..0x004FDF8C; hard collision admission
  0x008515F8, primitive sampling 0x0085110C and ApplyAction
  0x00850478..0x0085060C. Interior of convex polygon is a hard
  constraint, no penalty tuning.
- Native short/lattice PathComponent execution gate 0x0064A348..0x0064A426
  (geometry 0x0085BF5C) validates full swept center corridor: all line
  endpoints and mathematical outward extrema of arcs against padded
  halfplanes. Remaining planned route is rechecked during the native
  origin/update dispatch 0x0064980C..0x006498EE; unsafe path uses existing
  Abort/ClearPath 0x0064924A. Direct game/firmware reaction motions are
  not changed. Native cliff reactions remain last line.
- Explore uses host planning ray 0x0068176E / native footprint check
  0x008515F8, skips outside frontiers before ranking. Go-to-object and
  go-home approach reuse QueueAiGotoPoseAsync. get_state adds
  surfaceBoundary only with extension enabled; active means saved,
  anchored means frame is usable, applied requires both.

Tests exercise off-desk goal refusal (no ExecutePath), source-cliff trim,
fresh charger restore across two real simulated native sessions,
post-pickup invalidation, unanchored nonapplication, arc extrema, lattice
hard collision and frontier filtering, and opt-out/baseline. Robot test:
operator defines desk outline using a fixed charger and real cliff points;
confirm outside target refusal and normal internal target travel. Do not
infer safety from this simulated gate or initiate a hardware run here.
