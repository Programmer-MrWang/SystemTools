using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClassIsland.Shared.Helpers;
using SystemTools.Shared;

namespace SystemTools.ConfigHandlers;

/// <summary>
/// 管理悬浮窗配置方案的存储和加载，每个方案为独立的 JSON 文件。
/// </summary>
public class FloatingWindowProfileManager
{
    private readonly object _syncRoot = new();
    private readonly string _profilesDirectory;
    private FloatingWindowProfile _currentProfile = new();
    private string _currentProfileName = "Default";

    public static FloatingWindowProfile DefaultProfile { get; } = new()
    {
        Name = "Default",
        FloatingWindowButtonOrder = new List<string>(),
        FloatingWindowButtonRows = new List<List<string>>(),
        FloatingWindowButtonRulesets = new Dictionary<string, ButtonRulesetConfig>(),
        FloatingWindowRowRulesets = new List<RowRulesetConfig>()
    };

    public FloatingWindowProfileManager()
        : this(Path.Combine(DependencyPaths.GetDependencyRoot(), "FloatingWindowProfiles"))
    {
    }

    internal FloatingWindowProfileManager(string profilesDirectory)
    {
        if (string.IsNullOrWhiteSpace(profilesDirectory))
        {
            throw new ArgumentException("配置方案目录不能为空。", nameof(profilesDirectory));
        }

        _profilesDirectory = profilesDirectory;
        if (!Directory.Exists(_profilesDirectory))
        {
            Directory.CreateDirectory(_profilesDirectory);
        }
    }

    /// <summary>
    /// 从旧版 MainConfigData 迁移配置到文件存储
    /// </summary>
    public void MigrateFromLegacyConfig(MainConfigData legacyData)
    {
        lock (_syncRoot)
        {
            var defaultPath = GetProfilePath("Default");
            if (File.Exists(defaultPath))
            {
                return;
            }

            var profile = new FloatingWindowProfile
            {
                Name = "Default",
                FloatingWindowHorizontal = legacyData.FloatingWindowHorizontal,
                FloatingWindowButtonOrder = new List<string>(legacyData.FloatingWindowButtonOrder ?? []),
                FloatingWindowButtonRows = (legacyData.FloatingWindowButtonRows ?? []).Select(r => new List<string>(r)).ToList(),
                FloatingWindowButtonRulesets = new Dictionary<string, ButtonRulesetConfig>(legacyData.FloatingWindowButtonRulesets ?? []),
                FloatingWindowRowRulesets = new List<RowRulesetConfig>(legacyData.FloatingWindowRowRulesets ?? [])
            };

            AtomicConfigFile.WriteJsonAtomically(defaultPath, profile);
        }
    }

    public string ProfilesDirectory => _profilesDirectory;

    /// <summary>
    /// 判断指定名称的方案文件是否存在于磁盘。
    /// </summary>
    public bool ProfileFileExists(string profileName)
    {
        lock (_syncRoot)
        {
            return ProfileFileExistsUnsafe(profileName);
        }
    }

    public FloatingWindowProfile CurrentProfile
    {
        get
        {
            lock (_syncRoot)
            {
                // Editor bindings require the live object on the UI thread. Background
                // consumers get their own copy so they cannot mutate an active layout.
                return Avalonia.Application.Current != null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess()
                    ? ConfigureFileHelper.CopyObject(_currentProfile) : _currentProfile;
            }
        }
    }

    public string CurrentProfileName
    {
        get
        {
            lock (_syncRoot)
            {
                return _currentProfileName;
            }
        }
    }

    /// <summary>
    /// 获取所有可用的方案名称列表
    /// </summary>
    public IReadOnlyList<string> GetProfileNames()
    {
        lock (_syncRoot)
        {
            return GetProfileNamesUnsafe();
        }
    }

    /// <summary>
    /// 加载指定名称的方案
    /// </summary>
    public void LoadProfile(string profileName)
    {
        lock (_syncRoot)
        {
            var name = GetProfileNamesUnsafe().FirstOrDefault(item =>
                string.Equals(item, profileName, StringComparison.OrdinalIgnoreCase));
            LoadProfileUnsafe(name ?? profileName);
        }
    }

    /// <summary>
    /// 原子校验并切换方案，避免检查存在、保存旧方案与加载新方案之间的竞态。
    /// </summary>
    public bool SwitchProfile(string profileName, bool saveCurrentIfExists = true)
    {
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return false;
        }

        lock (_syncRoot)
        {
            var names = GetProfileNamesUnsafe();
            var match = names.FirstOrDefault(name => string.Equals(name, profileName, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                return false;
            }

            if (saveCurrentIfExists && ProfileFileExistsUnsafe(_currentProfileName))
            {
                SaveProfileUnsafe();
            }

            LoadProfileUnsafe(match);
            return true;
        }
    }

