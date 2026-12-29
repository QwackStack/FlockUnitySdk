using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Flock.Http;
using Newtonsoft.Json.Linq;

namespace Flock.Tests.PlayMode
{
    // The multiplayer session routes in memory, with the backend's rules as measured on 2026-10-07 and 2026-10-08: the bearer
    // names the player, every route answers the whole session (players in seniority order) with the heartbeat interval, a player
    // holds one seat a game, the host leaving hands hosting to the longest seated or ends the session (host_left), a change of
    // host clears the address and reopens the session, a session keeps to its host's game version unless told otherwise, and
    // each refusal has the backend's own status and code; since 2026-10-12 a seated player may publish how to reach it for its own
    // seat, which only the host and that player read. Other players act through its methods.
    internal sealed class FakeSessionServer : IFlockHttpAdapter
    {
        internal const string Host = "host";
        internal const string Join = "join";
        internal const string Current = "current";
        internal const string Heartbeat = "heartbeat";
        internal const string Read = "read";
        internal const string Leave = "leave";
        internal const string End = "end";
        internal const string MakeHost = "make-host";
        internal const string Publish = "publish";
        internal const string SeatPublish = "seat-publish";
        internal const string JoinToken = "join-token";
        internal const string Verify = "verify";
        internal const string RelayCredentials = "relay-credentials";
        internal const string QuickJoin = "quick-join";
        internal const string Browse = "browse";
        internal const string JoinById = "join-by-id";
        internal const string Update = "update";
        internal const string Kick = "kick";
        internal const string FindReplacements = "find-replacements";
        internal const string StopReplacements = "stop-replacements";
        internal const string NewCode = "new-code";
        internal const string Other = "other";

        // How to reach the seat's player, as it published for its seat (backend 2026-10-12): read by the host and the player alone, cleared when the seat ends.
        internal sealed class Seat
        {
            public string PlayerId;
            public string Status = "joined";
            public int? Team;
            public JObject Connection = new JObject();
            public int ConnectionEpoch;
        }

        internal sealed class Session
        {
            public string Id;
            public string Code;
            public string Status = "open";
            public string EndedReason;
            public string HostId;
            public int HostEpoch = 1;
            public int MaxPlayers = 8;
            public JObject Connection = new JObject();
            public int ConnectionEpoch;
            public JObject Data = new JObject();
            public string GameVersion = GameBuild;
            public bool SameVersionOnly = true;
            public string Visibility = "private";
            public bool Joinable = true;
            public string Mode;
            public string Map;
            public string MatchId;
            // How many players its queue matches, and its newest search for replacements.
            public int MatchPlayers;
            public JObject Replacements;
            public readonly List<Seat> Seats = new List<Seat>();
            public bool Live => Status != "ended";
            public IEnumerable<string> Seated => Seats.Where(seat => seat.Status == "joined").Select(seat => seat.PlayerId);
        }

        internal sealed class Held
        {
            private readonly TaskCompletionSource<FlockHttpResponse> _answer = new TaskCompletionSource<FlockHttpResponse>();
            internal FlockHttpResponse Computed;
            internal bool Arrived => Computed != null;
            internal Task<FlockHttpResponse> Answer => _answer.Task;
            internal void Release() => _answer.TrySetResult(Computed);
        }

        // The Game Version the test client sends: other players are on the game's build unless a test says otherwise.
        internal const string GameBuild = "test-gvid";

        // What every session answer says about heartbeats; null leaves the interval out, as a server from before it did.
        internal int? HeartbeatSeconds = 20;

        // The STUN servers the relay route lists, after a relay entry with credentials, as the backend answers.
        internal readonly List<string> StunUrls = new List<string>();

        // The relay entry's addresses (none: the relay switched off for the game), and whether the studio's relay is paused.
        internal readonly List<string> RelayUrls = new List<string> { "turn:relay.test:3479?transport=udp", "turn:relay.test:3479?transport=tcp" };
        internal bool RelayPaused;

        // The parties a session can be hosted for; null for a test without any.
        internal FakePartyServer Parties;

