using System;
using System.Collections;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Flock;
using Flock.Http;
using Flock.Tests.Support;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Protokite.Playtest.Tests
{
    public class ProtokitePlaytestSessionTests
    {
        private const string ConfigRoute = "/game/sdk/playtest-config";
        private const string EndRoute = "/end";
        private const string StartRoute = "/game/sdk/playtest-session";
        private const string FlockSessionRoute = "/analytics/sessions";
        private const string ServerSessionId = "01K5SRVSESSION000000000001";

        private const string Config =
            "{\"result\":{\"session_started_event\":\"session_started\",\"test_id\":\"t\",\"flock_game_version_id\":\"test-gvid\",\"features\":{},\"form\":null}}";

        private const string ConfigWithVideo =
            "{\"result\":{\"session_started_event\":\"session_started\",\"test_id\":\"t\",\"flock_game_version_id\":\"test-gvid\",\"features\":{\"video_recording\":true},\"form\":null}}";

        private static string StartAnswer(string sessionId) => "{\"result\":{\"session_id\":\"" + sessionId + "\"}}";

        private ProtokitePlaytestSettingsForTests _settings;
        private string _folder;
        private static string _realDeviceIdStamp;

        [OneTimeSetUp]
        public void RecordTheRealDeviceIdFile() => _realDeviceIdStamp = Stamp(ProtokitePlaytestDeviceIdFile.DefaultPath);

        [OneTimeTearDown]
        public void TheRealDeviceIdFileIsUntouched()
            => Assert.AreEqual(_realDeviceIdStamp, Stamp(ProtokitePlaytestDeviceIdFile.DefaultPath), "A test read or wrote the game's own device id file");

        [SetUp]
        public void SetUp()
        {
            ProtokitePlaytest.ResetForNewLaunch();
            Assert.IsFalse(FlockClient.IsInitialized, "Precondition: no Flock client left running by another test");
            _settings = new ProtokitePlaytestSettingsForTests();
            _folder = Path.Combine(Path.GetTempPath(), "protokite_session_" + Guid.NewGuid().ToString("N"));
            ProtokitePlaytest.DeviceIdFilePathForTesting = Path.Combine(_folder, "device_id.txt");
        }

        [TearDown]
        public void TearDown()
        {
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
            // Waited for before the reset, which forgets the pass after 5 s; judged once everything else is put back.
            bool passEnded = ProtokitePlaytest.WaitForEarlierRecordingsForTesting(TimeSpan.FromSeconds(30));
            ProtokitePlaytest.ResetForNewLaunch();
            ProtokitePlaytest.DeviceIdFilePathForTesting = null;
            ProtokitePlaytest.RecordingsFolderForTesting = null;
            ProtokitePlaytest.VideoEncoderForTesting = null;
            ProtokitePlaytest.VideoFrameSourceForTesting = null;
            ProtokitePlaytest.ClockForTesting = null;
            _settings.Dispose();
            FlockHttpClient.Configure(TimeSpan.FromSeconds(30));
            Assert.IsTrue(passEnded, "The finishing pass ended before its folder is deleted");
            // A file a recording's thread still holds must not fail the test for the folder.
            try
            {
                if (Directory.Exists(_folder))
                    Directory.Delete(_folder, true);
            }
            catch (IOException)
            {
            }
        }

        // Tests renew one player's same refresh token, and a new client waits for an earlier client's renewal of it, so each answer lands in its own test.
        [UnityTearDown]
        public IEnumerator EveryRefreshIsAnsweredBeforeTheNextTest()
        {
            yield return FlockTestClient.UntilEveryRefreshIsAnswered();
        }

        private static string Stamp(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks + ":" + File.ReadAllText(path) : "none";

        private static FlockFakeTransport Transport(FlockHttpResponse start, string config = Config)
            => new FlockFakeTransport()
                .On(EndRoute, FlockFakeTransport.Status(204, ""))
                .On(StartRoute, start)
                .On(ConfigRoute, FlockFakeTransport.Ok(config))
                .On(FlockSessionRoute, FlockFakeTransport.Ok("{\"session_id\":\"" + ServerSessionId + "\"}"));

        // A Flock session that reached the server, the way a game's sign-in makes one; then the playtest follows.
        private static void StartAFlockSession(FlockTestClient flock)
        {
            flock.Client.Analytics.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
            flock.Run(() => flock.Client.Analytics.StartSessionAsync());
            ProtokitePlaytest.Refresh();
        }

        // The start goes out on a background thread and is settled on the main one, so a test waits frames for it.
        private static IEnumerator TheStartSettles()
        {
            float until = Time.realtimeSinceStartup + 5f;
            while (ProtokitePlaytest.SessionState == ProtokitePlaytestSessionState.Starting && Time.realtimeSinceStartup < until)
                yield return null;
            Assert.AreNotEqual(ProtokitePlaytestSessionState.Starting, ProtokitePlaytest.SessionState, "The start settled within 5 s");
        }

        private static JObject StartBody(FlockFakeTransport transport) => JObject.Parse(transport.LastTo(StartRoute).JsonBody);

        // Starting

        [UnityTest]
        public IEnumerator NothingStartsUntilAFlockSessionReachesTheServer()
        {
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                LogAssert.Expect(LogType.Log, new Regex("starts once a Flock session reaches the server.*Analytics Auto Start Session"));
                ProtokitePlaytest.Refresh();
                ProtokitePlaytest.Refresh();
                Assert.AreEqual(ProtokitePlaytestStatus.Ready, ProtokitePlaytest.Status, "Precondition: the config loaded");
                Assert.IsNull(flock.Client.ServerSessionId);
                Assert.AreEqual(0, flock.Transport.CountTo(StartRoute));

                StartAFlockSession(flock);
                yield return TheStartSettles();
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId);
            }
        }

        [UnityTest]
        public IEnumerator AFlockSessionThatOnlyRunsLocallyStartsNothing()
        {
            FlockFakeTransport transport = new FlockFakeTransport()
                .On(StartRoute, FlockFakeTransport.Ok(StartAnswer("pk-1")))
                .On(ConfigRoute, FlockFakeTransport.Ok(Config))
                .On(FlockSessionRoute, FlockFakeTransport.Offline());
            using (FlockTestClient flock = FlockTestClient.Create(transport))
            {
                StartAFlockSession(flock);
                Assert.IsNotNull(flock.Client.CurrentSessionId, "Precondition: a Flock session runs, with only its local id");
                for (int frame = 0; frame < 5; frame++)
                {
                    ProtokitePlaytest.Refresh();
                    yield return null;
                }
                Assert.AreEqual(0, transport.CountTo(StartRoute), "Protokite needs the server's id, so nothing starts on the local one");
            }
        }

        [UnityTest]
        public IEnumerator TheStartNamesTheServersFlockSessionAndCarriesTheDeviceIdAndBuildFacts()
        {
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                flock.LoginAs("player-1");
                StartAFlockSession(flock);
                yield return TheStartSettles();

                FlockHttpRequest sent = flock.Transport.LastTo(StartRoute);
                Assert.AreEqual("http://protokite.test/game/sdk/playtest-session", sent.Url);
                Assert.AreEqual("POST", sent.Method);
                Assert.AreEqual("test-key", sent.Headers["X-Flock-API-Key"]);
                Assert.AreEqual("test-gvid", sent.Headers["X-Game-Version-ID"]);
                Assert.IsFalse(sent.Headers.ContainsKey("Authorization"), "Protokite never sees the player's sign-in");

                JObject body = StartBody(flock.Transport);
                Assert.AreEqual(ServerSessionId, (string)body["flock_session_id"], "The server's id, never the local one");
                Assert.AreEqual(File.ReadAllText(ProtokitePlaytest.DeviceIdFilePathForTesting), (string)body["device_id"]);
                Assert.IsNull(body["steam_id"]);
                Assert.IsNull(body["player_name"], "Left out, not sent empty");
                JObject facts = (JObject)body["extra_debug"];
                Assert.AreEqual(Application.unityVersion, (string)facts["engine_version"]);
                Assert.AreEqual("Editor", (string)facts["build_configuration"]);
                Assert.AreEqual(ProtokitePlaytestVersion.Current, (string)facts["sdk_version"]);
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId);
            }
        }

        // The player's token

        private const string PlayerTokenHeader = "X-Flock-Player-Token";
        private const string RefreshRoute = "player/token/refresh";

        [UnityTest]
        public IEnumerator TheStartCarriesTheSignedInPlayersRawTokenAndTheEndDoesNot()
        {
            string token = FlockTestClient.MakeJwt("player-1", 3600);
            FlockFakeTransport transport = Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")));
            using (FlockTestClient flock = FlockTestClient.Create(transport))
            {
                flock.LoginWithToken(token, "refresh-1");
                StartAFlockSession(flock);
                yield return TheStartSettles();

                FlockHttpRequest sent = transport.LastTo(StartRoute);
                Assert.AreEqual(token, sent.Headers[PlayerTokenHeader], "The raw access token, with no Bearer prefix");
                Assert.IsFalse(sent.Headers.ContainsKey("Authorization"));
                Assert.IsNull(StartBody(transport)["flock_player_id"], "The body is unchanged");
                Assert.IsFalse(transport.LastTo(ConfigRoute).Headers.ContainsKey(PlayerTokenHeader), "Only the start carries it");
            }
            FlockHttpClient.Configure(transport);
            LogAssert.Expect(LogType.Log, new Regex("Protokite session pk-1 ended"));
            ProtokitePlaytest.HandleGameQuitting();
            Assert.IsFalse(transport.LastTo(EndRoute).Headers.ContainsKey(PlayerTokenHeader), "The end, sent after the sign-in may be gone, never carries it");
        }

        [UnityTest]
        public IEnumerator WithNoPlayerSignedInTheStartLeavesTheTokenOut()
        {
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                StartAFlockSession(flock);
                yield return TheStartSettles();

                Assert.IsFalse(flock.Transport.LastTo(StartRoute).Headers.ContainsKey(PlayerTokenHeader));
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId, "The session still starts, unlinked");
            }
        }

        private static string RenewedAnswer(string token) => "{\"player_id\":\"player-1\",\"access_token\":\"" + token + "\",\"refresh_token\":\"refresh-2\"}";

        [UnityTest]
        public IEnumerator AnExpiredSignInIsRenewedAndTheStartWaitsForTheNewToken()
        {
            string renewed = FlockTestClient.MakeJwt("player-1", 3600, "renewed");
            FlockFakeTransport transport = Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))
                .On(RefreshRoute, FlockFakeTransport.Ok(RenewedAnswer(renewed)));
            using (FlockTestClient flock = FlockTestClient.Create(transport))
            {
                flock.LoginWithToken(FlockTestClient.MakeJwt("player-1", -60), "refresh-1");
                transport.GateNext(RefreshRoute);
                StartAFlockSession(flock);
                for (int frame = 0; frame < 5; frame++)
                {
                    ProtokitePlaytest.Refresh();
                    yield return null;
                }
                Assert.AreEqual(0, transport.CountTo(StartRoute), "Nothing starts while the renewal is on its way");

                transport.ReleaseGate();
                float until = Time.realtimeSinceStartup + 5f;
                while (transport.CountTo(StartRoute) == 0 && Time.realtimeSinceStartup < until)
                {
                    ProtokitePlaytest.Refresh();
                    yield return null;
                }
                yield return TheStartSettles();

                Assert.AreEqual(1, transport.CountTo(RefreshRoute), "Renewed once");
                Assert.AreEqual(renewed, transport.LastTo(StartRoute).Headers[PlayerTokenHeader]);
            }
        }

        [UnityTest]
        public IEnumerator ASignInAboutToRunOutIsRenewedFirst()
        {
            string renewed = FlockTestClient.MakeJwt("player-1", 3600, "renewed");
            FlockFakeTransport transport = Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))
                .On(RefreshRoute, FlockFakeTransport.Ok(RenewedAnswer(renewed)));
            using (FlockTestClient flock = FlockTestClient.Create(transport))
            {
                flock.LoginWithToken(FlockTestClient.MakeJwt("player-1", 20), "refresh-1");
                StartAFlockSession(flock);
                yield return TheStartSettles();

                Assert.AreEqual(renewed, transport.LastTo(StartRoute).Headers[PlayerTokenHeader], "20 s left is too close to send");
            }
        }

        [UnityTest]
        public IEnumerator ARenewalFlockRefusesStillStartsTheSessionUnlinked()
        {
            FlockFakeTransport transport = Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))
                .On(RefreshRoute, FlockFakeTransport.Status(401, "{\"detail\":\"Invalid refresh token\"}"));
            using (FlockTestClient flock = FlockTestClient.Create(transport))
            {
                flock.LoginWithToken(FlockTestClient.MakeJwt("player-1", -60), "refresh-1");
                transport.GateNext(RefreshRoute);
                StartAFlockSession(flock);
                yield return null;
                // Answered a frame later, as over a real network, so the start is ready again after the sign-out.
                transport.ReleaseGate();
                float until = Time.realtimeSinceStartup + 5f;
                while (transport.CountTo(StartRoute) == 0 && Time.realtimeSinceStartup < until)
                {
                    ProtokitePlaytest.Refresh();
                    yield return null;
                }
                yield return TheStartSettles();

                Assert.IsFalse(flock.Client.IsAuthenticated, "Precondition: the refusal signed the player out, ending the Flock session");
                FlockHttpRequest sent = transport.LastTo(StartRoute);
                Assert.IsNotNull(sent, "The start still went out");
                Assert.IsFalse(sent.Headers.ContainsKey(PlayerTokenHeader));
                Assert.AreEqual(ServerSessionId, (string)StartBody(transport)["flock_session_id"], "Named after the Flock session it was ready under");
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId);
            }
        }

        [UnityTest]
        public IEnumerator ASignInThatCannotBeRenewedStartsTheSessionWithoutTheExpiredToken()
        {
            FlockFakeTransport transport = Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))
                .On(RefreshRoute, FlockFakeTransport.Offline());
            using (FlockTestClient flock = FlockTestClient.Create(transport))
            {
                flock.LoginWithToken(FlockTestClient.MakeJwt("player-1", -60), "refresh-1");
                StartAFlockSession(flock);
                yield return TheStartSettles();

                Assert.AreEqual(1, transport.CountTo(RefreshRoute), "Tried once, then the start goes ahead");
                Assert.IsFalse(transport.LastTo(StartRoute).Headers.ContainsKey(PlayerTokenHeader), "An expired token is never sent");
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId);
            }
        }

        // Protokite links the Flock session the start names to the player whose token it carries, so once the player has changed
        // since the start was ready, it carries none, and the renewal sent for the earlier player holds nothing up.
        [UnityTest]
        public IEnumerator AfterASignOutAndAnotherPlayersSignInTheStartCarriesNoToken()
            => TheStartAfterAPlayerSwitch(flock =>
            {
                flock.Client.Authentication.Logout();
                flock.LoginAs("player-2");
            });

        [UnityTest]
        public IEnumerator AfterAnotherPlayerSignsInOverTheFirstTheStartCarriesNoToken()
            => TheStartAfterAPlayerSwitch(flock => flock.LoginAs("player-2"));

        // Player 1's Flock session reached the server, then player 2 signed in over it before the playtest was ready: the session
        // the start names is still player 1's, so player 2's token does not go with it.
        [UnityTest]
        public IEnumerator AStartReadyAfterAnotherPlayerSignedInOverTheFlockSessionCarriesNoToken()
        {
            FlockFakeTransport transport = Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")));
            using (FlockTestClient flock = FlockTestClient.Create(transport))
            {
                flock.LoginAs("player-1");
                flock.Client.Analytics.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
                flock.Run(() => flock.Client.Analytics.StartSessionAsync());
                flock.LoginAs("player-2");
                Assert.AreEqual(ServerSessionId, flock.Client.ServerSessionId, "Precondition: player 1's Flock session is still the one on the server");

                float until = Time.realtimeSinceStartup + 5f;
                while (transport.CountTo(StartRoute) == 0 && Time.realtimeSinceStartup < until)
                {
                    ProtokitePlaytest.Refresh();
                    yield return null;
                }
                yield return TheStartSettles();

                Assert.IsFalse(transport.LastTo(StartRoute).Headers.ContainsKey(PlayerTokenHeader), "Player 2's token never goes with player 1's Flock session");
                Assert.AreEqual(ServerSessionId, (string)StartBody(transport)["flock_session_id"]);
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId, "The session still starts, unlinked");
            }
        }

        private static IEnumerator TheStartAfterAPlayerSwitch(Action<FlockTestClient> switchPlayer)
        {
            FlockFakeTransport transport = Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))
                .On(RefreshRoute, FlockFakeTransport.Ok(RenewedAnswer(FlockTestClient.MakeJwt("player-1", 3600, "renewed"))));
            using (FlockTestClient flock = FlockTestClient.Create(transport))
            {
                flock.LoginWithToken(FlockTestClient.MakeJwt("player-1", -60), "refresh-1");
                transport.GateNext(RefreshRoute);
                StartAFlockSession(flock);
                float until = Time.realtimeSinceStartup + 5f;
                while (transport.CountTo(RefreshRoute) == 0 && Time.realtimeSinceStartup < until)
                {
                    ProtokitePlaytest.Refresh();
                    yield return null;
                }
                Assert.AreEqual(0, transport.CountTo(StartRoute), "Precondition: the start waits for player 1's renewal");

                switchPlayer(flock);
                until = Time.realtimeSinceStartup + 5f;
                while (transport.CountTo(StartRoute) == 0 && Time.realtimeSinceStartup < until)
                {
                    ProtokitePlaytest.Refresh();
                    yield return null;
                }
                Assert.AreEqual(1, transport.CountTo(StartRoute), "The start went while player 1's renewal was still on its way");
                transport.ReleaseGate();
                yield return TheStartSettles();

                Assert.IsFalse(transport.LastTo(StartRoute).Headers.ContainsKey(PlayerTokenHeader), "Player 2's token never goes with player 1's Flock session");
                Assert.AreEqual(ServerSessionId, (string)StartBody(transport)["flock_session_id"], "Named after the Flock session it was ready under");
                Assert.AreEqual(1, transport.CountTo(RefreshRoute), "Player 2's sign-in is not renewed for it");
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId, "The session still starts, unlinked");
            }
        }

        // Another run of the game renewed the sign-in first, so Flock refuses the renewal sent here and the saved sign-in is taken
        // instead: the same sign-in carries on, and its token still goes with the start.
        [UnityTest]
        public IEnumerator ASignInRenewedByAnotherRunOfTheGameStillCarriesItsToken()
        {
            string renewedElsewhere = FlockTestClient.MakeJwt("player-1", 3600, "elsewhere");
            FlockTestClient started = null;
            FlockFakeTransport transport = Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))
                .Default(request =>
                {
                    if (!request.Url.Contains(RefreshRoute))
                        return FlockFakeTransport.Ok("{}");
                    started.TokenStore.Save(renewedElsewhere, "refresh-2");
                    return FlockFakeTransport.Coded(401, "player.invalid_refresh_token");
                });
            using (FlockTestClient flock = started = FlockTestClient.Create(transport))
            {
                flock.LoginWithToken(FlockTestClient.MakeJwt("player-1", -60), "refresh-1");
                StartAFlockSession(flock);
                yield return TheStartSettles();

                Assert.IsTrue(flock.Client.IsAuthenticated, "Precondition: the saved sign-in was taken, not signed out");
                Assert.AreEqual(renewedElsewhere, transport.LastTo(StartRoute).Headers[PlayerTokenHeader]);
            }
        }

        // A new Flock client before the start is a new start of the Flock SDK: its own Flock session is the one named, with its player.
        [UnityTest]
        public IEnumerator AfterAFlockRestartTheStartNamesTheNewClientsSessionWithItsPlayersToken()
        {
            FlockFakeTransport first = Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))
                .On(RefreshRoute, FlockFakeTransport.Ok(RenewedAnswer(FlockTestClient.MakeJwt("player-1", 3600, "renewed"))));
            using (FlockTestClient flock = FlockTestClient.Create(first))
            {
                flock.LoginWithToken(FlockTestClient.MakeJwt("player-1", -60), "refresh-1");
                first.GateNext(RefreshRoute);
                StartAFlockSession(flock);
                float until = Time.realtimeSinceStartup + 5f;
                while (first.CountTo(RefreshRoute) == 0 && Time.realtimeSinceStartup < until)
                {
                    ProtokitePlaytest.Refresh();
                    yield return null;
                }
                Assert.AreEqual(0, first.CountTo(StartRoute), "Precondition: the start waits for player 1's renewal");
            }
            first.ReleaseGate();

            const string secondServerSessionId = "01K5SRVSESSION000000000002";
            string player2 = FlockTestClient.MakeJwt("player-2", 3600);
            FlockFakeTransport second = Transport(FlockFakeTransport.Ok(StartAnswer("pk-2")))
                .On(FlockSessionRoute, FlockFakeTransport.Ok("{\"session_id\":\"" + secondServerSessionId + "\"}"));
            using (FlockTestClient flock = FlockTestClient.Create(second))
            {
                flock.LoginWithToken(player2, "refresh-2");
                StartAFlockSession(flock);
                float until = Time.realtimeSinceStartup + 5f;
                while (second.CountTo(StartRoute) == 0 && Time.realtimeSinceStartup < until)
                {
                    ProtokitePlaytest.Refresh();
                    yield return null;
                }
                yield return TheStartSettles();

                Assert.AreEqual(0, first.CountTo(StartRoute), "Nothing started under the client that shut down");
                Assert.AreEqual(secondServerSessionId, (string)StartBody(second)["flock_session_id"]);
                Assert.AreEqual(player2, second.LastTo(StartRoute).Headers[PlayerTokenHeader]);
            }
        }

        // What the player allowed

        [UnityTest]
        public IEnumerator TheStartSaysWhatThePlayerAllowedAndThatTheyWereAsked()
        {
            _settings.Settings.AskThePlayerForPlaytestConsent = true;
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                Assert.IsTrue(ProtokitePlaytest.SetPlaytestConsent(ProtokitePlaytestConsentChoice.PlayDataOnly));
                StartAFlockSession(flock);
                yield return TheStartSettles();

                JObject facts = (JObject)StartBody(flock.Transport)["extra_debug"];
                Assert.AreEqual(JTokenType.String, facts["playtest_consent"]?.Type);
                Assert.AreEqual("play_data_only", (string)facts["playtest_consent"]);
                Assert.AreEqual("true", (string)facts["playtest_consent_asked"], "Spelt as a string, as every engine sends it");
            }
        }

        [UnityTest]
        public IEnumerator ABuildThatAsksNobodySaysSoBesideAnswerThatAllowsEverything()
        {
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                StartAFlockSession(flock);
                yield return TheStartSettles();

                JObject facts = (JObject)StartBody(flock.Transport)["extra_debug"];
                Assert.AreEqual("video_and_play_data", (string)facts["playtest_consent"]);
                Assert.AreEqual("false", (string)facts["playtest_consent_asked"], "Otherwise nobody asked reads the same as a player who allowed everything");
            }
        }

        [UnityTest]
        public IEnumerator NoSessionStartsWhileThePlayerIsAskedOrAfterTheyChooseNothingUntilTheyChangeTheirMind()
        {
            _settings.Settings.AskThePlayerForPlaytestConsent = true;
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                StartAFlockSession(flock);
                Assert.IsNotNull(flock.Client.ServerSessionId, "Precondition: a Flock session reached the server");
                Assert.AreEqual(ProtokitePlaytestStatus.WaitingForPlayerConsent, ProtokitePlaytest.Status);
                yield return ForAWhile();
                Assert.AreEqual(0, flock.Transport.CountTo(StartRoute), "Nothing is sent while the question waits");

                Assert.IsTrue(ProtokitePlaytest.SetPlaytestConsent(ProtokitePlaytestConsentChoice.Nothing));
                yield return ForAWhile();
                Assert.AreEqual(0, flock.Transport.CountTo(StartRoute), "Nothing makes no session, exactly as playtesting off");
                Assert.AreEqual(ProtokitePlaytestSessionState.NotStarted, ProtokitePlaytest.SessionState);

                Assert.IsTrue(ProtokitePlaytest.SetPlaytestConsent(ProtokitePlaytestConsentChoice.VideoOnly));
                yield return TheStartSettles();
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId, "A change of mind starts the launch's one session");
                Assert.AreEqual("video_only", (string)StartBody(flock.Transport)["extra_debug"]["playtest_consent"]);
            }
        }

        // A check that something did not happen waits real time, and lets each frame run the playtest.
        private static IEnumerator ForAWhile(float seconds = 1f)
        {
            DateTime until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
            {
                ProtokitePlaytest.Refresh();
                yield return null;
            }
        }

        [UnityTest]
        public IEnumerator OneSessionPerLaunchAcrossSignOutSignInANewFlockSessionAndAFlockRestart()
        {
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                flock.LoginAs("player-1");
                StartAFlockSession(flock);
                yield return TheStartSettles();

                flock.Client.Authentication.Logout();
                flock.LoginAs("player-2");
                flock.Run(() => flock.Client.Analytics.EndSessionAsync());
                flock.Run(() => flock.Client.Analytics.StartSessionAsync());
                ProtokitePlaytest.Refresh();
                yield return null;
                Assert.AreEqual(1, flock.Transport.CountTo(StartRoute));
            }

            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-2")))))
            {
                StartAFlockSession(flock);
                yield return null;
                Assert.AreEqual(0, flock.Transport.CountTo(StartRoute), "A Flock restart is still the same launch");
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId);
            }
        }

        [UnityTest]
        public IEnumerator AFailedStartIsNeverSentAgain()
        {
            foreach (int status in new[] { 503, 422, 500 })
            {
                ProtokitePlaytest.ResetForNewLaunch();
                using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Status(status, "{}")), config =>
                    config.RetryPolicy = new RetryPolicy { MaxRetries = 3, InitialDelay = TimeSpan.Zero }))
                {
                    LogAssert.Expect(LogType.Warning, new Regex("No Protokite session was started, and none is tried again"));
                    StartAFlockSession(flock);
                    yield return TheStartSettles();
                    flock.Run(() => flock.Client.Analytics.EndSessionAsync());
                    flock.Run(() => flock.Client.Analytics.StartSessionAsync());
                    ProtokitePlaytest.Refresh();
                    yield return null;

                    Assert.AreEqual(1, flock.Transport.CountTo(StartRoute), $"HTTP {status}: a start that reached Protokite may already have made a session");
                    Assert.IsNull(ProtokitePlaytest.PlaytestSessionId);
                }
            }
        }

        [UnityTest]
        public IEnumerator AnAnswerWithoutAUsableSessionIdIsAFailedStart()
        {
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk 1")))))
            {
                LogAssert.Expect(LogType.Warning, new Regex("No Protokite session was started"));
                StartAFlockSession(flock);
                yield return TheStartSettles();
                Assert.AreEqual(ProtokitePlaytestSessionState.StartFailed, ProtokitePlaytest.SessionState);
                Assert.IsNull(ProtokitePlaytest.PlaytestSessionId);
            }
        }

        [UnityTest]
        public IEnumerator AClosedPlaytestTurnsPlaytestingOffForTheLaunch()
        {
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Status(400, "{\"detail\":\"This playtest is not launchable right now\"}"))))
            {
                LogAssert.Expect(LogType.Warning, new Regex("This playtest has closed"));
                StartAFlockSession(flock);
                yield return TheStartSettles();

                Assert.AreEqual(ProtokitePlaytestStatus.PlaytestNoLongerCollecting, ProtokitePlaytest.Status);
                Assert.IsNull(ProtokitePlaytest.Config);
                Assert.AreEqual(1, flock.Transport.CountTo(StartRoute));

                ProtokitePlaytest.ResetForNewLaunch();
                Assert.AreNotEqual(ProtokitePlaytestStatus.PlaytestNoLongerCollecting, ProtokitePlaytest.Status, "The next launch asks again");
            }
        }

        [UnityTest]
        public IEnumerator AFlockSessionIdProtokiteCannotTakeIsLeftOut()
        {
            FlockFakeTransport transport = new FlockFakeTransport()
                .On(StartRoute, FlockFakeTransport.Ok(StartAnswer("pk-1")))
                .On(ConfigRoute, FlockFakeTransport.Ok(Config))
                .On(FlockSessionRoute, FlockFakeTransport.Ok("{\"session_id\":\"01K5SRVSESSION000000000001X\"}"));
            using (FlockTestClient flock = FlockTestClient.Create(transport))
            {
                LogAssert.Expect(LogType.Warning, new Regex("cannot be sent to Protokite"));
                StartAFlockSession(flock);
                yield return TheStartSettles();
                Assert.IsNull(StartBody(transport)["flock_session_id"]);
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId, "The session still starts");
            }
        }

        // Identity

        [UnityTest]
        public IEnumerator TheDeviceIdSurvivesARelaunch()
        {
            string first;
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                StartAFlockSession(flock);
                yield return TheStartSettles();
                first = (string)StartBody(flock.Transport)["device_id"];
            }
            Assert.IsTrue(ProtokitePlaytestDeviceIdFile.IsDeviceId(first), "A lower-case GUID");

            ProtokitePlaytest.ResetForNewLaunch();
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-2")))))
            {
                StartAFlockSession(flock);
                yield return TheStartSettles();
                Assert.AreEqual(first, (string)StartBody(flock.Transport)["device_id"]);
            }
        }

        [UnityTest]
        public IEnumerator ASteamIdSetBeforeTheStartIsSentInsteadOfTheDeviceId()
        {
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                Assert.IsTrue(ProtokitePlaytest.SetSteamId("76561198000000001", "Duck Player"));
                StartAFlockSession(flock);
                yield return TheStartSettles();

                JObject body = StartBody(flock.Transport);
                Assert.AreEqual("76561198000000001", (string)body["steam_id"]);
                Assert.AreEqual("Duck Player", (string)body["player_name"]);
                Assert.IsNull(body["device_id"]);
                Assert.IsFalse(File.Exists(ProtokitePlaytest.DeviceIdFilePathForTesting), "No device id is made when it is not needed");
            }
        }

        [UnityTest]
        public IEnumerator ASteamIdThatIsEmptyOrHoldsWhitespaceIsRefusedNotTrimmedAndTheDeviceIdIsSent()
        {
            foreach (string steamId in new[] { "76561198000000001\n", " 76561198000000001", "", new string('7', 65) })
            {
                ProtokitePlaytest.ResetForNewLaunch();
                using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
                {
                    Assert.IsTrue(ProtokitePlaytest.SetSteamId("76561198000000002"), "Precondition: an earlier good id");
                    LogAssert.Expect(LogType.Warning, new Regex("was refused.*device id is sent instead"));
                    Assert.IsFalse(ProtokitePlaytest.SetSteamId(steamId));
                    StartAFlockSession(flock);
                    yield return TheStartSettles();

                    JObject body = StartBody(flock.Transport);
                    Assert.IsNull(body["steam_id"], $"'{steamId}' refused, and the earlier id forgotten");
                    Assert.IsTrue(ProtokitePlaytestDeviceIdFile.IsDeviceId((string)body["device_id"]));
                }
            }
        }

        [UnityTest]
        public IEnumerator APlayerNameTooLongForProtokiteIsLeftOut()
        {
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                Assert.IsTrue(ProtokitePlaytest.SetSteamId("76561198000000001", new string('d', 201)));
                StartAFlockSession(flock);
                yield return TheStartSettles();
                JObject body = StartBody(flock.Transport);
                Assert.AreEqual("76561198000000001", (string)body["steam_id"], "The id still goes");
                Assert.IsNull(body["player_name"], "Left out rather than cut short");
            }
        }

        [UnityTest]
        public IEnumerator ASteamIdSetAfterTheStartChangesNothing()
        {
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                StartAFlockSession(flock);
                yield return TheStartSettles();
                LogAssert.Expect(LogType.Warning, new Regex("after this Protokite session started"));
                Assert.IsFalse(ProtokitePlaytest.SetSteamId("76561198000000001"));
            }
        }

        [Test]
        public void ADeviceIdFileHoldingSomethingElseIsReplacedAndAnUnreadableOneIsLeftAlone()
        {
            string path = ProtokitePlaytest.DeviceIdFilePathForTesting;
            Directory.CreateDirectory(_folder);
            ProtokitePlaytestDeviceIdFile file = new ProtokitePlaytestDeviceIdFile(path);

            File.WriteAllText(path, Guid.NewGuid().ToString("D").ToUpperInvariant());
            Assert.AreEqual(ProtokitePlaytestDeviceIdFileResult.Replaced, file.ReadOrCreate(out string replaced), "Upper case is not a device id this package writes");
            Assert.AreEqual(replaced, File.ReadAllText(path));

            File.WriteAllText(path, replaced + "\n");
            Assert.AreEqual(ProtokitePlaytestDeviceIdFileResult.Replaced, file.ReadOrCreate(out _), "A trailing newline is not a device id either");

            string kept = File.ReadAllText(path);
            Assert.AreEqual(ProtokitePlaytestDeviceIdFileResult.Read, file.ReadOrCreate(out string read));
            Assert.AreEqual(kept, read);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.AreEqual(ProtokitePlaytestDeviceIdFileResult.Unreadable, file.ReadOrCreate(out string none));
                Assert.AreEqual("", none);
            }
            Assert.AreEqual(kept, File.ReadAllText(path), "An unreadable file is never replaced");
        }

        [Test]
        public void OnlyTemporaryFilesOlderThanAMinuteAreSwept()
        {
            string path = ProtokitePlaytest.DeviceIdFilePathForTesting;
            Directory.CreateDirectory(_folder);
            string old = path + ".aaaa.tmp";
            string fresh = path + ".bbbb.tmp";
            File.WriteAllText(old, "x");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddMinutes(-5));
            File.WriteAllText(fresh, "y");

            new ProtokitePlaytestDeviceIdFile(path).ReadOrCreate(out _);

            Assert.IsFalse(File.Exists(old), "A crashed launch's leftover");
            Assert.IsTrue(File.Exists(fresh), "Another launch may be saving right now");
        }

        [Test]
        public void TwoLaunchesReadingTheIdEndWithTheOneTheFileHolds()
        {
            string path = ProtokitePlaytest.DeviceIdFilePathForTesting;
            new ProtokitePlaytestDeviceIdFile(path).ReadOrCreate(out string a);
            new ProtokitePlaytestDeviceIdFile(path).ReadOrCreate(out string b);
            Assert.AreEqual(a, b);
            Assert.AreEqual(a, File.ReadAllText(path));
            Assert.AreEqual(0, Directory.GetFiles(_folder, "*.tmp").Length, "No temporary file is left behind");
        }

        // Ending

        [UnityTest]
        public IEnumerator QuittingEndsTheSessionOnceWithTheHeadersItStartedWith()
        {
            FlockFakeTransport transport = Transport(FlockFakeTransport.Ok(StartAnswer("pk/1")));
            using (FlockTestClient flock = FlockTestClient.Create(transport))
            {
                StartAFlockSession(flock);
                yield return TheStartSettles();
            }
            // Flock shut down first, as it may at quit: the end still goes out, with the start's headers.
            FlockHttpClient.Configure(transport);
            LogAssert.Expect(LogType.Log, new Regex("Protokite session pk/1 ended"));
            ProtokitePlaytest.HandleGameQuitting();

            FlockHttpRequest end = transport.LastTo(EndRoute);
            Assert.IsNotNull(end, "The end was sent");
            Assert.AreEqual("http://protokite.test/game/sdk/playtest-session/pk%2F1/end", end.Url);
            Assert.AreEqual("test-key", end.Headers["X-Flock-API-Key"]);
            Assert.AreEqual("test-gvid", end.Headers["X-Game-Version-ID"]);
            Assert.IsNull(ProtokitePlaytest.PlaytestSessionId);

            ProtokitePlaytest.HandleGameQuitting();
            Assert.AreEqual(1, transport.CountTo(EndRoute), "Ended once");
        }

        [Test]
        public void QuittingWithNoSessionSendsNothing()
        {
            FlockFakeTransport transport = Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")));
            using (FlockTestClient.Create(transport))
            {
                ProtokitePlaytest.Refresh();
                ProtokitePlaytest.HandleGameQuitting();
                Assert.AreEqual(0, transport.CountTo(EndRoute));
            }
        }

        [UnityTest]
        public IEnumerator AStartAnsweredAfterTheLaunchEndedIsEndedAtOnce()
        {
            HeldStart transport = new HeldStart(Transport(FlockFakeTransport.Ok(StartAnswer("pk-late"))));
            using (FlockTestClient flock = FlockTestClient.Create(new FlockFakeTransport()))
            {
                FlockHttpClient.Configure(transport);
                StartAFlockSession(flock);
                Assert.AreEqual(ProtokitePlaytestSessionState.Starting, ProtokitePlaytest.SessionState, "Precondition: the start is held");

                // A new Play with domain reload off: the old launch is over while its start is held.
                ProtokitePlaytest.ResetForNewLaunch();
                transport.Release();
                float until = Time.realtimeSinceStartup + 5f;
                while (transport.Inner.CountTo(EndRoute) == 0 && Time.realtimeSinceStartup < until)
                    yield return null;

                Assert.AreEqual(1, transport.Inner.CountTo(EndRoute), "The session the old launch got is ended, not left in progress");
                StringAssert.Contains("/pk-late/end", transport.Inner.LastTo(EndRoute).Url);
                Assert.IsNull(ProtokitePlaytest.PlaytestSessionId, "It is not this launch's session");
            }
        }

        [UnityTest]
        public IEnumerator QuittingWhileTheStartIsOnItsWayWaitsForItAndEndsItOnce()
        {
            HeldStart transport = new HeldStart(Transport(FlockFakeTransport.Ok(StartAnswer("pk-held"))));
            using (FlockTestClient flock = FlockTestClient.Create(new FlockFakeTransport()))
            {
                FlockHttpClient.Configure(transport);
                StartAFlockSession(flock);
                transport.ReleaseAfter(TimeSpan.FromMilliseconds(300));
                LogAssert.Expect(LogType.Log, new Regex("Protokite session pk-held ended"));
                ProtokitePlaytest.HandleGameQuitting();
                Assert.AreEqual(1, transport.Inner.CountTo(EndRoute));

                // The start's own completion lands afterwards, and must not end the session a second time.
                for (int frame = 0; frame < 20; frame++)
                    yield return null;
                Assert.AreEqual(1, transport.Inner.CountTo(EndRoute), "Ended once");
            }
        }

        [UnityTest]
        public IEnumerator QuittingGivesUpOnAnEndThatDoesNotAnswerWithinTheBound()
        {
            HeldStart transport = new HeldStart(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1"))), holdEnds: true);
            transport.Release();
            using (FlockTestClient flock = FlockTestClient.Create(new FlockFakeTransport()))
            {
                FlockHttpClient.Configure(transport);
                StartAFlockSession(flock);
                yield return TheStartSettles();
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId, "Precondition");

                LogAssert.Expect(LogType.Warning, new Regex("could not be ended within 3 s"));
                DateTime began = DateTime.UtcNow;
                ProtokitePlaytest.HandleGameQuitting();
                double waited = (DateTime.UtcNow - began).TotalSeconds;
                // Far below the 30 s the end is held, with room for a slow machine's scheduling.
                Assert.That(waited, Is.InRange(2.5, 10.0), "Bounded: the game is never held up for good");
            }
        }

        [UnityTest]
        public IEnumerator NothingMoreIsSentOnceQuittingHasGivenUp()
        {
            // An end Protokite keeps failing, so the Flock SDK's retries keep sending it.
            FlockFakeTransport transport = new FlockFakeTransport()
                .On(EndRoute, FlockFakeTransport.Status(503, "{}"))
                .On(StartRoute, FlockFakeTransport.Ok(StartAnswer("pk-1")))
                .On(ConfigRoute, FlockFakeTransport.Ok(Config))
                .On(FlockSessionRoute, FlockFakeTransport.Ok("{\"session_id\":\"" + ServerSessionId + "\"}"));
            using (FlockTestClient flock = FlockTestClient.Create(transport, config => config.RetryPolicy = new RetryPolicy
            {
                MaxRetries = 10, InitialDelay = TimeSpan.FromMilliseconds(800), BackoffMultiplier = 1, UseJitter = false
            }))
            {
                StartAFlockSession(flock);
                yield return TheStartSettles();

                LogAssert.Expect(LogType.Warning, new Regex("could not be ended within 3 s"));
                ProtokitePlaytest.HandleGameQuitting();
                // A retry already handed to the transport as quitting gave up may land a moment later; counted once it has, well inside the 800 ms between retries.
                float settled = Time.realtimeSinceStartup + 0.2f;
                while (Time.realtimeSinceStartup < settled)
                    yield return null;
                int sentWhileWaiting = transport.CountTo(EndRoute);
                Assert.That(sentWhileWaiting, Is.GreaterThan(1), "Precondition: the end was retried while quitting waited");

                float until = Time.realtimeSinceStartup + 2.5f;
                while (Time.realtimeSinceStartup < until)
                    yield return null;
                Assert.AreEqual(sentWhileWaiting, transport.CountTo(EndRoute), "Once quitting gives up, its retries stop");
            }
        }

        // Session Length Minutes. Nothing is drawn outside Play Mode, so no form opens here and the end follows the length at once.

        private DateTime _now;

        // The length is counted on the clock the waiting forms use, which a test sets.
        private void UseATestClock()
        {
            _now = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
            ProtokitePlaytest.ClockForTesting = () => _now;
        }

        [UnityTest]
        public IEnumerator WithNoSessionLengthNothingEndsTheSession()
        {
            UseATestClock();
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                StartAFlockSession(flock);
                yield return TheStartSettles();

                _now = _now.AddDays(1);
                yield return ForAWhile(0.3f);
                Assert.IsFalse(ProtokitePlaytest.SessionLengthRanOut, "0 counts nothing");
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId);
                Assert.AreEqual(0, flock.Transport.CountTo(EndRoute));
            }
        }

        [UnityTest]
        public IEnumerator TheSessionIsEndedOnceWhenItsLengthRunsOutAndTheLaunchStartsNoOther()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                StartAFlockSession(flock);
                yield return TheStartSettles();

                _now = _now.AddMinutes(9);
                ProtokitePlaytest.Refresh();
                Assert.IsFalse(ProtokitePlaytest.SessionLengthRanOut, "Not before its time");
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId);

                _now = _now.AddMinutes(1);
                ProtokitePlaytest.Refresh();
                Assert.IsTrue(ProtokitePlaytest.SessionLengthRanOut);
                Assert.IsNull(ProtokitePlaytest.PlaytestSessionId, "Ended by the playtest's own end call");
                float until = Time.realtimeSinceStartup + 5f;
                while (flock.Transport.CountTo(EndRoute) == 0 && Time.realtimeSinceStartup < until)
                    yield return null;
                StringAssert.Contains("/pk-1/end", flock.Transport.LastTo(EndRoute).Url);

                LogAssert.Expect(LogType.Warning, new Regex("No Protokite session was started: Session Length Minutes .* has run out"));
                Assert.IsFalse(ProtokitePlaytest.StartPlaytestSession(), "The launch's session time is used up");
                _now = _now.AddHours(1);
                yield return ForAWhile(0.3f);
                Assert.AreEqual(1, flock.Transport.CountTo(EndRoute), "Ended once");
                // The end's address holds the start's, so the starts are what is left.
                Assert.AreEqual(1, flock.Transport.CountTo(StartRoute) - flock.Transport.CountTo(EndRoute), "And no other session started");
            }
        }

        [UnityTest]
        public IEnumerator ASessionStillStartingWhenTheLengthRunsOutIsEndedOnceItStarts()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            HeldStart transport = new HeldStart(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1"))));
            using (FlockTestClient flock = FlockTestClient.Create(new FlockFakeTransport()))
            {
                FlockHttpClient.Configure(transport);
                StartAFlockSession(flock);
                Assert.AreEqual(ProtokitePlaytestSessionState.Starting, ProtokitePlaytest.SessionState, "Precondition: the start is held");
                _now = _now.AddMinutes(10);
                ProtokitePlaytest.Refresh();
                Assert.IsTrue(ProtokitePlaytest.SessionLengthRanOut, "Precondition: the time ran out meanwhile");

                transport.Release();
                float until = Time.realtimeSinceStartup + 5f;
                while (transport.Inner.CountTo(EndRoute) == 0 && Time.realtimeSinceStartup < until)
                {
                    ProtokitePlaytest.Refresh();
                    yield return null;
                }
                Assert.AreEqual(1, transport.Inner.CountTo(EndRoute), "Not left open for the rest of the launch");
                Assert.IsNull(ProtokitePlaytest.PlaytestSessionId);
            }
        }

        [UnityTest]
        public IEnumerator ASessionNotStartedWhenTheLengthRunsOutNeverStarts()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                ProtokitePlaytest.Refresh();
                ProtokitePlaytest.Refresh();
                Assert.AreEqual(ProtokitePlaytestStatus.Ready, ProtokitePlaytest.Status, "Precondition: loaded, with no Flock session on the server yet");
                _now = _now.AddMinutes(10);
                ProtokitePlaytest.Refresh();
                Assert.IsTrue(ProtokitePlaytest.SessionLengthRanOut, "Counted from the playtest being ready, not from the session");

                StartAFlockSession(flock);
                yield return ForAWhile(0.3f);
                Assert.AreEqual(0, flock.Transport.CountTo(StartRoute), "The player has been thanked: nothing starts under the session-ended screen");
            }
        }

        [Test]
        public void TheSessionLengthCountsFromThePlayersAnswerWhateverItIs()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            _settings.Settings.AskThePlayerForPlaytestConsent = true;
            using (FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                ProtokitePlaytest.Refresh();
                ProtokitePlaytest.Refresh();
                Assert.AreEqual(ProtokitePlaytestStatus.WaitingForPlayerConsent, ProtokitePlaytest.Status, "Precondition: the question waits for its answer");
                _now = _now.AddMinutes(30);
                ProtokitePlaytest.Refresh();
                Assert.IsFalse(ProtokitePlaytest.SessionLengthRanOut, "Nothing is counted while the question waits");

                Assert.IsTrue(ProtokitePlaytest.SetPlaytestConsent(ProtokitePlaytestConsentChoice.Nothing));
                _now = _now.AddMinutes(9);
                ProtokitePlaytest.Refresh();
                Assert.IsFalse(ProtokitePlaytest.SessionLengthRanOut);
                _now = _now.AddMinutes(1);
                ProtokitePlaytest.Refresh();
                Assert.IsTrue(ProtokitePlaytest.SessionLengthRanOut, "Counted for a player who answered not now as well");
            }
        }

        // When the count starts: by itself (Start Session Timer Automatically, on by default), or at the game's StartSessionTimer.

        // Loaded, and ready with no consent asked; a Flock client that never starts a session, so only the length is in play.
        private static FlockTestClient ThePlaytestLoads()
        {
            FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1"))));
            ProtokitePlaytest.Refresh();
            ProtokitePlaytest.Refresh();
            Assert.AreEqual(ProtokitePlaytestStatus.Ready, ProtokitePlaytest.Status, "Precondition: the playtest is loaded");
            return flock;
        }

        [Test]
        public void WithTheSettingOnTheCountStartsByItselfAndTheCallFindsItCounting()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            Assert.IsTrue(_settings.Settings.StartSessionTimerAutomatically, "On by default");
            using (ThePlaytestLoads())
            {
                _now = _now.AddMinutes(10);
                ProtokitePlaytest.Refresh();
                Assert.IsTrue(ProtokitePlaytest.SessionLengthRanOut, "Counted from the playtest being ready, as before the setting");
            }
        }

        [Test]
        public void WithTheSettingOnACallBeforeTheCountStartsIsTakenAndTheCountStillWaitsForTheLoad()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            Assert.IsTrue(ProtokitePlaytest.StartSessionTimer(), "Nothing counts yet, so the call is taken");
            _now = _now.AddMinutes(30);
            using (ThePlaytestLoads())
            {
                _now = _now.AddMinutes(9);
                ProtokitePlaytest.Refresh();
                Assert.IsFalse(ProtokitePlaytest.SessionLengthRanOut, "Counted from the load, never from the call before it");
                _now = _now.AddMinutes(1);
                ProtokitePlaytest.Refresh();
                Assert.IsTrue(ProtokitePlaytest.SessionLengthRanOut);
            }
        }

        [Test]
        public void WithTheSettingOffNothingCountsUntilTheGameCallsThenItCountsFromTheCall()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            _settings.Settings.StartSessionTimerAutomatically = false;
            using (ThePlaytestLoads())
            {
                _now = _now.AddMinutes(30);
                ProtokitePlaytest.Refresh();
                Assert.IsFalse(ProtokitePlaytest.SessionLengthRanOut, "Nothing counts until the game asks");

                Assert.IsTrue(ProtokitePlaytest.StartSessionTimer());
                _now = _now.AddMinutes(9);
                ProtokitePlaytest.Refresh();
                Assert.IsFalse(ProtokitePlaytest.SessionLengthRanOut, "Counted from the call");
                _now = _now.AddMinutes(1);
                ProtokitePlaytest.Refresh();
                Assert.IsTrue(ProtokitePlaytest.SessionLengthRanOut);
            }
        }

        [Test]
        public void ACallBeforeTheConsentAnswerWaitsForItThenCounts()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            _settings.Settings.StartSessionTimerAutomatically = false;
            _settings.Settings.AskThePlayerForPlaytestConsent = true;
            using (FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                ProtokitePlaytest.Refresh();
                ProtokitePlaytest.Refresh();
                Assert.AreEqual(ProtokitePlaytestStatus.WaitingForPlayerConsent, ProtokitePlaytest.Status, "Precondition: the question waits");
                Assert.IsTrue(ProtokitePlaytest.StartSessionTimer(), "Taken, to start once the player answers");
                _now = _now.AddMinutes(30);
                ProtokitePlaytest.Refresh();
                Assert.IsFalse(ProtokitePlaytest.SessionLengthRanOut, "Nothing counts while the question waits");

                Assert.IsTrue(ProtokitePlaytest.SetPlaytestConsent(ProtokitePlaytestConsentChoice.VideoAndPlayData));
                _now = _now.AddMinutes(9);
                ProtokitePlaytest.Refresh();
                Assert.IsFalse(ProtokitePlaytest.SessionLengthRanOut, "Counted from the answer");
                _now = _now.AddMinutes(1);
                ProtokitePlaytest.Refresh();
                Assert.IsTrue(ProtokitePlaytest.SessionLengthRanOut);
            }
        }

        [TestCase(0f)]
        [TestCase(-1f)]
        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        public void WithNoLengthToCountTheCallIsRefusedAndSaysHowToSetOne(float minutes)
        {
            _settings.Settings.SessionLengthMinutes = minutes;
            LogAssert.Expect(LogType.Warning, new Regex("The session timer was not started: Session Length Minutes is not a number above 0.*Protokite > Playtest > Settings"));
            Assert.IsFalse(ProtokitePlaytest.StartSessionTimer());
        }

        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        public void ALengthThatIsNotAFiniteNumberCountsNothingAtTheAnswer(float minutes)
        {
            _settings.Settings.SessionLengthMinutes = minutes;
            using (ThePlaytestLoads())
            {
                Assert.IsTrue(ProtokitePlaytest.SetPlaytestConsent(ProtokitePlaytestConsentChoice.VideoAndPlayData));
                // Counting, a call would say it already counts; not counting, it says there is no length.
                LogAssert.Expect(LogType.Warning, new Regex("The session timer was not started: Session Length Minutes is not a number above 0"));
                Assert.IsFalse(ProtokitePlaytest.StartSessionTimer());
            }
        }

        [Test]
        public void WithTheSettingOnACallOnceItCountsNamesTheSettingToTurnOff()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            using (ThePlaytestLoads())
            {
                LogAssert.Expect(LogType.Warning, new Regex("it is already counting, because Start Session Timer Automatically is on.*turn that setting off in Protokite > Playtest > Settings"));
                Assert.IsFalse(ProtokitePlaytest.StartSessionTimer());
            }
        }

        [Test]
        public void ACallWhileItCountsOrOnceItRanOutIsRefused()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            _settings.Settings.StartSessionTimerAutomatically = false;
            using (ThePlaytestLoads())
            {
                Assert.IsTrue(ProtokitePlaytest.StartSessionTimer());
                LogAssert.Expect(LogType.Warning, new Regex("The session timer was not started: it is already counting \\(once a launch\\): call it once"));
                Assert.IsFalse(ProtokitePlaytest.StartSessionTimer(), "Called twice: the second changes nothing");

                _now = _now.AddMinutes(10);
                ProtokitePlaytest.Refresh();
                Assert.IsTrue(ProtokitePlaytest.SessionLengthRanOut, "Still counted from the first call");
                LogAssert.Expect(LogType.Warning, new Regex("The session timer was not started: Session Length Minutes has already run out this launch"));
                Assert.IsFalse(ProtokitePlaytest.StartSessionTimer());
            }
        }

        [Test]
        public void ANewLaunchForgetsTheCallAndCountsAgain()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            _settings.Settings.StartSessionTimerAutomatically = false;
            Assert.IsTrue(ProtokitePlaytest.StartSessionTimer(), "Asked for before the playtest loads");
            ProtokitePlaytest.ResetForNewLaunch();
            using (ThePlaytestLoads())
            {
                _now = _now.AddMinutes(30);
                ProtokitePlaytest.Refresh();
                Assert.IsFalse(ProtokitePlaytest.SessionLengthRanOut, "The last launch's call is not this one's");
                Assert.IsTrue(ProtokitePlaytest.StartSessionTimer(), "And this launch can start its own");
            }
        }

        [Test]
        public void StartSessionTimerAutomaticallySitsUnderSessionLengthOnByDefault()
        {
            ProtokitePlaytestSettings settings = ScriptableObject.CreateInstance<ProtokitePlaytestSettings>();
            try
            {
                Assert.IsTrue(settings.StartSessionTimerAutomatically);
                System.Reflection.FieldInfo field = typeof(ProtokitePlaytestSettings).GetField("startSessionTimerAutomatically", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                TooltipAttribute tooltip = (TooltipAttribute)Attribute.GetCustomAttribute(field, typeof(TooltipAttribute));
                StringAssert.Contains("ProtokitePlaytest.StartSessionTimer", tooltip.tooltip);
                Assert.AreEqual("Start Session Timer Automatically", UnityEditor.ObjectNames.NicifyVariableName(field.Name));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(settings);
            }
        }

        // The session timer: the time left of Session Length Minutes on screen. Drawn in Play Mode only (the panel tests).

        [Test]
        public void TheSessionTimerReadsTheMinutesAndSecondsLeftRoundedUpToTheWholeSecond()
        {
            Assert.AreEqual("5:00", ProtokitePlaytest.SessionTimerText(TimeSpan.FromMinutes(5)), "Five minutes start at 5:00");
            Assert.AreEqual("5:00", ProtokitePlaytest.SessionTimerText(TimeSpan.FromSeconds(299.2)));
            Assert.AreEqual("4:59", ProtokitePlaytest.SessionTimerText(TimeSpan.FromSeconds(299)));
            Assert.AreEqual("1:01", ProtokitePlaytest.SessionTimerText(TimeSpan.FromSeconds(60.5)));
            Assert.AreEqual("0:09", ProtokitePlaytest.SessionTimerText(TimeSpan.FromSeconds(9)));
            Assert.AreEqual("0:01", ProtokitePlaytest.SessionTimerText(TimeSpan.FromMilliseconds(1)), "The last moment still reads a second");
            Assert.AreEqual("75:00", ProtokitePlaytest.SessionTimerText(TimeSpan.FromMinutes(75)), "Minutes run past 59");
            System.Globalization.CultureInfo before = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("ar-SA");
                Assert.AreEqual("12:34", ProtokitePlaytest.SessionTimerText(new TimeSpan(0, 12, 34)), "Western digits whatever the machine's language");
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = before;
            }
        }

        [Test]
        public void TheFiveSessionTimerSettingsSitBesideSessionLengthEachWithItsDefaultAndAOneLineTooltip()
        {
            ProtokitePlaytestSettings settings = ScriptableObject.CreateInstance<ProtokitePlaytestSettings>();
            try
            {
                Assert.IsTrue(settings.ShowSessionTimer, "Shown by default");
                Assert.AreEqual(ProtokitePlaytestSessionTimerPosition.TopCenter, settings.SessionTimerPosition);
                Assert.AreEqual(ProtokitePlaytestSessionTimerSize.Medium, settings.SessionTimerSize);
                Assert.AreEqual(1f, settings.SessionTimerOpacity);
                Assert.AreEqual(KeyCode.None, settings.SessionTimerHideKey, "No key by default");
                settings.SessionTimerOpacity = 0f;
                Assert.AreEqual(0.2f, settings.SessionTimerOpacity, "Never fainter than 0.2");
                settings.SessionTimerOpacity = 3f;
                Assert.AreEqual(1f, settings.SessionTimerOpacity);

                // In the order the Inspector draws them under Protokite > Playtest > Settings.
                string[] beside = { "sessionLengthMinutes", "startSessionTimerAutomatically", "showSessionTimer", "sessionTimerPosition", "sessionTimerSize", "sessionTimerOpacity", "sessionTimerHideKey" };
                System.Collections.Generic.List<string> drawn = new System.Collections.Generic.List<string>();
                UnityEditor.SerializedProperty property = new UnityEditor.SerializedObject(settings).GetIterator();
                for (bool enter = true; property.NextVisible(enter); enter = false)
                    drawn.Add(property.name);
                int at = drawn.IndexOf(beside[0]);
                Assert.GreaterOrEqual(at, 0, "Session Length Minutes is drawn");
                CollectionAssert.AreEqual(beside, drawn.GetRange(at, Math.Min(beside.Length, drawn.Count - at)));
                for (int index = 1; index < beside.Length; index++)
                {
                    System.Reflection.FieldInfo field = typeof(ProtokitePlaytestSettings).GetField(beside[index], System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    TooltipAttribute tooltip = (TooltipAttribute)Attribute.GetCustomAttribute(field, typeof(TooltipAttribute));
                    Assert.IsNotNull(tooltip, beside[index] + " has a tooltip");
                    StringAssert.DoesNotContain("\n", tooltip.tooltip);
                    Assert.LessOrEqual(tooltip.tooltip.Length, 120, beside[index] + "'s tooltip is one line");
                }
                UnityEngine.RangeAttribute range = (UnityEngine.RangeAttribute)Attribute.GetCustomAttribute(typeof(ProtokitePlaytestSettings).GetField("sessionTimerOpacity",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic), typeof(UnityEngine.RangeAttribute));
                Assert.AreEqual(0.2f, range.min, "Opacity is a slider from 0.2");
                Assert.AreEqual(1f, range.max);
                Assert.IsNotNull(Attribute.GetCustomAttribute(typeof(ProtokitePlaytestSettings).GetField("sessionTimerHideKey",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic), typeof(ProtokitePlaytestKeyFieldAttribute)),
                    "The hide key is set as the form key is, with Detect Key");

                Assert.AreEqual(17.5f, ProtokitePlaytestSessionTimer.FontSizeFor(ProtokitePlaytestSessionTimerSize.Medium), "Medium is the feedback form title's size");
                Assert.Less(ProtokitePlaytestSessionTimer.FontSizeFor(ProtokitePlaytestSessionTimerSize.Small), 17.5f);
                Assert.Greater(ProtokitePlaytestSessionTimer.FontSizeFor(ProtokitePlaytestSessionTimerSize.Large), 17.5f);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(settings);
            }
        }

        [Test]
        public void WhereNothingCanBeDrawnNoSessionTimerIsAndNoHideKeyIsListenedFor()
        {
            UseATestClock();
            _settings.Settings.SessionLengthMinutes = 10f;
            _settings.Settings.SessionTimerHideKey = KeyCode.F8;
            using (FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")))))
            {
                ProtokitePlaytest.Refresh();
                ProtokitePlaytest.Refresh();
                Assert.AreEqual(ProtokitePlaytestStatus.Ready, ProtokitePlaytest.Status, "Precondition: the length counts");
                _now = _now.AddMinutes(1);
                ProtokitePlaytest.Refresh();
                Assert.IsNull(ProtokitePlaytest.SessionTimerForTesting, "Outside Play Mode, as in batch mode, nothing is drawn");
                Assert.IsNull(ProtokitePlaytest.SessionTimerKeyWatcherForTesting);
                _now = _now.AddMinutes(9);
                ProtokitePlaytest.Refresh();
                Assert.IsTrue(ProtokitePlaytest.SessionLengthRanOut, "The length runs out all the same");
            }
        }

        // The session beside the recording, so a later launch uploads the recording rather than delete it

        // Frames and an encoder of the test's own, into the test's own folder.
        private void RecordWithFakes()
        {
            ProtokitePlaytest.RecordingsFolderForTesting = Path.Combine(_folder, "Recordings");
            ProtokitePlaytest.VideoEncoderForTesting = () => new FakeH264Encoder();
            ProtokitePlaytest.VideoFrameSourceForTesting = (settings, format) => new FakeFrameSource();
        }

        private static string SessionFileBesideTheRecording()
        {
            Assert.IsNotNull(ProtokitePlaytest.RecordingRunForTesting, "Precondition: a recording started this launch");
            return Path.Combine(ProtokitePlaytest.RecordingRunForTesting.FolderPath, "session.json");
        }

        [UnityTest]
        public IEnumerator ASessionThatStartsAfterTheRecordingIsSavedBesideItWithoutTheApiKey()
        {
            RecordWithFakes();
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")), ConfigWithVideo)))
            {
                ProtokitePlaytest.Refresh();
                ProtokitePlaytest.UpdateVideo(1.0 / 60.0);
                Assert.IsTrue(ProtokitePlaytest.IsRecordingVideo, "Precondition: recording from the config, before any session");
                string sessionFile = SessionFileBesideTheRecording();
                Assert.IsFalse(File.Exists(sessionFile), "No session yet");

                StartAFlockSession(flock);
                yield return TheStartSettles();
                string saved = File.ReadAllText(sessionFile);
                StringAssert.DoesNotContain("test-key", saved, "Never the API key: a later launch sends its own");
                JObject session = JObject.Parse(saved);
                Assert.AreEqual("pk-1", (string)session["protokite_session_id"]);
                Assert.AreEqual(ProtokitePlaytestSettingsForTests.ProtokiteApiUrl, (string)session["protokite_api_url"]);
                Assert.AreEqual("test-gvid", (string)session["flock_game_version_id"], "The version the session started with, which a later launch uploads under");
                Assert.AreEqual(3, session.Count);
            }
        }

        [UnityTest]
        public IEnumerator ASessionThatStartedBeforeTheRecordingIsSavedWhenTheRecordingStarts()
        {
            RecordWithFakes();
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Ok(StartAnswer("pk-1")), ConfigWithVideo)))
            {
                StartAFlockSession(flock);
                yield return TheStartSettles();
                Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId, "Precondition: the session started first");
                Assert.IsNull(ProtokitePlaytest.RecordingRunForTesting, "Precondition: nothing recorded yet");

                ProtokitePlaytest.UpdateVideo(1.0 / 60.0);
                Assert.IsTrue(ProtokitePlaytest.IsRecordingVideo);
                Assert.AreEqual("pk-1", (string)JObject.Parse(File.ReadAllText(SessionFileBesideTheRecording()))["protokite_session_id"]);
            }
        }

        [UnityTest]
        public IEnumerator AStartQuittingWaitsForIsSavedBesideTheRecording()
        {
            RecordWithFakes();
            HeldStart transport = new HeldStart(Transport(FlockFakeTransport.Ok(StartAnswer("pk-held")), ConfigWithVideo));
            using (FlockTestClient flock = FlockTestClient.Create(new FlockFakeTransport()))
            {
                FlockHttpClient.Configure(transport);
                StartAFlockSession(flock);
                ProtokitePlaytest.UpdateVideo(1.0 / 60.0);
                Assert.IsTrue(ProtokitePlaytest.IsRecordingVideo, "Precondition: recording");
                Assert.AreEqual(ProtokitePlaytestSessionState.Starting, ProtokitePlaytest.SessionState, "Precondition: the start is held");
                string sessionFile = SessionFileBesideTheRecording();

                transport.ReleaseAfter(TimeSpan.FromMilliseconds(300));
                LogAssert.Expect(LogType.Log, new Regex("Protokite session pk-held ended"));
                ProtokitePlaytest.HandleGameQuitting();
                Assert.AreEqual("pk-held", (string)JObject.Parse(File.ReadAllText(sessionFile))["protokite_session_id"],
                    "Saved at quit, so a later launch uploads the recording rather than delete it");
                yield return null;
            }
        }

        [UnityTest]
        public IEnumerator NoSessionIsSavedWhenTheStartFails()
        {
            RecordWithFakes();
            using (FlockTestClient flock = FlockTestClient.Create(Transport(FlockFakeTransport.Status(422, "{}"), ConfigWithVideo)))
            {
                ProtokitePlaytest.Refresh();
                ProtokitePlaytest.UpdateVideo(1.0 / 60.0);
                LogAssert.Expect(LogType.Warning, new Regex("No Protokite session was started"));
                StartAFlockSession(flock);
                yield return TheStartSettles();
                Assert.IsFalse(File.Exists(SessionFileBesideTheRecording()), "Nothing to upload to, so a later launch deletes the recording");
            }
        }

        // Holds the start's answer (and, when asked, every end's) until released; everything else answers at once.
        private sealed class HeldStart : IFlockHttpAdapter
        {
            private readonly TaskCompletionSource<bool> _release = new TaskCompletionSource<bool>();
            private readonly bool _holdEnds;

            public HeldStart(FlockFakeTransport inner, bool holdEnds = false)
            {
                Inner = inner;
                _holdEnds = holdEnds;
            }

            public FlockFakeTransport Inner { get; }

            public void Release() => _release.TrySetResult(true);

            // On a thread of its own, so a busy thread pool cannot hold the release past the quit's three seconds.
            public void ReleaseAfter(TimeSpan delay)
            {
                Thread releasing = new Thread(() =>
                {
                    Thread.Sleep(delay);
                    Release();
                }) { IsBackground = true, Name = "Test session start release" };
                releasing.Start();
            }

            public async Task<FlockHttpResponse> SendAsync(FlockHttpRequest request, CancellationToken cancellationToken)
            {
                bool isEnd = request.Url.EndsWith(EndRoute, StringComparison.Ordinal);
                // A held end ignores cancellation, as a transport might: only quitting's own bound can stop waiting for it.
                if (isEnd && _holdEnds)
                    await Task.Delay(TimeSpan.FromSeconds(30));
                else if (!isEnd && request.Url.Contains(StartRoute))
                    await _release.Task;
                return await Inner.SendAsync(request, cancellationToken);
            }
        }
    }
}
