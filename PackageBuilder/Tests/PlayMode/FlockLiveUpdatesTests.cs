using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Flock.Http;
using Flock.Providers;
using Flock.Tests.Support;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Flock.Tests.PlayMode
{
    // The server's live updates on real frames: what one brings at once, what is read less often while they arrive, and the plain
    // intervals whenever they do not.
    public class FlockLiveUpdatesTests
    {
        private const string A = "player-a";
        private const string B = "player-b";
        private const string C = "player-c";

        // Longer than any wait here, so whatever is heard was heard through an update.
        private const double Never = 60;

        private FlockTestClient _h;
        private FakeMatchmakingServer _server;
        private HoldingServer _live;

        // Holds each request for updates until one is told, as the server does; everything else goes to the matchmaking stand-in.
        private sealed class HoldingServer : IFlockHttpAdapter
        {
            private readonly IFlockHttpAdapter _rest;
            private readonly List<JObject> _updates = new List<JObject>();
            private TaskCompletionSource<FlockHttpResponse> _held;
            internal readonly List<string> Asked = new List<string>();
            internal readonly List<string> Players = new List<string>();
            internal FlockHttpResponse Refuses;
            internal bool AnswersAtOnce;
            internal int CursorsForgotten;
            internal int RenewalsNotReached = -1;

            internal HoldingServer(IFlockHttpAdapter rest) => _rest = rest;

            internal bool IsHolding => _held != null;

            internal void Tells(string type, string id = null)
            {
                JObject update = new JObject { ["type"] = type, ["reason"] = "test" };
                if (id != null)
                    update[type.Split('.')[0] + "_id"] = id;
                _updates.Add(update);
                Answers(Updates(_updates.Count - 1, false));
            }

            internal void Answers(FlockHttpResponse answer)
            {
                TaskCompletionSource<FlockHttpResponse> held = _held;
                _held = null;
                held?.TrySetResult(answer);
            }

            private FlockHttpResponse Updates(int after, bool resync) => new FlockHttpResponse
            {
                Result = FlockHttpResult.Success,
                StatusCode = 200,
                Body = new JObject { ["result"] = new JObject { ["cursor"] = _updates.Count + "-0", ["resync"] = resync, ["events"] = new JArray(_updates.Skip(after)) } }.ToString()
            };

            public Task<FlockHttpResponse> SendAsync(FlockHttpRequest request, CancellationToken cancellationToken)
            {
                int at = request.Url.IndexOf("/v1/live/updates?", StringComparison.Ordinal);
                if (RenewalsNotReached >= 0 && request.Url.EndsWith(FlockEndpoints.PlayerTokenRefresh, StringComparison.Ordinal))
                {
                    RenewalsNotReached++;
                    return Task.FromResult(new FlockHttpResponse { Result = FlockHttpResult.ConnectionError });
                }
                if (at < 0)
                    return _rest.SendAsync(request, cancellationToken);
                string query = request.Url.Substring(at + "/v1/live/updates?".Length);
                Asked.Add(query);
                Players.Add(request.Headers["Authorization"]);
                if (Refuses != null)
                    return Task.FromResult(Refuses);
                int cursor = query.IndexOf("&after=", StringComparison.Ordinal);
                if (cursor < 0)
                    return Task.FromResult(Updates(_updates.Count, true));
                int after = int.Parse(query.Substring(cursor + "&after=".Length).Split('-')[0]);
                if (CursorsForgotten > 0)
                {
                    CursorsForgotten--;
                    return Task.FromResult(Updates(_updates.Count, true));
                }
                if (AnswersAtOnce || after < _updates.Count)
                    return Task.FromResult(Updates(after, false));
                TaskCompletionSource<FlockHttpResponse> held = new TaskCompletionSource<FlockHttpResponse>();
                _held = held;
                cancellationToken.Register(() =>
                {
                    if (_held == held)
                        _held = null;
                    held.TrySetCanceled();
                });
                return held.Task;
            }
        }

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

        private FlockMultiplayerProvider SignedInAs(string player, double partyRefreshSeconds = Never, double checkSeconds = Never, double timeoutSeconds = 30)
        {
            _server = new FakeMatchmakingServer();
            _live = new HoldingServer(_server);
            _h = FlockTestClient.Create(new FlockFakeTransport(), config =>
            {
                config.PartyRefreshInterval = TimeSpan.FromSeconds(partyRefreshSeconds);
                config.HttpTimeout = TimeSpan.FromSeconds(timeoutSeconds);
            });
            FlockHttpClient.Configure(_live);
            _h.LoginAs(player);
            _h.Client.Multiplayer.Matchmaking.SetCheckIntervalForTesting(TimeSpan.FromSeconds(checkSeconds));
            return _h.Client.Multiplayer;
        }

        private static IEnumerator Done(Task task, string what) => FlockTestWait.Until(() => task.IsCompleted, what);

        private static IEnumerator RealSeconds(float seconds)
        {
            DateTime until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
                yield return null;
        }

        private int PartyReads => _server.Parties.Count(FakePartyServer.Mine);

        // Listening, and everything read again after the first answer.
        private IEnumerator Holding() => FlockTestWait.Until(() => _live.IsHolding, "a request is held", 10f);

        [UnityTest]
        public IEnumerator NothingIsAsked_WhileNothingIsHeld()
        {
            SignedInAs(A);
            yield return RealSeconds(0.5f);
            Assert.AreEqual(0, _live.Asked.Count);
        }

        [UnityTest]
        public IEnumerator AMemberWhoJoins_IsHeardAtOnce_AndTheNextRequestAsksFromThere()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> made = multiplayer.CreatePartyAsync();
            yield return Done(made, "made");
            FlockParty party = made.Result;
            int changes = 0;
            party.MembersChanged += () => changes++;
            yield return Holding();
            Assert.AreEqual("wait=20", _live.Asked[0], "The first call has no cursor");
            Assert.AreEqual("wait=20&after=0-0", _live.Asked[1]);

            _server.Parties.Joins(_server.Parties.PartyOf(A), B);
            _live.Tells("party.changed", party.Id);
            yield return FlockTestWait.Until(() => changes == 1, "B is heard long before the refresh", 5f);
            yield return Holding();
            Assert.AreEqual("wait=20&after=1-0", _live.Asked.Last());
        }

        [UnityTest]
        public IEnumerator AMatch_IsHeardAtOnce_ByTheSearchAlone()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            yield return Done(multiplayer.CreatePartyAsync(), "in a party too");
            _server.QueuedBy(FakeMatchmakingServer.DuelId, B);
            Task<FlockMatchmakingResult> found = multiplayer.FindMatchAsync(FakeMatchmakingServer.Duel);
            yield return FlockTestWait.Until(() => _server.QueuedTicketOf(A) != null, "searching");
            yield return Holding();
            yield return RealSeconds(1.5f);
            int partyReads = PartyReads;
            FakeMatchmakingServer.Ticket ticket = _server.QueuedTicketOf(A);
            _server.FormMatches();
            _live.Tells("ticket.changed", ticket.Id);
            yield return FlockTestWait.Until(() => found.IsCompleted, "matched long before a check", 5f);
            Assert.AreEqual(FlockMatchmakingOutcome.Matched, found.Result.Outcome);
            Assert.AreEqual(partyReads, PartyReads, "The party's refresh leaves the search's ticket to its own check");
        }

        [UnityTest]
        public IEnumerator APlayerWhoJoinsTheSession_IsHeardAtOnce_AndAnotherSessionsChangeReadsNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            FlockMultiplayerSession session = hosted.Result;
            yield return Holding();
            yield return RealSeconds(1.5f);
            int before = _server.Sessions.TotalRequests;
            _live.Tells("session.changed", "another");
            yield return RealSeconds(1.5f);
            Assert.AreEqual(before, _server.Sessions.TotalRequests);

            _server.Sessions.Joins(_server.Sessions.ById(session.Id), B);
            _live.Tells("session.changed", session.Id);
            yield return FlockTestWait.Until(() => session.Players.Count == 2, "B is heard long before a heartbeat", 5f);
        }

        // The read for a wait is the one that hears an update while it runs; the wait can end with the answer worked out before the change.
        [UnityTest]
        public IEnumerator AnUpdateHeardAsAWaitForTheHostEnds_IsReadByTheHeartbeat()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(B);
            FakeSessionServer.Session onServer = _server.Sessions.HostedBy(A);
            Task<FlockMultiplayerSession> joined = multiplayer.JoinSessionAsync(onServer.Code);
            yield return Done(joined, "joined");
            yield return Holding();
            multiplayer.Sessions.SetConnectionWaitIntervalForTesting(TimeSpan.FromSeconds(0.2));
            Task<FlockMultiplayerSessionConnection> waiting = joined.Result.WaitForConnectionAsync(TimeSpan.FromSeconds(30));
            FakeSessionServer.Held slow = _server.Sessions.HoldNext(FakeSessionServer.Read);
            _server.Sessions.Publishes(onServer, new JObject { ["mode"] = "direct", ["address"] = "203.0.113.9", ["port"] = 7777 });
            yield return FlockTestWait.Until(() => slow.Arrived, "being read", 5f);
            _server.Sessions.Joins(onServer, C);
            _live.Tells("session.changed", onServer.Id);
            yield return RealSeconds(0.3f);
            slow.Release();
            yield return Done(waiting, "the wait ends");
            Assert.AreEqual(2, joined.Result.Players.Count, "Control: that answer is from before C");
            yield return FlockTestWait.Until(() => joined.Result.Players.Count == 3, "C is heard long before the next heartbeat", 6f);
        }

        [UnityTest]
        public IEnumerator APlayerHeardWhileAChangeIsOnItsWay_IsReadAgain_AfterTheChangesOlderAnswer()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockMultiplayerSession> hosted = multiplayer.HostSessionAsync();
            yield return Done(hosted, "hosted");
            FakeSessionServer.Session onServer = _server.Sessions.ById(hosted.Result.Id);
            yield return Holding();
            yield return RealSeconds(2.2f);
            FakeSessionServer.Held change = _server.Sessions.HoldNext(FakeSessionServer.Update);
            Task updated = hosted.Result.UpdateAsync(new FlockMultiplayerSessionSettings { Map = "harbour" });
            yield return FlockTestWait.Until(() => change.Arrived, "the change is made", 5f);
            FakeSessionServer.Held heartbeat = _server.Sessions.HoldNext(FakeSessionServer.Heartbeat);
            _server.Sessions.Joins(onServer, B);
            _live.Tells("session.changed", onServer.Id);
            yield return FlockTestWait.Until(() => heartbeat.Arrived, "read for the update", 5f);
            change.Release();
            yield return Done(updated, "changed");
            heartbeat.Release();
            yield return FlockTestWait.Until(() => hosted.Result.Players.Count == 2, "B is heard long before the next heartbeat", 6f);
        }

        [UnityTest]
        public IEnumerator ThePauseTheServerAskedFor_OutlivesTheParty()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _live.Refuses = FakeMatchmakingServer.Refused(503, "live_updates.disabled");
            _live.Refuses.RetryAfterHeader = "300";
            Task<FlockParty> made = multiplayer.CreatePartyAsync();
            yield return Done(made, "made");
            yield return FlockTestWait.Until(() => _live.Asked.Count == 1, "asked", 5f);
            yield return Done(made.Result.LeaveAsync(), "left");
            yield return RealSeconds(0.2f);
            yield return Done(multiplayer.CreatePartyAsync(), "another party");
            yield return RealSeconds(1.5f);
            Assert.AreEqual(1, _live.Asked.Count);
        }

        [UnityTest]
        public IEnumerator WhateverTheServerTells_ThePartyIsStillReadAtItsInterval()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, partyRefreshSeconds: 0.4);
            yield return Done(multiplayer.CreatePartyAsync(), "made");
            yield return Holding();
            int before = PartyReads;
            yield return FlockTestWait.Until(() => PartyReads >= before + 3, "read at its interval while a request is held", 5f);
            Assert.IsTrue(_live.IsHolding, "Control: held all along, telling nothing");

            _live.Refuses = FakeMatchmakingServer.Refused(503, "live_updates.disabled");
            _live.Refuses.RetryAfterHeader = "300";
            _live.Answers(_live.Refuses);
            yield return RealSeconds(0.3f);
            int asked = _live.Asked.Count;
            before = PartyReads;
            yield return FlockTestWait.Until(() => PartyReads >= before + 3, "and while the server has them switched off", 5f);
            Assert.AreEqual(asked, _live.Asked.Count, "Not asked again before the server said");
        }

        // A renewal that found no server ends the request with the 401 it began with.
        [UnityTest]
        public IEnumerator ASignInThatCouldNotBeRenewed_IsAskedAgain_NotTakenForAServerWithoutLiveUpdates()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _live.Refuses = FakeMatchmakingServer.Refused(401, "auth.token_expired");
            _live.RenewalsNotReached = 0;
            yield return Done(multiplayer.CreatePartyAsync(), "made");
            yield return FlockTestWait.Until(() => _live.RenewalsNotReached > 0, "a renewal was tried", 5f);
            yield return RealSeconds(0.5f);
            Assert.IsTrue(_h.Client.IsAuthenticated, "Control: still signed in");
            _live.Refuses = null;
            _live.RenewalsNotReached = -1;
            yield return FlockTestWait.Until(() => _live.IsHolding, "asked again and held", 12f);
        }

        [UnityTest]
        public IEnumerator AServerWithoutLiveUpdates_IsAskedOnce_AndThePartyIsStillRefreshed()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, partyRefreshSeconds: 0.3);
            _live.Refuses = FakeMatchmakingServer.Refused(404, "request.not_found");
            yield return Done(multiplayer.CreatePartyAsync(), "made");
            yield return FlockTestWait.Until(() => PartyReads >= 4, "refreshed at its interval", 5f);
            Assert.AreEqual(1, _live.Asked.Count);
        }

        [UnityTest]
        public IEnumerator UpdatesThatMayHaveBeenMissed_ReadEverythingAgain()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> made = multiplayer.CreatePartyAsync();
            yield return Done(made, "made");
            yield return Holding();
            yield return RealSeconds(1.5f);
            _server.Parties.Joins(_server.Parties.PartyOf(A), B);
            _live.CursorsForgotten = 1;
            // Nothing the party reads for, so only the answer after it can make it read.
            _live.Tells("session.changed", "nobody's");
            yield return FlockTestWait.Until(() => made.Result.Members.Count == 2, "B is heard", 5f);
        }

        [UnityTest]
        public IEnumerator ChangesThatCrowd_AreReadEveryTwoSeconds_AndTheLastOneIsNeverMissed()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> made = multiplayer.CreatePartyAsync();
            yield return Done(made, "made");
            yield return Holding();
            yield return RealSeconds(1.5f);
            int before = PartyReads;
            // The read an update starts was worked out before C joined, so it is read again.
            FakePartyServer.Held slow = _server.Parties.HoldNext(FakePartyServer.Mine);
            _server.Parties.Joins(_server.Parties.PartyOf(A), B);
            _live.Tells("party.changed", made.Result.Id);
            yield return FlockTestWait.Until(() => slow.Arrived, "being read", 5f);
            DateTime firstRead = DateTime.UtcNow;
            _server.Parties.Joins(_server.Parties.PartyOf(A), C);
            yield return Holding();
            _live.Tells("party.changed", made.Result.Id);
            yield return RealSeconds(0.3f);
            slow.Release();
            yield return FlockTestWait.Until(() => made.Result.Members.Count == 3, "C is heard", 5f);
            Assert.AreEqual(before + 2, PartyReads);
            Assert.Greater((DateTime.UtcNow - firstRead).TotalSeconds, 1.8, "Two seconds after the read before it");
        }

        [UnityTest]
        public IEnumerator AServerThatHoldsNothing_IsAskedOnceASecondAtMost()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _live.AnswersAtOnce = true;
            yield return Done(multiplayer.CreatePartyAsync(), "made");
            yield return RealSeconds(3.5f);
            Assert.That(_live.Asked.Count, Is.InRange(2, 5));
        }

        [UnityTest]
        public IEnumerator LeavingTheParty_LetsGoOfTheRequest()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> made = multiplayer.CreatePartyAsync();
            yield return Done(made, "made");
            yield return Holding();
            yield return Done(made.Result.LeaveAsync(), "left");
            yield return FlockTestWait.Until(() => !_live.IsHolding, "let go", 5f);
            int asked = _live.Asked.Count;
            yield return RealSeconds(1.5f);
            Assert.AreEqual(asked, _live.Asked.Count);
        }

        [UnityTest]
        public IEnumerator AnotherPlayer_AsksFromTheStart_AsThemselves()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            yield return Done(multiplayer.CreatePartyAsync(), "made");
            yield return Holding();
            _h.LoginAs(B);
            yield return FlockTestWait.Until(() => !_live.IsHolding, "let go", 5f);
            int asked = _live.Asked.Count;
            yield return Done(multiplayer.CreatePartyAsync(), "B's own");
            yield return Holding();
            Assert.AreEqual("wait=20", _live.Asked[asked], "No cursor of the last player's");
            Assert.AreNotEqual(_live.Players[0], _live.Players[asked]);
        }

        [Test]
        public void TheWaitEnds_WellBeforeTheGamesRequestTimeout()
        {
            Assert.AreEqual(20, FlockLiveUpdates.WaitWithin(TimeSpan.FromSeconds(30)));
            Assert.AreEqual(20, FlockLiveUpdates.WaitWithin(TimeSpan.FromSeconds(300)));
            Assert.AreEqual(20, FlockLiveUpdates.WaitWithin(TimeSpan.Zero), "No timeout");
            Assert.AreEqual(6, FlockLiveUpdates.WaitWithin(TimeSpan.FromSeconds(10)));
            Assert.AreEqual(0, FlockLiveUpdates.WaitWithin(TimeSpan.FromSeconds(1)), "Nothing can be held");
        }

