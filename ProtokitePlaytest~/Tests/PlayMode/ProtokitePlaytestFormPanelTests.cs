using System;
using System.Collections;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using Flock;
using Flock.Http;
using Flock.Tests.Support;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Cursor = UnityEngine.Cursor;
using Object = UnityEngine.Object;

namespace Protokite.Playtest.Tests
{
    /// <summary>The feedback form as the driver draws it, filled in and sent through its own controls. Needs a windowed editor.</summary>
    public class ProtokitePlaytestFormPanelTests
    {
        private const string ConfigRoute = "/game/sdk/playtest-config";
        private const string FormRoute = "/game/sdk/feedback-form";
        private const string StartRoute = "/game/sdk/playtest-session";
        private const string EndRoute = "/end";

        private const string FormJson =
            "{\"id\":\"form-1\",\"test_id\":\"t\",\"game_id\":\"g\",\"title\":\"How was this playtest?\",\"description\":\"Tell the studio.\",\"is_published\":true,\"fields\":["
            + "{\"id\":\"title\",\"type\":\"text\",\"label\":\"Short title\",\"required\":true,\"help_text\":null,\"options\":[]},"
            + "{\"id\":\"rating\",\"type\":\"rating\",\"label\":\"How was this session?\",\"required\":true,\"help_text\":null,\"options\":[]},"
            + "{\"id\":\"steps\",\"type\":\"textarea\",\"label\":\"Steps to reproduce\",\"required\":false,\"help_text\":\"What you did first.\",\"options\":[]}],"
            + "\"created_at\":\"2026-09-29T10:00:00\",\"updated_at\":\"2026-09-29T10:00:00\"}";

        private static string Config(bool form) =>
            "{\"result\":{\"session_started_event\":\"session_started\",\"test_id\":\"t\",\"flock_game_version_id\":\"test-gvid\",\"features\":{},\"form\":"
            + (form ? FormJson : "null") + "}}";

        private const string Stored = "{\"error\":{\"code\":null},\"result\":{\"id\":\"resp-1\"}}";

        private ProtokitePlaytestSettings _settings;
        private bool _wasEnabled;
        private string _oldUrl;
        private KeyCode _oldKey;
        private bool _oldPause;
        private float _oldSessionLength;
        private bool _oldShowTimer;
        private ProtokitePlaytestSessionTimerPosition _oldTimerPosition;
        private ProtokitePlaytestSessionTimerSize _oldTimerSize;
        private float _oldTimerOpacity;
        private KeyCode _oldTimerHideKey;
        private Texture2D[] _oldLogos;
        private Texture2D _oldFooterLogo;
        private string _folder;
        private string _formsBefore;
        private ProtokitePlaytestConsentForPlayModeTests _consent;
        private FlockTestClient _flock;
        private float _timeScaleBefore;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            if (Application.isBatchMode)
                Assert.Ignore("A batchmode editor draws nothing, so there is no form to fill in; run the PlayMode tests in a windowed editor.");
            foreach (ProtokitePlaytestDriver driver in Resources.FindObjectsOfTypeAll<ProtokitePlaytestDriver>())
                Object.Destroy(driver.gameObject);
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
            yield return null;

            _settings = ProtokitePlaytestSettings.Load();
            if (_settings == null)
                Assert.Ignore("This project has no playtest settings; create them with Protokite > Playtest > Settings.");
            _wasEnabled = _settings.PlaytestingEnabled;
            _oldUrl = _settings.ProtokiteApiUrl;
            _oldKey = _settings.FeedbackFormKey;
            _oldPause = _settings.PauseTheGameWhileTheFormIsOpen;
            _oldSessionLength = _settings.SessionLengthMinutes;
            _oldShowTimer = _settings.ShowSessionTimer;
            _oldTimerPosition = _settings.SessionTimerPosition;
            _oldTimerSize = _settings.SessionTimerSize;
            _oldTimerOpacity = _settings.SessionTimerOpacity;
            _oldTimerHideKey = _settings.SessionTimerHideKey;
            _oldLogos = _settings.FeedbackFormLogos;
            _oldFooterLogo = _settings.FeedbackFormFooterLogo;
            _timeScaleBefore = Time.timeScale;
            _settings.PlaytestingEnabled = true;
            _settings.ProtokiteApiUrl = "http://protokite.test";
            _settings.FeedbackFormKey = KeyCode.F9;
            _settings.PauseTheGameWhileTheFormIsOpen = false;
            _settings.SessionLengthMinutes = 0f;
            _settings.ShowSessionTimer = true;
            _settings.SessionTimerPosition = ProtokitePlaytestSessionTimerPosition.TopCenter;
            _settings.SessionTimerSize = ProtokitePlaytestSessionTimerSize.Medium;
            _settings.SessionTimerOpacity = 1f;
            _settings.SessionTimerHideKey = KeyCode.None;
            _settings.FeedbackFormLogos = new Texture2D[0];
            _settings.FeedbackFormFooterLogo = null;
            _consent = new ProtokitePlaytestConsentForPlayModeTests(_settings);
            ProtokitePlaytest.ResetForNewLaunch();
            _folder = Path.Combine(Path.GetTempPath(), "protokite_form_panel_" + Guid.NewGuid().ToString("N"));
            ProtokitePlaytest.DeviceIdFilePathForTesting = Path.Combine(_folder, "device_id.txt");
            ProtokitePlaytest.RecordingsFolderForTesting = Path.Combine(_folder, "Recordings");
            _formsBefore = ProtokitePlaytest.FeedbackFormsFolderForTesting;
            ProtokitePlaytest.FeedbackFormsFolderForTesting = Path.Combine(_folder, "FeedbackForms");
            ProtokitePlaytestDriver.StartWithTheGame();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (ProtokitePlaytestDriver driver in Resources.FindObjectsOfTypeAll<ProtokitePlaytestDriver>())
                Object.Destroy(driver.gameObject);
            _flock?.Dispose();
            _flock = null;
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
            FlockHttpClient.Configure(TimeSpan.FromSeconds(30));
            // Waited for before the reset, which forgets the pass after 5 s; judged once everything else is put back.
            bool passEnded = ProtokitePlaytest.WaitForEarlierRecordingsForTesting(TimeSpan.FromSeconds(30));
            ProtokitePlaytest.ResetForNewLaunch();
            Time.timeScale = _timeScaleBefore;
            ProtokitePlaytest.DeviceIdFilePathForTesting = null;
            ProtokitePlaytest.RecordingsFolderForTesting = null;
            ProtokitePlaytest.FeedbackFormsFolderForTesting = _formsBefore;
            ProtokitePlaytest.ClockForTesting = null;
            _consent?.Dispose();
            _consent = null;
            if (_settings != null)
            {
                _settings.PlaytestingEnabled = _wasEnabled;
                _settings.ProtokiteApiUrl = _oldUrl;
                _settings.FeedbackFormKey = _oldKey;
                _settings.PauseTheGameWhileTheFormIsOpen = _oldPause;
                _settings.SessionLengthMinutes = _oldSessionLength;
                _settings.ShowSessionTimer = _oldShowTimer;
                _settings.SessionTimerPosition = _oldTimerPosition;
                _settings.SessionTimerSize = _oldTimerSize;
                _settings.SessionTimerOpacity = _oldTimerOpacity;
                _settings.SessionTimerHideKey = _oldTimerHideKey;
                _settings.FeedbackFormLogos = _oldLogos;
                _settings.FeedbackFormFooterLogo = _oldFooterLogo;
            }
            Assert.IsTrue(passEnded, "The finishing pass ended before its folder is deleted");
            try
            {
                if (_folder != null && Directory.Exists(_folder))
                    Directory.Delete(_folder, true);
            }
            catch (IOException)
            {
            }
        }

