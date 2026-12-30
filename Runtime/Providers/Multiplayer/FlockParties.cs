using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Flock.Exceptions;

namespace Flock.Providers
{
    /// <summary>The one owner of the player's party: at most one held per sign-in, changed only by the newest reading; runs on the main thread.</summary>
    internal sealed class FlockParties
    {
        internal const string RefreshCallName = "Party refresh";
        // A read overtaken this many times in a row means the party is changing faster than it can be read.
        private const int MostReadsWhileThePartyChanges = 5;

        private readonly FlockClient _client;
        private readonly FlockPartyRequests _requests;
        private readonly FlockRepeatingCalls _repeatingCalls;
        private readonly FlockMatchmaking _matchmaking;
        private readonly FlockMultiplayerSessions _sessions;
        private readonly TimeSpan _refreshInterval;
        private FlockParty _held;
        private FlockRepeatingCall _refresh;
        private int _readsSent;
        // Reads numbered at or below this change nothing when they land.
        private int _readsSettledThrough;
        // A leave or disband on its way, and the party it is for: a reading that finds the player out of that party is its doing, not a removal.
        private FlockPartyEndReason _endingByThisGame;
        private string _endingPartyId;
        private readonly FlockSeatingCalls<PartyRecord, FlockParty> _seatingCalls;
        // Flock shut down or was reset: an answer still on its way holds nothing.
        private bool _stopped;

        internal FlockParties(FlockClient client, FlockRepeatingCalls repeatingCalls, FlockMatchmaking matchmaking, FlockMultiplayerSessions sessions, TimeSpan refreshInterval)
        {
            _client = client;
            _requests = new FlockPartyRequests(client);
            _repeatingCalls = repeatingCalls;
            _matchmaking = matchmaking;
            _sessions = sessions;
            _refreshInterval = refreshInterval;
            _seatingCalls = new FlockSeatingCalls<PartyRecord, FlockParty>(client);
        }

        internal int CurrentSignInNumber => _client.SignInNumber;
        internal FlockParty Held => _held;
        internal TimeSpan RefreshInterval => _refreshInterval;

        internal async Task<FlockParty> CreateAsync(int? maxSize, IReadOnlyDictionary<string, object> settings, CancellationToken cancellationToken)
        {
            int signInNumber = RequireSignedIn(out string playerId);
            return await TakeAPlaceAsync(signInNumber, call => _requests.CreateAsync(signInNumber, maxSize, settings, call.GotNoAnswer, CancellationToken.None),
                created => TakeCreatedAsync(created, signInNumber, playerId, cancellationToken),
                mine => mine.LeaderPlayerId == playerId && mine.Members?.Count == 1, cancellationToken);
        }

        private async Task<FlockParty> TakeCreatedAsync(PartyRecord created, int signInNumber, string playerId, CancellationToken cancellationToken)
        {
            RequireStillCurrent(signInNumber);
            // A new party is newer than every reading on its way; its only member is the player who made it, its leader.
            SettleReadsSentSoFar(signInNumber);
            // A reading may have brought the new party first; the one held knows more than this answer.
            if (_held != null && _held.SignInNumber == signInNumber && _held.Id == created.Id)
                return _held;
            return await Watched(Hold(signInNumber, playerId, created, new[] { created.LeaderPlayerId }), cancellationToken);
        }

        internal async Task<FlockParty> JoinAsync(string inviteCode, CancellationToken cancellationToken)
        {
            _requests.RequireGiven(inviteCode, "Invite Code");
            int signInNumber = RequireSignedIn(out string playerId);
            return await TakeAPlaceAsync(signInNumber, call => _requests.JoinAsync(signInNumber, inviteCode, call.GotNoAnswer, CancellationToken.None),
                joined => TakeJoinedAsync(joined, signInNumber, playerId, cancellationToken),
                mine => string.Equals(mine.InviteCode, inviteCode.Trim(), StringComparison.OrdinalIgnoreCase), cancellationToken);
        }

