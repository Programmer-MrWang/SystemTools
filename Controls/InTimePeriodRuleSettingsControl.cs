using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ClassIsland.Core.Abstractions.Controls;
using SystemTools.Rules;

namespace SystemTools.Controls;

public partial class InTimePeriodRuleSettingsControl : RuleSettingsControlBase<InTimePeriodRuleSettings>
{
    private bool _isSyncingFromSettings;

    public InTimePeriodRuleSettingsControl()
    {
        InitializeComponent();
    }

    private void StartTimePicker_OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (Settings == null || sender is not TimePicker picker || !TimeSpan.TryParse(Settings.StartTime, out var start))
        {
            return;
        }

        _isSyncingFromSettings = true;
        try
        {
            picker.SelectedTime = start;
        }
        finally
        {
            _isSyncingFromSettings = false;
        }
    }

    private void EndTimePicker_OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (Settings == null || sender is not TimePicker picker || !TimeSpan.TryParse(Settings.EndTime, out var end))
        {
            return;
        }

        _isSyncingFromSettings = true;
        try
        {
            picker.SelectedTime = end;
        }
        finally
        {
            _isSyncingFromSettings = false;
        }
    }

    private void StartTimePicker_OnSelectedTimeChanged(object? sender, TimePickerSelectedValueChangedEventArgs e)
    {
        if (!_isSyncingFromSettings && Settings != null && sender is TimePicker { SelectedTime: { } selectedTime })
        {
            Settings.StartTime = selectedTime.ToString(@"hh\:mm\:ss");
        }
    }

    private void EndTimePicker_OnSelectedTimeChanged(object? sender, TimePickerSelectedValueChangedEventArgs e)
    {
        if (!_isSyncingFromSettings && Settings != null && sender is TimePicker { SelectedTime: { } selectedTime })
        {
            Settings.EndTime = selectedTime.ToString(@"hh\:mm\:ss");
        }
    }
}
