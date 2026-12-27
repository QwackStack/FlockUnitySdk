using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Flock;
using Flock.Http;
using Flock.Tests.Support;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace Protokite.Playtest.Tests
{
    /// <summary>The panels in Arabic as the driver draws them: right to left where Unity joins Arabic letters, English with one warning elsewhere. Needs a windowed editor.</summary>
    public class ProtokitePlaytestArabicPanelTests
    {
        private const string ConfigRoute = "/game/sdk/playtest-config";
        private const string Config =
            "{\"result\":{\"session_started_event\":\"session_started\",\"test_id\":\"t\",\"flock_game_version_id\":\"test-gvid\",\"features\":{},\"form\":"
            + "{\"id\":\"form-1\",\"test_id\":\"t\",\"game_id\":\"g\",\"title\":\"How was this playtest?\",\"description\":\"Tell the studio.\",\"is_published\":true,\"fields\":["
            + "{\"id\":\"title\",\"type\":\"text\",\"label\":\"Short title\",\"required\":true,\"help_text\":null,\"options\":[]},"
            + "{\"id\":\"rating\",\"type\":\"rating\",\"label\":\"How was this session?\",\"required\":true,\"help_text\":null,\"options\":[]},"
            + "{\"id\":\"again\",\"type\":\"checkbox\",\"label\":\"هل ستلعب مرة أخرى؟\",\"required\":false,\"help_text\":null,\"options\":[]}],"
            + "\"created_at\":\"2026-09-29T10:00:00\",\"updated_at\":\"2026-09-29T10:00:00\"}}}";
        // A folder named here gets a screenshot of each panel, for a person to look at.
        private static readonly string ScreenshotFolder = Environment.GetEnvironmentVariable("PROTOKITE_ARABIC_SCREENSHOTS");

        private ProtokitePlaytestSettings _settings;
        private bool _wasEnabled;
        private string _oldUrl;
        private ProtokitePlaytestTextLanguage _oldLanguage;
        private string _folder;
        private ProtokitePlaytestConsentForPlayModeTests _consent;
        private FlockTestClient _flock;
        private bool _joined;
        private readonly List<string> _heard = new List<string>();

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            if (Application.isBatchMode)
                Assert.Ignore("A batchmode editor draws nothing; run the PlayMode tests in a windowed editor.");
            _heard.Clear();
            Application.logMessageReceived += Heard;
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
            _oldLanguage = _settings.TextLanguage;
            _settings.PlaytestingEnabled = true;
            _settings.ProtokiteApiUrl = "http://protokite.test";
            _settings.TextLanguage = ProtokitePlaytestTextLanguage.Arabic;
            _consent = new ProtokitePlaytestConsentForPlayModeTests(_settings, askThePlayer: true);
            ProtokitePlaytest.ResetForNewLaunch();
            _folder = Path.Combine(Path.GetTempPath(), "protokite_arabic_" + Guid.NewGuid().ToString("N"));
            ProtokitePlaytest.DeviceIdFilePathForTesting = Path.Combine(_folder, "device_id.txt");
            ProtokitePlaytest.RecordingsFolderForTesting = Path.Combine(_folder, "Recordings");
            _joined = ProtokitePlaytestPanel.DrawsJoinedArabicWith(Resources.Load<PanelSettings>(ProtokitePlaytestPanel.PanelSettingsResource));
            if (!_joined)
                LogAssert.Expect(LogType.Warning, new Regex("Text Language is Arabic, but the playtest's panels are drawn in English: .*Project Settings > UI Toolkit > Enable Advanced Text"));

            ProtokitePlaytestDriver.StartWithTheGame();
            _flock = FlockTestClient.Create(new FlockFakeTransport().On(ConfigRoute, FlockFakeTransport.Ok(Config)));
            yield return Until(() => ProtokitePlaytest.IsConsentQuestionOpen, "The question is put once the playtest loads");
        }

        [TearDown]
        public void TearDown()
        {
            Application.logMessageReceived -= Heard;
            foreach (ProtokitePlaytestDriver driver in Resources.FindObjectsOfTypeAll<ProtokitePlaytestDriver>())
                Object.Destroy(driver.gameObject);
            _flock?.Dispose();
            _flock = null;
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
            FlockHttpClient.Configure(TimeSpan.FromSeconds(30));
            bool passEnded = ProtokitePlaytest.WaitForEarlierRecordingsForTesting(TimeSpan.FromSeconds(30));
            ProtokitePlaytest.ResetForNewLaunch();
            ProtokitePlaytest.DeviceIdFilePathForTesting = null;
            ProtokitePlaytest.RecordingsFolderForTesting = null;
            _consent?.Dispose();
            _consent = null;
            if (_settings != null)
            {
                _settings.PlaytestingEnabled = _wasEnabled;
                _settings.ProtokiteApiUrl = _oldUrl;
                _settings.TextLanguage = _oldLanguage;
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

        // Unity's error for advanced text asked of a panel that has it off, and anything thrown or logged as an error.
        private void Heard(string message, string stack, LogType type)
        {
            if (type == LogType.Exception || type == LogType.Error)
                _heard.Add(type + ": " + message);
        }

        private static IEnumerator Until(Func<bool> done, string what, float seconds = 5f)
        {
            DateTime until = DateTime.UtcNow.AddSeconds(seconds);
            while (!done() && DateTime.UtcNow < until)
                yield return null;
            Assert.IsTrue(done(), what + $" within {seconds} s");
        }

        private static IEnumerator Frames(int count = 5)
        {
            for (int frame = 0; frame < count; frame++)
                yield return null;
        }

        private IEnumerator Screenshot(string name)
            => ProtokitePlaytestPanelScreenshot.Take(ScreenshotFolder, name + (_joined ? "-advanced-text-on" : "-advanced-text-off") + ".png");

        private static string Words(ProtokitePlaytestPanelText text, ProtokitePlaytestTextLanguage language) => ProtokitePlaytestPanelTexts.Get(text, language);

        private ProtokitePlaytestTextLanguage Drawn => _joined ? ProtokitePlaytestTextLanguage.Arabic : ProtokitePlaytestTextLanguage.English;

        [UnityTest]
        public IEnumerator TheConsentQuestionIsArabicRightToLeftWhereUnityJoinsItsLettersAndEnglishElsewhere()
        {
            yield return Frames();
            VisualElement question = ProtokitePlaytest.ConsentQuestionForTesting;
            List<Label> labels = question.Query<Label>().ToList();
            Assert.AreEqual(Words(ProtokitePlaytestPanelText.ConsentHeading, Drawn), labels[0].text);
            Assert.AreEqual(Words(ProtokitePlaytestPanelText.ConsentYes, Drawn),
                question.Q<Button>(ProtokitePlaytestConsentQuestionView.ButtonName(ProtokitePlaytestConsentChoice.VideoAndPlayData)).Q<Label>().text);
            TextAnchor expected = _joined ? TextAnchor.UpperRight : TextAnchor.UpperLeft;
            Assert.AreEqual(expected, labels[0].resolvedStyle.unityTextAlign, "The heading reads from the " + (_joined ? "right" : "left"));
            yield return Screenshot("consent");
            Assert.IsEmpty(_heard, "Nothing logged as an error while drawn");
        }

        [UnityTest]
        public IEnumerator TheFormIsArabicWithASwitchToEnglishWhereUnityJoinsItsLettersAndEnglishWithNoSwitchElsewhere()
        {
            Assert.IsTrue(ProtokitePlaytest.SetPlaytestConsent(ProtokitePlaytestConsentChoice.Nothing));
            yield return Until(() => !ProtokitePlaytest.IsConsentQuestionOpen, "The question closes on the answer");
            Assert.IsTrue(ProtokitePlaytest.OpenFeedbackForm());
            yield return Frames();
            ProtokitePlaytestFormView form = ProtokitePlaytest.FeedbackFormForTesting;
            Assert.AreEqual(Drawn, form.Language);
            Assert.AreEqual(Words(ProtokitePlaytestPanelText.Send, Drawn), form.Root.Q<Button>(ProtokitePlaytestFormView.SendButtonName).text);
            Button languageSwitch = form.Root.Q<Button>(ProtokitePlaytestFormView.LanguageSwitchName);
            if (!_joined)
            {
                Assert.IsNull(languageSwitch, "No switch where Arabic cannot be drawn");
                yield return Screenshot("form");
                Assert.IsEmpty(_heard);
                yield break;
            }
            Assert.IsNotNull(languageSwitch);
            // 12 points, drawn at the panel's scale.
            Assert.Greater(languageSwitch.resolvedStyle.marginRight, 8f, "Right to left: the gap on the title's side, the switch's right");
            Assert.AreEqual(0f, languageSwitch.resolvedStyle.marginLeft, 0.01f, "And none at the card's edge");
            form.TrySendForTesting();
            yield return Frames();
            Assert.AreEqual(Words(ProtokitePlaytestPanelText.ProblemNeeded, ProtokitePlaytestTextLanguage.Arabic),
                form.Root.Q<Label>(ProtokitePlaytestFormView.ProblemName("title")).text);
            Assert.Less(languageSwitch.worldBound.xMin, form.Root.Q<Label>().worldBound.xMin, "Right to left: the switch ends the title row on the left");
            VisualElement box = form.Root.Q(ProtokitePlaytestFormView.AnswerName("again"));
            Assert.Greater(box.worldBound.center.x, form.Root.worldBound.center.x, "Right to left: a checkbox sits on the right");
#if UNITY_6000_1_OR_NEWER
            Assert.AreEqual(LanguageDirection.LTR, form.Root.Q<Label>().languageDirection, "The studio's English title reads left to right, its question mark last");
#endif
            yield return Screenshot("form");

            form.PressForTesting(ProtokitePlaytestFormView.LanguageSwitchName);
            yield return Frames();
            Assert.AreEqual(ProtokitePlaytestTextLanguage.English, form.Language);
            Assert.AreEqual("This one is needed.", form.Root.Q<Label>(ProtokitePlaytestFormView.ProblemName("title")).text, "The problem kept, in English");
            Button englishSwitch = form.Root.Q<Button>(ProtokitePlaytestFormView.LanguageSwitchName);
            Assert.Greater(englishSwitch.worldBound.xMin, form.Root.Q<Label>().worldBound.xMin, "Left to right again: the switch ends the title row on the right");
            Assert.Less(form.Root.Q(ProtokitePlaytestFormView.AnswerName("again")).worldBound.center.x, form.Root.worldBound.center.x, "Left to right again: the checkbox on the left");
            Assert.Greater(englishSwitch.resolvedStyle.marginLeft, 8f, "The gap on the title's side, the switch's left");
            Assert.AreEqual(0f, englishSwitch.resolvedStyle.marginRight, 0.01f, "And none at the card's edge");
#if UNITY_6000_1_OR_NEWER
            Assert.AreEqual(TextGeneratorType.Advanced, form.Root.Q<Button>(ProtokitePlaytestFormView.LanguageSwitchName).resolvedStyle.unityTextGenerator,
                "The switch's Arabic letters are joined on the English form");
            Label studiosArabic = form.Root.Query<Label>().Where(label => label.text.StartsWith("هل ستلعب")).First();
            Assert.AreEqual(TextGeneratorType.Advanced, studiosArabic.resolvedStyle.unityTextGenerator, "The studio's Arabic question is joined on the English form");
            Assert.AreEqual(LanguageDirection.RTL, studiosArabic.languageDirection, "And reads right to left");
            // Unity's own drawing differs by version (6000.6 draws all text with the advanced generator), so what counts is that none is set here.
            Assert.AreEqual(StyleKeyword.Null, form.Root.style.unityTextGenerator.keyword, "The form drawn again in English lets go of Arabic's drawing");
            Assert.AreEqual(StyleKeyword.Null, form.Root.Q<Label>().style.unityTextGenerator.keyword, "The studio's English title keeps Unity's own drawing");
#endif
            yield return Screenshot("form-switched-to-english");
            Assert.IsEmpty(_heard, "Nothing logged as an error while drawn");
        }

        [UnityTest]
        public IEnumerator AnEnglishReasonInTheArabicCouldNotBeSentNoteDrawsNothingForItsIsolatingMarks()
        {
            if (!_joined)
                Assert.Ignore("Arabic is drawn only with Enable Advanced Text on; the note is English here.");
            ProtokitePlaytestForm form = new ProtokitePlaytestForm { Title = "How was this playtest?", Fields = new List<ProtokitePlaytestFormField>() };
            ProtokitePlaytestFormView view = new ProtokitePlaytestFormView(form, new ProtokitePlaytestFormAnswers(), filledIn => "The disk is full.", () => { },
                () => false, () => false, () => false, () => { }, language: ProtokitePlaytestTextLanguage.Arabic);
            ProtokitePlaytestPanel panel = ProtokitePlaytestPanel.Open("Protokite Playtest Arabic Note Test");
            try
            {
                panel.Show(view.Root);
                view.TrySendForTesting();
                yield return Frames();
                Label note = view.Root.Q<Label>(ProtokitePlaytestFormView.NotSentName);
                StringAssert.Contains("\u2068The disk is full.\u2069", note.text);
                float withMarks = note.MeasureTextSize(note.text, 0, VisualElement.MeasureMode.Undefined, 0, VisualElement.MeasureMode.Undefined).x;
                float without = note.MeasureTextSize(note.text.Replace("\u2068", "").Replace("\u2069", ""), 0, VisualElement.MeasureMode.Undefined, 0, VisualElement.MeasureMode.Undefined).x;
                Assert.AreEqual(without, withMarks, 0.5f, "The marks take no room: nothing is drawn for them");
                yield return Screenshot("form-not-sent");
                Assert.IsEmpty(_heard, "Nothing logged as an error while drawn");
            }
            finally
            {
                panel.Close();
            }
        }
    }
}
