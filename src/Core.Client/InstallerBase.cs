using Core.All;
using Core.All.Serializable.Downloadable;
using Core.Client.Helpers;
using Core.Client.Interfaces;
using Core.Client.Tools;
using Microsoft.Extensions.Logging;

namespace Core.Client;

/// <summary>
///     Provides a base implementation for installing and uninstalling ports and tools.
/// </summary>
/// <typeparam name="T">The type of installable item.</typeparam>
public abstract partial class InstallerBase<T>
    where T : IInstallable
{
    private readonly ArchiveTools _archiveTools;

    private readonly FilesDownloader _filesDownloader;

    /// <summary>
    ///     The installable instance.
    /// </summary>
    protected readonly T _instance;

    private readonly ILogger _logger;

    /// <summary>
    ///     Initializes a new instance of the <see cref="InstallerBase{T}" /> class.
    /// </summary>
    /// <param name="instance">The installable instance.</param>
    /// <param name="filesDownloader">The file downloader service.</param>
    /// <param name="archiveTools">The archive extraction utility.</param>
    /// <param name="logger">Logger instance.</param>
    protected InstallerBase(
        T instance,
        FilesDownloader filesDownloader,
        ArchiveTools archiveTools,
        ILogger logger
        )
    {
        _instance = instance;
        _filesDownloader = filesDownloader;
        _archiveTools = archiveTools;
        _logger = logger;
    }

    /// <summary>
    ///     Installation progress.
    /// </summary>
    public Progress<float> Progress { get; init; } = new();

    /// <summary>
    ///     Performs post install actions.
    /// </summary>
    protected abstract void PostInstall();

    /// <summary>
    ///     Backups required files.
    /// </summary>
    protected abstract void Backup();

    /// <summary>
    ///     Uninstalls port/tool.
    /// </summary>
    public abstract void Uninstall();

    /// <summary>
    ///     Returns latest release.
    /// </summary>
    public abstract Task<GeneralReleaseJsonModel?> GetRelease(CancellationToken cancellationToken = default);

    /// <summary>
    ///     Installs port/tool.
    /// </summary>
    public async Task<Result> InstallAsync(CancellationToken cancellationToken = default)
    {
        var installationStarted = false;
        string? downloadedArchivePath = null;
        try
        {
            _filesDownloader.ProgressChanged += OnProgressChanged;
            _archiveTools.ProgressChanged += OnProgressChanged;

            var release = await GetRelease(cancellationToken).ConfigureAwait(false);

            if (release?.DownloadUrl is null)
            {
                return new(ResultEnum.Error, string.Empty);
            }

            var filePath = Path.GetFileName(release.DownloadUrl.ToString());

            var isDownloaded = await _filesDownloader.DownloadFileAsync(release.DownloadUrl, filePath, cancellationToken).ConfigureAwait(false);

            if (!isDownloaded.IsSuccess)
            {
                return isDownloaded;
            }

            downloadedArchivePath = filePath;
            cancellationToken.ThrowIfCancellationRequested();

            var isHashCorrect = release.Hash is null ||
                                await Sha256Helper.MatchesAsync(filePath, release.Hash, cancellationToken).ConfigureAwait(false);

            if (!isHashCorrect)
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }

                return new(ResultEnum.HashError, string.Empty);
            }

            cancellationToken.ThrowIfCancellationRequested();

            installationStarted = true;
            Backup();

            await _archiveTools.UnpackArchiveAsync(filePath, _instance.InstallFolderPath, cancellationToken).ConfigureAwait(false);

            File.Delete(filePath);

            await File.WriteAllTextAsync(Path.Combine(_instance.InstallFolderPath, "version"), release.Version, cancellationToken).ConfigureAwait(false);

            PostInstall();

            return new(ResultEnum.Success, string.Empty);
        }
        catch (OperationCanceledException) when (!installationStarted && cancellationToken.IsCancellationRequested)
        {
            if (downloadedArchivePath is not null)
            {
                try
                {
                    File.Delete(downloadedArchivePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not remove cancelled download {ArchivePath}.", downloadedArchivePath);
                }
            }

            return new(ResultEnum.Cancelled, string.Empty);
        }
        catch (Exception ex)
        {
            LogInstallFailed(ex, _instance.ToString());
            Uninstall();

            return new(ResultEnum.Error, ex.ToString());
        }
        finally
        {
            _filesDownloader.ProgressChanged -= OnProgressChanged;
            _archiveTools.ProgressChanged -= OnProgressChanged;
        }
    }

    /// <summary>
    ///     Handles progress change events from the downloader and archive tools.
    /// </summary>
    /// <param name="_">Unused sender parameter.</param>
    /// <param name="e">Progress value.</param>
    private void OnProgressChanged(object? _, float e) => ((IProgress<float>)Progress).Report(e);

    /// <summary>Logs an installation failure with the affected port or tool.</summary>
    /// <param name="exception">The installation failure.</param>
    /// <param name="installable">The affected port or tool.</param>
    [LoggerMessage(Level = LogLevel.Error, Message = "Error while installing {Installable}.")]
    private partial void LogInstallFailed(Exception exception, string? installable);
}