        // The join answer carries no members, so the party is read before it is handed over.
        private async Task<FlockParty> TakeJoinedAsync(PartyRecord joined, int signInNumber, string playerId, CancellationToken cancellationToken)
        {
            SettleReadsSentSoFar(signInNumber);
            PartyRead read = await ReadUntilNewestAsync(signInNumber, joined.Id, cancellationToken);
            RequireStillCurrent(signInNumber);
            return await Watched(Apply(read, playerId), cancellationToken);
        }

        // couldHaveBrought says whether a party the player is found in after a lost answer can be this call's.
        private Task<FlockParty> TakeAPlaceAsync(int signInNumber, Func<FlockSeatingCalls<PartyRecord, FlockParty>.Call, Task<PartyRecord>> send, Func<PartyRecord, Task<FlockParty>> take,
            Func<PartyDetailRecord, bool> couldHaveBrought, CancellationToken cancellationToken)
        {
            return _seatingCalls.SendAsync(
                call =>
                {
                    RequireStillCurrent(signInNumber);
                    // One being left is on its way out.
                    call.HeldBefore = _held?.Id == _endingPartyId ? null : _held?.Id;
                    return send(call);
                },
                (party, _) => take(party),
                (call, party) => GiveUpAsync(call, signInNumber, party?.Id, couldHaveBrought),
                cancellationToken);
        }

        // Left, so the server does not refuse the player's next party; with no id, the answer was lost and the server says which party it was.
        private async Task GiveUpAsync(FlockSeatingCalls<PartyRecord, FlockParty>.Call call, int signInNumber, string partyId, Func<PartyDetailRecord, bool> couldHaveBrought)
        {
            if (!IsStillCurrent(signInNumber))
                return;
            if (partyId == null)
            {
                PartyDetailRecord mine = await _requests.ReadMineAsync(signInNumber, CancellationToken.None);
                if (mine == null || !couldHaveBrought(mine) || !IsStillCurrent(signInNumber))
                    return;
                partyId = mine.Id;
            }
            if (_held?.Id == partyId && _seatingCalls.IsKept(call, _held, partyId))
                return;
            try
            {
                await _requests.LeaveAsync(signInNumber, partyId, CancellationToken.None);
            }
            catch (FlockException alreadyOut) when (IsOutOfTheParty(alreadyOut))
            {
                // Out of it already, as after a retry whose first answer was lost.
            }
            // The next player may be in the same party.
            if (!IsStillCurrent(signInNumber))
                return;
            SettleReadsSentSoFar(signInNumber);
            // A reading sent before may have brought it while it was being left.
            if (_held?.Id == partyId)
                End(_held, FlockPartyEndReason.Left);
        }

        /// <summary>The player's party, read now, or null when the player is in none.</summary>
        internal async Task<FlockParty> GetMineAsync(CancellationToken cancellationToken)
        {
            int signInNumber = RequireSignedIn(out string playerId);
            await _seatingCalls.UndoneAsync(cancellationToken);
            RequireStillCurrent(signInNumber);
            PartyRead read = await ReadUntilNewestAsync(signInNumber, null, cancellationToken);
            RequireStillCurrent(signInNumber);
            return await Watched(Apply(read, playerId), cancellationToken);
        }

        // The party's searches are watched from the moment the game holds it: a match made before its first refresh is not taken for an old one.
        private async Task<FlockParty> Watched(FlockParty party, CancellationToken cancellationToken)
        {
            await _matchmaking.StartWatchingAsync(party, cancellationToken);
            return party;
        }

