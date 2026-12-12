using TaskbarQuota.Services;

namespace TaskbarQuota.Tests;

public sealed class GitHubStarServiceTests : IDisposable
{
    private readonly string _tempDir;

    public GitHubStarServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tq-star-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void BrandNewUserWaitsForPromptDelayBeforePrompting()
    {
        var start = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        Directory.SetCreationTimeUtc(_tempDir, start.UtcDateTime);

        Assert.False(GitHubStarService.ShouldPrompt(_tempDir, start));
        Assert.False(GitHubStarService.ShouldPrompt(_tempDir, start + TimeSpan.FromDays(2)));
        Assert.True(GitHubStarService.ShouldPrompt(_tempDir, start + GitHubStarService.PromptDelay));
    }

    [Fact]
    public void SnoozeSuppressesPromptUntilWindowExpires()
    {
        var start = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        Directory.SetCreationTimeUtc(_tempDir, start.UtcDateTime);
        var eligible = start + GitHubStarService.PromptDelay;

        Assert.True(GitHubStarService.ShouldPrompt(_tempDir, eligible));

        GitHubStarService.SnoozePrompt(_tempDir, eligible, GitHubStarService.SnoozeDuration);

        Assert.False(GitHubStarService.ShouldPrompt(_tempDir, eligible + TimeSpan.FromDays(1)));
        Assert.False(GitHubStarService.ShouldPrompt(_tempDir, eligible + GitHubStarService.SnoozeDuration - TimeSpan.FromMinutes(1)));
        Assert.True(GitHubStarService.ShouldPrompt(_tempDir, eligible + GitHubStarService.SnoozeDuration));
    }

    [Fact]
    public void DelightTriggerMakesPromptEligibleImmediatelyUnlessDismissedOrStarred()
    {
        var start = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        Directory.SetCreationTimeUtc(_tempDir, start.UtcDateTime);

        Assert.False(GitHubStarService.ShouldPrompt(_tempDir, start));

        File.WriteAllText(Path.Combine(_tempDir, "star-prompt-delight"), "1");
        Assert.True(GitHubStarService.ShouldPrompt(_tempDir, start));

        File.WriteAllText(Path.Combine(_tempDir, "star-prompt-dismissed"), "1");
        Assert.False(GitHubStarService.ShouldPrompt(_tempDir, start + TimeSpan.FromDays(30)));
    }

    [Fact]
    public void StarredMarkerSuppressesPromptPermanently()
    {
        var start = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        Directory.SetCreationTimeUtc(_tempDir, start.UtcDateTime);
        File.WriteAllText(Path.Combine(_tempDir, "github-starred"), "1");

        Assert.False(GitHubStarService.ShouldPrompt(_tempDir, start + TimeSpan.FromDays(30)));
    }
}
