using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Core.All;
using Core.Client.Helpers;
using Core.Client.Interfaces;
using Microsoft.Extensions.Logging;

namespace S3;

/// <summary>
///     Provides functionality to upload files to S3.
/// </summary>
public sealed class S3FilesUploader : IFilesUploader
{
    /// <summary>
    ///     Prevents upload credentials from being forwarded to a redirect target.
    /// </summary>
    private static readonly HttpClientHandler _handler = new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        CheckCertificateRevocationList = true
    };

    /// <summary>
    ///     Shared HTTP client for uploads through the Worker.
    /// </summary>
    private static readonly HttpClient _client = new(_handler);

    private readonly ILogger<S3FilesUploader> _logger;
    private readonly S3UtilitiesFactory _s3Factory;

    /// <summary>
    ///     Initializes a new instance of the <see cref="S3FilesUploader" /> class.
    /// </summary>
    public S3FilesUploader(S3UtilitiesFactory s3Factory, ILogger<S3FilesUploader> logger)
    {
        _s3Factory = s3Factory;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<Result<RemoteFileMetadata?>> UploadFileAsync(
        string pathToLocalFile,
        string relativePathToRemoteFile,
        StrongBox<int> progress,
        CancellationToken cancellationToken
        )
    {
        return InternalUploadAsync(pathToLocalFile, relativePathToRemoteFile, publicUpload: false, progress, cancellationToken);
    }

    /// <summary>
    ///     Uploads a file to the public uploads folder on S3.
    /// </summary>
    /// <param name="pathToLocalFile">
    ///     Path to the local file.
    /// </param>
    /// <param name="relativePathToRemoteFile">
    ///     Relative path in the remote storage.
    /// </param>
    /// <param name="progress">
    ///     Progress indicator.
    /// </param>
    /// <param name="cancellationToken">
    ///     Cancellation token.
    /// </param>
    /// <returns>
    ///     The upload result with remote file metadata.
    /// </returns>
    public Task<Result<RemoteFileMetadata?>> UploadFileToPublicAsync(
        string pathToLocalFile,
        string relativePathToRemoteFile,
        StrongBox<int> progress,
        CancellationToken cancellationToken)
    {
        return InternalUploadAsync(pathToLocalFile, relativePathToRemoteFile, publicUpload: true, progress, cancellationToken);
    }

    /// <summary>
    ///     Performs the internal file upload to S3.
    /// </summary>
    /// <param name="pathToLocalFile">
    ///     Path to the local file.
    /// </param>
    /// <param name="relativePathToRemoteFile">
    ///     Relative path in the remote storage.
    /// </param>
    /// <param name="publicUpload">
    ///     Whether to upload to the public folder through the Worker.
    /// </param>
    /// <param name="progress">
    ///     Progress indicator.
    /// </param>
    /// <param name="cancellationToken">
    ///     Cancellation token.
    /// </param>
    /// <returns>
    ///     The upload result with remote file metadata.
    /// </returns>
    private async Task<Result<RemoteFileMetadata?>> InternalUploadAsync(
        string pathToLocalFile,
        string relativePathToRemoteFile,
        bool publicUpload,
        StrongBox<int> progress,
        CancellationToken cancellationToken
        )
    {
        _logger.LogInformation("Uploading file to S3.");

        try
        {
            var fileStream = File.OpenRead(pathToLocalFile);
            await using var fileStreamScope = fileStream.ConfigureAwait(false);
            var sha = await SHA256.HashDataAsync(fileStream, cancellationToken).ConfigureAwait(false);
            var shaStr = Convert.ToHexString(sha);
            fileStream.Position = 0;

            using var progressCancellation = new CancellationTokenSource();
            var progressToken = progressCancellation.Token;
            var progressTask = Task.Run(() => TrackProgress(fileStream, progress, progressToken), CancellationToken.None);

            RemoteFileMetadata fileMetadata;
            try
            {
                var (folder, referer) = publicUpload
                    ? (await _s3Factory.GetPublicUploadFolderAsync(cancellationToken).ConfigureAwait(false), null)
                    : await _s3Factory.GetProtectedUploadSettingsAsync(cancellationToken).ConfigureAwait(false);

                fileMetadata = await UploadToWorkerAsync(fileStream, folder, relativePathToRemoteFile, shaStr, referer, cancellationToken)
                   .ConfigureAwait(false);
            }
            finally
            {
                await progressCancellation.CancelAsync().ConfigureAwait(false);
                await progressTask.ConfigureAwait(false);
            }

            if (fileMetadata.Size < 1)
            {
                return new(ResultEnum.Error, null, string.Empty);
            }

            return new(ResultEnum.Success, fileMetadata, string.Empty);
        }
        catch (TaskCanceledException)
        {
            _logger.LogInformation("Uploading cancelled.");

            return new(ResultEnum.Error, null, "Uploading cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Error while uploading file.");

            return new(ResultEnum.Error, null, ex.Message);
        }
    }

    /// <summary>
    ///     Uploads a file to the Worker and reads the stored object's metadata.
    /// </summary>
    /// <param name="stream">The file stream.</param>
    /// <param name="folder">The upload folder.</param>
    /// <param name="relativePath">The path relative to the upload folder.</param>
    /// <param name="sha256">The file's SHA-256 checksum.</param>
    /// <param name="referer">The credential for protected uploads.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The stored object's metadata.</returns>
    private static async Task<RemoteFileMetadata> UploadToWorkerAsync(
        FileStream stream,
        Uri folder,
        string relativePath,
        string sha256,
        string? referer,
        CancellationToken cancellationToken)
    {
        var segments = relativePath.Split('/');
        if (segments.Any(segment => segment is "" or "." or ".."))
        {
            throw new ArgumentException("Specify a file path relative to the upload folder.", nameof(relativePath));
        }

        var url = new Uri(folder, string.Join('/', segments.Select(Uri.EscapeDataString)));
        using var upload = new HttpRequestMessage(HttpMethod.Put, url);
        upload.Content = new StreamContent(stream);
        upload.Content.Headers.ContentType = new("application/octet-stream");
        upload.Headers.Add("x-amz-meta-checksum-sha256", sha256);
        if (referer is not null && !upload.Headers.TryAddWithoutValidation("Referer", referer))
        {
            throw new InvalidOperationException("Could not set the protected upload credential.");
        }

        using var uploadResponse = await _client.SendAsync(upload, cancellationToken).ConfigureAwait(false);
        _ = uploadResponse.EnsureSuccessStatusCode();

        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();

        return new()
        {
            Size = response.Content.Headers.ContentLength ?? 0,
            LastModified = response.Content.Headers.LastModified?.UtcDateTime,
            Url = url
        };
    }

    /// <summary>
    ///     Tracks the upload progress by reading the stream position.
    /// </summary>
    /// <param name="streamToTrack">
    ///     The file stream to track.
    /// </param>
    /// <param name="progress">
    ///     Progress indicator to update.
    /// </param>
    /// <param name="cancellationToken">
    ///     Cancellation token,
    /// </param>
    private void TrackProgress(
        FileStream streamToTrack,
        StrongBox<int> progress,
        CancellationToken cancellationToken
        )
    {
        try
        {
            if (!streamToTrack.CanSeek)
            {
                return;
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                var pos = streamToTrack.Position / (float)streamToTrack.Length * 100;
                progress.Value = (int)pos;

                if (cancellationToken.WaitHandle.WaitOne(50))
                {
                    break;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // stream was disposed — tracking is no longer needed
        }
        catch (NotSupportedException)
        {
            // stream doesn't support seeking — progress won't work
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Error while tracking progress.");
        }
    }
}