        internal async Task LeaveAsync(FlockParty party, CancellationToken cancellationToken)
        {
            RequireRunning(party);
            MarkEndingByThisGame(party, FlockPartyEndReason.Left);
            int takenBefore = _seatingCalls.Taken;
            try
            {
                try
                {
                    await _requests.LeaveAsync(party.SignInNumber, party.Id, cancellationToken);
                }
                catch (FlockException alreadyOut) when (IsOutOfTheParty(alreadyOut))
                {
                    // Out of the party already, which is what leaving asks for; a retried leave whose first answer was lost lands here too.
                }
                // Joined again meanwhile: which of the two the server handled last is the server's to say.
                if (_held == party && _seatingCalls.Taken != takenBefore && IsStillCurrent(party.SignInNumber))
                {
                    await ReadAfterJoiningAgainAsync(party, cancellationToken);
                    return;
                }
            }
            finally
            {
                ForgetEndingOf(party.Id);
            }
            SettleReadsSentSoFar(party.SignInNumber);
            End(party, FlockPartyEndReason.Left);
        }

        private async Task ReadAfterJoiningAgainAsync(FlockParty party, CancellationToken cancellationToken)
        {
            try
            {
                Apply(await ReadUntilNewestAsync(party.SignInNumber, null, cancellationToken), null);
            }
            catch (OperationCanceledException)
            {
                // The leave went through; the next refresh says whether the player is in the party.
            }
            catch (FlockException failure)
            {
                _client.Logger.LogDebug($"The party was joined again while it was being left, but reading it afterwards failed: {failure.Message}. The next refresh brings it.");
            }
        }

        internal async Task KickAsync(FlockParty party, string playerId, CancellationToken cancellationToken)
        {
            _requests.RequireGiven(playerId, "Player ID");
            await ChangeAsync(party, () => _requests.KickAsync(party.SignInNumber, party.Id, playerId, cancellationToken), cancellationToken);
        }

        internal async Task MakeLeaderAsync(FlockParty party, string playerId, CancellationToken cancellationToken)
        {
            _requests.RequireGiven(playerId, "Player ID");
            await ChangeAsync(party, () => _requests.TransferAsync(party.SignInNumber, party.Id, playerId, cancellationToken), cancellationToken);
        }

        internal async Task UpdateAsync(FlockParty party, int? maxSize, IReadOnlyDictionary<string, object> settings, CancellationToken cancellationToken)
        {
            if (maxSize == null && settings == null)
                throw new FlockValidationException("Nothing to update: no size or settings was given") { Hint = "Give the party a size, settings or both." };
            // A copy: the call may wait its turn, and the game may change its own meanwhile.
            Dictionary<string, object> asGiven = settings == null ? null : new Dictionary<string, object>(settings);
            await party.UpdateTurn.RunAsync(() => ChangeAsync(party, () => _requests.UpdateAsync(party.SignInNumber, party.Id, maxSize, asGiven, cancellationToken), cancellationToken), cancellationToken);
        }

        internal async Task DisbandAsync(FlockParty party, CancellationToken cancellationToken)
        {
            RequireRunning(party);
            MarkEndingByThisGame(party, FlockPartyEndReason.Disbanded);
            try
            {
                await SendChangeAsync(party, () => _requests.DisbandAsync(party.SignInNumber, party.Id, cancellationToken));
            }
            finally
            {
                ForgetEndingOf(party.Id);
            }
            End(party, FlockPartyEndReason.Disbanded);
        }

        private void MarkEndingByThisGame(FlockParty party, FlockPartyEndReason reason)
        {
            _endingByThisGame = reason;
            _endingPartyId = party.Id;
        }

        // Only a party's own answer forgets its mark, so an earlier call answered late leaves a newer one in place.
        private void ForgetEndingOf(string partyId)
        {
            if (_endingPartyId != partyId)
                return;
            _endingByThisGame = FlockPartyEndReason.None;
            _endingPartyId = null;
        }

        // Why a party the player is found out of ended: this game's own leave or disband of that party, else a removal.
        private FlockPartyEndReason EndingOf(FlockParty party)
            => _endingPartyId == party.Id ? _endingByThisGame : FlockPartyEndReason.Removed;

