using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using SystemTools.ConfigHandlers;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System;
using System.ComponentModel;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SystemTools.Shared;
using SystemTools.Services;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;

namespace SystemTools;

public enum FeatureItemType
{
    Action,
    Trigger,
    Component,
    Rule
}

public sealed record SpeechRecognitionDownloadOption(
    string ModelName,
    string DisplayName,
    string Url,
    string ExpectedMd5);

public sealed record FaceCameraOption(
    string DevicePath,
    string FriendlyName,
    string DisplayName,
    bool IsAuto,
    bool IsOffline = false);

public partial class UnifiedFeatureItem : ObservableObject
{
    [ObservableProperty] private string _id = string.Empty;
    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private bool _isEnabled = true;
    [ObservableProperty] private FeatureItemType _itemType;
    [ObservableProperty] private string? _groupName;

    public string TypeDisplayName => ItemType switch
    {
        FeatureItemType.Action => "行动",
        FeatureItemType.Trigger => "触发器",
        FeatureItemType.Component => "组件",
        FeatureItemType.Rule => "规则",
        _ => "未知"
    };
}

public partial class FloatingTriggerItem : ObservableObject
{
    [ObservableProperty] private string _buttonId = string.Empty;
    [ObservableProperty] private string _icon = string.Empty;
    [ObservableProperty] private string _buttonName = string.Empty;
    [ObservableProperty] private bool _isRulesetExpanded = false;
    [ObservableProperty] private ButtonRulesetConfig _config = new();

    /// <summary>
    /// 图标表达式解析出的图标源，供 IconSourceElement 显示。兼容旧版 /uXXXX 配置。
    /// </summary>
    public FluentAvalonia.UI.Controls.FAIconSource? IconSource =>
        SystemTools.Services.FloatingWindowIconProvider.TryResolveIconSource(Icon);

    partial void OnIconChanged(string value) { OnPropertyChanged(nameof(IconSource)); }
}

public partial class FloatingTriggerRow : ObservableObject
{
    [ObservableProperty] private ObservableCollection<FloatingTriggerItem> _buttons = new();
    [ObservableProperty] private int _rowIndex = 0;
    [ObservableProperty] private RowRulesetConfig _rowRuleset = new();
    [ObservableProperty] private bool _isRulesetExpanded = false;
}

public partial class SystemToolsSettingsViewModel : ObservableObject, IDisposable
{
    [ObservableProperty] private MainConfigData _settings;

    [ObservableProperty] private bool _isFfmpegDownloadEnabled = true;
    [ObservableProperty] private bool _isFaceModelsDownloadEnabled = true;
    [ObservableProperty] private bool _isFaceModelsImportEnabled = true;
    [ObservableProperty] private bool _isFaceModelsDeleteEnabled;
    [ObservableProperty] private bool _isFaceModelsInstalled;
    [ObservableProperty] private string _faceDownloadButtonText = "下载模型（59 MB）";
    [ObservableProperty] private string _faceDependencyStatusText = "未安装";
    [ObservableProperty] private bool _isVoskWorkerDownloadEnabled = true;
    [ObservableProperty] private string _voskWorkerButtonText =
        $"点击下载（{SpeechDependencyInstaller.VoskWorkerSizeDisplay}）";
    [ObservableProperty] private bool _isMoreFeaturesClickEnabled = true;
    [ObservableProperty] private bool _isDownloadInProgress;
    [ObservableProperty] private bool _canCancelDownload;

    [ObservableProperty] private ObservableCollection<FaceCameraOption> _availableFaceCameras = new();
    [ObservableProperty] private FaceCameraOption? _selectedFaceCamera;

    [ObservableProperty] private SpeechRecognitionDownloadOption? _selectedSpeechRecognitionModel;
    [ObservableProperty] private string _speechRecognitionActionText = "下载";
    [ObservableProperty] private bool _isSpeechRecognitionActionEnabled;
    [ObservableProperty] private bool _isSpeechRecognitionModelSelectionEnabled = true;

    [ObservableProperty] private bool _showDownloadProgress = false;
    [ObservableProperty] private double _downloadProgress = 0;
    [ObservableProperty] private string _downloadStatusText = string.Empty;

    private readonly SemaphoreSlim _downloadSemaphore = new(1, 1);
    private CancellationTokenSource? _activeDownloadCts;
    private bool _suppressFaceCameraSync;

    [ObservableProperty] private ObservableCollection<UnifiedFeatureItem> _featureItems = new();
    [ObservableProperty] private ObservableCollection<UnifiedFeatureItem> _featureSearchResults = new();

    public bool IsFeatureSearchEmpty => FeatureSearchResults.Count == 0;

    // Drawer 
    [ObservableProperty] private bool _isFeatureDrawerOpen = false;
    [ObservableProperty] private object? _featureDrawerContent;

    private readonly MainConfigHandler _configHandler;
    private readonly FloatingWindowService _floatingWindowService;
    private readonly EventHandler _entriesChangedHandler;
    private volatile bool _isFloatingWindowSyncActive;
    private int _floatingSyncGeneration;
    private bool _isEntriesChangedSubscribed;
    private bool _isVoskAutoUpdateSubscribed;
    private readonly Dictionary<RowRulesetConfig, INotifyPropertyChanged?> _rowRulesetSubscriptions =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ButtonRulesetConfig, INotifyPropertyChanged?> _buttonRulesetSubscriptions =
        new(ReferenceEqualityComparer.Instance);

    [ObservableProperty] private ObservableCollection<FloatingTriggerRow> _floatingTriggerRows = new();
    [ObservableProperty] private bool _hasFloatingTriggerEntries;

    // 选中状态
    [ObservableProperty] private FloatingTriggerRow? _selectedFloatingTriggerRow;
    [ObservableProperty] private FloatingTriggerItem? _selectedFloatingTriggerItem;

    // 悬浮窗配置方案
    [ObservableProperty] private ObservableCollection<string> _floatingWindowProfileNames = new();
    [ObservableProperty] private string _selectedFloatingWindowProfile = "Default";

    public static IReadOnlyList<SpeechRecognitionDownloadOption> SpeechRecognitionModels { get; } =
    [
        new("SenseVoiceSmall ONNX (INT8 Quantized)", "SenseVoiceSmall ONNX (INT8 Quantized)（211 MB）",
            "https://livefile.xesimg.com/programme/python_assets/7bd22f71831a0023a2e2673773235878.zip",
            "7bd22f71831a0023a2e2673773235878"),
        new("vosk-model-small-en-us", "vosk-model-small-en-us（40 MB）",
            "https://livefile.xesimg.com/programme/python_assets/a357a5217db6fd0cbc22bcf173253350.zip",
            "a357a5217db6fd0cbc22bcf173253350"),
        new("vosk-model-small-cn", "vosk-model-small-cn（42 MB）",
            "https://livefile.xesimg.com/programme/python_assets/79dae7671c95fd26f1436ef2f5ec1fa0.zip",
            "79dae7671c95fd26f1436ef2f5ec1fa0"),
        new("vosk-model-en-us", "vosk-model-en-us（1.78 GB）",
            "https://livefile.xesimg.com/programme/python_assets/4e57edf6e390022ea30cbf408a1fafbb.zip",
            "4e57edf6e390022ea30cbf408a1fafbb"),
        new("vosk-model-cn", "vosk-model-cn（1.26 GB）",
            "https://livefile.xesimg.com/programme/python_assets/ceb27377d45f168ae08d218daf15cace.zip",
            "ceb27377d45f168ae08d218daf15cace")
    ];

    private const string DownloadUrl =
        "https://livefile.xesimg.com/programme/python_assets/f94fcfa40c9de41d6df09566a51e3130.exe";
    private const string ExpectedMd5 = "f94fcfa40c9de41d6df09566a51e3130";
    private const string TempFileName = "f94fcfa40c9de41d6df09566a51e3130.exe";
    private const string TargetFileName = "ffmpeg.exe";

    // 新版 YuNet + SFace ONNX 依赖包统一定义在 FaceDependencyInstaller 中，确保主设置页与修复卡片一致。
    private const string FaceModelsUrl = FaceDependencyInstaller.FaceModelsUrl;

