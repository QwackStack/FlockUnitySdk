using System;
using System.Collections.Generic;
using UnityEngine.UIElements;

namespace Protokite.Playtest
{
    /// <summary>The question that follows the consent question on a phone: which networks recordings may upload on. The panel draws it; the answer goes to whoever built it.</summary>
    internal static class ProtokitePlaytestUploadNetworkQuestionView
    {
        /// <summary>The name a button is found by: its answer's wire spelling.</summary>
        internal static string ButtonName(ProtokitePlaytestUploadNetworkChoice choice) => "protokite-upload-network-" + ProtokitePlaytestUploadNetwork.ToWire(choice);

        /// <summary>What uploading on mobile data costs the player, in the megabytes a minute of video comes to at the recording's bitrate.</summary>
        internal static string WiFiAndMobileDataExplanation(int megabytesAMinute, ProtokitePlaytestTextLanguage language)
            => ProtokitePlaytestPanelTexts.Format(ProtokitePlaytestPanelText.WiFiAndMobileDataExplanation, language, megabytesAMinute);

        /// <summary>The view in <paramref name="language"/>, the answer that spends none of the player's data first, with the consent question's guards on a deliberate answer.</summary>
        internal static VisualElement Build(Action<ProtokitePlaytestUploadNetworkChoice> chosen, int megabytesAMinute, Func<bool> theGameKeepsTheCursorLocked,
            Action pressIgnoredForALockedCursor, ProtokitePlaytestTextLanguage language = ProtokitePlaytestTextLanguage.English, bool askedOnEveryLaunch = false)
        {
            string Text(ProtokitePlaytestPanelText text) => ProtokitePlaytestPanelTexts.Get(text, language);
            Action<ProtokitePlaytestUploadNetworkChoice, EventBase> deliberate = ProtokitePlaytestPanel.DeliberateAnswers(chosen, theGameKeepsTheCursorLocked, pressIgnoredForALockedCursor);
            List<Button> answers = new List<Button>
            {
                ProtokitePlaytestPanel.AnswerButton(ButtonName(ProtokitePlaytestUploadNetworkChoice.WiFiOnly), Text(ProtokitePlaytestPanelText.WiFiOnlyTitle),
                    Text(ProtokitePlaytestPanelText.WiFiOnlyExplanation), press => deliberate(ProtokitePlaytestUploadNetworkChoice.WiFiOnly, press)),
                ProtokitePlaytestPanel.AnswerButton(ButtonName(ProtokitePlaytestUploadNetworkChoice.WiFiAndMobileData), Text(ProtokitePlaytestPanelText.WiFiAndMobileDataTitle),
                    WiFiAndMobileDataExplanation(megabytesAMinute, language), press => deliberate(ProtokitePlaytestUploadNetworkChoice.WiFiAndMobileData, press))
            };
            VisualElement view = ProtokitePlaytestPanel.QuestionView("protokite-upload-network-question", Text(ProtokitePlaytestPanelText.UploadNetworkHeading),
                Text(ProtokitePlaytestPanelText.UploadNetworkIntroduction), answers,
                Text(askedOnEveryLaunch ? ProtokitePlaytestPanelText.AnswerAskedOnEveryLaunch : ProtokitePlaytestPanelText.UploadNetworkFootnote));
            ProtokitePlaytestPanel.DrawIn(view, language);
            return view;
        }
    }
}
