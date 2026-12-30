using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Rendering;
#if UNITY_6000_1_OR_NEWER
using FontAsset = UnityEngine.TextCore.Text.FontAsset;
#endif
using UnityEngine.UIElements;
using Cursor = UnityEngine.Cursor;

namespace Protokite.Playtest
{
    /// <summary>
    /// A full-screen UI Toolkit panel the playtest draws over the game, built from code with the package's empty theme: nothing
    /// to import, and no EventSystem of the game's needed. It holds one view at a time, so a second question can follow the first.
    /// </summary>
    internal sealed class ProtokitePlaytestPanel
    {
        // Above the game's own UI Toolkit panels and canvases.
        internal const float SortingOrder = 30000f;
        // Runtime/Resources/ProtokitePlaytestPanelSettings.asset, which holds Runtime/Resources/ProtokitePlaytestPanelTheme.tss.
        internal const string PanelSettingsResource = "ProtokitePlaytestPanelSettings";
        // Runtime/Resources/ProtokitePlaytestNotoNaskhArabicUI-Regular.ttf, under the SIL Open Font License beside it: the built-in font has no Arabic letters of its own.
        internal const string ArabicFontResource = "ProtokitePlaytestNotoNaskhArabicUI-Regular";

        internal static readonly Color TextColour = new Color(0.92f, 0.93f, 0.96f, 1f);
        internal static readonly Color HelpColour = new Color(0.62f, 0.65f, 0.72f, 1f);
        internal static readonly Color ProblemColour = new Color(1f, 0.55f, 0.5f, 1f);
        internal static readonly Color OptionColour = new Color32(56, 56, 56, 255);
        internal static readonly Color OptionHighlightColour = new Color32(87, 87, 87, 255);
        internal static readonly Color OptionChosenColour = new Color(0.22f, 0.36f, 0.62f, 1f);
        internal static readonly Color OptionBorderColour = new Color32(26, 26, 26, 255);
        internal static readonly Color OptionFocusBorderColour = new Color(0.55f, 0.68f, 0.95f, 1f);
        internal static readonly Color AccentColour = new Color(0.98f, 0.76f, 0.18f, 1f);
        internal static readonly Color AccentHighlightColour = new Color(1f, 0.85f, 0.42f, 1f);
        internal static readonly Color AccentTextColour = new Color(0.07f, 0.08f, 0.10f, 1f);
        private static readonly Color CardColour = new Color32(10, 13, 18, 245);
        private static readonly Color ScreenDimColour = new Color(0f, 0f, 0f, 0.6f);

        private readonly GameObject _host;
        private readonly PanelSettings _panelSettings;
        private readonly CursorLockMode _cursorLockBefore;
        private readonly bool _cursorVisibleBefore;
        private bool _freedTheCursor;
        private int _frameTheGameLockedTheCursorAgain = int.MinValue / 2;
        private VisualElement _onTopLayer;

        private ProtokitePlaytestPanel(GameObject host, PanelSettings panelSettings, VisualElement root, VisualElement card)
        {
            _host = host;
            _panelSettings = panelSettings;
            Root = root;
            Card = card;
            _cursorLockBefore = Cursor.lockState;
            _cursorVisibleBefore = Cursor.visible;
        }

        /// <summary>The whole panel, over the whole screen.</summary>
        internal VisualElement Root { get; }

        /// <summary>The box in the middle a view is shown in.</summary>
        internal VisualElement Card { get; }

        /// <summary>The view on show, or null.</summary>
        internal VisualElement View { get; private set; }

        /// <summary>Whether this panel joins Arabic letters.</summary>
        internal bool DrawsJoinedArabic => DrawsJoinedArabicWith(_panelSettings);

        /// <summary>Whether panels on these settings hold Unity's text-shaping data: on 6000.3 only with Enable Advanced Text on, on 6000.6 always (both measured).</summary>
        internal static bool DrawsJoinedArabicWith(PanelSettings settings)
        {
#if UNITY_6000_1_OR_NEWER
            if (settings == null)
                return false;
            // The data is held by a field Unity does not make public; its serialized form is public, under whatever key a reference is written with.
            Match data = Regex.Match(JsonUtility.ToJson(settings), "\"m_ICUDataAsset\":\\{\"[^\"]+\":(-?\\d+)\\}");
            return data.Success && data.Groups[1].Value != "0";
#else
            return false;
#endif
        }

