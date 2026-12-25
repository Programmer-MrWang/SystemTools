using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Services.Management;
using ClassIsland.Shared;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SystemTools.Services;

namespace SystemTools.Shared;

public sealed record FaceCredentialCleanupResult(
    bool Changed,
    int RemovedProviderCount,
    bool ClearedSoleUserCredential,
    bool ClearedSoleAdminCredential)
{
    public static FaceCredentialCleanupResult None { get; } = new(false, 0, false, false);

    public bool ClearedAnySoleCredential => ClearedSoleUserCredential || ClearedSoleAdminCredential;

    public FaceCredentialCleanupResult Combine(FaceCredentialCleanupResult other) => new(
        Changed || other.Changed,
        RemovedProviderCount + other.RemovedProviderCount,
        ClearedSoleUserCredential || other.ClearedSoleUserCredential,
        ClearedSoleAdminCredential || other.ClearedSoleAdminCredential);
}

public static class FaceRecognitionCredentialCleanup
{
    public const string FaceRecognitionProviderId = "systemtools.authProviders.faceRecognition";
    public const string WindowsHelloProviderId = "systemtools.authProviders.windowsHello";

    public static FaceCredentialCleanupResult RemoveFaceRecognitionProviderFromManagementCredentials(
        ILogger? logger = null)
        => RemoveProviderFromManagementCredentials(
            FaceRecognitionProviderId,
            "人脸识别",
            onlyLegacyFaceTemplates: false,
            includeServerManagedFile: false,
            logger);

