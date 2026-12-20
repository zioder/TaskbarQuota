using TaskbarQuota.Usage;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Tests;

public class EndpointUrlValidatorTests
{
    [Theory]
    [InlineData("https://chatgpt.com/backend-api", "https://chatgpt.com/backend-api")]
    [InlineData("https://chatgpt.com/backend-api/", "https://chatgpt.com/backend-api")]
    [InlineData("https://sub.chatgpt.com/backend-api", "https://sub.chatgpt.com/backend-api")]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com/v1")]
    [InlineData("https://chat.openai.com/backend-api", "https://chat.openai.com/backend-api")]
    [InlineData("https://chatgpt.com:443/backend-api", "https://chatgpt.com/backend-api")]
    public void TryValidateProviderBaseUrl_AllowsOfficialCodexUrls(string input, string expected)
    {
        Assert.True(EndpointUrlValidator.TryValidateProviderBaseUrl(
            input, EndpointUrlValidator.CodexAllowedHosts, out var validated));
        Assert.Equal(expected, validated);
    }

    [Theory]
    [InlineData("https://server.codeium.com", "https://server.codeium.com")]
    [InlineData("https://api.codeium.com/", "https://api.codeium.com")]
    [InlineData("https://api.windsurf.com", "https://api.windsurf.com")]
    [InlineData("https://app.devin.ai/api", "https://app.devin.ai/api")]
    [InlineData("https://api.cognition.ai", "https://api.cognition.ai")]
    public void TryValidateProviderBaseUrl_AllowsOfficialDevinUrls(string input, string expected)
    {
        Assert.True(EndpointUrlValidator.TryValidateProviderBaseUrl(
            input, EndpointUrlValidator.DevinAllowedHosts, out var validated));
        Assert.Equal(expected, validated);
    }

