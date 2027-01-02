using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Styling;
using SystemTools.Models.ComponentSettings;

namespace SystemTools.Controls.Components;

[ComponentInfo(
    "A7B3E4D1-2F8C-4B9A-9E5D-6C1B2A3F4E5D",
    " LED 文本仿真显示框",
    "\uE8FF",
    "仿 LED 风格的跑马灯文本滚动组件"
)]
public partial class ScrollingTextComponent : ComponentBase<ScrollingTextSettings>
{
    private CancellationTokenSource? _cts;

    public ScrollingTextComponent()
    {
        InitializeComponent();
    }

    private void ScrollingTextComponent_OnLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        FirstTextBlock.SizeChanged -= OnTextSizeChanged;
        FirstTextBlock.SizeChanged += OnTextSizeChanged;
        UpdateMarquee();
    }

    private void ScrollingTextComponent_OnUnloaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        FirstTextBlock.SizeChanged -= OnTextSizeChanged;
        StopAnimation();
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Settings.TextContent) ||
             e.PropertyName == nameof(Settings.ComponentWidth) ||
             e.PropertyName == nameof(Settings.ScrollSpeed))
        {
            UpdateMarquee();
        }
    }

    private void OnTextSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateMarquee();

    private void StopAnimation()
    {
        var previous = _cts;
        _cts = null;
        previous?.Cancel();
    }

    private void UpdateMarquee()
    {
        StopAnimation();
        if (!IsLoaded) return;
        var owner = _cts = new CancellationTokenSource();
        var token = owner.Token;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (token.IsCancellationRequested || !IsLoaded) return;
                FirstTextBlock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var textWidth = FirstTextBlock.DesiredSize.Width;
                var textHeight = FirstTextBlock.DesiredSize.Height;
                var maxWidth = double.IsFinite(Settings.ComponentWidth) ? Math.Max(24, Settings.ComponentWidth) : 400;
                if (textWidth <= 0 || textHeight <= 0)
                {
                    LayoutRoot.Width = 0;
                    return;
                }
                double finalWidth = Math.Min(textWidth + 24, maxWidth);
                LayoutRoot.Width = finalWidth;

                double finalHeight = Math.Max(30, textHeight + 5);
                LayoutRoot.Height = finalHeight;

                Canvas.SetLeft(ScrollingContent, 0);
                
                token.ThrowIfCancellationRequested();
                double topOffset = (finalHeight - 12 - textHeight) / 2;
                Canvas.SetTop(ScrollingContent, Math.Max(0, topOffset));

                if (textWidth > (finalWidth - 12))
                {
                    double totalDistance = textWidth + GapCanvas.Width;
                    double durationSec = totalDistance / (double.IsFinite(Settings.ScrollSpeed) ? Math.Clamp(Settings.ScrollSpeed, 10, 5000) : 50);

                    var animation = new Animation
                    {
                        Duration = TimeSpan.FromSeconds(durationSec),
                        IterationCount = IterationCount.Infinite,
                        Children =
                        {
                            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Canvas.LeftProperty, 0d) } },
                            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Canvas.LeftProperty, -totalDistance) } }
                        }
                    };
                    await animation.RunAsync(ScrollingContent, token);
                }
                else
                {
                    Canvas.SetLeft(ScrollingContent, (finalWidth - textWidth - 12) / 2);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ScrollingText] UpdateMarquee error: {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(owner, _cts)) _cts = null;
                owner.Dispose();
            }
        }, DispatcherPriority.Background);
    }

}
