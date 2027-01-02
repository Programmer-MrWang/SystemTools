using System.Security.Cryptography;
using SystemTools;
using SystemTools.Shared;
using SystemTools.Services;
using System.Reflection;

namespace AiCoreSmoke;

internal static partial class Program
{
    private static async Task TestFaceLifetimeAsync()
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        using var host = new FaceRecognitionRuntimeHost(() => new FaceRecognitionService("."),
            TimeSpan.FromMilliseconds(2));
        using var held = await host.AcquireAsync();
        Assert(held != null, "Cannot acquire test service.");
        var removed = false;
        Assert(!await host.TryUnloadAndRemoveAsync(() => removed = true) && !removed,
            "Uninstall must defer while the model is leased.");
        await Task.WhenAll(Enumerable.Range(0, 64).Select(async i =>
        {
            using var lease = await host.AcquireAsync();
            await Task.Yield();
            Assert(lease?.Service == held!.Service, "Overlapping leases lost the shared service.");
        }));
        host.Dispose();
        Assert(await host.AcquireAsync() == null && !await host.TryUnloadAsync(),
            "Host disposed an active lease or allowed a new one after shutdown.");
        held!.Dispose();
        Assert(await host.TryUnloadAsync(), "Final lease did not release.");
        using var timerHost = new FaceRecognitionRuntimeHost(() => new FaceRecognitionService("."),
            TimeSpan.FromMilliseconds(1));
        for (var i = 0; i < 100; i++) (await timerHost.AcquireAsync())!.Dispose();
        Assert(await timerHost.TryUnloadAsync(), "Reacquiring during idle cancellation broke unloading.");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var loading = new FaceRecognitionRuntimeHost(() =>
        {
            started.SetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            return new FaceRecognitionService(".");
        }, TimeSpan.Zero);
        var pending = loading.AcquireAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try { await Task.Run(loading.Dispose).WaitAsync(TimeSpan.FromSeconds(1)); }
        finally { release.Set(); }
        Assert(await pending == null, "Late model load survived shutdown.");

        using var camera = new CameraCaptureService();
        var gate = typeof(CameraCaptureService).GetField("_lifecycleLock", fields)!.GetValue(camera)!;
        var cancel = new CancellationTokenSource();
        var loop = Task.Run(() =>
        {
            if (!cancel.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(3))) throw new TimeoutException();
            lock (gate) { } // A failing Read must be able to reacquire this lock during Stop.
        });
        typeof(CameraCaptureService).GetField("_captureTask", fields)!.SetValue(camera, loop);
        typeof(CameraCaptureService).GetField("_cts", fields)!.SetValue(camera, cancel);
        await camera.StopAsync().WaitAsync(TimeSpan.FromMilliseconds(800));
        await loop;
        Assert(!camera.IsRunning, "Camera remained active after stop.");
        Assert(typeof(WindowsHelloService).GetMethod(nameof(WindowsHelloService.CheckSupportAsync))!
            .GetParameters()[0].DefaultValue is false, "PIN-only users must not require facial enrollment.");
    }

    private static async Task TestPackageTransferAsync()
    {
        byte[] valid = [1, 2, 3];
        var package = new TrustedPackages.Package(valid.Length, Convert.ToHexString(SHA256.HashData(valid)));
        using var dst = new MemoryStream();
        await TrustedPackages.CopyVerifiedAsync(new MemoryStream(valid), dst, package, _ => {}, default);
        Assert(dst.ToArray().SequenceEqual(valid), "Download changed the bytes.");
        foreach (var data in new byte[][] { [1,2], [1,2,4], [1,2,3,4] })
        {
            using var target = new MemoryStream();
            try
            {
                await TrustedPackages.CopyVerifiedAsync(new MemoryStream(data), target, package, _ => {}, default);
                throw new InvalidOperationException("Invalid transfer was accepted.");
            }
            catch (Exception ex) when (ex is SpeechPackageChecksumException or InvalidDataException) { }
            Assert(target.Length <= valid.Length, "Oversize transfer wrote excess bytes.");
        }

        try
        {
            await TrustedPackages.CopyVerifiedAsync(new MemoryStream(valid), Stream.Null, package, _ => {},
                new CancellationToken(canceled: true));
            throw new InvalidOperationException("Canceled transfer succeeded.");
        }
        catch (OperationCanceledException) { }

        var dir = CreateTempDir("StalePackages");
        try
        {
            var old = Directory.CreateDirectory(Path.Combine(dir, $".VoskWorker.extracting-{Guid.NewGuid():N}"));
            var backup = Directory.CreateDirectory(Path.Combine(dir, $".VoskWorker.backup-{Guid.NewGuid():N}"));
            var active = Path.Combine(dir, $".ffmpeg.{Guid.NewGuid():N}.downloading");
            var orphan = Path.Combine(dir, $".vosk-model-cn.{Guid.NewGuid():N}.downloading");
            File.WriteAllText(active, "active");
            File.WriteAllText(orphan, "stale");
            old.LastWriteTimeUtc = backup.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-3);
            File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-3));
            DependencyPaths.CleanupAbandonedDownloads(dir);
            Assert(!Directory.Exists(old.FullName) && !File.Exists(orphan), "Stale download not cleaned.");
            Assert(Directory.Exists(backup.FullName) && File.Exists(active), "Active download or backup deleted.");
        }
        finally { TryDeleteDir(dir); }

        foreach (var model in SystemToolsSettingsViewModel.SpeechRecognitionModels)
            Assert(TrustedPackages.Get(model.ExpectedMd5).Size > 0, "Missing trusted record.");
        Assert(TrustedPackages.Get(SpeechDependencyInstaller.VoskWorkerMd5).Sha256.Length == 64,
            "Missing worker SHA-256.");
    }
}
