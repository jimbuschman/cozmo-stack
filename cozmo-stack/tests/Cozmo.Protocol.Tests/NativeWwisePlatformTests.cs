using Cozmo.Robot;
using Cozmo.Robot.Animation.Wwise;
using Cozmo.Robot.Animation;
using Cozmo.Robot.Emulation;
using Cozmo.Robot.Behavior;
using Xunit;

namespace Cozmo.Protocol.Tests;

[Collection("M5 process statics")]
public sealed class NativeWwisePlatformTests
{
    [Fact]
    public async Task FreeplayActivityChangeReachesNativeWwiseInClientOrder()
    {
        string resources = PickupPyramidNativeExecutionTests.Resources();
        var sink = new FakeSink();
        var rig = new M4ControlTests.Rig(engineOptions: new CozmoEngineOptions { ResourcesPath = resources, BlockPoolPath = "" },
            engineCreated: engine => engine.RuntimeAudioSinkForTest = () => sink);
        int consumed = 0;
        try
        {
            rig.ToSynced();
            var owner = rig.Engine.Robot!;
            var runtime = Assert.IsType<CannedSpeechOwner>(rig.Engine.RuntimeWwiseAudio);
            Assert.Same(runtime, owner.GetCannedSpeechOwner());
            var applied = new System.Collections.Concurrent.ConcurrentQueue<(BehaviorAudioRequest Request, uint Result)>();
            owner.BehaviorAudioAppliedForTest = (request, result) => applied.Enqueue((request, result));
            var logs = new List<Cozmo.Robot.EngineLogEntry>();
            rig.Engine.LogEntry += logs.Add;

            // The same broadcaster call used by the activity OnSelected callback.
            owner.BehaviorPublicState.UpdateActivity(3);  // Freeplay has no music entry.
            owner.BehaviorPublicState.UpdateActivity(15); // Singing enters and dims.
            owner.BehaviorPublicState.UpdateActivity(5);  // Hiking leaves Singing and undims.
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (applied.Count < 12 && DateTime.UtcNow < until)
            {
                rig.Tick();
                CompleteAvailable();
                await Task.Delay(8);
            }

            var expected = new List<BehaviorAudioRequest>();
            foreach (var (eventId, mood) in new[] { (0xD53B75B2u, 0u), (0x669A53A8u, 296159617u) })
            {
                foreach (string client in new[] { "A", "B" })
                {
                    expected.Add(new(client, 8, eventId, 1, 0));
                    expected.Add(new(client, 0x14, 0x972DC63C, 0xF0C83E52, 1));
                    expected.Add(new(client, 0x14, 0x8379F505, mood, 1));
                }
            }
            Assert.Equal(expected, applied.Select(entry => entry.Request));
            Assert.All(applied, entry =>
            {
                if (entry.Request.Slot == 8) Assert.NotEqual(0u, entry.Result);
                else Assert.Equal(1u, entry.Result);
            });
            Assert.Equal(new[] { "ActivityName 'Freeplay'", "ActivityName 'Freeplay'",
                "ActivityName 'Singing'", "ActivityName 'Singing'", "ActivityName 'Hiking'", "ActivityName 'Hiking'" },
                logs.Where(entry => entry.Channel == "Audio" && entry.Name == "RobotAudioClient.SetFreeplayMusic")
                    .Select(entry => entry.Text));
            Assert.Equal(2, logs.Count(entry => entry.Channel == "Audio" &&
                entry.Name == "RobotAudioClient.UpdateActivityMusicState.NoFreeplayMusic"));
        }
        finally
        {
            rig.Dispose();
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!sink.Disposed && DateTime.UtcNow < until)
            {
                CompleteAvailable();
                await Task.Delay(8);
            }
        }
        Assert.True(sink.Disposed);

