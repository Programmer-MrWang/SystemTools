using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SystemTools.Services;

internal static class DeviceOperations
{
    internal static ProcessStartInfo DeviceCommand(string deviceId, bool enable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var id = deviceId.Trim();
        if (id.StartsWith('-') || id.IndexOfAny(['/', '"', '*', '?']) >= 0 || id.Any(char.IsControl) ||
            id.Split('\\') is not { Length: 3 } parts || parts.Any(p => string.IsNullOrWhiteSpace(p) || p is "." or ".."))
            throw new ArgumentException("请输入一个完整的设备实例 ID。", nameof(deviceId));

        var start = ExternalProcess.SystemTool("pnputil.exe", enable ? "/enable-device" : "/disable-device", id);
        start.UseShellExecute = true;
        start.Verb = "runas";
        start.WindowStyle = ProcessWindowStyle.Hidden;
        return start;
    }

    internal static Task SetDeviceAsync(string id, bool enable, CancellationToken token) =>
        ChangeAsync(DeviceCommand(id, enable), token);

    internal static Task SetMouseAsync(bool enable, CancellationToken token)
    {
        // Fixed scripts only. Do not interpolate workflow data or depend on writable
        // batch files in the plugin directory. The separate recovery shortcut is kept.
        const string enableMouse = "$ErrorActionPreference='Stop'; Get-PnpDevice -Class Mouse | Enable-PnpDevice -Confirm:$false";
        const string disableMouse = "$ErrorActionPreference='Stop'; Get-PnpDevice -Class Mouse -PresentOnly | Disable-PnpDevice -Confirm:$false";
        var start = ExternalProcess.SystemTool(@"WindowsPowerShell\v1.0\powershell.exe",
            "-NoProfile", "-NonInteractive", "-Command", enable ? enableMouse : disableMouse);
        start.UseShellExecute = true;
        start.Verb = "runas";
        start.WindowStyle = ProcessWindowStyle.Hidden;
        return ChangeAsync(start, token);
    }

    private static async Task ChangeAsync(ProcessStartInfo command, CancellationToken token)
    {
        var result = await ExternalProcess.RunAsync(command, TimeSpan.FromMinutes(2), token).ConfigureAwait(false);
        if (result.ExitCode == 3010) throw new InvalidOperationException("设备状态已更改，需要重启 Windows 才能生效。");
        result.EnsureSuccess("更改设备状态");
    }
}
