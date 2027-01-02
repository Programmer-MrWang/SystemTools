using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SystemTools.Services;

internal sealed record ProcessResult(int ExitCode, string Output, string Error)
{
    internal void EnsureSuccess(string operation)
    {
        if (ExitCode != 0)
            throw new InvalidOperationException($"{operation}失败（退出码 {ExitCode}）。{Error.Trim()}");
    }
}

internal static class ExternalProcess
{
    private const int MaxOutputChars = 16384;

    internal static ProcessStartInfo SystemTool(string name, params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, name))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    internal static async Task<ProcessResult> RunAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var redirect = !start.UseShellExecute;
        start.RedirectStandardError = start.RedirectStandardOutput = redirect;
        using var process = new Process { StartInfo = start };
        // ShellExecute may wait for the user to accept or dismiss a Windows consent prompt.
        if (!await Task.Run(process.Start, token).ConfigureAwait(false))
            throw new InvalidOperationException($"无法启动 {Path.GetFileName(start.FileName)}。");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var pending = deadline.Token;
        var output = redirect ? DrainAsync(process.StandardOutput, pending) : Task.FromResult("");
        var error = redirect ? DrainAsync(process.StandardError, pending) : Task.FromResult("");
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(pending), output, error)
                .WaitAsync(pending).ConfigureAwait(false);
            return new ProcessResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or TimeoutException or NotSupportedException)
            {
                Debug.WriteLine(ex.Message);
            }
            token.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(start.FileName)} 等待超时。");
        }
    }

    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken token)
    {
        // Keep the diagnostic tail bounded while draining both pipes until EOF.
        var buffer = new char[4096];
        var text = new StringBuilder();
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) break;
            text.Append(buffer, 0, count);
            if (text.Length > MaxOutputChars) text.Remove(0, text.Length - MaxOutputChars);
        }
        return text.ToString();
    }
}
