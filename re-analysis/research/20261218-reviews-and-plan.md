# 2026-12-18 — independent reviews (Fable 5.2) and the plan

Three read-only reviews were run after a week of trial-by-trial dock patching produced little progress.

## A. Docking + localization (structural)
- Final dock step is a blind reverse with a branch per past failure (no-climb speed-up, wiggle, forward retry, ramp-edge back-on, brush back-on, hold check; C2ChargerDock.cs ~447-545), each guessing the cause from weak signals; the replay test silently skipped, so none is tested.
- `Climbed` uses absolute pitch < -7.5 deg; flat floor reads +2..+5 deg, so the climb-rate history (72/53/36 %) was biased.
- Room frame pinned to the charger (RoomFile.ChargerRoom), every seat hard-resets him at 15 mm/3 deg.
- Scalar sigma model; charger gate has no measurement term; lever arm of charger-yaw error missing; IPPE two-branch yaw ambiguity.
- Slip double-counted (engine rewind + OnRoomBump + dock no-climb report).
- go-home is a scripted fallback chain in the bridge.
- 5-trial scores can't separate changes (3/5 has a ~15-95 % CI). Use 20 trials, per-stage outcome, "still docked after 60 s".
- Bugs in the 12-17/18 uncommitted work: outvote can pair two nearby views agreeing on the same wrong IPPE branch, `_disagreed` never cleared, `_sp += off` kept when Settle fails; success-but-not-held path fails without using retry budget; `C2StoppedAtRampEdge` matches cliff-cleared reports; trials.py `abs(None)` on null yMm.

## B. Back-up data (107 recorded reverses 12-14..12-18, pitch relative to pre-reverse)
| outcome | n |
|---|---|
| docked and held | 53 |
| never tilted | 25 |
| up the ramp, contacts never closed | 17 |
| partly up | 7 |
| brushed, not held | 5 |
- Treads match for the first 0.6 s in every group (~2 mm/s apart); failures diverge at the lip (~20 vs ~8 mm/s). Faster tread is left 23 / right 25 — not one weak tread.
- Start position relative to the charger (his own vision): same for all groups (along -68 mm, side 5.7 vs 6.5 mm, angle 7.2 vs 7.5 deg). Line-up as he sees it does not predict the outcome. The constant ~7 deg looks like a camera/IPPE bias.
- Charger-yaw jitter before the reverse: same for docked and failed.
- One tread reading 0 while the other runs > 30 mm/s: 6-18 % of docking samples vs 3-5 % elsewhere (pivots included) — it is the charger lip, not a dead tread.
- Success by day: 59, 53, 28, 38, 62 % — the hardwood is not clearly to blame. Operator: the charger does not move (much).
- Early "never tilted" stops are the C2 "ramp lip stall" (C2IsRampLipStall: TurnedButStopped in the last 20 mm) ending the reverse.

## C. Mind <-> bridge loop
1. Sleep is decided without the mind: `going-to-sleep` is context-only (events.py:13), executive slows polling so he sleeps (executive.py:124, 222), wifi dies, nothing wakes him. Every successful dock ends autonomy. -> make it a decision with stay_awake / sleep_now, and a "charged" trigger.
2. Decide loop: batched use_body (6 calls planned blind), ~52 KB prompt with tool list after the changing parts (no caching), 7 s decisions, 24-49 % idle. -> native one-call-at-a-time tool use, stable prefix first.
3. Split go-home into public primitives: scan-for-charger, go-to-room-point onBestGuess, go-to-charger-view, square-up, mount. Fix status labels (`not-admitted` after running; `confirmed` while off the charger 5 s later).
4. Hidden executive rules (want auto-drop after 4, 10-min goal blocks, critical-volts forced rest, 20 s min goal) -> facts the LLM can override; stop truncating results (2,500 chars), pass frontier poses and more events (2 of 612 reached the LLM).
5. Endurance scorecard: hours unattended, minutes between interventions, full charge cycles, recovery per failure type, result truthfulness, cost/hour.

## D. Localizer rework design (summary)
- Error-state EKF on SE(2) with 3x3 covariance (+ charger-yaw bias state); pose graph stays as back end with a ChargerNode landmark (seat/sighting edges go to it; random walk per seat; larger on bumps while docking).
- Measurement models with full R: odometry (along/lateral/yaw), slip along heading only (k=0.3 if engine rewound), charger sighting via range/bearing/yaw Jacobian (lever arm), both IPPE branches evaluated, seat as an EKF update not a reset, keyframes with covariance intersection.
- Mahalanobis chi-square gates (no floors). Recovery by a bank of <= 4 hypotheses scored with a heavy-tailed likelihood, SPRT switch — replaces Offer/Candidate, the outvote rule and slip patches.
- States from covariance: Localized sigma_major <= 60 mm & yaw <= 6 deg & weight >= 0.95; Uncertain <= 250 mm/25 deg; else Lost. Snapshot gains ellipse, hypotheses, bias, charger estimate.
- Migration: replay fixtures from 12-16..12-18 sessions first; tests (seat NEES, ramp slip, wrong-branch IPPE, lever arm, nudged charger, no double count, bias convergence); then RoomFilter.cs, swap scalars, charger model, hypothesis bank, charger node + RoomFile v2, full-information graph edges, fit Q/R.
- Check first: does the 7 deg bias follow the IPPE branch choice? If so fix the choice instead of estimating a bias.

## Order of work
1. Mind: sleep becomes the mind's decision (C.1) — without it every dock ends the run.
2. Dock: stop the lip-stall rule from ending reverses early; collapse dock retries into one measured loop; make the replay test fail loudly.
3. Localizer rework (D), replay fixtures first.
4. go-home primitives and mind-loop changes (C.2-C.4); endurance scorecard (C.5).
