using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Flock.Exceptions;
using Flock.Models;
using Flock.Providers;
using UnityEngine;

namespace Flock.Http
{
    public abstract class FlockProviderBase
    {
        protected readonly FlockClient Client;

        protected FlockProviderBase(FlockClient client)
        {
            Client = client ?? throw new ArgumentNullException(nameof(client));
        }

        /// <summary>The sign-in a call that acts for the signed-in player hands to <see cref="ExecuteAsync{T}"/>; null while nobody is signed in.</summary>
        protected int? SignInToActFor => Client.IsAuthenticated ? Client.SignInNumber : (int?)null;

        /// <summary>Runs an <paramref name="operation"/> that has nothing to return, with the same retry, refresh and error rules as <see cref="ExecuteAsync{T}"/>.</summary>
        protected Task ExecuteWithoutResultAsync(
            Func<Task> operation,
            string context,
            CancellationToken cancellationToken,
            bool idempotent = true,
            int? maxRetriesOverride = null,
            int? actsForSignIn = null)
        {
            return ExecuteAsync(async () =>
            {
                await operation();
                return true;
            }, context, cancellationToken, idempotent, maxRetriesOverride, actsForSignIn);
        }

        /// <summary>Runs <paramref name="operation"/> via the retry handler. Pass idempotent=false for non-idempotent mutations (e.g. currency grants): ambiguous failures surface instead of being re-sent, and only provably-not-processed failures (408/429) are retried.</summary>
        /// <param name="actsForSignIn">For a call that acts as the signed-in player through its token (<see cref="SignInToActFor"/>): each attempt, retries included, is cancelled once that sign-in has ended.</param>
        /// <param name="spendsOrGrants">For a call that moves money or items (a purchase, a fund grant, a consume, a redemption): once any attempt failed leaving it unknown whether it was done, the failure the call ends with sets <see cref="FlockException.OutcomeUnknown"/>, and a cancel, the caller's own included, ends with that attempt's failure rather than <see cref="OperationCanceledException"/>; a cancel with no attempt in doubt stays one and drops the player's cached data.</param>
        /// <param name="provesNoAttemptDidIt">For a <paramref name="spendsOrGrants"/> call: a refusal the server makes only once it found no earlier attempt had done it, so an attempt in doubt before it does not make it unknown.</param>
        protected async Task<T> ExecuteAsync<T>(
            Func<Task<T>> operation,
            string context,
            CancellationToken cancellationToken,
            bool idempotent = true,
            int? maxRetriesOverride = null,
            int? actsForSignIn = null,
            bool spendsOrGrants = false,
            Func<FlockException, bool> provesNoAttemptDidIt = null)
        {
            // The sign-in this request goes out under; once it ends, the request is never re-sent as whoever signed in next.
            int signInNumber = Client.SignInNumber;
            // Whose cached data a money call may change, kept for a failure that comes after the sign-in ended.
            string player = Client.CurrentPlayerId;
            Func<Task<T>> send = actsForSignIn.HasValue ? () => SendForSignIn(operation, actsForSignIn.Value) : operation;
            // The first attempt of a money call, retries and the one after a refresh included, that failed with its outcome unknown.
            Exception inDoubt = null;
            if (spendsOrGrants)
            {
                Func<Task<T>> sendOnce = send;
                send = async () =>
                {
                    try
                    {
                        return await sendOnce();
                    }
                    catch (Exception failure) when (inDoubt == null && LeavesItUnknown(failure))
                    {
                        inDoubt = failure;
                        throw;
                    }
                };
            }
            try
            {
                try
                {
                    return await Client.RetryHandler.ExecuteAsync(send, cancellationToken, retryAmbiguousFailures: idempotent, maxRetriesOverride: maxRetriesOverride);
                }
                catch (FlockAuthException refused) when (Client.IsAuthenticated && refused.IsAboutThePlayersSignIn)
                {
                    Client.Logger.LogDebug("Access token expired, attempting silent refresh");
                    bool refreshed = await Client.TryRefreshTokenAsync(signInNumber, cancellationToken);
                    if (!refreshed)
                        throw;
                    return await Client.RetryHandler.ExecuteAsync(send, cancellationToken, retryAmbiguousFailures: idempotent, maxRetriesOverride: maxRetriesOverride);
                }
            }
            catch (OperationCanceledException) when (spendsOrGrants)
            {
                // It may have gone out before the cancel, so the cached wallet is no longer known to be the server's.
                ForgetThePlayersData(player);
                // After an attempt that may have done it, any cancel (the caller's, or the sign-in ending before a retry) ends with that attempt's failure, so "cancelled" never reads as "nothing bought".
                if (inDoubt == null)
                    throw;
                FlockException earlier = AsFlockFailure(inDoubt, context);
                MarkOutcomeUnknown(earlier, player);
                throw earlier;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (FlockException ex)
            {
                StampOperation(ex, context);
                if (spendsOrGrants && (IsOutcomeUnknown(ex) || (inDoubt != null && provesNoAttemptDidIt?.Invoke(ex) != true)))
                    MarkOutcomeUnknown(ex, player);
                throw;
            }
            catch (Exception ex)
            {
                FlockException wrapped = AsFlockFailure(ex, context);
                if (spendsOrGrants && (inDoubt != null || IsOutcomeUnknown(wrapped)))
                    MarkOutcomeUnknown(wrapped, player);
                throw wrapped;
            }
        }

        // The SDK's own failure named after the call; any other wrapped as a network failure with no status.
        private protected FlockException AsFlockFailure(Exception failure, string context)
        {
            if (failure is FlockException flock)
            {
                StampOperation(flock, context);
                return flock;
            }
            Client.Logger.LogError($"{context} failed", failure);
            return new FlockNetworkException(failure.Message, failure) { Operation = context, Hint = FlockErrorHints.ReportSdkFault };
        }

        // An attempt's failure that leaves it unknown whether it was done; one that is not the SDK's own came with no status.
        private static bool LeavesItUnknown(Exception failure)
            => failure is FlockException flock ? IsOutcomeUnknown(flock) : !(failure is OperationCanceledException);

        /// <summary>Tells <paramref name="onNoAnswer"/> of each attempt, retries included, that may have been done although no answer said so.</summary>
        private protected static Func<Task<T>> TellingOfNoAnswer<T>(Func<Task<T>> operation, Action onNoAnswer)
        {
            return async () =>
            {
                try
                {
                    return await operation();
                }
                catch (Exception failure) when (LeavesItUnknown(failure))
                {
                    onNoAnswer();
                    throw;
                }
            };
        }

        // A call that acts for one sign-in goes out as it or not at all, so a retry never carries the next player's token.
        private Task<T> SendForSignIn<T>(Func<Task<T>> operation, int signInNumber)
        {
            if (signInNumber != Client.SignInNumber)
                throw new OperationCanceledException("The player signed out or changed, so the request was not sent");
            return operation();
        }

        // A change that may have been made leaves the player's cached data unsure (the wallet above all), so it is dropped for the next read to ask the server.
        private protected void MarkOutcomeUnknown(FlockException failure, string playerId = null)
        {
            failure.OutcomeUnknown = true;
            ForgetThePlayersData(playerId);
        }

        // Drops the cached player data of the player named, else of the signed-in one, so the next read asks the server; writes still queued are laid over it again.
        private protected void ForgetThePlayersData(string playerId = null)
        {
#if !FLOCK_NO_PLAYER
            Client.Player?.ForgetPlayerData(playerId ?? Client.CurrentPlayerId);
#endif
        }

        // No answer, a server error that names no cause, or an answer that could not be read: the change may have been made.
        private static bool IsOutcomeUnknown(FlockException failure)
            => failure is FlockSerializationException
               || (failure is FlockNetworkException && (failure.StatusCode == null || failure.StatusCode >= 500)
                   && string.IsNullOrEmpty(FlockErrorHints.For(failure.ErrorCode)));

        // Names the failing SDK call on the exception; first writer wins so the innermost, most specific context survives.
        private static void StampOperation(FlockException ex, string context)
        {
            if (string.IsNullOrEmpty(ex.Operation))
                ex.Operation = context;
        }

        // Kept protected (not folded into the wrappers below) — FlockCommandProvider's player-scoped
        // write queue needs a scope nested under a category, not just the category itself.
        protected string GetSnapshotScope(string category)
        {
            return $"{Client.GameVersionId}/{category}";
        }

        protected void DeleteSnapshotCategory(string category)
        {
            DropReadsOnTheirWay();
            string snapshotScope = GetSnapshotScope(category);
            Client.SnapshotStore?.DeleteScope(snapshotScope);
        }

        protected bool TryReadSnapshot<T>(string category, string key, out T value) where T : class
        {
            FlockSnapshotStore store = Client.SnapshotStore;
            if (store == null)
            {
                value = null;
                return false;
            }

            string snapshotScope = GetSnapshotScope(category);
            return store.TryRead(snapshotScope, key, out value);
        }

        protected void WriteSnapshot<T>(string category, string key, T value) where T : class
        {
            string snapshotScope = GetSnapshotScope(category);
            _savedCopies.Remove(SavedCopyKey(snapshotScope, key));
            Client.SnapshotStore?.Write(snapshotScope, key, value);
        }

        // One saved answer the server no longer stands behind.
        private protected void DeleteSnapshot(string category, string key)
        {
            string snapshotScope = GetSnapshotScope(category);
            _savedCopies.Remove(SavedCopyKey(snapshotScope, key));
            Client.SnapshotStore?.Delete(snapshotScope, key);
        }

        // Saved copies standing in for the server's answer, with when to ask it again: with no connection, and for a short while after it gave none.
        private readonly Dictionary<string, KeyValuePair<object, TimeSpan>> _savedCopies = new Dictionary<string, KeyValuePair<object, TimeSpan>>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        /// <summary>How long a saved copy answers at once after the server gave no answer.</summary>
        internal TimeSpan SavedCopyPauseAfterNoAnswer { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>When the server may be asked again, after it gave no answer now.</summary>
        private protected TimeSpan AskAgainAt => _clock.Elapsed + SavedCopyPauseAfterNoAnswer;

        private protected bool ASavedCopyAnswers(TimeSpan askAgainAt) => !IsServerReachable() || _clock.Elapsed < askAgainAt;

        /// <summary>One record of a saved list that stands in for the server, for a read of that record alone.</summary>
        private protected bool TryFindInSavedLists<T>(Func<T, bool> isIt, out T found) where T : class
        {
            foreach (KeyValuePair<object, TimeSpan> copy in _savedCopies.Values)
            {
                IEnumerable<T> records = (copy.Key as PaginatedResponse<T>)?.Items ?? copy.Key as IEnumerable<T>;
                if (records == null || !ASavedCopyAnswers(copy.Value))
                    continue;
                foreach (T record in records)
                {
                    if (record == null || !isIt(record))
                        continue;
                    found = record;
                    return true;
                }
            }
            found = null;
            return false;
        }

        /// <summary>Changes when a cache clear, or a write that makes them wrong, passes the reads already on their way: what they answer is kept nowhere.</summary>
        private protected int ReadsDropped { get; private set; }

        private protected void DropReadsOnTheirWay()
        {
            ReadsDropped++;
            _savedCopies.Clear();
        }

        private static string SavedCopyKey(string scope, string key) => $"{scope}|{key}";

        protected Task<T> FetchWithSnapshotAsync<T>(
            string category,
            string key,
            Func<Task<T>> operation,
            string context,
            CancellationToken cancellationToken,
            int? actsForSignIn = null) where T : class
        {
            string snapshotScope = GetSnapshotScope(category);
            return FetchAtScopeAsync(snapshotScope, key, operation, context, cancellationToken, actsForSignIn);
        }

        /// <summary>As <see cref="FetchWithSnapshotAsync{T}"/>, for a provider that keeps the answer in memory: <paramref name="keep"/> runs only for what the server answered now, with no cache clear since the read was sent. A saved copy is never kept, or it would hide the server's answer for the rest of the launch. <paramref name="isIt"/> finds the record in a saved list read before it.</summary>
        private protected Task<T> FetchToKeepAsync<T>(
            string category,
            string key,
            Func<Task<T>> operation,
            string context,
            Action<T> keep,
            CancellationToken cancellationToken,
            Func<T, bool> isIt = null) where T : class
            => ReadAsync(GetSnapshotScope(category), key, operation, context, keep, cancellationToken, null, isIt);

        // Raw-scope escape hatch for the rare caller that can't use a plain category — e.g. FlockGameProvider's
        // by-name version lookup, which stays on BootstrapScope (not nested under GameVersionId) on purpose.
        protected Task<T> FetchAtScopeAsync<T>(
            string scope,
            string key,
            Func<Task<T>> operation,
            string context,
            CancellationToken cancellationToken,
            int? actsForSignIn = null) where T : class
            => ReadAsync(scope, key, operation, context, null, cancellationToken, actsForSignIn);

        private protected async Task<T> ReadAsync<T>(
            string scope,
            string key,
            Func<Task<T>> operation,
            string context,
            Action<T> keep,
            CancellationToken cancellationToken,
            int? actsForSignIn,
            Func<T, bool> isIt = null) where T : class
        {
            // A saved answer served offline never reaches the headers, which refuse for an ended local player.
            Client.RefuseIfEnded();
            FlockSnapshotStore store = Client.SnapshotStore;
            int dropsWhenSent = ReadsDropped;
            if (store == null)
            {
                T answer = await ExecuteAsync(operation, context, cancellationToken, actsForSignIn: actsForSignIn);
                if (dropsWhenSent == ReadsDropped)
                    keep?.Invoke(answer);
                return answer;
            }

            string copyKey = SavedCopyKey(scope, key);
            if (_savedCopies.TryGetValue(copyKey, out KeyValuePair<object, TimeSpan> held) && held.Key is T heldCopy && ASavedCopyAnswers(held.Value))
                return heldCopy;
            if (isIt != null && TryFindInSavedLists(isIt, out T listed))
                return listed;

            bool hasCache = store.TryRead(scope, key, out T cached);

            // No connection and a cached copy in hand — skip the network entirely.
            if (hasCache && !IsServerReachable())
            {
                Client.Logger.LogDebug($"{context}: serving cached snapshot (no connectivity)");
                // Only for a provider that keeps answers: the others hand each caller a copy of their own.
                if (keep != null)
                    _savedCopies[copyKey] = new KeyValuePair<object, TimeSpan>(cached, TimeSpan.Zero);
                return cached;
            }

            try
            {
                // With a cache to fall back on, don't burn the full retry backoff — one attempt, then serve cache.
                int? retryBudget = hasCache ? 0 : (int?)null;
                T result = await ExecuteAsync(operation, context, cancellationToken, maxRetriesOverride: retryBudget, actsForSignIn: actsForSignIn);
                if (dropsWhenSent == ReadsDropped)
                {
                    _savedCopies.Remove(copyKey);
                    store.Write(scope, key, result);
                    keep?.Invoke(result);
                }
                return result;
            }
            catch (FlockException e)
            {
                if (hasCache && ASavedCopyMayStandIn(e))
                {
                    // A local player removed meanwhile gets no saved answer either.
                    Client.RefuseIfEnded();
                    Client.Logger.LogDebug($"{context}: serving cached snapshot (couldn't reach server)");
                    if (keep != null && dropsWhenSent == ReadsDropped)
                        _savedCopies[copyKey] = new KeyValuePair<object, TimeSpan>(cached, AskAgainAt);
                    return cached;
                }
                throw;
            }
        }

        /// <summary>True when the server gave no answer of its own, a sign-in page of the player's network included, rather than refusing.</summary>
        private protected static bool ASavedCopyMayStandIn(FlockException failure)
            => failure is FlockSerializationException || (failure is FlockNetworkException e && !FlockNetworkException.IsPermanentStatus(e.StatusCode));

        /// <summary>Waits for a read several callers share. One that gives up only stops waiting: the read goes on for the others, so it is sent with no caller's token.</summary>
        private protected static async Task<T> WaitForSharedReadAsync<T>(Task<T> read, CancellationToken cancellationToken)
        {
            if (await FlockWaiting.FinishedBeforeGivenUpAsync(read, cancellationToken))
                return await read;
            IgnoreItsFailure(read);
            throw new OperationCanceledException(cancellationToken);
        }

        // Nobody may be left to hear it, and an unheard failure is reported as a crash of the game's.
        private static async void IgnoreItsFailure(Task read)
        {
            try { await read; }
            catch (Exception) { }
        }

        protected bool IsServerReachable()
        {
            return Client.IsReachable();
        }
        // Refuses an empty argument; fix says what to do about it, and without one the failure asks for the argument by name.
        protected void RequireNotEmpty(string value, string name, string fix = null)
        {
            if (string.IsNullOrEmpty(value))
                throw new FlockValidationException($"{name} is empty") { Hint = fix ?? $"Pass a {name}; this call cannot run without one." };
        }

        protected void ValidateResponse<T>(GenericResponse<T> response) where T : class
        {
            if (response?.Result == null)
                throw new FlockNetworkException("The server's answer has no result in it") { Hint = FlockErrorHints.NotFlocksAnswer };
        }
    }
}