    [Theory]
    [InlineData("https://api.z.ai", "https://api.z.ai")]
    [InlineData("https://api.z.ai/api/monitor/usage/quota/limit", "https://api.z.ai/api/monitor/usage/quota/limit")]
    [InlineData("https://open.bigmodel.cn/api/monitor/usage/quota/limit", "https://open.bigmodel.cn/api/monitor/usage/quota/limit")]
    public void TryValidateProviderBaseUrl_AllowsOfficialZaiUrls(string input, string expected)
    {
        Assert.True(EndpointUrlValidator.TryValidateProviderBaseUrl(
            input, EndpointUrlValidator.ZaiAllowedHosts, out var validated));
        Assert.Equal(expected, validated);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://chatgpt.com/backend-api")]
    [InlineData("http://127.0.0.1:8080/backend-api")]
    [InlineData("http://localhost:8080/backend-api")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-msdt:/id PCWDiagnostic")]
    [InlineData("https://chatgpt.com@evil.com/backend-api")]
    [InlineData("https://user:pass@chatgpt.com/backend-api")]
    [InlineData("https://evilchatgpt.com/backend-api")]
    [InlineData("https://chatgpt.com.evil.com/backend-api")]
    [InlineData("https://chatgpt.com\\@evil.com/backend-api")]
    [InlineData("https://evil.example/backend-api")]
    [InlineData("https://chatgpt.com/backend-api?redirect=https://evil.com")]
    [InlineData("https://chatgpt.com/backend-api?")]
    [InlineData("https://chatgpt.com/backend-api#frag")]
    [InlineData("https://chatgpt.com/backend-api#")]
    [InlineData("https://chatgpt.com:8443/backend-api")]
    [InlineData("https://127.0.0.1/backend-api")]
    public void TryValidateProviderBaseUrl_RejectsUnsafeOrUntrustedCodexUrls(string? input)
    {
        Assert.False(EndpointUrlValidator.TryValidateProviderBaseUrl(
            input, EndpointUrlValidator.CodexAllowedHosts, out _));
    }

    [Theory]
    [InlineData("https://chatgpt.com/codex/settings/usage")]
    [InlineData("https://claude.ai/new#settings/usage")]
    [InlineData("https://grok.com/?_s=usage")]
    [InlineData("https://github.com/zioder/TaskbarQuota/releases/latest")]
    public void TryCreateSafeExternalUri_AllowsValidHttpsUrls(string input)
    {
        Assert.True(EndpointUrlValidator.TryCreateSafeExternalUri(input, out var uri));
        Assert.Equal("https", uri.Scheme);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://chatgpt.com/codex/settings/usage")]
    [InlineData("file:///C:/temp/evil.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-msdt:/id PCWDiagnostic")]
    [InlineData("\\\\evil-server\\share\\file.exe")]
    [InlineData("https://chatgpt.com@evil.com")]
    [InlineData("https://chatgpt.com\\evil")]
    [InlineData("https://chatgpt.com/\nfoo")]
    [InlineData("cmd.exe /c calc")]
    public void TryCreateSafeExternalUri_RejectsUnsafeSchemesAndStrings(string? input)
    {
        Assert.False(EndpointUrlValidator.TryCreateSafeExternalUri(input, out var uri));
        Assert.Null(uri);
    }

    [Fact]
    public void IsAllowedHost_EnforcesExactOrDotSubdomainBoundary()
    {
        var allowed = EndpointUrlValidator.CodexAllowedHosts;

        Assert.True(EndpointUrlValidator.IsAllowedHost("chatgpt.com", allowed));
        Assert.True(EndpointUrlValidator.IsAllowedHost("API.CHATGPT.COM", allowed));
        Assert.True(EndpointUrlValidator.IsAllowedHost("api.openai.com", allowed));

        Assert.False(EndpointUrlValidator.IsAllowedHost("evilchatgpt.com", allowed));
        Assert.False(EndpointUrlValidator.IsAllowedHost("chatgpt.com.evil.com", allowed));
        Assert.False(EndpointUrlValidator.IsAllowedHost("notopenai.com", allowed));
        Assert.False(EndpointUrlValidator.IsAllowedHost("", allowed));
    }

    [Fact]
    public void CodexProvider_ResolveBaseUrl_FallsBackOnTamperedConfig()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tq-codex-url-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var configPath = Path.Combine(tempDir, "config.toml");

        try
        {
            File.WriteAllText(configPath, """chatgpt_base_url = "https://attacker.example/steal" """);
            Assert.Equal("https://chatgpt.com/backend-api", CodexProvider.ResolveBaseUrl(configPath));

            File.WriteAllText(configPath, """chatgpt_base_url = "http://127.0.0.1:9999/backend-api" """);
            Assert.Equal("https://chatgpt.com/backend-api", CodexProvider.ResolveBaseUrl(configPath));

            File.WriteAllText(configPath, """chatgpt_base_url = "https://chatgpt.com@evil.com/backend-api" """);
            Assert.Equal("https://chatgpt.com/backend-api", CodexProvider.ResolveBaseUrl(configPath));

            File.WriteAllText(configPath, """chatgpt_base_url = "https://chat.openai.com" """);
            Assert.Equal("https://chat.openai.com/backend-api", CodexProvider.ResolveBaseUrl(configPath));

            File.WriteAllText(configPath, """chatgpt_base_url = "https://api.openai.com/v1" """);
            Assert.Equal("https://api.openai.com/v1", CodexProvider.ResolveBaseUrl(configPath));

            // Fragment inside quotes must be preserved for validation and rejected rather than truncated.
            File.WriteAllText(configPath, """chatgpt_base_url = "https://chatgpt.com/custom#usage" """);
            Assert.Equal("https://chatgpt.com/backend-api", CodexProvider.ResolveBaseUrl(configPath));

            // Valid quoted URL followed by an inline TOML comment must be accepted.
            File.WriteAllText(configPath, """chatgpt_base_url = "https://chat.openai.com" # custom override""");
            Assert.Equal("https://chat.openai.com/backend-api", CodexProvider.ResolveBaseUrl(configPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("https://server.codeium.com", "https://server.codeium.com")]
    [InlineData("https://api.windsurf.com/", "https://api.windsurf.com")]
    [InlineData("https://app.devin.ai", "https://app.devin.ai")]
    [InlineData("https://evil.example", null)]
    [InlineData("https://codeium.com.evil.example", null)]
    [InlineData("https://server.codeium.com@evil.example", null)]
    [InlineData("http://server.codeium.com", null)]
    public void DevinProvider_CleanApiServerUrl_ValidatesAllowlist(string input, string? expected)
    {
        Assert.Equal(expected, DevinProvider.CleanApiServerUrl(input));
    }

    [Theory]
    [InlineData(null, null, "https://api.z.ai")]
    [InlineData("https://open.bigmodel.cn/api/monitor/usage/quota/limit", null, "https://open.bigmodel.cn/api/monitor/usage/quota/limit")]
    [InlineData(null, "https://api.z.ai/", "https://api.z.ai")]
    [InlineData("https://attacker.example/quota", null, "https://api.z.ai")]
    [InlineData("http://api.z.ai", null, "https://api.z.ai")]
    [InlineData(null, "https://z.ai.attacker.example", "https://api.z.ai")]
    public void ZaiProvider_ResolveBaseUrl_ValidatesEnvUrls(string? quotaUrl, string? apiHost, string expected)
    {
        Assert.Equal(expected, ZaiProvider.ResolveBaseUrl(quotaUrl, apiHost));
    }
}