        /// <summary>Draws a view in <paramref name="language"/>: Arabic right to left in Noto Naskh Arabic UI, English as built; only on a panel that <see cref="DrawsJoinedArabic"/>.</summary>
        internal static void DrawIn(VisualElement view, ProtokitePlaytestTextLanguage language)
        {
#if UNITY_6000_1_OR_NEWER
            bool arabic = language == ProtokitePlaytestTextLanguage.Arabic;
            // A view drawn again in English loses what Arabic gave it.
            view.style.unityTextGenerator = arabic ? new StyleEnum<TextGeneratorType>(TextGeneratorType.Advanced) : new StyleEnum<TextGeneratorType>(StyleKeyword.Null);
            view.style.unityFontDefinition = arabic ? new StyleFontDefinition(FontDefinition.FromSDFFont(ArabicFont())) : new StyleFontDefinition(StyleKeyword.Null);
            view.languageDirection = arabic ? LanguageDirection.RTL : LanguageDirection.Inherit;
            if (arabic)
                view.Query<VisualElement>().ForEach(LayOutRightToLeft);
#endif
        }

        /// <summary>On an English drawing of a panel that joins Arabic: each text that starts right to left, such as a studio's Arabic question, keeps Arabic's drawing, or its letters come apart.</summary>
        internal static void JoinRightToLeftTexts(VisualElement view)
        {
#if UNITY_6000_1_OR_NEWER
            view.Query<TextElement>().ForEach(text =>
            {
                if (!StartsRightToLeft(text.text))
                    return;
                text.style.unityTextGenerator = new StyleEnum<TextGeneratorType>(TextGeneratorType.Advanced);
                text.style.unityFontDefinition = new StyleFontDefinition(FontDefinition.FromSDFFont(ArabicFont()));
                text.languageDirection = LanguageDirection.RTL;
            });
#endif
        }

#if UNITY_6000_1_OR_NEWER
        private static FontAsset _arabicFont;

        // Noto Naskh Arabic UI, falling back to the built-in font for the Latin letters it has none of (a studio's English, the switch's "English"). Made once a launch.
        private static FontAsset ArabicFont()
        {
            if (_arabicFont != null)
                return _arabicFont;
            FontAsset builtIn = FontAsset.CreateFontAsset(BuiltInFont());
            Font naskh = Resources.Load<Font>(ArabicFontResource);
            if (naskh == null)
                return _arabicFont = builtIn;
            _arabicFont = FontAsset.CreateFontAsset(naskh);
            _arabicFont.fallbackFontAssetTable = new List<FontAsset> { builtIn };
            return _arabicFont;
        }

        // A row runs from the right, sides swap, and text starts from the right; a button keeps its words centred.
        private static void LayOutRightToLeft(VisualElement element)
        {
            IStyle style = element.style;
            if (style.flexDirection == FlexDirection.Row)
                style.flexDirection = FlexDirection.RowReverse;
            if (style.alignSelf == Align.FlexStart)
                style.alignSelf = Align.FlexEnd;
            else if (style.alignSelf == Align.FlexEnd)
                style.alignSelf = Align.FlexStart;
            StyleLength margin = style.marginLeft;
            style.marginLeft = style.marginRight;
            style.marginRight = margin;
            StyleLength padding = style.paddingLeft;
            style.paddingLeft = style.paddingRight;
            style.paddingRight = padding;
            // What a studio wrote in English reads left to right inside the mirrored panel, or its last full stop leads.
            if (element is TextElement text && StartsLeftToRight(text.text))
                text.languageDirection = LanguageDirection.LTR;
            if (element is TextElement && !(element is Button))
            {
                TextAnchor anchor = style.unityTextAlign.keyword == StyleKeyword.Undefined ? style.unityTextAlign.value : TextAnchor.UpperLeft;
                style.unityTextAlign = anchor == TextAnchor.MiddleLeft ? TextAnchor.MiddleRight : anchor == TextAnchor.LowerLeft ? TextAnchor.LowerRight
                    : anchor == TextAnchor.UpperLeft ? TextAnchor.UpperRight : anchor;
            }
        }

