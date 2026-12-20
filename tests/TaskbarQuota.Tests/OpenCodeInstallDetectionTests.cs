using System;
using System.IO;
using TaskbarQuota;

namespace TaskbarQuota.Tests;

public sealed class OpenCodeInstallDetectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TaskbarQuota-OpenCode-install-" + Guid.NewGuid());
    private string Profile => Path.Combine(_root, "profile");
    private string Local => Path.Combine(_root, "local");
    private string Roaming => Path.Combine(_root, "roaming");

    [Theory]
    [InlineData("OpenCode", "opencode-desktop.exe")]
    [InlineData("OpenCode", "OpenCode.exe")]
    [InlineData("OpenCode Rune", "opencode-desktop.exe")]
    [InlineData("ai.opencode.desktop", "opencode-desktop.exe")]
    [InlineData("ai.opencode.desktop.dev", "opencode-desktop.exe")]
    [InlineData("@opencode-aidesktop", "OpenCode Beta.exe")]
    public void DesktopExecutableWithoutCliOnPathIsDetected(string folder, string exe)
    {
        CreateFile(Path.Combine(Local, "Programs", folder, exe));

        Assert.True(ProviderInstallDetector.IsOpenCodeInstalledWithoutCli(Profile, Local, Roaming));
    }

    [Theory]
    [InlineData("rune-opencode.stable")]
    [InlineData("rune-opencode.beta")]
    [InlineData("rune-opencode")]
    public void RuneSqliteStateWithoutCliOnPathIsDetected(string folder)
    {
        CreateFile(Path.Combine(Roaming, folder, "opencode.sqlite"));

        Assert.True(ProviderInstallDetector.IsOpenCodeInstalledWithoutCli(Profile, Local, Roaming));
    }

    [Fact]
    public void UnrelatedFilesDoNotCountAsAnInstallation()
    {
        CreateFile(Path.Combine(Local, "Programs", "OtherApp", "app.exe"));
        CreateFile(Path.Combine(Roaming, "OtherApp", "opencode.sqlite"));

        Assert.False(ProviderInstallDetector.IsOpenCodeInstalledWithoutCli(Profile, Local, Roaming));
    }

    private static void CreateFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
