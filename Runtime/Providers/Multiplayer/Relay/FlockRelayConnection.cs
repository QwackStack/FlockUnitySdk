using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Flock.Logging;
using static System.FormattableString;

namespace Flock.Providers
{
    /// <summary>One address on Flock's relay for one session, reached over UDP, TCP or TLS and kept alive on a thread of its own; it hands raw packets over without waiting on the relay or making garbage.</summary>
    // The connection's life and its thread; requests in FlockRelayRequests, renewals in FlockRelayRenewals, packets in FlockRelayPackets.
    internal sealed class FlockRelayConnection
    {
        /// <summary>The most bytes one packet may carry, the most Unity Transport sends in one.</summary>
        internal const int MostBytesInAPacket = FlockRelayPackets.MostBytesInAPacket;
        private const int LongestPollMicroseconds = 20000;

        private const int StateOpening = 0;
        private const int StateOpen = 1;
        private const int StateClosed = 2;
        private const int StateFailed = 3;

        /// <summary>How long the relay's steps may take and how often it is renewed; a test shortens them.</summary>
        internal sealed class Timing
        {
            internal TimeSpan NameLookUpWait = TimeSpan.FromSeconds(5);
            internal TimeSpan AnswerWait = TimeSpan.FromSeconds(5);
            // A relay server may answer only some of a device's ports, so the reservation is made from one of this many sockets it answered, a round at a time.
            internal int SocketsTriedAtOnce = 8;
            internal int RoundsOfSocketsTried = 3;
            internal TimeSpan SocketRoundWait = TimeSpan.FromSeconds(1);
            // How long a TCP connection, and a TLS handshake after it, may take.
            internal TimeSpan ConnectWait = TimeSpan.FromSeconds(5);
            // The next way in to the relay starts once the one before it failed or has had this long to open, so a way a network blocks costs this rather than its own waits.
            internal TimeSpan NextWayAfter = TimeSpan.FromSeconds(2);
            // As NextWayAfter, for another port of the same transport and family (UDP on 443 after 3478): a network blocks them alike more often than not.
            internal TimeSpan NextPortAfter = TimeSpan.FromSeconds(0.5);
            // The reservation is renewed at half the time the relay grants, and at least this often.
            internal TimeSpan LongestBetweenReservationRenewals = TimeSpan.FromMinutes(4);
            internal TimeSpan RenewOpeningsEvery = TimeSpan.FromMinutes(4);
            internal TimeSpan RenewChannelsEvery = TimeSpan.FromMinutes(8);
            internal TimeSpan RetryRenewalAfter = TimeSpan.FromSeconds(15);
            // The relay is asked this often (a binding request), whatever else goes: the game's packets need no answer, so they say nothing of whether the relay still hears this device, and the ask keeps the way to the relay open through a router too.
            internal TimeSpan AskTheRelayEvery = TimeSpan.FromSeconds(15);
            // A relay that answered the asks and has answered nothing for this long is lost: this device's packets no longer reach it (a router that moved it to another port, a network that changed), though the relay's may still arrive.
            internal TimeSpan RelayLostWhenSilent = TimeSpan.FromSeconds(45);
            // How long the relay keeps an opening and a channel without a renewal, as the standard sets them.
            internal TimeSpan OpeningLasts = TimeSpan.FromMinutes(5);
            internal TimeSpan ChannelLasts = TimeSpan.FromMinutes(10);
            // How long a closed connection waits for the release's answer, to send it again when the relay's nonce went stale.
            internal TimeSpan ReleaseAnswerWait = TimeSpan.FromSeconds(1);
            internal Func<string, Task<IPAddress[]>> NameLookUpForTesting;
        }

        private readonly FlockRelayLogin _login;
        private readonly Timing _timing;
        private readonly IFlockLogger _logger;
        private readonly FlockRelaySocket _socket;
        private readonly FlockRelayRequests _requests;
        private readonly FlockRelayPackets _packets;
        private readonly FlockRelayRenewals _renewals;
        private readonly Thread _thread;
        private readonly TaskCompletionSource<bool> _opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _state = StateOpening;
        private int _stopping;
        // Set once a stop has sent what it sends; only then may the relay thread close the socket.
        private int _stopSettled;
        private volatile string _failureReason;
        private FlockRelayPeer _address;
        // When the socket closes whatever the release's answer.
        private long _closeSocketAt;