        void CompleteAvailable()
        {
            var submitted = sink.Submitted;
            if (consumed < submitted.Length) sink.Complete(submitted[consumed++].Token);
        }
    }

    [Fact]
    public async Task SharedMusicReachesTheActualSessionPlatformSink()
    {
        string? lib = ShippedLibraries.FindLibDir();
        if (lib is null) return;
        string meta = GraphRig.FindMeta() ?? throw new InvalidOperationException("shipped bank metadata missing");
        string archive = Path.Combine(WwiseAssets.SoundDir ?? throw new InvalidOperationException("audio archive missing"), "AudioAssets.zip");
        byte[] music = CannedSpeechOwner.ReadMusicBank(archive) ?? throw new InvalidOperationException("Music.bnk missing");
        var sink = new FakeSink();
        var session = await NativeWwiseVoiceSession.OpenSharedAsync(lib, GraphRig.ReadBank(meta, "Init.bnk"),
            GraphRig.ReadBank(meta, "English(US)/Cozmo.bnk"), archive, new SpeechRobotAudioBuffer(),
            () => Environment.TickCount64, () => sink, music);
        await session.RequestMusicStateAsync(0x99EA6572, false, 0);
        session.UpdateMusic(Environment.TickCount64);
        int consumed = 0;
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (consumed < 130 && DateTime.UtcNow < until && session.Failure is null)
        {
            var submitted = sink.Submitted;
            if (consumed < submitted.Length) sink.Complete(submitted[consumed++].Token);
            await Task.Delay(4);
        }
        Assert.Equal(130, consumed);
        Assert.Null(session.Failure);
        Assert.Contains(sink.Submitted, block => block.Pcm.Any(value => value != 0));
        await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(session.Failure);
    }

    [Fact]
    public async Task MusicExitCancelsPendingCueAndOnlyFadesTheCurrentScope()
    {
        string lib = ShippedLibraries.FindLibDir() ?? throw new InvalidOperationException("shipped ARM library missing");
        string meta = GraphRig.FindMeta() ?? throw new InvalidOperationException("shipped bank metadata missing");
        string archive = Path.Combine(WwiseAssets.SoundDir ?? throw new InvalidOperationException("audio archive missing"), "AudioAssets.zip");
        byte[] music = CannedSpeechOwner.ReadMusicBank(archive) ?? throw new InvalidOperationException("Music.bnk missing");
        var sink = new FakeSink();
        var session = await NativeWwiseVoiceSession.OpenSharedAsync(lib, GraphRig.ReadBank(meta, "Init.bnk"),
            GraphRig.ReadBank(meta, "English(US)/Cozmo.bnk"), archive, new SpeechRobotAudioBuffer(),
            () => Environment.TickCount64, () => sink, music);
        int consumed = 0;
        const uint state = EnrollmentMusicScope.SayNameMusic;
        try
        {
            var cancelled = new EnrollmentMusicScope();
            await session.RequestMusicStateAsync(state, false, 0, scope: cancelled);
            await session.StopMusicStateAsync(state, cancelled);
            session.UpdateMusic(Environment.TickCount64);
            await CompleteBlocks(32);
            Assert.All(sink.Submitted, block => Assert.False(Audible(block.Pcm)));

            var prior = new EnrollmentMusicScope();
            var current = new EnrollmentMusicScope();
            await session.RequestMusicStateAsync(state, false, 0, scope: prior);
            await session.RequestMusicStateAsync(state, false, 0, scope: current);
            await session.StopMusicStateAsync(state, prior);
            session.UpdateMusic(Environment.TickCount64);
            await CompleteBlocks(130);
            Assert.Contains(sink.Submitted.Skip(32), block => Audible(block.Pcm));

            await session.StopMusicStateAsync(state, current);
            await CompleteBlocks(200);
            Assert.All(sink.Submitted.TakeLast(10), block => Assert.False(Audible(block.Pcm)));
            Assert.Null(session.Failure);
        }
        finally { await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10)); }

        async Task CompleteBlocks(int total)
        {
            var until = DateTime.UtcNow.AddSeconds(15);
            while (consumed < total && DateTime.UtcNow < until && session.Failure is null)
            {
                var submitted = sink.Submitted;
                if (consumed < submitted.Length) sink.Complete(submitted[consumed++].Token);
                await Task.Delay(4);
            }
            Assert.Equal(total, consumed);
        }

        static bool Audible(byte[] pcm) => pcm.Any(value => value != 0);
    }

    [Fact]
    public void SerialDispatchStopWaitsForDetachedActionWithoutBlockingCaller()
    {
        var queue = new SerialAudioDispatchFactory().Create(2);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        var order = new List<int>();
        queue.After(0, () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(5)); lock (order) order.Add(1); });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            ((IWwiseDispatchStopFence)queue).StopAfterCurrent(() => { lock (order) order.Add(2); finished.Set(); });
            Assert.False(finished.IsSet);
        }
        finally { release.Set(); }
        Assert.True(finished.Wait(TimeSpan.FromSeconds(5)));
        lock (order) Assert.Equal(new[] { 1, 2 }, order);
        queue.Stop();
    }

    [Fact]
    public async Task SharedPendingClearSurvivesImmediateGenerationRetirement()
    {
        string? lib = ShippedLibraries.FindLibDir();
        if (lib is null) return;
        string meta = GraphRig.FindMeta() ?? throw new InvalidOperationException("shipped bank metadata missing");
        string archive = Path.Combine(WwiseAssets.SoundDir ?? throw new InvalidOperationException("audio archive missing"), "AudioAssets.zip");
        var sink = new FakeSink();
        var session = await NativeWwiseVoiceSession.OpenSharedAsync(lib, GraphRig.ReadBank(meta, "Init.bnk"),
            GraphRig.ReadBank(meta, "English(US)/Cozmo.bnk"), archive, new SpeechRobotAudioBuffer(), () => 100, () => sink);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RequestMusicStateAsync(0x99EA6572, false, 0));
        var first = session.BeginGeneration();
        await first.OfferAsync(new float[] { .25f }, 22050);
        Task clear = first.ClearPendingAsync();
        first.Dispose();
        var second = session.BeginGeneration();
        await second.OfferAsync(new float[] { -.25f }, 22050);
        await clear;
        await second.ClearPendingAsync();
        second.Dispose();
        await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(session.Failure);
    }

    // 2026-12-29 20:02 on the robot: a hiccup cut a spoken line after its words were handed over and before they were posted.
    // The clip had already closed the generation, so the action's own clear was refused, and every later sound failed with
    // "native voice data is already pending" until the bridge was restarted.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWordsOfferCutOffBeforeItsPostDoesNotBlockTheNextLine(bool stopped)
    {
        string? lib = ShippedLibraries.FindLibDir();
        if (lib is null) return;
        string meta = GraphRig.FindMeta() ?? throw new InvalidOperationException("shipped bank metadata missing");
        string archive = Path.Combine(WwiseAssets.SoundDir ?? throw new InvalidOperationException("audio archive missing"), "AudioAssets.zip");
        var session = await NativeWwiseVoiceSession.OpenSharedAsync(lib, GraphRig.ReadBank(meta, "Init.bnk"),
            GraphRig.ReadBank(meta, "English(US)/Cozmo.bnk"), archive, new SpeechRobotAudioBuffer(), () => 100, () => new FakeSink());
        var cut = session.BeginGeneration();
        await cut.OfferAsync(new float[] { .25f }, 22050);
        if (stopped) cut.StopAll(7); else cut.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() => cut.ClearPendingAsync());   // too late, as on the robot
        var next = session.BeginGeneration();
        await next.OfferAsync(new float[] { -.25f }, 22050);
        await next.ConfigureAsync(0x36089802, 0f);
        next.Dispose();
        await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(session.Failure);
    }

    [Fact]
    public async Task SharedGenerationRetiresOldPostsAndActiveCloseDrainsNativeOwner()
    {
        string? lib = ShippedLibraries.FindLibDir();
        if (lib is null) return;
        string meta = GraphRig.FindMeta() ?? throw new InvalidOperationException("shipped bank metadata missing");
        string archive = Path.Combine(WwiseAssets.SoundDir ?? throw new InvalidOperationException("audio archive missing"), "AudioAssets.zip");
        var fake = new FakeSink();
        var session = await NativeWwiseVoiceSession.OpenSharedAsync(lib, GraphRig.ReadBank(meta, "Init.bnk"),
            GraphRig.ReadBank(meta, "English(US)/Cozmo.bnk"), archive, new SpeechRobotAudioBuffer(), () => 100, () => fake);
        var old = session.BeginGeneration();
        await old.OfferAsync(new float[] { .25f, -.25f }, 22050);
        await old.ClearPendingAsync();
        var oldCallback = new Callback();
        uint oldPlaying = await Task.Run(() => old.PostEvent(0x74F0B3E1, 7, oldCallback));
        Assert.NotEqual(0u, oldPlaying);
        old.SetEventVolume(oldPlaying, 1);
        old.RenderAudio();
        old.StopAll(7);
        var next = session.BeginGeneration();
        Assert.Equal(0u, old.PostEvent(0x74F0B3E1, 7, new Callback()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => old.OfferAsync(new float[] { .25f }, 22050));
        uint playing = await Task.Run(() => next.PostEvent(0x74F0B3E1, 7, new Callback()));
        Assert.NotEqual(0u, playing);
        next.SetEventVolume(playing, 1);
        next.RenderAudio();
        Task closing = session.CloseAsync();
        int consumed = 0;
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!closing.IsCompleted && DateTime.UtcNow < until)
        {
            var submitted = fake.Submitted;
            if (consumed < submitted.Length) fake.Complete(submitted[consumed++].Token);
            await Task.Delay(10);
        }
        await closing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(oldCallback.Events);
        Assert.Null(session.Failure);
        Assert.True(fake.Disposed);
    }

    private sealed class Callback : IWwiseRobotAudioCallback
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<WwiseAudioCallbackType> Events = new();
        public void Invoke(WwiseAudioCallbackType type) => Events.Enqueue(type);
    }
    private sealed class FakeSink : IPlatformPcmSink
    {
        private readonly object _gate = new();
        private readonly AutoResetEvent _ready = new(false);
        private readonly Queue<ulong> _done = new();
        private readonly List<(ulong Token, byte[] Pcm)> _submitted = new();
        internal bool Disposed { get; private set; }
        public WaitHandle CompletionReady => _ready;
        public void Submit(ulong token, byte[] pcm)
        {
            lock (_gate) _submitted.Add((token, pcm.ToArray()));
        }
        public IReadOnlyList<ulong> DrainCompleted()
        {
            lock (_gate)
            {
                var done = _done.ToArray();
                _done.Clear();
                return done;
            }
        }
        internal (ulong Token, byte[] Pcm)[] Submitted { get { lock (_gate) return _submitted.ToArray(); } }
        internal void Complete(ulong token)
        {
            lock (_gate)
            {
                if (Disposed) return;
                _done.Enqueue(token);
                _ready.Set();
            }
        }
        public void Dispose() { lock (_gate) { Disposed = true; _ready.Dispose(); } }
    }

    [Fact]
    public async Task DeviceCompletionAloneReleasesGuestBlocksInOrder()
    {
        string? lib = ShippedLibraries.FindLibDir();
        if (lib is null) return;
        string meta = GraphRig.FindMeta() ?? throw new InvalidOperationException("shipped bank metadata missing");
        var fake = new FakeSink();
        var buffer = new SpeechRobotAudioBuffer();
        var session = await NativeWwiseVoiceSession.OpenAsync(lib, GraphRig.ReadBank(meta, "Init.bnk"),
            GraphRig.ReadBank(meta, "English(US)/Cozmo.bnk"), buffer, () => 100, () => fake);
        var first = fake.Submitted;
        Assert.Equal(4, first.Length);
        Assert.All(first, block => Assert.Equal(4096, block.Pcm.Length));
        Assert.Equal(4, first.Select(block => block.Token).Distinct().Count());
        // A command and elapsed wall time cannot consume a queued device block.
        await session.OfferAsync(new float[] { 0.25f, -0.25f }, 22050);
        Assert.Equal(4, fake.Submitted.Length);
        fake.Complete(first[0].Token);
        Assert.True(SpinWait.SpinUntil(() => fake.Submitted.Length > 4 || session.Failure is not null, TimeSpan.FromSeconds(10)));
        Assert.Null(session.Failure);
        var next = fake.Submitted;
        Assert.Equal(5, next.Length);
        Assert.True(next[4].Token > first[3].Token);
        await session.ClearPendingAsync();
        await session.CloseAsync();
        Assert.True(fake.Disposed);
    }

    [Fact]
    public async Task OutOfOrderCompletionFailsTheSession()
    {
        string? lib = ShippedLibraries.FindLibDir();
        if (lib is null) return;
        string meta = GraphRig.FindMeta() ?? throw new InvalidOperationException("shipped bank metadata missing");
        var fake = new FakeSink();
        var session = await NativeWwiseVoiceSession.OpenAsync(lib, GraphRig.ReadBank(meta, "Init.bnk"),
            GraphRig.ReadBank(meta, "English(US)/Cozmo.bnk"), new SpeechRobotAudioBuffer(), () => 100, () => fake);
        var blocks = fake.Submitted;
        Assert.Equal(4, blocks.Length);
        fake.Complete(blocks[1].Token);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.Finished.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.NotNull(session.Failure);
        Assert.True(fake.Disposed);
    }

    [Fact]
    public async Task StopRejectsAnEventDelayedUntilAfterStopAdmission()
    {
        string? lib = ShippedLibraries.FindLibDir();
        if (lib is null) return;
        string meta = GraphRig.FindMeta() ?? throw new InvalidOperationException("shipped bank metadata missing");
        var fake = new FakeSink();
        var buffer = new SpeechRobotAudioBuffer();
        var session = await NativeWwiseVoiceSession.OpenAsync(lib, GraphRig.ReadBank(meta, "Init.bnk"),
            GraphRig.ReadBank(meta, "English(US)/Cozmo.bnk"), buffer, () => 100, () => fake);
        await session.OfferAsync(new float[] { 0.25f, -0.25f }, 22050);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = new Callback();
        Task<uint> delayedPost = Task.Run(() =>
        {
            entered.SetResult();
            release.Wait();
            return session.PostEvent(0xBF0BACE1, 7, callback);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        session.StopAll(7);
        release.Set();
        Assert.Equal(0u, await delayedPost.WaitAsync(TimeSpan.FromSeconds(10)));
        await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(callback.Events);
        Assert.False(buffer.HasStream);
        Assert.Equal(0, session.PlatformCompletions.Count);
    }

    [Fact]
    public async Task FailedOpenWaitsForPlatformCleanup()
    {
        var fake = new FakeSink();
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => NativeWwiseVoiceSession.OpenAsync(missing,
            new byte[] { 1 }, new byte[] { 1 }, new SpeechRobotAudioBuffer(), () => 100, () => fake));
        Assert.True(fake.Disposed);
    }

    [Fact]
    public async Task ActiveCloseKeepsPumpingUntilNativeStopFinishes()
    {
        string? lib = ShippedLibraries.FindLibDir();
        if (lib is null) return;
        string meta = GraphRig.FindMeta() ?? throw new InvalidOperationException("shipped bank metadata missing");
        var fake = new FakeSink();
        var buffer = new SpeechRobotAudioBuffer();
        var session = await NativeWwiseVoiceSession.OpenAsync(lib, GraphRig.ReadBank(meta, "Init.bnk"),
            GraphRig.ReadBank(meta, "English(US)/Cozmo.bnk"), buffer, () => 100, () => fake);
        float scale = BitConverter.UInt32BitsToSingle(0x38000100);
        await session.OfferAsync(AcapelaTtsTests.ProbeSamples().Select(sample => sample * scale).ToArray(), 22050);
        var callback = new Callback();
        uint playing = session.PostEvent(0xBF0BACE1, 7, callback);
        session.SetEventVolume(playing, 1);
        session.RenderAudio();
        int consumed = 0;
        while (consumed < 20)
        {
            Assert.True(SpinWait.SpinUntil(() => fake.Submitted.Length > consumed || session.Failure is not null, TimeSpan.FromSeconds(10)));
            Assert.Null(session.Failure);
            fake.Complete(fake.Submitted[consumed++].Token);
        }
        Task close = session.CloseAsync();
        Assert.False(close.IsCompleted);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!close.IsCompleted && DateTime.UtcNow < deadline)
        {
            var submitted = fake.Submitted;
            if (consumed < submitted.Length) fake.Complete(submitted[consumed++].Token);
            else await Task.Delay(2);
        }
        await close.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(fake.Disposed);
        Assert.Equal(new[] { WwiseAudioCallbackType.Complete }, callback.Events.ToArray());
        Assert.True(session.PlatformCompletions.Count > 0);
    }
}
