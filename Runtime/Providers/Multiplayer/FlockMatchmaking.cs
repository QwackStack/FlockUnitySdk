using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Flock.Exceptions;
using UnityEngine;

namespace Flock.Providers
{
    /// <summary>The one owner of the player's search for a match: at most one per sign-in, its ticket checked until it leaves the queue; runs on the main thread.</summary>
    internal sealed class FlockMatchmaking
    {
        // The server's limits on what a search is matched on.
        private const int MaxRegionLength = 32;
        private const double MaxSkill = 1000000000;
        private const int MaxPings = 32;
        private const int MaxPingMilliseconds = 60000;
        private const int MaxMembers = 16;

        internal const string CheckCallName = "Matchmaking check";
        // The server asks for a check every 2 to 5 s; the repeating calls move each wait a quarter either way.
        internal static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromSeconds(3);
        private const string PartyChangedReason = "party_changed";

        private readonly FlockClient _client;
        private readonly FlockMatchmakingRequests _requests;
        private readonly FlockRepeatingCalls _repeatingCalls;
        private readonly FlockMultiplayerSessions _sessions;
        private readonly Func<string, CancellationToken, Task<string>> _findQueueId;
        private readonly Action<string> _forgetQueue;
        private TimeSpan _checkInterval = DefaultCheckInterval;
        private Search _search;
        // The search whose cancel is on its way, or failed: cancelled once more when the player leaves, as nothing else follows it.
        private Search _cancelling;
        // What the newest search was made with, brought up to date when its sign-in ends: the token may be renewed while it is made.
        private Dictionary<string, string> _makingHeaders;
        // The start on its way (its first request not answered yet), and the sign-in it was asked under: one of a sign-in that
        // ended blocks nothing, and its end never clears a newer start.
        private object _starting;
        private int _startingSignInNumber;
        private int _readsSent;
        // Readings numbered at or below this change nothing when they land.
        private int _readsAppliedThrough;
        // The party whose searches are watched, its latest ticket seen, and whether that ticket needs nothing more: a party's
        // search is reported once, and one from before the party was first read here never is.
        private string _partyWatched;
        private int _partyWatchedSignInNumber;
        private string _partyTicketSeen;
        private bool _partyTicketSettled;
        // Flock shut down or was reset: an answer still on its way starts nothing.
        private bool _stopped;

        internal FlockMatchmaking(FlockClient client, FlockRepeatingCalls repeatingCalls, FlockMultiplayerSessions sessions, Func<string, CancellationToken, Task<string>> findQueueId,
            Action<string> forgetQueue)
        {
            _client = client;
            _requests = new FlockMatchmakingRequests(client);
            _repeatingCalls = repeatingCalls;
            _sessions = sessions;
            _findQueueId = findQueueId;
            _forgetQueue = forgetQueue;
        }

        internal int CurrentSignInNumber => _client.SignInNumber;

        // A game always checks at the default; tests shorten it.
        internal void SetCheckIntervalForTesting(TimeSpan interval) => _checkInterval = interval;

        /// <summary>True while a search of this party is known here and has not ended.</summary>
        internal bool IsSearching(FlockParty party) => _search != null && _search.Party == party && _search.TicketId != null && !_search.Ending;

        internal async Task<FlockMatchmakingResult> FindAloneAsync(string queueName, FlockMatchmakingOptions options, CancellationToken cancellationToken)
        {
            int signInNumber = RequireSignedIn();
            RequireNoSearch();
            Search search = await StartAsync(signInNumber, _client.CurrentPlayerId, null, queueName, options, cancellationToken);
            return await WaitAsync(search, cancellationToken);
        }

        // The leader starts the party's search; a member's game waits for the leader's. A search of the party already running is waited for.
        internal async Task<FlockMatchmakingResult> FindForPartyAsync(FlockParty party, string queueName, FlockMatchmakingOptions options, CancellationToken cancellationToken)
        {
            if (party.HasEnded)
                throw PartyEnded(party);
            int signInNumber = RequireSignedIn();
            if (_search != null && _search.Party == party)
                return await WaitAsync(_search, cancellationToken);
            RequireNoSearch();
            Search search = party.IsLeader
                ? await StartAsync(signInNumber, _client.CurrentPlayerId, party, queueName, options, cancellationToken)
                : WaitForLeader(signInNumber, party);
            return await WaitAsync(search, cancellationToken);
        }