        // A text with a letter whose first letter is right to left; no letter at all (stars, digits, nothing) is neither.
        private static bool StartsRightToLeft(string text)
        {
            foreach (char letter in text ?? "")
            {
                if (char.IsLetter(letter))
                    return !StartsLeftToRight(text);
            }
            return false;
        }

        // The first letter decides, as Unicode's own rule does: one outside the right-to-left scripts starts left to right.
        private static bool StartsLeftToRight(string text)
        {
            foreach (char letter in text ?? "")
            {
                if (char.IsLetter(letter))
                    return letter < '\u0590' || (letter > '\u08FF' && letter < '\uFB1D') || letter > '\uFEFC';
            }
            return false;
        }
#endif

        /// <summary>Whether a panel can be drawn now: playing, not in batch mode, and with graphics.</summary>
        internal static bool CanBeDrawn
            => Application.isPlaying && !Application.isBatchMode && SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null;

        /// <summary>Puts an empty panel over the game, which shows as it is around the card unless <paramref name="dimTheGame"/>. Main thread only.</summary>
        internal static ProtokitePlaytestPanel Open(string name, bool dimTheGame = false)
        {
            VisualElement root = NewDocument(name, SortingOrder, out GameObject host, out PanelSettings panelSettings);
            root.style.backgroundColor = dimTheGame ? ScreenDimColour : Color.clear;
            root.style.justifyContent = Justify.Center;
            root.style.alignItems = Align.Center;

            VisualElement card = NewCard("protokite-panel-card", 413);
            root.Add(card);
            return new ProtokitePlaytestPanel(host, panelSettings, root, card);
        }

        /// <summary>An empty UI Toolkit document over the whole screen at <paramref name="sortingOrder"/>, laid out for a 1280x720 screen, in the panels' font and text colour. Main thread only.</summary>
        internal static VisualElement NewDocument(string name, float sortingOrder, out GameObject host, out PanelSettings panelSettings)
        {
            host = new GameObject(name) { hideFlags = HideFlags.HideInHierarchy };
            Object.DontDestroyOnLoad(host);
            // The document reads its panel settings as it is enabled, so they are given before it is.
            host.SetActive(false);
            UIDocument document = host.AddComponent<UIDocument>();
            panelSettings = NewPanelSettings();
            panelSettings.name = name;
            panelSettings.scaleMode = PanelScaleMode.ScaleWithScreenSize;
            panelSettings.referenceResolution = new Vector2Int(1280, 720);
            panelSettings.screenMatchMode = PanelScreenMatchMode.MatchWidthOrHeight;
            panelSettings.match = 0.5f;
            panelSettings.sortingOrder = sortingOrder;
            document.panelSettings = panelSettings;
            host.SetActive(true);

            VisualElement root = document.rootVisualElement;
            root.style.position = Position.Absolute;
            root.style.left = 0;
            root.style.top = 0;
            root.style.right = 0;
            root.style.bottom = 0;
            // No theme is loaded, so the text has a font only if one is given; children take it from here.
            root.style.unityFontDefinition = new StyleFontDefinition(FontDefinition.FromFont(BuiltInFont()));
            root.style.color = TextColour;
            return root;
        }

        /// <summary>Shows this view in place of the one before, with the view itself focused and no button in it.</summary>
        // A focused button would be pressed by a game's own Submit key (Space, in Unity's default input), so a player jumping at the
        // game would answer unread. With nothing focused, keys reach no element at all, so the view holds focus until a key selects a button.
        internal void Show(VisualElement view)
        {
            RemoveOnTop();
            Card.Clear();
            Card.Add(view);
            View = view;
            view.focusable = true;
            view.Focus();
        }

