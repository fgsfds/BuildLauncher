using System.Text.Json;
using Addons.Addons;
using Addons.Helpers;
using Core.All;
using Core.All.Enums;
using Core.All.Enums.Addons;
using Core.All.Serializable.Addon;
using Core.Client.Cache;
using Core.Client.Enums;
using Core.Client.Helpers;
using Core.Client.Interfaces;
using Games.Games;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharpCompress.Archives;

namespace Addons.Providers;

/// <summary>
///     Tracks and manages the addons installed for a game.
/// </summary>
public sealed class InstalledAddonsProvider : IDisposable
{
    /// <summary>
    ///     Represents a method that handles changes to installed addons.
    /// </summary>
    /// <param name="gameEnum">
    ///     The game the change applies to.
    /// </param>
    /// <param name="addonType">
    ///     The affected addon type, or
    ///     <c>
    ///         null
    ///     </c>
    ///     for all types.
    /// </param>
    public delegate void AddonChanged(GameEnum gameEnum, AddonTypeEnum? addonType);

    internal readonly SemaphoreSlim _cacheUpdateSemaphore = new(1);

    private readonly BaseGame _game;

    private readonly List<BaseAddon> _campaignsCache = [];
    private readonly List<BaseAddon> _mapsCache = [];
    private readonly List<BaseAddon> _modsCache = [];

    private readonly AddonActivator _addonActivator;
    private readonly AddonFactory _addonFactory;
    private readonly ArchivedAddonExtractor _archivedAddonExtractor;
    private readonly ICacheAdder<Stream> _bitmapsCache;
    private readonly MetadataProvider _metadataProvider;
    private readonly OriginalCampaignsProvider _originalCampaignsProvider;
    private readonly ILogger<InstalledAddonsProvider> _logger;


    /// <summary>
    ///     Initializes a new instance of the <see cref="InstalledAddonsProvider" /> class.
    /// </summary>
    /// <param name="game">
    ///     The game.
    /// </param>
    /// <param name="config">
    ///     The configuration provider.
    /// </param>
    /// <param name="bitmapsCache">
    ///     The bitmaps cache.
    /// </param>
    /// <param name="originalCampaignsProvider">
    ///     The original campaigns provider.
    /// </param>
    /// <param name="metadataProvider">
    ///     The metadata provider.
    /// </param>
    /// <param name="archivedAddonExtractor">
    ///     The archived addon extractor.
    /// </param>
    /// <param name="logger">
    ///     The logger.
    /// </param>
    [Obsolete($"Don't create directly. Use {nameof(InstalledAddonsProviderFactory)}.")]
    public InstalledAddonsProvider(
        BaseGame game,
        IConfigProvider config,
        [FromKeyedServices(KeyedServicesEnum.Bitmaps)] ICacheAdder<Stream> bitmapsCache,
        OriginalCampaignsProvider originalCampaignsProvider,
        MetadataProvider metadataProvider,
        ArchivedAddonExtractor archivedAddonExtractor,
        ILogger<InstalledAddonsProvider> logger
        )
    {
        _game = game;
        _bitmapsCache = bitmapsCache;
        _originalCampaignsProvider = originalCampaignsProvider;
        _metadataProvider = metadataProvider;
        _archivedAddonExtractor = archivedAddonExtractor;
        _logger = logger;

        _addonFactory = new AddonFactory(game, config, metadataProvider);
        _addonActivator = new AddonActivator(config);

        _metadataProvider.MetadataUpdatedEvent += OnMetadataUpdated;
        _metadataProvider.MetadataInitializedEvent += OnMetadataInitialized;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _metadataProvider.MetadataUpdatedEvent -= OnMetadataUpdated;
        _metadataProvider.MetadataInitializedEvent -= OnMetadataInitialized;

        _cacheUpdateSemaphore.Dispose();
    }

    /// <summary>
    ///     Occurs when the set of installed addons changes.
    /// </summary>
    public event AddonChanged? AddonsChangedEvent;

