using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Controls;
using ClassIsland.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using SystemTools.ConfigHandlers;
using SystemTools.Triggers;
using System.Runtime.InteropServices;
// using SystemTools.Controls.Glass;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace SystemTools.Services;

public class FloatingWindowService
{
    private const uint EventSystemForeground = 0x0003;
    private const uint EventObjectReorder = 0x8004;
    private const uint WinEventOutOfContext = 0;
    private const uint WinEventSkipOwnProcess = 2;
    private static readonly HWND HwndBottom = new(1);
    private static readonly HWND HwndTopmost = new(-1);
    private const int WhMouseLl = 14;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const ulong MiWpSignatureMask = 0xFFFFFF00UL;
    private const ulong MiWpSignature = 0xFF515700UL;
    // private const double LiquidGlassOuterGutter = 10.0;
    private const int FollowClassIslandTheme = 0;
    private const int LightTheme = 1;
    private const int DarkTheme = 2;
    private const int AdaptiveBackgroundTheme = 3;
    private static readonly TimeSpan TouchLikeMouseGracePeriod = TimeSpan.FromMilliseconds(250);
    // private static readonly TimeSpan GlassButtonStateRefreshDelay = TimeSpan.FromMilliseconds(220);

    private readonly MainConfigHandler _configHandler;
    private readonly FloatingWindowProfileManager _profileManager;
    /*
    private readonly GlassCapture _glassCapture;
    private readonly SolidColorBrush _glassForeground = new(Colors.White);
    */
    private readonly FloatingWindowThemeSampler _themeSampler;
    private readonly Dictionary<FloatingWindowTrigger, FloatingWindowEntry> _entries = new();
    private Window? _window;
    // private Grid? _windowRoot;
    private StackPanel? _stackPanel;
    private Border? _windowContainer;
    // private GlassSurface? _liquidGlassSurface;

