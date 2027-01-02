using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Labs.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.Shared;
using OpenCvSharp;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SystemTools.Services;
using SystemTools.Settings;
using SystemTools.Shared;

namespace SystemTools.Controls;

[AuthorizeProviderInfo("systemtools.authProviders.faceRecognition", "人脸识别", "\uED1B")]
public partial class FaceRecognitionAuthorizer : AuthorizeProviderControlBase<FaceRecognitionSettings>, IDisposable
{
    private const string PasswordProviderId = "classisland.authProviders.password";
    private const int VerifyThrottleMs = 250;
    private const int MatchConfirmWindowMs = 1500;
    private const int RequiredConsecutiveMatches = 2;

    private static readonly IBrush ValidFaceBrush = new SolidColorBrush(Color.FromRgb(34, 197, 94));
    private static readonly IBrush WarningFaceBrush = new SolidColorBrush(Color.FromRgb(249, 115, 22));
    private static readonly ScaleTransform MirrorTransform = new(-1, 1);

    private readonly object _frameLock = new();
    private readonly object _resourceLock = new();
    private readonly SemaphoreSlim _verifySemaphore = new(1, 1);

    private FaceRecognitionLease? _runtimeLease;
    private CameraCaptureService? _cameraService;
    private WriteableBitmap? _bitmap;
    // 使用 IDisposable 而非 OpenCvSharp.Mat 字段类型，确保缺失 OpenCvSharp.dll 时
    // PluginService 扫描导出类型或打开验证弹窗修复卡片不会触发程序集加载失败。
    private IDisposable? _currentFrame;
    private CancellationTokenSource? _verifyCts;
    private CancellationTokenSource? _repairCts;
    private IDisposable? _selectionSubscription;
    private INotifyCollectionChanged? _credentialItemsCollection;
    private IEnumerable? _credentialItemsSource;
    private IReadOnlyList<CameraDeviceInfo> _availableCameras = [];
    private CameraDeviceInfo? _selectedCamera;

    private int _isDrawing;
    private int _isLoaded;
    private int _isSelected;
    private int _lifecycleGeneration;
    private int _authorizationCompleted;
    private long _lastVerifyTickMs;
    private int _consecutiveMatches;
    private long _firstMatchTickMs;
    private bool _suppressCameraSelectionChanged;
    private bool _suppressStrictnessSelectionChanged;

    public static readonly StyledProperty<bool> ShowLegacyVerificationCardProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, bool>(nameof(ShowLegacyVerificationCard));

    public bool ShowLegacyVerificationCard
    {
        get => GetValue(ShowLegacyVerificationCardProperty);
        set => SetValue(ShowLegacyVerificationCardProperty, value);
    }

    public static readonly StyledProperty<bool> ShowMissingDependenciesCardProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, bool>(nameof(ShowMissingDependenciesCard));

    public bool ShowMissingDependenciesCard
    {
        get => GetValue(ShowMissingDependenciesCardProperty);
        set => SetValue(ShowMissingDependenciesCardProperty, value);
    }

    public static readonly StyledProperty<bool> ShowCameraWorkspaceProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, bool>(nameof(ShowCameraWorkspace));

    public bool ShowCameraWorkspace
    {
        get => GetValue(ShowCameraWorkspaceProperty);
        set => SetValue(ShowCameraWorkspaceProperty, value);
    }

    public static readonly StyledProperty<bool> ShowEditingPanelProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, bool>(nameof(ShowEditingPanel));

    public bool ShowEditingPanel
    {
        get => GetValue(ShowEditingPanelProperty);
        set => SetValue(ShowEditingPanelProperty, value);
    }

    public static readonly StyledProperty<bool> ShowNormalVerificationPanelProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, bool>(nameof(ShowNormalVerificationPanel));

    public bool ShowNormalVerificationPanel
    {
        get => GetValue(ShowNormalVerificationPanelProperty);
        set => SetValue(ShowNormalVerificationPanelProperty, value);
    }

    public static readonly StyledProperty<bool> ShowSetDefaultCameraButtonProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, bool>(nameof(ShowSetDefaultCameraButton));

    public bool ShowSetDefaultCameraButton
    {
        get => GetValue(ShowSetDefaultCameraButtonProperty);
        set => SetValue(ShowSetDefaultCameraButtonProperty, value);
    }

    public static readonly StyledProperty<bool> IsRepairingDependenciesProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, bool>(nameof(IsRepairingDependencies));

    public bool IsRepairingDependencies
    {
        get => GetValue(IsRepairingDependenciesProperty);
        set => SetValue(IsRepairingDependenciesProperty, value);
    }

    public static readonly StyledProperty<bool> CanCancelRepairProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, bool>(nameof(CanCancelRepair));

    public bool CanCancelRepair
    {
        get => GetValue(CanCancelRepairProperty);
        set => SetValue(CanCancelRepairProperty, value);
    }

    public static readonly StyledProperty<double> RepairProgressProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, double>(nameof(RepairProgress));

    public double RepairProgress
    {
        get => GetValue(RepairProgressProperty);
        set => SetValue(RepairProgressProperty, value);
    }

    public static readonly StyledProperty<bool> RepairProgressIndeterminateProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, bool>(nameof(RepairProgressIndeterminate));

    public bool RepairProgressIndeterminate
    {
        get => GetValue(RepairProgressIndeterminateProperty);
        set => SetValue(RepairProgressIndeterminateProperty, value);
    }

    public static readonly StyledProperty<string> RepairStatusTextProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, string>(nameof(RepairStatusText), string.Empty);

    public string RepairStatusText
    {
        get => GetValue(RepairStatusTextProperty);
        set => SetValue(RepairStatusTextProperty, value);
    }

    public static readonly StyledProperty<bool> RepairHasErrorProperty =
        AvaloniaProperty.Register<FaceRecognitionAuthorizer, bool>(nameof(RepairHasError));

    public bool RepairHasError
    {
        get => GetValue(RepairHasErrorProperty);
        set => SetValue(RepairHasErrorProperty, value);
    }