    private const string VoskWorkerUrl = SpeechDependencyInstaller.VoskWorkerUrl;
    private const string VoskWorkerMd5 = SpeechDependencyInstaller.VoskWorkerMd5;

    public SystemToolsSettingsViewModel(MainConfigHandler configHandler, FloatingWindowService floatingWindowService)
    {
        _configHandler = configHandler;
        _floatingWindowService = floatingWindowService;
        _settings = configHandler.Data;
        _entriesChangedHandler = OnFloatingWindowEntriesChanged;
        _selectedSpeechRecognitionModel = SpeechRecognitionModels[0];
    }

    public string CurrentFloatingWindowProfileName => _floatingWindowService.ProfileManager.CurrentProfileName;

    public void ActivateFloatingWindowSync()
    {
        if (_isFloatingWindowSyncActive)
        {
            return;
        }

        Interlocked.Increment(ref _floatingSyncGeneration);
        _isFloatingWindowSyncActive = true;
        if (!_isEntriesChangedSubscribed)
        {
            _floatingWindowService.EntriesChanged += _entriesChangedHandler;
            _isEntriesChangedSubscribed = true;
        }

        RefreshFloatingTriggers();
    }

    public void DeactivateFloatingWindowSync()
    {
        _isFloatingWindowSyncActive = false;
        Interlocked.Increment(ref _floatingSyncGeneration);

        if (_isEntriesChangedSubscribed)
        {
            _floatingWindowService.EntriesChanged -= _entriesChangedHandler;
            _isEntriesChangedSubscribed = false;
        }

        DetachAllRulesetListeners();
    }

