using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SystemTools.Helpers;
using ClassIsland.Core.Abstractions.Services.Management;
using ClassIsland.Shared.Enums;
using ClassIsland.Shared.Models.Management;

namespace SystemTools.Services;

public sealed record ActionSecurityDecision(
    bool IsBlocked,
    string? BlockReason,
    AuthorizeLevel RequiredAuthorizeLevel,
    bool RequiresHostAuthorization);

/// <summary>
/// 集中管理 AI 行动执行、档案修改、应用设置（2B 白名单）与本地直达路由的安全策略。
/// </summary>
public static class AiActionSecurityPolicy
{
    public const string AppSettingsActionId = "classisland.settings";
    public const string ToggleWorkflowActionId = "SystemTools.ToggleWorkflow";
    public const string LoadTemporaryClassPlanActionId = "SystemTools.LoadTemporaryClassPlan";
    public const string AppQuitActionId = "classisland.app.quit";
    public const string AppRestartActionId = "classisland.app.restart";

    private static readonly HashSet<string> HighRiskActionIds = new(StringComparer.Ordinal)
    {
        "classisland.os.run",
        "SystemTools.Delete",
        "SystemTools.Move",
        "SystemTools.Copy",
        "SystemTools.KillProcess",
        "SystemTools.DisableDevice",
        "SystemTools.EnableDevice",
        "SystemTools.DisableMouse",
        "SystemTools.SimulateKeyCombination",
        "SystemTools.SimulateKeyboard",
        "SystemTools.SimulateMouse",
        "SystemTools.ClickSimulation",
        "SystemTools.TypeContent",
        "SystemTools.AltF4",
        "SystemTools.WindowOperation",
        "SystemTools.EnterKey",
        "SystemTools.RestartAsAdmin",
        "SystemTools.Shutdown",
        "SystemTools.AdvancedShutdown",
        "SystemTools.ImmediateShutdown",
        "SystemTools.ImmediateRestart",
        "SystemTools.Sleep",
        "SystemTools.LockScreen",
        "SystemTools.CameraCapture",
        "SystemTools.ScreenShot",
        "SystemTools.TriggerCustomTrigger"
    };

    private static readonly HashSet<string> LowRiskActionIds = new(StringComparer.Ordinal)
    {
        "classisland.showNotification",
        "classisland.notification.weather",
        "SystemTools.ShowToast",
        "SystemTools.ClearAllNotifications",
        "SystemTools.SetVolume",
        "SystemTools.AdjustScreenBrightness",
        "SystemTools.FullscreenClock",
        "SystemTools.ShowDesktop",
        "SystemTools.CloneDisplay",
        "SystemTools.ExtendDisplay",
        "SystemTools.InternalDisplay",
        "SystemTools.ExternalDisplay",
        "SystemTools.CancelShutdown",
        "SystemTools.EnableMouse",
        "SystemTools.WakeUpVoiceConversationAi",
        "SystemTools.ShowAiChatDialog",
        "SystemTools.OpenAppSettings",
        "SystemTools.OpenProfileEditor",
        "SystemTools.OpenClassSwapWindow"
    };

    private static readonly HashSet<string> DirectLocalRouteAllowedActionIds = new(StringComparer.Ordinal)
    {
        "SystemTools.ShowDesktop",
        "SystemTools.FullscreenClock",
        "SystemTools.ClearAllNotifications",
        "SystemTools.ShowAiChatDialog",
        "SystemTools.WakeUpVoiceConversationAi",
        "SystemTools.EnableMouse"
    };

