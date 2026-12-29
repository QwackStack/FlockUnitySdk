using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Flock.Exceptions;
using Flock.Http;
using Flock.Interfaces;
using Flock.Models;
using UnityEngine;
using UnityEngine.Networking;

namespace Flock.Providers
{
    public class FlockAssetProvider : FlockProviderBase, IAssetProvider
    {
        private const string SnapshotCategory = "asset";
        private const string IndexKey = "asset_index";

        private readonly FlockAssetCache _cache;
        private readonly Dictionary<string, AssetSchema> _assetsById = new Dictionary<string, AssetSchema>();
        private bool _allAssetsFetched;
        private bool _diskIndexLoaded;
        private Task<List<AssetSchema>> _allAssetsFetchTask;
        private FlockTurns _downloadTurns;

        public FlockAssetProvider(FlockClient client) : base(client)
        {
            _cache = new FlockAssetCache(
                client.InitConfig.AssetCacheDirectory,
                client.InitConfig.AssetCacheMaxSizeMB);
            _cache.DeleteLeftOverFiles();
            int cap = client.InitConfig.AssetMaxConcurrentDownloads;
            _downloadTurns = cap > 0 ? new FlockTurns(cap) : null;
        }

        public string CacheDirectory => _cache.Directory;

        public async Task<List<AssetSchema>> GetAllAsync(CancellationToken cancellationToken = default)
        {
            if (_allAssetsFetched)
                return new List<AssetSchema>(_assetsById.Values);
            if (_allAssetsFetchTask != null)
                return await WaitForSharedReadAsync(_allAssetsFetchTask, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            // The offline branch returns before its first await, so its finally already nulled this field -
            // pinning a completed task here would serve that one result forever.
            Task<List<AssetSchema>> fetch = FetchAllAssetsAsync(CancellationToken.None);
            _allAssetsFetchTask = fetch.IsCompleted ? null : fetch;
            return await WaitForSharedReadAsync(fetch, cancellationToken);
        }

        private async Task<List<AssetSchema>> FetchAllAssetsAsync(CancellationToken cancellationToken)
        {
            try
            {
                if (ASavedCopyAnswers(_askForTheListAgainAt)
                    && TryLoadDiskIndex())
                    return new List<AssetSchema>(_assetsById.Values);

                int dropsWhenSent = ReadsDropped;
                try
                {
                    List<AssetSchema> assets = await ExecuteAsync(async () =>
                    {
                        string url = $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.Asset}";
                        GenericResponse<List<AssetSchema>> response = await FlockHttpClient.GetAsync<GenericResponse<List<AssetSchema>>>(
                            url, Client.GetBaseHeaders(), cancellationToken);
                        ValidateResponse(response);
                        return response.Result;
                    }, "Fetch assets", cancellationToken);

                    if (dropsWhenSent != ReadsDropped)
                        return assets;
                    _assetsById.Clear();
                    _fromDisk.Clear();
                    foreach (AssetSchema asset in assets)
                        IndexAsset(asset);
                    _allAssetsFetched = true;
                    _diskIndexLoaded = true;
                    PersistIndex();
                    return new List<AssetSchema>(_assetsById.Values);
                }
                catch (FlockException e)
                {
                    if (ASavedCopyMayStandIn(e) && TryLoadDiskIndex())
                    {
                        if (dropsWhenSent == ReadsDropped)
                            _askForTheListAgainAt = _askForRecordsAgainAt = AskAgainAt;
                        Client.Logger.LogWarning("Fetch assets: serving cached snapshot (network unavailable)");
                        return new List<AssetSchema>(_assetsById.Values);
                    }
                    throw;
                }
            }
            finally
            {
                _allAssetsFetchTask = null;
            }
        }

