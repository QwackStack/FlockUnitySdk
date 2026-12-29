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
        // The queue is saved whole with each write, so it is bounded; past this the oldest write goes.
        internal const int MostPendingWrites = 1000;
        internal int MostKept { get; set; } = MostPendingWrites;

        public FlockCommandProvider(FlockClient client) : base(client) { }
        private Queue<PendingDataWrite> _pendingWrites = new Queue<PendingDataWrite>();
        private bool _queueLoaded;
        // The player the in-memory queue belongs to; when the signed-in player changes we reload so one
        // player's queued writes can never replay under another's auth.
        private string _queuePlayerId;

        private bool _flushTriggersHooked;
        private bool _wasReachable = true;
        private bool _flushInFlight;
        private bool _toldTheQueueIsFull;
        // Rows whose cached value came from a write dropped since. Kept while offline, where nothing could be read in its place.
        private readonly HashSet<string> _rowsOfDroppedWrites = new HashSet<string>();
        // Those of the player who wrote last; another player gets their own, so their writes never wait for the last one's.
        private LiveWrites _liveWrites;

        // flush the queue of pending writes to the server, if any.
        public async Task FlushPendingWritesAsync(CancellationToken cancellationToken = default)
        {
            EnsureQueueLoaded();
            // A live write still being sent is older than what is queued, so it goes first. Waited for before the guard, which would hold back the next player's flush.
            while (_pendingWrites.Count > 0 && !LiveWritesUnderWay().IsCompleted)
            {
                Task live = LiveWritesUnderWay();
                await FlockWaiting.FinishedBeforeGivenUpAsync(live, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                await live;
                EnsureQueueLoaded();
            }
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
                int signIn = Client.SignInNumber;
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
                                new JRaw(write.PayloadJson), Client.GetBaseHeaders(), cancellationToken),
                            write.Context, cancellationToken, actsForSignIn: signIn);
                    }
                    catch (OperationCanceledException) when (signIn != Client.SignInNumber && !cancellationToken.IsCancellationRequested)
                    {
                        // Waiting to be sent again when its player signed out or changed: never sent as the next one, and still queued for its own.
                        stoppedForAnotherQueue = true;
                        break;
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
                        EvictRowsOfDroppedWrites();
                    }
                    else
                    {
                        if (!SaysNothingAboutTheWrite(failure))
                            write.Attempts++;

                        // transient/401 -> keep queued; permanent 4xx will never succeed -> drop so it cant block the queue.
                        // The cap backstops anything misread as transient; generous so a real outage keeps the writes.
                        if (!IsPermanentFailure(failure) && write.Attempts < MaxReplayAttempts)
                        {
                            PersistQueue();
                            Client.Logger.LogWarning($"Pending-write flush halted at '{write.Context}' (attempt {write.Attempts}), will retry next flush: {failure.Message}");
                            // The same player signed in again meanwhile, and that sign-in's trigger found this flush running.
                            stoppedForAnotherQueue = signIn != Client.SignInNumber;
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

        // Cheap per-frame check: flush the instant connectivity returns (offline -> online) so queued writes dont wait for a focus change, and put waiting writes into the queue the instant it is lost. No-ops while there are neither.
        private void HandleTick()
        {
            bool someWait = _liveWrites != null && _liveWrites.Waiting.Count > 0;
            if (_pendingWrites.Count == 0 && !someWait)
                return;
            bool reachable = IsServerReachable();
            if (!reachable && someWait)
            {
                EnsureQueueLoaded();
                KeepWaitingWrites();
            }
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
            // A copy: the write may wait its turn, and the cached row then shows what was sent, not what the game's list holds by then.
            data = data?.ConvertAll(f => f == null ? null : new DataField { Type = f.Type, FieldName = f.FieldName, TypeName = f.TypeName, Value = f.Value });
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
            int signIn = Client.SignInNumber;
            PlayerTemplateSchema currencyTemplate = await Client.Player.GetTemplateByTagAsync("currency", cancellationToken);
            RequireSameSignIn(signIn, "Add game funds");
            return await AddGameFundsAsync(currency, amount, currencyTemplate.Id, cancellationToken);
        }

        /// <summary>Adds funds to the currency wallet for <paramref name="currencyTemplateId"/> (the "currency"-tagged player template); resolves the player's wallet row by that template, so no player-data id. Codegen passes the baked id here.</summary>
        public async Task<PlayerData> AddGameFundsAsync(
            string currency, int amount, string currencyTemplateId,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(currency, "Currency");
            RequireNotEmpty(currencyTemplateId, "Currency Template ID");
            int signIn = Client.SignInNumber;
            PlayerData wallet = await Client.Player.GetMyDataByTemplateAsync(currencyTemplateId, cancellationToken);
            RequireSameSignIn(signIn, "Add game funds");
            if (wallet == null || string.IsNullOrEmpty(wallet.Id))
                throw new FlockValidationException("The signed-in player has no wallet record for that currency template")
                {
                    Hint = "Check the currency template id is the id of the Game Version's currency template in the Flock dashboard. If it is: "
                        + FlockErrorHints.PlayerHasNoWallet
                };
            
            if (!IsServerReachable())
                throw new FlockNetworkException("Adding game funds needs a network connection, and a money grant is never queued offline")
                {
                    Hint = "Call it again once the device is online."
                };

            // Money grant is non-idempotent: an ambiguous failure may mean it already committed, so surface it rather than re-send (double-credit).
            PlayerData result;
            try
            {
                result = await ExecuteAsync(async () =>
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
                }, "Add game funds", cancellationToken, idempotent: false, actsForSignIn: signIn, spendsOrGrants: true);
            }
            catch (FlockException unknown) when (unknown.OutcomeUnknown)
            {
                unknown.Hint = "The funds may have been added: no answer said whether they were. Read the player's wallet before adding them again; another call adds them a second time.";
                throw;
            }

            return ApplyToPlayerCache(result);
        }

        /// <summary>Unlocks an achievement on the current player's achievements row (the player template tagged "achievement"); the row is resolved for you, so no player-data id. Codegen also emits a typed UnlockAchievementAsync(FlockAchievementId) overload — prefer that for compile-time safety.</summary>
        public async Task<PlayerData> UnlockAchievementAsync(
            string achievementName,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(achievementName, "Achievement Name");
            int signIn = Client.SignInNumber;
            PlayerData row = await Client.Player.GetMyDataByTagAsync("achievement", cancellationToken);
            RequireSameSignIn(signIn, "Unlock achievement");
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

        // One player's live writes: at most one is being sent, or waits to be sent again; the others wait for it, oldest first.
        private sealed class LiveWrites
        {
            public string PlayerId;
            public readonly List<WaitingWrite> Waiting = new List<WaitingWrite>();
            // Done once none is being sent and none waits.
            public TaskCompletionSource<bool> AllSent;
        }

        private sealed class WaitingWrite
        {
            public int SignIn;
            public CancellationToken CancellationToken;
            public Func<PlayerData> Keep;
            public readonly TaskCompletionSource<bool> Woken = new TaskCompletionSource<bool>();
            public bool IsItsTurn;
            // It went into the queue instead, and Answer is what its call returns.
            public bool IsKept;
            public PlayerData Answer;
        }

        // One live write of a player at a time: each waits until the one before it has nothing more to send, retries included,
        // or an older one sent again would land after a newer one and undo it. Offline nothing waits: it is saved in the queue at once.
        private async Task<PlayerData> SendOrQueueAsync(string path, object request, string context,
            List<DataField> overlay, Func<PlayerData> applyToCachedRow, CancellationToken cancellationToken)
        {
            Client.RefuseIfEnded();
            int signIn = Client.SignInNumber;
            try
            {
                // Written down now: the game may change its own objects before this is sent, or sent again. JRaw, as parsing would rewrite text that looks like a date.
                request = new JRaw(JsonConvert.SerializeObject(request));
            }
            catch (Exception failure)
            {
                throw AsFlockFailure(failure, context);
            }
            Func<PlayerData> keep = () => EnqueueWrite(path, request, context, overlay, applyToCachedRow(), IsServerReachable());
            if (GoesIntoTheQueue())
            {
                KeepWaitingWrites();
                return KeepAndFlush(keep);
            }

            LiveWrites writes = _liveWrites;
            if (writes == null || writes.PlayerId != Client.CurrentPlayerId)
                _liveWrites = writes = new LiveWrites { PlayerId = Client.CurrentPlayerId };
            if (writes.AllSent == null)
            {
                writes.AllSent = new TaskCompletionSource<bool>();
            }
            else
            {
                WaitingWrite waiting = new WaitingWrite { SignIn = signIn, CancellationToken = cancellationToken, Keep = keep };
                writes.Waiting.Add(waiting);
                await FlockWaiting.FinishedBeforeGivenUpAsync(waiting.Woken.Task, cancellationToken);
                // Off the stack of the write that ended: many ending at once, at a sign-out or by one cancel, would each end inside the last one.
                await Task.Yield();
                writes.Waiting.Remove(waiting);
                if (!waiting.IsItsTurn)
                {
                    if (waiting.IsKept)
                        return waiting.Answer;
                    throw new OperationCanceledException(cancellationToken);
                }
                if (waiting.IsKept)
                {
                    EndTurn(writes);
                    return waiting.Answer;
                }
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                Client.RefuseIfEnded();
                RequireSameSignIn(signIn, context);
                // Only this one: those waiting behind it are newer, and go into the queue after it.
                if (GoesIntoTheQueue())
                    return KeepAndFlush(keep);

                PlayerData result = await ExecuteAsync(
                    () => FlockHttpClient.PostAsync<PlayerData>(
                        $"{Client.GetVersionedApiUrl()}/{path}",
                        request, Client.GetBaseHeaders(), cancellationToken),
                    context, cancellationToken, actsForSignIn: signIn);
#if !FLOCK_NO_PLAYER
                // The server's row lacks the writes put in the queue while this one was being sent: they stay laid over it.
                if (result != null)
                    OverlayQueuedWrites(new PlayerData[] { result });
#endif
                return ApplyToPlayerCache(result);
            }
            finally
            {
                EndTurn(writes);
            }
        }

        // The write whose turn it was has nothing more to send: the oldest one waiting is next.
        private static void EndTurn(LiveWrites writes)
        {
            // It stays in the list until it runs, so a write made offline before then still goes into the queue after it.
            if (writes.Waiting.Count > 0)
            {
                writes.Waiting[0].IsItsTurn = true;
                writes.Waiting[0].Woken.TrySetResult(true);
                return;
            }
            TaskCompletionSource<bool> allSent = writes.AllSent;
            writes.AllSent = null;
            allSent.TrySetResult(true);
        }

        // For a call that did other work first (read the row to write, waited its turn): it is never sent as whoever signed in meanwhile.
        private void RequireSameSignIn(int signIn, string context)
        {
            if (signIn != Client.SignInNumber)
                throw new OperationCanceledException($"{context}: the player signed out or changed before it could be sent, so it was not sent");
        }

        // Done once the signed-in player's live writes have nothing more to send.
        private Task LiveWritesUnderWay()
            => _liveWrites != null && _liveWrites.PlayerId == Client.CurrentPlayerId && _liveWrites.AllSent != null ? _liveWrites.AllSent.Task : Task.CompletedTask;

        // A write sent while older ones of this player are queued would reach the server first, and their replay would then undo it; so it queues behind them, as it does offline.
        private bool GoesIntoTheQueue()
        {
            EnsureQueueLoaded();
            return !IsServerReachable() || _pendingWrites.Count > 0;
        }

        private PlayerData KeepAndFlush(Func<PlayerData> keep)
        {
            // Kept for no one, it would be answered as done and never sent.
            if (string.IsNullOrEmpty(Client.CurrentPlayerId))
                throw Client.NoPlayerSignedIn();
            PlayerData queued = keep();
            if (IsServerReachable())
                TriggerFlush();
            return queued;
        }

        // Puts the signed-in player's writes waiting their turn into the queue, oldest first, so that none is lost if the game closes before then. With nobody signed in each is refused at its turn.
        private void KeepWaitingWrites()
        {
            if (_liveWrites == null || string.IsNullOrEmpty(Client.CurrentPlayerId) || _liveWrites.PlayerId != Client.CurrentPlayerId)
                return;
            foreach (WaitingWrite write in _liveWrites.Waiting.ToArray())
            {
                if (write.IsKept || write.SignIn != Client.SignInNumber || write.CancellationToken.IsCancellationRequested)
                    continue;
                write.Answer = write.Keep();
                write.IsKept = true;
                write.Woken.TrySetResult(true);
            }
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
            DropTheOldestPastTheLimit();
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

        // The one a flush is sending may be on the server already and its answer takes it off the queue, so the next oldest goes instead.
        private void DropTheOldestPastTheLimit()
        {
            if (_pendingWrites.Count <= MostKept)
                return;
            PendingDataWrite[] writes = _pendingWrites.ToArray();
            int beingSent = _flushInFlight ? 1 : 0;
            int dropped = writes.Length - MostKept;
            // The same queue object: a flush under way holds on to it.
            _pendingWrites.Clear();
            for (int i = 0; i < writes.Length; i++)
            {
                if (i < beingSent || i >= beingSent + dropped)
                    _pendingWrites.Enqueue(writes[i]);
                else
                    _rowsOfDroppedWrites.Add(ExtractPlayerDataId(writes[i].PayloadJson));
            }
            if (_toldTheQueueIsFull)
                return;
            _toldTheQueueIsFull = true;
            Client.Logger.LogWarning($"{MostKept} of the player's saves wait to be sent, the most the queue holds, so the oldest is dropped for each new one until some are sent. Saving less often while offline keeps them all.");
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

        // Refused before the server read the write: a wrong API key, Game Version or API URL (a 404 or 405 no route answered), or too many calls
        // for now or for the studio's plan. However long that lasts, the write is kept.
        private static bool SaysNothingAboutTheWrite(FlockException ex)
            => ex.IsAboutTheGameVersion
                || (ex is FlockAuthException refused && refused.IsAboutTheGamesApiKey)
                || ex.IsAboutTheAddress
                || ex.StatusCode == 429;

        // 4xx except 408/429 is an authoritative failure that wont succeed on retry -> drop; 401 (re-login) and what says nothing about the write are recoverable -> keep queued.
        private static bool IsPermanentFailure(FlockException ex)
        {
            // Not permanent: a captive portal means the server never saw the write, and we cannot tell that
            // from a malformed success. Keep it; the attempt cap bounds the stall without discarding the change.
            if (ex is FlockSerializationException)
                return false;

            // 401 clears on re-login. Only a backend-coded 403 is authoritative - a bare one is a proxy or WAF.
            if (ex is FlockAuthException)
                return ex.StatusCode == 403 && !string.IsNullOrEmpty(ex.Code);

            return FlockNetworkException.IsPermanentStatus(ex.StatusCode) && !SaysNothingAboutTheWrite(ex);
        }

        // Evicts the optimistic cache row a rejected write had written, so the next read pulls authoritative state.
        // Skips eviction when another still-queued write targets the same row — its overlay must survive. Called
        // after the rejected write is already dequeued, so _pendingWrites holds only the remaining writes.
        private void EvictOptimisticRow(string payloadJson) => EvictOptimisticRowOf(ExtractPlayerDataId(payloadJson));

        // The server answers again, so the next read brings what it holds. A row with a write still queued is corrected by that write's answer.
        private void EvictRowsOfDroppedWrites()
        {
            foreach (string playerDataId in _rowsOfDroppedWrites)
                EvictOptimisticRowOf(playerDataId);
            _rowsOfDroppedWrites.Clear();
        }

        private void EvictOptimisticRowOf(string playerDataId)
        {
#if !FLOCK_NO_PLAYER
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

            _rowsOfDroppedWrites.Clear();
            _pendingWrites = new Queue<PendingDataWrite>();
            FlockSnapshotStore store = Client.SnapshotStore;
            // With nobody signed in there is no queue: what an earlier version kept for no one is never sent, and must not hold back other writes.
            if (store != null && !string.IsNullOrEmpty(playerId) && store.TryRead(GetQueueScope(), PendingWritesKey, out List<PendingDataWrite> saved) && saved != null)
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
