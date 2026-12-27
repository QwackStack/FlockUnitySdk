using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using Flock.Models;
using Flock.Http;
using Flock.Exceptions;
using Flock.Models.CustomModels;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Flock.Providers
{
    public class FlockCommandProvider : FlockProviderBase
    {
        /// <summary>The scope segment the offline write queue lives under.</summary>
        /// <remarks>
        /// Public because the client names it when migrating a queue written by an older build — see
        /// <c>FlockSnapshotStore.MigrateLegacyState</c>. One source of truth, so the migration cannot drift
        /// from the location it migrates to.
        /// </remarks>
        public const string SnapshotCategory = "command";

        private const string PendingWritesKey = "pending_writes";
        // Backstop against a write the failure classifier misreads as transient. High enough that a real
        // multi-day outage keeps the player's writes; low enough that a stuck one eventually clears itself.
        private const int MaxReplayAttempts = 50;

        public FlockCommandProvider(FlockClient client) : base(client) { }
        private Queue<PendingDataWrite> _pendingWrites = new Queue<PendingDataWrite>();
        private bool _queueLoaded;
        // The player the in-memory queue belongs to; when the signed-in player changes we reload so one
        // player's queued writes can never replay under another's auth.
        private string _queuePlayerId;

        private bool _flushTriggersHooked;
        private bool _wasReachable = true;
        private bool _flushInFlight;

        // flush the queue of pending writes to the server, if any.
        public async Task FlushPendingWritesAsync(CancellationToken cancellationToken = default)
        {
            // Single-flight guard lives here (not only in the auto-flush trigger) so a manual call and an
            // auto-flush can't run the queue at once and double-POST a non-idempotent command. A plain bool
            // is enough — everything here runs on Unity's main thread, so the check-and-set can't interleave.
            if (_flushInFlight)
                return;
            _flushInFlight = true;
            bool stoppedForAnotherQueue = false;
            try
            {
                EnsureQueueLoaded();
                // What this flush sends for. A sign-in change, or a reload of the same player's queue, replaces them under it.
                Queue<PendingDataWrite> queue = _pendingWrites;
                string playerId = _queuePlayerId;
                if (queue.Count == 0 || !IsServerReachable())
                    return;

                while (queue.Count > 0)
                {
                    PendingDataWrite write = queue.Peek();
                    PlayerData result = null;
                    FlockException failure = null;
                    try
                    {
                        result = await ExecuteAsync(
                            () => FlockHttpClient.PostAsync<PlayerData>(
                                $"{Client.GetVersionedApiUrl()}/{write.Path}",
                                JObject.Parse(write.PayloadJson), Client.GetBaseHeaders(), cancellationToken),
                            write.Context, cancellationToken);
                    }
                    catch (FlockException ex)
                    {
                        failure = ex;
                    }

                    // Touching the queue now would take an entry off another player's queue, or off a copy of this one
                    // that newer writes went into. The write stays queued and is sent again, which a queueable write allows.
                    if (!ReferenceEquals(queue, _pendingWrites) || Client.CurrentPlayerId != playerId)
                    {
                        Client.Logger.LogInfo($"Pending-write flush stopped at '{write.Context}': the signed-in player changed while it was being sent. It stays queued for its player.");
                        stoppedForAnotherQueue = true;
                        break;
                    }

                    if (failure == null)
                    {
                        _pendingWrites.Dequeue();
                        PersistQueue();
#if !FLOCK_NO_PLAYER
                        // The server's row has only this write: the ones still queued behind it stay laid over it.
                        if (result != null)
                            OverlayQueuedWrites(new PlayerData[] { result });
#endif
                        ApplyToPlayerCache(result);
                    }
                    else
                    {
                        // A refusal of the game's API key or version says nothing about the write, so however long either is wrong the write is kept.
                        if (!failure.IsAboutTheGameVersion && !(failure is FlockAuthException refused && refused.IsAboutTheGamesApiKey))
                            write.Attempts++;

                        // transient/401 -> keep queued; permanent 4xx will never succeed -> drop so it cant block the queue.
                        // The cap backstops anything misread as transient; generous so a real outage keeps the writes.
                        if (!IsPermanentFailure(failure) && write.Attempts < MaxReplayAttempts)
                        {
                            PersistQueue();
                            Client.Logger.LogWarning($"Pending-write flush halted at '{write.Context}' (attempt {write.Attempts}), will retry next flush: {failure.Message}");
                            break;
                        }

                        if (!IsPermanentFailure(failure))
                            Client.Logger.LogError($"Dropping queued write '{write.Context}' after {write.Attempts} failed replays — it never became deliverable: {failure.Message}");
                        else
                            Client.Logger.LogError($"Dropping rejected queued write '{write.Context}' (HTTP {failure.StatusCode}): {failure.Message}");
                        _pendingWrites.Dequeue();
                        PersistQueue();
                        // the optimistic value we cached for it was never accepted -> evict so the next read refetches authoritative state.
                        EvictOptimisticRow(write.PayloadJson);
                    }
                }
            }
            finally
            {
                _flushInFlight = false;
            }

            // The next queue waited behind this flush, and the sign-in that would have started it found this one running.
            if (stoppedForAnotherQueue)
                TriggerFlush();
        }

        // Auto-flush wiring: replays the queue when the app regains focus, when connectivity returns mid-session, and right after login. Called once from FlockClient init.
        internal void SubscribeFlushTriggers()
        {
            if (_flushTriggersHooked || !Application.isPlaying)
                return;
            FlockBehaviour behaviour = FlockBehaviour.Instance;
            if (behaviour == null)
                return;

            _wasReachable = IsServerReachable();
            behaviour.OnTick += HandleTick;
            behaviour.OnFocus += HandleFocus;
            if (Client.IsLocalPlayer)
                Client.LocalPlayer.OnAuthenticated += HandleAuthenticated;
            else
                FlockEvents.OnAuthenticated += HandleAuthenticated;
            _flushTriggersHooked = true;
        }

        // Mirror of SubscribeFlushTriggers; runs on FlockClient.Shutdown so a re-init doesnt leave a stale handler on the DontDestroyOnLoad FlockBehaviour.
        internal void UnsubscribeFlushTriggers()
        {
            if (!_flushTriggersHooked)
                return;
            if (FlockBehaviour.IsAvailable)
            {
                FlockBehaviour.Instance.OnTick -= HandleTick;
                FlockBehaviour.Instance.OnFocus -= HandleFocus;
            }
            if (Client.IsLocalPlayer)
                Client.LocalPlayer.OnAuthenticated -= HandleAuthenticated;
            else
                FlockEvents.OnAuthenticated -= HandleAuthenticated;
            _flushTriggersHooked = false;
        }

        // Cheap per-frame check: flush the instant connectivity returns (offline -> online) so queued writes dont wait for a focus change. No-ops while the queue is empty.
        private void HandleTick()
        {
            if (_pendingWrites.Count == 0)
                return;
            bool reachable = IsServerReachable();
            if (reachable && !_wasReachable)
                TriggerFlush();
            _wasReachable = reachable;
        }

        private void HandleFocus(bool hasFocus)
        {
            if (hasFocus)
                TriggerFlush();
        }

        private void HandleAuthenticated(FlockAuthInfo info)
        {
            TriggerFlush();
        }

        // Fire-and-forget flush; the single-flight guard now lives in FlushPendingWritesAsync. Only runs while authenticated since replays are player-scoped.
        private async void TriggerFlush()
        {
            if (!Client.IsAuthenticated)
                return;
            try
            {
                await FlushPendingWritesAsync();
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"Auto-flush of pending writes failed: {ex.Message}");
            }
        }

        /// <summary>Replaces a player-data row: send every field its template declares, nullable ones included, or the server refuses the write; while older writes of this player are queued it queues behind them and returns the cached row with the change applied.</summary>
        public async Task<PlayerData> UpdatePlayerDataAsync(
            string playerDataId, List<DataField> data,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(playerDataId, "Player Data ID");
            UpdatePlayerDataInput request = new UpdatePlayerDataInput
            {
                PlayerDataId = playerDataId,
                Data = data.ToFlatObject()
            };
            return await SendOrQueueAsync(FlockEndpoints.CommandUpdatePlayerData, request, "Update player data",
                data, () => ApplyToCachedRow(playerDataId, data), cancellationToken);
        }

        /// <summary>Writes one field of a player-data row.</summary>
        /// <param name="key">A **top-level** field name, not a path: the server assigns it as a literal dictionary key, so "Level.Stage" is stored under that exact string and then refused by template validation (422). Write the whole nested object instead.</param>
        public async Task<PlayerData> UpdatePlayerDataFieldAsync(
            string playerDataId, string key, object value,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(playerDataId, "Player Data ID");
            RequireNotEmpty(key, "Key");
            UpdatePlayerDataKeyInput request = new UpdatePlayerDataKeyInput
            {
                PlayerDataId = playerDataId,
                Key = key,
                Value = value
            };

            List<DataField> change = new List<DataField> { new DataField { FieldName = key, Value = value } };
            return await SendOrQueueAsync(FlockEndpoints.CommandUpdatePlayerDataKey, request, "Update player data field",
                change, () => ApplyToCachedRow(playerDataId, change), cancellationToken);
        }

#if !FLOCK_NO_PLAYER
        /// <summary>Adds funds to the current player's currency wallet, resolving the "currency"-tagged player template at runtime. Use the id overload (or the generated FlockFundId method) to pass a known currency template id and skip the lookup.</summary>
        public async Task<PlayerData> AddGameFundsAsync(
            string currency, int amount,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(currency, "Currency");
            PlayerTemplateSchema currencyTemplate = await Client.Player.GetTemplateByTagAsync("currency", cancellationToken);
            return await AddGameFundsAsync(currency, amount, currencyTemplate.Id, cancellationToken);
        }

        /// <summary>Adds funds to the currency wallet for <paramref name="currencyTemplateId"/> (the "currency"-tagged player template); resolves the player's wallet row by that template, so no player-data id. Codegen passes the baked id here.</summary>
        public async Task<PlayerData> AddGameFundsAsync(
            string currency, int amount, string currencyTemplateId,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(currency, "Currency");
            RequireNotEmpty(currencyTemplateId, "Currency Template ID");
            PlayerData wallet = await Client.Player.GetMyDataByTemplateAsync(currencyTemplateId, cancellationToken);
            if (wallet == null || string.IsNullOrEmpty(wallet.Id))
                throw new FlockValidationException("The signed-in player has no wallet record for that currency template")
                {
                    Hint = "Check the currency template id is the id of the Game Version's currency template in the Flock dashboard. The server makes "
                        + "a player's wallet when the player registers, so a player who registered before that template existed, or under another "
                        + "Game Version, has none."
                };
            
            if (!IsServerReachable())
                throw new FlockNetworkException("Adding game funds needs a network connection, and a money grant is never queued offline")
                {
                    Hint = "Call it again once the device is online."
                };

            // Money grant is non-idempotent: an ambiguous failure may mean it already committed, so surface it rather than re-send (double-credit).
            PlayerData result = await ExecuteAsync(async () =>
            {
                AddGameFundsInput request = new AddGameFundsInput
                {
                    PlayerDataId = wallet.Id,
                    Currency = currency,
                    Amount = amount
                };

                return await FlockHttpClient.PostAsync<PlayerData>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.CommandAddGameFunds}",
                    request, Client.GetBaseHeaders(), cancellationToken);
            }, "Add game funds", cancellationToken, idempotent: false, spendsOrGrants: true);

            return ApplyToPlayerCache(result);
        }

        /// <summary>Unlocks an achievement on the current player's achievements row (the player template tagged "achievement"); the row is resolved for you, so no player-data id. Codegen also emits a typed UnlockAchievementAsync(FlockAchievementId) overload — prefer that for compile-time safety.</summary>
        public async Task<PlayerData> UnlockAchievementAsync(
            string achievementName,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(achievementName, "Achievement Name");
            PlayerData row = await Client.Player.GetMyDataByTagAsync("achievement", cancellationToken);
            if (row == null || string.IsNullOrEmpty(row.Id))
                throw new FlockValidationException("The signed-in player has no achievements record")
                {
                    Hint = "The server makes it when a player registers, from the Game Version's achievement template (a player-data template "
                        + "tagged achievement), so a player who registered before that template existed, or under another Game Version, has none. "
                        + "Create the template in the Flock dashboard, then register the player under this build's Game Version."
                };

            UnlockAchievementInput request = new UnlockAchievementInput
            {
                PlayerDataId = row.Id,
                AchievementName = achievementName
            };

            // Shown unlocked at once, as the server marks it: the time now, only when it was not unlocked already.
            List<DataField> unlock = new List<DataField> { new DataField { FieldName = achievementName, Value = DateTime.UtcNow.ToString("o") } };
            return await SendOrQueueAsync(FlockEndpoints.CommandUnlockAchievement, request, "Unlock achievement",
                unlock, () => ApplyToCachedRow(row.Id, unlock, onlyWhereEmpty: true) ?? row, cancellationToken);
        }
