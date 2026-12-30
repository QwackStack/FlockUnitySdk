using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Flock.Exceptions;
using Flock.Http;
using Flock.Models;
using UnityEngine;

namespace Flock.Providers
{
    /// <summary>The entry point for multiplayer; make its calls from the main thread.</summary>
    public class FlockMultiplayerProvider : FlockProviderBase
    {
        private readonly FlockRepeatingCalls _repeatingCalls;
        private readonly FlockMatchmakingQueueNames _queueNames;
        private readonly FlockParties _parties;
        private readonly FlockMultiplayerSessions _sessions;
        private readonly FlockMatchmaking _matchmaking;
        private readonly FlockLiveUpdates _liveUpdates;
        private FlockBehaviour _frames;

        public FlockMultiplayerProvider(FlockClient client) : base(client)
        {
            _repeatingCalls = client.RepeatingCalls;
            _queueNames = new FlockMatchmakingQueueNames(ReadQueuesAsync, client.Logger);
            _sessions = new FlockMultiplayerSessions(client, _repeatingCalls);
            _matchmaking = new FlockMatchmaking(client, _repeatingCalls, _sessions, FindQueueIdAsync, _queueNames.ForgetQueue);
            _parties = new FlockParties(client, _repeatingCalls, _matchmaking, _sessions, client.InitConfig.PartyRefreshInterval);
            _liveUpdates = new FlockLiveUpdates(client, _repeatingCalls, client.InitConfig.HttpTimeout, WaitForUpdatesAsync);
        }

        internal FlockParties Parties => _parties;
        internal FlockMultiplayerSessions Sessions => _sessions;
        internal FlockMatchmaking Matchmaking => _matchmaking;

        /// <summary>Makes a party with the signed-in player as its leader and only member. Leave <paramref name="maxSize"/> null for the server's default (4); a player can be in one party at a time.</summary>
        /// <param name="maxSize">From 2 to 64 players.</param>
        /// <param name="settings">The game's own data on the party, such as a mode; the players in it read it.</param>
        public Task<FlockParty> CreatePartyAsync(int? maxSize = null, IReadOnlyDictionary<string, object> settings = null, CancellationToken cancellationToken = default)
            => _parties.CreateAsync(maxSize, settings, cancellationToken);

        /// <summary>Joins the party with this invite code; letter case does not matter. Joining the party the player is already in returns it.</summary>
        public Task<FlockParty> JoinPartyAsync(string inviteCode, CancellationToken cancellationToken = default)
            => _parties.JoinAsync(inviteCode, cancellationToken);

        /// <summary>The signed-in player's party, read now, or null when the player is in none. A party lasts until the player leaves it, across launches, so call this after signing in. Returns the same object each time while it lasts.</summary>
        public Task<FlockParty> GetMyPartyAsync(CancellationToken cancellationToken = default)
            => _parties.GetMineAsync(cancellationToken);

        /// <summary>Hosts a session: the signed-in player is its host and only player, and others join with its join code. Leave <paramref name="maxPlayers"/> null for the game's default (8). A player holds one seat at a time, so a session held until now ends.</summary>
        /// <param name="maxPlayers">From 2 to 16 players.</param>
        /// <param name="data">The game's own data on the session, such as a map; set once, read by every player.</param>
        /// <param name="sameVersionOnly">True (the default) refuses players whose game sends another Game Version with <c>MultiplayerVersionMismatch</c>; false lets any build join.</param>
        public Task<FlockMultiplayerSession> HostSessionAsync(int? maxPlayers = null, IReadOnlyDictionary<string, object> data = null, bool sameVersionOnly = true, CancellationToken cancellationToken = default)
            => _sessions.HostAsync(new SessionSettingsBody { MaxPlayers = maxPlayers, Data = data, SameVersionOnly = sameVersionOnly ? (bool?)null : false }, cancellationToken);

        /// <summary>Hosts a session set up as <paramref name="settings"/> says: public or private, open to new players or closed, its labels, seats and data. What it leaves null takes the server's default, a private session others join with its join code. A player holds one seat at a time, so a session held until now ends.</summary>
        public Task<FlockMultiplayerSession> HostSessionAsync(FlockMultiplayerSessionSettings settings, CancellationToken cancellationToken = default)
            => _sessions.HostAsync(settings.ForHosting(), cancellationToken);