        internal Task<FlockMatchmakingResult> FindMatchAsync(FlockParty party, string queueName, FlockMatchmakingOptions options, CancellationToken cancellationToken)
            => _matchmaking.FindForPartyAsync(party, queueName, options, cancellationToken);

        // The leader hosts, and the server seats every member; their games hear of it from the party's refresh.
        internal async Task<FlockMultiplayerSession> HostSessionAsync(FlockParty party, FlockMultiplayerSessionSettings settings, CancellationToken cancellationToken)
        {
            SessionSettingsBody body = settings.ForHosting(party.Id);
            RequireRunning(party);
            FlockMultiplayerSession session = null;
            await SendChangeAsync(party, async () => session = await _sessions.HostAsync(body, cancellationToken));
            // Another session may have been joined meanwhile, which the call is then answered with.
            if (!party.HasEnded && !session.HasEnded && session.IsHost)
                party.RaiseSessionHosted(session);
            return session;
        }

        internal bool IsSearching(FlockParty party) => _matchmaking.IsSearching(party);

        /// <summary>Ends the party of a sign-in that has ended; run once a frame.</summary>
        internal void EndIfSignInEnded()
        {
            if (_held != null && _held.SignInNumber != CurrentSignInNumber)
                End(_held, FlockPartyEndReason.SignedOut);
        }

        /// <summary>Flock is shutting down: the party ends without a word to the game, which hears Flock's own shutdown.</summary>
        internal void StopForShutdown()
        {
            _stopped = true;
            if (_held != null)
                End(_held, FlockPartyEndReason.SignedOut, raise: false);
            StopRefreshing();
        }

        // A change keeps the party: once the server has it, the party is read again, so its events come from the same place
        // whether this game or another player changed it.
        private async Task ChangeAsync(FlockParty party, Func<Task> send, CancellationToken cancellationToken)
        {
            RequireRunning(party);
            await SendChangeAsync(party, send);
            try
            {
                Apply(await ReadNumberedAsync(party.SignInNumber, null, cancellationToken), null);
            }
            catch (OperationCanceledException)
            {
                // The change went through; the next refresh brings the party.
            }
            catch (FlockException failure)
            {
                _client.Logger.LogWarning($"The party changed, but reading it afterwards failed: {failure.Message}. The next refresh brings it.");
            }
        }

        // A party the server no longer has for this player is over here too, whichever call found out.
        private async Task SendChangeAsync(FlockParty party, Func<Task> send)
        {
            try
            {
                await send();
            }
            catch (FlockException gone) when (gone.ErrorCode == FlockErrorCode.PartyNotFound)
            {
                // Readings sent before this refusal are older than it, and would hold the party again.
                SettleReadsSentSoFar(party.SignInNumber);
                End(party, EndingOf(party));
                throw;
            }
            SettleReadsSentSoFar(party.SignInNumber);
        }

        // A reading taken over by a newer one, or by a change finishing, is read again so the caller gets the server's latest.
        private async Task<PartyRead> ReadUntilNewestAsync(int signInNumber, string partyId, CancellationToken cancellationToken)
        {
            for (int attempt = 1; ; attempt++)
            {
                PartyRead read = await ReadNumberedAsync(signInNumber, partyId, cancellationToken);
                if (read.Number > _readsSettledThrough)
                    return read;
                if (attempt == MostReadsWhileThePartyChanges)
                    throw new FlockException("The party kept changing while it was being read") { Hint = "Read it again in a moment: it changes while players join and leave and while leadership moves." };
            }
        }

        // Numbered as it is sent: the number, not the order answers arrive in, says which reading is newer.
        private async Task<PartyRead> ReadNumberedAsync(int signInNumber, string partyId, CancellationToken cancellationToken)
        {
            int number = ++_readsSent;
            PartyDetailRecord party = partyId == null
                ? await _requests.ReadMineAsync(signInNumber, cancellationToken)
                : await _requests.ReadAsync(signInNumber, partyId, cancellationToken);
            return new PartyRead(number, signInNumber, party);
        }