    // 2B 扩展白名单：除官方 [SettingsInfo] 14 项外额外开放的日常外观、提醒与显示/自动隐藏设置。
    internal static readonly IReadOnlyDictionary<string, string> ExtraAllowedAppSettingDisplayNames =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // 外观与主界面独立覆盖
            ["MainWindowTheme"] = "主界面独立主题",
            ["IsMainWindowThemeOverrideEnabled"] = "启用主界面独立主题覆盖",
            ["MainWindowColorSource"] = "主界面独立主题色来源",
            ["IsMainWindowColorSourceOverrideEnabled"] = "启用主界面独立主题色覆盖",
            ["ColorSource"] = "主题色来源",
            ["SecondaryColor"] = "辅助强调色",
            ["IsCustomBackgroundColorEnabled"] = "启用自定义背景颜色",
            ["BackgroundColor"] = "自定义背景颜色",
            ["IsCustomForegroundColorEnabled"] = "启用自定义前景文字颜色",
            ["CustomForegroundColor"] = "自定义前景文字颜色",
            ["IsMainWindowBackgroundMaterialEnabled"] = "启用主界面背景材质",
            ["MainWindowBackgroundMaterialType"] = "主界面背景材质类型",
            ["MainWindowFont"] = "主界面字体",
            ["MainWindowBodyFontSize"] = "主界面正文字号",
            ["MainWindowLargeFontSize"] = "主界面大号字号",
            ["MainWindowSecondaryFontSize"] = "主界面次要字号",
            ["MainWindowEmphasizedFontSize"] = "主界面强调字号",
            ["RadiusY"] = "纵向圆角半径",
            ["AnimationLevel"] = "界面动画级别",

            // 提醒与语音
            ["IsNotificationEnabled"] = "启用提醒",
            ["IsSpeechEnabled"] = "启用语音播报",
            ["SpeechVolume"] = "语音播报音量",
            ["IsNotificationSoundEnabled"] = "启用提醒音效",
            ["NotificationSoundVolume"] = "提醒音效音量",
            ["IsNotificationEffectEnabled"] = "启用提醒特效",
            ["IsNotificationTopmostEnabled"] = "提醒置顶显示",

