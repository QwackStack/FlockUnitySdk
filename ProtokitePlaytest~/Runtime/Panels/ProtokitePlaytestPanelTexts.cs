using System.Globalization;

namespace Protokite.Playtest
{
    /// <summary>Every fixed text the package's own panels draw; what a studio wrote on Protokite is not here, it is drawn as written.</summary>
    internal enum ProtokitePlaytestPanelText
    {
        ConsentHeading,
        ConsentExplanation,
        ConsentYes,
        ConsentNotNow,
        WhatIsCollectedLink,
        WhatIsCollectedTitle,
        ScreenTitle,
        ScreenExplanation,
        HowItRunsTitle,
        HowItRunsExplanation,
        WhoSeesItTitle,
        WhoSeesItExplanation,
        NotNowTitle,
        NotNowExplanation,
        OtherChoicesTitle,
        OtherChoicesExplanation,
        AnswerTitle,
        AnswerKept,
        AnswerAskedOnEveryLaunch,
        Back,
        FormTitle,
        Close,
        Send,
        ProblemNeeded,
        ProblemRating,
        ProblemOption,
        ProblemsNote,
        NotSent,
        UploadRecording,
        UploadRecordingExplanation,
        RecordingOnItsWay,
        SessionEndedTitle,
        SessionEndedText,
        UploadNetworkHeading,
        UploadNetworkIntroduction,
        UploadNetworkFootnote,
        WiFiOnlyTitle,
        WiFiOnlyExplanation,
        WiFiAndMobileDataTitle,
        WiFiAndMobileDataExplanation,
        LanguageSwitch
    }

    /// <summary>The package's own panel texts in both languages, one list each in the order of <see cref="ProtokitePlaytestPanelText"/>.</summary>
    internal static class ProtokitePlaytestPanelTexts
    {
        // The Arabic is written as \u escapes, never letters, so no editor's or tool's encoding can change one on the way to a build.
        private static readonly string[] English =
        {
            /* ConsentHeading */ "Help the developers improve this game?",
            /* ConsentExplanation */ "We may record your screen and how the game runs while you play. Only the game's developers see it.",
            /* ConsentYes */ "Yes, help the developers",
            /* ConsentNotNow */ "Not now",
            /* WhatIsCollectedLink */ "What's collected?",
            /* WhatIsCollectedTitle */ "What's collected",
            /* ScreenTitle */ "Your screen",
            /* ScreenExplanation */ "A video of your screen while you play, if this game records one.",
            /* HowItRunsTitle */ "How the game runs",
            /* HowItRunsExplanation */ "Frame rate, memory and the levels you load.",
            /* WhoSeesItTitle */ "Who sees it",
            /* WhoSeesItExplanation */ "Only the game's developers, to find what to fix.",
            /* NotNowTitle */ "Not now",
            /* NotNowExplanation */ "Nothing is recorded or sent. Feedback you choose to send still reaches the developers.",
            /* OtherChoicesTitle */ "Your other choices",
            /* OtherChoicesExplanation */ "This does not change any privacy choice the game asks you about.",
            /* AnswerTitle */ "Your answer",
            /* AnswerKept */ "Saved on this device for next time.",
            /* AnswerAskedOnEveryLaunch */ "Asked again every time the game starts.",
            /* Back */ "Back",
            /* FormTitle */ "Feedback",
            /* Close */ "Close",
            /* Send */ "Send",
            /* ProblemNeeded */ "This one is needed.",
            /* ProblemRating */ "Choose a rating from {0} to {1}.",
            /* ProblemOption */ "Choose one of the options given.",
            /* ProblemsNote */ "Some answers need a look: see the notes above, then send again.",
            /* NotSent */ "Your report could not be sent: {0}",
            /* UploadRecording */ "Upload your recording",
            /* UploadRecordingExplanation */ "Stops recording for the rest of this session and sends what was recorded.",
            /* RecordingOnItsWay */ "Your video is on its way. Recording has stopped for the rest of this session.",
            /* SessionEndedTitle */ "Thanks for playing",
            /* SessionEndedText */ "This session has ended.",
            /* UploadNetworkHeading */ "When your recordings may upload",
            /* UploadNetworkIntroduction */ "The playtest uploads its recording of your screen to the game's studio. Choose whether it may use your mobile data for that, or waits until you are on Wi-Fi. Recording goes on either way, and a recording waits on this device until it can be sent.",
            /* UploadNetworkFootnote */ "Your answer is kept on this device and used every time you play.",
            /* WiFiOnlyTitle */ "Upload on Wi-Fi only",
            /* WiFiOnlyExplanation */ "Recordings wait on this device until you are on Wi-Fi. Nothing is uploaded over your mobile data.",
            /* WiFiAndMobileDataTitle */ "Upload on Wi-Fi or mobile data",
            /* WiFiAndMobileDataExplanation */ "Recordings upload as soon as there is a connection, which can use about {0} MB of your mobile data for each minute you play.",
            /* LanguageSwitch */ "\u0627\u0644\u0639\u0631\u0628\u064A\u0629"
        };