#endif

        // A write sent while older ones of this player wait would reach the server first, and their replay would then
        // undo it; so it queues behind them, as it does offline, and returns the cached row with the change applied.
        private async Task<PlayerData> SendOrQueueAsync(string path, object request, string context,
            List<DataField> overlay, Func<PlayerData> applyToCachedRow, CancellationToken cancellationToken)
        {
            Client.RefuseIfEnded();
            EnsureQueueLoaded();
            bool reachable = IsServerReachable();
            if (!reachable || _pendingWrites.Count > 0)
            {
                PlayerData queued = EnqueueWrite(path, request, context, overlay, applyToCachedRow(), reachable);
                if (reachable)
                    TriggerFlush();
                return queued;
            }

            PlayerData result = await ExecuteAsync(
                () => FlockHttpClient.PostAsync<PlayerData>(
                    $"{Client.GetVersionedApiUrl()}/{path}",
                    request, Client.GetBaseHeaders(), cancellationToken),
                context, cancellationToken);

            return ApplyToPlayerCache(result);
        }

        // queued path for every queueable write: persist, enqueue for replay, return the (optimistically updated) cached row.
        private PlayerData EnqueueWrite(string path, object payload, string context, List<DataField> overlay, PlayerData data, bool reachable)
        {
            int waitingBefore = _pendingWrites.Count;
            _pendingWrites.Enqueue(new PendingDataWrite
            {
                Path = path,
                PayloadJson = JsonConvert.SerializeObject(payload),
                Context = context,
                Overlay = overlay
            });
            // The overlay is already applied, so claiming "queued" when it never reached disk leaves a read
            // returning a value the server will never hold.
            if (!PersistQueue())
                Client.Logger.LogError($"{context}: queued, but the queue could not be saved — this change is lost if the app closes before it is sent.");
            else if (!reachable)
                Client.Logger.LogWarning($"{context}: offline — queued for sync on reconnect");
            else
                Client.Logger.LogInfo($"{context}: queued behind {waitingBefore} earlier write(s) still being sent, so it cannot overtake them");

            return data;
        }

        // overlays a queued change onto the cached row in place so reads-after-write see it; null if not cached, reconciled on flush.
        private PlayerData ApplyToCachedRow(string playerDataId, List<DataField> changes, bool onlyWhereEmpty = false)
        {
#if !FLOCK_NO_PLAYER
            PlayerData cached = Client.Player?.TryGetCachedRow(playerDataId);
            if (cached == null)
                return null;
            cached.Data = cached.Data ?? new List<DataField>();
            OverlayFields(cached.Data, changes, onlyWhereEmpty);
            return cached;
#else
            return null;
#endif
        }