        /// <summary>Shows a pop-up over the view, which takes no press and no focus until <see cref="CloseOnTop"/>; the pop-up itself holds focus, as a view does.</summary>
        internal void ShowOnTop(VisualElement popUp)
        {
            RemoveOnTop();
            _onTopLayer = new VisualElement { name = "protokite-panel-on-top" };
            _onTopLayer.style.position = Position.Absolute;
            _onTopLayer.style.left = 0;
            _onTopLayer.style.top = 0;
            _onTopLayer.style.right = 0;
            _onTopLayer.style.bottom = 0;
            _onTopLayer.style.backgroundColor = ScreenDimColour;
            _onTopLayer.style.justifyContent = Justify.Center;
            _onTopLayer.style.alignItems = Align.Center;
            VisualElement card = NewCard("protokite-panel-on-top-card", 373);
            // Kept on screen, so a pop-up that scrolls its middle keeps its own way out in sight.
            card.style.maxHeight = Length.Percent(92);
            // Opaque, so the question's answers do not show through it.
            card.style.backgroundColor = new Color(CardColour.r, CardColour.g, CardColour.b, 1f);
            popUp.style.flexShrink = 1;
            card.Add(popUp);
            _onTopLayer.Add(card);
            Root.Add(_onTopLayer);
            View.SetEnabled(false);
            popUp.focusable = true;
            popUp.Focus();
        }

        /// <summary>Takes the pop-up away and gives the view its presses and focus back.</summary>
        internal void CloseOnTop()
        {
            if (!RemoveOnTop())
                return;
            View.SetEnabled(true);
            View.Focus();
        }

        private bool RemoveOnTop()
        {
            if (_onTopLayer == null)
                return false;
            _onTopLayer.RemoveFromHierarchy();
            _onTopLayer = null;
            return true;
        }

        /// <summary>
        /// Once a frame while open: a game that locks or hides its cursor would leave the player no way to answer, so the cursor
        /// is shown and free until the panel closes, and put back as the game had it then.
        /// </summary>
        internal void KeepCursorFree()
        {
            if (Cursor.lockState != CursorLockMode.None)
            {
                // Freed before and locked again since: the game locks it every frame, and a click lands at the centre.
                if (_freedTheCursor && Cursor.lockState == CursorLockMode.Locked)
                    _frameTheGameLockedTheCursorAgain = Time.frameCount;
                Cursor.lockState = CursorLockMode.None;
                _freedTheCursor = true;
            }
            if (!Cursor.visible)
                Cursor.visible = true;
        }

        /// <summary>Whether the game locked the cursor again within the last frames, so a mouse press says nothing about where the player aimed.</summary>
        internal bool TheGameKeepsTheCursorLocked => Time.frameCount - _frameTheGameLockedTheCursorAgain <= 2;

        /// <summary>Takes the panel off the screen and gives the cursor back as the game had it.</summary>
        internal void Close()
        {
            // Gone already when its launch ended (a Play Mode session with domain reload off): that launch's cursor is not this one's.
            bool wasOnScreen = _host != null;
            if (wasOnScreen)
                Object.Destroy(_host);
            // The clone only: its theme is the package's own asset, which every panel shares.
            if (_panelSettings != null)
                Object.Destroy(_panelSettings);
            if (!wasOnScreen)
                return;
            Cursor.lockState = _cursorLockBefore;
            Cursor.visible = _cursorVisibleBefore;
        }

        /// <summary>
        /// A press this soon after a question appears is ignored: a player still clicking at the game (firing, say), or clicking twice on
        /// the question before, would otherwise answer one they never read, with whichever button sits under the cursor.
        /// </summary>
        internal const float SecondsBeforeAnAnswerCounts = 0.5f;

        /// <summary>
        /// Hands <paramref name="chosen"/> only a deliberate answer: none in the question's first half second, and no mouse press while
        /// <paramref name="theGameKeepsTheCursorLocked"/> says so (it lands at the centre, not where the player aimed), which
        /// <paramref name="pressIgnoredForALockedCursor"/> is told of. Made as the question is shown.
        /// </summary>
        internal static System.Action<TChoice, EventBase> DeliberateAnswers<TChoice>(System.Action<TChoice> chosen, System.Func<bool> theGameKeepsTheCursorLocked,
            System.Action pressIgnoredForALockedCursor)
        {
            double shownAt = Time.realtimeSinceStartupAsDouble;
            return (choice, press) =>
            {
                if (Time.realtimeSinceStartupAsDouble - shownAt < SecondsBeforeAnAnswerCounts)
                {
                    RefusePress(press);
                    return;
                }
                if ((press is IPointerEvent || press is IMouseEvent) && theGameKeepsTheCursorLocked())
                {
                    RefusePress(press);
                    pressIgnoredForALockedCursor();
                    return;
                }
                chosen(choice);
            };
        }

