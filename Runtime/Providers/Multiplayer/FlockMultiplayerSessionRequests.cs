using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Flock.Exceptions;
using Flock.Http;
using Flock.Models;

namespace Flock.Providers
{
    /// <summary>The multiplayer session routes on the wire, each sent as the sign-in it was asked for or not at all.</summary>
    internal sealed class FlockMultiplayerSessionRequests : FlockProviderBase
    {
        internal FlockMultiplayerSessionRequests(FlockClient client) : base(client)
        {
        }

        internal void RequireGiven(string value, string name) => RequireNotEmpty(value, name);

        // Kept out of a retry: a lost answer may mean the session was made, and a second try would make another.
        internal Task<SessionRecord> HostAsync(int signInNumber, SessionSettingsBody body, Action onNoAnswer, CancellationToken cancellationToken)
        {
            return ExecuteAsync(TellingOfNoAnswer(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.Sessions), body, Client.GetBaseHeaders(), cancellationToken)), onNoAnswer),
                "Host session", cancellationToken, idempotent: false, actsForSignIn: signInNumber);
        }

        // Joining a session the player is already seated in answers 200, so a retry is safe.
        internal Task<SessionRecord> JoinAsync(int signInNumber, string joinCode, Action onNoAnswer, CancellationToken cancellationToken)
        {
            JoinSessionBody body = new JoinSessionBody { JoinCode = joinCode };
            return ExecuteAsync(TellingOfNoAnswer(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionJoin), body, Client.GetBaseHeaders(), cancellationToken)), onNoAnswer),
                "Join session", cancellationToken, actsForSignIn: signInNumber);
        }

        // Joining it again answers 200, so a retry is safe.
        internal Task<SessionRecord> JoinByIdAsync(int signInNumber, string sessionId, Action onNoAnswer, CancellationToken cancellationToken)
        {
            return ExecuteAsync(TellingOfNoAnswer(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionJoinById(sessionId)), new object(), Client.GetBaseHeaders(), cancellationToken)), onNoAnswer),
                "Join session by id", cancellationToken, actsForSignIn: signInNumber);
        }

        // Kept out of a retry: a lost answer may mean the player is seated, and a second try could seat them in another session.
        internal Task<SessionRecord> QuickJoinAsync(int signInNumber, SessionSettingsBody body, Action onNoAnswer, CancellationToken cancellationToken)
        {
            return ExecuteAsync(TellingOfNoAnswer(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionQuickJoin), body, Client.GetBaseHeaders(), cancellationToken)), onNoAnswer),
                "Quick join", cancellationToken, idempotent: false, actsForSignIn: signInNumber);
        }

        internal Task<PaginatedResponse<SessionListingRecord>> BrowseAsync(int signInNumber, string query, CancellationToken cancellationToken)
        {
            return ExecuteAsync(async () =>
            {
                PaginatedResponse<SessionListingRecord> page = await FlockHttpClient.GetAsync<PaginatedResponse<SessionListingRecord>>(
                    $"{Url(FlockEndpoints.Sessions)}?{query}", Client.GetBaseHeaders(), cancellationToken);
                if (page?.Items == null)
                    throw new FlockNetworkException("The server's answer is missing what this call reads") { Hint = FlockErrorHints.NotFlocksAnswer };
                return page;
            }, "Browse sessions", cancellationToken, actsForSignIn: signInNumber);
        }

        // The same settings again change nothing, so a retry is safe.
        internal Task<SessionRecord> UpdateAsync(int signInNumber, string sessionId, SessionSettingsBody body, CancellationToken cancellationToken)
        {
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.PatchAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionById(sessionId)), body, Client.GetBaseHeaders(), cancellationToken)),
                "Update session", cancellationToken, actsForSignIn: signInNumber);
        }

        // Kept out of a retry: after a lost answer the player holds no seat, and a second try would be refused.
        internal Task<SessionRecord> KickAsync(int signInNumber, string sessionId, string playerId, CancellationToken cancellationToken)
        {
            PlayerIdBody body = new PlayerIdBody { PlayerId = playerId };
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionKick(sessionId)), body, Client.GetBaseHeaders(), cancellationToken)),
                "Remove player from session", cancellationToken, idempotent: false, actsForSignIn: signInNumber);
        }

        // A retry after a lost answer only makes another new code, and its answer is the one that counts.
        internal Task<SessionRecord> NewJoinCodeAsync(int signInNumber, string sessionId, CancellationToken cancellationToken)
        {
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionJoinCode(sessionId)), new object(), Client.GetBaseHeaders(), cancellationToken)),
                "New join code", cancellationToken, actsForSignIn: signInNumber);
        }

        // Asking while a search is open changes nothing, so a retry is safe; none is made once sendNoMore is cancelled.
        internal async Task<SessionRecord> FindReplacementPlayersAsync(int signInNumber, string sessionId, int timeLimitSeconds, CancellationToken sendNoMore, CancellationToken cancellationToken)
        {
            ReplacementSearchBody body = new ReplacementSearchBody { TimeLimitSeconds = timeLimitSeconds == 0 ? (int?)null : timeLimitSeconds };
            using (CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(sendNoMore, cancellationToken))
            {
                return await ExecuteAsync(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                    Url(FlockEndpoints.SessionReplacementSearch(sessionId)), body, Client.GetBaseHeaders(), cancellationToken)),
                    "Find replacement players", either.Token, actsForSignIn: signInNumber);
            }
        }

        // Retrying is safe: the caller reads "no search is open" after a lost answer as stopped.
        internal Task<SessionRecord> StopFindingReplacementPlayersAsync(int signInNumber, string sessionId, CancellationToken cancellationToken)
        {
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.DeleteAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionReplacementSearch(sessionId)), Client.GetBaseHeaders(), cancellationToken)),
                "Stop finding replacement players", cancellationToken, actsForSignIn: signInNumber);
        }

        internal Task<SessionRecord> ReadAsync(int signInNumber, string sessionId, CancellationToken cancellationToken)
        {
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.GetAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionById(sessionId)), Client.GetBaseHeaders(), cancellationToken)),
                "Read session", cancellationToken, actsForSignIn: signInNumber);
        }

        // The live session the player is seated in, found without its id; refused with session_not_found when seated nowhere.
        // With tryOnce, a failure is not tried again: the party refresh waits for this reading and repeats it anyway.
        internal Task<SessionRecord> ReadCurrentAsync(int signInNumber, CancellationToken cancellationToken, bool tryOnce = false)
        {
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.GetAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionCurrent), Client.GetBaseHeaders(), cancellationToken)),
                "Read my session", cancellationToken, maxRetriesOverride: tryOnce ? 0 : (int?)null, actsForSignIn: signInNumber);
        }

        // Keeps the seat and answers the session as it is now; a second beat after a lost answer only keeps it again.
        internal Task<SessionRecord> HeartbeatAsync(int signInNumber, string sessionId, CancellationToken cancellationToken)
        {
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionHeartbeat(sessionId)), new object(), Client.GetBaseHeaders(), cancellationToken)),
                "Session heartbeat", cancellationToken, actsForSignIn: signInNumber);
        }

        // Retrying is safe: the caller reads "not a participant" after a lost answer as the leave having gone through.
        internal Task<SessionRecord> LeaveAsync(int signInNumber, string sessionId, CancellationToken cancellationToken)
        {
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionLeave(sessionId)), new object(), Client.GetBaseHeaders(), cancellationToken)),
                "Leave session", cancellationToken, actsForSignIn: signInNumber);
        }

        // Kept out of a retry: after a lost answer the session is over, and a second try would say it was not found. One the game never held is sent again.
        internal Task<SessionRecord> EndAsync(int signInNumber, string sessionId, CancellationToken cancellationToken, bool sendAgain = false)
        {
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionEnd(sessionId)), new object(), Client.GetBaseHeaders(), cancellationToken)),
                "End session", cancellationToken, idempotent: sendAgain, actsForSignIn: signInNumber);
        }

        // Kept out of a retry: after a lost answer the player is no longer the host, and a second try would be refused.
        internal Task<SessionRecord> MakeHostAsync(int signInNumber, string sessionId, string playerId, CancellationToken cancellationToken)
        {
            PlayerIdBody body = new PlayerIdBody { PlayerId = playerId };
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionHost(sessionId)), body, Client.GetBaseHeaders(), cancellationToken)),
                "Make session host", cancellationToken, idempotent: false, actsForSignIn: signInNumber);
        }

        // Publishing the same connection again only moves its epoch, so a retry is safe.
        internal Task<SessionRecord> PublishConnectionAsync(int signInNumber, string sessionId, Dictionary<string, object> connection, CancellationToken cancellationToken)
        {
            PublishConnectionBody body = new PublishConnectionBody { ConnectionInfo = connection };
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionConnection(sessionId)), body, Client.GetBaseHeaders(), cancellationToken)),
                "Publish session connection", cancellationToken, actsForSignIn: signInNumber);
        }

        // The seat's own, sent once: the connect goes on without it, so a retry's wait would only hold the player up.
        internal Task<SessionRecord> PublishSeatConnectionAsync(int signInNumber, string sessionId, Dictionary<string, object> connection, CancellationToken cancellationToken)
        {
            PublishConnectionBody body = new PublishConnectionBody { ConnectionInfo = connection };
            return ExecuteAsync(async () => RequireSession(await FlockHttpClient.PostAsync<GenericResponse<SessionRecord>>(
                Url(FlockEndpoints.SessionSeatConnection(sessionId)), body, Client.GetBaseHeaders(), cancellationToken)),
                "Publish seat connection", cancellationToken, maxRetriesOverride: 0, actsForSignIn: signInNumber);
        }

        internal Task<JoinTokenRecord> RequestJoinTokenAsync(int signInNumber, string sessionId, CancellationToken cancellationToken)
        {
            return ExecuteAsync(async () =>
            {
                GenericResponse<JoinTokenRecord> response = await FlockHttpClient.PostAsync<GenericResponse<JoinTokenRecord>>(
                    Url(FlockEndpoints.SessionJoinToken(sessionId)), new object(), Client.GetBaseHeaders(), cancellationToken);
                if (string.IsNullOrEmpty(response?.Result?.Token))
                    throw new FlockNetworkException("The server's answer is missing what this call reads") { Hint = FlockErrorHints.NotFlocksAnswer };
                return response.Result;
            }, "Request join token", cancellationToken, actsForSignIn: signInNumber);
        }

        internal Task<VerifiedJoinTokenRecord> VerifyJoinTokenAsync(int signInNumber, string sessionId, string token, CancellationToken cancellationToken)
        {
            JoinTokenBody body = new JoinTokenBody { Token = token };
            return ExecuteAsync(async () =>
            {
                GenericResponse<VerifiedJoinTokenRecord> response = await FlockHttpClient.PostAsync<GenericResponse<VerifiedJoinTokenRecord>>(
                    Url(FlockEndpoints.SessionVerifyJoinToken(sessionId)), body, Client.GetBaseHeaders(), cancellationToken);
                if (string.IsNullOrEmpty(response?.Result?.PlayerId))
                    throw new FlockNetworkException("The server's answer is missing what this call reads") { Hint = FlockErrorHints.NotFlocksAnswer };
                return response.Result;
            }, "Verify join token", cancellationToken, actsForSignIn: signInNumber);
        }

        internal Task<RelayCredentialsRecord> RelayCredentialsAsync(int signInNumber, CancellationToken cancellationToken)
        {
            return ExecuteAsync(async () =>
            {
                GenericResponse<RelayCredentialsRecord> response = await FlockHttpClient.PostAsync<GenericResponse<RelayCredentialsRecord>>(
                    Url(FlockEndpoints.RelayCredentials), new RelayCredentialsBody(), Client.GetBaseHeaders(), cancellationToken);
                if (response?.Result?.IceServers == null)
                    throw new FlockNetworkException("The server's answer is missing what this call reads") { Hint = FlockErrorHints.NotFlocksAnswer };
                return response.Result;
            }, "Read the servers to connect through", cancellationToken, actsForSignIn: signInNumber);
        }

        internal Task<RelayCredentialsRecord> RelayLoginsAsync(int signInNumber, string sessionId, CancellationToken cancellationToken)
        {
            RelayLoginsBody body = new RelayLoginsBody { SessionId = sessionId };
            return ExecuteAsync(async () =>
            {
                GenericResponse<RelayCredentialsRecord> response = await FlockHttpClient.PostAsync<GenericResponse<RelayCredentialsRecord>>(
                    Url(FlockEndpoints.RelayCredentials), body, Client.GetBaseHeaders(), cancellationToken);
                if (response?.Result?.IceServers == null)
                    throw new FlockNetworkException("The server's answer is missing what this call reads") { Hint = FlockErrorHints.NotFlocksAnswer };
                return response.Result;
            }, "Request relay logins", cancellationToken, actsForSignIn: signInNumber);
        }

        private string Url(string path) => $"{Client.GetVersionedApiUrl()}/{path}";

        // A session answer that names no session is not one, whatever its status.
        private static SessionRecord RequireSession(GenericResponse<SessionRecord> response)
        {
            if (response?.Result == null || string.IsNullOrEmpty(response.Result.Id))
                throw new FlockNetworkException("The server's answer is missing what this call reads") { Hint = FlockErrorHints.NotFlocksAnswer };
            return response.Result;
        }
    }
}