        private static readonly string[] Arabic =
        {
            /* ConsentHeading */ "\u0647\u0644 \u062A\u0631\u063A\u0628 \u0641\u064A \u0645\u0633\u0627\u0639\u062F\u0629 \u0627\u0644\u0645\u0637\u0648\u0631\u064A\u0646 \u0639\u0644\u0649 \u062A\u062D\u0633\u064A\u0646 \u0647\u0630\u0647 \u0627\u0644\u0644\u0639\u0628\u0629\u061F",
            /* ConsentExplanation */ "\u0642\u062F \u0646\u0633\u062C\u0644 \u0634\u0627\u0634\u062A\u0643 \u0648\u0623\u062F\u0627\u0621 \u0627\u0644\u0644\u0639\u0628\u0629 \u0623\u062B\u0646\u0627\u0621 \u0627\u0644\u0644\u0639\u0628\u060C \u0648\u0644\u0627 \u064A\u0637\u0644\u0639 \u0639\u0644\u0649 \u0630\u0644\u0643 \u0625\u0644\u0627 \u0645\u0637\u0648\u0631\u0648 \u0627\u0644\u0644\u0639\u0628\u0629.",
            /* ConsentYes */ "\u0646\u0639\u0645\u060C \u0623\u0631\u063A\u0628 \u0641\u064A \u0627\u0644\u0645\u0633\u0627\u0639\u062F\u0629",
            /* ConsentNotNow */ "\u0644\u064A\u0633 \u0627\u0644\u0622\u0646",
            /* WhatIsCollectedLink */ "\u0645\u0627 \u0627\u0644\u0630\u064A \u0646\u062C\u0645\u0639\u0647\u061F",
            /* WhatIsCollectedTitle */ "\u0645\u0627 \u0627\u0644\u0630\u064A \u0646\u062C\u0645\u0639\u0647",
            /* ScreenTitle */ "\u0634\u0627\u0634\u062A\u0643",
            /* ScreenExplanation */ "\u0641\u064A\u062F\u064A\u0648 \u0644\u0634\u0627\u0634\u062A\u0643 \u0623\u062B\u0646\u0627\u0621 \u0627\u0644\u0644\u0639\u0628\u060C \u0625\u0646 \u0643\u0627\u0646\u062A \u0627\u0644\u0644\u0639\u0628\u0629 \u062A\u0633\u062C\u0644 \u0630\u0644\u0643.",
            /* HowItRunsTitle */ "\u0623\u062F\u0627\u0621 \u0627\u0644\u0644\u0639\u0628\u0629",
            /* HowItRunsExplanation */ "\u0645\u0639\u062F\u0644 \u0627\u0644\u0625\u0637\u0627\u0631\u0627\u062A \u0648\u0627\u0633\u062A\u0647\u0644\u0627\u0643 \u0627\u0644\u0630\u0627\u0643\u0631\u0629 \u0648\u0627\u0644\u0645\u0631\u0627\u062D\u0644 \u0627\u0644\u062A\u064A \u062A\u062F\u062E\u0644\u0647\u0627.",
            /* WhoSeesItTitle */ "\u0645\u0646 \u064A\u0637\u0644\u0639 \u0639\u0644\u064A\u0647\u0627",
            /* WhoSeesItExplanation */ "\u0645\u0637\u0648\u0631\u0648 \u0627\u0644\u0644\u0639\u0628\u0629 \u0641\u0642\u0637\u060C \u0644\u0645\u0639\u0631\u0641\u0629 \u0645\u0627 \u064A\u062D\u062A\u0627\u062C \u0625\u0644\u0649 \u0625\u0635\u0644\u0627\u062D.",
            /* NotNowTitle */ "\u0644\u064A\u0633 \u0627\u0644\u0622\u0646",
            /* NotNowExplanation */ "\u0644\u0646 \u0646\u0633\u062C\u0644 \u0623\u0648 \u0646\u0631\u0633\u0644 \u0623\u064A \u0634\u064A\u0621. \u0627\u0644\u0645\u0644\u0627\u062D\u0638\u0627\u062A \u0627\u0644\u062A\u064A \u062A\u062E\u062A\u0627\u0631 \u0625\u0631\u0633\u0627\u0644\u0647\u0627 \u062A\u0635\u0644 \u0625\u0644\u0649 \u0627\u0644\u0645\u0637\u0648\u0631\u064A\u0646.",
            /* OtherChoicesTitle */ "\u062E\u064A\u0627\u0631\u0627\u062A\u0643 \u0627\u0644\u0623\u062E\u0631\u0649",
            /* OtherChoicesExplanation */ "\u0644\u0627 \u064A\u0624\u062B\u0631 \u0647\u0630\u0627 \u0641\u064A \u0623\u064A \u062E\u064A\u0627\u0631 \u0622\u062E\u0631 \u0644\u0644\u062E\u0635\u0648\u0635\u064A\u0629 \u062A\u0639\u0631\u0636\u0647 \u0639\u0644\u064A\u0643 \u0627\u0644\u0644\u0639\u0628\u0629.",
            /* AnswerTitle */ "\u0625\u062C\u0627\u0628\u062A\u0643",
            /* AnswerKept */ "\u0646\u062D\u0641\u0638\u0647\u0627 \u0639\u0644\u0649 \u0647\u0630\u0627 \u0627\u0644\u062C\u0647\u0627\u0632 \u0644\u0644\u0645\u0631\u0627\u062A \u0627\u0644\u0642\u0627\u062F\u0645\u0629.",
            /* AnswerAskedOnEveryLaunch */ "\u0646\u0633\u0623\u0644\u0643 \u0645\u0646 \u062C\u062F\u064A\u062F \u0641\u064A \u0643\u0644 \u0645\u0631\u0629 \u062A\u0628\u062F\u0623 \u0641\u064A\u0647\u0627 \u0627\u0644\u0644\u0639\u0628\u0629.",
            /* Back */ "\u0631\u062C\u0648\u0639",
            /* FormTitle */ "\u0631\u0623\u064A\u0643",
            /* Close */ "\u0625\u063A\u0644\u0627\u0642",
            /* Send */ "\u0625\u0631\u0633\u0627\u0644",
            /* ProblemNeeded */ "\u0647\u0630\u0627 \u0627\u0644\u062D\u0642\u0644 \u0645\u0637\u0644\u0648\u0628.",
            /* ProblemRating */ "\u0627\u062E\u062A\u0631 \u062A\u0642\u064A\u064A\u0645\u0627\u064B \u0645\u0646 {0} \u0625\u0644\u0649 {1}.",
            /* ProblemOption */ "\u0627\u062E\u062A\u0631 \u0623\u062D\u062F \u0627\u0644\u062E\u064A\u0627\u0631\u0627\u062A \u0627\u0644\u0645\u062A\u0627\u062D\u0629.",
            /* ProblemsNote */ "\u0628\u0639\u0636 \u0627\u0644\u0625\u062C\u0627\u0628\u0627\u062A \u062A\u062D\u062A\u0627\u062C \u0625\u0644\u0649 \u0645\u0631\u0627\u062C\u0639\u0629. \u0627\u0646\u0638\u0631 \u0625\u0644\u0649 \u0627\u0644\u062A\u0646\u0628\u064A\u0647\u0627\u062A \u0623\u0639\u0644\u0627\u0647 \u062B\u0645 \u0623\u0639\u062F \u0627\u0644\u0625\u0631\u0633\u0627\u0644.",
            /* NotSent */ "\u062A\u0639\u0630\u0631 \u0625\u0631\u0633\u0627\u0644 \u0631\u0623\u064A\u0643: {0}",
            /* UploadRecording */ "\u0631\u0641\u0639 \u0627\u0644\u062A\u0633\u062C\u064A\u0644",
            /* UploadRecordingExplanation */ "\u064A\u0648\u0642\u0641 \u0627\u0644\u062A\u0633\u062C\u064A\u0644 \u0644\u0628\u0642\u064A\u0629 \u0647\u0630\u0647 \u0627\u0644\u062C\u0644\u0633\u0629 \u0648\u064A\u0631\u0633\u0644 \u0645\u0627 \u062A\u0645 \u062A\u0633\u062C\u064A\u0644\u0647.",
            /* RecordingOnItsWay */ "\u062C\u0627\u0631\u064D \u0625\u0631\u0633\u0627\u0644 \u0627\u0644\u0641\u064A\u062F\u064A\u0648. \u062A\u0648\u0642\u0641 \u0627\u0644\u062A\u0633\u062C\u064A\u0644 \u0644\u0628\u0642\u064A\u0629 \u0647\u0630\u0647 \u0627\u0644\u062C\u0644\u0633\u0629.",
            /* SessionEndedTitle */ "\u0634\u0643\u0631\u0627\u064B \u0639\u0644\u0649 \u0627\u0644\u0644\u0639\u0628",
            /* SessionEndedText */ "\u0627\u0646\u062A\u0647\u062A \u0647\u0630\u0647 \u0627\u0644\u062C\u0644\u0633\u0629.",
            /* UploadNetworkHeading */ "\u0645\u062A\u0649 \u0646\u0631\u0641\u0639 \u062A\u0633\u062C\u064A\u0644\u0627\u062A\u0643",
            /* UploadNetworkIntroduction */ "\u0646\u0631\u0641\u0639 \u062A\u0633\u062C\u064A\u0644 \u0634\u0627\u0634\u062A\u0643 \u0625\u0644\u0649 \u0645\u0637\u0648\u0631\u064A \u0627\u0644\u0644\u0639\u0628\u0629. \u0627\u062E\u062A\u0631 \u0628\u064A\u0646 \u0627\u0633\u062A\u062E\u062F\u0627\u0645 \u0628\u064A\u0627\u0646\u0627\u062A \u0627\u0644\u062C\u0648\u0627\u0644 \u0644\u0630\u0644\u0643 \u0623\u0648 \u0627\u0644\u0627\u0646\u062A\u0638\u0627\u0631 \u062D\u062A\u0649 \u062A\u062A\u0635\u0644 \u0628\u0634\u0628\u0643\u0629 \u0648\u0627\u064A \u0641\u0627\u064A. \u064A\u0633\u062A\u0645\u0631 \u0627\u0644\u062A\u0633\u062C\u064A\u0644 \u0641\u064A \u0627\u0644\u062D\u0627\u0644\u062A\u064A\u0646\u060C \u0648\u064A\u0628\u0642\u0649 \u0643\u0644 \u062A\u0633\u062C\u064A\u0644 \u0639\u0644\u0649 \u0647\u0630\u0627 \u0627\u0644\u062C\u0647\u0627\u0632 \u0625\u0644\u0649 \u0623\u0646 \u064A\u0645\u0643\u0646 \u0625\u0631\u0633\u0627\u0644\u0647.",
            /* UploadNetworkFootnote */ "\u0646\u062D\u0641\u0638 \u0625\u062C\u0627\u0628\u062A\u0643 \u0639\u0644\u0649 \u0647\u0630\u0627 \u0627\u0644\u062C\u0647\u0627\u0632 \u0648\u0646\u0639\u062A\u0645\u062F\u0647\u0627 \u0641\u064A \u0643\u0644 \u0645\u0631\u0629 \u062A\u0644\u0639\u0628 \u0641\u064A\u0647\u0627.",
            /* WiFiOnlyTitle */ "\u0627\u0644\u0631\u0641\u0639 \u0639\u0628\u0631 \u0648\u0627\u064A \u0641\u0627\u064A \u0641\u0642\u0637",
            /* WiFiOnlyExplanation */ "\u062A\u0628\u0642\u0649 \u0627\u0644\u062A\u0633\u062C\u064A\u0644\u0627\u062A \u0639\u0644\u0649 \u0647\u0630\u0627 \u0627\u0644\u062C\u0647\u0627\u0632 \u062D\u062A\u0649 \u062A\u062A\u0635\u0644 \u0628\u0634\u0628\u0643\u0629 \u0648\u0627\u064A \u0641\u0627\u064A. \u0644\u0646 \u0646\u0631\u0641\u0639 \u0623\u064A \u0634\u064A\u0621 \u0639\u0628\u0631 \u0628\u064A\u0627\u0646\u0627\u062A \u0627\u0644\u062C\u0648\u0627\u0644.",
            /* WiFiAndMobileDataTitle */ "\u0627\u0644\u0631\u0641\u0639 \u0639\u0628\u0631 \u0648\u0627\u064A \u0641\u0627\u064A \u0623\u0648 \u0628\u064A\u0627\u0646\u0627\u062A \u0627\u0644\u062C\u0648\u0627\u0644",
            /* WiFiAndMobileDataExplanation */ "\u0646\u0631\u0641\u0639 \u0627\u0644\u062A\u0633\u062C\u064A\u0644\u0627\u062A \u0641\u0648\u0631 \u062A\u0648\u0641\u0631 \u0627\u0644\u0627\u062A\u0635\u0627\u0644\u060C \u0648\u0642\u062F \u064A\u0633\u062A\u0647\u0644\u0643 \u0630\u0644\u0643 \u0646\u062D\u0648 {0} \u0645\u064A\u063A\u0627\u0628\u0627\u064A\u062A \u0645\u0646 \u0628\u064A\u0627\u0646\u0627\u062A \u0627\u0644\u062C\u0648\u0627\u0644 \u0639\u0646 \u0643\u0644 \u062F\u0642\u064A\u0642\u0629 \u0644\u0639\u0628.",
            /* LanguageSwitch */ "English"
        };

        /// <summary>One text in one language.</summary>
        internal static string Get(ProtokitePlaytestPanelText text, ProtokitePlaytestTextLanguage language)
            => (language == ProtokitePlaytestTextLanguage.Arabic ? Arabic : English)[(int)text];

        /// <summary>A text with {0} and {1} in it, filled with Western digits in either language.</summary>
        internal static string Format(ProtokitePlaytestPanelText text, ProtokitePlaytestTextLanguage language, params object[] values)
            => string.Format(CultureInfo.InvariantCulture, Get(text, language), values);

        /// <summary>The other language: what the form's language switch changes to.</summary>
        internal static ProtokitePlaytestTextLanguage Other(ProtokitePlaytestTextLanguage language)
            => language == ProtokitePlaytestTextLanguage.Arabic ? ProtokitePlaytestTextLanguage.English : ProtokitePlaytestTextLanguage.Arabic;
    }
}
