using System.Net;
using System.Text;
using System.Text.Json;
using Cozmo.Bridge;
using Cozmo.Conformance;
using Cozmo.Robot;
using Cozmo.Transport;

namespace Cozmo.Mcp;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        TextWriter protocolOutput = Console.Out;
        // The engine and its dependencies may write diagnostics to Console.Out.
        // MCP reserves stdout for protocol messages; retain its original writer.
        Console.SetOut(Console.Error);
        try
        {
            var flags = new HashSet<string>(["--resources", "--banks", "--robot-ip", "--out", "--needs", "--animation-budget-bytes", "--event-stream-port", "--significant-events", "--http-port", "--tool-profile", "--c2-off", "--c2-on"], StringComparer.Ordinal);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            bool validate = false;
            bool channel = false;
            bool baseline = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is "--help" or "-h")
                {
                    Console.Error.WriteLine("cozmo-mcp --resources <cozmo_resources> [--banks <SoundBanks>] [--robot-ip <172.31.1.1>] [--out <session-directory>] [--needs full|real] [--animation-budget-bytes <1..30000>] [--event-stream-port <port>] [--significant-events <type,type,...>] [--http-port <loopback-port> | --channel] [--tool-profile skills|full] [--baseline | --c2-off <extension,...> --c2-on <extension,...|all>] [--validate]");
                    return 0;
                }
                if (args[i] == "--channel") { channel = true; continue; }
                if (args[i] == "--baseline") { baseline = true; continue; }
                if (args[i] == "--validate") { validate = true; continue; }
                string flag = args[i];
                if (!flags.Contains(flag) || i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Unknown option or missing value: {flag}. Use --help.");
                if (!values.TryAdd(flag, args[++i])) throw new ArgumentException($"Duplicate option: {flag}.");
            }
            var toolProfile=McpToolProfiles.Parse(values.GetValueOrDefault("--tool-profile")??"full");
            string resources = EngineStartupResources.OptionsForRoot(values.GetValueOrDefault("--resources")).ResourcesPath!;
            string? banks = values.GetValueOrDefault("--banks");
            if (banks is not null && !Directory.Exists(banks)) throw new ArgumentException("The --banks directory does not exist.");
            var ip = IPAddress.Parse(values.GetValueOrDefault("--robot-ip") ?? "172.31.1.1");
            string needsMode=values.GetValueOrDefault("--needs")??"full";
            if(needsMode is not ("full" or "real"))throw new ArgumentException("--needs requires full or real.");
            int animationBudget=values.TryGetValue("--animation-budget-bytes",out var budgetValue)
                ? HardwareEngineOptions.ParseAnimationBudget(budgetValue) : new CozmoEngineOptions().AnimationStreamBudgetBytes;
            string directory = values.GetValueOrDefault("--out") ?? Path.Combine(FindRepository(), "re-analysis", "acceptance", "hardware",
                DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-LLM-SESSION");
            int? streamPort = null;
            if (values.TryGetValue("--event-stream-port", out var portValue))
            {
                if (!int.TryParse(portValue, out var port) || port is < 1 or > 65535)
                    throw new ArgumentException("--event-stream-port requires an integer from 1 to 65535.");
                streamPort = port;
            }
            string[]? significantTypes = values.GetValueOrDefault("--significant-events")?.Split(',', StringSplitOptions.TrimEntries);
            int? httpPort = null;
            if (values.TryGetValue("--http-port", out var httpValue))
            {
                if (!int.TryParse(httpValue, out var port) || port is < 1 or > 65535 || port == streamPort)
                    throw new ArgumentException("--http-port requires a distinct TCP port from 1 to 65535.");
                if (channel) throw new ArgumentException("--channel requires stdio. HTTP clients can use read_events.");
                httpPort = port;
            }
            if (significantTypes?.Any(string.IsNullOrWhiteSpace) == true)
                throw new ArgumentException("--significant-events requires nonempty comma-separated event types.");
            // Operator reset 2026-12-07: start from McpStartup (motion/map/position extensions off; the docking set is back on since 2026-12-09).
            var c2 = baseline ? CozmoC2Settings.Baseline : CozmoC2Settings.McpStartup;
            if (values.TryGetValue("--c2-on", out var c2On))
            {
                if (baseline) throw new ArgumentException("--c2-on cannot be combined with --baseline.");
                var onNames = c2On.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (onNames.Length == 0) throw new ArgumentException("--c2-on requires comma-separated extension names, or all.");
                c2 = onNames is ["all"] ? CozmoC2Settings.McpDefaults : c2.With(onNames);
            }
            if (values.TryGetValue("--c2-off", out var c2Off))
            {
                if (baseline) throw new ArgumentException("--c2-off cannot be combined with --baseline (baseline already has every extension off).");
                var offNames = c2Off.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (offNames.Length == 0) throw new ArgumentException("--c2-off requires comma-separated extension names, e.g. charger-dock.");
                c2 = c2.Without(offNames);
            }
            if (validate)
            {
                Console.Error.WriteLine($"cozmo-mcp configuration valid. Resources: {resources}. Robot: {ip}. Needs: {needsMode}. Animation budget: {animationBudget} bytes. Tool profile: {toolProfile}. Evidence: {Path.GetFullPath(directory)}. C2: {string.Join(", ", c2.ActiveExtensions.DefaultIfEmpty("baseline"))}. No connection requested.");
                return 0;
            }

            using var cancel = new CancellationTokenSource();
            ConsoleCancelEventHandler interrupt = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += interrupt;
            try
            {
                if (Environment.GetEnvironmentVariable(SessionProcessSupervisor.WorkerMarker) != "1")
                {
                    string? supervisorStopReason = null;
                    using var clientLease = httpPort.HasValue ? null : await McpClientReplacementLease.AcquireForCurrentClientAsync(ip, () =>
                    {
                        Volatile.Write(ref supervisorStopReason, "same-client MCP replacement");
                        try { cancel.Cancel(); }
                        catch (ObjectDisposedException) { }
                        // Do not let a client retaining but not reading stderr delay shutdown.
                        try { Console.Error.WriteLine("MCP supervisor: superseded by a replacement from the same client and robot."); }
                        catch (IOException) { }
                    }, Console.Error.WriteLine, cancel.Token);
                    if (!values.ContainsKey("--out") && Path.GetDirectoryName(Path.GetFullPath(directory)) is { } sessions)
                    {
                        try
                        {
                            foreach (string name in SessionRetention.Trim(sessions, directory))
                                Console.Error.WriteLine($"session journals over {SessionRetention.DefaultCapBytes >> 30} GB: removed the raw files of {name} (stack log and result kept)");
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"session trim skipped: {error.Message}"); }
                    }
                    string runDirectory = directory;
                    for (int attempt = 0; ; attempt++)
                    {
                        cancel.Token.ThrowIfCancellationRequested();
                        var workerArgs = args.ToArray();
                        int outputIndex = Array.IndexOf(workerArgs, "--out");
                        if (outputIndex >= 0) workerArgs[outputIndex + 1] = runDirectory;
                        int code = await SessionProcessSupervisor.RunAsync(runDirectory, workerArgs,
                            SessionProcessSupervisor.WorkerStart(runDirectory, workerArgs), Console.OpenStandardInput(),
                            Console.OpenStandardOutput(), Console.OpenStandardError(), cancel.Token,
                            cancellationReason: () => Volatile.Read(ref supervisorStopReason));
                        if (!httpPort.HasValue || cancel.IsCancellationRequested) return code;
                        Console.Error.WriteLine($"HTTP MCP worker exited with {code}. Restarting with a new session journal.");
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(5, attempt))), cancel.Token);
                        runDirectory = Path.Combine(directory, $"restart-{attempt + 1:D3}-{Guid.NewGuid():N}");
                    }
                }

                using var evidence = new SessionEvidence(directory, args);
                AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                    SessionProcessSupervisor.ReportWorkerFault(evidence.DirectoryPath, "unhandled-thread-exception", e.ExceptionObject);
                TaskScheduler.UnobservedTaskException += (_, e) =>
                    SessionProcessSupervisor.ReportWorkerFault(evidence.DirectoryPath, "unobserved-task-exception", e.Exception);
                using var resolution = new HighResolutionTimer();
                void Log(string text) { Console.Error.WriteLine(text); evidence.Log(text); }
                Log($"cozmo-mcp session evidence: {evidence.DirectoryPath}");
                Log($"cozmo-mcp tool profile: {toolProfile}");
                foreach (var extension in c2.ActiveExtensions) Log($"{extension}: enabled");
                var narrationClock=System.Diagnostics.Stopwatch.StartNew();
                using var narration=new LiveNarration(Console.Error.WriteLine,()=>narrationClock.Elapsed.TotalMilliseconds,
                    data=>{data["reportedAtMs"]=data["atMs"]?.DeepClone();evidence.Record("live-narration",JsonSerializer.SerializeToElement(data));});
                // Same app inputs and native readiness/connect gate as m15-cube-hw.
                var options = HardwareEngineOptions.CreateWithAnimationBudget(resources, log: Log, speechSoundBankDirectory: banks,
                    beforeStart:engine=>{evidence.Attach(engine);narration.AttachEngine(engine);}, keepNeedsFull: needsMode=="full", animationStreamBudgetBytes: animationBudget, c2: c2);
                using var robot = CozmoRobot.Create(engineOptions: options);
                using var mapSession = robot.OpenRoomMapSession();
                narration.AttachRobot(robot);
                robot.Transport.FrameTrace += evidence.Frame;
                robot.HandlerFaulted += error => { Log(error.ToString()); evidence.Record("handler-fault", JsonSerializer.SerializeToElement(new { exception = error.ToString() })); };
                Log($"camera-session: {(baseline ? "engine-default" : "grayscale default; restore session choices on reconnect")}");
                using var bridge = new CozmoBridge(robot, significantEventTypes: significantTypes, mcpCameraSession: !baseline);
                await using var recovery = new C2LinkRecovery(robot, bridge, ip, Log, evidence.Record, cancel.Token, recoverAfterConnect: c2.LinkReconnect);
                await using var localEvents = streamPort is { } listenPort
                    ? new BridgeEventStream(bridge, listenPort, cancel.Token) : null;
                if (localEvents is not null) Log($"Local events at 127.0.0.1:{localEvents.Port}");
                await using var http = httpPort.HasValue
                    ? new McpHttpHost(httpPort.Value, () => new CozmoMcpServer(bridge, Log, evidence.Record, toolProfile:toolProfile))
                    : null;
                if (http is not null) Log($"HTTP MCP listening at {await http.StartAsync(cancel.Token)}");
                // Serve initialization immediately while the real engine loads its resources.
                // The bridge exposes native readiness and admission, including not-ready results.
                var startup = Task.Run(() =>
                {
                    try
                    {
                        var gate = HarnessStartup.ConnectAfterReadiness(robot, () => robot.ConnectToRobot(ip), () => cancel.IsCancellationRequested);
                        evidence.Record("startup-gate", JsonSerializer.SerializeToElement(gate.ToJson()));
                        Log("Startup: " + gate.Describe());
                    }
                    catch (Exception error) { Log("Startup: " + error); evidence.Record("startup-error", JsonSerializer.SerializeToElement(new { error = error.ToString() })); }
                });
                try
                {
                    if (http is null)
                        await new CozmoMcpServer(bridge, Log, evidence.Record, channel, toolProfile).RunAsync(Console.In, protocolOutput, cancel.Token, cancel.Cancel);
                    else
                    {
                        // Only the supervisor owns this pipe. EOF closes the worker
                        // on orderly shutdown or if its parent process disappears.
                        await Console.OpenStandardInput().ReadAsync(new byte[1], cancel.Token);
                    }
                    evidence.Finish("closed", bridge.GetState(), exitCode: 0);
                }
                catch (Exception error)
                {
                    evidence.Finish("error", error: error.ToString(), exitCode: 1);
                    throw;
                }
                finally
                {
                    cancel.Cancel();
                    await startup;
                }
                return 0;
            }
            finally { Console.CancelKeyPress -= interrupt; }
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static string FindRepository()
    {
        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "re-analysis", "SCOPE.md"))) return directory.FullName;
        throw new ArgumentException("Run from the repository or supply --out <session-directory>.");
    }
}
