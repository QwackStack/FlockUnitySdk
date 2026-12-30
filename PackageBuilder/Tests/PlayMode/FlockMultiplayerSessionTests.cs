using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Flock.Exceptions;
using Flock.Http;
using Flock.Providers;
using Flock.Tests.Support;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Flock.Tests.PlayMode
{
    // The player's multiplayer session on real frames against a session server in memory: one held session per sign-in, changed
    // only by the newest answer, its events, every way it ends, its heartbeats, and its calls.
    public class FlockMultiplayerSessionTests
    {
        private const string A = "player-a";
        private const string B = "player-b";
        private const string C = "player-c";

        private FlockTestClient _h;
        private FakeSessionServer _server;

        [SetUp]
        public void SetUp()
        {
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Dispose();
            _h = null;
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
        }

        private FlockMultiplayerProvider SignedInAs(string player, int retries = 0, int retryWaitMilliseconds = 50)
        {
            _server = new FakeSessionServer();
            _h = FlockTestClient.Create(new FlockFakeTransport(), config =>
            {
                config.PartyRefreshInterval = TimeSpan.Zero;
                if (retries > 0)
                    config.RetryPolicy = new RetryPolicy { MaxRetries = retries, InitialDelay = TimeSpan.FromMilliseconds(retryWaitMilliseconds), UseJitter = false };
            });
            FlockHttpClient.Configure(_server);
            _h.LoginAs(player);
            return _h.Client.Multiplayer;
        }

        private static IEnumerator Done(Task task, string what) => FlockTestWait.Until(() => task.IsCompleted, what);

        private static IEnumerator RealSeconds(float seconds)
        {
            DateTime until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
                yield return null;
        }

        private static string[] Ids(FlockMultiplayerSession session) => session.Players.Select(player => player.PlayerId).ToArray();

        private static T Failure<T>(Task task) where T : Exception
        {
            Assert.IsTrue(task.IsFaulted, "The call failed");
            T failure = task.Exception.InnerException as T;
            Assert.IsNotNull(failure, $"The call failed with {typeof(T).Name}, not {task.Exception.InnerException?.GetType().Name}");
            return failure;
        }

        // A session A hosts with B seated, held by this game as A.
        private IEnumerator HostWithB(FlockMultiplayerProvider multiplayer, List<FlockMultiplayerSession> held)
        {
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "the session was hosted");
            Assert.IsFalse(hosted.IsFaulted, "Precondition: hosted");
            _server.Joins(_server.ById(hosted.Result.Id), B);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(hosted.Result.Id);
            yield return Done(read, "the session was read");
            CollectionAssert.AreEqual(new[] { A, B }, Ids(hosted.Result), "Precondition: B is seated");
            held.Add(hosted.Result);
        }

        // ---- getting a session ----

        [UnityTest]
        public IEnumerator HostSession_HoldsThePlayerAsHostAndOnlyPlayer_AndSendsOnlyWhatWasGiven()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "the session was hosted");

            FlockMultiplayerSession session = hosted.Result;
            Assert.IsTrue(session.IsHost);
            CollectionAssert.AreEqual(new[] { A }, Ids(session));
            Assert.AreEqual(8, session.MaxPlayers, "The game's default size");
            Assert.IsNull(session.Connection, "Nothing published yet");
            Assert.IsFalse(string.IsNullOrEmpty(session.JoinCode));
            Assert.AreEqual("{}", _server.RequestsTo(FakeSessionServer.Host)[0].JsonBody, "Nothing given, nothing sent");
            Assert.AreSame(session, multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator HostSession_SendsTheSizeAndData_AndTryGetDataReadsThem()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync(4, new Dictionary<string, object> { { "map", "dust" }, { "rounds", 3 } });
            yield return Done(hosted, "the session was hosted");

            JObject sent = JObject.Parse(_server.RequestsTo(FakeSessionServer.Host)[0].JsonBody);
            Assert.AreEqual(4, (int)sent["max_players"]);
            Assert.AreEqual(4, hosted.Result.MaxPlayers);
            Assert.IsTrue(hosted.Result.TryGetData("rounds", out int rounds) && rounds == 3);
            Assert.IsTrue(hosted.Result.TryGetData("map", out string map) && map == "dust");
            Assert.IsFalse(hosted.Result.TryGetData("map", out int _), "A word is not a number");
        }

        [UnityTest]
        public IEnumerator JoinSession_ByCode_ShowsEveryPlayerLongestSeatedFirst()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            _server.Joins(onServer, C);

            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(" " + onServer.Code.ToLowerInvariant() + " ");
            yield return Done(joined, "the session was joined");

            CollectionAssert.AreEqual(new[] { B, C, A }, Ids(joined.Result));
            Assert.AreEqual(B, joined.Result.HostPlayerId);
            Assert.IsFalse(joined.Result.IsHost);
        }

        [UnityTest]
        public IEnumerator GetSession_ReturnsTheHeldObject_AndRefusesASessionNeverSeatedIn()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "the session was hosted");
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(hosted.Result.Id);
            yield return Done(read, "the session was read");
            Assert.AreSame(hosted.Result, read.Result);

            Task<FlockMultiplayerSession> stranger = multiplayer.GetSessionAsync(_server.HostedBy(C).Id);
            yield return Done(stranger, "a stranger's session was asked for");
            Assert.AreEqual(FlockErrorCode.MultiplayerSessionNotFound, Failure<FlockException>(stranger).ErrorCode);
        }

        [UnityTest]
        public IEnumerator GetSession_OfASessionThePlayerLeft_ComesBackEnded_AndIsNotHeld()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            _server.Joins(onServer, A);
            _server.Leaves(onServer, A);

            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(onServer.Id);
            yield return Done(read, "the past session was read");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Left, read.Result.EndReason);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator AReadOfASessionThePlayerLeft_IsNotReadAgainForTheHeldSessionsAnswers()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session theirs = _server.HostedBy(B);
            _server.Joins(theirs, A);
            _server.Leaves(theirs, A);
            _server.HeartbeatSeconds = 1;
            Task<FlockMultiplayerSession> mine = multiplayer.HostSessionAsync();
            yield return Done(mine, "hosted");

            FakeSessionServer.Held answer = _server.HoldNext(FakeSessionServer.Read);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(theirs.Id);
            yield return FlockTestWait.Until(() => answer.Arrived, "The past session's read is on its way");
            // The held session's heartbeat is answered while that read is on its way, and its answer is taken.
            _server.Joins(_server.ById(mine.Result.Id), C);
            yield return FlockTestWait.Until(() => Ids(mine.Result).Contains(C), "A heartbeat's answer was taken");
            answer.Release();
            yield return Done(read, "the past session was read");

            Assert.IsFalse(read.IsFaulted, "Read");
            Assert.AreEqual(1, _server.Count(FakeSessionServer.Read), "Read once: the held session's answers say nothing about it");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Left, read.Result.EndReason, "Handed back ended as left");
            Assert.AreSame(mine.Result, multiplayer.Sessions.Held, "The held session is untouched");
            Assert.IsFalse(mine.Result.HasEnded);
        }

        [UnityTest]
        public IEnumerator AReadSentBeforeLeaving_DoesNotBringTheSessionBack()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FlockMultiplayerSession session = held[0];

            FakeSessionServer.Held answer = _server.HoldNext(FakeSessionServer.Read);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(session.Id);
            yield return FlockTestWait.Until(() => answer.Arrived, "A read that sees the player seated is on its way");
            Task leave = session.LeaveAsync();
            yield return Done(leave, "left");
            answer.Release();
            yield return Done(read, "the read finished");

            Assert.IsFalse(read.IsFaulted, "Read");
            Assert.IsNull(multiplayer.Sessions.Held, "The older read did not take the session back up");
            Assert.IsTrue(read.Result.HasEnded, "What it handed back has ended");
            Assert.IsNull(multiplayer.Sessions.HeartbeatIntervalForTesting, "No heartbeat runs for it");
        }

        [UnityTest]
        public IEnumerator AReadSentBeforeRejoining_DoesNotEndTheSessionAgain()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(joined, "joined");
            _server.Drops(onServer, A);

            FakeSessionServer.Held answer = _server.HoldNext(FakeSessionServer.Read);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(onServer.Id);
            yield return FlockTestWait.Until(() => answer.Arrived, "A read that sees the seat dropped is on its way");
            Task<FlockMultiplayerSession> rejoined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(rejoined, "joined again");
            Assert.AreSame(joined.Result, rejoined.Result, "Precondition: the same session, seated again");
            answer.Release();
            yield return Done(read, "the read finished");

            Assert.IsFalse(joined.Result.HasEnded, "A read sent before rejoining says nothing about the seat now");
            Assert.AreSame(joined.Result, multiplayer.Sessions.Held);
        }

        // ---- one seat at a time ----

        [UnityTest]
        public IEnumerator HostingAnotherSession_EndsTheHeldOneAtOnce_AsMovedToAnotherSession()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> first = multiplayer.HostSessionAsync();
            yield return Done(first, "the first session was hosted");
            List<string> ended = new List<string>();
            first.Result.Ended += ended.Add;

            Task<FlockMultiplayerSession> second = multiplayer.HostSessionAsync();
            yield return Done(second, "the second session was hosted");
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.MovedToAnotherSession }, ended);
            Assert.AreSame(second.Result, multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator JoiningAnotherSession_EndsTheHeldOneAtOnce_AsMovedToAnotherSession()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> first = multiplayer.HostSessionAsync();
            yield return Done(first, "the first session was hosted");
            List<string> ended = new List<string>();
            first.Result.Ended += ended.Add;

            Task<FlockMultiplayerSession> second = multiplayer.JoinSessionAsync(_server.HostedBy(B).Code);
            yield return Done(second, "another session was joined");
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.MovedToAnotherSession }, ended);
        }

        // ---- the newest answer wins ----

        [UnityTest]
        public IEnumerator AReadSentBeforeThisGamesChangeFinished_IsReadAgain_AndChangesNothingBack()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FlockMultiplayerSession session = held[0];
            int hostChanges = 0;
            session.HostChanged += () => hostChanges++;

            FakeSessionServer.Held readBeforeTheChange = _server.HoldNext(FakeSessionServer.Read);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(session.Id);
            yield return FlockTestWait.Until(() => readBeforeTheChange.Arrived, "A read that sees A hosting is on its way");
            Task handOver = session.MakeHostAsync(B);
            yield return Done(handOver, "hosting was handed over");
            Assert.AreEqual(1, hostChanges);

            readBeforeTheChange.Release();
            yield return Done(read, "the old read landed");
            Assert.IsFalse(session.IsHost, "The read sent before the change did not put A back");
            Assert.AreEqual(1, hostChanges);
            Assert.AreEqual(2, _server.Count(FakeSessionServer.Read) - 1, "The overtaken read was read again");
        }

        [UnityTest]
        public IEnumerator AnOlderReadLandingAfterANewerOne_ChangesNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FlockMultiplayerSession session = held[0];
            int playerChanges = 0;
            session.PlayersChanged += () => playerChanges++;

            FakeSessionServer.Held older = _server.HoldNext(FakeSessionServer.Read);
            Task<FlockMultiplayerSession> olderRead = multiplayer.GetSessionAsync(session.Id);
            yield return FlockTestWait.Until(() => older.Arrived, "A read that sees A and B is on its way");
            _server.Joins(_server.ById(session.Id), C);
            Task<FlockMultiplayerSession> newer = multiplayer.GetSessionAsync(session.Id);
            yield return Done(newer, "a newer read landed");
            CollectionAssert.AreEqual(new[] { A, B, C }, Ids(session));

            older.Release();
            yield return Done(olderRead, "the older read landed");
            CollectionAssert.AreEqual(new[] { A, B, C }, Ids(session), "The older read did not take C away");
            Assert.AreEqual(1, playerChanges);
        }

        // ---- events ----

        [UnityTest]
        public IEnumerator Events_SeeTheSessionAlreadyUpdated()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FlockMultiplayerSession session = held[0];
            List<string> seen = new List<string>();
            session.PlayersChanged += () => seen.Add("players " + string.Join(",", Ids(session)));
            session.HostChanged += () => seen.Add("host " + session.HostPlayerId + " isHost=" + session.IsHost);
            session.ConnectionChanged += () => seen.Add("connection " + session.Connection?.Mode);
            IReadOnlyList<FlockMultiplayerSessionPlayer> before = session.Players;

            Task publish = session.PublishConnectionAsync("direct", new Dictionary<string, object> { { "port", 7777 } });
            yield return Done(publish, "the connection was published");
            _server.Joins(_server.ById(session.Id), C);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(session.Id);
            yield return Done(read, "the session was read");
            Task handOver = session.MakeHostAsync(B);
            yield return Done(handOver, "hosting was handed over");

            // The hand-over clears the old host's address, so ConnectionChanged follows HostChanged and sees no connection.
            CollectionAssert.AreEqual(new[] { "connection direct", "players " + A + "," + B + "," + C, "host " + B + " isHost=False", "connection " }, seen);
            CollectionAssert.AreEqual(new[] { A, B }, before.Select(player => player.PlayerId).ToArray(), "A list handed out earlier keeps its players");
        }

        [UnityTest]
        public IEnumerator Events_SeeTheHeartbeatAlreadyFollowingTheReading()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            Assert.AreEqual(TimeSpan.FromSeconds(20), multiplayer.Sessions.HeartbeatIntervalForTesting, "Precondition: the first interval");
            TimeSpan? intervalSeen = null;
            hosted.Result.PlayersChanged += () => intervalSeen = multiplayer.Sessions.HeartbeatIntervalForTesting;

            // One reading brings a new player and a new interval together.
            _server.HeartbeatSeconds = 8;
            _server.Joins(_server.ById(hosted.Result.Id), B);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(hosted.Result.Id);
            yield return Done(read, "read");
            Assert.AreEqual(TimeSpan.FromSeconds(8), intervalSeen, "Inside the handler the heartbeat already follows the reading's interval");
        }

        [UnityTest]
        public IEnumerator HostChanged_FollowsTheHostEpoch_EvenWhenHostingCameBack()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FlockMultiplayerSession session = held[0];
            int hostChanges = 0;
            session.HostChanged += () => hostChanges++;

            FakeSessionServer.Session onServer = _server.ById(session.Id);
            _server.MakesHost(onServer, B);
            _server.MakesHost(onServer, A);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(session.Id);
            yield return Done(read, "the session was read");
            Assert.AreEqual(1, hostChanges, "Hosting moved twice; the same host, a new term");
            Assert.IsTrue(session.IsHost);
        }

        [UnityTest]
        public IEnumerator ConnectionChanged_FollowsTheConnectionEpoch_EvenWithTheSameValues()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "the session was hosted");
            FlockMultiplayerSession session = hosted.Result;
            int connectionChanges = 0;
            session.ConnectionChanged += () => connectionChanges++;

            Dictionary<string, object> values = new Dictionary<string, object> { { "address", "192.168.1.20" }, { "port", 7777 } };
            Task first = session.PublishConnectionAsync("direct", values);
            yield return Done(first, "published");
            Task again = session.PublishConnectionAsync("direct", values);
            yield return Done(again, "published again");
            Assert.AreEqual(2, connectionChanges, "Each publish is a new connection for the players to take up");
        }

        [UnityTest]
        public IEnumerator AHandlerThatThrows_IsLogged_AndTheOtherEventsStillRun()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FlockMultiplayerSession session = held[0];
            int hostChanges = 0;
            session.PlayersChanged += () => throw new InvalidOperationException("the game's handler broke");
            session.HostChanged += () => hostChanges++;

            LogAssert.Expect(LogType.Error, new Regex("FlockMultiplayerSession.PlayersChanged subscriber threw"));
            _server.Leaves(_server.ById(session.Id), A);
            _server.Joins(_server.ById(session.Id), A);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(session.Id);
            yield return Done(read, "the session was read");
            Assert.AreEqual(1, hostChanges, "HostChanged still ran");
        }

        // ---- the host's calls and join tokens ----

        [UnityTest]
        public IEnumerator PublishConnection_SendsTheModeWithItsValues_AndRefusesWhatIsNotAllowed()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "the session was hosted");
            FlockMultiplayerSession session = hosted.Result;

            Task publish = session.PublishConnectionAsync("direct", new Dictionary<string, object> { { "address", "192.168.1.20" }, { "port", 7777 } });
            yield return Done(publish, "published");
            JObject sent = JObject.Parse(_server.RequestsTo(FakeSessionServer.Publish)[0].JsonBody);
            Assert.AreEqual("direct", (string)sent["connection_info"]["mode"]);
            Assert.AreEqual(7777, (int)sent["connection_info"]["port"]);
            Assert.AreEqual("direct", session.Connection.Mode);
            Assert.IsTrue(session.Connection.TryGetValue("port", out int port) && port == 7777);

            int sentSoFar = _server.TotalRequests;
            Failure<FlockValidationException>(session.PublishConnectionAsync(""));
            Assert.AreEqual(sentSoFar, _server.TotalRequests, "An empty mode is refused before sending");
            Task tooLong = session.PublishConnectionAsync(new string('m', 33));
            yield return Done(tooLong, "a long mode was refused");
            Assert.AreEqual("request.validation_failed", Failure<FlockException>(tooLong).Code, "The server's rule, kept as the server's");
        }

        [UnityTest]
        public IEnumerator MakeHost_HandsHostingOver_AndTheServersRefusalsKeepTheirCodes()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FlockMultiplayerSession session = held[0];
            int readsBefore = _server.Count(FakeSessionServer.Read);

            Task outsider = session.MakeHostAsync(C);
            yield return Done(outsider, "a player without a seat was named");
            Assert.AreEqual(FlockErrorCode.MultiplayerTargetNotAParticipant, Failure<FlockException>(outsider).ErrorCode);

            Task handOver = session.MakeHostAsync(B);
            yield return Done(handOver, "hosting was handed over");
            Assert.IsFalse(session.IsHost);

            Task again = session.MakeHostAsync(B);
            yield return Done(again, "a member tried to hand hosting over");
            Assert.AreEqual(FlockErrorCode.MultiplayerNotHost, Failure<FlockException>(again).ErrorCode);
            Task end = session.EndAsync();
            yield return Done(end, "a member tried to end the session");
            Assert.AreEqual(FlockErrorCode.MultiplayerNotHost, Failure<FlockException>(end).ErrorCode);
            Assert.IsFalse(session.HasEnded, "A refusal for not hosting does not end the seat");
            Assert.AreEqual(readsBefore, _server.Count(FakeSessionServer.Read), "Only a refusal saying the player is out reads the session to learn why");
        }

        [UnityTest]
        public IEnumerator JoinTokens_AMemberAsks_TheHostVerifies_AndAWrongOneIsRefused()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(B);
            FakeSessionServer.Session onServer = _server.HostedBy(A);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(joined, "B joined");
            Task<FlockMultiplayerSessionJoinToken> asked = joined.Result.RequestJoinTokenAsync();
            yield return Done(asked, "B asked for a token");
            Assert.AreEqual(60, asked.Result.ExpiresInSeconds);
            Task<string> notHost = joined.Result.VerifyJoinTokenAsync(asked.Result.Token);
            yield return Done(notHost, "B tried to verify");
            Assert.AreEqual(FlockErrorCode.MultiplayerNotHost, Failure<FlockException>(notHost).ErrorCode);

            _h.LoginAs(A);
            Task<FlockMultiplayerSession> hostView = multiplayer.GetSessionAsync(onServer.Id);
            yield return Done(hostView, "A read its session");
            Task<string> verified = hostView.Result.VerifyJoinTokenAsync(asked.Result.Token);
            yield return Done(verified, "A verified B's token");
            Assert.AreEqual(B, verified.Result);
            Task<string> garbage = hostView.Result.VerifyJoinTokenAsync("garbage");
            yield return Done(garbage, "A verified garbage");
            Assert.AreEqual(FlockErrorCode.MultiplayerInvalidJoinToken, Failure<FlockException>(garbage).ErrorCode);
            Assert.IsFalse(hostView.Result.HasEnded, "A refused token does not end the seat");
        }

        // ---- every way a session ends ----

        [UnityTest]
        public IEnumerator Leaving_EndsAsLeftOnce_AndLaterCallsAreRefusedWithoutARequest()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(joined, "joined");
            List<string> ended = new List<string>();
            joined.Result.Ended += ended.Add;

            Task leave = joined.Result.LeaveAsync();
            yield return Done(leave, "left");
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.Left }, ended);
            Assert.IsNull(multiplayer.Sessions.Held);
            int sent = _server.TotalRequests;
            Failure<FlockValidationException>(joined.Result.RequestJoinTokenAsync());
            Failure<FlockValidationException>(joined.Result.LeaveAsync());
            Assert.AreEqual(sent, _server.TotalRequests);
        }

        [UnityTest]
        public IEnumerator Leaving_WhenTheServerSaysThePlayerIsAlreadyOut_StillEndsAsLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(joined, "joined");
            _server.Drops(onServer, A);

            Task leave = joined.Result.LeaveAsync();
            yield return Done(leave, "the leave finished");
            Assert.IsFalse(leave.IsFaulted);
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Left, joined.Result.EndReason);
        }

        [UnityTest]
        public IEnumerator TheHostLeavingAlone_EndsAsLeft_NotAsHostLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");

            Task leave = hosted.Result.LeaveAsync();
            yield return Done(leave, "left");
            Assert.AreEqual("host_left", _server.ById(hosted.Result.Id).EndedReason, "Precondition: the server closed it as host_left");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Left, hosted.Result.EndReason, "The game left it");
        }

        [UnityTest]
        public IEnumerator ALeaveOnItsWayForOneSession_LeavesAnotherSessionsEndAsTheServerGivesIt()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> first = multiplayer.HostSessionAsync();
            yield return Done(first, "the first was hosted");
            FakeSessionServer.Held leaveAnswer = _server.HoldNext(FakeSessionServer.Leave);
            Task leave = first.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => leaveAnswer.Arrived, "The first's leave is on its way");
            Task<FlockMultiplayerSession> second = multiplayer.HostSessionAsync();
            yield return Done(second, "the second was hosted");

            // The second expires on the server while the first's leave is still on its way, and this game reads it.
            _server.Ends(_server.ById(second.Result.Id), "expired");
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(second.Result.Id);
            yield return Done(read, "the second was read");
            Assert.AreEqual("expired", second.Result.EndReason, "The second ends with the server's reason, not as the first's leave");

            leaveAnswer.Release();
            yield return Done(leave, "the first's leave finished");
            Assert.AreEqual("expired", second.Result.EndReason, "And stays so");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.MovedToAnotherSession, first.Result.EndReason, "The first stays as it ended");
        }

        [UnityTest]
        public IEnumerator ALeaveAnsweredForAnEarlierSession_KeepsTheNewerLeaveThisGames()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> first = multiplayer.HostSessionAsync();
            yield return Done(first, "the first was hosted");
            FakeSessionServer.Held firstLeave = _server.HoldNext(FakeSessionServer.Leave);
            Task leftFirst = first.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => firstLeave.Arrived, "The first's leave is on its way");
            Task<FlockMultiplayerSession> second = multiplayer.HostSessionAsync();
            yield return Done(second, "the second was hosted");

            // The second is left too, alone, which closes it as host_left on the server.
            FakeSessionServer.Held secondLeave = _server.HoldNext(FakeSessionServer.Leave);
            Task leftSecond = second.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => secondLeave.Arrived, "The second's leave is on its way");
            firstLeave.Release();
            yield return Done(leftFirst, "the first's leave finished");

            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(second.Result.Id);
            yield return Done(read, "the second was read");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Left, second.Result.EndReason, "The first leave's answer did not forget the second: the game's own leave is left");
            secondLeave.Release();
            yield return Done(leftSecond, "the second's leave finished");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Left, second.Result.EndReason, "And stays so");
        }

        [UnityTest]
        public IEnumerator Ending_EndsAsEndedByHost()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            List<string> ended = new List<string>();
            hosted.Result.Ended += ended.Add;

            Task end = hosted.Result.EndAsync();
            yield return Done(end, "ended");
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.EndedByHost }, ended);
        }

        [UnityTest]
        public IEnumerator ACallThatFindsTheSessionOver_ReadsWhy_AndEndsWithTheServersReason()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(joined, "joined");
            _server.Ends(onServer, "expired");
            int readsBefore = _server.Count(FakeSessionServer.Read);

            Task<FlockMultiplayerSessionJoinToken> asked = joined.Result.RequestJoinTokenAsync();
            yield return Done(asked, "the call found the session over");
            Assert.AreEqual(FlockErrorCode.MultiplayerSessionNotFound, Failure<FlockException>(asked).ErrorCode);
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Expired, joined.Result.EndReason);
            Assert.AreEqual(readsBefore + 1, _server.Count(FakeSessionServer.Read), "Read once to learn why");
        }

        [UnityTest]
        public IEnumerator ACallThatFindsThePlayerDropped_EndsAsDropped()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(joined, "joined");
            _server.Drops(onServer, A);

            Task<FlockMultiplayerSessionJoinToken> asked = joined.Result.RequestJoinTokenAsync();
            yield return Done(asked, "the call found the seat gone");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Dropped, joined.Result.EndReason);
        }

        [UnityTest]
        public IEnumerator APlayerTheHostRemoved_EndsAsKicked_WhateverHappenedToTheSessionSince([Values] bool sessionEndedSince, [Values] bool readRefused)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(joined, "joined");
            List<string> ended = new List<string>();
            joined.Result.Ended += ended.Add;
            _server.Kicks(onServer, A);
            if (sessionEndedSince)
                _server.Ends(onServer);
            if (readRefused)
            {
                _server.AnswerNext(FakeSessionServer.JoinToken, FakeSessionServer.Refused(403, "multiplayer.kicked"));
                _server.AnswerNext(FakeSessionServer.Read, FakeSessionServer.Refused(404, "multiplayer.session_not_found"));
            }

            Task<FlockMultiplayerSessionJoinToken> asked = joined.Result.RequestJoinTokenAsync();
            yield return Done(asked, "the call found the seat gone");
            yield return FlockTestWait.Until(() => ended.Count == 1, "the end was told");
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.Kicked }, ended);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator AHeartbeatThatFindsThePlayerRemoved_EndsTheSessionAsKicked_AndTheyCannotJoinAgain()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.HeartbeatSeconds = 1;
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(joined, "joined");
            int warnings = _h.Logger.Warnings.Count;
            _server.Kicks(onServer, A);
            yield return FlockTestWait.Until(() => joined.Result.HasEnded, "The next heartbeat found the seat gone");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Kicked, joined.Result.EndReason);
            Assert.AreEqual(warnings, _h.Logger.Warnings.Count, string.Join(" | ", _h.Logger.Warnings));

            Task<FlockMultiplayerSession> again = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(again, "refused");
            Assert.AreEqual(FlockErrorCode.MultiplayerKicked, Failure<FlockException>(again).ErrorCode);
        }

        [UnityTest]
        public IEnumerator APlayerDroppedBeforeTheSessionEnded_EndsAsDropped()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(joined, "joined");
            _server.Drops(onServer, A);
            _server.Ends(onServer);

            Task<FlockMultiplayerSessionJoinToken> asked = joined.Result.RequestJoinTokenAsync();
            yield return Done(asked, "the call found the seat gone");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Dropped, joined.Result.EndReason);
        }

        [UnityTest]
        public IEnumerator ACallWhoseSessionCannotBeReadAgain_EndsAsDropped()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            _server.AnswerNext(FakeSessionServer.JoinToken, FakeSessionServer.Refused(404, "multiplayer.session_not_found"));
            _server.AnswerNext(FakeSessionServer.Read, FakeSessionServer.Refused(404, "multiplayer.session_not_found"));

            Task<FlockMultiplayerSessionJoinToken> asked = hosted.Result.RequestJoinTokenAsync();
            yield return Done(asked, "the call found the session gone");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Dropped, hosted.Result.EndReason);
        }

        [UnityTest]
        public IEnumerator ASessionNoLongerReadable_WhileThisGamesLeaveIsOnItsWay_EndsAsLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            List<string> ended = new List<string>();
            held[0].Ended += ended.Add;
            FakeSessionServer.Held leaveAnswer = _server.HoldNext(FakeSessionServer.Leave);
            Task leave = held[0].LeaveAsync();
            yield return FlockTestWait.Until(() => leaveAnswer.Arrived, "The leave is on its way");

            // A call the game sent meanwhile finds the seat gone, and the read that would say why is refused.
            _server.AnswerNext(FakeSessionServer.Read, FakeSessionServer.Refused(404, "multiplayer.session_not_found"));
            Task<FlockMultiplayerSessionJoinToken> asked = held[0].RequestJoinTokenAsync();
            yield return Done(asked, "the call found the seat gone");
            Assert.AreEqual(2, _server.Count(FakeSessionServer.Read), "Precondition: the read that seated B, then one to learn why");
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.Left }, ended, "Gone because this game left it");

            leaveAnswer.Release();
            yield return Done(leave, "the leave finished");
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.Left }, ended, "Ended once");
        }

        // ---- sign-in ----

        [UnityTest]
        public IEnumerator SignOut_EndsTheSessionAtOnce_RaisesEndedOnTheNextFrame_AndRefusesItsCalls()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            List<string> ended = new List<string>();
            hosted.Result.Ended += ended.Add;

            _h.Client.Authentication.Logout();
            Assert.AreEqual(FlockMultiplayerSessionEndReason.SignedOut, hosted.Result.EndReason, "Ended in the same frame as the sign-out");
            int sent = _server.TotalRequests;
            Failure<FlockValidationException>(hosted.Result.EndAsync());
            Assert.AreEqual(sent, _server.TotalRequests);
            yield return FlockTestWait.Until(() => ended.Count == 1, "Ended was raised");
            yield return RealSeconds(0.2f);
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.SignedOut }, ended);
        }

        [UnityTest]
        public IEnumerator APlayerSwitch_ThenGettingTheSession_EndsTheOldPlayersSessionAsSignedOut()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            List<string> ended = new List<string>();
            held[0].Ended += ended.Add;

            _h.LoginAs(B);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(held[0].Id);
            yield return Done(read, "B read the session");
            Assert.AreNotSame(held[0], read.Result, "B gets a session object of its own");
            Assert.IsFalse(read.Result.HasEnded);
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.SignedOut }, ended);
        }

        [UnityTest]
        public IEnumerator ALeaveRefusedAfterTheSignInEnded_EndsTheSessionAsSignedOut()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            List<string> ended = new List<string>();
            held[0].Ended += ended.Add;
            _server.Leaves(_server.ById(held[0].Id), A);
            FakeSessionServer.Held answer = _server.HoldNext(FakeSessionServer.Leave);
            Task leave = held[0].LeaveAsync();
            yield return FlockTestWait.Until(() => answer.Arrived, "A's leave is on its way, to be refused as already out");

            // B signs in, and the refusal lands before the frame check runs.
            _h.LoginAs(B);
            answer.Release();
            yield return Done(leave, "A's leave landed");
            yield return null;

            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.SignedOut }, ended, "Ended once, with the reason it already read as");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.SignedOut, held[0].EndReason);
        }

        [UnityTest]
        public IEnumerator AChangeAnswerOlderThanAReadAlreadyTaken_ChangesNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FakeSessionServer.Held handOver = _server.HoldNext(FakeSessionServer.MakeHost);
            Task makeB = held[0].MakeHostAsync(B);
            yield return FlockTestWait.Until(() => handOver.Arrived, "A's hand-over to B is on its way, its answer showing B hosting");
            _server.MakesHost(_server.ById(held[0].Id), A);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(held[0].Id);
            yield return Done(read, "the session was read");
            Assert.IsTrue(held[0].IsHost, "Precondition: the read shows B handed hosting back");
            int changes = 0;
            held[0].HostChanged += () => changes++;

            handOver.Release();
            yield return Done(makeB, "the hand-over's answer landed last");
            Assert.IsFalse(makeB.IsFaulted);
            Assert.IsTrue(held[0].IsHost, "An answer older than the read changes nothing");
            Assert.AreEqual(0, changes);
        }

        [UnityTest]
        public IEnumerator ALateChangeAnswerFromTheLastSignIn_DoesNotSendTheNewPlayersReadAgain()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FakeSessionServer.Held publish = _server.HoldNext(FakeSessionServer.Publish);
            Task published = held[0].PublishConnectionAsync("direct");
            yield return FlockTestWait.Until(() => publish.Arrived, "A's publish is on its way");

            _h.LoginAs(B);
            int readsBefore = _server.Count(FakeSessionServer.Read);
            FakeSessionServer.Held read = _server.HoldNext(FakeSessionServer.Read);
            Task<FlockMultiplayerSession> seenByB = multiplayer.GetSessionAsync(held[0].Id);
            yield return FlockTestWait.Until(() => read.Arrived, "B's read is on its way");
            publish.Release();
            yield return Done(published, "A's publish landed");
            read.Release();
            yield return Done(seenByB, "B read the session");

            Assert.IsFalse(seenByB.IsFaulted, "B's read was taken");
            Assert.AreEqual(1, _server.Count(FakeSessionServer.Read) - readsBefore, "A's answer did not send B's read again");
        }

        [UnityTest]
        public IEnumerator ALateChangeAnswerFromTheLastSignIn_LeavesTheNewPlayersSessionAlone()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FakeSessionServer.Held answer = _server.HoldNext(FakeSessionServer.Publish);
            Task publish = held[0].PublishConnectionAsync("direct");
            yield return FlockTestWait.Until(() => answer.Arrived, "A's publish is on its way, its answer showing A and B");

            _h.LoginAs(B);
            _server.Joins(_server.ById(held[0].Id), C);
            Task<FlockMultiplayerSession> seenByB = multiplayer.GetSessionAsync(held[0].Id);
            yield return Done(seenByB, "B read the session");
            int changes = 0;
            seenByB.Result.PlayersChanged += () => changes++;

            answer.Release();
            yield return Done(publish, "A's publish landed");
            CollectionAssert.AreEqual(new[] { A, B, C }, Ids(seenByB.Result), "An answer A asked for changes nothing for B");
            Assert.AreEqual(0, changes);
        }

        [UnityTest]
        public IEnumerator HostSession_WhoseSignInEndedOnTheWay_IsCancelled_AndHoldsNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Held answer = _server.HoldNext(FakeSessionServer.Host);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return FlockTestWait.Until(() => answer.Arrived, "The host request is on its way");
            _h.LoginAs(B);
            answer.Release();
            yield return Done(hosted, "the answer landed");
            Assert.IsTrue(hosted.IsCanceled);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator JoinSession_WhoseSignInEndedOnTheWay_IsCancelled_AndHoldsNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            FakeSessionServer.Held answer = _server.HoldNext(FakeSessionServer.Join);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return FlockTestWait.Until(() => answer.Arrived, "The join is on its way");
            _h.LoginAs(C);
            answer.Release();
            yield return Done(joined, "the answer landed");
            Assert.IsTrue(joined.IsCanceled);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator GetSession_WhoseSignInEndedOnTheWay_IsCancelled_AndHoldsNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(A);
            FakeSessionServer.Held answer = _server.HoldNext(FakeSessionServer.Read);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(onServer.Id);
            yield return FlockTestWait.Until(() => answer.Arrived, "The read is on its way");
            _h.LoginAs(B);
            answer.Release();
            yield return Done(read, "the answer landed");
            Assert.IsTrue(read.IsCanceled);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator ARetryAfterAPlayerSwitch_IsNotSentAsTheNewPlayer()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, retries: 1);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            _server.AnswerNext(FakeSessionServer.MakeHost, FakeSessionServer.Refused(429, "request.rate_limited"));
            FakeSessionServer.Held firstTry = _server.HoldNext(FakeSessionServer.MakeHost);
            Task handOver = held[0].MakeHostAsync(B);
            yield return FlockTestWait.Until(() => firstTry.Arrived, "The first try is on its way");
            _h.LoginAs(C);
            firstTry.Release();
            yield return Done(handOver, "the call gave up");
            Assert.IsTrue(handOver.IsCanceled);
            Assert.AreEqual(1, _server.Count(FakeSessionServer.MakeHost), "The retry did not go out as the new player");
        }

        [UnityTest]
        public IEnumerator SignedOut_AndEmptyInputs_AreRefusedWithoutARequest()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            int sent = _server.TotalRequests;
            Failure<FlockValidationException>(multiplayer.JoinSessionAsync(""));
            Failure<FlockValidationException>(multiplayer.GetSessionAsync(null));
            Failure<FlockValidationException>(hosted.Result.MakeHostAsync(""));
            Failure<FlockValidationException>(hosted.Result.VerifyJoinTokenAsync(""));
            Assert.AreEqual(sent, _server.TotalRequests);

            _h.Client.Authentication.Logout();
            Failure<FlockAuthException>(multiplayer.HostSessionAsync());
            Failure<FlockAuthException>(multiplayer.JoinSessionAsync("ABC123"));
            Failure<FlockAuthException>(multiplayer.GetSessionAsync("01SESSION"));
            Failure<FlockAuthException>(multiplayer.GetMySessionAsync());
            Assert.AreEqual(sent, _server.TotalRequests);
        }

        [UnityTest]
        public IEnumerator AnAnswerThatNamesNoSession_IsAFailure_AndHoldsNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.AnswerNext(FakeSessionServer.Host, FlockFakeTransport.Ok("{\"result\":null}"));
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "the host call finished");
            Failure<FlockNetworkException>(hosted);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        // ---- Flock going away, and quitting ----

        [UnityTest]
        public IEnumerator FlockShuttingDown_EndsTheSessionWithoutRaisingEnded()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            int ended = 0;
            hosted.Result.Ended += _ => ended++;

            FlockClient.Shutdown();
            yield return RealSeconds(0.2f);
            Assert.IsTrue(hosted.Result.HasEnded);
            Assert.AreEqual(0, ended);
        }

        [UnityTest]
        public IEnumerator TheNoDomainReloadReset_EndsTheSession_AndAnAnswerLandingAfterItHoldsNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            FakeSessionServer.Session other = _server.HostedBy(C);
            _server.Joins(other, A);
            FakeSessionServer.Held answer = _server.HoldNext(FakeSessionServer.Read);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(other.Id);
            yield return FlockTestWait.Until(() => answer.Arrived, "A read is on its way");

            FlockClient client = _h.Client;
            MethodInfo reset = typeof(FlockClient).GetMethod("ResetStaticState", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(reset, "FlockClient's reset is where the test expects it");
            try
            {
                // The reset keeps the sign-in, as entering Play Mode does; only the owner's own stop can tell.
                reset.Invoke(null, null);
                Assert.IsTrue(hosted.Result.HasEnded);
                answer.Release();
                yield return Done(read, "the read landed");
                Assert.IsTrue(read.IsCanceled, "An answer for a Flock that has gone holds nothing");
                Assert.IsNull(multiplayer.Sessions.Held);
            }
            finally
            {
                client.Commands?.UnsubscribeFlushTriggers();
                (client.Analytics as FlockAnalyticsProvider)?.StopForShutdown();
                FlockEvents.ClearAll();
            }
        }

        [UnityTest]
        public IEnumerator Quitting_GivesTheSeatUpWithoutWaiting_AndRaisesNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(joined, "joined");
            int ended = 0;
            joined.Result.Ended += _ => ended++;

            FieldInfo field = typeof(FlockBehaviour).GetField("OnQuit", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "FlockBehaviour's quit event is where the test expects it");
            Action quit = (Action)field.GetValue(FlockBehaviour.Instance);
            Delegate[] handlers = quit == null ? new Delegate[0] : quit.GetInvocationList().Where(handler => handler.Target == multiplayer).ToArray();
            Assert.AreEqual(1, handlers.Length, "The provider listens for quitting");
            handlers[0].DynamicInvoke();

            Assert.AreEqual(FlockMultiplayerSessionEndReason.Left, joined.Result.EndReason);
            yield return FlockTestWait.Until(() => _server.Count(FakeSessionServer.Leave) == 1, "The leave went out");
            Assert.IsFalse(onServer.Seated.Contains(A), "The seat is given up on the server");
            Assert.AreEqual(0, ended, "Nothing is raised while the game quits");
        }

        // ---- heartbeats, my session and game versions ----

        [UnityTest]
        public IEnumerator AHeldSession_Heartbeats_AtTheIntervalItsAnswersGive()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.HeartbeatSeconds = 1;
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            Assert.AreEqual(TimeSpan.FromSeconds(1), hosted.Result.HeartbeatInterval, "Precondition: the interval the answer gave");

            yield return RealSeconds(3.5f);
            List<FlockHttpRequest> beats = _server.RequestsTo(FakeSessionServer.Heartbeat);
            Assert.That(beats.Count, Is.InRange(2, 4), "About one a second, each wait a quarter either way");
            Assert.IsTrue(beats.All(beat => beat.Url.Contains("/" + hosted.Result.Id + "/heartbeat")), "Each one names the held session");
        }

        [UnityTest]
        public IEnumerator AnAnswerGivingNoInterval_HeartbeatsEveryTwentySeconds_UntilOneGivesIt()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.HeartbeatSeconds = null;
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            Assert.AreEqual(TimeSpan.FromSeconds(20), hosted.Result.HeartbeatInterval);

            _server.HeartbeatSeconds = 7;
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(hosted.Result.Id);
            yield return Done(read, "read");
            Assert.AreEqual(TimeSpan.FromSeconds(7), hosted.Result.HeartbeatInterval);
        }

        [UnityTest]
        public IEnumerator TheHeartbeats_FollowANewIntervalTheSessionGives()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.HeartbeatSeconds = 10;
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");

            _server.HeartbeatSeconds = 1;
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(hosted.Result.Id);
            yield return Done(read, "a read gave the new interval");
            yield return RealSeconds(3.5f);
            Assert.That(_server.Count(FakeSessionServer.Heartbeat), Is.InRange(2, 4), "At the new interval, not the first one's 10 s");
        }

        [UnityTest]
        public IEnumerator AHeartbeatsAnswer_RefreshesTheSession_WithoutTheGameReadingIt()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.HeartbeatSeconds = 1;
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            int changes = 0;
            hosted.Result.PlayersChanged += () => changes++;

            _server.Joins(_server.ById(hosted.Result.Id), B);
            yield return FlockTestWait.Until(() => changes == 1, "A heartbeat's answer showed B");
            CollectionAssert.AreEqual(new[] { A, B }, Ids(hosted.Result));
            Assert.AreEqual(0, _server.Count(FakeSessionServer.Read), "No read was needed");
        }

        [UnityTest]
        public IEnumerator AHeartbeatRefusedForAnotherReason_EndsNothing_WarnsOnce_AndAReadingStartsThemAgain()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.HeartbeatSeconds = 1;
            _server.AnswerNext(FakeSessionServer.Heartbeat, FakeSessionServer.Refused(400, "request.validation_failed"));
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            yield return FlockTestWait.Until(() => _server.Count(FakeSessionServer.Heartbeat) >= 1, "The heartbeat was refused");
            yield return RealSeconds(2.5f);
            Assert.IsFalse(hosted.Result.HasEnded, "A refusal that says nothing about the seat ends nothing");
            Assert.AreEqual(1, _h.Logger.Warnings.Count(line => line.Contains("no longer kept seated")), "One warning says the seat is no longer kept");
            Assert.AreEqual(1, _server.Count(FakeSessionServer.Heartbeat), "The heartbeats stopped");
            Assert.AreEqual(0, _server.Count(FakeSessionServer.Read), "Nothing was read to learn why");

            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(hosted.Result.Id);
            yield return Done(read, "read");
            yield return FlockTestWait.Until(() => _server.Count(FakeSessionServer.Heartbeat) >= 2, "A reading started the heartbeats again");
        }

        [UnityTest]
        public IEnumerator NoHeartbeat_AfterLeaving()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.HeartbeatSeconds = 1;
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            yield return FlockTestWait.Until(() => _server.Count(FakeSessionServer.Heartbeat) >= 1, "Heartbeats while seated");
            Assert.That(_server.Count(FakeSessionServer.Heartbeat), Is.GreaterThanOrEqualTo(1), "Precondition: heartbeats while seated");

            Task leave = held[0].LeaveAsync();
            yield return Done(leave, "left");
            int beats = _server.Count(FakeSessionServer.Heartbeat);
            yield return RealSeconds(2.5f);
            Assert.AreEqual(beats, _server.Count(FakeSessionServer.Heartbeat), "Nothing is sent for a seat given up");
        }

        [UnityTest]
        public IEnumerator Heartbeats_FollowTheHeldSession_ToTheNextOne()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.HeartbeatSeconds = 1;
            Task<FlockMultiplayerSession> first = multiplayer.HostSessionAsync();
            yield return Done(first, "first hosted");
            Task<FlockMultiplayerSession> second = multiplayer.HostSessionAsync();
            yield return Done(second, "second hosted");
            int before = _server.Count(FakeSessionServer.Heartbeat);

            yield return RealSeconds(2.5f);
            List<FlockHttpRequest> beats = _server.RequestsTo(FakeSessionServer.Heartbeat).Skip(before).ToList();
            Assert.That(beats.Count, Is.GreaterThanOrEqualTo(1), "The second session is kept seated");
            Assert.IsTrue(beats.All(beat => beat.Url.Contains("/" + second.Result.Id + "/")), "Nothing more for the session left behind");
        }

        [UnityTest]
        public IEnumerator NoHeartbeat_AfterTheSignInEnds()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.HeartbeatSeconds = 1;
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            yield return FlockTestWait.Until(() => _server.Count(FakeSessionServer.Heartbeat) >= 1, "Heartbeats while signed in");

            _h.LoginAs(B);
            int beats = _server.Count(FakeSessionServer.Heartbeat);
            yield return RealSeconds(2.5f);
            Assert.AreEqual(beats, _server.Count(FakeSessionServer.Heartbeat), "Nothing is sent for the last player's seat");
        }

        [UnityTest]
        public IEnumerator AHeartbeatThatFindsTheSeatGone_EndsTheSessionAsDropped()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.HeartbeatSeconds = 1;
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            List<string> ended = new List<string>();
            held[0].Ended += ended.Add;
            int warnings = _h.Logger.Warnings.Count;
            int errors = _h.Logger.Errors.Count;

            _server.Drops(_server.ById(held[0].Id), A);
            yield return FlockTestWait.Until(() => ended.Count == 1, "The next heartbeat found the seat gone");
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.Dropped }, ended, "A reading said why");
            Assert.IsNull(multiplayer.Sessions.Held);
            // An ending the session's events tell the game is not a failure: nothing is warned or logged as an error (the test client runs with retries off).
            Assert.AreEqual(warnings, _h.Logger.Warnings.Count, string.Join(" | ", _h.Logger.Warnings));
            Assert.AreEqual(errors, _h.Logger.Errors.Count, string.Join(" | ", _h.Logger.Errors));
        }

        [UnityTest]
        public IEnumerator AHeartbeatThatFindsTheSeatGone_WithRetriesOn_WarnsNothingEither()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, retries: 3);
            _server.HeartbeatSeconds = 1;
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            List<string> ended = new List<string>();
            held[0].Ended += ended.Add;
            int warnings = _h.Logger.Warnings.Count;
            int errors = _h.Logger.Errors.Count;

            _server.Drops(_server.ById(held[0].Id), A);
            yield return FlockTestWait.Until(() => ended.Count == 1, "The next heartbeat found the seat gone");
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.Dropped }, ended);
            Assert.AreEqual(warnings, _h.Logger.Warnings.Count, string.Join(" | ", _h.Logger.Warnings));
            Assert.AreEqual(errors, _h.Logger.Errors.Count, string.Join(" | ", _h.Logger.Errors));
        }

        [UnityTest]
        public IEnumerator AnOlderHeartbeatAnswer_ChangesNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FakeSessionServer.Held beat = _server.HoldNext(FakeSessionServer.Heartbeat);
            _server.HeartbeatSeconds = 1;
            Task<FlockMultiplayerSession> faster = multiplayer.GetSessionAsync(held[0].Id);
            yield return Done(faster, "a read gave the one-second interval");
            yield return FlockTestWait.Until(() => beat.Arrived, "A heartbeat is on its way, its answer showing A and B");

            _server.Joins(_server.ById(held[0].Id), C);
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(held[0].Id);
            yield return Done(read, "a newer read showed C");
            int changes = 0;
            held[0].PlayersChanged += () => changes++;
            beat.Release();
            yield return RealSeconds(0.2f);
            CollectionAssert.AreEqual(new[] { A, B, C }, Ids(held[0]), "The older answer did not take C away");
            Assert.AreEqual(0, changes);
        }

        [UnityTest]
        public IEnumerator ARetriedHeartbeatAfterAPlayerSwitch_IsNotSentAsTheNewPlayer()
        {
            // The retry waits 3 s, so the switch 0.2 s after the refusal comes well before it on a busy machine.
            FlockMultiplayerProvider multiplayer = SignedInAs(A, retries: 1, retryWaitMilliseconds: 3000);
            _server.HeartbeatSeconds = 1;
            _server.AnswerNext(FakeSessionServer.Heartbeat, FakeSessionServer.Refused(429, "request.rate_limited"));
            FakeSessionServer.Held firstTry = _server.HoldNext(FakeSessionServer.Heartbeat);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            yield return FlockTestWait.Until(() => firstTry.Arrived, "The first heartbeat is on its way");
            firstTry.Release();
            yield return RealSeconds(0.2f);

            // The switch and a long frame (a scene load) after it: the retry's wait ends before a frame could end the session.
            _h.LoginAs(C);
            System.Threading.Thread.Sleep(3200);
            yield return RealSeconds(0.5f);
            Assert.AreEqual(1, _server.Count(FakeSessionServer.Heartbeat), "The retry did not go out as the new player");
            Assert.IsTrue(hosted.Result.HasEnded, "The session ended with its sign-in");
        }

        [UnityTest]
        public IEnumerator GetMySession_IsNullSeatedNowhere_ReturnsTheHeldObject_AndHoldsTheSessionTheServerSeatsThePlayerIn()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> none = multiplayer.GetMySessionAsync();
            yield return Done(none, "read while seated nowhere");
            Assert.IsFalse(none.IsFaulted, "Seated nowhere is an answer, not a failure");
            Assert.IsNull(none.Result);
            Assert.AreEqual(1, _server.Count(FakeSessionServer.Current), "The server was asked");

            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            Task<FlockMultiplayerSession> mine = multiplayer.GetMySessionAsync();
            yield return Done(mine, "read while hosting");
            Assert.AreSame(hosted.Result, mine.Result, "The same object while the session lasts");

            List<string> ended = new List<string>();
            hosted.Result.Ended += ended.Add;
            FakeSessionServer.Session elsewhere = _server.HostedBy(B);
            _server.Joins(elsewhere, A);
            Task<FlockMultiplayerSession> moved = multiplayer.GetMySessionAsync();
            yield return Done(moved, "read after the server seated A elsewhere");
            Assert.AreEqual(elsewhere.Id, moved.Result.Id);
            Assert.AreSame(moved.Result, multiplayer.Sessions.Held);
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.MovedToAnotherSession }, ended);
        }

        [UnityTest]
        public IEnumerator GetMySession_WhenTheSeatIsGone_EndsTheHeldSessionWithTheReasonAReadingGives()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            List<string> ended = new List<string>();
            held[0].Ended += ended.Add;

            _server.Drops(_server.ById(held[0].Id), A);
            Task<FlockMultiplayerSession> mine = multiplayer.GetMySessionAsync();
            yield return Done(mine, "read after the seat was dropped");
            Assert.IsNull(mine.Result, "Seated nowhere");
            CollectionAssert.AreEqual(new[] { FlockMultiplayerSessionEndReason.Dropped }, ended);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator HostSession_SendsSameVersionOnly_OnlyWhenFalse()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> kept = multiplayer.HostSessionAsync();
            yield return Done(kept, "hosted, kept to the version");
            Task<FlockMultiplayerSession> open = multiplayer.HostSessionAsync(sameVersionOnly: false);
            yield return Done(open, "hosted, open to any build");

            List<FlockHttpRequest> hosts = _server.RequestsTo(FakeSessionServer.Host);
            Assert.IsNull(JObject.Parse(hosts[0].JsonBody)["same_version_only"], "The server's default is not sent");
            Assert.AreEqual(false, (bool)JObject.Parse(hosts[1].JsonBody)["same_version_only"]);
            Assert.IsFalse(_server.ById(open.Result.Id).SameVersionOnly);
        }

        [UnityTest]
        public IEnumerator JoinSession_OfAnotherBuild_IsRefusedOnItsCode_UnlessItsHostOpenedItToAnyBuild()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session kept = _server.HostedBy(B);
            kept.GameVersion = "another-build";
            Task<FlockMultiplayerSession> refused = multiplayer.JoinSessionAsync(kept.Code);
            yield return Done(refused, "tried another build's session");
            FlockException failure = Failure<FlockException>(refused);
            Assert.AreEqual(FlockErrorCode.MultiplayerVersionMismatch, failure.ErrorCode);
            Assert.IsFalse(string.IsNullOrEmpty(failure.Hint), "It says what to do");
            Assert.IsNull(multiplayer.Sessions.Held);

            kept.SameVersionOnly = false;
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(kept.Code);
            yield return Done(joined, "joined once open to any build");
            Assert.IsFalse(joined.IsFaulted, "Counter-case: a session open to any build takes this one");
        }

        [UnityTest]
        public IEnumerator AHostChange_ClearsTheConnection_AndRaisesConnectionChanged()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FlockMultiplayerSession session = held[0];
            Task publish = session.PublishConnectionAsync("direct", new Dictionary<string, object> { { "port", 7777 } });
            yield return Done(publish, "published");
            int connectionChanges = 0;
            int hostChanges = 0;
            session.ConnectionChanged += () => connectionChanges++;
            session.HostChanged += () => hostChanges++;

            Task handOver = session.MakeHostAsync(B);
            yield return Done(handOver, "hosting handed over");
            Assert.IsNull(session.Connection, "The old host's address is gone");
            Assert.AreEqual(1, hostChanges);
            Assert.AreEqual(1, connectionChanges, "Raised for the address going away, though its epoch did not move");

            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(session.Id);
            yield return Done(read, "read again");
            Assert.AreEqual(1, connectionChanges, "Nothing more while nothing changed");
        }

        // ---- settings, browsing, quick join, removals, a new code ----

        private Task<FlockMultiplayerSession> Seated(FlockMultiplayerProvider multiplayer, FakeSessionServer.Session onServer) => multiplayer.JoinSessionAsync(onServer.Code);

        [UnityTest]
        public IEnumerator HostSession_WithSettings_SendsWhatWasSet_AndTheSessionSaysIt()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync(new FlockMultiplayerSessionSettings
            {
                Public = true, OpenToNewPlayers = false, Mode = " duel ", Map = "dunes", MaxPlayers = 4, SameVersionOnly = true,
                Data = new Dictionary<string, object> { { "round", 1 } },
            });
            yield return Done(hosted, "the session was hosted");

            JObject sent = JObject.Parse(_server.RequestsTo(FakeSessionServer.Host).Single().JsonBody);
            Assert.IsTrue(JToken.DeepEquals(JObject.Parse("{\"visibility\":\"public\",\"joinable\":false,\"mode\":\"duel\",\"map\":\"dunes\",\"max_players\":4,\"data\":{\"round\":1}}"), sent), sent.ToString());
            FlockMultiplayerSession session = hosted.Result;
            Assert.IsTrue(session.Public);
            Assert.IsFalse(session.OpenToNewPlayers);
            Assert.AreEqual("duel", session.Mode);
            Assert.AreEqual("dunes", session.Map);
            Assert.AreEqual(4, session.MaxPlayers);

            Task<FlockMultiplayerSession> plain = multiplayer.HostSessionAsync(new FlockMultiplayerSessionSettings { SameVersionOnly = false });
            yield return Done(plain, "hosted with the defaults");
            Assert.AreEqual("{\"same_version_only\":false}", _server.RequestsTo(FakeSessionServer.Host)[1].JsonBody);
            Assert.IsFalse(plain.Result.Public);
            Assert.IsTrue(plain.Result.OpenToNewPlayers);
            Assert.IsNull(plain.Result.Mode);
        }

        [UnityTest]
        public IEnumerator SettingsNoSessionCanHave_AreRefused_BeforeAnythingIsSent()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            FlockMultiplayerSession session = hosted.Result;
            int before = _server.TotalRequests;
            Func<Task>[] refused =
            {
                () => multiplayer.HostSessionAsync(new FlockMultiplayerSessionSettings { MaxPlayers = 1 }),
                () => multiplayer.HostSessionAsync(new FlockMultiplayerSessionSettings { MaxPlayers = 17 }),
                () => multiplayer.HostSessionAsync(new FlockMultiplayerSessionSettings { Mode = new string('m', 33) }),
                () => multiplayer.HostSessionAsync(new FlockMultiplayerSessionSettings { Map = new string('m', 65) }),
                () => multiplayer.QuickJoinAsync(new FlockMultiplayerSessionSettings { Public = false }),
                () => multiplayer.QuickJoinAsync(new FlockMultiplayerSessionSettings { OpenToNewPlayers = false }),
                () => multiplayer.BrowseSessionsAsync(page: 0),
                () => multiplayer.BrowseSessionsAsync(limit: 0),
                () => multiplayer.BrowseSessionsAsync(limit: 51),
                () => multiplayer.BrowseSessionsAsync(mode: new string('m', 33)),
                () => multiplayer.JoinSessionByIdAsync(""),
                () => session.UpdateAsync(default),
                () => session.UpdateAsync(new FlockMultiplayerSessionSettings { SameVersionOnly = false, Mode = "duel" }),
                () => session.KickAsync(""),
            };
            for (int i = 0; i < refused.Length; i++)
            {
                FlockValidationException told = null;
                Task call = null;
                try { call = refused[i](); }
                catch (FlockValidationException thrown) { told = thrown; }
                if (call != null)
                {
                    yield return Done(call, "refused");
                    told = Failure<FlockValidationException>(call);
                }
                Assert.IsFalse(string.IsNullOrEmpty(told.Hint), "Refusal " + i + " says how to fix it");
            }
            Assert.AreEqual(before, _server.TotalRequests, "Nothing was sent");
        }

        [UnityTest]
        public IEnumerator Update_ChangesWhatWasSet_AndClearsAnEmptyLabel()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync(new FlockMultiplayerSessionSettings { Mode = "duel", Map = "dunes" });
            yield return Done(hosted, "hosted");
            FlockMultiplayerSession session = hosted.Result;
            int changes = 0;
            session.SettingsChanged += () => changes++;

            Task updated = session.UpdateAsync(new FlockMultiplayerSessionSettings { Mode = "", OpenToNewPlayers = false });
            yield return Done(updated, "updated");

            Assert.AreEqual("{\"joinable\":false,\"mode\":\"\"}", _server.RequestsTo(FakeSessionServer.Update).Single().JsonBody);
            Assert.IsNull(session.Mode);
            Assert.AreEqual("dunes", session.Map, "What was not given stays");
            Assert.IsFalse(session.OpenToNewPlayers);
            Assert.AreEqual(1, changes);

            Task again = session.UpdateAsync(new FlockMultiplayerSessionSettings { OpenToNewPlayers = false });
            yield return Done(again, "updated to the same");
            Assert.AreEqual(1, changes, "Nothing changed, nothing raised");
        }

        [UnityTest]
        public IEnumerator EachSettingTheHostChanges_IsHeardByAPlayer([Values("public", "open", "mode", "map", "size", "data", "code", "nothing")] string changed)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(B);
            FakeSessionServer.Session onServer = _server.HostedBy(A);
            _server.Changes(onServer, each => { each.Visibility = "public"; each.Data = new JObject { ["round"] = 1, ["map"] = new JObject { ["size"] = 2 } }; });
            Task<FlockMultiplayerSession> joined = Seated(multiplayer, onServer);
            yield return Done(joined, "joined");
            FlockMultiplayerSession session = joined.Result;
            int heard = 0;
            session.SettingsChanged += () => heard++;
            _server.Changes(onServer, each =>
            {
                switch (changed)
                {
                    case "public": each.Visibility = "private"; break;
                    case "open": each.Joinable = false; break;
                    case "mode": each.Mode = "duel"; break;
                    case "map": each.Map = "dunes"; break;
                    case "size": each.MaxPlayers = 5; break;
                    case "data": each.Data = new JObject { ["round"] = 1, ["map"] = new JObject { ["size"] = 3 } }; break;
                    case "code": each.Code = "NEWONE"; break;
                }
            });
            Task<FlockMultiplayerSession> read = multiplayer.GetSessionAsync(session.Id);
            yield return Done(read, "read");
            Assert.AreEqual(changed == "nothing" ? 0 : 1, heard, changed);
        }

        [UnityTest]
        public IEnumerator Browse_ListsPublicOpenSessions_NewestFirst_ByLabel_APageAtATime()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session first = _server.HostedBy(B, 4);
            FakeSessionServer.Session second = _server.HostedBy(C);
            _server.HostedBy("player-d");
            _server.Changes(first, each => { each.Visibility = "public"; each.Mode = "2 v 2"; each.Data = new JObject { ["name"] = "B's"}; });
            _server.Changes(second, each => each.Visibility = "public");

            Task<FlockMultiplayerSessionListPage> listed = multiplayer.BrowseSessionsAsync(limit: 1);
            yield return Done(listed, "listed");
            Assert.AreEqual(second.Id, listed.Result.Items.Single().Id, "The private one is not listed");
            Assert.AreEqual(2, listed.Result.Total);
            Assert.IsTrue(listed.Result.HasMore);

            Task<FlockMultiplayerSessionListPage> labelled = multiplayer.BrowseSessionsAsync(mode: "2 v 2");
            yield return Done(labelled, "listed by mode");
            FlockMultiplayerSessionListing only = labelled.Result.Items.Single();
            Assert.AreEqual(first.Id, only.Id);
            Assert.AreEqual(B, only.HostPlayerId);
            Assert.AreEqual(4, only.MaxPlayers);
            Assert.AreEqual(1, only.PlayersSeated);
            Assert.AreEqual(3, only.FreeSeats);
            Assert.IsTrue(only.TryGetData("name", out string name));
            Assert.AreEqual("B's", name);
            Assert.IsFalse(labelled.Result.HasMore);

            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionByIdAsync(only.Id);
            yield return Done(joined, "joined by its id");
            CollectionAssert.AreEqual(new[] { B, A }, Ids(joined.Result));
            Assert.AreSame(joined.Result, multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator QuickJoin_TakesASeat_OrHostsAPublicSession_AndIsNeverSentTwice()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, retries: 2);
            Task<FlockMultiplayerSession> hosted = multiplayer.QuickJoinAsync(new FlockMultiplayerSessionSettings { Mode = "duel" });
            yield return Done(hosted, "nobody hosts one, so this game does");
            Assert.IsTrue(hosted.Result.IsHost);
            Assert.IsTrue(hosted.Result.Public);
            Assert.AreEqual("{\"mode\":\"duel\"}", _server.RequestsTo(FakeSessionServer.QuickJoin)[0].JsonBody);

            FakeSessionServer.Session others = _server.HostedBy(B);
            _server.Joins(others, C);
            _server.Changes(others, each => each.Visibility = "public");
            Task<FlockMultiplayerSession> joined = multiplayer.QuickJoinAsync();
            yield return Done(joined, "seated with B");
            Assert.IsFalse(joined.Result.IsHost);
            Assert.AreEqual(others.Id, joined.Result.Id);
            Assert.IsTrue(hosted.Result.HasEnded, "One seat at a time");

            int before = _server.Count(FakeSessionServer.QuickJoin);
            _server.AnswerNext(FakeSessionServer.QuickJoin, FakeSessionServer.Refused(503, "request.unavailable"));
            Task<FlockMultiplayerSession> lost = multiplayer.QuickJoinAsync();
            yield return Done(lost, "failed");
            Assert.IsTrue(lost.IsFaulted);
            Assert.AreEqual(before + 1, _server.Count(FakeSessionServer.QuickJoin), "The first may have seated the player");
        }

        [UnityTest]
        public IEnumerator Kick_RemovesThePlayer_AndIsNeverSentTwice()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, retries: 2);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            FlockMultiplayerSession session = held[0];
            int playersChanged = 0;
            session.PlayersChanged += () => playersChanged++;

            _server.AnswerNext(FakeSessionServer.Kick, FakeSessionServer.Refused(503, "request.unavailable"));
            Task lost = session.KickAsync(B);
            yield return Done(lost, "failed");
            Assert.IsTrue(lost.IsFaulted);
            Assert.AreEqual(1, _server.Count(FakeSessionServer.Kick));

            Task removed = session.KickAsync(B);
            yield return Done(removed, "removed");
            Assert.IsFalse(removed.IsFaulted, removed.Exception?.ToString());
            CollectionAssert.AreEqual(new[] { A }, Ids(session));
            Assert.AreEqual(1, playersChanged);

            Task himself = session.KickAsync(A);
            yield return Done(himself, "refused");
            Assert.AreEqual(FlockErrorCode.MultiplayerCannotKickHost, Failure<FlockException>(himself).ErrorCode);
        }

        [UnityTest]
        public IEnumerator NewJoinCode_ReplacesTheOldOne()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            string old = hosted.Result.JoinCode;
            int changes = 0;
            hosted.Result.SettingsChanged += () => changes++;
            Task renewed = hosted.Result.NewJoinCodeAsync();
            yield return Done(renewed, "a new code");
            Assert.AreNotEqual(old, hosted.Result.JoinCode);
            Assert.AreEqual(_server.ById(hosted.Result.Id).Code, hosted.Result.JoinCode);
            Assert.AreEqual(1, changes);
        }

        [UnityTest]
        public IEnumerator ReplacementPlayers_FillAMatchsFreeSeats_OnTheTeamWithRoom()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.SeatedByMatch(new[] { A, B }, FakeSessionServer.GameBuild);
            _server.Changes(onServer, match =>
            {
                match.Seats[0].Team = 1;
                match.Seats[1].Team = 2;
            });
            Task<FlockMultiplayerSession> mine = multiplayer.GetMySessionAsync();
            yield return Done(mine, "read");
            FlockMultiplayerSession session = mine.Result;
            CollectionAssert.AreEqual(new[] { 1, 2 }, session.Players.Select(player => player.Team).ToList());
            Assert.IsNull(session.ReplacementSearch);
            int changes = 0;
            session.ReplacementSearchChanged += () => changes++;

            Task full = session.FindReplacementPlayersAsync();
            yield return Done(full, "refused");
            Assert.AreEqual(FlockErrorCode.MultiplayerNoOpenSeats, Failure<FlockException>(full).ErrorCode);
            Assert.IsNull(session.ReplacementSearch);

            _server.Leaves(onServer, B);
            Task started = session.FindReplacementPlayersAsync(90);
            yield return Done(started, "searching");
            Assert.IsFalse(started.IsFaulted, started.Exception?.ToString());
            Assert.AreEqual(90, (int)JObject.Parse(_server.RequestsTo(FakeSessionServer.FindReplacements).Last().JsonBody)["time_limit_seconds"]);
            Assert.AreEqual(FlockReplacementSearchStatus.Open, session.ReplacementSearch.Status);
            Assert.AreEqual(1, session.ReplacementSearch.SeatsOpen);
            Assert.AreEqual(new DateTime(2026, 10, 7, 17, 40, 34, DateTimeKind.Utc), session.ReplacementSearch.ExpiresAt.AddTicks(-(session.ReplacementSearch.ExpiresAt.Ticks % TimeSpan.TicksPerSecond)));
            Assert.AreEqual(1, changes);

            Task<FlockMultiplayerSession> same = multiplayer.GetMySessionAsync();
            yield return Done(same, "read again");
            Assert.AreEqual(1, changes, "Nothing changed since");

            _server.SeatsReplacement(onServer, C, 2);
            Task<FlockMultiplayerSession> after = multiplayer.GetMySessionAsync();
            yield return Done(after, "read again");
            Assert.AreEqual(FlockReplacementSearchStatus.Filled, session.ReplacementSearch.Status);
            Assert.AreEqual(1, session.ReplacementSearch.SeatsFilled);
            Assert.AreEqual(2, session.Players.Single(player => player.PlayerId == C).Team);
            Assert.AreEqual(2, changes);
        }

        [UnityTest]
        public IEnumerator StoppingASearchForReplacements_ThatIsAlreadyOver_CountsAsStopped()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session onServer = _server.SeatedByMatch(new[] { A, B }, FakeSessionServer.GameBuild);
            _server.Leaves(onServer, B);
            Task<FlockMultiplayerSession> mine = multiplayer.GetMySessionAsync();
            yield return Done(mine, "read");
            FlockMultiplayerSession session = mine.Result;
            Task started = session.FindReplacementPlayersAsync();
            yield return Done(started, "searching");
            Assert.IsNull(JObject.Parse(_server.RequestsTo(FakeSessionServer.FindReplacements).Single().JsonBody)["time_limit_seconds"], "The queue's own search time");

            _server.Changes(onServer, match => match.Replacements["status"] = "expired");
            Task stopped = session.StopFindingReplacementPlayersAsync();
            yield return Done(stopped, "stopped");
            Assert.IsFalse(stopped.IsFaulted, stopped.Exception?.ToString());
            Assert.AreEqual(FlockReplacementSearchStatus.Expired, session.ReplacementSearch.Status, "Read once to say what became of it");
            Assert.IsFalse(session.HasEnded);

            Task again = session.FindReplacementPlayersAsync();
            yield return Done(again, "searching again");
            Task stop = session.StopFindingReplacementPlayersAsync();
            yield return Done(stop, "stopped");
            Assert.AreEqual(FlockReplacementSearchStatus.Cancelled, session.ReplacementSearch.Status);
        }

        [UnityTest]
        public IEnumerator ReplacementPlayers_AreRefusedForAHostedSession_AndForATimeLimitTheServerDoesNotTake()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            foreach (int seconds in new[] { -1, 14, 3601 })
            {
                FlockValidationException refused = Assert.Throws<FlockValidationException>(() => hosted.Result.FindReplacementPlayersAsync(seconds));
                Assert.IsNotEmpty(refused.Hint);
            }
            Assert.AreEqual(0, _server.Count(FakeSessionServer.FindReplacements));
            Task notMatched = hosted.Result.FindReplacementPlayersAsync(15);
            yield return Done(notMatched, "refused");
            Assert.AreEqual(FlockErrorCode.MultiplayerBackfillUnavailable, Failure<FlockException>(notMatched).ErrorCode);
        }

        [UnityTest]
        public IEnumerator ASessionCallGivenUp_LeavesNoSessionBehind_AndTheNextOneWaitsForThat([Values("host", "join", "join by id", "quick join")] string call)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session others = _server.HostedBy(B);
            others.Visibility = "public";
            string route = call == "host" ? FakeSessionServer.Host : call == "join" ? FakeSessionServer.Join : call == "join by id" ? FakeSessionServer.JoinById : FakeSessionServer.QuickJoin;
            FakeSessionServer.Held slow = _server.HoldNext(route);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockMultiplayerSession> asked = call == "host" ? multiplayer.HostSessionAsync(4, cancellationToken: giveUp.Token)
                : call == "join" ? multiplayer.JoinSessionAsync(others.Code, giveUp.Token)
                : call == "join by id" ? multiplayer.JoinSessionByIdAsync(others.Id, giveUp.Token)
                : multiplayer.QuickJoinAsync(cancellationToken: giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "done on the server");
            FakeSessionServer.Session seatedIn = _server.SeatOf(A);
            Assert.IsNotNull(seatedIn, "Control: the server seated the player");
            giveUp.Cancel();
            yield return Done(asked, "ended at once");
            Assert.IsTrue(asked.IsCanceled);

            Task<FlockMultiplayerSession> mine = multiplayer.GetMySessionAsync();
            yield return RealSeconds(0.1f);
            Assert.IsFalse(mine.IsCompleted, "The seat given up is on its way out, so nothing is read yet");
            slow.Release();
            yield return Done(mine, "read once it is out");
            Assert.IsNull(mine.Result);
            Assert.IsNull(_server.SeatOf(A));
            Assert.IsNull(multiplayer.Sessions.Held);
            Assert.AreEqual(call == "host", !seatedIn.Live, "One this game hosted ends for everyone in it");
        }

        [UnityTest]
        public IEnumerator ASessionReadWhileTheOneGivenUpIsLeft_EndsAsLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session others = _server.HostedBy(B);
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Join);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockMultiplayerSession> joining = multiplayer.JoinSessionAsync(others.Code, giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "seated on the server");
            FakeSessionServer.Held reading = _server.HoldNext(FakeSessionServer.Current);
            Task<FlockMultiplayerSession> mine = multiplayer.GetMySessionAsync();
            yield return FlockTestWait.Until(() => reading.Arrived, "read before it was given up");
            FakeSessionServer.Held leaving = _server.HoldNext(FakeSessionServer.Leave);
            giveUp.Cancel();
            yield return Done(joining, "given up");
            slow.Release();
            yield return FlockTestWait.Until(() => leaving.Arrived, "being left");
            reading.Release();
            yield return Done(mine, "read");
            Assert.IsNotNull(mine.Result, "Precondition: the reading brought the session");
            leaving.Release();
            yield return FlockTestWait.Until(() => mine.Result.HasEnded, "ended once it is left");
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Left, mine.Result.EndReason);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        // Hosting moved the seat, the host call was given up, and its end settled the one read that would have said so.
        [UnityTest]
        public IEnumerator ASessionWhoseRefusedHeartbeatIsReadTooLate_StillEnds()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.HeartbeatSeconds = 1;
            FakeSessionServer.Session others = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(others.Code);
            yield return Done(joined, "joined");
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Host);
            FakeSessionServer.Held reading = _server.HoldNext(FakeSessionServer.Read);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockMultiplayerSession> hosting = multiplayer.HostSessionAsync(4, cancellationToken: giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived && reading.Arrived, "the heartbeat was refused, and is being read about");
            giveUp.Cancel();
            yield return Done(hosting, "given up");
            slow.Release();
            yield return FlockTestWait.Until(() => _server.SeatOf(A) == null, "out of both on the server");
            yield return RealSeconds(0.2f);
            reading.Release();
            yield return FlockTestWait.Until(() => joined.Result.HasEnded, "ended");
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator AJoinGivenUp_OfTheSessionHeld_KeepsIt()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session session = _server.HostedBy(B);
            yield return Done(multiplayer.JoinSessionAsync(session.Code), "joined");
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Join);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task again = multiplayer.JoinSessionAsync(session.Code, giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "asked again");
            giveUp.Cancel();
            yield return Done(again, "ended at once");
            slow.Release();
            yield return RealSeconds(0.2f);
            Assert.IsTrue(again.IsCanceled);
            Assert.AreSame(session, _server.SeatOf(A));
            Assert.IsNotNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator TwoChangesAnsweredOutOfOrder_LeaveTheNewest([Values] bool theReadAfterwardsFails)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Update);
            Task first = hosted.Result.UpdateAsync(new FlockMultiplayerSessionSettings { Mode = "duel" });
            yield return FlockTestWait.Until(() => slow.Arrived, "the first change is made, its answer is not here");
            yield return Done(hosted.Result.NewJoinCodeAsync(), "the second change");
            if (theReadAfterwardsFails)
                _server.AnswerNext(FakeSessionServer.Read, FakeSessionServer.Refused(400, "no.such_code"));
            slow.Release();
            yield return Done(first, "the first change");
            Assert.IsFalse(first.IsFaulted, first.Exception?.ToString());
            Assert.AreEqual(_server.SeatOf(A).Code, hosted.Result.JoinCode);
        }

        [UnityTest]
        public IEnumerator ALeaveThatFindsThePlayerOutAlready_SettlesReadingsSentBefore()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session session = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(session.Code);
            yield return Done(joined, "joined");
            FakeSessionServer.Held late = _server.HoldNext(FakeSessionServer.Current);
            Task<FlockMultiplayerSession> mine = multiplayer.GetMySessionAsync();
            yield return FlockTestWait.Until(() => late.Arrived, "a reading is on its way");
            _server.Leaves(session, A);
            _server.AnswerNext(FakeSessionServer.Leave, FakeSessionServer.Refused(403, "multiplayer.not_a_participant"));
            yield return Done(joined.Result.LeaveAsync(), "left");
            late.Release();
            yield return Done(mine, "read again");
            Assert.IsNull(mine.Result);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        private static readonly FlockHttpResponse LostAnswer = new FlockHttpResponse { Result = FlockHttpResult.Timeout, Body = "The request timed out" };

        private static string RouteOf(string call)
            => call == "host" ? FakeSessionServer.Host : call == "join" ? FakeSessionServer.Join : call == "join by id" ? FakeSessionServer.JoinById : FakeSessionServer.QuickJoin;

        private static Task<FlockMultiplayerSession> Seat(FlockMultiplayerProvider multiplayer, string call, FakeSessionServer.Session others, System.Threading.CancellationToken cancellationToken)
            => call == "host" ? multiplayer.HostSessionAsync(4, cancellationToken: cancellationToken)
                : call == "join" ? multiplayer.JoinSessionAsync(others.Code, cancellationToken)
                : call == "join by id" ? multiplayer.JoinSessionByIdAsync(others.Id, cancellationToken)
                : multiplayer.QuickJoinAsync(cancellationToken: cancellationToken);

        [UnityTest]
        public IEnumerator AJoinGivenUp_LeavesTheSeatAnotherJoinOnItsWayWon()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session others = _server.HostedBy(B);
            FakeSessionServer.Held first = _server.HoldNext(FakeSessionServer.Join);
            FakeSessionServer.Held second = _server.HoldNext(FakeSessionServer.Join);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockMultiplayerSession> givenUp = multiplayer.JoinSessionAsync(others.Code, giveUp.Token);
            Task<FlockMultiplayerSession> kept = multiplayer.JoinSessionAsync(others.Code);
            yield return FlockTestWait.Until(() => first.Arrived && second.Arrived, "both on their way");
            giveUp.Cancel();
            yield return Done(givenUp, "given up");
            first.Release();
            yield return RealSeconds(0.2f);
            second.Release();
            yield return Done(kept, "joined");
            yield return RealSeconds(0.2f);
            Assert.AreSame(others, _server.SeatOf(A), "The player keeps the seat the other join asked for");
            Assert.AreSame(kept.Result, multiplayer.Sessions.Held);
            Assert.IsFalse(kept.Result.HasEnded);
        }

        [UnityTest]
        public IEnumerator TwoCallsGivenUp_AreBothUndoneBeforeTheNextRead()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session others = _server.HostedBy(B);
            FakeSessionServer.Held first = _server.HoldNext(FakeSessionServer.Join);
            FakeSessionServer.Held second = _server.HoldNext(FakeSessionServer.Join);
            System.Threading.CancellationTokenSource giveUpFirst = new System.Threading.CancellationTokenSource();
            System.Threading.CancellationTokenSource giveUpSecond = new System.Threading.CancellationTokenSource();
            Task joining = multiplayer.JoinSessionAsync(others.Code, giveUpFirst.Token);
            Task again = multiplayer.JoinSessionAsync(others.Code, giveUpSecond.Token);
            yield return FlockTestWait.Until(() => first.Arrived && second.Arrived, "both on their way");
            giveUpFirst.Cancel();
            yield return Done(joining, "the first given up");
            giveUpSecond.Cancel();
            yield return Done(again, "the second given up");
            Task<FlockMultiplayerSession> mine = multiplayer.GetMySessionAsync();
            second.Release();
            yield return RealSeconds(0.2f);
            Assert.IsFalse(mine.IsCompleted, "The first is still on its way");
            first.Release();
            yield return Done(mine, "read once both are out");
            Assert.IsNull(mine.Result);
            Assert.IsNull(_server.SeatOf(A));
        }

        [UnityTest]
        public IEnumerator ACallGivenUpWhoseAnswerIsLost_IsUndoneAllTheSame([Values("host", "join", "join by id", "quick join")] string call)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session others = _server.HostedBy(B);
            if (call != "join")
                others.Visibility = "public";
            FakeSessionServer.Held slow = _server.HoldNext(RouteOf(call));
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockMultiplayerSession> asked = Seat(multiplayer, call, others, giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "done on the server");
            Assert.IsNotNull(_server.SeatOf(A), "Control: the server seated the player");
            giveUp.Cancel();
            yield return Done(asked, "given up");
            slow.Computed = LostAnswer;
            slow.Release();
            yield return FlockTestWait.Until(() => _server.SeatOf(A) == null, "the seat is given up");
            Assert.IsTrue(others.Live);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        // The player is seated where another game, or their party's leader, put them: this game does not hold it.
        [UnityTest]
        public IEnumerator ALostAnswer_LeavesASessionThatCallCouldNotHaveBrought([Values("host", "join", "join by id", "quick join", "host again", "host in a match")] string call)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            bool hosts = call.StartsWith("host");
            FakeSessionServer.Session seatedIn = call == "host in a match" ? _server.SeatedByMatch(new[] { A, B }, FakeSessionServer.GameBuild) : call == "host again" ? _server.HostedBy(A) : _server.HostedBy(B);
            if (call != "host in a match")
                _server.Joins(seatedIn, call == "host again" ? B : A);
            // Its code can be read, so a join by another code is told apart.
            seatedIn.Visibility = call == "join" ? "public" : "private";
            FakeSessionServer.Session others = _server.HostedBy(C);
            string route = hosts ? FakeSessionServer.Host : RouteOf(call);
            _server.AnswerNext(route, LostAnswer);
            FakeSessionServer.Held slow = _server.HoldNext(route);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task asked = Seat(multiplayer, hosts ? "host" : call, others, giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "sent, and never reached the server");
            giveUp.Cancel();
            yield return Done(asked, "given up");
            slow.Release();
            yield return FlockTestWait.Until(() => _server.Count(FakeSessionServer.Current) > 0, "the server is asked where the player is");
            yield return RealSeconds(0.2f);
            Assert.IsTrue(seatedIn.Live && seatedIn.Seated.Contains(B), "Never ended for the others in it");
            if (call != "host again")
                Assert.IsTrue(seatedIn.Seated.Contains(A));
        }

        [UnityTest]
        public IEnumerator AJoinGivenUpWhoseAnswerIsLost_AndItsRetryRefused_IsUndone()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, retries: 1);
            FakeSessionServer.Session others = _server.HostedBy(B);
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Join);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task asked = multiplayer.JoinSessionAsync(others.Code, giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "seated on the server");
            giveUp.Cancel();
            yield return Done(asked, "given up");
            _server.AnswerNext(FakeSessionServer.Join, FakeSessionServer.Refused(400, "no.such_code"));
            slow.Computed = LostAnswer;
            slow.Release();
            yield return FlockTestWait.Until(() => _server.Count(FakeSessionServer.Join) == 2, "sent again");
            yield return FlockTestWait.Until(() => _server.SeatOf(A) == null, "the seat is given up");
            Assert.IsTrue(others.Live);
        }

        [UnityTest]
        public IEnumerator AJoinRefusedAfterItWasGivenUp_ReadsAndLeavesNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Join);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task asked = multiplayer.JoinSessionAsync("NOCODE", giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "sent");
            giveUp.Cancel();
            yield return Done(asked, "given up");
            slow.Release();
            yield return RealSeconds(0.2f);
            Assert.AreEqual(0, _server.Count(FakeSessionServer.Current) + _server.Count(FakeSessionServer.Leave));
        }

        [UnityTest]
        public IEnumerator AHostGivenUp_IsEndedAgain_WhenTheFirstEndFails([Values] bool theAnswerIsLost)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, retries: 1);
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Host);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task asked = multiplayer.HostSessionAsync(4, cancellationToken: giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "hosted on the server");
            giveUp.Cancel();
            yield return Done(asked, "given up");
            _server.AnswerNext(FakeSessionServer.End, theAnswerIsLost ? LostAnswer : FakeSessionServer.Refused(500, "server.error"));
            slow.Release();
            yield return FlockTestWait.Until(() => _server.SeatOf(A) == null, "over on the server");
        }

        [UnityTest]
        public IEnumerator AJoinGivenUp_LeftAfterThePlayerChanged_LeavesTheNextPlayersSession()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session others = _server.HostedBy(C);
            _server.Joins(others, B);
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Join);
            FakeSessionServer.Held leaving = _server.HoldNext(FakeSessionServer.Leave);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task asked = multiplayer.JoinSessionAsync(others.Code, giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "seated on the server");
            giveUp.Cancel();
            yield return Done(asked, "given up");
            slow.Release();
            yield return FlockTestWait.Until(() => leaving.Arrived, "being left");
            _h.LoginAs(B);
            Task<FlockMultiplayerSession> next = multiplayer.GetSessionAsync(others.Id);
            yield return Done(next, "the next player's own, the same session");
            Assert.AreSame(next.Result, multiplayer.Sessions.Held, "Precondition: held");
            leaving.Release();
            yield return RealSeconds(0.2f);
            Assert.IsFalse(next.Result.HasEnded);
            Assert.AreSame(next.Result, multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator AHandlerThatSignsOut_HearsNoMoreOfThatReading([Values] bool signsOut)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            List<FlockMultiplayerSession> held = new List<FlockMultiplayerSession>();
            yield return HostWithB(multiplayer, held);
            List<string> heard = new List<string>();
            held[0].PlayersChanged += () =>
            {
                heard.Add("players");
                if (signsOut)
                    _h.Client.Authentication.Logout();
            };
            held[0].HostChanged += () => heard.Add("host");
            FakeSessionServer.Session onServer = _server.ById(held[0].Id);
            _server.Joins(onServer, C);
            _server.MakesHost(onServer, B);
            yield return Done(multiplayer.GetSessionAsync(held[0].Id), "read");
            CollectionAssert.AreEqual(signsOut ? new[] { "players" } : new[] { "players", "host" }, heard);
        }

        [UnityTest]
        public IEnumerator AnOlderHostAnsweredAfterANewerJoin_LeavesTheNewerSessionHeld([Values("read", "read fails", "given up while read")] string way)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session others = _server.HostedBy(B);
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Host);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockMultiplayerSession> older = multiplayer.HostSessionAsync(4, cancellationToken: giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "hosted on the server");
            Task<FlockMultiplayerSession> newer = multiplayer.JoinSessionAsync(others.Code);
            yield return Done(newer, "joined");
            FakeSessionServer.Held reading = null;
            if (way == "read fails")
                _server.AnswerNext(FakeSessionServer.Current, FakeSessionServer.Refused(400, "no.such_code"));
            else if (way == "given up while read")
                reading = _server.HoldNext(FakeSessionServer.Current);
            slow.Release();
            if (reading != null)
            {
                yield return FlockTestWait.Until(() => reading.Arrived || older.IsCompleted, "read again");
                Assert.IsTrue(reading.Arrived, "Where the player is seated is read again");
                giveUp.Cancel();
                yield return RealSeconds(0.1f);
                reading.Release();
            }
            yield return Done(older, "answered");
            yield return RealSeconds(0.2f);
            Assert.AreSame(others, _server.SeatOf(A));
            Assert.AreSame(newer.Result, multiplayer.Sessions.Held);
            Assert.IsFalse(newer.Result.HasEnded);
            if (way == "read")
                Assert.AreSame(newer.Result, older.Result, "Answered with where the player is");
            else
                Assert.AreEqual(way == "given up while read", older.IsCanceled);
        }

        [UnityTest]
        public IEnumerator ASessionJoinedAgainWhileALeaveIsUnderWay_StaysJoined([Values("the read works", "the read fails", "the leave was refused")] string way)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session others = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(others.Code);
            yield return Done(joined, "joined");
            FakeSessionServer.Held leaving = _server.HoldNext(FakeSessionServer.Leave);
            Task left = joined.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => leaving.Arrived && _server.SeatOf(A) == null, "left on the server");
            Task<FlockMultiplayerSession> again = multiplayer.JoinSessionAsync(others.Code);
            yield return Done(again, "joined again, without waiting for the leave");
            if (way == "the read fails")
                _server.AnswerNext(FakeSessionServer.Current, FakeSessionServer.Refused(400, "no.such_code"));
            else if (way == "the leave was refused")
                leaving.Computed = FakeSessionServer.Refused(404, "multiplayer.not_a_participant");
            leaving.Release();
            yield return Done(left, "the leave answered");
            Assert.IsFalse(left.IsFaulted, left.Exception?.ToString());
            Assert.AreSame(others, _server.SeatOf(A), "Control: seated on the server");
            Assert.IsNotNull(multiplayer.Sessions.Held);
            Assert.AreSame(again.Result, multiplayer.Sessions.Held);
            Assert.IsFalse(again.Result.HasEnded);
        }

        // The server may handle the join first, and the leave then takes the seat it gave.
        [UnityTest]
        public IEnumerator ASessionJoinedAgainBeforeTheServerHandledTheLeave_EndsAsLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session others = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(others.Code);
            yield return Done(joined, "joined");
            FakeSessionServer.Held leaving = _server.HoldNext(FakeSessionServer.Leave);
            Task left = joined.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => leaving.Arrived, "on its way");
            yield return Done(multiplayer.JoinSessionAsync(others.Code), "joined again");
            _server.Leaves(others, A);
            leaving.Release();
            yield return Done(left, "the leave answered");
            Assert.IsTrue(joined.Result.HasEnded);
            Assert.AreEqual(FlockMultiplayerSessionEndReason.Left, joined.Result.EndReason);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator HostingWhileALeaveIsUnderWay_IsNotHeldUpByIt()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session others = _server.HostedBy(B);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(others.Code);
            yield return Done(joined, "joined");
            FakeSessionServer.Held leaving = _server.HoldNext(FakeSessionServer.Leave);
            Task left = joined.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => leaving.Arrived, "on its way");
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted while the leave is still on its way");
            leaving.Release();
            yield return Done(left, "the leave answered");
            Assert.AreSame(hosted.Result, multiplayer.Sessions.Held);
            Assert.IsFalse(hosted.Result.HasEnded);
        }

        [UnityTest]
        public IEnumerator ACallGivenUpFromAnEndedHandler_LeavesTheSessionItBrought()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session others = _server.HostedBy(B);
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Host);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockMultiplayerSession> older = multiplayer.HostSessionAsync(4, cancellationToken: giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "hosted on the server");
            FakeSessionServer.Session mine = _server.SeatOf(A);
            _server.Joins(mine, C);
            Task<FlockMultiplayerSession> newer = multiplayer.JoinSessionAsync(others.Code);
            yield return Done(newer, "joined");
            // The server handled the join first.
            _server.Joins(mine, A);
            _server.MakesHost(mine, A);
            newer.Result.Ended += _ => giveUp.Cancel();
            slow.Release();
            yield return Done(older, "answered");
            Assert.IsTrue(older.IsCanceled);
            yield return FlockTestWait.Until(() => _server.SeatOf(A) == null, "the seat is given up");
            yield return RealSeconds(0.2f);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        // Its heartbeats are 20 seconds apart, so only the undo can have asked.
        [UnityTest]
        public IEnumerator AJoinGivenUpThatTookTheSeatOfTheSessionHeld_IsNoticedAtOnce()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Session first = _server.HostedBy(B);
            FakeSessionServer.Session second = _server.HostedBy(C);
            Task<FlockMultiplayerSession> held = multiplayer.JoinSessionAsync(first.Code);
            yield return Done(held, "joined");
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Join);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task asked = multiplayer.JoinSessionAsync(second.Code, giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "the server moved the player");
            giveUp.Cancel();
            yield return Done(asked, "given up");
            slow.Release();
            yield return FlockTestWait.Until(() => held.Result.HasEnded, "the game hears that it is out of the first");
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator TheNextPlayer_WaitsForNoCallOfTheLastOnes_GivenUpAfterTheyChanged()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakeSessionServer.Held slow = _server.HoldNext(FakeSessionServer.Host);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task asked = multiplayer.HostSessionAsync(4, cancellationToken: giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "on its way");
            _h.LoginAs(B);
            yield return Done(multiplayer.GetMySessionAsync(), "the next player's first call");
            giveUp.Cancel();
            yield return Done(asked, "the last one's given up");
            Task<FlockMultiplayerSession> next = multiplayer.HostSessionAsync();
            yield return RealSeconds(0.3f);
            Assert.IsTrue(next.IsCompleted, "Not held up");
            slow.Release();
            yield return RealSeconds(0.2f);
            Assert.AreSame(next.Result, multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator StoppingAReplacementSearch_StopsAStartStillWaitingToBeSentAgain([Values] bool stops)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, retries: 1, retryWaitMilliseconds: 600);
            FakeSessionServer.Session match = _server.SeatedByMatch(new[] { A, B }, FakeSessionServer.GameBuild);
            _server.Leaves(match, B);
            Task<FlockMultiplayerSession> mine = multiplayer.GetMySessionAsync();
            yield return Done(mine, "read");
            _server.AnswerNext(FakeSessionServer.FindReplacements, LostAnswer);
            Task finding = mine.Result.FindReplacementPlayersAsync();
            yield return FlockTestWait.Until(() => _server.Count(FakeSessionServer.FindReplacements) == 1, "the first start is lost");
            yield return RealSeconds(0.1f);
            if (stops)
            {
                Task stopped = mine.Result.StopFindingReplacementPlayersAsync();
                yield return Done(stopped, "stopped");
                Assert.IsFalse(stopped.IsFaulted, stopped.Exception?.ToString());
            }
            yield return RealSeconds(1f);
            Assert.AreEqual(stops ? 1 : 2, _server.Count(FakeSessionServer.FindReplacements));
            Assert.AreEqual(stops, match.Replacements == null, "No search is open once it was stopped");
            Assert.AreEqual(stops, finding.IsCanceled);
            if (!stops)
                yield break;
            Task again = mine.Result.FindReplacementPlayersAsync();
            yield return Done(again, "started again after the stop");
            Assert.AreEqual("open", (string)match.Replacements["status"]);
        }

        // Two on their way together can reach the server in either order, which would keep the older one.
        [UnityTest]
        public IEnumerator Updates_AreSentOneAtATime_InTheOrderTheyWereMade([Values] bool publishes, [Values] bool theFirstFails)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            string route = publishes ? FakeSessionServer.Publish : FakeSessionServer.Update;
            if (theFirstFails)
                _server.AnswerNext(route, FakeSessionServer.Refused(400, "no.such_code"));
            Dictionary<string, object> values = new Dictionary<string, object> { ["name"] = "first" };
            Task Send(System.Threading.CancellationToken cancellationToken) => publishes ? hosted.Result.PublishConnectionAsync("steam", values, cancellationToken)
                : hosted.Result.UpdateAsync(new FlockMultiplayerSessionSettings { Data = values }, cancellationToken);
            FakeSessionServer.Held slow = _server.HoldNext(route);
            Task first = Send(default);
            values["name"] = "second";
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task second = Send(giveUp.Token);
            values["name"] = "third";
            Task third = Send(default);
            values["name"] = "changed after the calls";
            giveUp.Cancel();
            yield return RealSeconds(0.3f);
            Assert.AreEqual(1, _server.Count(route), "The next waits for the first one's answer");
            slow.Release();
            yield return Done(third, "the last");
            yield return Done(first, "the first");
            Assert.AreEqual(theFirstFails, first.IsFaulted);
            Assert.IsTrue(second.IsCanceled);
            Assert.IsFalse(third.IsFaulted, third.Exception?.ToString());
            string[] sent = _server.RequestsTo(route).Select(request => (string)JObject.Parse(request.JsonBody).SelectToken("$..name")).ToArray();
            CollectionAssert.AreEqual(new[] { "first", "third" }, sent, "One given up while it waited is never sent");
        }

        [UnityTest]
        public IEnumerator StoppingAReplacementSearch_StopsEveryStartStillWaitingToBeSentAgain()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, retries: 1, retryWaitMilliseconds: 600);
            FakeSessionServer.Session match = _server.SeatedByMatch(new[] { A, B }, FakeSessionServer.GameBuild);
            _server.Leaves(match, B);
            Task<FlockMultiplayerSession> mine = multiplayer.GetMySessionAsync();
            yield return Done(mine, "read");
            _server.AnswerNext(FakeSessionServer.FindReplacements, LostAnswer);
            _server.AnswerNext(FakeSessionServer.FindReplacements, LostAnswer);
            Task first = mine.Result.FindReplacementPlayersAsync();
            Task second = mine.Result.FindReplacementPlayersAsync();
            yield return FlockTestWait.Until(() => _server.Count(FakeSessionServer.FindReplacements) == 2, "both starts are lost");
            yield return RealSeconds(0.1f);
            yield return Done(mine.Result.StopFindingReplacementPlayersAsync(), "stopped");
            yield return RealSeconds(1f);
            Assert.AreEqual(2, _server.Count(FakeSessionServer.FindReplacements));
            Assert.IsNull(match.Replacements, "No search is open once it was stopped");
            Assert.IsTrue(first.IsCanceled && second.IsCanceled);
        }

        [UnityTest]
        public IEnumerator ASlowUpdateOfAnOldSession_HoldsUpNoneOfANewOne([Values] bool publishes)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> old = multiplayer.HostSessionAsync();
            yield return Done(old, "hosted");
            string route = publishes ? FakeSessionServer.Publish : FakeSessionServer.Update;
            Task Send(FlockMultiplayerSession session) => publishes ? session.PublishConnectionAsync("steam") : session.UpdateAsync(new FlockMultiplayerSessionSettings { Mode = "duel" });
            FakeSessionServer.Held slow = _server.HoldNext(route);
            Task late = Send(old.Result);
            yield return FlockTestWait.Until(() => slow.Arrived, "on its way");
            yield return Done(old.Result.EndAsync(), "ended");
            Task<FlockMultiplayerSession> next = multiplayer.HostSessionAsync();
            yield return Done(next, "hosted again");
            Task update = Send(next.Result);
            yield return RealSeconds(0.3f);
            Assert.IsTrue(update.IsCompleted, "Not held up");
            Assert.IsFalse(update.IsFaulted, update.Exception?.ToString());
            slow.Release();
            yield return Done(late, "the old one's answer");
        }
    }
}
