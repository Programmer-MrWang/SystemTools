/* 液态玻璃已停用，保留实现供后续维护。
using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace SystemTools.ConfigHandlers;

/// <summary>
/// Persisted interaction and shadow settings shared by the approval buttons.
/// </summary>
public sealed class LiquidGlassButtonSettings : INotifyPropertyChanged
{
    private double _scaleDip = 3.5;
    private bool _interactiveHighlightEnabled = true;
    private bool _shadowEnabled = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    [JsonPropertyName("scaleDip")]
    public double ScaleDip
    {
        get => _scaleDip;
        set => Set(ref _scaleDip, Clamp(value, 0, 12));
    }

    [JsonPropertyName("interactiveHighlightEnabled")]
    public bool InteractiveHighlightEnabled
    {
        get => _interactiveHighlightEnabled;
        set => Set(ref _interactiveHighlightEnabled, value);
    }

    [JsonPropertyName("shadowEnabled")]
    public bool ShadowEnabled
    {
        get => _shadowEnabled;
        set => Set(ref _shadowEnabled, value);
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private static double Clamp(double value, double minimum, double maximum) =>
        double.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : minimum;
}
*/
