using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Flock;
using Flock.Exceptions;
using Flock.Http;
using Flock.Models;
using Flock.Tests.Support;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Flock.Tests.PlayMode
{
    // CMD single-flight under real concurrency. PlayMode because the gated flush suspends on Unity's
    // SynchronizationContext and only the player loop pumps the continuation (EditMode never does, so the
    // EditMode CMD-13 completes the first flush synchronously and never actually contends the guard). A gate
    // holds the first flush's POST open while a second flush is invoked in the same window; the single-flight
    // guard must make that second flush a no-op so the queue is never double-POSTed.
    public class FlockCommandConcurrencyTests
    {
        private FlockTestClient _h;

        [SetUp]
        public void SetUp()
        {
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
        }

        [TearDown]
        public void TearDown()
        {
            // A test that failed while a request was held lets it go, so the run ends with that test's own failure.
            _h?.Transport.ReleaseGate();
            _h?.Dispose();
            _h = null;
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
        }

        private static DataField Field(string name, string value)
            => new DataField { FieldName = name, Value = value, Type = "string" };

        // ---- CMD-13 (real contention): a second flush invoked while the first is mid-POST is a no-op ----
        [UnityTest]
        public IEnumerator ConcurrentFlushes_SingleFlight_NoDoublePost()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));

            _h = FlockTestClient.Create(transport);
            _h.LoginAs("player-a");

            // Queue two offline writes (these do not suspend, so Run is safe in play mode).
            _h.SetReachable(false);
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("a", "1") }));
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-2", new List<DataField> { Field("b", "2") }));

            // Hold the first replay POST open, then fire two flushes with no yield between them, so the first is
            // guaranteed to be the one that engages the gate and holds the single-flight lock.
            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            _h.SetReachable(true);
            Task first = _h.Client.Commands.FlushPendingWritesAsync();
            Task second = _h.Client.Commands.FlushPendingWritesAsync();

            int guard = 0;
            while (transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) < 1 && guard++ < 600)
                yield return null;

            // While the first flush is parked at the gate, only its POST exists — the re-entrant flush must not
            // POST again (a broken guard would double-POST the same still-queued write here).
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData),
                "Re-entrant flush must be a no-op while the first flush holds the single-flight lock.");

            transport.ReleaseGate();

            Task all = Task.WhenAll(first, second);
            guard = 0;
            while ((!all.IsCompleted || transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) < 2) && guard++ < 600)
                yield return null;

            Assert.IsTrue(all.IsCompleted, "Both flush calls completed.");
            Assert.AreEqual(2, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData),
                "Single-flight: each queued write is POSTed exactly once despite two concurrent flushes.");
        }

        private static List<DataField> Level(string value) => new List<DataField> { Field("level", value) };

        private static List<string> RowsSent(FlockFakeTransport transport)
            => transport.AllTo(FlockEndpoints.CommandUpdatePlayerData).ConvertAll(r => (string)JObject.Parse(r.JsonBody)["player_data_id"]);

        // ---- CMD-16 (in flight): a write made while a flush is sending goes out after it, not beside it ----
        [UnityTest]
        public IEnumerator AWriteMadeWhileAFlushIsSendingGoesOutAfterIt()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));
            _h = FlockTestClient.Create(transport);
            _h.LoginAs("player-a");
            _h.SetReachable(false);
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-old", Level("5")));

            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            _h.SetReachable(true);
            Task flush = _h.Client.Commands.FlushPendingWritesAsync();
            yield return FlockTestWait.Until(() => transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) >= 1, "The older write is on its way");

            Task<PlayerData> newer = _h.Client.Commands.UpdatePlayerDataAsync("pd-new", Level("6"));
            Assert.IsTrue(newer.IsCompleted, "Queued, so the call does not wait for the flush");
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Not sent beside the older write");

            transport.ReleaseGate();
            yield return FlockTestWait.Until(() => flush.IsCompleted && transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) >= 2, "Both sent");
            CollectionAssert.AreEqual(new[] { "pd-old", "pd-new" }, RowsSent(transport));
        }

        // ---- CMD-17: a player change mid-flush takes nothing off the next player's queue, and that queue is then sent ----
        [UnityTest]
        public IEnumerator APlayerChangeMidFlushTakesNothingOffTheNextPlayersQueue()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));
            _h = FlockTestClient.Create(transport);
            _h.SetReachable(false);
            _h.LoginAs("player-b");
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-b1", Level("1")));
            _h.Client.Authentication.Logout();
            _h.LoginAs("player-a");
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-a1", Level("1")));
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-a2", Level("2")));

            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            _h.SetReachable(true);
            Task flush = _h.Client.Commands.FlushPendingWritesAsync();
            yield return FlockTestWait.Until(() => transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) >= 1, "A's first write is on its way");

            _h.Client.Authentication.Logout();
            _h.LoginAs("player-b");
            Task<PlayerData> b2 = _h.Client.Commands.UpdatePlayerDataAsync("pd-b2", Level("2"));
            Assert.IsTrue(b2.IsCompleted, "Queued behind B's older write, so the call does not wait");
            transport.ReleaseGate();

            yield return FlockTestWait.Until(() => flush.IsCompleted && transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) >= 3, "B's queue was sent after A's flush stopped");
            CollectionAssert.AreEqual(new[] { "pd-a1", "pd-b1", "pd-b2" }, RowsSent(transport), "Nothing of B's was taken off unsent");

            _h.Client.Authentication.Logout();
            _h.LoginAs("player-a");
            _h.Run(() => _h.Client.Commands.FlushPendingWritesAsync());
            CollectionAssert.AreEqual(new[] { "pd-a1", "pd-b1", "pd-b2", "pd-a1", "pd-a2" }, RowsSent(transport),
                "A's writes stayed queued for A, the one in flight included, in order");
        }

        // ---- CMD-17b: after a player change mid-flush, none of the first player's writes goes out under the next one's sign-in ----
        [UnityTest]
        public IEnumerator APlayerChangeMidFlushSendsNothingMoreUnderTheNextPlayersSignIn()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));
            _h = FlockTestClient.Create(transport);
            _h.LoginAs("player-a");
            string bearerA = _h.Client.GetBaseHeaders()["Authorization"];
            _h.SetReachable(false);
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-a1", Level("1")));
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-a2", Level("2")));

            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            _h.SetReachable(true);
            Task flush = _h.Client.Commands.FlushPendingWritesAsync();
            yield return FlockTestWait.Until(() => transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) >= 1, "A's first write is on its way");

            // B signs in and writes nothing, so A's queue is still the one loaded.
            _h.Client.Authentication.Logout();
            _h.LoginAs("player-b");
            transport.ReleaseGate();
            yield return FlockTestWait.Until(() => flush.IsCompleted, "The flush ended");
            DateTime settle = DateTime.UtcNow.AddSeconds(0.5);
            while (DateTime.UtcNow < settle)
                yield return null;

            List<FlockHttpRequest> posts = transport.AllTo(FlockEndpoints.CommandUpdatePlayerData);
            Assert.AreEqual(1, posts.Count, "A's second write waits for A");
            Assert.AreEqual(bearerA, posts[0].Headers["Authorization"]);
        }

        // ---- CMD-18: the same player's queue reloaded mid-flush (signed out and back in) loses and reorders nothing ----
        [UnityTest]
        public IEnumerator AQueueReloadedMidFlushLosesAndReordersNothing()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));
            _h = FlockTestClient.Create(transport);
            _h.LoginAs("player-a");
            _h.SetReachable(false);
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-a1", Level("1")));
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-a2", Level("2")));

            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            _h.SetReachable(true);
            Task flush = _h.Client.Commands.FlushPendingWritesAsync();
            yield return FlockTestWait.Until(() => transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) >= 1, "The first write is on its way");

            // Signed out, a write loads the signed-out queue; signing back in, the next write reloads A's from disk.
            _h.Client.Authentication.Logout();
            _h.SetReachable(false);
            Assert.Throws<FlockAuthException>(() => _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-nobody", Level("0"))));
            _h.SetReachable(true);
            _h.LoginAs("player-a");
            Task<PlayerData> a3 = _h.Client.Commands.UpdatePlayerDataAsync("pd-a3", Level("3"));
            Assert.IsTrue(a3.IsCompleted, "Queued behind the reloaded writes, so the call does not wait");
            transport.ReleaseGate();

            yield return FlockTestWait.Until(() => flush.IsCompleted && transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) >= 4, "The reloaded queue was sent");
            CollectionAssert.AreEqual(new[] { "pd-a1", "pd-a1", "pd-a2", "pd-a3" }, RowsSent(transport));
        }

        // ---- CMD-19: saves made while an earlier one is still being sent, or waits to be sent again ----
        private void StartWithRetries(FlockFakeTransport transport)
        {
            _h = FlockTestClient.Create(transport, config => config.RetryPolicy = new RetryPolicy { MaxRetries = 2, InitialDelay = TimeSpan.FromMilliseconds(300), UseJitter = false });
            _h.LoginAs("player-a");
            _h.SetReachable(true);
        }

        private static List<string> LevelsSent(FlockFakeTransport transport)
            => transport.AllTo(FlockEndpoints.CommandUpdatePlayerData).ConvertAll(r => (string)JObject.Parse(r.JsonBody)["data"]["level"]);

        private static IEnumerator Settle(float seconds)
        {
            DateTime until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
                yield return null;
        }

        [UnityTest]
        public IEnumerator AnOlderSaveSentAgain_NeverLandsAfterANewerOne()
        {
            FlockFakeTransport transport = new FlockFakeTransport().OnSequence(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Status(503, "{}"), FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            Task older = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"));
            List<DataField> reused = Level("2");
            Task newer = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", reused);
            reused[0].Value = "changed later by the game";
            Task newest = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("3"));
            yield return FlockTestWait.UntilDone(Task.WhenAll(older, newer, newest));
            CollectionAssert.AreEqual(new[] { "1", "1", "2", "3" }, LevelsSent(transport), "In the order the game made them, the first one's retry included");
        }

        [UnityTest]
        public IEnumerator ASaveSentAgain_SendsWhatTheGamePassedWhenItCalled()
        {
            FlockFakeTransport transport = new FlockFakeTransport().OnSequence(FlockEndpoints.CommandUpdatePlayerDataKey,
                FlockFakeTransport.Status(503, "{}"), FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            List<string> items = new List<string> { "sword" };
            Task save = _h.Client.Commands.UpdatePlayerDataFieldAsync("pd-1", "items", items);
            items.Clear();
            yield return FlockTestWait.UntilDone(save);
            List<FlockHttpRequest> sent = transport.AllTo(FlockEndpoints.CommandUpdatePlayerDataKey);
            Assert.AreEqual(2, sent.Count);
            Assert.AreEqual(sent[0].JsonBody, sent[1].JsonBody);
            StringAssert.Contains("sword", sent[1].JsonBody);
        }

        private class Unwritable
        {
            public string Value => throw new InvalidOperationException("no value yet");
        }

        [UnityTest]
        public IEnumerator AValueThatCannotBeWritten_FailsTheSameWayWaitingOrNot([Values(true, false)] bool waits)
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            if (waits)
                transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"));
            Task bad = _h.Client.Commands.UpdatePlayerDataFieldAsync("pd-1", "level", new Unwritable());
            Task last = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("3"));
            transport.ReleaseGate();
            yield return FlockTestWait.UntilDone(Task.WhenAll(first, last));
            Assert.IsInstanceOf<FlockException>(bad.Exception?.InnerException);
            CollectionAssert.AreEqual(new[] { "1", "3" }, LevelsSent(transport));
        }

        // The connection drops with a save on its way and one behind it, and nobody is signed in: the waiting one is kept for no one, so it fails.
        [UnityTest]
        public IEnumerator ASaveWaitingWithNobodySignedIn_WhenTheConnectionDrops_IsRefused()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Coded(401, "player.missing_token"));
            _h = FlockTestClient.Create(transport);
            _h.SetReachable(true);
            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"));
            Task second = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("2"));
            _h.SetReachable(false);
            yield return null;
            yield return null;
            Assert.IsFalse(second.IsCompleted, "Not answered as done while it waits.");
            transport.ReleaseGate();
            yield return FlockTestWait.Until(() => first.IsCompleted && second.IsCompleted, "Both saves end.");
            Assert.IsInstanceOf<FlockAuthException>(second.Exception?.InnerException);
            _h.SetReachable(true);
            _h.Run(() => _h.Client.Commands.FlushPendingWritesAsync());
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Nothing was kept to be sent.");
        }

        [UnityTest]
        public IEnumerator ManySavesWaitingAtASignOut_AllEnd()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            List<Task> saves = new List<Task>();
            for (int i = 0; i < 1000; i++)
                saves.Add(_h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1")));
            _h.Client.Authentication.Logout();
            transport.ReleaseGate();
            yield return FlockTestWait.Until(() => saves.TrueForAll(s => s.IsCompleted), "Every save ended", 60f);
            Assert.AreEqual(999, saves.FindAll(s => s.IsCanceled).Count);
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData));
        }

        [UnityTest]
        public IEnumerator ASaveWaitingWhenFlockShutsDown_IsNotSent()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"));
            Task second = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("2"));
            FlockClient.Shutdown();
            transport.ReleaseGate();
            yield return FlockTestWait.Until(() => first.IsCompleted && second.IsCompleted, "Both ended");
            Assert.AreNotEqual(TaskStatus.RanToCompletion, second.Status);
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData));
        }

        [UnityTest]
        public IEnumerator AQueuedSaveWaitingToBeSentAgain_IsNeverSentAsTheNextPlayer()
        {
            FlockFakeTransport transport = new FlockFakeTransport().OnSequence(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Status(503, "{}"), FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            _h.SetReachable(false);
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-a", Level("1")));
            _h.SetReachable(true);
            Task flush = _h.Client.Commands.FlushPendingWritesAsync();
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Precondition: sent once, and refused for now");
            _h.Client.Authentication.Logout();
            _h.LoginAs("player-b");
            yield return FlockTestWait.UntilDone(flush);
            yield return Settle(0.6f);
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Not sent as B");

            _h.Client.Authentication.Logout();
            _h.LoginAs("player-a");
            yield return FlockTestWait.UntilDone(_h.Client.Commands.FlushPendingWritesAsync());
            Assert.AreEqual(2, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Still queued for A");
            Assert.AreEqual(_h.Client.GetBaseHeaders()["Authorization"], transport.LastTo(FlockEndpoints.CommandUpdatePlayerData).Headers["Authorization"]);
        }

        [UnityTest]
        public IEnumerator TextThatLooksLikeADate_IsSentAsTheGameWroteIt([Values(true, false)] bool offline)
        {
            const string text = "2026-01-01T03:00:00.000+03:00";
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            _h.SetReachable(!offline);
            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"));
            Task second = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level(text));
            transport.ReleaseGate();
            yield return FlockTestWait.UntilDone(Task.WhenAll(first, second));
            _h.SetReachable(true);
            yield return FlockTestWait.UntilDone(_h.Client.Commands.FlushPendingWritesAsync());
            yield return FlockTestWait.Until(() => transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) >= 2, "Both sent");
            StringAssert.Contains("\"" + text + "\"", transport.LastTo(FlockEndpoints.CommandUpdatePlayerData).JsonBody);
        }

        [UnityTest]
        public IEnumerator ASaveAfterOneThatFailed_IsStillSent()
        {
            FlockFakeTransport transport = new FlockFakeTransport().OnSequence(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Status(422, "{}"), FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task older = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"));
            Task newer = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("2"));
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "The newer one waits");
            transport.ReleaseGate();
            yield return FlockTestWait.Until(() => older.IsCompleted && newer.IsCompleted, "Both ended");
            Assert.IsTrue(older.IsFaulted, "The refused save says so");
            Assert.AreEqual(TaskStatus.RanToCompletion, newer.Status);
            CollectionAssert.AreEqual(new[] { "1", "2" }, LevelsSent(transport));
        }

        [UnityTest]
        public IEnumerator ASaveCancelledWhileItWaits_IsNotSent_AndLetsNothingPastTheFirst()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"));
            using (CancellationTokenSource cancel = new CancellationTokenSource())
            {
                Task second = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("2"), cancel.Token);
                Task third = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("3"));
                cancel.Cancel();
                yield return FlockTestWait.Until(() => second.IsCompleted, "The cancelled save ends without waiting for the first");
                Assert.IsTrue(second.IsCanceled);
                yield return Settle(0.3f);
                Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "The third still waits for the first");
                transport.ReleaseGate();
                yield return FlockTestWait.UntilDone(Task.WhenAll(first, third));
            }
            CollectionAssert.AreEqual(new[] { "1", "3" }, LevelsSent(transport));
        }

        [UnityTest]
        public IEnumerator ASaveWaitingWhenItsPlayerChanges_IsNeverSentAsTheNextOne([Values(true, false)] bool theFirstIsBeingRetried)
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            if (theFirstIsBeingRetried)
                transport.OnSequence(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Status(503, "{}"), FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            if (!theFirstIsBeingRetried)
                transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"));
            Task second = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("2"));
            _h.Client.Authentication.Logout();
            _h.LoginAs("player-b");
            string bearerB = _h.Client.GetBaseHeaders()["Authorization"];
            transport.ReleaseGate();
            yield return FlockTestWait.Until(() => first.IsCompleted && second.IsCompleted, "Both ended");
            Assert.AreEqual(theFirstIsBeingRetried, first.IsCanceled, "A save waiting to be sent again stops with its sign-in");
            Assert.IsTrue(second.IsCanceled);
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Nothing more of the first player's goes out");

            yield return FlockTestWait.UntilDone(_h.Client.Commands.UpdatePlayerDataAsync("pd-b", Level("9")));
            Assert.AreEqual(bearerB, transport.LastTo(FlockEndpoints.CommandUpdatePlayerData).Headers["Authorization"]);
        }

        [UnityTest]
        public IEnumerator TheNextPlayersSave_DoesNotWaitForTheLastPlayers()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            TaskCompletionSource<bool> gate = transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"));
            _h.Client.Authentication.Logout();
            _h.LoginAs("player-b");
            transport.GateNext("nothing");
            yield return FlockTestWait.UntilDone(_h.Client.Commands.UpdatePlayerDataAsync("pd-b", Level("2")));
            Assert.IsFalse(first.IsCompleted, "The first player's save is still on its way");
            gate.TrySetResult(true);
            yield return FlockTestWait.UntilDone(first);
        }

        [UnityTest]
        public IEnumerator ManySavesCancelledTogether_AllEnd([Values] bool withTheOneBeingSent)
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            TaskCompletionSource<bool> gate = transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            List<Task> cancelled = new List<Task>();
            using (CancellationTokenSource cancel = new CancellationTokenSource())
            {
                Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"), withTheOneBeingSent ? cancel.Token : default);
                for (int i = 0; i < 3000; i++)
                    cancelled.Add(_h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("2"), cancel.Token));
                cancel.Cancel();
                if (withTheOneBeingSent)
                    gate.TrySetResult(true);
                yield return FlockTestWait.Until(() => cancelled.TrueForAll(s => s.IsCanceled), "Every cancelled save ended", 30f);
                if (withTheOneBeingSent)
                    yield return FlockTestWait.Until(() => first.IsCompleted, "The save being sent ended");
                Task last = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("3"));
                gate.TrySetResult(true);
                yield return FlockTestWait.UntilDone(withTheOneBeingSent ? last : Task.WhenAll(first, last));
            }
            CollectionAssert.AreEqual(new[] { "1", "3" }, LevelsSent(transport));
        }

        [UnityTest]
        public IEnumerator AQueueHaltedWhileItsPlayerSignedInAgain_IsSentWithoutAnotherTrigger()
        {
            FlockFakeTransport transport = new FlockFakeTransport().OnSequence(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Status(503, "{}"), FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            _h = FlockTestClient.Create(transport);
            _h.LoginAs("player-a");
            _h.SetReachable(false);
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1")));
            _h.SetReachable(true);
            TaskCompletionSource<bool> gate = transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task flush = _h.Client.Commands.FlushPendingWritesAsync();
            yield return FlockTestWait.Until(() => transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) == 1, "The queue is being sent");
            _h.Client.Authentication.Logout();
            _h.LoginAs("player-a");
            gate.TrySetResult(true);
            yield return FlockTestWait.UntilDone(flush);
            yield return FlockTestWait.Until(() => transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) == 2, "The queue is sent again by itself");
        }

        public enum AfterARead { UnlockAnAchievement, GrantFunds, GrantFundsByTemplate }

        [UnityTest]
        public IEnumerator APlayerChangeWhileTheRowIsRead_SendsNothing([Values] AfterARead call)
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.PlayerTemplate, FlockFakeTransport.Ok(
                "{\"result\":[{\"id\":\"tpl-a\",\"name\":\"a\",\"schema\":[],\"data\":[],\"tag\":\"achievement\"},{\"id\":\"tpl-c\",\"name\":\"c\",\"schema\":[],\"data\":[],\"tag\":\"currency\"}]}"));
            transport.On("player_data?page=", FlockFakeTransport.Ok("{\"items\":[{\"id\":\"pd-a\",\"player_template_id\":\"tpl-a\",\"player_id\":\"player-a\",\"data\":[]},"
                + "{\"id\":\"pd-c\",\"player_template_id\":\"tpl-c\",\"player_id\":\"player-a\",\"data\":[]}],\"total\":2,\"page\":1,\"limit\":100}"));
            transport.On("game_command/", FlockFakeTransport.Ok("{\"id\":\"pd-a\"}"));
            StartWithRetries(transport);
            transport.GateNext(call == AfterARead.GrantFunds ? FlockEndpoints.PlayerTemplate : "player_data?page=");
            Task<PlayerData> asked = call == AfterARead.UnlockAnAchievement ? _h.Client.Commands.UnlockAchievementAsync("FirstWin")
                : call == AfterARead.GrantFunds ? _h.Client.Commands.AddGameFundsAsync("Gold", 5) : _h.Client.Commands.AddGameFundsAsync("Gold", 5, "tpl-c");
            _h.Client.Authentication.Logout();
            _h.LoginAs("player-b");
            transport.ReleaseGate();
            yield return FlockTestWait.Until(() => asked.IsCompleted, "The call ended");
            yield return Settle(0.2f);
            Assert.AreNotEqual(TaskStatus.RanToCompletion, asked.Status);
            Assert.AreEqual(0, transport.CountTo("game_command/"), "Nothing of the first player's goes out as the next one");
            Assert.IsFalse(asked.IsFaulted && asked.Exception.InnerException is FlockValidationException, "Not because the row was missing");
        }

        [UnityTest]
        public IEnumerator TheNextPlayersQueue_DoesNotWaitForTheLastPlayersSave()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            TaskCompletionSource<bool> gate = transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("a-live"));
            _h.SetReachable(false);
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("a-queued")));
            _h.SetReachable(true);
            Task flush = _h.Client.Commands.FlushPendingWritesAsync();
            _h.Client.Authentication.Logout();
            _h.LoginAs("player-b");
            transport.GateNext("nothing");
            _h.SetReachable(false);
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-b", Level("b-queued")));
            _h.SetReachable(true);
            yield return FlockTestWait.UntilDone(_h.Client.Commands.FlushPendingWritesAsync());
            yield return FlockTestWait.Until(() => transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) >= 2, "B's queue is sent");
            Assert.IsFalse(first.IsCompleted, "The first player's save is still on its way");
            gate.TrySetResult(true);
            yield return FlockTestWait.UntilDone(Task.WhenAll(first, flush));
            CollectionAssert.AreEqual(new[] { "a-live", "b-queued" }, LevelsSent(transport));
        }

        private string WhatIsOnTheDevice()
        {
            if (!System.IO.Directory.Exists(_h.SnapshotDirectory))
                return "";
            System.Text.StringBuilder all = new System.Text.StringBuilder();
            foreach (string file in System.IO.Directory.GetFiles(_h.SnapshotDirectory, "*", System.IO.SearchOption.AllDirectories))
                all.Append(System.IO.File.ReadAllText(file));
            return all.ToString();
        }

        [UnityTest]
        public IEnumerator SavesMadeOffline_AreOnTheDeviceAtOnce_AndSentAfterTheOneStillBeingSent()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("save-1"));
            Task waiting = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("save-2"));
            StringAssert.DoesNotContain("save-2", WhatIsOnTheDevice(), "Precondition: online, the second waits its turn");
            _h.SetReachable(false);
            Task offline = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("save-3"));
            Assert.AreEqual(TaskStatus.RanToCompletion, offline.Status, "A save made offline is answered at once");
            string device = WhatIsOnTheDevice();
            StringAssert.Contains("save-2", device);
            StringAssert.Contains("save-3", device);
            yield return FlockTestWait.UntilDone(waiting);

            _h.SetReachable(true);
            Task flush = _h.Client.Commands.FlushPendingWritesAsync();
            Task online = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("save-4"));
            yield return Settle(0.3f);
            Assert.IsFalse(first.IsCompleted);
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "The queue waits for the save still being sent");
            transport.ReleaseGate();
            yield return FlockTestWait.UntilDone(Task.WhenAll(first, flush, online));
            yield return FlockTestWait.Until(() => transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) >= 4, "All sent");
            CollectionAssert.AreEqual(new[] { "save-1", "save-2", "save-3", "save-4" }, LevelsSent(transport));
        }

        [UnityTest]
        public IEnumerator AWaitingSave_IsOnTheDeviceAsSoonAsTheConnectionDrops()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("save-1"));
            Task waiting = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("save-2"));
            _h.SetReachable(false);
            yield return FlockTestWait.UntilDone(waiting);
            Assert.IsFalse(first.IsCompleted, "The first is still on its way");
            StringAssert.Contains("save-2", WhatIsOnTheDevice());
        }

        [UnityTest]
        public IEnumerator AnOlderSavesAnswer_DoesNotHideASaveMadeOfflineMeanwhile()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Ok("{\"id\":\"pd-1\",\"data\":[{\"field_name\":\"level\",\"type\":\"string\",\"value\":\"1\"}]}"));
            StartWithRetries(transport);
            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task<PlayerData> first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"));
            _h.SetReachable(false);
            _h.Run(() => _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("2")));
            transport.ReleaseGate();
            yield return FlockTestWait.UntilDone(first);
            Assert.AreEqual("2", first.Result.Data.Find(f => f.FieldName == "level").Value, "The row handed to the cache keeps the newer save");
        }

        [UnityTest]
        public IEnumerator ASaveWaitingWhenTheConnectionDrops_IsQueued()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            StartWithRetries(transport);
            transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
            Task first = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("1"));
            Task second = _h.Client.Commands.UpdatePlayerDataAsync("pd-1", Level("2"));
            _h.SetReachable(false);
            transport.ReleaseGate();
            yield return FlockTestWait.UntilDone(Task.WhenAll(first, second));
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Kept while offline");
            _h.SetReachable(true);
            yield return FlockTestWait.UntilDone(_h.Client.Commands.FlushPendingWritesAsync());
            yield return FlockTestWait.Until(() => transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) >= 2, "Sent once back online");
            CollectionAssert.AreEqual(new[] { "1", "2" }, LevelsSent(transport));
        }
    }
}