    public static FaceCredentialCleanupResult RemoveLegacyFaceRecognitionProvidersFromLocalCredentials(
        ILogger? logger = null,
        string? overrideLocalCredentialsPath = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideLocalCredentialsPath))
        {
            return SanitizeCredentialsFile(
                overrideLocalCredentialsPath,
                FaceRecognitionProviderId,
                "旧版人脸识别",
                onlyLegacyFaceTemplates: true,
                logger);
        }

        return RemoveProviderFromManagementCredentials(
            FaceRecognitionProviderId,
            "旧版人脸识别",
            onlyLegacyFaceTemplates: true,
            includeServerManagedFile: false,
            logger);
    }

    public static FaceCredentialCleanupResult RemoveWindowsHelloProviderFromManagementCredentials(
        ILogger? logger = null)
        => RemoveProviderFromManagementCredentials(
            WindowsHelloProviderId,
            "Windows Hello",
            onlyLegacyFaceTemplates: false,
            includeServerManagedFile: false,
            logger);

    public static bool HasFaceRecognitionCredentials(string? overrideLocalCredentialsPath = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideLocalCredentialsPath))
        {
            return FileHasProvider(overrideLocalCredentialsPath, FaceRecognitionProviderId);
        }

        try
        {
            var managementService = IAppHost.TryGetService<IManagementService>();
            if (managementService != null)
            {
                if (CredentialHasProvider(managementService.CredentialConfig.UserCredential, FaceRecognitionProviderId) ||
                    CredentialHasProvider(managementService.CredentialConfig.AdminCredential, FaceRecognitionProviderId))
                {
                    return true;
                }
            }
        }
        catch
        {
            // 忽略运行时服务查询异常，继续回退到文件检查。
        }

        var localPath = GetLocalCredentialsPath();
        return FileHasProvider(localPath, FaceRecognitionProviderId);
    }

    private static FaceCredentialCleanupResult RemoveProviderFromManagementCredentials(
        string providerId,
        string providerName,
        bool onlyLegacyFaceTemplates,
        bool includeServerManagedFile,
        ILogger? logger)
    {
        var result = FaceCredentialCleanupResult.None;
        var isServerManaged = IsServerManagementEnabled();

        try
        {
            var managementService = IAppHost.TryGetService<IManagementService>();
            if (managementService != null && (!managementService.IsManagementEnabled || includeServerManagedFile))
            {
                var userResult = TrySanitizeCredential(
                    managementService.CredentialConfig.UserCredential,
                    sanitized => managementService.CredentialConfig.UserCredential = sanitized,
                    providerId,
                    onlyLegacyFaceTemplates,
                    isAdminCredential: false);
                var adminResult = TrySanitizeCredential(
                    managementService.CredentialConfig.AdminCredential,
                    sanitized => managementService.CredentialConfig.AdminCredential = sanitized,
                    providerId,
                    onlyLegacyFaceTemplates,
                    isAdminCredential: true);
                result = result.Combine(userResult).Combine(adminResult);
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "[SystemTools]清理当前 {ProviderName} 认证配置失败", providerName);
        }

        var targetPaths = GetTargetCredentialPaths(includeServerManagedFile && !isServerManaged);
        foreach (var credentialsPath in targetPaths)
        {
            var fileResult = SanitizeCredentialsFile(
                credentialsPath,
                providerId,
                providerName,
                onlyLegacyFaceTemplates,
                logger);
            result = result.Combine(fileResult);
        }

        return result;
    }

    private static FaceCredentialCleanupResult SanitizeCredentialsFile(
        string credentialsPath,
        string providerId,
        string providerName,
        bool onlyLegacyFaceTemplates,
        ILogger? logger)
    {
        if (!File.Exists(credentialsPath))
        {
            return FaceCredentialCleanupResult.None;
        }

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(credentialsPath)) as JsonObject;
            if (root == null)
            {
                return FaceCredentialCleanupResult.None;
            }

            var userResult = TrySanitizeCredentialProperty(
                root,
                "UserCredential",
                providerId,
                onlyLegacyFaceTemplates,
                isAdminCredential: false);
            var adminResult = TrySanitizeCredentialProperty(
                root,
                "AdminCredential",
                providerId,
                onlyLegacyFaceTemplates,
                isAdminCredential: true);

            var combined = userResult.Combine(adminResult);
            if (!combined.Changed)
            {
                return FaceCredentialCleanupResult.None;
            }

            WriteJsonAtomically(credentialsPath, root.ToJsonString(new JsonSerializerOptions()));
            logger?.LogWarning(
                "[SystemTools]已移除 {Path} 中 {Count} 项依赖 {ProviderName} 验证器的认证项（清空唯一用户凭据={UserCleared}，清空唯一管理凭据={AdminCleared}）。",
                credentialsPath,
                combined.RemovedProviderCount,
                providerName,
                combined.ClearedSoleUserCredential,
                combined.ClearedSoleAdminCredential);
            return combined;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "[SystemTools]清理 {ProviderName} 验证配置失败：{Path}", providerName, credentialsPath);
            return FaceCredentialCleanupResult.None;
        }
    }

    private static void WriteJsonAtomically(string destinationPath, string content)
    {
        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{destinationPath}.tmp-{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(false));
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // 忽略临时文件清理异常。
            }
        }
    }

    private static bool IsServerManagementEnabled()
    {
        try
        {
            var managementService = IAppHost.TryGetService<IManagementService>();
            if (managementService != null)
            {
                return managementService.IsManagementEnabled;
            }
        }
        catch
        {
            // 启动早期宿主尚未完成 DI 构建时，直接读取本地 Management/Settings.json。
        }

        try
        {
            var settingsPath = Path.Combine(CommonDirectories.AppDataFolderPath, "Management", "Settings.json");
            if (!File.Exists(settingsPath))
            {
                return false;
            }

            var root = JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject;
            return root?["IsManagementEnabled"]?.GetValue<bool>() == true;
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<string> GetTargetCredentialPaths(bool includeServerManagedPath)
    {
        yield return GetLocalCredentialsPath();
        if (includeServerManagedPath)
        {
            yield return Path.Combine(CommonDirectories.AppDataFolderPath, "Management", "Credentials.json");
        }
    }

    private static string GetLocalCredentialsPath() =>
        Path.Combine(CommonDirectories.AppConfigPath, "Management", "Credentials.json");

    private static bool FileHasProvider(string path, string providerId)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root == null)
            {
                return false;
            }

            return CredentialHasProvider(root["UserCredential"]?.GetValue<string>(), providerId) ||
                   CredentialHasProvider(root["AdminCredential"]?.GetValue<string>(), providerId);
        }
        catch
        {
            return false;
        }
    }

    private static bool CredentialHasProvider(string? credentialString, string providerId)
    {
        if (string.IsNullOrWhiteSpace(credentialString))
        {
            return false;
        }

        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(credentialString));
            var root = JsonNode.Parse(json) as JsonObject;
            var items = root?["Items"] as JsonArray;
            if (items == null)
            {
                return false;
            }

            return items.OfType<JsonObject>().Any(item =>
                string.Equals(item["ProviderId"]?.GetValue<string>(), providerId, StringComparison.Ordinal));
        }
        catch
        {
            return false;
        }
    }

    private static FaceCredentialCleanupResult TrySanitizeCredential(
        string? credentialString,
        Action<string> apply,
        string providerId,
        bool onlyLegacyFaceTemplates,
        bool isAdminCredential)
    {
        if (string.IsNullOrWhiteSpace(credentialString))
        {
            return FaceCredentialCleanupResult.None;
        }

        var result = TryRemoveProvider(
            credentialString,
            providerId,
            onlyLegacyFaceTemplates,
            isAdminCredential,
            out var sanitized);
        if (!result.Changed || sanitized == credentialString)
        {
            return FaceCredentialCleanupResult.None;
        }

        apply(sanitized);
        return result;
    }

    private static FaceCredentialCleanupResult TrySanitizeCredentialProperty(
        JsonObject root,
        string propertyName,
        string providerId,
        bool onlyLegacyFaceTemplates,
        bool isAdminCredential)
    {
        var original = root[propertyName]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(original))
        {
            return FaceCredentialCleanupResult.None;
        }

        var result = TryRemoveProvider(
            original,
            providerId,
            onlyLegacyFaceTemplates,
            isAdminCredential,
            out var sanitized);
        if (!result.Changed || sanitized == original)
        {
            return FaceCredentialCleanupResult.None;
        }

        root[propertyName] = sanitized;
        return result;
    }

    private static FaceCredentialCleanupResult TryRemoveProvider(
        string credentialString,
        string providerId,
        bool onlyLegacyFaceTemplates,
        bool isAdminCredential,
        out string sanitized)
    {
        sanitized = credentialString;

        try
        {
            var credentialJson = Encoding.UTF8.GetString(Convert.FromBase64String(credentialString));
            var credentialRoot = JsonNode.Parse(credentialJson) as JsonObject;
            var items = credentialRoot?["Items"] as JsonArray;
            if (credentialRoot == null || items == null)
            {
                return FaceCredentialCleanupResult.None;
            }

            var keptItems = new List<JsonObject>(items.Count);
            var removedCount = 0;

            foreach (var node in items)
            {
                if (node is not JsonObject item)
                {
                    continue;
                }

                var isTargetProvider = string.Equals(
                    item["ProviderId"]?.GetValue<string>(),
                    providerId,
                    StringComparison.Ordinal);

                var shouldRemove = isTargetProvider && (!onlyLegacyFaceTemplates || IsLegacyFaceCredentialItem(item));
                if (shouldRemove)
                {
                    removedCount++;
                    continue;
                }

                keptItems.Add((JsonObject)item.DeepClone());
            }

            if (removedCount == 0)
            {
                return FaceCredentialCleanupResult.None;
            }

            if (keptItems.Count == 0)
            {
                sanitized = string.Empty;
                return new FaceCredentialCleanupResult(
                    Changed: true,
                    RemovedProviderCount: removedCount,
                    ClearedSoleUserCredential: !isAdminCredential,
                    ClearedSoleAdminCredential: isAdminCredential);
            }

            credentialRoot["Items"] = new JsonArray(keptItems.Cast<JsonNode?>().ToArray());
            sanitized = Convert.ToBase64String(
                Encoding.UTF8.GetBytes(credentialRoot.ToJsonString(new JsonSerializerOptions())));
            return new FaceCredentialCleanupResult(
                Changed: true,
                RemovedProviderCount: removedCount,
                ClearedSoleUserCredential: false,
                ClearedSoleAdminCredential: false);
        }
        catch
        {
            return FaceCredentialCleanupResult.None;
        }
    }

    private static bool IsLegacyFaceCredentialItem(JsonObject item)
    {
        var settings = item["ProviderSettings"] as JsonObject;
        if (settings == null)
        {
            return true;
        }

        string? modelId = null;
        foreach (var kv in settings)
        {
            if (string.Equals(kv.Key, "ModelId", StringComparison.OrdinalIgnoreCase))
            {
                modelId = kv.Value?.GetValue<string>();
                break;
            }
        }

        return !string.Equals(modelId, FaceRecognitionService.CurrentModelId, StringComparison.Ordinal);
    }
}