        /// <summary>Seats the player in the fullest public session open to new players that carries the <c>Mode</c> and <c>Map</c> of <paramref name="settings"/> and that this build may join; with none, hosts a public one set up as <paramref name="settings"/> says (<see cref="FlockMultiplayerSession.IsHost"/> says which). For one player: a party hosts with <see cref="FlockParty.HostSessionAsync"/>.</summary>
        public Task<FlockMultiplayerSession> QuickJoinAsync(FlockMultiplayerSessionSettings settings = default, CancellationToken cancellationToken = default)
            => _sessions.QuickJoinAsync(settings.ForQuickJoin(), cancellationToken);

        /// <summary>The public sessions the player could join now, newest first: open to new players, with a free seat, on a Game Version this build may join, and carrying <paramref name="mode"/> and <paramref name="map"/> when given (letter case included). A player may list sessions 30 times a minute unless the server is set otherwise, so refresh the list when the player asks, not every frame.</summary>
        /// <param name="page">Counted from 1.</param>
        /// <param name="limit">From 1 to 50 sessions a page.</param>
        public Task<FlockMultiplayerSessionListPage> BrowseSessionsAsync(string mode = null, string map = null, int page = 1, int limit = 20, CancellationToken cancellationToken = default)
            => _sessions.BrowseAsync(mode, map, page, limit, cancellationToken);

        /// <summary>Takes a seat in a public session by the id <see cref="BrowseSessionsAsync"/> listed, or comes back to a private one the player held a seat in and lost. Joining the session the player is seated in returns it; a session held until now ends.</summary>
        public Task<FlockMultiplayerSession> JoinSessionByIdAsync(string sessionId, CancellationToken cancellationToken = default)
            => _sessions.JoinByIdAsync(sessionId, cancellationToken);

        /// <summary>The session the player is seated in, found without its id (after a restart, or a session a party leader made), or null when seated nowhere. Returns the same object while the session lasts.</summary>
        public Task<FlockMultiplayerSession> GetMySessionAsync(CancellationToken cancellationToken = default)
            => _sessions.GetMineAsync(cancellationToken);

        /// <summary>Takes a seat in the session with this join code; letter case does not matter. Joining the session the player is seated in returns it; a session held until now ends. A session kept to its host's Game Version refuses another build with <c>MultiplayerVersionMismatch</c>.</summary>
        public Task<FlockMultiplayerSession> JoinSessionAsync(string joinCode, CancellationToken cancellationToken = default)
            => _sessions.JoinAsync(joinCode, cancellationToken);

        /// <summary>A session the player holds or once held a seat in, read now. One the player is no longer seated in comes back ended: <c>kicked</c> or <c>dropped</c> when that is how the player's seat went, then the session's own reason once the session is over (a host who left last reads <c>host_left</c>), otherwise <c>left</c>. Any other is refused with <c>MultiplayerSessionNotFound</c>.</summary>
        public Task<FlockMultiplayerSession> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default)
            => _sessions.GetAsync(sessionId, cancellationToken);

        /// <summary>Searches for a match alone in the queue named exactly <paramref name="queueName"/> (letter case included), and hands back the session the match seats the player in, held like any other. A search the server ends without a match (nobody found within 5 minutes, or another game of this player stopping it) comes back as its outcome, not an error. Cancelling the token cancels the search on the server; a match that landed meanwhile gives its seat up. A cancel that failed while the search still runs throws a <see cref="Flock.Exceptions.FlockException"/> instead. A search of the player's own left from an earlier launch is cancelled first. To search as a party, use <see cref="FlockParty.FindMatchAsync"/>.</summary>
        public Task<FlockMatchmakingResult> FindMatchAsync(string queueName, FlockMatchmakingOptions options = null, CancellationToken cancellationToken = default)
            => _matchmaking.FindAloneAsync(queueName, options, cancellationToken);

        /// <summary>The game's matchmaking queues, oldest first, read now: to offer them to the player, or to check a name before searching.</summary>
        public async Task<IReadOnlyList<FlockMatchmakingQueue>> GetMatchmakingQueuesAsync(CancellationToken cancellationToken = default)
        {
            List<MatchmakingQueue> queues = await ReadQueuesAsync(cancellationToken);
            return queues.ConvertAll(queue => new FlockMatchmakingQueue(queue)).AsReadOnly();
        }

        /// <summary>The id of the matchmaking queue named exactly <paramref name="queueName"/>, found without starting a search.</summary>
        internal Task<string> FindQueueIdAsync(string queueName, CancellationToken cancellationToken)
        {
            RequireNotEmpty(queueName, "Queue Name");
            return _queueNames.FindIdAsync(queueName, cancellationToken);
        }

