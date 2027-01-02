using System.Text.Json;
using SystemTools.Actions;
using SystemTools.Settings;
using SystemTools.Shared;

namespace ActionSmoke;

internal static partial class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--pipe-test"])
        {
            Console.Error.Write(new string('e', 512 * 1024) + "err-end");
            Console.Out.Write(new string('o', 512 * 1024) + "out-end");
            return 7;
        }
        if (args is ["--block"]) { await Task.Delay(TimeSpan.FromSeconds(30)); return 0; }

        await Run("SuperAutoIsland file reader rejects oversize input", async root =>
        {
            var file = Write(Path.Combine(root, "sample.txt"), "课表数据");
            Check(await SystemTools.Services.Automations.ReadFileDataBlock.ReadTextAsync(file) == "课表数据", "Text mismatch.");
            using (var writer = File.OpenWrite(file)) writer.SetLength(8 * 1024 * 1024 + 1);
            await Throws<InvalidDataException>(() => SystemTools.Services.Automations.ReadFileDataBlock.ReadTextAsync(file));
        });
        await Run("Version metadata migrates to config and only notifies once", VersionTest);
        await Run("Per-item undo works with repeated targets and cloned action-set IDs", SnapshotTest);
        await Run("Workflow lookup survives sorting, deletion, duplicate names and older settings", LookupTest);
        await Run("Shortcut cancellation releases modifiers and clipboard failures stop typing", InputTest);
        await Run("Volume clamps and audio paths preserve Chinese and literal escapes", AudioTest);
        await Run("Stopping a workflow waits for cancellation without joining itself", FlowStopTest);
        await Run("Advanced shutdown handles extension, cancellation, exit and one-shot deadlines", ShutdownTest);
        await Run("External processes drain large pipes, limit diagnostics and stop on timeout", ProcessTest);
        await Run("Camera and PnP device names stay independent arguments", CommandTest);
        await Run("Old copy/move settings merge by default", Defaults);
        await Run("Directory merge preserves target-only files, nested and empty folders", Merge);
        await Run("Move skip and rename retain skipped data and remove only verified originals", Conflicts);
        await Run("Locked, canceled and conflicting transfers preserve both inputs", Failures);
        await Run("A late replacement failure rolls back the whole batch", LateFailure);
        await Run("Source overlap and roots are rejected and deletion treats paths literally", Bounds);
        Console.WriteLine($"Summary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task Run(string name, Func<string, Task> test)
    {
        var tmp = Directory.CreateTempSubdirectory("SystemTools-ActionSmoke-");
        try
        {
            await test(tmp.FullName);
            Check(!tmp.EnumerateFileSystemInfos(".SystemTools-transfer-*", SearchOption.AllDirectories).Any(),
                "Staging data left after a completed operation.");
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
        finally { tmp.Delete(true); }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static async Task Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private static string Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static Task Transfer(string from, string to, bool move = false, FileConflictPolicy policy = FileConflictPolicy.Replace,
        CancellationToken token = default) =>
        FileTransfer.ExecuteAsync(from, to, Directory.Exists(from) ? "文件夹" : "文件", policy, move, token);

    private static async Task Defaults(string root)
    {
        const string json = """{"operationType":"文件夹","sourcePath":"example","destinationPath":"target"}""";
        Check(JsonSerializer.Deserialize<CopySettings>(json)!.ConflictPolicy == FileConflictPolicy.Replace &&
              JsonSerializer.Deserialize<MoveSettings>(json)!.ConflictPolicy == FileConflictPolicy.Replace,
              "Old workflow defaults changed.");
        var from = Write(Path.Combine(root, "测试 %TEMP% & a.txt"), "new");
        var to = Write(Path.Combine(root, "destination", "a.txt"), "old");
        await Transfer(from, to);
        Check(File.Exists(from) && File.ReadAllText(to) == "new", "Copy failed.");
        File.WriteAllText(from, "newer");
        await Transfer(from, to, true);
        Check(!File.Exists(from) && File.ReadAllText(to) == "newer", "File overwrite move failed.");
    }

    private static async Task Merge(string root)
    {
        var input = Path.Combine(root, "src");
        var dest = Path.Combine(root, "out");
        var target = Path.Combine(dest, "src");
        var only = Write(Path.Combine(target, "unique.txt"), "keep");
        var old = Write(Path.Combine(target, "nested", "a"), "old");
        Write(Path.Combine(input, "nested", "a"), "new");
        Directory.CreateDirectory(Path.Combine(input, "empty"));
        await Transfer(input, dest);
        Check(File.ReadAllText(only) == "keep" && File.ReadAllText(old) == "new" &&
              Directory.Exists(Path.Combine(target, "empty")) && Directory.Exists(input), "Directory merge lost data.");
        await Transfer(input, dest, true);
        Check(!Directory.Exists(input) && File.ReadAllText(only) == "keep", "Unmoved source or lost target.");
    }

    private static async Task Conflicts(string root)
    {
        var input = Path.Combine(root, "from");
        var dest = Path.Combine(root, "to");
        var a = Write(Path.Combine(input, "a.txt"), "new");
        var b = Write(Path.Combine(input, "b.txt"), "also new");
        var old = Write(Path.Combine(dest, "from", "a.txt"), "old");
        await Transfer(input, dest, true, FileConflictPolicy.Skip);
        Check(File.Exists(a) && !File.Exists(b) && File.ReadAllText(old) == "old", "Skipped source was removed.");
        await Transfer(input, dest, true, FileConflictPolicy.KeepBoth);
        Check(!Directory.Exists(input) && File.ReadAllText(old) == "old" &&
            File.ReadAllText(Path.Combine(dest, "from", "a (2).txt")) == "new", "Failed to retain both.");
    }

    private static async Task Failures(string root)
    {
        var input = Path.Combine(root, "from");
        var dest = Path.Combine(root, "out");
        var first = Write(Path.Combine(dest, "from", "a"), "old");
        var last = Write(Path.Combine(dest, "from", "z"), "locked");
        var a = Write(Path.Combine(input, "a"), "new");
        var z = Write(Path.Combine(input, "z"), "newz");
        using (var locked = File.Open(last, FileMode.Open, FileAccess.Read, FileShare.None))
            await Throws<IOException>(() => Transfer(input, dest, true));
        await Throws<IOException>(() => Transfer(input, dest, true, FileConflictPolicy.Fail));
        await Throws<OperationCanceledException>(() => Transfer(input, dest, true, token: new CancellationToken(true)));
        Check(File.ReadAllText(first) == "old" && File.ReadAllText(last) == "locked" &&
              File.ReadAllText(a) == "new" && File.ReadAllText(z) == "newz", "Failed transfer overwrote data.");
    }

    private static async Task LateFailure(string root)
    {
        var input = Path.Combine(root, "source");
        var dest = Path.Combine(root, "dest");
        var a = Write(Path.Combine(input, "a"), "source-a");
        var b = Write(Path.Combine(input, "nested", "b"), "source-b");
        var target = Write(Path.Combine(dest, "source", "a"), "target-a");
        var blocked = Write(Path.Combine(dest, "source", "nested", "b"), "target-b");
        File.SetAttributes(blocked, FileAttributes.ReadOnly);
        var failed = false;
        try { await Transfer(input, dest, true); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { failed = true; }
        finally { File.SetAttributes(blocked, FileAttributes.Normal); }
        Check(failed && File.ReadAllText(a) == "source-a" && File.ReadAllText(b) == "source-b" &&
            File.ReadAllText(target) == "target-a" && File.ReadAllText(blocked) == "target-b",
            "A read-only target left a partial merge.");
    }

    private static async Task Bounds(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "目录 %PATH% & (test)")).FullName;
        var input = Write(Path.Combine(folder, "a"), "example");
        await Throws<InvalidOperationException>(() => Transfer(folder, root));
        await Throws<InvalidOperationException>(() => Transfer(folder, Path.Combine(folder, "nested")));
        await Throws<InvalidOperationException>(() => Transfer(input, input, true));
        await Throws<InvalidOperationException>(() => Transfer(Path.GetPathRoot(root)!, folder));
        Check(File.Exists(input), "Rejected operation touched input.");
        DeleteAction.Delete(folder, "文件夹");
        Check(Directory.Exists(root) && !Directory.Exists(folder), "Wrong literal path deleted.");
    }
}