        private IEnumerator ThePlaytestLoads(bool withForm = true)
        {
            _flock = FlockTestClient.Create(new FlockFakeTransport()
                .On(FormRoute, FlockFakeTransport.Ok(Stored))
                .On(ConfigRoute, FlockFakeTransport.Ok(Config(withForm))));
            yield return Until(() => ProtokitePlaytest.Status == ProtokitePlaytestStatus.Ready, "The playtest loads");
        }

        private static IEnumerator Until(Func<bool> done, string what, float seconds = 5f)
        {
            DateTime until = DateTime.UtcNow.AddSeconds(seconds);
            while (!done() && DateTime.UtcNow < until)
                yield return null;
            Assert.IsTrue(done(), what + $" within {seconds} s");
        }

        // Send and Close ignore a press in the form's first moment.
        private static IEnumerator ReadTheForm()
        {
            DateTime until = DateTime.UtcNow.AddSeconds(ProtokitePlaytestPanel.SecondsBeforeAnAnswerCounts + 0.2);
            while (DateTime.UtcNow < until)
                yield return null;
        }

        private static VisualElement Form()
        {
            Assert.IsNotNull(ProtokitePlaytest.FeedbackFormForTesting, "Precondition: the form is on screen");
            return ProtokitePlaytest.FeedbackFormForTesting.Root;
        }

        // The way a keyboard or pad presses a focused button: the button's own click runs.
        private static void Press(string buttonName)
        {
            Button button = Form().Q<Button>(buttonName);
            Assert.IsNotNull(button, "A button named " + buttonName);
            using (NavigationSubmitEvent submit = NavigationSubmitEvent.GetPooled())
            {
                submit.target = button;
                button.SendEvent(submit);
            }
        }

        private static void Key(VisualElement target, KeyCode key, char character = '\0')
        {
            using (KeyDownEvent down = KeyDownEvent.GetPooled(character, key, EventModifiers.None))
            {
                down.target = target;
                target.SendEvent(down);
            }
        }

        private string[] Waiting()
        {
            string forms = ProtokitePlaytest.FeedbackFormsFolderForTesting;
            return Directory.Exists(forms) ? Directory.GetFiles(forms, "*.json") : new string[0];
        }

