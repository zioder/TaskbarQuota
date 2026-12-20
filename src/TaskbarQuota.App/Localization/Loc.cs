using System;
using System.Collections.Generic;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace TaskbarQuota.Localization;

/// <summary>
/// Attached properties for live-updating XAML localization and concise C# resource lookups.
/// Usage in XAML: xmlns:loc="using:TaskbarQuota.Localization", then loc:Loc.Text="Key", loc:Loc.Header="Key", etc.
/// </summary>
public static class Loc
{
    private static readonly object Gate = new();
    private static readonly List<WeakReference<DependencyObject>> Tracked = new();

    public static string Get(string key) => LocalizationService.Get(key);

    public static string Format(string key, params object?[] args) => LocalizationService.Format(key, args);

    public static readonly DependencyProperty TextProperty = Register("Text", ApplyText);
    public static readonly DependencyProperty ContentProperty = Register("Content", ApplyContent);
    public static readonly DependencyProperty HeaderProperty = Register("Header", ApplyHeader);
    public static readonly DependencyProperty DescriptionProperty = Register("Description", ApplyDescription);
    public static readonly DependencyProperty TitleProperty = Register("Title", ApplyTitle);
    public static readonly DependencyProperty ToolTipProperty = Register("ToolTip", ApplyToolTip);
    public static readonly DependencyProperty AutomationNameProperty = Register("AutomationName", ApplyAutomationName);
    public static readonly DependencyProperty PlaceholderProperty = Register("Placeholder", ApplyPlaceholder);
    public static readonly DependencyProperty OnContentProperty = Register("OnContent", ApplyOnContent);
    public static readonly DependencyProperty OffContentProperty = Register("OffContent", ApplyOffContent);

    public static string GetText(DependencyObject obj) => (string)obj.GetValue(TextProperty);
    public static void SetText(DependencyObject obj, string value) => obj.SetValue(TextProperty, value);

    public static string GetContent(DependencyObject obj) => (string)obj.GetValue(ContentProperty);
    public static void SetContent(DependencyObject obj, string value) => obj.SetValue(ContentProperty, value);

    public static string GetHeader(DependencyObject obj) => (string)obj.GetValue(HeaderProperty);
    public static void SetHeader(DependencyObject obj, string value) => obj.SetValue(HeaderProperty, value);

    public static string GetDescription(DependencyObject obj) => (string)obj.GetValue(DescriptionProperty);
    public static void SetDescription(DependencyObject obj, string value) => obj.SetValue(DescriptionProperty, value);

    public static string GetTitle(DependencyObject obj) => (string)obj.GetValue(TitleProperty);
    public static void SetTitle(DependencyObject obj, string value) => obj.SetValue(TitleProperty, value);

    public static string GetToolTip(DependencyObject obj) => (string)obj.GetValue(ToolTipProperty);
    public static void SetToolTip(DependencyObject obj, string value) => obj.SetValue(ToolTipProperty, value);

    public static string GetAutomationName(DependencyObject obj) => (string)obj.GetValue(AutomationNameProperty);
    public static void SetAutomationName(DependencyObject obj, string value) => obj.SetValue(AutomationNameProperty, value);

