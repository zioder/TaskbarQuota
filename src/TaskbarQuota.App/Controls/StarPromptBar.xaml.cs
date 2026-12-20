using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TaskbarQuota.Localization;
using TaskbarQuota.Services;
using Windows.System;

namespace TaskbarQuota.Controls;

/// <summary>Nudge asking for a GitHub star; optionally yields to the update bar when one is showing.</summary>
public sealed partial class StarPromptBar : UserControl
{
  private readonly UpdateAvailabilityService _updates = UpdateAvailabilityService.Instance;
  private bool _thanking;
  private static bool _remoteChecked;

  /// <summary>When true, hides while an update banner is visible (used in the compact flyout).</summary>
  public bool YieldToUpdateBanner { get; set; } = true;

  public StarPromptBar()
  {
    InitializeComponent();
    Visibility = Visibility.Collapsed;
    Loaded += OnLoaded;
    Unloaded += OnUnloaded;
  }

  private void OnLoaded(object sender, RoutedEventArgs e)
  {
    _updates.Changed += OnStateChanged;
    GitHubStarService.Changed += OnStateChanged;
    ApplyVisibility();
  }

  private void OnUnloaded(object sender, RoutedEventArgs e)
  {
    _updates.Changed -= OnStateChanged;
    GitHubStarService.Changed -= OnStateChanged;
  }

  private void OnStateChanged() =>
      _ = DispatcherQueue.TryEnqueue(ApplyVisibility);

  private bool ShouldYieldToUpdateBanner() => YieldToUpdateBanner && _updates.IsBannerVisible;

  private async void ApplyVisibility()
  {
    if (_thanking)
      return;

    if (ShouldYieldToUpdateBanner() || !GitHubStarService.ShouldPrompt())
    {
      Visibility = Visibility.Collapsed;
      return;
    }

    // Ask GitHub once per session so an account that already starred (e.g. on github.com)
    // never sees the prompt. A star found here marks it locally and raises Changed.
    if (!_remoteChecked)
    {
      _remoteChecked = true;
      if (await GitHubStarService.IsStarredAsync() == true)
      {
        Visibility = Visibility.Collapsed;
        return;
      }
      if (ShouldYieldToUpdateBanner() || !GitHubStarService.ShouldPrompt())
        return;
    }

    Visibility = Visibility.Visible;
  }

  private async void StarButton_Click(object sender, RoutedEventArgs e)
  {
    if (_thanking)
      return;

    // Set before the call: a successful star raises Changed, which must not hide the bar mid-thanks.
    _thanking = true;
    DismissButton.IsEnabled = false;
    SnoozeButton.IsEnabled = false;
    StarButtonText.Text = Loc.Get("Settings_Star_Starring");

    var result = await GitHubStarService.StarAsync();
    if (result == GitHubStarResult.Starred)
    {
      StatusText.Text = Loc.Get("Settings_Star_ThanksHeader");
      SubtitleText.Visibility = Visibility.Collapsed;
      StarButtonText.Text = Loc.Get("Star_Starred");
      DismissButton.Visibility = Visibility.Collapsed;
      SnoozeButton.Visibility = Visibility.Collapsed;
      FillStarStoryboard.Begin();
      await Task.Delay(TimeSpan.FromSeconds(2.5));

      FadeOutStoryboard.Begin();
      await Task.Delay(TimeSpan.FromMilliseconds(300));
      Visibility = Visibility.Collapsed;
      return;
    }

    // No signed-in gh CLI: open the repo so the user can star it there, and snooze rather than
    // permanently dismissing in case they closed the tab before starring.
    _thanking = false;
    DismissButton.IsEnabled = true;
    SnoozeButton.IsEnabled = true;
    StarButtonText.Text = Loc.Get("Settings_Star_Button");
    _ = Launcher.LaunchUriAsync(GitHubStarService.RepoUri);
    GitHubStarService.SnoozePrompt();
  }

  private void SnoozeButton_Click(object sender, RoutedEventArgs e) =>
      GitHubStarService.SnoozePrompt();

  private void DismissButton_Click(object sender, RoutedEventArgs e) =>
      GitHubStarService.DismissPrompt();
}
