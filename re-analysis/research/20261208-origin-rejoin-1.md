# ORIGIN-REJOIN-1 — stock charger cannot localize the robot

Private capture `20261208-052815-LLM-SESSION` (session 3). No hardware bundle committed. Re-read ARMv7 engine vtable and path; no C2 behavior activated.

## Native eligibility and origin retention

The charger secondary vptr 0x0101E1C4 has slot +0x18 at 0x0101E1DC, word 0x004EA66F with ARM_RELATIVE relocation. Clearing Thumb bit points directly to 0x004EA66E `movs r0,#0`, 0x004EA670 `bx lr`. Thus **charger is never localizable**, regardless of pose, visibility, distance, or stability. This is separate from its IsActive/IsUnique methods. Base ObservableObject default 0x004E024A also returns false; non-active custom pickables do not acquire an active cube's localization capability. The app does not have a separate charger-only localization exception. Compare stack `BlockWorld.CanBeUsedForLocalization`: only native light cubes eligible. C2 `ChargerLocalize`, `ChargerMemory`, `MapReanchor` and `MapFreshOrigin` are off in `McpStartup` for this session; no new policy is added.

ActiveObject::CanBeUsedForLocalization 0x004E49AC..0x004E4A52 (active light cube thunk 0x004E4ACC) requires Known pose state (+0x24 == 1, 0x004E49BA..0x004E49C0, checked again 0x004E4A0E..14), not moving (virtual +8 at 0x004E49CA, moving returns false), active ID nonnegative (0x004E4A16..1A), from-distance nonnegative (0x004E4A1C..28), and IsRestingFlat at 5 degrees (virtual +0x1C at 0x004E4A30..36, multiply conversion). `PotentialObjectsForLocalizingTo::CouldUseObjectForLocalization` 0x0050D170..0x0050D1C6 calls object's slot +0x18 and requires not docking object, not tracked object, not recently tapped. Insert 0x0050CE50..0x0050CEB0 rejects dist > 250+epsilon, false gate or unusable object (0x0050CE7C..8E), then rejects head/wheels/camera movement (0x0050CE92..B0); same-origin inconsistent observations get the checked discard/update path. These gates cannot turn a charger's false into true. `LocalizeRobot` 0x0050D1CC..0x0050D4DA processes retained pairs; empty means return 0, no fusion. A direct call `Robot::LocalizeToObject` 0x005154B0 checks the existing object's eligibility at 0x005154C0..0x00515580 and cannot bypass this.

`Robot::Delocalize` 0x00510A24 captures old ID, adds new origin 0x00510A66, sets pose and re-parents carried objects; 0x00510D5A..62 calls `BlockWorld::OnRobotDelocalized` 0x006249C4. `DeleteObjectsFromZombieOrigins` 0x00620920: compares bucket ID to current at 0x00620948..52; same current retained at 0x00620954, otherwise calls `AnyRemainingLocalizableObjects` 0x00620958, retains on result one at 0x0062095E, otherwise deletes the entire older bucket. Predicate 0x00626EF4..0x00627060 sets origin mode 3, requested nonzero origin or all origins if zero, uses vtable +0x18 (predicate 0x0062C47E), returns first match bool. Stack `FinishDelocalization`, `AnyRemainingLocalizableObjects` reproduce these gates. Thus a bucket containing a usable native cube preserves other objects in the same root (already tested M11DelocalizationBuilderTests.ALocalizableObjectKeepsTheWholeOldBucketWithoutPoseStateWrites); charger plus custom light alone is zombie. Map creation at 0x006249D6 follows deletion. On returning to treads `Robot::CheckAndUpdateTreadsState` 0x005120F6..0x00512188 calls `AnyRemainingLocalizableObjects`; no remaining objects produces the observed odometry log and new origin, not a charger fusion.

For actual retained eligible cubes with valid pair, the existing cross-origin path in `Robot::LocalizeToObject` 0x0051583C..0x005159B2 computes relative transform, Rejigger 0x0051590C (body 0x00847D7C), calls `BlockWorld::UpdateObjectOrigins` 0x00515992 (body 0x00620534, M11-043), map origins 0x0051599E, face origins 0x005159A8, Flatten 0x005159B2; stack `LocalizeToObject` and `UpdateObjectOrigins` own that path, with existing `LocalizeCrossOriginTests`. This chain is unreachable from the stock charger false result even if an old bucket happens to remain because of a cube. A newly observed charger may be placed in the current root by the ordinary object confirmer; same unique ID is not evidence of localization or a transform between roots.

## Recorded session

| host ms | evidence |
| --- | --- |
| 76404–210100 | 695 0x44 charger observations type 13, ID 0, origin 1 |
| 228288–296440 | 462 0x44 custom light observations type 17, ID 1, origin 1 |
| 319664.46 | OnTreads -> InAir, Robot.Delocalize new Origin2 |
| 319664.48 | localization wire update robot timestamp 319890, pose frame 1, origin 2 |
| 319664.49 | **BlockWorld.DeleteObjectsFromZombieOrigins.DeletingOrigin: Deleting objects from Origin 1 because it was zombie** (stack-log 6517) |
| 319671.19 | 0x53 located states vector empty `00`, then 0x32 delocalized |
| 320379.69 | Robot.UpdateOfftreadsState.NoMoreRemainingLocalizableObjects: marking previously-unlocalized robot as localized to odometry (log 6554) |
| 320379.70–.71 | new Origin3, localization update robot timestamp 320640 frame 2, origin 3 |
| 320381.26 | 0x53 empty, then 0x32 |
| 322867.78 | MCP state origin3, localized false, localizedToObjectId null, custom light located false |
| 328301–447640 | 204 0x44 charger observations same unique ID 0, **origin3**; no light origin3 report |
| 341550–591908 | subsequent MCP state reports stay origin3, localized false, null localizedToObjectId, custom light remains not located |

No native RejiggeringOrigins event. The old bucket was erased more than 8 s before resighting; no old active light cube was present to keep it alive. A custom-object definition/identity can remain known to the LLM but its physical pose does not survive deletion. The new charger is not an anchor in stock mode. `OriginRejoinRecordedTests` checks direct native eligibility/deletion and independent private raw-report/log order. **Decision: matches engine, recorded reason already emitted.** No production or manifest change; robot acceptance can use the existing DeletingOrigin reason rather than claiming the old objects should come back. Separate improvement only if approved: evaluate a distinct fixed-anchor policy (Vector comparison or existing opt-in C2 charger anchor); do not alter stock eligibility or infer transforms from ID matches.
