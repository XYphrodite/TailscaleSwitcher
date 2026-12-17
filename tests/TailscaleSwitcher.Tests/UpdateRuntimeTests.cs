using TailscaleSwitcher.Update;
using Xunit;

namespace TailscaleSwitcher.Tests;

public class UpdateRuntimeTests
{
    private sealed class FakeReleaseSource(ReleaseDescriptor release) : IReleaseSource
    {
        public bool DownloadCalled { get; private set; }

        public Task<ReleaseDescriptor> ResolveAsync(string? tag, CancellationToken cancellationToken) =>
            Task.FromResult(release);

        public Task DownloadAsync(Uri url, string destinationPath, CancellationToken cancellationToken, Action<long, long?>? onProgress = null)
        {
            DownloadCalled = true;
            throw new InvalidOperationException("Download should not have been called.");
        }

        public Task<string> ReadTextAsync(Uri url, CancellationToken cancellationToken) =>
            Task.FromResult("");
    }

    private sealed class NoopReplacer : IExecutableReplacer
    {
        public string Replace(string currentPath, string stagedPath) => currentPath + ".old";
        public void Restore(string retiredPath, string currentPath) { }
        public int RemoveRetiredCopies(string currentPath) => 0;
    }

    [Fact]
    public void FindInstalledVersions_MatchesMajorFromSharedDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tss-rt-" + Guid.NewGuid().ToString("N"));
        try
        {
            var shared = Path.Combine(dir, "shared", DotNetRuntimeChecker.DesktopFrameworkName);
            Directory.CreateDirectory(Path.Combine(shared, "8.0.15"));
            Directory.CreateDirectory(Path.Combine(shared, "10.0.12"));
            Directory.CreateDirectory(Path.Combine(shared, "10.0.0-rc.2"));
            Directory.CreateDirectory(Path.Combine(shared, "not-a-version"));

            Assert.False(DotNetRuntimeChecker.IsDesktopRuntimeInstalled(9, [dir]));
            Assert.True(DotNetRuntimeChecker.IsDesktopRuntimeInstalled(10, [dir]));
            var v10 = DotNetRuntimeChecker.FindInstalledVersions(10, [dir]);
            Assert.Contains("10.0.12", v10);
            Assert.Contains("10.0.0-rc.2", v10);
            Assert.DoesNotContain("8.0.15", v10);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ParseListRuntimesOutput_ExtractsDesktopMajor()
    {
        const string output = """
            Microsoft.AspNetCore.App 10.0.12 [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]
            Microsoft.NETCore.App 10.0.12 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]
            Microsoft.WindowsDesktop.App 8.0.10 [C:\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App]
            Microsoft.WindowsDesktop.App 10.0.12 [C:\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App]
            """;

        Assert.Equal(["10.0.12"], DotNetRuntimeChecker.ParseListRuntimesOutput(output, 10));
        Assert.Equal(["8.0.10"], DotNetRuntimeChecker.ParseListRuntimesOutput(output, 8));
        Assert.Empty(DotNetRuntimeChecker.ParseListRuntimesOutput(output, 11));
    }

    [Fact]
    public void TryDetectMissingDesktopRuntimeMajor_ParsesApphostStderr()
    {
        const string stderr = """
            You must install or update .NET to run this application.
            Framework: 'Microsoft.WindowsDesktop.App', version '11.0.0' (x64)
            """;

        Assert.True(DotNetRuntimeChecker.TryDetectMissingDesktopRuntimeMajor(stderr, out var major));
        Assert.Equal(11, major);

        Assert.False(DotNetRuntimeChecker.TryDetectMissingDesktopRuntimeMajor("some other error", out _));
    }

    [Fact]
    public async Task SelfUpdateService_CheckReportsMissingRuntime_AndApplyBlocksBeforeDownload()
    {
        var release = new ReleaseDescriptor(
            "v0.9.0",
            new ReleaseVersion(0, 9, 0),
            new Uri("https://example.invalid/TailscaleSwitcher-win-x64.zip"),
            new Uri("https://example.invalid/TailscaleSwitcher-win-x64.zip.sha256"));
        var source = new FakeReleaseSource(release);
        var exePath = Path.Combine(Path.GetTempPath(), "TailscaleSwitcher.exe");

        var svc = new SelfUpdateService(
            exePath,
            new ReleaseVersion(0, 8, 0),
            source,
            new NoopReplacer(),
            isDesktopRuntimeInstalled: _ => false);

        var check = await svc.CheckAsync(CancellationToken.None);
        Assert.Equal(SelfUpdateStatus.UpdateAvailable, check.Status);
        Assert.False(check.DesktopRuntimeInstalled);

        var ex = await Assert.ThrowsAsync<MissingDesktopRuntimeException>(() => svc.ApplyAsync(CancellationToken.None));
        Assert.Equal(DotNetRuntimeChecker.RequiredMajor, ex.RequiredMajor);
        Assert.False(source.DownloadCalled);
    }

    [Fact]
    public async Task SelfUpdateService_CheckReportsRuntimeInstalledWhenPresent()
    {
        var release = new ReleaseDescriptor(
            "v0.9.0",
            new ReleaseVersion(0, 9, 0),
            new Uri("https://example.invalid/TailscaleSwitcher-win-x64.zip"),
            new Uri("https://example.invalid/TailscaleSwitcher-win-x64.zip.sha256"));
        var source = new FakeReleaseSource(release);
        var exePath = Path.Combine(Path.GetTempPath(), "TailscaleSwitcher.exe");

        var svc = new SelfUpdateService(
            exePath,
            new ReleaseVersion(0, 8, 0),
            source,
            new NoopReplacer(),
            isDesktopRuntimeInstalled: _ => true);

        var check = await svc.CheckAsync(CancellationToken.None);
        Assert.Equal(SelfUpdateStatus.UpdateAvailable, check.Status);
        Assert.True(check.DesktopRuntimeInstalled);
    }

    [Fact]
    public void VersionBadgeAndTrayLabels_FormatCurrentAndAvailableStates()
    {
        Assert.Equal("v0.8.2", TailscaleSwitcher.MainWindow.FormatVersionBadgeText("0.8.2", null));
        Assert.Equal("Нажмите, чтобы проверить обновления приложения", TailscaleSwitcher.MainWindow.FormatVersionBadgeTooltip("0.8.2", null));
        Assert.Equal("Проверить обновления", TailscaleSwitcher.MainWindow.FormatTrayUpdateLabel(null));

        var next = new ReleaseVersion(0, 8, 3);
        Assert.Equal("Доступна v0.8.3", TailscaleSwitcher.MainWindow.FormatVersionBadgeText("0.8.2", next));
        Assert.Equal("Установлена v0.8.2. Доступна v0.8.3 — нажмите, чтобы обновить", TailscaleSwitcher.MainWindow.FormatVersionBadgeTooltip("0.8.2", next));
        Assert.Equal("Установить обновление (v0.8.3)", TailscaleSwitcher.MainWindow.FormatTrayUpdateLabel(next));
    }

    [Theory]
    [InlineData(System.Windows.Input.Key.F5, System.Windows.Input.ModifierKeys.None, true)]
    [InlineData(System.Windows.Input.Key.F5, System.Windows.Input.ModifierKeys.Control, false)]
    [InlineData(System.Windows.Input.Key.F5, System.Windows.Input.ModifierKeys.Shift, false)]
    [InlineData(System.Windows.Input.Key.F4, System.Windows.Input.ModifierKeys.None, false)]
    public void IsF5RefreshShortcut_MatchesBareF5Only(
        System.Windows.Input.Key key,
        System.Windows.Input.ModifierKeys modifiers,
        bool expected)
    {
        Assert.Equal(expected, TailscaleSwitcher.MainWindow.IsF5RefreshShortcut(key, modifiers));
    }

    [Fact]
    public void DarkMessageDialog_MapsAllKindsAndNullOwnerSafely()
    {
        var info = TailscaleSwitcher.DarkMessageDialog.ResolveSpec(TailscaleSwitcher.AppDialogKind.Info);
        Assert.Equal("#61E8BA", info.BadgeForegroundHex);
        Assert.Equal("i", info.Glyph);
        Assert.Equal("PrimaryButton", info.ConfirmStyleKey);

        var question = TailscaleSwitcher.DarkMessageDialog.ResolveSpec(TailscaleSwitcher.AppDialogKind.Question);
        Assert.Equal("?", question.Glyph);
        Assert.Equal("PrimaryButton", question.ConfirmStyleKey);

        var warning = TailscaleSwitcher.DarkMessageDialog.ResolveSpec(TailscaleSwitcher.AppDialogKind.Warning);
        Assert.Equal("#FFD166", warning.BadgeForegroundHex);
        Assert.Equal("WarningButton", warning.ConfirmStyleKey);

        var danger = TailscaleSwitcher.DarkMessageDialog.ResolveSpec(TailscaleSwitcher.AppDialogKind.Danger);
        Assert.Equal("#FF8A80", danger.BadgeForegroundHex);
        Assert.Equal("DangerButton", danger.ConfirmStyleKey);

        Assert.Null(TailscaleSwitcher.DarkMessageDialog.ResolveOwner(null));
    }
}
