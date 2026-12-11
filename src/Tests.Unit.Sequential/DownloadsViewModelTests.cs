using Addons.Providers;
using Avalonia.Desktop.ViewModels;
using Avalonia.Headless.XUnit;
using Core.All.Enums;
using Core.All.Serializable.Downloadable;
using Core.Client.Interfaces;
using Core.Client.Tools;
using Games.Games;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using Tests.Unit.Helpers;

namespace Tests.Unit.Sequential;

/// <summary>Verifies the downloads page command lifecycle.</summary>
public sealed class DownloadsViewModelTests
{
    /// <summary>Verifies cancellation applies to an active download and becomes unavailable during refresh.</summary>
    [AvaloniaFact]
    public async Task CancelCommand_DownloadThenRefresh_OnlyCancelsDownload()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(5);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new TaskCompletionSource<IReadOnlyList<DownloadableAddonJsonModel>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
               .Returns((HttpRequestMessage request, CancellationToken token) =>
               {
                   _ = requestStarted.TrySetResult();
                   return response.Task.WaitAsync(token);
               });
        var http = new Mock<IHttpClientFactory>();
        http.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler.Object));
        var api = new Mock<IApiInterface>();
        api.Setup(x => x.GetAddonsAsync(GameEnum.Duke3D, It.IsAny<CancellationToken>())).Returns(catalog.Task);
        var game = new DukeGame { Duke64RomPath = null, DukeZHRomPath = null, DukeWTInstallPath = null };
        using var installed = ObjectCreationHelper.CreateInstalledAddonsProviderFactory(Mock.Of<IConfigProvider>());
        var downloader = new FilesDownloader(http.Object, NullLogger<FilesDownloader>.Instance);
        var archives = new ArchiveTools(NullLogger<ArchiveTools>.Instance);
        var downloadable = new DownloadableAddonsProviderFactory(archives, api.Object, downloader, installed, NullLoggerFactory.Instance);
        #pragma warning disable CS0618 // Construct the view model with the test's isolated providers.
        using var viewModel = new DownloadsViewModel(game, installed, downloadable, NullLogger<DownloadsViewModel>.Instance);
        #pragma warning restore CS0618
        viewModel.SelectedDownloads.Add(new DownloadableAddonJsonModel
        {
            AddonType = AddonTypeEnum.TC,
            DownloadUrl = new Uri("https://example.invalid/cancel-download.zip"),
            FileSize = 1,
            Game = GameEnum.Duke3D,
            Id = "cancel-download",
            Title = "Cancel Download",
            Version = "1.0"
        });

        var download = viewModel.DownloadAddonCommand.ExecuteAsync(null);
        try
        {
            await requestStarted.Task.WaitAsync(timeout, cancellationToken);
            Assert.True(viewModel.DownloadAddonCancelCommand.CanExecute(null));
            Assert.False(viewModel.UpdateCommand.CanExecute(true));
            viewModel.DownloadAddonCancelCommand.Execute(null);
            await download.WaitAsync(timeout, cancellationToken);
        }
        finally
        {
            _ = response.TrySetCanceled();
            await download;
        }

        var refresh = viewModel.UpdateCommand.ExecuteAsync(true);
        try
        {
            Assert.True(viewModel.IsInProgress);
            Assert.False(viewModel.DownloadAddonCancelCommand.CanExecute(null));
            Assert.False(viewModel.DownloadAddonCommand.CanExecute(null));
        }
        finally
        {
            _ = catalog.TrySetResult([]);
            await refresh.WaitAsync(timeout, cancellationToken);
        }

        Assert.False(viewModel.IsInProgress);
    }
}
