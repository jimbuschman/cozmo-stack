using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Cozmo.Robot;

// Only the desktop fixture can supply the robot endpoint. Exchange raw UDP
// payloads with the QEMU driver over stdio. Keep all application state private.
using var local = new UdpClient(new IPEndPoint(IPAddress.Loopback, 5551));
local.Client.ReceiveBufferSize = 1024 * 1024;
var temp = Directory.CreateTempSubdirectory("cozmo-lan-readiness-");
var settings = new CozmoEngineOptions {
    ResourcesPath = Path.GetFullPath(args[0]), FilesPath = temp.FullName,
    AnimationCachePath = Path.Combine(temp.FullName, "cache"),
    NeedsDeviceDirectory = Path.Combine(temp.FullName, "needs"),
    DataPlatformPersistentPath = temp.FullName, BlockPoolPath = "",
    DasDeviceIdPath = Path.Combine(temp.FullName, "device-id"),
};
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var host = Observe();
try
{
    IPEndPoint peer = null;
    var elapsed = Stopwatch.StartNew();
    while (!host.IsCompleted)
    {
        await Task.Delay(12, deadline.Token);
        var packets = new List<string>();
        while (local.Available > 0)
        {
            var packet = await local.ReceiveAsync(deadline.Token);
            if (!packet.RemoteEndPoint.Address.Equals(IPAddress.Loopback) ||
                (peer != null && !peer.Equals(packet.RemoteEndPoint)))
                throw new InvalidDataException("Unexpected loopback peer");
            peer = packet.RemoteEndPoint;
            packets.Add(Convert.ToHexString(packet.Buffer));
        }
        if (peer == null) continue;
        Emit(new { kind = "exchange", ms = elapsed.ElapsedMilliseconds, port = peer.Port, packets });
        string line = await Console.In.ReadLineAsync(deadline.Token) ?? throw new EndOfStreamException();
        foreach (var hex in JsonSerializer.Deserialize<string[]>(line))
            await local.SendAsync(Convert.FromHexString(hex), peer, deadline.Token);
    }
    Emit(new { kind = "result", observation = await host });
}
finally
{
    deadline.Cancel();
    try { await host; } finally { temp.Delete(recursive: true); }
}

async Task<object> Observe()
{
    using var robot = await CozmoRobot.ConnectAsync(IPAddress.Loopback, engineOptions: settings,
        cancellationToken: deadline.Token);
    var (ready, detail) = await robot.WaitUntilReadyAsync(TimeSpan.FromSeconds(4), describe: true);
    var s = robot.State;
    return new { ready, detail, hostReady = robot.Engine.IsReadyDelivered,
        validated = robot.Engine.RobotValidated, firmware = s.FirmwareVersionNumber, build = s.Firmware.Build,
        metadataSha256 = Convert.ToHexString(SHA256.HashData(s.Firmware.Signature)).ToLowerInvariant(), s.TimeSynced,
        s.StateCount, s.AnimationsEnabled, animationDropCount = s.Animation?.ClientDropCount,
        s.CalibrationSeen, s.HeadCalibrated, s.LiftCalibrated };
}

static void Emit(object message)
{
    Console.WriteLine("FIXTURE " + JsonSerializer.Serialize(message));
    Console.Out.Flush();
}