        // Handed from the game's threads to the relay thread; under _gate.
        private readonly object _gate = new object();
        private readonly List<FlockRelayRequest> _handedOver = new List<FlockRelayRequest>();
        private readonly List<TaskCompletionSource<bool>> _callersWaiting = new List<TaskCompletionSource<bool>>();
        // Openings asked and not yet answered, so a second caller waits for the first; and IPs the relay refused, not asked again.
        private readonly Dictionary<uint, Task> _openingsAsked = new Dictionary<uint, Task>();
        private readonly HashSet<uint> _openingsRefused = new HashSet<uint>();
        // The seated players' IPs at the latest reading, and openings of players who left, given up for new ones.
        private HashSet<uint> _seated;
        private readonly HashSet<uint> _openingsLetGo = new HashSet<uint>();

        // The relay thread's own.
        private byte[] _received;

        private FlockRelayConnection(FlockRelayLogin login, IPEndPoint server, FlockRelaySocket socket, Timing timing, IFlockLogger logger)
        {
            _login = login;
            _timing = timing;
            _logger = logger;
            ServerEndpoint = server;
            _socket = socket;
            _requests = new FlockRelayRequests(login, _socket, timing);
            _packets = new FlockRelayPackets(_socket);
            _renewals = new FlockRelayRenewals(_requests, _packets, timing, logger, Lose);
            _handedOver.Add(new FlockRelayRequest(FlockRelayWire.AllocateMethod, Reserved,
                new KeyValuePair<ushort, byte[]>(FlockRelayWire.RequestedTransportAttribute, FlockRelayWire.UdpTransportValue())));
            _thread = new Thread(Run) { IsBackground = true, Name = RelayThreadName };
            _thread.Start();
        }

        internal const string RelayThreadName = "Flock relay";

        /// <summary>This player's address on the relay; the host publishes it, and players send to it.</summary>
        internal FlockRelayPeer Address => _address;

        /// <summary>The relay server's address and the port of the way in; over UDP it also answers a STUN request with the address it saw the request come from, at least from the ports it answers at all.</summary>
        internal IPEndPoint ServerEndpoint { get; }

        /// <summary>The STUN servers Flock listed with the login, looked up; a direct link asks them as well as the relay server where it sees the link's socket. Set before the connection is handed out.</summary>
        internal IReadOnlyList<IPEndPoint> StunServers { get; set; } = new IPEndPoint[0];

        /// <summary>True while a bridge hears what arrives, rather than the store <see cref="TryReceive"/> reads.</summary>
        internal bool HandsArrivalsOver => _packets.HandsArrivalsOver;

        internal bool IsOpen => Volatile.Read(ref _state) == StateOpen;

        /// <summary>True once closed or failed; nothing more is sent.</summary>
        internal bool HasStopped => Volatile.Read(ref _state) >= StateClosed;

        /// <summary>One of <see cref="FlockRelayFailure"/>'s reasons once the relay failed or was lost; null while it works and after a plain close.</summary>
        internal string FailureReason => _failureReason;

        /// <summary>Packets that arrived while <see cref="MostBytesInAPacket"/>-byte room for 256 was full, or that were larger.</summary>
        internal long PacketsDropped => _packets.PacketsDropped;

        /// <summary>Packets sent on through the relay: channel frames and send indications.</summary>
        internal long PacketsSent => _packets.PacketsSent;

        /// <summary>Realms and nonces the relay handed over to sign with: its login challenge, then each stale nonce answered.</summary>
        internal int NoncesTakenForTesting => _requests.NoncesTaken;

        /// <summary>The relay server this address is on, as "name:port" from the login Flock minted; players reserve on the server the host uses, by any way in to it.</summary>
        internal string Server => _login.ToString();

        /// <summary>How this connection reaches the relay server: UDP, or TCP or TLS on a network that blocks UDP to it.</summary>
        internal FlockRelayTransport Transport => _login.Transport;

        /// <summary>True when the relay server is reached at its IPv6 address, for a network with IPv6 alone.</summary>
        internal bool OverIpv6 => _login.OverIpv6;