    // private readonly DispatcherTimer _deferredButtonRefreshTimer;
    private ThemeVariant? _adaptiveBackgroundThemeVariant;
    private bool _windowBoundsClampQueued;
    private bool _pointerPressed;
    private bool _dragInitiated;
    private bool _isDraggingWindow;
    private Point _pointerDownPoint;
    private PixelPoint _dragStartScreenPoint;
    private PixelPoint _dragStartWindowPosition;
    private bool _isThemeSubscribed;
    private readonly Dictionary<string, double> _buttonWidthCache = new();
    // private int _lastButtonLayoutStyle = -1;
    private double _lastButtonLayoutScale = double.NaN;
    private bool _allowWindowClose;
    private bool _restoringFromMinimized;
    private bool _isStarted;
    private volatile bool _isStopped;
    private int _lifetime;
    private FloatingWindowEntry[] _publishedEntries = [];

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetExtendedStyle(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetExtendedStyle(nint window, int index, nint value);

    private static void ApplyToolWindowStyle(Window window)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle()?.Handle is not { } handle || handle == 0) return;
        const int exStyle = -20;
        const int noActivate = 0x08000000, toolWindow = 0x80;
        var current = GetExtendedStyle(handle, exStyle);
        SetExtendedStyle(handle, exStyle, current | noActivate | toolWindow);
    }

    private static bool PostToDispatcher(Action action)
    {
        if (Application.Current == null || Dispatcher.UIThread.CheckAccess()) return false;
        Dispatcher.UIThread.Post(action);
        return true;
    }
    private bool _isTouchDeviceDetected;
    private bool _touchDragAllowed;
    private PixelPoint _touchDragStartScreenPoint;
    private PixelPoint _touchDragStartWindowPosition;
    private Border? _touchDragHandle;
    private DateTime _lastTouchGeneratedMouseEventAt = DateTime.MinValue;
    private IntPtr _foregroundHook;
    private IntPtr _reorderHook;
    private WinEventProc? _winEventProc;
    private IntPtr _mouseHook;
    private LowLevelMouseProc? _lowLevelMouseProc;
    private ILessonsService? _lessonsService;
    private IRulesetService? _rulesetService;
    private DispatcherTimer LayerRecheck50MsTimer { get; } = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private DispatcherTimer LayerRecheck1MsTimer { get; } = new() { Interval = TimeSpan.FromMilliseconds(1) };

    private delegate void WinEventProc(IntPtr hWinEventHook, uint @event, IntPtr hwnd, int idObject, int idChild, uint idEventThread,
        uint dwmsEventTime);

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    public event EventHandler? EntriesChanged;

    public FloatingWindowService(
        MainConfigHandler configHandler,
        FloatingWindowProfileManager profileManager,
        MainWindowBackgroundCaptureService backgroundCaptureService)
    {
        _configHandler = configHandler;
        _profileManager = profileManager;
        /*
        _glassCapture = new GlassCapture(backgroundCaptureService, UpdateAdaptiveBackgroundTheme);
        _deferredButtonRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = GlassButtonStateRefreshDelay
        };
        _deferredButtonRefreshTimer.Tick += OnDeferredButtonRefreshTimerTick;
        */
        _themeSampler = new FloatingWindowThemeSampler(backgroundCaptureService, UpdateAdaptiveBackgroundTheme);
    }

    public IReadOnlyList<FloatingWindowEntry> Entries =>
        Application.Current == null || Dispatcher.UIThread.CheckAccess()
            ? _entries.Values.ToArray()
            : System.Threading.Volatile.Read(ref _publishedEntries);

    public FloatingWindowProfileManager ProfileManager => _profileManager;

    public void Start()
    {
        if (PostToDispatcher(Start)) return;
        if (_isStarted)
        {
            return;
        }

        _isStarted = true;
        _isStopped = false;
        var generation = ++_lifetime;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isStopped || generation != _lifetime) return;

            _profileManager.LoadProfile(_configHandler.Data.CurrentFloatingWindowProfile);
            EnsureWindow();
            EnsureLayerRecheckHooks();
            SubscribeThemeChanged();
            _configHandler.Data.PropertyChanged += OnConfigPropertyChanged;
            RefreshRulesetStates();
            ApplyVisibility();
            RefreshLayerRecheckMode();
            RecheckWindowLayer();
            RefreshWindowButtons();
        });
    }

    public void Stop()
    {
        if (PostToDispatcher(Stop)) return;
        if (!_isStarted)
        {
            return;
        }

        _isStarted = false;
        _isStopped = true;
        ++_lifetime;
        if (_window != null)
        {
            _allowWindowClose = true;
            _window.Close();
        }

        DiscardWindowState();

        LayerRecheck50MsTimer.Stop();
        LayerRecheck1MsTimer.Stop();
        RemoveLayerRecheckHooks();
        RemoveGlobalInputHooks();
        UnsubscribeThemeChanged();
        _configHandler.Data.PropertyChanged -= OnConfigPropertyChanged;
        /*
        _deferredButtonRefreshTimer.Stop();
        StopLiquidGlassCapture();
        */
    }

    public void RegisterTrigger(FloatingWindowTrigger trigger)
    {
        if (PostToDispatcher(() => RegisterTrigger(trigger))) return;
        // var isExistingTrigger = _entries.ContainsKey(trigger);
        _entries[trigger] = CreateEntry(trigger);

        PruneButtonWidthCache();
        NotifyEntriesChanged();
    }

    public void EnsureUniqueButtonIds()
    {
        if (PostToDispatcher(EnsureUniqueButtonIds)) return;
        var usedButtonIds = new HashSet<string>();
        var changed = false;

        foreach (var trigger in _entries.Keys.ToList())
        {
            var oldButtonId = trigger.GetButtonId();
            var buttonId = trigger.GetUniqueButtonId(usedButtonIds.Contains);
            usedButtonIds.Add(buttonId);
            _entries[trigger] = CreateEntry(trigger);

            if (!string.Equals(oldButtonId, buttonId, StringComparison.Ordinal))
            {
                changed = true;
            }
        }

        System.Threading.Volatile.Write(ref _publishedEntries, _entries.Values.ToArray());
        if (changed)
        {
            PruneButtonWidthCache();
        }
    }

    private FloatingWindowEntry CreateEntry(FloatingWindowTrigger trigger)
    {
        var buttonId = trigger.GetUniqueButtonId(id => _entries.Any(x =>
            !ReferenceEquals(x.Key, trigger) && string.Equals(x.Value.ButtonId, id, StringComparison.Ordinal)));

        return new FloatingWindowEntry(
            buttonId,
            trigger.GetIcon(),
            trigger.GetButtonName(),
            trigger.ShouldUseRevertStyle(),
            trigger.IsRevertEnabled(),
            trigger.GetLayoutButtonName(),
            trigger.TriggerFromFloatingWindow,
            trigger.CancelIsOnState);
    }

    public void UnregisterTrigger(FloatingWindowTrigger trigger)
    {
        if (PostToDispatcher(() => UnregisterTrigger(trigger))) return;
        if (_entries.Remove(trigger))
        {
            PruneButtonWidthCache();
            NotifyEntriesChanged();
        }
    }

    public void UpdateWindowState()
    {
        if (_isStopped || !_isStarted) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isStopped || !_isStarted) return;
            RefreshRulesetStates();
            ApplyVisibility();
            RefreshLayerRecheckMode();
            RecheckWindowLayer();
            RefreshWindowButtons();
        });
    }

    // private void NotifyEntriesChanged(bool preserveGlassButtonAnimation = false)
    private void NotifyEntriesChanged()
    {
        System.Threading.Volatile.Write(ref _publishedEntries, _entries.Values.ToArray());
        EntriesChanged?.Invoke(this, EventArgs.Empty);
        if (_isStopped || !_isStarted) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isStopped || !_isStarted) return;
            RefreshRulesetStates();
            ApplyVisibility();
            RecheckWindowLayer();
            /*
            if (preserveGlassButtonAnimation && IsLiquidGlassRequested())
            {
                _deferredButtonRefreshTimer.Stop();
                _deferredButtonRefreshTimer.Start();
            }
            else
            {
                _deferredButtonRefreshTimer.Stop();
                RefreshWindowButtons();
            }
            */
            RefreshWindowButtons();
        });
    }

    /*
    private void OnDeferredButtonRefreshTimerTick(object? sender, EventArgs e)
    {
        _deferredButtonRefreshTimer.Stop();
        if (!_isStopped)
        {
            RefreshWindowButtons();
        }
    }
    */

    private void SubscribeThemeChanged()
    {
        if (_isThemeSubscribed || Application.Current == null)
        {
            return;
        }

        Application.Current.PropertyChanged += OnApplicationPropertyChanged;
        _isThemeSubscribed = true;
    }

    private void UnsubscribeThemeChanged()
    {
        if (!_isThemeSubscribed || Application.Current == null)
        {
            return;
        }

        Application.Current.PropertyChanged -= OnApplicationPropertyChanged;
        _isThemeSubscribed = false;
    }

    private void OnApplicationPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (string.Equals(e.Property?.Name, "ActualThemeVariant", StringComparison.Ordinal)
            && _configHandler.Data.FloatingWindowTheme == FollowClassIslandTheme)
        {
            Dispatcher.UIThread.Post(() =>
            {
                RefreshWindowButtons();
                // ApplyLiquidGlassAppearance();
                ApplyWindowAppearance();
            });
        }
    }

    private ThemeVariant ResolveWindowThemeVariant()
    {
        /*
        if (IsLiquidGlassRequested() && _adaptiveBackgroundThemeVariant != null &&
            _configHandler.Data.FloatingWindowTheme is FollowClassIslandTheme or AdaptiveBackgroundTheme)
            return _adaptiveBackgroundThemeVariant;
        */
        return _configHandler.Data.FloatingWindowTheme switch
        {
            LightTheme => ThemeVariant.Light,
            DarkTheme => ThemeVariant.Dark,
            AdaptiveBackgroundTheme => _adaptiveBackgroundThemeVariant
                                       ?? Application.Current?.ActualThemeVariant
                                       ?? ThemeVariant.Dark,
            _ => _window?.ActualThemeVariant ?? Application.Current?.ActualThemeVariant ?? ThemeVariant.Dark
        };
    }

    private bool IsLightTheme()
    {
        return ResolveWindowThemeVariant() == ThemeVariant.Light;
    }

    /// <summary>
    /// 设置悬浮窗主题
    /// </summary>
    /// <param name="theme">0=跟随 ClassIsland, 1=浅色, 2=深色, 3=自适应背景</param>
    public void SetWindowTheme(int theme)
    {
        if (PostToDispatcher(() => SetWindowTheme(theme))) return;
        var normalized = theme is LightTheme or DarkTheme or AdaptiveBackgroundTheme
            ? theme
            : FollowClassIslandTheme;
        if (_configHandler.Data.FloatingWindowTheme == normalized)
        {
            return;
        }

        _configHandler.Data.FloatingWindowTheme = normalized;
        Dispatcher.UIThread.Post(RefreshWindowButtons);
    }

    /// <summary>
    /// 切换到下一个悬浮窗主题
    /// </summary>
    public void ToggleWindowTheme()
    {
        if (PostToDispatcher(ToggleWindowTheme)) return;
        var next = (_configHandler.Data.FloatingWindowTheme + 1) % 4;
        SetWindowTheme(next);
    }

    private void EnsureWindow()
    {
        if (_window != null || _isStopped)
        {
            return;
        }

        _allowWindowClose = false;
        _stackPanel = new StackPanel { Margin = new Thickness(6), Spacing = 6 };
        /*
        _liquidGlassSurface = new GlassSurface
        {
            IsVisible = false,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        */
        _windowContainer = new Border
        {
            Background = TryParseColor("#CC1F1F1F") ??
                         new SolidColorBrush(Color.FromArgb(0xCC, 0x1F, 0x1F, 0x1F)),
            CornerRadius = new CornerRadius(8),
            Child = _stackPanel
        };
        /*
        _windowRoot = new Grid
        {
            Margin = IsLiquidGlassRequested()
                ? new Thickness(LiquidGlassOuterGutter)
                : default,
            Children =
            {
                _liquidGlassSurface,
                _windowContainer
            }
        };
        */
        _window = new Window
        {
            Width = 64,
            Height = 64,
            ShowActivated = false,
            Topmost = _configHandler.Data.FloatingWindowLayer == 1,
            SystemDecorations = SystemDecorations.None,
            Background = Brushes.Transparent,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
            CanResize = false,
            ShowInTaskbar = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            // Content = _windowRoot
            Content = _windowContainer
        };

        _window.Loaded += OnWindowLoaded;
        _window.Opened += OnWindowOpened;
        _window.SizeChanged += OnWindowSizeChanged;
        _window.PointerCaptureLost += (_, _) =>
        {
            if (_window == null || !_isDraggingWindow || _isStopped) return;
            _dragInitiated = _pointerPressed = _touchDragAllowed = false;
            EndWindowDragCapture();
            _window.Position = ClampToVisibleScreen(_window.Position);
            SavePosition(_window.Position);
        };
        _window.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, true);
        _window.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, true);
        _window.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, true);
        _window.Closing += (_, e) =>
        {
            if (!_allowWindowClose)
            {
                e.Cancel = true;
                // 不在 Closing 事件中调用 Show()，窗口可能处于关闭过程中
            }
            else
            {
                // StopLiquidGlassCapture();
                _themeSampler.Stop();
            }
        };
        _window.PropertyChanged += OnWindowPropertyChanged;
        _window.ActualThemeVariantChanged += (_, _) =>
        {
            if (_configHandler.Data.FloatingWindowTheme != FollowClassIslandTheme) return;
            RefreshWindowButtons();
            // ApplyLiquidGlassAppearance();
            ApplyWindowAppearance();
        };

        _window.Position = new PixelPoint(_configHandler.Data.FloatingWindowPositionX, _configHandler.Data.FloatingWindowPositionY);
        ApplyToolWindowStyle(_window);
        ApplyWindowAppearance();
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, _window))
        {
            return;
        }

        // UpdateLiquidGlassCaptureLoop();

        QueueWindowBoundsClamp();
    }

    private void QueueWindowBoundsClamp()
    {
        if (_window == null || _windowBoundsClampQueued)
        {
            return;
        }

        var targetWindow = _window;
        _windowBoundsClampQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _windowBoundsClampQueued = false;
            if (!ReferenceEquals(_window, targetWindow))
            {
                return;
            }

            var clamped = ClampToVisibleScreen(targetWindow.Position);
            if (clamped != targetWindow.Position)
            {
                targetWindow.Position = clamped;
                SavePosition(clamped);
            }
        }, DispatcherPriority.Background);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_window == null || _restoringFromMinimized || _isStopped)
        {
            return;
        }

        if (e.Property == Visual.IsVisibleProperty) RefreshLayerRecheckMode();
        if (e.Property == Window.WindowStateProperty && _window.WindowState == WindowState.Minimized)
        {
            RestoreWindowFromMinimized();
        }
    }

    private void RestoreWindowFromMinimized()
    {
        if (_window == null || _restoringFromMinimized || _isStopped)
        {
            return;
        }

        _restoringFromMinimized = true;

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (_window == null || _isStopped)
                {
                    return;
                }

                if (!_window.IsVisible)
                {
                    try { _window.Show(); }
                    catch (InvalidOperationException)
                    {
                        DiscardWindowState();
                    }
                }

                if (_window != null)
                {
                    _window.WindowState = WindowState.Normal;
                }
            }
            finally
            {
                _restoringFromMinimized = false;
            }
        }, DispatcherPriority.Background);
    }

    private void OnWindowLoaded(object? sender, RoutedEventArgs e)
    {
        if (_window == null || !ReferenceEquals(sender, _window))
        {
            return;
        }

        EnsureWindowPositionVisibleOnStartup();
        RecheckWindowLayer();
        // ApplyLiquidGlassAppearance();
        ApplyWindowAppearance();
        // UpdateLiquidGlassCaptureLoop();
        UpdateAdaptiveThemeSampling();
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _window) || _isStopped)
        {
            return;
        }

        ApplyToolWindowStyle(_window!);
        ApplyWindowAppearance();
        UpdateAdaptiveThemeSampling();
    }

    private void OnConfigPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_isStopped || PostToDispatcher(() => OnConfigPropertyChanged(sender, e))) return;
        if (e.PropertyName is nameof(MainConfigData.ShowFloatingWindow) or nameof(MainConfigData.EnableFloatingWindowFeature))
            ApplyVisibility();
        // if (e.PropertyName is nameof(MainConfigData.FloatingWindowTheme) or nameof(MainConfigData.FloatingWindowAppearanceStyle))
        if (e.PropertyName == nameof(MainConfigData.FloatingWindowTheme))
        {
            _adaptiveBackgroundThemeVariant = null;
        }

        /*
        if (e.PropertyName is nameof(MainConfigData.FloatingWindowAppearanceStyle)
            or nameof(MainConfigData.FloatingWindowLiquidGlass)
            or nameof(MainConfigData.FloatingWindowGlassButtonScaleDip)
            or nameof(MainConfigData.FloatingWindowOpacity)
        */
        if (e.PropertyName is nameof(MainConfigData.FloatingWindowOpacity)
            or nameof(MainConfigData.FloatingWindowTheme)
            or nameof(MainConfigData.FloatingWindowScale)
            or nameof(MainConfigData.FloatingWindowIconSize)
            or nameof(MainConfigData.FloatingWindowTextSize)
            or nameof(MainConfigData.FloatingWindowShadowEnabled)
            or nameof(MainConfigData.FloatingWindowDragHandleAlwaysVisible))
        {
            Dispatcher.UIThread.Post(() =>
            {
                RefreshWindowButtons();
                // ApplyLiquidGlassAppearance();
                ApplyWindowAppearance();
                // UpdateLiquidGlassCaptureLoop();
                UpdateAdaptiveThemeSampling();
            });
        }
    }

    /*
    private bool IsLiquidGlassRequested() =>
        _configHandler.Data.FloatingWindowAppearanceStyle != GlassStyle.Classic;

    private void UpdateLiquidGlassCaptureLoop()
    {
        var config = _configHandler.Data;
        bool glass = IsLiquidGlassRequested();
        if (_isStopped || _window is not { IsVisible: true } window || _liquidGlassSurface is not { } surface ||
            (!glass && config.FloatingWindowTheme != AdaptiveBackgroundTheme))
        {
            _glassCapture.Stop();
            return;
        }

        bool? fixedLight = config.FloatingWindowTheme switch
        {
            LightTheme => true,
            DarkTheme => false,
            _ => null
        };
        var settings = config.FloatingWindowLiquidGlass;
        double scale = Math.Clamp(config.FloatingWindowScale, .5, 2);
        _glassCapture.Configure(window, surface, settings, settings.CornerRadius * scale,
            scale, light: fixedLight, themeOnly: !glass);
    }
    */
    private void UpdateAdaptiveThemeSampling()
    {
        if (!_isStopped && _window is { IsVisible: true } window &&
            _configHandler.Data.FloatingWindowTheme == AdaptiveBackgroundTheme)
            _themeSampler.Start(window);
        else
            _themeSampler.Stop();
    }

    private void UpdateAdaptiveBackgroundTheme(bool light)
    {
        var previous = IsLightTheme();
        _adaptiveBackgroundThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        if (previous == light) return;
        /*
        _glassForeground.Color = light ? Color.FromRgb(20, 22, 25) : Colors.White;
        if (!IsLiquidGlassRequested()) RefreshWindowButtons();
        ApplyLiquidGlassAppearance();
        */
        RefreshWindowButtons();
        ApplyWindowAppearance();
    }

    /*
    private void StopLiquidGlassCapture()
    {
        _isDraggingWindow = false;
        _glassCapture.Stop();
    }

    private void ApplyLiquidGlassAppearance()
    {
        if (_windowContainer == null || _liquidGlassSurface == null || _windowRoot == null) return;
        var config = _configHandler.Data;
        var scale = Math.Clamp(config.FloatingWindowScale, 0.5, 2);
        bool glass = IsLiquidGlassRequested();
        bool light = IsLightTheme();
        double radius = glass ? config.FloatingWindowLiquidGlass.CornerRadius * scale : 8;

        _windowRoot.Margin = glass ? new Thickness(LiquidGlassOuterGutter) : default;
        _liquidGlassSurface.IsVisible = glass;
        _liquidGlassSurface.SetMaterial(light, radius, config.FloatingWindowShadowEnabled);
        _windowContainer.CornerRadius = new CornerRadius(radius);
        _windowContainer.Background = glass ? Brushes.Transparent :
            CreateFallbackWindowBrush(light, Math.Clamp(config.FloatingWindowOpacity, 10, 100) / 100.0);
        _windowContainer.BoxShadow = glass || !config.FloatingWindowShadowEnabled
            ? default : CreateFallbackShadow(light, scale);
    }
    */
    private void ApplyWindowAppearance()
    {
        if (_windowContainer == null) return;
        var config = _configHandler.Data;
        bool light = IsLightTheme();
        _windowContainer.Background = CreateFallbackWindowBrush(light, Math.Clamp(config.FloatingWindowOpacity, 10, 100) / 100.0);
        var gutter = config.FloatingWindowShadowEnabled ? 20 * Math.Clamp(config.FloatingWindowScale, 0.5, 2) : 0;
        _windowContainer.Margin = new Thickness(gutter, gutter, gutter, gutter * 1.3);
        _windowContainer.BoxShadow = config.FloatingWindowShadowEnabled
            ? CreateFallbackShadow(light, Math.Clamp(config.FloatingWindowScale, 0.5, 2))
            : default;
    }

    private static IBrush CreateFallbackWindowBrush(bool isLightTheme, double opacity)
    {
        var alpha = (byte)Math.Round(255 * opacity);
        return new SolidColorBrush(isLightTheme
            ? Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(alpha, 0x1F, 0x1F, 0x1F));
    }

    private static BoxShadows CreateFallbackShadow(bool isLightTheme, double scale)
    {
        return new BoxShadows(new BoxShadow
        {
            OffsetX = 0,
            OffsetY = 6 * scale,
            Blur = 18 * scale,
            Spread = 0,
            Color = isLightTheme ? Color.Parse("#28000000") : Color.Parse("#60000000")
        });
    }

    private bool _rulesetHidingWindow = false;
    private readonly HashSet<string> _rulesetHiddenButtons = new();
    private readonly HashSet<int> _rulesetHiddenRows = new();

    private (bool WindowChanged, bool ButtonsChanged, bool RowsChanged) RefreshRulesetStates()
    {
        var windowChanged = CheckFloatingWindowRulesetCore();
        var buttonsChanged = CheckButtonRulesetsCore();
        var rowsChanged = CheckRowRulesetsCore();
        return (windowChanged, buttonsChanged, rowsChanged);
    }

    private void EvaluateRulesetsAndRefreshUi()
    {
        if (_isStopped)
        {
            return;
        }

        var (_, buttonsChanged, rowsChanged) = RefreshRulesetStates();
        ApplyVisibility();
        if (buttonsChanged || rowsChanged)
        {
            RefreshWindowButtons();
        }
    }

    private bool CheckFloatingWindowRulesetCore()
    {
        bool shouldHide;
        if (!_configHandler.Data.FloatingWindowRulesetEnabled)
        {
            shouldHide = false;
        }
        else
        {
            var rulesetService = _rulesetService ?? IAppHost.TryGetService<IRulesetService>();
            var windowRuleset = _configHandler.Data.FloatingWindowRuleset;
            shouldHide = windowRuleset != null &&
                         rulesetService != null &&
                         rulesetService.IsRulesetSatisfied(windowRuleset);
        }

        if (shouldHide == _rulesetHidingWindow)
        {
            return false;
        }

        _rulesetHidingWindow = shouldHide;
        return true;
    }

    private bool CheckButtonRulesetsCore()
    {
        var rulesetService = _rulesetService ?? IAppHost.TryGetService<IRulesetService>();
        var nextHidden = FloatingWindowRowLayoutResolver.EvaluateHiddenButtons(
            _entries.Values.Select(entry => entry.ButtonId),
            _profileManager.CurrentProfile.FloatingWindowButtonRulesets,
            rulesetService is null ? null : rulesetService.IsRulesetSatisfied);

        if (_rulesetHiddenButtons.SetEquals(nextHidden))
        {
            return false;
        }

        _rulesetHiddenButtons.Clear();
        _rulesetHiddenButtons.UnionWith(nextHidden);
        return true;
    }

    private bool CheckRowRulesetsCore()
    {
        var rulesetService = _rulesetService ?? IAppHost.TryGetService<IRulesetService>();
        var nextHidden = FloatingWindowRowLayoutResolver.EvaluateHiddenRows(
            _profileManager.CurrentProfile.FloatingWindowRowRulesets,
            rulesetService is null ? null : rulesetService.IsRulesetSatisfied);

        if (_rulesetHiddenRows.SetEquals(nextHidden))
        {
            return false;
        }

        _rulesetHiddenRows.Clear();
        _rulesetHiddenRows.UnionWith(nextHidden);
        return true;
    }

    private void ApplyVisibility()
    {
        if (_isStopped || !_isStarted) return;
        EnsureWindow();
        if (_window == null)
        {
            return;
        }

        var shouldShow = _configHandler.Data.EnableFloatingWindowFeature && _configHandler.Data.ShowFloatingWindow &&
                         !_rulesetHidingWindow && HasAnyVisibleButton();
        if (shouldShow == _window.IsVisible) return;

        if (shouldShow)
        {
            if (!_window.IsVisible)
            {
                try
                {
                    RefreshWindowButtons();
                    ApplyWindowAppearance();
                    _window.Show();
                }
                catch (InvalidOperationException)
                {
                    DiscardWindowState();
                    if (_isStopped) return;
                    EnsureWindow();
                    if (_window != null)
                    {
                        try { _window.Show(); }
                        catch (InvalidOperationException) { /* 放弃重建 */ }
                    }
                }
            }
        }
        else
        {
            if (_window != null && _window.IsVisible)
            {
                try
                {
                    _window.Hide();
                    // StopLiquidGlassCapture();
                    _isDraggingWindow = false;
                    _themeSampler.Stop();
                }
                catch (InvalidOperationException)
                {
                    DiscardWindowState();
                }
            }
        }

        RefreshLayerRecheckMode();
        UpdateAdaptiveThemeSampling();
    }

    private void DiscardWindowState()
    {
        _window = null;
        // StopLiquidGlassCapture();
        _themeSampler.Stop();
        // _windowRoot = null;
        _stackPanel = null;
        _windowContainer = null;
        // _liquidGlassSurface = null;
        _touchDragHandle = null;
        _windowBoundsClampQueued = false;
        _pointerPressed = false;
        _dragInitiated = false;
        _isDraggingWindow = false;
        _touchDragAllowed = false;
    }

    private void RefreshWindowButtons()
    {
        if (_stackPanel == null)
        {
            return;
        }

        var profile = _profileManager.CurrentProfile;
        var config = _configHandler.Data;
        var scale = Math.Clamp(config.FloatingWindowScale, 0.5, 2.0);
        var iconSize = Math.Clamp(config.FloatingWindowIconSize, 15, 50) * scale;
        var textSize = Math.Clamp(config.FloatingWindowTextSize, 8, 30) * scale;
        var isLightTheme = IsLightTheme();
        /*
        var useLiquidGlass = IsLiquidGlassRequested();
        _glassForeground.Color = isLightTheme ? Color.FromRgb(20, 22, 25) : Colors.White;
        IBrush contentForeground = useLiquidGlass ? _glassForeground : isLightTheme ? Brushes.Black : Brushes.White;
        */
        IBrush contentForeground = isLightTheme ? Brushes.Black : Brushes.White;

        /*
        if (_lastButtonLayoutStyle != config.FloatingWindowAppearanceStyle ||
            double.IsNaN(_lastButtonLayoutScale) ||
            Math.Abs(_lastButtonLayoutScale - scale) > 0.0001)
        */
        if (double.IsNaN(_lastButtonLayoutScale) || Math.Abs(_lastButtonLayoutScale - scale) > 0.0001)
        {
            _buttonWidthCache.Clear();
            // _lastButtonLayoutStyle = config.FloatingWindowAppearanceStyle;
            _lastButtonLayoutScale = scale;
        }

        _stackPanel.Orientation = Orientation.Vertical;
        /*
        _stackPanel.Spacing = (useLiquidGlass ? 4 : 6) * scale;
        _stackPanel.Margin = new Thickness((useLiquidGlass ? 12 : 6) * scale);
        */
        _stackPanel.Spacing = 6 * scale;
        _stackPanel.Margin = new Thickness(6 * scale);
        _stackPanel.HorizontalAlignment = HorizontalAlignment.Center;

        _stackPanel.Children.Clear();
        _touchDragHandle = null;

        foreach (var row in GetOrderedRows())
        {
            var rowPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                // Spacing = (useLiquidGlass ? 4 : 6) * scale,
                Spacing = 6 * scale,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            foreach (var entry in row.Entries)
            {
                var buttonForeground = contentForeground;
                var iconBlock = FloatingWindowIconProvider.CreateIconControl(
                    entry.Icon, iconSize, buttonForeground);

                var nameBlock = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(entry.Name) ? "触发" : entry.Name,
                    FontSize = textSize,
                    // FontWeight = useLiquidGlass ? FontWeight.SemiBold : FontWeight.Normal,
                    FontWeight = FontWeight.Normal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    // TextWrapping = useLiquidGlass ? TextWrapping.NoWrap : TextWrapping.Wrap,
                    TextWrapping = TextWrapping.Wrap,
                    // TextTrimming = useLiquidGlass ? TextTrimming.CharacterEllipsis : TextTrimming.None,
                    TextTrimming = TextTrimming.None,
                    MaxWidth = 100 * scale,
                    // Margin = useLiquidGlass ? default : new Thickness(0, 2 * scale, 0, 0),
                    Margin = new Thickness(0, 2 * scale, 0, 0),
                    Foreground = buttonForeground
                };

                var contentPanel = new StackPanel
                {
                    // Orientation = useLiquidGlass ? Orientation.Horizontal : Orientation.Vertical,
                    Orientation = Orientation.Vertical,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    // Spacing = useLiquidGlass ? 7 * scale : 2 * scale,
                    Spacing = 2 * scale,
                    Children =
                    {
                        iconBlock,
                        nameBlock
                    }
                };

                var button = new Button
                {
                    Content = contentPanel,
                    // MinWidth = useLiquidGlass ? 104 * scale : 54 * scale,
                    MinWidth = 54 * scale,
                    // MinHeight = useLiquidGlass ? 48 * scale : 52 * scale,
                    MinHeight = 52 * scale,
                    /*
                    Padding = useLiquidGlass
                        ? new Thickness(14 * scale, 4 * scale)
                        : new Thickness(6 * scale, 4 * scale),
                    */
                    Padding = new Thickness(6 * scale, 4 * scale),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Foreground = buttonForeground,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center
                };

                /*
                if (useLiquidGlass)
                {
                    nameBlock.MaxWidth = 150 * scale;
                }
                */

                if (entry.IsRevertStyleActive)
                {
                    /*
                    button.Background = useLiquidGlass
                        ? Brushes.Transparent
                        : TryGetButtonPointerOverBrush() ??
                          new SolidColorBrush(Color.FromArgb(80, 255, 255, 255));
                    */
                    button.Background = TryGetButtonPointerOverBrush() ??
                        new SolidColorBrush(Color.FromArgb(80, 255, 255, 255));

                    if (_buttonWidthCache.TryGetValue(entry.ButtonId, out var cachedWidth) && cachedWidth > 0)
                    {
                        button.Width = cachedWidth;
                    }
                }
                else
                {
                    button.Width = double.NaN;
                }

                Control buttonHost = button;
                /*
                if (useLiquidGlass)
                {
                    button.CornerRadius = new CornerRadius(999);
                    var glassButton = new GlassButton
                    {
                        Child = button,
                        Source = _liquidGlassSurface,
                        Selected = entry.IsRevertStyleActive,
                        ShadowEnabled = config.FloatingWindowShadowEnabled,
                        ScaleDip = config.FloatingWindowGlassButtonScaleDip,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    buttonHost = glassButton;
                }
                */

                if (!entry.IsRevertStyleActive)
                {
                    EventHandler? layoutUpdatedHandler = null;
                    layoutUpdatedHandler = (_, _) =>
                    {
                        var width = button.Bounds.Width;
                        if (width > 0)
                        {
                            _buttonWidthCache[entry.ButtonId] = width;
                            buttonHost.LayoutUpdated -= layoutUpdatedHandler;
                        }
                    };
                    buttonHost.LayoutUpdated += layoutUpdatedHandler;
                }

                button.PointerPressed += (_, e) =>
                {
                    if (!entry.IsRevertStyleActive || !entry.IsRevertEnabled)
                    {
                        return;
                    }

                    if (e.GetCurrentPoint(button).Properties.IsRightButtonPressed)
                    {
                        entry.CancelIsOnAction();
                        e.Handled = true;
                    }
                };

                button.Click += (_, _) => entry.TriggerAction();
                /*
                if (useLiquidGlass && rowPanel.Children.Count > 0)
                    rowPanel.Children.Add(GlassSeparator(true, scale));
                */
                rowPanel.Children.Add(buttonHost);
            }

            /*
            if (useLiquidGlass && _stackPanel.Children.Count > 0)
                _stackPanel.Children.Add(GlassSeparator(false, scale));
            */
            _stackPanel.Children.Add(rowPanel);
        }

        // 仅在"至少有一个可见按钮"时才显示拖拽把手，避免孤零零一个把手
        var hasVisibleButtons = _stackPanel.Children.Count > 0;
        if (hasVisibleButtons)
        {
            _touchDragHandle = CreateTouchDragHandle(scale, contentForeground);
            UpdateDragHandleVisibility();
            _stackPanel.Children.Insert(0, _touchDragHandle);
        }
    }

    /// <summary>
    /// 判断是否至少有 1 个按钮在"经过规则集过滤后"是可见的。
    /// 用于避免悬浮窗在没有任何可见按钮时（被规则集全部隐藏）仍然显示。
    /// </summary>
    private bool HasAnyVisibleButton()
    {
        if (_entries.Count == 0)
        {
            return false;
        }

        var validButtonIds = _entries.Values
            .Select(x => x.ButtonId)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return FloatingWindowRowLayoutResolver.HasAnyVisibleButton(
            _profileManager.CurrentProfile,
            validButtonIds,
            _rulesetHiddenButtons,
            _rulesetHiddenRows);
    }

    private List<IndexedEntryRow<FloatingWindowEntry>> GetOrderedRows()
    {
        var profile = _profileManager.CurrentProfile;
        var validButtonIds = _entries.Values
            .Select(x => x.ButtonId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        // Resolve against currently registered buttons without mutating saved layouts.
        var entriesById = _entries.Values
            .GroupBy(x => x.ButtonId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        return FloatingWindowRowLayoutResolver.ResolveVisibleRows(
            profile,
            validButtonIds,
            entriesById,
            _rulesetHiddenButtons,
            _rulesetHiddenRows);
    }

    private void PruneButtonWidthCache()
    {
        if (_buttonWidthCache.Count == 0)
        {
            return;
        }

        var validIds = _entries.Values.Select(x => x.ButtonId).ToHashSet();
        var staleIds = _buttonWidthCache.Keys.Where(id => !validIds.Contains(id)).ToList();
        foreach (var id in staleIds)
        {
            _buttonWidthCache.Remove(id);
        }
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_window == null)
        {
            return;
        }

        UpdateInputMode(e.Pointer.Type);

        if (_isTouchDeviceDetected)
        {
            if (!IsTouchLikePointer(e) || !IsEventFromTouchDragHandle(e.Source))
            {
                _touchDragAllowed = false;
                return;
            }

            _touchDragAllowed = true;
            _touchDragStartScreenPoint = _window.PointToScreen(e.GetPosition(_window));
            _touchDragStartWindowPosition = _window.Position;
            BeginWindowDragCapture();
            e.Pointer.Capture(_window);
            e.Handled = true;
            return;
        }

        if (!e.GetCurrentPoint(_window).Properties.IsLeftButtonPressed)
        {
            return;
        }

        /*
        // Glass buttons own their press deformation and click. Drag only from the material's
        // empty area or the explicit handle so a click never moves the window.
        if (IsEventFromGlassButton(e.Source))
        {
            return;
        }
        */

        _pointerPressed = true;
        _dragInitiated = false;
        _pointerDownPoint = e.GetPosition(_window);
        _dragStartScreenPoint = _window.PointToScreen(_pointerDownPoint);
        _dragStartWindowPosition = _window.Position;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_window == null)
        {
            return;
        }

        UpdateInputMode(e.Pointer.Type);

        if (_isTouchDeviceDetected)
        {
            if (!IsTouchLikePointer(e) || !_touchDragAllowed)
            {
                return;
            }

            var screenPoint = _window.PointToScreen(e.GetPosition(_window));
            var deltaX = screenPoint.X - _touchDragStartScreenPoint.X;
            var deltaY = screenPoint.Y - _touchDragStartScreenPoint.Y;
            var target = new PixelPoint(_touchDragStartWindowPosition.X + deltaX,
                _touchDragStartWindowPosition.Y + deltaY);
            _window.Position = ClampToVisibleScreen(target);
            e.Handled = true;
            return;
        }

        if (!_pointerPressed)
        {
            return;
        }

        if (!_dragInitiated)
        {
            var point = e.GetPosition(_window);
            var dx = point.X - _pointerDownPoint.X;
            var dy = point.Y - _pointerDownPoint.Y;

            if (Math.Abs(dx) + Math.Abs(dy) < 4)
            {
                return;
            }

            _dragInitiated = true;
            // Capture the pointer in every theme. Native BeginMoveDrag may consume
            // the release before Avalonia can persist the final position.
            e.Pointer.Capture(_window);
            BeginWindowDragCapture();
            e.Handled = true;
        }

        if (_isDraggingWindow)
        {
            var screenPoint = _window.PointToScreen(e.GetPosition(_window));
            var target = new PixelPoint(
                _dragStartWindowPosition.X + screenPoint.X - _dragStartScreenPoint.X,
                _dragStartWindowPosition.Y + screenPoint.Y - _dragStartScreenPoint.Y);
            _window.Position = ClampToVisibleScreen(target);
            e.Handled = true;
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_window == null)
        {
            return;
        }

        /*
        if (!_isTouchDeviceDetected && IsEventFromGlassButton(e.Source))
        {
            _pointerPressed = false;
            _dragInitiated = false;
            return;
        }
        */

        UpdateInputMode(e.Pointer.Type);

        if (_isTouchDeviceDetected)
        {
            if (!IsTouchLikePointer(e))
            {
                return;
            }

            var wasTouchDragging = _touchDragAllowed;
            _touchDragAllowed = false;
            if (!wasTouchDragging)
            {
                return;
            }

            EndWindowDragCapture();
            e.Pointer.Capture(null);
            var touchClamped = ClampToVisibleScreen(_window.Position);
            _window.Position = touchClamped;
            SavePosition(touchClamped);
            e.Handled = true;
            return;
        }

        _pointerPressed = false;
        var wasWindowDragging = _isDraggingWindow;
        _dragInitiated = false;
        e.Pointer.Capture(null);

        if (wasWindowDragging)
        {
            EndWindowDragCapture();
        }

        var clamped = ClampToVisibleScreen(_window.Position);
        _window.Position = clamped;
        SavePosition(clamped);
    }

    private void BeginWindowDragCapture()
    {
        if (_isDraggingWindow)
        {
            return;
        }

        _isDraggingWindow = true;
        // UpdateLiquidGlassCaptureLoop();
    }

    private void EndWindowDragCapture()
    {
        if (!_isDraggingWindow)
        {
            return;
        }

        _isDraggingWindow = false;
        // UpdateLiquidGlassCaptureLoop();
    }

    /*
    private Border GlassSeparator(bool vertical, double scale) => new()
    {
        Background = _glassForeground,
        IsHitTestVisible = false,
        Opacity = .16,
        Width = vertical ? .75 : double.NaN,
        Height = vertical ? double.NaN : .75,
        Margin = vertical ? new Thickness(0, 9 * scale) : new Thickness(10 * scale, 0)
    };
    */

    private Border CreateTouchDragHandle(double scale, IBrush foreground)
    {
        var handle = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(999),
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(13 * scale, 5 * scale),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 3 * scale,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    CreateDragHandleDot(scale, foreground),
                    CreateDragHandleDot(scale, foreground),
                    CreateDragHandleDot(scale, foreground)
                }
            }
        };

        return handle;
    }

    private static Border CreateDragHandleDot(double scale, IBrush foreground)
    {
        return new Border
        {
            Width = 3 * scale,
            Height = 3 * scale,
            CornerRadius = new CornerRadius(999),
            Background = foreground,
            Opacity = 0.62
        };
    }

    private bool IsEventFromTouchDragHandle(object? source)
    {
        if (_touchDragHandle == null || source is not Visual visual)
        {
            return false;
        }

        var current = visual;
        while (current != null)
        {
            if (ReferenceEquals(current, _touchDragHandle))
            {
                return true;
            }

            current = current.GetVisualParent();
        }

        return false;
    }

    /*
    private static bool IsEventFromGlassButton(object? source)
    {
        if (source is not Visual visual)
        {
            return false;
        }

        var current = visual;
        while (current != null)
        {
            if (current is GlassButton)
            {
                return true;
            }

            current = current.GetVisualParent();
        }

        return false;
    }
    */


    private bool IsTouchLikePointer(PointerEventArgs e)
    {
        return e.Pointer.Type == PointerType.Touch
               || (e.Pointer.Type == PointerType.Mouse && IsRecentTouchGeneratedMouseEvent());
    }

    private bool IsRecentTouchGeneratedMouseEvent()
    {
        return DateTime.UtcNow - _lastTouchGeneratedMouseEventAt <= TouchLikeMouseGracePeriod;
    }

    private void UpdateInputMode(PointerType pointerType)
    {
        if (pointerType == PointerType.Touch)
        {
            SetTouchInputMode(true);
            return;
        }

        if (pointerType == PointerType.Mouse)
        {
            if (IsRecentTouchGeneratedMouseEvent())
            {
                SetTouchInputMode(true);
                return;
            }

            SetTouchInputMode(false);
            return;
        }

        if (pointerType == PointerType.Pen)
        {
            SetTouchInputMode(false);
        }
    }

    private void SetTouchInputMode(bool isTouch)
    {
        if (_isTouchDeviceDetected == isTouch)
        {
            return;
        }

        _isTouchDeviceDetected = isTouch;
        EndWindowDragCapture();
        _pointerPressed = false;
        _dragInitiated = false;
        _touchDragAllowed = false;
        Dispatcher.UIThread.Post(UpdateDragHandleVisibility);
    }

    private void UpdateDragHandleVisibility()
    {
        if (_touchDragHandle == null)
        {
            return;
        }

        _touchDragHandle.IsVisible = _isTouchDeviceDetected ||
                                     _configHandler.Data.FloatingWindowDragHandleAlwaysVisible;
    }

    private void EnsureGlobalInputHooks()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            return;
        }

        _lowLevelMouseProc ??= OnLowLevelMouse;
        _mouseHook = SetWindowsHookEx(WhMouseLl, _lowLevelMouseProc, IntPtr.Zero, 0);
    }

    private void RemoveGlobalInputHooks()
    {
        if (_mouseHook == IntPtr.Zero)
        {
            return;
        }

        UnhookWindowsHookEx(_mouseHook);
        _mouseHook = IntPtr.Zero;
    }

    private IntPtr OnLowLevelMouse(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || lParam == IntPtr.Zero)
        {
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        var message = unchecked((uint)wParam.ToInt64());
        if (message != WmMouseMove && message != WmLButtonDown && message != WmRButtonDown)
        {
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        try
        {
            UpdateTouchFromHook(message, lParam);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void UpdateTouchFromHook(uint message, IntPtr lParam)
    {
        var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
        var extra = unchecked((ulong)info.dwExtraInfo.ToInt64());
        var isTouchGenerated = (extra & MiWpSignatureMask) == MiWpSignature;

        if (isTouchGenerated)
        {
            _lastTouchGeneratedMouseEventAt = DateTime.UtcNow;
            SetTouchInputMode(true);
        }
        else if (message == WmLButtonDown || message == WmRButtonDown)
        {
            SetTouchInputMode(false);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private PixelRect GetWindowRect(PixelPoint position)
    {
        if (_window == null)
        {
            return new PixelRect(position.X, position.Y, 0, 0);
        }

        var size = GetWindowPixelSize();
        return new PixelRect(position.X, position.Y, size.Width, size.Height);
    }

    private bool IsWindowInsideAnyScreen(PixelRect rect)
    {
        if (_window?.Screens?.All is not { } screens || screens.Count == 0)
        {
            return true;
        }

        return screens.Any(screen => screen.WorkingArea.Intersects(rect));
    }

    private PixelPoint GetCenteredPositionOnPrimaryScreen()
    {
        if (_window?.Screens?.Primary is not { } primary || _window == null)
        {
            return _window?.Position ?? new PixelPoint(0, 0);
        }

        var area = primary.WorkingArea;
        var size = GetWindowPixelSize();
        var width = size.Width;
        var height = size.Height;

        var x = area.X + (area.Width - width) / 2;
        var y = area.Y + (area.Height - height) / 2;
        return new PixelPoint(x, y);
    }

    private PixelPoint ClampToVisibleScreen(PixelPoint position)
    {
        if (_window == null)
        {
            return position;
        }

        var screens = _window.Screens?.All;
        if (screens == null || screens.Count == 0)
        {
            return position;
        }

        var size = GetWindowPixelSize();
        var area = BestWorkArea(new PixelRect(position, size), screens.Select(screen => screen.WorkingArea));
        var width = size.Width;
        var height = size.Height;

        var minX = area.X;
        var minY = area.Y;
        var maxX = area.X + Math.Max(0, area.Width - width);
        var maxY = area.Y + Math.Max(0, area.Height - height);

        return new PixelPoint(Math.Clamp(position.X, minX, maxX), Math.Clamp(position.Y, minY, maxY));
    }

    internal static PixelRect BestWorkArea(PixelRect requested, IEnumerable<PixelRect> areas)
    {
        static long Overlap(PixelRect a, PixelRect b) =>
            (long)Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X)) *
            Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y));

        var x = requested.X + requested.Width / 2d;
        var y = requested.Y + requested.Height / 2d;
        return areas.OrderByDescending(area => Overlap(area, requested))
            .ThenBy(area => Math.Pow(Math.Clamp(x, area.X, area.Right) - x, 2) +
                            Math.Pow(Math.Clamp(y, area.Y, area.Bottom) - y, 2)).First();
    }

    private PixelSize GetWindowPixelSize()
    {
        if (_window == null)
        {
            return new PixelSize(1, 1);
        }

        var scaling = double.IsFinite(_window.RenderScaling) && _window.RenderScaling > 0 ? _window.RenderScaling : 1;
        var dipSize = _window.ClientSize.Width > 0 && _window.ClientSize.Height > 0
            ? _window.ClientSize
            : new Size(_window.Bounds.Width, _window.Bounds.Height);
        return new PixelSize(
            Math.Max(1, (int)Math.Ceiling(dipSize.Width * scaling)),
            Math.Max(1, (int)Math.Ceiling(dipSize.Height * scaling)));
    }

    private void EnsureWindowPositionVisibleOnStartup()
    {
        if (_window == null)
        {
            return;
        }

        var configured = new PixelPoint(_configHandler.Data.FloatingWindowPositionX, _configHandler.Data.FloatingWindowPositionY);
        var rect = GetWindowRect(configured);
        var target = IsWindowInsideAnyScreen(rect) ? ClampToVisibleScreen(configured) : GetCenteredPositionOnPrimaryScreen();

        _window.Position = target;
        SavePosition(target, forceSave: configured != target);
    }

    private void SavePosition(PixelPoint position, bool forceSave = false)
    {
        var changed = false;

        if (_configHandler.Data.FloatingWindowPositionX != position.X)
        {
            _configHandler.Data.FloatingWindowPositionX = position.X;
            changed = true;
        }

        if (_configHandler.Data.FloatingWindowPositionY != position.Y)
        {
            _configHandler.Data.FloatingWindowPositionY = position.Y;
            changed = true;
        }

        if (forceSave && !changed)
        {
            _configHandler.ScheduleSave();
        }
    }

    private void EnsureLayerRecheckHooks()
    {
        if (_winEventProc == null)
        {
            _winEventProc = OnWinEvent;
        }

        LayerRecheck50MsTimer.Tick -= OnLayerRecheck50MsTimerTick;
        LayerRecheck50MsTimer.Tick += OnLayerRecheck50MsTimerTick;
        LayerRecheck1MsTimer.Tick -= OnLayerRecheck1MsTimerTick;
        LayerRecheck1MsTimer.Tick += OnLayerRecheck1MsTimerTick;

        // 规则集巡检由 ILessonsService.PostMainTimerTicked 与 IRulesetService.StatusUpdated 驱动
        _lessonsService ??= IAppHost.TryGetService<ILessonsService>();
        if (_lessonsService != null)
        {
            _lessonsService.PostMainTimerTicked -= OnPostMainTimerTicked;
            _lessonsService.PostMainTimerTicked += OnPostMainTimerTicked;
        }

        _rulesetService ??= IAppHost.TryGetService<IRulesetService>();
        if (_rulesetService != null)
        {
            _rulesetService.StatusUpdated -= OnRulesetStatusUpdated;
            _rulesetService.StatusUpdated += OnRulesetStatusUpdated;
        }
    }

    private void RemoveLayerRecheckHooks()
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = default;
        }

        if (_reorderHook != IntPtr.Zero)
        {
            UnhookWinEvent(_reorderHook);
            _reorderHook = default;
        }

        LayerRecheck50MsTimer.Tick -= OnLayerRecheck50MsTimerTick;
        LayerRecheck1MsTimer.Tick -= OnLayerRecheck1MsTimerTick;

        if (_lessonsService != null)
        {
            _lessonsService.PostMainTimerTicked -= OnPostMainTimerTicked;
        }

        if (_rulesetService != null)
        {
            _rulesetService.StatusUpdated -= OnRulesetStatusUpdated;
        }
    }

    private void RefreshLayerRecheckMode()
    {
        if (_isStopped || _window is not { IsVisible: true })
        {
            RemoveGlobalInputHooks();
            RemoveForegroundHook();
            RemoveReorderHook();
            LayerRecheck50MsTimer.Stop();
            LayerRecheck1MsTimer.Stop();
            return;
        }
        EnsureGlobalInputHooks();
        var mode = _configHandler.Data.FloatingWindowLayerRecheckMode;
        var useReorderHook = mode == 0;
        var useForegroundHook = mode == 1;

        if (useForegroundHook)
        {
            EnsureForegroundHook();
        }
        else
        {
            RemoveForegroundHook();
        }

        if (useReorderHook)
        {
            EnsureReorderHook();
        }
        else
        {
            RemoveReorderHook();
        }

        LayerRecheck50MsTimer.IsEnabled = mode == 2;
        LayerRecheck1MsTimer.IsEnabled = mode == 3;
    }

    private void EnsureForegroundHook()
    {
        if (_foregroundHook != IntPtr.Zero || _winEventProc == null)
        {
            return;
        }

        _foregroundHook = SetWinEventHook(
            EventSystemForeground,
            EventSystemForeground,
            IntPtr.Zero,
            _winEventProc,
            0,
            0,
            WinEventOutOfContext | WinEventSkipOwnProcess);
    }

    private void EnsureReorderHook()
    {
        if (_reorderHook != IntPtr.Zero || _winEventProc == null)
        {
            return;
        }

        _reorderHook = SetWinEventHook(
            EventObjectReorder,
            EventObjectReorder,
            IntPtr.Zero,
            _winEventProc,
            0,
            0,
            WinEventOutOfContext | WinEventSkipOwnProcess);
    }

    private void RemoveForegroundHook()
    {
        if (_foregroundHook == IntPtr.Zero)
        {
            return;
        }

        UnhookWinEvent(_foregroundHook);
        _foregroundHook = default;
    }

    private void RemoveReorderHook()
    {
        if (_reorderHook == IntPtr.Zero)
        {
            return;
        }

        UnhookWinEvent(_reorderHook);
        _reorderHook = default;
    }

    private void OnPostMainTimerTicked(object? sender, EventArgs e)
    {
        // 模式 2/3 改回 DispatcherTimer Tick 事件触发，本回调只负责规则集巡检
        EvaluateRulesetsAndRefreshUi();
    }

    private void OnRulesetStatusUpdated(object? sender, EventArgs e)
    {
        if (_isStopped)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            EvaluateRulesetsAndRefreshUi();
            return;
        }

        Dispatcher.UIThread.Post(EvaluateRulesetsAndRefreshUi);
    }

    private void OnLayerRecheck50MsTimerTick(object? sender, EventArgs e)
    {
        if (_configHandler.Data.FloatingWindowLayerRecheckMode == 2)
        {
            RecheckWindowLayer();
        }
    }

    private void OnLayerRecheck1MsTimerTick(object? sender, EventArgs e)
    {
        if (_configHandler.Data.FloatingWindowLayerRecheckMode == 3)
        {
            RecheckWindowLayer();
        }
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint @event, IntPtr hwnd, int idObject, int idChild, uint idEventThread,
        uint dwmsEventTime)
    {
        if (_window == null)
        {
            return;
        }

        var mode = _configHandler.Data.FloatingWindowLayerRecheckMode;
        var shouldRecheck = (@event == EventObjectReorder && mode == 0) ||
                            (@event == EventSystemForeground && mode == 1);
        if (!shouldRecheck)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            RecheckWindowLayer();
        });
    }

    private void RecheckWindowLayer()
    {
        if (_isStopped || _window is not { IsVisible: true })
        {
            return;
        }

        var handle = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var flags = SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
                    SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
                    SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
                    SET_WINDOW_POS_FLAGS.SWP_NOSENDCHANGING;
        var hwnd = new HWND(handle);

        if (_configHandler.Data.FloatingWindowLayer == 0)
        {
            _window.Topmost = false;
            PInvoke.SetWindowPos(hwnd, HwndBottom, 0, 0, 0, 0, flags);
            return;
        }

        _window.Topmost = true;
        PInvoke.SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, flags);
    }

    public void ToggleWindowLayer()
    {
        if (PostToDispatcher(ToggleWindowLayer)) return;
        SetWindowLayer(_configHandler.Data.FloatingWindowLayer == 1 ? 0 : 1);
    }

    public void SetWindowLayer(int layer)
    {
        if (PostToDispatcher(() => SetWindowLayer(layer))) return;
        _configHandler.Data.FloatingWindowLayer = layer == 1 ? 1 : 0;
        Dispatcher.UIThread.Post(() =>
        {
            if (_window != null)
            {
                _window.Topmost = _configHandler.Data.FloatingWindowLayer == 1;
            }
            RecheckWindowLayer();
            RefreshLayerRecheckMode();
        });
    }

    public void ToggleWindowProfile()
    {
        if (PostToDispatcher(ToggleWindowProfile)) return;
        var names = _profileManager.GetProfileNames();
        if (names.Count <= 1)
        {
            return;
        }

        var currentName = _profileManager.CurrentProfileName;
        var currentIndex = -1;
        for (int i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], currentName, StringComparison.OrdinalIgnoreCase))
            {
                currentIndex = i;
                break;
            }
        }
        if (currentIndex < 0)
        {
            currentIndex = 0;
        }

        var newIndex = (currentIndex + 1) % names.Count;
        var newName = names[newIndex];
        SwitchToProfile(newName);
    }

    public void SwitchToProfile(string profileName)
    {
        if (PostToDispatcher(() => SwitchToProfile(profileName))) return;
        if (!_profileManager.SwitchProfile(profileName))
        {
            return;
        }

        _configHandler.Data.CurrentFloatingWindowProfile = _profileManager.CurrentProfileName;

        Dispatcher.UIThread.Post(() =>
        {
            if (_isStopped)
            {
                return;
            }

            RefreshRulesetStates();
            ApplyVisibility();
            RefreshWindowButtons();
            RecheckWindowLayer();
            RefreshLayerRecheckMode();
        });
    }

    private static IBrush? TryParseColor(string colorString)
    {
        try
        {
            return new SolidColorBrush(Color.Parse(colorString));
        }
        catch
        {
            return null;
        }
    }

    private static IBrush? TryGetButtonPointerOverBrush()
    {
        if (Application.Current == null)
        {
            return null;
        }

        if (Application.Current.TryGetResource("SubtleFillColorSecondaryBrush", null, out var subtle) &&
            subtle is IBrush subtleBrush)
        {
            return subtleBrush;
        }

        if (Application.Current.TryGetResource("ControlFillColorSecondaryBrush", null, out var control) &&
            control is IBrush controlBrush)
        {
            return controlBrush;
        }

        return null;
    }
}

public record FloatingWindowEntry(
    string ButtonId,
    string Icon,
    string Name,
    bool IsRevertStyleActive,
    bool IsRevertEnabled,
    string LayoutName,
    Action TriggerAction,
    Action CancelIsOnAction);