        /// <summary>The player's own ticket, read with each party refresh so a member's game learns of the leader's search; null when it could not be read this time.</summary>
        internal async Task<TicketReading> ReadForPartyAsync(int signInNumber, CancellationToken cancellationToken)
        {
            try
            {
                return await ReadNumberedAsync(signInNumber, null, cancellationToken);
            }
            catch (FlockException failure)
            {
                _client.Logger.LogDebug($"The party refresh could not read the player's search this time: {failure.Message}");
                return null;
            }
        }

        /// <summary>Takes the ticket read with a party refresh, after the party's own reading.</summary>
        internal void TakePartyReading(FlockParty party, TicketReading reading) => TakeCurrent(party, reading);

        /// <summary>Marks where the party's searches stand the moment the game holds the party, so a search made after it is never taken for an old one.</summary>
        internal async Task StartWatchingAsync(FlockParty party, CancellationToken cancellationToken)
        {
            if (party == null || party.HasEnded || (_partyWatched == party.Id && _partyWatchedSignInNumber == party.SignInNumber))
                return;
            TicketReading reading;
            try
            {
                reading = await ReadForPartyAsync(party.SignInNumber, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // The game gave up or the sign-in ended: the party is the player's already, and its next refresh marks the start.
                return;
            }
            if (_partyWatched == party.Id && _partyWatchedSignInNumber == party.SignInNumber)
            {
                TakeCurrent(party, reading);
                return;
            }
            // Only marks the start: a search already running is followed by the next reading, once the game holds the party to listen.
            if (!_stopped && !party.HasEnded && TakeIfNewest(reading))
                BeginWatch(party, reading.Ticket);
        }

        /// <summary>The sign-in is about to end, its token still held: a search still running is cancelled on the server, so nobody is matched with a player who left. The call waiting for it ends on the next frame, with the sign-in.</summary>
        internal void CancelForTheSignInsEnd()
        {
            string left = TicketStillToCancel();
            _cancelling = null;
            if (left != null)
                FlockMultiplayerSessions.LetRun(_requests.CancelOnceAsync(left, _client.GetBaseHeaders()));
            if (_makingHeaders != null && _startingSignInNumber == CurrentSignInNumber)
            {
                foreach (KeyValuePair<string, string> header in _client.GetBaseHeaders())
                    _makingHeaders[header.Key] = header.Value;
            }
            _makingHeaders = null;
        }

        // The search the server may still match for this sign-in: the one running, else one whose cancel was not answered or failed. A second cancel does no harm.
        private string TicketStillToCancel()
        {
            if (_search != null && _search.IsQueued)
                return _search.SignInNumber == CurrentSignInNumber ? _search.TicketId : null;
            return _cancelling != null && _cancelling.SignInNumber == CurrentSignInNumber ? _cancelling.TicketId : null;
        }

        /// <summary>Ends the search of a sign-in that has ended, as cancelled; run once a frame. Nothing more is sent for it.</summary>
        internal void EndIfSignInEnded()
        {
            Search search = _search;
            if (search == null || search.SignInNumber == CurrentSignInNumber)
                return;
            _search = null;
            StopChecking(search);
            search.Finished.TrySetCanceled();
        }

        // A request goes out only while the process runs, so quitting waits this long at most for the cancel's answer.
        internal static readonly TimeSpan QuitWaitsForTheCancel = TimeSpan.FromSeconds(1);

        /// <summary>The game is quitting: a search still running is cancelled, waiting <see cref="QuitWaitsForTheCancel"/> at most, so it seats nobody who has gone, and the call waiting for it ends as cancelled.</summary>
        internal void CancelForQuit()
        {
            Search search = _search;
            string left = TicketStillToCancel();
            _search = null;
            _cancelling = null;
            if (search != null)
                StopChecking(search);
            if (left != null)
                CancelBeforeTheProcessEnds(left, _client.GetBaseHeaders());
            if (search == null)
                return;
            // The shutdown that follows finds no search left, so the call waiting for this one hears its end now.
            search.Finished.TrySetCanceled();
        }

        private void CancelBeforeTheProcessEnds(string ticketId, Dictionary<string, string> headers)
        {
            // A web player has one thread, which a wait would hold up along with the request.
            if (Application.platform == RuntimePlatform.WebGLPlayer)
            {
                FlockMultiplayerSessions.LetRun(_requests.CancelOnceAsync(ticketId, headers));
                return;
            }
            // Started off the main thread, so its answer never waits for the thread waiting here.
            Task cancel = Task.Run(() => _requests.CancelOnceAsync(ticketId, headers));
            FlockMultiplayerSessions.LetRun(cancel);
            Task.WaitAny(new[] { cancel }, QuitWaitsForTheCancel);
        }

        /// <summary>Flock is shutting down: the search ends without a word to the game, which hears Flock's own shutdown.</summary>
        internal void StopForShutdown()
        {
            _stopped = true;
            Search search = _search;
            _search = null;
            if (search == null)
                return;
            StopChecking(search);
            search.Finished.TrySetCanceled();
        }

        // Makes the ticket and starts checking it; a caller that gives up while the ticket is on its way leaves nothing behind.
        private async Task<Search> StartAsync(int signInNumber, string playerId, FlockParty party, string queueName, FlockMatchmakingOptions options, CancellationToken cancellationToken)
        {
            // Copied now, as checked: a change the game makes while the queue is looked up is not sent.
            CreateTicketBody body = BodyOf(options, party?.Id);
            Dictionary<string, string> playersHeaders = _client.GetBaseHeaders();
            _makingHeaders = playersHeaders;
            object thisStart = new object();
            _starting = thisStart;
            _startingSignInNumber = signInNumber;
            try
            {
                string queueId = await _findQueueId(queueName, cancellationToken);
                RequireStillCurrent(signInNumber);
                Task<TicketRecord> making = MakeTicketByNameAsync(signInNumber, playerId, body, queueName, queueId, cancellationToken);
                if (!await FlockWaiting.FinishedBeforeGivenUpAsync(making, cancellationToken))
                {
                    FlockMultiplayerSessions.LetRun(CancelOnceMadeAsync(signInNumber, making, playersHeaders));
                    cancellationToken.ThrowIfCancellationRequested();
                }
                TicketRecord ticket = await making;
                // Made for a sign-in that ended meanwhile, which could not cancel a search it did not know yet.
                if (signInNumber != CurrentSignInNumber)
                    FlockMultiplayerSessions.LetRun(_requests.CancelOnceAsync(ticket.Id, playersHeaders));
                RequireStillCurrent(signInNumber);
                return Begin(signInNumber, party, ticket);
            }
            finally
            {
                if (_starting == thisStart)
                    _starting = null;
            }
        }

        // What the options set, as the server names it; a value the server would refuse is refused here.
        private static CreateTicketBody BodyOf(FlockMatchmakingOptions options, string partyId)
        {
            CreateTicketBody body = new CreateTicketBody { PartyId = partyId };
            if (options == null)
                return body;
            CopyRules(options, body, "The search");
            body.Attributes = options.Attributes == null ? null : new Dictionary<string, object>(options.Attributes);
            if (options.Members == null || options.Members.Count == 0)
                return body;
            if (partyId == null)
                throw new FlockValidationException("Members is set on a search alone, and only a party's search carries it") { Hint = "Leave Members out, or search as the party with the party's FindMatchAsync." };
            if (options.Members.Count > MaxMembers)
                throw new FlockValidationException($"Members holds {options.Members.Count} players; a party's search carries up to {MaxMembers}") { Hint = "Put only the party's own members in Members." };
            foreach (KeyValuePair<string, FlockMatchRules> member in options.Members)
            {
                if (member.Value == null)
                    continue;
                if (member.Value is FlockMatchmakingOptions)
                    throw new FlockValidationException($"Member {member.Key} was given FlockMatchmakingOptions; a member's own values are a FlockMatchRules") { Hint = "Pass a new FlockMatchRules for the member, and set Attributes and Members only on the options given to FindMatchAsync." };
                MatchRulesBody own = new MatchRulesBody();
                CopyRules(member.Value, own, $"Member {member.Key}");
                if (own.Region == null && own.Skill == null && own.Pings == null)
                    continue;
                body.Members ??= new Dictionary<string, MatchRulesBody>();
                body.Members[member.Key] = own;
            }
            return body;
        }

        private static void CopyRules(FlockMatchRules rules, MatchRulesBody body, string whose)
        {
            string region = rules.Region?.Trim();
            if (region?.Length > MaxRegionLength)
                throw new FlockValidationException($"{whose} has a Region of {region.Length} characters; a region holds up to {MaxRegionLength}") { Hint = "Use a shorter name, such as \"eu-west\", the same for every player who should match together." };
            body.Region = string.IsNullOrEmpty(region) ? null : region;
            // Written so that NaN is refused too.
            if (rules.Skill.HasValue && !(Math.Abs(rules.Skill.Value) <= MaxSkill))
                throw new FlockValidationException($"{whose} has a Skill of {rules.Skill.Value}; a skill is from -1,000,000,000 to 1,000,000,000") { Hint = "Set Skill to the player's rating on the game's own scale, or leave it null to send none." };
            body.Skill = rules.Skill;
            if (rules.Pings == null || rules.Pings.Count == 0)
                return;
            if (rules.Pings.Count > MaxPings)
                throw new FlockValidationException($"{whose} has {rules.Pings.Count} Pings; a search carries up to {MaxPings}") { Hint = "Send the pings of the regions the game matches in." };
            body.Pings = new Dictionary<string, int>();
            foreach (KeyValuePair<string, int> ping in rules.Pings)
            {
                string name = ping.Key.Trim();
                if (name.Length == 0 || name.Length > MaxRegionLength)
                    throw new FlockValidationException($"{whose} has a ping for the region \"{ping.Key}\"; a region name is 1 to {MaxRegionLength} characters") { Hint = "Key Pings by the names the game uses for Region." };
                if (body.Pings.ContainsKey(name))
                    throw new FlockValidationException($"{whose} has two pings for the region \"{name}\" once the spaces around the names are dropped") { Hint = "Give each region one ping, keyed by its name without spaces around it." };
                if (ping.Value < 0 || ping.Value > MaxPingMilliseconds)
                    throw new FlockValidationException($"{whose} has a ping of {ping.Value} to \"{name}\"; a ping is from 0 to {MaxPingMilliseconds} milliseconds") { Hint = "Send the round trip the game measured to the region, and leave out a region it could not reach." };
                body.Pings[name] = ping.Value;
            }
        }

        // The player's own earlier search (an earlier launch's, or this party's when its leader searches again) is cancelled and
        // this one made once more; a party's search is never cancelled for a search alone, since one member's cancel stops it.
        // The queue list kept for the launch named an id the server no longer knows (the queue was deleted, or made again under the
        // same name): the list is read again, once, and the name looked up in it.
        private async Task<TicketRecord> MakeTicketByNameAsync(int signInNumber, string playerId, CreateTicketBody body, string queueName, string queueId, CancellationToken givenUp)
        {
            try
            {
                body.QueueId = queueId;
                return await MakeTicketAsync(signInNumber, playerId, body, givenUp);
            }
            catch (FlockException gone) when (gone.ErrorCode == FlockErrorCode.MatchmakingQueueNotFound && !givenUp.IsCancellationRequested)
            {
                _forgetQueue(queueId);
                body.QueueId = await _findQueueId(queueName, CancellationToken.None);
                RequireStillCurrent(signInNumber);
                return await MakeTicketAsync(signInNumber, playerId, body, givenUp);
            }
        }

        private async Task<TicketRecord> MakeTicketAsync(int signInNumber, string playerId, CreateTicketBody body, CancellationToken givenUp)
        {
            try
            {
                return OwnTicket(await _requests.CreateAsync(signInNumber, body, CancellationToken.None), playerId);
            }
            catch (FlockException queued) when (queued.ErrorCode == FlockErrorCode.MatchmakingAlreadyQueued)
            {
                // A search the game gave up never replaces one: the search queued may be the game's next.
                givenUp.ThrowIfCancellationRequested();
                TicketRecord earlier = await ReadCurrentOrNoneAsync(signInNumber, CancellationToken.None);
                bool ours = earlier != null && earlier.Status == TicketRecord.Queued && (earlier.PartyId == null || earlier.PartyId == body.PartyId);
                if (!ours)
                    throw;
                givenUp.ThrowIfCancellationRequested();
                await CancelOrLeaveAsync(signInNumber, earlier.Id);
                _client.Logger.LogDebug("The player's search left from before was cancelled, and this one takes its place.");
                return OwnTicket(await _requests.CreateAsync(signInNumber, body, CancellationToken.None), playerId);
            }
        }

        // A party's call answers every member's ticket; the player's own is the one to check.
        private static TicketRecord OwnTicket(List<TicketRecord> tickets, string playerId)
        {
            TicketRecord own = tickets.Find(ticket => string.Equals(ticket.PlayerId, playerId, StringComparison.Ordinal));
            if (own == null)
                throw new FlockNetworkException("The server's answer is missing what this call reads") { Hint = FlockErrorHints.NotFlocksAnswer };
            return own;
        }

        private async Task CancelOnceMadeAsync(int signInNumber, Task<TicketRecord> making, Dictionary<string, string> playersHeaders)
        {
            TicketRecord ticket = await making;
            // Its sign-in may have ended too, and only the player who made it can cancel it.
            if (signInNumber != CurrentSignInNumber)
                await _requests.CancelOnceAsync(ticket.Id, playersHeaders);
            else
                await CancelOrLeaveAsync(signInNumber, ticket.Id);
        }

        // Cancels a search; one matched meanwhile gives up the seat the match gave, so a search the game gave up leaves nothing behind.
        private async Task CancelOrLeaveAsync(int signInNumber, string ticketId)
        {
            TicketRecord ended;
            try
            {
                ended = await _requests.CancelAsync(signInNumber, ticketId, CancellationToken.None);
            }
            catch (FlockException notCancelable) when (notCancelable.ErrorCode == FlockErrorCode.MatchmakingTicketNotCancelable)
            {
                ended = await _requests.ReadAsync(signInNumber, ticketId, CancellationToken.None);
            }
            await LeaveTheMatchOfAsync(ended);
        }

        private async Task LeaveTheMatchOfAsync(TicketRecord ended)
        {
            string sessionId = ended.Status == TicketRecord.Matched ? ended.Match?.ConnectionInfo?.SessionId : null;
            if (string.IsNullOrEmpty(sessionId))
                return;
            FlockMultiplayerSession session = await _sessions.GetAsync(sessionId, CancellationToken.None);
            if (!session.HasEnded)
                await session.LeaveAsync(CancellationToken.None);
        }

        private Search Begin(int signInNumber, FlockParty party, TicketRecord ticket)
        {
            // A ticket just made is newer than every reading sent before it.
            _readsAppliedThrough = _readsSent;
            Search search = new Search(signInNumber, party) { TicketId = ticket.Id };
            _search = search;
            // The server queues a player once, so one left behind is over.
            _cancelling = null;
            Check(search);
            if (party != null)
            {
                _partyWatched = party.Id;
                _partyWatchedSignInNumber = signInNumber;
                _partyTicketSeen = ticket.Id;
                _partyTicketSettled = false;
                if (!party.HasEnded)
                    party.RaiseSearchStarted();
            }
            return search;
        }

        // A member's game reads the player's own ticket until the party's search shows up.
        private Search WaitForLeader(int signInNumber, FlockParty party)
        {
            Search search = new Search(signInNumber, party);
            _search = search;
            Check(search);
            return search;
        }

        // A caller that gives up cancels the search on the server, then hears of it as a cancellation.
        private async Task<FlockMatchmakingResult> WaitAsync(Search search, CancellationToken cancellationToken)
        {
            if (search.HasCaller)
                throw new FlockValidationException("A call already waits for this search") { Hint = "Wait for that call's result, or for the party's SearchEnded, rather than calling FindMatchAsync again." };
            search.HasCaller = true;
            try
            {
                if (!await FlockWaiting.FinishedBeforeGivenUpAsync(search.Finished.Task, cancellationToken))
                {
                    await CancelSearchAsync(search);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return await search.Finished.Task;
            }
            finally
            {
                search.HasCaller = false;
            }
        }

        // The game gave up: the search is cancelled on the server, and a match that landed meanwhile gives its seat up.
        private async Task CancelSearchAsync(Search search)
        {
            if (search.Ending)
            {
                FlockMatchmakingResult ended = await ResultOrNoneAsync(search.Finished.Task);
                if (ended?.Session != null && !ended.Session.HasEnded)
                    await LeaveQuietlyAsync(ended.Session);
                return;
            }
            search.CancelledByThisGame = true;
            StopChecking(search);
            if (_search == search)
                _search = null;
            if (search.TicketId != null)
            {
                _cancelling = search;
                FlockException stillSearching = await TryCancelAsync(search);
                if (_cancelling == search && stillSearching == null)
                    _cancelling = null;
                if (stillSearching != null)
                {
                    KeepAfterAFailedCancel(search);
                    throw stillSearching;
                }
                if (search.Party != null)
                {
                    SettlePartyTicket(search);
                    if (!search.Party.HasEnded)
                        search.Party.RaiseSearchEnded(new FlockMatchmakingResult(FlockMatchmakingOutcome.Cancelled, null, null));
                }
            }
            search.Finished.TrySetCanceled();
        }

        // Null once the search is over on the server; otherwise why it could not be cancelled, for the game to hear.
        private async Task<FlockException> TryCancelAsync(Search search)
        {
            FlockException failed;
            try
            {
                await CancelOrLeaveAsync(search.SignInNumber, search.TicketId);
                return null;
            }
            catch (OperationCanceledException)
            {
                // The sign-in ended: nothing more is sent as it.
                return null;
            }
            catch (FlockException failure)
            {
                failed = failure;
            }
            // The cancel may have been done and only its answer lost, or the search may have ended meanwhile.
            try
            {
                TicketRecord now = await _requests.ReadAsync(search.SignInNumber, search.TicketId, CancellationToken.None, tryOnce: true);
                if (now.Status != TicketRecord.Queued)
                {
                    await LeaveTheMatchOfAsync(now);
                    return null;
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (FlockException failure)
            {
                _client.Logger.LogDebug($"The search whose cancel failed could not be read either: {failure.Message}");
            }
            return new FlockException($"The search could not be cancelled, so it may still find a match: {failed.Message}", failed)
            {
                Hint = (search.Party != null
                    ? "To cancel it again, call the party's FindMatchAsync, which waits for this search again, and cancel its token."
                    : "Search again with FindMatchAsync, which replaces this search.")
                    + " A match it finds meanwhile seats the player: GetMySessionAsync finds that session, and LeaveAsync gives the seat up. Left alone, the search ends at its queue's Search time limit, which the dashboard sets."
            };
        }

        // The party's search goes on for every member, so this game follows it on; nobody follows a search alone whose caller gave up.
        private void KeepAfterAFailedCancel(Search search)
        {
            search.CancelledByThisGame = false;
            if (search.Party == null || search.Party.HasEnded || _search != null || search.SignInNumber != CurrentSignInNumber)
                return;
            _search = search;
            Check(search);
        }

        private void Check(Search search)
        {
            search.Check = _repeatingCalls.Start(
                CheckCallName,
                _checkInterval,
                cancellationToken => ReadNumberedAsync(search.SignInNumber, search.TicketId, cancellationToken),
                reading => TakeCheck(search, reading),
                failure => CheckStopped(search, failure));
            search.Check.Hears = update => update == null || (update.IsAbout(LiveUpdateRecord.TicketChanges) && (search.TicketId == null || search.TicketId == update.TicketId));
        }

        /// <summary>Whether a check of this ticket runs, or of the party's search still waited for, which hears what changes on it.</summary>
        internal bool IsChecking(string ticketId)
            => _search?.Check != null && _search.Check.IsRunning && (_search.TicketId == null || _search.TicketId == ticketId);

        private static void StopChecking(Search search)
        {
            search.Check?.Stop();
            search.Check = null;
        }

        // The wait of a member's game ends: the party ended, or the player leads it now and starts its search themselves.
        private void StopWaiting(Search search)
        {
            if (_search == search)
                _search = null;
            StopChecking(search);
            search.Finished.TrySetException(search.Party.HasEnded
                ? PartyEnded(search.Party)
                : new FlockValidationException("This player leads the party now, so nobody else will start its search") { Hint = "Start it with the party's FindMatchAsync and a queue name." });
            _ = search.Finished.Task.Exception;
        }

        private static FlockValidationException PartyEnded(FlockParty party) =>
            new FlockValidationException($"This party has ended ({party.EndReason})") { Hint = FlockErrorHints.FindAnotherParty };

        // A check the server refused for good ends the search with that failure; the party's next reading follows its search again.
        private void CheckStopped(Search search, Exception failure)
        {
            if (_search != search)
                return;
            _search = null;
            if (!search.HasCaller)
                _client.Logger.LogWarning($"The party's search is no longer followed: {failure.Message}. The party's next refresh, or its FindMatchAsync, follows it again.");
            search.Finished.TrySetException(failure);
            // Nobody may wait for it, so its failure is read here rather than reported as unobserved.
            _ = search.Finished.Task.Exception;
        }

        // Numbered as it is sent: the number, not the order answers arrive in, says which reading is newer.
        private async Task<TicketReading> ReadNumberedAsync(int signInNumber, string ticketId, CancellationToken cancellationToken)
        {
            int number = ++_readsSent;
            TicketRecord ticket = ticketId != null
                ? await _requests.ReadAsync(signInNumber, ticketId, cancellationToken)
                : await ReadCurrentOrNoneAsync(signInNumber, cancellationToken);
            return new TicketReading(number, ticket);
        }

        // A player who never searched has no ticket, which is an answer here, not a failure.
        private async Task<TicketRecord> ReadCurrentOrNoneAsync(int signInNumber, CancellationToken cancellationToken)
        {
            try
            {
                // Sent once: every caller of a reading without the ticket's id repeats it, or only marks where the party's searches stand.
                return await _requests.ReadCurrentAsync(signInNumber, cancellationToken, tryOnce: true);
            }
            catch (FlockException none) when (none.ErrorCode == FlockErrorCode.MatchmakingTicketNotFound)
            {
                return null;
            }
        }

        // Takes a reading newer than every one taken so far, and says whether it did.
        private bool TakeIfNewest(TicketReading reading)
        {
            if (reading == null || reading.Number <= _readsAppliedThrough)
                return false;
            _readsAppliedThrough = reading.Number;
            return true;
        }

        private void TakeCheck(Search search, TicketReading reading)
        {
            if (search.TicketId == null)
            {
                // A member's game waiting for the leader stops waiting once nobody else will start the party's search for it.
                if (search.Party.HasEnded || search.Party.IsLeader)
                {
                    StopWaiting(search);
                    return;
                }
                TakeCurrent(search.Party, reading);
                return;
            }
            if (TakeIfNewest(reading))
                TakeTicket(search, reading.Ticket);
        }

        // The one place a search's ticket moves it on: a ticket that left the queue ends it.
        private void TakeTicket(Search search, TicketRecord ticket)
        {
            if (_search != search || search.Ending || search.CancelledByThisGame || ticket == null || ticket.Id != search.TicketId)
                return;
            if (ticket.Status == TicketRecord.Queued)
                return;
            FlockMultiplayerSessions.LetRun(FinishAsync(search, ticket));
        }

        // Marks where the party's searches stand; true when one is already running, which is left unseen so it is followed and told started.
        private bool BeginWatch(FlockParty party, TicketRecord ticket)
        {
            _partyWatched = party.Id;
            _partyWatchedSignInNumber = party.SignInNumber;
            bool running = ticket != null && ticket.Status == TicketRecord.Queued && ticket.PartyId == party.Id;
            _partyTicketSeen = running ? null : ticket?.Id;
            _partyTicketSettled = !running;
            return running;
        }

        // The player's own ticket read without its id, by a party refresh or a member's game waiting for the leader.
        private void TakeCurrent(FlockParty party, TicketReading reading)
        {
            if (_stopped || party == null || party.HasEnded || !TakeIfNewest(reading))
                return;
            TicketRecord ticket = reading.Ticket;
            // The party's first reading here only marks where its searches stood; a search already running is followed.
            if ((_partyWatched != party.Id || _partyWatchedSignInNumber != party.SignInNumber) && !BeginWatch(party, ticket))
                return;
            if (ticket == null || ticket.PartyId != party.Id)
                return;
            if (_search != null && _search.TicketId == ticket.Id)
            {
                TakeTicket(_search, ticket);
                return;
            }
            if (ticket.Id == _partyTicketSeen && _partyTicketSettled)
                return;
            // This game's own search on its way is begun by its own answer, not followed from a reading.
            if (IsStarting)
                return;
            // A search alone runs here: the server queues a player once, so the party's is not this player's yet.
            if (_search != null && (_search.Party != party || _search.TicketId != null))
                return;

            bool isNew = ticket.Id != _partyTicketSeen;
            _partyTicketSeen = ticket.Id;
            _partyTicketSettled = false;
            Search search = _search ?? new Search(party.SignInNumber, party);
            _search = search;
            search.TicketId = ticket.Id;
            if (isNew)
                party.RaiseSearchStarted();
            if (_search != search)
                return;
            if (ticket.Status != TicketRecord.Queued)
                TakeTicket(search, ticket);
            else if (search.Check == null)
                Check(search);
        }

        // A ticket that left the queue: a match hands over the session it seats the player in, read before anyone hears of it.
        private async Task FinishAsync(Search search, TicketRecord ticket)
        {
            search.Ending = true;
            StopChecking(search);
            FlockMatchmakingResult result = ticket.Status == TicketRecord.Matched
                ? new FlockMatchmakingResult(FlockMatchmakingOutcome.Matched, await MatchedSessionOrNoneAsync(ticket), ticket.Match?.PlayerIds)
                : new FlockMatchmakingResult(OutcomeOf(ticket), null, null);
            if (_search != search)
                return;
            _search = null;
            if (search.Party != null)
                SettlePartyTicket(search);
            // The party is told first: a game's await can resume inside the result, and a search it starts there is told after this one's end.
            if (search.Party != null && !search.Party.HasEnded)
                search.Party.RaiseSearchEnded(result);
            search.Finished.TrySetResult(result);
        }

        private async Task<FlockMultiplayerSession> MatchedSessionOrNoneAsync(TicketRecord ticket)
        {
            if (ticket.Match == null)
            {
                _client.Logger.LogWarning("The server's answer named the search matched but carried no match, so its session is not known here. GetMySessionAsync finds it.");
                return null;
            }
            string sessionId = ticket.Match.ConnectionInfo?.SessionId;
            if (string.IsNullOrEmpty(sessionId))
            {
                _client.Logger.LogWarning("The match made no session: the game's multiplayer settings in the Flock dashboard create none on a match. The result names the matched players.");
                return null;
            }
            try
            {
                return await _sessions.GetAsync(sessionId, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // The sign-in ended while the session was on its way: the search ends as cancelled on the next frame.
                return null;
            }
            catch (FlockException failure)
            {
                _client.Logger.LogWarning($"The match's session could not be read: {failure.Message}. GetMySessionAsync finds it.");
                return null;
            }
        }

        private void SettlePartyTicket(Search search)
        {
            if (search.Party.Id == _partyWatched && search.SignInNumber == _partyWatchedSignInNumber && search.TicketId == _partyTicketSeen)
                _partyTicketSettled = true;
        }

        private static string OutcomeOf(TicketRecord ticket)
        {
            if (ticket.Status == TicketRecord.Expired)
                return FlockMatchmakingOutcome.Expired;
            if (ticket.Status == TicketRecord.Cancelled)
                return ticket.CancelReason == PartyChangedReason ? FlockMatchmakingOutcome.PartyChanged : FlockMatchmakingOutcome.Cancelled;
            // A status the server added: the search ended as the server names it.
            return ticket.Status;
        }

        private static async Task<FlockMatchmakingResult> ResultOrNoneAsync(Task<FlockMatchmakingResult> finished)
        {
            try
            {
                return await finished;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private async Task LeaveQuietlyAsync(FlockMultiplayerSession session)
        {
            try
            {
                await session.LeaveAsync(CancellationToken.None);
            }
            catch (Exception failure) when (failure is FlockException || failure is OperationCanceledException)
            {
                _client.Logger.LogWarning($"The session matched while the search was being cancelled could not be left: {failure.Message}. The server lets the seat go when it stops hearing from it.");
            }
        }

        private int RequireSignedIn()
        {
            if (!_client.IsAuthenticated)
                throw new FlockAuthException("No player is signed in") { Hint = FlockErrorHints.SignInFirst };
            return CurrentSignInNumber;
        }

        private bool IsStarting => _starting != null && _startingSignInNumber == CurrentSignInNumber;

        private void RequireNoSearch()
        {
            if (IsStarting || _search != null)
                throw new FlockValidationException("A search for a match is already running here: this player's own, or the party's that this game follows")
                {
                    Hint = "Wait for its result (the party's through its FindMatchAsync or SearchEnded), or cancel it through the token given to FindMatchAsync."
                };
        }

        // The sign-in a call was asked under ended, or Flock shut down, while its answer was on its way.
        private void RequireStillCurrent(int signInNumber)
        {
            if (_stopped || signInNumber != CurrentSignInNumber)
                throw new OperationCanceledException("The player signed out or changed, or Flock shut down, while the search was starting");
        }

        /// <summary>One reading of the player's ticket, numbered when it was sent; a null ticket means the player never searched.</summary>
        internal sealed class TicketReading
        {
            internal TicketReading(int number, TicketRecord ticket)
            {
                Number = number;
                Ticket = ticket;
            }

            internal int Number { get; }
            internal TicketRecord Ticket { get; }
        }

        private sealed class Search
        {
            internal Search(int signInNumber, FlockParty party)
            {
                SignInNumber = signInNumber;
                Party = party;
            }

            internal int SignInNumber { get; }
            // The party whose search this is, or null for a search alone.
            internal FlockParty Party { get; }
            // Null while a member's game waits for the leader to start.
            internal string TicketId;
            internal FlockRepeatingCall Check;
            internal readonly TaskCompletionSource<FlockMatchmakingResult> Finished = new TaskCompletionSource<FlockMatchmakingResult>();
            internal bool HasCaller;
            // Known to be waiting in the server's queue, so there is something to cancel.
            internal bool IsQueued => TicketId != null && !Ending && !CancelledByThisGame;
            // The ticket left the queue and the result is being worked out; no other reading counts.
            internal bool Ending;
            // The game gave up on it, and its cancel settles the search.
            internal bool CancelledByThisGame;
        }
    }
}
