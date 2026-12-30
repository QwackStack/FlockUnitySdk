using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Flock.Analytics;
using Flock.Auth;
using Flock.Http;
using Flock.Tests.Support;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace Flock.Tests.Editor
{
    /// <summary>The flock_ parameters on every analytics event, app_open and first_launch, and the Send Default Events opt-out.</summary>
    public class FlockDefaultEventsTests
    {
        private IDisposable _consentAside;

        private IDisposable _sessionNumberAside;
        private string _runFolder;
        private string _folder;
        private readonly List<FlockTestClient> _clients = new List<FlockTestClient>();
        private int _savedFirstLaunch;
        private static readonly string FirstLaunchPref = FlockDefaultEvents.FirstLaunchRecordedPrefFor(FlockTestGame.Key);
        private static readonly string LastVersionPref = FlockDefaultEvents.LastAppVersionPrefFor(FlockTestGame.Key);
        private string _savedLastVersion;

        [SetUp]
        public void SetUp()
        {
            _runFolder = FlockAnalyticsLaunches.FolderForTesting;
            _folder = Path.Combine(Path.GetTempPath(), "flock_default_events_" + Guid.NewGuid().ToString("N"));
            FlockAnalyticsLaunches.FolderForTesting = _folder;
            _savedFirstLaunch = PlayerPrefs.GetInt(FirstLaunchPref, 0);
            PlayerPrefs.DeleteKey(FirstLaunchPref);
            _savedLastVersion = PlayerPrefs.HasKey(LastVersionPref) ? PlayerPrefs.GetString(LastVersionPref) : null;
            PlayerPrefs.DeleteKey(LastVersionPref);
            // A consent answer saved on this machine beats Require Explicit Consent.
            _consentAside = FlockTestClient.SetConsentAnswerAside();
            // This machine ran tests before; these start as a new install does.
            _sessionNumberAside = FlockTestClient.SetAside("flock_session_number");
            FlockDeviceIdFile.UseFolderForTesting(_folder);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (FlockTestClient client in _clients)
                client.Dispose();
            _clients.Clear();
            FlockAnalyticsLaunches.FolderForTesting = _runFolder;
            _consentAside?.Dispose();
            _consentAside = null;
            _sessionNumberAside?.Dispose();
            _sessionNumberAside = null;
            FlockDeviceIdFile.UseFolderForTesting(null);
            if (_savedFirstLaunch != 0)
                PlayerPrefs.SetInt(FirstLaunchPref, _savedFirstLaunch);
            else
                PlayerPrefs.DeleteKey(FirstLaunchPref);
            if (_savedLastVersion != null)
                PlayerPrefs.SetString(LastVersionPref, _savedLastVersion);
            else
                PlayerPrefs.DeleteKey(LastVersionPref);
            if (Directory.Exists(_folder))
                Directory.Delete(_folder, true);
        }

        private FlockTestClient Start(FlockFakeTransport transport, Action<Flock.Config.FlockInitConfig> tweak = null)
        {
            transport.Default(request => request.Url.Contains("/" + FlockEndpoints.AnalyticsSessions) && request.Method == "POST"
                ? FlockFakeTransport.Ok("{\"session_id\":\"01K5SERVERSESSION00000001\"}")
                : FlockFakeTransport.Ok("{\"ok\":true}"));
            FlockTestClient h = FlockTestClient.Create(transport, config =>
            {
                config.AnalyticsConfig.SendDefaultEvents = true;
                config.AnalyticsConfig.TrackFps = false;
                tweak?.Invoke(config);
            });
            h.SetReachable(true);
            _clients.Add(h);
            return h;
        }

        private static void Flush(FlockTestClient h) => h.Run(() => h.Client.Analytics.FlushAsync());

        private static List<JObject> Sent(FlockFakeTransport transport) =>
            transport.AllTo(FlockEndpoints.AnalyticsEvents)
                .SelectMany(r => (JArray)JObject.Parse(r.JsonBody)["events"])
                .Cast<JObject>()
                .ToList();

        [Test]
        public void EveryEventCarriesTheFlockParametersAndTheGamesOwnValueIsKept()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport, config => config.AnalyticsConfig.SendDefaultEvents = false);
            h.LoginAs("player-a");
            Dictionary<string, object> mine = new Dictionary<string, object> { { "level", 3 }, { "flock_platform", "mine" } };

            Assert.IsTrue(h.Client.Analytics.TrackEvent("level_start", mine));
            Flush(h);

            JObject properties = (JObject)Sent(transport).Single()["properties"];
            Assert.AreEqual("mine", (string)properties["flock_platform"], "A property the game set keeps its value");
            Assert.AreEqual(SystemInfo.operatingSystem, (string)properties["flock_os"]);
            Assert.AreEqual(SystemInfo.deviceModel, (string)properties["flock_device_model"]);
            Assert.AreEqual(Application.version, (string)properties["flock_app_version"]);
            Assert.AreEqual(FlockSdkVersion.Current, (string)properties["flock_sdk_version"]);
            // A build machine can have no language set.
            if (Application.systemLanguage == SystemLanguage.Unknown)
                Assert.IsNull(properties["flock_language"], "A language the device does not name is left out, never sent empty");
            else
                StringAssert.IsMatch("^[a-z]{2}(-[A-Za-z0-9-]+)?$", (string)properties["flock_language"], "A language tag, as every engine sends it");
            Assert.IsNull(properties["flock_session_number"], "No session runs, so no session number");
            Assert.AreEqual(3, (int)properties["level"]);
            Assert.AreEqual(2, mine.Count, "The game's own dictionary is never changed");
        }

        [Test]
        public void AnEventDuringASessionCarriesItsSessionNumber()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport, config => config.AnalyticsConfig.SendDefaultEvents = false);
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));
            h.Run(() => h.Client.Analytics.StartSessionAsync());

            Assert.IsTrue(h.Client.Analytics.TrackEvent("level_start"));
            Flush(h);

            Assert.AreEqual(h.Client.Session.SessionNumber, (int)Sent(transport).Single()["properties"]["flock_session_number"]);
        }

        [Test]
        public void AppOpenAtEachStartAndFirstLaunchOnlyOnceAnInstall()
        {
            FlockFakeTransport first = new FlockFakeTransport();
            FlockTestClient h = Start(first);
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));
            Flush(h);
            List<JObject> firstEvents = Sent(first);
            CollectionAssert.AreEquivalent(new[] { "app_open", "first_launch" }, firstEvents.Select(e => (string)e["event_name"]).ToArray());
            Assert.IsTrue(firstEvents.All(e => (string)e["player_id"] == "player-a"), "Recorded before sign-in, credited to the player who signed in");
            Assert.IsTrue(firstEvents.All(e => (string)e["event_category"] == "app"));
            Assert.IsTrue(firstEvents.All(e => (string)e["properties"]["flock_sdk_version"] == FlockSdkVersion.Current));
            Assert.AreEqual(1, PlayerPrefs.GetInt(FirstLaunchPref, 0), "Marked once recorded");
            h.Dispose();
            _clients.Remove(h);
            // The test client puts the developer's own value back when it closes; this install has recorded first_launch.
            PlayerPrefs.SetInt(FirstLaunchPref, 1);

            FlockFakeTransport second = new FlockFakeTransport();
            FlockTestClient again = Start(second);
            again.LoginAs("player-a");
            again.Run(() => again.Client.Analytics.InitializeAsync(CancellationToken.None));
            Flush(again);
            CollectionAssert.AreEqual(new[] { "app_open" }, Sent(second).Select(e => (string)e["event_name"]).ToArray(), "first_launch once an install");
        }

        [TestCase("WindowsPlayer", "windows")]
        [TestCase("WindowsEditor", "windows")]
        [TestCase("WSAPlayerX64", "windows")]
        [TestCase("OSXPlayer", "macos")]
        [TestCase("LinuxServer", "linux")]
        [TestCase("Android", "android")]
        [TestCase("IPhonePlayer", "ios")]
        [TestCase("WebGLPlayer", "web")]
        [TestCase("tvOS", "tvos")]
        [TestCase("PS5", "ps5")]
        [TestCase(null, null)]
        public void EachPlatformIsSentInTheWordsEveryEngineUses(string unityName, string sent)
            => Assert.AreEqual(sent, FlockDefaultEvents.PlatformName(unityName));

        [TestCase("English", "en-US", "en-US")]
        [TestCase("Arabic", "en-US", "ar", Description = "The culture is another language's: its region says nothing about this one")]
        [TestCase("ChineseTraditional", "zh-TW", "zh-TW")]
        [TestCase("ChineseTraditional", "", "zh-Hant")]
        [TestCase("Filipino", "fil-PH", null)]
        [TestCase("Unknown", "en-US", null)]
        [TestCase(null, "en-US", null)]
        public void TheLanguageIsSentAsATagWithTheDevicesRegion(string unityName, string culture, string sent)
            => Assert.AreEqual(sent, FlockDefaultEvents.LanguageTag(unityName, culture));

        [Test]
        public void EveryLanguageUnityNamesHasATag()
        {
            foreach (string name in Enum.GetNames(typeof(SystemLanguage)).Where(name => name != "Unknown" && name != "Hugarian"))
                Assert.IsNotNull(FlockDefaultEvents.LanguageTag(name, ""), name);
        }

        // The first version with first_launch must not count everyone who already plays as a new install.
        [TestCase("session")]
        [TestCase("consent")]
        [TestCase("device")]
        public void AGameThatRanHereBeforeIsNotCountedAsANewInstall(string trace)
        {
            if (trace == "session")
                PlayerPrefs.SetInt("flock_session_number", 4);
            else if (trace == "consent")
                new FlockConsentStore().Save(true);
            else
                FlockDeviceIdFile.Read(_ => { });
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport);
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));
            Flush(h);

            CollectionAssert.AreEqual(new[] { "app_open" }, Sent(transport).Select(e => (string)e["event_name"]).ToArray());
            Assert.AreEqual(1, PlayerPrefs.GetInt(FirstLaunchPref, 0), "And never later");
        }

        [Test]
        public void AFirstLaunchThatCouldNotBeRecordedIsRecordedByTheNextLaunch()
        {
            // With no event queue, and nobody signed in before the game closes.
            FlockTestClient first = Start(new FlockFakeTransport(), config => config.AnalyticsConfig.CacheFailedEvents = false);
            int owed = PlayerPrefs.GetInt(FirstLaunchPref, 0);
            first.Dispose();
            _clients.Remove(first);
            // The test client puts the developer's own values back when it closes; this launch left these.
            PlayerPrefs.SetInt(FirstLaunchPref, owed);
            PlayerPrefs.SetInt("flock_session_number", 1);

            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport);
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));
            Flush(h);

            CollectionAssert.AreEquivalent(new[] { "app_open", "first_launch" }, Sent(transport).Select(e => (string)e["event_name"]).ToArray());
            Assert.AreEqual(1, PlayerPrefs.GetInt(FirstLaunchPref, 0));
        }

        [Test]
        public void TheLanguageIsTheOneTheLaunchStartedWith()
        {
            System.Globalization.CultureInfo before = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("en-GB");
                FlockFakeTransport transport = new FlockFakeTransport();
                FlockTestClient h = Start(transport);
                h.LoginAs("player-a");
                // As many games do, to read and write numbers one way.
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
                h.Client.Analytics.TrackEvent("level_done");
                Flush(h);

                Assert.AreEqual(FlockDefaultEvents.LanguageTag(Application.systemLanguage.ToString(), "en-GB"),
                    (string)Sent(transport).Single(e => (string)e["event_name"] == "level_done")["properties"]["flock_language"]);
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = before;
            }
        }

        [Test]
        public void ASessionStartSaysTheSdkVersionAndWhatEarlierLaunchesLeftUnsent()
        {
            DateTime before = DateTime.UtcNow.AddSeconds(-1);
            FlockTestClient earlier = Start(new FlockFakeTransport(), config => config.AnalyticsConfig.SendDefaultEvents = false);
            earlier.LoginAs("player-a");
            earlier.Client.Analytics.TrackEvent("left_one");
            earlier.Client.Analytics.TrackEvent("left_two");
            earlier.Client.Analytics.LogDiagnosticEvent("left_log");
            earlier.Dispose();
            _clients.Remove(earlier);

            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport, config =>
            {
                config.AnalyticsConfig.SendDefaultEvents = false;
                config.AnalyticsConfig.AutoStartSession = true;
            });
            h.Client.Analytics.TrackEvent("of_this_launch");
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));

            JObject start = SessionStarts(transport).Single();
            Assert.AreEqual(FlockSdkVersion.Current, (string)start["sdk_version"]);
            Assert.AreEqual(2, (int)start["pending"]["events"], "The earlier launch's two, not this one's");
            Assert.AreEqual(1, (int)start["pending"]["log_events"]);
            Assert.AreEqual(0, (int)start["pending"]["session_ends"]);
            DateTime oldest = DateTime.Parse((string)start["pending"]["oldest_at"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
            Assert.That(oldest, Is.GreaterThan(before).And.LessThanOrEqualTo(DateTime.UtcNow));

            h.Run(() => h.Client.Analytics.StartSessionAsync());
            Assert.IsNull(SessionStarts(transport).Last()["pending"], "Left out once everything was sent");
        }

        private static List<JObject> SessionStarts(FlockFakeTransport transport) =>
            transport.AllTo(FlockEndpoints.AnalyticsSessions).Where(r => r.Method == "POST")
                .Select(r => Newtonsoft.Json.JsonConvert.DeserializeObject<JObject>(r.JsonBody, new Newtonsoft.Json.JsonSerializerSettings { DateParseHandling = Newtonsoft.Json.DateParseHandling.None }))
                .ToList();

        [Test]
        public void LaunchEventsWaitingForASignInAreForgottenWhenConsentIsWithdrawn()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport, config => config.AnalyticsConfig.CacheFailedEvents = false);
            h.Client.Analytics.SetConsent(false);
            System.Threading.Thread.Sleep(30);
            DateTime givenAgain = DateTime.UtcNow;
            h.Client.Analytics.SetConsent(true);
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));

            foreach (string name in new[] { "app_open", "first_launch" })
            {
                string sentAt = transport.AllTo(FlockEndpoints.AnalyticsEvents).Select(r => r.JsonBody).Single(body => body.Contains("\"" + name + "\""));
                string timestamp = System.Text.RegularExpressions.Regex.Match(sentAt, "\"timestamp\":\"([^\"]+)\"").Groups[1].Value;
                DateTime recorded = DateTime.Parse(timestamp, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
                Assert.That(recorded, Is.GreaterThanOrEqualTo(givenAgain), name + " is recorded again, not kept from before the withdrawal");
            }
        }

        [Test]
        public void WithoutConsentAtStartTheLaunchEventsAreRecordedOnlyOnceConsentIsGiven()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport, config => config.AnalyticsConfig.RequireExplicitConsent = true);
            h.LoginAs("player-a");
            Assert.AreEqual(0, PlayerPrefs.GetInt(FirstLaunchPref, 0), "Nothing recorded before consent");

            h.Client.Analytics.SetConsent(true);
            h.Client.Analytics.SetConsent(false);
            h.Client.Analytics.SetConsent(true);
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));
            Flush(h);

            CollectionAssert.AreEquivalent(new[] { "app_open", "first_launch" }, Sent(transport).Select(e => (string)e["event_name"]).ToArray(),
                "Recorded when consent is given, once a launch however often it is given");
        }

        [Test]
        public void WithNoEventQueueTheLaunchEventsWaitForTheSignIn()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport, config => config.AnalyticsConfig.CacheFailedEvents = false);
            Assert.AreEqual(0, transport.CountTo(FlockEndpoints.AnalyticsEvents), "Nobody to send them for yet");
            Assert.AreNotEqual(1, PlayerPrefs.GetInt(FirstLaunchPref, 0), "first_launch is marked only once it went out");

            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));

            List<JObject> sent = Sent(transport);
            CollectionAssert.AreEquivalent(new[] { "app_open", "first_launch" }, sent.Select(e => (string)e["event_name"]).ToArray());
            Assert.IsTrue(sent.All(e => (string)e["player_id"] == "player-a"));
            Assert.AreEqual(1, PlayerPrefs.GetInt(FirstLaunchPref, 0));
        }

        [Test]
        public void LaunchEventsWaitingForTheSignInAreErasedWithTheLocalData()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport, config => config.AnalyticsConfig.CacheFailedEvents = false);
            h.Client.Analytics.EraseLocalAnalyticsData();

            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));

            Assert.AreEqual(0, transport.CountTo(FlockEndpoints.AnalyticsEvents));
        }

        [Test]
        public void TheFirstStartRemembersTheAppVersionWithoutAnUpdate()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport);
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));
            Flush(h);

            Assert.IsFalse(Sent(transport).Any(e => (string)e["event_name"] == "app_update"));
            Assert.AreEqual(Application.version, PlayerPrefs.GetString(LastVersionPref));
        }

        [Test]
        public void AStartOnAnotherAppVersionRecordsAppUpdateOnceWithThePreviousVersion()
        {
            PlayerPrefs.SetString(LastVersionPref, "0.0.1-older");
            FlockFakeTransport first = new FlockFakeTransport();
            FlockTestClient h = Start(first);
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));
            Flush(h);

            JObject update = Sent(first).Single(e => (string)e["event_name"] == "app_update");
            Assert.AreEqual("app", (string)update["event_category"]);
            Assert.AreEqual("0.0.1-older", (string)update["properties"]["previous_app_version"]);
            Assert.AreEqual(Application.version, (string)update["properties"]["flock_app_version"]);
            Assert.AreEqual(Application.version, PlayerPrefs.GetString(LastVersionPref), "Remembered once recorded");
            h.Dispose();
            _clients.Remove(h);
            PlayerPrefs.SetString(LastVersionPref, Application.version);

            FlockFakeTransport second = new FlockFakeTransport();
            FlockTestClient again = Start(second);
            again.LoginAs("player-a");
            again.Run(() => again.Client.Analytics.InitializeAsync(CancellationToken.None));
            Flush(again);
            Assert.IsFalse(Sent(second).Any(e => (string)e["event_name"] == "app_update"), "Once an update");
        }

        [Test]
        public void AScreenViewIsRecordedAsScreenViewAndCountedInTheSession()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport, config => config.AnalyticsConfig.AutoStartSession = true);
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));

            h.Client.Analytics.RecordScreenView("MainMenu");
            h.Client.Analytics.RecordScreenView(" ");
            Flush(h);

            JObject view = Sent(transport).Single(e => (string)e["event_name"] == "screen_view");
            Assert.AreEqual("screen", (string)view["event_category"]);
            Assert.AreEqual("MainMenu", (string)view["properties"]["screen_name"]);
            Assert.AreEqual(h.Client.Session.SessionNumber, (int)view["properties"]["flock_session_number"]);
            Assert.AreEqual(1, h.Client.Session.ScreensViewed, "Still counted in the session; one with no name is neither");
        }

        [Test]
        public void WithSendDefaultEventsOffAScreenViewIsOnlyCounted()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport, config =>
            {
                config.AnalyticsConfig.SendDefaultEvents = false;
                config.AnalyticsConfig.AutoStartSession = true;
            });
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));

            h.Client.Analytics.RecordScreenView("MainMenu");
            Flush(h);

            Assert.IsFalse(Sent(transport).Any(e => (string)e["event_name"] == "screen_view"));
            Assert.AreEqual(1, h.Client.Session.ScreensViewed);
        }

        [Test]
        public void ASessionRecoveredAfterAnUpdateCarriesTheVersionsItRanOn()
        {
            FlockLaunchFolder ended = FlockLaunchFolder.Create(FlockTestGame.LaunchesFolderIn(_folder));
            File.WriteAllText(Path.Combine(ended.Path, FlockAnalyticsLaunches.SessionStateFileName),
                "{\"session_id\":\"s-old\",\"player_id\":\"player-a\",\"session_number\":7,\"start_time_utc\":\"2026-11-12T10:00:00Z\"," +
                "\"duration_seconds\":40,\"is_active\":true,\"device_info\":{\"platform\":\"Android\",\"app_version\":\"0.9.0\",\"sdk_version\":\"1.90.0\"}}");
            ended.Dispose();
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport);
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));
            Flush(h);

            JObject properties = (JObject)Sent(transport).Single(e => (string)e["event_name"] == "session_end")["properties"];
            Assert.AreEqual("unexpected_exit", (string)properties["reason"]);
            Assert.AreEqual("0.9.0", (string)properties["flock_app_version"], "The build the session ran on, not this launch's");
            Assert.AreEqual("1.90.0", (string)properties["flock_sdk_version"]);
            Assert.AreEqual("android", (string)properties["flock_platform"], "The same word on every engine");
            Assert.AreEqual(7, (int)properties["flock_session_number"]);
        }

        [Test]
        public void SendDefaultEventsOffRecordsNoneOfTheSdksEventsButKeepsTheParameters()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport, config =>
            {
                config.AnalyticsConfig.SendDefaultEvents = false;
                config.AnalyticsConfig.AutoStartSession = true;
            });
            h.LoginAs("player-a");
            h.Run(() => h.Client.Analytics.InitializeAsync(CancellationToken.None));
            Assert.IsTrue(h.Client.Analytics.TrackEvent("level_start"));
            h.Run(() => h.Client.Analytics.EndSessionAsync());
            Flush(h);

            List<JObject> sent = Sent(transport);
            CollectionAssert.AreEqual(new[] { "level_start" }, sent.Select(e => (string)e["event_name"]).ToArray());
            Assert.AreEqual(FlockSdkVersion.Current, (string)sent[0]["properties"]["flock_sdk_version"]);
            Assert.AreEqual(1, transport.AllTo(FlockEndpoints.AnalyticsSessions).Count(r => r.Method == "PATCH"), "The session itself still reaches the server");
        }

        [TestCase("app_open")]
        [TestCase("first_launch")]
        [TestCase("app_update")]
        [TestCase("screen_view")]
        [TestCase("store_purchase")]
        [TestCase("session_end")]
        public void TheSdksOwnEventNamesAreRefusedToTheGame(string name)
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            FlockTestClient h = Start(transport, config => config.AnalyticsConfig.SendDefaultEvents = false);
            h.LoginAs("player-a");

            Assert.IsFalse(h.Client.Analytics.TrackEvent(name));
            Assert.IsTrue(h.Logger.Warnings.Exists(line => line.Contains("'" + name + "' is reserved")), string.Join(" | ", h.Logger.Warnings));
        }
    }
}
