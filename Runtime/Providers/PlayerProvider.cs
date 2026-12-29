using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Flock.Models;
using Flock.Http;
using Flock.Interfaces;
using Flock.Exceptions;

namespace Flock.Providers
{
    public class PlayerProvider : FlockProviderBase, IPlayerService
    {
        private readonly Dictionary<string, PlayerTemplateSchema> _templatesById = new Dictionary<string, PlayerTemplateSchema>();
        private readonly Dictionary<string, string> _templateIdByName = new Dictionary<string, string>();
        private bool _allTemplatesFetched;
        private Task<List<PlayerTemplateSchema>> _allTemplatesFetchTask;

        private readonly Dictionary<string, Dictionary<string, PlayerData>> _playerDataByPlayerCache = new Dictionary<string, Dictionary<string, PlayerData>>();
        private readonly Dictionary<string, Task<Dictionary<string, PlayerData>>> _playerDataFetchTasks = new Dictionary<string, Task<Dictionary<string, PlayerData>>>();
        // Counts every time cached player data is dropped, so a read already on its way never puts back what was dropped.
        private int _playerDataDrops;
        // Which read is a player's one on its way, so a read ending late never takes a newer one's place away.
        private readonly Dictionary<string, int> _playerDataFetchNumbers = new Dictionary<string, int>();
        private int _playerDataFetchesSent;

        private const string SnapshotCategory = "player_template";

        public PlayerProvider(FlockClient client) : base(client) { }

        /// <summary>
        /// Clears cached player templates and the per-player PlayerData snapshot used by
        /// <see cref="GetMyDataByTemplateAsync"/>. Call after a write or when switching player.
        /// </summary>
        public void ClearCache()
        {
            _templatesById.Clear();
            _templateIdByName.Clear();
            _allTemplatesFetched = false;
            _allTemplatesFetchTask = null;
            _playerDataDrops++;
            _playerDataByPlayerCache.Clear();
            _playerDataFetchTasks.Clear();
            DeleteSnapshotCategory(SnapshotCategory);
        }

        // Class B write-through: game commands and money answers hand their server-returned row here.
        internal void ApplyServerPlayerData(PlayerData data)
        {
            if (data == null || string.IsNullOrEmpty(data.PlayerId))
                return;
            // Newer than any read of the player's data already on its way: that read is not kept, and a read from now on is sent afresh.
            _playerDataDrops++;
            _playerDataFetchTasks.Remove(data.PlayerId);
            if (string.IsNullOrEmpty(data.PlayerTemplateId))
                return;

            // Two answers can arrive out of order: the row the server changed last stays. An equal time is taken, as a grant's answer can carry the time of the change before it.
            if (_playerDataByPlayerCache.TryGetValue(data.PlayerId, out Dictionary<string, PlayerData> byTemplate)
                && !(byTemplate.TryGetValue(data.PlayerTemplateId, out PlayerData kept) && kept.Id == data.Id && kept.UpdatedAt > data.UpdatedAt))
                byTemplate[data.PlayerTemplateId] = data.LeaderboardRefusals != null && data.LeaderboardRefusals.Count > 0
                    ? data.WithoutLeaderboardRefusals()
                    : data;
        }

        // Last-known cached row by player-data id (cache is template-keyed, so this is a linear scan). Used by offline writes to echo current state.
        internal PlayerData TryGetCachedRow(string playerDataId)
        {
            if (string.IsNullOrEmpty(playerDataId))
                return null;
            foreach (Dictionary<string, PlayerData> byTemplate in _playerDataByPlayerCache.Values)
                foreach (PlayerData pd in byTemplate.Values)
                    if (pd != null && pd.Id == playerDataId)
                        return pd;
            return null;
        }

        // Evicts the cache entry for the player owning this row so the next read re-fetches authoritative state. Whole-player because the per-player cache is all-or-nothing (no single-row refetch path).
        internal void EvictPlayerCacheByRow(string playerDataId)
        {
            if (string.IsNullOrEmpty(playerDataId))
                return;
            string ownerPlayerId = null;
            foreach (KeyValuePair<string, Dictionary<string, PlayerData>> entry in _playerDataByPlayerCache)
            {
                foreach (PlayerData pd in entry.Value.Values)
                    if (pd != null && pd.Id == playerDataId)
                    {
                        ownerPlayerId = entry.Key;
                        break;
                    }
                if (ownerPlayerId != null)
                    break;
            }
            ForgetPlayerData(ownerPlayerId);
        }

