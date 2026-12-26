using ClassIsland.Shared;
using SystemTools.Services;

namespace SystemTools;

public partial class Plugin
{
    private bool HandleMediaMusicPlayingRule(object? settings)
    {
        var monitor = _mediaPlaybackMonitor ?? IAppHost.TryGetService<MediaPlaybackMonitorService>();
        return monitor?.IsMediaPlaying() ?? false;
    }
}
