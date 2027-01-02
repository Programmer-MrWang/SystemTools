using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Helpers;
using FluentAvalonia.UI.Controls;
using Markdown.Avalonia;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using SystemTools.Services;
using SystemTools.Shared;

namespace SystemTools;

[HidePageTitle]
[SettingsPageInfo("systemtools.settings.about", "关于", "\uE9E4", "\uE9E4")]
public partial class AboutSettingsPage : SettingsPageBase
{
    private const int PluginDebugClickThreshold = 5;

    private int _pluginCardClickCount;
    private readonly AboutTitleImageCacheService? _titleImageCacheService;

    public AboutSettingsViewModel ViewModel { get; }

    public AboutSettingsPage()
    {
        ViewModel = new AboutSettingsViewModel();
        DataContext = ViewModel;
        InitializeComponent();
        _titleImageCacheService = IAppHost.TryGetService<AboutTitleImageCacheService>();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        CheckAutoSwitchTab();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        LoadPluginIcon();
        if (_titleImageCacheService == null)
        {
            LoadTitleImage(Path.Combine(GlobalConstants.Information.PluginFolder, "title.png"));
            return;
        }

        _titleImageCacheService.ImagePathChanged -= OnTitleImagePathChanged;
        _titleImageCacheService.ImagePathChanged += OnTitleImagePathChanged;
        LoadTitleImage(_titleImageCacheService.CurrentImagePath);
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        ReplaceImage(TitleImage, null);
        ReplaceImage(PluginIcon, null);
        if (_titleImageCacheService != null)
        {
            _titleImageCacheService.ImagePathChanged -= OnTitleImagePathChanged;
        }
    }

    private void OnTitleImagePathChanged(object? sender, string imagePath)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (IsLoaded && imagePath == _titleImageCacheService?.CurrentImagePath) LoadTitleImage(imagePath);
        });
    }

    private static void ReplaceImage(Image target, Bitmap? image)
    {
        var old = target.Source as Bitmap;
        target.Source = image;
        if (old != null && !ReferenceEquals(old, image))
            Avalonia.Threading.Dispatcher.UIThread.Post(old.Dispose, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void LoadTitleImage(string imagePath)
    {
        try
        {
            if (!File.Exists(imagePath))
            {
                return;
            }

            ReplaceImage(TitleImage, new Bitmap(imagePath));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"加载关于页顶部图像失败: {ex.Message}");
        }
    }
    
    private void UriNavigationCommands_OnClick(object sender, RoutedEventArgs e)
    {
        var url = e.Source switch
        {
            FASettingsExpanderItem s => s.CommandParameter?.ToString(),
            Button s => s.CommandParameter?.ToString(),
            _ => "classisland://app/test/"
        };
        if (!string.IsNullOrWhiteSpace(url))
        {
            IAppHost.TryGetService<IUriNavigationService>()?.NavigateWrapped(new Uri(url));
        }
    }

    private void PluginCard_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Mouse &&
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _pluginCardClickCount++;

        if (_pluginCardClickCount < PluginDebugClickThreshold)
        {
            return;
        }

        _pluginCardClickCount = 0;
        IAppHost.TryGetService<IUriNavigationService>()?.NavigateWrapped(
            new Uri("classisland://app/settings/systemtools.settings.pluginDebug"));
    }

    private void CheckAutoSwitchTab()
    {
        if (GlobalConstants.ShowChangelogOnOpen)
        {
            ViewModel.SelectedTabIndex = 2;
            GlobalConstants.ShowChangelogOnOpen = false;
        }
    }

    private void LoadPluginIcon()
    {
        try
        {
            var iconPath = Path.Combine(
                GlobalConstants.Information.PluginFolder,
                "icon.png");

            if (File.Exists(iconPath))
            {
                ReplaceImage(PluginIcon, new Bitmap(iconPath));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"加载图标失败: {ex.Message}");
        }
    }

    private async void OnLyricifyLiteHelpClick(object? sender, RoutedEventArgs e)
    {
        await ShowLyricifyLiteWarningAsync();
    }

    private async Task ShowLyricifyLiteWarningAsync()
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var dialog = new FAContentDialog
            {
                Title = "帮助",
                Content = "     在使用适配 Lyricify Lite 的功能前，强烈建议您阅读相关使用方法！        \n\n     点击“不再提示”后您仍可以在本插件“关于”页面查看相关帮助。",
                PrimaryButtonText = "前往了解…",
                CloseButtonText = "以后再说",
                SecondaryButtonText = "关闭并不再显示",
                DefaultButton = FAContentDialogButton.Primary
            };

            var result = await dialog.ShowAsync(topLevel);

            if (result == FAContentDialogResult.Secondary && GlobalConstants.MainConfig != null)
            {
                GlobalConstants.MainConfig.Data.LyricifyLiteWarningDismissed = true;
                GlobalConstants.MainConfig.Save();
            }
            else if (result == FAContentDialogResult.Primary)
            {
                OpenLyricifyLiteReadme();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"显示对话框失败: {ex.Message}");
        }
    }

    private async void OpenLyricifyLiteReadme()
    {
        try
        {
            var readmePath = Path.Combine(
                GlobalConstants.Information.PluginFolder,
                "Lyricify Lite - README.md");

            string content = File.Exists(readmePath)
                ? File.ReadAllText(readmePath)
                : "**未找到文件**\n\n未找到 Lyricify Lite - README.md 文件，请检查插件目录。";

            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var markdownViewer = new MarkdownScrollViewer
            {
                Markdown = content,
                Engine = MarkdownConvertHelper.Engine,
                MaxHeight = 370
            };

            var border = new Border
            {
                Child = markdownViewer,
                Padding = new Avalonia.Thickness(24, 0, 24, 0),
                MaxHeight = 377,
                Width = 550
            };

            var dialog = new FAContentDialog
            {
                Title = "Lyricify Lite 适配帮助",
                Content = border,
                PrimaryButtonText = "了解",
                DefaultButton = FAContentDialogButton.Primary
            };

            await dialog.ShowAsync(topLevel);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"显示帮助失败: {ex.Message}");
            ShowSimpleMessage("错误", $"无法显示帮助: {ex.Message}");
        }
    }

    private async void ShowSimpleMessage(string title, string message)
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var dialog = new FAContentDialog
            {
                Title = title,
                Content = message,
                PrimaryButtonText = "了解",
                DefaultButton = FAContentDialogButton.Primary
            };

            await dialog.ShowAsync(topLevel);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"显示消息失败: {ex.Message}");
        }
    }
}

