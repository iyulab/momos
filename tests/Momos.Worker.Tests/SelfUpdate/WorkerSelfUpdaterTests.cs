using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Momos.Worker.Execution;
using Momos.Worker.SelfUpdate;

namespace Momos.Worker.Tests.SelfUpdate;

public sealed class WorkerSelfUpdaterTests : IDisposable
{
    private readonly string _installRoot = Directory.CreateTempSubdirectory("momos-worker-selfupdate-test").FullName;

    public void Dispose() => Directory.Delete(_installRoot, recursive: true);

    private static byte[] BuildZipAsset(string entryContent)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("Momos.Worker.exe");
            using var writer = new StreamWriter(entry.Open());
            writer.Write(entryContent);
        }
        return ms.ToArray();
    }

    /// <summary>What the release workflow packs for Linux: a gzip-compressed tar whose binary is executable.</summary>
    private static byte[] BuildTarGzAsset(string entryContent)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./Momos.Worker")
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(entryContent)),
            });
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Serves one release the way github.com does: the "latest" page redirects to the release's own
    /// address, and each file sits at an address made of the tag and the file name.
    /// </summary>
    private sealed class FakeGitHubHandler(string tagName, byte[] asset, string assetName = "momos-worker-win-x64.zip", string? checksum = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string releases = "https://github.com/iyulab/momos/releases";
            var url = request.RequestUri!.AbsoluteUri;
            HttpContent content = url == $"{releases}/latest" ? new ByteArrayContent([])
                : url == $"{releases}/download/{tagName}/{assetName}" ? new ByteArrayContent(asset)
                : url == $"{releases}/download/{tagName}/{assetName}.sha256" ? new StringContent($"{checksum ?? Convert.ToHexString(SHA256.HashData(asset)).ToLowerInvariant()}  {assetName}")
                : throw new InvalidOperationException($"Unexpected request: {url}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content,
                RequestMessage = url.EndsWith("/latest", StringComparison.Ordinal) ? new(request.Method, $"{releases}/tag/{tagName}") : request,
            });
        }
    }

    [Fact]
    public async Task StageUpdateAsync_WithoutATargetVersion_TakesTheLatestRelease()
    {
        var updater = new WorkerSelfUpdater(
            new HttpClient(new FakeGitHubHandler("worker-v0.2.0", BuildZipAsset("v0.2.0 binary"))),
            Options.Create(new WorkerSelfUpdateOptions { Repo = "iyulab/momos", InstallRoot = _installRoot, Rid = "win-x64" }),
            NullLogger<WorkerSelfUpdater>.Instance);

        await updater.StageUpdateAsync(null, CancellationToken.None);

        await AssertCurrentResolvesToAsync("0.2.0", "v0.2.0 binary");
    }

    [Fact]
    public async Task StageUpdateAsync_UnpacksTheLinuxArchive_NextToTheInstalledVersions()
    {
        var updater = new WorkerSelfUpdater(
            new HttpClient(new FakeGitHubHandler("worker-v0.2.0", BuildTarGzAsset("v0.2.0 binary"), "momos-worker-linux-x64.tar.gz")),
            Options.Create(new WorkerSelfUpdateOptions { Repo = "iyulab/momos", InstallRoot = _installRoot, Rid = "linux-x64" }),
            NullLogger<WorkerSelfUpdater>.Instance);

        await updater.StageUpdateAsync("0.2.0", CancellationToken.None);

        var binary = Path.Combine(_installRoot, "current", "Momos.Worker");
        Assert.Equal("v0.2.0 binary", await File.ReadAllTextAsync(binary, TestContext.Current.CancellationToken));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(binary).HasFlag(UnixFileMode.UserExecute));
        }

        Assert.Equal(["0.2.0"], Directory.GetDirectories(Path.Combine(_installRoot, "installs")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task StageUpdateAsync_WithValidChecksum_SwapsCurrentPointerAndReSwapsOnASubsequentUpdate()
    {
        var updater1 = new WorkerSelfUpdater(
            new HttpClient(new FakeGitHubHandler("worker-v0.2.0", BuildZipAsset("v0.2.0 binary"))),
            Options.Create(new WorkerSelfUpdateOptions { Repo = "iyulab/momos", InstallRoot = _installRoot, Rid = "win-x64" }),
            NullLogger<WorkerSelfUpdater>.Instance);

        await updater1.StageUpdateAsync("0.2.0", CancellationToken.None);

        await AssertCurrentResolvesToAsync("0.2.0", "v0.2.0 binary");

        // Re-swap onto a second, newer version — Directory.CreateSymbolicLink always creates a
        // directory-type reparse point, so "current" always reports Directory.Exists == true;
        // deleting it with File.Delete (rather than Directory.Delete) throws
        // UnauthorizedAccessException, which would make every update after the first fail
        // forever. That regression is exactly what this second stage call catches.
        var updater2 = new WorkerSelfUpdater(
            new HttpClient(new FakeGitHubHandler("worker-v0.3.0", BuildZipAsset("v0.3.0 binary"))),
            Options.Create(new WorkerSelfUpdateOptions { Repo = "iyulab/momos", InstallRoot = _installRoot, Rid = "win-x64" }),
            NullLogger<WorkerSelfUpdater>.Instance);

        await updater2.StageUpdateAsync("0.3.0", CancellationToken.None);

        await AssertCurrentResolvesToAsync("0.3.0", "v0.3.0 binary");
        // The scratch name the swap builds the new pointer under is not left behind: a stale one
        // would have to be cleaned up by the next swap before it could create its own.
        Assert.False(Directory.Exists(StagedLinkPath), "the staging pointer outlived the swap");
    }

    [Fact]
    public async Task StageUpdateAsync_WithALeftoverStagingPointer_ClearsItAndStillSwaps()
    {
        await StageAsync("0.2.0");
        await AssertCurrentResolvesToAsync("0.2.0", "v0.2.0 binary");

        // What an interrupted swap leaves behind — the new pointer created, the rename onto
        // "current" never reached.
        Directory.CreateSymbolicLink(StagedLinkPath, Path.Combine(_installRoot, "installs", "0.2.0"));

        await StageAsync("0.3.0");

        await AssertCurrentResolvesToAsync("0.3.0", "v0.3.0 binary");
        Assert.False(Directory.Exists(StagedLinkPath), "the staging pointer outlived the swap");
    }

    [Fact]
    public async Task StageUpdateAsync_WhenTheNewPointerCannotBeCreated_LeavesTheOldOneServing()
    {
        await StageAsync("0.2.0");
        await AssertCurrentResolvesToAsync("0.2.0", "v0.2.0 binary");

        // Stands in for the real reason creating the pointer fails on Windows — the privilege a
        // symbolic link needs is not granted by default. Either way the swap cannot produce a new
        // pointer, and the question this asserts is what happens to the old one when it can't.
        await File.WriteAllTextAsync(StagedLinkPath, "occupied", TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<IOException>(() => StageAsync("0.3.0"));

        // Untouched, so the version that was running keeps running. Losing it instead would leave
        // the machine with nothing to launch and no way back short of reinstalling.
        await AssertCurrentResolvesToAsync("0.2.0", "v0.2.0 binary");
    }

    [Fact]
    public async Task UpdateAsync_WhenDisabled_StagesNothingAndSaysSoOncePerVersion()
    {
        var logger = new RecordingLogger();
        var updater = new WorkerSelfUpdater(
            // Any request at all is a failure here: being switched off has to mean nothing was
            // fetched, not that the result was discarded after the fact.
            new HttpClient(new UnreachableHandler()),
            Options.Create(new WorkerSelfUpdateOptions { Enabled = false, Repo = "iyulab/momos", InstallRoot = _installRoot, Rid = "win-x64" }),
            logger);

        await updater.UpdateAsync("0.2.0", CancellationToken.None);
        await updater.UpdateAsync("0.2.0", CancellationToken.None);

        Assert.False(Directory.Exists(Path.Combine(_installRoot, "installs")));
        // The caller asks again every poll interval, so repeating the same notice would bury it.
        var warning = Assert.Single(logger.Messages, m => m.Level == LogLevel.Warning);
        Assert.Contains("0.2.0", warning.Message);

        // A different version is new information, so it is worth saying again.
        await updater.UpdateAsync("0.3.0", CancellationToken.None);

        Assert.Equal(2, logger.Messages.Count(m => m.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task UpdateAsync_WhenStagingFails_LetsTheFailureReachTheCaller()
    {
        var updater = new WorkerSelfUpdater(
            new HttpClient(new FakeGitHubHandler("worker-v0.2.0", BuildZipAsset("corrupted"), checksum: new string('0', 64))),
            Options.Create(new WorkerSelfUpdateOptions { Enabled = true, Repo = "iyulab/momos", InstallRoot = _installRoot, Rid = "win-x64" }),
            NullLogger<WorkerSelfUpdater>.Instance);

        // Handling it here instead would leave the caller's consecutive-failure counter at zero,
        // and every retry would keep logging an error and hitting the release API indefinitely.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => updater.UpdateAsync("0.2.0", CancellationToken.None));
    }

    private string StagedLinkPath => Path.Combine(_installRoot, "current.new");

    private Task StageAsync(string version)
    {
        var updater = new WorkerSelfUpdater(
            new HttpClient(new FakeGitHubHandler($"worker-v{version}", BuildZipAsset($"v{version} binary"))),
            Options.Create(new WorkerSelfUpdateOptions { Repo = "iyulab/momos", InstallRoot = _installRoot, Rid = "win-x64" }),
            NullLogger<WorkerSelfUpdater>.Instance);

        return updater.StageUpdateAsync(version, CancellationToken.None);
    }

    /// <summary>Captures each formatted log message so a test can assert on what did (or did not) reach the log.</summary>
    private sealed class RecordingLogger : ILogger<WorkerSelfUpdater>
    {
        public List<(LogLevel Level, string Message)> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception)));
    }

    private sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"No request should have been made, but one went to {request.RequestUri}");
    }

    /// <summary>Verifies "current" is actually a symlink pointing at installs/&lt;version&gt;
    /// (not just that some path exists somewhere), and that reading through it reaches the
    /// staged file with the expected content.</summary>
    private async Task AssertCurrentResolvesToAsync(string version, string expectedContent)
    {
        var currentLink = Path.Combine(_installRoot, "current");
        var expectedTarget = Path.Combine(_installRoot, "installs", version);

        var resolved = Directory.ResolveLinkTarget(currentLink, returnFinalTarget: true);
        Assert.NotNull(resolved);
        Assert.Equal(
            Path.GetFullPath(expectedTarget).TrimEnd(Path.DirectorySeparatorChar),
            resolved!.FullName.TrimEnd(Path.DirectorySeparatorChar));

        var resolvedFile = Path.Combine(currentLink, "Momos.Worker.exe");
        Assert.Equal(expectedContent, await File.ReadAllTextAsync(resolvedFile));
    }

    [Fact]
    public async Task StageUpdateAsync_WithChecksumMismatch_LeavesNoInstallsDirAndThrows()
    {
        var zipBytes = BuildZipAsset("corrupted");
        // handler가 돌려주는 sha256은 실제 zipBytes 해시와 다르게 만든다 — 의도적 불일치.
        var handler = new FakeGitHubHandler("worker-v0.2.0", zipBytes, checksum: new string('0', 64));
        var httpClient = new HttpClient(handler);
        var updater = new WorkerSelfUpdater(
            httpClient,
            Options.Create(new WorkerSelfUpdateOptions { Repo = "iyulab/momos", InstallRoot = _installRoot, Rid = "win-x64" }),
            NullLogger<WorkerSelfUpdater>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => updater.StageUpdateAsync("0.2.0", CancellationToken.None));

        Assert.False(Directory.Exists(Path.Combine(_installRoot, "installs", "0.2.0")));
    }
}