        /// <summary>The way in as a message names it, such as "turn.example.com:5349 over TLS".</summary>
        internal string Way => _login.Way;

        internal int LocalPortForTesting => _socket.LocalPort;

        internal AddressFamily SocketFamilyForTesting => _socket.FamilyForTesting;


        /// <summary>Whether the block arrived packets wait in has been made, which happens when the first one is kept.</summary>
        internal bool KeepsPacketsForTesting => _packets.KeepsPacketsForTesting;

        /// <summary>Reserves an address on the relay with this login, by its way in; fails with a <see cref="FlockRelayException"/> naming why. Cancelling closes it.</summary>
        internal static async Task<FlockRelayConnection> OpenAsync(FlockRelayLogin login, Timing timing, IFlockLogger logger, CancellationToken cancellationToken)
        {
            AddressFamily family = login.OverIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
            IPAddress server = await FlockNameLookup.FindAsync(login.Host, family, timing.NameLookUpWait, timing.NameLookUpForTesting, cancellationToken);
            if (server == null)
                throw new FlockRelayException(FlockRelayFailure.Unreachable, Invariant($"The relay server's name {login.Host} gave no {(login.OverIpv6 ? "IPv6" : "IPv4")} address within {timing.NameLookUpWait.TotalSeconds:0.#} s"));
            IPEndPoint endpoint = new IPEndPoint(server, login.Port);
            FlockRelaySocket socket = login.Transport == FlockRelayTransport.Udp
                ? await OpenUdpAsync(login, endpoint, timing, cancellationToken)
                : await OpenStreamAsync(login, endpoint, timing, cancellationToken);
            FlockRelayConnection connection;
            try
            {
                connection = new FlockRelayConnection(login, endpoint, socket, timing, logger);
            }
            catch
            {
                socket.Close();
                throw;
            }
            using (cancellationToken.Register(connection.Close))
                await connection._opened.Task;
            if (cancellationToken.IsCancellationRequested)
            {
                connection.Close();
                throw new OperationCanceledException(cancellationToken);
            }
            return connection;
        }

        // Reserved from a socket the server answered; when none was, from a new one as before, and the reservation's own wait judges the server.
        private static async Task<FlockRelaySocket> OpenUdpAsync(FlockRelayLogin login, IPEndPoint endpoint, Timing timing, CancellationToken cancellationToken)
        {
            Socket answered = await Task.Run(() => FlockRelayUdpSocket.FindOneTheServerAnswers(endpoint, timing.SocketsTriedAtOnce, timing.RoundsOfSocketsTried, timing.SocketRoundWait, cancellationToken));
            try
            {
                return answered != null ? new FlockRelayUdpSocket(answered) : new FlockRelayUdpSocket(endpoint);
            }
            catch (SocketException failure)
            {
                answered?.Close();
                throw new FlockRelayException(FlockRelayFailure.Unreachable, $"No way to send to the relay at {login.Way}: {failure.SocketErrorCode}", failure);
            }
        }

        // A connection the relay accepted, and over TLS a certificate the platform trusts for the relay's name, each within the connect wait.
        private static async Task<FlockRelaySocket> OpenStreamAsync(FlockRelayLogin login, IPEndPoint endpoint, Timing timing, CancellationToken cancellationToken)
        {
            try
            {
                return await Task.Run(() => FlockRelayStreamSocket.Open(endpoint, login.Host, login.Transport == FlockRelayTransport.Tls, timing.ConnectWait, cancellationToken));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception failure)
            {
                throw new FlockRelayException(FlockRelayFailure.Unreachable, $"The relay at {login.Way} {WhyNoConnection(failure, timing)}.", failure);
            }
        }

        private static string WhyNoConnection(Exception failure, Timing timing)
        {
            SocketException socketFailure = failure as SocketException ?? failure.InnerException as SocketException;
            if (socketFailure?.SocketErrorCode == SocketError.TimedOut)
                return Invariant($"did not answer within {timing.ConnectWait.TotalSeconds:0.#} s");
            if (socketFailure?.SocketErrorCode == SocketError.ConnectionRefused)
                return "refused the connection";
            if (failure is AuthenticationException)
                return $"showed a certificate this device does not trust ({FlockExceptionText.OneLineMessageOf(failure)}); a network that inspects encrypted traffic does this";
            return $"could not be connected to ({failure.GetType().Name}: {FlockExceptionText.OneLineMessageOf(failure)})";
        }

