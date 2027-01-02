using NAudio.Wave;
using Worker = SystemTools.VoskWorker.Program;
using SystemTools.VoskWorker;

namespace VoskWorkerSmoke;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main()
    {
        await RunAsyncTest("P1-2A OnlineFbank(dither=0) handles silence without NaN/Infinity", TestDitherZeroSilenceStabilityAsync);
        await RunAsyncTest("P1-2B Natural pause seals segment and resets feature buffer", TestNaturalPauseSegmentationAsync);
        await RunAsyncTest("P1-2C Soft limit pause seals at 15s and hard limit splits at <=20s lowest RMS", TestSoftAndHardLimitSegmentationAsync);
        await RunAsyncTest("P1-2D Pure silence >20s drops buffer with zero inference calls", TestPureSilenceDropAsync);
        await RunAsyncTest("P1-2E Stale partial from sealed segment is discarded", TestStalePartialDiscardedAsync);

        await RunAsyncTest("Final drain includes segments arriving as a consumer exits", TestFinalDrainAsync);
        await RunAsyncTest("Segment inference does not block the audio callback", TestCallbackIsolationAsync);
        await RunAsyncTest("Discard and failed partial wait for the last inference", TestDiscardAndFailureAsync);
        await RunAsyncTest("Missing recording-stopped event and open failure release resources", TestDriverAsync);
        await RunAsyncTest("Burst overload reports an error without silently evicting segments", TestOverloadAsync);

        Console.WriteLine($"Summary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunAsyncTest(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static byte[] CreatePcmChunk(int milliseconds, short amplitude)
    {
        var sampleCount = SenseVoiceRecognitionModel.SenseVoiceRecognitionSession.SampleRate * milliseconds / 1000;
        var bytes = new byte[sampleCount * sizeof(short)];
        for (var i = 0; i < sampleCount; i++)
        {
            // Alternating sine-like signal gives deterministic RMS when amplitude > 0.
            var sample = amplitude == 0
                ? (short)0
                : (short)(amplitude * Math.Sin(2 * Math.PI * 440 * i / 16000.0));
            BitConverter.TryWriteBytes(bytes.AsSpan(i * sizeof(short), sizeof(short)), sample);
        }

        return bytes;
    }

    private static async Task TestDitherZeroSilenceStabilityAsync()
    {
        var recognizeCalls = 0;
        using var session = new SenseVoiceRecognitionModel.SenseVoiceRecognitionSession(
            (_, _) =>
            {
                recognizeCalls++;
                return Task.FromResult("ok");
            });

        // Feed 0.5s speech then 0.5s silence so snapshot actually emits features.
        session.AcceptAudio(CreatePcmChunk(500, 3000));
        session.AcceptAudio(CreatePcmChunk(500, 0));
        var (features, frameCount, _) = session.SnapshotFeaturesForTest(final: false);
        Assert(frameCount > 0, "Expected non-zero feature frames.");
        Assert(features.All(v => !float.IsNaN(v) && !float.IsInfinity(v)),
            "OnlineFbank(dither=0) must never produce NaN or Infinity.");

        var finalText = await session.GetFinalTextAsync();
        Assert(finalText == "ok" && recognizeCalls == 1, $"Unexpected final result: '{finalText}', calls={recognizeCalls}");
    }

    private static async Task TestNaturalPauseSegmentationAsync()
    {
        var frameCounts = new List<int>();
        using var session = new SenseVoiceRecognitionModel.SenseVoiceRecognitionSession(
            (_, count) =>
            {
                frameCounts.Add(count);
                return Task.FromResult($"seg-{frameCounts.Count}");
            });

        // 2.0s speech + 1.2s silence => total 3.2s >= 3.0s and silence >= 1.2s -> seals segment right on chunk 12!
        for (var i = 0; i < 20; i++) session.AcceptAudio(CreatePcmChunk(100, 3000));
        for (var i = 0; i < 12; i++) session.AcceptAudio(CreatePcmChunk(100, 0));

        Assert(session.HasPendingSegments, "Natural pause after 3.2s should seal a pending segment.");
        Assert(session.CurrentFeatureFrameCount == 0,
            $"Feature buffer should reset to 0 right after seal, got {session.CurrentFeatureFrameCount} frames.");
        Assert(session.ActiveSegmentId == 1, $"Expected ActiveSegmentId=1, got {session.ActiveSegmentId}.");

        // One trailing 100ms silence chunk starts a fresh buffer (~8 frames) with no new segment.
        session.AcceptAudio(CreatePcmChunk(100, 0));
        Assert(session.CurrentFeatureFrameCount < 15 && session.PendingSegmentCount == 1,
            $"Unexpected post-seal buffer state: frames={session.CurrentFeatureFrameCount}, pending={session.PendingSegmentCount}");

        var text = await session.RecognizeNextSegmentAsync();
        Assert(text == "seg-1", $"Expected 'seg-1', got '{text}'.");
        Assert(!session.HasPendingSegments, "No pending segments should remain.");
        Assert(frameCounts.Count == 1 && frameCounts[0] > 250 && frameCounts[0] < 400,
            $"Unexpected sealed frame count: {string.Join(",", frameCounts)}");
    }

    private static async Task TestSoftAndHardLimitSegmentationAsync()
    {
        var softFrameCounts = new List<int>();
        using (var softSession = new SenseVoiceRecognitionModel.SenseVoiceRecognitionSession(
                   (_, count) =>
                   {
                       softFrameCounts.Add(count);
                       return Task.FromResult("soft");
                   }))
        {
            // 15.0s continuous speech + 0.4s silence -> soft limit seal (>=15s, silence >=0.35s)
            for (var i = 0; i < 150; i++) softSession.AcceptAudio(CreatePcmChunk(100, 3000));
            Assert(!softSession.HasPendingSegments, "Should not seal before silence or hard limit.");
            for (var i = 0; i < 4; i++) softSession.AcceptAudio(CreatePcmChunk(100, 0));
            Assert(softSession.HasPendingSegments, "Soft limit with 0.4s pause must seal segment.");
            await softSession.RecognizeNextSegmentAsync();
            Assert(softFrameCounts[0] <= 1600, $"Soft sealed segment too large: {softFrameCounts[0]} frames.");
        }

        var hardFrameCounts = new List<int>();
        using (var hardSession = new SenseVoiceRecognitionModel.SenseVoiceRecognitionSession(
                   (_, count) =>
                   {
                       hardFrameCounts.Add(count);
                       return Task.FromResult("hard");
                   }))
        {
            // 19.0s loud + 0.2s quiet + 1.2s loud => hard limit at 20.4s splits near the quiet dip (~19.2s)
            for (var i = 0; i < 190; i++) hardSession.AcceptAudio(CreatePcmChunk(100, 4000));
            for (var i = 0; i < 2; i++) hardSession.AcceptAudio(CreatePcmChunk(100, 600)); // still >= 450, lowest RMS in lookback
            for (var i = 0; i < 12; i++) hardSession.AcceptAudio(CreatePcmChunk(100, 4000));

            Assert(hardSession.HasPendingSegments, "Hard limit (20s continuous speech) must split and enqueue segment.");
            Assert(hardSession.CurrentFeatureFrameCount > 0 && hardSession.CurrentFeatureFrameCount < 300,
                $"Expected short tail retained after lowest-RMS split, got {hardSession.CurrentFeatureFrameCount} frames.");
            await hardSession.RecognizeNextSegmentAsync();
            Assert(hardFrameCounts[0] <= 2050,
                $"Hard split segment must stay <= ~20s (got {hardFrameCounts[0]} frames).");
        }
    }

    private static async Task TestPureSilenceDropAsync()
    {
        var calls = 0;
        using var session = new SenseVoiceRecognitionModel.SenseVoiceRecognitionSession(
            (_, _) =>
            {
                calls++;
                return Task.FromResult("unexpected");
            });

        // Feed 21 seconds of pure silence (in 0.5s chunks).
        for (var i = 0; i < 42; i++)
        {
            session.AcceptAudio(CreatePcmChunk(500, 0));
        }

        Assert(!session.HasPendingSegments, "Pure silence must never enqueue a segment.");
        Assert(session.CurrentFeatureFrameCount < 200,
            $"Pure silence buffer should have been dropped at 20s, got {session.CurrentFeatureFrameCount} frames.");
        Assert(!session.TryBeginPartialRecognition(), "Pure silence must skip partial recognition.");
        var final = await session.GetFinalTextAsync();
        Assert(string.IsNullOrEmpty(final) && calls == 0,
            $"Expected zero inference calls on pure silence, got calls={calls}, final='{final}'.");
    }

    private static async Task TestStalePartialDiscardedAsync()
    {
        var partialEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePartial = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var session = new SenseVoiceRecognitionModel.SenseVoiceRecognitionSession(
            async (_, _) =>
            {
                partialEntered.TrySetResult(true);
                await releasePartial.Task;
                return "stale-text";
            });

        // 2.0s speech triggers partial eligibility.
        for (var i = 0; i < 20; i++) session.AcceptAudio(CreatePcmChunk(100, 3000));
        Assert(session.TryBeginPartialRecognition(), "Partial recognition should begin after 2s speech.");
        var partialTask = session.GetPartialTextAsync();
        await partialEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // While partial is running, 1.3s silence seals segment and bumps ActiveSegmentId!
        for (var i = 0; i < 13; i++) session.AcceptAudio(CreatePcmChunk(100, 0));
        Assert(session.ActiveSegmentId == 1, "Segment should have rolled over to ID 1.");

        releasePartial.TrySetResult(true);
        var partialResult = await partialTask;
        Assert(partialResult is null, $"Expected stale partial to be discarded, got '{partialResult}'.");
    }

    private static async Task TestFinalDrainAsync()
    {
        var model = new ProbeRecognizer { Pending = 1 };
        using var session = new Worker.CaptureSession(1, model, () => new FakeAudio());
        var drained = NewSignal();
        var release = NewSignal();
        session.TryStartSegmentCommit(async () =>
        {
            await session.RecognizeNextSegmentAsync();
            drained.TrySetResult(true);
            await release.Task;
        });
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(3));
        model.Pending = 2;
        var finish = session.FinishRecognitionAsync(async () => { await session.RecognizeNextSegmentAsync(); });
        Assert(!finish.IsCompleted, "Previous consumer still owns a segment.");
        release.SetResult(true);
        Assert(await finish.WaitAsync(TimeSpan.FromSeconds(3)) == "tail" && model.Committed == 3 &&
               model.Pending == 0 && model.FinalCalls == 1, "Every queued segment must precede one final result.");
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task TestCallbackIsolationAsync()
    {
        using var release = new ManualResetEventSlim();
        var entered = NewSignal();
        var model = new ProbeRecognizer
        {
            Pending = 1,
            Infer = () =>
            {
                entered.SetResult(true);
                if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
            }
        };
        using var session = new Worker.CaptureSession(2, model, () => new FakeAudio());
        session.TryStartSegmentCommit(async () => { await session.RecognizeNextSegmentAsync(); });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            await Task.Run(() => session.Recognize([0, 0])).WaitAsync(TimeSpan.FromSeconds(2));
            Assert(model.AudioPackets == 1, "Audio must be accepted while native inference is busy.");
        }
        finally
        {
            release.Set();
            await session.WaitForRecognitionAsync();
        }
    }

    private static async Task TestDiscardAndFailureAsync()
    {
        foreach (var fail in new[] { false, true })
        {
            var release = NewSignal();
            var model = new ProbeRecognizer { Pending = 1 };
            using var session = new Worker.CaptureSession(3, model, () => new FakeAudio());
            session.TryStartSegmentCommit(() => release.Task);
            if (fail) session.TryStartPartialRecognition(() => Task.FromException(new InvalidOperationException("test")));
            var request = session.RequestStop(Worker.CaptureStopMode.Finish);
            var discard = session.RequestStop(Worker.CaptureStopMode.Discard);
            Assert(request.ShouldStart && !discard.ShouldStart && request.Completion == discard.Completion,
                "Duplicate stop and cancel must share completion.");
            var finish = session.FinishRecognitionAsync(() => throw new InvalidOperationException("Unexpected drain"));
            var join = session.WaitForRecognitionAsync(finish);
            Assert(!join.IsCompleted && !session.TryCommitFinish() && !model.Disposed,
                "Discard must not dispose during inference or commit final.");
            release.SetResult(true);
            await join.WaitAsync(TimeSpan.FromSeconds(3));
            Assert(model.FinalCalls == 0, "Canceled capture must suppress final.");
        }
    }

    private static async Task TestDriverAsync()
    {
        var model = new ProbeRecognizer();
        try
        {
            using var unused = new Worker.CaptureSession(4, model, () => throw new IOException("No device"));
            throw new Exception("Device open should fail.");
        }
        catch (IOException)
        {
            Assert(model.Disposed, "Failed device open must release recognizer.");
        }

        var device = new FakeAudio { IgnoreStop = true };
        using (var session = new Worker.CaptureSession(5, new ProbeRecognizer(), () => device,
                   TimeSpan.FromMilliseconds(50)))
        {
            session.Start();
            await session.StopAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        await device.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static Task TestOverloadAsync()
    {
        using var session = new SenseVoiceRecognitionModel.SenseVoiceRecognitionSession((_, _) => Task.FromResult("ok"));
        var voiced = CreatePcmChunk(2000, 3000);
        var silent = CreatePcmChunk(1300, 0);
        try
        {
            for (var i = 0; i < 17; i++)
            {
                session.AcceptAudio(voiced);
                session.AcceptAudio(silent);
            }
            throw new Exception("A full segment queue should signal overload.");
        }
        catch (InvalidOperationException)
        {
            Assert(session.PendingSegmentCount == 16, "Already sealed segments must not be evicted.");
        }
        return Task.CompletedTask;
    }

    private sealed class FakeAudio : IWaveIn
    {
        public WaveFormat WaveFormat { get; set; } = new(16000, 16, 1);
        public bool IgnoreStop { get; init; }
        public TaskCompletionSource<bool> Disposed { get; } = NewSignal();
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;
        public void StartRecording() => DataAvailable?.Invoke(this, new WaveInEventArgs(new byte[320], 320));
        public void StopRecording()
        {
            if (!IgnoreStop) RecordingStopped?.Invoke(this, new StoppedEventArgs());
        }
        public void Dispose() => Disposed.TrySetResult(true);
    }

    private sealed class ProbeRecognizer : IRecognitionSession
    {
        internal int Pending;
        internal int Committed;
        internal int FinalCalls;
        internal int AudioPackets;
        internal bool Disposed;
        internal Action? Infer;
        public bool HasPendingSegments => Pending > 0;
        public WorkerMessage? AcceptAudio(byte[] audio) { AudioPackets++; return null; }
        public bool TryBeginPartialRecognition() => true;
        public Task<string?> GetPartialTextAsync() => Task.FromResult<string?>(null);
        public Task<string?> RecognizeNextSegmentAsync()
        {
            Infer?.Invoke();
            Pending--;
            Committed++;
            return Task.FromResult<string?>("segment");
        }
        public Task<string> GetFinalTextAsync() { FinalCalls++; return Task.FromResult("tail"); }
        public void Dispose() => Disposed = true;
    }
}
