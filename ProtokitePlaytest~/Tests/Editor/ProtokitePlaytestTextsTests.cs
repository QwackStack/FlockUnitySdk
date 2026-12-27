using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace Protokite.Playtest.Tests
{
    /// <summary>The panels' own texts in English and Arabic, the language a panel is drawn in, and the form's language switch.</summary>
    public class ProtokitePlaytestTextsTests
    {
        // The wording every build before Text Language showed, letter for letter.
        private static readonly Dictionary<ProtokitePlaytestPanelText, string> ReferenceEnglish = new Dictionary<ProtokitePlaytestPanelText, string>
        {
            [ProtokitePlaytestPanelText.ConsentHeading] = "Help the developers improve this game?",
            [ProtokitePlaytestPanelText.ConsentExplanation] = "We may record your screen and how the game runs while you play. Only the game's developers see it.",
            [ProtokitePlaytestPanelText.ConsentYes] = "Yes, help the developers",
            [ProtokitePlaytestPanelText.ConsentNotNow] = "Not now",
            [ProtokitePlaytestPanelText.WhatIsCollectedLink] = "What's collected?",
            [ProtokitePlaytestPanelText.WhatIsCollectedTitle] = "What's collected",
            [ProtokitePlaytestPanelText.ScreenTitle] = "Your screen",
            [ProtokitePlaytestPanelText.ScreenExplanation] = "A video of your screen while you play, if this game records one.",
            [ProtokitePlaytestPanelText.HowItRunsTitle] = "How the game runs",
            [ProtokitePlaytestPanelText.HowItRunsExplanation] = "Frame rate, memory and the levels you load.",
            [ProtokitePlaytestPanelText.WhoSeesItTitle] = "Who sees it",
            [ProtokitePlaytestPanelText.WhoSeesItExplanation] = "Only the game's developers, to find what to fix.",
            [ProtokitePlaytestPanelText.NotNowTitle] = "Not now",
            [ProtokitePlaytestPanelText.NotNowExplanation] = "Nothing is recorded or sent. Feedback you choose to send still reaches the developers.",
            [ProtokitePlaytestPanelText.OtherChoicesTitle] = "Your other choices",
            [ProtokitePlaytestPanelText.OtherChoicesExplanation] = "This does not change any privacy choice the game asks you about.",
            [ProtokitePlaytestPanelText.AnswerTitle] = "Your answer",
            [ProtokitePlaytestPanelText.AnswerKept] = "Saved on this device for next time.",
            [ProtokitePlaytestPanelText.AnswerAskedOnEveryLaunch] = "Asked again every time the game starts.",
            [ProtokitePlaytestPanelText.Back] = "Back",
            [ProtokitePlaytestPanelText.FormTitle] = "Feedback",
            [ProtokitePlaytestPanelText.Close] = "Close",
            [ProtokitePlaytestPanelText.Send] = "Send",
            [ProtokitePlaytestPanelText.ProblemNeeded] = "This one is needed.",
            [ProtokitePlaytestPanelText.ProblemRating] = "Choose a rating from {0} to {1}.",
            [ProtokitePlaytestPanelText.ProblemOption] = "Choose one of the options given.",
            [ProtokitePlaytestPanelText.ProblemsNote] = "Some answers need a look: see the notes above, then send again.",
            [ProtokitePlaytestPanelText.NotSent] = "Your report could not be sent: {0}",
            [ProtokitePlaytestPanelText.UploadRecording] = "Upload your recording",
            [ProtokitePlaytestPanelText.UploadRecordingExplanation] = "Stops recording for the rest of this session and sends what was recorded.",
            [ProtokitePlaytestPanelText.RecordingOnItsWay] = "Your video is on its way. Recording has stopped for the rest of this session.",
            [ProtokitePlaytestPanelText.SessionEndedTitle] = "Thanks for playing",
            [ProtokitePlaytestPanelText.SessionEndedText] = "This session has ended.",
            [ProtokitePlaytestPanelText.UploadNetworkHeading] = "When your recordings may upload",
            [ProtokitePlaytestPanelText.UploadNetworkIntroduction] = "The playtest uploads its recording of your screen to the game's studio. Choose whether it may use your mobile data for that, or waits until you are on Wi-Fi. Recording goes on either way, and a recording waits on this device until it can be sent.",
            [ProtokitePlaytestPanelText.UploadNetworkFootnote] = "Your answer is kept on this device and used every time you play.",
            [ProtokitePlaytestPanelText.WiFiOnlyTitle] = "Upload on Wi-Fi only",
            [ProtokitePlaytestPanelText.WiFiOnlyExplanation] = "Recordings wait on this device until you are on Wi-Fi. Nothing is uploaded over your mobile data.",
            [ProtokitePlaytestPanelText.WiFiAndMobileDataTitle] = "Upload on Wi-Fi or mobile data",
            [ProtokitePlaytestPanelText.WiFiAndMobileDataExplanation] = "Recordings upload as soon as there is a connection, which can use about {0} MB of your mobile data for each minute you play.",
            [ProtokitePlaytestPanelText.LanguageSwitch] = "\u0627\u0644\u0639\u0631\u0628\u064A\u0629",
        };

        // The playtest's agreed Arabic wording, letter for letter, as escapes so no encoding can change a letter. The note when a form cannot be kept is this package's own.
        private static readonly Dictionary<ProtokitePlaytestPanelText, string> ReferenceArabic = new Dictionary<ProtokitePlaytestPanelText, string>
        {
            [ProtokitePlaytestPanelText.ConsentHeading] = "\u0647\u0644 \u062A\u0631\u063A\u0628 \u0641\u064A \u0645\u0633\u0627\u0639\u062F\u0629 \u0627\u0644\u0645\u0637\u0648\u0631\u064A\u0646 \u0639\u0644\u0649 \u062A\u062D\u0633\u064A\u0646 \u0647\u0630\u0647 \u0627\u0644\u0644\u0639\u0628\u0629\u061F",
            [ProtokitePlaytestPanelText.ConsentExplanation] = "\u0642\u062F \u0646\u0633\u062C\u0644 \u0634\u0627\u0634\u062A\u0643 \u0648\u0623\u062F\u0627\u0621 \u0627\u0644\u0644\u0639\u0628\u0629 \u0623\u062B\u0646\u0627\u0621 \u0627\u0644\u0644\u0639\u0628\u060C \u0648\u0644\u0627 \u064A\u0637\u0644\u0639 \u0639\u0644\u0649 \u0630\u0644\u0643 \u0625\u0644\u0627 \u0645\u0637\u0648\u0631\u0648 \u0627\u0644\u0644\u0639\u0628\u0629.",
            [ProtokitePlaytestPanelText.ConsentYes] = "\u0646\u0639\u0645\u060C \u0623\u0631\u063A\u0628 \u0641\u064A \u0627\u0644\u0645\u0633\u0627\u0639\u062F\u0629",
            [ProtokitePlaytestPanelText.ConsentNotNow] = "\u0644\u064A\u0633 \u0627\u0644\u0622\u0646",
            [ProtokitePlaytestPanelText.WhatIsCollectedLink] = "\u0645\u0627 \u0627\u0644\u0630\u064A \u0646\u062C\u0645\u0639\u0647\u061F",
            [ProtokitePlaytestPanelText.WhatIsCollectedTitle] = "\u0645\u0627 \u0627\u0644\u0630\u064A \u0646\u062C\u0645\u0639\u0647",
            [ProtokitePlaytestPanelText.ScreenTitle] = "\u0634\u0627\u0634\u062A\u0643",
            [ProtokitePlaytestPanelText.ScreenExplanation] = "\u0641\u064A\u062F\u064A\u0648 \u0644\u0634\u0627\u0634\u062A\u0643 \u0623\u062B\u0646\u0627\u0621 \u0627\u0644\u0644\u0639\u0628\u060C \u0625\u0646 \u0643\u0627\u0646\u062A \u0627\u0644\u0644\u0639\u0628\u0629 \u062A\u0633\u062C\u0644 \u0630\u0644\u0643.",
            [ProtokitePlaytestPanelText.HowItRunsTitle] = "\u0623\u062F\u0627\u0621 \u0627\u0644\u0644\u0639\u0628\u0629",
            [ProtokitePlaytestPanelText.HowItRunsExplanation] = "\u0645\u0639\u062F\u0644 \u0627\u0644\u0625\u0637\u0627\u0631\u0627\u062A \u0648\u0627\u0633\u062A\u0647\u0644\u0627\u0643 \u0627\u0644\u0630\u0627\u0643\u0631\u0629 \u0648\u0627\u0644\u0645\u0631\u0627\u062D\u0644 \u0627\u0644\u062A\u064A \u062A\u062F\u062E\u0644\u0647\u0627.",
            [ProtokitePlaytestPanelText.WhoSeesItTitle] = "\u0645\u0646 \u064A\u0637\u0644\u0639 \u0639\u0644\u064A\u0647\u0627",
            [ProtokitePlaytestPanelText.WhoSeesItExplanation] = "\u0645\u0637\u0648\u0631\u0648 \u0627\u0644\u0644\u0639\u0628\u0629 \u0641\u0642\u0637\u060C \u0644\u0645\u0639\u0631\u0641\u0629 \u0645\u0627 \u064A\u062D\u062A\u0627\u062C \u0625\u0644\u0649 \u0625\u0635\u0644\u0627\u062D.",
            [ProtokitePlaytestPanelText.NotNowTitle] = "\u0644\u064A\u0633 \u0627\u0644\u0622\u0646",
            [ProtokitePlaytestPanelText.NotNowExplanation] = "\u0644\u0646 \u0646\u0633\u062C\u0644 \u0623\u0648 \u0646\u0631\u0633\u0644 \u0623\u064A \u0634\u064A\u0621. \u0627\u0644\u0645\u0644\u0627\u062D\u0638\u0627\u062A \u0627\u0644\u062A\u064A \u062A\u062E\u062A\u0627\u0631 \u0625\u0631\u0633\u0627\u0644\u0647\u0627 \u062A\u0635\u0644 \u0625\u0644\u0649 \u0627\u0644\u0645\u0637\u0648\u0631\u064A\u0646.",
            [ProtokitePlaytestPanelText.OtherChoicesTitle] = "\u062E\u064A\u0627\u0631\u0627\u062A\u0643 \u0627\u0644\u0623\u062E\u0631\u0649",
            [ProtokitePlaytestPanelText.OtherChoicesExplanation] = "\u0644\u0627 \u064A\u0624\u062B\u0631 \u0647\u0630\u0627 \u0641\u064A \u0623\u064A \u062E\u064A\u0627\u0631 \u0622\u062E\u0631 \u0644\u0644\u062E\u0635\u0648\u0635\u064A\u0629 \u062A\u0639\u0631\u0636\u0647 \u0639\u0644\u064A\u0643 \u0627\u0644\u0644\u0639\u0628\u0629.",
            [ProtokitePlaytestPanelText.AnswerTitle] = "\u0625\u062C\u0627\u0628\u062A\u0643",
            [ProtokitePlaytestPanelText.AnswerKept] = "\u0646\u062D\u0641\u0638\u0647\u0627 \u0639\u0644\u0649 \u0647\u0630\u0627 \u0627\u0644\u062C\u0647\u0627\u0632 \u0644\u0644\u0645\u0631\u0627\u062A \u0627\u0644\u0642\u0627\u062F\u0645\u0629.",
            [ProtokitePlaytestPanelText.AnswerAskedOnEveryLaunch] = "\u0646\u0633\u0623\u0644\u0643 \u0645\u0646 \u062C\u062F\u064A\u062F \u0641\u064A \u0643\u0644 \u0645\u0631\u0629 \u062A\u0628\u062F\u0623 \u0641\u064A\u0647\u0627 \u0627\u0644\u0644\u0639\u0628\u0629.",
            [ProtokitePlaytestPanelText.Back] = "\u0631\u062C\u0648\u0639",
            [ProtokitePlaytestPanelText.FormTitle] = "\u0631\u0623\u064A\u0643",
            [ProtokitePlaytestPanelText.Close] = "\u0625\u063A\u0644\u0627\u0642",
            [ProtokitePlaytestPanelText.Send] = "\u0625\u0631\u0633\u0627\u0644",
            [ProtokitePlaytestPanelText.ProblemNeeded] = "\u0647\u0630\u0627 \u0627\u0644\u062D\u0642\u0644 \u0645\u0637\u0644\u0648\u0628.",
            [ProtokitePlaytestPanelText.ProblemRating] = "\u0627\u062E\u062A\u0631 \u062A\u0642\u064A\u064A\u0645\u0627\u064B \u0645\u0646 {0} \u0625\u0644\u0649 {1}.",
            [ProtokitePlaytestPanelText.ProblemOption] = "\u0627\u062E\u062A\u0631 \u0623\u062D\u062F \u0627\u0644\u062E\u064A\u0627\u0631\u0627\u062A \u0627\u0644\u0645\u062A\u0627\u062D\u0629.",
            [ProtokitePlaytestPanelText.ProblemsNote] = "\u0628\u0639\u0636 \u0627\u0644\u0625\u062C\u0627\u0628\u0627\u062A \u062A\u062D\u062A\u0627\u062C \u0625\u0644\u0649 \u0645\u0631\u0627\u062C\u0639\u0629. \u0627\u0646\u0638\u0631 \u0625\u0644\u0649 \u0627\u0644\u062A\u0646\u0628\u064A\u0647\u0627\u062A \u0623\u0639\u0644\u0627\u0647 \u062B\u0645 \u0623\u0639\u062F \u0627\u0644\u0625\u0631\u0633\u0627\u0644.",
            [ProtokitePlaytestPanelText.NotSent] = "\u062A\u0639\u0630\u0631 \u0625\u0631\u0633\u0627\u0644 \u0631\u0623\u064A\u0643: {0}",
            [ProtokitePlaytestPanelText.UploadRecording] = "\u0631\u0641\u0639 \u0627\u0644\u062A\u0633\u062C\u064A\u0644",
            [ProtokitePlaytestPanelText.UploadRecordingExplanation] = "\u064A\u0648\u0642\u0641 \u0627\u0644\u062A\u0633\u062C\u064A\u0644 \u0644\u0628\u0642\u064A\u0629 \u0647\u0630\u0647 \u0627\u0644\u062C\u0644\u0633\u0629 \u0648\u064A\u0631\u0633\u0644 \u0645\u0627 \u062A\u0645 \u062A\u0633\u062C\u064A\u0644\u0647.",
            [ProtokitePlaytestPanelText.RecordingOnItsWay] = "\u062C\u0627\u0631\u064D \u0625\u0631\u0633\u0627\u0644 \u0627\u0644\u0641\u064A\u062F\u064A\u0648. \u062A\u0648\u0642\u0641 \u0627\u0644\u062A\u0633\u062C\u064A\u0644 \u0644\u0628\u0642\u064A\u0629 \u0647\u0630\u0647 \u0627\u0644\u062C\u0644\u0633\u0629.",
            [ProtokitePlaytestPanelText.SessionEndedTitle] = "\u0634\u0643\u0631\u0627\u064B \u0639\u0644\u0649 \u0627\u0644\u0644\u0639\u0628",
            [ProtokitePlaytestPanelText.SessionEndedText] = "\u0627\u0646\u062A\u0647\u062A \u0647\u0630\u0647 \u0627\u0644\u062C\u0644\u0633\u0629.",
            [ProtokitePlaytestPanelText.UploadNetworkHeading] = "\u0645\u062A\u0649 \u0646\u0631\u0641\u0639 \u062A\u0633\u062C\u064A\u0644\u0627\u062A\u0643",
            [ProtokitePlaytestPanelText.UploadNetworkIntroduction] = "\u0646\u0631\u0641\u0639 \u062A\u0633\u062C\u064A\u0644 \u0634\u0627\u0634\u062A\u0643 \u0625\u0644\u0649 \u0645\u0637\u0648\u0631\u064A \u0627\u0644\u0644\u0639\u0628\u0629. \u0627\u062E\u062A\u0631 \u0628\u064A\u0646 \u0627\u0633\u062A\u062E\u062F\u0627\u0645 \u0628\u064A\u0627\u0646\u0627\u062A \u0627\u0644\u062C\u0648\u0627\u0644 \u0644\u0630\u0644\u0643 \u0623\u0648 \u0627\u0644\u0627\u0646\u062A\u0638\u0627\u0631 \u062D\u062A\u0649 \u062A\u062A\u0635\u0644 \u0628\u0634\u0628\u0643\u0629 \u0648\u0627\u064A \u0641\u0627\u064A. \u064A\u0633\u062A\u0645\u0631 \u0627\u0644\u062A\u0633\u062C\u064A\u0644 \u0641\u064A \u0627\u0644\u062D\u0627\u0644\u062A\u064A\u0646\u060C \u0648\u064A\u0628\u0642\u0649 \u0643\u0644 \u062A\u0633\u062C\u064A\u0644 \u0639\u0644\u0649 \u0647\u0630\u0627 \u0627\u0644\u062C\u0647\u0627\u0632 \u0625\u0644\u0649 \u0623\u0646 \u064A\u0645\u0643\u0646 \u0625\u0631\u0633\u0627\u0644\u0647.",
            [ProtokitePlaytestPanelText.UploadNetworkFootnote] = "\u0646\u062D\u0641\u0638 \u0625\u062C\u0627\u0628\u062A\u0643 \u0639\u0644\u0649 \u0647\u0630\u0627 \u0627\u0644\u062C\u0647\u0627\u0632 \u0648\u0646\u0639\u062A\u0645\u062F\u0647\u0627 \u0641\u064A \u0643\u0644 \u0645\u0631\u0629 \u062A\u0644\u0639\u0628 \u0641\u064A\u0647\u0627.",
            [ProtokitePlaytestPanelText.WiFiOnlyTitle] = "\u0627\u0644\u0631\u0641\u0639 \u0639\u0628\u0631 \u0648\u0627\u064A \u0641\u0627\u064A \u0641\u0642\u0637",
            [ProtokitePlaytestPanelText.WiFiOnlyExplanation] = "\u062A\u0628\u0642\u0649 \u0627\u0644\u062A\u0633\u062C\u064A\u0644\u0627\u062A \u0639\u0644\u0649 \u0647\u0630\u0627 \u0627\u0644\u062C\u0647\u0627\u0632 \u062D\u062A\u0649 \u062A\u062A\u0635\u0644 \u0628\u0634\u0628\u0643\u0629 \u0648\u0627\u064A \u0641\u0627\u064A. \u0644\u0646 \u0646\u0631\u0641\u0639 \u0623\u064A \u0634\u064A\u0621 \u0639\u0628\u0631 \u0628\u064A\u0627\u0646\u0627\u062A \u0627\u0644\u062C\u0648\u0627\u0644.",
            [ProtokitePlaytestPanelText.WiFiAndMobileDataTitle] = "\u0627\u0644\u0631\u0641\u0639 \u0639\u0628\u0631 \u0648\u0627\u064A \u0641\u0627\u064A \u0623\u0648 \u0628\u064A\u0627\u0646\u0627\u062A \u0627\u0644\u062C\u0648\u0627\u0644",
            [ProtokitePlaytestPanelText.WiFiAndMobileDataExplanation] = "\u0646\u0631\u0641\u0639 \u0627\u0644\u062A\u0633\u062C\u064A\u0644\u0627\u062A \u0641\u0648\u0631 \u062A\u0648\u0641\u0631 \u0627\u0644\u0627\u062A\u0635\u0627\u0644\u060C \u0648\u0642\u062F \u064A\u0633\u062A\u0647\u0644\u0643 \u0630\u0644\u0643 \u0646\u062D\u0648 {0} \u0645\u064A\u063A\u0627\u0628\u0627\u064A\u062A \u0645\u0646 \u0628\u064A\u0627\u0646\u0627\u062A \u0627\u0644\u062C\u0648\u0627\u0644 \u0639\u0646 \u0643\u0644 \u062F\u0642\u064A\u0642\u0629 \u0644\u0639\u0628.",
            [ProtokitePlaytestPanelText.LanguageSwitch] = "English",
        };

        private ProtokitePlaytestSettingsForTests _settings;

        [SetUp]
        public void SetUp()
        {
            ProtokitePlaytest.ResetForNewLaunch();
            _settings = new ProtokitePlaytestSettingsForTests();
        }

        [TearDown]
        public void TearDown()
        {
            ProtokitePlaytest.ResetForNewLaunch();
            _settings.Dispose();
        }

        private static bool HasArabicLetters(string text) => Regex.IsMatch(text, "[\\u0621-\\u064A]");

        [Test]
        public void TheArabicIsTheAgreedWordingLetterForLetter()
        {
            foreach (KeyValuePair<ProtokitePlaytestPanelText, string> text in ReferenceArabic)
                Assert.AreEqual(text.Value, ProtokitePlaytestPanelTexts.Get(text.Key, ProtokitePlaytestTextLanguage.Arabic), text.Key + " in Arabic");
        }

        [Test]
        public void TheEnglishIsTheWordingBuildsHaveAlwaysShown()
        {
            foreach (KeyValuePair<ProtokitePlaytestPanelText, string> text in ReferenceEnglish)
                Assert.AreEqual(text.Value, ProtokitePlaytestPanelTexts.Get(text.Key, ProtokitePlaytestTextLanguage.English), text.Key + " in English");
        }

        [Test]
        public void EveryTextIsInBothLanguagesWithWesternDigits()
        {
            foreach (ProtokitePlaytestPanelText text in (ProtokitePlaytestPanelText[])Enum.GetValues(typeof(ProtokitePlaytestPanelText)))
            {
                string english = ProtokitePlaytestPanelTexts.Get(text, ProtokitePlaytestTextLanguage.English);
                string arabic = ProtokitePlaytestPanelTexts.Get(text, ProtokitePlaytestTextLanguage.Arabic);
                Assert.IsFalse(string.IsNullOrEmpty(english), text + " has English");
                // The switch names the other language in its own letters, so its two are the other way round.
                bool theSwitch = text == ProtokitePlaytestPanelText.LanguageSwitch;
                Assert.AreEqual(theSwitch, HasArabicLetters(english), text + "'s English");
                Assert.AreEqual(!theSwitch, HasArabicLetters(arabic), text + "'s Arabic");
                Assert.IsFalse(Regex.IsMatch(arabic, "[\\u0660-\\u0669\\u06F0-\\u06F9]"), text + "'s Arabic keeps Western digits");
                Assert.AreEqual(Regex.Matches(english, "\\{\\d\\}").Count, Regex.Matches(arabic, "\\{\\d\\}").Count, text + " fills the same places in both");
            }
            int count = Enum.GetValues(typeof(ProtokitePlaytestPanelText)).Length;
            Assert.AreEqual(ReferenceEnglish.Count, count, "Every text is checked against its reference");
            Assert.AreEqual(ReferenceArabic.Count, count);
        }

        [Test]
        public void TextLanguageIsEnglishByDefaultSoNothingChanges()
        {
            ProtokitePlaytestSettings settings = ScriptableObject.CreateInstance<ProtokitePlaytestSettings>();
            try
            {
                Assert.AreEqual(ProtokitePlaytestTextLanguage.English, settings.TextLanguage);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(settings);
            }
            ProtokitePlaytestForm form = Form();
            Assert.AreEqual("This one is needed.", new ProtokitePlaytestFormAnswers().FindProblems(form)[0].Message, "A game's own check reads as before");
            ProtokitePlaytestFormView view = View(form, new ProtokitePlaytestFormAnswers(), null);
            Assert.AreEqual("Send", view.Root.Q<Button>(ProtokitePlaytestFormView.SendButtonName).text);
            Assert.AreEqual(ProtokitePlaytestTextLanguage.English, ProtokitePlaytest.FormLanguage(_settings.Settings));
        }

        [Test]
        public void AGamesOwnCheckSaysItsProblemsInTextLanguage()
        {
            _settings.Settings.TextLanguage = ProtokitePlaytestTextLanguage.Arabic;
            ProtokitePlaytestFormAnswers answers = new ProtokitePlaytestFormAnswers();
            answers.SetRating("rating", 9);
            answers.SetChosenOption("category", "nothing offered");
            IReadOnlyList<ProtokitePlaytestFormProblem> problems = answers.FindProblems(Form());
            Assert.AreEqual(ReferenceArabic[ProtokitePlaytestPanelText.ProblemNeeded], problems[0].Message);
            Assert.AreEqual("\u0627\u062E\u062A\u0631 \u062A\u0642\u064A\u064A\u0645\u0627\u064B \u0645\u0646 1 \u0625\u0644\u0649 5.", problems[1].Message, "The rating's range in Western digits");
            Assert.AreEqual(ReferenceArabic[ProtokitePlaytestPanelText.ProblemOption], problems[2].Message);
        }

        [Test]
        public void WhereArabicCannotBeJoinedPanelsAreEnglishAndOneWarningALaunchSaysHowToFixIt()
        {
            Assert.AreEqual(ProtokitePlaytestTextLanguage.Arabic, ProtokitePlaytest.LanguageToDraw(ProtokitePlaytestTextLanguage.Arabic, true), "Drawn where Unity joins its letters");
            LogAssert.NoUnexpectedReceived();
            LogAssert.Expect(LogType.Warning, new Regex("Text Language is Arabic, but the playtest's panels are drawn in English: .*Unity 6\\.1 or newer .*Project Settings > UI Toolkit > Enable Advanced Text"));
            Assert.AreEqual(ProtokitePlaytestTextLanguage.English, ProtokitePlaytest.LanguageToDraw(ProtokitePlaytestTextLanguage.Arabic, false));
            Assert.AreEqual(ProtokitePlaytestTextLanguage.English, ProtokitePlaytest.LanguageToDraw(ProtokitePlaytestTextLanguage.Arabic, false), "Every panel, the warning once");
            Assert.AreEqual(ProtokitePlaytestTextLanguage.English, ProtokitePlaytest.LanguageToDraw(ProtokitePlaytestTextLanguage.English, false));
            LogAssert.NoUnexpectedReceived();

            ProtokitePlaytest.ResetForNewLaunch();
            LogAssert.Expect(LogType.Warning, new Regex("Text Language is Arabic, but the playtest's panels are drawn in English"));
            ProtokitePlaytest.LanguageToDraw(ProtokitePlaytestTextLanguage.Arabic, false);
        }

        [Test]
        public void WhetherAPanelJoinsArabicFollowsTheProjectsEnableAdvancedText()
        {
            PanelSettings settings = UnityEngine.Object.Instantiate(Resources.Load<PanelSettings>(ProtokitePlaytestPanel.PanelSettingsResource));
            try
            {
#if UNITY_6000_1_OR_NEWER
                Type projectSettings = Type.GetType("UnityEditor.UIElements.UIToolkitProjectSettings, UnityEditor.UIElementsModule", true);
                System.Reflection.PropertyInfo setting = projectSettings.GetProperty("enableAdvancedText", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                // Unity 6000.6 has no such setting: advanced text is always there.
                bool enableAdvancedText = setting == null || (bool)setting.GetValue(null);
                Assert.AreEqual(enableAdvancedText, ProtokitePlaytestPanel.DrawsJoinedArabicWith(settings), "Project Settings > UI Toolkit > Enable Advanced Text is " + enableAdvancedText);
#else
                Assert.IsFalse(ProtokitePlaytestPanel.DrawsJoinedArabicWith(settings), "Below Unity 6.1 no panel joins Arabic letters");
#endif
                Assert.IsFalse(ProtokitePlaytestPanel.DrawsJoinedArabicWith(null));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(settings);
            }
        }

        [Test]
        public void TheSwitchDrawsTheFormInTheOtherLanguageKeepingEveryAnswerAndProblem()
        {
            ProtokitePlaytestForm form = Form();
            ProtokitePlaytestFormAnswers answers = new ProtokitePlaytestFormAnswers();
            answers.SetText("steps", "Jump twice");
            List<ProtokitePlaytestTextLanguage> chosen = new List<ProtokitePlaytestTextLanguage>();
            ProtokitePlaytestFormView view = View(form, answers, chosen.Add);
            Button languageSwitch = view.Root.Q<Button>(ProtokitePlaytestFormView.LanguageSwitchName);
            Assert.IsNotNull(languageSwitch, "Offered on the form");
            Assert.AreEqual(ReferenceEnglish[ProtokitePlaytestPanelText.LanguageSwitch], languageSwitch.text, "Naming Arabic in its own letters");
            Assert.AreSame(languageSwitch.parent, view.Root.Q<Label>().parent, "On the title row");
            Assert.AreEqual(languageSwitch.parent.childCount - 1, languageSwitch.parent.IndexOf(languageSwitch), "At its far end");

            view.PressForTesting(ProtokitePlaytestFormView.ChoiceName("rating", 2));
            view.TrySendForTesting();
            Assert.AreEqual("This one is needed.", view.Root.Q<Label>(ProtokitePlaytestFormView.ProblemName("title")).text, "Precondition: a problem found");

            view.PressForTesting(ProtokitePlaytestFormView.LanguageSwitchName);
            CollectionAssert.AreEqual(new[] { ProtokitePlaytestTextLanguage.Arabic }, chosen, "The form's builder hears the player's choice");
            Assert.AreEqual(ProtokitePlaytestTextLanguage.Arabic, view.Language);
            Assert.AreEqual("Jump twice", view.Root.Q<TextField>(ProtokitePlaytestFormView.AnswerName("steps")).value, "What was typed is kept");
            Assert.AreEqual(3, answers.GetRating("rating"), "And what was chosen");
            Assert.AreEqual(ProtokitePlaytestPanel.OptionChosenColour, view.Root.Q<Button>(ProtokitePlaytestFormView.ChoiceName("rating", 2)).style.backgroundColor.value, "Shown chosen");
            Label problem = view.Root.Q<Label>(ProtokitePlaytestFormView.ProblemName("title"));
            Assert.AreEqual(ReferenceArabic[ProtokitePlaytestPanelText.ProblemNeeded], problem.text, "The problem kept, said in Arabic");
            Assert.AreEqual(DisplayStyle.Flex, problem.style.display.value);
            Label note = view.Root.Q<Label>(ProtokitePlaytestFormView.NotSentName);
            Assert.AreEqual(ReferenceArabic[ProtokitePlaytestPanelText.ProblemsNote], note.text);
            Assert.AreEqual(DisplayStyle.Flex, note.style.display.value);
            Assert.AreEqual(ReferenceArabic[ProtokitePlaytestPanelText.Send], view.Root.Q<Button>(ProtokitePlaytestFormView.SendButtonName).text);
            Assert.AreEqual("How was this playtest?", view.Root.Q<Label>().text, "What the studio wrote is drawn as written");
            Assert.AreEqual("English", view.Root.Q<Button>(ProtokitePlaytestFormView.LanguageSwitchName).text, "And the switch offers English back");

            view.PressForTesting(ProtokitePlaytestFormView.LanguageSwitchName);
            CollectionAssert.AreEqual(new[] { ProtokitePlaytestTextLanguage.Arabic, ProtokitePlaytestTextLanguage.English }, chosen);
            Assert.AreEqual("This one is needed.", view.Root.Q<Label>(ProtokitePlaytestFormView.ProblemName("title")).text, "Back in English");
            Assert.AreEqual("Jump twice", view.Root.Q<TextField>(ProtokitePlaytestFormView.AnswerName("steps")).value);
        }

        [Test]
        public void WithNoChoiceToOfferTheFormHasNoSwitch()
        {
            Assert.IsNull(View(Form(), new ProtokitePlaytestFormAnswers(), null).Root.Q<Button>(ProtokitePlaytestFormView.LanguageSwitchName));
        }

        [Test]
        public void ThePlayersSwitchHoldsForTheLaunchAndIsForgottenByTheNext()
        {
            _settings.Settings.TextLanguage = ProtokitePlaytestTextLanguage.English;
            ProtokitePlaytestFormView view = View(Form(), new ProtokitePlaytestFormAnswers(), ProtokitePlaytest.ChooseTheFormLanguage);
            LogAssert.Expect(LogType.Log, new Regex("The player switched the feedback form to Arabic for the rest of this launch"));
            view.PressForTesting(ProtokitePlaytestFormView.LanguageSwitchName);
            Assert.AreEqual(ProtokitePlaytestTextLanguage.Arabic, ProtokitePlaytest.FormLanguage(_settings.Settings), "The next form and the session-ended screen follow it");
            ProtokitePlaytest.ResetForNewLaunch();
            Assert.AreEqual(ProtokitePlaytestTextLanguage.English, ProtokitePlaytest.FormLanguage(_settings.Settings), "Never saved: a new launch starts in Text Language");
        }

        [Test]
        public void TheConsentQuestionAndItsPopUpAreDrawnInTheLanguageGiven()
        {
            VisualElement question = ProtokitePlaytestConsentQuestionView.Build(null, choice => { }, () => { }, false, ProtokitePlaytestTextLanguage.Arabic);
            List<Label> labels = question.Query<Label>().ToList();
            Assert.AreEqual(ReferenceArabic[ProtokitePlaytestPanelText.ConsentHeading], labels[0].text);
            Assert.AreEqual(ReferenceArabic[ProtokitePlaytestPanelText.ConsentExplanation], labels[1].text);
            Assert.AreEqual(ReferenceArabic[ProtokitePlaytestPanelText.WhatIsCollectedLink], question.Q<Button>(ProtokitePlaytestConsentQuestionView.WhatIsCollectedLinkName).text);
            Assert.AreEqual(ReferenceArabic[ProtokitePlaytestPanelText.ConsentYes], ProtokitePlaytestConsentQuestionView.OptionsIn(ProtokitePlaytestTextLanguage.Arabic)[0].Title);
            ProtokitePlaytestConsentQuestionView.Collected[] parts = ProtokitePlaytestConsentQuestionView.WhatIsCollectedIn(ProtokitePlaytestTextLanguage.Arabic, true);
            Assert.AreEqual(ReferenceArabic[ProtokitePlaytestPanelText.AnswerAskedOnEveryLaunch], parts[parts.Length - 1].Explanation);
        }

        [TestCase(ProtokitePlaytestTextLanguage.English)]
        [TestCase(ProtokitePlaytestTextLanguage.Arabic)]
        public void TheUploadNetworkQuestionIsDrawnInTheLanguageGiven(ProtokitePlaytestTextLanguage language)
        {
            Dictionary<ProtokitePlaytestPanelText, string> reference = language == ProtokitePlaytestTextLanguage.Arabic ? ReferenceArabic : ReferenceEnglish;
            VisualElement question = ProtokitePlaytestUploadNetworkQuestionView.Build(choice => { }, 11, () => false, () => { }, language);
            List<string> labels = question.Query<Label>().ToList().ConvertAll(label => label.text);
            Assert.AreEqual(reference[ProtokitePlaytestPanelText.UploadNetworkHeading], labels[0]);
            Assert.AreEqual(reference[ProtokitePlaytestPanelText.UploadNetworkIntroduction], labels[1]);
            CollectionAssert.Contains(labels, reference[ProtokitePlaytestPanelText.UploadNetworkFootnote]);
            Button wifiOnly = question.Q<Button>(ProtokitePlaytestUploadNetworkQuestionView.ButtonName(ProtokitePlaytestUploadNetworkChoice.WiFiOnly));
            Button mobileData = question.Q<Button>(ProtokitePlaytestUploadNetworkQuestionView.ButtonName(ProtokitePlaytestUploadNetworkChoice.WiFiAndMobileData));
            CollectionAssert.AreEqual(new[] { reference[ProtokitePlaytestPanelText.WiFiOnlyTitle], reference[ProtokitePlaytestPanelText.WiFiOnlyExplanation] },
                wifiOnly.Query<Label>().ToList().ConvertAll(label => label.text));
            CollectionAssert.AreEqual(new[] { reference[ProtokitePlaytestPanelText.WiFiAndMobileDataTitle], reference[ProtokitePlaytestPanelText.WiFiAndMobileDataExplanation].Replace("{0}", "11") },
                mobileData.Query<Label>().ToList().ConvertAll(label => label.text), "The megabytes a minute in Western digits");
        }

        [TestCase(ProtokitePlaytestTextLanguage.English, "Your report could not be sent: The disk is full.")]
        [TestCase(ProtokitePlaytestTextLanguage.Arabic, "\u062A\u0639\u0630\u0631 \u0625\u0631\u0633\u0627\u0644 \u0631\u0623\u064A\u0643: \u2068The disk is full.\u2069")]
        public void AFormThatCouldNotBeSentKeepsAnEnglishReasonLeftToRightInsideAnArabicNote(ProtokitePlaytestTextLanguage language, string expected)
        {
            ProtokitePlaytestFormView view = new ProtokitePlaytestFormView(Form(), new ProtokitePlaytestFormAnswers(), filledIn => "The disk is full.", () => { },
                () => false, () => false, () => false, () => { }, language: language);
            view.Answers.SetText("title", "Jump");
            view.Answers.SetRating("rating", 3);
            CollectionAssert.IsEmpty(view.TrySendForTesting(), "Precondition: nothing to fix, so it is sent");
            Label note = view.Root.Q<Label>(ProtokitePlaytestFormView.NotSentName);
            Assert.AreEqual(expected, note.text, "In Arabic the reason is isolated, so its full stop stays last; English is unchanged");
            Assert.AreEqual(DisplayStyle.Flex, note.style.display.value);
        }

#if UNITY_6000_1_OR_NEWER
        [Test]
        public void ThePanelSettingsStillHoldTheFieldThatSaysWhetherArabicIsJoined()
        {
            // Read by name, as Unity keeps it private: a Unity that renames it must fail here, not fall back to English unnoticed.
            PanelSettings settings = Resources.Load<PanelSettings>(ProtokitePlaytestPanel.PanelSettingsResource);
            StringAssert.Contains("\"m_ICUDataAsset\":{\"instanceID\":", JsonUtility.ToJson(settings));
        }
#endif

        private static ProtokitePlaytestForm Form()
        {
            ProtokitePlaytestForm form = ProtokitePlaytestFormTests.Form(ProtokitePlaytestFormTests.Field("title", ProtokitePlaytestFormFieldTypes.Text),
                ProtokitePlaytestFormTests.Field("rating", ProtokitePlaytestFormFieldTypes.Rating, false),
                ProtokitePlaytestFormTests.Field("category", ProtokitePlaytestFormFieldTypes.Select, false, "Bug", "Other"),
                ProtokitePlaytestFormTests.Field("steps", ProtokitePlaytestFormFieldTypes.TextArea, false));
            form.Title = "How was this playtest?";
            return form;
        }

        private static ProtokitePlaytestFormView View(ProtokitePlaytestForm form, ProtokitePlaytestFormAnswers answers, Action<ProtokitePlaytestTextLanguage> languageChosen)
            => new ProtokitePlaytestFormView(form, answers, filledIn => null, () => { }, () => false, () => false, () => false, () => { },
                languageChosen: languageChosen);
    }
}