        /// <summary>Takes a reading and raises what it changed; holds the party when a call asked for it (<paramref name="playerId"/> given), else returns the held one or null.</summary>
        private FlockParty Apply(PartyRead read, string playerId)
        {
            FlockParty party = Take(read, playerId, out FlockParty.ReadingChanges changes);
            party?.RaiseChanges(changes);
            return party;
        }

        /// <summary>The one place a reading changes the party; what it changed is raised by the caller, once the SDK's own state follows it.</summary>
        private FlockParty Take(PartyRead read, string playerId, out FlockParty.ReadingChanges changes)
        {
            changes = default;
            // A party from a sign-in that ended is over first; that sign-in's late readings are older than any newer one.
            EndIfSignInEnded();
            if (read.Number <= _readsSettledThrough)
                return _held;
            _readsSettledThrough = read.Number;

            PartyDetailRecord party = read.Party;
            if (_held != null && party != null && _held.Id == party.Id)
            {
                changes = _held.TakeNewerReading(party, MemberIds(party));
                if (playerId != null)
                    KeepRefreshing();
                return _held;
            }
            // In no party now, or in another one than the one held.
            if (_held != null)
                End(_held, EndingOf(_held));
            if (party == null || playerId == null)
                return null;
            return Hold(read.SignInNumber, playerId, party, MemberIds(party));
        }

        // Anything held here is another party, which this one replaces: a reading of the held party is taken by Take.
        private FlockParty Hold(int signInNumber, string playerId, PartyRecord party, IReadOnlyList<string> memberIds)
        {
            EndIfSignInEnded();
            // A party replaced while this game's leave of it is on its way was left, not removed.
            if (_held != null)
                End(_held, EndingOf(_held));
            _held = new FlockParty(this, signInNumber, playerId, party, memberIds);
            KeepRefreshing();
            return _held;
        }

        // A finished write is newer than every read sent before it; one answered for a sign-in that ended settles nothing.
        private void SettleReadsSentSoFar(int signInNumber)
        {
            if (signInNumber == CurrentSignInNumber)
                _readsSettledThrough = _readsSent;
        }

        // Settles everything before raising Ended, so a handler that calls back in finds the party over.
        private void End(FlockParty party, FlockPartyEndReason reason, bool raise = true)
        {
            if (party.EndReasonSet != FlockPartyEndReason.None)
                return;
            // A party whose sign-in ended reads as signed out from then on, whatever answer lands after.
            if (party.SignInNumber != CurrentSignInNumber)
                reason = FlockPartyEndReason.SignedOut;
            if (_held == party)
            {
                _held = null;
                StopRefreshing();
            }
            party.End(reason, raise);
        }

        // Also restarts a refresh that a failure stopped, whenever the game asks for its party again.
        private void KeepRefreshing()
        {
            if (_refreshInterval <= TimeSpan.Zero || _held == null)
                return;
            if (_refresh != null && _refresh.IsRunning)
                return;
            int signInNumber = _held.SignInNumber;
            _refresh = _repeatingCalls.Start(
                RefreshCallName,
                _refreshInterval,
                cancellationToken => RefreshAsync(signInNumber, cancellationToken),
                TakeRefresh,
                failure => _client.Logger.LogWarning($"The party is no longer refreshed: {failure.Message}. GetMyPartyAsync starts it again."));
            _refresh.Hears = update => update == null || update.IsAbout(LiveUpdateRecord.PartyChanges) || update.Type == LiveUpdateRecord.SessionSeated
                || (update.IsAbout(LiveUpdateRecord.TicketChanges) && !_matchmaking.IsChecking(update.TicketId));
        }

