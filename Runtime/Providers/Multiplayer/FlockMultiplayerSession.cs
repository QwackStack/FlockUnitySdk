using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Flock.Models;

namespace Flock.Providers
{
    /// <summary>Why a session stopped being the player's. An open set: the server can add reasons, so compare with these and keep a default.</summary>
    public static class FlockMultiplayerSessionEndReason
    {
        /// <summary>The host ended it.</summary>
        public const string EndedByHost = "ended_by_host";
        /// <summary>The host left and nobody was left to take over.</summary>
        public const string HostLeft = "host_left";
        /// <summary>It reached the game's longest session age.</summary>
        public const string Expired = "expired";
        /// <summary>Every player left.</summary>
        public const string Empty = "empty";
        /// <summary>The player left it, with <see cref="FlockMultiplayerSession.LeaveAsync"/> or from another device.</summary>
        public const string Left = "left";
        /// <summary>The server stopped hearing from the player and gave the seat up.</summary>
        public const string Dropped = "dropped";
        /// <summary>The host removed the player, who cannot join this session again.</summary>
        public const string Kicked = "kicked";
        /// <summary>The player hosted or joined another session, which gives this seat up.</summary>
        public const string MovedToAnotherSession = "moved_to_another_session";
        /// <summary>The sign-in the session belonged to ended: a sign-out, another player signing in, or Flock shutting down.</summary>
        public const string SignedOut = "signed_out";
    }

    /// <summary>One player seated in a session.</summary>
    public sealed class FlockMultiplayerSessionPlayer
    {
        internal FlockMultiplayerSessionPlayer(string playerId, int team)
        {
            PlayerId = playerId;
            Team = team;
        }

        public string PlayerId { get; }

        /// <summary>The team matchmaking put the player on, from 1; 0 when the session did not come from a queue with teams, or for a player who joined it another way.</summary>
        public int Team { get; }
    }

    /// <summary>The connection modes the SDK publishes. An open set: a game may publish a mode of its own, such as "steam".</summary>
    public static class FlockMultiplayerConnectionMode
    {
        /// <summary>The host's address and port, published by <see cref="FlockMultiplayerSession.PublishDirectConnectionAsync"/>.</summary>
        public const string Direct = "direct";
        /// <summary>The host's address on Flock's relay, published by StartNetcodeAsync, with its direct addresses too when players on its network may connect directly.</summary>
        public const string Relay = "relay";
    }

    // The values a direct connection holds on the wire; "address" and "port" are the names the backend expects.
    internal static class DirectConnectionValues
    {
        internal const string Address = "address";
        internal const string Port = "port";
        internal const string LanAddress = "lan_address";
        internal const string PublicAddress = "public_address";
    }

    // What a relay connection adds: the host's address on the relay ("a.b.c.d:port") and the relay server it is on ("name:port").
    internal static class RelayConnectionValues
    {
        internal const string RelayAddress = "relay_address";
        internal const string RelayServer = "relay_server";

        // A descriptor of mode "relay" naming an address on the relay: the host's for the session, or a player's for its seat.
        internal static bool TryReadRelayAddress(IReadOnlyDictionary<string, object> values, out FlockRelayPeer address)
        {
            address = default;
            return values != null
                && values.TryGetValue("mode", out object mode) && string.Equals(mode as string, FlockMultiplayerConnectionMode.Relay, StringComparison.Ordinal)
                && values.TryGetValue(RelayAddress, out object raw) && FlockJsonValues.TryConvert(raw, out string text) && FlockRelayPeer.TryParse(text, out address);
        }
    }

    /// <summary>Where this device connects to reach a direct host.</summary>
    public sealed class FlockDirectAddress
    {
        internal FlockDirectAddress(string address, int port, bool isLan, bool sharesTheHostsPublicAddress)
        {
            Address = address;
            Port = port;
            IsLan = isLan;
            SharesTheHostsPublicAddress = sharesTheHostsPublicAddress;
        }

        /// <summary>The host's IPv4 address.</summary>
        public string Address { get; }

        public int Port { get; }

        /// <summary>True when this is the host's LAN address: chosen because this device shares the host's public address, or the only address the host knew.</summary>
        public bool IsLan { get; }