        // Drops the player's cached data and any read of it already on its way, so the next read asks the server.
        internal void ForgetPlayerData(string playerId)
        {
            if (string.IsNullOrEmpty(playerId))
                return;
            _playerDataDrops++;
            _playerDataByPlayerCache.Remove(playerId);
            _playerDataFetchTasks.Remove(playerId);
        }

        public async Task<PlayerData> GetDataByIdAsync(string playerDataId, CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(playerDataId, "Player Data ID");

            return await ExecuteAsync(async () =>
            {
                GenericResponse<PlayerData> response = await FlockHttpClient.GetAsync<GenericResponse<PlayerData>>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.PlayerDataById(playerDataId)}", Client.GetBaseHeaders(), cancellationToken);
                ValidateResponse(response);
                return response.Result;
            }, $"Fetch player data {playerDataId}", cancellationToken);
        }

        public async Task<PaginatedResponse<PlayerData>> GetAllDataAsync(string playerId = null, int page = 1, int limit = 100, CancellationToken cancellationToken = default)
        {
            return await ExecuteAsync(async () =>
            {
                string url = $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.PlayerData}?page={page}&limit={limit}";
                if (!string.IsNullOrEmpty(playerId))
                    url += $"&player_id={playerId}";

                return await FlockHttpClient.GetAsync<PaginatedResponse<PlayerData>>(
                    url, Client.GetBaseHeaders(), cancellationToken);
            }, "Fetch player data list", cancellationToken);
        }

        internal async Task<List<PlayerTemplateSchema>> GetTemplatesAsync(CancellationToken cancellationToken = default)
        {
            if (_allTemplatesFetched)
                return new List<PlayerTemplateSchema>(_templatesById.Values);
            if (_allTemplatesFetchTask != null)
                return await WaitForSharedReadAsync(_allTemplatesFetchTask, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            // Never pin a task that already finished — see the same guard in FlockAssetProvider.GetAllAsync.
            Task<List<PlayerTemplateSchema>> fetch = FetchAllTemplatesAsync(CancellationToken.None);
            _allTemplatesFetchTask = fetch.IsCompleted ? null : fetch;
            return await WaitForSharedReadAsync(fetch, cancellationToken);
        }

        private async Task<List<PlayerTemplateSchema>> FetchAllTemplatesAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await FetchToKeepAsync(
                    SnapshotCategory, "all", async () =>
                    {
                        string url = $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.PlayerTemplate}";
                        GenericResponse<List<PlayerTemplateSchema>> response = await FlockHttpClient.GetAsync<GenericResponse<List<PlayerTemplateSchema>>>(
                            url, Client.GetBaseHeaders(), cancellationToken);
                        ValidateResponse(response);
                        return response.Result;
                    }, "Fetch player templates", templates =>
                    {
                        foreach (PlayerTemplateSchema t in templates)
                            IndexTemplate(t);
                        _allTemplatesFetched = true;
                    }, cancellationToken);
            }
            finally
            {
                _allTemplatesFetchTask = null;
            }
        }

        internal async Task<PlayerTemplateSchema> GetTemplateByIdAsync(string playerTemplateId, CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(playerTemplateId, "Player Template ID");
            if (_templatesById.TryGetValue(playerTemplateId, out PlayerTemplateSchema cached))
                return cached;
            if (TryFindInSavedLists(template => template.Id == playerTemplateId, out PlayerTemplateSchema saved))
                return saved;

            int dropsWhenSent = ReadsDropped;
            return await ExecuteAsync(async () =>
            {
                string url = $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.PlayerTemplateById(playerTemplateId)}";
                GenericResponse<PlayerTemplateSchema> response = await FlockHttpClient.GetAsync<GenericResponse<PlayerTemplateSchema>>(
                    url, Client.GetBaseHeaders(), cancellationToken);
                ValidateResponse(response);
                if (dropsWhenSent == ReadsDropped)
                    IndexTemplate(response.Result);
                return response.Result;
            }, $"Fetch player template {playerTemplateId}", cancellationToken);
        }

        internal async Task<PlayerTemplateSchema> GetTemplateByNameAsync(string name, CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(name, "Player Template Name");
            if (_templateIdByName.TryGetValue(name, out string id) && _templatesById.TryGetValue(id, out PlayerTemplateSchema cached))
                return cached;
            if (TryFindInSavedLists(template => template.Name == name, out PlayerTemplateSchema saved))
                return saved;

            int dropsWhenSent = ReadsDropped;
            return await ExecuteAsync(async () =>
            {
                string url = $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.PlayerTemplateByName(name)}";
                GenericResponse<PlayerTemplateSchema> response = await FlockHttpClient.GetAsync<GenericResponse<PlayerTemplateSchema>>(
                    url, Client.GetBaseHeaders(), cancellationToken);
                ValidateResponse(response);
                if (dropsWhenSent == ReadsDropped)
                    IndexTemplate(response.Result);
                return response.Result;
            }, $"Fetch player template by name {name}", cancellationToken);
        }

        private void IndexTemplate(PlayerTemplateSchema t)
        {
            if (t == null || string.IsNullOrEmpty(t.Id)) return;
            _templatesById[t.Id] = t;
            if (!string.IsNullOrEmpty(t.Name))
                _templateIdByName[t.Name] = t.Id;
        }

        /// <summary>
        /// Resolves the current authenticated player's PlayerData for a given template,
        /// using <see cref="FlockClient.CurrentPlayerId"/>. Returns null if no row exists.
        /// First call paginates and caches all the player's PlayerData; subsequent
        /// calls (any template) are served from memory until <see cref="ClearCache"/>,
        /// except that a row missing from memory is asked for again while online.
        /// </summary>
        public async Task<PlayerData> GetMyDataByTemplateAsync(string playerTemplateId, CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(playerTemplateId, "Player Template ID");
            string playerId = Client.CurrentPlayerId;
            if (string.IsNullOrEmpty(playerId) && Client.IsLocalPlayer)
                throw Client.NoPlayerSignedIn();
            RequireNotEmpty(playerId, "Signed-in player's id", FlockErrorHints.SignInFirst);

            bool keptEarlier = _playerDataByPlayerCache.TryGetValue(playerId, out Dictionary<string, PlayerData> byTemplate);
            // The server may have made the row since the kept ones were read.
            if (!keptEarlier || (!byTemplate.ContainsKey(playerTemplateId) && IsServerReachable()))
                byTemplate = await FetchByTemplateAsync(playerId, cancellationToken);
            if (byTemplate.TryGetValue(playerTemplateId, out PlayerData pd))
                return pd;

            Client.Logger.LogError($"No player data found for template {playerTemplateId} for player {playerId}");
            return null;
        }

        /// <summary>Finds the single player template carrying the given tag (e.g. "currency", "achievement").</summary>
        internal async Task<PlayerTemplateSchema> GetTemplateByTagAsync(string tag, CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(tag, "Template tag");
            List<PlayerTemplateSchema> templates = await GetTemplatesAsync(cancellationToken);
            foreach (PlayerTemplateSchema t in templates)
                if (t != null && !string.IsNullOrEmpty(t.Id) && string.Equals(t.Tag, tag, StringComparison.OrdinalIgnoreCase))
                    return t;
            throw new FlockValidationException($"No player template is tagged '{tag}' in this game version") { Hint = "Tag a player-data template with it in the Flock dashboard, under the Game Version this build runs." };
        }

        /// <summary>Resolves the current player's data row for the single player template carrying the given tag (e.g. "currency", "achievement").</summary>
        public async Task<PlayerData> GetMyDataByTagAsync(string tag, CancellationToken cancellationToken = default)
        {
            PlayerTemplateSchema template = await GetTemplateByTagAsync(tag, cancellationToken);
            return await GetMyDataByTemplateAsync(template.Id, cancellationToken);
        }

        /// <summary>The signed-in player's wallet: balances by currency code, from the player template tagged "currency". Read through the same cache as <see cref="GetMyDataByTemplateAsync"/>, which purchases, store redemptions and fund grants keep current; <see cref="ClearCache"/> reads it afresh.</summary>
        public async Task<FlockWallet> GetWalletAsync(CancellationToken cancellationToken = default)
        {
            PlayerData wallet = await GetMyDataByTagAsync("currency", cancellationToken);
            if (wallet == null)
                throw new FlockValidationException("The signed-in player has no wallet in this Game Version")
                {
                    Hint = FlockErrorHints.PlayerHasNoWallet
                };
            return FlockWallet.From(wallet);
        }

        private async Task<Dictionary<string, PlayerData>> FetchByTemplateAsync(string playerId, CancellationToken cancellationToken)
        {
            if (_playerDataFetchTasks.TryGetValue(playerId, out Task<Dictionary<string, PlayerData>> inFlight))
                return await WaitForSharedReadAsync(inFlight, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            Task<Dictionary<string, PlayerData>> task = FetchAndCacheAsync(playerId, CancellationToken.None);
            // Never keep a read that already ended: its own clean-up ran before it was kept.
            if (!task.IsCompleted)
                _playerDataFetchTasks[playerId] = task;
            return await WaitForSharedReadAsync(task, cancellationToken);
        }

        private async Task<Dictionary<string, PlayerData>> FetchAndCacheAsync(string playerId, CancellationToken cancellationToken)
        {
            int fetch = ++_playerDataFetchesSent;
            _playerDataFetchNumbers[playerId] = fetch;
            int dropsWhenSent = _playerDataDrops;
            try
            {
                Dictionary<string, PlayerData> byTemplate = await FetchAllMyDataAsync(playerId, cancellationToken);
#if !FLOCK_NO_COMMANDS
                // The server has not had the writes still queued for it, so they are laid over its answer as they were over the copy.
                Client.Commands?.OverlayQueuedWrites(byTemplate.Values);
#endif
                // Dropped while on its way, the answer may be from before a change; with its player gone, it lacks their queued writes: handed back, not kept.
                if (_playerDataDrops == dropsWhenSent && Client.CurrentPlayerId == playerId)
                    _playerDataByPlayerCache[playerId] = byTemplate;
                return byTemplate;
            }
            finally
            {
                // Dropped while on its way, its entry may already be a newer read's, which stays.
                if (_playerDataFetchNumbers.TryGetValue(playerId, out int current) && current == fetch)
                {
                    _playerDataFetchTasks.Remove(playerId);
                    _playerDataFetchNumbers.Remove(playerId);
                }
            }
        }

        private async Task<Dictionary<string, PlayerData>> FetchAllMyDataAsync(string playerId, CancellationToken cancellationToken)
        {
            Dictionary<string, PlayerData> byTemplate = new Dictionary<string, PlayerData>();
            const int pageSize = 100;
            int page = 1;
            while (true)
            {
                PaginatedResponse<PlayerData> response = await GetAllDataAsync(playerId, page, pageSize, cancellationToken);
                if (response?.Items == null || response.Items.Length == 0)
                {
                    Client.Logger.LogInfo($"No player data found for player {playerId}");
                    break;
                }
                foreach (PlayerData pd in response.Items)
                {
                    if (!string.IsNullOrEmpty(pd.PlayerTemplateId))
                        byTemplate[pd.PlayerTemplateId] = pd;
                }
                if (response.Items.Length < pageSize) break;
                page++;
            }
            return byTemplate;
        }

        internal async Task<List<PlayerData>> GetTemplatePlayerDataAsync(string playerTemplateId, CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(playerTemplateId, "Player Template ID");
            return await ExecuteAsync(async () =>
            {
                string url = $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.PlayerTemplateData(playerTemplateId)}";
                GenericResponse<List<PlayerData>> response = await FlockHttpClient.GetAsync<GenericResponse<List<PlayerData>>>(
                    url, Client.GetBaseHeaders(), cancellationToken);
                ValidateResponse(response);
                return response.Result;
            }, $"Fetch player data for template {playerTemplateId}", cancellationToken);
        }

        /// <summary>The player's ban record. Never null — check <see cref="PlayerBan.IsBanned"/>, because a player with no ban is the ordinary case rather than an error.</summary>
        /// <remarks>
        /// This is one of the few routes whose <c>result</c> is nullable: a 2xx carrying <c>result: null</c> is
        /// the server saying "not banned", not a malformed response. It therefore does not go through
        /// <see cref="FlockProviderBase.ValidateResponse{T}"/>, which rejects a null result and is right to for
        /// every route whose result is required. Routing it through there made the majority path — any player
        /// who has never been banned — throw <c>FlockNetworkException("The server's answer has no result in it")</c>, which
        /// also pointed the developer at the network and the backend when the request had in fact succeeded.
        /// </remarks>
        public async Task<PlayerBan> GetBanAsync(string playerId, CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(playerId, "Player ID");

            // Ban status is security state that can change server-side at any time — intentionally never cached; always fresh. Same rule as inventory.
            return await ExecuteAsync(async () =>
            {
                GenericResponse<PlayerBan> response = await FlockHttpClient.GetAsync<GenericResponse<PlayerBan>>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.PlayerBan}?player_id={playerId}", Client.GetBaseHeaders(), cancellationToken);

                // No envelope at all is still a misread and still throws. Only the null RESULT is tolerated,
                // and it is tolerated as data rather than smoothed over.
                if (response == null)
                    throw new FlockNetworkException("The server's answer is missing what this call reads") { Hint = FlockErrorHints.NotFlocksAnswer };

                return response.Result ?? new PlayerBan();
            }, "Get player ban", cancellationToken);
        }
    }
}