        private readonly object _lock = new object();
        private readonly List<Session> _sessions = new List<Session>();
        private readonly Dictionary<string, Queue<Held>> _holds = new Dictionary<string, Queue<Held>>();
        private readonly Dictionary<string, Queue<FlockHttpResponse>> _cannedAnswers = new Dictionary<string, Queue<FlockHttpResponse>>();
        private readonly List<KeyValuePair<string, FlockHttpRequest>> _requests = new List<KeyValuePair<string, FlockHttpRequest>>();
        private readonly Dictionary<string, JoinTokenMinted> _joinTokens = new Dictionary<string, JoinTokenMinted>();
        private int _nextId;

        // A join token as the backend signs it: bound to its session and player, good for 60 s, and checkable any number of times.
        private sealed class JoinTokenMinted
        {
            public string SessionId;
            public string PlayerId;
            public bool Expired;
        }

        internal int Count(string route)
        {
            lock (_lock)
                return _requests.Count(pair => pair.Key == route);
        }

        internal List<FlockHttpRequest> RequestsTo(string route)
        {
            lock (_lock)
                return _requests.Where(pair => pair.Key == route).Select(pair => pair.Value).ToList();
        }

        // Every route asked, in the order asked.
        internal List<string> RoutesInOrder()
        {
            lock (_lock)
                return _requests.Select(pair => pair.Key).ToList();
        }

        internal int TotalRequests
        {
            get { lock (_lock) return _requests.Count(pair => pair.Key != Other); }
        }

        internal Held HoldNext(string route)
        {
            Held held = new Held();
            lock (_lock)
            {
                if (!_holds.TryGetValue(route, out Queue<Held> queue))
                    _holds[route] = queue = new Queue<Held>();
                queue.Enqueue(held);
            }
            return held;
        }

        internal void AnswerNext(string route, FlockHttpResponse answer)
        {
            lock (_lock)
            {
                if (!_cannedAnswers.TryGetValue(route, out Queue<FlockHttpResponse> queue))
                    _cannedAnswers[route] = queue = new Queue<FlockHttpResponse>();
                queue.Enqueue(answer);
            }
        }

        internal Session ById(string id)
        {
            lock (_lock)
                return _sessions.FirstOrDefault(session => session.Id == id);
        }

        /// <summary>The live session the player holds a seat in, or null.</summary>
        internal Session SeatOf(string playerId)
        {
            lock (_lock)
                return _sessions.FirstOrDefault(session => session.Live && session.Seated.Contains(playerId));
        }

        // ---- what other players (or this player on another device, or the server's own sweep) do ----

        internal Session HostedBy(string playerId, int maxPlayers = 8)
        {
            lock (_lock)
            {
                ReleaseSeatsOf(playerId);
                Session session = new Session { Id = "01SESSION" + (++_nextId).ToString("D17"), Code = "S" + (_nextId + 10000).ToString("D5"), HostId = playerId, MaxPlayers = maxPlayers };
                session.Seats.Add(new Seat { PlayerId = playerId });
                _sessions.Add(session);
                return session;
            }
        }

        // A match's session, as the matchmaking engine makes it: every player seated, the longest waiting hosts, other seats given up.
        internal Session SeatedByMatch(IReadOnlyList<string> playerIds, string gameVersion)
        {
            lock (_lock)
            {
                foreach (string playerId in playerIds)
                    ReleaseSeatsOf(playerId);
                Session session = new Session
                {
                    Id = "01SESSION" + (++_nextId).ToString("D17"),
                    Code = "S" + (_nextId + 10000).ToString("D5"),
                    HostId = playerIds[0],
                    MaxPlayers = Math.Max(8, playerIds.Count),
                    GameVersion = gameVersion,
                    MatchId = "01MATCH" + _nextId.ToString("D19"),
                    MatchPlayers = playerIds.Count,
                };
                foreach (string playerId in playerIds)
                    session.Seats.Add(new Seat { PlayerId = playerId });
                _sessions.Add(session);
                return session;
            }
        }

