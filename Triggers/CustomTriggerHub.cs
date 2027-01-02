using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace SystemTools.Triggers;

/// <summary>In-process delivery and one shared compatibility reader for external auto.json writers.</summary>
internal sealed class CustomTriggerHub(string folder, bool poll = true)
{
    internal static CustomTriggerHub Shared { get; } = new(
        Path.GetDirectoryName(typeof(CustomTriggerHub).Assembly.Location) ?? AppContext.BaseDirectory);

    private readonly object _sync = new();
    private readonly HashSet<Subscription> _subscriptions = [];
    private readonly string _file = Path.Combine(folder, "auto.json");
    private Timer? _timer;
    private int _reading;

    private sealed class Subscription(CustomTriggerHub owner, Func<string> key, Action<string> onMatch) : IDisposable
    {
        internal bool Matches(string id) => id == key();
        internal void Deliver(string id) => onMatch(id);
        public void Dispose() => owner.Remove(this);
    }

    internal IDisposable Subscribe(Func<string> key, Action<string> onMatch)
    {
        lock (_sync)
        {
            var subscription = new Subscription(this, key, onMatch);
            _subscriptions.Add(subscription);
            if (poll) _timer ??= new Timer(_ => ReadExternal(), null, 2000, 2000);
            return subscription;
        }
    }

    private void Remove(Subscription subscription)
    {
        lock (_sync)
        {
            if (!_subscriptions.Remove(subscription) || _subscriptions.Count != 0) return;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private Subscription[] Match(string id)
    {
        lock (_sync) return _subscriptions.Where(item => item.Matches(id)).ToArray();
    }

    internal void Publish(string id)
    {
        if (!string.IsNullOrWhiteSpace(id)) Deliver(id, Match(id));
    }

    private static void Deliver(string id, Subscription[] listeners)
    {
        foreach (var listener in listeners)
        {
            try { listener.Deliver(id); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"触发器通知失败：{ex.Message}"); }
        }
    }

    internal void ReadExternal()
    {
        if (Interlocked.Exchange(ref _reading, 1) != 0) return;
        try
        {
            if (!File.Exists(_file)) return;
            string? id;
            Subscription[] listeners;
            // Block concurrent writers while deciding whether to consume the file.
            // Share deletion only, so a fresh write to the same name is never removed
            // after dispatch has started.
            using (var input = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Delete))
            {
                if (input.Length is 0 or > 65536) return;
                using var document = JsonDocument.Parse(input);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("TriggerId", out var value) ||
                    value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id = value.GetString())) return;
                listeners = Match(id);
                if (listeners.Length == 0) return;
                File.Delete(_file);
            }
            Deliver(id, listeners);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // External writer still has the file open or has not finished its JSON.
        }
        finally { Volatile.Write(ref _reading, 0); }
    }
}
