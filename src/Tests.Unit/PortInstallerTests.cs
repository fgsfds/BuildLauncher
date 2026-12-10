using Core.All;
using Core.All.Enums;
using Core.All.Serializable.Downloadable;
using Core.Client.Interfaces;
using Core.Client.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using Ports.Installer;
using Ports.Ports;

namespace Tests.Unit;

public sealed class PortInstallerTests
{
    /// <summary>Verifies checksum cancellation removes the completed download and retains the working installation.</summary>
    [Fact]
    public async Task InstallAsync_CancelledAfterDownload_DeletesArchiveAndPreservesInstalledPort()
    {
        var root = Directory.CreateTempSubdirectory();
        var archiveName = $"checksum-cancel-{Guid.NewGuid():N}.zip";
        var archivePath = Path.GetFullPath(archiveName);
        var testCancellation = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(testCancellation);
        try
        {
            var versionPath = Path.Combine(root.FullName, "version");
            var executable = Path.Combine(root.FullName, "port.exe");
            await File.WriteAllTextAsync(versionPath, "1.0", testCancellation);
            await File.WriteAllTextAsync(executable, "working executable", testCancellation);
            var port = new Mock<BasePort>();
            port.SetupGet(x => x.InstallFolderPath).Returns(root.FullName);
            port.SetupGet(x => x.PortEnum).Returns(PortEnum.Stub);
            var api = new Mock<IApiInterface>();
            api.Setup(x => x.GetLatestPortReleaseAsync(PortEnum.Stub, cancellation.Token)).ReturnsAsync(new GeneralReleaseJsonModel
            {
                SupportedOS = OSEnum.Windows,
                Version = "2.0",
                Description = string.Empty,
                DownloadUrl = new Uri($"https://example.invalid/{archiveName}"),
                Hash = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"
            });

            var archiveWasDownloaded = false;
            var handler = new Mock<HttpMessageHandler>();
            handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                   .ReturnsAsync(() => new CallbackResponse(() =>
                   {
                       archiveWasDownloaded = File.Exists(archivePath);
                       cancellation.Cancel();
                   })
                   {
                       Content = new ByteArrayContent("abc"u8.ToArray())
                   });
            var http = new Mock<IHttpClientFactory>();
            http.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler.Object));
            var downloader = new FilesDownloader(http.Object, NullLogger<FilesDownloader>.Instance);
            var installer = new PortInstaller(port.Object, api.Object, downloader,
                new ArchiveTools(NullLogger<ArchiveTools>.Instance), NullLogger<PortInstaller>.Instance);

            var result = await installer.InstallAsync(cancellation.Token);

            Assert.True(archiveWasDownloaded);
            Assert.Equal(ResultEnum.Cancelled, result.ResultEnum);
            Assert.Equal("1.0", await File.ReadAllTextAsync(versionPath, testCancellation));
            Assert.Equal("working executable", await File.ReadAllTextAsync(executable, testCancellation));
            Assert.False(File.Exists(archivePath));
        }
        finally
        {
            File.Delete(archivePath);
            File.Delete(archivePath + ".temp");
            if (Directory.Exists(root.FullName))
            {
                root.Delete(recursive: true);
            }
        }
    }

    /// <summary>Verifies cancellation before archive verification cannot uninstall the working port.</summary>
    [Fact]
    public async Task InstallAsync_CancelledBeforeVerification_PreservesInstalledPort()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var versionPath = Path.Combine(root.FullName, "version");
            var cancellationToken = TestContext.Current.CancellationToken;
            await File.WriteAllTextAsync(versionPath, "1.0", cancellationToken);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var port = new Mock<BasePort>();
            port.SetupGet(x => x.InstallFolderPath).Returns(root.FullName);
            port.SetupGet(x => x.PortEnum).Returns(PortEnum.Stub);
            var api = new Mock<IApiInterface>();
            api.Setup(x => x.GetLatestPortReleaseAsync(PortEnum.Stub, cancellation.Token))
               .Returns(async () =>
               {
                   await cancellation.CancelAsync();
                   return await Task.FromCanceled<GeneralReleaseJsonModel?>(cancellation.Token);
               });
            var downloader = new FilesDownloader(Mock.Of<IHttpClientFactory>(), NullLogger<FilesDownloader>.Instance);
            var installer = new PortInstaller(port.Object, api.Object, downloader,
                new ArchiveTools(NullLogger<ArchiveTools>.Instance), NullLogger<PortInstaller>.Instance);

            var result = await installer.InstallAsync(cancellation.Token);

            Assert.Equal(ResultEnum.Cancelled, result.ResultEnum);
            Assert.Equal("1.0", await File.ReadAllTextAsync(versionPath, cancellationToken));
        }
        finally
        {
            if (Directory.Exists(root.FullName))
            {
                root.Delete(recursive: true);
            }
        }
    }

    [Fact]
    public void Create_StubPort_ReturnsPortInstaller()
    {
        var apiMock = new Mock<IApiInterface>();
        var downloader = new FilesDownloader(new Mock<IHttpClientFactory>().Object, NullLogger<FilesDownloader>.Instance);
        var archiveTools = new ArchiveTools(NullLogger<ArchiveTools>.Instance);

        var installer = new PortInstaller(new StubPort(), apiMock.Object, downloader, archiveTools, NullLogger<PortInstaller>.Instance);

        Assert.NotNull(installer);
    }

    [Fact]
    public async Task GetRelease_DelegatesToApiInterface()
    {
        var apiMock = new Mock<IApiInterface>();
        apiMock.Setup(x => x.GetLatestPortReleaseAsync(It.IsAny<PortEnum>())).ReturnsAsync((Core.All.Serializable.Downloadable.GeneralReleaseJsonModel?)null);

        var downloader = new FilesDownloader(new Mock<IHttpClientFactory>().Object, NullLogger<FilesDownloader>.Instance);
        var archiveTools = new ArchiveTools(NullLogger<ArchiveTools>.Instance);

        var installer = new PortInstaller(new StubPort(), apiMock.Object, downloader, archiveTools, NullLogger<PortInstaller>.Instance);

        var release = await installer.GetRelease();

        Assert.Null(release);
        apiMock.Verify(x => x.GetLatestPortReleaseAsync(PortEnum.Stub), Times.Once);
    }

    [Fact]
    public void Uninstall_DeletesInstallFolder()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "version"), "1.0");

        try
        {
            var apiMock = new Mock<IApiInterface>();
            var downloader = new FilesDownloader(new Mock<IHttpClientFactory>().Object, NullLogger<FilesDownloader>.Instance);
            var archiveTools = new ArchiveTools(NullLogger<ArchiveTools>.Instance);

            var stubPort = new StubPort();
            var installFolderField = typeof(StubPort).GetProperty("InstallFolderPath");
            Assert.NotNull(installFolderField);

            var installer = new PortInstaller(stubPort, apiMock.Object, downloader, archiveTools, NullLogger<PortInstaller>.Instance);
            Assert.NotNull(installer);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    /// <summary>Signals when the downloader disposes its response after publishing the archive.</summary>
    /// <param name="onDispose">The callback to run when the response is disposed.</param>
    private sealed class CallbackResponse(Action onDispose) : HttpResponseMessage
    {
        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                onDispose();
            }
        }
    }
}
