using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using Microsoft.Extensions.Logging;
using SystemTools.Helpers;

namespace SystemTools.Triggers;

[TriggerInfo("SystemTools.UsbDeviceTrigger", "USB设备插入时", "\uF3A3")]
public class UsbDeviceTrigger : TriggerBase<UsbDeviceTriggerConfig>
{
    private readonly ILogger<UsbDeviceTrigger> _logger;
    private readonly DeviceNotificationWindow _notificationWindow;
    private ManagementEventWatcher? _volumeInsertWatcher;
    private EventArrivedEventHandler? _volumeInsertHandler;
    private readonly object _triggerSyncRoot = new();
    private readonly Dictionary<string, DateTime> _recentTriggerTime = new(StringComparer.OrdinalIgnoreCase);
    private int _isLoaded;
    private int _detectionVersion;

    public UsbDeviceTrigger(ILogger<UsbDeviceTrigger> logger)
    {
        _logger = logger;
        _notificationWindow = new DeviceNotificationWindow();
        _notificationWindow.DeviceArrived += OnDeviceArrived;
    }

    public override void Loaded()
    {
        if (Interlocked.Exchange(ref _isLoaded, 1) != 0) return;
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        UpdateDetectionMode();
    }

    public override void UnLoaded()
    {
        Interlocked.Exchange(ref _isLoaded, 0);
        Interlocked.Increment(ref _detectionVersion);
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        StopVolumeWatcher();
        _notificationWindow.Unregister();
    }

