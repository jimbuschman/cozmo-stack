using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Cozmo.Bridge;
using Cozmo.Conformance;
using Cozmo.Robot;

namespace Cozmo.Mcp;

// Our C2 policy sits above the native receive watchdog (0x00836080..98).
// Each attempt goes through the same startup gate as the first connection.
internal sealed class C2LinkRecovery : IAsyncDisposable
{
    private abstract record Signal;
    private sealed record Lost(RobotDisconnectReason Reason) : Signal;
    private sealed record ManualConnect : Signal;
    private sealed record Answer(RobotConnectionResult Result) : Signal;
    private readonly Channel<Signal> signals = Channel.CreateUnbounded<Signal>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly CozmoRobot robot;
    private readonly CozmoBridge bridge;
    private readonly IPAddress address;
    private readonly Action<string> log;
    private readonly Action<string, JsonElement> record;
    private readonly CancellationTokenSource stop;
    private readonly Task worker;
    private readonly Func<CancellationToken, HarnessStartup.Gate> connectGate;
    private readonly TimeSpan retryInterval, lostInterval, initialRetryWindow;
    private readonly bool recoverAfterConnect;
    private int sleepConnectAvailable;

    internal C2LinkRecovery(CozmoRobot robot, CozmoBridge bridge, IPAddress address,
        Action<string> log, Action<string, JsonElement> record, CancellationToken cancellation,
        Func<CancellationToken, HarnessStartup.Gate>? connectGate = null,
        TimeSpan? retryInterval = null, TimeSpan? lostInterval = null, bool recoverAfterConnect = true, TimeSpan? initialRetryWindow = null)
    {
        this.robot = robot;
        this.bridge = bridge;
        this.address = address;
        this.log = log;
        this.record = record;
        this.connectGate = connectGate ?? (ct => HarnessStartup.ConnectAfterReadiness(robot,
            () => robot.ConnectToRobot(address), () => ct.IsCancellationRequested));
        this.retryInterval = retryInterval ?? TimeSpan.FromSeconds(5);
        this.lostInterval = lostInterval ?? TimeSpan.FromMinutes(1);
        this.recoverAfterConnect = recoverAfterConnect;
        this.initialRetryWindow = initialRetryWindow ?? TimeSpan.FromSeconds(30);
        stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (recoverAfterConnect) robot.Engine.RobotDisconnected += OnLost;
        robot.Engine.ConnectionResponse += OnAnswer;
        if (recoverAfterConnect) bridge.RequestSleepReconnect = TryRequestConnect;
        worker = Run(stop.Token);
    }

    private bool TryRequestConnect() =>
        Interlocked.CompareExchange(ref sleepConnectAvailable, 0, 1) == 1 &&
        signals.Writer.TryWrite(new ManualConnect());

    private void OnLost(RobotDisconnectedMessage message) => signals.Writer.TryWrite(new Lost(message.Reason));
    private void OnAnswer(RobotConnectionResponse response) => signals.Writer.TryWrite(new Answer(response.Result));

    private void Event(string type, string reason, bool initial = false)
    {
        var restoredReactionLocks = type == "reconnected" && recoverAfterConnect ? bridge.RestoreOperatorReactionLocks() : [];
        bridge.ReportLinkRecovery(type, reason, restoredReactionLocks);
        log($"{(initial ? "MCP startup retry" : CozmoC2Settings.LinkReconnectName)}: {type}, {reason}");
        record(type, JsonSerializer.SerializeToElement(new { reason, restoredReactionLocks, lostState = new[] { "actions", "map origin", "face IDs" } }));
    }