#if !UNITY_WEBGL
        // The transport of every game but a browser's: held requests must not keep any other waiting. Four, as Unity's own limit is just under.
        [UnityTest]
        public IEnumerator RequestsHeld_KeepNoOtherRequestWaiting()
        {
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int held = 0;
            Thread server = new Thread(() =>
            {
                List<TcpClient> clients = new List<TcpClient>();
                try
                {
                    while (true)
                    {
                        TcpClient client = listener.AcceptTcpClient();
                        clients.Add(client);
                        byte[] buffer = new byte[4096];
                        int read = client.GetStream().Read(buffer, 0, buffer.Length);
                        if (Encoding.ASCII.GetString(buffer, 0, read).Contains("/held"))
                        {
                            Interlocked.Increment(ref held);
                            continue;
                        }
                        byte[] answer = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}");
                        client.GetStream().Write(answer, 0, answer.Length);
                    }
                }
                catch (Exception)
                {
                    // Stopped with the test.
                }
                foreach (TcpClient client in clients)
                    client.Close();
            }) { IsBackground = true };
            server.Start();
            using (CancellationTokenSource over = new CancellationTokenSource())
            {
                try
                {
                    SystemNetHttpAdapter adapter = new SystemNetHttpAdapter(TimeSpan.FromSeconds(30));
                    for (int i = 0; i < 4; i++)
                        _ = adapter.SendAsync(new FlockHttpRequest { Method = "GET", Url = $"http://127.0.0.1:{port}/held" }, over.Token).ContinueWith(done => done.Exception);
                    yield return FlockTestWait.Until(() => Volatile.Read(ref held) == 4, "four held at once", 5f);
                    Task<FlockHttpResponse> other = adapter.SendAsync(new FlockHttpRequest { Method = "GET", Url = $"http://127.0.0.1:{port}/other" }, CancellationToken.None);
                    yield return FlockTestWait.Until(() => other.IsCompleted, "the other one is answered", 5f);
                    Assert.AreEqual(200, other.Result.StatusCode);
                }
                finally
                {
                    over.Cancel();
                    listener.Stop();
                }
            }
        }
#endif
    }
}
