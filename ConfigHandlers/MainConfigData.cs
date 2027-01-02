using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using ClassIsland.Core.Models.Ruleset;
using SystemTools.Shared;

namespace SystemTools.ConfigHandlers;

public class MainConfigData : INotifyPropertyChanged
{
    // Preserve settings owned by older/newer builds, including the paused glass UI.
    [JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? AdditionalSettings { get; set; }

    /*
    public MainConfigData()
    {
        _aiConversationLiquidGlass.PropertyChanged += OnLiquidGlassSettingsPropertyChanged;
        _aiConversationApprovalButtonGlass.PropertyChanged += OnApprovalButtonGlassSettingsPropertyChanged;
        _floatingWindowLiquidGlass.PropertyChanged += OnFloatingWindowLiquidGlassSettingsPropertyChanged;
    }
    */

    public event EventHandler? RestartPropertyChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    bool _enableExperimentalFeatures;

    [JsonPropertyName("enableExperimentalFeatures")]
    public bool EnableExperimentalFeatures
    {
        get => _enableExperimentalFeatures;
        set
        {
            if (value == _enableExperimentalFeatures) return;
            _enableExperimentalFeatures = value;
            OnPropertyChanged();
            RestartPropertyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    bool _enableFfmpegFeatures;

    [JsonPropertyName("enableFfmpegFeatures")]
    public bool EnableFfmpegFeatures
    {
        get => _enableFfmpegFeatures;
        set
        {
            if (value == _enableFfmpegFeatures) return;
            _enableFfmpegFeatures = value;
            OnPropertyChanged();
            RestartPropertyChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    

    bool _enableFloatingWindowFeature = true;

    [JsonPropertyName("enableFloatingWindowFeature")]
    public bool EnableFloatingWindowFeature
    {
        get => _enableFloatingWindowFeature;
        set
        {
            if (value == _enableFloatingWindowFeature) return;
            _enableFloatingWindowFeature = value;
            OnPropertyChanged();
            RestartPropertyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

        bool _lyricifyLiteWarningDismissed;

    [JsonPropertyName("lyricifyLiteWarningDismissed")]
    public bool LyricifyLiteWarningDismissed
    {
        get => _lyricifyLiteWarningDismissed;
        set
        {
            if (value == _lyricifyLiteWarningDismissed) return;
            _lyricifyLiteWarningDismissed = value;
            OnPropertyChanged();
        }
    }
    
    bool _enableFaceRecognition;

    [JsonPropertyName("enableFaceRecognition")]
    public bool EnableFaceRecognition
    {
        get => _enableFaceRecognition;
        set
        {
            if (value == _enableFaceRecognition) return;
            _enableFaceRecognition = value;
            OnPropertyChanged();
            RestartPropertyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    string _faceRecognitionDefaultCameraPath = string.Empty;

    [JsonPropertyName("faceRecognitionDefaultCameraPath")]
    public string FaceRecognitionDefaultCameraPath
    {
        get => _faceRecognitionDefaultCameraPath;
        set
        {
            value ??= string.Empty;
            if (string.Equals(value, _faceRecognitionDefaultCameraPath, StringComparison.Ordinal)) return;
            _faceRecognitionDefaultCameraPath = value;
            OnPropertyChanged();
        }
    }

    string _faceRecognitionDefaultCameraName = string.Empty;

    [JsonPropertyName("faceRecognitionDefaultCameraName")]
    public string FaceRecognitionDefaultCameraName
    {
        get => _faceRecognitionDefaultCameraName;
        set
        {
            value ??= string.Empty;
            if (string.Equals(value, _faceRecognitionDefaultCameraName, StringComparison.Ordinal)) return;
            _faceRecognitionDefaultCameraName = value;
            OnPropertyChanged();
        }
    }

    bool _faceRecognitionMirrorPreview = true;

    [JsonPropertyName("faceRecognitionMirrorPreview")]
    public bool FaceRecognitionMirrorPreview
    {
        get => _faceRecognitionMirrorPreview;
        set
        {
            if (value == _faceRecognitionMirrorPreview) return;
            _faceRecognitionMirrorPreview = value;
            OnPropertyChanged();
        }
    }

    double _faceRecognitionDefaultSimilarityThreshold = 0.38;

    [JsonPropertyName("faceRecognitionDefaultSimilarityThreshold")]
    public double FaceRecognitionDefaultSimilarityThreshold
    {
        get => _faceRecognitionDefaultSimilarityThreshold;
        set
        {
            var clamped = Math.Clamp(double.IsFinite(value) ? value : 0.38, 0.25, 0.70);
            if (Math.Abs(clamped - _faceRecognitionDefaultSimilarityThreshold) < 0.0001) return;
            _faceRecognitionDefaultSimilarityThreshold = clamped;
            OnPropertyChanged();
        }
    }

    bool _enableWindowsHello;

    [JsonPropertyName("enableWindowsHello")]
    public bool EnableWindowsHello
    {
        get => _enableWindowsHello;
        set
        {
            if (value == _enableWindowsHello) return;
            _enableWindowsHello = value;
            OnPropertyChanged();
            RestartPropertyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    bool _autoSwitchClassIslandTheme;

    [JsonPropertyName("autoSwitchClassIslandTheme")]
    public bool AutoSwitchClassIslandTheme
    {
        get => _autoSwitchClassIslandTheme;
        set
        {
            if (value == _autoSwitchClassIslandTheme) return;
            _autoSwitchClassIslandTheme = value;
            OnPropertyChanged();
        }
    }

    bool _autoOpenUsbDriveOnInsert;

    [JsonPropertyName("autoOpenUsbDriveOnInsert")]
    public bool AutoOpenUsbDriveOnInsert
    {
        get => _autoOpenUsbDriveOnInsert;
        set
        {
            if (value == _autoOpenUsbDriveOnInsert) return;
            _autoOpenUsbDriveOnInsert = value;
            OnPropertyChanged();
        }
    }

    bool _virtualAfterSchoolEnabled;

    [JsonPropertyName("virtualAfterSchoolEnabled")]
    public bool VirtualAfterSchoolEnabled
    {
        get => _virtualAfterSchoolEnabled;
        set
        {
            if (value == _virtualAfterSchoolEnabled) return;
            _virtualAfterSchoolEnabled = value;
            OnPropertyChanged();
        }
    }

    bool _wallpaperAsAccentColorSource;

    [JsonPropertyName("wallpaperAsAccentColorSource")]
    public bool WallpaperAsAccentColorSource
    {
        get => _wallpaperAsAccentColorSource;
        set
        {
            if (value == _wallpaperAsAccentColorSource) return;
            _wallpaperAsAccentColorSource = value;
            OnPropertyChanged();
        }
    }

    // 以下两项记录插件接管主题色之前的强调色设置（#AARRGGBB 与来源编号），
    // 持久化保存，以便在之后的任意一次运行中关闭开关时仍能正确还原。null 表示当前没有记录。
    string? _wallpaperAccentOriginalPrimaryColor;

    [JsonPropertyName("wallpaperAccentOriginalPrimaryColor")]
    public string? WallpaperAccentOriginalPrimaryColor
    {
        get => _wallpaperAccentOriginalPrimaryColor;
        set
        {
            if (value == _wallpaperAccentOriginalPrimaryColor) return;
            _wallpaperAccentOriginalPrimaryColor = value;
            OnPropertyChanged();
        }
    }

    int? _wallpaperAccentOriginalColorSource;

    [JsonPropertyName("wallpaperAccentOriginalColorSource")]
    public int? WallpaperAccentOriginalColorSource
    {
        get => _wallpaperAccentOriginalColorSource;
        set
        {
            if (value == _wallpaperAccentOriginalColorSource) return;
            _wallpaperAccentOriginalColorSource = value;
            OnPropertyChanged();
        }
    }

    TimeSpan _virtualAfterSchoolTriggerTime = new(12, 10, 0);

    [JsonPropertyName("virtualAfterSchoolTriggerTime")]
    public TimeSpan VirtualAfterSchoolTriggerTime
    {
        get => _virtualAfterSchoolTriggerTime;
        set
        {
            if (value < TimeSpan.Zero || value >= TimeSpan.FromDays(1) || value == _virtualAfterSchoolTriggerTime)
                return;
            _virtualAfterSchoolTriggerTime = value;
            OnPropertyChanged();
        }
    }

    int _virtualAfterSchoolDurationSeconds = 60;

    [JsonPropertyName("virtualAfterSchoolDurationSeconds")]
    public int VirtualAfterSchoolDurationSeconds
    {
        get => _virtualAfterSchoolDurationSeconds;
        set
        {
            var clamped = Math.Clamp(value, 1, 7200);
            if (clamped == _virtualAfterSchoolDurationSeconds) return;
            _virtualAfterSchoolDurationSeconds = clamped;
            OnPropertyChanged();
        }
    }



    bool _autoCleanupClassIslandMemory;

    [JsonPropertyName("autoCleanupClassIslandMemory")]
    public bool AutoCleanupClassIslandMemory
    {
        get => _autoCleanupClassIslandMemory;
        set
        {
            if (value == _autoCleanupClassIslandMemory) return;
            _autoCleanupClassIslandMemory = value;
            OnPropertyChanged();
        }
    }

    bool _autoCleanupSystemMemory;

    [JsonPropertyName("autoCleanupSystemMemory")]
    public bool AutoCleanupSystemMemory
    {
        get => _autoCleanupSystemMemory;
        set
        {
            if (value == _autoCleanupSystemMemory) return;
            _autoCleanupSystemMemory = value;
            OnPropertyChanged();
        }
    }

    int _systemMemoryCleanupThresholdPercent = 90;

    [JsonPropertyName("systemMemoryCleanupThresholdPercent")]
    public int SystemMemoryCleanupThresholdPercent
    {
        get => _systemMemoryCleanupThresholdPercent;
        set
        {
            var clamped = Math.Clamp(value, 50, 99);
            if (clamped == _systemMemoryCleanupThresholdPercent) return;
            _systemMemoryCleanupThresholdPercent = clamped;
            OnPropertyChanged();
        }
    }

    bool _autoHideMainWindowWhenOccluded;

    [JsonPropertyName("autoHideMainWindowWhenOccluded")]
    public bool AutoHideMainWindowWhenOccluded
    {
        get => _autoHideMainWindowWhenOccluded;
        set
        {
            if (value == _autoHideMainWindowWhenOccluded) return;
            _autoHideMainWindowWhenOccluded = value;
            OnPropertyChanged();
        }
    }
    
    bool _enableAiService;

    [JsonPropertyName("enableAiService")]
    public bool EnableAiService
    {
        get => _enableAiService;
        set
        {
            if (value == _enableAiService) return;
            _enableAiService = value;
            OnPropertyChanged();
            RestartPropertyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /*
    int _aiConversationFloatingWindowStyle;

    [JsonPropertyName("aiConversationFloatingWindowStyle")]
    public int AiConversationFloatingWindowStyle
    {
        get => _aiConversationFloatingWindowStyle;
        set
        {
            var normalized = GlassStyle.Normalize(value, allowEdge: false);
            if (normalized == _aiConversationFloatingWindowStyle) return;
            _aiConversationFloatingWindowStyle = normalized;
            OnPropertyChanged();
        }
    }

    LiquidGlassSettings _aiConversationLiquidGlass = new();

    [JsonPropertyName("aiConversationLiquidGlass")]
    public LiquidGlassSettings AiConversationLiquidGlass
    {
        get => _aiConversationLiquidGlass;
        set
        {
            value ??= new LiquidGlassSettings();
            if (ReferenceEquals(value, _aiConversationLiquidGlass)) return;
            _aiConversationLiquidGlass.PropertyChanged -= OnLiquidGlassSettingsPropertyChanged;
            _aiConversationLiquidGlass = value;
            _aiConversationLiquidGlass.PropertyChanged += OnLiquidGlassSettingsPropertyChanged;
            OnPropertyChanged();
        }
    }

    private LiquidGlassButtonSettings _aiConversationApprovalButtonGlass = new();

    [JsonPropertyName("aiConversationApprovalButtonGlass")]
    public LiquidGlassButtonSettings AiConversationApprovalButtonGlass
    {
        get => _aiConversationApprovalButtonGlass;
        set
        {
            value ??= new LiquidGlassButtonSettings();
            if (ReferenceEquals(value, _aiConversationApprovalButtonGlass)) return;
            _aiConversationApprovalButtonGlass.PropertyChanged -= OnApprovalButtonGlassSettingsPropertyChanged;
            _aiConversationApprovalButtonGlass = value;
            _aiConversationApprovalButtonGlass.PropertyChanged += OnApprovalButtonGlassSettingsPropertyChanged;
            OnPropertyChanged();
        }
    }
    */

    string _aiProviderName = "OpenAI";

    [JsonPropertyName("aiProviderName")]
    public string AiProviderName
    {
        get => _aiProviderName;
        set
        {
            value ??= string.Empty;
            if (string.Equals(value, _aiProviderName, StringComparison.Ordinal)) return;
            _aiProviderName = value;
            OnPropertyChanged();
        }
    }

    private readonly object _credentialLock = new();
    string _aiApiKey = string.Empty;
    string? _storedAiApiKey = string.Empty;
    bool _isAiApiKeyUnavailable;

    [JsonIgnore]
    public bool IsAiApiKeyUnavailable
    {
        get
        {
            lock (_credentialLock)
            {
                return _isAiApiKeyUnavailable;
            }
        }
        private set
        {
            lock (_credentialLock)
            {
                _isAiApiKeyUnavailable = value;
            }
        }
    }

    [JsonIgnore]
    public string AiApiKey
    {
        get
        {
            lock (_credentialLock)
            {
                return _aiApiKey;
            }
        }
        set
        {
            value ??= string.Empty;
            bool unavailableCleared;
            lock (_credentialLock)
            {
                if (string.Equals(value, _aiApiKey, StringComparison.Ordinal)) return;
                _aiApiKey = value;
                _storedAiApiKey = null;
                unavailableCleared = _isAiApiKeyUnavailable;
                _isAiApiKeyUnavailable = false;
            }
            if (unavailableCleared)
            {
                OnPropertyChanged(nameof(IsAiApiKeyUnavailable));
            }
            OnPropertyChanged();
        }
    }

    // Preserve the JSON name for existing configurations, while keeping credentials
    // decrypted only in memory. Cache unreadable ciphertext so other setting changes
    // cannot erase a key belonging to another Windows account.
    [JsonInclude]
    [JsonPropertyName("aiApiKey")]
    internal string StoredAiApiKey
    {
        get
        {
            lock (_credentialLock)
            {
                return _storedAiApiKey ??= CredentialProtection.Protect(_aiApiKey);
            }
        }
        set
        {
            value ??= string.Empty;
            lock (_credentialLock)
            {
                if (CredentialProtection.IsProtected(value))
                {
                    _storedAiApiKey = value;
                    var isDecrypted = CredentialProtection.TryUnprotect(value, out var apiKey);
                    _aiApiKey = isDecrypted ? apiKey : string.Empty;
                    _isAiApiKeyUnavailable = !isDecrypted;
                    return;
                }

                _aiApiKey = value;
                _storedAiApiKey = value.Length == 0 ? string.Empty : null;
                _isAiApiKeyUnavailable = false;
                RequiresCredentialMigration = value.Length != 0;
            }
        }
    }

    [JsonIgnore]
    internal bool RequiresCredentialMigration { get; private set; }

    string _aiApiUrl = "https://api.openai.com/v1";

    [JsonPropertyName("aiApiUrl")]
    public string AiApiUrl
    {
        get => _aiApiUrl;
        set
        {
            value ??= string.Empty;
            if (string.Equals(value, _aiApiUrl, StringComparison.Ordinal)) return;
            _aiApiUrl = value;
            ApprovedHttpEndpoint = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AiHttpConfirmationRequired));
        }
    }

    [JsonInclude, JsonPropertyName("approvedHttpEndpoint"), JsonPropertyOrder(20)]
    internal string? ApprovedHttpEndpoint { get; private set; }

    [JsonIgnore]
    public bool AiHttpConfirmationRequired => AiEndpoint.NeedsConsent(AiApiUrl, ApprovedHttpEndpoint);

    internal bool ConfirmHttpEndpoint(Uri shown)
    {
        if (!AiEndpoint.IsRemoteHttp(shown) || shown.AbsoluteUri != AiEndpoint.NormalizeBaseApiUri(AiApiUrl).AbsoluteUri)
            return false;
        ApprovedHttpEndpoint = shown.AbsoluteUri;
        OnPropertyChanged(nameof(AiHttpConfirmationRequired));
        return true;
    }

    string _aiModel = string.Empty;

    [JsonPropertyName("aiModel")]
    public string AiModel
    {
        get => _aiModel;
        set
        {
            value ??= string.Empty;
            if (string.Equals(value, _aiModel, StringComparison.Ordinal)) return;
            _aiModel = value;
            OnPropertyChanged();
        }
    }

    bool _shareAiRepliesWithClassIslandNotifications;

    [JsonPropertyName("shareAiRepliesWithClassIslandNotifications")]
    public bool ShareAiRepliesWithClassIslandNotifications
    {
        get => _shareAiRepliesWithClassIslandNotifications;
        set
        {
            if (value == _shareAiRepliesWithClassIslandNotifications) return;
            _shareAiRepliesWithClassIslandNotifications = value;
            OnPropertyChanged();
        }
    }

    bool _enableVoiceWakeAi;

    [JsonPropertyName("enableVoiceWakeAi")]
    public bool EnableVoiceWakeAi
    {
        get => _enableVoiceWakeAi;
        set
        {
            if (value == _enableVoiceWakeAi) return;
            _enableVoiceWakeAi = value;
            OnPropertyChanged();
        }
    }

    string _aiWakeWord = "你好ci";

    [JsonPropertyName("aiWakeWord")]
    public string AiWakeWord
    {
        get => _aiWakeWord;
        set
        {
            value = string.IsNullOrWhiteSpace(value) ? "你好ci" : value.Trim();
            if (string.Equals(value, _aiWakeWord, StringComparison.Ordinal)) return;
            _aiWakeWord = value;
            OnPropertyChanged();
        }
    }

    string _lastVoskWorkerAutoUpdateAttemptMd5 = string.Empty;

    [JsonPropertyName("lastVoskWorkerAutoUpdateAttemptMd5")]
    public string LastVoskWorkerAutoUpdateAttemptMd5
    {
        get => _lastVoskWorkerAutoUpdateAttemptMd5;
        set
        {
            value = value?.Trim() ?? string.Empty;
            if (string.Equals(value, _lastVoskWorkerAutoUpdateAttemptMd5, StringComparison.OrdinalIgnoreCase)) return;
            _lastVoskWorkerAutoUpdateAttemptMd5 = value;
            OnPropertyChanged();
        }
    }

    double _aiWakeWordConfidenceThreshold = 0.2;

    [JsonPropertyName("aiWakeWordConfidenceThreshold")]
    public double AiWakeWordConfidenceThreshold
    {
        get => _aiWakeWordConfidenceThreshold;
        set
        {
            if (!double.IsFinite(value))
            {
                value = 0.2;
            }

            value = Math.Round(Math.Clamp(value, 0.1, 0.9), 2);
            if (Math.Abs(value - _aiWakeWordConfidenceThreshold) < 0.0001) return;
            _aiWakeWordConfidenceThreshold = value;
            OnPropertyChanged();
        }
    }

    bool _enableAiWakeTone = true;

    [JsonPropertyName("enableAiWakeTone")]
    public bool EnableAiWakeTone
    {
        get => _enableAiWakeTone;
        set
        {
            if (value == _enableAiWakeTone) return;
            _enableAiWakeTone = value;
            OnPropertyChanged();
        }
    }

    // ========== 公告相关 ==========
    /*string _lastAcceptedAnnouncement = string.Empty;

    [JsonPropertyName("lastAcceptedAnnouncement")]
    public string LastAcceptedAnnouncement
    {
        get => _lastAcceptedAnnouncement;
        set
        {
            if (value == _lastAcceptedAnnouncement) return;
            _lastAcceptedAnnouncement = value;
            OnPropertyChanged();
        }
    }*/



    bool _showFloatingWindow = true;

    [JsonPropertyName("showFloatingWindow")]
    public bool ShowFloatingWindow
    {
        get => _showFloatingWindow;
        set
        {
            if (value == _showFloatingWindow) return;
            _showFloatingWindow = value;
            OnPropertyChanged();
        }
    }

    bool _floatingWindowHorizontal;

    [JsonPropertyName("floatingWindowHorizontal")]
    public bool FloatingWindowHorizontal
    {
        get => _floatingWindowHorizontal;
        set
        {
            if (value == _floatingWindowHorizontal) return;
            _floatingWindowHorizontal = value;
            OnPropertyChanged();
        }
    }

    List<string> _floatingWindowButtonOrder = new();

    [JsonPropertyName("floatingWindowButtonOrder")]
    public List<string> FloatingWindowButtonOrder
    {
        get => _floatingWindowButtonOrder;
        set => _floatingWindowButtonOrder = value ?? new();
    }

    List<List<string>> _floatingWindowButtonRows = new();

    [JsonPropertyName("floatingWindowButtonRows")]
    public List<List<string>> FloatingWindowButtonRows
    {
        get => _floatingWindowButtonRows;
        set
        {
            _floatingWindowButtonRows = value ?? [];
            for (var i = 0; i < _floatingWindowButtonRows.Count; i++) _floatingWindowButtonRows[i] ??= [];
        }
    }


    double _floatingWindowScale = 1.0;

    [JsonPropertyName("floatingWindowScale")]
    public double FloatingWindowScale
    {
        get => _floatingWindowScale;
        set
        {
            var clamped = Math.Clamp(double.IsFinite(value) ? value : 1.0, 0.5, 2.0);
            if (Math.Abs(clamped - _floatingWindowScale) < 0.0001) return;
            _floatingWindowScale = clamped;
            OnPropertyChanged();
        }
    }

    int _floatingWindowTextSize = 12;

    [JsonPropertyName("floatingWindowTextSize")]
    public int FloatingWindowTextSize
    {
        get => _floatingWindowTextSize;
        set
        {
            var clamped = Math.Clamp(value, 8, 30);
            if (clamped == _floatingWindowTextSize) return;
            _floatingWindowTextSize = clamped;
            OnPropertyChanged();
        }
    }

    int _floatingWindowIconSize = 22;

    [JsonPropertyName("floatingWindowIconSize")]
    public int FloatingWindowIconSize
    {
        get => _floatingWindowIconSize;
        set
        {
            var clamped = Math.Clamp(value, 15, 50);
            if (clamped == _floatingWindowIconSize) return;
            _floatingWindowIconSize = clamped;
            OnPropertyChanged();
        }
    }

    int _floatingWindowOpacity = 80;

    [JsonPropertyName("floatingWindowOpacity")]
    public int FloatingWindowOpacity
    {
        get => _floatingWindowOpacity;
        set
        {
            var clamped = Math.Clamp(value, 10, 100);
            if (clamped == _floatingWindowOpacity) return;
            _floatingWindowOpacity = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FloatingWindowTransparency));
        }
    }

    /// <summary>
    /// 悬浮窗透明度百分比，与 <see cref="FloatingWindowOpacity"/> 互为反值：
    /// 0 表示完全不透明，90 表示最透明。设置界面绑定此属性，渲染仍使用不透明度。
    /// </summary>
    [JsonIgnore]
    public int FloatingWindowTransparency
    {
        get => 100 - _floatingWindowOpacity;
        set => FloatingWindowOpacity = 100 - value;
    }


    bool _floatingWindowShadowEnabled = true;

    [JsonPropertyName("floatingWindowShadowEnabled")]
    public bool FloatingWindowShadowEnabled
    {
        get => _floatingWindowShadowEnabled;
        set
        {
            if (value == _floatingWindowShadowEnabled) return;
            _floatingWindowShadowEnabled = value;
            OnPropertyChanged();
        }
    }

    int _floatingWindowTheme = 0;

    [JsonPropertyName("floatingWindowTheme")]
    public int FloatingWindowTheme
    {
        get => _floatingWindowTheme;
        set
        {
            var normalized = value is 1 or 2 or 3 ? value : 0;
            if (normalized == _floatingWindowTheme) return;
            _floatingWindowTheme = normalized;
            OnPropertyChanged();
        }
    }

    int _floatingWindowPositionX = 100;

    [JsonPropertyName("floatingWindowPositionX")]
    public int FloatingWindowPositionX
    {
        get => _floatingWindowPositionX;
        set
        {
            if (value == _floatingWindowPositionX) return;
            _floatingWindowPositionX = value;
            OnPropertyChanged();
        }
    }

    int _floatingWindowPositionY = 100;

    [JsonPropertyName("floatingWindowPositionY")]
    public int FloatingWindowPositionY
    {
        get => _floatingWindowPositionY;
        set
        {
            if (value == _floatingWindowPositionY) return;
            _floatingWindowPositionY = value;
            OnPropertyChanged();
        }
    }

    [JsonPropertyName("actionFlowExecutionConfirmationPositionX")]
    public int? ActionFlowExecutionConfirmationPositionX { get; set; }

    [JsonPropertyName("actionFlowExecutionConfirmationPositionY")]
    public int? ActionFlowExecutionConfirmationPositionY { get; set; }

    [JsonPropertyName("actionFlowExecutionDelayPositionX")]
    public int? ActionFlowExecutionDelayPositionX { get; set; }

    [JsonPropertyName("actionFlowExecutionDelayPositionY")]
    public int? ActionFlowExecutionDelayPositionY { get; set; }

    int _floatingWindowLayer = 1;

    [JsonPropertyName("floatingWindowLayer")]
    public int FloatingWindowLayer
    {
        get => _floatingWindowLayer;
        set
        {
            var normalized = value is 0 or 1 ? value : 1;
            if (normalized == _floatingWindowLayer) return;
            _floatingWindowLayer = normalized;
            OnPropertyChanged();
        }
    }

    int _floatingWindowLayerRecheckMode = 1;

    [JsonPropertyName("floatingWindowLayerRecheckMode")]
    public int FloatingWindowLayerRecheckMode
    {
        get => _floatingWindowLayerRecheckMode;
        set
        {
            var normalized = Math.Clamp(value, 0, 3);
            if (normalized == _floatingWindowLayerRecheckMode) return;
            _floatingWindowLayerRecheckMode = normalized;
            OnPropertyChanged();
        }
    }

    string _currentFloatingWindowProfile = "Default";

    [JsonPropertyName("currentFloatingWindowProfile")]
    public string CurrentFloatingWindowProfile
    {
        get => _currentFloatingWindowProfile;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) value = "Default";
            if (string.Equals(value, _currentFloatingWindowProfile, StringComparison.Ordinal)) return;
            _currentFloatingWindowProfile = value;
            OnPropertyChanged();
        }
    }

    bool _floatingWindowRulesetEnabled = false;

    [JsonPropertyName("floatingWindowRulesetEnabled")]
    public bool FloatingWindowRulesetEnabled
    {
        get => _floatingWindowRulesetEnabled;
        set
        {
            if (value == _floatingWindowRulesetEnabled) return;
            _floatingWindowRulesetEnabled = value;
            OnPropertyChanged();
        }
    }

    bool _floatingWindowDragHandleAlwaysVisible = false;

    [JsonPropertyName("floatingWindowDragHandleAlwaysVisible")]
    public bool FloatingWindowDragHandleAlwaysVisible
    {
        get => _floatingWindowDragHandleAlwaysVisible;
        set
        {
            if (value == _floatingWindowDragHandleAlwaysVisible) return;
            _floatingWindowDragHandleAlwaysVisible = value;
            OnPropertyChanged();
        }
    }

    Ruleset _floatingWindowRuleset = new();

    [JsonPropertyName("floatingWindowRuleset")]
    public Ruleset FloatingWindowRuleset
    {
        get => _floatingWindowRuleset;
        set => _floatingWindowRuleset = value ?? new();
    }

    Dictionary<string, ButtonRulesetConfig> _floatingWindowButtonRulesets = new();

    [JsonPropertyName("floatingWindowButtonRulesets")]
    public Dictionary<string, ButtonRulesetConfig> FloatingWindowButtonRulesets
    {
        get => _floatingWindowButtonRulesets;
        set
        {
            _floatingWindowButtonRulesets = value ?? new();
            foreach (var id in _floatingWindowButtonRulesets.Keys) _floatingWindowButtonRulesets[id] ??= new();
        }
    }

    List<RowRulesetConfig> _floatingWindowRowRulesets = new();

    [JsonPropertyName("floatingWindowRowRulesets")]
    public List<RowRulesetConfig> FloatingWindowRowRulesets
    {
        get => _floatingWindowRowRulesets;
        set
        {
            _floatingWindowRowRulesets = value ?? [];
            for (var i = 0; i < _floatingWindowRowRulesets.Count; i++) _floatingWindowRowRulesets[i] ??= new();
        }
    }

        // 行动功能启用状态（Key: 行动ID, Value: 是否启用）
    Dictionary<string, bool> _enabledActions = new();

    [JsonPropertyName("enabledActions")]
    public Dictionary<string, bool> EnabledActions
    {
        get => _enabledActions;
        set => _enabledActions = value ?? new();
    }

    // 触发器功能启用状态
    Dictionary<string, bool> _enabledTriggers = new();

    [JsonPropertyName("enabledTriggers")]
    public Dictionary<string, bool> EnabledTriggers
    {
        get => _enabledTriggers;
        set => _enabledTriggers = value ?? new();
    }

    // 组件功能启用状态
    Dictionary<string, bool> _enabledComponents = new();

    [JsonPropertyName("enabledComponents")]
    public Dictionary<string, bool> EnabledComponents
    {
        get => _enabledComponents;
        set => _enabledComponents = value ?? new();
    }

    // 规则功能启用状态
    Dictionary<string, bool> _enabledRules = new();

    [JsonPropertyName("enabledRules")]
    public Dictionary<string, bool> EnabledRules
    {
        get => _enabledRules;
        set => _enabledRules = value ?? new();
    }

    // 添加辅助方法检查功能是否启用
    public bool IsActionEnabled(string actionId) =>
        !EnabledActions.TryGetValue(actionId, out var enabled) || enabled;

    public bool IsTriggerEnabled(string triggerId) =>
        !EnabledTriggers.TryGetValue(triggerId, out var enabled) || enabled;

    public bool IsComponentEnabled(string componentId) =>
        !EnabledComponents.TryGetValue(componentId, out var enabled) || enabled;

    public bool IsRuleEnabled(string ruleId) =>
        !EnabledRules.TryGetValue(ruleId, out var enabled) || enabled;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    /*
    private int _floatingWindowAppearanceStyle = 1;

    [JsonPropertyName("floatingWindowAppearanceStyle")]
    public int FloatingWindowAppearanceStyle
    {
        get => _floatingWindowAppearanceStyle;
        set
        {
            var normalized = GlassStyle.Normalize(value, allowEdge: true);
            if (normalized == _floatingWindowAppearanceStyle) return;
            _floatingWindowAppearanceStyle = normalized;
            OnPropertyChanged();
        }
    }

    private LiquidGlassSettings _floatingWindowLiquidGlass = CreateFloatingWindowLiquidGlassDefaults();

    [JsonPropertyName("floatingWindowLiquidGlass")]
    public LiquidGlassSettings FloatingWindowLiquidGlass
    {
        get => _floatingWindowLiquidGlass;
        set
        {
            value ??= CreateFloatingWindowLiquidGlassDefaults();
            if (ReferenceEquals(value, _floatingWindowLiquidGlass)) return;
            _floatingWindowLiquidGlass.PropertyChanged -= OnFloatingWindowLiquidGlassSettingsPropertyChanged;
            _floatingWindowLiquidGlass = value;
            _floatingWindowLiquidGlass.PropertyChanged += OnFloatingWindowLiquidGlassSettingsPropertyChanged;
            OnPropertyChanged();
        }
    }

    private double _floatingWindowGlassButtonScaleDip = 3.5;

    [JsonPropertyName("floatingWindowGlassButtonScaleDip")]
    public double FloatingWindowGlassButtonScaleDip
    {
        get => _floatingWindowGlassButtonScaleDip;
        set
        {
            var clamped = Math.Clamp(double.IsFinite(value) ? value : 3.5, 0, 12);
            if (Math.Abs(clamped - _floatingWindowGlassButtonScaleDip) < 0.0001) return;
            _floatingWindowGlassButtonScaleDip = clamped;
            OnPropertyChanged();
        }
    }

    private void OnLiquidGlassSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        OnPropertyChanged(nameof(AiConversationLiquidGlass));

    private void OnApprovalButtonGlassSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        OnPropertyChanged(nameof(AiConversationApprovalButtonGlass));

    private void OnFloatingWindowLiquidGlassSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        OnPropertyChanged(nameof(FloatingWindowLiquidGlass));

    private static LiquidGlassSettings CreateFloatingWindowLiquidGlassDefaults() =>
        new() { CornerRadius = 34, BlurRadius = 3.5 };
    */
}
