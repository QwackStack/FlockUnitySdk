using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace Protokite.Playtest
{
    /// <summary>The consent question's words and buttons, and the pop-up its link opens. The panel draws it; the answer goes to whoever built it.</summary>
    internal static class ProtokitePlaytestConsentQuestionView
    {
        /// <summary>One answer as the player is offered it.</summary>
        internal readonly struct Option
        {
            public readonly ProtokitePlaytestConsentChoice Choice;
            public readonly string Title;

            public Option(ProtokitePlaytestConsentChoice choice, string title)
            {
                Choice = choice;
                Title = title;
            }
        }

        /// <summary>One part of what the pop-up says is collected.</summary>
        internal readonly struct Collected
        {
            public readonly string Title;
            public readonly string Explanation;

            public Collected(string title, string explanation)
            {
                Title = title;
                Explanation = explanation;
            }
        }

        internal const string WhatIsCollectedLinkName = "protokite-consent-what-is-collected-link";
        internal const string WhatIsCollectedName = "protokite-consent-what-is-collected";
        internal const string BackName = "protokite-consent-back";
        internal const string QwacksLogoName = "protokite-consent-qwacks-logo";

        /// <summary>The name <see cref="Resources.Load(string)"/> finds the Qwacks logo under, drawn at the top of the question.</summary>
        internal const string QwacksLogoResource = "ProtokitePlaytestQwacksLogo";

        /// <summary>The two answers in the order offered: everything, then nothing. Read by the buttons and the tests alike.</summary>
        internal static Option[] OptionsIn(ProtokitePlaytestTextLanguage language) => new[]
        {
            new Option(ProtokitePlaytestConsentChoice.VideoAndPlayData, ProtokitePlaytestPanelTexts.Get(ProtokitePlaytestPanelText.ConsentYes, language)),
            new Option(ProtokitePlaytestConsentChoice.Nothing, ProtokitePlaytestPanelTexts.Get(ProtokitePlaytestPanelText.ConsentNotNow, language))
        };

        /// <summary>What the pop-up explains, in order. Asked on every launch, its last row says so: the answer is not kept for the next one.</summary>
        internal static Collected[] WhatIsCollectedIn(ProtokitePlaytestTextLanguage language, bool askedOnEveryLaunch)
        {
            Collected Part(ProtokitePlaytestPanelText title, ProtokitePlaytestPanelText explanation)
                => new Collected(ProtokitePlaytestPanelTexts.Get(title, language), ProtokitePlaytestPanelTexts.Get(explanation, language));
            return new[]
            {
                Part(ProtokitePlaytestPanelText.ScreenTitle, ProtokitePlaytestPanelText.ScreenExplanation),
                Part(ProtokitePlaytestPanelText.HowItRunsTitle, ProtokitePlaytestPanelText.HowItRunsExplanation),
                Part(ProtokitePlaytestPanelText.WhoSeesItTitle, ProtokitePlaytestPanelText.WhoSeesItExplanation),
                Part(ProtokitePlaytestPanelText.NotNowTitle, ProtokitePlaytestPanelText.NotNowExplanation),
                Part(ProtokitePlaytestPanelText.OtherChoicesTitle, ProtokitePlaytestPanelText.OtherChoicesExplanation),
                Part(ProtokitePlaytestPanelText.AnswerTitle, askedOnEveryLaunch ? ProtokitePlaytestPanelText.AnswerAskedOnEveryLaunch : ProtokitePlaytestPanelText.AnswerKept)
            };
        }

        /// <summary>The name a button is found by: its answer's wire spelling.</summary>
        internal static string ButtonName(ProtokitePlaytestConsentChoice choice) => "protokite-consent-" + ProtokitePlaytestConsent.ToWire(choice);

        /// <summary>
        /// The view, drawn on <paramref name="panel"/>; <paramref name="chosen"/> hears a deliberate answer. While the game keeps the cursor
        /// locked, a mouse press is ignored and <paramref name="pressIgnoredForALockedCursor"/> told: it lands at the centre, not where the player aimed.
        /// <paramref name="askedOnEveryLaunch"/> is what the pop-up says of the answer: asked again, or saved for next time. Drawn in <paramref name="language"/>.
        /// </summary>
        internal static VisualElement Build(ProtokitePlaytestPanel panel, Action<ProtokitePlaytestConsentChoice> chosen, Action pressIgnoredForALockedCursor,
            bool askedOnEveryLaunch = false, ProtokitePlaytestTextLanguage language = ProtokitePlaytestTextLanguage.English)
        {
            Action<ProtokitePlaytestConsentChoice, EventBase> deliberate = ProtokitePlaytestPanel.DeliberateAnswers(chosen, () => panel.TheGameKeepsTheCursorLocked, pressIgnoredForALockedCursor);
            // A second click on Back lands on the answer under it, so a press this soon after the pop-up closes is ignored too.
            double answersCountFrom = 0;
            List<Button> answers = new List<Button>();
            foreach (Option option in OptionsIn(language))
            {
                ProtokitePlaytestConsentChoice choice = option.Choice;
                answers.Add(ProtokitePlaytestPanel.AnswerButton(ButtonName(choice), option.Title, null, press =>
                {
                    if (Time.realtimeSinceStartupAsDouble >= answersCountFrom)
                        deliberate(choice, press);
                    else
                        ProtokitePlaytestPanel.RefusePress(press);
                }, offeredFirst: answers.Count == 0));
            }
            Button link = ProtokitePlaytestPanel.LinkButton(WhatIsCollectedLinkName, ProtokitePlaytestPanelTexts.Get(ProtokitePlaytestPanelText.WhatIsCollectedLink, language),
                () => panel.ShowOnTop(BuildWhatIsCollected(() =>
                {
                    panel.CloseOnTop();
                    answersCountFrom = Time.realtimeSinceStartupAsDouble + ProtokitePlaytestPanel.SecondsBeforeAnAnswerCounts;
                }, askedOnEveryLaunch, language)));
            VisualElement view = ProtokitePlaytestPanel.QuestionView("protokite-consent-question", ProtokitePlaytestPanelTexts.Get(ProtokitePlaytestPanelText.ConsentHeading, language),
                ProtokitePlaytestPanelTexts.Get(ProtokitePlaytestPanelText.ConsentExplanation, language), answers, null, link);
            Texture2D logo = Resources.Load<Texture2D>(QwacksLogoResource);
            if (logo != null)
                view.Insert(0, QwacksLogo(logo));
            // Never Yes: the keys a player walks and jumps with would then give consent by accident.
            ProtokitePlaytestPanel.SelectFirst(view, view.Q<Button>(ButtonName(ProtokitePlaytestConsentChoice.Nothing)));
            ProtokitePlaytestPanel.DrawIn(view, language);
            return view;
        }

        // Centred above the heading, at a fixed size whatever the image's own.
        private static Image QwacksLogo(Texture2D logo)
        {
            Image image = new Image { name = QwacksLogoName, image = logo, scaleMode = ScaleMode.ScaleToFit };
            image.pickingMode = PickingMode.Ignore;
            image.style.width = 32;
            image.style.height = 32;
            image.style.alignSelf = Align.Center;
            image.style.marginBottom = 8;
            return image;
        }

        private static VisualElement BuildWhatIsCollected(Action back, bool askedOnEveryLaunch, ProtokitePlaytestTextLanguage language)
        {
            VisualElement view = new VisualElement { name = WhatIsCollectedName };
            Label heading = ProtokitePlaytestPanel.Text(ProtokitePlaytestPanelTexts.Get(ProtokitePlaytestPanelText.WhatIsCollectedTitle, language), 16.5f, ProtokitePlaytestPanel.TextColour, bold: true);
            heading.style.marginBottom = 9;
            view.Add(heading);
            // Scrolled on a short screen, with Back below it always in sight; with no theme a scroll bar would draw unstyled.
            ScrollView parts = new ScrollView(ScrollViewMode.Vertical);
            parts.verticalScrollerVisibility = ScrollerVisibility.Hidden;
            parts.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            parts.style.flexShrink = 1;
            view.Add(parts);
            foreach (Collected part in WhatIsCollectedIn(language, askedOnEveryLaunch))
            {
                parts.Add(ProtokitePlaytestPanel.Text(part.Title, 10.5f, ProtokitePlaytestPanel.TextColour, bold: true));
                Label explanation = ProtokitePlaytestPanel.Text(part.Explanation, 9, ProtokitePlaytestPanel.HelpColour);
                explanation.style.marginTop = 1;
                explanation.style.marginBottom = 7;
                parts.Add(explanation);
            }
            Button backButton = ProtokitePlaytestPanel.AnswerButton(BackName, ProtokitePlaytestPanelTexts.Get(ProtokitePlaytestPanelText.Back, language), null, _ => back());
            backButton.style.marginTop = 4;
            backButton.style.marginBottom = 0;
            view.Add(backButton);
            ProtokitePlaytestPanel.SelectFirst(view, backButton);
            ProtokitePlaytestPanel.DrawIn(view, language);
            return view;
        }
    }
}