    /// <summary>
    ///     Creates or refreshes the cache of installed addons for the specified addon type.
    /// </summary>
    /// <param name="createNew">
    ///     Whether to rebuild the cache from scratch.
    /// </param>
    /// <param name="addonType">
    ///     The addon type to scan for.
    /// </param>
    /// <returns>
    ///     A task that represents the asynchronous operation.
    /// </returns>
    public async Task CreateCacheAsync(bool createNew, AddonTypeEnum addonType)
    {
        await _cacheUpdateSemaphore.WaitAsync().ConfigureAwait(false);

        try
        {
            var cache = GetCacheByAddonType(addonType);
            var previous = Snapshot(cache);

            if (createNew)
            {
                _game.InvalidateAddonsCache();
            }

            if (createNew || previous.Length == 0)
            {
                var metadataReady = _metadataProvider.IsInitialized;
                var scanned = await ScanFolderAsync(addonType).ConfigureAwait(false);
                PublishScan(cache, previous, scanned);

                // Initialization may have inspected the old list while the new one was being built.
                if (!metadataReady && _metadataProvider.IsInitialized)
                {
                    RefreshMetadata(scanned);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Error creating the installed {AddonType} cache.", addonType);
        }
        finally
        {
            _ = _cacheUpdateSemaphore.Release();
        }

        AddonsChangedEvent?.Invoke(_game.GameEnum, addonType);
    }

    /// <summary>Reads each candidate independently so one broken package cannot abort a refresh.</summary>
    /// <param name="type">The addon category to scan.</param>
    /// <returns>Successfully parsed addons belonging to this category.</returns>
    private async Task<List<BaseAddon>> ScanFolderAsync(AddonTypeEnum type)
    {
        var scanned = new List<BaseAddon>();

        foreach (var file in GetScanFiles(type))
        {
            try
            {
                if (file.EndsWith(".grpinfo", StringComparison.OrdinalIgnoreCase))
                {
                    if (GrpInfoProvider.TryGetAddonsFromGrpInfo(file, out var campaigns))
                    {
                        scanned.AddRange(campaigns);
                    }

                    continue;
                }

                var addons = await GetAddonFromFileAsync(file).ConfigureAwait(false);

                if (addons is null)
                {
                    continue;
                }

                foreach (var addon in addons)
                {
                    if (addon.Type == type)
                    {
                        scanned.Add(addon);
                    }
                    else
                    {
                        _logger.LogError("Skipping {ActualType} file {Path} in the {ExpectedType} folder.", addon.Type, file, type);
                    }
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                _logger.LogError(ex, "Skipping unreadable {AddonType} file {Path}.", type, file);
            }
        }

        return scanned;
    }

    /// <summary>Collects paths before extraction can change the contents of the folders.</summary>
    /// <param name="type">The addon category to scan.</param>
    /// <returns>Archives, loose maps, campaign manifests and GRP metadata as applicable.</returns>
    private List<string> GetScanFiles(AddonTypeEnum type)
    {
        var root = type switch
        {
            AddonTypeEnum.TC => _game.CampaignsFolderPath,
            AddonTypeEnum.Map => _game.MapsFolderPath,
            AddonTypeEnum.Mod => _game.ModsFolderPath,
            _ => throw new NotSupportedException($"Unsupported addon type: {type}.")
        };

        if (type is AddonTypeEnum.TC)
        {
            Ensure.DirectoryExists(root);
        }
        else if (!Directory.Exists(root))
        {
            return [];
        }

        var files = Directory.GetFiles(root).Where(path =>
            path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            (type is AddonTypeEnum.Map && path.EndsWith(".map", StringComparison.OrdinalIgnoreCase))).ToList();

        if (type is not AddonTypeEnum.TC)
        {
            return files;
        }

        var folders = new Stack<(DirectoryInfo Directory, int Depth)>();
        folders.Push((new DirectoryInfo(root), 0));

        while (folders.TryPop(out var folder))
        {
            try
            {
                if (folder.Depth == 1)
                {
                    files.AddRange(Directory.GetFiles(folder.Directory.FullName, "addon*.json"));
                }

                files.AddRange(Directory.GetFiles(folder.Directory.FullName, "*.grpinfo"));

                // Read directly linked campaigns but never recurse through a link cycle.
                if (folder.Depth == 0 || !folder.Directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    foreach (var child in folder.Directory.GetDirectories())
                    {
                        folders.Push((child, folder.Depth + 1));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Skipping unreadable campaign directory {Path}.", folder.Directory.FullName);
            }
        }

        return files;
    }

    /// <summary>
    ///     Adds the addon located at the specified path to the cache.
    /// </summary>
    /// <param name="pathToFile">
    ///     The path to the addon file.
    /// </param>
    /// <returns>
    ///     Whether the file supplied at least one installable addon.
    /// </returns>
    public async Task<bool> AddAddonAsync(string pathToFile)
    {
        var addons = await GetAddonFromFileAsync(pathToFile).ConfigureAwait(false);

        if (addons is null or [])
        {
            return false;
        }

        foreach (var addon in addons)
        {
            StoreAddon(addon);
            AddonsChangedEvent?.Invoke(_game.GameEnum, addon.Type);
        }

        return true;
    }

    /// <summary>
    ///     Adds the specified parsed addon file to the cache.
    /// </summary>
    /// <param name="parsedAddonFile">
    ///     The parsed addon file.
    /// </param>
    public void AddAddon(ParsedAddonFile parsedAddonFile)
    {
        ArgumentNullException.ThrowIfNull(_campaignsCache);
        ArgumentNullException.ThrowIfNull(_mapsCache);
        ArgumentNullException.ThrowIfNull(_modsCache);

        BaseAddon? addon;

        if (parsedAddonFile.FileInfo.IsGrpInfo)
        {
            if (GrpInfoProvider.TryGetAddonsFromGrpInfo(parsedAddonFile.FileInfo.PathToFile, out var addons))
            {
                lock (_campaignsCache)
                {
                    _campaignsCache.AddRange(addons);
                }
            }

            AddonsChangedEvent?.Invoke(_game.GameEnum, AddonTypeEnum.TC);

            return;
        }

        if (parsedAddonFile.FileInfo.IsMap)
        {
            addon = _addonFactory.GetLooseMapFromFile(parsedAddonFile);
        }
        else if (parsedAddonFile.Manifest is not null)
        {
            addon = _addonFactory.GetAddonFromFile(parsedAddonFile);
        }
        else
        {
            return;
        }

        if (addon is null)
        {
            return;
        }

        StoreAddon(addon);
        AddonsChangedEvent?.Invoke(_game.GameEnum, addon.Type);
    }

    /// <summary>
    ///     Removes the addon described by the specified parsed file from the cache.
    /// </summary>
    /// <param name="parsedAddonFile">
    ///     The parsed addon file.
    /// </param>
    public void DeleteAddon(ParsedAddonFile parsedAddonFile)
    {
        if (parsedAddonFile.Manifest is null)
        {
            throw new InvalidOperationException("Cannot delete addon without a manifest");
        }

        var cache = GetCacheByAddonType(parsedAddonFile.Manifest.AddonType);
        var addonToDelete = Snapshot(cache).FirstOrDefault(x => x.FileInfo is not null && x.FileInfo.Equals(parsedAddonFile.FileInfo));

        if (addonToDelete is not null)
        {
            DeleteAddon(addonToDelete);
        }
    }

    /// <summary>
    ///     Removes the specified addon from the cache.
    /// </summary>
    /// <param name="addon">
    ///     The addon to remove.
    /// </param>
    public void DeleteAddon(BaseAddon addon)
    {
        ArgumentNullException.ThrowIfNull(_campaignsCache);
        ArgumentNullException.ThrowIfNull(_mapsCache);
        ArgumentNullException.ThrowIfNull(_modsCache);
        if (!addon.FileInfo.HasValue)
        {
            throw new ArgumentNullException(nameof(addon.FileInfo));
        }

        var fileInfo = addon.FileInfo.Value;

        if (addon is LooseMap map)
        {
            File.Delete(fileInfo.PathToFile);

            var bloodIni = Path.Combine(fileInfo.PathToFolder, map.BloodIni ?? string.Empty);

            if (map.BloodIni is not null &&
                File.Exists(bloodIni))
            {
                File.Delete(bloodIni);
            }
        }
        else if (addon is DukeCampaign { GrpInfoPath: { } grpInfoPath })
        {
            DeleteLooseGrp(fileInfo.ManifestFileName, grpInfoPath);
        }
        else if (fileInfo.IsFolder && !Directory.EnumerateFiles(fileInfo.PathToFolder, "*.grpinfo").Any())
        {
            Directory.Delete(fileInfo.PathToFolder, recursive: true);
        }
        else
        {
            File.Delete(fileInfo.PathToFile);
        }

        var cache = GetCacheByAddonType(addon.Type);

        lock (cache)
        {
            _ = cache.Remove(addon);
        }

        AddonsChangedEvent?.Invoke(_game.GameEnum, addon.Type);
    }

    /// <summary>
    ///     Removes a loose GRP and cleans up its metadata once no sibling GRPs remain.
    /// </summary>
    /// <param name="grpFileName">Filename of the selected GRP.</param>
    /// <param name="grpInfoPath">Path to the GRPINFO file that described the campaign.</param>
    private void DeleteLooseGrp(string grpFileName, string grpInfoPath)
    {
        var folder = Path.GetDirectoryName(grpInfoPath)!;
        if (!Directory.Exists(folder))
        {
            return;
        }

        File.Delete(Path.Combine(folder, grpFileName));
        if (Directory.EnumerateFiles(folder, "*.grp").Any())
        {
            return;
        }

        File.Delete(grpInfoPath);
        if (Path.GetRelativePath(_game.CampaignsFolderPath, folder) != "." &&
            !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }
    }

    /// <summary>
    ///     Enables the specified addon.
    /// </summary>
    /// <param name="addon">Addon identifier.</param>
    public void EnableAddon(AddonId addon)
    {
        lock (_modsCache)
        {
            _addonActivator.EnableAddon(addon, _modsCache);
        }
    }

    /// <summary>
    ///     Disables the specified addon.
    /// </summary>
    /// <param name="addon">Addon identifier.</param>
    public void DisableAddon(AddonId addon)
    {
        lock (_modsCache)
        {
            _addonActivator.DisableAddon(addon, _modsCache);
        }
    }

    /// <summary>
    ///     Gets the installed addons of the specified type.
    /// </summary>
    /// <param name="addonType">
    ///     The addon type.
    /// </param>
    /// <returns>
    ///     The installed addons.
    /// </returns>
    public IReadOnlyList<BaseAddon> GetInstalledAddonsByType(AddonTypeEnum addonType)
    {
        return addonType switch
        {
            AddonTypeEnum.TC => GetInstalledCampaigns(),
            AddonTypeEnum.Map => Snapshot(_mapsCache),
            AddonTypeEnum.Mod => Snapshot(_modsCache),
            _ => throw new NotSupportedException($"Unsupported addon type: {addonType}.")
        };
    }

    internal BaseAddon? GetAddonFromFile(ParsedAddonFile parsedAddonFile)
    {
        return _addonFactory.GetAddonFromFile(parsedAddonFile);
    }

    private List<BaseAddon> GetCacheByAddonType(AddonTypeEnum addonType)
    {
        var cache = addonType switch
        {
            AddonTypeEnum.TC => _campaignsCache,
            AddonTypeEnum.Map => _mapsCache,
            AddonTypeEnum.Mod => _modsCache,
            _ => throw new NotSupportedException($"Unsupported addon type: {addonType}.")
        };

        return cache;
    }

    private IReadOnlyList<BaseAddon> GetInstalledCampaigns()
    {
        var campaigns = new Dictionary<AddonId, BaseAddon>(_originalCampaignsProvider.GetOriginalCampaigns(_game));

        var installed = Snapshot(_campaignsCache);
        var sorted = _game.GameEnum is GameEnum.Wang
            ? installed.OrderByDescending(static x => x.AddonId.Id.Equals(nameof(WangAddonEnum.TwinDragon), StringComparison.OrdinalIgnoreCase))
                       .ThenByDescending(static x => x.AddonId.Id.Equals(nameof(WangAddonEnum.Wanton), StringComparison.OrdinalIgnoreCase))
                       .ThenBy(static x => x.Title)
            : installed.OrderBy(static x => x.Title);

        foreach (var campaign in sorted)
        {
            campaigns[campaign.AddonId] = campaign;
        }

        return [.. campaigns.Values];
    }

    /// <summary>Copies the last complete list without waiting for disk I/O.</summary>
    /// <param name="cache">The installed addons of one type.</param>
    /// <returns>A stable copy of the list.</returns>
    private static BaseAddon[] Snapshot(List<BaseAddon> cache)
    {
        lock (cache)
        {
            return [.. cache];
        }
    }

    /// <summary>Publishes a complete scan while preserving edits made during disk I/O.</summary>
    /// <param name="cache">The live list.</param>
    /// <param name="previous">The entries at the start of the scan.</param>
    /// <param name="scanned">The newly discovered entries.</param>
    private static void PublishScan(List<BaseAddon> cache, BaseAddon[] previous, List<BaseAddon> scanned)
    {
        lock (cache)
        {
            if (!cache.SequenceEqual(previous))
            {
                var added = cache.Except(previous).ToArray();
                var changed = previous.Except(cache).Concat(added).Select(static x => x.AddonId).ToHashSet();
                _ = scanned.RemoveAll(x => changed.Contains(x.AddonId));
                scanned.AddRange(added);
            }

            // Activation mutates the live objects in place, including dependencies and other versions.
            if (cache.Any(static addon => addon is AutoloadMod))
            {
                var enabled = new Dictionary<AddonId, bool>();

                foreach (var mod in cache.OfType<AutoloadMod>())
                {
                    enabled[mod.AddonId] = mod.IsEnabled;
                }

                foreach (var mod in scanned.OfType<AutoloadMod>())
                {
                    if (enabled.TryGetValue(mod.AddonId, out var isEnabled))
                    {
                        mod.IsEnabled = isEnabled;
                    }
                }
            }

            cache.Clear();
            cache.AddRange(scanned);
        }
    }

    /// <summary>Inserts or replaces an installed addon.</summary>
    /// <param name="addon">The parsed addon.</param>
    private void StoreAddon(BaseAddon addon)
    {
        var cache = GetCacheByAddonType(addon.Type);

        lock (cache)
        {
            var existing = cache.FindIndex(x => x.AddonId == addon.AddonId);

            if (existing >= 0)
            {
                cache[existing] = addon;
            }
            else
            {
                cache.Add(addon);
            }
        }
    }

    private async Task<List<BaseAddon>?> GetAddonFromFileAsync(string pathToFile)
    {
        if (pathToFile.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return await GetAddonFromJsonFileAsync(pathToFile).ConfigureAwait(false);
        }

        if (pathToFile.EndsWith(".map", StringComparison.OrdinalIgnoreCase))
        {
            return [GetLooseMapFromPath(pathToFile, _game.GameEnum)];
        }

        if (pathToFile.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return await GetAddonsFromArchiveAsync(pathToFile).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<List<BaseAddon>> GetAddonFromJsonFileAsync(string pathToFile)
    {
        var jsonStream = File.OpenRead(pathToFile);
        await using var jsonStreamScope = jsonStream.ConfigureAwait(false);
        var manifest = await JsonSerializer.DeserializeAsync(jsonStream, AddonManifestJsonContext.Default.AddonManifestJsonModel!).ConfigureAwait(false);

        if (manifest is null)
        {
            return [];
        }

        var addonDir = Path.GetDirectoryName(pathToFile)!;
        var gridFile = Directory.GetFiles(addonDir, "grid.*").FirstOrDefault();
        var previewFile = Directory.GetFiles(addonDir, "preview.*").FirstOrDefault();

        long? gridImageHash = null;

        if (gridFile is not null)
        {
            gridImageHash = Crc32Helper.GetCrc32(gridFile);
            var stream = File.OpenRead(gridFile);
            await using var streamScope = stream.ConfigureAwait(false);
            _ = _bitmapsCache.TryAddGridToCache(gridImageHash.Value, stream);
        }

        long? previewImageHash = null;

        if (previewFile is not null)
        {
            previewImageHash = Crc32Helper.GetCrc32(previewFile);
            var stream = File.OpenRead(previewFile);
            await using var streamScope = stream.ConfigureAwait(false);
            _ = _bitmapsCache.TryAddPreviewToCache(previewImageHash.Value, stream);
        }

        var parsedFile = new ParsedAddonFile
        {
            FileInfo = new AddonFilePathWrapper(addonDir, Path.GetFileName(pathToFile)),
            SupportedGame = manifest.SupportedGame.Game,
            Manifest = manifest,
            GridHash = gridImageHash,
            PreviewHash = previewImageHash
        };

        var addon = _addonFactory.GetAddonFromFile(parsedFile);

        return addon is not null ? [addon] : [];
    }

    private static LooseMap GetLooseMapFromPath(string pathToFile, GameEnum gameEnum)
    {
        var bloodIni = pathToFile.Replace(".map", ".ini", StringComparison.OrdinalIgnoreCase);
        var addonDir = Path.GetDirectoryName(pathToFile)!;

        return new LooseMap
        {
            AddonId = new(Path.GetFileName(pathToFile)),
            Type = AddonTypeEnum.Map,
            Title = Path.GetFileName(pathToFile),
            SupportedGame = new GameInfo(gameEnum),
            FileInfo = new AddonFilePathWrapper(addonDir, Path.GetFileName(pathToFile)),
            StartMap = new MapFileJsonModel
            {
                File = Path.GetFileName(pathToFile)
            },
            BloodIni = File.Exists(bloodIni) ? bloodIni : null,
            GridImageHash = null,
            Description = null,
            Author = null,
            ReleaseDate = null,
            MainDef = null,
            AdditionalDefs = null,
            DependentAddons = null,
            IncompatibleAddons = null,
            RequiredFeatures = null,
            PreviewImageHash = null,
            Executables = null,
            Options = null,
            IsFavorite = false,
            IsMetadataUpdateAvailable = false
        };
    }

    private async Task<List<BaseAddon>?> GetAddonsFromArchiveAsync(string pathToFile)
    {
        var extractResult = await _archivedAddonExtractor.TryExtractIfNeededAsync(pathToFile).ConfigureAwait(false);

        if (extractResult is null)
        {
            return null;
        }

        if (extractResult.Manifests is null or [])
        {
            if (extractResult.UnpackedTo is not null)
            {
                var grpInfo = Directory.EnumerateFiles(extractResult.UnpackedTo)
                                       .FirstOrDefault(static path => Path.GetFileName(path).Equals("addons.grpinfo", StringComparison.OrdinalIgnoreCase));

                if (grpInfo is not null && GrpInfoProvider.TryGetAddonsFromGrpInfo(grpInfo, out var campaigns))
                {
                    return campaigns;
                }
            }

            return null;
        }

        string effectivePath;
        bool isUnpacked;

        if (extractResult.UnpackedTo is not null)
        {
            effectivePath = Path.Combine(extractResult.UnpackedTo, "addon.json");
            isUnpacked = true;
        }
        else
        {
            effectivePath = pathToFile;
            isUnpacked = false;
        }

        long? gridImageHash;
        long? previewImageHash;

        if (isUnpacked)
        {
            var addonDir = Path.GetDirectoryName(effectivePath)!;
            var gridFile = Directory.GetFiles(addonDir, "grid.*").FirstOrDefault();
            var previewFile = Directory.GetFiles(addonDir, "preview.*").FirstOrDefault();

            if (gridFile is not null)
            {
                gridImageHash = Crc32Helper.GetCrc32(gridFile);
                var stream = File.OpenRead(gridFile);
                await using var streamScope = stream.ConfigureAwait(false);
                _ = _bitmapsCache.TryAddGridToCache(gridImageHash.Value, stream);
            }
            else
            {
                gridImageHash = null;
            }

            if (previewFile is not null)
            {
                previewImageHash = Crc32Helper.GetCrc32(previewFile);
                var stream = File.OpenRead(previewFile);
                await using var streamScope = stream.ConfigureAwait(false);
                _ = _bitmapsCache.TryAddPreviewToCache(previewImageHash.Value, stream);
            }
            else
            {
                previewImageHash = null;
            }
        }
        else
        {
            using var archive = ArchiveFactory.OpenArchive(pathToFile);
#pragma warning disable CA2007 // 'await using' on a nullable value type cannot be configured with ConfigureAwait
            await using var cover = ImageHelper.GetCoverFromArchive(archive);
            await using var preview = ImageHelper.GetPreviewFromArchive(archive);
#pragma warning restore CA2007

            gridImageHash = cover?.Crc;
            previewImageHash = preview?.Crc;

            if (cover.HasValue)
            {
                _ = _bitmapsCache.TryAddGridToCache(cover.Value.Crc, cover.Value.Stream);
            }

            if (preview.HasValue)
            {
                _ = _bitmapsCache.TryAddPreviewToCache(preview.Value.Crc, preview.Value.Stream);
            }
        }

        List<BaseAddon> addons = [];

        var isZip = !isUnpacked;

        foreach (var manifest in extractResult.Manifests)
        {
            var fileInfo = isUnpacked
                ? new AddonFilePathWrapper(Path.GetDirectoryName(effectivePath)!, Path.GetFileName(effectivePath))
                : new AddonFilePathWrapper(pathToFile, $"addon{GetManifestSuffix(manifest, extractResult.Manifests)}.json");

            var parsedFile = new ParsedAddonFile
            {
                FileInfo = fileInfo,
                SupportedGame = manifest.SupportedGame.Game,
                Manifest = manifest,
                GridHash = gridImageHash,
                PreviewHash = previewImageHash
            };

            var addon = _addonFactory.GetAddonFromFile(parsedFile);

            if (addon is not null)
            {
                addons.Add(addon);
            }
        }

        return addons;
    }

    private static string GetManifestSuffix(AddonManifestJsonModel manifest, IReadOnlyList<AddonManifestJsonModel> allManifests)
    {
        if (allManifests.Count <= 1)
        {
            return string.Empty;
        }

        for (var i = 0; i < allManifests.Count; i++)
        {
            if (allManifests[i] == manifest)
            {
                return (i + 1).ToString();
            }
        }

        return string.Empty;
    }

    private void OnMetadataInitialized(object? sender, EventArgs e)
    {
        RefreshMetadata(Snapshot(_campaignsCache));
        RefreshMetadata(Snapshot(_mapsCache));
        RefreshMetadata(Snapshot(_modsCache));
        AddonsChangedEvent?.Invoke(_game.GameEnum, null);
    }

    /// <summary>Checks metadata for a published snapshot without holding its list lock.</summary>
    /// <param name="addons">Installed addons to check.</param>
    private void RefreshMetadata(IEnumerable<BaseAddon> addons)
    {
        foreach (var addon in addons)
        {
            if (addon.FileInfo is not { } file)
            {
                continue;
            }

            try
            {
                addon.IsMetadataUpdateAvailable = _metadataProvider.IsMetadataUpdateAvailable(addon.AddonId, file);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                _logger.LogError(ex, "Skipping unreadable addon metadata at {Path}.", file.PathToFile);
            }
        }
    }

    private void OnMetadataUpdated(object? sender, ParsedAddonFile e)
    {
        if (e.Manifest is null)
        {
            return;
        }

        try
        {
            if (_game.GameEnum != e.Manifest.SupportedGame.Game)
            {
                return;
            }

            var cache = GetCacheByAddonType(e.Manifest.AddonType);

            var oldVersion = Snapshot(cache).FirstOrDefault(x => x.AddonId == e.Manifest.AddonId);

            if (oldVersion is null)
            {
                throw new InvalidOperationException($"Metadata update target not found in cache: {e.Manifest.AddonId}");
            }

            AddAddon(e);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Error while updating metadata.");
        }
    }
}
