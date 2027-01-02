using Microsoft.Extensions.Logging.Abstractions;
using SystemTools.ConfigHandlers;
using SystemTools.Services;
using SystemTools.Shared;

namespace AiCoreSmoke;

internal static partial class Program
{
    private static async Task TestRealUpgradeAsync(string oldArchive, string newArchive, bool useCdn)
    {
        var folder = CreateTempDir("WorkerUpgrade");
        var previous = GlobalConstants.MainConfig;
        try
        {
            var target = Path.Combine(folder, "VoskWorker");
            var executable = Path.Combine(target, "SystemTools.VoskWorker.exe");
            const string id = SpeechDependencyInstaller.VoskWorkerMd5;
            const string old = "53542467479923f5889699d89e2c6dc3";
            void Seed()
            {
                TrustedPackages.VerifyFile(oldArchive, TrustedPackages.Get(old).Sha256);
                SpeechDependencyInstaller.InstallWorkerArchiveCore(oldArchive, folder, target, null,
                    SpeechDependencyInstaller.WorkerExtractionLimits, old);
                TrustedPackages.VerifyWorker(executable);
            }

            Seed();
            Assert(SpeechDependencyInstaller.NeedsDownloadedWorkerUpdate(target), "Prior release was treated as current.");
            TrustedPackages.VerifyFile(newArchive, TrustedPackages.Get(id).Sha256);
            using var server = new MockOpenAiServer();
            var localUrl = server.BaseUrl + "/worker.zip";
            var requests = 0;
            server.Handler = async context =>
            {
                var request = Interlocked.Increment(ref requests);
                using var data = File.OpenRead(newArchive);
                context.Response.ContentLength64 = data.Length;
                if (request == 1)
                {
                    // A same-size bad response must fail before touching the installed worker.
                    context.Response.OutputStream.WriteByte((byte)(data.ReadByte() ^ 1));
                }
                await data.CopyToAsync(context.Response.OutputStream);
                context.Response.Close();
            };
            var stopped = 0;
            Task TryInstall(bool canSwap) => SpeechDependencyInstaller.DownloadAndInstallWorkerAsync(
                localUrl, id, folder, target, () => { stopped++; return Task.CompletedTask; }, null, default, () => canSwap);
            await AssertThrowsAsync<SpeechPackageChecksumException>(() => TryInstall(true), "Bad ZIP was accepted.");
            await AssertThrowsAsync<SpeechWorkerBusyException>(() => TryInstall(false), "Busy worker replacement not deferred.");
            Assert(stopped == 0 && SpeechDependencyInstaller.ReadInstalledWorkerPackageMd5(target) == old,
                "Bad ZIP or busy worker changed the prior installation.");
            TrustedPackages.VerifyWorker(executable);

            var url = useCdn ? SpeechDependencyInstaller.VoskWorkerUrl : localUrl;
            await SpeechDependencyInstaller.DownloadAndInstallWorkerAsync(url, id, folder, target, () =>
            {
                stopped++;
                return Task.CompletedTask;
            }, null, default);
            Assert(requests == (useCdn ? 2 : 3) && stopped == 1, "Manual update source or stop sequence mismatch.");
            TrustedPackages.VerifyWorker(executable);
            Assert(SpeechDependencyInstaller.ReadInstalledWorkerPackageMd5(target) == id, "Manual update marker missing.");
            Seed();
            using var config = new MainConfigHandler(Path.Combine(folder, "config"));
            config.Data.LastVoskWorkerAutoUpdateAttemptMd5 = old;
            using var speech = new VoskSpeechService(NullLogger<VoskSpeechService>.Instance);
            using var updater = new VoskWorkerAutoUpdateService(config, speech, NullLogger<VoskWorkerAutoUpdateService>.Instance,
                () => folder, () => target, url, id, TimeSpan.Zero);
            Assert(await updater.RunOnceAsync() && !await updater.RunOnceAsync() && requests == (useCdn ? 2 : 4),
                "Silent upgrade did not run exactly once.");
            Assert(config.Data.LastVoskWorkerAutoUpdateAttemptMd5 == id &&
                SpeechDependencyInstaller.IsDownloadedWorkerUpToDate(target, id), "Wrong silent upgrade marker.");
            TrustedPackages.VerifyWorker(executable);
            var native = Path.Combine(target, "onnxruntime.dll");
            using (var output = File.OpenWrite(native)) output.WriteByte(0);
            try { TrustedPackages.VerifyWorker(executable); throw new Exception("Corrupted DLL accepted."); }
            catch (InvalidDataException) { }
            Assert(!Directory.EnumerateFileSystemEntries(folder, ".VoskWorker.*").Any(), "Abandoned staging files.");
        }
        finally { GlobalConstants.MainConfig = previous; TryDeleteDir(folder); }
    }
}
