using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace SystemTools.Services;

public enum CameraCaptureBackend
{
    Auto = 0,
    DirectShow = 1,
    MediaFoundation = 2
}

public sealed record CameraDeviceInfo(
    int Index,
    string FriendlyName,
    string DisplayName,
    string DevicePath,
    CameraCaptureBackend Backend)
{
    public string StableKey => !string.IsNullOrWhiteSpace(DevicePath)
        ? DevicePath
        : $"name:{FriendlyName}#{Index}";
}

public sealed record CameraResolutionResult(
    CameraDeviceInfo? Selected,
    bool ConfiguredDeviceMissing,
    bool UsedFallback);

public sealed class CameraDeviceService
{
    private static readonly Guid ClsidSystemDeviceEnum = new("62BE5D10-60EB-11d0-BD3B-00A0C911CE86");
    private static readonly Guid ClsidVideoInputDeviceCategory = new("860BB310-5D01-11d0-BD3B-00A0C911CE86");
    private static readonly Guid IidPropertyBag = new("55272A00-42CB-11CE-8135-00AA004BB851");

    public IReadOnlyList<CameraDeviceInfo> EnumerateCameras() => EnumerateDirectShowCameras();

    public static IReadOnlyList<CameraDeviceInfo> EnumerateDirectShowCameras()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        return EnumerateDirectShowCamerasWindows();
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<CameraDeviceInfo> EnumerateDirectShowCamerasWindows()
    {
        var rawDevices = new List<(int Index, string FriendlyName, string DevicePath)>();
        ICreateDevEnum? devEnum = null;
        IEnumMoniker? enumMoniker = null;

        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidSystemDeviceEnum);
            if (enumType == null)
            {
                return [];
            }

            devEnum = Activator.CreateInstance(enumType) as ICreateDevEnum;
            if (devEnum == null)
            {
                return [];
            }

            var category = ClsidVideoInputDeviceCategory;
            var hr = devEnum.CreateClassEnumerator(ref category, out enumMoniker, 0);
            if (hr != 0 || enumMoniker == null)
            {
                // S_FALSE (1) 表示系统当前没有可用视频采集设备。
                return [];
            }

            var monikers = new IMoniker[1];
            var index = 0;

            while (enumMoniker.Next(1, monikers, IntPtr.Zero) == 0 && monikers[0] != null)
            {
                var moniker = monikers[0];
                monikers[0] = null!;
                object? bagObj = null;

                try
                {
                    var bagGuid = IidPropertyBag;
                    moniker.BindToStorage(null!, null!, ref bagGuid, out bagObj);

                    string? friendlyName = null;
                    string? devicePath = null;
                    if (bagObj is IPropertyBag bag)
                    {
                        friendlyName = ReadPropertyString(bag, "FriendlyName")
                                       ?? ReadPropertyString(bag, "Description");
                        devicePath = ReadPropertyString(bag, "DevicePath");
                    }

                    var normalizedName = string.IsNullOrWhiteSpace(friendlyName)
                        ? $"摄像头 #{index + 1}"
                        : friendlyName.Trim();
                    rawDevices.Add((index, normalizedName, devicePath?.Trim() ?? string.Empty));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[SystemTools] 读取摄像头 #{index} 属性失败: {ex.Message}");
                    rawDevices.Add((index, $"摄像头 #{index + 1}", string.Empty));
                }
                finally
                {
                    if (bagObj != null)
                    {
                        Marshal.ReleaseComObject(bagObj);
                    }
                    Marshal.ReleaseComObject(moniker);
                    index++;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 枚举 DirectShow 摄像头失败: {ex.Message}");
            return [];
        }
        finally
        {
            if (enumMoniker != null)
            {
                Marshal.ReleaseComObject(enumMoniker);
            }
            if (devEnum != null)
            {
                Marshal.ReleaseComObject(devEnum);
            }
        }

        return BuildDisplayNames(rawDevices);
    }

    internal static IReadOnlyList<CameraDeviceInfo> BuildDisplayNames(
        IReadOnlyList<(int Index, string FriendlyName, string DevicePath)> rawDevices)
    {
        var nameTotals = rawDevices
            .GroupBy(x => x.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var nameSeen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<CameraDeviceInfo>(rawDevices.Count);

        foreach (var (index, friendlyName, devicePath) in rawDevices)
        {
            var displayName = friendlyName;
            if (nameTotals.TryGetValue(friendlyName, out var total) && total > 1)
            {
                var occurrence = nameSeen.TryGetValue(friendlyName, out var prev) ? prev + 1 : 1;
                nameSeen[friendlyName] = occurrence;
                displayName = $"{friendlyName} (#{occurrence})";
            }

            result.Add(new CameraDeviceInfo(
                index,
                friendlyName,
                displayName,
                devicePath,
                CameraCaptureBackend.DirectShow));
        }

        return result;
    }

    public static CameraResolutionResult ResolvePreferredCamera(
        IReadOnlyList<CameraDeviceInfo> devices,
        string? preferredDevicePath,
        string? preferredName)
    {
        var hasPreferredPath = !string.IsNullOrWhiteSpace(preferredDevicePath);
        var hasPreferredName = !string.IsNullOrWhiteSpace(preferredName);
        var hasPreference = hasPreferredPath || hasPreferredName;

        if (devices.Count == 0)
        {
            return new CameraResolutionResult(null, hasPreference, false);
        }

        if (!hasPreference)
        {
            return new CameraResolutionResult(devices[0], false, false);
        }

        if (hasPreferredPath)
        {
            var byPath = devices.FirstOrDefault(d =>
                !string.IsNullOrWhiteSpace(d.DevicePath) &&
                string.Equals(d.DevicePath, preferredDevicePath!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byPath != null)
            {
                return new CameraResolutionResult(byPath, false, false);
            }
        }

        if (hasPreferredName)
        {
            var byName = devices.FirstOrDefault(d =>
                string.Equals(d.FriendlyName, preferredName!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byName != null)
            {
                return new CameraResolutionResult(byName, false, false);
            }
        }

        return new CameraResolutionResult(devices[0], true, true);
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadPropertyString(IPropertyBag bag, string propertyName)
    {
        try
        {
            object? value = null;
            var hr = bag.Read(propertyName, ref value, IntPtr.Zero);
            return hr == 0 ? value as string : null;
        }
        catch
        {
            return null;
        }
    }

    [ComImport]
    [Guid("29840822-5B84-11D0-BD3B-00A0C911CE86")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDevEnum
    {
        [PreserveSig]
        int CreateClassEnumerator(
            [In] ref Guid pType,
            [Out] out IEnumMoniker? ppEnumMoniker,
            [In] int dwFlags);
    }

    [ComImport]
    [Guid("55272A00-42CB-11CE-8135-00AA004BB851")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig]
        int Read(
            [In, MarshalAs(UnmanagedType.LPWStr)] string pszPropName,
            [In, Out, MarshalAs(UnmanagedType.Struct)] ref object? pVar,
            [In] IntPtr pErrorLog);

        [PreserveSig]
        int Write(
            [In, MarshalAs(UnmanagedType.LPWStr)] string pszPropName,
            [In, MarshalAs(UnmanagedType.Struct)] ref object pVar);
    }
}