        // A player seated again keeps one row, now the least senior, as the backend resets the old row.
        internal void Joins(Session session, string playerId)
        {
            lock (_lock)
            {
                ReleaseSeatsOf(playerId);
                session.Seats.RemoveAll(seat => seat.PlayerId == playerId);
                session.Seats.Add(new Seat { PlayerId = playerId });
            }
        }

        internal void Leaves(Session session, string playerId) => GivesUp(session, playerId, "left");

        // The server's sweep after it stopped hearing from the player.
        internal void Drops(Session session, string playerId) => GivesUp(session, playerId, "dropped");

        // The host's game removes a player, who cannot come back.
        internal void Kicks(Session session, string playerId) => GivesUp(session, playerId, "kicked");

        internal void Ends(Session session, string reason = "ended_by_host")
        {
            lock (_lock)
                Close(session, reason);
        }

        internal void Publishes(Session session, JObject connection)
        {
            lock (_lock)
            {
                session.Connection = connection;
                session.ConnectionEpoch++;
                session.Status = "active";
            }
        }

        // Another player's game publishing how to reach it, for its own seat.
        internal void PublishesSeat(Session session, string playerId, JObject connection)
        {
            lock (_lock)
            {
                Seat seat = session.Seats.First(each => each.PlayerId == playerId && each.Status == "joined");
                seat.Connection = connection;
                seat.ConnectionEpoch++;
            }
        }

        internal void MakesHost(Session session, string playerId)
        {
            lock (_lock)
                HandOver(session, playerId);
        }

        // A token another player's game asked for.
        internal string MintsJoinToken(Session session, string playerId)
        {
            lock (_lock)
                return MintJoinToken(session, playerId);
        }

        // Every token minted so far is past its 60 s.
        internal void ExpireJoinTokens()
        {
            lock (_lock)
            {
                foreach (JoinTokenMinted minted in _joinTokens.Values)
                    minted.Expired = true;
            }
        }

        private string MintJoinToken(Session session, string playerId)
        {
            string token = "token-" + session.Id + "-" + playerId + "-" + (_joinTokens.Count + 1);
            _joinTokens[token] = new JoinTokenMinted { SessionId = session.Id, PlayerId = playerId };
            return token;
        }

        // Every change of host: the old host's address is cleared and the session is open again until the new host publishes.
        private static void HandOver(Session session, string playerId)
        {
            session.HostId = playerId;
            session.HostEpoch++;
            session.Connection = new JObject();
            session.Status = "open";
        }

        // ---- the wire ----

        public Task<FlockHttpResponse> SendAsync(FlockHttpRequest request, CancellationToken cancellationToken)
        {
            string path = request.Url.Substring(request.Url.IndexOf("/v1/", StringComparison.Ordinal) + 4);
            string route = RouteOf(request.Method, path);
            Held held = null;
            FlockHttpResponse answer;
            lock (_lock)
            {
                _requests.Add(new KeyValuePair<string, FlockHttpRequest>(route, request));
                if (_holds.TryGetValue(route, out Queue<Held> holds) && holds.Count > 0)
                    held = holds.Dequeue();
                if (_cannedAnswers.TryGetValue(route, out Queue<FlockHttpResponse> canned) && canned.Count > 0)
                    answer = canned.Dequeue();
                else
                    answer = Handle(route, path, PlayerOf(request), VersionOf(request), request.JsonBody == null ? null : JObject.Parse(request.JsonBody));
            }
            if (held == null)
                return Task.FromResult(answer);
            held.Computed = answer;
            return held.Answer;
        }