    public FaceRecognitionAuthorizer()
    {
        InitializeComponent();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        Interlocked.Exchange(ref _isLoaded, 1);
        Interlocked.Exchange(ref _authorizationCompleted, 0);
        Settings.PropertyChanged += OnSettingsPropertyChanged;

        var config = GlobalConstants.MainConfig?.Data;
        Settings.IsMirrorPreview = config?.FaceRecognitionMirrorPreview ?? true;
        if (IsEditingMode && !Settings.HasTemplate && config != null)
        {
            Settings.SimilarityThreshold = config.FaceRecognitionDefaultSimilarityThreshold;
        }
        ApplyPreviewMirrorTransform();
        SyncStrictnessComboBox();
        UpdateModeVisibility();

        if (IsEditingMode)
        {
            AttachSiblingPasswordWatcher();
            if (Settings.IsLegacyTemplate)
            {
                SetStatus("检测到旧版 Dlib 人脸数据，请重新捕获以升级为新版引擎。", true);
            }
        }

        var listBoxItem = this.FindAncestorOfType<ListBoxItem>();
        if (listBoxItem != null)
        {
            _selectionSubscription?.Dispose();
            _selectionSubscription = listBoxItem.GetObservable(ListBoxItem.IsSelectedProperty)
                .Subscribe(isSelected =>
                {
                    if (Volatile.Read(ref _isLoaded) == 0)
                    {
                        return;
                    }

                    Interlocked.Exchange(ref _isSelected, isSelected ? 1 : 0);
                    if (isSelected)
                    {
                        _ = ActivateSessionAsync();
                    }
                    else
                    {
                        DeactivateSessionAsync();
                    }
                });

            if (listBoxItem.IsSelected && Volatile.Read(ref _isSelected) == 0)
            {
                Interlocked.Exchange(ref _isSelected, 1);
                _ = ActivateSessionAsync();
            }
        }
        else
        {
            Interlocked.Exchange(ref _isSelected, 1);
            _ = ActivateSessionAsync();
        }
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        Interlocked.Exchange(ref _isLoaded, 0);
        Interlocked.Exchange(ref _isSelected, 0);
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        _selectionSubscription?.Dispose();
        _selectionSubscription = null;
        CancelActiveRepair();
        DetachSiblingPasswordWatcher();
        DeactivateSessionAsync();
        base.OnUnloaded(e);
    }

    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FaceRecognitionSettings.FaceTemplate) or nameof(FaceRecognitionSettings.ModelId))
        {
            UpdateModeVisibility();
        }
        else if (e.PropertyName == nameof(FaceRecognitionSettings.IsMirrorPreview))
        {
            ApplyPreviewMirrorTransform();
        }
    }

    private void UpdateModeVisibility()
    {
        var missingDeps = ShowMissingDependenciesCard;
        var showLegacy = !missingDeps && !IsEditingMode && Settings.IsLegacyTemplate;
        ShowLegacyVerificationCard = showLegacy;
        ShowCameraWorkspace = !missingDeps && !showLegacy;
        ShowEditingPanel = !missingDeps && IsEditingMode;
        ShowNormalVerificationPanel = !missingDeps && !IsEditingMode && !showLegacy;
        ShowSetDefaultCameraButton = !missingDeps && IsEditingMode && Settings.CanSetDefaultCamera && _selectedCamera != null;
    }

    private void ApplyPreviewMirrorTransform()
    {
        CameraPreview.RenderTransform = Settings.IsMirrorPreview ? MirrorTransform : null;
    }

    private void SyncStrictnessComboBox()
    {
        _suppressStrictnessSelectionChanged = true;
        try
        {
            var threshold = Settings.SimilarityThreshold;
            StrictnessComboBox.SelectedIndex = threshold switch
            {
                >= 0.42 => 0,
                <= 0.35 => 2,
                _ => 1
            };
        }
        finally
        {
            _suppressStrictnessSelectionChanged = false;
        }
    }

    private void OnStrictnessSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressStrictnessSelectionChanged || StrictnessComboBox.SelectedIndex < 0)
        {
            return;
        }

        Settings.SimilarityThreshold = StrictnessComboBox.SelectedIndex switch
        {
            0 => 0.45,
            2 => 0.34,
            _ => FaceRecognitionService.DefaultSimilarityThreshold
        };
    }

    private void OnMirrorToggleClick(object? sender, RoutedEventArgs e)
    {
        ApplyPreviewMirrorTransform();
    }

    private void AttachSiblingPasswordWatcher()
    {
        DetachSiblingPasswordWatcher();
        var listBox = this.FindAncestorOfType<ListBox>();
        if (listBox == null)
        {
            Settings.HasBackupPassword = false;
            return;
        }

        _credentialItemsSource = listBox.ItemsSource ?? listBox.Items;
        if (_credentialItemsSource is INotifyCollectionChanged observable)
        {
            _credentialItemsCollection = observable;
            _credentialItemsCollection.CollectionChanged += OnCredentialItemsCollectionChanged;
        }

        RefreshHasBackupPassword();
    }

    private void DetachSiblingPasswordWatcher()
    {
        if (_credentialItemsCollection != null)
        {
            _credentialItemsCollection.CollectionChanged -= OnCredentialItemsCollectionChanged;
            _credentialItemsCollection = null;
        }

        _credentialItemsSource = null;
    }

    private void OnCredentialItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(RefreshHasBackupPassword);
    }

    private void RefreshHasBackupPassword()
    {
        var hasPassword = false;
        if (_credentialItemsSource != null)
        {
            foreach (var item in _credentialItemsSource)
            {
                if (item == null)
                {
                    continue;
                }

                var providerId = item.GetType().GetProperty("ProviderId")?.GetValue(item) as string;
                if (string.Equals(providerId, PasswordProviderId, StringComparison.Ordinal))
                {
                    hasPassword = true;
                    break;
                }
            }
        }

        Settings.HasBackupPassword = hasPassword;
    }

    private Task ActivateSessionAsync()
    {
        if (!IsEditingMode && Settings.IsLegacyTemplate)
        {
            ShowMissingDependenciesCard = false;
            UpdateModeVisibility();
            SetStatus("当前人脸凭据来自旧版 Dlib 引擎，请切换到其他验证方式并重新录入。", true);
            return Task.CompletedTask;
        }

        if (!DependencyPaths.HasFaceRecognitionDependencies())
        {
            var missing = DependencyPaths.GetMissingFaceRecognitionDependencies(DependencyPaths.GetDependencyRoot());
            ShowMissingDependenciesCard = true;
            UpdateModeVisibility();
            if (!IsRepairingDependencies)
            {
                RepairHasError = true;
                RepairStatusText = missing.Count > 0
                    ? $"缺失文件：{string.Join("、", missing)}"
                    : "未检测到完整的新版人脸识别依赖。";
            }
            return Task.CompletedTask;
        }

        ShowMissingDependenciesCard = false;
        UpdateModeVisibility();
        return ActivateOpenCvSessionAsync();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task ActivateOpenCvSessionAsync()
    {
        int generation;
        lock (_resourceLock)
        {
            if (Volatile.Read(ref _isLoaded) == 0 || Volatile.Read(ref _isSelected) == 0)
            {
                return;
            }

            generation = ++_lifecycleGeneration;
            Interlocked.Exchange(ref _authorizationCompleted, 0);
            ResetMatchState();
        }

        Settings.Operating = true;
        Settings.OperationFinished = false;
        Settings.CameraReady = false;
        Settings.CameraPlaceholderText = "正在加载识别引擎…";
        SetStatus("正在准备人脸识别…");
        UpdateCaptureButtonText();

        try
        {
            var host = IAppHost.TryGetService<FaceRecognitionRuntimeHost>();
            FaceRecognitionLease? lease;
            if (host != null)
            {
                lease = await host.AcquireAsync();
            }
            else
            {
                lease = await Task.Run(() =>
                {
                    DependencyPaths.RefreshResolvers();
                    var service = new FaceRecognitionService(DependencyPaths.GetDependencyRoot());
                    if (!service.Initialize())
                    {
                        service.Dispose();
                        return null;
                    }

                    return new FaceRecognitionLease(service, service.Dispose);
                });
            }

            if (!IsCurrentGeneration(generation))
            {
                lease?.Dispose();
                return;
            }

            if (lease == null)
            {
                Settings.OperationFinished = true;
                Settings.CameraPlaceholderText = "人脸识别不可用";
                ShowDependencyError("人脸识别模型初始化失败，请重新下载或导入完整的依赖包。");
                return;
            }

            FaceRecognitionLease? oldLease;
            lock (_resourceLock)
            {
                if (!IsCurrentGenerationLocked(generation))
                {
                    lease.Dispose();
                    return;
                }

                oldLease = _runtimeLease;
                _runtimeLease = lease;
            }
            oldLease?.Dispose();

            var resolution = await RefreshCamerasAndResolveSelectionAsync(keepCurrentIfAvailable: false, generation);
            if (!IsCurrentGeneration(generation))
            {
                return;
            }

            if (resolution.Selected == null)
            {
                Settings.OperationFinished = true;
                Settings.CameraPlaceholderText = "未检测到摄像头";
                SetStatus("未检测到可用摄像头，请连接后点击刷新。", true, true);
                return;
            }

            await StartCameraAsync(resolution.Selected, generation, resolution.ConfiguredDeviceMissing);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 人脸识别初始化异常: {ex.Message}");
            if (IsCurrentGeneration(generation))
            {
                Settings.OperationFinished = true;
                Settings.CameraPlaceholderText = "人脸识别不可用";
                if (ex is InvalidDataException or BadImageFormatException or DllNotFoundException or FileLoadException)
                    ShowDependencyError("人脸依赖加载失败，请重新下载或导入完整的依赖包。");
                else SetStatus($"人脸识别初始化失败：{ex.Message}", true, true);
            }
        }
        finally
        {
            if (IsCurrentGeneration(generation))
            {
                Settings.Operating = false;
            }
        }
    }

    private void ShowDependencyError(string message)
    {
        ShowMissingDependenciesCard = true;
        RepairHasError = true;
        RepairStatusText = message;
        UpdateModeVisibility();
    }

    private void DeactivateSessionAsync()
    {
        CameraCaptureService? cameraToStop;
        FaceRecognitionLease? leaseToRelease;
        CancellationTokenSource? verifyCts;
        IDisposable? frameToDispose;
        WriteableBitmap? bitmapToDispose;

        lock (_resourceLock)
        {
            ++_lifecycleGeneration;
            cameraToStop = _cameraService;
            _cameraService = null;
            leaseToRelease = _runtimeLease;
            _runtimeLease = null;
            verifyCts = _verifyCts;
            _verifyCts = null;
            ResetMatchState();
        }

        if (cameraToStop != null)
        {
            DetachCameraEvents(cameraToStop);
        }

        verifyCts?.Cancel();
        verifyCts?.Dispose();

        lock (_frameLock)
        {
            frameToDispose = _currentFrame;
            _currentFrame = null;
        }
        frameToDispose?.Dispose();

        if (Dispatcher.UIThread.CheckAccess())
        {
            CameraPreview.Source = null;
            bitmapToDispose = _bitmap;
            _bitmap = null;
            bitmapToDispose?.Dispose();
            HideFaceBox();
            Settings.CameraReady = false;
            Settings.CameraPlaceholderText = "摄像头已停止";
            Settings.Operating = false;
            UpdateCaptureButtonText();
        }
        else
        {
            bitmapToDispose = _bitmap;
            _bitmap = null;
            Dispatcher.UIThread.Post(() =>
            {
                CameraPreview.Source = null;
                bitmapToDispose?.Dispose();
                HideFaceBox();
                Settings.CameraReady = false;
                Settings.CameraPlaceholderText = "摄像头已停止";
                Settings.Operating = false;
                UpdateCaptureButtonText();
            });
        }

        if (cameraToStop != null || leaseToRelease != null)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    cameraToStop?.Stop();
                    cameraToStop?.Dispose();
                }
                catch
                {
                    // 忽略异步释放异常。
                }
                finally
                {
                    leaseToRelease?.Dispose();
                }
            });
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AttachCameraEvents(CameraCaptureService camera)
    {
        camera.FrameCaptured += OnFrameCaptured;
        camera.CaptureFailed += OnCameraCaptureFailed;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DetachCameraEvents(CameraCaptureService camera)
    {
        camera.FrameCaptured -= OnFrameCaptured;
        camera.CaptureFailed -= OnCameraCaptureFailed;
    }

    private void CancelActiveRepair()
    {
        CancellationTokenSource? repairCts;
        lock (_resourceLock)
        {
            repairCts = _repairCts;
            _repairCts = null;
        }

        if (repairCts == null)
        {
            return;
        }

        try
        {
            repairCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnRepairCancelClick(object? sender, RoutedEventArgs e)
    {
        CancelActiveRepair();
    }

    private async void OnRepairDownloadClick(object? sender, RoutedEventArgs e)
    {
        if (IsRepairingDependencies)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        lock (_resourceLock)
        {
            _repairCts = cts;
        }

        IsRepairingDependencies = true;
        CanCancelRepair = true;
        RepairHasError = false;
        RepairProgress = 0;
        RepairProgressIndeterminate = true;
        RepairStatusText = "正在准备下载官方模型包…";

        var progress = new Progress<FaceDownloadProgress>(p =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_repairCts, cts))
                {
                    return;
                }

                RepairProgress = p.Percent;
                RepairProgressIndeterminate = p.IsIndeterminate;
                RepairStatusText = p.StatusText;
                if (p.Percent >= 100 && p.IsIndeterminate)
                {
                    CanCancelRepair = false;
                }
            });
        });

        try
        {
            await FaceDependencyInstaller.DownloadAndInstallAsync(
                DependencyPaths.GetDependencyRoot(),
                progress,
                cts.Token);

            if (Volatile.Read(ref _isLoaded) == 0 || Volatile.Read(ref _isSelected) == 0)
            {
                return;
            }

            ShowMissingDependenciesCard = false;
            RepairHasError = false;
            RepairStatusText = string.Empty;
            UpdateModeVisibility();
            await ActivateSessionAsync();
        }
        catch (OperationCanceledException)
        {
            RepairHasError = false;
            RepairStatusText = "已取消下载，原有认证保护仍然有效。";
        }
        catch (Exception ex)
        {
            RepairHasError = true;
            RepairStatusText = $"下载或校验失败：{ex.Message}";
        }
        finally
        {
            lock (_resourceLock)
            {
                if (ReferenceEquals(_repairCts, cts))
                {
                    _repairCts = null;
                }
            }

            cts.Dispose();
            IsRepairingDependencies = false;
            CanCancelRepair = false;
            RepairProgressIndeterminate = false;
        }
    }

    private async void OnRepairImportClick(object? sender, RoutedEventArgs e)
    {
        if (IsRepairingDependencies)
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return;
        }

        IReadOnlyList<IStorageFile> files;
        try
        {
            files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择 FaceModels-v2.zip 人脸识别依赖包",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("ZIP 压缩包") { Patterns = ["*.zip"] }
                ]
            });
        }
        catch (Exception ex)
        {
            RepairHasError = true;
            RepairStatusText = $"打开文件选择器失败：{ex.Message}";
            return;
        }

        var path = files.FirstOrDefault()?.Path.LocalPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        lock (_resourceLock)
        {
            _repairCts = cts;
        }

        IsRepairingDependencies = true;
        CanCancelRepair = false;
        RepairHasError = false;
        RepairProgress = 0;
        RepairProgressIndeterminate = true;
        RepairStatusText = "正在校验官方白名单与 SHA-256 并导入…";

        try
        {
            await FaceDependencyInstaller.ImportArchiveAsync(
                path,
                DependencyPaths.GetDependencyRoot(),
                cts.Token);

            if (Volatile.Read(ref _isLoaded) == 0 || Volatile.Read(ref _isSelected) == 0)
            {
                return;
            }

            ShowMissingDependenciesCard = false;
            RepairHasError = false;
            RepairStatusText = string.Empty;
            UpdateModeVisibility();
            await ActivateSessionAsync();
        }
        catch (OperationCanceledException)
        {
            RepairHasError = false;
            RepairStatusText = "已取消导入，原有认证保护仍然有效。";
        }
        catch (Exception ex)
        {
            RepairHasError = true;
            RepairStatusText = $"导入失败：{ex.Message}";
        }
        finally
        {
            lock (_resourceLock)
            {
                if (ReferenceEquals(_repairCts, cts))
                {
                    _repairCts = null;
                }
            }

            cts.Dispose();
            IsRepairingDependencies = false;
            CanCancelRepair = false;
            RepairProgressIndeterminate = false;
        }
    }

    private async Task<CameraResolutionResult> RefreshCamerasAndResolveSelectionAsync(
        bool keepCurrentIfAvailable,
        int generation)
    {
        var devices = await Task.Run(CameraDeviceService.EnumerateDirectShowCameras);
        if (!IsCurrentGeneration(generation))
        {
            return new CameraResolutionResult(null, false, false);
        }

        var config = GlobalConstants.MainConfig?.Data;
        var preferredPath = keepCurrentIfAvailable && _selectedCamera != null
            ? _selectedCamera.DevicePath
            : config?.FaceRecognitionDefaultCameraPath;
        var preferredName = keepCurrentIfAvailable && _selectedCamera != null
            ? _selectedCamera.FriendlyName
            : config?.FaceRecognitionDefaultCameraName;

        var resolution = CameraDeviceService.ResolvePreferredCamera(devices, preferredPath, preferredName);
        if (keepCurrentIfAvailable && _selectedCamera != null && resolution.ConfiguredDeviceMissing)
        {
            resolution = CameraDeviceService.ResolvePreferredCamera(
                devices,
                config?.FaceRecognitionDefaultCameraPath,
                config?.FaceRecognitionDefaultCameraName);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!IsCurrentGeneration(generation))
            {
                return;
            }

            _availableCameras = devices;
            _selectedCamera = resolution.Selected;
            _suppressCameraSelectionChanged = true;
            try
            {
                CameraComboBox.ItemsSource = devices;
                CameraComboBox.SelectedItem = resolution.Selected;
            }
            finally
            {
                _suppressCameraSelectionChanged = false;
            }

            UpdateCanSetDefaultCamera();
        });

        return resolution;
    }

    private void UpdateCanSetDefaultCamera()
    {
        if (!IsEditingMode || _selectedCamera == null)
        {
            Settings.CanSetDefaultCamera = false;
            UpdateModeVisibility();
            return;
        }

        var config = GlobalConstants.MainConfig?.Data;
        var savedPath = config?.FaceRecognitionDefaultCameraPath ?? string.Empty;
        var savedName = config?.FaceRecognitionDefaultCameraName ?? string.Empty;

        var matchesPath = !string.IsNullOrWhiteSpace(savedPath) &&
                          string.Equals(savedPath, _selectedCamera.DevicePath, StringComparison.OrdinalIgnoreCase);
        var matchesNameOnly = string.IsNullOrWhiteSpace(savedPath) &&
                              !string.IsNullOrWhiteSpace(savedName) &&
                              string.Equals(savedName, _selectedCamera.FriendlyName, StringComparison.OrdinalIgnoreCase);

        Settings.CanSetDefaultCamera = !(matchesPath || matchesNameOnly);
        UpdateModeVisibility();
    }

    private async Task<bool> StartCameraAsync(CameraDeviceInfo device, int generation, bool fallbackUsed = false)
    {
        await StopCameraOnlyAsync(clearPreview: true);
        if (!IsCurrentGeneration(generation))
        {
            return false;
        }

        Settings.CameraReady = false;
        Settings.CameraPlaceholderText = $"正在打开：{device.DisplayName}";
        UpdateCaptureButtonText();

        var cameraService = new CameraCaptureService();
        AttachCameraEvents(cameraService);

        var started = await cameraService.StartAsync(device.Index, 640, 480);
        if (!started || !IsCurrentGeneration(generation))
        {
            DetachCameraEvents(cameraService);
            _ = Task.Run(() =>
            {
                cameraService.Stop();
                cameraService.Dispose();
            });

            if (IsCurrentGeneration(generation))
            {
                Settings.OperationFinished = true;
                Settings.CameraPlaceholderText = "摄像头不可用";
                SetStatus($"无法启动「{device.DisplayName}」，请检查权限、占用或切换其他摄像头。", true, true);
            }
            return false;
        }

        lock (_resourceLock)
        {
            if (!IsCurrentGenerationLocked(generation) || _cameraService != null)
            {
                DetachCameraEvents(cameraService);
                _ = Task.Run(() =>
                {
                    cameraService.Stop();
                    cameraService.Dispose();
                });
                return false;
            }

            _cameraService = cameraService;
            ResetMatchState();
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!IsCurrentGeneration(generation))
            {
                return;
            }

            Settings.CameraReady = true;
            Settings.CameraBadgeText = device.DisplayName;
            Settings.OperationFinished = false;
            UpdateCaptureButtonText();

            if (fallbackUsed)
            {
                SetStatus($"默认摄像头未连接，已临时切换至「{device.DisplayName}」。", false, false);
            }
            else if (IsEditingMode)
            {
                SetStatus(Settings.IsLegacyTemplate
                    ? "检测到旧版 Dlib 人脸数据，请重新捕获以升级为新版引擎。"
                    : "请将面部置于取景框中央，然后点击捕获。");
            }
            else
            {
                SetStatus("请面对摄像头，系统正在自动验证…");
            }
        });

        return true;
    }

    private async Task StopCameraOnlyAsync(bool clearPreview)
    {
        CameraCaptureService? oldCamera;
        CancellationTokenSource? oldCts;
        lock (_resourceLock)
        {
            oldCamera = _cameraService;
            _cameraService = null;
            oldCts = _verifyCts;
            _verifyCts = null;
            ResetMatchState();
        }

        oldCts?.Cancel();
        oldCts?.Dispose();

        if (oldCamera != null)
        {
            DetachCameraEvents(oldCamera);
            await oldCamera.StopAsync();
            oldCamera.Dispose();
        }

        if (clearPreview)
        {
            lock (_frameLock)
            {
                _currentFrame?.Dispose();
                _currentFrame = null;
            }

            CameraPreview.Source = null;
            _bitmap?.Dispose();
            _bitmap = null;
            HideFaceBox();
        }

        Settings.CameraReady = false;
        UpdateCaptureButtonText();
    }

    private void OnCameraCaptureFailed(object? sender, string reason)
    {
        int generation;
        lock (_resourceLock)
        {
            if (!ReferenceEquals(sender, _cameraService))
            {
                return;
            }

            generation = _lifecycleGeneration;
            _cameraService = null;
        }

        if (sender is CameraCaptureService failedService)
        {
            DetachCameraEvents(failedService);
            _ = Task.Run(failedService.Dispose);
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrentGeneration(generation))
            {
                return;
            }

            Settings.CameraReady = false;
            Settings.CameraPlaceholderText = "摄像头已断开";
            Settings.OperationFinished = true;
            HideFaceBox();
            UpdateCaptureButtonText();
            SetStatus(reason, true, true);
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OnFrameCaptured(object? sender, Mat frame)
    {
        FaceRecognitionService? faceService;
        IDisposable? oldFrame;
        int generation;
        lock (_resourceLock)
        {
            faceService = _runtimeLease?.Service;
            if (faceService == null || !IsCurrentGenerationActiveLocked() || !ReferenceEquals(sender, _cameraService))
            {
                frame.Dispose();
                return;
            }

            // Deactivation cannot clear the preview between validating the session
            // and handing off its last frame.
            generation = _lifecycleGeneration;
            lock (_frameLock)
            {
                oldFrame = _currentFrame;
                _currentFrame = frame;
            }
        }
        oldFrame?.Dispose();

        if (Interlocked.CompareExchange(ref _isDrawing, 1, 0) != 0)
        {
            return;
        }

        Dispatcher.UIThread.InvokeAsync(() =>
        {
            try
            {
                if (!IsCurrentGeneration(generation))
                {
                    return;
                }

                using var previewFrame = (Mat?)CloneCurrentFrame();
                if (!IsCurrentGeneration(generation) || previewFrame == null || previewFrame.Empty())
                {
                    return;
                }

                UpdatePreview(previewFrame);

                if (!IsEditingMode &&
                    !Settings.IsLegacyTemplate &&
                    !string.IsNullOrEmpty(Settings.FaceTemplate) &&
                    Volatile.Read(ref _authorizationCompleted) == 0 &&
                    IsCurrentGeneration(generation))
                {
                    var now = Environment.TickCount64;
                    if (now - Volatile.Read(ref _lastVerifyTickMs) >= VerifyThrottleMs &&
                        _verifySemaphore.Wait(0))
                    {
                        var verificationStarted = false;
                        try
                        {
                            Volatile.Write(ref _lastVerifyTickMs, now);
                            CancellationToken token;
                            lock (_resourceLock)
                            {
                                if (!IsCurrentGenerationLocked(generation))
                                {
                                    return;
                                }

                                if (_verifyCts == null || _verifyCts.IsCancellationRequested)
                                {
                                    _verifyCts?.Dispose();
                                    _verifyCts = new CancellationTokenSource();
                                }
                                token = _verifyCts.Token;
                            }

                            var processMat = previewFrame.Clone();
                            _ = DoVerifyAsync(processMat, token, faceService, generation);
                            verificationStarted = true;
                        }
                        finally
                        {
                            // DoVerifyAsync owns the slot once scheduled. Until then, a
                            // stale session or failed native clone must return it here.
                            if (!verificationStarted) _verifySemaphore.Release();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SystemTools] 人脸预览失败：{ex.Message}");
                if (IsCurrentGeneration(generation)) SetStatus("画面处理失败，正在重试…", true);
            }
            finally
            {
                Interlocked.Exchange(ref _isDrawing, 0);
            }
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private IDisposable? CloneCurrentFrame()
    {
        lock (_frameLock)
        {
            if (_currentFrame is not Mat currentMat || currentMat.Empty())
            {
                return null;
            }

            return currentMat.Clone();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void UpdatePreview(Mat frame)
    {
        if (_bitmap == null ||
            _bitmap.PixelSize.Width != frame.Width ||
            _bitmap.PixelSize.Height != frame.Height)
        {
            var newBitmap = new WriteableBitmap(
                new PixelSize(frame.Width, frame.Height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque);
            CameraPreview.Source = null;
            var oldBitmap = _bitmap;
            _bitmap = newBitmap;
            oldBitmap?.Dispose();
        }

        using var bgraMat = new Mat();
        Cv2.CvtColor(frame, bgraMat, ColorConversionCodes.BGR2BGRA);
        using (var locked = _bitmap.Lock())
        {
            unsafe
            {
                var src = (byte*)bgraMat.Data.ToPointer();
                var dst = (byte*)locked.Address.ToPointer();
                var rowBytesToCopy = frame.Width * 4;
                var srcStep = bgraMat.Step();
                for (var i = 0; i < frame.Height; i++)
                {
                    Buffer.MemoryCopy(
                        src + i * srcStep,
                        dst + i * locked.RowBytes,
                        locked.RowBytes,
                        rowBytesToCopy);
                }
            }
        }

        CameraPreview.Source = _bitmap;
        // WriteableBitmap 原地更新像素后引用不变，必须主动请求 Avalonia 重绘。
        CameraPreview.InvalidateVisual();
    }

    private void UpdateFaceBox(FaceBox? box, bool isWarning)
    {
        if (box == null || box.FrameWidth <= 0 || box.FrameHeight <= 0)
        {
            HideFaceBox();
            return;
        }

        var canvasW = FaceOverlayCanvas.Bounds.Width;
        var canvasH = FaceOverlayCanvas.Bounds.Height;
        if (canvasW <= 1 || canvasH <= 1)
        {
            HideFaceBox();
            return;
        }

        var scale = Math.Min(canvasW / box.FrameWidth, canvasH / box.FrameHeight);
        var renderedW = box.FrameWidth * scale;
        var renderedH = box.FrameHeight * scale;
        var offsetX = (canvasW - renderedW) * 0.5;
        var offsetY = (canvasH - renderedH) * 0.5;

        var boxX = box.X * scale;
        var boxW = box.Width * scale;
        var boxY = box.Y * scale;
        var boxH = box.Height * scale;
        if (Settings.IsMirrorPreview)
        {
            boxX = renderedW - (box.X + box.Width) * scale;
        }

        Canvas.SetLeft(FaceBoxBorder, offsetX + boxX);
        Canvas.SetTop(FaceBoxBorder, offsetY + boxY);
        FaceBoxBorder.Width = Math.Max(12, boxW);
        FaceBoxBorder.Height = Math.Max(12, boxH);
        FaceBoxBorder.BorderBrush = isWarning ? WarningFaceBrush : ValidFaceBrush;
        FaceBoxBorder.IsVisible = true;
    }

    private void HideFaceBox()
    {
        FaceBoxBorder.IsVisible = false;
    }

    private async void OnCameraSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressCameraSelectionChanged || CameraComboBox.SelectedItem is not CameraDeviceInfo device)
        {
            return;
        }

        if (_selectedCamera != null &&
            string.Equals(_selectedCamera.StableKey, device.StableKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _selectedCamera = device;
        UpdateCanSetDefaultCamera();

        int generation;
        lock (_resourceLock)
        {
            if (!IsCurrentGenerationActiveLocked())
            {
                return;
            }

            generation = _lifecycleGeneration;
        }

        Settings.Operating = true;
        try
        {
            // 验证模式下仅切换当前会话摄像头，绝不修改全局默认配置。
            await StartCameraAsync(device, generation);
        }
        finally
        {
            if (IsCurrentGeneration(generation))
            {
                Settings.Operating = false;
            }
        }
    }

    private async void OnRefreshCamerasClick(object? sender, RoutedEventArgs e)
    {
        int generation;
        lock (_resourceLock)
        {
            if (!IsCurrentGenerationActiveLocked())
            {
                return;
            }

            generation = _lifecycleGeneration;
        }

        Settings.Operating = true;
        try
        {
            var resolution = await RefreshCamerasAndResolveSelectionAsync(keepCurrentIfAvailable: true, generation);
            if (!IsCurrentGeneration(generation))
            {
                return;
            }

            if (resolution.Selected == null)
            {
                await StopCameraOnlyAsync(clearPreview: true);
                Settings.CameraPlaceholderText = "未检测到摄像头";
                SetStatus("未检测到可用摄像头，请检查连接后重试。", true, true);
                return;
            }

            var currentRunning = _cameraService is { IsRunning: true } cam &&
                                 cam.ActiveCameraIndex == resolution.Selected.Index;
            if (!currentRunning)
            {
                await StartCameraAsync(resolution.Selected, generation, resolution.ConfiguredDeviceMissing);
            }
            else
            {
                SetStatus($"已刷新摄像头列表，共检测到 {_availableCameras.Count} 个设备。");
            }
        }
        finally
        {
            if (IsCurrentGeneration(generation))
            {
                Settings.Operating = false;
            }
        }
    }

    private void OnSetDefaultCameraClick(object? sender, RoutedEventArgs e)
    {
        // 仅允许在编辑模式下保存默认摄像头，防止未解锁状态下被篡改。
        if (!IsEditingMode || _selectedCamera == null || GlobalConstants.MainConfig == null)
        {
            return;
        }

        GlobalConstants.MainConfig.Data.FaceRecognitionDefaultCameraPath = _selectedCamera.DevicePath;
        GlobalConstants.MainConfig.Data.FaceRecognitionDefaultCameraName = _selectedCamera.FriendlyName;
        GlobalConstants.MainConfig.Save();
        UpdateCanSetDefaultCamera();
        SetStatus($"已将「{_selectedCamera.DisplayName}」设为本机默认人脸识别摄像头。");
    }

    private async void OnCaptureClick(object? sender, RoutedEventArgs e)
    {
        CameraCaptureService? cameraService;
        FaceRecognitionService? faceService;
        int generation;
        lock (_resourceLock)
        {
            cameraService = _cameraService;
            faceService = _runtimeLease?.Service;
            generation = _lifecycleGeneration;
        }

        if (!IsCurrentGeneration(generation))
        {
            return;
        }

        if (cameraService == null || !cameraService.IsRunning)
        {
            if (_selectedCamera == null)
            {
                var resolution = await RefreshCamerasAndResolveSelectionAsync(keepCurrentIfAvailable: false, generation);
                if (resolution.Selected == null)
                {
                    SetStatus("未检测到可用摄像头，请检查连接后重试。", true, true);
                    return;
                }
            }

            Settings.Operating = true;
            try
            {
                await StartCameraAsync(_selectedCamera!, generation);
            }
            finally
            {
                if (IsCurrentGeneration(generation))
                {
                    Settings.Operating = false;
                }
            }
            return;
        }

        if (faceService == null)
        {
            SetStatus("人脸识别引擎尚未就绪，请稍候重试。", true);
            return;
        }

        using var snapshot = CloneCurrentFrame();
        if (snapshot == null)
        {
            Settings.OperationFinished = true;
            SetStatus("尚未获取到摄像头画面，请稍后重试。", true);
            return;
        }

        CancellationTokenSource? oldCts;
        lock (_resourceLock)
        {
            oldCts = _verifyCts;
            _verifyCts = null;
        }
        oldCts?.Cancel();
        oldCts?.Dispose();

        Settings.Operating = true;
        Settings.OperationFinished = false;
        SetStatus("正在检测并提取人脸特征…");

        try
        {
            var result = await Task.Run(() => ExtractFrame(faceService, snapshot, rejectMultipleFaces: true));
            if (!IsCurrentGeneration(generation))
            {
                return;
            }

            switch (result.Status)
            {
                case FaceExtractStatus.Success when result.Encoding != null:
                    UpdateFaceBox(result.PrimaryFace, isWarning: false);
                    Settings.FaceTemplate = faceService.EncodeToString(result.Encoding);
                    Settings.ModelId = FaceRecognitionService.CurrentModelId;
                    Settings.SimilarityThreshold = FaceRecognitionService.ClampSimilarityThreshold(Settings.SimilarityThreshold);
                    await StopCameraOnlyAsync(clearPreview: false);
                    Settings.CameraPlaceholderText = "人脸信息已保存";
                    var savedMessage = Settings.HasBackupPassword
                        ? "人脸信息已保存（YuNet + SFace）。再次录入时会替换当前信息。"
                        : "人脸信息已保存。强烈建议同时添加 ClassIsland「密码」解锁作为备用！";
                    SetStatus(savedMessage);
                    break;
                case FaceExtractStatus.MultipleFaces:
                    UpdateFaceBox(result.PrimaryFace, isWarning: true);
                    Settings.OperationFinished = true;
                    SetStatus($"检测到 {result.FaceCount} 张人脸，请确保画面中只有您一人后重试。", true);
                    break;
                case FaceExtractStatus.FaceTooSmall:
                    UpdateFaceBox(result.PrimaryFace, isWarning: true);
                    Settings.OperationFinished = true;
                    SetStatus("人脸距离过远，请稍微靠近摄像头后重试。", true);
                    break;
                case FaceExtractStatus.NoFace:
                    HideFaceBox();
                    Settings.OperationFinished = true;
                    SetStatus("未检测到清晰人脸，请调整角度、距离或光线后重试。", true);
                    break;
                default:
                    HideFaceBox();
                    Settings.OperationFinished = true;
                    SetStatus($"录入人脸失败：{result.ErrorMessage ?? "未知错误"}", true);
                    break;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 捕获人脸异常: {ex.Message}");
            if (IsCurrentGeneration(generation))
            {
                Settings.OperationFinished = true;
                SetStatus("录入人脸时发生错误，请重试。", true);
            }
        }
        finally
        {
            if (IsCurrentGeneration(generation))
            {
                Settings.Operating = false;
            }
        }
    }

    // Only IDisposable crosses a task or an await. Mat stays inside the native boundary.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static FaceExtractResult ExtractFrame(FaceRecognitionService service, IDisposable frame, bool rejectMultipleFaces)
        => service.ExtractFace((Mat)frame, rejectMultipleFaces);

    private async Task DoVerifyAsync(
        IDisposable mat,
        CancellationToken cancellationToken,
        FaceRecognitionService faceService,
        int generation)
    {
        try
        {
            using (mat)
            {
                if (!IsCurrentGeneration(generation) ||
                    Volatile.Read(ref _authorizationCompleted) != 0 ||
                    Settings.IsLegacyTemplate ||
                    string.IsNullOrEmpty(Settings.FaceTemplate))
                {
                    return;
                }

                var target = faceService.DecodeFromString(Settings.FaceTemplate);
                if (target == null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (IsCurrentGeneration(generation))
                        {
                            HideFaceBox();
                            Settings.OperationFinished = true;
                            SetStatus("已录入的人脸数据无效，请切换其他验证方式并重新录入。", true);
                        }
                    });
                    return;
                }

                var extractResult = await Task.Run(
                    () => ExtractFrame(faceService, mat, rejectMultipleFaces: false),
                    cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentGeneration(generation) || Volatile.Read(ref _authorizationCompleted) != 0)
                {
                    return;
                }

                if (extractResult.Status != FaceExtractStatus.Success || extractResult.Encoding == null)
                {
                    ResetMatchState();
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!IsCurrentGeneration(generation) || Volatile.Read(ref _authorizationCompleted) != 0)
                        {
                            return;
                        }

                        var warningBox = extractResult.Status is FaceExtractStatus.MultipleFaces or FaceExtractStatus.FaceTooSmall;
                        UpdateFaceBox(extractResult.PrimaryFace, warningBox);
                        SetStatus(extractResult.Status switch
                        {
                            FaceExtractStatus.NoFace => "未检测到人脸，请面对摄像头…",
                            FaceExtractStatus.MultipleFaces => "检测到多张人脸，请保持单人正对摄像头…",
                            FaceExtractStatus.FaceTooSmall => "人脸距离过远，请稍微靠近摄像头…",
                            _ => "本轮识别遇到异常，正在自动重试…"
                        });
                    });
                    return;
                }

                var similarity = FaceRecognitionService.ComputeCosineSimilarity(target, extractResult.Encoding);
                var threshold = FaceRecognitionService.ClampSimilarityThreshold(Settings.SimilarityThreshold);
                if (similarity >= threshold)
                {
                    var now = Environment.TickCount64;
                    int matchCount;
                    lock (_resourceLock)
                    {
                        if (_consecutiveMatches == 0 || now - _firstMatchTickMs > MatchConfirmWindowMs)
                        {
                            _firstMatchTickMs = now;
                            _consecutiveMatches = 1;
                        }
                        else
                        {
                            _consecutiveMatches++;
                        }
                        matchCount = _consecutiveMatches;
                    }

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (IsCurrentGeneration(generation) && Volatile.Read(ref _authorizationCompleted) == 0)
                        {
                            UpdateFaceBox(extractResult.PrimaryFace, isWarning: false);
                        }
                    });

                    if (matchCount < RequiredConsecutiveMatches)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (IsCurrentGeneration(generation) && Volatile.Read(ref _authorizationCompleted) == 0)
                            {
                                SetStatus($"已检测到匹配人脸，正在二次确认（{matchCount}/{RequiredConsecutiveMatches}）…");
                            }
                        });
                        return;
                    }

                    if (Interlocked.CompareExchange(ref _authorizationCompleted, 1, 0) == 0)
                    {
                        var executed = await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (!IsCurrentGeneration(generation))
                            {
                                return false;
                            }

                            if (AuthorizeProviderControlBase.CompleteAuthorizeCommand is not RoutedCommand command ||
                                !command.CanExecute(null, this))
                            {
                                return false;
                            }

                            command.Execute(null, this);
                            return true;
                        });

                        if (!executed)
                        {
                            Interlocked.Exchange(ref _authorizationCompleted, 0);
                            ResetMatchState();
                        }
                    }
                    return;
                }

                ResetMatchState();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (IsCurrentGeneration(generation) && Volatile.Read(ref _authorizationCompleted) == 0)
                    {
                        UpdateFaceBox(extractResult.PrimaryFace, isWarning: true);
                        SetStatus("检测到人脸，但与已录入信息不匹配，请正对摄像头重试。");
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 人脸验证异常: {ex.Message}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (IsCurrentGeneration(generation) && Volatile.Read(ref _authorizationCompleted) == 0)
                {
                    SetStatus("本轮验证遇到错误，正在自动重试…");
                }
            });
        }
        finally
        {
            _verifySemaphore.Release();
        }
    }

    private async void OnManualVerifyClick(object? sender, RoutedEventArgs e)
    {
        int generation;
        lock (_resourceLock)
        {
            if (!IsCurrentGenerationActiveLocked())
            {
                return;
            }

            generation = _lifecycleGeneration;
        }

        Settings.Operating = true;
        Settings.OperationFinished = false;
        SetStatus("正在重新启动摄像头…");
        Settings.CameraPlaceholderText = "正在重新启动摄像头";

        try
        {
            var resolution = await RefreshCamerasAndResolveSelectionAsync(keepCurrentIfAvailable: true, generation);
            if (!IsCurrentGeneration(generation))
            {
                return;
            }

            if (resolution.Selected == null)
            {
                Settings.CameraPlaceholderText = "未检测到摄像头";
                SetStatus("仍未检测到可用摄像头，请检查连接后重试。", true, true);
                return;
            }

            await StartCameraAsync(resolution.Selected, generation, resolution.ConfiguredDeviceMissing);
        }
        finally
        {
            if (IsCurrentGeneration(generation))
            {
                Settings.Operating = false;
            }
        }
    }

    private void ResetMatchState()
    {
        lock (_resourceLock)
        {
            _consecutiveMatches = 0;
            _firstMatchTickMs = 0;
        }
    }

    private bool IsCurrentGeneration(int generation)
    {
        lock (_resourceLock)
        {
            return IsCurrentGenerationLocked(generation);
        }
    }

    private bool IsCurrentGenerationLocked(int generation) =>
        _lifecycleGeneration == generation && IsCurrentGenerationActiveLocked();

    private bool IsCurrentGenerationActiveLocked() =>
        Volatile.Read(ref _isLoaded) != 0 && Volatile.Read(ref _isSelected) != 0;

    private void SetStatus(string message, bool isError = false, bool canRetry = false)
    {
        Settings.StatusMessage = message;
        Settings.HasError = isError;
        Settings.CanRetry = canRetry;
    }

    private void UpdateCaptureButtonText()
    {
        Settings.CaptureButtonText = Settings.CameraReady
            ? (string.IsNullOrEmpty(Settings.FaceTemplate) || Settings.IsLegacyTemplate)
                ? "捕获并保存人脸"
                : "捕获并更新人脸"
            : "重新打开摄像头";
    }

    /// <summary>
    /// 仅校验是否已录入有效的新版人脸特征；不因未添加备用密码而阻断保存。
    /// </summary>
    public override bool ValidateAuthorizeSettings() =>
        !string.IsNullOrWhiteSpace(Settings.FaceTemplate) && !Settings.IsLegacyTemplate;

    public void Dispose()
    {
        Interlocked.Exchange(ref _isLoaded, 0);
        Interlocked.Exchange(ref _isSelected, 0);
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        _selectionSubscription?.Dispose();
        _selectionSubscription = null;
        CancelActiveRepair();
        DetachSiblingPasswordWatcher();
        DeactivateSessionAsync();
        GC.SuppressFinalize(this);
    }
}
