using Core.All.Serializable;
using Core.Client.Interfaces;

namespace S3;

/// <summary>
///     Resolves the Cloudflare Worker folders and upload credentials.
/// </summary>
public sealed class S3UtilitiesFactory
{
    /// <summary>
    ///     Source of catalog storage settings.
    /// </summary>
    private readonly IApiInterface _api;

    /// <summary>
    ///     Source of the protected upload credential.
    /// </summary>
    private readonly IConfigProvider _config;

    /// <summary>
    ///     Initializes a new instance of the <see cref="S3UtilitiesFactory" /> class.
    /// </summary>
    /// <param name="config">The application configuration.</param>
    /// <param name="api">The catalog settings source.</param>
    public S3UtilitiesFactory(IConfigProvider config, IApiInterface api)
    {
        _config = config;
        _api = api;
    }

    /// <summary>
    ///     Returns the public upload folder configured by the catalog.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The public upload folder URL.</returns>
    internal async Task<Uri> GetPublicUploadFolderAsync(CancellationToken cancellationToken)
    {
        var folder = await _api.GetUploadFolderAsync(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new InvalidOperationException("The public upload folder is missing in data.json.");
        }

        return new(folder.TrimEnd('/') + '/', UriKind.Absolute);
    }

    /// <summary>
    ///     Returns the catalog upload folder and the Referer required to write to it.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The protected upload settings.</returns>
    internal async Task<(Uri Folder, string Referer)> GetProtectedUploadSettingsAsync(CancellationToken cancellationToken)
    {
        var data = await _api.GetDataJsonAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Failed to load data.json.");

        if (!data.TryGetValue(DataJson.S3Endpoint, out var endpoint)
         || !Uri.TryCreate(endpoint?.TrimEnd('/') + '/', UriKind.Absolute, out var worker)
         || worker.Scheme != Uri.UriSchemeHttps
         || !data.TryGetValue(DataJson.S3SubFolder, out var subFolder)
         || string.IsNullOrWhiteSpace(subFolder))
        {
            throw new InvalidOperationException("A valid HTTPS storage endpoint and upload subfolder are required in data.json.");
        }

        var referer = _config.S3SecretKey;
        if (string.IsNullOrWhiteSpace(referer))
        {
            throw new InvalidOperationException("Set the storage secret key before uploading to the catalog.");
        }

        var segments = subFolder.Trim('/').Split('/');
        if (segments.Any(segment => segment is "" or "." or ".."))
        {
            throw new InvalidOperationException("The catalog upload subfolder in data.json is invalid.");
        }

        var folder = new Uri(worker, "./" + string.Join('/', segments.Select(Uri.EscapeDataString)) + '/');
        return (folder, referer);
    }
}
