using Avalonia;
using Avalonia.Controls;
using ClassIsland.Core.Assists;

namespace SystemTools.Themes.NotchStyle;

public sealed class NotchMaterialControl : Border
{
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty ||
            change.Property == BackgroundProperty ||
            change.Property == MainWindowStylesAssist.CornerRadiusProperty)
        {
            UpdateClip(Bounds.Size);
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        UpdateClip(arranged);
        return arranged;
    }

    private void UpdateClip(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        Clip = NotchShapeGeometry.Create(size, MainWindowStylesAssist.GetCornerRadius(this));
    }
}