            // 显示与自动隐藏
            ["HideOnClass"] = "上课时自动隐藏主界面",
            ["HideOnFullscreen"] = "全屏时自动隐藏主界面",
            ["HideOnMaxWindow"] = "窗口最大化时自动隐藏主界面",
            ["HideMode"] = "主界面自动隐藏模式",
            ["ShowDate"] = "显示日期",
            ["IsCountdownEnabled"] = "启用倒计时显示",
            ["ShowCurrentLessonOnlyOnClass"] = "上课时仅显示当前课程",
            ["IsMouseInFadingEnabled"] = "鼠标移入主界面时淡出",
            ["WindowDockingMonitorIndex"] = "窗口停靠显示器序号"
        };

    // 纵深防御黑名单：即使未来某个属性意外标注了 [SettingsInfo]，也严禁经由 AI 修改。
    private static readonly HashSet<string> BlockedAppSettingNames = new(StringComparer.Ordinal)
    {
        "IsDebugOptionsEnabled",
        "IsDebugEnabled",
        "IsMainWindowDebugEnabled",
        "IsDebugConsoleEnabled",
        "DebugTimeSpeed",
        "DebugTimeOffsetSeconds",
        "DebugSubChannelOverride",
        "DebugPublicKeyOverride",
        "DebugPhainonRootUrlOverride",
        "DebugGitHubAuthKey",
        "SelectedProfile",
        "TrustedProfileIds",
        "IsAutomationEnabled",
        "CurrentAutomationConfig",
        "SettingsOverlays",
        "IgnoreSslForPluginMirrors",
        "PluginIndexes",
        "OfficialIndexMirrors",
        "OfficialSelectedMirror",
        "NoTLSWeatherRequests",
        "UpdateMode",
        "AutoInstallUpdateNextStartup",
        "UpdateArtifactHash",
        "SelectedUpdateChannelV2",
        "SelectedUpdateChannelV3",
        "SelectedUpdateMirrorV2",
        "AutoDisableCorruptPlugins",
        "NotificationSpeechCustomSmgTokenSource",
        "GptSoVitsSpeechSettings",
        "SplashCustomText",
        "SplashCustomLogoSource",
        "IsWindowCaptureBlockingEnabled",
        "IsScreenRecordingModeEnabled"
    };

    public static bool IsDirectLocalRouteAllowed(string actionId) =>
        !string.IsNullOrWhiteSpace(actionId) &&
        DirectLocalRouteAllowedActionIds.Contains(actionId.Trim());

    public static bool IsAllowedAppSettingProperty(string propertyName, bool hasSettingsInfoAttribute) =>
        !string.IsNullOrWhiteSpace(propertyName) &&
        !BlockedAppSettingNames.Contains(propertyName) &&
        (hasSettingsInfoAttribute || ExtraAllowedAppSettingDisplayNames.ContainsKey(propertyName));

    public static string? GetFallbackAppSettingDisplayName(string propertyName) =>
        ExtraAllowedAppSettingDisplayNames.TryGetValue(propertyName, out var displayName)
            ? displayName
            : null;

    public static bool HasAnyCredentialConfigured(ManagementCredentialConfig? config) =>
        config is not null &&
        (!string.IsNullOrWhiteSpace(config.AdminCredential) ||
         !string.IsNullOrWhiteSpace(config.UserCredential));

    public static ActionSecurityDecision EvaluateAction(
        string actionId,
        bool isManagementEnabled,
        ManagementPolicy policy,
        ManagementCredentialConfig credentialConfig)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(credentialConfig);

        var id = actionId?.Trim() ?? string.Empty;
        AuthorizeLevel level;

        switch (id)
        {
            case AppSettingsActionId:
                if (policy.DisableSettingsEditing)
                {
                    return Blocked("ClassIsland 管理策略已禁止编辑应用设置，AI 无法执行该行动。");
                }
                level = credentialConfig.EditSettingsAuthorizeLevel;
                break;

            case ToggleWorkflowActionId:
                if (policy.DisableSettingsEditing)
                {
                    return Blocked("ClassIsland 管理策略已禁止编辑设置与自动化，AI 无法开关工作流。");
                }
                level = credentialConfig.EditSettingsAuthorizeLevel;
                break;

            case LoadTemporaryClassPlanActionId:
                if (isManagementEnabled)
                {
                    return Blocked("当前处于集控模式，为避免绕过集控策略，AI 不允许加载临时课表。");
                }
                if (policy.DisableProfileEditing || policy.DisableProfileClassPlanEditing)
                {
                    return Blocked("ClassIsland 管理策略已禁止编辑课表，AI 无法加载临时课表。");
                }
                level = credentialConfig.ChangeLessonsAuthorizeLevel;
                break;

            case AppQuitActionId:
            case AppRestartActionId:
                level = credentialConfig.ExitApplicationAuthorizeLevel;
                break;

            default:
                if (HighRiskActionIds.Contains(id))
                {
                    if (policy.DisableSettingsEditing)
                    {
                        return Blocked($"当前处于受限集控策略下，已禁止通过 AI 执行高危系统行动（{id}）。");
                    }
                    // The host falls back to a user credential for an absent administrator.
                    // Only an unmanaged, unrestricted, entirely credential-free PC may
                    // use the detailed confirmation alone for immediate actions.
                    if (string.IsNullOrWhiteSpace(credentialConfig.AdminCredential) &&
                        (HasAnyCredentialConfigured(credentialConfig) || isManagementEnabled ||
                         HasManagementRestrictions(policy)))
                        return Blocked($"行动 {id} 需要管理员身份验证，当前未配置管理员凭据。");
                    level = AuthorizeLevel.Admin;
                }
                else if (LowRiskActionIds.Contains(id))
                {
                    level = AuthorizeLevel.None;
                }
                else
                {
                    if (policy.DisableSettingsEditing)
                    {
                        return Blocked($"当前处于受限集控策略下，已禁止通过 AI 执行该自动化行动（{id}）。");
                    }
                    level = credentialConfig.EditSettingsAuthorizeLevel;
                }
                break;
        }

        var requiresHostAuth = level != AuthorizeLevel.None && HasAnyCredentialConfigured(credentialConfig);
        return new ActionSecurityDecision(false, null, level, requiresHostAuth);
    }

    public static ActionSecurityDecision EvaluateBatch(
        IEnumerable<string> actionIds,
        bool isManagementEnabled,
        ManagementPolicy policy,
        ManagementCredentialConfig credentialConfig)
    {
        ArgumentNullException.ThrowIfNull(actionIds);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(credentialConfig);

        var maxLevel = AuthorizeLevel.None;
        foreach (var actionId in actionIds)
        {
            var decision = EvaluateAction(actionId, isManagementEnabled, policy, credentialConfig);
            if (decision.IsBlocked)
            {
                return decision;
            }

            if ((int)decision.RequiredAuthorizeLevel > (int)maxLevel)
            {
                maxLevel = decision.RequiredAuthorizeLevel;
            }
        }

        var requiresHostAuth = maxLevel != AuthorizeLevel.None && HasAnyCredentialConfigured(credentialConfig);
        return new ActionSecurityDecision(false, null, maxLevel, requiresHostAuth);
    }

    public static ActionSecurityDecision EvaluateProfilePatch(
        bool isManagementEnabled,
        ManagementPolicy policy,
        ManagementCredentialConfig credentialConfig)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(credentialConfig);

        if (isManagementEnabled)
        {
            return Blocked("当前是集控档案。为避免绕过集控策略，AI 不允许写入该档案。");
        }

        if (policy.DisableProfileEditing)
        {
            return Blocked("ClassIsland 管理策略已禁止档案编辑。");
        }

        var level = credentialConfig.EditProfileAuthorizeLevel;
        var requiresHostAuth = level != AuthorizeLevel.None && HasAnyCredentialConfigured(credentialConfig);
        return new ActionSecurityDecision(false, null, level, requiresHostAuth);
    }

    public static string GetAuthorizeLevelDisplayName(AuthorizeLevel level) => level switch
    {
        AuthorizeLevel.Admin => "管理员",
        AuthorizeLevel.User => "用户",
        _ => string.Empty
    };

    private static bool HasManagementRestrictions(ManagementPolicy policy) =>
        policy.DisableSettingsEditing || policy.DisableProfileEditing || policy.DisableProfileClassPlanEditing ||
        policy.DisableProfileTimeLayoutEditing || policy.DisableProfileSubjectsEditing || policy.DisableDebugMenu ||
        policy.DisableSplashCustomize || policy.DisableEasterEggs || !policy.AllowExitManagement;

    public static Task<bool> AuthorizeOnUiThreadAsync(
        IManagementService managementService,
        AuthorizeLevel level,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(managementService);
        cancellationToken.ThrowIfCancellationRequested();
        if (level == AuthorizeLevel.None) return Task.FromResult(true);

        return AiUiOperation.RunAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            var config = managementService.CredentialConfig;
            if (!HasAnyCredentialConfigured(config) ||
                (level == AuthorizeLevel.Admin && string.IsNullOrWhiteSpace(config.AdminCredential)))
                return Task.FromResult(false);
            return managementService.AuthorizeByLevel(level);
        }, cancellationToken);
    }

    // Only compare credentials in memory. Never include their values in previews,
    // exceptions, model messages or diagnostic records.
    internal sealed class Approval(string? admin, string? user, bool managed, ActionSecurityDecision decision)
    {
        internal ActionSecurityDecision Decision { get; } = decision;
        internal static Approval Capture(ManagementCredentialConfig config, bool managed,
            ActionSecurityDecision decision) => new(config.AdminCredential, config.UserCredential, managed, decision);

        internal bool IsCurrent(ManagementCredentialConfig config, bool isManaged, ActionSecurityDecision current) =>
            !current.IsBlocked && current == Decision && managed == isManaged &&
            admin == config.AdminCredential && user == config.UserCredential;
    }

    private static ActionSecurityDecision Blocked(string reason) =>
        new(true, reason, AuthorizeLevel.None, false);
}
