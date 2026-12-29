using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Flock.Exceptions;
using Flock.Http;
using Flock.Providers;
using Flock.Tests.Support;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine.Profiling;
using UnityEngine.TestTools;

namespace Flock.Tests.PlayMode
{
    // The relay client against a TURN relay in memory on loopback (FakeRelayServer, coturn's answers as measured): reserving an
    // address, opening it to the host's relay address, packets both ways, renewals, each failure on its own reason, and a session's
    // relay given back when the session ends.
    public class FlockRelayTests
    {
        private const string A = "player-a";
        private const string B = "player-b";
        // A frame of the engine's own varies by a few samples (measured 11 to 15 with nothing sent), more on a busy CI runner; garbage per
        // packet adds 100 or more to a frame that sends 100, so this margin still sees it, and each control allocates 100 a frame.
        private const int EngineSamplesAFrameVaryBy = 50;
        private const int AllocationsAControlFrameMakes = 100;
        // A sending frame lasts as long as a game's at 60 a second: ten test-runner frames on a busy runner ended with most packets still
        // on their way (73 of 1000 taken over TCP, 2021.3 on CI, 2026-10-25).
        private const int AGamesFrameMilliseconds = 16;

        // Garbage per packet raises every sending frame; the engine alone raised one of ten to 8 on a busy machine (2021.3, 2026-10-15).
        private static int SecondNoisiestFrame(List<int> frames) => frames.OrderByDescending(count => count).ElementAt(1);

        private FakeRelayServer _relay;
        private RecordingFlockLogger _logger;
        private readonly List<FlockRelayConnection> _connections = new List<FlockRelayConnection>();
        private FlockTestClient _h;
        private FakeSessionServer _server;

        [SetUp]
        public void SetUp()
        {
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
            _relay = new FakeRelayServer();
            _logger = new RecordingFlockLogger();
        }

        [TearDown]
        public void TearDown()
        {
            FlockRelayRequests.BeforeASignedReservationGoesForTesting = null;
            FlockRelayRequests.AfterASignedReservationWentForTesting = null;
            FlockRelayRequests.WhileASignedReservationGoesForTesting = null;
            FlockRelayRequests.AfterTheReleaseGoesForTesting = null;
            foreach (FlockRelayConnection connection in _connections)
                connection.Close();
            _connections.Clear();
            _h?.Dispose();
            _h = null;
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
            _relay?.Dispose();
            _relay = null;
        }

        private FlockRelayLogin Login(string player) => new FlockRelayLogin("127.0.0.1", _relay.Port, "1760000000:game:" + player, "minted-for-the-test");

        // The SDK's own waits (5 s for an answer) unless a test shortens the one it proves: 2 s gave up now and then on CI's busy runner.
        private Task<FlockRelayConnection> Open(string player, FlockRelayConnection.Timing timing = null, CancellationToken cancellationToken = default)
            => FlockRelayConnection.OpenAsync(Login(player), timing ?? new FlockRelayConnection.Timing(), _logger, cancellationToken);

        private static IEnumerator Done(Task task, string what, float seconds = 10f) => FlockTestWait.Until(() => task.IsCompleted, what, seconds);

        // The seconds on the clock when the task ended, read on the thread that ended it rather than when a frame noticed.
        private static Task<double> SecondsWhenDone(Task task, Stopwatch clock) => task.ContinueWith(_ => clock.Elapsed.TotalSeconds, TaskContinuationOptions.ExecuteSynchronously);

        // Requests the relay saw under different transactions: a request sent again while its answer is on the way keeps its transaction.
        private static int Transactions(IEnumerable<FakeRelayServer.Seen> seen) => seen.Select(each => each.Transaction).Distinct().Count();

        private static IEnumerator RealSeconds(float seconds)
        {
            DateTime until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
                yield return null;
        }

        private static string ReasonOf(Task task)
        {
            Assert.IsTrue(task.IsFaulted, $"The call failed (it is {task.Status})");
            FlockRelayException failure = task.Exception.InnerException as FlockRelayException;
            Assert.IsNotNull(failure, $"Failed with a relay reason, not {task.Exception.InnerException?.GetType().Name}: {task.Exception.InnerException?.Message}");
            return failure.Reason;
        }

        private static bool Cancelled(Task task) => task.IsCanceled || (task.IsFaulted && task.Exception.InnerException is OperationCanceledException);

        private IEnumerator Opened(string player, List<FlockRelayConnection> into, FlockRelayConnection.Timing timing = null)
        {
            Task<FlockRelayConnection> opening = Open(player, timing);
            yield return Done(opening, $"{player}'s relay opened");
            Assert.IsFalse(opening.IsFaulted, $"Precondition: {player}'s relay opened ({opening.Exception?.InnerException?.Message})");
            into.Add(opening.Result);
            _connections.Add(opening.Result);
        }

        // A host and a player, each with a relay address, both opened to the host's.
        private IEnumerator HostAndPlayer(List<FlockRelayConnection> pair, FlockRelayConnection.Timing timing = null)
        {
            yield return Opened(A, pair, timing);
            yield return Opened(B, pair, timing);
            Task hostOpen = pair[0].OpenToHostAsync(pair[0].Address);
            Task playerOpen = pair[1].OpenToHostAsync(pair[0].Address);
            yield return Done(Task.WhenAll(hostOpen, playerOpen), "both opened to the host's relay address");
            Assert.IsFalse(hostOpen.IsFaulted || playerOpen.IsFaulted, "Precondition: both opened");
        }

        // Sends one packet and waits for it at the other end; the peer it was heard from.
        private static IEnumerator Delivered(FlockRelayConnection from, FlockRelayPeer to, FlockRelayConnection receiver, string text, List<FlockRelayPeer> heardFrom, float seconds = 10f)
        {
            byte[] payload = System.Text.Encoding.UTF8.GetBytes(text);
            Assert.IsTrue(from.Send(to, payload, 0, payload.Length), $"Sent \"{text}\"");
            byte[] buffer = new byte[FlockRelayConnection.MostBytesInAPacket];
            DateTime until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
            {
                while (receiver.TryReceive(buffer, out int count, out FlockRelayPeer peer))
                {
                    if (System.Text.Encoding.UTF8.GetString(buffer, 0, count) == text)
                    {
                        heardFrom.Add(peer);
                        yield break;
                    }
                }
                yield return null;
            }
            Assert.Fail($"\"{text}\" did not arrive within {seconds} s");
        }

        // ---- reserving an address ----

        [UnityTest]
        public IEnumerator Open_ReservesAnAddress_AfterAnsweringTheLoginChallenge()
        {
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);

            Assert.IsTrue(opened[0].IsOpen);
            Assert.AreEqual($"{FakeRelayServer.RelayIp}:50000", opened[0].Address.ToString(), "The relay address the relay answered");
            List<FakeRelayServer.Seen> asked = _relay.SeenRequests(FakeRelayServer.MethodAllocate);
            Assert.AreEqual(1, Transactions(asked.Where(seen => !seen.Signed)), "One unsigned reservation, challenged");
            Assert.AreEqual(1, Transactions(asked.Where(seen => seen.Signed)), "Then one signed with the login");
            Assert.IsFalse(asked[0].Signed, "The unsigned one first");
            Assert.AreEqual(1, _relay.Reservations);
        }

        [UnityTest]
        public IEnumerator Open_ALostRequest_IsSentAgainUnderItsTransaction()
        {
            _relay.DropNext(FakeRelayServer.MethodAllocate, 1);
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);