        // A refresh also reads the player's own matchmaking ticket and their own session, which a leader who holds one skips: how a member's game learns of
        // the leader's search and of a session the leader hosted for the party.
        private async Task<PartyRefresh> RefreshAsync(int signInNumber, CancellationToken cancellationToken)
        {
            PartyRead party = await ReadNumberedAsync(signInNumber, null, cancellationToken);
            FlockMatchmaking.TicketReading ticket = await _matchmaking.ReadForPartyAsync(signInNumber, cancellationToken);
            FlockMultiplayerSessions.SessionReading session = _held != null && (!_held.IsLeader || _sessions.Held == null) ? await _sessions.ReadForPartyAsync(signInNumber, cancellationToken) : null;
            return new PartyRefresh(party, ticket, session);
        }

        // The refresh's ticket is taken before the party's own events, so a handler of either finds both readings in place.
        private void TakeRefresh(PartyRefresh refresh)
        {
            FlockParty party = Take(refresh.Party, null, out FlockParty.ReadingChanges changes);
            if (party == null)
                return;
            _matchmaking.TakePartyReading(party, refresh.Ticket);
            FlockMultiplayerSession hosted = _sessions.TakePartyReading(party, refresh.Session);
            if (!party.HasEnded)
                party.RaiseChanges(changes);
            if (hosted != null && !party.HasEnded && !hosted.HasEnded)
                party.RaiseSessionHosted(hosted);
        }

        private void StopRefreshing()
        {
            _refresh?.Stop();
            _refresh = null;
        }

        private int RequireSignedIn(out string playerId)
        {
            if (!_client.IsAuthenticated)
                throw new FlockAuthException("No player is signed in") { Hint = FlockErrorHints.SignInFirst };
            playerId = _client.CurrentPlayerId;
            return CurrentSignInNumber;
        }

        private static bool IsOutOfTheParty(FlockException failure)
            => failure.ErrorCode == FlockErrorCode.PartyNotAMember || failure.ErrorCode == FlockErrorCode.PartyNotFound;

        private bool IsStillCurrent(int signInNumber) => !_stopped && signInNumber == CurrentSignInNumber;

        // The sign-in a call was asked under ended, or Flock shut down, while its answer was on its way.
        private void RequireStillCurrent(int signInNumber)
        {
            if (!IsStillCurrent(signInNumber))
                throw new OperationCanceledException("The player signed out or changed, or Flock shut down, while the party was on its way");
        }

        private static void RequireRunning(FlockParty party)
        {
            if (party.HasEnded)
                throw new FlockValidationException($"This party has ended ({party.EndReason})") { Hint = FlockErrorHints.FindAnotherParty };
        }

        private static IReadOnlyList<string> MemberIds(PartyDetailRecord party)
        {
            List<string> ids = new List<string>(party.Members?.Count ?? 0);
            if (party.Members != null)
            {
                foreach (PartyMemberRecord member in party.Members)
                    ids.Add(member.PlayerId);
            }
            return ids;
        }

        /// <summary>One reading of the player's party, numbered when it was sent; a null party means the player is in none.</summary>
        internal sealed class PartyRead
        {
            internal PartyRead(int number, int signInNumber, PartyDetailRecord party)
            {
                Number = number;
                SignInNumber = signInNumber;
                Party = party;
            }

            internal int Number { get; }
            internal int SignInNumber { get; }
            internal PartyDetailRecord Party { get; }
        }

        private sealed class PartyRefresh
        {
            internal PartyRefresh(PartyRead party, FlockMatchmaking.TicketReading ticket, FlockMultiplayerSessions.SessionReading session)
            {
                Party = party;
                Ticket = ticket;
                Session = session;
            }

            internal PartyRead Party { get; }
            internal FlockMatchmaking.TicketReading Ticket { get; }
            internal FlockMultiplayerSessions.SessionReading Session { get; }
        }
    }
}
