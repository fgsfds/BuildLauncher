using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Core.All.Serializable;
using Core.All.Serializable.Addon;
using Core.All.Serializable.Downloadable;
using Core.Client.Helpers;
using Core.Client.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using S3;

namespace Tests.Database;

/// <summary>
///     Tests for the addons database integrity and operations.
/// </summary>
public sealed class AddonsDatabaseTests
{
    /// <summary>
    ///     Shared HTTP client for testing remote file integrity.
    /// </summary>
    private static readonly HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    /// <summary>
    ///     Initializes a new instance of the <see cref="AddonsDatabaseTests" /> class.
    /// </summary>
    public AddonsDatabaseTests()
    {
        _ = _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "UnitTest");
    }

    /// <summary>
    ///     Reads and deserializes the local data.json configuration.
    /// </summary>
    internal static Dictionary<string, string> GetDataJson()
    {
        var jsonString = File.ReadAllText(ClientProperties.PathToLocalDataJson!);

        return JsonSerializer.Deserialize(jsonString, DataJsonModelContext.Default.DictionaryStringString!) ?? [];
    }

    /// <summary>
    ///     Gets theory data for testing addon database file integrity.
    /// </summary>
    public static IEnumerable<TheoryDataRow<Uri, long, string>> GetAddonTestData()
    {
        var path = ClientProperties.PathToLocalAddonsJson;
        Assert.NotNull(path);
        var jsonString = File.ReadAllText(path);
        var addonsJson = JsonSerializer.Deserialize(jsonString, DownloadableAddonJsonModelDictionaryContext.Default.DictionaryGameEnumListDownloadableAddonJsonModel!);

        Assert.NotNull(addonsJson);

        foreach (var pair in addonsJson)
        {
            foreach (var addon in pair.Value)
            {
                yield return new(addon.DownloadUrl, addon.FileSize, addon.Sha256);
            }
        }
    }

    /// <summary>
    ///     Tests that database files exist and have correct sizes and hashes.
    /// </summary>
    [Theory]
    [MemberData(nameof(GetAddonTestData))]
    public async Task DatabaseFilesIntegrityTest(Uri url, long size, string hash)
    {
        Assert.False(string.IsNullOrWhiteSpace(hash), $"File {url} doesn't have hash in the database.");
        Assert.True(size > 1, $"File {url} doesn't have size in the database.");

        var cancellationToken = TestContext.Current.CancellationToken;
        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        Assert.True(response.IsSuccessStatusCode, $"File {url} returned HTTP {(int)response.StatusCode}.");
        Assert.Equal(size, response.Content.Headers.ContentLength);

        var endpoint = new Uri(GetDataJson()[DataJson.S3Endpoint]);

        if (endpoint.IsBaseOf(url)
            && response.Headers.TryGetValues("x-amz-meta-checksum-sha256", out var checksums))
        {
            Assert.Equal(hash, Assert.Single(checksums), ignoreCase: true);
            return;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var actualHash = await SHA256.HashDataAsync(stream, cancellationToken);
        Assert.Equal(hash, Convert.ToHexString(actualHash), ignoreCase: true);
    }

    /// <summary>
    ///     Tests that there are no loose files in the S3 bucket not referenced by the database.
    /// </summary>
    [Fact]
    public async Task LooseFilesTest()
    {
        var data = GetDataJson();
        var endpoint = new Uri(data[DataJson.S3Endpoint].TrimEnd('/') + '/');
        var prefix = data[DataJson.S3SubFolder].Trim('/') + '/';
        var catalogKeys = GetAddonTestData()
                         .Select(row => row.Data.Item1)
                         .Where(endpoint.IsBaseOf)
                         .Select(url => Uri.UnescapeDataString(endpoint.MakeRelativeUri(url).ToString()))
                         .ToHashSet(StringComparer.Ordinal);
        var looseFiles = await FindLooseFilesAsync(_httpClient, endpoint, prefix, catalogKeys, TestContext.Current.CancellationToken);

        Assert.True(looseFiles.Count == 0, $"Loose files: {Environment.NewLine}{string.Join(Environment.NewLine, looseFiles)}");
    }

    /// <summary>
    ///     Verifies that the loose-file check finds an unexpected object on a later page.
    /// </summary>
    [Fact]
    public async Task LooseFilesChecksLaterPagesTest()
    {
        var endpoint = new Uri("https://storage.example/");
        const string prefix = "buildlauncher/";
        const string expectedKey = "buildlauncher/release.zip";
        const string unexpectedKey = "buildlauncher/loose.zip";
        using var handler = new ListingPagesHandler();
        using var client = new HttpClient(handler, disposeHandler: false);
        var catalogKeys = new HashSet<string>(StringComparer.Ordinal) { expectedKey };

        var looseFiles = await FindLooseFilesAsync(client, endpoint, prefix, catalogKeys, TestContext.Current.CancellationToken);

        Assert.Equal(unexpectedKey, Assert.Single(looseFiles));
    }

    /// <summary>
    ///     Checks each Worker listing page for objects missing from the catalog.
    /// </summary>
    /// <param name="client">The client used to read the listing.</param>
    /// <param name="endpoint">The Worker base URL.</param>
    /// <param name="prefix">The catalog object prefix.</param>
    /// <param name="catalogKeys">The expected object keys.</param>
    /// <param name="cancellationToken">The test cancellation token.</param>
    /// <returns>The keys that were not found in the catalog.</returns>
    private static async Task<IReadOnlyList<string>> FindLooseFilesAsync(
        HttpClient client,
        Uri endpoint,
        string prefix,
        IReadOnlySet<string> catalogKeys,
        CancellationToken cancellationToken)
    {
        var query = $"?prefix={Uri.EscapeDataString(prefix)}";
        var fixturesPrefix = $"{prefix}{StoragePermissionsTests.FixtureFolder}/";
        var syncMetadata = prefix + "s3browser-sync-metadata";
        var looseFiles = new List<string>();
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        var listingUrl = new Uri(endpoint, query);

        while (true)
        {
            using var response = await client.GetAsync(listingUrl, cancellationToken);
            Assert.True(response.IsSuccessStatusCode, $"Worker listing returned HTTP {(int)response.StatusCode}.");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var listing = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var page = listing.RootElement;
            using var objects = page.GetProperty("objects").EnumerateArray();
            looseFiles.AddRange(objects.Select(item => item.GetProperty("key").GetString()!)
                                       .Where(key => !key.EndsWith('/') && key != syncMetadata)
                                       .Where(key => !key.StartsWith(fixturesPrefix, StringComparison.Ordinal) && !catalogKeys.Contains(key)));

            if (!page.GetProperty("truncated").GetBoolean())
            {
                return looseFiles;
            }

            Assert.True(page.TryGetProperty("cursor", out var nextCursor), "The truncated listing has no continuation cursor.");
            var cursor = nextCursor.GetString();
            Assert.False(string.IsNullOrWhiteSpace(cursor), "The continuation cursor is empty.");
            Assert.True(seenCursors.Add(cursor), "The Worker repeated a continuation cursor.");
            listingUrl = new Uri(endpoint, $"{query}&cursor={Uri.EscapeDataString(cursor)}");
        }
    }


    /// <summary>
    ///     Tests that uploading a file to S3 succeeds and returns correct metadata.
    /// </summary>
    [Fact]
    public async Task UploadAddonTest()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var endpoint = new Uri(GetDataJson()[DataJson.S3Endpoint].TrimEnd('/') + '/');
        var uploadFolder = new Uri(endpoint, StoragePermissionsTests.PublicTestFolder + '/');
        var api = new Mock<IApiInterface>();
        _ = api.Setup(item => item.GetUploadFolderAsync(cancellationToken)).ReturnsAsync(uploadFolder.AbsoluteUri);
        var factory = new S3UtilitiesFactory(Mock.Of<IConfigProvider>(), api.Object);
        var filesUploader = new S3FilesUploader(factory, NullLogger<S3FilesUploader>.Instance);

        var localFile = Path.Combine(AppContext.BaseDirectory, "Files", "TEST.MAP");
        var remoteFile = $"{Guid.NewGuid():N}/TEST.MAP";
        var uploadStarted = DateTimeOffset.UtcNow;
        var uploadResult = await filesUploader.UploadFileToPublicAsync(localFile, remoteFile, new(), cancellationToken);

        Assert.True(uploadResult.IsSuccess, uploadResult.Message);
        Assert.NotNull(uploadResult.ResultObject);

        var metadata = uploadResult.ResultObject.Value;
        Assert.Equal(213378, metadata.Size);
        Assert.NotNull(metadata.LastModified);
        Assert.True(metadata.LastModified.Value.ToUniversalTime() >= uploadStarted.AddSeconds(-2).UtcDateTime);

        Assert.Equal(new Uri(uploadFolder, remoteFile), metadata.Url);

        await using var remoteStream = await _httpClient.GetStreamAsync(metadata.Url, cancellationToken);
        var remoteHash = await SHA256.HashDataAsync(remoteStream, cancellationToken);
        await using var localStream = File.OpenRead(localFile);
        var localHash = await SHA256.HashDataAsync(localStream, cancellationToken);
        Assert.Equal(localHash, remoteHash);
    }

    /// <summary>
    ///     Tests that the manifests JSON file is valid and deserializable.
    /// </summary>
    [Fact]
    public async Task ManifestsJsonTest()
    {
        var path = ClientProperties.PathToLocalManifestsJson;
        Assert.NotNull(path);
        var manifestsJsonString = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        var manifests = JsonSerializer.Deserialize(manifestsJsonString, AddonManifestJsonContext.Default.ListAddonManifestJsonModel!);

        Assert.NotNull(manifests);
    }

    /// <summary>
    ///     Serves two Worker listing pages for the pagination regression test.
    /// </summary>
    private sealed class ListingPagesHandler : HttpMessageHandler
    {
        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var query = request.RequestUri!.Query;
            var json = query switch
            {
                "?prefix=buildlauncher%2F" => """{"objects":[{"key":"buildlauncher/release.zip"}],"truncated":true,"cursor":"next+/="}""",
                "?prefix=buildlauncher%2F&cursor=next%2B%2F%3D" => """{"objects":[{"key":"buildlauncher/loose.zip"}],"truncated":false}""",
                _ => throw new InvalidOperationException($"Unexpected listing query: {query}")
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