        /// <summary>Lets packets in from, and out to, every relay address sharing the IP of the host's relay address. The host and every player call it with the host's address; the relay renews it until closed.</summary>
        internal Task OpenToHostAsync(FlockRelayPeer hostAddress, CancellationToken cancellationToken = default) => OpenToAsync(hostAddress, cancellationToken);

        /// <summary>Lets packets in from, and out to, every relay address sharing <paramref name="address"/>'s IP, renewed until closed: the host's address for everyone, and each seated player's for the host, since a relay may give each address an IP of its own. A call for an IP being asked waits for that request; one the relay refused is refused again without asking.</summary>
        internal Task OpenToAsync(FlockRelayPeer address, CancellationToken cancellationToken = default)
        {
            if (!IsOpen)
                return Task.FromException(NotOpen());
            uint ip = address.Address;
            if (_packets.IsOpenedTo(ip))
                return Task.CompletedTask;
            Task asked;
            lock (_gate)
            {
                if (HasStopped)
                    return Task.FromException(NotOpen());
                if (_openingsRefused.Contains(ip))
                    return Task.FromException(new FlockRelayException(FlockRelayFailure.OpenRefused, $"The relay refused to open to {address.Ip} before."));
                if (!_openingsAsked.TryGetValue(ip, out asked))
                {
                    int most = MostOpeningsForTesting ?? MostOpenings;
                    if (_packets.OpeningsCount - _openingsLetGo.Count + _openingsAsked.Count >= most && !LetAnOpeningGo())
                    {
                        // Remembered as a refusal, so seats naming ever more addresses cannot make the relay renew openings without end.
                        _openingsRefused.Add(ip);
                        return Task.FromException(new FlockRelayException(FlockRelayFailure.OpenRefused, $"This relay address already lets in {most} IPs, the most it does; {address.Ip} is not let in."));
                    }
                    TaskCompletionSource<bool> done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    FlockRelayRequest request = new FlockRelayRequest(FlockRelayWire.CreatePermissionMethod, (code, words, answer) => Opened(ip, code, words, done),
                        new KeyValuePair<ushort, byte[]>(FlockRelayWire.XorPeerAddressAttribute, FlockRelayWire.AddressValue(new FlockRelayPeer(ip, 0))));
                    _callersWaiting.Add(done);
                    _handedOver.Add(request);
                    asked = done.Task;
                    _openingsAsked[ip] = asked;
                }
            }
            return WaitAsync(asked, cancellationToken);
        }

        /// <summary>Where the session's seated players are: an opening to anyone else may be given up for a new player once the most are open.</summary>
        internal void SeatedPlayersAreAt(IEnumerable<FlockRelayPeer> addresses)
        {
            HashSet<uint> seated = new HashSet<uint>();
            foreach (FlockRelayPeer address in addresses)
                seated.Add(address.Address);
            lock (_gate)
                _seated = seated;
        }

        // Under _gate. Gives up the oldest opening to a player with no seat; false when there is none. Only once the most are open: a player
        // whose seat was dropped may still be playing.
        private bool LetAnOpeningGo()
        {
            if (_seated == null)
                return false;
            // One packets still go to on a channel comes last: its player lost the seat and may play on.
            foreach (bool evenWithAChannel in new[] { false, true })
            {
                foreach (uint ip in _packets.OpenedTo)
                {
                    if (ip != _address.Address && !_seated.Contains(ip) && (evenWithAChannel || !_packets.KeepsAChannelTo(ip)) && _openingsLetGo.Add(ip))
                        return true;
                }
            }
            return false;
        }

        /// <summary>The most IPs one relay address is opened to: one for each player a host's bridge takes, and the host's own.</summary>
        internal const int MostOpenings = FlockRelayBridge.MostPlayers + 1;

        /// <summary>Stands in for <see cref="MostOpenings"/>, so a test can reach it with a few addresses.</summary>
        internal static int? MostOpeningsForTesting;

