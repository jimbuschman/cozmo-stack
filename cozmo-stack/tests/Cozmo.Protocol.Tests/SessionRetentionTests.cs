using System.Text.Json;
using Cozmo.Mcp;
using Cozmo.Protocol;
using Cozmo.Robot;
using Cozmo.Transport;
using Xunit;

namespace Cozmo.Protocol.Tests;

public sealed class SessionRetentionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cozmo-retention").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private string Session(string name, int kb, string? retention = SessionRetention.TrimRaw, bool keep = false, bool restart = false)
    {
        string dir = Path.Combine(_root, name); Directory.CreateDirectory(dir);
        string raw = restart ? Path.Combine(dir, "restart-001-x") : dir; Directory.CreateDirectory(raw);
        File.WriteAllBytes(Path.Combine(raw, "frames.jsonl"), new byte[kb * 1024]);
        File.WriteAllText(Path.Combine(dir, "stack-log.txt"), "log");
        File.WriteAllText(Path.Combine(dir, "result.json"), JsonSerializer.Serialize(new Dictionary<string, object?> { ["testId"] = "LLM-SESSION", [SessionRetention.Property] = retention }));
        if (keep) File.WriteAllText(Path.Combine(dir, SessionRetention.KeepName), "");
        return dir;
    }
    private static bool HasRaw(string dir) => Directory.GetFiles(dir, "frames.jsonl", SearchOption.AllDirectories).Length > 0;

    [Fact]
    public void OldestRawJournalsGoFirstAndTheirLogsStay()
    {
        string oldest = Session("20270101-000000-LLM-SESSION", 40, restart: true), middle = Session("20270102-000000-LLM-SESSION", 40),
            newest = Session("20270103-000000-LLM-SESSION", 40), current = Path.Combine(_root, "20270104-000000-LLM-SESSION");
        Assert.Equal(["20270101-000000-LLM-SESSION"], SessionRetention.Trim(_root, current, 90 * 1024));
        Assert.False(HasRaw(oldest)); Assert.True(HasRaw(middle)); Assert.True(HasRaw(newest));
        Assert.True(File.Exists(Path.Combine(oldest, "stack-log.txt"))); Assert.True(File.Exists(Path.Combine(oldest, "result.json")));
        Assert.Empty(SessionRetention.Trim(_root, current, 90 * 1024));
    }

    [Fact]
    public void RecordingsFromBeforeRetentionAndKeptOrOtherFoldersAreNeverTouched()
    {
        string before = Session("20261209-005840-LLM-SESSION", 40, retention: null), kept = Session("20270101-000000-LLM-SESSION", 40, keep: true),
            other = Session("20261019-182707-M3M4-HW", 40), current = Session("20270102-000000-LLM-SESSION", 40);
        string noResult = Path.Combine(_root, "20270101-000001-LLM-SESSION"); Directory.CreateDirectory(noResult);
        File.WriteAllBytes(Path.Combine(noResult, "frames.jsonl"), new byte[1024]);
        Assert.Empty(SessionRetention.Trim(_root, current, 0));
        Assert.All(new[] { before, kept, other, current, noResult }, d => Assert.True(HasRaw(d)));
    }

    [Fact]
    public void ASessionStillBeingWrittenIsLeftAlone()
    {
        string open = Session("20270101-000000-LLM-SESSION", 40);
        using (new FileStream(Path.Combine(open, "frames.jsonl"), FileMode.Open, FileAccess.Write, FileShare.Read))
            Assert.Empty(SessionRetention.Trim(_root, Path.Combine(_root, "x"), 0));
        Assert.True(HasRaw(open));
    }

    [Fact]
    public void PicturesAreJournalledOnceAndMarkedTrimmable()
    {
        string dir = Path.Combine(_root, "20270105-000000-LLM-SESSION");
        using (var evidence = new SessionEvidence(dir, []))
        {
            foreach (var payload in new[] { new byte[] { 0xF2, 1, 2, 3 }, new MotorActionAck { ActionId = 37 }.ToBytes() })
            {
                var raw = FrameCodec.Encode(Frame.Single(new SubMessage(ReliableMessageType.SingleReliableMessage, payload, 900), 1));
                FrameCodec.TryDecode(raw, out var decoded, out _);
                evidence.Frame(new FrameEvent(false, DateTime.UtcNow, raw, decoded, null));
            }
            evidence.Finish("closed");
        }
        Assert.Equal(2, File.ReadLines(Path.Combine(dir, "frames.jsonl")).Count());
        Assert.DoesNotContain(File.ReadLines(Path.Combine(dir, "messages.jsonl")), l => l.Contains("\"0xF2\""));
        using var result = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "result.json")));
        Assert.Equal(SessionRetention.TrimRaw, result.RootElement.GetProperty(SessionRetention.Property).GetString());
    }
}