    private bool IsDetectionActive(int version) =>
        Volatile.Read(ref _isLoaded) != 0 && Volatile.Read(ref _detectionVersion) == version;

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UsbDeviceTriggerConfig.OnlyUsbStorage))
        {
            UpdateDetectionMode();
        }
    }

    private void UpdateDetectionMode()
    {
        var version = Interlocked.Increment(ref _detectionVersion);
        StopVolumeWatcher();
        _notificationWindow.Unregister();

        if (Volatile.Read(ref _isLoaded) == 0)
        {
            return;
        }

        if (Settings.OnlyUsbStorage)
        {
            try
            {
                StartVolumeWatcher(version);
            }
            catch
            {
                StopVolumeWatcher();
                // WMI 在少数系统环境中可能不可用，回退到设备广播监听。
                _notificationWindow.Register();
            }
        }
        else
        {
            _notificationWindow.Register();
        }
    }

    private void StartVolumeWatcher(int version)
    {
        // EventType = 2 => 配置变更事件里的“设备到达（卷插入）”。
        const string query = "SELECT * FROM Win32_VolumeChangeEvent WHERE EventType = 2";
        _volumeInsertWatcher = new ManagementEventWatcher(new WqlEventQuery(query));
        _volumeInsertHandler = (sender, e) => OnVolumeInserted(sender, e, version);
        _volumeInsertWatcher.EventArrived += _volumeInsertHandler;
        _volumeInsertWatcher.Start();
    }

    private void StopVolumeWatcher()
    {
        if (_volumeInsertWatcher == null)
        {
            return;
        }

        if (_volumeInsertHandler != null)
        {
            _volumeInsertWatcher.EventArrived -= _volumeInsertHandler;
            _volumeInsertHandler = null;
        }

        try
        {
            _volumeInsertWatcher.Stop();
        }
        catch
        {
            // 忽略停止过程中的异常，保证触发器卸载流程稳定。
        }

        _volumeInsertWatcher.Dispose();
        _volumeInsertWatcher = null;
    }

    private async void OnVolumeInserted(object sender, EventArrivedEventArgs e, int version)
    {
        try
        {
            if (!IsDetectionActive(version))
            {
                return;
            }

            using var notification = e.NewEvent;
            var driveName = notification.Properties["DriveName"]?.Value?.ToString();
            if (string.IsNullOrWhiteSpace(driveName))
            {
                return;
            }

            if (!TryNormalizeDriveRoot(driveName, out var driveRoot))
            {
                return;
            }

            // 判定与就绪等待涉及 WMI/IO，放到线程池执行，避免占用 WMI 回调线程。
            var key = await Task.Run(() => ResolveUsbVolumeKeyAsync(driveRoot)).ConfigureAwait(false);
            if (key is null || !IsDetectionActive(version))
            {
                return;
            }

            TriggerUiThreadHelper.RunOnUiThread(
                () => IsDetectionActive(version),
                () => TryTriggerOnUiThread(key),
                _logger,
                "在 UI 线程触发 USB 存储设备插入触发器时发生错误");
        }
        catch
        {
            // 单次卷事件处理失败不应影响后续事件。
        }
    }

    /// <summary>
    /// 判定卷是否为 U 盘（USB 存储），并返回用于去重的键；不满足条件时返回 <c>null</c>。
    /// </summary>
    private static Task<string?> ResolveUsbVolumeKeyAsync(string driveRoot) =>
        ResolveUsbVolumeKeyAsync(driveRoot, root => UsbStorageUtils.WaitUntilReadyAsync(root),
            UsbStorageUtils.Classify, UsbStorageUtils.IsRemovableVolume);

    internal static async Task<string?> ResolveUsbVolumeKeyAsync(string driveRoot,
        Func<string, Task<bool>> wait, Func<string, UsbStorageUtils.UsbVolumeInfo> classify, Func<string, bool> removable)
    {
        if (!await wait(driveRoot).ConfigureAwait(false)) return null;
        var volume = classify(driveRoot);
        if (!volume.IsUsbStorage && !removable(driveRoot)) return null;
        return volume.DiskNumber is uint disk ? $"usb-disk:{disk}" : $"volume:{driveRoot}";
    }

    private void OnDeviceArrived(object? sender, EventArgs e)
    {
        var version = Volatile.Read(ref _detectionVersion);
        TriggerUiThreadHelper.RunOnUiThread(
            () => IsDetectionActive(version),
            () => TryTriggerOnUiThread("device-arrived"),
            _logger,
            "在 UI 线程触发 USB 设备到达触发器时发生错误");
    }

    private void TryTriggerOnUiThread(string key)
    {
        if (!TryMarkTriggered(key))
        {
            return;
        }

        Trigger();
    }

    private bool TryMarkTriggered(string key)
    {
        var now = DateTime.Now;

        lock (_triggerSyncRoot)
        {
            if (_recentTriggerTime.TryGetValue(key, out var last) &&
                now - last < TimeSpan.FromSeconds(3))
            {
                return false;
            }

            Settings.LastTriggered = now;
            _recentTriggerTime[key] = now;
            return true;
        }
    }

    private static bool TryNormalizeDriveRoot(string driveName, out string driveRoot)
    {
        driveRoot = string.Empty;

        try
        {
            driveRoot = Path.GetPathRoot(driveName) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(driveRoot))
            {
                return false;
            }

            if (!driveRoot.EndsWith(Path.DirectorySeparatorChar))
            {
                driveRoot += Path.DirectorySeparatorChar;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private class DeviceNotificationWindow : NativeWindow
    {
        private const int WM_DEVICECHANGE = 0x0219;
        private const int DBT_DEVICEARRIVAL = 0x8000;
        private const int DBT_DEVTYP_DEVICEINTERFACE = 0x05;

        private static readonly Guid GuidDevinterfaceUSBDevice = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

        private IntPtr _notificationHandle;

        public event EventHandler? DeviceArrived;

        public void Register()
        {
            if (Handle != IntPtr.Zero)
            {
                return;
            }

            CreateHandle(new CreateParams());

            var dbi = new DEV_BROADCAST_DEVICEINTERFACE
            {
                dbcc_size = Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>(),
                dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE,
                dbcc_classguid = GuidDevinterfaceUSBDevice
            };

            try
            {
                var ptr = Marshal.AllocHGlobal(dbi.dbcc_size);
                try
                {
                    Marshal.StructureToPtr(dbi, ptr, false);
                    _notificationHandle = RegisterDeviceNotification(Handle, ptr, 0);
                    if (_notificationHandle == IntPtr.Zero)
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "注册 USB 设备通知失败。");
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch
            {
                Unregister();
                throw;
            }
        }

        public void Unregister()
        {
            if (_notificationHandle != IntPtr.Zero)
            {
                UnregisterDeviceNotification(_notificationHandle);
                _notificationHandle = IntPtr.Zero;
            }

            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DEVICECHANGE && m.WParam == DBT_DEVICEARRIVAL && m.LParam != IntPtr.Zero)
            {
                var hdr = Marshal.PtrToStructure<DEV_BROADCAST_HDR>(m.LParam);
                if (hdr.dbch_size >= Marshal.SizeOf<DEV_BROADCAST_HDR>() && hdr.dbch_devicetype == DBT_DEVTYP_DEVICEINTERFACE)
                {
                    DeviceArrived?.Invoke(this, EventArgs.Empty);
                }
            }

            base.WndProc(ref m);
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterDeviceNotification(IntPtr hRecipient, IntPtr notificationFilter,
            uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterDeviceNotification(IntPtr handle);

        [StructLayout(LayoutKind.Sequential)]
        private struct DEV_BROADCAST_HDR
        {
            public int dbch_size;
            public int dbch_devicetype;
            public int dbch_reserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEV_BROADCAST_DEVICEINTERFACE
        {
            public int dbcc_size;
            public int dbcc_devicetype;
            public int dbcc_reserved;
            public Guid dbcc_classguid;
            public char dbcc_name;
        }
    }
}