        [UnityTest]
        public IEnumerator TheFormIsDrawnFromTheConfigAndWhatIsTypedIsWhatIsSent()
        {
            yield return ThePlaytestLoads();
            Assert.IsTrue(ProtokitePlaytest.OpenFeedbackForm());
            Assert.IsTrue(ProtokitePlaytest.IsFeedbackFormOpen);
            yield return null;

            VisualElement form = Form();
            Label heading = form.Q<Label>();
            Assert.AreEqual("How was this playtest?", heading.text);
            Assert.IsNotNull(heading.resolvedStyle.unityFontDefinition.font ?? (Object)heading.resolvedStyle.unityFontDefinition.fontAsset, "The text has a font; no theme gives one");
            TextField title = form.Q<TextField>(ProtokitePlaytestFormView.AnswerName("title"));
            VisualElement box = title.Q(className: TextField.inputUssClassName);
            Assert.Greater(box.layout.width, 100f, "The box a player types into takes room: with no theme it had none, and a click missed it (measured)");
            Assert.Greater(box.layout.height, 10f);

            Assert.IsNotNull(form.Q<Button>(ProtokitePlaytestFormView.ChoiceName("rating", 4)), "A rating offers one to five");
            Assert.IsNull(form.Q<Button>(ProtokitePlaytestFormView.ChoiceName("rating", 5)), "And no sixth, which the server refuses");

            title.value = "It crashed on level two";
            form.Q<TextField>(ProtokitePlaytestFormView.AnswerName("steps")).value = "Jump twice";
            Press(ProtokitePlaytestFormView.ChoiceName("rating", 2));
            yield return ReadTheForm();
            Press(ProtokitePlaytestFormView.SendButtonName);
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen, "Sent, so closed: nothing for the player to wait for");
            yield return Until(() => _flock.Transport.CountTo(FormRoute) == 1 && Waiting().Length == 0, "The form went");
            JObject answers = (JObject)JObject.Parse(_flock.Transport.LastTo(FormRoute).JsonBody)["answers"];
            Assert.AreEqual("It crashed on level two", (string)answers["title"]);
            Assert.AreEqual(3, (int)answers["rating"]);
            Assert.AreEqual("Jump twice", (string)answers["steps"]);
        }

        [UnityTest]
        public IEnumerator TheFormIsASquareCardOfItsOwnColourOnTheGameAsItIs()
        {
            yield return ThePlaytestLoads();
            Assert.IsTrue(ProtokitePlaytest.OpenFeedbackForm());
            yield return null;
            VisualElement card = Form().parent;
            Assert.AreEqual(413f, card.layout.width, 1f, "The card's width, in points at a 1280x720 screen");
            Assert.AreEqual(0f, card.resolvedStyle.borderTopLeftRadius, "Square corners");
            Assert.AreEqual(new Color32(57, 63, 75, 240), (Color32)card.resolvedStyle.backgroundColor, "The form's own card colour");
            Assert.AreEqual(0f, card.parent.resolvedStyle.backgroundColor.a, "The game around the form is not dimmed");
        }

        [UnityTest]
        public IEnumerator TheLogosFollowTheSettingsEachTimeTheFormOpens()
        {
            yield return ThePlaytestLoads();
            Assert.IsTrue(ProtokitePlaytest.OpenFeedbackForm());
            yield return null;
            Assert.IsNull(Form().Q(ProtokitePlaytestFormView.LogoRowName), "No logos set, no row");
            VisualElement poweredByQwacks = Form().Q(ProtokitePlaytestFormView.FooterLogoName);
            Assert.IsNotNull(poweredByQwacks, "No footer logo set, Powered by Qwacks drawn");
            Assert.AreEqual(ProtokitePlaytest.PoweredByQwacksResource, poweredByQwacks.resolvedStyle.backgroundImage.texture.name);
            ProtokitePlaytest.CloseFeedbackForm();

            Texture2D logo = new Texture2D(120, 40);
            Texture2D footerLogo = new Texture2D(100, 20);
            try
            {
                _settings.FeedbackFormLogos = new[] { logo };
                _settings.FeedbackFormFooterLogo = footerLogo;
                Assert.IsTrue(ProtokitePlaytest.OpenFeedbackForm());
                yield return null;
                VisualElement row = Form().Q(ProtokitePlaytestFormView.LogoRowName);
                Assert.IsNotNull(row);
                Assert.AreEqual(1, row.childCount);
                Assert.AreEqual(_settings.FeedbackFormLogoHeight * 3f, row[0].layout.width, 1f, "Drawn three times as wide as tall, like its image");
                VisualElement footer = Form().Q(ProtokitePlaytestFormView.FooterLogoName);
                Assert.IsNotNull(footer);
                Assert.AreEqual(_settings.FeedbackFormFooterLogoHeight * 5f, footer.layout.width, 1f, "Five times as wide as tall, like its image");
                Rect form = Form().worldBound;
                Rect close = Form().Q<Button>(ProtokitePlaytestFormView.CloseButtonName).worldBound;
                Rect send = Form().Q<Button>(ProtokitePlaytestFormView.SendButtonName).worldBound;
                Assert.AreEqual(form.xMin, footer.worldBound.xMin, 1f, "At the form's left edge");
                Assert.Less(form.yMax - footer.worldBound.yMax, close.height, "At the form's bottom, beside the buttons");
                Assert.AreEqual(form.xMax, send.xMax, 1f, "Send stays at the right");
                Assert.Greater(close.xMin, footer.worldBound.xMax, "Close is right of it");
                ProtokitePlaytest.CloseFeedbackForm();
            }
            finally
            {
                Object.Destroy(logo);
                Object.Destroy(footerLogo);
            }
        }

        [UnityTest]
        public IEnumerator ProblemsAreShownOnceSendingIsTriedAndTheFormStaysOpen()
        {
            yield return ThePlaytestLoads();
            ProtokitePlaytest.OpenFeedbackForm();
            yield return ReadTheForm();
            Press(ProtokitePlaytestFormView.SendButtonName);
            yield return null;
            Assert.IsTrue(ProtokitePlaytest.IsFeedbackFormOpen);
            Label problem = Form().Q<Label>(ProtokitePlaytestFormView.ProblemName("title"));
            Assert.AreEqual(DisplayStyle.Flex, problem.resolvedStyle.display);
            Assert.AreEqual(0, Waiting().Length);
        }

        [UnityTest]
        public IEnumerator APressTheMomentTheFormAppearsDoesNothing()
        {
            yield return ThePlaytestLoads();
            ProtokitePlaytest.OpenFeedbackForm();
            Press(ProtokitePlaytestFormView.CloseButtonName);
            Assert.IsTrue(ProtokitePlaytest.IsFeedbackFormOpen, "A player still clicking at the game did not mean it");
            yield return ReadTheForm();
            Press(ProtokitePlaytestFormView.CloseButtonName);
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen);
        }

        // Focuses the field, gives it text as typing would, and presses Escape in it; what the field holds afterwards.
        private static IEnumerator TypeThenEscape(TextField field, string text)
        {
            field.Focus();
            yield return null;
            VisualElement focused = (VisualElement)field.panel.focusController.focusedElement;
            Assert.IsNotNull(focused, "Precondition: the field has focus");
            field.value = text;
            yield return null;
            Key(focused, KeyCode.Escape);
            yield return null;
        }

        [UnityTest]
        public IEnumerator EscapeLeavesATextFieldWithoutPuttingBackWhatItHeld()
        {
            yield return ThePlaytestLoads();
            ProtokitePlaytest.OpenFeedbackForm();
            yield return null;

            // The control: a field on the same panel but outside the form, where Escape does what Unity makes it do.
            TextField outside = new TextField { name = "control" };
            // Above the panel's root, so it takes no font from it; on Unity 2021.3 a field with none throws as it draws its cursor (measured).
            outside.style.unityFontDefinition = Form().resolvedStyle.unityFontDefinition;
            Form().panel.visualTree.Add(outside);
            yield return TypeThenEscape(outside, "abc");
            if (outside.value != "")
            {
                outside.RemoveFromHierarchy();
                Assert.Ignore("This editor does not deliver key presses to a text field (its Game view may not have focus), so Escape's revert cannot be shown here; it is measured in players.");
            }

            TextField title = Form().Q<TextField>(ProtokitePlaytestFormView.AnswerName("title"));
            yield return TypeThenEscape(title, "abc");
            Assert.AreEqual("abc", title.value, "Escape only leaves the field");
            Assert.AreEqual("abc", ProtokitePlaytest.FeedbackFormForTesting.Answers.GetText("title"));
            Assert.IsTrue(ProtokitePlaytest.IsFeedbackFormOpen);
            outside.RemoveFromHierarchy();
        }

        [UnityTest]
        public IEnumerator AnswersLeftUnsentComeBackWhenTheFormOpensAgainAndSendingClearsThem()
        {
            yield return ThePlaytestLoads();
            ProtokitePlaytest.OpenFeedbackForm();
            yield return null;
            Form().Q<TextField>(ProtokitePlaytestFormView.AnswerName("title")).value = "half written";
            Assert.IsTrue(ProtokitePlaytest.CloseFeedbackForm());
            Assert.AreEqual(0, Waiting().Length, "Closing sends nothing");

            ProtokitePlaytest.OpenFeedbackForm();
            yield return null;
            Assert.AreEqual("half written", Form().Q<TextField>(ProtokitePlaytestFormView.AnswerName("title")).value);
            Press(ProtokitePlaytestFormView.ChoiceName("rating", 0));
            yield return ReadTheForm();
            Press(ProtokitePlaytestFormView.SendButtonName);
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen);

            ProtokitePlaytest.OpenFeedbackForm();
            yield return null;
            Assert.AreEqual("", Form().Q<TextField>(ProtokitePlaytestFormView.AnswerName("title")).value, "What was sent is not offered again");
        }

        // The next player may be somebody else: whoever is asked again, or plays the next session, finds an empty form.
        [UnityTest]
        public IEnumerator AskingForConsentAgainForgetsAnswersLeftUnsent([Values] bool whileTheFormIsOpen)
        {
            yield return ThePlaytestLoads();
            ProtokitePlaytest.OpenFeedbackForm();
            yield return null;
            Form().Q<TextField>(ProtokitePlaytestFormView.AnswerName("title")).value = "the last player's words";
            if (whileTheFormIsOpen)
            {
                ProtokitePlaytest.AskForPlaytestConsent();
                Assert.AreEqual("the last player's words", Form().Q<TextField>(ProtokitePlaytestFormView.AnswerName("title")).value, "The open form is theirs until it closes");
                ProtokitePlaytest.CloseFeedbackForm();
            }
            else
            {
                ProtokitePlaytest.CloseFeedbackForm();
                Assert.IsTrue(ProtokitePlaytest.AskForPlaytestConsent());
            }
            Assert.IsTrue(ProtokitePlaytest.SetPlaytestConsent(ProtokitePlaytestConsentChoice.VideoAndPlayData));
            yield return Until(() => ProtokitePlaytest.CanOpenFeedbackForm, "The form can open");
            Assert.IsTrue(ProtokitePlaytest.OpenFeedbackForm());
            yield return null;
            Assert.AreEqual("", Form().Q<TextField>(ProtokitePlaytestFormView.AnswerName("title")).value);
        }

        [UnityTest]
        public IEnumerator ManyLogosStayInOneRowInsideTheForm()
        {
            yield return ThePlaytestLoads();
            Texture2D logo = new Texture2D(400, 40);
            try
            {
                _settings.FeedbackFormLogos = new[] { logo, logo, logo, logo };
                Assert.IsTrue(ProtokitePlaytest.OpenFeedbackForm());
                yield return null;
                yield return null;
                VisualElement row = Form().Q(ProtokitePlaytestFormView.LogoRowName);
                Assert.AreEqual(4, row.childCount);
                // Each edge is laid out on a whole pixel, so a height is up to a pixel from the image's own; in a small window a pixel is over a point.
                float aPixel = row.panel.visualTree.layout.height / Screen.height;
                for (int i = 0; i < 4; i++)
                {
                    Assert.AreEqual(row[0].worldBound.y, row[i].worldBound.y, 0.5f, "On one row");
                    Assert.LessOrEqual(row[i].worldBound.xMax, row.worldBound.xMax + 0.5f, "Inside it");
                    Assert.AreEqual(row[i].layout.width / 10f, row[i].layout.height, aPixel, "In its own shape");
                }
                ProtokitePlaytest.CloseFeedbackForm();
            }
            finally
            {
                Object.Destroy(logo);
            }
        }

        // Flock restarts while the form is open: the new client fetches the config again, held here until released.
        private FlockFakeTransport RestartFlockWithTheConfigHeld()
        {
            _flock.Dispose();
            FlockFakeTransport transport = new FlockFakeTransport()
                .On(FormRoute, FlockFakeTransport.Ok(Stored))
                .On(ConfigRoute, FlockFakeTransport.Ok(Config(true)));
            transport.GateNext(ConfigRoute);
            _flock = FlockTestClient.Create(transport);
            return transport;
        }

        [UnityTest]
        public IEnumerator AnswersLeftUnsentComeBackAfterAFlockRestart()
        {
            yield return ThePlaytestLoads();
            ProtokitePlaytest.OpenFeedbackForm();
            yield return null;
            Form().Q<TextField>(ProtokitePlaytestFormView.AnswerName("title")).value = "typed before the restart";
            FlockFakeTransport transport = RestartFlockWithTheConfigHeld();
            yield return null;
            yield return null;
            Assert.IsNull(ProtokitePlaytest.FeedbackForm, "Precondition: the config is being fetched again");
            ProtokitePlaytest.CloseFeedbackForm();

            transport.ReleaseGate();
            yield return Until(() => ProtokitePlaytest.CanOpenFeedbackForm, "The config loaded again");
            ProtokitePlaytest.OpenFeedbackForm();
            yield return null;
            Assert.AreEqual("typed before the restart", Form().Q<TextField>(ProtokitePlaytestFormView.AnswerName("title")).value);
        }

        [UnityTest]
        public IEnumerator AFormSentWhileTheConfigIsFetchedAgainGoesUnderTheVersionItWasLoadedUnder()
        {
            yield return ThePlaytestLoads();
            ProtokitePlaytest.OpenFeedbackForm();
            yield return null;
            Form().Q<TextField>(ProtokitePlaytestFormView.AnswerName("title")).value = "sent mid-restart";
            Press(ProtokitePlaytestFormView.ChoiceName("rating", 1));
            FlockFakeTransport transport = RestartFlockWithTheConfigHeld();
            yield return null;
            yield return null;
            Assert.IsNull(ProtokitePlaytest.FeedbackForm, "Precondition: the config is being fetched again");
            yield return ReadTheForm();
            Press(ProtokitePlaytestFormView.SendButtonName);
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen, "Sent");

            yield return Until(() => transport.CountTo(FormRoute) == 1, "The form went");
            transport.LastTo(FormRoute).Headers.TryGetValue("X-Game-Version-ID", out string version);
            Assert.AreEqual("test-gvid", version, "Without it, Protokite would file the form under the game's newest playtest");
            transport.ReleaseGate();
        }

        [UnityTest]
        public IEnumerator OnePanelAtATimeAndTheConsentQuestionWaitsForTheFormToClose()
        {
            yield return ThePlaytestLoads();
            Assert.IsTrue(ProtokitePlaytest.OpenFeedbackForm());
            Assert.IsFalse(ProtokitePlaytest.OpenFeedbackForm(), "One form at a time");
            Assert.IsFalse(ProtokitePlaytest.AskForPlaytestConsent(), "Not over the form");
            yield return null;
            yield return null;
            Assert.IsFalse(ProtokitePlaytest.IsConsentQuestionOpen);

            ProtokitePlaytest.CloseFeedbackForm();
            Assert.IsTrue(ProtokitePlaytest.IsConsentQuestionOpen, "Asked while the form was open, so put once it closed");
            LogAssert.Expect(LogType.Log, new Regex("cannot be opened while the playtest's consent question is on screen"));
            Assert.IsFalse(ProtokitePlaytest.OpenFeedbackForm());
        }

        [UnityTest]
        public IEnumerator TheGameIsPausedOnlyWhenSetAndOnlyItsOwnPauseIsUndone()
        {
            yield return ThePlaytestLoads();
            Time.timeScale = 1f;
            ProtokitePlaytest.OpenFeedbackForm();
            Assert.AreEqual(1f, Time.timeScale, "Off by default");
            ProtokitePlaytest.CloseFeedbackForm();

            _settings.PauseTheGameWhileTheFormIsOpen = true;
            Time.timeScale = 0.5f;
            ProtokitePlaytest.OpenFeedbackForm();
            Assert.AreEqual(0f, Time.timeScale);
            ProtokitePlaytest.CloseFeedbackForm();
            Assert.AreEqual(0.5f, Time.timeScale, "Put back as the game had it");

            ProtokitePlaytest.OpenFeedbackForm();
            Time.timeScale = 2f;
            ProtokitePlaytest.CloseFeedbackForm();
            Assert.AreEqual(2f, Time.timeScale, "The game changed it meanwhile, so it keeps its own");
        }

        [UnityTest]
        public IEnumerator TheFormKeyOpensAndClosesItAndAHeldKeyCountsOnce()
        {
            yield return ThePlaytestLoads();
            ProtokitePlaytestFormKeyWatcher watcher = ProtokitePlaytest.FormKeyWatcherForTesting;
            Assert.IsNotNull(watcher, "Listened for while there is a form to open");
            watcher.Heard(EventType.KeyDown, KeyCode.F8);
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen, "Only its own key");
            watcher.Heard(EventType.KeyDown, KeyCode.F9);
            Assert.IsTrue(ProtokitePlaytest.IsFeedbackFormOpen);
            watcher.Heard(EventType.KeyDown, KeyCode.F9);
            Assert.IsTrue(ProtokitePlaytest.IsFeedbackFormOpen, "A held key repeats its press");
            watcher.Heard(EventType.KeyUp, KeyCode.F9);
            watcher.Heard(EventType.KeyDown, KeyCode.F9);
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen, "The same key closes it");
        }

        [UnityTest]
        public IEnumerator NoKeyIsListenedForWithoutAFormToOpen()
        {
            yield return ThePlaytestLoads(withForm: false);
            yield return null;
            Assert.IsNull(ProtokitePlaytest.FormKeyWatcherForTesting);
            Assert.IsFalse(ProtokitePlaytest.OpenFeedbackForm());
        }

        [UnityTest]
        public IEnumerator NoKeyIsListenedForWhenTheSettingIsNone()
        {
            _settings.FeedbackFormKey = KeyCode.None;
            yield return ThePlaytestLoads();
            yield return null;
            Assert.IsNull(ProtokitePlaytest.FormKeyWatcherForTesting);
            Assert.IsTrue(ProtokitePlaytest.OpenFeedbackForm(), "The game can still open it");
        }

        [UnityTest]
        public IEnumerator AClickWhileTheGameHoldsTheCursorLockedIsIgnored()
        {
            yield return ThePlaytestLoads();
            GameObject game = new GameObject("Game locking its cursor", typeof(CursorLockedEveryFrame));
            try
            {
                ProtokitePlaytest.OpenFeedbackForm();
                yield return ReadTheForm();
                if (Cursor.lockState != CursorLockMode.Locked)
                    Assert.Ignore("This editor does not let a test lock the cursor (its Game view may not have focus).");
                LogAssert.Expect(LogType.Warning, new Regex("A click on the playtest's feedback form was ignored: the game keeps locking the cursor"));
                Button close = Form().Q<Button>(ProtokitePlaytestFormView.CloseButtonName);
                Vector2 at = close.worldBound.center;
                using (PointerDownEvent down = PointerDownEvent.GetPooled(new Event { type = EventType.MouseDown, mousePosition = at, button = 0, clickCount = 1 }))
                {
                    down.target = close;
                    close.SendEvent(down);
                }
                using (PointerUpEvent up = PointerUpEvent.GetPooled(new Event { type = EventType.MouseUp, mousePosition = at, button = 0, clickCount = 1 }))
                {
                    up.target = close;
                    close.SendEvent(up);
                }
                yield return null;
                Assert.IsTrue(ProtokitePlaytest.IsFeedbackFormOpen);
            }
            finally
            {
                Object.Destroy(game);
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
        }

        // Session Length Minutes

        private DateTime _now;

        // The length is counted on the clock the waiting forms use, which a test sets; the driver reads it every frame.
        private void SetASessionLength(float minutes)
        {
            _now = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
            ProtokitePlaytest.ClockForTesting = () => _now;
            _settings.SessionLengthMinutes = minutes;
            Time.timeScale = 1f;
        }

        private static IEnumerator Frames(int count = 3)
        {
            for (int frame = 0; frame < count; frame++)
                yield return null;
        }

        [UnityTest]
        public IEnumerator WhenTheSessionLengthRunsOutTheFormOpensAndClosingItEndsTheSessionAndShowsTheSessionEndedScreen()
        {
            SetASessionLength(10f);
            _flock = FlockTestClient.Create(new FlockFakeTransport()
                .On(EndRoute, FlockFakeTransport.Status(204, ""))
                .On(StartRoute, FlockFakeTransport.Ok("{\"result\":{\"session_id\":\"pk-1\"}}"))
                .On(FormRoute, FlockFakeTransport.Ok(Stored))
                .On(ConfigRoute, FlockFakeTransport.Ok(Config(true)))
                .On("/analytics/sessions", FlockFakeTransport.Ok("{\"session_id\":\"01K5SRVSESSION000000000001\"}")));
            _flock.Client.Analytics.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
            _flock.Run(() => _flock.Client.Analytics.StartSessionAsync());
            yield return Until(() => ProtokitePlaytest.PlaytestSessionId == "pk-1", "The launch's session starts");

            _now = _now.AddMinutes(9);
            yield return Frames();
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen, "Not before its time");

            _now = _now.AddMinutes(1);
            yield return Frames();
            Assert.IsTrue(ProtokitePlaytest.IsFeedbackFormOpen, "Opened by the playtest, with no key pressed");
            Assert.IsNull(ProtokitePlaytest.SessionEndedScreenForTesting, "Not until the form closes");
            Assert.AreEqual("pk-1", ProtokitePlaytest.PlaytestSessionId, "The session stays open for the form's answers");
            Assert.AreEqual(1f, Time.timeScale, "The form pauses only by its own setting, which is off");

            ProtokitePlaytest.CloseFeedbackForm();
            yield return Frames();
            VisualElement screen = ProtokitePlaytest.SessionEndedScreenForTesting;
            Assert.IsNotNull(screen, "Closed without sending, the session ends all the same");
            CollectionAssert.AreEqual(new[] { "Thanks for playing", "This session has ended." }, screen.Query<Label>().ToList().ConvertAll(label => label.text));
            Assert.IsNull(screen.Q<Button>(), "Nothing closes it but closing the game");
            Assert.AreEqual(0.6f, screen.parent.parent.resolvedStyle.backgroundColor.a, 0.01f, "The whole game is dimmed under it");
            Assert.AreEqual(new Color32(10, 13, 18, 245), (Color32)screen.parent.resolvedStyle.backgroundColor, "On the consent question's card");
            Assert.AreEqual(0f, Time.timeScale, "The game is paused under it, whatever the form's setting");
            yield return Until(() => _flock.Transport.CountTo(EndRoute) == 1, "The session's end is sent");
            Assert.IsNull(ProtokitePlaytest.PlaytestSessionId);

            ProtokitePlaytest.FormKeyWatcherForTesting?.Heard(EventType.KeyDown, KeyCode.F9);
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen, "The form key does nothing under the screen");
            Assert.IsFalse(ProtokitePlaytest.OpenFeedbackForm());
            Assert.IsFalse(ProtokitePlaytest.AskForPlaytestConsent(), "And no question is put over it");
            _now = _now.AddHours(1);
            yield return Frames();
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen, "Once a launch");
            Assert.AreSame(screen, ProtokitePlaytest.SessionEndedScreenForTesting);
        }

        [UnityTest]
        public IEnumerator AFormThePlayerHasOpenWhenTheLengthRunsOutIsTheirsToFinishAndIsNotOpenedAgain()
        {
            SetASessionLength(10f);
            yield return ThePlaytestLoads();
            Assert.IsTrue(ProtokitePlaytest.OpenFeedbackForm());
            ProtokitePlaytestFormView theirs = ProtokitePlaytest.FeedbackFormForTesting;

            _now = _now.AddMinutes(10);
            yield return Frames();
            Assert.AreSame(theirs, ProtokitePlaytest.FeedbackFormForTesting, "Left as the player has it");
            Assert.IsNull(ProtokitePlaytest.SessionEndedScreenForTesting);

            ProtokitePlaytest.CloseFeedbackForm();
            yield return Frames();
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen, "Not put in front of them a second time");
            Assert.IsNotNull(ProtokitePlaytest.SessionEndedScreenForTesting);
        }

        [UnityTest]
        public IEnumerator AQuestionOnScreenWhenTheLengthRunsOutIsAnsweredBeforeTheFormOpens()
        {
            SetASessionLength(10f);
            yield return ThePlaytestLoads();
            Assert.IsTrue(ProtokitePlaytest.AskForPlaytestConsent(), "Precondition: the game puts the question again");

            _now = _now.AddMinutes(10);
            yield return Frames();
            Assert.IsTrue(ProtokitePlaytest.IsConsentQuestionOpen, "One panel at a time");
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen);
            Assert.IsNull(ProtokitePlaytest.SessionEndedScreenForTesting);

            Assert.IsTrue(ProtokitePlaytest.SetPlaytestConsent(ProtokitePlaytestConsentChoice.Nothing));
            yield return Frames();
            Assert.IsTrue(ProtokitePlaytest.IsFeedbackFormOpen, "The form waited for the answer, and opens whatever it is");
        }

        [UnityTest]
        public IEnumerator WithNoFormTheSessionEndedScreenShowsAsTheLengthRunsOutAndANewLaunchIsNotLeftPaused()
        {
            SetASessionLength(10f);
            yield return ThePlaytestLoads(withForm: false);

            _now = _now.AddMinutes(10);
            yield return Frames();
            Assert.IsNotNull(ProtokitePlaytest.SessionEndedScreenForTesting);
            Assert.AreEqual(0f, Time.timeScale);

            // A second Play with domain reload off.
            ProtokitePlaytest.ResetForNewLaunch();
            Assert.IsNull(ProtokitePlaytest.SessionEndedScreenForTesting);
            Assert.AreEqual(1f, Time.timeScale, "Only the screen's own pause is undone, as the form's");
            Assert.IsFalse(ProtokitePlaytest.SessionLengthRanOut);
        }

        // The session timer on screen

        [UnityTest]
        public IEnumerator TheSessionTimerShowsTheTimeLeftFromTheCountsStartStaysOverTheFormAndGoesAsTheTimeIsUp()
        {
            SetASessionLength(5f);
            yield return Frames();
            Assert.IsNull(ProtokitePlaytest.SessionTimerForTesting, "Not before the count starts");
            yield return ThePlaytestLoads();
            yield return Frames();
            ProtokitePlaytestSessionTimer timer = ProtokitePlaytest.SessionTimerForTesting;
            Assert.IsNotNull(timer, "Shown by default from the count's start");
            Assert.AreEqual("5:00", timer.Digits.text);
            Assert.IsTrue(timer.IsShown);
            Assert.IsNull(ProtokitePlaytest.SessionTimerKeyWatcherForTesting, "No hide key by default, so none is listened for");
            // The default place, size and opacity: the top centre, the feedback form title's size, solid.
            Rect screen = timer.Root.worldBound;
            Rect digits = timer.Digits.worldBound;
            Assert.AreEqual(screen.center.x, digits.center.x, 2f, "Centred");
            Assert.Less(digits.yMin - screen.yMin, 20f, "At the top");
            Assert.AreEqual(ProtokitePlaytestSessionTimer.FontSizeFor(ProtokitePlaytestSessionTimerSize.Medium), timer.Digits.resolvedStyle.fontSize);
            Assert.AreEqual(1f, timer.Root.resolvedStyle.opacity);

            _now = _now.AddSeconds(1);
            yield return Frames();
            Assert.AreEqual("4:59", timer.Digits.text);

            Assert.IsTrue(ProtokitePlaytest.OpenFeedbackForm(), "The player opens the form");
            _now = _now.AddSeconds(60);
            yield return Frames();
            Assert.AreSame(timer, ProtokitePlaytest.SessionTimerForTesting, "Still counting while the player's form is open");
            Assert.AreEqual("3:59", timer.Digits.text);
            Assert.Less(timer.SortingOrder, ProtokitePlaytestPanel.SortingOrder, "Under the playtest's panels, so it never covers them");
            ProtokitePlaytest.CloseFeedbackForm();

            _now = _now.AddSeconds(238.5);
            yield return Frames();
            Assert.AreEqual("0:01", timer.Digits.text, "Rounded up to the whole second");
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen);

            _now = _now.AddSeconds(0.5);
            yield return Frames();
            Assert.IsTrue(ProtokitePlaytest.IsFeedbackFormOpen, "The time is up");
            Assert.IsNull(ProtokitePlaytest.SessionTimerForTesting, "The timer goes as the form opens");
            Assert.IsNull(timer.Root.panel, "Taken off the screen");
            ProtokitePlaytest.CloseFeedbackForm();
            yield return Frames();
            Assert.IsNotNull(ProtokitePlaytest.SessionEndedScreenForTesting);
            Assert.IsNull(ProtokitePlaytest.SessionTimerForTesting, "And not back over the session-ended screen");
        }

        [UnityTest]
        public IEnumerator TheSessionTimerTakesNoPressAndNoFocusLeavesTheCursorAndThePauseAsTheyAreAndCountsOverAPausedGame()
        {
            SetASessionLength(10f);
            bool cursorVisibleBefore = Cursor.visible;
            try
            {
                Cursor.visible = false;
                bool cursorVisible = Cursor.visible;
                yield return ThePlaytestLoads();
                yield return Frames();
                ProtokitePlaytestSessionTimer timer = ProtokitePlaytest.SessionTimerForTesting;
                Assert.IsNotNull(timer);
                Assert.IsNull(timer.Root.panel.Pick(timer.Digits.worldBound.center), "A press on the digits goes through to the game");
                Assert.IsFalse(timer.Root.focusable || timer.Digits.focusable, "Nothing in it takes focus");
                Assert.IsNull(timer.Root.panel.focusController.focusedElement);
                Assert.AreEqual(cursorVisible, Cursor.visible, "The cursor is left as the game has it");

                Time.timeScale = 0f;
                _now = _now.AddMinutes(1);
                yield return Frames();
                Assert.AreEqual("9:00", timer.Digits.text, "Counted over a paused game");
                Assert.AreEqual(0f, Time.timeScale, "The pause stays the game's");
                Time.timeScale = 1f;
            }
            finally
            {
                Cursor.visible = cursorVisibleBefore;
            }
        }

        [UnityTest]
        public IEnumerator TheSessionTimerSitsWhereTheSettingsPutItAtTheSizeAndOpacityTheyGive()
        {
            SetASessionLength(75f);
            _settings.SessionTimerPosition = ProtokitePlaytestSessionTimerPosition.BottomRight;
            _settings.SessionTimerSize = ProtokitePlaytestSessionTimerSize.Large;
            _settings.SessionTimerOpacity = 0.5f;
            yield return ThePlaytestLoads();
            yield return Frames();
            ProtokitePlaytestSessionTimer timer = ProtokitePlaytest.SessionTimerForTesting;
            Assert.IsNotNull(timer);
            Assert.AreEqual("75:00", timer.Digits.text, "Minutes run past 59");
            Rect screen = timer.Root.worldBound;
            Rect digits = timer.Digits.worldBound;
            Assert.Less(screen.xMax - digits.xMax, 20f, "At the right");
            Assert.Greater(digits.xMin - screen.xMin, screen.width / 2f);
            Assert.Less(screen.yMax - digits.yMax, 20f, "At the bottom");
            Assert.AreEqual(ProtokitePlaytestSessionTimer.FontSizeFor(ProtokitePlaytestSessionTimerSize.Large), timer.Digits.resolvedStyle.fontSize);
            Assert.AreEqual(0.5f, timer.Root.resolvedStyle.opacity, 0.001f);
        }

        [UnityTest]
        public IEnumerator TheHideKeyHidesTheSessionTimerAndShowsItAgainForTheRestOfTheLaunch()
        {
            SetASessionLength(10f);
            _settings.SessionTimerHideKey = KeyCode.F8;
            yield return ThePlaytestLoads();
            yield return Frames();
            ProtokitePlaytestSessionTimer timer = ProtokitePlaytest.SessionTimerForTesting;
            ProtokitePlaytestFormKeyWatcher hideKey = ProtokitePlaytest.SessionTimerKeyWatcherForTesting;
            Assert.IsNotNull(timer);
            Assert.IsNotNull(hideKey, "Listened for while the timer counts");
            Assert.IsTrue(timer.IsShown);

            hideKey.Heard(EventType.KeyDown, KeyCode.F8);
            Assert.IsFalse(timer.IsShown, "Hidden");
            hideKey.Heard(EventType.KeyDown, KeyCode.F8);
            Assert.IsFalse(timer.IsShown, "A held key is one press");
            hideKey.Heard(EventType.KeyUp, KeyCode.F8);
            _now = _now.AddMinutes(1);
            yield return Frames();
            Assert.IsFalse(timer.IsShown, "Stays hidden");
            Assert.AreEqual("9:00", timer.Digits.text, "And still counts");
            Assert.IsFalse(ProtokitePlaytest.IsFeedbackFormOpen, "The hide key is not the form key");

            hideKey.Heard(EventType.KeyDown, KeyCode.F8);
            Assert.IsTrue(timer.IsShown, "Shown again");
            hideKey.Heard(EventType.KeyUp, KeyCode.F8);
            hideKey.Heard(EventType.KeyDown, KeyCode.F8);
            Assert.IsFalse(timer.IsShown);

            // A second Play with domain reload off: nothing hidden or listened for is kept.
            ProtokitePlaytest.ResetForNewLaunch();
            Assert.IsNull(ProtokitePlaytest.SessionTimerForTesting);
            Assert.IsNull(ProtokitePlaytest.SessionTimerKeyWatcherForTesting);
            yield return null;
            Assert.IsNull(timer.Root.panel, "Taken off the screen");
        }

        [UnityTest]
        public IEnumerator WithNoSessionLengthOrShowSessionTimerOffNoTimerShowsAndNoHideKeyIsListenedFor()
        {
            SetASessionLength(0f);
            _settings.SessionTimerHideKey = KeyCode.F8;
            yield return ThePlaytestLoads();
            yield return Frames();
            Assert.IsNull(ProtokitePlaytest.SessionTimerForTesting, "No length, no timer");
            Assert.IsNull(ProtokitePlaytest.SessionTimerKeyWatcherForTesting);

            // A second Play with domain reload off, with the timer switched off.
            ProtokitePlaytest.ResetForNewLaunch();
            _settings.SessionLengthMinutes = 10f;
            _settings.ShowSessionTimer = false;
            ProtokitePlaytestDriver.StartWithTheGame();
            yield return Until(() => ProtokitePlaytest.Status == ProtokitePlaytestStatus.Ready, "The playtest loads again");
            yield return Frames();
            Assert.IsNull(ProtokitePlaytest.SessionTimerForTesting, "Show Session Timer off");
            Assert.IsNull(ProtokitePlaytest.SessionTimerKeyWatcherForTesting, "Nothing to hide, so no key to hear");
            _now = _now.AddMinutes(10);
            yield return Frames();
            Assert.IsTrue(ProtokitePlaytest.IsFeedbackFormOpen, "The length runs out all the same");
        }
    }
}