            List<FakeRelayServer.Seen> signed = _relay.SeenRequests(FakeRelayServer.MethodAllocate).Where(seen => seen.Signed).ToList();
            // Twice, or more when an answer is slow to come back on a busy machine.
            Assert.GreaterOrEqual(signed.Count, 2, "The signed reservation went again");
            Assert.AreEqual(1, Transactions(signed), "Under the same transaction, so the relay knows it for a repeat");
            Assert.AreEqual(1, _relay.Reservations, "One reservation, not two");
        }

        [UnityTest]
        public IEnumerator Open_SilentRelay_FailsUnreachable_AfterTheSocketRoundsAndTheAnswerWait()
        {
            _relay.Silent = true;
            // The give-up is the claim, so the answer wait is shortened to 2 s here.
            FlockRelayConnection.Timing timing = new FlockRelayConnection.Timing { AnswerWait = TimeSpan.FromSeconds(2), SocketRoundWait = TimeSpan.FromSeconds(0.3) };
            Stopwatch clock = Stopwatch.StartNew();
            Task<FlockRelayConnection> opening = Open(A, timing);
            Task<double> gaveUpAt = SecondsWhenDone(opening, clock);
            yield return Done(gaveUpAt, "the open gave up");

            Assert.AreEqual(FlockRelayFailure.Unreachable, ReasonOf(opening));
            Assert.That(gaveUpAt.Result, Is.InRange(2.7, 4.9), "Three 0.3 s rounds of sockets went unanswered, then the 2 s answer wait from a new socket");
            List<FakeRelayServer.Seen> asked = _relay.SeenRequests(FakeRelayServer.MethodAllocate);
            // A relay thread held up past a resend's time sends it late, and the next falls past the 2 s.
            Assert.That(asked.Count, Is.InRange(2, 3), "Sent at 0, 0.5 and 1.5 s before giving up at 2 s");
            Assert.AreEqual(1, Transactions(asked), "Every send under one transaction");
        }

        [UnityTest]
        public IEnumerator Open_NameLookUpThatNeverAnswers_FailsUnreachable_WithinItsWait()
        {
            FlockRelayConnection.Timing timing = new FlockRelayConnection.Timing { NameLookUpWait = TimeSpan.FromSeconds(0.5) };
            timing.NameLookUpForTesting = host => new TaskCompletionSource<System.Net.IPAddress[]>().Task;
            Stopwatch clock = Stopwatch.StartNew();
            Task<FlockRelayConnection> opening = FlockRelayConnection.OpenAsync(new FlockRelayLogin("relay.test", _relay.Port, "u", "p"), timing, _logger, CancellationToken.None);
            Task<double> gaveUpAt = SecondsWhenDone(opening, clock);
            yield return Done(gaveUpAt, "the open gave up");

            Assert.AreEqual(FlockRelayFailure.Unreachable, ReasonOf(opening));
            Assert.Less(gaveUpAt.Result, 2.0, "Given up at the lookup's own 0.5 s wait, not the 5 s a game's lookup gets");
        }

        [UnityTest]
        public IEnumerator Open_WrongPassword_FailsWrongLogin_WithoutAnotherTry()
        {
            _relay.Password = "not-what-flock-minted";
            Task<FlockRelayConnection> opening = Open(A);
            yield return Done(opening, "the open failed");

            Assert.AreEqual(FlockRelayFailure.WrongLogin, ReasonOf(opening));
            yield return RealSeconds(0.5f);
            List<FakeRelayServer.Seen> asked = _relay.SeenRequests(FakeRelayServer.MethodAllocate);
            Assert.AreEqual(1, Transactions(asked.Where(seen => seen.Signed)), "A refused login is not sent again");
            Assert.AreEqual(0, _relay.Reservations);
        }

        [UnityTest]
        public IEnumerator Open_RelayWithNoRoom_FailsFull()
        {
            _relay.RefuseReservationsWith = 486;
            Task<FlockRelayConnection> opening = Open(A);
            yield return Done(opening, "the open failed");
            Assert.AreEqual(FlockRelayFailure.Full, ReasonOf(opening));
        }

        [UnityTest]
        public IEnumerator Open_ABadRequestToASignedReservation_FailsWrongLogin()
        {
            // Cloudflare's relay answers a wrong password so (measured), rather than with 401.
            _relay.RefuseReservationsWith = 400;
            Task<FlockRelayConnection> opening = Open(A);
            yield return Done(opening, "the open failed");
            Assert.AreEqual(FlockRelayFailure.WrongLogin, ReasonOf(opening));
        }

        [UnityTest]
        public IEnumerator Open_RefusedForAnotherReason_FailsRefused()
        {
            _relay.RefuseReservationsWith = 442;
            Task<FlockRelayConnection> opening = Open(A);
            yield return Done(opening, "the open failed");
            Assert.AreEqual(FlockRelayFailure.Refused, ReasonOf(opening));
        }

        [UnityTest]
        public IEnumerator Open_StaleNonce_IsSentAgainWithTheNewNonce()
        {
            _relay.AnswerStaleNonce(1);
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);

            List<FakeRelayServer.Seen> signed = _relay.SeenRequests(FakeRelayServer.MethodAllocate).Where(seen => seen.Signed).ToList();
            Assert.AreEqual(2, Transactions(signed), "Signed once with the first nonce, then as a new request, not a repeat, with the one the 438 gave");
            Assert.AreEqual(2, opened[0].NoncesTakenForTesting, "The login challenge's nonce, then the 438's");
        }

        [UnityTest]
        public IEnumerator Open_StaleNonceEveryTime_GivesUp()
        {
            _relay.AnswerStaleNonce(-1);
            Task<FlockRelayConnection> opening = Open(A);
            yield return Done(opening, "the open gave up");

            Assert.AreEqual(FlockRelayFailure.Refused, ReasonOf(opening));
            yield return RealSeconds(0.5f);
            Assert.AreEqual(3, Transactions(_relay.SeenRequests(FakeRelayServer.MethodAllocate)), "The challenge and two nonces, then no more");
        }

        [UnityTest]
        public IEnumerator Open_AnAnswerTheRelayDidNotSign_IsNotBelieved()
        {
            _relay.ForgeNextReservation = true;
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);
            Assert.AreEqual($"{FakeRelayServer.RelayIp}:50000", opened[0].Address.ToString(), "The address the relay signed, not the one that came first");
        }

        [UnityTest]
        public IEnumerator Open_Cancelled_GivesTheReservationBack()
        {
            _relay.HoldReservationAnswers = true;
            CancellationTokenSource cancel = new CancellationTokenSource();
            Task<FlockRelayConnection> opening = Open(A, cancellationToken: cancel.Token);
            yield return FlockTestWait.Until(() => _relay.SeenRequests(FakeRelayServer.MethodAllocate).Any(seen => seen.Signed), "the signed reservation reached the relay");
            // The fake relay notes the request before it reserves the address, both on its own thread: wait for the reservation too.
            yield return FlockTestWait.Until(() => _relay.Reservations == 1, "Precondition: the relay holds an address whose answer is on hold");

            cancel.Cancel();
            yield return Done(opening, "the open ended");
            Assert.IsTrue(Cancelled(opening), $"The open ends as cancelled ({opening.Status})");
            yield return FlockTestWait.Until(() => _relay.Reservations == 0, "the address was given back");
            Assert.AreEqual(1, _relay.Releases);
            _relay.ReleaseHeldAnswers();
        }

        [UnityTest]
        public IEnumerator Open_TheCallerResumesOffTheRelaysThread()
        {
            _relay.HoldReservationAnswers = true;
            // Opened from a thread with no synchronization context, as a game's or the netcode's background work could: nothing
            // posts the rest of the caller back to the main thread, so only the relay's own hand-off keeps it off the relay's thread.
            FlockRelayConnection opened = null;
            string resumedOn = null;
            Task awaiting = Task.Run(async () =>
            {
                opened = await Open(A);
                resumedOn = Thread.CurrentThread.Name ?? "unnamed";
            });
            yield return FlockTestWait.Until(() => _relay.SeenRequests(FakeRelayServer.MethodAllocate).Any(seen => seen.Signed), "the signed reservation reached the relay");
            yield return RealSeconds(0.2f);
            Assert.IsFalse(awaiting.IsCompleted, "Precondition: the caller waits before the answer comes");

            _relay.ReleaseHeldAnswers();
            yield return Done(awaiting, "the caller resumed");
            Assert.IsFalse(awaiting.IsFaulted, awaiting.Exception?.InnerException?.Message);
            _connections.Add(opened);
            Assert.AreNotEqual(FlockRelayConnection.RelayThreadName, resumedOn, "Game code never runs on the relay's thread");
        }

        // ---- packets ----

        [UnityTest]
        public IEnumerator HostAndPlayer_TradePackets_OnChannelsOnceAsked()
        {
            List<FlockRelayConnection> pair = new List<FlockRelayConnection>();
            yield return HostAndPlayer(pair);
            FlockRelayConnection host = pair[0];
            FlockRelayConnection player = pair[1];
            List<FlockRelayPeer> heard = new List<FlockRelayPeer>();

            yield return Delivered(player, host.Address, host, "hello host", heard);
            Assert.AreEqual(player.Address, heard[0], "The host hears the player from the player's relay address");
            yield return Delivered(host, heard[0], player, "hello player", heard);
            Assert.AreEqual(host.Address, heard[1], "The player hears the host from the host's relay address");
            yield return RealSeconds(0.3f);
            Assert.AreEqual(0, _relay.SeenRequests(FakeRelayServer.MethodChannelBind).Count, "Sending and hearing bind no channel");

            player.KeepChannelTo(host.Address);
            host.KeepChannelTo(player.Address);
            // Each side sends on its channel once the relay's answer to the bind is in, not when the bind reaches the relay.
            yield return FlockTestWait.Until(() => player.ChannelNumberForTesting(host.Address) != 0 && host.ChannelNumberForTesting(player.Address) != 0, "each side bound a channel to the other");
            int framesBefore = _relay.Count(0xFFFF, 0);
            for (int i = 0; i < 10; i++)
            {
                yield return Delivered(player, host.Address, host, "to host " + i, heard);
                yield return Delivered(host, player.Address, player, "to player " + i, heard);
            }
            Assert.AreEqual(20, _relay.Count(0xFFFF, 0) - framesBefore, "Once bound, every packet goes in a channel frame");
            Assert.AreEqual(0, host.PacketsDropped + player.PacketsDropped);
        }

        [UnityTest]
        public IEnumerator Send_ToAnAddressNeverOpened_IsRefused()
        {
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);
            FlockRelayConnection connection = opened[0];
            byte[] payload = { 1, 2, 3 };
            FlockRelayPeer.TryParse($"{FakeRelayServer.RelayIp}:50001", out FlockRelayPeer peer);

            Assert.IsFalse(connection.Send(peer, payload, 0, payload.Length), "Nothing goes to an IP never opened");
            Task opening = connection.OpenToHostAsync(connection.Address);
            yield return Done(opening, "opened");
            Assert.IsTrue(connection.Send(peer, payload, 0, payload.Length), "Control: once opened, it goes");
        }

        [UnityTest]
        public IEnumerator Send_EmptyOrOverTheMost_IsRefused()
        {
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);
            FlockRelayConnection connection = opened[0];
            Task opening = connection.OpenToHostAsync(connection.Address);
            yield return Done(opening, "opened");
            byte[] big = new byte[FlockRelayConnection.MostBytesInAPacket + 1];

            Assert.IsFalse(connection.Send(connection.Address, big, 0, 0), "An empty packet");
            Assert.IsFalse(connection.Send(connection.Address, big, 0, big.Length), "One byte over the most");
            Assert.IsTrue(connection.Send(connection.Address, big, 0, FlockRelayConnection.MostBytesInAPacket), "Control: the most");
            Assert.IsFalse(connection.Send(connection.Address, big, 2, big.Length - 1), "A range past the end of the array");
        }

        [UnityTest]
        public IEnumerator Arrived_WhenFull_DropsTheNewest()
        {
            List<FlockRelayConnection> pair = new List<FlockRelayConnection>();
            yield return HostAndPlayer(pair);
            FlockRelayConnection host = pair[0];
            FlockRelayConnection player = pair[1];
            byte[] packet = new byte[8];
            int passedOnBefore = _relay.PassedOnFrom(player.LocalPortForTesting);
            for (int i = 0; i < 300; i++)
            {
                packet[0] = (byte)(i >> 8);
                packet[1] = (byte)i;
                Assert.IsTrue(player.Send(host.Address, packet, 0, packet.Length));
                if (i % 20 == 19)
                {
                    // Each burst reaches the relay before the next goes, so no socket's buffer on the way (Linux keeps about 212 KB) drops any.
                    int sent = i + 1;
                    yield return FlockTestWait.Until(() => _relay.PassedOnFrom(player.LocalPortForTesting) - passedOnBefore >= sent, $"the relay heard the first {sent} packets");
                }
            }
            yield return FlockTestWait.Until(() => host.PacketsDropped == 44, $"44 packets past the 256 held were dropped (dropped {host.PacketsDropped})");

            byte[] buffer = new byte[FlockRelayConnection.MostBytesInAPacket];
            List<int> numbers = new List<int>();
            while (host.TryReceive(buffer, out int count, out FlockRelayPeer from))
                numbers.Add((buffer[0] << 8) | buffer[1]);
            CollectionAssert.AreEqual(Enumerable.Range(0, 256).ToList(), numbers, "The oldest 256, in order");
        }

        [UnityTest]
        public IEnumerator Packets_MakeNoGarbage_OnTheGamesThread()
        {
            List<FlockRelayConnection> pair = new List<FlockRelayConnection>();
            yield return HostAndPlayer(pair);
            FlockRelayConnection host = pair[0];
            FlockRelayConnection player = pair[1];
            List<FlockRelayPeer> heard = new List<FlockRelayPeer>();
            yield return Delivered(player, host.Address, host, "warm up", heard);
            yield return Delivered(host, player.Address, player, "warm up back", heard);
            player.KeepChannelTo(host.Address);
            host.KeepChannelTo(player.Address);
            yield return FlockTestWait.Until(() => player.ChannelNumberForTesting(host.Address) != 0 && host.ChannelNumberForTesting(player.Address) != 0, "channels bound");

            // Unity's own count of allocations on this thread, per frame (the count .NET offers reads 0 in Unity's Mono, measured).
            Recorder allocations = Recorder.Get("GC.Alloc");
            Assert.IsTrue(allocations.isValid, "Precondition: the allocation count can be read");
            allocations.FilterToCurrentThread();
            allocations.enabled = true;
            byte[] payload = new byte[200];
            byte[] buffer = new byte[FlockRelayConnection.MostBytesInAPacket];
            int received = 0;
            List<int> quiet = new List<int>();
            List<int> working = new List<int>();
            List<int> allocating = new List<int>();
            yield return null;
            for (int frame = 0; frame < 5; frame++)
            {
                yield return null;
                quiet.Add(allocations.sampleBlockCount);
            }
            for (int frame = 0; frame < 10; frame++)
            {
                for (int i = 0; i < 50; i++)
                {
                    player.Send(host.Address, payload, 0, payload.Length);
                    host.Send(player.Address, payload, 0, payload.Length);
                }
                Thread.Sleep(AGamesFrameMilliseconds);
                while (host.TryReceive(buffer, out int count, out FlockRelayPeer from))
                    received++;
                while (player.TryReceive(buffer, out int count, out FlockRelayPeer from))
                    received++;
                yield return null;
                working.Add(allocations.sampleBlockCount);
            }
            List<byte[]> made = new List<byte[]>();
            for (int frame = 0; frame < 3; frame++)
            {
                for (int i = 0; i < AllocationsAControlFrameMakes; i++)
                    made.Add(new byte[100]);
                yield return null;
                allocating.Add(allocations.sampleBlockCount);
            }
            allocations.enabled = false;

            string counts = $"quiet frames {string.Join(",", quiet)}; sending frames {string.Join(",", working)}; allocating frames {string.Join(",", allocating)}";
            Assert.Greater(allocating.Min(), quiet.Max() + EngineSamplesAFrameVaryBy, $"Control: the count sees {made.Count} allocations ({counts})");
            Assert.LessOrEqual(SecondNoisiestFrame(working), quiet.Max() + EngineSamplesAFrameVaryBy, $"Sending and taking 100 packets a frame adds no allocation to the frame ({counts})");
            Assert.Greater(received, 100, $"Control: packets were taken while measured ({received} of 1000)");
        }

        // ---- renewals ----

        [UnityTest]
        public IEnumerator Reservation_IsRenewedBeforeItLapses()
        {
            // 3 s, renewed at 1.5 s: a renewal a busy machine sends late still lands well before the relay lets the address go.
            _relay.ReservationLifetime = TimeSpan.FromSeconds(3);
            List<FlockRelayConnection> pair = new List<FlockRelayConnection>();
            yield return HostAndPlayer(pair);
            yield return RealSeconds(7f);

            List<FlockRelayPeer> heard = new List<FlockRelayPeer>();
            yield return Delivered(pair[1], pair[0].Address, pair[0], "after two lifetimes", heard);
            Assert.IsNull(pair[0].FailureReason);
            Assert.GreaterOrEqual(_relay.SeenRequests(FakeRelayServer.MethodRefresh).Count(seen => seen.LifetimeAsked == 600), 6, "Each side renewed at half the 3 s it was granted");
        }

        [UnityTest]
        public IEnumerator Opening_IsRenewedBeforeItLapses()
        {
            // Kept 3 s and renewed every second: a renewal a busy machine sends late still lands before the relay lets the opening go.
            _relay.OpeningLifetime = TimeSpan.FromSeconds(3);
            FlockRelayConnection.Timing timing = new FlockRelayConnection.Timing { RenewOpeningsEvery = TimeSpan.FromSeconds(1), OpeningLasts = TimeSpan.FromSeconds(3) };
            List<FlockRelayConnection> pair = new List<FlockRelayConnection>();
            yield return HostAndPlayer(pair, timing);
            yield return RealSeconds(7f);

            List<FlockRelayPeer> heard = new List<FlockRelayPeer>();
            yield return Delivered(pair[1], pair[0].Address, pair[0], "after two openings' lifetimes", heard);
            Assert.GreaterOrEqual(_relay.SeenRequests(FakeRelayServer.MethodCreatePermission).Count, 8, "Each side's opening renewed every second");
        }

        [UnityTest]
        public IEnumerator OnceTheMostAreOpen_AnOpeningToAPlayerWhoLeft_MakesRoomForANewOne()
        {
            FlockRelayPeer left = new FlockRelayPeer(0xCB007101, 5000);
            FlockRelayPeer seated = new FlockRelayPeer(0xCB007102, 5000);
            FlockRelayPeer joining = new FlockRelayPeer(0xCB007103, 5000);
            FlockRelayPeer oneTooMany = new FlockRelayPeer(0xCB007104, 5000);
            FlockRelayConnection.MostOpeningsForTesting = 2;
            try
            {
                List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
                yield return Opened(A, opened, new FlockRelayConnection.Timing { RenewOpeningsEvery = TimeSpan.FromSeconds(0.5) });
                FlockRelayConnection relay = opened[0];
                yield return Done(Task.WhenAll(relay.OpenToAsync(left), relay.OpenToAsync(seated)), "opened to two");

                relay.SeatedPlayersAreAt(new[] { seated, joining });
                Assert.IsTrue(relay.IsOpenTo(left), "A seat gone alone closes nothing: that player may still be playing");
                Task joins = relay.OpenToAsync(joining);
                yield return Done(joins, "opened to the new player");
                Assert.IsFalse(joins.IsFaulted, joins.Exception?.InnerException?.Message);
                yield return FlockTestWait.Until(() => !relay.IsOpenTo(left), "the opening to the player who left was given up");
                Assert.IsTrue(relay.IsOpenTo(seated) && relay.IsOpenTo(joining));

                int renewed = _relay.SeenRequests(FakeRelayServer.MethodCreatePermission).Count;
                yield return FlockTestWait.Until(() => _relay.SeenRequests(FakeRelayServer.MethodCreatePermission).Count >= renewed + 4, "renewals went on");
                Assert.IsFalse(relay.IsOpenTo(left), "And is not renewed back");

                // Counter-case: with every opening a seated player's, there is no room to make.
                relay.SeatedPlayersAreAt(new[] { seated, joining, oneTooMany });
                Task refused = relay.OpenToAsync(oneTooMany);
                yield return Done(refused, "refused");
                Assert.AreEqual(FlockRelayFailure.OpenRefused, ReasonOf(refused));
            }
            finally
            {
                FlockRelayConnection.MostOpeningsForTesting = null;
            }
        }

        [UnityTest]
        public IEnumerator OnceTheMostAreOpen_APlayerWithoutASeatWhoStillPlays_IsLetGoLast()
        {
            FlockRelayPeer playsOn = new FlockRelayPeer(0xCB007101, 5000);
            FlockRelayPeer left = new FlockRelayPeer(0xCB007102, 5000);
            FlockRelayPeer joining = new FlockRelayPeer(0xCB007103, 5000);
            FlockRelayConnection.MostOpeningsForTesting = 2;
            try
            {
                List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
                yield return Opened(A, opened, new FlockRelayConnection.Timing { RenewOpeningsEvery = TimeSpan.FromSeconds(0.5) });
                FlockRelayConnection relay = opened[0];
                yield return Done(relay.OpenToAsync(playsOn), "opened to the first");
                yield return Done(relay.OpenToAsync(left), "opened to the second");
                relay.KeepChannelTo(playsOn);

                relay.SeatedPlayersAreAt(new[] { joining });
                Task joins = relay.OpenToAsync(joining);
                yield return Done(joins, "opened to the new player");
                yield return FlockTestWait.Until(() => !relay.IsOpenTo(left), "the player who left made room");
                Assert.IsTrue(relay.IsOpenTo(playsOn), "The older opening, still played through");
            }
            finally
            {
                FlockRelayConnection.MostOpeningsForTesting = null;
            }
        }

        [UnityTest]
        public IEnumerator Channel_IsRenewedBeforeItLapses()
        {
            // Kept 3 s and renewed every second: a renewal a busy machine sends late still lands before the relay lets the channel go.
            _relay.ChannelLifetime = TimeSpan.FromSeconds(3);
            FlockRelayConnection.Timing timing = new FlockRelayConnection.Timing { RenewChannelsEvery = TimeSpan.FromSeconds(1), ChannelLasts = TimeSpan.FromSeconds(3) };
            List<FlockRelayConnection> pair = new List<FlockRelayConnection>();
            yield return HostAndPlayer(pair, timing);
            List<FlockRelayPeer> heard = new List<FlockRelayPeer>();
            pair[1].KeepChannelTo(pair[0].Address);
            pair[0].KeepChannelTo(pair[1].Address);
            yield return Delivered(pair[1], pair[0].Address, pair[0], "bind", heard);
            yield return Delivered(pair[0], pair[1].Address, pair[1], "bind back", heard);
            yield return RealSeconds(7f);

            int framesBefore = _relay.Count(0xFFFF, 0);
            yield return Delivered(pair[1], pair[0].Address, pair[0], "after two channel lifetimes", heard);
            yield return Delivered(pair[0], pair[1].Address, pair[1], "and back", heard);
            Assert.AreEqual(2, _relay.Count(0xFFFF, 0) - framesBefore, "Both still go in channel frames");
            Assert.GreaterOrEqual(_relay.SeenRequests(FakeRelayServer.MethodChannelBind).Count, 8, "Each channel renewed every second");
        }

        [UnityTest]
        public IEnumerator Renewal_StaleNonce_IsSentAgain_AndTheRelayKept()
        {
            // Renewed at 1.5 s of the 3 s granted (438, then again with the new nonce), and again at 3 s.
            _relay.ReservationLifetime = TimeSpan.FromSeconds(3);
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);
            int renewalsBefore = _relay.SeenRequests(FakeRelayServer.MethodRefresh).Count;
            _relay.AnswerStaleNonce(1);
            yield return RealSeconds(4.5f);

            Assert.IsNull(opened[0].FailureReason, "The relay is kept");
            Assert.IsTrue(opened[0].IsOpen);
            Assert.GreaterOrEqual(_relay.SeenRequests(FakeRelayServer.MethodRefresh).Count - renewalsBefore, 3, "The renewal went again with the new nonce, and renewals went on");
        }

        [UnityTest]
        public IEnumerator Renewal_Refused_LosesTheRelay_AtOnce()
        {
            // Renewed every half second of a 600 s reservation: only the refusal itself can lose it within the wait.
            FlockRelayConnection.Timing timing = new FlockRelayConnection.Timing { LongestBetweenReservationRenewals = TimeSpan.FromSeconds(0.5) };
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened, timing);
            _relay.ForgetEveryReservation();

            // Nothing but the refusal loses a 600 s reservation within this wait.
            yield return FlockTestWait.Until(() => opened[0].HasStopped, "the relay was lost");
            Assert.AreEqual(FlockRelayFailure.Lost, opened[0].FailureReason);
            // The relay's thread says it once it has stopped everything.
            yield return FlockTestWait.Until(() => _logger.Warnings.ToArray().Any(warning => warning.Contains("was lost")), "the loss was said");
            yield return RealSeconds(0.5f);
            Assert.AreEqual(1, _logger.Warnings.ToArray().Count(warning => warning.Contains("was lost")), "Said once");
            Assert.IsFalse(opened[0].Send(opened[0].Address, new byte[] { 1 }, 0, 1), "Nothing more is sent");
        }

        [UnityTest]
        public IEnumerator Renewal_Unanswered_LosesTheRelay_OnlyOnceItLapses()
        {
            // Granted 5 s, renewed at 2.5 s and given up on at 3 s, then tried again every 0.3 s until the address lapses at 5 s.
            _relay.ReservationLifetime = TimeSpan.FromSeconds(5);
            FlockRelayConnection.Timing timing = new FlockRelayConnection.Timing { RetryRenewalAfter = TimeSpan.FromSeconds(0.3) };
            Stopwatch sinceAsked = Stopwatch.StartNew();
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened, timing);
            // Opened on the SDK's own answer wait; the renewals' is shortened now, which the connection reads as it goes.
            timing.AnswerWait = TimeSpan.FromSeconds(0.5);
            Stopwatch sinceOpened = Stopwatch.StartNew();
            _relay.Silent = true;

            yield return RealSeconds(3.5f);
            Assert.IsNull(opened[0].FailureReason, "Renewals unanswered for a while lose nothing while the address lasts");
            yield return FlockTestWait.Until(() => opened[0].HasStopped, "the relay was lost");
            double lostSinceAsked = sinceAsked.Elapsed.TotalSeconds;
            double lostSinceOpened = sinceOpened.Elapsed.TotalSeconds;
            Assert.AreEqual(FlockRelayFailure.Lost, opened[0].FailureReason);
            // Granted no sooner than it was asked for, and opened no sooner than it was granted.
            Assert.GreaterOrEqual(lostSinceAsked, 4.9, "Not lost before the 5 s it was granted ran out");
            Assert.LessOrEqual(lostSinceOpened, 6.5, "Lost when the 5 s it was granted ran out");
            Assert.GreaterOrEqual(_relay.SeenRequests(FakeRelayServer.MethodRefresh).Count, 2, "A renewal unanswered was tried again");
        }

        [Test]
        public void TheTimingAGameGets_IsTheMeasuredOne()
        {
            // Other tests shorten only the waits they prove; a game gets these.
            FlockRelayConnection.Timing timing = new FlockRelayConnection.Timing();
            Assert.AreEqual(TimeSpan.FromSeconds(5), timing.NameLookUpWait, "A name lookup waits 5 s");
            Assert.AreEqual(TimeSpan.FromSeconds(5), timing.AnswerWait, "An answer waits 5 s");
            Assert.AreEqual(8, timing.SocketsTriedAtOnce, "8 sockets at once");
            Assert.AreEqual(3, timing.RoundsOfSocketsTried, "3 rounds");
            Assert.AreEqual(TimeSpan.FromSeconds(1), timing.SocketRoundWait, "Of a second");
            Assert.AreEqual(TimeSpan.FromMinutes(4), timing.LongestBetweenReservationRenewals, "The reservation renewed at least every 4 min");
            Assert.AreEqual(TimeSpan.FromMinutes(4), timing.RenewOpeningsEvery, "Openings every 4 min");
            Assert.AreEqual(TimeSpan.FromMinutes(8), timing.RenewChannelsEvery, "Channels every 8 min");
            Assert.AreEqual(TimeSpan.FromSeconds(15), timing.RetryRenewalAfter, "A renewal unanswered tried again after 15 s");
            Assert.AreEqual(TimeSpan.FromMinutes(5), timing.OpeningLasts, "An opening lasts 5 min");
            Assert.AreEqual(TimeSpan.FromMinutes(10), timing.ChannelLasts, "A channel 10 min");
            Assert.AreEqual(TimeSpan.FromSeconds(15), timing.AskTheRelayEvery, "The relay asked every 15 s");
            Assert.AreEqual(TimeSpan.FromSeconds(45), timing.RelayLostWhenSilent, "And lost once it answered nothing for 45 s");
            Assert.AreEqual(TimeSpan.FromSeconds(1), timing.ReleaseAnswerWait, "A release's answer waited 1 s");
            Assert.AreEqual(65, FlockRelayConnection.MostOpenings, "The most IPs an address opens to: 64 players and the host");
            Assert.AreEqual(1400, FlockRelayConnection.MostBytesInAPacket, "The most bytes a packet carries");
        }

        [UnityTest]
        public IEnumerator TheRelayIsAskedEveryFewSeconds_WhateverElseGoes()
        {
            FlockRelayConnection.Timing timing = new FlockRelayConnection.Timing { AskTheRelayEvery = TimeSpan.FromSeconds(0.5) };
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened, timing);
            int before = _relay.SeenRequests(FakeRelayServer.MethodBinding).Count;
            Stopwatch window = Stopwatch.StartNew();
            yield return RealSeconds(2.2f);
            Assert.That(_relay.SeenRequests(FakeRelayServer.MethodBinding).Count - before, Is.InRange(3, MostAsksIn(window, 0.5)), "A binding request each half second of quiet, and no more often");

            // The game's packets going all the while (to an address the relay is open to, so they do go): asked all the same, since packets get no answer.
            Task opening = opened[0].OpenToHostAsync(opened[0].Address);
            yield return Done(opening, "opened to its own relay address");
            Assert.IsFalse(opening.IsFaulted, "Precondition: opened");
            int passedOn = _relay.PassedOnFrom(opened[0].LocalPortForTesting);
            int whileSending = _relay.SeenRequests(FakeRelayServer.MethodBinding).Count;
            window.Restart();
            byte[] packet = System.Text.Encoding.UTF8.GetBytes("a packet of the game's");
            DateTime until = DateTime.UtcNow.AddSeconds(2.2);
            int sent = 0;
            // At least 30 packets however slow the frames, so they go all the while the asks are counted.
            while (DateTime.UtcNow < until || sent < 30)
            {
                opened[0].Send(opened[0].Address, packet, 0, packet.Length);
                sent++;
                yield return RealSeconds(0.05f);
            }
            yield return FlockTestWait.Until(() => _relay.PassedOnFrom(opened[0].LocalPortForTesting) - passedOn > 20, "Precondition: the packets reached the relay");
            Assert.That(_relay.SeenRequests(FakeRelayServer.MethodBinding).Count - whileSending, Is.InRange(3, MostAsksIn(window, 0.5)), "Asked while packets go too");
        }

        // Asks go at least this far apart, so a window holds no more than this many (a slow frame lengthens the window, never the asks' pace).
        private static int MostAsksIn(Stopwatch window, double secondsApart) => (int)(window.Elapsed.TotalSeconds / secondsApart) + 2;

        // Asked every 0.2 s and lost after 2 s of silence: a relay that answers is not judged silent by a busy machine's pause, and each
        // test that proves a relay stays watches it for well over the 2 s.
        private static FlockRelayConnection.Timing AskingOften() => new FlockRelayConnection.Timing
        {
            AskTheRelayEvery = TimeSpan.FromSeconds(0.2),
            RelayLostWhenSilent = TimeSpan.FromSeconds(2),
        };

        [UnityTest]
        public IEnumerator ARelayThatStopsAnswering_IsLost_OnceSilentLongEnough()
        {
            // Lost after 2 s of silence here, so the moment's silence below stays well inside it on a slow machine.
            FlockRelayConnection.Timing timing = AskingOften();
            timing.RelayLostWhenSilent = TimeSpan.FromSeconds(2);
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened, timing);
            yield return RealSeconds(2.5f);
            Assert.IsTrue(opened[0].IsOpen, "Control: a relay that answers stays, past the silence allowed");

            // Silent for less than allowed, then answering again: it stays.
            _relay.AnswersBindings = false;
            yield return RealSeconds(0.5f);
            _relay.AnswersBindings = true;
            yield return RealSeconds(1f);
            Assert.IsTrue(opened[0].IsOpen, "A moment's silence: still open");

            // Silent for good: lost, saying why and what to do.
            _relay.AnswersBindings = false;
            yield return FlockTestWait.Until(() => opened[0].HasStopped, "the relay was lost", 6f);
            Assert.AreEqual(FlockRelayFailure.Lost, opened[0].FailureReason);
            // The connection reads as stopped a moment before its warning is written.
            yield return FlockTestWait.Until(() => _logger.Warnings.ToArray().Any(warning => warning.Contains("has answered nothing for 2 s")), "the loss was said");
            string[] said = _logger.Warnings.ToArray().Where(warning => warning.Contains("has answered nothing for 2 s")).ToArray();
            Assert.AreEqual(1, said.Length, "Saying once that the relay answered nothing: " + string.Join(" | ", _logger.Warnings.ToArray()));
            Assert.That(said[0], Does.Contain("Fix: " + FlockRelayFailure.FixFor(FlockRelayFailure.Lost)), "And how to fix it");
        }

        [UnityTest]
        public IEnumerator ARelayThatNoLongerHearsThisDevice_IsLost_ThoughWhatItSendsStillArrives()
        {
            List<FlockRelayConnection> pair = new List<FlockRelayConnection>();
            yield return HostAndPlayer(pair, AskingOften());
            // The player's packets stop reaching the relay (a router that moved it to another port) while the host's still reach the player.
            _relay.StopHearing(pair[1].LocalPortForTesting);
            byte[] packet = System.Text.Encoding.UTF8.GetBytes("from the host");
            byte[] buffer = new byte[FlockRelayConnection.MostBytesInAPacket];
            int arrived = 0;
            // Lost about 2 s after the relay last heard the player; were the host's packets taken for answers, never.
            DateTime until = DateTime.UtcNow.AddSeconds(10);
            while (!pair[1].HasStopped && DateTime.UtcNow < until)
            {
                pair[0].Send(pair[1].Address, packet, 0, packet.Length);
                while (pair[1].TryReceive(buffer, out _, out _))
                    arrived++;
                yield return RealSeconds(0.05f);
            }

            Assert.IsTrue(pair[1].HasStopped, "The player's relay was lost");
            Assert.AreEqual(FlockRelayFailure.Lost, pair[1].FailureReason);
            Assert.Greater(arrived, 5, "Precondition: the host's packets kept arriving while the relay heard nothing from the player");
            Assert.IsTrue(pair[0].IsOpen, "Control: the host, which the relay still hears, stays");
        }

        [UnityTest]
        public IEnumerator ARelayThatNeverAnsweredAnAsk_IsNotJudgedByItsSilence()
        {
            // Reserved from a socket the relay answered no binding on.
            _relay.AnswersBindings = false;
            FlockRelayConnection.Timing timing = AskingOften();
            timing.SocketRoundWait = TimeSpan.FromSeconds(0.2);
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened, timing);
            int before = _relay.SeenRequests(FakeRelayServer.MethodBinding).Count;
            // Well past the 2 s of silence that loses a relay that did answer.
            yield return RealSeconds(3.5f);

            Assert.GreaterOrEqual(_relay.SeenRequests(FakeRelayServer.MethodBinding).Count - before, 5, "Precondition: asked all the while");
            Assert.IsTrue(opened[0].IsOpen, "One that never answered an ask stays open");
        }

        [UnityTest]
        public IEnumerator ARelayThatAnswersTheRenewals_Stays_ThoughItStopsAnsweringTheAsks()
        {
            FlockRelayConnection.Timing timing = AskingOften();
            timing.LongestBetweenReservationRenewals = TimeSpan.FromSeconds(0.3);
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened, timing);
            yield return RealSeconds(0.5f);
            _relay.AnswersBindings = false;
            int renewals = _relay.SeenRequests(FakeRelayServer.MethodRefresh).Count;
            // Well past the 2 s of unanswered asks that would lose it, were only the asks' answers heard.
            yield return RealSeconds(3.5f);

            Assert.GreaterOrEqual(_relay.SeenRequests(FakeRelayServer.MethodRefresh).Count - renewals, 4, "Precondition: renewed all the while");
            Assert.IsTrue(opened[0].IsOpen, "One answering the renewals still hears this device, so it stays open");
        }

        [UnityTest]
        public IEnumerator Host_BindsNoChannel_ToAPeerItHearsOrAnswers_UntilAsked()
        {
            List<FlockRelayConnection> pair = new List<FlockRelayConnection>();
            yield return HostAndPlayer(pair);
            List<FlockRelayPeer> heard = new List<FlockRelayPeer>();
            yield return Delivered(pair[1], pair[0].Address, pair[0], "from someone on the relay", heard);
            yield return Delivered(pair[0], heard[0], pair[1], "an answer", heard);
            yield return RealSeconds(0.5f);
            Assert.AreEqual(0, _relay.SeenRequests(FakeRelayServer.MethodChannelBind).Count, "Strangers on the relay get no channel: only a peer known to be a player");

            pair[0].KeepChannelTo(heard[0]);
            yield return FlockTestWait.Until(() => _relay.SeenRequests(FakeRelayServer.MethodChannelBind).Count >= 1, "the host bound a channel once asked");
            Assert.AreEqual(pair[0].LocalPortForTesting, _relay.SeenRequests(FakeRelayServer.MethodChannelBind)[0].ClientPort, "From the host");
        }

        [UnityTest]
        public IEnumerator Arrivals_HandedOver_ReachTheReceiver_AndAreKeptAgainOnceItStops()
        {
            List<FlockRelayConnection> pair = new List<FlockRelayConnection>();
            yield return HostAndPlayer(pair);
            List<string> handed = new List<string>();
            Action<FlockRelayPeer, byte[], int, int> receiver = (from, packet, offset, count) =>
            {
                lock (handed)
                    handed.Add(from + " " + System.Text.Encoding.UTF8.GetString(packet, offset, count));
            };
            Action<FlockRelayPeer, byte[], int, int> another = (from, packet, offset, count) => { };
            Assert.IsTrue(pair[0].HandArrivalsTo(receiver));
            Assert.IsFalse(pair[0].HandArrivalsTo(another), "One receiver at a time");
            byte[] packet1 = System.Text.Encoding.UTF8.GetBytes("handed");
            Assert.IsTrue(pair[1].Send(pair[0].Address, packet1, 0, packet1.Length));
            yield return FlockTestWait.Until(() => { lock (handed) return handed.Count == 1; }, "the receiver was handed the packet");
            Assert.AreEqual(pair[1].Address + " handed", handed[0]);
            Assert.IsFalse(pair[0].TryReceive(new byte[FlockRelayConnection.MostBytesInAPacket], out _, out _), "Nothing kept while handed over");

            pair[0].StopHandingArrivalsTo(another);
            Assert.IsTrue(pair[0].HandsArrivalsOver, "Only the receiver itself stops it");
            Assert.IsFalse(pair[0].KeepsPacketsForTesting, "No packet store made while every arrival is handed over");
            pair[0].StopHandingArrivalsTo(receiver);
            List<FlockRelayPeer> heard = new List<FlockRelayPeer>();
            yield return Delivered(pair[1], pair[0].Address, pair[0], "kept again", heard);
            Assert.AreEqual(1, handed.Count);
            Assert.IsTrue(pair[0].KeepsPacketsForTesting, "Made when the first packet is kept");
        }

        // ---- opening to the host ----

        [UnityTest]
        public IEnumerator OpenToHost_Refused_FailsOpenRefused_AndKeepsTheAddress()
        {
            _relay.RefusedOpenings.Add(FakeRelayServer.RelayIp);
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);
            Task opening = opened[0].OpenToHostAsync(opened[0].Address);
            yield return Done(opening, "the opening was answered");

            Assert.AreEqual(FlockRelayFailure.OpenRefused, ReasonOf(opening));
            Assert.IsTrue(opened[0].IsOpen, "The relay address stays");
        }

        [UnityTest]
        public IEnumerator OpenToHost_Unanswered_FailsUnreachable()
        {
            _relay.DropNext(FakeRelayServer.MethodCreatePermission, 10);
            FlockRelayConnection.Timing timing = new FlockRelayConnection.Timing();
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened, timing);
            // The give-up is the claim: once the relay is open, the opening's answer wait is shortened to 2 s.
            timing.AnswerWait = TimeSpan.FromSeconds(2);
            Task opening = opened[0].OpenToHostAsync(opened[0].Address);
            yield return Done(opening, "the opening gave up");
            Assert.AreEqual(FlockRelayFailure.Unreachable, ReasonOf(opening));
        }

        // ---- closing ----

        [UnityTest]
        public IEnumerator Close_GivesTheReservationBack()
        {
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);
            Assert.AreEqual(1, _relay.Reservations, "Precondition: reserved");

            opened[0].Close();
            yield return FlockTestWait.Until(() => _relay.Reservations == 0, "the address was given back");
            Assert.AreEqual(1, _relay.Releases);
            Assert.IsTrue(opened[0].HasStopped);
            Assert.IsNull(opened[0].FailureReason, "A close is no failure");
            Assert.IsFalse(opened[0].Send(opened[0].Address, new byte[] { 1 }, 0, 1));
        }

        [UnityTest]
        public IEnumerator Send_AfterTheRelayStopped_IsRefused_WithoutGarbage()
        {
            List<FlockRelayConnection> pair = new List<FlockRelayConnection>();
            yield return HostAndPlayer(pair);
            pair[1].Close();
            Recorder allocations = Recorder.Get("GC.Alloc");
            Assert.IsTrue(allocations.isValid, "Precondition: the allocation count can be read");
            allocations.FilterToCurrentThread();
            allocations.enabled = true;
            byte[] payload = new byte[200];
            List<int> quiet = new List<int>();
            List<int> sending = new List<int>();
            List<int> allocating = new List<int>();
            yield return null;
            for (int frame = 0; frame < 5; frame++)
            {
                yield return null;
                quiet.Add(allocations.sampleBlockCount);
            }
            bool anySent = false;
            for (int frame = 0; frame < 5; frame++)
            {
                for (int i = 0; i < 100; i++)
                    anySent |= pair[1].Send(pair[0].Address, payload, 0, payload.Length);
                yield return null;
                sending.Add(allocations.sampleBlockCount);
            }
            List<byte[]> made = new List<byte[]>();
            for (int frame = 0; frame < 3; frame++)
            {
                for (int i = 0; i < AllocationsAControlFrameMakes; i++)
                    made.Add(new byte[100]);
                yield return null;
                allocating.Add(allocations.sampleBlockCount);
            }
            allocations.enabled = false;

            string counts = $"quiet {string.Join(",", quiet)}; sending {string.Join(",", sending)}; allocating {string.Join(",", allocating)}";
            Assert.Greater(allocating.Min(), quiet.Max() + EngineSamplesAFrameVaryBy, $"Control: the count sees {made.Count} allocations ({counts})");
            Assert.IsFalse(anySent, "Nothing goes once the relay stopped");
            Assert.LessOrEqual(SecondNoisiestFrame(sending), quiet.Max() + EngineSamplesAFrameVaryBy, $"A game still sending after the stop costs no garbage ({counts})");
        }

        [UnityTest]
        public IEnumerator Close_WithAStaleNonce_SendsTheReleaseAgain()
        {
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            // The release's answer waited 3 s rather than 1 s, so a busy machine still hears the 438 before the socket closes.
            yield return Opened(A, opened, new FlockRelayConnection.Timing { ReleaseAnswerWait = TimeSpan.FromSeconds(3) });
            _relay.AnswerStaleNonce(1);
            // Later than one of the relay thread's waits, so only waiting for the release's answer hears the 438.
            _relay.AnswerDelay = TimeSpan.FromMilliseconds(150);

            opened[0].Close();
            yield return FlockTestWait.Until(() => _relay.Reservations == 0, "the address was given back");
            Assert.AreEqual(2, _relay.Releases, "Refused as stale, then sent again with the new nonce");
        }

        [UnityTest]
        public IEnumerator Close_WithAStaleNonceAnsweredBeforeTheClosingThreadGoesOn_SendsTheReleaseAgain()
        {
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened, new FlockRelayConnection.Timing { ReleaseAnswerWait = TimeSpan.FromSeconds(3) });
            // The closing thread is held just after the release goes, as a busy game thread can be: the relay's 438 arrives meanwhile,
            // and the release must already be known as such.
            _relay.AnswerStaleNonce(1);
            FlockRelayRequests.AfterTheReleaseGoesForTesting = () => Thread.Sleep(200);
            opened[0].Close();
            FlockRelayRequests.AfterTheReleaseGoesForTesting = null;

            yield return FlockTestWait.Until(() => _relay.Reservations == 0, "the address was given back");
            Assert.AreEqual(2, _relay.Releases, "Refused as stale, then sent again with the new nonce");
        }

        [UnityTest]
        public IEnumerator Close_WhileTheSignedReservationIsAboutToGo_KeepsNoAddress()
        {
            // The relay's thread is held just before the signed reservation goes, and the game closes the relay then: no reservation has
            // gone, so the close sends no release, and the reservation must not go after it.
            ManualResetEventSlim held = new ManualResetEventSlim(false);
            ManualResetEventSlim closed = new ManualResetEventSlim(false);
            FlockRelayRequests.BeforeASignedReservationGoesForTesting = () =>
            {
                held.Set();
                closed.Wait(TimeSpan.FromSeconds(5));
            };
            CancellationTokenSource closing = new CancellationTokenSource();
            Task<FlockRelayConnection> opening = Open(A, null, closing.Token);
            yield return FlockTestWait.Until(() => held.IsSet, "the relay's thread is about to send the signed reservation");
            closing.Cancel();
            closed.Set();
            yield return Done(opening, "the open ended");
            Assert.IsTrue(Cancelled(opening), $"The open ends as cancelled ({opening.Status})");
            yield return RealSeconds(0.6f);
            FlockRelayRequests.BeforeASignedReservationGoesForTesting = null;

            Assert.AreEqual(0, _relay.Reservations, "No address kept");
            Assert.AreEqual(0, _relay.SeenRequests(FakeRelayServer.MethodAllocate).Count(seen => seen.Signed), "The signed reservation never went: the stop came first");
        }

        [UnityTest]
        public IEnumerator Close_JustAfterTheSignedReservationWent_GivesItBack()
        {
            // The relay's thread is held just after the signed reservation went, before its answer: the game closes the relay then, and
            // the close must know a reservation went, to give it back.
            ManualResetEventSlim held = new ManualResetEventSlim(false);
            ManualResetEventSlim closed = new ManualResetEventSlim(false);
            FlockRelayRequests.AfterASignedReservationWentForTesting = () =>
            {
                held.Set();
                closed.Wait(TimeSpan.FromSeconds(5));
            };
            CancellationTokenSource closing = new CancellationTokenSource();
            Task<FlockRelayConnection> opening = Open(A, null, closing.Token);
            yield return FlockTestWait.Until(() => held.IsSet, "the signed reservation just went");
            closing.Cancel();
            closed.Set();
            yield return Done(opening, "the open ended");
            yield return RealSeconds(0.6f);
            FlockRelayRequests.AfterASignedReservationWentForTesting = null;

            Assert.AreEqual(1, _relay.SeenRequests(FakeRelayServer.MethodAllocate).Count(seen => seen.Signed), "Precondition: the relay made the reservation");
            Assert.AreEqual(1, _relay.Releases, "Given back");
            Assert.AreEqual(0, _relay.Reservations, "No address kept");
        }

        [UnityTest]
        public IEnumerator Close_WhileTheSignedReservationIsGoingOut_GivesItBackAfterIt()
        {
            // The relay's thread is held between the sending check and the send of the signed reservation, and the game closes the
            // relay then: the close waits for the reservation to go, so the release reaches the relay after it and gives it back.
            ManualResetEventSlim held = new ManualResetEventSlim(false);
            FlockRelayRequests.WhileASignedReservationGoesForTesting = () =>
            {
                held.Set();
                Thread.Sleep(200);
            };
            CancellationTokenSource closing = new CancellationTokenSource();
            Task<FlockRelayConnection> opening = Open(A, null, closing.Token);
            yield return FlockTestWait.Until(() => held.IsSet, "the signed reservation is going out");
            closing.Cancel();
            FlockRelayRequests.WhileASignedReservationGoesForTesting = null;
            yield return Done(opening, "the open ended");
            yield return RealSeconds(0.6f);

            List<FakeRelayServer.Seen> seen = _relay.AllSeen();
            int reservation = seen.FindIndex(each => each.Method == FakeRelayServer.MethodAllocate && each.Signed);
            int release = seen.FindIndex(IsRelease);
            Assert.GreaterOrEqual(reservation, 0, "Precondition: the signed reservation went");
            Assert.Greater(release, reservation, "The release reached the relay after the reservation");
            Assert.AreEqual(0, _relay.Reservations, "No address kept");
        }

        [UnityTest]
        public IEnumerator Lost_NothingButTheReleaseGoesAfterIt()
        {
            // An ask due at every turn, and the reservation renewed every half second: the turn that hears the refusal would send one
            // after the release if the stop did not end the sending.
            FlockRelayConnection.Timing timing = new FlockRelayConnection.Timing { AskTheRelayEvery = TimeSpan.Zero, LongestBetweenReservationRenewals = TimeSpan.FromSeconds(0.5) };
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened, timing);
            _relay.ForgetEveryReservation();
            yield return FlockTestWait.Until(() => opened[0].HasStopped, "the relay was lost");
            yield return RealSeconds(0.3f);

            Assert.AreEqual(FlockRelayFailure.Lost, opened[0].FailureReason);
            List<FakeRelayServer.Seen> seen = _relay.AllSeen();
            int firstRelease = seen.FindIndex(IsRelease);
            Assert.GreaterOrEqual(firstRelease, 0, "Precondition: the release went");
            Assert.AreEqual(0, seen.Skip(firstRelease + 1).Count(each => !IsRelease(each)), "Nothing but the release went after it");
            Assert.Greater(_relay.SeenRequests(FakeRelayServer.MethodBinding).Count, 10, "Control: asks went while the relay worked");
        }

        private static bool IsRelease(FakeRelayServer.Seen seen) => seen.Method == FakeRelayServer.MethodRefresh && seen.Class == 0x000 && seen.LifetimeAsked == 0;

        [UnityTest]
        public IEnumerator OpenToHost_ARefusalNamingNoCode_IsARefusal()
        {
            _relay.RefuseOpeningsNamingNoCode = true;
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);
            Task opening = opened[0].OpenToHostAsync(opened[0].Address);
            yield return Done(opening, "the opening was answered");

            Assert.AreEqual(FlockRelayFailure.Refused, ReasonOf(opening), "Never taken for the success 0 stands for");
            Assert.IsFalse(opened[0].Send(opened[0].Address, new byte[] { 1 }, 0, 1), "Nothing was opened");
        }

        [UnityTest]
        public IEnumerator OpenToHost_AfterClose_SaysClosed()
        {
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);
            opened[0].Close();
            Task opening = opened[0].OpenToHostAsync(opened[0].Address);
            yield return Done(opening, "refused");
            Assert.AreEqual(FlockRelayFailure.Closed, ReasonOf(opening), "Closed, not lost");
        }

        [UnityTest]
        public IEnumerator Sends_NeverHoldTheGamesThread()
        {
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);
            FlockRelayUdpSocket socket = (FlockRelayUdpSocket)typeof(FlockRelayConnection)
                .GetField("_socket", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(opened[0]);
            Assert.IsFalse(socket.BlocksForTesting, "A full send buffer drops a packet rather than holding the sender");
        }

        [UnityTest]
        public IEnumerator Close_EndsACallStillWaiting_AsCancelled()
        {
            _relay.DropNext(FakeRelayServer.MethodCreatePermission, 10);
            List<FlockRelayConnection> opened = new List<FlockRelayConnection>();
            yield return Opened(A, opened);
            Task opening = opened[0].OpenToHostAsync(opened[0].Address);
            yield return RealSeconds(0.2f);
            Assert.IsFalse(opening.IsCompleted, "Precondition: still waiting");

            opened[0].Close();
            // Left waiting, the call would end Unreachable after the 5 s answer wait, not as cancelled.
            yield return Done(opening, "the waiting call ended");
            Assert.IsTrue(Cancelled(opening), $"Cancelled, not {opening.Status}");
        }

        // ---- through a session ----

        private FlockMultiplayerProvider SignedInAs(string player)
        {
            _server = new FakeSessionServer();
            _server.RelayUrls.Clear();
            _server.RelayUrls.Add(_relay.Url);
            _h = FlockTestClient.Create(new FlockFakeTransport(), config => config.PartyRefreshInterval = TimeSpan.Zero);
            FlockHttpClient.Configure(_server);
            _h.LoginAs(player);
            // The session's relays open on the SDK's own waits.
            return _h.Client.Multiplayer;
        }

        private IEnumerator Hosted(FlockMultiplayerProvider multiplayer, List<FlockMultiplayerSession> held)
        {
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "the session was hosted");
            Assert.IsFalse(hosted.IsFaulted, "Precondition: hosted");
            held.Add(hosted.Result);
        }

        [UnityTest]
        public IEnumerator OpenRelay_NamesTheSession_AndReservesWithFlocksLogin()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);

            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "the relay opened");
            Assert.IsFalse(opening.IsFaulted, opening.Exception?.InnerException?.Message);
            Assert.AreEqual(held[0].Id, (string)JObject.Parse(_server.RequestsTo(FakeSessionServer.RelayCredentials).Last().JsonBody)["session_id"], "The logins name the session");
            Assert.AreSame(opening.Result, held[0].Relay, "The session holds its relay");
            Assert.AreEqual(1, _relay.Reservations);
        }

        [UnityTest]
        public IEnumerator OpenRelay_KeepsTheStunServersFlockListed_ForADirectLinkToAsk()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.StunUrls.Add("stun:127.0.0.1:3479");
            _server.StunUrls.Add("stuns:127.0.0.1:5349");
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);

            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "the relay opened");
            Assert.IsFalse(opening.IsFaulted, opening.Exception?.InnerException?.Message);
            Assert.AreEqual(new[] { "127.0.0.1:3479" }, opening.Result.StunServers.Select(server => server.ToString()).ToArray(), "The UDP STUN server Flock listed, looked up");
        }

        [UnityTest]
        public IEnumerator OpenRelay_AStunServerWhoseNameCannotBeLookedUp_IsLeftOut_AndTheRelayOpens()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.StunUrls.Add("stun:refused.stun.test:3478");
            _server.StunUrls.Add("stun:127.0.0.1:3479");
            // The resolver refusing a name throws as the lookup starts, as Dns.GetHostAddressesAsync does for a malformed one.
            multiplayer.Sessions.RelayTiming.NameLookUpForTesting = host => throw new ArgumentException("refused by the resolver: " + host);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);

            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "the relay opened");
            Assert.IsFalse(opening.IsFaulted, opening.Exception?.InnerException?.ToString());
            Assert.AreEqual(new[] { "127.0.0.1:3479" }, opening.Result.StunServers.Select(server => server.ToString()).ToArray(), "The one that could not be looked up left out");
        }

        [UnityTest]
        public IEnumerator OpenRelay_TwoCallers_ShareOneReservation()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);

            Task<FlockRelayConnection> first = held[0].OpenRelayAsync();
            Task<FlockRelayConnection> second = held[0].OpenRelayAsync();
            yield return Done(Task.WhenAll(first, second), "both opened");
            Assert.AreSame(first.Result, second.Result);
            Assert.AreEqual(1, _server.Count(FakeSessionServer.RelayCredentials), "One request for logins");
            Assert.AreEqual(1, Transactions(_relay.SeenRequests(FakeRelayServer.MethodAllocate).Where(seen => seen.Signed)), "One reservation");

            Task<FlockRelayConnection> again = held[0].OpenRelayAsync();
            yield return Done(again, "asked again");
            Assert.AreSame(first.Result, again.Result, "An open relay is handed back as it is");
        }

        // A server's name is what tells it apart (every way in to one server reaches the same relay), so a second server gets a name of its own,
        // looked up as this machine.
        private static Task<System.Net.IPAddress[]> Loopback(string host) => Task.FromResult(new[] { System.Net.IPAddress.Loopback });

        [UnityTest]
        public IEnumerator OpenRelayOn_TheHostsServer_ReplacesARelayOpenOnAnother_AndKeepsOneOnIt()
        {
            using (FakeRelayServer hosts = new FakeRelayServer())
            {
                FlockMultiplayerProvider multiplayer = SignedInAs(A);
                _server.RelayUrls.Add(hosts.UdpUrlNamed("hosts.relay.test"));
                multiplayer.Sessions.RelayTiming.NameLookUpForTesting = Loopback;
                List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
                yield return Hosted(multiplayer, held);
                Task<FlockRelayConnection> anyServer = held[0].OpenRelayAsync();
                yield return Done(anyServer, "opened on the first server Flock lists");
                Assert.AreEqual(1, _relay.Reservations, "Precondition: on the first");

                string hostsServer = "hosts.relay.test:" + hosts.Port;
                Task<FlockRelayConnection> onTheHosts = held[0].OpenRelayOnAsync(hostsServer);
                yield return Done(onTheHosts, "opened on the host's server");
                Assert.IsFalse(onTheHosts.IsFaulted, onTheHosts.Exception?.InnerException?.Message);
                Assert.AreEqual(hostsServer, onTheHosts.Result.Server);
                Assert.IsTrue(anyServer.Result.HasStopped, "The relay on the other server made way");
                yield return FlockTestWait.Until(() => _relay.Releases == 1, "and was given back");

                Task<FlockRelayConnection> again = held[0].OpenRelayOnAsync(hostsServer.ToUpperInvariant());
                yield return Done(again, "asked again");
                Assert.AreSame(onTheHosts.Result, again.Result, "One already on the host's server is handed back as it is");
                Task<FlockRelayConnection> anyAgain = held[0].OpenRelayAsync();
                yield return Done(anyAgain, "asked for any server");
                Assert.AreSame(onTheHosts.Result, anyAgain.Result, "Any server will do for a caller who names none");
                Assert.AreEqual(1, hosts.Reservations);
            }
        }

        [UnityTest]
        public IEnumerator OpenRelay_ACallerThatGivesUp_LeavesTheOpeningToTheOthers()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            _relay.HoldReservationAnswers = true;
            CancellationTokenSource cancel = new CancellationTokenSource();

            Task<FlockRelayConnection> givingUp = held[0].OpenRelayAsync(cancel.Token);
            Task<FlockRelayConnection> staying = held[0].OpenRelayAsync();
            yield return FlockTestWait.Until(() => _relay.SeenRequests(FakeRelayServer.MethodAllocate).Any(seen => seen.Signed), "the reservation reached the relay");
            cancel.Cancel();
            // Left waiting, the caller would be answered only with the held reservation, or Unreachable after the answer wait.
            yield return Done(givingUp, "the caller stopped waiting");
            Assert.IsTrue(Cancelled(givingUp));

            _relay.ReleaseHeldAnswers();
            yield return Done(staying, "the other caller's relay opened");
            Assert.IsFalse(staying.IsFaulted, staying.Exception?.InnerException?.Message);
            Assert.IsTrue(staying.Result.IsOpen);
        }

        [UnityTest]
        public IEnumerator OpenRelay_TheFirstRelayDoesNotAnswer_OpensOnTheNext()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            using (FakeRelayServer silent = new FakeRelayServer { Silent = true })
            {
                _server.RelayUrls.Insert(0, silent.Url);
                // The next relay's UDP way starts 0.5 s after the silent one's, which is still searching for a socket it answers then.
                multiplayer.Sessions.RelayTiming.SocketRoundWait = TimeSpan.FromSeconds(0.2);
                List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
                yield return Hosted(multiplayer, held);

                Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
                yield return Done(opening, "the relay opened", 20f);
                Assert.IsFalse(opening.IsFaulted, opening.Exception?.InnerException?.Message);
                Assert.Greater(silent.AllSeen().Count, 0, "Precondition: the first relay was asked (its socket search's binding requests)");
                Assert.AreEqual(1, _relay.Reservations, "Reserved on the next relay Flock lists");
            }
        }

        [UnityTest]
        public IEnumerator OpenRelay_NoRelayOpens_TellsTheFirstRelaysReason()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            using (FakeRelayServer silent = new FakeRelayServer { Silent = true })
            {
                _server.RelayUrls.Insert(0, silent.UdpUrlNamed("main.relay.test"));
                multiplayer.Sessions.RelayTiming.NameLookUpForTesting = Loopback;
                _relay.Password = "not-what-flock-minted";
                // The silent relay costs its three short socket rounds and the 5 s answer wait.
                multiplayer.Sessions.RelayTiming.SocketRoundWait = TimeSpan.FromSeconds(0.2);
                List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
                yield return Hosted(multiplayer, held);

                Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
                yield return Done(opening, "refused", 20f);
                Assert.AreEqual(1, Transactions(_relay.SeenRequests(FakeRelayServer.MethodAllocate).Where(seen => seen.Signed)), "Precondition: the next relay was asked too");
                Assert.AreEqual(FlockRelayFailure.Unreachable, ReasonOf(opening), "Flock's main relay's reason, not the next one's wrong login");
            StringAssert.Contains("main.relay.test", ((FlockRelayException)opening.Exception.InnerException).Message, "Each server tried is named");
            }
        }

        [UnityTest]
        public IEnumerator OpenRelay_RelayPaused_FailsPaused()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.RelayPaused = true;
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "refused");
            Assert.AreEqual(FlockRelayFailure.Paused, ReasonOf(opening));
            Assert.AreEqual(0, _relay.SeenRequests(FakeRelayServer.MethodAllocate).Count, "Nothing asked of the relay");
        }

        [UnityTest]
        public IEnumerator OpenRelay_NoRelayListed_FailsNotOffered()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.RelayUrls.Clear();
            _server.RelayUrls.Add("turns:relay.test:5349?transport=udp");
            _server.RelayUrls.Add("turn:[::1]:3479");
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "refused");
            Assert.AreEqual(FlockRelayFailure.NotOffered, ReasonOf(opening), "A relay over DTLS or IPv6 alone is none this client can use");
        }

        [UnityTest]
        public IEnumerator OpenRelay_TooManyLogins_FailsTooManyLogins()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            _server.AnswerNext(FakeSessionServer.RelayCredentials, FakeSessionServer.Refused(429, "multiplayer.mint_rate_limited"));
            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "refused");
            Assert.AreEqual(FlockRelayFailure.TooManyLogins, ReasonOf(opening));
        }

        [UnityTest]
        public IEnumerator OpenRelay_TheSeatDrewTheMostLogins_FailsTooManyLogins_NamingTheSeat()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            _server.AnswerNext(FakeSessionServer.RelayCredentials, FakeSessionServer.Refused(429, "multiplayer.seat_mint_limit"));
            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "refused");
            Assert.AreEqual(FlockRelayFailure.TooManyLogins, ReasonOf(opening));
            StringAssert.Contains("seat", opening.Exception.InnerException.Message, "Says the seat's allowance is used, not the minute's");
        }

        [UnityTest]
        public IEnumerator OpenRelay_FlockDoesNotAnswer_FailsFlockUnreachable()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            _server.AnswerNext(FakeSessionServer.RelayCredentials, new FlockHttpResponse { Result = FlockHttpResult.ConnectionError });
            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "refused");
            Assert.AreEqual(FlockRelayFailure.FlockUnreachable, ReasonOf(opening));
        }

        [UnityTest]
        public IEnumerator OpenRelay_SessionFlockNoLongerSeatsThePlayerIn_FailsNotInSession()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            _server.Ends(_server.ById(held[0].Id));
            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "refused");
            Assert.AreEqual(FlockRelayFailure.NotInSession, ReasonOf(opening));
        }

        [UnityTest]
        public IEnumerator OpenRelay_OnAnEndedSession_IsRefused()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            Task leaving = held[0].LeaveAsync();
            yield return Done(leaving, "left");
            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "refused");
            Assert.IsTrue(opening.IsFaulted && opening.Exception.InnerException is FlockValidationException, "Refused as for any call on an ended session");
            Assert.AreEqual(0, _server.Count(FakeSessionServer.RelayCredentials), "No logins asked for");
        }

        [UnityTest]
        public IEnumerator SessionEnd_GivesTheRelayBack_BeforeEndedIsRaised()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "the relay opened");
            FlockRelayConnection relay = opening.Result;
            bool? stoppedWhenEnded = null;
            held[0].Ended += reason => stoppedWhenEnded = relay.HasStopped;

            Task ending = held[0].EndAsync();
            yield return Done(ending, "ended");
            Assert.AreEqual(true, stoppedWhenEnded, "The relay was closed before the game heard of the end");
            yield return FlockTestWait.Until(() => _relay.Reservations == 0, "the address was given back");
            Assert.AreEqual(1, _relay.Releases);
        }

        [UnityTest]
        public IEnumerator SessionEnd_WhileTheRelayOpens_CancelsItAndGivesItBack()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            _relay.HoldReservationAnswers = true;
            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return FlockTestWait.Until(() => _relay.SeenRequests(FakeRelayServer.MethodAllocate).Any(seen => seen.Signed), "the reservation reached the relay");

            Task leaving = held[0].LeaveAsync();
            yield return Done(leaving, "left");
            // Left waiting, the opening would end Unreachable after the answer wait, not as cancelled.
            yield return Done(opening, "the opening ended");
            Assert.IsTrue(Cancelled(opening), $"The opening ends as cancelled, not {opening.Status}");
            yield return FlockTestWait.Until(() => _relay.Reservations == 0, "the address was given back");
            _relay.ReleaseHeldAnswers();
        }

        [UnityTest]
        public IEnumerator SignOut_GivesTheRelayBack()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            Task<FlockRelayConnection> opening = held[0].OpenRelayAsync();
            yield return Done(opening, "the relay opened");

            _h.Client.Authentication.Logout();
            yield return FlockTestWait.Until(() => opening.Result.HasStopped, "the relay closed once the sign-in ended");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.SignedOut, held[0].EndReason);
            yield return FlockTestWait.Until(() => _relay.Reservations == 0, "the address was given back");
        }

        [UnityTest]
        public IEnumerator OpenRelay_AfterTheRelayStopped_OpensANewOne()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return Hosted(multiplayer, held);
            Task<FlockRelayConnection> first = held[0].OpenRelayAsync();
            yield return Done(first, "the relay opened");
            first.Result.Close();

            Task<FlockRelayConnection> second = held[0].OpenRelayAsync();
            yield return Done(second, "a new relay opened");
            Assert.IsFalse(second.IsFaulted, second.Exception?.InnerException?.Message);
            Assert.AreNotSame(first.Result, second.Result);
            Assert.IsTrue(second.Result.IsOpen);
            Assert.AreSame(second.Result, held[0].Relay);
        }
    }
}
