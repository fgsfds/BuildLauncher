using Avalonia.Desktop.ViewModels;
using Avalonia.Headless.XUnit;
using Core.All.Enums;
using Core.All.Serializable.Downloadable;
using Core.Client.Interfaces;
using Core.Client.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Ports.Installer;
using Ports.Ports;

namespace Tests.Unit.Sequential;

/// <summary>Verifies the actions available for a port while its installer is running.</summary>
public sealed class PortViewModelTests
{
    /// <summary>Verifies an installed port cannot be uninstalled or opened during an update.</summary>
    [AvaloniaFact]
    public async Task InstallCommand_Running_DisablesUninstallAndOpenFolder()
    {
        var release = new TaskCompletionSource<GeneralReleaseJsonModel?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Mock<IApiInterface>();
        api.Setup(x => x.GetLatestPortReleaseAsync(PortEnum.Stub, It.IsAny<CancellationToken>())).Returns(release.Task);
        var downloader = new FilesDownloader(Mock.Of<IHttpClientFactory>(), NullLogger<FilesDownloader>.Instance);
        var archives = new ArchiveTools(NullLogger<ArchiveTools>.Instance);
        var factory = new PortInstallerFactory(api.Object, downloader, archives, NullLoggerFactory.Instance);
        #pragma warning disable CS0618 // Construct the view model with the test's controlled release lookup.
        var viewModel = new PortViewModel(factory, api.Object, new StubPort(), NullLogger<PortViewModel>.Instance);
        #pragma warning restore CS0618
        var uninstall = viewModel.UninstallCommand;
        var openFolder = viewModel.OpenFolderCommand;
        var uninstallStates = new List<bool>();
        var openFolderStates = new List<bool>();
        uninstall.CanExecuteChanged += (_, _) => uninstallStates.Add(uninstall.CanExecute(null));
        openFolder.CanExecuteChanged += (_, _) => openFolderStates.Add(openFolder.CanExecute(null));
        Assert.True(viewModel.IsInstalled);
        Assert.True(uninstall.CanExecute(null));
        Assert.True(openFolder.CanExecute(null));

        var update = viewModel.InstallCommand.ExecuteAsync(null);
        try
        {
            Assert.True(viewModel.IsInProgress);
            Assert.False(uninstall.CanExecute(null));
            Assert.False(openFolder.CanExecute(null));
        }
        finally
        {
            _ = release.TrySetResult(null);
            await update.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        Assert.False(viewModel.IsInProgress);
        Assert.True(uninstall.CanExecute(null));
        Assert.True(openFolder.CanExecute(null));
        Assert.Equal([false, true], uninstallStates);
        Assert.Equal([false, true], openFolderStates);
    }
}
