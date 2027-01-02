using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using System;
using System.Threading.Tasks;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Threading;
using SystemTools.Models.ComponentSettings;
using RoutedEventArgs = Avalonia.Interactivity.RoutedEventArgs;

namespace SystemTools.Controls.Components;

[ComponentInfo(
    "8F5E2D1C-3B4A-5678-9ABC-DEF012345678",
    "网络延迟检测",
    "\uEBE0",
    "实时检测网络延迟"
)]
public partial class NetworkStatusComponent : ComponentBase<NetworkStatusSettings>, INotifyPropertyChanged
{
    private readonly DispatcherTimer _timer;
    private HttpClient? _httpClient;
    private CancellationTokenSource? _loadCancellation;
    private readonly SemaphoreSlim _checkSemaphore = new(1, 1);

    private string _statusText = "--";
    private IBrush _statusBrush = Brushes.Gray;
    private long _nextIcmpProbe;

    public string StatusText
    {
        get => _statusText;
        set
        {
            _statusText = value;
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public IBrush StatusBrush
    {
        get => _statusBrush;
        set
        {
            _statusBrush = value;
            OnPropertyChanged(nameof(StatusBrush));
        }
    }

    public new event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public NetworkStatusComponent()
    {
        InitializeComponent();

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += OnTimerTicked;

    }

    private void NetworkStatusComponent_OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (_httpClient is not null)
        {
            return;
        }

        _nextIcmpProbe = 0;
        _httpClient = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "SystemTools/1.0");
        _loadCancellation = new CancellationTokenSource();
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        _timer.Start();
        _ = CheckNetworkStatusAsync();
    }

    private void NetworkStatusComponent_OnUnloaded(object? sender, RoutedEventArgs e)
    {
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        _timer.Stop();

        var cancellation = _loadCancellation;
        var httpClient = _httpClient;
        _loadCancellation = null;
        _httpClient = null;
        if (cancellation != null)
        {
            cancellation.Cancel();
            _ = DisposeAfterProbeAsync(httpClient, cancellation);
        }
    }

    private async Task DisposeAfterProbeAsync(HttpClient? client, CancellationTokenSource cancellation)
    {
        await _checkSemaphore.WaitAsync().ConfigureAwait(false);
        try { client?.Dispose(); cancellation.Dispose(); }
        finally { _checkSemaphore.Release(); }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Settings.DetectMode) or nameof(Settings.PingUrl))
        {
            _nextIcmpProbe = 0;
            _ = CheckNetworkStatusAsync();
        }
    }

    private void OnTimerTicked(object? sender, EventArgs e)
    {
        _ = CheckNetworkStatusAsync();
    }

    private async Task CheckNetworkStatusAsync()
    {
        var httpClient = _httpClient;
        var cancellation = _loadCancellation;
        if (httpClient is null || cancellation is null || !_checkSemaphore.Wait(0))
        {
            return;
        }

        var cancellationToken = cancellation.Token;
        try
        {
            var url = string.IsNullOrWhiteSpace(Settings.PingUrl)
                ? "https://www.baidu.com"
                : Settings.PingUrl;

            long delay;
            switch (Settings.DetectMode)
            {
                case NetworkDetectMode.Icmp:
                {
                    var icmpResult = await TryIcmpPingAsync(url, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!icmpResult.Success)
                    {
                        SetErrorStatus(icmpResult.ErrorText);
                        return;
                    }

                    delay = icmpResult.Delay;
                    break;
                }
                case NetworkDetectMode.Http:
                    delay = await TryHttpPingAsync(httpClient, url, cancellationToken);
                    break;
                case NetworkDetectMode.Auto:
                default:
                    if (Environment.TickCount64 >= _nextIcmpProbe)
                    {
                        var autoIcmpResult = await TryIcmpPingAsync(url, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (autoIcmpResult.Success)
                        {
                            delay = autoIcmpResult.Delay;
                            break;
                        }

                        _nextIcmpProbe = Environment.TickCount64 + 60000;
                    }

                    delay = await TryHttpPingAsync(httpClient, url, cancellationToken);
                    break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            UpdateStatus(delay);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // An unloaded instance must not publish results into a later load.
        }
        catch (OperationCanceledException)
        {
            SetErrorStatus("超时");
        }
        catch (HttpRequestException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                SetErrorStatus("超时");
            }
        }
        catch
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                SetErrorStatus("错误");
            }
        }
        finally
        {
            _checkSemaphore.Release();
        }
    }

    private async Task<IcmpProbeResult> TryIcmpPingAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            var uri = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? new Uri(url)
                : new Uri($"https://{url}");

            using var ping = new Ping();
            var reply = await ping.SendPingAsync(uri.Host, TimeSpan.FromSeconds(2), cancellationToken: cancellationToken);

            if (reply.Status == IPStatus.Success)
            {
                return IcmpProbeResult.Ok(reply.RoundtripTime);
            }

            return IcmpProbeResult.Fail(reply.Status == IPStatus.TimedOut ? "超时" : "不可达");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (PingException)
        {
            return IcmpProbeResult.Fail("超时");
        }
        catch
        {
            return IcmpProbeResult.Fail("错误");
        }
    }

    private static async Task<long> TryHttpPingAsync(HttpClient httpClient, string url, CancellationToken cancellationToken)
    {
        var httpUrl = url;
        if (!httpUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !httpUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            httpUrl = "https://" + httpUrl;
        }

        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, httpUrl);
            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            stopwatch.Stop();
            response.EnsureSuccessStatusCode();

            return stopwatch.ElapsedMilliseconds;
        }
        catch
        {
            stopwatch.Stop();
            throw;
        }
    }

    private void UpdateStatus(long delay)
    {
        StatusText = $"{delay}ms";
        StatusBrush = delay switch
        {
            < 50 => Brushes.LimeGreen,
            < 100 => Brushes.Green,
            < 300 => Brushes.Orange,
            _ => Brushes.Red
        };
    }

    private void SetErrorStatus(string text)
    {
        StatusText = text;
        StatusBrush = Brushes.Red;
    }

    private sealed record IcmpProbeResult(bool Success, long Delay, string ErrorText)
    {
        public static IcmpProbeResult Ok(long delay) => new(true, delay, string.Empty);

        public static IcmpProbeResult Fail(string errorText) => new(false, -1, errorText);
    }
}