        public async Task<AssetSchema> GetByIdAsync(string assetId, CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(assetId, "Asset ID");
            TryLoadDiskIndex();
            // One known only from disk is asked for again once there is a connection.
            bool known = _assetsById.TryGetValue(assetId, out AssetSchema indexed);
            if (known && (!_fromDisk.Contains(assetId) || ASavedCopyAnswers(_askForRecordsAgainAt)))
                return indexed;

            int dropsWhenSent = ReadsDropped;
            try
            {
                AssetSchema asset = await FetchRecordAsync(assetId, cancellationToken, known ? 0 : (int?)null);
                if (dropsWhenSent == ReadsDropped)
                    RememberRecord(asset);
                return asset;
            }
            catch (FlockException e)
            {
                if (ASavedCopyMayStandIn(e)
                    && TryLoadDiskIndex()
                    && _assetsById.TryGetValue(assetId, out AssetSchema fallback))
                {
                    if (dropsWhenSent == ReadsDropped)
                        _askForRecordsAgainAt = AskAgainAt;
                    Client.Logger.LogWarning($"Fetch asset {assetId}: serving cached snapshot (network unavailable)");
                    return fallback;
                }
                throw;
            }
        }

        public async Task<AssetSchema> GetByNameAsync(string name, CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(name, "Asset Name");
            // No BE by-name endpoint; fetch all and filter client-side.
            foreach (AssetSchema asset in await GetAllAsync(cancellationToken))
            {
                if (asset?.Name == name)
                    return asset;
            }
            throw new FlockException($"No asset named '{name}' in this game version")
                {
                    Hint = "Upload it in the Flock dashboard and publish it to this game version; names match exactly, letter case included."
                };
        }

        public async Task<T> DownloadAsync<T>(string assetId, CancellationToken cancellationToken = default) where T : class
        {
            AssetSchema asset = await GetByIdAsync(assetId, cancellationToken);
            return await DownloadAsync<T>(asset, null, cancellationToken);
        }

        public async Task<T> DownloadAsync<T>(string assetId, IProgress<float> progress, CancellationToken cancellationToken = default) where T : class
        {
            AssetSchema asset = await GetByIdAsync(assetId, cancellationToken);
            return await DownloadAsync<T>(asset, progress, cancellationToken);
        }

        public Task<T> DownloadAsync<T>(AssetSchema asset, CancellationToken cancellationToken = default) where T : class
        {
            return DownloadAsync<T>(asset, null, cancellationToken);
        }

        public async Task<T> DownloadAsync<T>(AssetSchema asset, IProgress<float> progress, CancellationToken cancellationToken = default) where T : class
        {
            try
            {
                return await DownloadOnceAsync<T>(asset, progress, cancellationToken);
            }
            catch (FlockNetworkException refused) when (IsRefusedLink(refused))
            {
                AssetSchema fresh = await RefetchRecordAsync(asset, cancellationToken);
                if (fresh == null)
                    throw;
                return await DownloadOnceAsync<T>(fresh, progress, cancellationToken);
            }
        }

