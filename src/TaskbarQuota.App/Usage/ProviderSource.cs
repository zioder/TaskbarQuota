using TaskbarQuota.Localization;

namespace TaskbarQuota.Usage
{
    public enum ProviderSourceKind
    {
        Unknown,
        Browser,
        DesktopApp,
        Cli,
        HostApp,
    }

    public sealed record ProviderSource(
        ProviderSourceKind Kind,
        string? Name = null,
        string? IconKey = null)
    {
        public static ProviderSource Unknown { get; } = new(ProviderSourceKind.Unknown);

        public bool IsKnown => Kind != ProviderSourceKind.Unknown;

        public string DisplayName => string.IsNullOrWhiteSpace(Name)
            ? Kind switch
            {
                ProviderSourceKind.Browser => Loc.Get("Card_SourceBrowser"),
                ProviderSourceKind.DesktopApp => Loc.Get("Card_SourceDesktopApp"),
                ProviderSourceKind.Cli => Loc.Get("Card_SourceTerminal"),
                ProviderSourceKind.HostApp => Loc.Get("Card_SourceHostApp"),
                _ => string.Empty,
            }
            : Name!;

        public string SourceText => IsKnown ? Loc.Format("Card_DetectedVia", DisplayName) : string.Empty;
        public string ShortViaText => IsKnown ? Loc.Format("Card_ViaSource", DisplayName) : string.Empty;
    }
}