        // Its sessions' checks run on the game's frames, before the client sends the repeating calls due. Called once from FlockClient init.
        internal void StartFrameUpdates()
        {
            if (_frames != null || !Application.isPlaying)
                return;
            FlockBehaviour behaviour = FlockBehaviour.Instance;
            if (behaviour == null)
                return;

            _frames = behaviour;
            _frames.OnTick += HandleFrame;
            _frames.OnQuit += HandleQuit;
        }

        /// <summary>Stops multiplayer's own work and lets go of the game's frames; runs when Flock shuts down, before the client stops every repeating call.</summary>
        internal void StopForShutdown()
        {
            if (_frames != null)
            {
                _frames.OnTick -= HandleFrame;
                _frames.OnQuit -= HandleQuit;
                _frames = null;
            }
            _liveUpdates.Stop();
            _parties.StopForShutdown();
            _matchmaking.StopForShutdown();
            _sessions.StopForShutdown();
        }

        private void HandleFrame()
        {
            _parties.EndIfSignInEnded();
            _matchmaking.EndIfSignInEnded();
            _sessions.EndIfSignInEnded();
            _sessions.TellIfTheRelayWasLost();
            _sessions.KeepReadingForRelayedPlayers();
            _liveUpdates.KeepListening();
        }

        // The client stops the repeating calls on quitting; a search is cancelled and a seat left here.
        private void HandleQuit()
        {
            // The seat first: its request travels while the cancel is waited for.
            _sessions.LeaveForQuit();
            _matchmaking.CancelForQuit();
        }

        // One read lists the oldest 200, which is every queue of nearly every game; past that the rest is read a page at a time.
        private async Task<List<MatchmakingQueue>> ReadQueuesAsync(CancellationToken cancellationToken)
        {
            List<MatchmakingQueue> queues = new List<MatchmakingQueue>(await ReadOldestQueuesAsync(cancellationToken));
            for (int page = 2; queues.Count == (page - 1) * FlockMatchmakingQueueNames.MostQueuesListed; page++)
                queues.AddRange(await ReadQueuePageAsync(page, cancellationToken));
            queues.RemoveAll(queue => queue == null);
            return queues;
        }

        // Never sent again by itself: a call that ends without news is normal, and the next one asks from the same place.
        private Task<LiveUpdatesRecord> WaitForUpdatesAsync(int signInNumber, string cursor, int waitSeconds, CancellationToken cancellationToken)
        {
            string after = cursor == null ? "" : "&after=" + UnityEngine.Networking.UnityWebRequest.EscapeURL(cursor);
            return ExecuteAsync(async () =>
            {
                GenericResponse<LiveUpdatesRecord> response = await FlockHttpClient.GetAsync<GenericResponse<LiveUpdatesRecord>>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.LiveUpdates}?wait={waitSeconds}{after}", Client.GetBaseHeaders(), cancellationToken);
                if (string.IsNullOrEmpty(response?.Result?.Cursor))
                    throw new FlockNetworkException("The server's answer is missing what this call reads") { Hint = FlockErrorHints.NotFlocksAnswer };
                return response.Result;
            }, "Wait for live updates", cancellationToken, maxRetriesOverride: 0, actsForSignIn: signInNumber);
        }

        private Task<MatchmakingQueue[]> ReadQueuePageAsync(int page, CancellationToken cancellationToken)
        {
            return ExecuteAsync(async () =>
            {
                PaginatedResponse<MatchmakingQueue> response = await FlockHttpClient.GetAsync<PaginatedResponse<MatchmakingQueue>>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.MatchmakingQueuesPage}?page={page}&limit={FlockMatchmakingQueueNames.MostQueuesListed}",
                    Client.GetBaseHeaders(), cancellationToken);
                if (response?.Items == null)
                    throw new FlockNetworkException("The server's answer is missing what this call reads") { Hint = FlockErrorHints.NotFlocksAnswer };
                return response.Items;
            }, "Read matchmaking queues", cancellationToken);
        }

        private Task<List<MatchmakingQueue>> ReadOldestQueuesAsync(CancellationToken cancellationToken)
        {
            return ExecuteAsync(async () =>
            {
                GenericResponse<List<MatchmakingQueue>> response = await FlockHttpClient.GetAsync<GenericResponse<List<MatchmakingQueue>>>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.MatchmakingQueues}?limit={FlockMatchmakingQueueNames.MostQueuesListed}",
                    Client.GetBaseHeaders(), cancellationToken);
                ValidateResponse(response);
                return response.Result;
            }, "Read matchmaking queues", cancellationToken);
        }
    }
}