        private async Task<T> DownloadOnceAsync<T>(AssetSchema asset, IProgress<float> progress, CancellationToken cancellationToken) where T : class
        {
            if (asset == null)
                throw new FlockValidationException("No asset was given") { Hint = "Pass an asset read from Flock with Assets.GetAllAsync, GetByIdAsync or GetByNameAsync." };
            if (string.IsNullOrEmpty(asset.S3DownloadUrl))
                throw new FlockValidationException($"Asset '{asset.Name ?? asset.Id}' has no download address") { Hint = "Upload the asset's file in the Flock dashboard and publish it again." };

            bool cacheEnabled = UsesTheCache;
            if (cacheEnabled && _cache.MaxSizeBytes > 0
                && asset.SizeBytes.HasValue && asset.SizeBytes.Value > _cache.MaxSizeBytes)
            {
                Client.Logger.LogWarning(
                    $"Asset '{asset.Name ?? asset.Id}' ({asset.SizeBytes.Value} bytes) exceeds cache cap " +
                    $"({_cache.MaxSizeBytes} bytes); caching disabled for this asset.");
                cacheEnabled = false;
            }
            string cachedUrl = null;
            bool cacheHit = cacheEnabled && _cache.TryGetCachedFileUrl(asset.Id, asset.UpdatedAt, out cachedUrl);
            string sourceUrl = cacheHit ? cachedUrl : asset.S3DownloadUrl;

            int dropsWhenSent = ReadsDropped;
            return await Client.RetryHandler.ExecuteAsync(async () =>
            {
                UnityWebRequest req = BuildRequest<T>(sourceUrl, asset);
                using (req)
                {
                    await SendAsync(req, $"Download asset '{asset.Name}'", Client.InitConfig.AssetDownloadTimeout, cancellationToken, progress);

                    if (!cacheHit && cacheEnabled && dropsWhenSent == ReadsDropped)
                    {
                        try
                        {
                            _cache.Write(asset.Id, asset.UpdatedAt, req.downloadHandler?.data);
                        }
                        catch (Exception ex)
                        {
                            Client.Logger.LogWarning($"Failed to write asset cache for '{asset.Name}': {ex.Message}");
                        }
                    }

                    return Extract<T>(req);
                }
            }, cancellationToken, maxRetriesOverride: Client.InitConfig.AssetDownloadRetryCount);
        }

        public async Task<List<T>> DownloadAsync<T>(IEnumerable<string> assetIds, CancellationToken cancellationToken = default) where T : class
        {
            if (assetIds == null)
                return new List<T>();

            List<AssetSchema> schemas = new List<AssetSchema>();
            foreach (string id in assetIds)
                schemas.Add(await GetByIdAsync(id, cancellationToken));
            return await DownloadAsync<T>(schemas, cancellationToken);
        }

        public async Task<List<T>> DownloadAsync<T>(IEnumerable<AssetSchema> assets, CancellationToken cancellationToken = default) where T : class
        {
            if (assets == null)
                return new List<T>();

            Task<T>[] tasks = assets.Select(a => ThrottledDownloadAsync<T>(a, cancellationToken)).ToArray();
            T[] results = await Task.WhenAll(tasks);
            return results.ToList();
        }

        private async Task<T> ThrottledDownloadAsync<T>(AssetSchema asset, CancellationToken cancellationToken) where T : class
        {
            if (_downloadTurns == null)
                return await DownloadAsync<T>(asset, null, cancellationToken);

            await _downloadTurns.TakeAsync(cancellationToken);
            try
            {
                return await DownloadAsync<T>(asset, null, cancellationToken);
            }
            finally
            {
                _downloadTurns.Release();
            }
        }

        private async Task ThrottledDownloadToCacheAsync(AssetSchema asset, CancellationToken cancellationToken)
        {
            if (_downloadTurns == null)
            {
                await DownloadToCacheAsync(asset, null, cancellationToken);
                return;
            }

            await _downloadTurns.TakeAsync(cancellationToken);
            try
            {
                await DownloadToCacheAsync(asset, null, cancellationToken);
            }
            finally
            {
                _downloadTurns.Release();
            }
        }

        // Storage refuses a signed link it no longer honours with 401 or 403; a link lasts minutes, a record is kept all session and between launches.
        private static bool IsRefusedLink(FlockNetworkException ex) => ex.StatusCode == 401 || ex.StatusCode == 403;

        // The record behind a refused link, fetched again for a fresh link and kept; null when that fails, so the caller reports its own refusal.
        private async Task<AssetSchema> RefetchRecordAsync(AssetSchema stale, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(stale.Id))
                return null;
            Client.Logger.LogDebug($"Download link for asset '{stale.Name ?? stale.Id}' was refused; fetching a fresh one and trying once more");
            int dropsWhenSent = ReadsDropped;
            try
            {
                AssetSchema fresh = await FetchRecordAsync(stale.Id, cancellationToken);
                if (fresh == null || string.IsNullOrEmpty(fresh.S3DownloadUrl))
                    return null;
                if (dropsWhenSent == ReadsDropped)
                    RememberRecord(fresh);
                return fresh;
            }
            catch (FlockException ex)
            {
                Client.Logger.LogWarning($"Download of asset '{stale.Name ?? stale.Id}' was refused, and fetching a fresh link failed: {ex.Message}");
                return null;
            }
        }