        /// <summary>True while the relay lets packets in from <paramref name="address"/>'s IP.</summary>
        internal bool IsOpenTo(FlockRelayPeer address) => _packets.IsOpenedTo(address.Address);

        /// <summary>True once the relay refused to open to <paramref name="address"/>'s IP; it is not asked again.</summary>
        internal bool RefusedToOpenTo(FlockRelayPeer address)
        {
            lock (_gate)
                return _openingsRefused.Contains(address.Address);
        }

        /// <summary>Set by the sessions owner, on the main thread, once its often read for players joining through this relay was refused; not started again for it.</summary>
        internal bool ReadForPlayersRefused { get; set; }

        /// <summary>Openings asked and not answered yet.</summary>
        internal int OpeningsAskedForTesting
        {
            get
            {
                lock (_gate)
                    return _openingsAsked.Count;
            }
        }

        /// <summary>Sends one packet to <paramref name="to"/> through the relay; false when the relay is not open, the packet is empty or over <see cref="MostBytesInAPacket"/> bytes, or <paramref name="to"/>'s IP was never opened.</summary>
        internal bool Send(FlockRelayPeer to, byte[] data, int offset, int count) => IsOpen && _packets.Send(to, data, offset, count);

        /// <summary>Takes the oldest packet that arrived, copied into <paramref name="into"/> (at least <see cref="MostBytesInAPacket"/> bytes); false when none is waiting.</summary>
        internal bool TryReceive(byte[] into, out int count, out FlockRelayPeer from) => _packets.TryReceive(into, out count, out from);

        /// <summary>Packets to and from <paramref name="peer"/> ride on a relay channel (4 bytes each rather than 36), renewed until closed. Asked for the host by a player, and by the host for each player it let in.</summary>
        internal void KeepChannelTo(FlockRelayPeer peer) => _packets.WantChannel(peer);

        /// <summary>Stops renewing the channel to <paramref name="peer"/>, so the relay lets it lapse (TURN cannot unbind one); <see cref="KeepChannelTo"/> renews it again on the same number.</summary>
        internal void LetChannelGo(FlockRelayPeer peer) => _packets.LetChannelGo(peer);

        internal bool KeepsChannelToForTesting(FlockRelayPeer peer) => _packets.KeepsChannelTo(peer);

        /// <summary>The channel number packets to <paramref name="peer"/> go on now; 0 when none is bound.</summary>
        internal ushort ChannelNumberForTesting(FlockRelayPeer peer) => _packets.ChannelFor(peer);

        /// <summary>Hands every packet that arrives to <paramref name="receiver"/> on the relay thread, which must not wait; false when another receiver has them.</summary>
        internal bool HandArrivalsTo(Action<FlockRelayPeer, byte[], int, int> receiver) => _packets.HandArrivalsTo(receiver);

        /// <summary>Keeps arrivals for <see cref="TryReceive"/> again, if <paramref name="receiver"/> is the one they are handed to.</summary>
        internal void StopHandingArrivalsTo(Action<FlockRelayPeer, byte[], int, int> receiver) => _packets.StopHandingArrivalsTo(receiver);

        /// <summary>Releases the address on the relay (sent from the calling thread, so it goes out even while the game quits) and stops; a call still waiting ends as cancelled.</summary>
        internal void Close() => Stop(StateClosed, null, null);

        // ---- the relay thread ----

