using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SystemTools.Services;

// Count bytes before decoding. StreamReader.ReadLineAsync can otherwise allocate
// the entire response for a single, unterminated line.
internal sealed class LimitedResponseStream(Stream source, int limit, bool truncate = false) : Stream
{
    private int _read;
    private int Remaining => limit - _read;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    private int Count(int read)
    {
        if (read > Remaining) throw new InvalidDataException($"AI 响应超过 {limit / 1024} KiB，已停止读取。");
        _read += read;
        return read;
    }

    private int Capacity(int count) => Math.Min(count, Remaining + (truncate ? 0 : 1));

    public override int Read(byte[] buffer, int offset, int count) =>
        Remaining == 0 && truncate ? 0 : Count(source.Read(buffer, offset, Capacity(count)));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (Remaining == 0 && truncate) return 0;
        var read = await source.ReadAsync(buffer[..Capacity(buffer.Length)], token).ConfigureAwait(false);
        return Count(read);
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