#if !FLOCK_NO_PLAYER
        // Lays the writes still waiting to be sent over rows just read from the server, oldest first, so a read after the cached
        // copy was dropped (an unknown outcome, a rejected write, ClearCache, a new launch) still sees them.
        internal void OverlayQueuedWrites(IEnumerable<PlayerData> rows)
        {
            EnsureQueueLoaded();
            if (_pendingWrites.Count == 0)
                return;
            foreach (PlayerData row in rows)
            {
                if (row == null || string.IsNullOrEmpty(row.Id))
                    continue;
                foreach (PendingDataWrite pending in _pendingWrites)
                {
                    if (pending.Overlay == null || ExtractPlayerDataId(pending.PayloadJson) != row.Id)
                        continue;
                    row.Data = row.Data ?? new List<DataField>();
                    // An unlock keeps the time of an earlier one, as the server does.
                    OverlayFields(row.Data, pending.Overlay, pending.Path == FlockEndpoints.CommandUnlockAchievement);
                }
            }
        }
#endif

        // replace fields by name (change wins, keeps existing type when the change omits it), append new ones; onlyWhereEmpty leaves a field that has a value.
        private static void OverlayFields(List<DataField> target, List<DataField> changes, bool onlyWhereEmpty = false)
        {
            if (changes == null)
                return;
            foreach (DataField change in changes)
            {
                if (change == null || string.IsNullOrEmpty(change.FieldName))
                    continue;
                int idx = target.FindIndex(f => f != null && f.FieldName == change.FieldName);
                if (idx < 0)
                {
                    target.Add(change);
                    continue;
                }
                if (onlyWhereEmpty && target[idx].Value != null)
                    continue;
                if (string.IsNullOrEmpty(change.Type)) 
                    change.Type = target[idx].Type;
                if (string.IsNullOrEmpty(change.TypeName)) 
                    change.TypeName = target[idx].TypeName;
                target[idx] = change;
            }
        }

        // 4xx except 408/429 is an authoritative failure that wont succeed on retry -> drop; 401 (re-login) and another game's version (a corrected build) are recoverable -> keep queued.
        private static bool IsPermanentFailure(FlockException ex)
        {
            // Not permanent: a captive portal means the server never saw the write, and we cannot tell that
            // from a malformed success. Keep it; the attempt cap bounds the stall without discarding the change.
            if (ex is FlockSerializationException)
                return false;

            // 401 clears on re-login. Only a backend-coded 403 is authoritative - a bare one is a proxy or WAF.
            if (ex is FlockAuthException)
                return ex.StatusCode == 403 && !string.IsNullOrEmpty(ex.Code);

            return FlockNetworkException.IsPermanentStatus(ex.StatusCode) && !ex.IsAboutTheGameVersion;
        }

        // Evicts the optimistic cache row a rejected write had written, so the next read pulls authoritative state.
        // Skips eviction when another still-queued write targets the same row — its overlay must survive. Called
        // after the rejected write is already dequeued, so _pendingWrites holds only the remaining writes.
        private void EvictOptimisticRow(string payloadJson)
        {
#if !FLOCK_NO_PLAYER
            string playerDataId = ExtractPlayerDataId(payloadJson);
            if (string.IsNullOrEmpty(playerDataId))
                return;
            foreach (PendingDataWrite pending in _pendingWrites)
                if (ExtractPlayerDataId(pending.PayloadJson) == playerDataId)
                    return;
            Client.Player?.EvictPlayerCacheByRow(playerDataId);
#endif
        }

        // Reads player_data_id off a queued payload; null if absent/unparseable.
        private static string ExtractPlayerDataId(string payloadJson)
        {
            try { return JObject.Parse(payloadJson).Value<string>("player_data_id"); }
            catch (JsonException) { return null; }
        }

        // Loads the current player's queue, reloading whenever the signed-in player changes (incl. logout ->
        // null). The reset drops the previous player's in-memory writes so they can't replay under a new login;
        // their persisted copy stays under their own player-scoped key and replays when they sign back in.
        private void EnsureQueueLoaded()
        {
            string playerId = Client.CurrentPlayerId;
            if (_queueLoaded && _queuePlayerId == playerId)
                return;
            _queueLoaded = true;
            _queuePlayerId = playerId;

            _pendingWrites = new Queue<PendingDataWrite>();
            FlockSnapshotStore store = Client.SnapshotStore;
            if (store != null && store.TryRead(GetQueueScope(), PendingWritesKey, out List<PendingDataWrite> saved) && saved != null)
                _pendingWrites = new Queue<PendingDataWrite>(saved);
        }

        // False when the queue never reached disk - still flushes this session, but gone if the app dies first.
        private bool PersistQueue()
        {
            if (Client.SnapshotStore == null)
                return false;
            return Client.SnapshotStore.Write(GetQueueScope(), PendingWritesKey, new List<PendingDataWrite>(_pendingWrites));
        }

        // Player-scoped so each player's offline writes are isolated on disk. Uses the id the queue was loaded
        // for (set in EnsureQueueLoaded) so a persist always matches its load.
        //
        // NOT version-scoped, and that is the point. Every other scope in this SDK starts with the game
        // version so a new build drops the previous one's cached answers. A queued write is not a cached
        // answer — it exists nowhere else and the server has never seen it. This scope used to start with the
        // version, so shipping a build with a new GameVersionId had PruneOtherVersions delete the player's
        // unsent writes: no error, no log, and the player simply lost what they did offline.
        //
        // A write queued against an older version still routes (PendingDataWrite stores the operation, not a
        // URL) and still addresses the right row (player_data_id is version-independent). If the template
        // changed underneath it the server refuses the replay — an ANSWERED failure, which the queue drops and
        // reports. Far better than deleting the write unasked.
        private string GetQueueScope()
        {
            return $"{FlockSnapshotStore.StateScope}/{SnapshotCategory}/{_queuePlayerId}";
        }

        private PlayerData ApplyToPlayerCache(PlayerData data)
        {
#if !FLOCK_NO_PLAYER
            Client.Player?.ApplyServerPlayerData(data);
#endif
            return data;
        }
    }
}