    private void OnFloatingWindowEntriesChanged(object? sender, EventArgs e)
    {
        var generation = Volatile.Read(ref _floatingSyncGeneration);
        if (!_isFloatingWindowSyncActive)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => TryRefreshFloatingTriggersForGeneration(generation));
    }

    internal bool TryRefreshFloatingTriggersForGeneration(int expectedGeneration)
    {
        if (!_isFloatingWindowSyncActive ||
            Volatile.Read(ref _floatingSyncGeneration) != expectedGeneration)
        {
            return false;
        }

        RefreshFloatingTriggers();
        return true;
    }

    private void AttachRowRulesetListeners(RowRulesetConfig? config)
    {
        if (config == null || !_isFloatingWindowSyncActive)
        {
            return;
        }

        var currentHidingRules = config.HidingRules as INotifyPropertyChanged;
        if (_rowRulesetSubscriptions.TryGetValue(config, out var trackedHidingRules))
        {
            if (ReferenceEquals(trackedHidingRules, currentHidingRules))
            {
                return;
            }

            if (trackedHidingRules != null)
            {
                trackedHidingRules.PropertyChanged -= OnRowRulesetPropertyChanged;
            }

            if (currentHidingRules != null)
            {
                currentHidingRules.PropertyChanged += OnRowRulesetPropertyChanged;
            }

            _rowRulesetSubscriptions[config] = currentHidingRules;
            return;
        }

        config.PropertyChanged += OnRowRulesetPropertyChanged;
        if (currentHidingRules != null)
        {
            currentHidingRules.PropertyChanged += OnRowRulesetPropertyChanged;
        }

        _rowRulesetSubscriptions[config] = currentHidingRules;
    }

    private void DetachRowRulesetListeners(RowRulesetConfig? config)
    {
        if (config == null || !_rowRulesetSubscriptions.Remove(config, out var trackedHidingRules))
        {
            return;
        }

        config.PropertyChanged -= OnRowRulesetPropertyChanged;
        if (trackedHidingRules != null)
        {
            trackedHidingRules.PropertyChanged -= OnRowRulesetPropertyChanged;
        }
    }

    private void AttachButtonRulesetListeners(ButtonRulesetConfig? config)
    {
        if (config == null || !_isFloatingWindowSyncActive)
        {
            return;
        }

        var currentHidingRules = config.HidingRules as INotifyPropertyChanged;
        if (_buttonRulesetSubscriptions.TryGetValue(config, out var trackedHidingRules))
        {
            if (ReferenceEquals(trackedHidingRules, currentHidingRules))
            {
                return;
            }

            if (trackedHidingRules != null)
            {
                trackedHidingRules.PropertyChanged -= OnButtonConfigPropertyChanged;
            }

            if (currentHidingRules != null)
            {
                currentHidingRules.PropertyChanged += OnButtonConfigPropertyChanged;
            }

            _buttonRulesetSubscriptions[config] = currentHidingRules;
            return;
        }

        config.PropertyChanged += OnButtonConfigPropertyChanged;
        if (currentHidingRules != null)
        {
            currentHidingRules.PropertyChanged += OnButtonConfigPropertyChanged;
        }

        _buttonRulesetSubscriptions[config] = currentHidingRules;
    }

    private void DetachButtonRulesetListeners(ButtonRulesetConfig? config)
    {
        if (config == null || !_buttonRulesetSubscriptions.Remove(config, out var trackedHidingRules))
        {
            return;
        }

        config.PropertyChanged -= OnButtonConfigPropertyChanged;
        if (trackedHidingRules != null)
        {
            trackedHidingRules.PropertyChanged -= OnButtonConfigPropertyChanged;
        }
    }

    private void DetachAllRulesetListeners()
    {
        foreach (var (config, hidingRules) in _rowRulesetSubscriptions)
        {
            config.PropertyChanged -= OnRowRulesetPropertyChanged;
            if (hidingRules != null)
            {
                hidingRules.PropertyChanged -= OnRowRulesetPropertyChanged;
            }
        }

        _rowRulesetSubscriptions.Clear();

        foreach (var (config, hidingRules) in _buttonRulesetSubscriptions)
        {
            config.PropertyChanged -= OnButtonConfigPropertyChanged;
            if (hidingRules != null)
            {
                hidingRules.PropertyChanged -= OnButtonConfigPropertyChanged;
            }
        }

        _buttonRulesetSubscriptions.Clear();
    }

    public void InitializeFeatureItems()
    {
        FeatureItems.Clear();

        var components = new[]
        {
            ("SystemTools.NetworkStatus", "网络延迟"),
            ("SystemTools.LyricsDisplay", "歌词显示"),
            ("SystemTools.ClipboardContent", "显示剪切板内容"),
            ("SystemTools.LocalQuote", "本地一言"),
            ("SystemTools.NextClassDisplay", "下节课是"),
            ("SystemTools.BetterCarouselContainer", "更好的轮播容器"),
            ("SystemTools.ScrollingText", " LED 文本仿真显示框"),
        };
        foreach (var (id, name) in components)
        {
            FeatureItems.Add(new UnifiedFeatureItem
            {
                Id = id,
                DisplayName = name,
                IsEnabled = Settings.IsComponentEnabled(id),
                ItemType = FeatureItemType.Component,
                GroupName = null
            });
        }

        var triggers = new List<(string Id, string Name)>
        {
            ("SystemTools.UsbDeviceTrigger", "USB设备插入时"),
            ("SystemTools.HotkeyTrigger", "按下F9时"),
            ("SystemTools.ActionInProgressTrigger", "行动进行时"),
           ("SystemTools.LongIdleTrigger", "长时间未操作电脑时"),
            ("SystemTools.MainWindowClickTrigger", "点击主界面时"),
       };
        triggers.Add(("SystemTools.KeywordTrigger", "关键词触发"));

        if (Settings.EnableFloatingWindowFeature)
        {
            triggers.Add(("SystemTools.FloatingWindowTrigger", "从悬浮窗触发"));
        }
        foreach (var (id, name) in triggers)
        {
            FeatureItems.Add(new UnifiedFeatureItem
            {
                Id = id,
                DisplayName = name,
                IsEnabled = Settings.IsTriggerEnabled(id),
                ItemType = FeatureItemType.Trigger,
                GroupName = null
            });
        }

        var rules = new List<(string Id, string Name)>
        {
            ("SystemTools.ProcessRunningRule", "程序正在运行"),
            ("SystemTools.UsingClassPlanRule", "正在使用某课程表"),
            ("SystemTools.UsingTimeLayoutRule", "正在使用某时间表"),
            ("SystemTools.InTimePeriodRule", "是否在某时间段"),
            ("SystemTools.MediaMusicPlayingRule", "正在播放媒体音乐")
        };
        foreach (var (id, name) in rules)
        {
            FeatureItems.Add(new UnifiedFeatureItem
            {
                Id = id,
                DisplayName = name,
                IsEnabled = Settings.IsRuleEnabled(id),
                ItemType = FeatureItemType.Rule,
                GroupName = null
            });
        }

        var actions = new List<(string Id, string Name, string? Group)>
        {
            ("SystemTools.SimulateKeyCombination", "模拟组合键", "模拟操作"),
            ("SystemTools.SimulateKeyboard", "模拟键盘", "模拟操作"),
            ("SystemTools.SimulateMouse", "模拟鼠标", "模拟操作"),
            ("SystemTools.TypeContent", "键入内容", "模拟操作"),
            ("SystemTools.WindowOperation", "窗口操作", "模拟操作"),
            ("SystemTools.AltF4", "按下 Alt+F4", "常用模拟键"),
            ("SystemTools.AltTab", "按下 Alt+Tab", "常用模拟键"),
            ("SystemTools.CtrlZ", "按下 Ctrl+Z", "常用模拟键"),
            ("SystemTools.EnterKey", "按下 Enter 键", "常用模拟键"),
            ("SystemTools.EscKey", "按下 Esc 键", "常用模拟键"),
            ("SystemTools.F11Key", "按下 F11 键", "常用模拟键"),
            ("SystemTools.CloneDisplay", "复制屏幕", "显示设置"),
            ("SystemTools.ExtendDisplay", "扩展屏幕", "显示设置"),
            ("SystemTools.InternalDisplay", "仅电脑屏幕", "显示设置"),
            ("SystemTools.ExternalDisplay", "仅第二屏幕", "显示设置"),
            ("SystemTools.BlackScreenHtml", "黑屏html", "显示设置"),
            ("SystemTools.ShowDesktop", "显示桌面", "显示设置"),
            ("SystemTools.AdjustScreenBrightness", "调整屏幕亮度", "显示设置"),
            ("SystemTools.Shutdown", "计时关机", "电源选项"),
            ("SystemTools.AdvancedShutdown", "高级计时关机", "电源选项"),
            ("SystemTools.CancelShutdown", "取消关机计划", "电源选项"),
            ("SystemTools.LockScreen", "锁定屏幕", "电源选项"),
            ("SystemTools.ImmediateRestart", "立即重启", "电源选项"),
            ("SystemTools.ImmediateShutdown", "立即关机", "电源选项"),
            ("SystemTools.Sleep", "睡眠", "电源选项"),
            ("SystemTools.Copy", "复制", "文件操作"),
            ("SystemTools.Move", "移动", "文件操作"),
            ("SystemTools.Delete", "删除", "文件操作"),
            ("SystemTools.ChangeWallpaper", "切换壁纸", "系统个性化"),
            ("SystemTools.SwitchTheme", "切换主题色", "系统个性化"),
            ("SystemTools.SwitchSystemAccentColor", "切换系统强调色", "系统个性化"),
            ("SystemTools.FullscreenClock", "沉浸式时钟", "其他工具"),
            ("SystemTools.AutoSwitchClassIslandTheme", "自动切换 ClassIsland 主题", "更多功能选项…"),
            ("SystemTools.AutoHideMainWindowWhenOccluded", "遮挡文字时隐藏主界面", "更多功能选项…"),
            ("SystemTools.AutoOpenUsbDriveOnInsert", "自动播放", "更多功能选项…"),
            ("SystemTools.KillProcess", "退出进程", "实用工具"),
            ("SystemTools.ScreenShot", "屏幕截图", "实用工具"),
            ("SystemTools.ShowToast", "拉起自定义Windows通知", "实用工具"),
            ("SystemTools.DisableDevice", "禁用硬件设备", "实用工具"),
            ("SystemTools.EnableDevice", "启用硬件设备", "实用工具"),
            ("SystemTools.SetVolume", "设置系统音量", "媒体工具"),
            ("SystemTools.BackgroundPlayAudio", "后台播放音频", "媒体工具"),
            ("SystemTools.CameraCapture", "摄像头抓拍", "媒体工具"),
            ("SystemTools.TriggerCustomTrigger", "触发指定触发器", "高级自动化工具…"),
            ("SystemTools.ActionFlowExecutionConfirmation", "行动流执行确认", "高级自动化工具…"),
            ("SystemTools.RestartAsAdmin", "重启应用为管理员身份", "ClassIsland"),
            ("SystemTools.ClearAllNotifications", "清除全部提醒", "ClassIsland"),
            ("SystemTools.LoadTemporaryClassPlan", "加载临时课表", "ClassIsland"),
            ("SystemTools.OpenAppSettings", "打开应用设置", "ClassIsland"),
            ("SystemTools.OpenProfileEditor", "打开档案编辑", "ClassIsland"),
            ("SystemTools.OpenClassSwapWindow", "打开换课窗口", "ClassIsland"),
            ("SystemTools.ToggleWorkflow", "开关自动化", "高级自动化工具…"),
        };

        if (Settings.EnableAiService)
        {
            actions.Add(("SystemTools.EnableVoiceWakeAi", "启用语音唤醒 AI", "AI 功能…"));
            actions.Add(("SystemTools.WakeUpVoiceConversationAi", "唤醒语音对话 AI", "AI 功能…"));
            actions.Add(("SystemTools.ShowAiChatDialog", "显示AI对话框", "AI 功能…"));
        }

        if (Settings.EnableFloatingWindowFeature)
        {
            actions.Add(("SystemTools.ShowFloatingWindow", "显示悬浮窗", "悬浮窗设置"));
            actions.Add(("SystemTools.ToggleFloatingWindowLayer", "切换悬浮窗层级", "悬浮窗设置"));
            actions.Add(("SystemTools.ToggleFloatingWindowProfile", "切换悬浮窗配置方案", "悬浮窗设置"));
            actions.Add(("SystemTools.SwitchFloatingWindowTheme", "切换悬浮窗主题", "悬浮窗设置"));
        }

        if (Settings.EnableExperimentalFeatures)
        {
            actions.Add(("SystemTools.DisableMouse", "禁用鼠标", "实验性功能…"));
            actions.Add(("SystemTools.EnableMouse", "启用鼠标", "实验性功能…"));
        }

        foreach (var (id, name, group) in actions)
        {
            FeatureItems.Add(new UnifiedFeatureItem
            {
                Id = id,
                DisplayName = name,
                IsEnabled = Settings.IsActionEnabled(id),
                ItemType = FeatureItemType.Action,
                GroupName = group
            });
        }
        UpdateFeatureSearchResults(null);
    }

    public void UpdateFeatureSearchResults(string? searchText)
    {
        var keyword = searchText?.Trim();
        FeatureSearchResults.Clear();

        foreach (var item in FeatureItems.Where(item => MatchesFeatureSearch(item, keyword)))
        {
            FeatureSearchResults.Add(item);
        }

        OnPropertyChanged(nameof(IsFeatureSearchEmpty));
    }

    private static bool MatchesFeatureSearch(UnifiedFeatureItem item, string? keyword)
    {
        return string.IsNullOrEmpty(keyword) ||
               item.DisplayName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
               item.TypeDisplayName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
               item.GroupName?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true ||
               item.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    public void SaveFeatureSettings()
    {
        foreach (var item in FeatureItems)
        {
            switch (item.ItemType)
            {
                case FeatureItemType.Action:
                    Settings.EnabledActions[item.Id] = item.IsEnabled;
                    break;
                case FeatureItemType.Trigger:
                    Settings.EnabledTriggers[item.Id] = item.IsEnabled;
                    break;
                case FeatureItemType.Component:
                    Settings.EnabledComponents[item.Id] = item.IsEnabled;
                    break;
                case FeatureItemType.Rule:
                    Settings.EnabledRules[item.Id] = item.IsEnabled;
                    break;
            }
        }

        _configHandler.Save();
    }

    public FloatingWindowProfile CurrentFloatingWindowProfile => _floatingWindowService.ProfileManager.CurrentProfile;

    /// <summary>
    /// 悬浮窗方案 JSON 文件所在目录，供 UI 层打开文件夹/重名检测使用。
    /// </summary>
    public string FloatingWindowProfilesDirectory => _floatingWindowService.ProfileManager.ProfilesDirectory;

    public void RefreshFloatingWindowProfiles()
    {
        var names = _floatingWindowService.ProfileManager.GetProfileNames();
        FloatingWindowProfileNames.Clear();
        foreach (var name in names)
        {
            FloatingWindowProfileNames.Add(name);
        }
        SelectedFloatingWindowProfile = _floatingWindowService.ProfileManager.CurrentProfileName;
    }

    public void RefreshFloatingTriggers()
    {
        _floatingWindowService.EnsureUniqueButtonIds();
        var entries = _floatingWindowService.Entries
            .GroupBy(x => x.ButtonId)
            .ToDictionary(x => x.Key, x => x.First());
        HasFloatingTriggerEntries = entries.Count > 0;

        var profile = CurrentFloatingWindowProfile;
        var globalShow = _configHandler.Data.ShowFloatingWindow;
        if (!HasFloatingTriggerEntries && globalShow)
        {
            _configHandler.Data.ShowFloatingWindow = false;
            _configHandler.Save();
            _floatingWindowService.UpdateWindowState();
        }

        // 清理不存在的按钮ID
        if (profile.PruneInvalidButtonIds(entries.Keys))
        {
            _floatingWindowService.ProfileManager.SaveProfile();
        }

        // 收集已配置的按钮ID
        var configuredIds = new HashSet<string>();
        foreach (var row in profile.FloatingWindowButtonRows ?? [])
        {
            foreach (var id in row)
            {
                configuredIds.Add(id);
            }
        }

        // 如果没有任何按钮被配置到行中，自动将所有可用按钮添加到第一行
        // 这样用户首次使用或从旧版本迁移时，按钮默认会显示出来
        if (configuredIds.Count == 0 && entries.Count > 0)
        {
            var allButtonIds = entries.Values.Select(e => e.ButtonId).ToList();
            if (profile.FloatingWindowButtonRows == null || profile.FloatingWindowButtonRows.Count == 0)
            {
                profile.FloatingWindowButtonRows = [allButtonIds];
            }
            else
            {
                profile.FloatingWindowButtonRows[0] = allButtonIds;
            }
            foreach (var id in allButtonIds)
            {
                configuredIds.Add(id);
            }
            _floatingWindowService.ProfileManager.SaveProfile();
        }

        // 新注册且尚未配置的按钮自动追加到第一行
        // 已存在按钮配置（如被用户移除/隐藏）的按钮不再自动添加
        var newButtonIds = entries.Values
            .Where(e => !configuredIds.Contains(e.ButtonId))
            .Where(e => !profile.FloatingWindowButtonRulesets.ContainsKey(e.ButtonId))
            .Select(e => e.ButtonId)
            .ToList();
        if (newButtonIds.Count > 0)
        {
            if (profile.FloatingWindowButtonRows == null || profile.FloatingWindowButtonRows.Count == 0)
            {
                profile.FloatingWindowButtonRows = [newButtonIds];
            }
            else
            {
                profile.FloatingWindowButtonRows[0] = [.. profile.FloatingWindowButtonRows[0], .. newButtonIds];
            }
            foreach (var id in newButtonIds)
            {
                configuredIds.Add(id);
            }
            _floatingWindowService.ProfileManager.SaveProfile();
        }

        // 注销旧对象上的事件处理程序，避免重复注册和内存泄漏
        DetachAllRulesetListeners();

        // 构建已配置的行显示
        FloatingTriggerRows.Clear();
        var rowConfigs = profile.FloatingWindowRowRulesets;
        var rowIndex = 0;
        var needSave = false;
        foreach (var row in profile.FloatingWindowButtonRows ?? [])
        {
            while (rowConfigs.Count <= rowIndex)
            {
                rowConfigs.Add(new RowRulesetConfig());
                needSave = true;
            }
            if (rowConfigs[rowIndex] == null)
            {
                rowConfigs[rowIndex] = new RowRulesetConfig();
                needSave = true;
            }
            var vmRow = new FloatingTriggerRow
            {
                RowIndex = rowIndex + 1,
                RowRuleset = rowConfigs[rowIndex]
            };
            AttachRowRulesetListeners(vmRow.RowRuleset);
            foreach (var id in row)
            {
                if (!entries.TryGetValue(id, out var entry))
                {
                    continue;
                }
                if (!profile.FloatingWindowButtonRulesets.TryGetValue(entry.ButtonId, out var btnConfig))
                {
                    btnConfig = new ButtonRulesetConfig();
                    profile.FloatingWindowButtonRulesets[entry.ButtonId] = btnConfig;
                    needSave = true;
                }
                var item = new FloatingTriggerItem
                {
                    ButtonId = entry.ButtonId,
                    Icon = entry.Icon,
                    ButtonName = entry.LayoutName,
                    Config = btnConfig
                };
                AttachButtonRulesetListeners(item.Config);
                vmRow.Buttons.Add(item);
            }
            FloatingTriggerRows.Add(vmRow);
            rowIndex++;
        }

        if (FloatingTriggerRows.Count == 0)
        {
            if (rowConfigs.Count == 0)
            {
                rowConfigs.Add(new RowRulesetConfig());
                needSave = true;
            }
            else if (rowConfigs[0] == null)
            {
                rowConfigs[0] = new RowRulesetConfig();
                needSave = true;
            }
            var emptyRow = new FloatingTriggerRow
            {
                RowIndex = 1,
                RowRuleset = rowConfigs[0]
            };
            AttachRowRulesetListeners(emptyRow.RowRuleset);
            FloatingTriggerRows.Add(emptyRow);
        }

        // 如果有新创建的默认配置，确保保存
        if (needSave)
        {
            _floatingWindowService.ProfileManager.SaveProfile();
        }

    }

    private void OnButtonConfigPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isFloatingWindowSyncActive)
        {
            return;
        }

        if (e.PropertyName == nameof(ButtonRulesetConfig.HidingRules) && sender is ButtonRulesetConfig btnConfig)
        {
            AttachButtonRulesetListeners(btnConfig);
        }

        // 规则集求值时会写入 State（Ruleset/RuleGroup/Rule），避免因此递归触发通知
        if (IsRulesetStateProperty(e.PropertyName))
        {
            return;
        }

        _floatingWindowService.ProfileManager.SaveProfile();
        _floatingWindowService.UpdateWindowState();
        IAppHost.TryGetService<IRulesetService>()?.NotifyStatusChanged();
    }

    private void OnRowRulesetPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isFloatingWindowSyncActive)
        {
            return;
        }

        if (e.PropertyName == nameof(RowRulesetConfig.HidingRules) && sender is RowRulesetConfig rowConfig)
        {
            AttachRowRulesetListeners(rowConfig);
        }

        // 规则集求值时会写入 State（Ruleset/RuleGroup/Rule），避免因此递归触发通知
        if (IsRulesetStateProperty(e.PropertyName))
        {
            return;
        }

        _floatingWindowService.ProfileManager.SaveProfile();
        _floatingWindowService.UpdateWindowState();
        IAppHost.TryGetService<IRulesetService>()?.NotifyStatusChanged();
    }

    private static bool IsRulesetStateProperty(string? propertyName)
    {
        return propertyName == nameof(ClassIsland.Core.Models.Ruleset.Ruleset.State)
            || propertyName == nameof(ClassIsland.Core.Models.Ruleset.RuleGroup.State)
            || propertyName == nameof(ClassIsland.Core.Models.Ruleset.Rule.State);
    }

    public void AddFloatingTriggerRow()
    {
        var newRowRuleset = new RowRulesetConfig();
        var newRow = new FloatingTriggerRow
        {
            RowIndex = FloatingTriggerRows.Count + 1,
            RowRuleset = newRowRuleset
        };
        AttachRowRulesetListeners(newRow.RowRuleset);
        FloatingTriggerRows.Add(newRow);
        PersistFloatingTriggerRows();
    }

    public void InsertFloatingTriggerRow(int insertIndex)
    {
        insertIndex = Math.Clamp(insertIndex, 0, FloatingTriggerRows.Count);
        var newRowRuleset = new RowRulesetConfig();
        var newRow = new FloatingTriggerRow
        {
            RowIndex = insertIndex + 1,
            RowRuleset = newRowRuleset
        };
        AttachRowRulesetListeners(newRow.RowRuleset);
        FloatingTriggerRows.Insert(insertIndex, newRow);

        // 重新计算后续行的索引
        for (int i = insertIndex; i < FloatingTriggerRows.Count; i++)
        {
            FloatingTriggerRows[i].RowIndex = i + 1;
        }

        PersistFloatingTriggerRows();
    }

    public bool RemoveFloatingTriggerRow(FloatingTriggerRow row)
    {
        var index = FloatingTriggerRows.IndexOf(row);
        if (index < 0 || FloatingTriggerRows.Count <= 1)
        {
            return false;
        }

        // 注销被移除行的事件处理程序
        DetachRowRulesetListeners(row.RowRuleset);

        var targetRow = index > 0 ? FloatingTriggerRows[index - 1] : FloatingTriggerRows[index + 1];
        foreach (var item in row.Buttons)
        {
            // 按钮的 Config 事件监听保持不变（对象引用不变，事件仍有效）
            targetRow.Buttons.Add(item);
        }

        FloatingTriggerRows.RemoveAt(index);

        // 重新计算行索引
        for (int i = 0; i < FloatingTriggerRows.Count; i++)
        {
            FloatingTriggerRows[i].RowIndex = i + 1;
        }

        PersistFloatingTriggerRows();
        return true;
    }

    public bool MoveFloatingTrigger(string buttonId, int targetRowIndex, int targetIndex)
    {
        if (string.IsNullOrWhiteSpace(buttonId) || FloatingTriggerRows.Count == 0)
        {
            return false;
        }

        targetRowIndex = Math.Clamp(targetRowIndex, 0, FloatingTriggerRows.Count - 1);
        var sourceRow = FloatingTriggerRows.FirstOrDefault(r => r.Buttons.Any(b => b.ButtonId == buttonId));

        // 如果按钮不在任何行中（如在按钮池中），尝试从按钮池添加
        if (sourceRow == null)
        {
            return AddTriggerFromPool(buttonId, targetRowIndex, targetIndex);
        }

        var item = sourceRow.Buttons.First(b => b.ButtonId == buttonId);
        var sourceIndex = sourceRow.Buttons.IndexOf(item);
        var destinationRow = FloatingTriggerRows[targetRowIndex];

        if (ReferenceEquals(sourceRow, destinationRow))
        {
            if (targetIndex > sourceIndex)
            {
                targetIndex--;
            }
            targetIndex = Math.Clamp(targetIndex, 0, destinationRow.Buttons.Count - 1);
            if (targetIndex == sourceIndex)
            {
                return false;
            }

            sourceRow.Buttons.Move(sourceIndex, targetIndex);
            PersistFloatingTriggerRows();
            return true;
        }

        sourceRow.Buttons.RemoveAt(sourceIndex);
        targetIndex = Math.Clamp(targetIndex, 0, destinationRow.Buttons.Count);
        destinationRow.Buttons.Insert(targetIndex, item);
        PersistFloatingTriggerRows();
        return true;
    }

    /// <summary>
    /// 将已注册但不在行中的按钮添加到指定行（用于拖拽等场景）
    /// </summary>
    public bool AddTriggerFromPool(string buttonId, int targetRowIndex, int targetIndex)
    {
        if (string.IsNullOrWhiteSpace(buttonId) || FloatingTriggerRows.Count == 0)
        {
            return false;
        }

        var entry = _floatingWindowService.Entries.FirstOrDefault(e => e.ButtonId == buttonId);
        if (entry == null)
        {
            return false;
        }

        targetRowIndex = Math.Clamp(targetRowIndex, 0, FloatingTriggerRows.Count - 1);
        var destinationRow = FloatingTriggerRows[targetRowIndex];
        targetIndex = Math.Clamp(targetIndex, 0, destinationRow.Buttons.Count);

        var profile = CurrentFloatingWindowProfile;
        if (!profile.FloatingWindowButtonRulesets.TryGetValue(buttonId, out var btnConfig))
        {
            btnConfig = new ButtonRulesetConfig();
            profile.FloatingWindowButtonRulesets[buttonId] = btnConfig;
        }
        // 重新添加到行中时恢复可见
        btnConfig.IsVisible = true;

        var item = new FloatingTriggerItem
        {
            ButtonId = entry.ButtonId,
            Icon = entry.Icon,
            ButtonName = entry.LayoutName,
            Config = btnConfig
        };
        AttachButtonRulesetListeners(item.Config);

        destinationRow.Buttons.Insert(targetIndex, item);
        PersistFloatingTriggerRows();
        return true;
    }

    public void PersistFloatingTriggerRows(bool updateWindow = true, bool forceSave = true)
    {
        var profile = CurrentFloatingWindowProfile;
        var newRows = FloatingTriggerRows
            .Select(row => row.Buttons.Select(x => x.ButtonId).ToList())
            .ToList();
        var newOrder = newRows
            .SelectMany(row => row)
            .ToList();

        var rowsChanged = !AreRowsEqual(profile.FloatingWindowButtonRows, newRows);
        var orderChanged = !(profile.FloatingWindowButtonOrder ?? []).SequenceEqual(newOrder);

        if (rowsChanged)
        {
            profile.FloatingWindowButtonRows = newRows;
        }

        if (orderChanged)
        {
            profile.FloatingWindowButtonOrder = newOrder;
        }

        // 以 FloatingTriggerRows 为单一真源重建行规则集，避免删除非末行时末尾截断造成规则串位
        var desiredRowRulesets = new List<RowRulesetConfig>(FloatingTriggerRows.Count);
        foreach (var vmRow in FloatingTriggerRows)
        {
            if (vmRow.RowRuleset == null)
            {
                var created = new RowRulesetConfig();
                AttachRowRulesetListeners(created);
                vmRow.RowRuleset = created;
            }
            desiredRowRulesets.Add(vmRow.RowRuleset);
        }

        var retainedRowRulesets = new HashSet<RowRulesetConfig>(desiredRowRulesets, ReferenceEqualityComparer.Instance);
        foreach (var oldRuleset in profile.FloatingWindowRowRulesets)
        {
            if (oldRuleset == null || retainedRowRulesets.Contains(oldRuleset))
            {
                continue;
            }

            DetachRowRulesetListeners(oldRuleset);
        }

        profile.FloatingWindowRowRulesets = desiredRowRulesets;

        // 清理不再使用的按钮规则集配置
        var usedButtonIds = new HashSet<string>(newOrder);
        var staleButtonIds = profile.FloatingWindowButtonRulesets.Keys.Where(id => !usedButtonIds.Contains(id)).ToList();
        foreach (var staleId in staleButtonIds)
        {
            if (profile.FloatingWindowButtonRulesets.TryGetValue(staleId, out var staleBtnConfig))
            {
                DetachButtonRulesetListeners(staleBtnConfig);
            }
            profile.FloatingWindowButtonRulesets.Remove(staleId);
        }

        if (forceSave)
        {
            _floatingWindowService.ProfileManager.SaveProfile();
        }

        if (updateWindow)
        {
            _floatingWindowService.UpdateWindowState();
        }
    }

    public void AddFloatingWindowProfile(string? name = null)
    {
        var newName = _floatingWindowService.ProfileManager.CreateProfile(name);
        RefreshFloatingWindowProfiles();
        SwitchFloatingWindowProfile(newName);
    }

    public void RemoveFloatingWindowProfile(string profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return;
        }

        var isCurrentProfile =
            string.Equals(CurrentFloatingWindowProfileName, profileName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(SelectedFloatingWindowProfile, profileName, StringComparison.OrdinalIgnoreCase);

        if (_floatingWindowService.ProfileManager.RemoveProfile(profileName))
        {
            RefreshFloatingWindowProfiles();
            // 如果删除的是当前方案，切换到 Default
            if (isCurrentProfile)
            {
                SwitchFloatingWindowProfile("Default");
            }
        }
    }

    public void SwitchFloatingWindowProfile(string profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return;
        }

        _floatingWindowService.SwitchToProfile(profileName);
        SelectedFloatingWindowProfile = profileName;
        RefreshFloatingTriggers();

        // 通知 UI 重新注册 Profile 属性变更事件监听
        ProfileChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Profile 对象发生变化时触发（切换方案后需要重新注册事件监听）
    /// </summary>
    public event EventHandler? ProfileChanged;

    public void Dispose()
    {
        CancelCurrentDownload();
        DeactivateVoskWorkerUpdateSync();
        DeactivateFloatingWindowSync();
    }

    public void ActivateVoskWorkerUpdateSync()
    {
        if (_isVoskAutoUpdateSubscribed)
        {
            return;
        }

        var service = IAppHost.TryGetService<VoskWorkerAutoUpdateService>();
        if (service is null)
        {
            return;
        }

        service.StateChanged += OnVoskWorkerAutoUpdateStateChanged;
        _isVoskAutoUpdateSubscribed = true;
    }

    public void DeactivateVoskWorkerUpdateSync()
    {
        if (!_isVoskAutoUpdateSubscribed)
        {
            return;
        }

        var service = IAppHost.TryGetService<VoskWorkerAutoUpdateService>();
        if (service is not null)
        {
            service.StateChanged -= OnVoskWorkerAutoUpdateStateChanged;
        }

        _isVoskAutoUpdateSubscribed = false;
    }

    private void OnVoskWorkerAutoUpdateStateChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(RefreshDownloadButtonStates);
    }

    private static bool AreRowsEqual(IReadOnlyList<List<string>>? left, IReadOnlyList<List<string>> right)
    {
        if (left == null)
        {
            return right.Count == 0;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!left[i].SequenceEqual(right[i]))
            {
                return false;
            }
        }

        return true;
    }

    public bool CheckFfmpegExists()
    {
        try
        {
            return File.Exists(DependencyPaths.GetFfmpegPath());
        }
        catch
        {
            return false;
        }
    }

    public bool CheckFaceModelsExists()
    {
        try
        {
            return DependencyPaths.HasFaceRecognitionDependencies();
        }
        catch
        {
            return false;
        }
    }

    public void RefreshDownloadButtonStates()
    {
        var faceInstalled = CheckFaceModelsExists();
        IsFaceModelsInstalled = faceInstalled;
        FaceDownloadButtonText = faceInstalled ? "重新下载" : "下载模型（59 MB）";
        UpdateFaceDependencyStatusText(faceInstalled);

        var workerAutoUpdating = IAppHost.TryGetService<VoskWorkerAutoUpdateService>()?.IsUpdating == true;
        var workerInstalled = false;
        var workerNeedsUpdate = false;
        try
        {
            var workerDirectory = DependencyPaths.GetDownloadedSpeechRecognitionWorkerDirectory();
            workerInstalled = DependencyPaths.IsSpeechRecognitionWorkerInstallationDirectory(workerDirectory);
            workerNeedsUpdate = workerInstalled &&
                                SpeechDependencyInstaller.NeedsDownloadedWorkerUpdate(workerDirectory, VoskWorkerMd5);
        }
        catch
        {
            // Keep default not-installed state when dependency path is unavailable.
        }
        VoskWorkerButtonText = ResolveVoskWorkerButtonText(
            workerInstalled,
            workerNeedsUpdate,
            workerAutoUpdating);

        if (IsDownloadInProgress)
        {
            IsFfmpegDownloadEnabled = false;
            IsFaceModelsDownloadEnabled = false;
            IsFaceModelsImportEnabled = false;
            IsFaceModelsDeleteEnabled = false;
            IsVoskWorkerDownloadEnabled = false;
            IsSpeechRecognitionActionEnabled = false;
            IsSpeechRecognitionModelSelectionEnabled = false;
            return;
        }

        IsFfmpegDownloadEnabled = !CheckFfmpegExists();
        IsFaceModelsDownloadEnabled = true;
        IsFaceModelsImportEnabled = true;
        IsFaceModelsDeleteEnabled = faceInstalled || DependencyPaths.GetFaceRecognitionInstalledBytes() > 0;
        IsVoskWorkerDownloadEnabled = !workerAutoUpdating && (!workerInstalled || workerNeedsUpdate);
        IsSpeechRecognitionModelSelectionEnabled = true;
        if (SelectedSpeechRecognitionModel is { } model)
        {
            var installed = DependencyPaths.IsSpeechRecognitionModelInstalled(model.ModelName);
            SpeechRecognitionActionText = installed ? "删除" : "下载";
            IsSpeechRecognitionActionEnabled = true;
        }
        else
        {
            SpeechRecognitionActionText = "下载";
            IsSpeechRecognitionActionEnabled = false;
        }
    }

    private void UpdateFaceDependencyStatusText(bool faceInstalled)
    {
        try
        {
            if (faceInstalled)
            {
                var sizeMb = DependencyPaths.GetFaceRecognitionInstalledBytes() / (1024.0 * 1024.0);
                FaceDependencyStatusText = sizeMb > 0
                    ? $"已安装 YuNet + SFace ONNX（约 {sizeMb:F1} MB）"
                    : "已安装 YuNet + SFace ONNX";
                return;
            }

            var missing = DependencyPaths.GetMissingFaceRecognitionDependencies(DependencyPaths.GetDependencyRoot());
            if (missing.Count > 0 && missing.Count < 4)
            {
                FaceDependencyStatusText = $"依赖不完整，缺少：{string.Join("、", missing)}";
            }
            else
            {
                FaceDependencyStatusText = "未安装（新版轻量 ONNX，支持本地导入或在线下载）";
            }
        }
        catch (Exception ex)
        {
            FaceDependencyStatusText = $"状态检测失败：{ex.Message}";
        }
    }

    public void RefreshFaceCameras()
    {
        _suppressFaceCameraSync = true;
        try
        {
            var devices = CameraDeviceService.EnumerateDirectShowCameras();
            var savedPath = Settings.FaceRecognitionDefaultCameraPath;
            var savedName = Settings.FaceRecognitionDefaultCameraName;
            var hasSaved = !string.IsNullOrWhiteSpace(savedPath) || !string.IsNullOrWhiteSpace(savedName);

            AvailableFaceCameras.Clear();
            var autoOption = new FaceCameraOption(string.Empty, string.Empty, "自动选择（系统默认）", IsAuto: true);
            AvailableFaceCameras.Add(autoOption);

            FaceCameraOption? matched = null;
            foreach (var device in devices)
            {
                var option = new FaceCameraOption(device.DevicePath, device.FriendlyName, device.DisplayName, IsAuto: false);
                AvailableFaceCameras.Add(option);

                if (matched == null && !string.IsNullOrWhiteSpace(savedPath) &&
                    !string.IsNullOrWhiteSpace(device.DevicePath) &&
                    string.Equals(savedPath, device.DevicePath, StringComparison.OrdinalIgnoreCase))
                {
                    matched = option;
                }
            }

            if (matched == null && hasSaved && !string.IsNullOrWhiteSpace(savedName))
            {
                matched = AvailableFaceCameras.FirstOrDefault(o =>
                    !o.IsAuto &&
                    string.Equals(o.FriendlyName, savedName, StringComparison.OrdinalIgnoreCase));
            }

            if (matched == null && hasSaved)
            {
                var label = string.IsNullOrWhiteSpace(savedName) ? savedPath : savedName;
                var offlineOption = new FaceCameraOption(
                    savedPath,
                    savedName,
                    $"{label}（当前未连接）",
                    IsAuto: false,
                    IsOffline: true);
                AvailableFaceCameras.Add(offlineOption);
                matched = offlineOption;
            }

            SelectedFaceCamera = matched ?? autoOption;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 刷新默认摄像头列表失败: {ex.Message}");
        }
        finally
        {
            _suppressFaceCameraSync = false;
        }
    }

    partial void OnSelectedFaceCameraChanged(FaceCameraOption? value)
    {
        if (_suppressFaceCameraSync || value == null || value.IsOffline)
        {
            return;
        }

        if (value.IsAuto)
        {
            Settings.FaceRecognitionDefaultCameraPath = string.Empty;
            Settings.FaceRecognitionDefaultCameraName = string.Empty;
        }
        else
        {
            Settings.FaceRecognitionDefaultCameraPath = value.DevicePath;
            Settings.FaceRecognitionDefaultCameraName = value.FriendlyName;
        }
    }

    public void CancelCurrentDownload()
    {
        var cts = _activeDownloadCts;
        if (cts == null)
        {
            return;
        }

        CanCancelDownload = false;
        try
        {
            cts.Cancel();
        }
        catch
        {
            // 忽略并发取消释放异常。
        }
    }

    partial void OnSelectedSpeechRecognitionModelChanged(SpeechRecognitionDownloadOption? value)
    {
        RefreshDownloadButtonStates();
    }

    public bool IsSelectedSpeechRecognitionModelInstalled() =>
        SelectedSpeechRecognitionModel is { } model &&
        DependencyPaths.IsSpeechRecognitionModelInstalled(model.ModelName);

    internal static string ResolveVoskWorkerButtonText(
        bool isInstalled,
        bool needsUpdate,
        bool isAutoUpdating)
    {
        if (isAutoUpdating)
        {
            return "正在自动更新…";
        }

        if (!isInstalled)
        {
            return $"点击下载（{SpeechDependencyInstaller.VoskWorkerSizeDisplay}）";
        }

        return needsUpdate
            ? $"点击更新（{SpeechDependencyInstaller.VoskWorkerSizeDisplay}）"
            : "已安装（最新）";
    }

    public async Task<bool> DownloadVoskWorkerAsync(
        Func<string, Task> onError,
        Func<Task> onMd5Error)
    {
        if (!IsVoskWorkerDownloadEnabled || !await TryBeginDownloadAsync())
        {
            return false;
        }

        if (!await SpeechDependencyInstaller.WorkerInstallGate.WaitAsync(0))
        {
            try
            {
                CompleteDownload();
            }
            finally
            {
                _downloadSemaphore.Release();
            }

            return false;
        }

        var cts = new CancellationTokenSource();
        _activeDownloadCts = cts;
        CanCancelDownload = true;

        try
        {
            ShowDownloadProgress = true;
            DownloadProgress = 0;
            DownloadStatusText = "正在连接下载服务器…";

            DependencyPaths.EnsureDependencyDirectories();
            var dependencyRoot = DependencyPaths.GetDependencyRoot();
            var workerPath = DependencyPaths.GetDownloadedSpeechRecognitionWorkerDirectory();
            var progress = CreateSpeechDownloadProgressReporter(cts);

            await SpeechDependencyInstaller.DownloadAndInstallWorkerAsync(
                VoskWorkerUrl,
                VoskWorkerMd5,
                dependencyRoot,
                workerPath,
                StopSpeechServicesAsync,
                progress,
                cts.Token);

            Settings.LastVoskWorkerAutoUpdateAttemptMd5 = VoskWorkerMd5;
            _configHandler.ScheduleSave();

            await UpdateStatusAsync("处理完成！");
            await Task.Delay(800);
            return true;
        }
        catch (SpeechPackageChecksumException)
        {
            await onMd5Error();
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] VoskWorker 下载失败: {ex.Message}");
            await onError($"下载或安装语音识别服务失败：{ex.Message}");
            return false;
        }
        finally
        {
            _activeDownloadCts = null;
            CanCancelDownload = false;
            cts.Dispose();
            SpeechDependencyInstaller.WorkerInstallGate.Release();
            try
            {
                CompleteDownload();
            }
            finally
            {
                _downloadSemaphore.Release();
            }
        }
    }

    public async Task<bool> DownloadSpeechRecognitionModelAsync(
        Func<string, Task> onError,
        Func<Task> onMd5Error)
    {
        var model = SelectedSpeechRecognitionModel;
        if (model is null || !IsSpeechRecognitionActionEnabled ||
            !await TryBeginDownloadAsync())
        {
            return false;
        }

        var cts = new CancellationTokenSource();
        _activeDownloadCts = cts;
        CanCancelDownload = true;

        try
        {
            ShowDownloadProgress = true;
            DownloadProgress = 0;
            DownloadStatusText = "正在连接下载服务器…";

            DependencyPaths.EnsureDependencyDirectories();
            var dependencyRoot = DependencyPaths.GetDependencyRoot();
            var modelPath = DependencyPaths.GetSpeechRecognitionModelDirectory(model.ModelName);
            var progress = CreateSpeechDownloadProgressReporter(cts);

            await SpeechDependencyInstaller.DownloadAndInstallModelAsync(
                model.Url,
                model.ExpectedMd5,
                model.ModelName,
                model.DisplayName,
                dependencyRoot,
                modelPath,
                StopSpeechServicesAsync,
                progress,
                cts.Token);

            await UpdateStatusAsync("处理完成！");
            await Task.Delay(800);
            return true;
        }
        catch (SpeechPackageChecksumException)
        {
            await onMd5Error();
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 语音模型下载失败: {ex.Message}");
            await onError($"下载或安装语音识别模型失败：{ex.Message}");
            return false;
        }
        finally
        {
            _activeDownloadCts = null;
            CanCancelDownload = false;
            cts.Dispose();
            try
            {
                CompleteDownload();
            }
            finally
            {
                _downloadSemaphore.Release();
            }
        }
    }

    public async Task<bool> DeleteSelectedSpeechRecognitionModelAsync(Func<string, Task> onError)
    {
        var model = SelectedSpeechRecognitionModel;
        if (model is null || !IsSelectedSpeechRecognitionModelInstalled() ||
            !await TryBeginDownloadAsync())
        {
            return false;
        }

        try
        {
            ShowDownloadProgress = true;
            DownloadProgress = 0;
            CanCancelDownload = false;
            await UpdateStatusAsync("正在停止语音识别服务…");
            await SpeechDependencyInstaller.ActivationGate.WaitAsync();
            try
            {
                await StopSpeechServicesAsync();
                var modelPath = DependencyPaths.GetSpeechRecognitionModelDirectory(model.ModelName);
                await UpdateStatusAsync($"正在删除 {model.DisplayName}…");
                await Task.Run(() => DeleteDirectoryWithRetry(modelPath));
            }
            finally
            {
                SpeechDependencyInstaller.ActivationGate.Release();
            }

            if (Settings.EnableVoiceWakeAi &&
                !DependencyPaths.CheckSpeechRecognitionDependencies().IsAvailable)
            {
                Settings.EnableVoiceWakeAi = false;
                _configHandler.Save();
                IAppHost.TryGetService<AiVoiceConversationService>()?.ApplyConfig();
            }

            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 删除语音模型失败: {ex.Message}");
            await onError($"删除语音识别模型失败：{ex.Message}");
            return false;
        }
        finally
        {
            try
            {
                CompleteDownload();
            }
            finally
            {
                _downloadSemaphore.Release();
            }
        }
    }

    private IProgress<SpeechDownloadProgress> CreateSpeechDownloadProgressReporter(
        CancellationTokenSource cts)
    {
        return new Progress<SpeechDownloadProgress>(p =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_activeDownloadCts, cts))
                {
                    return;
                }

                DownloadProgress = p.Percent;
                DownloadStatusText = p.StatusText;
                CanCancelDownload = p.CanCancel;
            });
        });
    }

    private static async Task StopSpeechServicesAsync()
    {
        var voiceConversation = IAppHost.TryGetService<AiVoiceConversationService>();
        if (voiceConversation is not null)
        {
            await voiceConversation.StopConversationAndWaitAsync(TimeSpan.FromSeconds(5));
        }

        var voskSpeech = IAppHost.TryGetService<VoskSpeechService>();
        if (voskSpeech is not null)
        {
            await voskSpeech.StopAndUnloadWorkerAsync();
        }
    }

    private static void DeleteDirectoryWithRetry(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return;
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(directoryPath, true);
                return;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException &&
                attempt < 2)
            {
                Thread.Sleep(150);
            }
        }
    }

    public async Task<bool> DownloadFfmpegAsync(Func<string, Task> onError, Func<Task> onMd5Error)
    {
        if (!IsFfmpegDownloadEnabled || !await TryBeginDownloadAsync()) return false;

        var cts = new CancellationTokenSource();
        _activeDownloadCts = cts;
        CanCancelDownload = true;
        string? tempPath = null;

        try
        {
            ShowDownloadProgress = true;
            DownloadProgress = 0;
            DownloadStatusText = "正在下载 - 0%";

            DependencyPaths.EnsureDependencyDirectories();
            var dependencyRoot = DependencyPaths.GetDependencyRoot();
            var downloadTempPath = Path.Combine(dependencyRoot, TempFileName);
            tempPath = downloadTempPath;
            var targetPath = DependencyPaths.GetFfmpegPath();

            using var httpClient = new HttpClient();
            using var response = await httpClient.GetAsync(
                DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cts.Token);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? -1L;
            var downloadedBytes = 0L;

            await using (var contentStream = await response.Content.ReadAsStreamAsync(cts.Token))
            await using (var fileStream = new FileStream(downloadTempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[4 * 1024 * 1024];
                int bytesRead;

                while ((bytesRead = await contentStream.ReadAsync(buffer, cts.Token)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cts.Token);
                    downloadedBytes += bytesRead;

                    if (totalBytes > 0)
                    {
                        var progress = (double)downloadedBytes / totalBytes * 100;
                        await UpdateProgressAsync(progress);
                    }
                }
            }

            await UpdateStatusAsync("正在校验MD5…");
            var actualMd5 = await CalculateMd5Async(downloadTempPath, cts.Token);
            if (!string.Equals(actualMd5, ExpectedMd5, StringComparison.OrdinalIgnoreCase))
            {
                FaceDependencyInstaller.TryDeleteFile(downloadTempPath);
                await onMd5Error();
                return false;
            }

            CanCancelDownload = false;
            cts.Token.ThrowIfCancellationRequested();
            if (File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }

            File.Move(downloadTempPath, targetPath);
            await Task.Delay(500);
            ShowDownloadProgress = false;

            return true;
        }
        catch (OperationCanceledException)
        {
            FaceDependencyInstaller.TryDeleteFile(tempPath);
            return false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 下载失败: {ex.Message}");

            if (tempPath != null && File.Exists(tempPath))
            {
                FaceDependencyInstaller.TryDeleteFile(tempPath);
            }

            await onError($"下载 FFmpeg 失败：{ex.Message}");
            return false;
        }
        finally
        {
            _activeDownloadCts = null;
            CanCancelDownload = false;
            cts.Dispose();
            try
            {
                CompleteDownload();
            }
            finally
            {
                _downloadSemaphore.Release();
            }
        }
    }

    public async Task<bool> DownloadFaceModelsAsync(Func<string, Task> onError, Func<Task> onMd5Error)
    {
        if (string.IsNullOrWhiteSpace(FaceModelsUrl))
        {
            await onError("新版 YuNet + SFace 模型包（FaceModels-v2.zip）尚未配置在线下载地址，请先点击「导入本地包」安装。");
            return false;
        }

        if (!IsFaceModelsDownloadEnabled || !await TryBeginDownloadAsync()) return false;

        var cts = new CancellationTokenSource();
        _activeDownloadCts = cts;
        CanCancelDownload = true;

        try
        {
            ShowDownloadProgress = true;
            DownloadProgress = 0;
            DownloadStatusText = "正在连接下载服务器…";

            DependencyPaths.EnsureDependencyDirectories();
            var dependencyRoot = DependencyPaths.GetDependencyRoot();
            var progress = new Progress<FaceDownloadProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(_activeDownloadCts, cts))
                    {
                        return;
                    }

                    DownloadProgress = p.Percent;
                    DownloadStatusText = p.StatusText;
                    if (p.Percent >= 100 && p.IsIndeterminate)
                    {
                        CanCancelDownload = false;
                    }
                });
            });

            await FaceDependencyInstaller.DownloadAndInstallAsync(dependencyRoot, progress, cts.Token);

            await UpdateStatusAsync("安装完成！");
            await Task.Delay(800);
            return true;
        }
        catch (FacePackageChecksumException)
        {
            await onMd5Error();
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 下载人脸模型失败: {ex.Message}");
            await onError($"下载或安装人脸识别模型失败：{ex.Message}");
            return false;
        }
        finally
        {
            _activeDownloadCts = null;
            CanCancelDownload = false;
            cts.Dispose();
            try
            {
                CompleteDownload();
            }
            finally
            {
                _downloadSemaphore.Release();
            }
        }
    }

    public async Task<bool> ImportFaceModelsArchiveAsync(string archivePath, Func<string, Task> onError)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            await onError("所选压缩包不存在。");
            return false;
        }

        if (!await TryBeginDownloadAsync())
        {
            return false;
        }

        try
        {
            ShowDownloadProgress = true;
            DownloadProgress = 0;
            CanCancelDownload = false;
            await UpdateStatusAsync("正在校验白名单与 SHA-256 并导入本地人脸识别依赖包…");

            DependencyPaths.EnsureDependencyDirectories();
            var dependencyRoot = DependencyPaths.GetDependencyRoot();
            await FaceDependencyInstaller.ImportArchiveAsync(archivePath, dependencyRoot);

            DownloadProgress = 100;
            await UpdateStatusAsync("本地导入完成！");
            await Task.Delay(800);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 导入本地人脸模型失败: {ex.Message}");
            await onError($"导入本地依赖包失败：{ex.Message}");
            return false;
        }
        finally
        {
            try
            {
                CompleteDownload();
            }
            finally
            {
                _downloadSemaphore.Release();
            }
        }
    }

    public async Task<(bool Success, bool RequiresRestart)> DeleteFaceModelsAsync(Func<string, Task> onError)
    {
        if (!await TryBeginDownloadAsync())
        {
            return (false, false);
        }

        try
        {
            ShowDownloadProgress = true;
            CanCancelDownload = false;
            await UpdateStatusAsync("正在卸载人脸识别模型及运行时…");

            var runtimeHost = IAppHost.TryGetService<FaceRecognitionRuntimeHost>();
            if (runtimeHost != null)
            {
                await runtimeHost.TryUnloadAsync();
            }

            var requiresRestart = false;
            var success = await Task.Run(() =>
                DependencyPaths.RemoveFaceRecognitionDependencies(out requiresRestart));
            if (!success)
            {
                await onError("部分依赖文件无法删除，请关闭占用后重试或重启 ClassIsland。");
                return (false, requiresRestart);
            }

            return (true, requiresRestart);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 卸载人脸模型失败: {ex.Message}");
            await onError($"删除人脸识别依赖失败：{ex.Message}");
            return (false, false);
        }
        finally
        {
            try
            {
                CompleteDownload();
            }
            finally
            {
                _downloadSemaphore.Release();
            }
        }
    }

    private async Task<bool> TryBeginDownloadAsync()
    {
        if (!await _downloadSemaphore.WaitAsync(0))
        {
            return false;
        }

        IsDownloadInProgress = true;
        IsFfmpegDownloadEnabled = false;
        IsFaceModelsDownloadEnabled = false;
        IsFaceModelsImportEnabled = false;
        IsFaceModelsDeleteEnabled = false;
        IsVoskWorkerDownloadEnabled = false;
        IsSpeechRecognitionActionEnabled = false;
        IsSpeechRecognitionModelSelectionEnabled = false;
        return true;
    }

    private void CompleteDownload()
    {
        ShowDownloadProgress = false;
        DownloadProgress = 0;
        DownloadStatusText = string.Empty;
        CanCancelDownload = false;
        IsDownloadInProgress = false;
        RefreshDownloadButtonStates();
    }

    private async Task UpdateProgressAsync(double progress)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            DownloadProgress = progress;
            DownloadStatusText = $"正在下载 - {progress:F0}%";
        });
    }

    private async Task UpdateStatusAsync(string status)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { DownloadStatusText = status; });
    }

    private static async Task<string> CalculateMd5Async(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await MD5.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }
}
