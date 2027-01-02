using System;
using System.IO;
using System.Threading.Tasks;
using ClassIsland.Core.Icons;
using SuperAutoIsland.Interface.Metadata;
using SuperAutoIsland.Interface.Services;
using SuperAutoIsland.Interface.Services.Automations;
using SystemTools.Settings;

namespace SystemTools.Services.Automations;

public sealed class ReadFileDataBlock : DataBlockBase
{
    public override string Id => "SystemTools.ReadFile";
    public override string Name => "读取文件";
    public override (string, string) Icon => ("文件", FluentIcons.DocumentDataRegular);
    public override string Tooltip => "以 UTF-8 读取最多 8 MiB 的文本文件。读取失败或文件过大时会报告错误。";
    public override Type SettingsType => typeof(ReadFileSettings);

    public override void GetFields(FieldsRegister it) =>
        it.AddField("filePath", BasicFields.Text("文件路径"));

    public override async Task<object> Handler(object? data)
    {
        if (data is not ReadFileSettings settings || string.IsNullOrWhiteSpace(settings.FilePath))
        {
            return string.Empty;
        }

        return await ReadTextAsync(settings.FilePath).ConfigureAwait(false);
    }

    internal static async Task<string> ReadTextAsync(string path)
    {
        const int maximum = 8 * 1024 * 1024;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.SequentialScan | FileOptions.Asynchronous);
        if (!file.CanSeek || file.Length > maximum) throw new InvalidDataException("请选择不超过 8 MiB 的文本文件。");
        var bytes = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(bytes).ConfigureAwait(false);
        if (file.ReadByte() != -1) throw new IOException("读取时文件发生了变化。");
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false), System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
