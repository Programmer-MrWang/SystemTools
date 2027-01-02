using System.Diagnostics;
using SystemTools.Actions;
using SystemTools.Services;

namespace ActionSmoke;

internal static partial class Program
{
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