        private void Run()
        {
            try
            {
                _received = new byte[65536];
                while (true)
                {
                    if (Volatile.Read(ref _stopping) != 0)
                    {
                        // Stopped: only the release's answer is waited for, and the socket is this thread's to close.
                        if (Volatile.Read(ref _stopSettled) != 0 && (!_requests.ReleaseWaitingForAnswer || FlockRelayClock.Now() >= Interlocked.Read(ref _closeSocketAt)))
                            return;
                        if (_socket.WaitToRead(LongestPollMicroseconds))
                            ReadEverythingWaiting();
                        continue;
                    }
                    TakeHandedOver();
                    if (_socket.WaitToRead(LongestPollMicroseconds))
                        ReadEverythingWaiting();
                    string ended = _socket.EndedBecause;
                    if (ended != null)
                    {
                        // A stream the relay closed takes the reservation with it: told at once, not after the relay's silence.
                        if (Volatile.Read(ref _state) == StateOpening)
                            Fail(FlockRelayFailure.Unreachable, $"The relay at {_login.Way} stopped before it reserved an address: {ended}.");
                        else
                            Lose(ended);
                        continue;
                    }
                    // Any step may stop the relay (a refusal read, a request given up on, a renewal lapsed); nothing goes after that but the release.
                    long now = FlockRelayClock.Now();
                    _requests.SendAgainOrGiveUp(now);
                    _renewals.RenewDue(now);
                    _requests.AskTheRelay(now);
                    if (_requests.HasStoppedAnswering(now))
                        Lose($"the relay has answered nothing for {_timing.RelayLostWhenSilent.TotalSeconds:0} s, so this device no longer reaches it (the network or a router between them changed, or the relay stopped)");
                }
            }
            catch (ObjectDisposedException)
            {
                // Closed under it.
            }
            catch (Exception failure)
            {
                if (Volatile.Read(ref _stopping) == 0)
                    Lose($"the relay connection stopped working ({failure.GetType().Name}: {FlockExceptionText.OneLineMessageOf(failure)})");
            }
            finally
            {
                _socket.Close();
            }
        }

        private void TakeHandedOver()
        {
            List<FlockRelayRequest> requests = null;
            lock (_gate)
            {
                foreach (uint ip in _openingsLetGo)
                {
                    _packets.RemoveOpening(ip);
                    _renewals.LetOpeningGo(ip);
                }
                _openingsLetGo.Clear();
                if (_handedOver.Count > 0)
                {
                    requests = new List<FlockRelayRequest>(_handedOver);
                    _handedOver.Clear();
                }
            }
            // A new peer gets the next channel; its renewal, due at once, binds it.
            while (_packets.TryGiveNextChannel(out FlockRelayPeer peer, out ushort channel))
                _renewals.BindChannel(peer, channel, FlockRelayClock.Now());
            if (requests == null)
                return;
            foreach (FlockRelayRequest request in requests)
                _requests.Send(request);
        }

        private void ReadEverythingWaiting()
        {
            do
            {
                int length;
                try
                {
                    length = _socket.Receive(_received);
                }
                catch (SocketException failure) when (failure.SocketErrorCode == SocketError.ConnectionReset || failure.SocketErrorCode == SocketError.ConnectionRefused
                                                      || failure.SocketErrorCode == SocketError.WouldBlock)
                {
                    // An earlier packet met a closed port, or nothing was there after all; whether the relay answers is judged by the answer wait alone.
                    return;
                }
                if (length <= 0)
                    return;
                if (!_packets.TryTake(_received, length))
                    _requests.Take(_received, length);
            }
            while (_socket.HasMoreWaiting);
        }

        // ---- answers that change what is open ----

        private void Reserved(int code, string words, FlockRelayWire.Message answer)
        {
            if (code == 0)
            {
                if (!answer.TryGetAddress(FlockRelayWire.XorRelayedAddressAttribute, out FlockRelayPeer address))
                {
                    Fail(FlockRelayFailure.Refused, $"The relay at {_login.Way} answered with no IPv4 relay address.");
                    return;
                }
                _address = address;
                _renewals.KeepReservation(answer, FlockRelayClock.Now());
                if (Interlocked.CompareExchange(ref _state, StateOpen, StateOpening) == StateOpening)
                    _opened.TrySetResult(true);
                return;
            }
            if (code == FlockRelayRequests.NoAnswer)
                Fail(FlockRelayFailure.Unreachable, Invariant($"The relay at {_login.Way} did not answer within {_timing.AnswerWait.TotalSeconds:0.#} s."));
            // Some relays (Cloudflare's, measured) answer a wrong login with 400 once they named the realm to sign with.
            else if (code == 401 || code == 441 || (code == 400 && _requests.NoncesTaken > 0))
                Fail(FlockRelayFailure.WrongLogin, $"The relay at {_login.Way} refused the login Flock minted ({code} {words}).");
            else if (code == 486 || code == 508)
                Fail(FlockRelayFailure.Full, $"The relay at {_login.Way} has no room for another address ({code} {words}).");
            else
                Fail(FlockRelayFailure.Refused, $"The relay at {_login.Way} refused the reservation ({code} {words}).");
        }