        private static string RouteOf(string method, string path)
        {
            path = path.Split('?')[0];
            const string prefix = "multiplayer/sessions";
            if (path == "multiplayer/relay-credentials" && method == "POST")
                return RelayCredentials;
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                return Other;
            if (path == prefix)
                return method == "GET" ? Browse : Host;
            if (path == prefix + "/quick-join")
                return QuickJoin;
            if (path == prefix + "/join")
                return Join;
            if (path == prefix + "/current")
                return Current;
            if (path.EndsWith("/join", StringComparison.Ordinal))
                return JoinById;
            if (path.EndsWith("/kick", StringComparison.Ordinal))
                return Kick;
            if (path.EndsWith("/backfill", StringComparison.Ordinal))
                return method == "DELETE" ? StopReplacements : FindReplacements;
            if (path.EndsWith("/join-code", StringComparison.Ordinal))
                return NewCode;
            if (method == "PATCH")
                return Update;
            if (path.EndsWith("/heartbeat", StringComparison.Ordinal))
                return Heartbeat;
            if (path.EndsWith("/leave", StringComparison.Ordinal))
                return Leave;
            if (path.EndsWith("/end", StringComparison.Ordinal))
                return End;
            if (path.EndsWith("/host", StringComparison.Ordinal))
                return MakeHost;
            if (path.EndsWith("/participants/me/connection-info", StringComparison.Ordinal))
                return SeatPublish;
            if (path.EndsWith("/connection-info", StringComparison.Ordinal))
                return Publish;
            if (path.EndsWith("/join-token", StringComparison.Ordinal))
                return JoinToken;
            if (path.EndsWith("/verify-join-token", StringComparison.Ordinal))
                return Verify;
            return Read;
        }

