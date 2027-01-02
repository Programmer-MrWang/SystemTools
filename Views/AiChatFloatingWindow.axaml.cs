using System;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Shared;
using SystemTools.ConfigHandlers;
using SystemTools.Helpers;
using SystemTools.Services;

namespace SystemTools.Views;

public partial class AiChatFloatingWindow : Window
{
    private const double DefaultWindowWidth = 820;
    private const double DefaultWindowHeight = 680;
    private const double MinSafeWindowWidth = 520;
    private const double MinSafeWindowHeight = 460;

    private bool _isDisposed;
    private bool _initialBoundsApplied;
    private readonly IDisposable _windowStateSubscription;

    public AiChatFloatingWindow()
        : this(
            IAppHost.GetService<AiConversationStore>(),
            IAppHost.GetService<IOpenAiCompatibleService>(),
            IAppHost.GetService<AiPromptService>(),
            IAppHost.GetService<AiChatOperationGate>(),
            IAppHost.GetService<VoskSpeechService>(),
            IAppHost.GetService<MainConfigHandler>(),
            IAppHost.GetService<SystemToolsNotificationProvider>(),
            IAppHost.GetService<ClassIslandProfileAiService>(),
            IAppHost.GetService<ClassIslandActionAiService>())
    {
    }

    public AiChatFloatingWindow(
        AiConversationStore store,
        IOpenAiCompatibleService aiService,
        AiPromptService promptService,
        AiChatOperationGate operationGate,
        VoskSpeechService speechService,
        MainConfigHandler configHandler,
        SystemToolsNotificationProvider notificationProvider,
        ClassIslandProfileAiService profileAiService,
        ClassIslandActionAiService actionAiService)
    {
        ViewModel = new AiChatSettingsViewModel(
            store,
            aiService,
            promptService,
            operationGate,
            speechService,
            configHandler,
            notificationProvider,
            profileAiService,
            actionAiService,
            preview => AiApprovalDialogHelper.ConfirmProfileModificationAsync(
                () => TopLevel.GetTopLevel(this),
                () => _isDisposed,
                preview),
            preview => AiApprovalDialogHelper.ConfirmActionExecutionAsync(
                () => TopLevel.GetTopLevel(this),
                () => _isDisposed,
                preview));
        DataContext = ViewModel;
        InitializeComponent();
        Opened += OnWindowOpened;
        _windowStateSubscription = this.GetPropertyChangedObservable(WindowStateProperty).Subscribe(_ =>
        {
            if (_isDisposed || WindowState == WindowState.Normal)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_isDisposed || !IsVisible) return;
                WindowState = WindowState.Normal;
                Activate();
            }, DispatcherPriority.MaxValue);
        });
    }

    public AiChatSettingsViewModel ViewModel { get; }

    public void BringToFront()
    {
        Topmost = true;
        WindowState = WindowState.Normal;
        if (!IsVisible)
        {
            Show();
        }
        Activate();
    }

    internal static (double Width, double Height, PixelPoint Position) CalculateInitialWindowBounds(
        PixelRect workingArea,
        double scaling)
    {
        var safeScaling = double.IsFinite(scaling) && scaling > 0 ? scaling : 1.0;
        var workWidthDip = Math.Max(320, workingArea.Width / safeScaling);
        var workHeightDip = Math.Max(260, workingArea.Height / safeScaling);

        var maxWidthDip = Math.Max(320, workWidthDip * 0.88);
        var maxHeightDip = Math.Max(260, workHeightDip * 0.86);

        var widthDip = Math.Min(DefaultWindowWidth, maxWidthDip);
        var heightDip = Math.Min(DefaultWindowHeight, maxHeightDip);

        var widthPx = (int)Math.Round(widthDip * safeScaling);
        var heightPx = (int)Math.Round(heightDip * safeScaling);
        var x = workingArea.X + Math.Max(0, (workingArea.Width - widthPx) / 2);
        var y = workingArea.Y + Math.Max(0, (workingArea.Height - heightPx) / 2);
        return (widthDip, heightDip, new PixelPoint(x, y));
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (_initialBoundsApplied)
        {
            return;
        }

        _initialBoundsApplied = true;
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }

        var (width, height, position) = CalculateInitialWindowBounds(
            screen.WorkingArea,
            RenderScaling);
        MinWidth = Math.Min(MinSafeWindowWidth, width);
        MinHeight = Math.Min(MinSafeWindowHeight, height);
        Width = width;
        Height = height;
        Position = position;
    }

    private void WindowTitleBar_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            e.Source is not Button &&
            (e.Source as Visual)?.FindAncestorOfType<Button>() is null)
        {
            BeginMoveDrag(e);
        }
    }

    private void ResizeHandle_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            sender is not Control { Tag: string tag })
        {
            return;
        }

        var edge = tag switch
        {
            "North" => WindowEdge.North,
            "South" => WindowEdge.South,
            "West" => WindowEdge.West,
            "East" => WindowEdge.East,
            "NorthWest" => WindowEdge.NorthWest,
            "NorthEast" => WindowEdge.NorthEast,
            "SouthWest" => WindowEdge.SouthWest,
            "SouthEast" => WindowEdge.SouthEast,
            _ => (WindowEdge?)null
        };
        if (edge is { } resolvedEdge)
        {
            BeginResizeDrag(resolvedEdge, e);
            e.Handled = true;
        }
    }

    private void CloseButton_OnClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private void NewConversationButton_OnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.CreateNewConversation();
        ChatWorkspace.ScrollToConversationBottom();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_isDisposed)
        {
            _isDisposed = true;
            Opened -= OnWindowOpened;
            ViewModel.StopGeneration();
            ViewModel.Dispose();
            _windowStateSubscription.Dispose();
        }

        base.OnClosed(e);
    }
}