        /// <summary>A refused press gives focus back to the view: the press already focused its button, which the game's Submit key would then press.</summary>
        internal static void RefusePress(EventBase press)
        {
            VisualElement pressed = press.target as VisualElement;
            Button button = pressed as Button ?? pressed?.GetFirstAncestorOfType<Button>();
            button?.Blur();
            button?.parent?.Focus();
        }

        /// <summary>Makes <paramref name="first"/> what a key selects while the view has nothing selected: an arrow key, a controller's direction or Tab.</summary>
        internal static void SelectFirst(VisualElement view, Button first)
        {
            // Tab goes by these numbers, lowest first, then to everything without one.
            view.tabIndex = 1;
            first.tabIndex = 2;
            view.RegisterCallback<NavigationMoveEvent>(move =>
            {
                bool isADirection = move.direction == NavigationMoveEvent.Direction.Left || move.direction == NavigationMoveEvent.Direction.Right
                    || move.direction == NavigationMoveEvent.Direction.Up || move.direction == NavigationMoveEvent.Direction.Down;
                if (!isADirection)
                    return;
                if (move.target != view)
                {
                    // Unity would select the view itself, which surrounds every button, before the button beside this one.
                    view.focusable = false;
                    view.schedule.Execute(() => view.focusable = true);
                    return;
                }
                first.Focus();
                // Or Unity moves on from the button just selected.
                move.StopPropagation();
#if UNITY_2023_2_OR_NEWER
                view.focusController.IgnoreEvent(move);
#else
                move.PreventDefault();
#endif
            });
        }

        /// <summary>A question's heading and introduction, an optional link under it, its answers, and an optional footnote, as one view.</summary>
        internal static VisualElement QuestionView(string name, string heading, string introduction, IEnumerable<Button> answers, string footnote, Button link = null)
        {
            VisualElement view = new VisualElement { name = name };
            view.Add(Text(heading, 17.5f, TextColour, bold: true));

            Label introductionLabel = Text(introduction, 10, HelpColour);
            introductionLabel.style.marginTop = 5;
            introductionLabel.style.marginBottom = link == null ? 13 : 3;
            view.Add(introductionLabel);
            if (link != null)
            {
                link.style.marginBottom = 13;
                view.Add(link);
            }

            foreach (Button answer in answers)
                view.Add(answer);

            if (footnote != null)
            {
                Label footnoteLabel = Text(footnote, 9, HelpColour);
                footnoteLabel.style.marginTop = 4;
                view.Add(footnoteLabel);
            }
            return view;
        }

        /// <summary>A button drawn as a link: its words alone, in the accent colour, underlined, more heavily while focused.</summary>
        internal static Button LinkButton(string name, string words, System.Action pressed)
        {
            Button link = new Button(pressed) { name = name, text = words };
            link.style.alignSelf = Align.FlexStart;
            link.style.fontSize = 10;
            link.style.color = AccentColour;
            link.style.backgroundColor = Color.clear;
            link.style.marginLeft = 0;
            link.style.marginRight = 0;
            link.style.marginTop = 0;
            link.style.paddingLeft = 0;
            link.style.paddingRight = 0;
            link.style.paddingTop = 0;
            link.style.paddingBottom = 1;
            SetBorder(link.style, 0, AccentColour);
            link.style.borderBottomWidth = 1;
            link.RegisterCallback<PointerEnterEvent>(_ => link.style.color = AccentHighlightColour);
            link.RegisterCallback<PointerLeaveEvent>(_ => link.style.color = AccentColour);
            link.RegisterCallback<FocusInEvent>(_ => link.style.borderBottomWidth = 2);
            link.RegisterCallback<FocusOutEvent>(_ => link.style.borderBottomWidth = 1);
            return link;
        }

