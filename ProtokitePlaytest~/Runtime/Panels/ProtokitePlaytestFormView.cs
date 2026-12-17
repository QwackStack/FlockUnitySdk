using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace Protokite.Playtest
{
    /// <summary>
    /// The feedback form as the player sees it, built entirely from the published form: every question, label, help text and option
    /// comes from Protokite, so a studio editing its form needs no new build. A question of a kind this package does not know is a
    /// text box, as Protokite reads it. Problems are shown only once sending is tried: a form complaining while someone types reads
    /// as broken.
    /// </summary>
    internal sealed class ProtokitePlaytestFormView
    {
        internal const string SendButtonName = "protokite-form-send";
        internal const string CloseButtonName = "protokite-form-close";
        internal const string SendRecordingButtonName = "protokite-form-send-recording";
        internal const string RecordingNoteName = "protokite-form-recording-note";
        internal const string NotSentName = "protokite-form-not-sent";
        internal const string LogoRowName = "protokite-form-logos";
        internal const string FooterLogoName = "protokite-form-footer-logo";
        internal const string IconName = "protokite-form-icon";

        /// <summary>The name <see cref="Resources.Load(string)"/> finds the form's icon under, drawn left of its title.</summary>
        internal const string IconResource = "ProtokitePlaytestFormIcon";

        /// <summary>The form's own colours, as drawn on screen: a paler card than the questions' and lighter words on it.</summary>
        internal static readonly Color CardColour = new Color32(57, 63, 75, 240);
        private static readonly Color TextColour = new Color32(246, 247, 250, 255);
        private static readonly Color HelpColour = new Color32(206, 211, 221, 255);
        private static readonly Color ProblemColour = new Color32(255, 174, 166, 255);
        private static readonly Color LineColour = new Color32(129, 134, 147, 255);
        private static readonly Color InputColour = new Color32(15, 15, 15, 255);
        private static readonly Color InputBorderColour = new Color32(52, 53, 53, 255);
        private static readonly Color ChoiceColour = new Color32(19, 19, 22, 255);

        internal const string SendRecordingText = "Upload your recording";
        internal const string SendRecordingExplanation = "Stops recording for the rest of this session and sends what was recorded.";
        internal const string RecordingOnItsWay = "Your video is on its way. Recording has stopped for the rest of this session.";

        private readonly ProtokitePlaytestForm _form;
        private readonly Func<ProtokitePlaytestFormAnswers, string> _send;
        private readonly Action _close;
        private readonly Func<bool> _canSendRecording;
        private readonly Func<bool> _sendRecording;
        private readonly Func<bool> _theGameKeepsTheCursorLocked;
        private readonly Action _pressIgnoredForALockedCursor;
        private readonly double _shownAt;
        private readonly Dictionary<string, Label> _problemLabels = new Dictionary<string, Label>(StringComparer.Ordinal);
        private readonly Dictionary<string, Action> _pressed = new Dictionary<string, Action>(StringComparer.Ordinal);
        private readonly Label _notSent;
        private readonly VisualElement _recordingRow;
        private readonly Label _recordingNote;
        private readonly ScrollView _questions;
        private bool _askedForTheRecording;

        /// <summary>
        /// The view over <paramref name="answers"/>. <paramref name="send"/> hears answers Protokite would take and says why they could
        /// not be sent, or null. While <paramref name="theGameKeepsTheCursorLocked"/> says so, a mouse press on Send, Close or the recording
        /// button is ignored and <paramref name="pressIgnoredForALockedCursor"/> told: it lands at the centre, not where the player aimed.
        /// <paramref name="logos"/> are drawn in a row above the title, each <paramref name="logoHeight"/> points tall; none, no row.
        /// <paramref name="footerLogo"/> is drawn at the bottom left, on the row of Close and Send, <paramref name="footerLogoHeight"/> points tall.
        /// </summary>
        internal ProtokitePlaytestFormView(ProtokitePlaytestForm form, ProtokitePlaytestFormAnswers answers, Func<ProtokitePlaytestFormAnswers, string> send,
            Action close, Func<bool> canSendRecording, Func<bool> sendRecording, Func<bool> theGameKeepsTheCursorLocked, Action pressIgnoredForALockedCursor,
            IReadOnlyList<Texture2D> logos = null, float logoHeight = ProtokitePlaytestSettings.DefaultFeedbackFormLogoHeight,
            Texture2D footerLogo = null, float footerLogoHeight = ProtokitePlaytestSettings.DefaultFeedbackFormFooterLogoHeight)
        {
            _form = form;
            Answers = answers;
            _send = send;
            _close = close;
            _canSendRecording = canSendRecording;
            _sendRecording = sendRecording;
            _theGameKeepsTheCursorLocked = theGameKeepsTheCursorLocked;
            _pressIgnoredForALockedCursor = pressIgnoredForALockedCursor;
            _shownAt = Time.realtimeSinceStartupAsDouble;

            Root = new VisualElement { name = "protokite-form" };
            Root.style.flexShrink = 1;
            Root.style.flexDirection = FlexDirection.Column;
            // Escape in a text field puts back what it held when it was focused (measured): here it is kept from the field.
            Root.RegisterCallback<KeyDownEvent>(KeepEscapeFromTheTextField, TrickleDown.TrickleDown);

            VisualElement logoRow = LogoRow(logos, logoHeight);
            if (logoRow != null)
                Root.Add(logoRow);
            VisualElement titleRow = new VisualElement();
            titleRow.style.flexDirection = FlexDirection.Row;
            titleRow.style.alignItems = Align.Center;
            Texture2D icon = Resources.Load<Texture2D>(IconResource);
            if (icon != null)
            {
                VisualElement iconImage = Logo(IconName, icon, 21);
                iconImage.style.marginRight = 8;
                titleRow.Add(iconImage);
            }
            Label title = ProtokitePlaytestPanel.Text(string.IsNullOrWhiteSpace(form.Title) ? "Feedback" : form.Title, 17.5f, TextColour, bold: true);
            title.style.flexShrink = 1;
            titleRow.Add(title);
            Root.Add(titleRow);
            if (!string.IsNullOrWhiteSpace(form.Description))
            {
                Label description = ProtokitePlaytestPanel.Text(form.Description, 10, HelpColour);
                description.style.marginTop = 4;
                Root.Add(description);
            }

            // Scrolled by the wheel and to whichever question takes focus; with no theme a scroll bar would draw unstyled.
            _questions = new ScrollView(ScrollViewMode.Vertical) { name = "protokite-form-questions" };
            _questions.verticalScrollerVisibility = ScrollerVisibility.Hidden;
            _questions.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            _questions.style.flexShrink = 1;
            _questions.style.marginTop = 13;
            _questions.RegisterCallback<FocusInEvent>(e =>
            {
                if (e.target is VisualElement focused)
                    _questions.ScrollTo(focused);
            });
            Root.Add(_questions);
            foreach (ProtokitePlaytestFormField field in form.Fields)
                _questions.Add(BuildQuestion(field));

            _notSent = ProtokitePlaytestPanel.Text("", 9, ProblemColour);
            _notSent.name = NotSentName;
            _notSent.style.marginTop = 5;
            _notSent.style.display = DisplayStyle.None;
            Root.Add(_notSent);

            _recordingRow = new VisualElement();
            _recordingRow.style.marginTop = 9;
            _recordingRow.style.alignItems = Align.Center;
            Button sendRecordingButton = ActionButton(SendRecordingButtonName, SendRecordingText, SendTheRecording);
            sendRecordingButton.tooltip = SendRecordingExplanation;
            _recordingRow.Add(sendRecordingButton);
            Label explanation = ProtokitePlaytestPanel.Text(SendRecordingExplanation, 9, HelpColour);
            explanation.style.marginTop = 2;
            _recordingRow.Add(explanation);
            Root.Add(_recordingRow);
            _recordingNote = ProtokitePlaytestPanel.Text(RecordingOnItsWay, 9, HelpColour);
            _recordingNote.name = RecordingNoteName;
            _recordingNote.style.marginTop = 9;
            Root.Add(_recordingNote);
            UpdateRecordingRow();
            // A recording can reach a limit while the form is open, so the offer follows it.
            Root.schedule.Execute(UpdateRecordingRow).Every(500);

            VisualElement buttons = new VisualElement();
            buttons.style.flexDirection = FlexDirection.Row;
            buttons.style.justifyContent = Justify.FlexEnd;
            buttons.style.alignItems = Align.Center;
            buttons.style.marginTop = 11;
            if (footerLogo != null)
            {
                VisualElement footer = Logo(FooterLogoName, footerLogo, footerLogoHeight);
                // Takes the row's free space on its left, so Close and Send stay at the right; on a narrow screen it is drawn smaller, never the buttons.
                footer.style.marginRight = StyleKeyword.Auto;
                footer.style.flexShrink = 1;
                footer.style.minWidth = 0;
                buttons.Add(footer);
            }
            Button closeButton = ActionButton(CloseButtonName, "Close", () => _close());
            closeButton.style.flexShrink = 0;
            buttons.Add(closeButton);
            Button sendButton = ActionButton(SendButtonName, "Send", () => TrySend());
            sendButton.style.marginLeft = 7;
            sendButton.style.flexShrink = 0;
            buttons.Add(sendButton);
            Root.Add(buttons);
        }

        /// <summary>The whole form, for the panel to show.</summary>
        internal VisualElement Root { get; }

        /// <summary>What has been filled in so far.</summary>
        internal ProtokitePlaytestFormAnswers Answers { get; }

        /// <summary>The name of one logo in the row, counted from 0 among the logos drawn.</summary>
        internal static string LogoName(int index) => "protokite-form-logo-" + index;

        // The game's own logos, each at one height and its image's shape, centred in one row with a line under it. An empty slot is left out.
        private static VisualElement LogoRow(IReadOnlyList<Texture2D> logos, float height)
        {
            if (logos == null)
                return null;
            VisualElement row = new VisualElement { name = LogoRowName };
            row.style.flexDirection = FlexDirection.Row;
            row.style.flexWrap = Wrap.Wrap;
            row.style.justifyContent = Justify.Center;
            row.style.alignItems = Align.Center;
            row.style.flexShrink = 0;
            row.style.paddingBottom = 7;
            row.style.marginBottom = 11;
            row.style.borderBottomWidth = 1;
            row.style.borderBottomColor = LineColour;
            foreach (Texture2D image in logos)
            {
                if (image == null)
                    continue;
                VisualElement logo = Logo(LogoName(row.childCount), image, height);
                logo.style.marginLeft = 11;
                logo.style.marginRight = 11;
                row.Add(logo);
            }
            return row.childCount > 0 ? row : null;
        }

        // One image at one height in its own shape, which a click passes through.
        private static VisualElement Logo(string name, Texture2D image, float height)
        {
            VisualElement logo = new VisualElement { name = name, pickingMode = PickingMode.Ignore };
            logo.style.backgroundImage = new StyleBackground(image);
            logo.style.height = height;
            logo.style.width = height * image.width / image.height;
            logo.style.flexShrink = 0;
            // Kept in its shape when drawn narrower than its width.
#if UNITY_2022_2_OR_NEWER
            logo.style.backgroundSize = new BackgroundSize(BackgroundSizeType.Contain);
#else
            logo.style.unityBackgroundScaleMode = ScaleMode.ScaleToFit;
#endif
            return logo;
        }

        /// <summary>The name of the element answering one question, for tests and probes.</summary>
        internal static string AnswerName(string fieldId) => "protokite-form-answer-" + fieldId;

        /// <summary>The name of the label showing one question's problem.</summary>
        internal static string ProblemName(string fieldId) => "protokite-form-problem-" + fieldId;

        /// <summary>The name of one choice under a question: a rating's score or a select's option, counted from 0.</summary>
        internal static string ChoiceName(string fieldId, int index) => "protokite-form-choice-" + fieldId + "-" + index;

        /// <summary>Checks the answers and hands them over when Protokite would take them; the problems shown, for tests.</summary>
        internal IReadOnlyList<ProtokitePlaytestFormProblem> TrySendForTesting() => TrySend();

        /// <summary>What pressing the named button does, past the moment and cursor rules, for tests of a view in no panel, where no event is dispatched.</summary>
        internal void PressForTesting(string buttonName) => _pressed[buttonName]();

        private IReadOnlyList<ProtokitePlaytestFormProblem> TrySend()
        {
            IReadOnlyList<ProtokitePlaytestFormProblem> problems = Answers.FindProblems(_form);
            HashSet<string> withProblems = new HashSet<string>(StringComparer.Ordinal);
            foreach (ProtokitePlaytestFormProblem problem in problems)
            {
                withProblems.Add(problem.FieldId);
                if (_problemLabels.TryGetValue(problem.FieldId, out Label label))
                {
                    label.text = problem.Message;
                    label.style.display = DisplayStyle.Flex;
                }
            }
            foreach (KeyValuePair<string, Label> label in _problemLabels)
            {
                if (!withProblems.Contains(label.Key))
                    label.Value.style.display = DisplayStyle.None;
            }
            if (problems.Count > 0)
            {
                ShowNotSent("Some answers need a look: see the notes above, then send again.");
                return problems;
            }
            string whyNot = _send(Answers);
            if (whyNot != null)
                ShowNotSent("Your report could not be sent: " + whyNot);
            return problems;
        }

        private void ShowNotSent(string text)
        {
            _notSent.text = text;
            _notSent.style.display = DisplayStyle.Flex;
        }

        private void SendTheRecording()
        {
            // Remembered here: one recording a launch, so asking twice could only send the same video again. The note only when sending began.
            _askedForTheRecording = true;
            bool began = _sendRecording();
            _recordingNote.style.display = began ? DisplayStyle.Flex : DisplayStyle.None;
            _recordingRow.style.display = DisplayStyle.None;
        }

        private void UpdateRecordingRow()
        {
            _recordingRow.style.display = !_askedForTheRecording && _canSendRecording() ? DisplayStyle.Flex : DisplayStyle.None;
            if (!_askedForTheRecording)
                _recordingNote.style.display = DisplayStyle.None;
        }

        private void KeepEscapeFromTheTextField(KeyDownEvent press)
        {
            if (press.keyCode != KeyCode.Escape)
                return;
            Focusable focused = Root.panel?.focusController?.focusedElement;
            if (!(focused is VisualElement element) || (!(element is TextField) && element.GetFirstAncestorOfType<TextField>() == null))
                return;
            // Stopped only: blurring the field here, mid-dispatch, left the next click lost or handled after the keys that followed it (measured).
            press.StopImmediatePropagation();
        }

        private VisualElement BuildQuestion(ProtokitePlaytestFormField field)
        {
            VisualElement question = new VisualElement { name = "protokite-form-question-" + field.Id };
            question.style.marginBottom = 12;

            Label label = ProtokitePlaytestPanel.Text(field.Label + (field.Required ? " *" : ""), 11.5f, TextColour, bold: true);
            question.Add(label);
            if (!string.IsNullOrWhiteSpace(field.HelpText))
            {
                Label help = ProtokitePlaytestPanel.Text(field.HelpText, 9, HelpColour);
                help.style.marginTop = 2;
                question.Add(help);
            }

            VisualElement answer = BuildAnswer(field);
            answer.style.marginTop = 5;
            question.Add(answer);

            Label problem = ProtokitePlaytestPanel.Text("", 9, ProblemColour);
            problem.name = ProblemName(field.Id);
            problem.style.marginTop = 3;
            problem.style.display = DisplayStyle.None;
            question.Add(problem);
            _problemLabels[field.Id] = problem;
            return question;
        }

        private VisualElement BuildAnswer(ProtokitePlaytestFormField field)
        {
            if (ProtokitePlaytestFormAnswers.IsKind(field, ProtokitePlaytestFormFieldTypes.Rating))
            {
                int lowest = ProtokitePlaytestRatings.Lowest;
                string[] ratings = new string[ProtokitePlaytestRatings.Highest - lowest + 1];
                for (int i = 0; i < ratings.Length; i++)
                    ratings[i] = (lowest + i).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return BuildChoices(field, ratings, index => Answers.GetRating(field.Id) == lowest + index,
                    index => Answers.SetRating(field.Id, Answers.GetRating(field.Id) == lowest + index ? 0 : lowest + index), 29);
            }
            if (ProtokitePlaytestFormAnswers.IsKind(field, ProtokitePlaytestFormFieldTypes.Select))
            {
                IReadOnlyList<string> options = field.Options;
                string[] titles = new string[options.Count];
                for (int i = 0; i < options.Count; i++)
                    titles[i] = options[i];
                // Picking the chosen one again takes it back, so an optional question can be left unanswered after all.
                return BuildChoices(field, titles, index => string.Equals(Answers.GetText(field.Id), options[index], StringComparison.Ordinal),
                    index => Answers.SetChosenOption(field.Id, string.Equals(Answers.GetText(field.Id), options[index], StringComparison.Ordinal) ? "" : options[index]));
            }
            if (ProtokitePlaytestFormAnswers.IsKind(field, ProtokitePlaytestFormFieldTypes.Checkbox))
                return BuildCheckbox(field);
            // Text, many-line text, and every kind this package does not know, which Protokite reads as text.
            return BuildText(field, ProtokitePlaytestFormAnswers.IsKind(field, ProtokitePlaytestFormFieldTypes.TextArea));
        }

        private VisualElement BuildText(ProtokitePlaytestFormField field, bool manyLines)
        {
            TextField text = new TextField { name = AnswerName(field.Id), multiline = manyLines };
#if UNITY_2022_1_OR_NEWER
            // A click puts the caret where it lands rather than selecting everything: a release handled after the first keys (measured,
            // IL2CPP) selected what they typed for the next key to replace, and an answer brought back unsent would go on one key press.
            text.selectAllOnFocus = false;
            text.selectAllOnMouseUp = false;
#endif
            text.SetValueWithoutNotify(Answers.GetText(field.Id));
            text.style.marginLeft = 0;
            text.style.marginRight = 0;
            text.style.fontSize = 9;
            text.style.height = manyLines ? 64 : 18;
            // With no theme the box a player types into has no size or look, and a click would miss it (measured): given both here.
            VisualElement input = text.Q(className: TextField.inputUssClassName);
            if (input != null)
            {
                input.style.flexGrow = 1;
                input.style.backgroundColor = InputColour;
                input.style.color = TextColour;
                input.style.paddingLeft = 4;
                input.style.paddingRight = 4;
                input.style.paddingTop = 2;
                input.style.paddingBottom = 2;
                input.style.whiteSpace = manyLines ? WhiteSpace.Normal : WhiteSpace.NoWrap;
                ProtokitePlaytestPanel.SetBorder(input.style, 1, InputBorderColour);
                ProtokitePlaytestPanel.SetRadius(input.style, 3);
                text.RegisterCallback<FocusInEvent>(_ => ProtokitePlaytestPanel.SetBorder(input.style, 1, ProtokitePlaytestPanel.OptionFocusBorderColour));
                text.RegisterCallback<FocusOutEvent>(_ => ProtokitePlaytestPanel.SetBorder(input.style, 1, InputBorderColour));
            }
            text.RegisterValueChangedCallback(change => Answers.SetText(field.Id, change.newValue));
            return text;
        }

        // width: every choice as wide as this (a row of scores), or 0 for each as wide as its words.
        private VisualElement BuildChoices(ProtokitePlaytestFormField field, string[] titles, Func<int, bool> isChosen, Action<int> choose, float width = 0)
        {
            VisualElement row = new VisualElement { name = AnswerName(field.Id) };
            row.style.flexDirection = FlexDirection.Row;
            row.style.flexWrap = Wrap.Wrap;
            List<Button> buttons = new List<Button>();
            Action redraw = () =>
            {
                for (int i = 0; i < buttons.Count; i++)
                    buttons[i].style.backgroundColor = isChosen(i) ? ProtokitePlaytestPanel.OptionChosenColour : ChoiceColour;
            };
            for (int i = 0; i < titles.Length; i++)
            {
                int index = i;
                Button choice = new Button { name = ChoiceName(field.Id, i), text = titles[i] };
                Action pressed = () =>
                {
                    choose(index);
                    redraw();
                };
                choice.clicked += pressed;
                _pressed[choice.name] = pressed;
                StyleButton(choice);
                if (width > 0)
                    choice.style.width = width;
                choice.style.marginRight = 4;
                choice.style.marginBottom = 4;
                buttons.Add(choice);
                row.Add(choice);
            }
            redraw();
            return row;
        }

        private VisualElement BuildCheckbox(ProtokitePlaytestFormField field)
        {
            // Recorded unticked straight away: Protokite counts a checkbox as answered either way, so a required one is satisfied unticked.
            if (!Answers.IsAnswered(field.Id))
                Answers.SetChecked(field.Id, false);
            Button box = new Button { name = AnswerName(field.Id), text = "" };
            StyleButton(box);
            box.style.width = 16;
            box.style.height = 16;
            Action redraw = () => box.style.backgroundColor = Answers.IsChecked(field.Id) ? ProtokitePlaytestPanel.OptionChosenColour : InputColour;
            Action pressed = () =>
            {
                Answers.SetChecked(field.Id, !Answers.IsChecked(field.Id));
                redraw();
            };
            box.clicked += pressed;
            _pressed[box.name] = pressed;
            redraw();
            return box;
        }

        // Send, Close and the recording: a press in the first half second, or one under a cursor the game keeps locking, is ignored.
        private Button ActionButton(string name, string text, Action pressed)
        {
            Button button = new Button { name = name, text = text };
            button.clickable.clickedWithEventInfo += press =>
            {
                if (Time.realtimeSinceStartupAsDouble - _shownAt < ProtokitePlaytestPanel.SecondsBeforeAnAnswerCounts)
                    return;
                if ((press is IPointerEvent || press is IMouseEvent) && _theGameKeepsTheCursorLocked())
                {
                    _pressIgnoredForALockedCursor();
                    return;
                }
                pressed();
            };
            _pressed[name] = pressed;
            StyleButton(button);
            button.style.paddingLeft = 11;
            button.style.paddingRight = 11;
            return button;
        }

        // No theme gives a button a look, hover or focus, so each gives itself one.
        private static void StyleButton(Button button)
        {
            button.style.marginLeft = 0;
            button.style.marginTop = 0;
            button.style.paddingTop = 2;
            button.style.paddingBottom = 2;
            button.style.paddingLeft = 7;
            button.style.paddingRight = 7;
            button.style.color = TextColour;
            button.style.fontSize = 9;
            button.style.unityTextAlign = TextAnchor.MiddleCenter;
            button.style.backgroundColor = ProtokitePlaytestPanel.OptionColour;
            ProtokitePlaytestPanel.SetBorder(button.style, 1, ProtokitePlaytestPanel.OptionBorderColour);
            ProtokitePlaytestPanel.SetRadius(button.style, 3);
            button.RegisterCallback<FocusInEvent>(_ => ProtokitePlaytestPanel.SetBorder(button.style, 2, ProtokitePlaytestPanel.OptionFocusBorderColour));
            button.RegisterCallback<FocusOutEvent>(_ => ProtokitePlaytestPanel.SetBorder(button.style, 1, ProtokitePlaytestPanel.OptionBorderColour));
        }
    }
}
