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
    // The player's party on real frames against a party server in memory: one held party per sign-in, changed only by the
    // newest reading, its events, its refresh at the game's setting, and every way it ends.
    public class FlockPartyTests
    {
        private const string A = "player-a";
        private const string B = "player-b";
        private const string C = "player-c";
        private const string D = "player-d";

        private FlockTestClient _h;
        private FakePartyServer _server;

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

        // The refresh interval goes in through the init config, the way Flock > Settings hands it over.
        private FlockMultiplayerProvider SignedInAs(string player, double refreshSeconds = 0, int retries = 0)
        {
            _server = new FakePartyServer();
            _h = FlockTestClient.Create(new FlockFakeTransport(), config =>
            {
                config.PartyRefreshInterval = TimeSpan.FromSeconds(refreshSeconds);
                if (retries > 0)
                    config.RetryPolicy = new RetryPolicy { MaxRetries = retries, InitialDelay = TimeSpan.FromMilliseconds(50), UseJitter = false };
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

        private static string[] Ids(FlockParty party) => party.Members.Select(member => member.PlayerId).ToArray();

        private static T Failure<T>(Task task) where T : Exception
        {
            Assert.IsTrue(task.IsFaulted, "The call failed");
            T failure = task.Exception.InnerException as T;
            Assert.IsNotNull(failure, $"The call failed with {typeof(T).Name}, not {task.Exception.InnerException?.GetType().Name}");
            return failure;
        }

        // ---- getting a party ----

        [UnityTest]
        public IEnumerator CreateParty_HoldsThePlayerAsItsOnlyMemberAndLeader_AndSendsOnlyWhatWasGiven()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");

            FlockParty party = created.Result;
            CollectionAssert.AreEqual(new[] { A }, Ids(party));
            Assert.IsTrue(party.IsLeader);
            Assert.AreEqual(4, party.MaxSize, "The server's own default size");
            Assert.IsFalse(string.IsNullOrEmpty(party.InviteCode));
            Assert.AreEqual("{}", _server.RequestsTo(FakePartyServer.Create)[0].JsonBody, "Nothing given, nothing sent");
            Assert.AreEqual(0, _server.Count(FakePartyServer.Mine) + _server.Count(FakePartyServer.Read), "The new party needs no read");
            Assert.AreSame(party, multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator CreateParty_SendsTheSizeAndSettingsAsGiven()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync(3, new Dictionary<string, object> { { "mode", "duo" } });
            yield return Done(created, "the party was made");

            JObject sent = JObject.Parse(_server.RequestsTo(FakePartyServer.Create)[0].JsonBody);
            Assert.AreEqual(3, (int)sent["max_size"]);
            Assert.AreEqual("duo", (string)sent["settings"]["mode"]);
            Assert.AreEqual(3, created.Result.MaxSize);
        }

        [UnityTest]
        public IEnumerator JoinParty_ReadsTheMembersBeforeHandingItOver()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party onServer = _server.MadeBy(B);
            _server.Joins(onServer, C);

            Task<FlockParty> joined = multiplayer.JoinPartyAsync("  " + onServer.InviteCode.ToLowerInvariant());
            yield return Done(joined, "the party was joined");

            FlockParty party = joined.Result;
            CollectionAssert.AreEqual(new[] { B, C, A }, Ids(party), "Every member, in the order they joined");
            Assert.AreEqual(B, party.LeaderPlayerId);
            Assert.IsFalse(party.IsLeader);
            Assert.AreEqual(1, _server.Count(FakePartyServer.Read), "One read of the party joined");
        }

        [UnityTest]
        public IEnumerator GetMyParty_IsNullInNone_AndTheSameObjectWhileThePartyLasts()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> none = multiplayer.GetMyPartyAsync();
            yield return Done(none, "the player's party was read");
            Assert.IsNull(none.Result);

            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return Done(mine, "the player's party was read again");

            Assert.AreSame(created.Result, mine.Result);
        }

        // ---- the newest reading wins ----

        [UnityTest]
        public IEnumerator AReadSentBeforeThisGamesKickFinished_ChangesNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 1);
            Task<FlockParty> created = multiplayer.CreatePartyAsync(8);
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            FakePartyServer.Party onServer = _server.PartyOf(A);
            _server.Joins(onServer, B);
            _server.Joins(onServer, C);
            yield return FlockTestWait.Until(() => party.Members.Count == 3, "A refresh showed B and C");

            int changes = 0;
            party.MembersChanged += () => changes++;
            _server.Joins(onServer, D);
            FakePartyServer.Held refreshBeforeTheKick = _server.HoldNext(FakePartyServer.Mine);
            yield return FlockTestWait.Until(() => refreshBeforeTheKick.Arrived, "A refresh that sees D is on its way");
            FakePartyServer.Held readAfterTheKick = _server.HoldNext(FakePartyServer.Mine);
            Task kick = party.KickAsync(C);
            yield return FlockTestWait.Until(() => readAfterTheKick.Arrived, "The kick went through and its read is on its way");

            refreshBeforeTheKick.Release();
            yield return null;
            yield return null;
            Assert.AreEqual(0, changes, "A read sent before the kick finished changes nothing");
            CollectionAssert.AreEqual(new[] { A, B, C }, Ids(party));

            readAfterTheKick.Release();
            yield return Done(kick, "the kick finished");
            Assert.IsFalse(kick.IsFaulted);
            CollectionAssert.AreEqual(new[] { A, B, D }, Ids(party));
            Assert.AreEqual(1, changes);
        }

        [UnityTest]
        public IEnumerator AnOlderReadLandingAfterANewerOne_ChangesNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 1);
            Task<FlockParty> created = multiplayer.CreatePartyAsync(8);
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            FakePartyServer.Party onServer = _server.PartyOf(A);
            _server.Joins(onServer, B);
            FakePartyServer.Held olderRefresh = _server.HoldNext(FakePartyServer.Mine);
            yield return FlockTestWait.Until(() => olderRefresh.Arrived, "A refresh that sees A and B is on its way");

            _server.Joins(onServer, C);
            int changes = 0;
            party.MembersChanged += () => changes++;
            Task<FlockParty> newer = multiplayer.GetMyPartyAsync();
            yield return Done(newer, "a newer read landed");
            CollectionAssert.AreEqual(new[] { A, B, C }, Ids(party));

            olderRefresh.Release();
            yield return null;
            yield return null;
            CollectionAssert.AreEqual(new[] { A, B, C }, Ids(party), "The older read did not take C away");
            Assert.AreEqual(1, changes);
        }

        [UnityTest]
        public IEnumerator AReadSentBeforeLeaving_DoesNotBringThePartyBack()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            _server.Joins(_server.PartyOf(A), B);
            int ended = 0;
            party.Ended += _ => ended++;

            FakePartyServer.Held readBeforeLeaving = _server.HoldNext(FakePartyServer.Mine);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return FlockTestWait.Until(() => readBeforeLeaving.Arrived, "A read that sees the party is on its way");
            Task leave = party.LeaveAsync();
            yield return Done(leave, "the player left");

            readBeforeLeaving.Release();
            yield return Done(mine, "the read landed");
            Assert.IsNull(mine.Result, "The player is in no party: the old read was read again");
            Assert.IsNull(multiplayer.Parties.Held);
            Assert.AreEqual(FlockPartyEndReason.Left, party.EndReason);
            Assert.AreEqual(1, ended);
        }

        // ---- sign-in ----

        [UnityTest]
        public IEnumerator SignOut_EndsThePartyAtOnce_RaisesEndedOnTheNextFrame_AndStopsTheRefresh()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 0.1);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            List<FlockPartyEndReason> ended = new List<FlockPartyEndReason>();
            party.Ended += ended.Add;
            yield return FlockTestWait.Until(() => _server.Count(FakePartyServer.Mine) >= 1, "The party was refreshed");

            _h.Client.Authentication.Logout();
            Assert.IsTrue(party.HasEnded, "Ended in the same frame as the sign-out");
            Assert.AreEqual(FlockPartyEndReason.SignedOut, party.EndReason);
            Task refused = party.KickAsync(B);
            Assert.IsInstanceOf<FlockValidationException>(Failure<FlockValidationException>(refused));

            yield return FlockTestWait.Until(() => ended.Count == 1, "Ended was raised");
            int sent = _server.Count(FakePartyServer.Mine);
            yield return RealSeconds(0.5f);
            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.SignedOut }, ended);
            Assert.AreEqual(sent, _server.Count(FakePartyServer.Mine), "Nothing is refreshed after the sign-out");
            Assert.AreEqual(0, _server.Count(FakePartyServer.Kick));
        }

        [UnityTest]
        public IEnumerator APlayerSwitch_EndsTheOldPlayersParty_AndTheNewPlayerGetsTheirOwn()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            FlockParty partyOfA = created.Result;
            _server.Joins(_server.PartyOf(A), B);
            List<FlockPartyEndReason> ended = new List<FlockPartyEndReason>();
            partyOfA.Ended += ended.Add;

            // B signs in with no sign-out between, and asks in the same frame, before the frame check runs.
            _h.LoginAs(B);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return Done(mine, "B's party was read");

            Assert.AreNotSame(partyOfA, mine.Result, "B gets a party object of its own");
            Assert.IsFalse(mine.Result.HasEnded);
            Assert.IsFalse(mine.Result.IsLeader);
            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.SignedOut }, ended);
        }

        [UnityTest]
        public IEnumerator ALeaveAnsweredAfterTheSignInEnded_EndsThePartyAsSignedOut()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            List<FlockPartyEndReason> ended = new List<FlockPartyEndReason>();
            created.Result.Ended += ended.Add;
            FakePartyServer.Held answer = _server.HoldNext(FakePartyServer.Leave);
            Task leave = created.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => answer.Arrived, "A's leave is on its way");

            // B signs in, and A's leave lands before the frame check runs.
            _h.LoginAs(B);
            answer.Release();
            yield return Done(leave, "A's leave landed");
            yield return null;

            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.SignedOut }, ended, "Ended once, with the reason it already read as");
            Assert.AreEqual(FlockPartyEndReason.SignedOut, created.Result.EndReason);
        }

        [UnityTest]
        public IEnumerator ALateChangeAnswerFromTheLastSignIn_DoesNotSendTheNewPlayersReadAgain()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            _server.Joins(_server.PartyOf(A), B);
            FakePartyServer.Held kick = _server.HoldNext(FakePartyServer.Kick);
            Task kicked = created.Result.KickAsync(B);
            yield return FlockTestWait.Until(() => kick.Arrived, "A's kick is on its way");

            _h.LoginAs(D);
            int readsBefore = _server.Count(FakePartyServer.Mine);
            FakePartyServer.Held read = _server.HoldNext(FakePartyServer.Mine);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return FlockTestWait.Until(() => read.Arrived, "D's read is on its way");
            kick.Release();
            yield return Done(kicked, "A's kick landed");
            read.Release();
            yield return Done(mine, "D's party was read");

            Assert.IsFalse(mine.IsFaulted, "D's read was taken");
            Assert.AreEqual(1, _server.Count(FakePartyServer.Mine) - readsBefore, "A's answer did not send D's read again");
        }

        [UnityTest]
        public IEnumerator ARetryAfterAPlayerSwitch_IsNotSentAsTheNewPlayer()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, retries: 1);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            _server.Joins(_server.PartyOf(A), B);

            _server.AnswerNext(FakePartyServer.Kick, FakePartyServer.Refused(429, "request.rate_limited"));
            FakePartyServer.Held firstTry = _server.HoldNext(FakePartyServer.Kick);
            Task kick = created.Result.KickAsync(B);
            yield return FlockTestWait.Until(() => firstTry.Arrived, "The kick's first try is on its way");
            _h.LoginAs(D);
            firstTry.Release();
            yield return Done(kick, "the kick gave up");

            Assert.IsTrue(kick.IsCanceled, "A request whose sign-in ended is cancelled");
            Assert.AreEqual(1, _server.Count(FakePartyServer.Kick), "The retry did not go out as the new player");
        }

        [UnityTest]
        public IEnumerator CreateParty_WhoseSignInEndedOnTheWay_IsCancelled_AndHoldsNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Held answer = _server.HoldNext(FakePartyServer.Create);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return FlockTestWait.Until(() => answer.Arrived, "The create is on its way");
            _h.LoginAs(B);
            answer.Release();
            yield return Done(created, "the create landed");

            Assert.IsTrue(created.IsCanceled);
            Assert.IsNull(multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator SignedOut_EveryCallIsRefusedWithoutARequest()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _h.Client.Authentication.Logout();

            Failure<FlockAuthException>(multiplayer.CreatePartyAsync());
            Failure<FlockAuthException>(multiplayer.JoinPartyAsync("ABC123"));
            Failure<FlockAuthException>(multiplayer.GetMyPartyAsync());
            Assert.AreEqual(0, _server.TotalRequests);
            yield return null;
        }

        [UnityTest]
        public IEnumerator APlayerSwitch_ThenCreatingAParty_EndsTheOldPlayersPartyAsSignedOut()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "A's party was made");
            List<FlockPartyEndReason> ended = new List<FlockPartyEndReason>();
            created.Result.Ended += ended.Add;

            _h.LoginAs(B);
            Task<FlockParty> createdByB = multiplayer.CreatePartyAsync();
            yield return Done(createdByB, "B's party was made");

            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.SignedOut }, ended, "A's sign-in ended; nobody removed A");
            Assert.AreSame(createdByB.Result, multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator GetMyParty_WhoseSignInEndedOnTheWay_IsCancelled()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.MadeBy(A);
            FakePartyServer.Held answer = _server.HoldNext(FakePartyServer.Mine);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return FlockTestWait.Until(() => answer.Arrived, "The read is on its way");
            _h.LoginAs(B);
            answer.Release();
            yield return Done(mine, "the read landed");

            Assert.IsTrue(mine.IsCanceled);
            Assert.IsNull(multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator JoinParty_WhoseSignInEndedOnTheWay_IsCancelled()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party onServer = _server.MadeBy(B);
            FakePartyServer.Held answer = _server.HoldNext(FakePartyServer.Read);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(onServer.InviteCode);
            yield return FlockTestWait.Until(() => answer.Arrived, "The read after joining is on its way");
            _h.LoginAs(C);
            answer.Release();
            yield return Done(joined, "the read landed");

            Assert.IsTrue(joined.IsCanceled);
            Assert.IsNull(multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator ALateReadFromTheLastSignIn_LeavesTheNewPlayersPartyAlone()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "A's party was made");
            _server.Joins(_server.PartyOf(A), B);
            FakePartyServer.Held readAfterTheKick = _server.HoldNext(FakePartyServer.Mine);
            Task kick = created.Result.KickAsync(B);
            yield return FlockTestWait.Until(() => readAfterTheKick.Arrived, "A's kick went through and its read is on its way");

            _h.LoginAs(C);
            _server.MadeBy(C);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return Done(mine, "C's party was read");
            readAfterTheKick.Release();
            yield return Done(kick, "A's kick finished");

            Assert.IsFalse(mine.Result.HasEnded, "A read A sent changes nothing for C");
            Assert.AreSame(mine.Result, multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator AReadSentBeforeCreating_DoesNotEndTheNewParty()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Held readBeforeCreating = _server.HoldNext(FakePartyServer.Mine);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return FlockTestWait.Until(() => readBeforeCreating.Arrived, "A read that finds no party is on its way");
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");

            readBeforeCreating.Release();
            yield return Done(mine, "the read landed");
            Assert.IsFalse(created.Result.HasEnded);
            Assert.AreSame(created.Result, mine.Result, "The old read was read again and found the new party");
        }

        [UnityTest]
        public IEnumerator AReadSentBeforeJoining_DoesNotSayThePlayerIsInNoParty()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party onServer = _server.MadeBy(B);
            FakePartyServer.Held readBeforeJoining = _server.HoldNext(FakePartyServer.Mine);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return FlockTestWait.Until(() => readBeforeJoining.Arrived, "A read that finds no party is on its way");
            FakePartyServer.Held readAfterJoining = _server.HoldNext(FakePartyServer.Read);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(onServer.InviteCode);
            yield return FlockTestWait.Until(() => readAfterJoining.Arrived, "The join went through and its read is on its way");

            readBeforeJoining.Release();
            yield return Done(mine, "the old read landed");
            Assert.IsNotNull(mine.Result, "The player had joined before the answer came back");
            readAfterJoining.Release();
            yield return Done(joined, "the join finished");
            Assert.AreSame(joined.Result, mine.Result);
        }

        [UnityTest]
        public IEnumerator AGetMyPartySentBeforeAKick_ReadsAgain_AndShowsTheKick()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync(8);
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            _server.Joins(_server.PartyOf(A), B);
            _server.Joins(_server.PartyOf(A), C);

            FakePartyServer.Held readBeforeTheKick = _server.HoldNext(FakePartyServer.Mine);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return FlockTestWait.Until(() => readBeforeTheKick.Arrived, "A read that sees C is on its way");
            FakePartyServer.Held readAfterTheKick = _server.HoldNext(FakePartyServer.Mine);
            Task kick = party.KickAsync(C);
            yield return FlockTestWait.Until(() => readAfterTheKick.Arrived, "The kick went through and its read is on its way");

            readBeforeTheKick.Release();
            yield return Done(mine, "the old read landed");
            CollectionAssert.AreEqual(new[] { A, B }, Ids(mine.Result), "The call read again and shows the kick");
            readAfterTheKick.Release();
            yield return Done(kick, "the kick finished");
        }

        [UnityTest]
        public IEnumerator AnAnswerThatNamesNoParty_IsAFailure_AndHoldsNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.AnswerNext(FakePartyServer.Create, FakePartyServer.NamingNoParty());
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the create finished");

            Failure<FlockNetworkException>(created);
            Assert.IsNull(multiplayer.Parties.Held);
        }

        // ---- the refresh ----

        [UnityTest]
        public IEnumerator TheRefreshRunsAtTheGamesSetting()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 0.2);
            Assert.AreEqual(TimeSpan.FromSeconds(0.2), multiplayer.Parties.RefreshInterval);
            System.Diagnostics.Stopwatch window = System.Diagnostics.Stopwatch.StartNew();
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");

            // Four reads however slow the frames: the 10 s a game gets by default would send its first after 7.5 s at the soonest.
            yield return FlockTestWait.Until(() => _server.Count(FakePartyServer.Mine) >= 4, "four refreshes at the game's 0.2 s");
            yield return RealSeconds(1.5f);
            int reads = _server.Count(FakePartyServer.Mine);
            // Each read comes no sooner than 0.15 s (its jitter) after the last, in however long the window took.
            Assert.LessOrEqual(reads, (int)(window.Elapsed.TotalSeconds / 0.15) + 1, "About one read every 0.2 s, jittered");
        }

        [UnityTest]
        public IEnumerator ARefreshSettingOfZero_SendsNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 0);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            Assert.IsFalse(created.IsFaulted, "Precondition: the party was made");
            Assert.AreSame(created.Result, multiplayer.Parties.Held);

            yield return RealSeconds(1f);
            Assert.AreEqual(0, _server.Count(FakePartyServer.Mine));
        }

        [UnityTest]
        public IEnumerator AKickedPlayersNextRefresh_EndsThePartyAsRemoved_AndTheRefreshStops()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 0.1);
            FakePartyServer.Party onServer = _server.MadeBy(B);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(onServer.InviteCode);
            yield return Done(joined, "the party was joined");
            FlockParty party = joined.Result;
            List<FlockPartyEndReason> ended = new List<FlockPartyEndReason>();
            party.Ended += ended.Add;

            _server.Removes(onServer, A);
            yield return FlockTestWait.Until(() => ended.Count == 1, "The next refresh ended the party");
            Assert.AreEqual(FlockPartyEndReason.Removed, ended[0]);
            Assert.IsNull(multiplayer.Parties.Held);

            int sent = _server.Count(FakePartyServer.Mine);
            yield return RealSeconds(0.5f);
            Assert.AreEqual(sent, _server.Count(FakePartyServer.Mine), "Nothing more is refreshed");
            Assert.AreEqual(1, ended.Count);
        }

        [UnityTest]
        public IEnumerator ARefreshThatFindsAnotherParty_EndsTheHeldOne_AndHoldsNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 0.1);
            FakePartyServer.Party first = _server.MadeBy(B);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(first.InviteCode);
            yield return Done(joined, "the party was joined");
            FlockParty party = joined.Result;

            // The player left and joined another party on another device.
            _server.Removes(first, A);
            _server.Joins(_server.MadeBy(C), A);
            yield return FlockTestWait.Until(() => party.HasEnded, "The refresh ended the held party");

            Assert.AreEqual(FlockPartyEndReason.Removed, party.EndReason);
            Assert.IsNull(multiplayer.Parties.Held, "Only a call the game makes takes up another party");
            int sent = _server.Count(FakePartyServer.Mine);
            yield return RealSeconds(0.5f);
            Assert.AreEqual(sent, _server.Count(FakePartyServer.Mine));
        }

        [UnityTest]
        public IEnumerator ARefreshStoppedByAFailure_WarnsOnce_AndGetMyPartyStartsItAgain()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 0.1);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            _server.AnswerNext(FakePartyServer.Mine, FakePartyServer.Refused(422, "request.validation_failed"));
            yield return FlockTestWait.Until(() => _h.Logger.Warnings.Any(line => line.Contains("no longer refreshed")), "The stop was reported");

            int sent = _server.Count(FakePartyServer.Mine);
            yield return RealSeconds(0.5f);
            Assert.AreEqual(sent, _server.Count(FakePartyServer.Mine), "A permanent failure stops the refresh");
            Assert.AreEqual(1, _h.Logger.Warnings.Count(line => line.Contains("no longer refreshed")));
            Assert.IsFalse(created.Result.HasEnded, "The player is still in the party");

            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return Done(mine, "the party was read");
            int afterAsking = _server.Count(FakePartyServer.Mine);
            yield return FlockTestWait.Until(() => _server.Count(FakePartyServer.Mine) > afterAsking + 1, "The refresh runs again");
        }

        [UnityTest]
        public IEnumerator LeavingStopsTheRefresh()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 0.1);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            yield return FlockTestWait.Until(() => _server.Count(FakePartyServer.Mine) >= 1, "The party was refreshed");

            Task leave = created.Result.LeaveAsync();
            yield return Done(leave, "the player left");
            int sent = _server.Count(FakePartyServer.Mine);
            yield return RealSeconds(0.5f);
            Assert.AreEqual(sent, _server.Count(FakePartyServer.Mine));
        }

        // ---- changes by others ----

        [UnityTest]
        public IEnumerator ChangesByOthers_RaiseTheirEvents_WithThePartyAlreadyUpdated()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 0.1);
            FakePartyServer.Party onServer = _server.MadeBy(B);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(onServer.InviteCode);
            yield return Done(joined, "the party was joined");
            FlockParty party = joined.Result;
            IReadOnlyList<FlockPartyMember> before = party.Members;
            List<string[]> membersSeen = new List<string[]>();
            List<bool> leaderSeen = new List<bool>();
            party.MembersChanged += () => membersSeen.Add(Ids(party));
            party.LeaderChanged += () => leaderSeen.Add(party.IsLeader);

            // B leaves: A is the only member left and leads.
            _server.Removes(onServer, B);
            yield return FlockTestWait.Until(() => leaderSeen.Count == 1, "LeaderChanged was raised");

            Assert.AreEqual(1, membersSeen.Count);
            CollectionAssert.AreEqual(new[] { A }, membersSeen[0], "MembersChanged saw the new members");
            CollectionAssert.AreEqual(new[] { true }, leaderSeen, "LeaderChanged saw the player lead");
            CollectionAssert.AreEqual(new[] { B, A }, before.Select(member => member.PlayerId).ToArray(), "A list handed out earlier keeps its members");
        }

        [UnityTest]
        public IEnumerator AHandlerThatThrows_IsLogged_AndTheOtherEventsStillRun()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 0.1);
            FakePartyServer.Party onServer = _server.MadeBy(B);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(onServer.InviteCode);
            yield return Done(joined, "the party was joined");
            FlockParty party = joined.Result;
            int leaderChanges = 0;
            party.MembersChanged += () => throw new InvalidOperationException("the game's handler broke");
            party.LeaderChanged += () => leaderChanges++;

            LogAssert.Expect(LogType.Error, new Regex("FlockParty.MembersChanged subscriber threw"));
            _server.Removes(onServer, B);
            yield return FlockTestWait.Until(() => leaderChanges == 1, "LeaderChanged still ran");
        }

        [UnityTest]
        public IEnumerator TryGetSetting_ReadsEachValueAsTheTypeAsked()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Dictionary<string, object> settings = new Dictionary<string, object>
            {
                { "mode", "duo" }, { "n", 7 }, { "ratio", 0.5 }, { "nested", new Dictionary<string, int> { { "x", 1 } } },
            };
            Task<FlockParty> created = multiplayer.CreatePartyAsync(settings: settings);
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;

            Assert.IsTrue(party.TryGetSetting("n", out int n));
            Assert.AreEqual(7, n);
            Assert.IsTrue(party.TryGetSetting("ratio", out double ratio));
            Assert.AreEqual(0.5, ratio);
            Assert.IsTrue(party.TryGetSetting("mode", out string mode));
            Assert.AreEqual("duo", mode);
            Assert.IsTrue(party.TryGetSetting("nested", out Dictionary<string, int> nested));
            Assert.AreEqual(1, nested["x"]);
            Assert.IsFalse(party.TryGetSetting("missing", out int _));
            Assert.IsFalse(party.TryGetSetting("mode", out int _), "A word is not a number");
        }

        // ---- changes by this game ----

        [UnityTest]
        public IEnumerator MakeLeaderAndUpdate_ReadThePartyAgain_AndOnlyWhatWasGivenIsSent()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync(4, new Dictionary<string, object> { { "mode", "duo" } });
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            _server.Joins(_server.PartyOf(A), B);

            Task update = party.UpdateAsync(settings: new Dictionary<string, object> { { "region", "eu" } });
            yield return Done(update, "the party was updated");
            JObject sent = JObject.Parse(_server.RequestsTo(FakePartyServer.Update)[0].JsonBody);
            Assert.IsNull(sent["max_size"], "A size not given is not sent");
            Assert.IsTrue(party.TryGetSetting("region", out string region) && region == "eu");
            Assert.IsFalse(party.TryGetSetting("mode", out string _), "New settings replace the old ones");
            CollectionAssert.AreEqual(new[] { A, B }, Ids(party), "The read after the change shows B");

            int leaderChanges = 0;
            party.LeaderChanged += () => leaderChanges++;
            Task handOver = party.MakeLeaderAsync(B);
            yield return Done(handOver, "leadership was handed over");
            Assert.AreEqual(1, leaderChanges);
            Assert.IsFalse(party.IsLeader);
            Assert.AreEqual(2, _server.Count(FakePartyServer.Mine), "One read after each change");

            Task refused = party.UpdateAsync(maxSize: 6);
            yield return Done(refused, "the update was refused");
            Assert.AreEqual(FlockErrorCode.PartyNotPartyLeader, Failure<FlockException>(refused).ErrorCode);
        }

        [UnityTest]
        public IEnumerator Disband_EndsThePartyAsDisbanded_AndLaterCallsAreRefusedWithoutARequest()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            List<FlockPartyEndReason> ended = new List<FlockPartyEndReason>();
            party.Ended += ended.Add;

            Task disband = party.DisbandAsync();
            yield return Done(disband, "the party was disbanded");
            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.Disbanded }, ended);
            Assert.IsNull(multiplayer.Parties.Held);

            int sent = _server.TotalRequests;
            Failure<FlockValidationException>(party.KickAsync(B));
            Failure<FlockValidationException>(party.LeaveAsync());
            Assert.AreEqual(sent, _server.TotalRequests);
        }

        [UnityTest]
        public IEnumerator Leaving_WhenTheServerSaysThePlayerIsAlreadyOut_StillEndsAsLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party onServer = _server.MadeBy(B);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(onServer.InviteCode);
            yield return Done(joined, "the party was joined");
            _server.Removes(onServer, A);

            Task leave = joined.Result.LeaveAsync();
            yield return Done(leave, "the leave finished");
            Assert.IsFalse(leave.IsFaulted, "Already out is what leaving asks for");
            Assert.AreEqual(FlockPartyEndReason.Left, joined.Result.EndReason);
        }

        [UnityTest]
        public IEnumerator ARefreshThatSeesThisGamesLeaveFirst_EndsThePartyAsLeft_Once()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 0.1);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            _server.Joins(_server.PartyOf(A), B);
            List<FlockPartyEndReason> ended = new List<FlockPartyEndReason>();
            party.Ended += ended.Add;

            FakePartyServer.Held leaveAnswer = _server.HoldNext(FakePartyServer.Leave);
            Task leave = party.LeaveAsync();
            yield return FlockTestWait.Until(() => leaveAnswer.Arrived, "The server has the leave; its answer is held");
            yield return FlockTestWait.Until(() => ended.Count == 1, "A refresh found the player out first");

            leaveAnswer.Release();
            yield return Done(leave, "the leave finished");
            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.Left }, ended, "The player left; nobody removed them, and Ended came once");
        }

        [UnityTest]
        public IEnumerator ALeaveOnItsWayForOneParty_LeavesAnotherPartysRemovalARemoval()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> first = multiplayer.CreatePartyAsync();
            yield return Done(first, "the first party was made");
            FakePartyServer.Held leaveAnswer = _server.HoldNext(FakePartyServer.Leave);
            Task leave = first.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => leaveAnswer.Arrived, "The first party's leave is on its way");
            FakePartyServer.Party theirs = _server.MadeBy(B);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(theirs.InviteCode);
            yield return Done(joined, "B's party was joined");
            Assert.IsFalse(joined.IsFaulted, "Precondition: joined");
            List<FlockPartyEndReason> ended = new List<FlockPartyEndReason>();
            joined.Result.Ended += ended.Add;

            // B removes A while the first party's leave is still on its way, and this game reads its party.
            _server.Removes(theirs, A);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return Done(mine, "the player's party was read");
            Assert.IsNull(mine.Result, "Precondition: in no party");
            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.Removed }, ended, "A removal from B's party is a removal, not the first party's leave");

            leaveAnswer.Release();
            yield return Done(leave, "the first party's leave finished");
            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.Removed }, ended, "And stays so");
            Assert.AreEqual(FlockPartyEndReason.Left, first.Result.EndReason, "The first was left");
        }

        [UnityTest]
        public IEnumerator ALeaveAnsweredForAnEarlierParty_KeepsTheNewerDisbandThisGames()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> first = multiplayer.CreatePartyAsync();
            yield return Done(first, "the first party was made");
            FakePartyServer.Held leaveAnswer = _server.HoldNext(FakePartyServer.Leave);
            Task leave = first.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => leaveAnswer.Arrived, "The first party's leave is on its way");
            Task<FlockParty> second = multiplayer.CreatePartyAsync();
            yield return Done(second, "the second party was made");
            Assert.AreEqual(FlockPartyEndReason.Left, first.Result.EndReason, "A party replaced while this game's leave of it is on its way was left, not removed");
            List<FlockPartyEndReason> ended = new List<FlockPartyEndReason>();
            second.Result.Ended += ended.Add;

            FakePartyServer.Held disbandAnswer = _server.HoldNext(FakePartyServer.Disband);
            Task disband = second.Result.DisbandAsync();
            yield return FlockTestWait.Until(() => disbandAnswer.Arrived, "The disband is on its way");
            leaveAnswer.Release();
            yield return Done(leave, "the first party's leave finished");

            // A read finds the second party gone before its disband answers.
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return Done(mine, "the player's party was read");
            Assert.IsNull(mine.Result, "Precondition: in no party");
            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.Disbanded }, ended, "The first leave's answer did not forget the disband: it is this game's");

            disbandAnswer.Release();
            yield return Done(disband, "the disband finished");
            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.Disbanded }, ended, "Ended once");
        }

        [UnityTest]
        public IEnumerator AChangeToAPartyThatIsGone_EndsItAsRemoved_AndSaysWhy()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            _server.Joins(_server.PartyOf(A), B);
            _server.Disbands(_server.PartyOf(A));

            Task kick = party.KickAsync(B);
            yield return Done(kick, "the kick was refused");
            Assert.AreEqual(FlockErrorCode.PartyNotFound, Failure<FlockException>(kick).ErrorCode);
            Assert.AreEqual(FlockPartyEndReason.Removed, party.EndReason);
        }

        [UnityTest]
        public IEnumerator ADisbandAnsweredPartyNotFound_EndsThePartyAsDisbanded()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            List<FlockPartyEndReason> ended = new List<FlockPartyEndReason>();
            party.Ended += ended.Add;

            _server.AnswerNext(FakePartyServer.Disband, FakePartyServer.Refused(404, "party.not_found"));
            Task disband = party.DisbandAsync();
            yield return Done(disband, "the disband was refused");
            Assert.AreEqual(FlockErrorCode.PartyNotFound, Failure<FlockException>(disband).ErrorCode, "The call says the party was gone");
            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.Disbanded }, ended, "Gone already is what disbanding asks for");
        }

        [UnityTest]
        public IEnumerator AChangeAnsweredPartyNotFound_WhileThisGamesLeaveIsOnItsWay_EndsThePartyAsLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            List<FlockPartyEndReason> ended = new List<FlockPartyEndReason>();
            party.Ended += ended.Add;
            FakePartyServer.Held leaveAnswer = _server.HoldNext(FakePartyServer.Leave);
            Task leave = party.LeaveAsync();
            yield return FlockTestWait.Until(() => leaveAnswer.Arrived, "The leave is on its way");

            // The party is gone by the time a change the game sent meanwhile reaches the server.
            _server.AnswerNext(FakePartyServer.Kick, FakePartyServer.Refused(404, "party.not_found"));
            Task kick = party.KickAsync(B);
            yield return Done(kick, "the kick was refused");
            Assert.AreEqual(FlockErrorCode.PartyNotFound, Failure<FlockException>(kick).ErrorCode, "Precondition: refused as gone");
            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.Left }, ended, "Gone because this game left it");

            leaveAnswer.Release();
            yield return Done(leave, "the leave finished");
            CollectionAssert.AreEqual(new[] { FlockPartyEndReason.Left }, ended, "Ended once");
        }

        [UnityTest]
        public IEnumerator EmptyInputs_AreRefusedWithoutARequest()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            int sent = _server.TotalRequests;

            Failure<FlockValidationException>(multiplayer.JoinPartyAsync(""));
            Failure<FlockValidationException>(party.KickAsync(""));
            Failure<FlockValidationException>(party.MakeLeaderAsync(null));
            Failure<FlockValidationException>(party.UpdateAsync());
            Assert.AreEqual(sent, _server.TotalRequests);
        }

        // ---- Flock going away ----

        [UnityTest]
        public IEnumerator FlockShuttingDown_EndsThePartyWithoutRaisingEnded()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A, refreshSeconds: 0.1);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            int ended = 0;
            party.Ended += _ => ended++;

            FlockClient.Shutdown();
            yield return RealSeconds(0.3f);
            Assert.IsTrue(party.HasEnded);
            Assert.AreEqual(0, ended);
        }

        [UnityTest]
        public IEnumerator AnAnswerLandingAfterTheReset_HoldsNothing()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            _server.MadeBy(A);
            FakePartyServer.Held answer = _server.HoldNext(FakePartyServer.Mine);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return FlockTestWait.Until(() => answer.Arrived, "The read is on its way");

            FlockClient client = _h.Client;
            MethodInfo reset = typeof(FlockClient).GetMethod("ResetStaticState", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(reset, "FlockClient's reset is where the test expects it");
            try
            {
                // The reset keeps the sign-in, as entering Play Mode does; only the owner's own stop can tell the answer is late.
                reset.Invoke(null, null);
                answer.Release();
                yield return Done(mine, "the read landed");

                Assert.IsTrue(mine.IsCanceled, "An answer for a Flock that has gone holds nothing");
                Assert.IsNull(multiplayer.Parties.Held);
            }
            finally
            {
                client.Commands?.UnsubscribeFlushTriggers();
                (client.Analytics as FlockAnalyticsProvider)?.StopForShutdown();
                FlockEvents.ClearAll();
            }
        }

        [UnityTest]
        public IEnumerator TheNoDomainReloadReset_EndsTheParty()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "the party was made");
            FlockParty party = created.Result;
            int ended = 0;
            party.Ended += _ => ended++;

            FlockClient client = _h.Client;
            MethodInfo reset = typeof(FlockClient).GetMethod("ResetStaticState", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(reset, "FlockClient's reset is where the test expects it");
            try
            {
                reset.Invoke(null, null);
                Assert.IsTrue(party.HasEnded, "The reset keeps the sign-in, so only the party's own end says it is over");
                Assert.AreEqual(0, ended);
            }
            finally
            {
                // The reset forgets the client without shutting it down, as entering Play Mode does; let go of what it left listening.
                client.Commands?.UnsubscribeFlushTriggers();
                (client.Analytics as FlockAnalyticsProvider)?.StopForShutdown();
                FlockEvents.ClearAll();
            }
        }

        // ---- a session for the party, and the leader's settings ----

        private FlockMultiplayerProvider SignedInWithSessions(string player, double refreshSeconds, out FakeMatchmakingServer server)
        {
            server = new FakeMatchmakingServer();
            _server = server.Parties;
            _h = FlockTestClient.Create(new FlockFakeTransport(), config => config.PartyRefreshInterval = TimeSpan.FromSeconds(refreshSeconds));
            FlockHttpClient.Configure(server);
            _h.LoginAs(player);
            return _h.Client.Multiplayer;
        }

        [UnityTest]
        public IEnumerator TheLeaderHosts_EveryMemberIsSeated_AndTheLeadersGameHearsIt()
        {
            FlockMultiplayerProvider multiplayer = SignedInWithSessions(A, 0, out FakeMatchmakingServer server);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "created");
            _server.Joins(_server.ActiveById(created.Result.Id), B);
            List<FlockMultiplayerSession> heard = new List<FlockMultiplayerSession>();
            created.Result.SessionHosted += heard.Add;

            Task<FlockMultiplayerSession> hosted = created.Result.HostSessionAsync(new FlockMultiplayerSessionSettings { Mode = "duel" });
            yield return Done(hosted, "hosted");
            CollectionAssert.AreEqual(new[] { A, B }, hosted.Result.Players.Select(player => player.PlayerId).ToArray());
            Assert.AreEqual("duel", hosted.Result.Mode);
            Assert.AreSame(hosted.Result, heard.Single());
            Assert.AreEqual(created.Result.Id, (string)JObject.Parse(server.Sessions.RequestsTo(FakeSessionServer.Host).Single().JsonBody)["party_id"]);
        }

        [UnityTest]
        public IEnumerator ASessionTheLeaderHosted_IsHeldAndHeardOnce_ByAMembersGame([Values("hosted", "by a match", "by another")] string made)
        {
            FlockMultiplayerProvider multiplayer = SignedInWithSessions(A, 0.1, out FakeMatchmakingServer server);
            FakePartyServer.Party party = _server.MadeBy(B);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(party.InviteCode);
            yield return Done(joined, "joined");
            List<FlockMultiplayerSession> heard = new List<FlockMultiplayerSession>();
            joined.Result.SessionHosted += heard.Add;

            FakeSessionServer.Session session = made == "by a match"
                ? server.Sessions.SeatedByMatch(new[] { B, A }, FakeSessionServer.GameBuild)
                : server.Sessions.HostedBy(made == "hosted" ? B : C);
            server.Sessions.Joins(session, A);
            int reads = server.Sessions.Count(FakeSessionServer.Current);
            yield return FlockTestWait.Until(() => server.Sessions.Count(FakeSessionServer.Current) >= reads + 3, "read with the party");

            Assert.AreEqual(made == "hosted" ? 1 : 0, heard.Count);
            if (made == "hosted")
                Assert.AreSame(heard[0], multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator ASessionLeft_IsNotBroughtBack_ByAReadingSentBefore()
        {
            FlockMultiplayerProvider multiplayer = SignedInWithSessions(A, 0.1, out FakeMatchmakingServer server);
            FakePartyServer.Party party = _server.MadeBy(B);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(party.InviteCode);
            yield return Done(joined, "joined");
            int heard = 0;
            joined.Result.SessionHosted += _ => heard++;
            FakeSessionServer.Session session = server.Sessions.HostedBy(B);
            server.Sessions.Joins(session, A);
            yield return FlockTestWait.Until(() => heard == 1, "heard");
            FakeSessionServer.Held late = server.Sessions.HoldNext(FakeSessionServer.Current);
            yield return FlockTestWait.Until(() => late.Arrived, "a reading is on its way");
            Task left = multiplayer.Sessions.Held.LeaveAsync();
            yield return Done(left, "left");
            late.Release();
            int reads = server.Sessions.Count(FakeSessionServer.Current);
            yield return FlockTestWait.Until(() => server.Sessions.Count(FakeSessionServer.Current) >= reads + 2, "read again");
            Assert.AreEqual(1, heard);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator TheLeadersChangeOfSizeOrSettings_IsHeard([Values("size", "settings", "nothing")] string changed)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party party = _server.MadeBy(B, settings: new JObject { ["map"] = "dunes" });
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(party.InviteCode);
            yield return Done(joined, "joined");
            int heard = 0;
            joined.Result.SettingsChanged += () => heard++;
            if (changed == "size")
                party.MaxSize = 6;
            if (changed == "settings")
                party.Settings = new JObject { ["map"] = "caves" };
            Task<FlockParty> read = multiplayer.GetMyPartyAsync();
            yield return Done(read, "read");
            Assert.AreEqual(changed == "nothing" ? 0 : 1, heard);
        }

        // ---- a party gone or made while a reading is on its way ----

        [UnityTest]
        public IEnumerator AReadingSentBeforeThePartyWasRefusedAsGone_DoesNotHoldItAgain()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "created");
            FakePartyServer.Held late = _server.HoldNext(FakePartyServer.Mine);
            Task<FlockParty> reading = multiplayer.GetMyPartyAsync();
            yield return FlockTestWait.Until(() => late.Arrived, "a reading is on its way");
            _server.Disbands(_server.ActiveById(created.Result.Id));

            Task refused = created.Result.UpdateAsync(maxSize: 3);
            yield return Done(refused, "refused");
            Assert.AreEqual(FlockErrorCode.PartyNotFound, Failure<FlockException>(refused).ErrorCode);
            late.Release();
            yield return Done(reading, "the late reading");
            Assert.IsNull(multiplayer.Parties.Held);
            Assert.IsNull(reading.Result, "Read again: in no party");
        }

        [UnityTest]
        public IEnumerator AReadingThatBringsANewPartyBeforeItsOwnAnswer_KeepsTheOneHeld()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Held slow = _server.HoldNext(FakePartyServer.Create);
            Task<FlockParty> creating = multiplayer.CreatePartyAsync();
            yield return FlockTestWait.Until(() => slow.Arrived, "made on the server");
            _server.Joins(_server.PartyOf(A), B);
            Task<FlockParty> read = multiplayer.GetMyPartyAsync();
            yield return Done(read, "read first");
            slow.Release();
            yield return Done(creating, "created");
            Assert.AreSame(read.Result, creating.Result);
            Assert.IsFalse(read.Result.HasEnded);
            CollectionAssert.AreEqual(new[] { A, B }, Ids(creating.Result), "Who joined meanwhile is kept");
        }

        [UnityTest]
        public IEnumerator ACreateCancelledOnItsWay_LeavesNoPartyInTheNextOnesWay()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Held slow = _server.HoldNext(FakePartyServer.Create);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockParty> creating = multiplayer.CreatePartyAsync(cancellationToken: giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "made on the server");
            giveUp.Cancel();
            yield return Done(creating, "ended at once");
            slow.Release();
            Task<FlockParty> next = multiplayer.CreatePartyAsync();
            yield return Done(next, "the next one");
            Assert.IsFalse(next.IsFaulted, next.Exception?.InnerException?.Message);
            Assert.IsTrue(creating.IsCanceled);
            Assert.AreEqual(next.Result.Id, _server.PartyOf(A).Id);
            Assert.AreSame(next.Result, multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator AJoinGivenUp_LeavesThatParty_ButNeverTheOneHeld([Values] bool alreadyIn)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party party = _server.MadeBy(B);
            if (alreadyIn)
                yield return Done(multiplayer.JoinPartyAsync(party.InviteCode), "joined before");
            FakePartyServer.Held slow = _server.HoldNext(FakePartyServer.Join);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockParty> joining = multiplayer.JoinPartyAsync(party.InviteCode, giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "seated on the server");
            giveUp.Cancel();
            yield return Done(joining, "ended at once");
            Assert.IsTrue(joining.IsCanceled);
            slow.Release();
            yield return RealSeconds(0.3f);
            Assert.AreEqual(alreadyIn, party.Members.Contains(A));
            Assert.AreEqual(alreadyIn, multiplayer.Parties.Held != null);
        }

        [UnityTest]
        public IEnumerator AJoinWhosePlayerWasRemovedBeforeItCouldBeRead_SaysThePartyIsNotTheirs()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party party = _server.MadeBy(B);
            FakePartyServer.Held slow = _server.HoldNext(FakePartyServer.Join);
            Task<FlockParty> joining = multiplayer.JoinPartyAsync(party.InviteCode);
            yield return FlockTestWait.Until(() => slow.Arrived, "joined on the server");
            _server.Removes(party, A);
            slow.Release();
            yield return Done(joining, "answered");
            FlockException told = Failure<FlockException>(joining);
            Assert.AreEqual(FlockErrorCode.PartyNotFound, told.ErrorCode);
            Assert.IsFalse(string.IsNullOrEmpty(told.Hint));
        }

        [UnityTest]
        public IEnumerator AJoinWhoseReadIsGivenUpOrFails_LeavesNoPartyInTheNextOnesWay([Values] bool givenUp)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party party = _server.MadeBy(B);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            FakePartyServer.Held slow = givenUp ? _server.HoldNext(FakePartyServer.Read) : null;
            if (!givenUp)
                _server.AnswerNext(FakePartyServer.Read, FakePartyServer.Refused(400, "no.such_code"));
            Task<FlockParty> joining = multiplayer.JoinPartyAsync(party.InviteCode, giveUp.Token);
            if (givenUp)
            {
                yield return FlockTestWait.Until(() => slow.Arrived, "joined, and being read");
                Assert.IsTrue(party.Members.Contains(A), "Control: the server has them in it");
                giveUp.Cancel();
            }
            yield return Done(joining, "ended");
            Assert.AreEqual(givenUp, joining.IsCanceled);
            Assert.AreEqual(!givenUp, joining.IsFaulted);
            Task<FlockParty> next = multiplayer.CreatePartyAsync();
            yield return Done(next, "the next one");
            Assert.IsFalse(next.IsFaulted, next.Exception?.ToString());
            Assert.IsFalse(party.Members.Contains(A));
        }

        [UnityTest]
        public IEnumerator MyParty_IsReadOnlyOnceAPartyGivenUpIsLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Held slow = _server.HoldNext(FakePartyServer.Create);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockParty> creating = multiplayer.CreatePartyAsync(cancellationToken: giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "made on the server");
            giveUp.Cancel();
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return RealSeconds(0.1f);
            slow.Release();
            yield return Done(mine, "read");
            Assert.IsNull(mine.Result);
            Assert.IsNull(multiplayer.Parties.Held);
            Assert.IsTrue(creating.IsCanceled);
        }

        [UnityTest]
        public IEnumerator APartyReadWhileTheOneGivenUpIsLeft_EndsAsLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Held slow = _server.HoldNext(FakePartyServer.Create);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockParty> creating = multiplayer.CreatePartyAsync(cancellationToken: giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "made on the server");
            FakePartyServer.Held reading = _server.HoldNext(FakePartyServer.Mine);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return FlockTestWait.Until(() => reading.Arrived, "read before it was given up");
            FakePartyServer.Held leaving = _server.HoldNext(FakePartyServer.Leave);
            giveUp.Cancel();
            yield return Done(creating, "given up");
            slow.Release();
            yield return FlockTestWait.Until(() => leaving.Arrived, "being left");
            reading.Release();
            yield return Done(mine, "read");
            Assert.IsNotNull(mine.Result, "Precondition: the reading brought the party");
            leaving.Release();
            yield return FlockTestWait.Until(() => mine.Result.HasEnded, "ended once it is left");
            Assert.AreEqual(FlockPartyEndReason.Left, mine.Result.EndReason);
            Assert.IsNull(multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator ThePartysSession_ReachesItsMembers_AfterTheHostOrTheLeaderChanged([Values("host", "leader")] string moved)
        {
            FlockMultiplayerProvider multiplayer = SignedInWithSessions(A, 0.1, out FakeMatchmakingServer server);
            FakePartyServer.Party party = _server.MadeBy(B);
            _server.Joins(party, C);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(party.InviteCode);
            yield return Done(joined, "joined");
            int heard = 0;
            joined.Result.SessionHosted += _ => heard++;
            if (moved == "leader")
                _server.Leads(party, A);
            FakeSessionServer.Session session = server.Sessions.HostedBy(moved == "host" ? C : B);
            server.Sessions.Joins(session, A);
            yield return FlockTestWait.Until(() => heard > 0, "heard");
            int reads = _server.Count(FakePartyServer.Mine);
            yield return FlockTestWait.Until(() => _server.Count(FakePartyServer.Mine) >= reads + 2, "refreshed again");
            Assert.AreEqual(1, heard);
            Assert.AreEqual(session.Id, multiplayer.Sessions.Held.Id);
        }

        private static readonly FlockHttpResponse LostAnswer = new FlockHttpResponse { Result = FlockHttpResult.Timeout, Body = "The request timed out" };

        [UnityTest]
        public IEnumerator APartyJoinGivenUp_LeavesTheSeatAnotherJoinOnItsWayWon()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party party = _server.MadeBy(B);
            FakePartyServer.Held first = _server.HoldNext(FakePartyServer.Join);
            FakePartyServer.Held second = _server.HoldNext(FakePartyServer.Join);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockParty> givenUp = multiplayer.JoinPartyAsync(party.InviteCode, giveUp.Token);
            Task<FlockParty> kept = multiplayer.JoinPartyAsync(party.InviteCode);
            yield return FlockTestWait.Until(() => first.Arrived && second.Arrived, "both on their way");
            giveUp.Cancel();
            yield return Done(givenUp, "given up");
            first.Release();
            yield return RealSeconds(0.2f);
            second.Release();
            yield return Done(kept, "joined");
            yield return RealSeconds(0.2f);
            Assert.IsFalse(kept.IsFaulted, kept.Exception?.ToString());
            Assert.IsTrue(party.Members.Contains(A), "The player keeps the seat the other join asked for");
            Assert.AreSame(kept.Result, multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator APartyCallGivenUpWhoseAnswerIsLost_IsUndoneAllTheSame([Values] bool creates)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party party = _server.MadeBy(B);
            FakePartyServer.Held slow = _server.HoldNext(creates ? FakePartyServer.Create : FakePartyServer.Join);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task asked = creates ? multiplayer.CreatePartyAsync(cancellationToken: giveUp.Token) : multiplayer.JoinPartyAsync(party.InviteCode, giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "done on the server");
            Assert.IsNotNull(_server.PartyOf(A), "Control: the server has the player in it");
            giveUp.Cancel();
            yield return Done(asked, "given up");
            slow.ReleaseWith(LostAnswer);
            yield return FlockTestWait.Until(() => _server.PartyOf(A) == null, "left");
            Assert.IsNull(multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator ALostPartyAnswer_LeavesAPartyThatCallCouldNotHaveBrought([Values] bool creates)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party inIt = _server.MadeBy(B);
            _server.Joins(inIt, A);
            string route = creates ? FakePartyServer.Create : FakePartyServer.Join;
            _server.AnswerNext(route, LostAnswer);
            FakePartyServer.Held slow = _server.HoldNext(route);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task asked = creates ? multiplayer.CreatePartyAsync(cancellationToken: giveUp.Token) : multiplayer.JoinPartyAsync("OTHER1", giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "sent, and never reached the server");
            giveUp.Cancel();
            yield return Done(asked, "given up");
            slow.Release();
            yield return FlockTestWait.Until(() => _server.Count(FakePartyServer.Mine) > 0, "the server is asked which party the player is in");
            yield return RealSeconds(0.2f);
            Assert.IsTrue(inIt.Members.Contains(A));
        }

        [UnityTest]
        public IEnumerator APartyJoinGivenUp_LeftAfterThePlayerChanged_LeavesTheNextPlayersParty()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party party = _server.MadeBy(C);
            _server.Joins(party, B);
            FakePartyServer.Held slow = _server.HoldNext(FakePartyServer.Join);
            FakePartyServer.Held leaving = _server.HoldNext(FakePartyServer.Leave);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task asked = multiplayer.JoinPartyAsync(party.InviteCode, giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "in it on the server");
            giveUp.Cancel();
            yield return Done(asked, "given up");
            slow.Release();
            yield return FlockTestWait.Until(() => leaving.Arrived, "being left");
            _h.LoginAs(B);
            Task<FlockParty> next = multiplayer.GetMyPartyAsync();
            yield return RealSeconds(0.2f);
            Assert.IsTrue(next.IsCompleted, "The next player does not wait for the last one's");
            Assert.AreSame(next.Result, multiplayer.Parties.Held, "Precondition: held");
            leaving.Release();
            yield return RealSeconds(0.2f);
            Assert.IsFalse(next.Result.HasEnded);
            Assert.AreSame(next.Result, multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator APartyHandlerThatSignsOut_HearsNoMoreOfThatReading([Values] bool signsOut)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party party = _server.MadeBy(B);
            _server.Joins(party, C);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(party.InviteCode);
            yield return Done(joined, "joined");
            List<string> heard = new List<string>();
            joined.Result.MembersChanged += () =>
            {
                heard.Add("members");
                if (signsOut)
                    _h.Client.Authentication.Logout();
            };
            joined.Result.LeaderChanged += () => heard.Add("leader");
            _server.Joins(party, D);
            _server.Leads(party, C);
            yield return Done(multiplayer.GetMyPartyAsync(), "read");
            CollectionAssert.AreEqual(signsOut ? new[] { "members" } : new[] { "members", "leader" }, heard);
        }

        [UnityTest]
        public IEnumerator APartyJoinedAgainWhileALeaveIsUnderWay_StaysJoined([Values("the read works", "the read fails", "the leave was refused")] string way)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party party = _server.MadeBy(B);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(party.InviteCode);
            yield return Done(joined, "joined");
            FakePartyServer.Held leaving = _server.HoldNext(FakePartyServer.Leave);
            Task left = joined.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => leaving.Arrived && !party.Members.Contains(A), "left on the server");
            Task<FlockParty> again = multiplayer.JoinPartyAsync(party.InviteCode);
            yield return Done(again, "joined again, without waiting for the leave");
            if (way == "the read fails")
                _server.AnswerNext(FakePartyServer.Mine, FakePartyServer.Refused(400, "no.such_code"));
            if (way == "the leave was refused")
                leaving.ReleaseWith(FakePartyServer.Refused(404, "party.not_a_member"));
            else
                leaving.Release();
            yield return Done(left, "the leave answered");
            Assert.IsFalse(left.IsFaulted, left.Exception?.ToString());
            Assert.IsTrue(party.Members.Contains(A), "Control: in it on the server");
            Assert.IsNotNull(multiplayer.Parties.Held);
            Assert.AreSame(again.Result, multiplayer.Parties.Held);
            Assert.IsFalse(again.Result.HasEnded);
        }

        [UnityTest]
        public IEnumerator APartyJoinedAgainBeforeTheServerHandledTheLeave_EndsAsLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party party = _server.MadeBy(B);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(party.InviteCode);
            yield return Done(joined, "joined");
            FakePartyServer.Held leaving = _server.HoldNext(FakePartyServer.Leave);
            Task left = joined.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => leaving.Arrived, "on its way");
            yield return Done(multiplayer.JoinPartyAsync(party.InviteCode), "joined again");
            _server.Removes(party, A);
            leaving.Release();
            yield return Done(left, "the leave answered");
            Assert.AreEqual(FlockPartyEndReason.Left, joined.Result.EndReason);
            Assert.IsNull(multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator ALeadersHostGivenUp_IsEnded_AfterTheRefreshBroughtIt()
        {
            FlockMultiplayerProvider multiplayer = SignedInWithSessions(A, 0.1, out FakeMatchmakingServer server);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "created");
            FakeSessionServer.Held slow = server.Sessions.HoldNext(FakeSessionServer.Host);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task asked = created.Result.HostSessionAsync(cancellationToken: giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived && multiplayer.Sessions.Held != null, "hosted on the server, and brought by the refresh");
            giveUp.Cancel();
            yield return Done(asked, "given up");
            slow.Release();
            yield return FlockTestWait.Until(() => server.Sessions.SeatOf(A) == null, "over on the server");
            yield return RealSeconds(0.3f);
            Assert.IsNull(multiplayer.Sessions.Held);
        }

        [UnityTest]
        public IEnumerator SessionHosted_IsNotRaisedForAnotherSessionJoinedMeanwhile()
        {
            FlockMultiplayerProvider multiplayer = SignedInWithSessions(A, 0, out FakeMatchmakingServer server);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "created");
            List<FlockMultiplayerSession> heard = new List<FlockMultiplayerSession>();
            created.Result.SessionHosted += heard.Add;
            FakeSessionServer.Session others = server.Sessions.HostedBy(C);
            FakeSessionServer.Held slow = server.Sessions.HoldNext(FakeSessionServer.Host);
            Task<FlockMultiplayerSession> hosting = created.Result.HostSessionAsync();
            yield return FlockTestWait.Until(() => slow.Arrived, "hosted on the server");
            yield return Done(multiplayer.JoinSessionAsync(others.Code), "joined another");
            slow.Release();
            yield return Done(hosting, "answered");
            Assert.AreEqual(others.Id, hosting.Result.Id, "Precondition: answered with where the player is");
            Assert.IsEmpty(heard);
        }

        [UnityTest]
        public IEnumerator APartyJoinedAgainAndGivenUp_WhileALeaveIsUnderWay_IsLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Party party = _server.MadeBy(B);
            Task<FlockParty> joined = multiplayer.JoinPartyAsync(party.InviteCode);
            yield return Done(joined, "joined");
            FakePartyServer.Held leaving = _server.HoldNext(FakePartyServer.Leave);
            Task left = joined.Result.LeaveAsync();
            yield return FlockTestWait.Until(() => leaving.Arrived, "left on the server");
            FakePartyServer.Held slow = _server.HoldNext(FakePartyServer.Join);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task again = multiplayer.JoinPartyAsync(party.InviteCode, giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived && party.Members.Contains(A), "back in it on the server");
            giveUp.Cancel();
            yield return Done(again, "given up");
            slow.Release();
            yield return RealSeconds(0.2f);
            leaving.Release();
            yield return Done(left, "the leave answered");
            yield return FlockTestWait.Until(() => !party.Members.Contains(A), "left for good");
            Assert.IsNull(multiplayer.Parties.Held);
        }

        [UnityTest]
        public IEnumerator APartyGivenUp_FoundLeftAlready_EndsAsLeft()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            FakePartyServer.Held slow = _server.HoldNext(FakePartyServer.Create);
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task<FlockParty> creating = multiplayer.CreatePartyAsync(cancellationToken: giveUp.Token);
            yield return FlockTestWait.Until(() => slow.Arrived, "made on the server");
            FakePartyServer.Held reading = _server.HoldNext(FakePartyServer.Mine);
            Task<FlockParty> mine = multiplayer.GetMyPartyAsync();
            yield return FlockTestWait.Until(() => reading.Arrived, "read before it was given up");
            FakePartyServer.Held leaving = _server.HoldNext(FakePartyServer.Leave);
            giveUp.Cancel();
            yield return Done(creating, "given up");
            slow.Release();
            yield return FlockTestWait.Until(() => leaving.Arrived, "being left");
            reading.Release();
            yield return Done(mine, "read");
            leaving.ReleaseWith(FakePartyServer.Refused(404, "party.not_a_member"));
            yield return FlockTestWait.Until(() => mine.Result.HasEnded, "ended");
            Assert.AreEqual(FlockPartyEndReason.Left, mine.Result.EndReason);
        }

        // Two on their way together can reach the server in either order, which would keep the older one.
        [UnityTest]
        public IEnumerator Updates_AreSentOneAtATime_InTheOrderTheyWereMade([Values] bool theFirstFails)
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> created = multiplayer.CreatePartyAsync();
            yield return Done(created, "created");
            if (theFirstFails)
                _server.AnswerNext(FakePartyServer.Update, FakePartyServer.Refused(400, "no.such_code"));
            FakePartyServer.Held slow = _server.HoldNext(FakePartyServer.Update);
            Dictionary<string, object> settings = new Dictionary<string, object> { ["name"] = "first" };
            Task first = created.Result.UpdateAsync(settings: settings);
            settings["name"] = "second";
            System.Threading.CancellationTokenSource giveUp = new System.Threading.CancellationTokenSource();
            Task second = created.Result.UpdateAsync(settings: settings, cancellationToken: giveUp.Token);
            settings["name"] = "third";
            Task third = created.Result.UpdateAsync(settings: settings);
            settings["name"] = "changed after the calls";
            giveUp.Cancel();
            yield return RealSeconds(0.3f);
            Assert.AreEqual(1, _server.RequestsTo(FakePartyServer.Update).Count(), "The next waits for the first one's answer");
            slow.Release();
            yield return Done(third, "the last");
            yield return Done(first, "the first");
            Assert.AreEqual(theFirstFails, first.IsFaulted);
            Assert.IsTrue(second.IsCanceled);
            Assert.IsFalse(third.IsFaulted, third.Exception?.ToString());
            string[] sent = _server.RequestsTo(FakePartyServer.Update).Select(request => (string)JObject.Parse(request.JsonBody)["settings"]["name"]).ToArray();
            CollectionAssert.AreEqual(new[] { "first", "third" }, sent, "One given up while it waited is never sent");
        }

        [UnityTest]
        public IEnumerator ASlowUpdateOfAnOldParty_HoldsUpNoneOfANewOne()
        {
            FlockMultiplayerProvider multiplayer = SignedInAs(A);
            Task<FlockParty> old = multiplayer.CreatePartyAsync();
            yield return Done(old, "created");
            FakePartyServer.Held slow = _server.HoldNext(FakePartyServer.Update);
            Task late = old.Result.UpdateAsync(maxSize: 3);
            yield return FlockTestWait.Until(() => slow.Arrived, "on its way");
            yield return Done(old.Result.DisbandAsync(), "disbanded");
            Task<FlockParty> next = multiplayer.CreatePartyAsync();
            yield return Done(next, "created again");
            Task update = next.Result.UpdateAsync(maxSize: 3);
            yield return RealSeconds(0.3f);
            Assert.IsTrue(update.IsCompleted, "Not held up");
            Assert.IsFalse(update.IsFaulted, update.Exception?.ToString());
            slow.Release();
            yield return Done(late, "the old one's answer");
        }
    }
}