        private void Opened(uint ip, int code, string words, TaskCompletionSource<bool> done)
        {
            // Opened before the request is forgotten, so a caller in between finds it open rather than asking again.
            if (code == 0 && _packets.AddOpening(ip))
                _renewals.KeepOpening(ip, FlockRelayClock.Now());
            lock (_gate)
            {
                _callersWaiting.Remove(done);
                _openingsAsked.Remove(ip);
                if (code == 403)
                    _openingsRefused.Add(ip);
            }
            if (code == 0)
            {
                done.TrySetResult(true);
                return;
            }
            string host = new FlockRelayPeer(ip, 0).Ip;
            if (code == FlockRelayRequests.NoAnswer)
                done.TrySetException(new FlockRelayException(FlockRelayFailure.Unreachable, Invariant($"The relay did not answer the opening to {host} within {_timing.AnswerWait.TotalSeconds:0.#} s.")));
            else if (code == 403)
                done.TrySetException(new FlockRelayException(FlockRelayFailure.OpenRefused, $"The relay refused to open to {host} ({code} {words})."));
            else
                done.TrySetException(new FlockRelayException(FlockRelayFailure.Refused, $"The relay refused the opening to {host} ({code} {words})."));
        }

        // ---- stopping ----

        private void Fail(string reason, string message) => Stop(StateFailed, reason, message);

        private void Lose(string what) => Stop(StateFailed, FlockRelayFailure.Lost, $"The relay connection to {_login.Way} was lost: {what}.");

        private void Stop(int finalState, string reason, string message)
        {
            if (Interlocked.Exchange(ref _stopping, 1) == 1)
                return;
            // The reason first, so a reader that sees the state stopped finds it; swapped in one step, so an answer can no longer open it.
            _failureReason = reason;
            bool wasOpen = Interlocked.Exchange(ref _state, finalState) == StateOpen;
            // Sending stops before the reservation is asked about: a signed reservation the relay thread is sending right now either
            // was marked asked (and is given back below) or finds the sending stopped and never goes.
            _requests.StopSending();
            // The release goes out from this thread at once, so it is sent even while the game quits; the relay thread closes the
            // socket once it is answered, or after a moment, sending it again if the relay's nonce went stale.
            if (_requests.ReservationAsked)
            {
                Interlocked.Exchange(ref _closeSocketAt, FlockRelayClock.Now() + FlockRelayClock.Ticks(_timing.ReleaseAnswerWait));
                _requests.Release();
            }
            Volatile.Write(ref _stopSettled, 1);
            if (reason != null && wasOpen)
                _logger.LogWarning($"{message}\nFix: {FlockRelayFailure.FixFor(reason)}");
            FlockRelayException failure = reason == null ? null : new FlockRelayException(reason, message);
            if (failure == null)
                _opened.TrySetCanceled();
            else
                _opened.TrySetException(failure);
            List<TaskCompletionSource<bool>> waiting;
            lock (_gate)
            {
                waiting = new List<TaskCompletionSource<bool>>(_callersWaiting);
                _callersWaiting.Clear();
            }
            foreach (TaskCompletionSource<bool> caller in waiting)
            {
                if (failure == null)
                    caller.TrySetCanceled();
                else
                    caller.TrySetException(failure);
            }
        }

        // Only a connection that has stopped is handed back not open: closed by its owner, or failed for a reason.
        private FlockRelayException NotOpen()
            => _failureReason != null
                ? new FlockRelayException(_failureReason, $"The relay connection stopped ({_failureReason}).")
                : new FlockRelayException(FlockRelayFailure.Closed, "The relay connection was closed.");

        // The caller may stop waiting; the request itself goes on, and what it opens is kept.
        private static async Task WaitAsync(Task work, CancellationToken cancellationToken)
        {
            FlockMultiplayerSessions.LetRun(work);
            if (!await FlockWaiting.FinishedBeforeGivenUpAsync(work, cancellationToken))
                throw new OperationCanceledException(cancellationToken);
            await work;
        }
    }
}
