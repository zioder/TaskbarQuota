using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskbarQuota.Services;
using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.ViewModels
{
    public sealed partial class ProviderSettingItemViewModel : ObservableObject
    {
        public ProviderId Id { get; }
        public string DisplayName { get; }

        [ObservableProperty] public partial bool IsDashboardVisible { get; set; }
        [ObservableProperty] public partial bool IsWidgetVisible { get; set; }
        [ObservableProperty] public partial bool IsPinned { get; set; }

        public string StatusText { get; private set; }

        public ProviderSettingItemViewModel(
            ProviderId id,
            string displayName,
            bool dashboardVisible,
            bool widgetVisible,
            bool pinned,
            string statusText)
        {
            Id = id;
            DisplayName = displayName;
            IsDashboardVisible = dashboardVisible;
            IsWidgetVisible = widgetVisible;
            IsPinned = pinned;
            StatusText = statusText;
        }

        public void UpdateStatus(string statusText)
        {
            StatusText = statusText;
            OnPropertyChanged(nameof(StatusText));
        }
    }
    public enum CredentialKind { ApiKey, Cookie }

    public sealed partial class ProviderCredentialViewModel : ObservableObject
    {
        private readonly ProviderId _id;

        public ProviderId Id => _id;
        public string Title { get; }
        public string Description { get; }
        public CredentialKind Kind { get; }
        public string ApiKeyHeader { get; }

        [ObservableProperty] public partial string ApiKey { get; set; }
        [ObservableProperty] public partial string CookieHeader { get; set; }
        [ObservableProperty] public partial string WorkspaceId { get; set; }
        [ObservableProperty] public partial bool Saved { get; set; }

        public bool IsApiKey => Kind == CredentialKind.ApiKey;
        public bool IsCookie => Kind == CredentialKind.Cookie;

        public Microsoft.UI.Xaml.Visibility ApiKeyVisibility => IsApiKey ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        public Microsoft.UI.Xaml.Visibility CookieVisibility => IsCookie ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        public Microsoft.UI.Xaml.Visibility SavedVisibility => Saved ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

        partial void OnSavedChanged(bool value) => OnPropertyChanged(nameof(SavedVisibility));

        public ProviderCredentialViewModel(ProviderId id, string title, string description, CredentialKind kind,
            string apiKeyHeader = "")
        {
            _id = id;
            Title = title;
            Description = description;
            Kind = kind;
            ApiKeyHeader = apiKeyHeader;

            var e = CredentialStore.Instance.For(id);
            ApiKey = e.ApiKey ?? "";
            CookieHeader = e.CookieHeader ?? "";
            WorkspaceId = e.WorkspaceId ?? "";
        }

        [RelayCommand]
        private void Save()
        {
            var e = CredentialStore.Instance.For(_id);
            e.ApiKey = string.IsNullOrWhiteSpace(ApiKey) ? null : ApiKey.Trim();
            var cookieInput = string.IsNullOrWhiteSpace(CookieHeader) ? null : CookieHeader.Trim();
            bool isOpenCode = _id is ProviderId.OpenCode;
            var normalizedCookie = isOpenCode
                ? CookieHelper.NormalizeCookieHeader(cookieInput)
                : cookieInput;
            e.CookieHeader = isOpenCode ? normalizedCookie : cookieInput;
            if (isOpenCode)
                CookieHeader = normalizedCookie ?? "";
            e.WorkspaceId = string.IsNullOrWhiteSpace(WorkspaceId) ? null : WorkspaceId.Trim();
            CredentialStore.Instance.Save();
            Saved = true;
        }
    }

    public sealed partial class SettingsViewModel : ObservableObject
    {
        public ObservableCollection<ProviderSettingItemViewModel> Providers { get; } = new();

        public void ReloadProviders()
        {
            Providers.Clear();
            foreach (var provider in UsageCoordinator.Instance.Service.All)
            {
                string status = GetProviderStatus(provider.Id);

                Providers.Add(new ProviderSettingItemViewModel(
                    provider.Id,
                    provider.DisplayName,
                    WidgetSettingsService.IsProviderDashboardVisible(provider.Id),
                    WidgetSettingsService.IsProviderVisible(provider.Id),
                    WidgetSettingsService.IsProviderPinned(provider.Id),
                    status));
            }
        }

        internal static string GetProviderStatus(ProviderId id)
        {
            if (id == ProviderId.Gemini)
            {
                if (!GeminiWebSettingsService.IsAuthorized)
                    return "Firefox access off";
                if (string.IsNullOrWhiteSpace(GeminiWebSettingsService.ProfileId))
                    return "Select Firefox profile";
                return "Configured";
            }

            return ProviderDiscoveryService.IsConfigured(id)
                ? "Configured"
                : ProviderDiscoveryService.IsProbed(id)
                    ? ProviderInstallDetector.IsInstalled(id) ? "Waiting for app" : "Not set up"
                    : "Unknown";
        }

        public string RefreshProviderStatus(ProviderId id)
        {
            string status = GetProviderStatus(id);
            foreach (var item in Providers)
                if (item.Id == id)
                    item.UpdateStatus(status);
            return status;
        }

        public void ApplyDashboardVisibility(ProviderSettingItemViewModel item, bool visible)
        {
            if (visible)
            {
                ProviderDiscoveryService.EnableProvider(item.Id);
            }
            else
            {
                ProviderDiscoveryService.DisableProvider(item.Id);
                UsageCoordinator.Instance.InvalidateProvider(item.Id);
            }

            // Enable/DisableProvider also flips widget visibility (and a pin rides on that), so refresh
            // all three so the toggles reflect reality.
            item.IsDashboardVisible = WidgetSettingsService.IsProviderDashboardVisible(item.Id);
            item.IsWidgetVisible = WidgetSettingsService.IsProviderVisible(item.Id);
            item.IsPinned = WidgetSettingsService.IsProviderPinned(item.Id);
        }

        public void ApplyWidgetVisibility(ProviderSettingItemViewModel item, bool visible)
        {
            ProviderDiscoveryService.SetWidgetVisibilityPreference(item.Id, visible);
            item.IsWidgetVisible = WidgetSettingsService.IsProviderVisible(item.Id);
            // Hiding a provider from the widget drops its pin.
            item.IsPinned = WidgetSettingsService.IsProviderPinned(item.Id);
        }

        public void ApplyPinned(ProviderSettingItemViewModel item, bool pinned)
        {
            if (pinned)
                ProviderDiscoveryService.SetWidgetVisibilityPreference(item.Id, true);
            WidgetSettingsService.SetProviderPinned(item.Id, pinned);
            item.IsPinned = WidgetSettingsService.IsProviderPinned(item.Id);
            // Pinning implies widget-visible, so reflect the possibly-flipped widget toggle.
            item.IsWidgetVisible = WidgetSettingsService.IsProviderVisible(item.Id);
        }
    }
}