        private FlockHttpResponse Handle(string route, string path, string player, string version, JObject body)
        {
            if (route == Other)
                return Refused(404, "request.not_found");
            if (player == null)
                return Refused(401, "player.missing_token");
            if (route == RelayCredentials)
            {
                // A session named must be live with the player seated (404 otherwise); a paused or switched-off relay lists STUN alone.
                string named = body?["session_id"]?.Type == JTokenType.String ? body["session_id"].Value<string>() : null;
                if (named != null)
                {
                    Session seatedIn = _sessions.FirstOrDefault(each => each.Id == named);
                    if (seatedIn == null || !seatedIn.Live || !seatedIn.Seats.Any(seat => seat.PlayerId == player && seat.Status == "joined"))
                        return Refused(404, "multiplayer.session_not_found");
                }
                JArray servers = new JArray();
                if (!RelayPaused && RelayUrls.Count > 0)
                {
                    servers.Add(new JObject
                    {
                        ["urls"] = new JArray(RelayUrls.ToArray()),
                        ["username"] = "1760000000:game:" + player,
                        ["credential"] = "minted-for-the-test",
                    });
                }
                if (StunUrls.Count > 0)
                    servers.Add(new JObject { ["urls"] = new JArray(StunUrls.ToArray()), ["username"] = null, ["credential"] = null });
                return Answer(new JObject { ["ttl"] = 600, ["ice_servers"] = servers, ["relay_paused"] = RelayPaused });
            }
            string sessionId = path.Length > "multiplayer/sessions/".Length ? path.Substring("multiplayer/sessions/".Length).Split('/')[0] : null;
            Session session = _sessions.FirstOrDefault(each => each.Id == sessionId);
            bool live = session != null && session.Live;
            bool seated = session != null && session.Seats.Any(seat => seat.PlayerId == player && seat.Status == "joined");
            // Every route that acts from a seat tells a removed player so; a read still answers.
            if (live && route != Read && session.Seats.Any(seat => seat.PlayerId == player && seat.Status == "kicked"))
                return Refused(403, "multiplayer.kicked");

            switch (route)
            {
                case Host:
                {
                    FakePartyServer.Party party = body?["party_id"] == null ? null : Parties?.ActiveById((string)body["party_id"]);
                    if (body?["party_id"] != null && party == null)
                        return Refused(404, "party.not_found");
                    if (party != null && party.LeaderId != player)
                        return Refused(403, "party.not_party_leader");
                    JToken size = body?["max_players"];
                    if (size != null && (size.Type == JTokenType.Null || size.Value<int>() < 2 || size.Value<int>() > 16))
                        return Refused(422, "request.validation_failed");
                    Session made = HostedBy(player, size == null ? 8 : size.Value<int>());
                    if (body?["data"] is JObject data)
                        made.Data = data;
                    made.GameVersion = version;
                    made.SameVersionOnly = body?["same_version_only"]?.Value<bool>() ?? true;
                    TakeSettings(made, body);
                    if (party != null)
                    {
                        foreach (string member in party.Members.Where(member => member != player).ToList())
                            Joins(made, member);
                    }
                    return Answer(Describe(made, player, true));
                }
                case Browse:
                {
                    Dictionary<string, string> asked = path.Substring(path.IndexOf('?') + 1).Split('&').Select(pair => pair.Split('='))
                        .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));
                    int page = int.Parse(asked["page"]);
                    int limit = int.Parse(asked["limit"]);
                    List<Session> listed = Joinables(asked.TryGetValue("mode", out string mode) ? mode : null, asked.TryGetValue("map", out string map) ? map : null, version).Reverse().ToList();
                    return new FlockHttpResponse
                    {
                        Result = FlockHttpResult.Success,
                        StatusCode = 200,
                        Body = new JObject
                        {
                            ["items"] = new JArray(listed.Skip((page - 1) * limit).Take(limit).Select(each => new JObject
                            {
                                ["id"] = each.Id,
                                ["host_player_id"] = each.HostId,
                                ["max_players"] = each.MaxPlayers,
                                ["seated_count"] = each.Seated.Count(),
                                ["free_seats"] = each.MaxPlayers - each.Seated.Count(),
                                ["mode"] = each.Mode,
                                ["map"] = each.Map,
                                ["data"] = each.Data.DeepClone(),
                                ["game_version_id"] = each.GameVersion,
                                ["same_version_only"] = each.SameVersionOnly,
                                ["created_at"] = "2026-10-07T17:35:34.926450",
                            })),
                            ["total"] = listed.Count,
                            ["page"] = page,
                            ["limit"] = limit,
                        }.ToString(),
                    };
                }
                case QuickJoin:
                {
                    Session found = Joinables((string)body?["mode"], (string)body?["map"], version).OrderByDescending(each => each.Seated.Count()).FirstOrDefault();
                    if (found != null)
                    {
                        Joins(found, player);
                        return Answer(Describe(found, player, true));
                    }
                    Session quick = HostedBy(player, body?["max_players"]?.Value<int>() ?? 8);
                    quick.GameVersion = version;
                    TakeSettings(quick, body);
                    quick.Visibility = "public";
                    return Answer(Describe(quick, player, true));
                }
                case JoinById:
                    if (!live || (session.Visibility != "public" && session.Seats.All(seat => seat.PlayerId != player)))
                        return Refused(404, "multiplayer.session_not_found");
                    if (seated)
                        return Answer(Describe(session, player, true));
                    if (!session.Joinable)
                        return Refused(409, "multiplayer.session_closed");
                    if (session.Seated.Count() >= session.MaxPlayers)
                        return Refused(409, "multiplayer.session_full");
                    Joins(session, player);
                    return Answer(Describe(session, player, true));
                case Current:
                {
                    Session mine = _sessions.FirstOrDefault(each => each.Live && each.Seated.Contains(player));
                    return mine == null ? Refused(404, "multiplayer.session_not_found") : Answer(Describe(mine, player, false));
                }
                case Heartbeat:
                    if (!live || !seated)
                        return Refused(404, "multiplayer.session_not_found");
                    return Answer(Describe(session, player, true));
                case Join:
                {
                    string code = ((string)body?["join_code"] ?? "").Trim().ToUpperInvariant();
                    Session joining = _sessions.FirstOrDefault(each => each.Live && each.Code == code);
                    if (joining == null)
                        return Refused(404, "multiplayer.invalid_join_code");
                    if (joining.Seats.Any(seat => seat.PlayerId == player && seat.Status == "kicked"))
                        return Refused(403, "multiplayer.kicked");
                    if (joining.Seated.Contains(player))
                        return Answer(Describe(joining, player, true));
                    if (joining.SameVersionOnly && joining.GameVersion != version)
                        return Refused(409, "multiplayer.version_mismatch");
                    if (joining.Seated.Count() >= joining.MaxPlayers)
                        return Refused(409, "multiplayer.session_full");
                    ReleaseSeatsOf(player);
                    Seat old = joining.Seats.FirstOrDefault(seat => seat.PlayerId == player);
                    if (old != null)
                        joining.Seats.Remove(old);
                    joining.Seats.Add(new Seat { PlayerId = player });
                    return Answer(Describe(joining, player, true));
                }
                case Read:
                    if (session == null || session.Seats.All(seat => seat.PlayerId != player))
                        return Refused(404, "multiplayer.session_not_found");
                    return Answer(Describe(session, player, false));
                case Leave:
                    if (!live)
                        return Refused(404, "multiplayer.session_not_found");
                    if (!seated)
                        return Refused(404, "multiplayer.not_a_participant");
                    GivesUp(session, player, "left");
                    return Answer(Describe(session, player, true));
            }