    /// <summary>
    /// 保存当前方案
    /// </summary>
    public void SaveProfile()
    {
        lock (_syncRoot)
        {
            SaveProfileUnsafe();
        }
    }

    /// <summary>
    /// 创建新方案，基于当前方案或默认方案
    /// </summary>
    public string CreateProfile(string? name = null)
    {
        lock (_syncRoot)
        {
            var baseName = name?.Trim();
            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = $"Profile {GetProfileNamesUnsafe().Count + 1}";
            }

            var profileName = baseName;
            var counter = 1;
            while (File.Exists(GetProfilePath(profileName)))
            {
                profileName = $"{baseName} ({counter})";
                counter++;
            }

            var newProfile = ConfigureFileHelper.CopyObject(_currentProfile);
            newProfile.Name = profileName;

            var path = GetProfilePath(profileName);
            AtomicConfigFile.WriteJsonAtomically(path, newProfile);

            return profileName;
        }
    }

    /// <summary>
    /// 删除指定方案
    /// </summary>
    public bool RemoveProfile(string profileName)
    {
        lock (_syncRoot)
        {
            if (!IsValidProfileName(profileName) || string.Equals(profileName, "Default", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var path = GetProfilePath(profileName);
            if (!File.Exists(path))
            {
                return false;
            }

            try
            {
                File.Delete(path);
                TryDeleteFile(path + ".bak");
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 重命名方案
    /// </summary>
    public bool RenameProfile(string oldName, string newName)
    {
        lock (_syncRoot)
        {
            if (!IsValidProfileName(oldName) || !IsValidProfileName(newName) ||
                string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var oldPath = GetProfilePath(oldName);
            var newPath = GetProfilePath(newName);

            if (!File.Exists(oldPath) || File.Exists(newPath))
            {
                return false;
            }

            try
            {
                File.Move(oldPath, newPath);
                var oldBackupPath = oldPath + ".bak";
                var newBackupPath = newPath + ".bak";
                if (File.Exists(oldBackupPath))
                {
                    TryMoveFile(oldBackupPath, newBackupPath);
                }
                else
                {
                    TryDeleteFile(newBackupPath);
                }

                if (string.Equals(_currentProfileName, oldName, StringComparison.OrdinalIgnoreCase))
                {
                    _currentProfileName = newName;
                    _currentProfile.Name = newName;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private bool ProfileFileExistsUnsafe(string profileName)
    {
        if (!IsValidProfileName(profileName))
        {
            return false;
        }

        return File.Exists(GetProfilePath(profileName));
    }

    private List<string> GetProfileNamesUnsafe()
    {
        if (!Directory.Exists(_profilesDirectory))
        {
            return new List<string> { "Default" };
        }

        var names = Directory.GetFiles(_profilesDirectory, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!)
            .ToList();

        if (names.Count == 0)
        {
            names.Add("Default");
        }

        return names;
    }

    private void LoadProfileUnsafe(string profileName)
    {
        if (!IsValidProfileName(profileName))
        {
            profileName = "Default";
        }

        var path = GetProfilePath(profileName);
        FloatingWindowProfile loaded;
        if (!File.Exists(path))
        {
            // 文件不存在时只在内存中加载默认模板，不写回磁盘，
            // 避免被显式删除的方案被自动重建。
            loaded = ConfigureFileHelper.CopyObject(DefaultProfile);
            loaded.Name = profileName;
        }
        else
        {
            loaded = ConfigureFileHelper.LoadConfig<FloatingWindowProfile>(path);
            loaded.Name = profileName;
        }

        // Assign profile and name together under _syncRoot so SaveProfile can never
        // serialize the newly loaded profile into the previous profile's filename.
        _currentProfile = loaded;
        _currentProfileName = profileName;
    }

    private void SaveProfileUnsafe()
    {
        var path = GetProfilePath(_currentProfileName);
        _currentProfile.Name = _currentProfileName;
        AtomicConfigFile.WriteJsonAtomically(path, _currentProfile);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore backup cleanup failure after primary operation already succeeded.
        }
    }

    private static void TryMoveFile(string sourcePath, string destinationPath)
    {
        try
        {
            File.Move(sourcePath, destinationPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore backup migration failure after primary operation already succeeded.
        }
    }

    public static bool IsValidProfileName(string? profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName) || profileName.Length > 250 ||
            profileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            profileName.EndsWith('.') || profileName.EndsWith(' '))
        {
            return false;
        }

        // Windows device names remain reserved even with a .json extension.
        var stem = profileName.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
               !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                 "123456789¹²³".Contains(stem[3]));
    }

    private string GetProfilePath(string profileName)
    {
        if (!IsValidProfileName(profileName))
        {
            throw new ArgumentException("配置方案名称只能包含合法文件名字符。", nameof(profileName));
        }

        var root = Path.GetFullPath(_profilesDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, profileName + ".json"));
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("配置方案路径必须位于配置目录内。", nameof(profileName));
        }

        return path;
    }
}
