using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Models.Profile;
using CommunityToolkit.Mvvm.ComponentModel;
using SystemTools.ConfigHandlers;
using SystemTools.Shared;

namespace SystemTools.Services;

public sealed partial class ClassIslandProfileAiService
{
    // ProfileService has no batch API. Both supported versions subscribe exactly one
    // autosave handler. Detach only that subscription for this synchronous UI operation.
    // UI observers, collection listeners and management audit callbacks stay attached.
    private sealed class AutoSaveScope(Profile profile, PropertyChangedEventHandler handler) : IDisposable
    {
        public void Dispose() => profile.PropertyChanged += handler;
    }

    internal static IDisposable? PauseProfileAutoSave(Profile profile, object? host)
    {
        if (host == null) return null;
        var field = typeof(ObservableObject).GetField(nameof(INotifyPropertyChanged.PropertyChanged),
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (field?.GetValue(profile) is not PropertyChangedEventHandler changed) return null;
        foreach (var handler in changed.GetInvocationList().OfType<PropertyChangedEventHandler>())
        {
            var target = handler.Target;
            if (target == null) continue;
            var direct = ReferenceEquals(target, host) && handler.Method.Name == "ProfileOnPropertyChanged";
            var captured = handler.Method.Name.StartsWith("<LoadProfileAsync>b__", StringComparison.Ordinal) &&
                (ReferenceEquals(target, host) || (target.GetType().DeclaringType == host.GetType() &&
                    target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        .Any(f => f.FieldType.IsInstanceOfType(host) && ReferenceEquals(f.GetValue(target), host))));
            if (!direct && !captured) continue;
            profile.PropertyChanged -= handler;
            return new AutoSaveScope(profile, handler);
        }
        return null;
    }

    private void SaveAndVerify(Profile expected, string path)
    {
        if (!AreJsonEquivalent(_getProfile(), expected))
            throw new InvalidDataException("实际档案与审批内容不一致。");
        _saveProfile();
        if (_saveProfile.Target is not IProfileService) return;
        // Some host versions log and return when the active profile isn't fully loaded.
        using var stream = File.OpenRead(path);
        var persisted = JsonSerializer.Deserialize<Profile>(stream, ProfileJsonOptions);
        if (persisted == null || !AreJsonEquivalent(persisted, expected))
            throw new InvalidDataException("宿主保存后的档案与预览不一致。");
    }

    internal static void SaveBackup(string root, Profile snapshot)
    {
        // One last-known-good copy per profile. Do not overwrite the host's .bak.
        var path = Path.Combine(root, "ProfileBackups", $"{snapshot.Id:N}.json");
        AtomicConfigFile.WriteTextAtomically(path, SerializeProfile(snapshot));
    }

    private void RestoreProfile(Profile original)
    {
        // A subscriber may throw after the property was already changed. Resume from
        // the new state while progress is being made, never loop on a failing setter.
        for (var attempt = 0; ; attempt++)
        {
            var before = SerializeProfile(_getProfile());
            try
            {
                SynchronizeProfileInPlace(original);
                return;
            }
            catch (Exception) when (attempt < MaximumEffectiveChanges &&
                !string.Equals(before, SerializeProfile(_getProfile()), StringComparison.Ordinal))
            {
                if (AreJsonEquivalent(original, _getProfile())) return;
            }
        }
    }
}
