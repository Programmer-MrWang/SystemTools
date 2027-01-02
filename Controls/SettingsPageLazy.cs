using System;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Controls;

namespace SystemTools.Controls;

public class SettingsPageLazy : ContentControl
{
    private ContentPresenter? _contentPresenter;
    private ExpressiveLoadingIndicator? _loadingIndicator;
    private bool _isContentChangesPending = true;
    private int _revision;

    public SettingsPageLazy()
    {
        this.GetObservable(ContentProperty).Subscribe(_ => UpdateContent());
        this.GetObservable(ContentTemplateProperty).Subscribe(_ => UpdateContent());
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            _revision++;
            _isContentChangesPending = true;
            SetLoading(false);
        };
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (_isContentChangesPending)
        {
            UpdateContent();
        }
    }

    private void UpdateContent()
    {
        _isContentChangesPending = true;
        if (!IsLoaded)
        {
            return;
        }

        _isContentChangesPending = false;
        var revision = ++_revision;
        if (IThemeService.IsWaitForTransientDisabled)
        {
            SetLoading(false);
            Present();
            return;
        }

        SetCompositionOpacity(_contentPresenter, 0f);
        SetLoading(true);
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsLoaded || revision != _revision) return;
            Present();
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsLoaded || revision != _revision) return;
                SetCompositionOpacity(_contentPresenter, 1f);
                SetLoading(false);
            }, DispatcherPriority.Loaded);
        });
    }

    private void Present()
    {
        if (_contentPresenter == null) return;
        _contentPresenter.ContentTemplate = ContentTemplate;
        _contentPresenter.Content = Content;
    }

    private void SetLoading(bool loading)
    {
        if (_loadingIndicator == null) return;
        _loadingIndicator.IsVisible = _loadingIndicator.IsActive = loading;
        if (loading) SetCompositionOpacity(_loadingIndicator, 1f, 100);
        else if (_contentPresenter != null && IThemeService.IsWaitForTransientDisabled)
        {
            var visual = ElementComposition.GetElementVisual(_contentPresenter);
            if (visual == null) return;
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
        }
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _contentPresenter = e.NameScope.Find<ContentPresenter>("PART_ContentPresenter");
        _loadingIndicator = e.NameScope.Find<ExpressiveLoadingIndicator>("PART_LoadingIndicator");

        if (_contentPresenter != null)
        {
            SetupImplicitTransitionAnimation(_contentPresenter);
        }

        if (_loadingIndicator != null)
        {
            SetupImplicitTransitionAnimation(_loadingIndicator);
        }

        UpdateContent();
        base.OnApplyTemplate(e);
    }

    private static void SetupImplicitTransitionAnimation(Control control)
    {
        var element = ElementComposition.GetElementVisual(control);
        if (element == null)
        {
            return;
        }

        var compositor = element.Compositor;
        var opacityAnimation = compositor.CreateScalarKeyFrameAnimation();
        opacityAnimation.Target = "Opacity";
        opacityAnimation.InsertExpressionKeyFrame(1.0f, "this.FinalValue", Easing.Parse("0,0 0,1"));
        opacityAnimation.Duration = TimeSpan.FromMilliseconds(150);
        var implicitAnimations = compositor.CreateImplicitAnimationCollection();
        implicitAnimations["Opacity"] = opacityAnimation;
        element.ImplicitAnimations = implicitAnimations;
    }

    private static void SetCompositionOpacity(Control? control, float opacity, double delayMs = 0)
    {
        if (control == null)
        {
            return;
        }

        var element = ElementComposition.GetElementVisual(control);
        if (element == null)
        {
            return;
        }

        var compositor = element.Compositor;
        var opacityAnimation = compositor.CreateScalarKeyFrameAnimation();
        opacityAnimation.Target = "Opacity";
        opacityAnimation.InsertKeyFrame(1.0f, opacity, Easing.Parse("0,0 0,1"));
        opacityAnimation.Duration = TimeSpan.FromMilliseconds(200);
        opacityAnimation.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        element.StartAnimation("Opacity", opacityAnimation);
    }
}
