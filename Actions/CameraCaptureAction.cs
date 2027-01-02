using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Settings;
using SystemTools.Shared;
using SystemTools.Services;

namespace SystemTools.Actions;

[ActionInfo("SystemTools.CameraCapture", "摄像头抓拍", "\uE39E", false)]
public class CameraCaptureAction(ILogger<CameraCaptureAction> logger) : ActionBase<CameraCaptureSettings>
{
    private readonly ILogger<CameraCaptureAction> _logger = logger;

    internal static ProcessStartInfo CaptureCommand(string ffmpeg, string device, string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(device);
        if (device.IndexOfAny(['\r', '\n', '\0']) >= 0 || device.Contains(":audio=", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("摄像头名称无效。", nameof(device));
        var start = new ProcessStartInfo(ffmpeg)
        {
            WorkingDirectory = Path.GetDirectoryName(destination)!,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // Keep percent signs and other characters in the directory out of image2's
        // numbered output pattern. One DirectShow name is one argument.
        foreach (var arg in new[] { "-nostdin", "-loglevel", "error", "-f", "dshow", "-i",
                     "video=" + device, "-frames:v", "1", "-n", Path.GetFileName(destination) })
            start.ArgumentList.Add(arg);
        return start;
    }

    protected override async Task OnInvoke()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Settings.SaveFolder);
        var folder = Path.GetFullPath(Settings.SaveFolder);
        var temporary = Path.Combine(folder, $".capture-{Guid.NewGuid():N}.png");
        var ffmpeg = DependencyPaths.GetFfmpegPath();
        var start = CaptureCommand(ffmpeg, Settings.DeviceName, temporary);
        var token = InterruptCancellationToken;
        using var verified = await Task.Run(() => TrustedPackages.OpenVerified(ffmpeg,
            TrustedPackages.Get(TrustedPackages.FfmpegId).Sha256), token);
        Directory.CreateDirectory(folder);
        try
        {
            var result = await ExternalProcess.RunAsync(start, TimeSpan.FromSeconds(30), token);
            result.EnsureSuccess("摄像头抓拍");
            token.ThrowIfCancellationRequested();
            if (!File.Exists(temporary) || new FileInfo(temporary).Length == 0)
                throw new IOException("摄像头没有返回有效画面。");
            var output = Path.Combine(folder, $"摄像头抓拍{DateTime.Now:yyyy-MM-dd-HH-mm-ss-fff}.png");
            File.Move(temporary, output);
            _logger.LogInformation("摄像头抓拍成功 {Path}", output);
        }
        finally { FaceDependencyInstaller.TryDeleteFile(temporary); }

        await base.OnInvoke();
    }
}