    private async Task Run(CancellationToken token)
    {
        bool recovering = false, awaitingAnswer = false, manual = false, initialRejected = false, initialSettled = false;
        bool initialBudgetNotice = false;
        TimeSpan initialDeadline = TimeSpan.MaxValue;
        // Host retry/report policy; the native watchdog, keepalive and 0x004ED020
        // connection request remain unchanged. Native charger sleep sets reason 4 at
        // 0x00606D18..20 and invokes the idle timeout at 0x00606D24..32.
        // C2 waits for connect after this native disconnect. Never start a second handshake
        // while the first is outstanding.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan nextAttempt = TimeSpan.Zero, nextNotice = TimeSpan.Zero;
        try
        {
            while (!token.IsCancellationRequested)
            {
                while (signals.Reader.TryRead(out var signal))
                {
                    switch (signal)
                    {
                        case Lost { Reason: RobotDisconnectReason.SleepPlacedOnCharger }:
                            initialRejected = false;
                            recovering = awaitingAnswer = manual = false;
                            Interlocked.Exchange(ref sleepConnectAvailable, 1);
                            Event("link-lost", "SleepPlacedOnCharger");
                            break;
                        case ManualConnect:
                            recovering = manual = true;
                            awaitingAnswer = false;
                            nextAttempt = clock.Elapsed;
                            nextNotice = clock.Elapsed + lostInterval;
                            break;
                        case Lost { Reason: RobotDisconnectReason.WifiTimeout } when manual:
                            recovering = awaitingAnswer = manual = false;
                            Interlocked.Exchange(ref sleepConnectAvailable, 1);
                            Event("link-still-lost", "requested connection failed");
                            break;
                        case Lost { Reason: RobotDisconnectReason.WifiTimeout } when !recovering:
                            initialRejected = false;
                            Interlocked.Exchange(ref sleepConnectAvailable, 0);
                            recovering = true;
                            awaitingAnswer = false;
                            nextAttempt = clock.Elapsed;
                            nextNotice = clock.Elapsed + lostInterval;
                            Event("link-lost", "WifiTimeout");
                            break;
                        case Lost { Reason: RobotDisconnectReason.WifiTimeout }:
                            awaitingAnswer = false;
                            nextAttempt = clock.Elapsed + retryInterval;
                            break;
                        case Lost:
                            recovering = awaitingAnswer = manual = false;
                            Interlocked.Exchange(ref sleepConnectAvailable, 0);
                            break;
                        case Answer { Result: RobotConnectionResult.ConnectionRejected } when !recovering && !initialSettled:
                            // Initial rejection answers RIC instead of broadcasting RobotDisconnected (M1-015, 0x0062FAEE..F4, 0x0052F248).
                            initialRejected = recovering = true;
                            initialDeadline = clock.Elapsed + initialRetryWindow;
                            awaitingAnswer = manual = false;
                            nextAttempt = clock.Elapsed + retryInterval;
                            nextNotice = clock.Elapsed + lostInterval;
                            Event("link-lost", "ConnectionRejected", initial: true);
                            break;
                        case Answer { Result: RobotConnectionResult.Success } when recovering:
                            recovering = awaitingAnswer = manual = false;
                            Event("reconnected", "native connection handshake succeeded", initial: initialRejected);
                            initialSettled = true;
                            initialRejected = false;
                            break;
                        case Answer { Result: RobotConnectionResult.Success }:
                            initialSettled = true;
                            break;
                        case Answer failure when recovering && manual:
                            recovering = awaitingAnswer = manual = false;
                            Interlocked.Exchange(ref sleepConnectAvailable, 1);
                            Event("link-still-lost", $"requested handshake returned {failure.Result}");
                            break;
                        case Answer failure when recovering:
                            awaitingAnswer = false;
                            nextAttempt = clock.Elapsed + retryInterval;
                            log($"{(initialRejected ? "MCP startup retry" : CozmoC2Settings.LinkReconnectName)}: handshake returned {failure.Result}");
                            break;
                    }
                }
                if (initialRejected && recovering && clock.Elapsed >= initialDeadline)
                {
                    // Stop issuing requests at the host deadline; do not abort an already submitted
                    // native handshake. Its late success/failure is still observed normally.
                    if (!initialBudgetNotice)
                    {
                        initialBudgetNotice = true;
                        Event("link-still-lost", "initial ConnectionRejected retry budget exhausted" +
                            (awaitingAnswer ? "; final native answer pending" : ""), initial: true);
                    }
                    if (!awaitingAnswer)
                    {
                        recovering = initialRejected = false;
                        initialSettled = true;
                    }
                }
                if (recovering && clock.Elapsed >= nextNotice)
                {
                    Event("link-still-lost", "native connection not yet restored", initial: initialRejected);
                    nextNotice = clock.Elapsed + lostInterval;
                }
                if (recovering && !awaitingAnswer && clock.Elapsed >= nextAttempt)
                {
                    token.ThrowIfCancellationRequested();
                    string label = initialRejected ? "MCP startup retry" : CozmoC2Settings.LinkReconnectName;
                    log($"{label}: reconnect-attempt");
                    record("reconnect-attempt", JsonSerializer.SerializeToElement(new { reason = manual ? "SleepPlacedOnCharger" : initialRejected ? "ConnectionRejected" : "WifiTimeout" }));
                    using var gateStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                    if (initialRejected) gateStop.CancelAfter(initialDeadline - clock.Elapsed > TimeSpan.Zero ? initialDeadline - clock.Elapsed : TimeSpan.Zero);
                    var gate = await Task.Run(() => connectGate(gateStop.Token), token).ConfigureAwait(false);
                    log($"{label}: {gate.Describe()}");
                    record("reconnect-gate", JsonSerializer.SerializeToElement(gate.ToJson()));
                    awaitingAnswer = gate.Ready;
                    if (manual && !gate.Ready)
                    {
                        recovering = manual = false;
                        Interlocked.Exchange(ref sleepConnectAvailable, 1);
                        Event("link-still-lost", "requested startup gate failed");
                    }
                    nextAttempt = clock.Elapsed + retryInterval;
                    continue;
                }
                if (!recovering)
                {
                    if (!await signals.Reader.WaitToReadAsync(token).ConfigureAwait(false)) break;
                    continue;
                }
                var deadline = awaitingAnswer || nextNotice < nextAttempt ? nextNotice : nextAttempt;
                if (initialRejected && !initialBudgetNotice && initialDeadline < deadline) deadline = initialDeadline;
                var wait = deadline - clock.Elapsed;
                if (wait <= TimeSpan.Zero) continue;
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
                timer.CancelAfter(wait);
                try { if (!await signals.Reader.WaitToReadAsync(timer.Token).ConfigureAwait(false)) break; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        bridge.RequestSleepReconnect = null;
        robot.Engine.RobotDisconnected -= OnLost;
        robot.Engine.ConnectionResponse -= OnAnswer;
        stop.Cancel();
        signals.Writer.TryComplete();
        try { await worker.ConfigureAwait(false); }
        finally { stop.Dispose(); }
    }
}