        // Straight to the network: this is the by-id read and the fresh-link fetch alike, and a kept record would defeat the second.
        private Task<AssetSchema> FetchRecordAsync(string assetId, CancellationToken cancellationToken, int? maxRetriesOverride = null)
        {
            return ExecuteAsync(async () =>
            {
                string url = $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.AssetById(assetId)}";
                GenericResponse<AssetSchema> response = await FlockHttpClient.GetAsync<GenericResponse<AssetSchema>>(
                    url, Client.GetBaseHeaders(), cancellationToken);
                ValidateResponse(response);
                return response.Result;
            }, $"Fetch asset {assetId}", cancellationToken, maxRetriesOverride: maxRetriesOverride);
        }

        // Keeps a record fetched on its own, merged over the saved list first so a partial run never shrinks it.
        private void RememberRecord(AssetSchema asset)
        {
            TryLoadDiskIndex();
            IndexAsset(asset);
            PersistIndex();
        }

        public void ClearCache()
        {
            try
            {
                _cache.Clear();
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"Failed to clear asset cache: {ex.Message}");
            }

            _assetsById.Clear();
            _fromDisk.Clear();
            _askForTheListAgainAt = _askForRecordsAgainAt = TimeSpan.Zero;
            _allAssetsFetched = false;
            _diskIndexLoaded = false;
            _allAssetsFetchTask = null;
            DeleteSnapshotCategory(SnapshotCategory);
        }

        private void IndexAsset(AssetSchema asset)
        {
            if (asset == null || string.IsNullOrEmpty(asset.Id))
                return;
            _assetsById[asset.Id] = asset;
            _fromDisk.Remove(asset.Id);
        }

        // The assets no server answer has brought since this launch started.
        private readonly HashSet<string> _fromDisk = new HashSet<string>();
        private TimeSpan _askForRecordsAgainAt;
        // Its own: the records kept from by-id reads may be only some of the list.
        private TimeSpan _askForTheListAgainAt;

        // Merges last-known disk entries under live ones so a partial run never clobbers a fuller index.
        private bool TryLoadDiskIndex()
        {
            if (_diskIndexLoaded)
                return _assetsById.Count > 0;

            _diskIndexLoaded = true;
            if (!TryReadSnapshot(SnapshotCategory, IndexKey, out List<AssetSchema> assets))
                return false;

            foreach (AssetSchema asset in assets)
            {
                if (asset == null || string.IsNullOrEmpty(asset.Id) || _assetsById.ContainsKey(asset.Id))
                    continue;
                _assetsById[asset.Id] = asset;
                _fromDisk.Add(asset.Id);
            }
            return _assetsById.Count > 0;
        }

        private void PersistIndex()
        {
            WriteSnapshot(SnapshotCategory, IndexKey, new List<AssetSchema>(_assetsById.Values));
        }

        // A browser refuses to read a saved file back through its address, so the asset cache is never used there.
        internal bool RunsInABrowser = Application.platform == RuntimePlatform.WebGLPlayer;

        private bool UsesTheCache => Client.InitConfig.EnableAssetCache && !RunsInABrowser;

        // Reports literal on-disk presence; does not consult EnableAssetCache.
        /// <summary>Whether this version of the asset is on disk. Asking does not count as a use, so it does not change what is evicted next.</summary>
        public bool IsCached(string assetId, DateTime updatedAt)
        {
            if (string.IsNullOrEmpty(assetId) || RunsInABrowser) return false;
            return _cache.Contains(assetId, updatedAt);
        }

        public bool IsCached(AssetSchema asset)
        {
            return asset != null && IsCached(asset.Id, asset.UpdatedAt);
        }

        public List<AssetSchema> GetUncached(IEnumerable<AssetSchema> assets)
        {
            List<AssetSchema> result = new List<AssetSchema>();
            if (assets == null)
                return result;
            foreach (AssetSchema asset in assets)
            {
                if (asset != null && !IsCached(asset))
                    result.Add(asset);
            }
            return result;
        }

        public async Task PreloadAsync(Func<AssetSchema, bool> predicate, IProgress<float> progress = null, CancellationToken cancellationToken = default)
        {
            if (predicate == null)
                throw new FlockValidationException("No predicate was given") { Hint = "Pass a function that picks the assets to preload." };

            List<AssetSchema> all = await GetAllAsync(cancellationToken);
            List<AssetSchema> targets = new List<AssetSchema>();
            foreach (AssetSchema asset in all)
            {
                if (predicate(asset))
                    targets.Add(asset);
            }

            if (targets.Count == 0)
            {
                progress?.Report(1f);
                return;
            }

            int completed = 0;
            Task[] tasks = targets.Select(async asset =>
            {
                await ThrottledDownloadToCacheAsync(asset, cancellationToken);
                System.Threading.Interlocked.Increment(ref completed);
                progress?.Report((float)completed / targets.Count);
            }).ToArray();

            await Task.WhenAll(tasks);
        }

        public async Task PreloadAsync(string assetId, CancellationToken cancellationToken = default)
        {
            AssetSchema asset = await GetByIdAsync(assetId, cancellationToken);
            await DownloadToCacheAsync(asset, null, cancellationToken);
        }

        public Task PreloadAsync(AssetSchema asset, CancellationToken cancellationToken = default)
        {
            return DownloadToCacheAsync(asset, null, cancellationToken);
        }

        // Writes the asset to the disk cache without decoding it into a texture, clip or string. Used by PreloadAsync.
        // The download is still held in memory whole (UnityWebRequest's buffer) before it is written.
        private async Task DownloadToCacheAsync(AssetSchema asset, IProgress<float> progress, CancellationToken cancellationToken)
        {
            try
            {
                await DownloadToCacheOnceAsync(asset, progress, cancellationToken);
            }
            catch (FlockNetworkException refused) when (IsRefusedLink(refused))
            {
                AssetSchema fresh = await RefetchRecordAsync(asset, cancellationToken);
                if (fresh == null)
                    throw;
                await DownloadToCacheOnceAsync(fresh, progress, cancellationToken);
            }
        }

        private async Task DownloadToCacheOnceAsync(AssetSchema asset, IProgress<float> progress, CancellationToken cancellationToken)
        {
            if (asset == null)
                throw new FlockValidationException("No asset was given") { Hint = "Pass an asset read from Flock with Assets.GetAllAsync, GetByIdAsync or GetByNameAsync." };
            if (string.IsNullOrEmpty(asset.S3DownloadUrl))
                throw new FlockValidationException($"Asset '{asset.Name ?? asset.Id}' has no download address") { Hint = "Upload the asset's file in the Flock dashboard and publish it again." };

            bool cacheEnabled = UsesTheCache;
            if (cacheEnabled && _cache.MaxSizeBytes > 0
                && asset.SizeBytes.HasValue && asset.SizeBytes.Value > _cache.MaxSizeBytes)
            {
                Client.Logger.LogWarning(
                    $"Asset '{asset.Name ?? asset.Id}' ({asset.SizeBytes.Value} bytes) exceeds cache cap " +
                    $"({_cache.MaxSizeBytes} bytes); caching disabled for this asset.");
                cacheEnabled = false;
            }

            if (cacheEnabled && _cache.TryGetCachedFileUrl(asset.Id, asset.UpdatedAt, out _))
            {
                progress?.Report(1f);
                return; // already on disk
            }

            int dropsWhenSent = ReadsDropped;
            await Client.RetryHandler.ExecuteAsync<bool>(async () =>
            {
                UnityWebRequest req = UnityWebRequest.Get(asset.S3DownloadUrl);
                using (req)
                {
                    await SendAsync(req, $"Preload asset '{asset.Name}'", Client.InitConfig.AssetDownloadTimeout, cancellationToken, progress);
                    if (cacheEnabled && dropsWhenSent == ReadsDropped)
                    {
                        try
                        {
                            _cache.Write(asset.Id, asset.UpdatedAt, req.downloadHandler?.data);
                        }
                        catch (Exception ex)
                        {
                            Client.Logger.LogWarning($"Failed to write preload cache for '{asset.Name}': {ex.Message}");
                        }
                    }
                }
                return true;
            }, cancellationToken, maxRetriesOverride: Client.InitConfig.AssetDownloadRetryCount);
        }

        
        private static UnityWebRequest BuildRequest<T>(string url, AssetSchema asset) where T : class
        {
            Type t = typeof(T);
            if (t == typeof(Texture2D) || t == typeof(Sprite))
                return UnityWebRequestTexture.GetTexture(url);
            if (t == typeof(AudioClip))
                return UnityWebRequestMultimedia.GetAudioClip(url, ResolveAudioType(asset?.ExtensionType));
            return UnityWebRequest.Get(url);
        }

        private static AudioType ResolveAudioType(string extensionType)
        {
            if (string.IsNullOrEmpty(extensionType)) return AudioType.UNKNOWN;
            switch (extensionType.Trim().TrimStart('.').ToLowerInvariant())
            {
                case "mp3": return AudioType.MPEG;
                case "wav": return AudioType.WAV;
                case "ogg": return AudioType.OGGVORBIS;
                case "aif":
                case "aiff": return AudioType.AIFF;
                default: return AudioType.UNKNOWN;
            }
        }

        private static T Extract<T>(UnityWebRequest req) where T : class
        {
            Type t = typeof(T);
            if (t == typeof(Texture2D))
                return DownloadHandlerTexture.GetContent(req) as T;
            if (t == typeof(Sprite))
            {
                Texture2D tex = DownloadHandlerTexture.GetContent(req);
                return Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f)) as T;
            }
            if (t == typeof(AudioClip))
                return DownloadHandlerAudioClip.GetContent(req) as T;
            if (t == typeof(string))
                return req.downloadHandler.text as T;
            if (t == typeof(byte[]))
                return req.downloadHandler.data as T;

            throw new FlockValidationException($"An asset cannot be read as {t.Name}") { Hint = "Ask for a Texture2D, Sprite, AudioClip, string or byte[]." };
        }

        private static async Task SendAsync(UnityWebRequest req, string context, TimeSpan timeout, CancellationToken cancellationToken, IProgress<float> progress = null)
        {
            if (timeout > TimeSpan.Zero)
                req.timeout = (int)Math.Ceiling(timeout.TotalSeconds);

            UnityWebRequestAsyncOperation op = req.SendWebRequest();
            while (!op.isDone)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    req.Abort();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                progress?.Report(req.downloadProgress);
                await Task.Yield();
            }
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(1f);

            if (req.result != UnityWebRequest.Result.Success)
            {
                // Asset files come from storage, not the Flock server, so its answers get storage's own fixes.
                // A lost connection is no answer, though Unity reports 500 for one in a browser and the status already received elsewhere.
                int? status = req.responseCode > 0 && req.result != UnityWebRequest.Result.ConnectionError ? (int)req.responseCode : (int?)null;
                string cause = status.HasValue
                    ? $"The storage that serves the asset refused the download ({req.error})"
                    : $"Could not reach the storage that serves the asset ({req.error})";
                throw new FlockNetworkException(cause)
                {
                    Body = req.error,
                    StatusCode = status,
                    Operation = context,
                    Hint = FlockErrorHints.ForStorageDownload(status)
                };
            }
        }
    }
}
