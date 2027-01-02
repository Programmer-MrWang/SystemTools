using System;

namespace SystemTools.Services;

/// <summary>The host owns the timer. No operating-system shutdown is scheduled before the deadline.</summary>
internal sealed class ShutdownCountdown(Func<long> nowMilliseconds)
{
    private readonly object _sync = new();
    private long _end, _duration;
    private bool _stopped;

    internal bool Start(int minutes)
    {
        lock (_sync)
        {
            if (_stopped) return false;
            if (_duration > 0) return true;
            _duration = Math.Max(1L, minutes) * 60_000;
            _end = nowMilliseconds() + _duration;
            return true;
        }
    }

    internal bool IsActive { get { lock (_sync) return _duration > 0; } }

    internal bool Extend(int minutes)
    {
        lock (_sync)
        {
            var now = nowMilliseconds();
            if (_duration == 0 || now >= _end || minutes <= 0) return false;
            var extra = Math.Min(minutes * 60_000L, long.MaxValue - _end);
            _end += extra;
            _duration = _end - now;
            return true;
        }
    }

    internal (long Seconds, double Progress) Read()
    {
        lock (_sync)
        {
            if (_duration == 0) return (0, 0);
            var remaining = Math.Clamp(_end - nowMilliseconds(), 0, _duration);
            return ((long)Math.Ceiling(remaining / 1000d), remaining * 3000d / _duration);
        }
    }

    internal bool TakeDue(bool immediate = false)
    {
        lock (_sync)
        {
            if (_duration == 0 || (!immediate && nowMilliseconds() < _end)) return false;
            _duration = 0;
            return true;
        }
    }

    internal bool Cancel(bool stopping = false)
    {
        lock (_sync)
        {
            if (stopping) _stopped = true;
            var active = _duration > 0;
            _duration = 0;
            return active;
        }
    }
}
