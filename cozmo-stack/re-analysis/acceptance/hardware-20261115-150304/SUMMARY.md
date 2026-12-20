# Cozmo hardware acceptance

* robot: `172.31.1.1`
* started: 2026-11-15 21:03:04Z, not finished
* evidence: `C:\Users\JimBu\source\repos\jimbuschman\cozmo-stack\cozmo-stack\re-analysis\acceptance\hardware-20261115-150304`

**0 passed, 1 failed, 1 inconclusive, 2 unsure, 0 interrupted, 0 blocked, 0 skipped, 2 not run** of 6.

Hardware acceptance records what was observed. It does not change any fidelity record's
status: a check that passes does not upgrade provenance, and one that fails is an
investigation item, not a licence to tune a source-backed constant.

| id | phase | check | status | detail |
| --- | --- | --- | --- | --- |
| LINK | 1. connection and telemetry | Connection, handshake and telemetry | UNSURE | i have no idea what he did. he ust stat there  |
| MOV | 5. basic motion | Head, lift and a short drive | PENDING |  |
| K | 8. markers, cubes and the world model | Camera calibration and cube localisation | UNSURE | face is blank? |
| W | 9. the charger | Drive off the charger | PARTIAL | exit 3 |
| N | 12. manipulation | Pick up a cube | PENDING |  |
| O | 12. manipulation | Place a carried cube on the ground | FAILED | he didn't do anything |

## Investigation items

### W — Drive off the charger

* what it tests: DriveOffChargerContactsAction and the on-charger flag
* expected in the room: He drives forward off the charger at a crawl and stops on his treads.
* the tool said: exit 3
* related fidelity records (unchanged by this result): M12-041, M13-013, M13-009
* evidence: `tests/W/`

### O — Place a carried cube on the ground

* what it tests: PlaceObjectOnGround and the carry state
* expected in the room: He lowers the lift and backs off the cube, leaving it upright on the floor.
* what was seen: he didn't do anything
* the tool said: exit 2
* related fidelity records (unchanged by this result): M12-041, M12-006, M12-015
* evidence: `tests/O/`

