using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SystemTools.Services;

namespace SystemTools.Models;

public enum AiAttachmentKind
{
    Image,
    Pdf,
    Text
}

public sealed class AiAttachment : INotifyPropertyChanged, IDisposable
{
    private readonly object _thumbnailLock = new();
    private Bitmap? _thumbnail;
    private int _thumbnailLoadState;
    private bool _disposed;

    public Guid Id { get; set; } = Guid.NewGuid();

    public string FileName { get; set; } = "附件";

    public AiAttachmentKind Kind { get; set; }

    public string MediaType { get; set; } = "application/octet-stream";

    public long Size { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StorageFileName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? Data { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    [JsonIgnore]
    internal string? StorageDirectory { get; set; }

    [JsonIgnore]
    internal bool IsExternalized => !string.IsNullOrWhiteSpace(StorageFileName);

    [JsonIgnore]
    public bool IsImage => Kind == AiAttachmentKind.Image;

    [JsonIgnore]
    public bool IsFile => !IsImage;

    [JsonIgnore]
    public string KindLabel => Kind switch
    {
        AiAttachmentKind.Pdf => "PDF",
        AiAttachmentKind.Text => "文本",
        _ => "图片"
    };

    [JsonIgnore]
    public string SizeText => FormatSize(Size);

    [JsonIgnore]
    public string DetailText => $"{KindLabel} · {SizeText}";

    [JsonIgnore]
    public Bitmap? Thumbnail
    {
        get
        {
            if (!IsImage)
            {
                return null;
            }

            byte[]? inlineData;
            string? storageDirectory;
            string? storageFileName;

            lock (_thumbnailLock)
            {
                if (_disposed)
                {
                    return null;
                }

                if (_thumbnail is not null)
                {
                    return _thumbnail;
                }

                if (_thumbnailLoadState != 0)
                {
                    return null;
                }

                inlineData = Data;
                storageDirectory = StorageDirectory;
                storageFileName = StorageFileName;

                if (inlineData is { Length: > 0 })
                {
                    _thumbnailLoadState = 2;
                }
                else if (!string.IsNullOrWhiteSpace(storageDirectory) &&
                         !string.IsNullOrWhiteSpace(storageFileName))
                {
                    _thumbnailLoadState = 1;
                }
                else
                {
                    return null;
                }
            }

            if (inlineData is { Length: > 0 })
            {
                var decoded = TryDecodeThumbnail(inlineData);
                if (decoded is null)
                {
                    return null;
                }

                lock (_thumbnailLock)
                {
                    if (_disposed)
                    {
                        decoded.Dispose();
                        return null;
                    }

                    _thumbnail = decoded;
                    return _thumbnail;
                }
            }

            var capturedDir = storageDirectory!;
            var capturedFile = storageFileName!;
            _ = Task.Run(() => LoadThumbnailFromDisk(capturedDir, capturedFile));
            return null;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetPredecodedThumbnail(Bitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        Bitmap? previous = null;
        var shouldDisposeIncoming = false;

        lock (_thumbnailLock)
        {
            if (_disposed)
            {
                shouldDisposeIncoming = true;
            }
            else
            {
                previous = _thumbnail;
                _thumbnail = bitmap;
                _thumbnailLoadState = 2;
            }
        }

        if (shouldDisposeIncoming)
        {
            bitmap.Dispose();
        }
        else
        {
            if (!ReferenceEquals(previous, bitmap)) ReleaseThumbnail(previous);
        }
    }

    public void Dispose()
    {
        Bitmap? thumbnailToDispose;
        lock (_thumbnailLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _thumbnailLoadState = 2;
            thumbnailToDispose = _thumbnail;
            _thumbnail = null;
        }

        ReleaseThumbnail(thumbnailToDispose);
    }

    private void ReleaseThumbnail(Bitmap? previous)
    {
        if (previous == null) return;
        void Release()
        {
            try { OnPropertyChanged(nameof(Thumbnail)); }
            finally
            {
                if (Application.Current != null && Dispatcher.UIThread.SupportsRunLoops)
                    Dispatcher.UIThread.Post(previous.Dispose, DispatcherPriority.Background);
                else previous.Dispose();
            }
        }

        if (Application.Current != null && !Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(Release);
        else Release();
    }

    private void LoadThumbnailFromDisk(string storageDirectory, string storageFileName)
    {
        Bitmap? decoded = null;
        try
        {
            var resolvedPath = AiConversationStore.TryResolveAttachmentPath(storageDirectory, storageFileName);
            if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath))
            {
                using var stream = new FileStream(
                    resolvedPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read);
                decoded = Bitmap.DecodeToWidth(stream, 160);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            decoded = null;
        }

        void ApplyDecoded()
        {
            var shouldNotify = false;
            var shouldDispose = false;
            lock (_thumbnailLock)
            {
                if (_disposed)
                {
                    shouldDispose = decoded is not null;
                }
                else
                {
                    _thumbnailLoadState = 2;
                    if (decoded is not null && _thumbnail is null)
                    {
                        _thumbnail = decoded;
                        shouldNotify = true;
                    }
                    else if (decoded is not null)
                    {
                        shouldDispose = true;
                    }
                }
            }

            if (shouldDispose)
            {
                decoded?.Dispose();
            }

            if (shouldNotify)
            {
                OnPropertyChanged(nameof(Thumbnail));
            }
        }

        if (Application.Current is not null && Dispatcher.UIThread.SupportsRunLoops &&
            !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ApplyDecoded);
        }
        else
        {
            ApplyDecoded();
        }
    }

    private static Bitmap? TryDecodeThumbnail(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            return Bitmap.DecodeToWidth(stream, 160);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    public void NotifyRuntimePropertiesChanged()
    {
        OnPropertyChanged(nameof(IsImage));
        OnPropertyChanged(nameof(IsFile));
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(Thumbnail));
    }

    private static string FormatSize(long size)
    {
        if (size < 1024)
        {
            return $"{size} B";
        }

        if (size < 1024 * 1024)
        {
            return $"{size / 1024d:0.#} KiB";
        }

        return $"{size / (1024d * 1024d):0.#} MiB";
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