        /// <summary>An answer as a button, found by its name: its title over its explanation (none when null), with a look of its own for hover and focus; filled in the accent colour when it is the answer offered first.</summary>
        internal static Button AnswerButton(string name, string title, string explanation, System.Action<EventBase> pressed, bool offeredFirst = false)
        {
            Color resting = offeredFirst ? AccentColour : OptionColour;
            Color highlighted = offeredFirst ? AccentHighlightColour : OptionHighlightColour;
            Color border = offeredFirst ? AccentColour : OptionBorderColour;
            Button button = new Button { name = name, text = "" };
            // With the press that made it, so a mouse press is told from a key or pad press.
            button.clickable.clickedWithEventInfo += pressed;
            button.style.flexDirection = FlexDirection.Column;
            button.style.alignItems = Align.Stretch;
            button.style.marginLeft = 0;
            button.style.marginRight = 0;
            button.style.marginTop = 0;
            button.style.marginBottom = 7;
            button.style.paddingLeft = 9;
            button.style.paddingRight = 9;
            button.style.paddingTop = 8;
            button.style.paddingBottom = 8;
            button.style.backgroundColor = resting;
            SetBorder(button.style, 1, border);
            SetRadius(button.style, 3);

            Label titleLabel = Text(title, 11.5f, offeredFirst ? AccentTextColour : TextColour, bold: true);
            titleLabel.pickingMode = PickingMode.Ignore;
            button.Add(titleLabel);
            if (explanation != null)
            {
                Label explanationLabel = Text(explanation, 9, HelpColour);
                explanationLabel.pickingMode = PickingMode.Ignore;
                explanationLabel.style.marginTop = 2;
                button.Add(explanationLabel);
            }

            // No theme gives hover or focus a look, so the button gives itself one.
            button.RegisterCallback<PointerEnterEvent>(_ => button.style.backgroundColor = highlighted);
            button.RegisterCallback<PointerLeaveEvent>(_ => button.style.backgroundColor = resting);
            button.RegisterCallback<FocusInEvent>(_ => SetBorder(button.style, 2, OptionFocusBorderColour));
            button.RegisterCallback<FocusOutEvent>(_ => SetBorder(button.style, 1, border));
            return button;
        }

        internal static Label Text(string text, float size, Color colour, bool bold = false)
        {
            Label label = new Label(text);
            label.style.fontSize = size;
            label.style.color = colour;
            label.style.whiteSpace = WhiteSpace.Normal;
            label.style.unityFontStyleAndWeight = bold ? FontStyle.Bold : FontStyle.Normal;
            label.style.marginLeft = 0;
            label.style.marginRight = 0;
            label.style.paddingLeft = 0;
            label.style.paddingRight = 0;
            return label;
        }

        internal static void SetRadius(IStyle style, float radius)
        {
            style.borderTopLeftRadius = radius;
            style.borderTopRightRadius = radius;
            style.borderBottomLeftRadius = radius;
            style.borderBottomRightRadius = radius;
        }

        internal static void SetBorder(IStyle style, float width, Color colour)
        {
            style.borderLeftWidth = width;
            style.borderRightWidth = width;
            style.borderTopWidth = width;
            style.borderBottomWidth = width;
            style.borderLeftColor = colour;
            style.borderRightColor = colour;
            style.borderTopColor = colour;
            style.borderBottomColor = colour;
        }

        private static VisualElement NewCard(string name, float width)
        {
            VisualElement card = new VisualElement { name = name };
            card.style.width = width;
            card.style.maxWidth = Length.Percent(92);
            card.style.backgroundColor = CardColour;
            card.style.paddingLeft = 19;
            card.style.paddingRight = 19;
            card.style.paddingTop = 19;
            card.style.paddingBottom = 19;
            return card;
        }

        // A copy of the package's asset with its empty theme: on Unity 2021.3 settings made in code warn the moment they exist, and an empty theme made in code throws (measured).
        private static PanelSettings NewPanelSettings()
        {
            PanelSettings asset = Resources.Load<PanelSettings>(PanelSettingsResource);
            if (asset != null)
                return Object.Instantiate(asset);
            // Only if the package's asset was deleted: no theme, which logs the warning, never the exception.
            return ScriptableObject.CreateInstance<PanelSettings>();
        }

        // The font every player has: Unity renamed it in 2022.2.
        private static Font BuiltInFont()
        {
#if UNITY_2022_2_OR_NEWER
            return Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
#else
            return Resources.GetBuiltinResource<Font>("Arial.ttf");
#endif
        }
    }

