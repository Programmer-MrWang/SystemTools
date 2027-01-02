using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
/*
using SystemTools.Controls.Glass;
using SystemTools.ConfigHandlers;
using SystemTools.Services;
*/

namespace SystemTools.Views;

public partial class AiVoiceConversationOverlayWindow : Window
{
    private const double HeightSpringAngularFrequency = 18;
    private const double MainWindowCornerRadiusOffset = 20;
    private const double ScreenMarginDip = 12;

    internal readonly record struct OverlayLayoutResult(
        PixelPoint Position,
        double Width,
        double Height,
        bool ExpandUpward,
        double MaxHeightDip);

    private bool _allowClose;
    private bool _exitAnimationStarted;
    private Task? _exitAnimationTask;
    private bool _entranceAnimationRunning;
    private bool _heightAnimationRunning;
    private bool _transcriptMeasurePending;
    private bool _approvalMeasurePending;
    private bool _isListening;
    private bool _isUserPaused;
    private TaskCompletionSource<bool>? _approvalCompletion;
    private CancellationTokenRegistration _approvalCancellationRegistration;
    private readonly IDisposable _windowStateSubscription;
    private readonly DispatcherTimer _heightAnimationTimer;
    private readonly double _cornerRadius;
    private readonly PixelPoint _initialPosition;
    private readonly double _initialWidth;
    private readonly double _initialHeight;
    /*
    private LiquidGlassButtonSettings _approvalSettings;
    private readonly GlassCapture? _glassCapture;
    private LiquidGlassSettings _glassSettings;
    private bool? _glassLight;
    private bool _isDark;
    private double _opacity;
    private int _appearanceStyle;
    */
    private double _defaultExpandedHeight;
    private double _expandedWidth;
    private double _transcriptHeightDelta;
    private double _approvalHeightDelta;
    private double _targetHeight;
    private double _heightVelocity;
    private long _heightAnimationTimestamp;
    private int _targetY;

    public AiVoiceConversationOverlayWindow()
        : this(
            new PixelPoint(0, 0),
            1,
            1,
            isDark: false,
            opacity: 0.5,
            /*
            cornerRadius: 8.0,
            appearanceStyle: 0,
            new LiquidGlassButtonSettings())
            */
            cornerRadius: 8.0)
    {
    }

