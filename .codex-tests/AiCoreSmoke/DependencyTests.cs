using System.Security.Cryptography;
using SystemTools;
using SystemTools.Shared;

namespace AiCoreSmoke;

internal static partial class Program
{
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
