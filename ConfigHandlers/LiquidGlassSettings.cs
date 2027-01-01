/* 液态玻璃已停用，保留实现供后续维护。
using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace SystemTools.ConfigHandlers;

public sealed class LiquidGlassSettings : INotifyPropertyChanged
{
    private double _cornerRadius = 28;
    private double _backdropRefreshIntervalMs = 33;
    private double _refractionHeight = 16;
    private double _refractionAmount = 30;

    private double _blurRadius = 10;

    [JsonPropertyName("blurRadius")]
    public double BlurRadius { get => _blurRadius; set => Set(ref _blurRadius, value, 0, 24); }

    public event PropertyChangedEventHandler? PropertyChanged;

    [JsonPropertyName("cornerRadius")]
    public double CornerRadius { get => _cornerRadius; set => Set(ref _cornerRadius, value, 0, 96); }

    [JsonPropertyName("backdropRefreshIntervalMs")]
    public double BackdropRefreshIntervalMs { get => _backdropRefreshIntervalMs; set => Set(ref _backdropRefreshIntervalMs, value, 24, 200); }

    [JsonPropertyName("refractionHeight")]
    public double RefractionHeight { get => _refractionHeight; set => Set(ref _refractionHeight, value, 0, 32); }

    [JsonPropertyName("refractionAmount")]
    public double RefractionAmount { get => _refractionAmount; set => Set(ref _refractionAmount, value, 0, 80); }

    private void Set(ref double field, double value, double min, double max, [CallerMemberName] string? name = null)
    {
        if (!double.IsFinite(value)) return;
        value = Math.Clamp(value, min, max);
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
*/