    /// <summary>
    /// The time left of Session Length Minutes over the game and under the playtest's panels: digits only, in the panels' text colour
    /// with a dark shadow, a margin in from the screen's edges. Nothing in it takes a press, a key or focus, and the cursor is left as it is.
    /// </summary>
    internal sealed class ProtokitePlaytestSessionTimer
    {
        // Points at a 1280x720 screen, as the panels count them: the margin from the edges, and the digits' size for Small, Medium
        // (the feedback form title's) and Large.
        private const float Margin = 12f;
        private static readonly float[] FontSizes = { 13f, 17.5f, 25.5f };
        private static readonly Color ShadowColour = new Color(0f, 0f, 0f, 0.85f);

        private readonly GameObject _host;
        private readonly PanelSettings _panelSettings;

        private ProtokitePlaytestSessionTimer(GameObject host, PanelSettings panelSettings, VisualElement root, Label digits)
        {
            _host = host;
            _panelSettings = panelSettings;
            Root = root;
            Digits = digits;
        }

        /// <summary>The whole screen, which takes no press.</summary>
        internal VisualElement Root { get; }

        /// <summary>The time left, M:SS.</summary>
        internal Label Digits { get; }

        /// <summary>Whether the timer is on show; the hide key turns it off and on.</summary>
        internal bool IsShown
        {
            get => Root.style.display.value != DisplayStyle.None;
            set => Root.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
        }

        /// <summary>Where it is drawn among the game's panels and the playtest's: just under the playtest's.</summary>
        internal float SortingOrder => _panelSettings.sortingOrder;

        /// <summary>The digits' size, in points at a 1280x720 screen.</summary>
        internal static float FontSizeFor(ProtokitePlaytestSessionTimerSize size) => FontSizes[Mathf.Clamp((int)size, 0, FontSizes.Length - 1)];

        /// <summary>Puts the timer over the game, with no digits yet. Main thread only.</summary>
        internal static ProtokitePlaytestSessionTimer Open(ProtokitePlaytestSessionTimerPosition position, ProtokitePlaytestSessionTimerSize size, float opacity)
        {
            VisualElement root = ProtokitePlaytestPanel.NewDocument("Protokite Playtest Session Timer", ProtokitePlaytestPanel.SortingOrder - 1f,
                out GameObject host, out PanelSettings panelSettings);
            root.pickingMode = PickingMode.Ignore;
            root.style.opacity = Mathf.Clamp(opacity, 0.2f, 1f);
            root.style.paddingLeft = Margin;
            root.style.paddingRight = Margin;
            root.style.paddingTop = Margin;
            root.style.paddingBottom = Margin;
            bool atTheTop = position == ProtokitePlaytestSessionTimerPosition.TopLeft || position == ProtokitePlaytestSessionTimerPosition.TopCenter
                            || position == ProtokitePlaytestSessionTimerPosition.TopRight;
            root.style.justifyContent = atTheTop ? Justify.FlexStart : Justify.FlexEnd;
            root.style.alignItems = position == ProtokitePlaytestSessionTimerPosition.TopLeft || position == ProtokitePlaytestSessionTimerPosition.BottomLeft ? Align.FlexStart
                : position == ProtokitePlaytestSessionTimerPosition.TopRight || position == ProtokitePlaytestSessionTimerPosition.BottomRight ? Align.FlexEnd
                : Align.Center;

            Label digits = ProtokitePlaytestPanel.Text("", FontSizeFor(size), ProtokitePlaytestPanel.TextColour, bold: true);
            digits.name = "protokite-session-timer";
            digits.pickingMode = PickingMode.Ignore;
            digits.style.whiteSpace = WhiteSpace.NoWrap;
            digits.style.textShadow = new TextShadow { offset = new Vector2(1f, 1f), blurRadius = 1f, color = ShadowColour };
            root.Add(digits);
            return new ProtokitePlaytestSessionTimer(host, panelSettings, root, digits);
        }

        /// <summary>Takes the timer off the screen.</summary>
        internal void Close()
        {
            if (_host != null)
                Object.Destroy(_host);
            if (_panelSettings != null)
                Object.Destroy(_panelSettings);
        }
    }
}