        // This device shares the host's public address, so the LAN address is worth trying first; a host that knew only its LAN address says nothing about this device.
        internal bool SharesTheHostsPublicAddress { get; }
    }

    /// <summary>How to reach the session's host, as the host published it: a mode and whatever values that mode needs.</summary>
    public sealed class FlockMultiplayerSessionConnection
    {
        private readonly FlockDirectAddresses _addresses;
        private readonly int _signInNumber;

        internal FlockMultiplayerSessionConnection(string mode, IReadOnlyDictionary<string, object> values, FlockDirectAddresses addresses, int signInNumber)
        {
            Mode = mode;
            Values = values;
            _addresses = addresses;
            _signInNumber = signInNumber;
        }

        /// <summary>What kind of connection this is, such as "direct", or one the game names itself.</summary>
        public string Mode { get; }

        /// <summary>Everything the host published, the mode included.</summary>
        public IReadOnlyDictionary<string, object> Values { get; }

        /// <summary>Reads one value as <typeparamref name="T"/>. False when the key is absent or the value cannot become a T.</summary>
        public bool TryGetValue<T>(string key, out T value)
        {
            value = default;
            if (string.IsNullOrEmpty(key) || !Values.TryGetValue(key, out object raw))
                return false;
            return FlockJsonValues.TryConvert(raw, out value);
        }

        /// <summary>Where this device connects to reach the host directly: the host's LAN address when this device shares its public address (one request to the STUN server Flock lists says), the published address otherwise. Null when the host published no direct IPv4 address and port.</summary>
        public async Task<FlockDirectAddress> FindDirectAddressAsync(CancellationToken cancellationToken = default)
        {
            // Read as text, so a port sent as "7777" is taken and one sent as 7777.5 is not.
            if (!(string.Equals(Mode, FlockMultiplayerConnectionMode.Direct, StringComparison.Ordinal) || string.Equals(Mode, FlockMultiplayerConnectionMode.Relay, StringComparison.Ordinal))
                || !TryGetValue(DirectConnectionValues.Port, out string portText)
                || !long.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out long port) || port < 1 || port > 65535)
                return null;
            string address = Ipv4Value(DirectConnectionValues.Address);
            string lanAddress = Ipv4Value(DirectConnectionValues.LanAddress);
            string publicAddress = Ipv4Value(DirectConnectionValues.PublicAddress);
            if (lanAddress != null && publicAddress != null)
            {
                string mine = await _addresses.FindPublicAddressAsync(_signInNumber, cancellationToken);
                if (string.Equals(mine, publicAddress, StringComparison.Ordinal))
                    return new FlockDirectAddress(lanAddress, (int)port, true, true);
            }
            string chosen = address ?? publicAddress ?? lanAddress;
            return chosen == null ? null : new FlockDirectAddress(chosen, (int)port, string.Equals(chosen, lanAddress, StringComparison.Ordinal), false);
        }

        /// <summary>The host's address on the relay and the relay server it is on; false when this is not a relay connection holding both.</summary>
        internal bool TryGetRelay(out FlockRelayPeer address, out string server)
        {
            server = null;
            return RelayConnectionValues.TryReadRelayAddress(Values, out address)
                && TryGetValue(RelayConnectionValues.RelayServer, out server) && !string.IsNullOrEmpty(server);
        }