public class AboutSettingsViewModel : INotifyPropertyChanged
{
    private string _currentMarkdownContent = string.Empty;
    private string _pluginVersion = "???";
    private int _selectedTabIndex = 0;

    public string CurrentMarkdownContent
    {
        get => _currentMarkdownContent;
        set
        {
            if (_currentMarkdownContent != value)
            {
                _currentMarkdownContent = value;
                OnPropertyChanged(nameof(CurrentMarkdownContent));
            }
        }
    }

    public string PluginVersion
    {
        get => _pluginVersion;
        set
        {
            if (_pluginVersion != value)
            {
                _pluginVersion = value;
                OnPropertyChanged(nameof(PluginVersion));
            }
        }
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (value < 0 || value >= _markdownFiles.Length) return;
            if (_selectedTabIndex != value)
            {
                _selectedTabIndex = value;
                OnPropertyChanged(nameof(SelectedTabIndex));
                OnPropertyChanged(nameof(IsHelpTab));
                OnPropertyChanged(nameof(IsNotHelpTab));
                LoadMarkdownContent();
            }
        }
    }

    public bool IsHelpTab => SelectedTabIndex == 0;
    public bool IsNotHelpTab => SelectedTabIndex != 0;

    private readonly string[] _markdownFiles =
    {
        "README.md",      // 帮助
        "README-1.md",        // 插件介绍-1
        "README-2.md"       // 更新日志
    };

    private readonly string[] _defaultContents =
    {
        "# 帮助",
        "# 插件介绍\n\n欢迎使用 SystemTools 插件！\n\n**未找到插件目录下的「README-1.md」文件。**",
        "# 更新日志\n\n**未找到插件目录下的「README-2.md」文件。**"
    };

    public AboutSettingsViewModel()
    {
        PluginVersion = GlobalConstants.Information.PluginVersion;
        LoadMarkdownContent();
    }

    private void LoadMarkdownContent()
    {
        try
        {
            if (SelectedTabIndex != 0)
            {
                var filePath = Path.Combine(
                    GlobalConstants.Information.PluginFolder,
                    _markdownFiles[SelectedTabIndex]);

                CurrentMarkdownContent = File.Exists(filePath)
                    ? File.ReadAllText(filePath)
                    : _defaultContents[SelectedTabIndex];
            }
            else
            {
                CurrentMarkdownContent = string.Empty;
            }

            Debug.WriteLine($"[SystemTools] 加载标签 {SelectedTabIndex}: {_markdownFiles[SelectedTabIndex]}");
        }
        catch (Exception ex)
        {
            CurrentMarkdownContent = $"# 错误\n\n加载文件时出错：{ex.Message}";
            Debug.WriteLine($"[SystemTools] 加载失败: {ex.Message}");
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
