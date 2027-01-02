using System.Diagnostics;
using SystemTools.Actions;
using SystemTools.Services;

namespace ActionSmoke;

internal static partial class Program
{
    private static async Task VersionTest(string root)
    {
        var config = Path.Combine(root, "config");
        var installed = Directory.CreateDirectory(Path.Combine(root, "plugin")).FullName;
        var metadata = Path.Combine(config, "version.json");
        var oldMetadata = Path.Combine(installed, "version.json");
        VersionCheckService.VersionChange Update(string version) =>
            VersionCheckService.UpdateVersion(config, installed, version);

        Check(Update("3.0.0.0") == VersionCheckService.VersionChange.FirstInstall, "First use not detected.");
        Check(!File.Exists(oldMetadata), "Wrote into the installation.");
        Check(Update("3.0.0.0") == VersionCheckService.VersionChange.None, "Repeated first use.");
        Check(Update("3.0.0.1") == VersionCheckService.VersionChange.Updated, "Upgrade not detected.");
        File.WriteAllText(oldMetadata, """{"Version":"3.0.0.0"}""");
        Check(Update("3.0.0.1") == VersionCheckService.VersionChange.None, "Legacy metadata replaced current record.");
        var legacy = Path.Combine(root, "legacy");
        Check(VersionCheckService.UpdateVersion(legacy, installed, "3.0.0.0") == VersionCheckService.VersionChange.None &&
            File.Exists(Path.Combine(legacy, "version.json")), "Same-version migration notified again.");
        using (File.Open(metadata, FileMode.Open, FileAccess.Read, FileShare.None))
            await Throws<IOException>(() => Task.FromResult(Update("3.0.0.2")));
        Check(Update("3.0.0.1") == VersionCheckService.VersionChange.None, "Locked metadata was overwritten.");
        File.WriteAllText(metadata, "{");
        Check(Update("3.0.0.2") == VersionCheckService.VersionChange.FirstInstall &&
              Update("3.0.0.2") == VersionCheckService.VersionChange.None, "Invalid metadata was not repaired once.");
    }

    private static async Task FlowStopTest(string root)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new CancellationTokenSource();
        async Task HostInterrupt()
        {
            await start.Task;
            await source.CancelAsync();
            await finish.Task;
        }
        var stop = ActionFlowExecutionConfirmationAction.RequestStopAsync(HostInterrupt, source.Token, _ => {});
        Check(!stop.IsCompleted, "Continued before cancellation.");
        start.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(2));
        Check(source.IsCancellationRequested && !finish.Task.IsCompleted, "Self-deadlock.");
        finish.SetResult();
    }

    private static Task ShutdownTest(string root)
    {
        long now = 0;
        var plan = new ShutdownCountdown(() => now);
        Check(!plan.TakeDue(true) && plan.Start(2) && plan.Read() == (120, 3000d), "Invalid initial state.");
        now = 60000;
        Check(plan.Read() == (60, 1500d) && !plan.TakeDue(), "Progress scale or early expiry.");
        Check(plan.Extend(1) && plan.Read() == (120, 3000d), "Extension did not reset progress.");
        now = 180000;
        Check(!plan.Extend(1) && plan.TakeDue() && !plan.TakeDue(true), "Duplicate expiry.");
        Check(plan.Start(int.MaxValue) && plan.Extend(int.MaxValue) && plan.Read().Seconds > int.MaxValue,
            "Overflow in minute conversion.");
        Check(plan.Cancel() && !plan.TakeDue(true) && plan.Read() == (0, 0d), "Canceled plan fired.");
        Check(plan.Start(1) && plan.TakeDue(true) && !plan.TakeDue(true), "Immediate request ran twice.");
        Check(plan.Start(1) && plan.Cancel(stopping: true) && !plan.Start(1) && !plan.TakeDue(true), "Plan survived exit.");
        return Task.CompletedTask;
    }

    private static async Task ProcessTest(string root)
    {
        static ProcessStartInfo Child(string flag)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add(flag);
            return start;
        }
        var result = await ExternalProcess.RunAsync(Child("--pipe-test"), TimeSpan.FromSeconds(8), default);
        Check(result.ExitCode == 7 && result.Output.EndsWith("out-end") && result.Error.EndsWith("err-end") &&
            result.Output.Length <= 16384 && result.Error.Length <= 16384, "Pipes were blocked, truncated incorrectly or unbounded.");
        await Throws<TimeoutException>(() => ExternalProcess.RunAsync(Child("--block"), TimeSpan.FromMilliseconds(500), default));
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Throws<OperationCanceledException>(() => ExternalProcess.RunAsync(Child("--block"), TimeSpan.FromSeconds(5), stop.Token));
    }

    private static async Task CommandTest(string root)
    {
        const string id = @"USB\VID_0123&PID_0001\Station 4";
        var start = DeviceOperations.DeviceCommand(id, true);
        Check(start.ArgumentList.SequenceEqual(new[] { "/enable-device", id }) &&
            start.FileName == Path.Combine(Environment.SystemDirectory, "pnputil.exe") && start.UseShellExecute,
            "Device tool argument mismatch.");
        foreach (var bad in new[] { "", "USB", @"USB\*\X", @"\not\a\device", "USB\\\\ID\\r\\n" })
            await Throws<ArgumentException>(() => { DeviceOperations.DeviceCommand(bad, false); return Task.CompletedTask; });

        const string camera = "Station \"A\" %4 & Cam";
        var folder = Path.Combine(root, "抓拍 %TEMP%");
        var cmd = CameraCaptureAction.CaptureCommand("ffmpeg.exe", camera, Path.Combine(folder, "frame.png"));
        Check(cmd.ArgumentList[cmd.ArgumentList.IndexOf("-i") + 1] == "video=" + camera &&
            cmd.WorkingDirectory == folder && cmd.ArgumentList.Last() == "frame.png" && !cmd.UseShellExecute,
            "Camera name must remain one input and the folder must be literal.");
        Check(!Directory.EnumerateFileSystemEntries(root).Any(), "A command wrote scripts on disk.");
    }
}