        // A dotted IPv4 address, or null: IPAddress also takes "7" as 0.0.0.7, which no host publishes.
        private string Ipv4Value(string key)
        {
            if (!TryGetValue(key, out string text) || string.IsNullOrEmpty(text) || text.Split('.').Length != 4)
                return null;
            return IPAddress.TryParse(text, out IPAddress parsed) && parsed.AddressFamily == AddressFamily.InterNetwork ? parsed.ToString() : null;
        }
    }

    /// <summary>A short-lived proof that the player holds a seat, to show the host when connecting.</summary>
    public sealed class FlockMultiplayerSessionJoinToken
    {
        internal FlockMultiplayerSessionJoinToken(string token, int expiresInSeconds)
        {
            Token = token;
            ExpiresInSeconds = expiresInSeconds;
        }

        public string Token { get; }

        /// <summary>How long the token is good for from when it was given (60 s).</summary>
        public int ExpiresInSeconds { get; }
    }

    /// <summary>A multiplayer session the player holds a seat in, kept seated by heartbeats while it lasts and updated from their answers and every call's; use it from the main thread.</summary>
    public sealed class FlockMultiplayerSession
    {
        // A third of the shorter of the server's default timeouts (60 s host, 90 s seat), for an answer that names no interval.
        private static readonly TimeSpan HeartbeatWhenNoneIsGiven = TimeSpan.FromSeconds(20);

        private readonly FlockMultiplayerSessions _owner;
        // Sent one at a time: the server keeps whichever of two it handles last, and two on their way together can arrive swapped.
        internal readonly FlockTurns UpdateTurn = new FlockTurns(1);
        internal readonly FlockTurns PublishTurn = new FlockTurns(1);
        private readonly string _playerId;
        // Set once, by the owner, when the session ends; a sign-in that ended reads as signed_out before then.
        private string _endReason;

        internal FlockMultiplayerSession(FlockMultiplayerSessions owner, int signInNumber, string playerId, SessionRecord session)
        {
            _owner = owner;
            SignInNumber = signInNumber;
            _playerId = playerId;
            Id = session.Id;
            CopyFrom(session);
        }

        public string Id { get; }

        /// <summary>The code other players join with, through <see cref="FlockMultiplayerProvider.JoinSessionAsync"/>. Letter case does not matter. Every seated player reads a public session's; a private one's, a matched one included, only the host does, so the host's game shows or sends it.</summary>
        public string JoinCode { get; private set; }

        public string HostPlayerId { get; private set; }

        /// <summary>True when the signed-in player hosts: only the host can publish the connection, change the session, remove players, end it, hand hosting over or verify join tokens.</summary>
        public bool IsHost => string.Equals(HostPlayerId, _playerId, StringComparison.Ordinal);

        /// <summary>The players seated now, longest seated first: when the host leaves, the first of the others hosts. A new list on every change.</summary>
        public IReadOnlyList<FlockMultiplayerSessionPlayer> Players { get; private set; }

        public int MaxPlayers { get; private set; }

        /// <summary>True when any player can find and join the session; false when only its join code lets players in.</summary>
        public bool Public { get; private set; }

        /// <summary>False while the host has closed the session to new players.</summary>
        public bool OpenToNewPlayers { get; private set; }

        /// <summary>The first label players filter on, or null.</summary>
        public string Mode { get; private set; }

        /// <summary>The second label players filter on, or null.</summary>
        public string Map { get; private set; }

        /// <summary>The newest search for players to fill free seats, whatever became of it; null when none was started.</summary>
        public FlockReplacementSearch ReplacementSearch { get; private set; }

        /// <summary>The game's own data on the session, as the host last set it. Read one value with <see cref="TryGetData{T}"/>.</summary>
        public IReadOnlyDictionary<string, object> Data { get; private set; }

        /// <summary>How to reach the host, or null until the host publishes it. When hosting moves it is cleared until the new host publishes; <see cref="ConnectionChanged"/> is raised both times.</summary>
        public FlockMultiplayerSessionConnection Connection { get; private set; }

        /// <summary>Why the session ended (a <see cref="FlockMultiplayerSessionEndReason"/> value, or a reason the server added), or null while it lasts.</summary>
        public string EndReason => _endReason ?? (SignInNumber != _owner.CurrentSignInNumber ? FlockMultiplayerSessionEndReason.SignedOut : null);

        /// <summary>True once the session is no longer the player's here; its calls are then refused.</summary>
        public bool HasEnded => EndReason != null;

        /// <summary>The seated players changed.</summary>
        public event Action PlayersChanged;

        /// <summary>Another player hosts the session now.</summary>
        public event Action HostChanged;

        /// <summary>The host published how to reach it or published again, or hosting moved and the address was cleared.</summary>
        public event Action ConnectionChanged;

        /// <summary>The host changed the session: <see cref="Public"/>, <see cref="OpenToNewPlayers"/>, <see cref="Mode"/>, <see cref="Map"/>, <see cref="MaxPlayers"/>, <see cref="Data"/> or <see cref="JoinCode"/>.</summary>
        public event Action SettingsChanged;

        /// <summary><see cref="ReplacementSearch"/> changed: it started, filled a seat, or stopped searching.</summary>
        public event Action ReplacementSearchChanged;

        /// <summary>The session stopped being the player's, raised once with the reason. Not raised when Flock shuts down or the game quits.</summary>
        public event Action<string> Ended;

        /// <summary>Raised on the main thread when this device's address on Flock's relay for the session stopped working mid-session (the reason a <see cref="FlockRelayFailure"/> value, such as relay_lost): connections through it are gone. Shut the netcode down and call StartNetcodeAsync again to open another. Not raised when the session ends.</summary>
        public event Action<string> RelayLost;

        internal int SignInNumber { get; }
        internal string PlayerId => _playerId;
        internal string EndReasonSet => _endReason;
        internal int HostEpoch { get; private set; }
        internal int ConnectionEpoch { get; private set; }
        // How often to heartbeat, as the server says for the game's timeouts.
        internal TimeSpan HeartbeatInterval { get; private set; }
        // Each seated player's address on the relay, as its seat says: the host reads every seat's, a player only its own.
        internal IReadOnlyDictionary<string, FlockRelayPeer> SeatRelayAddresses { get; private set; }

        /// <summary>Reads one <see cref="Data"/> value as <typeparamref name="T"/>. False when the key is absent or the value cannot become a T.</summary>
        public bool TryGetData<T>(string key, out T value) => FlockJsonValues.TryRead(Data, key, out value);

        /// <summary>Gives up the player's seat. If the server says the player is already out, that counts as leaving. When the host leaves, the longest seated of the others hosts.</summary>
        public Task LeaveAsync(CancellationToken cancellationToken = default) => _owner.LeaveAsync(this, cancellationToken);

        /// <summary>Ends the session for every player. Host only.</summary>
        public Task EndAsync(CancellationToken cancellationToken = default) => _owner.EndAsync(this, cancellationToken);

        /// <summary>Hands hosting to another seated player, who then publishes their own connection. Host only.</summary>
        public Task MakeHostAsync(string playerId, CancellationToken cancellationToken = default) => _owner.MakeHostAsync(this, playerId, cancellationToken);

        /// <summary>Changes what <paramref name="settings"/> sets and leaves the rest. The other players' games hear <see cref="SettingsChanged"/> within seconds. Host only.</summary>
        public Task UpdateAsync(FlockMultiplayerSessionSettings settings, CancellationToken cancellationToken = default) => _owner.UpdateAsync(this, settings, cancellationToken);

        /// <summary>Removes a player, who cannot join this session again; their session ends as <c>kicked</c>. A netcode StartNetcodeAsync started disconnects them at once. Host only; the host cannot remove themselves.</summary>
        public Task KickAsync(string playerId, CancellationToken cancellationToken = default) => _owner.KickAsync(this, playerId, cancellationToken);

        /// <summary>Replaces <see cref="JoinCode"/>: the old code stops working at once, and players already seated keep their seats. Host only.</summary>
        public Task NewJoinCodeAsync(CancellationToken cancellationToken = default) => _owner.NewJoinCodeAsync(this, cancellationToken);

        /// <summary>Fills the free seats of a session matchmaking made, with players searching in the same queue; <see cref="ReplacementSearch"/> follows it. Asking while one is open changes nothing. Host only.</summary>
        /// <param name="timeLimitSeconds">How long to search, from 15 to 3600 seconds; 0 takes the queue's own search time.</param>
        public Task FindReplacementPlayersAsync(int timeLimitSeconds = 0, CancellationToken cancellationToken = default)
            => _owner.FindReplacementPlayersAsync(this, timeLimitSeconds, cancellationToken);

        /// <summary>Stops the search <see cref="FindReplacementPlayersAsync"/> started; players it already seated stay. A search that is already over counts as stopped, and a start that was waiting to be sent again ends as cancelled. Host only.</summary>
        public Task StopFindingReplacementPlayersAsync(CancellationToken cancellationToken = default) => _owner.StopFindingReplacementPlayersAsync(this, cancellationToken);

        /// <summary>Raised once with the id of each player a reading shows removed, for the netcode running for the session.</summary>
        internal event Action<string> PlayerKicked;
        private readonly HashSet<string> _toldKicked = new HashSet<string>(StringComparer.Ordinal);

        // Told from the readings, not the kick's own answer: that one can be lost, and the player must not stay connected.
        internal void TellPlayersKicked(SessionRecord session)
        {
            if (session.Participants == null)
                return;
            foreach (SessionParticipantRecord participant in session.Participants)
            {
                if (participant.Status == SessionWireValues.SeatKicked && participant.PlayerId != null && _toldKicked.Add(participant.PlayerId))
                    PlayerKicked?.Invoke(participant.PlayerId);
            }
        }

        /// <summary>Says how to reach the host: a mode (32 characters at most) and the values it needs; under 4 KB in all. Replaces what was published before. Host only.</summary>
        public Task PublishConnectionAsync(string mode, IReadOnlyDictionary<string, object> values = null, CancellationToken cancellationToken = default)
            => _owner.PublishConnectionAsync(this, mode, values, cancellationToken);

        /// <summary>Publishes how to reach this device directly on <paramref name="port"/>: its public address (one request to the STUN server Flock lists) or, when that is unknown, its LAN address. Host only; not in a web player. Outside a LAN, players reach it only when the port is forwarded to this device.</summary>
        public Task PublishDirectConnectionAsync(int port, CancellationToken cancellationToken = default)
            => _owner.PublishDirectConnectionAsync(this, port, cancellationToken);

        /// <summary>Waits until the host has published how to reach it and returns <see cref="Connection"/>; null when <paramref name="timeout"/> passes first, when the session ends (<see cref="EndReason"/> says which), or when hosting moves to this player, whose game then hosts (<see cref="IsHost"/>). Reads the session every 2 s while it waits.</summary>
        public Task<FlockMultiplayerSessionConnection> WaitForConnectionAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
            => _owner.WaitForConnectionAsync(this, timeout, cancellationToken);

        /// <summary>A token proving the player holds a seat, to send the host when connecting; good for 60 s.</summary>
        public Task<FlockMultiplayerSessionJoinToken> RequestJoinTokenAsync(CancellationToken cancellationToken = default) => _owner.RequestJoinTokenAsync(this, cancellationToken);

        /// <summary>Checks a token a connecting player sent and returns that player's id; refused with <c>MultiplayerInvalidJoinToken</c> when it is not good for this session. Host only.</summary>
        public Task<string> VerifyJoinTokenAsync(string token, CancellationToken cancellationToken = default) => _owner.VerifyJoinTokenAsync(this, token, cancellationToken);

        /// <summary>This player's address on Flock's relay for the session, on the first relay Flock lists that answers, opened once and closed when the session ends; fails with a <see cref="FlockRelayException"/> naming why.</summary>
        internal Task<FlockRelayConnection> OpenRelayAsync(CancellationToken cancellationToken = default) => _owner.OpenRelayAsync(this, null, cancellationToken);

        /// <summary>As <see cref="OpenRelayAsync"/>, on the relay server named "name:port" (the one the host uses).</summary>
        internal Task<FlockRelayConnection> OpenRelayOnAsync(string server, CancellationToken cancellationToken = default) => _owner.OpenRelayAsync(this, server, cancellationToken);

        /// <summary>Publishes this device's address on the relay, and with <paramref name="withDirectAddresses"/> also how players on its network reach it on <paramref name="port"/>. Host only.</summary>
        internal Task PublishRelayConnectionAsync(FlockRelayConnection relay, int port, bool withDirectAddresses, CancellationToken cancellationToken = default)
            => _owner.PublishRelayConnectionAsync(this, relay, port, withDirectAddresses, cancellationToken);

        /// <summary>Publishes this player's address on the relay for its own seat, so the host's relay lets it in; skipped when the seat already says it.</summary>
        internal Task PublishSeatRelayAddressAsync(FlockRelayConnection relay, CancellationToken cancellationToken = default)
            => _owner.PublishSeatRelayAddressAsync(this, relay, cancellationToken);

        /// <summary>What a newer reading changed, raised by the owner once the SDK's own state follows the reading.</summary>
        internal readonly struct ReadingChanges
        {
            internal ReadingChanges(bool players, bool host, bool connection, bool settings, bool replacementSearch)
            {
                Players = players;
                Host = host;
                Connection = connection;
                Settings = settings;
                ReplacementSearch = replacementSearch;
            }

            internal bool Players { get; }
            internal bool Host { get; }
            internal bool Connection { get; }
            internal bool Settings { get; }
            internal bool ReplacementSearch { get; }
        }

        // Takes a newer reading of the session and says what it changed; nothing is raised until the owner calls RaiseChanges.
        internal ReadingChanges TakeNewerReading(SessionRecord session)
        {
            bool playersChanged = !SamePlayers(SeatedPlayers(session));
            bool hostChanged = session.HostEpoch != HostEpoch || !string.Equals(session.HostPlayerId, HostPlayerId, StringComparison.Ordinal);
            bool connectionEpochMoved = session.ConnectionEpoch != ConnectionEpoch;
            bool hadConnection = Connection != null;
            (bool, bool, string, string, int, string) settingsBefore = SettingsNow();
            IReadOnlyDictionary<string, object> dataBefore = Data;
            FlockReplacementSearch searchBefore = ReplacementSearch;
            CopyFrom(session);
            bool settingsChanged = !settingsBefore.Equals(SettingsNow()) || !FlockJsonValues.Same(dataBefore, Data);
            // A publish moves the epoch; hosting moving on clears the address without moving it.
            bool connectionChanged = connectionEpochMoved || hadConnection != (Connection != null);
            return new ReadingChanges(playersChanged, hostChanged, connectionChanged, settingsChanged, !FlockReplacementSearch.Same(searchBefore, ReplacementSearch));
        }

        private (bool, bool, string, string, int, string) SettingsNow() => (Public, OpenToNewPlayers, Mode, Map, MaxPlayers, JoinCode);

        // A handler that signs out or shuts Flock down ends it: nothing more of that reading is told.
        internal void RaiseChanges(ReadingChanges changes)
        {
            if (changes.Players)
                FlockEvents.InvokeEach(PlayersChanged, $"{nameof(FlockMultiplayerSession)}.{nameof(PlayersChanged)}");
            if (changes.Host && !HasEnded)
                FlockEvents.InvokeEach(HostChanged, $"{nameof(FlockMultiplayerSession)}.{nameof(HostChanged)}");
            if (changes.Connection && !HasEnded)
                FlockEvents.InvokeEach(ConnectionChanged, $"{nameof(FlockMultiplayerSession)}.{nameof(ConnectionChanged)}");
            if (changes.Settings && !HasEnded)
                FlockEvents.InvokeEach(SettingsChanged, $"{nameof(FlockMultiplayerSession)}.{nameof(SettingsChanged)}");
            if (changes.ReplacementSearch && !HasEnded)
                FlockEvents.InvokeEach(ReplacementSearchChanged, $"{nameof(FlockMultiplayerSession)}.{nameof(ReplacementSearchChanged)}");
        }

        // The last reading of a session that has ended for the player: kept for what it says, without raising changes.
        internal void TakeFinalReading(SessionRecord session) => CopyFrom(session);

        // The session's relay connection: one at a time, opened by the sessions owner, closed when the session ends.
        internal Task<FlockRelayConnection> RelayOpening { get; set; }
        // The server the opening was asked for; null when any server Flock lists would do.
        internal string RelayServerAsked { get; set; }
        internal FlockRelayConnection Relay { get; set; }
        private CancellationTokenSource _relayStop;
        // The relay RelayLost was raised for, so each lost relay is told of once.
        private FlockRelayConnection _relayToldLost;

        /// <summary>Raises <see cref="RelayLost"/> once for a relay that stopped by itself (one the SDK closed has no failure reason); from the game's frames.</summary>
        internal void TellIfTheRelayWasLost()
        {
            // An ended session holds no relay: End lets it go before anyone hears of the end.
            FlockRelayConnection relay = Relay;
            if (relay == null || relay == _relayToldLost || !relay.HasStopped || relay.FailureReason == null)
                return;
            _relayToldLost = relay;
            FlockEvents.InvokeEach(RelayLost, relay.FailureReason, $"{nameof(FlockMultiplayerSession)}.{nameof(RelayLost)}");
        }

        /// <summary>Cancelled when the session ends, which stops a relay still opening.</summary>
        internal CancellationToken RelayStopToken => (_relayStop ?? (_relayStop = new CancellationTokenSource())).Token;

        internal void End(string reason, bool raise)
        {
            _endReason = reason;
            // The relay is given back before anyone hears of the end, so a handler finds it closed; an ended session keeps none of it.
            _relayStop?.Cancel();
            Relay?.Close();
            Relay = null;
            RelayOpening = null;
            RelayServerAsked = null;
            if (raise)
                FlockEvents.InvokeEach(Ended, reason, $"{nameof(FlockMultiplayerSession)}.{nameof(Ended)}");
        }

        private static List<FlockMultiplayerSessionPlayer> SeatedPlayers(SessionRecord session)
        {
            List<FlockMultiplayerSessionPlayer> seated = new List<FlockMultiplayerSessionPlayer>();
            if (session.Participants != null)
            {
                foreach (SessionParticipantRecord participant in session.Participants)
                {
                    if (participant.Status == SessionWireValues.SeatJoined)
                        seated.Add(new FlockMultiplayerSessionPlayer(participant.PlayerId, participant.Team ?? 0));
                }
            }
            return seated;
        }

        private void CopyFrom(SessionRecord session)
        {
            JoinCode = session.JoinCode;
            HostPlayerId = session.HostPlayerId;
            HostEpoch = session.HostEpoch;
            MaxPlayers = session.MaxPlayers;
            Data = FlockJsonValues.ReadOnlyCopy(session.Data);
            Public = FlockMultiplayerSessionSettings.IsPublic(session.Visibility);
            OpenToNewPlayers = session.Joinable ?? true;
            Mode = session.Mode;
            Map = session.Map;
            ReplacementSearch = session.ReplacementSearch == null ? null : new FlockReplacementSearch(session.ReplacementSearch);
            Players = SeatedPlayers(session).AsReadOnly();

            Dictionary<string, FlockRelayPeer> seatRelays = new Dictionary<string, FlockRelayPeer>();
            if (session.Participants != null)
            {
                foreach (SessionParticipantRecord participant in session.Participants)
                {
                    if (participant.PlayerId != null && participant.Status == SessionWireValues.SeatJoined
                        && RelayConnectionValues.TryReadRelayAddress(participant.ConnectionInfo, out FlockRelayPeer address))
                        seatRelays[participant.PlayerId] = address;
                }
            }
            SeatRelayAddresses = seatRelays;

            ConnectionEpoch = session.ConnectionEpoch;
            HeartbeatInterval = session.HeartbeatIntervalSeconds > 0 ? TimeSpan.FromSeconds(session.HeartbeatIntervalSeconds.Value) : HeartbeatWhenNoneIsGiven;
            // The server blanks the address for a player without a seat, and sends none before the host first publishes.
            Connection = session.ConnectionInfo != null && session.ConnectionInfo.TryGetValue("mode", out object mode)
                ? new FlockMultiplayerSessionConnection(mode as string, FlockJsonValues.ReadOnlyCopy(session.ConnectionInfo), _owner.DirectAddresses, SignInNumber)
                : null;
        }

        private bool SamePlayers(IReadOnlyList<FlockMultiplayerSessionPlayer> seated)
        {
            if (Players.Count != seated.Count)
                return false;
            for (int i = 0; i < seated.Count; i++)
            {
                if (!string.Equals(Players[i].PlayerId, seated[i].PlayerId, StringComparison.Ordinal) || Players[i].Team != seated[i].Team)
                    return false;
            }
            return true;
        }
    }

    /// <summary>The server's words for a seat and for a session that is over.</summary>
    internal static class SessionWireValues
    {
        internal const string SeatJoined = "joined";
        internal const string SeatDropped = "dropped";
        internal const string SeatKicked = "kicked";
        internal const string SessionEnded = "ended";
    }
}
