using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SystemTools.Shared;

// Legacy MD5 strings remain package IDs for saved settings and CDN filenames.
// Trust comes exclusively from SHA-256 values embedded at build time.
internal static class TrustedPackages
{
    internal const string FfmpegId = "f94fcfa40c9de41d6df09566a51e3130";

    internal sealed record Package(long Size, string Sha256);
    private sealed record Catalog(Dictionary<string, Package> Archives,
        Dictionary<string, Dictionary<string, string>> WorkerFiles,
        Dictionary<string, string> CommonFiles);

    private static readonly Catalog Packages = Load();
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static Catalog Load()
    {
        using var stream = typeof(TrustedPackages).Assembly.GetManifestResourceStream("SystemTools.TrustedPackages.json")
            ?? throw new InvalidDataException("缺少依赖校验清单。");
        return JsonSerializer.Deserialize<Catalog>(stream) ?? throw new InvalidDataException("依赖校验清单无效。");
    }

    internal static Package Get(string id) =>
        Packages.Archives.TryGetValue(id.ToLowerInvariant(), out var package)
            ? package : throw new InvalidDataException("当前版本没有这个依赖包的校验信息。");

    internal static async Task DownloadAsync(string url, string id, string path, TimeSpan timeout,
        Action<double> report, CancellationToken cancellationToken)
    {
        var expected = Get(id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        try
        {
            using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long advertised && advertised != expected.Size)
                throw new InvalidDataException("下载包大小与发布记录不一致，已停止下载。");
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await CopyVerifiedAsync(input, output, expected, report, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("下载超时，请检查网络后重试。", ex);
        }
    }

    internal static async Task CopyVerifiedAsync(Stream input, Stream output, Package expected,
        Action<double> report, CancellationToken token)
    {
        var buffer = new byte[65536];
        long total = 0;
        long lastTick = Environment.TickCount64 - 100;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(90));
            var count = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            idle.CancelAfter(Timeout.Infinite);
            if (count == 0) break;
            total += count;
            if (total > expected.Size) throw new InvalidDataException("下载内容超出发布包大小。");
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            var now = Environment.TickCount64;
            if (now - lastTick >= 100 || total == expected.Size)
            {
                report(total * 100d / expected.Size);
                lastTick = now;
            }
        }

        if (total != expected.Size || !Matches(hash.GetHashAndReset(), expected.Sha256))
            throw new SpeechPackageChecksumException("下载内容不完整或 SHA-256 校验失败，请重新下载。");
    }

    private static bool Matches(byte[] actual, string expected) =>
        string.Equals(Convert.ToHexString(actual), expected, StringComparison.OrdinalIgnoreCase);

    internal static void VerifyFile(string path, string expected)
    {
        using var verified = OpenVerified(path, expected);
    }

    internal static FileStream OpenVerified(string path, string expected)
    {
        var file = File.OpenRead(path);
        try
        {
            if (!Matches(SHA256.HashData(file), expected))
                throw new InvalidDataException($"{Path.GetFileName(path)} 完整性校验失败，请重新安装。");
            file.Position = 0;
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal static void VerifyWorker(string path)
    {
        var folder = Path.GetDirectoryName(path)!;
        var dll = Path.Combine(folder, "SystemTools.VoskWorker.dll");
        using var stream = File.OpenRead(dll);
        var entryHash = SHA256.HashData(stream);
        var version = Packages.WorkerFiles.Values.FirstOrDefault(
            set => set.TryGetValue("SystemTools.VoskWorker.dll", out var expected) && Matches(entryHash, expected));
        if (version == null) throw new InvalidDataException("语音识别服务版本未知，请重新下载。");

        // The version marker is only an update hint. Check every executable dependency,
        // including native libraries and runtime configuration, before each new process.
        foreach (var (name, sha256) in Packages.CommonFiles.Concat(version))
        {
            if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
            VerifyFile(Path.Combine(folder, name), sha256);
        }
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(file);
            if (Path.GetExtension(name).ToLowerInvariant() is ".dll" or ".exe" or ".json" &&
                !Packages.CommonFiles.ContainsKey(name) && !version.ContainsKey(name))
                throw new InvalidDataException($"语音识别目录存在额外的程序文件 {name}，请重新安装。");
        }
    }
}
