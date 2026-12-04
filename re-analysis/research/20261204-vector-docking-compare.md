# Vector source vs Cozmo: charger docking and heading (2026-12-04, manager)

**Source:** the Anki Vector robot source, `github.com/kercre123/victor` (archived 2025-05-25, branch snowboy). It is a leaked copy of Anki's code, not an official release, and no licence is stated. Operator decision 2026-12-04: use it as a local reading aid only. A shallow clone lives outside the repo (`Downloads/victor-ref/victor`). No code from it is copied into this repo.

**Authority:** 6. Vector is a later robot with later code. Every Cozmo claim below is checked in `libcozmoEngine.so`.

**Question.** In the 2026-12-04 robot runs (`20261204-docking-session-findings.md`), docking failed `DID_NOT_REACH_PREACTION_POSE`: the robot arrived 9.5° and then 14.8° off, against the engine's 7.5° check. This happened with C2:charger-dock off too. The robot's heading under-reads about 3% per turn.

## What Vector does (engine/actions/chargerActions.cpp, driveToActions.cpp, behaviorGoHome.cpp)

1. **DriveToAndMountChargerAction loosens the heading check to 15°.**
   - It calls `SetPreActionPoseAngleTolerance(15°)` on its DriveToObject (DOCKING) step.
   - Its constructor takes a flag that can skip the post-path position check.
   - It inserts a **TurnToAlignWithChargerAction** between the drive and the mount.
2. **TurnToAlignWithChargerAction** turns in place towards a point 50 mm into the charger from its origin. It uses the charger's located pose and the robot's drive-centre pose, at 100°/s with 300°/s² acceleration. While it turns, it requests marker vision at Low frequency.
3. **MountChargerAction retry.** If the turn-and-mount ends with a RETRY-category result and the robot is facing away from the charger (more than 90°), it drives forward 120 mm at 100 mm/s. It then returns NOT_ON_CHARGER_RETRY so the caller can retry.
4. **The GoHome behaviour** has a retry counter for each stage, each read from its config:
   - `driveToRetryCount`
   - `turnToDockRetryCount`
   - `mountChargerRetryCount`

   It also:
   - drives to an observation pose first, with one retry on a planning failure;
   - re-observes the charger after the drive-to (the visual-verify behaviour) and checks that it was seen after the verify started;
   - then runs TurnToAlignWithCharger and the mount, each retried on RETRY-category results.
5. **The firmware IMU filter** (`robot/supervisor/src/imuFilter.cpp`) calibrates only the gyro zero-rate bias. There is no gyro scale correction on Vector either. So the 3% under-read is not something Anki corrected in software.

## What Cozmo 3.4 has (libcozmoEngine.so)

- **`DriveToAndMountChargerAction` ctor (0x0054E7F8..0x0054E89B):**
  - It builds a CompoundActionSequential of a DriveToObjectAction (0x004A9370, type DOCKING) and a MountChargerAction (0x004AB740).
  - It does **not** set a pre-action angle tolerance, and it adds **no** separate align-turn action.
  - The decomp shows no caller (it is reached via the action factory / vtable), so the default DriveToObject tolerance applies. That is the 7.5° check at 0x00559AA2.. in the findings.
- **Inside MountChargerAction:**
  - The symbols `MountChargerAction::ConfigureAlignWithChargerAction`, `ConfigureDriveForRetryAction` and `ConfigureTurnAndMountAction` exist.
  - So does the log key `MountChargerAction.CheckIfDone.PositionForRetry`.
  - So Cozmo already has the align step and the drive-forward retry inside the mount; Vector moved the align step out into its own action.
- **Retries:** the general mechanisms exist: `RetryWrapperAction`, `IActionRunner::RetriesRemain` and the `NumDockingRetries` text. Cozmo has no GoHome behaviour; the app requested the mount through `MountCharger` (G2E). How many retries the app asked for is still open, and is item 4 of the findings.

## Reading

Between Cozmo 3.4 and Vector, Anki made the charger approach more tolerant of heading error:
- the angle tolerance went from the default to 15°;
- the align turn became its own step, aimed at a point inside the charger;
- each stage got its own retries.

The 9.5° miss in the 2026-12-04 run would have passed Vector's check. The 14.8° miss would have just passed.

This gives two fixes, both under C2:charger-dock (they change engine behaviour):
- Vector's tolerance and per-stage retries;
- the heading-scale calibration (C2-HEADING-SCALE-1), which shrinks the error itself.

Queued: C2-DOCK-VECTOR-1.