    public AiVoiceConversationOverlayWindow(
        PixelPoint position,
        double width,
        double height,
        bool isDark,
        double opacity,
        /*
        double cornerRadius,
        int appearanceStyle,
        LiquidGlassButtonSettings approvalButtonSettings,
        MainWindowBackgroundCaptureService? backgroundCaptureService = null,
        LiquidGlassSettings? glassSettings = null)
        */
        double cornerRadius)
    {
        InitializeComponent();
        Position = position;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        _initialPosition = Position;
        _initialWidth = Width;
        _initialHeight = Height;
        _defaultExpandedHeight = Height;
        _expandedWidth = Width;
        _targetHeight = Height;
        _targetY = Position.Y;
        Topmost = true;
        _cornerRadius = Math.Max(0, cornerRadius) + MainWindowCornerRadiusOffset;
        /*
        _appearanceStyle = appearanceStyle;
        _approvalSettings = approvalButtonSettings;
        _glassSettings = glassSettings ?? new LiquidGlassSettings();
        if (backgroundCaptureService != null)
            _glassCapture = new GlassCapture(backgroundCaptureService, light =>
            {
                _glassLight = light;
                ApplyTheme(_isDark, _opacity);
            });
        */
        _heightAnimationTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(16),
            DispatcherPriority.Render,
            OnHeightAnimationTick);
        ApplyTheme(isDark, opacity);
        Waveform.SetDarkTheme(isDark);
        Waveform.SetListening(false);
        AutomationProperties.SetLiveSetting(StatusText, AutomationLiveSetting.Polite);
        ListeningToggleButton.Click += ListeningToggleButton_OnClick;
        UpdateListeningToggleButton();
        _windowStateSubscription = this.GetPropertyChangedObservable(WindowStateProperty).Subscribe(_ =>
        {
            if (WindowState == WindowState.Normal)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_allowClose || _exitAnimationStarted || !IsVisible) return;
                WindowState = WindowState.Normal;
                Topmost = true;
                Activate();
            }, DispatcherPriority.MaxValue);
        });
    }

    public event EventHandler? EscapePressed;
    public event EventHandler<VoiceListeningToggleRequestedEventArgs>? ListeningToggleRequested;

    public void SetStatus(string status, string? detail = null)
    {
        StatusText.Text = status;
        StatusText.IsVisible = true;
        DetailText.Text = detail ?? string.Empty;
        DetailText.IsVisible = !string.IsNullOrWhiteSpace(detail);
        TranscriptText.Text = string.Empty;
        TranscriptText.IsVisible = false;
        SetTranscriptHeightDelta(0);
    }

    public void SetListening(bool isListening)
    {
        _isListening = isListening;
        _isUserPaused = false;
        Waveform.SetListening(isListening);
        UpdateListeningToggleButton();
    }

    public void ShowListening()
    {
        SetStatus("正在聆听……");
        _isListening = true;
        _isUserPaused = false;
        Waveform.SetListening(true);
        UpdateListeningToggleButton();
    }

    public void ShowStartingListening()
    {
        SetStatus("正在开启聆听……");
        _isListening = true;
        _isUserPaused = false;
        Waveform.SetListening(true);
        UpdateListeningToggleButton();
    }

    public void ShowUserPaused()
    {
        SetStatus("已停止聆听");
        _isListening = false;
        _isUserPaused = true;
        Waveform.SetUserPaused();
        UpdateListeningToggleButton();
    }

    public void SetRecognizedText(string text)
    {
        if (!_isListening || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        TranscriptText.Text = text.Trim();
        TranscriptText.IsVisible = true;
        StatusText.IsVisible = false;
        DetailText.IsVisible = false;
        QueueTranscriptHeightUpdate();
    }

    public void SetAudioLevel(double level) => Waveform.SetAudioLevel(level);

    private void ListeningToggleButton_OnClick(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!ConversationContent.IsVisible || (!_isListening && !_isUserPaused))
        {
            UpdateListeningToggleButton();
            return;
        }

        var shouldListen = ListeningToggleButton.IsChecked == true;
        if (shouldListen)
        {
            ShowStartingListening();
        }
        else
        {
            ShowUserPaused();
        }

        ListeningToggleRequested?.Invoke(
            this,
            new VoiceListeningToggleRequestedEventArgs(shouldListen));
    }

    private void UpdateListeningToggleButton()
    {
        var isInteractive = _isListening || _isUserPaused;
        ListeningToggleButton.IsVisible = isInteractive;
        ListeningToggleButton.IsChecked = _isListening;
        var actionName = _isListening ? "停止聆听" : "恢复聆听";
        AutomationProperties.SetName(ListeningToggleButton, actionName);
    }

    public Task<bool> RequestToolApprovalAsync(
        string title,
        string summary,
        string details,
        string warning,
        CancellationToken cancellationToken)
    {
        if (_allowClose || _exitAnimationStarted || !IsVisible || cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        ResolveApproval(false, restoreConversation: false);
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _approvalCompletion = completion;
        ApprovalTitleText.Text = title;
        ApprovalSummaryText.Text = summary;
        ApprovalDetailsText.Text = details;
        ApprovalWarningText.Text = warning;
        SetListening(false);
        Waveform.SetSuspended(true);
        ConversationContent.IsVisible = false;
        ApprovalContent.IsVisible = true;
        QueueApprovalHeightUpdate();

        _approvalCancellationRegistration = cancellationToken.Register(() =>
        {
            try
            {
                Dispatcher.UIThread.Post(() => ResolveApproval(completion, false));
            }
            catch
            {
                completion.TrySetResult(false);
            }
        });
        return completion.Task;
    }

    internal static OverlayLayoutResult CalculateOverlayLayout(
        PixelPoint anchorPosition,
        double anchorWidthDip,
        double anchorHeightDip,
        double desiredWidthDip,
        double desiredHeightDip,
        PixelRect workingArea,
        double scaling,
        double marginDip = ScreenMarginDip)
    {
        var safeScaling = double.IsFinite(scaling) && scaling > 0 ? scaling : 1.0;
        var safeAnchorW = Math.Max(1, anchorWidthDip);
        var safeAnchorH = Math.Max(1, anchorHeightDip);
        var workWidthDip = Math.Max(safeAnchorW, workingArea.Width / safeScaling);
        var workHeightDip = Math.Max(safeAnchorH, workingArea.Height / safeScaling);
        var maxAllowedHeightDip = Math.Max(safeAnchorH, workHeightDip - marginDip * 2);
        var maxAllowedWidthDip = Math.Max(safeAnchorW, workWidthDip - marginDip * 2);

        var finalWidthDip = Math.Clamp(desiredWidthDip, 1, maxAllowedWidthDip);
        var finalHeightDip = Math.Clamp(desiredHeightDip, 1, maxAllowedHeightDip);

        var widthPx = (int)Math.Round(finalWidthDip * safeScaling);
        var heightPx = (int)Math.Round(finalHeightDip * safeScaling);
        var anchorWidthPx = (int)Math.Round(safeAnchorW * safeScaling);
        var anchorHeightPx = (int)Math.Round(safeAnchorH * safeScaling);
        var marginPx = (int)Math.Round(marginDip * safeScaling);

        // Horizontal: center using physical pixels to prevent high-DPI offset drift.
        var rawX = anchorPosition.X - (widthPx - anchorWidthPx) / 2;
        var minX = workingArea.X + marginPx;
        var maxX = Math.Max(minX, workingArea.Right - widthPx - marginPx);
        var finalX = Math.Clamp(rawX, minX, maxX);

        // Vertical: expand downward when room permits; otherwise anchor bottom edge and grow upward.
        var minY = workingArea.Y + marginPx;
        var maxBottom = workingArea.Bottom - marginPx;
        var expandUpward = anchorPosition.Y + heightPx > maxBottom &&
                           (anchorPosition.Y + anchorHeightPx - minY) > (maxBottom - anchorPosition.Y);
        int finalY;
        if (expandUpward)
        {
            var anchorBottom = anchorPosition.Y + anchorHeightPx;
            finalY = Math.Max(minY, anchorBottom - heightPx);
        }
        else
        {
            finalY = anchorPosition.Y;
            if (finalY + heightPx > maxBottom)
            {
                finalY = Math.Max(minY, maxBottom - heightPx);
            }
        }

        return new OverlayLayoutResult(
            new PixelPoint(finalX, finalY),
            finalWidthDip,
            finalHeightDip,
            expandUpward,
            maxAllowedHeightDip);
    }

    private OverlayLayoutResult ComputeLayoutForSize(double desiredWidthDip, double desiredHeightDip)
    {
        var scaling = double.IsFinite(RenderScaling) && RenderScaling > 0 ? RenderScaling : 1.0;
        var screen = Screens.ScreenFromPoint(_initialPosition)
                     ?? Screens.ScreenFromWindow(this)
                     ?? Screens.Primary;
        var workingArea = screen?.WorkingArea
                          ?? new PixelRect(
                              _initialPosition.X - 400,
                              _initialPosition.Y - 400,
                              Math.Max(1920, (int)Math.Round(desiredWidthDip * scaling) + 200),
                              Math.Max(1080, (int)Math.Round(desiredHeightDip * scaling) + 200));

        return CalculateOverlayLayout(
            _initialPosition,
            _initialWidth,
            _initialHeight,
            desiredWidthDip,
            desiredHeightDip,
            workingArea,
            scaling);
    }

    /// <summary>
    /// Starts at the captured host size, then materializes the larger listening
    /// surface around its center so the overlay never jumps away from its source.
    /// </summary>
    public async Task PlayEntranceAsync()
    {
        var startWidth = Math.Max(1, Width);
        var startHeight = Math.Max(1, Height);
        var widthDelta = Math.Clamp(startWidth * 0.055, 56, 96);
        var heightDelta = Math.Clamp(startHeight * 0.17, 108, 184);
        var startPosition = Position;
        var entranceLayout = ComputeLayoutForSize(startWidth + widthDelta, startHeight + heightDelta);
        _expandedWidth = entranceLayout.Width;
        _defaultExpandedHeight = entranceLayout.Height;
        var finalLayout = ComputeLayoutForSize(_expandedWidth, _defaultExpandedHeight + CurrentContentHeightDelta);
        _targetHeight = finalLayout.Height;
        _targetY = finalLayout.Position.Y;

        if (SystemMotionPreferences.ShouldReduceMotion())
        {
            Width = finalLayout.Width;
            Height = finalLayout.Height;
            Position = finalLayout.Position;
            return;
        }

        _entranceAnimationRunning = true;

        try
        {
            for (var frame = 1; frame <= 22; frame++)
            {
                if (_allowClose || _exitAnimationStarted || !IsVisible)
                {
                    return;
                }

                var progress = frame / 22d;
                var eased = 1 - Math.Pow(1 - progress, 3);
                Width = startWidth + (entranceLayout.Width - startWidth) * eased;
                Height = startHeight + (entranceLayout.Height - startHeight) * eased;
                Position = new PixelPoint(
                    startPosition.X + (int)Math.Round((entranceLayout.Position.X - startPosition.X) * eased),
                    startPosition.Y + (int)Math.Round((entranceLayout.Position.Y - startPosition.Y) * eased));
                await Task.Delay(8);
            }

            if (_allowClose || _exitAnimationStarted || !IsVisible)
            {
                return;
            }

            Width = entranceLayout.Width;
            Height = entranceLayout.Height;
            Position = entranceLayout.Position;
        }
        catch (InvalidOperationException)
        {
            // A cancellation can close the owner while the entrance is settling.
        }
        finally
        {
            _entranceAnimationRunning = false;
            if (!_allowClose && !_exitAnimationStarted && IsVisible)
            {
                if (TranscriptText.IsVisible)
                {
                    QueueTranscriptHeightUpdate();
                }

                AnimateHeightTo(_defaultExpandedHeight + CurrentContentHeightDelta);
            }
        }
    }

    public void UpdateAppearance(bool isDark, double opacity) => ApplyTheme(isDark, opacity);

    /*
    public void UpdateLiquidGlassAppearance(int appearanceStyle, LiquidGlassButtonSettings approvalButtonSettings,
        LiquidGlassSettings glassSettings)
    {
        _glassSettings = glassSettings;
        _appearanceStyle = appearanceStyle;
        _approvalSettings = approvalButtonSettings;
        ApplyTheme(_isDark, _opacity);
    }
    */

    public void CloseFromOwner()
    {
        _ = CloseFromOwnerAsync();
    }

    public Task CloseFromOwnerAsync()
    {
        if (_allowClose)
        {
            return Task.CompletedTask;
        }

        if (_exitAnimationStarted && _exitAnimationTask is not null)
        {
            return _exitAnimationTask;
        }

        _exitAnimationStarted = true;
        Waveform.SetSuspended(true);
        ResolveApproval(false, restoreConversation: false);
        StopHeightAnimation();
        _exitAnimationTask = PlayExitAsync();
        return _exitAnimationTask;
    }

    private async Task PlayExitAsync()
    {
        if (SystemMotionPreferences.ShouldReduceMotion())
        {
            FinalizeClose();
            return;
        }

        try
        {
            if (!IsVisible)
            {
                FinalizeClose();
                return;
            }

            var startWidth = Width;
            var startHeight = Height;
            var startPosition = Position;
            for (var frame = 1; frame <= 18; frame++)
            {
                var progress = frame / 18d;
                var eased = 1 - Math.Pow(1 - progress, 3);
                Width = startWidth + (_initialWidth - startWidth) * eased;
                Height = startHeight + (_initialHeight - startHeight) * eased;
                Position = new PixelPoint(
                    startPosition.X + (int)Math.Round((_initialPosition.X - startPosition.X) * eased),
                    startPosition.Y + (int)Math.Round((_initialPosition.Y - startPosition.Y) * eased));
                await Task.Delay(8);
            }
        }
        catch (InvalidOperationException)
        {
            // The host can close the overlay while the exit animation is settling.
        }
        finally
        {
            FinalizeClose();
        }
    }

    private void FinalizeClose()
    {
        if (_allowClose)
        {
            return;
        }

        _allowClose = true;
        StopHeightAnimation();
        _windowStateSubscription.Dispose();
        Close();
    }

    private void QueueTranscriptHeightUpdate()
    {
        if (_transcriptMeasurePending)
        {
            return;
        }

        _transcriptMeasurePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _transcriptMeasurePending = false;
            if (!TranscriptText.IsVisible)
            {
                return;
            }

            var layoutWidth = RootBorder.Bounds.Width;
            if (!double.IsFinite(layoutWidth) || layoutWidth <= 0)
            {
                layoutWidth = Width;
            }

            var contentWidth = Math.Max(1, layoutWidth - RootBorder.Padding.Left - RootBorder.Padding.Right);
            var availableWidth = double.IsFinite(TranscriptText.MaxWidth)
                ? Math.Min(TranscriptText.MaxWidth, contentWidth)
                : contentWidth;
            TranscriptText.Measure(new Size(availableWidth, double.PositiveInfinity));
            var singleLineHeight = double.IsFinite(TranscriptText.LineHeight) && TranscriptText.LineHeight > 0
                ? TranscriptText.LineHeight
                : TranscriptText.FontSize * 1.45;
            var requiredHeight = Math.Max(singleLineHeight, TranscriptText.DesiredSize.Height);
            SetTranscriptHeightDelta(Math.Ceiling(requiredHeight - singleLineHeight));
        }, DispatcherPriority.Loaded);
    }

    private void SetTranscriptHeightDelta(double heightDelta)
    {
        _transcriptHeightDelta = Math.Max(0, heightDelta);
        if (!_entranceAnimationRunning && !ApprovalContent.IsVisible)
        {
            AnimateHeightTo(_defaultExpandedHeight + _transcriptHeightDelta);
        }
    }

    private double CurrentContentHeightDelta =>
        ApprovalContent.IsVisible ? _approvalHeightDelta : _transcriptHeightDelta;

    private void QueueApprovalHeightUpdate()
    {
        if (_approvalMeasurePending)
        {
            return;
        }

        _approvalMeasurePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _approvalMeasurePending = false;
            if (!ApprovalContent.IsVisible)
            {
                return;
            }

            var layoutWidth = RootBorder.Bounds.Width;
            if (!double.IsFinite(layoutWidth) || layoutWidth <= 0)
            {
                layoutWidth = Width;
            }

            var maxWindowHeight = ComputeLayoutForSize(_expandedWidth, _defaultExpandedHeight).MaxHeightDip;
            ApprovalDetailsScrollViewer.MaxHeight = Math.Clamp(
                maxWindowHeight - 240,
                80,
                260);
            var contentWidth = Math.Max(1, layoutWidth - RootBorder.Padding.Left - RootBorder.Padding.Right);
            ApprovalContent.Measure(new Size(contentWidth, double.PositiveInfinity));
            var requiredHeight = Math.Min(
                maxWindowHeight,
                ApprovalContent.DesiredSize.Height + RootBorder.Padding.Top + RootBorder.Padding.Bottom);
            _approvalHeightDelta = Math.Max(
                0,
                Math.Ceiling(requiredHeight - _defaultExpandedHeight));
            if (!_entranceAnimationRunning)
            {
                AnimateHeightTo(_defaultExpandedHeight + _approvalHeightDelta);
            }
        }, DispatcherPriority.Loaded);
    }

    private void ResolveApproval(bool approved, bool restoreConversation = true)
    {
        if (_approvalCompletion is not { } completion)
        {
            return;
        }

        ResolveApproval(completion, approved, restoreConversation);
    }

    private void ResolveApproval(
        TaskCompletionSource<bool> completion,
        bool approved,
        bool restoreConversation = true)
    {
        if (!ReferenceEquals(_approvalCompletion, completion))
        {
            return;
        }

        _approvalCompletion = null;
        _approvalCancellationRegistration.Dispose();
        _approvalCancellationRegistration = default;
        ApprovalContent.IsVisible = false;
        _approvalHeightDelta = 0;
        if (restoreConversation && !_allowClose && !_exitAnimationStarted)
        {
            ConversationContent.IsVisible = true;
            Waveform.SetSuspended(false);
            if (!_entranceAnimationRunning)
            {
                AnimateHeightTo(_defaultExpandedHeight + _transcriptHeightDelta);
            }
        }

        completion.TrySetResult(approved);
    }

    private void AnimateHeightTo(double targetHeight)
    {
        if (_allowClose || _exitAnimationStarted)
        {
            return;
        }

        var layout = ComputeLayoutForSize(_expandedWidth, Math.Max(1, targetHeight));
        _targetHeight = layout.Height;
        _targetY = layout.Position.Y;
        if (SystemMotionPreferences.ShouldReduceMotion())
        {
            Width = layout.Width;
            Height = _targetHeight;
            Position = layout.Position;
            StopHeightAnimation();
            return;
        }

        if (Math.Abs(Height - _targetHeight) < 0.25 &&
            Math.Abs(Position.Y - _targetY) <= 1 &&
            Math.Abs(_heightVelocity) < 1)
        {
            Width = layout.Width;
            Height = _targetHeight;
            Position = layout.Position;
            StopHeightAnimation();
            return;
        }

        if (_heightAnimationRunning)
        {
            return;
        }

        _heightAnimationRunning = true;
        _heightAnimationTimestamp = Stopwatch.GetTimestamp();
        _heightAnimationTimer.Start();
    }

    private void OnHeightAnimationTick(object? sender, EventArgs e)
    {
        if (_allowClose || _exitAnimationStarted || _entranceAnimationRunning)
        {
            StopHeightAnimation();
            return;
        }

        var timestamp = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_heightAnimationTimestamp, timestamp).TotalSeconds;
        _heightAnimationTimestamp = timestamp;
        var deltaTime = Math.Clamp(elapsed, 1d / 240, 0.05);

        var displacement = Height - _targetHeight;
        var springTerm = _heightVelocity + HeightSpringAngularFrequency * displacement;
        var decay = Math.Exp(-HeightSpringAngularFrequency * deltaTime);
        var nextDisplacement = (displacement + springTerm * deltaTime) * decay;
        _heightVelocity = (_heightVelocity - HeightSpringAngularFrequency * springTerm * deltaTime) * decay;
        var nextHeight = Math.Max(1, _targetHeight + nextDisplacement);
        Height = nextHeight;

        var layout = ComputeLayoutForSize(_expandedWidth, nextHeight);
        Position = new PixelPoint(Position.X, layout.Position.Y);

        if (Math.Abs(Height - _targetHeight) < 0.25 && Math.Abs(_heightVelocity) < 1)
        {
            Height = _targetHeight;
            Position = new PixelPoint(Position.X, _targetY);
            StopHeightAnimation();
        }
    }

    private void StopHeightAnimation()
    {
        _heightAnimationTimer.Stop();
        _heightAnimationRunning = false;
        _heightVelocity = 0;
    }

    private void ApplyTheme(bool isDark, double opacity)
    {
        /*
        _isDark = isDark;
        _opacity = opacity;
        var useLiquidGlass = _appearanceStyle == GlassStyle.Optical;
        if (useLiquidGlass)
        {
            if (_glassLight.HasValue) isDark = !_glassLight.Value;
            _glassCapture?.Configure(this, LiquidGlassSurface, _glassSettings, _cornerRadius, panel: true);
        }
        else
        {
            _glassCapture?.Stop();
            _glassLight = null;
        }
        */
        RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
        if (!double.IsFinite(opacity))
        {
            opacity = 0.5;
        }

        var alpha = (byte)Math.Clamp(Math.Round(Math.Max(0.58, opacity) * 255), 0, 245);
        var background = isDark
            ? new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb(alpha, 11, 19, 32), 0),
                    new GradientStop(Color.FromArgb((byte)Math.Max(110, alpha - 20), 20, 28, 47), 1)
                }
            }
            : new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb(alpha, 246, 250, 255), 0),
                    new GradientStop(Color.FromArgb((byte)Math.Max(110, alpha - 20), 227, 238, 250), 1)
                }
            };

        var foreground = isDark ? Colors.White : Color.FromRgb(20, 27, 38);
        /*
        LiquidGlassSurface.SetMaterial(!isDark, _cornerRadius);
        ApplyApprovalButton(DenyApprovalButtonGlass, false);
        ApplyApprovalButton(ApproveApprovalButtonGlass, true);
        LiquidGlassSurface.IsVisible = useLiquidGlass;
        */
        RootBorder.CornerRadius = new CornerRadius(_cornerRadius);
        /*
        RootBorder.Background = useLiquidGlass ? Brushes.Transparent : background;
        RootBorder.BorderBrush = useLiquidGlass
            ? Brushes.Transparent
            : new SolidColorBrush(Color.FromArgb(
                (byte)Math.Min(210, alpha + 20),
                foreground.R,
                foreground.G,
                foreground.B));
        RootBorder.BorderThickness = useLiquidGlass ? new Thickness(0) : new Thickness(1);
        */
        RootBorder.Background = background;
        RootBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Min(210, alpha + 20), foreground.R, foreground.G, foreground.B));
        RootBorder.BorderThickness = new Thickness(1);
        StatusText.Foreground = new SolidColorBrush(foreground);
        DetailText.Foreground = new SolidColorBrush(foreground);
        TranscriptText.Foreground = new SolidColorBrush(foreground);
        ApprovalTitleText.Foreground = new SolidColorBrush(foreground);
        ApprovalSummaryText.Foreground = new SolidColorBrush(foreground);
        ApprovalDetailsText.Foreground = new SolidColorBrush(foreground);
        ApprovalWarningText.Foreground = new SolidColorBrush(foreground);
        /*
        DenyApprovalGlassButton.Foreground = new SolidColorBrush(foreground);
        ApproveApprovalGlassButton.Foreground = new SolidColorBrush(foreground);
        ClassicApprovalButtons.IsVisible = !useLiquidGlass;
        LiquidGlassApprovalButtons.IsVisible = useLiquidGlass;
        */
        Waveform.SetDarkTheme(isDark);
    }

    /*
    private void ApplyApprovalButton(GlassButton button, bool selected)
    {
        button.Source = LiquidGlassSurface;
        button.Selected = selected;
        button.ShadowEnabled = _approvalSettings.ShadowEnabled;
        button.ScaleDip = _approvalSettings.ScaleDip;
        button.HighlightEnabled = _approvalSettings.InteractiveHighlightEnabled;
    }
    */

    private void DenyApprovalButton_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => ResolveApproval(false);

    private void ApproveApprovalButton_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => ResolveApproval(true);

    private void Window_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            EscapePressed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Window_OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            return;
        }

    }
}

public sealed class VoiceListeningToggleRequestedEventArgs(bool shouldListen) : EventArgs
{
    public bool ShouldListen { get; } = shouldListen;
}