    public static string GetPlaceholder(DependencyObject obj) => (string)obj.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject obj, string value) => obj.SetValue(PlaceholderProperty, value);

    public static string GetOnContent(DependencyObject obj) => (string)obj.GetValue(OnContentProperty);
    public static void SetOnContent(DependencyObject obj, string value) => obj.SetValue(OnContentProperty, value);

    public static string GetOffContent(DependencyObject obj) => (string)obj.GetValue(OffContentProperty);
    public static void SetOffContent(DependencyObject obj, string value) => obj.SetValue(OffContentProperty, value);

    private static DependencyProperty Register(string name, Action<DependencyObject, string> applier)
        => DependencyProperty.RegisterAttached(
            name,
            typeof(string),
            typeof(Loc),
            new PropertyMetadata(string.Empty, (d, e) =>
            {
                if (e.NewValue is string key && !string.IsNullOrEmpty(key))
                {
                    Track(d);
                    applier(d, LocalizationService.Get(key));
                }
            }));

    private static void Track(DependencyObject target)
    {
        lock (Gate)
        {
            for (int i = Tracked.Count - 1; i >= 0; i--)
            {
                if (!Tracked[i].TryGetTarget(out var existing))
                {
                    Tracked.RemoveAt(i);
                    continue;
                }

                if (ReferenceEquals(existing, target))
                    return;
            }

            Tracked.Add(new WeakReference<DependencyObject>(target));
        }
    }

    internal static void RefreshAll()
    {
        List<DependencyObject> targets;
        lock (Gate)
        {
            targets = new List<DependencyObject>(Tracked.Count);
            for (int i = Tracked.Count - 1; i >= 0; i--)
            {
                if (Tracked[i].TryGetTarget(out var target))
                    targets.Add(target);
                else
                    Tracked.RemoveAt(i);
            }
        }

        foreach (var target in targets)
        {
            var dq = target.DispatcherQueue;
            if (dq is null || dq.HasThreadAccess)
            {
                ApplyAllProperties(target);
            }
            else
            {
                dq.TryEnqueue(() => ApplyAllProperties(target));
            }
        }
    }

    private static void ApplyAllProperties(DependencyObject d)
    {
        ApplyIfSet(d, TextProperty, ApplyText);
        ApplyIfSet(d, ContentProperty, ApplyContent);
        ApplyIfSet(d, HeaderProperty, ApplyHeader);
        ApplyIfSet(d, DescriptionProperty, ApplyDescription);
        ApplyIfSet(d, TitleProperty, ApplyTitle);
        ApplyIfSet(d, ToolTipProperty, ApplyToolTip);
        ApplyIfSet(d, AutomationNameProperty, ApplyAutomationName);
        ApplyIfSet(d, PlaceholderProperty, ApplyPlaceholder);
        ApplyIfSet(d, OnContentProperty, ApplyOnContent);
        ApplyIfSet(d, OffContentProperty, ApplyOffContent);
    }

    private static void ApplyIfSet(DependencyObject d, DependencyProperty prop, Action<DependencyObject, string> applier)
    {
        if (d.GetValue(prop) is string key && !string.IsNullOrEmpty(key))
            applier(d, LocalizationService.Get(key));
    }

    private static void ApplyText(DependencyObject d, string value)
    {
        switch (d)
        {
            case TextBlock tb:
                tb.Text = value;
                break;
            case Run run:
                run.Text = value;
                break;
            case SelectorBarItem sbi:
                sbi.Text = value;
                break;
            case MenuFlyoutItem mfi:
                mfi.Text = value;
                break;
        }
    }

    private static void ApplyContent(DependencyObject d, string value)
    {
        if (d is ContentControl cc)
            cc.Content = value;
    }

    private static void ApplyHeader(DependencyObject d, string value)
    {
        switch (d)
        {
            case SettingsCard card:
                card.Header = value;
                break;
            case SettingsExpander expander:
                expander.Header = value;
                break;
            case ToggleSwitch toggle:
                toggle.Header = value;
                break;
            case ComboBox combo:
                combo.Header = value;
                break;
            case TextBox textBox:
                textBox.Header = value;
                break;
            case PasswordBox passwordBox:
                passwordBox.Header = value;
                break;
            case NumberBox numberBox:
                numberBox.Header = value;
                break;
        }
    }

    private static void ApplyDescription(DependencyObject d, string value)
    {
        switch (d)
        {
            case SettingsCard card:
                card.Description = value;
                break;
            case SettingsExpander expander:
                expander.Description = value;
                break;
        }
    }

    private static void ApplyTitle(DependencyObject d, string value)
    {
        switch (d)
        {
            case InfoBar infoBar:
                infoBar.Title = value;
                break;
            case TeachingTip tip:
                tip.Title = value;
                break;
            case ContentDialog dialog:
                dialog.Title = value;
                break;
        }
    }

    private static void ApplyToolTip(DependencyObject d, string value)
        => ToolTipService.SetToolTip(d, value);

    private static void ApplyAutomationName(DependencyObject d, string value)
        => AutomationProperties.SetName(d, value);

    private static void ApplyPlaceholder(DependencyObject d, string value)
    {
        switch (d)
        {
            case TextBox textBox:
                textBox.PlaceholderText = value;
                break;
            case PasswordBox passwordBox:
                passwordBox.PlaceholderText = value;
                break;
            case ComboBox combo:
                combo.PlaceholderText = value;
                break;
        }
    }

    private static void ApplyOnContent(DependencyObject d, string value)
    {
        if (d is ToggleSwitch toggle)
            toggle.OnContent = value;
    }

    private static void ApplyOffContent(DependencyObject d, string value)
    {
        if (d is ToggleSwitch toggle)
            toggle.OffContent = value;
    }
}