            if (!live)
                return Refused(404, "multiplayer.session_not_found");
            if (route == SeatPublish)
            {
                if (!seated)
                    return Refused(404, "multiplayer.session_not_found");
                JObject connection = body?["connection_info"] as JObject;
                string mode = (string)connection?["mode"];
                if (string.IsNullOrWhiteSpace(mode) || mode.Length > 32)
                    return Refused(422, "request.validation_failed");
                Seat mine = session.Seats.First(seat => seat.PlayerId == player && seat.Status == "joined");
                mine.Connection = connection;
                mine.ConnectionEpoch++;
                return Answer(Describe(session, player, true));
            }
            if (route == JoinToken)
            {
                if (!seated)
                    return Refused(404, "multiplayer.session_not_found");
                return Answer(new JObject { ["token"] = MintJoinToken(session, player), ["expires_in"] = 60 });
            }
            if (session.HostId != player)
                return Refused(403, "multiplayer.not_host");
            switch (route)
            {
                case Update:
                {
                    int? size = body?["max_players"]?.Value<int>();
                    if (size < session.Seated.Count())
                        return Refused(409, "multiplayer.max_players_below_seated");
                    if (size.HasValue)
                        session.MaxPlayers = size.Value;
                    TakeSettings(session, body);
                    return Answer(Describe(session, player, true));
                }
                case Kick:
                {
                    string removed = (string)body?["player_id"];
                    if (removed == player)
                        return Refused(400, "multiplayer.cannot_kick_host");
                    if (!session.Seated.Contains(removed))
                        return Refused(404, "multiplayer.target_not_a_participant");
                    Kicks(session, removed);
                    return Answer(Describe(session, player, true));
                }
                case FindReplacements:
                {
                    if (!session.Joinable)
                        return Refused(409, "multiplayer.session_closed");
                    if (session.MatchId == null)
                        return Refused(409, "multiplayer.backfill_unavailable");
                    if ((string)session.Replacements?["status"] == "open")
                        return Answer(Describe(session, player, true));
                    if (session.Seated.Count() >= session.MatchPlayers)
                        return Refused(409, "multiplayer.no_open_seats");
                    session.Replacements = new JObject { ["status"] = "open", ["seats_filled"] = 0, ["expires_at"] = "2026-10-07T17:40:34.921920Z" };
                    return Answer(Describe(session, player, true));
                }
                case StopReplacements:
                    if ((string)session.Replacements?["status"] != "open")
                        return Refused(404, "multiplayer.backfill_not_found");
                    session.Replacements["status"] = "cancelled";
                    return Answer(Describe(session, player, true));
                case NewCode:
                    session.Code = "N" + (++_nextId + 10000).ToString("D5");
                    return Answer(Describe(session, player, true));
                case End:
                    Close(session, "ended_by_host");
                    return Answer(Describe(session, player, true));
                case MakeHost:
                {
                    string target = (string)body?["player_id"];
                    if (target == player)
                        return Answer(Describe(session, player, true));
                    if (!session.Seated.Contains(target))
                        return Refused(404, "multiplayer.target_not_a_participant");
                    HandOver(session, target);
                    return Answer(Describe(session, player, true));
                }
                case Publish:
                {
                    JObject connection = body?["connection_info"] as JObject;
                    string mode = (string)connection?["mode"];
                    if (string.IsNullOrWhiteSpace(mode) || mode.Length > 32)
                        return Refused(422, "request.validation_failed");
                    session.Connection = connection;
                    session.ConnectionEpoch++;
                    session.Status = "active";
                    return Answer(Describe(session, player, true));
                }
                case Verify:
                {
                    string token = (string)body?["token"];
                    if (string.IsNullOrEmpty(token))
                        return Refused(422, "request.validation_failed");
                    // Made up, signed for another session, expired, or its player no longer seated: the backend's one answer for all four.
                    if (!_joinTokens.TryGetValue(token, out JoinTokenMinted minted) || minted.SessionId != session.Id || minted.Expired || !session.Seated.Contains(minted.PlayerId))
                        return Refused(400, "multiplayer.invalid_join_token");
                    return Answer(new JObject { ["session_id"] = session.Id, ["player_id"] = minted.PlayerId });
                }
            }
            return Refused(404, "request.not_found");
        }

        // What a body leaves out stays; an empty label is cleared, and data is replaced whole.
        private static void TakeSettings(Session session, JObject body)
        {
            if (body?["visibility"] != null)
                session.Visibility = (string)body["visibility"];
            if (body?["joinable"] != null)
                session.Joinable = (bool)body["joinable"];
            if (body?["mode"] != null)
                session.Mode = (string)body["mode"] == "" ? null : (string)body["mode"];
            if (body?["map"] != null)
                session.Map = (string)body["map"] == "" ? null : (string)body["map"];
            if (body?["data"] is JObject data)
                session.Data = data;
        }

        private IEnumerable<Session> Joinables(string mode, string map, string version)
            => _sessions.Where(each => each.Live && each.Visibility == "public" && each.Joinable && each.Seated.Count() < each.MaxPlayers
                && (mode == null || each.Mode == mode) && (map == null || each.Map == map) && (!each.SameVersionOnly || each.GameVersion == version)).ToList();

        // The matchmaking engine seating a searching player on a team; the search fills with the last free seat.
        internal void SeatsReplacement(Session session, string playerId, int team)
        {
            lock (_lock)
            {
                Joins(session, playerId);
                session.Seats.First(seat => seat.PlayerId == playerId).Team = team;
                session.Replacements["seats_filled"] = (int)session.Replacements["seats_filled"] + 1;
                if (session.Seated.Count() >= session.MatchPlayers)
                    session.Replacements["status"] = "filled";
            }
        }

        private static JToken DescribeReplacements(Session session)
        {
            if (session.Replacements == null)
                return JValue.CreateNull();
            JObject search = (JObject)session.Replacements.DeepClone();
            search["seats_open"] = (string)search["status"] == "open" ? session.MatchPlayers - session.Seated.Count() : 0;
            return search;
        }

        // The host's game on another device or a test acting for it: what a reading must tell the others.
        internal void Changes(Session session, Action<Session> change)
        {
            lock (_lock)
                change(session);
        }

        // A seat given up: the host's is handed to the longest seated of the others, and a session nobody is left in closes.
        private void GivesUp(Session session, string playerId, string how)
        {
            lock (_lock)
            {
                Seat seat = session.Seats.FirstOrDefault(each => each.PlayerId == playerId && each.Status == "joined");
                if (seat == null)
                    return;
                seat.Status = how;
                seat.Connection = new JObject();
                string next = session.Seated.FirstOrDefault();
                if (session.HostId == playerId)
                {
                    if (next == null)
                    {
                        Close(session, "host_left");
                        return;
                    }
                    HandOver(session, next);
                }
                else if (next == null)
                {
                    Close(session, "empty");
                }
            }
        }

        private void ReleaseSeatsOf(string playerId)
        {
            foreach (Session session in _sessions.Where(each => each.Live && each.Seated.Contains(playerId)).ToList())
                GivesUp(session, playerId, "left");
        }

        private static void Close(Session session, string reason)
        {
            session.Status = "ended";
            session.EndedReason = reason;
            foreach (Seat seat in session.Seats.Where(each => each.Status == "joined"))
            {
                seat.Status = "left";
                seat.Connection = new JObject();
            }
        }

        // Every route answers the whole session; a read blanks the address for a player without a seat, as the backend does.
        private JObject Describe(Session session, string reader, bool asWritten)
        {
            bool seated = session.Seats.Any(seat => seat.PlayerId == reader && seat.Status == "joined");
            bool hosting = seated && session.HostId == reader;
            return new JObject
            {
                ["id"] = session.Id,
                ["game_id"] = "01KVCSANMD9V0CRW85ADE1WJA1",
                ["match_id"] = session.MatchId,
                ["visibility"] = session.Visibility,
                ["joinable"] = session.Joinable,
                ["mode"] = session.Mode,
                ["map"] = session.Map,
                ["backfill"] = DescribeReplacements(session),
                ["status"] = session.Status,
                ["ended_reason"] = session.EndedReason,
                ["host_player_id"] = session.HostId,
                ["host_epoch"] = session.HostEpoch,
                // A private session's is the host's to share.
                ["join_code"] = asWritten || session.Visibility == "public" || session.HostId == reader ? session.Code : null,
                ["max_players"] = session.MaxPlayers,
                ["connection_info"] = asWritten || seated ? session.Connection.DeepClone() : new JObject(),
                ["connection_epoch"] = session.ConnectionEpoch,
                ["data"] = session.Data.DeepClone(),
                ["game_version_id"] = session.GameVersion,
                ["same_version_only"] = session.SameVersionOnly,
                ["participant_timeout_seconds"] = 90,
                ["host_timeout_seconds"] = 60,
                ["heartbeat_interval_seconds"] = HeartbeatSeconds,
                ["last_host_seen_at"] = "2026-10-07T17:35:34.921920",
                ["expires_at"] = "2026-10-07T21:35:34.921920",
                ["ended_at"] = null,
                ["created_at"] = "2026-10-07T17:35:34.926450",
                ["updated_at"] = "2026-10-07T17:35:34.926454",
                ["participants"] = new JArray(session.Seats.Select(seat => new JObject
                {
                    ["player_id"] = seat.PlayerId,
                    ["status"] = seat.Status,
                    ["team"] = seat.Team,
                    ["joined_at"] = "2026-10-07T17:35:34.921920",
                    ["left_at"] = null,
                    ["last_seen_at"] = "2026-10-07T17:35:34.921920",
                    ["relay_credential_mints"] = 0,
                    // The host reads every seated player's, a seated player only its own.
                    ["connection_info"] = seated && seat.Status == "joined" && (hosting || seat.PlayerId == reader) ? seat.Connection.DeepClone() : new JObject(),
                    ["connection_epoch"] = seat.ConnectionEpoch,
                })),
            };
        }

        private static FlockHttpResponse Answer(JToken result)
        {
            JObject envelope = new JObject
            {
                ["error"] = new JObject { ["code"] = null },
                ["response"] = new JObject { ["message"] = null, ["code"] = null },
                ["result"] = result,
            };
            return new FlockHttpResponse { Result = FlockHttpResult.Success, StatusCode = 200, Body = envelope.ToString() };
        }

        internal static FlockHttpResponse Refused(int status, string code)
        {
            JObject body = new JObject { ["detail"] = new JObject { ["code"] = code, ["message"] = "refused by the test server" } };
            return new FlockHttpResponse { Result = FlockHttpResult.Success, StatusCode = status, Body = body.ToString() };
        }

        private static string VersionOf(FlockHttpRequest request)
        {
            if (request.Headers == null || !request.Headers.TryGetValue("X-Game-Version-ID", out string version))
                return null;
            return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
        }

        private static string PlayerOf(FlockHttpRequest request)
        {
            if (request.Headers == null || !request.Headers.TryGetValue("Authorization", out string bearer))
                return null;
            string payload = bearer.Substring("Bearer ".Length).Split('.')[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            return (string)JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)))["sub"];
        }
    }
}
