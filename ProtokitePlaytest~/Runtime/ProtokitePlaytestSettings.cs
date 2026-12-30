using UnityEngine;

namespace Protokite.Playtest
{
    /// <summary>The project's playtest settings, kept at Assets/Resources/ProtokitePlaytestSettings.asset so every build carries them.</summary>
    public sealed class ProtokitePlaytestSettings : ScriptableObject
    {
        /// <summary>The name <see cref="Resources.Load(string)"/> finds the settings under.</summary>
        public const string ResourceName = "ProtokitePlaytestSettings";

        /// <summary>Where the settings asset is created.</summary>
        public const string AssetPath = "Assets/Resources/" + ResourceName + ".asset";

        /// <summary>The Protokite API a new project talks to: production. Set http://localhost:8020 for a local stack.</summary>
        public const string DefaultProtokiteApiUrl = "https://api-protokite.qwacks.com";

        [Tooltip("Off by default. While off, the playtest records nothing and starts no session; recordings an earlier playtest build of the game kept are still uploaded, unless the player asked the playtest to collect nothing.")]
        [SerializeField] private bool playtestingEnabled;

        [Tooltip("The Protokite API this game reports to.")]
        [SerializeField] private string protokiteApiUrl = DefaultProtokiteApiUrl;

        [Tooltip("The playtest this build joins: paste the ID from the playtest's page in Protokite (the test's ID, or the Flock version ID its SDK block shows). The editor finds the playtest's version through Flock when it changes, and only the playtest's requests to Protokite carry it; the Flock SDK keeps its own Game Version and everything set up under it. Empty: a build joins the game's newest playtest, whichever is newest when it starts (or, when the Flock SDK's Game Version is a playtest's own name, pt-<test id>, that one).")]
        [SerializeField, ProtokitePlaytestIdField] private string playtestId = "";

        // Written by the editor when Playtest ID resolves: the version ID, the Playtest ID and a fingerprint of the Flock URL and key it was resolved with.
        [SerializeField, HideInInspector] private string resolvedPlaytestVersionId = "";
        [SerializeField, HideInInspector] private string resolvedFromPlaytestId = "";
        [SerializeField, HideInInspector] private string resolvedWithFlockSettings = "";

        [Tooltip("On by default: the launch's Protokite session starts once the playtest is loaded and a Flock session has started, and the screen recording once the playtest turns video on; every session the game starts later gets a recording of its own too. Off: neither starts until the game calls ProtokitePlaytest.StartPlaytestSession and ProtokitePlaytest.StartVideoRecording. Either way a game can end them (EndPlaytestSession, StopVideoRecording) and start them again in the same launch.")]
        [SerializeField] private bool startSessionAndRecordingAutomatically = true;

        [Tooltip("0 by default: nothing ends a session but the game, or closing it. Above 0, once a launch: this many minutes after the count starts (see Start Session Timer Automatically), the feedback form opens if the playtest publishes one; when it closes, sent or not, the open session is ended (its recording stops and uploads) and a Thanks for playing screen covers the paused game until it is closed. Real time: a pause, the time scale and scene changes do not slow it.")]
        [SerializeField, Min(0f)] private float sessionLengthMinutes;

        [Tooltip("On by default: it counts once the playtest loads and consent is answered. Off: from ProtokitePlaytest.StartSessionTimer.")]
        [SerializeField] private bool startSessionTimerAutomatically = true;

        [Tooltip("On by default: while Session Length Minutes counts, the minutes and seconds left show over the game.")]
        [SerializeField] private bool showSessionTimer = true;

        [Tooltip("Where the session timer sits: a corner, or the middle of the top or bottom edge.")]
        [SerializeField] private ProtokitePlaytestSessionTimerPosition sessionTimerPosition = ProtokitePlaytestSessionTimerPosition.TopCenter;

        [Tooltip("How big the session timer's digits are; Medium is the feedback form title's size.")]
        [SerializeField] private ProtokitePlaytestSessionTimerSize sessionTimerSize = ProtokitePlaytestSessionTimerSize.Medium;

        [Tooltip("How solid the session timer is drawn, from 0.2 (faint) to 1 (solid).")]
        [SerializeField, Range(0.2f, 1f)] private float sessionTimerOpacity = 1f;

        [Tooltip("None by default. A key that hides the session timer and shows it again, for the rest of the launch.")]
        [SerializeField, ProtokitePlaytestKeyField] private KeyCode sessionTimerHideKey = KeyCode.None;

        [Tooltip("English by default. The language the playtest's own panels start in at each launch, whatever the machine's. Arabic is drawn right to left on Unity 6.1 or newer with Project Settings > UI Toolkit > Enable Advanced Text on (Unity 6000.6 needs nothing turned on); elsewhere the panels stay English and the log says why.")]
        [SerializeField] private ProtokitePlaytestTextLanguage textLanguage = ProtokitePlaytestTextLanguage.English;

        [Header("Player consent")]
        [Tooltip("On by default: the player is asked what this playtest may collect (yes, the screen and play data, or not now, nothing), and nothing is collected until they answer; on a phone that records, an answer that lets the screen be recorded is followed by which networks recordings may upload on (Wi-Fi only, or Wi-Fi and mobile data). The answers are kept on their machine for later launches. Turn it off only where players were asked another way, or for a test run with nobody to answer; everything the playtest turns on is then collected, and each session says nobody was asked.")]
        [SerializeField] private bool askThePlayerForPlaytestConsent = true;

        [Tooltip("Off by default. On, for a machine many players share (an event booth): the answer saved on the machine is not read when the game starts, so every launch puts the question, and the answer holds for that launch. No effect while Ask The Player For Playtest Consent is off.")]
        [SerializeField] private bool askForPlaytestConsentOnEveryLaunch;

        [Header("Feedback form")]
        [Tooltip("The key that opens the playtest's feedback form, and closes it again, whenever the playtest has a published form; read when the playtest loads. Click Detect Key and press the key, or choose it from the list. None: only ProtokitePlaytest.OpenFeedbackForm opens it.")]
        [SerializeField, ProtokitePlaytestKeyField] private KeyCode feedbackFormKey = KeyCode.F9;

        [Tooltip("Off by default: a playtest is about what the player was doing, and many games cannot be paused. On: the game's time scale is 0 while the form is open, and put back when it closes unless the game set another one meanwhile; a game that pauses itself too (time scale 0) while the form is open is unpaused with it.")]
        [SerializeField] private bool pauseTheGameWhileTheFormIsOpen;

        [Tooltip("Empty by default. Your own images (a studio's, an event's or its sponsors'), drawn left to right in a row above the feedback form's title. Import each with Non-Power of 2 set to None, or its shape is rounded to a power of two and drawn stretched, and with mipmaps on so it stays smooth drawn smaller. Images with transparent backgrounds suit the form's dark panel. Only the images listed here go into a build.")]
        [SerializeField] private Texture2D[] feedbackFormLogos = new Texture2D[0];

        [Tooltip("How tall each logo on the form is drawn, in points at a 1280x720 screen; each keeps its image's shape.")]
        [SerializeField, Range(16f, 96f)] private float feedbackFormLogoHeight = DefaultFeedbackFormLogoHeight;

        [Tooltip("Empty by default, when the form shows Powered by Qwacks there. One small image of your own, drawn instead at the feedback form's bottom left, on the row of Close and Send; on a narrow screen it is drawn smaller, never the buttons. Import it as the logos above.")]
        [SerializeField] private Texture2D feedbackFormFooterLogo;

        [Tooltip("How tall the footer logo is drawn, in points at a 1280x720 screen; it keeps its image's shape.")]
        [SerializeField, Range(12f, 48f)] private float feedbackFormFooterLogoHeight = DefaultFeedbackFormFooterLogoHeight;

        [Header("Video recording (64-bit Windows)")]
        [Tooltip("The widest the video is, in pixels. The screen's shape is kept, a smaller window is not enlarged, and each side is rounded down to a multiple of 16.")]
        [SerializeField, Range(16, 3840)] private int videoWidth = 1280;

        [Tooltip("The tallest the video is, in pixels. See Video Width.")]
        [SerializeField, Range(16, 2160)] private int videoHeight = 720;

        [Tooltip("Frames recorded each second of play.")]
        [SerializeField, Range(1, 60)] private int videoFramesPerSecond = 15;

        [Tooltip("The video's bitrate, in kilobits a second.")]
        [SerializeField, Range(100, 50000)] private int videoBitrateKbps = 1500;

        [Tooltip("Off by default: video is encoded on the graphics card's own video engine, and a PC whose graphics card has none records no video. On: such a PC records with Windows' own encoder on the processor instead, which costs the game frame rate.")]
        [SerializeField] private bool allowSoftwareEncoder;

        [Header("Video recording (Android)")]
        [Tooltip("On by default: Android players record the screen when the playtest's config turns video on and the player agrees. Off: Android players record no video and never ask the phone for its encoders; everything else in the playtest still runs. Read as the game starts: turned on later in a launch, it takes effect from the next one.")]
        [SerializeField] private bool recordVideoOnAndroid = true;

        [Tooltip("The longer side of the video, in pixels, whichever way the phone is held: on a 20:9 phone, 1280 records a game held sideways at 1280x576 and one held upright at 576x1280. A smaller screen is not enlarged, and each side is rounded down to a multiple of 16. A phone whose encoder does not take the size records at the next size down it does, and says so.")]
        [SerializeField, Range(320, 1920)] private int androidVideoLongSide = 1280;

        [Tooltip("Frames recorded each second of play. 30 doubles the phone's encoding work and the frames the capture copies from the screen.")]
        [SerializeField, Range(1, 30)] private int androidVideoFramesPerSecond = 15;

        [Tooltip("The video's bitrate, in kilobits a second.")]
        [SerializeField, Range(100, 20000)] private int androidVideoBitrateKbps = 1500;

        [Tooltip("Off by default: video is encoded by the phone's hardware encoder, and a phone without one records no video. On: such a phone records with Android's software encoder on the processor instead, which costs the game frame rate and battery.")]
        [SerializeField] private bool androidAllowSoftwareEncoder;

        [Tooltip("On by default: when Android says the phone has started to slow itself down for heat (thermal status moderate), video is recorded at half its frame rate until the phone cools; when Android says it is slowing the phone down enough for the player to notice (severe or above), the recording stops for the launch and what it holds is kept and uploaded as usual. Phones before Android 10 do not report their heat, and record as set.")]
        [SerializeField] private bool slowDownTheRecordingWhenThePhoneIsHot = true;

        [Tooltip("The recording stops for the launch, and what it holds is kept and uploaded as usual, when the phone's battery falls below this percentage while it is not charging. 0: never.")]
        [SerializeField, Range(0, 100)] private int stopTheRecordingBelowBatteryPercent = 15;

        [Tooltip("The most every recording kept on the phone may take together, in megabytes, in place of Recordings Disk Budget Mb. Recordings never take the phone's free space below the line where Android warns that storage is running out (500 MB, or a twentieth of the storage when that is less), so a fuller phone gives them less.")]
        [SerializeField, Min(1)] private int androidRecordingsDiskBudgetMb = 1024;

        [Header("Recordings (every platform)")]
        [Tooltip("A recording stops for good after this many minutes of play.")]
        [SerializeField, Min(0.1f)] private float maxRecordingMinutes = 60f;

        [Tooltip("A recording stops for good before its file passes this many megabytes.")]
        [SerializeField, Min(1)] private int maxRecordingSizeMb = 1536;

        [Tooltip("The most every recording kept on this machine may take together, in megabytes (on Android, Android Recordings Disk Budget Mb instead). To make room for a new recording, those whose game has closed are deleted, the oldest first.")]
        [SerializeField, Min(1)] private int recordingsDiskBudgetMb = 4096;

        [Header("Heavy analytics")]
        [Tooltip("With heavy analytics on, a frame that takes this many milliseconds or longer is counted as a hitch.")]
        [SerializeField, Min(1f)] private float hitchFrameTimeMs = 60f;

        /// <summary>Whether playtesting is switched on for this project.</summary>
        public bool PlaytestingEnabled
        {
            get => playtestingEnabled;
            set => playtestingEnabled = value;
        }

        /// <summary>The Protokite API this game reports to.</summary>
        public string ProtokiteApiUrl
        {
            get => protokiteApiUrl;
            set => protokiteApiUrl = value;
        }

        /// <summary>The playtest this build joins, as pasted from Protokite (empty: the game's newest); only the editor resolves it, so a value set in a player turns playtesting off.</summary>
        public string PlaytestId
        {
            get => playtestId;
            set => playtestId = value;
        }

        // A Flock ID is a ULID: 26 characters.
        private const int FlockIdLength = 26;

        /// <summary>Whether a Playtest ID chooses the playtest, rather than the Flock SDK's Game Version.</summary>
        internal bool ChoosesAPlaytest => !string.IsNullOrWhiteSpace(playtestId);

        /// <summary>The playtest's version ID resolved for the Playtest ID as it is now, or null when it chooses none or is not resolved for this value.</summary>
        internal string PlaytestVersionId
            => ChoosesAPlaytest && string.Equals(resolvedFromPlaytestId, playtestId, System.StringComparison.Ordinal)
               && ProtokitePlaytestIds.IsUsable(resolvedPlaytestVersionId, FlockIdLength)
                ? resolvedPlaytestVersionId
                : null;

        /// <summary>What the editor last kept, whatever Playtest ID it was for; for the editor to show and compare.</summary>
        internal string ResolvedPlaytestVersionId => resolvedPlaytestVersionId;
        internal string ResolvedFromPlaytestId => resolvedFromPlaytestId;
        internal string ResolvedWithFlockSettings => resolvedWithFlockSettings;

        /// <summary>Keeps what the editor resolved a Playtest ID to (an empty version ID: none), and a fingerprint of the Flock settings asked with.</summary>
        internal void KeepResolvedPlaytestVersion(string fromPlaytestId, string versionId, string withFlockSettings = "")
        {
            resolvedFromPlaytestId = fromPlaytestId ?? "";
            resolvedPlaytestVersionId = versionId ?? "";
            resolvedWithFlockSettings = withFlockSettings ?? "";
        }

        /// <summary>Whether the launch's session and recording start by themselves, once each; off, only the game's start calls start them.</summary>
        public bool StartSessionAndRecordingAutomatically
        {
            get => startSessionAndRecordingAutomatically;
            set => startSessionAndRecordingAutomatically = value;
        }

        /// <summary>Minutes from the count's start to the feedback form opening and, once it closes, the session ending for the launch; 0 never ends it.</summary>
        public float SessionLengthMinutes { get => sessionLengthMinutes; set => sessionLengthMinutes = value; }

        /// <summary>Whether Session Length Minutes starts counting once the playtest is loaded and the consent question answered; off, only <see cref="ProtokitePlaytest.StartSessionTimer"/> starts it.</summary>
        public bool StartSessionTimerAutomatically { get => startSessionTimerAutomatically; set => startSessionTimerAutomatically = value; }

        /// <summary>Whether the time left of Session Length Minutes shows over the game while it counts.</summary>
        public bool ShowSessionTimer { get => showSessionTimer; set => showSessionTimer = value; }

        /// <summary>Where the session timer sits on the screen.</summary>
        public ProtokitePlaytestSessionTimerPosition SessionTimerPosition { get => sessionTimerPosition; set => sessionTimerPosition = value; }

        /// <summary>How big the session timer's digits are drawn.</summary>
        public ProtokitePlaytestSessionTimerSize SessionTimerSize { get => sessionTimerSize; set => sessionTimerSize = value; }

        /// <summary>How solid the session timer is drawn, from 0.2 to 1.</summary>
        public float SessionTimerOpacity { get => sessionTimerOpacity; set => sessionTimerOpacity = Mathf.Clamp(value, 0.2f, 1f); }

        /// <summary>The key that hides the session timer and shows it again for the rest of the launch; <see cref="KeyCode.None"/> for none.</summary>
        public KeyCode SessionTimerHideKey { get => sessionTimerHideKey; set => sessionTimerHideKey = value; }

        /// <summary>The language the playtest's own panels start in at each launch; Arabic is drawn in English, with a warning, where Unity cannot join its letters.</summary>
        public ProtokitePlaytestTextLanguage TextLanguage { get => textLanguage; set => textLanguage = value; }

        /// <summary>Whether the player is asked what this playtest may collect before anything is. An answer already given counts either way.</summary>
        public bool AskThePlayerForPlaytestConsent
        {
            get => askThePlayerForPlaytestConsent;
            set => askThePlayerForPlaytestConsent = value;
        }

        /// <summary>Whether every launch puts the consent question, leaving the answer saved on the machine unread; nothing changes while <see cref="AskThePlayerForPlaytestConsent"/> is off.</summary>
        public bool AskForPlaytestConsentOnEveryLaunch { get => askForPlaytestConsentOnEveryLaunch; set => askForPlaytestConsentOnEveryLaunch = value; }

        /// <summary>The key that opens and closes the feedback form; <see cref="KeyCode.None"/> leaves opening it to the game.</summary>
        public KeyCode FeedbackFormKey { get => feedbackFormKey; set => feedbackFormKey = value; }

        /// <summary>Whether the game's time scale is 0 while the feedback form is open.</summary>
        public bool PauseTheGameWhileTheFormIsOpen { get => pauseTheGameWhileTheFormIsOpen; set => pauseTheGameWhileTheFormIsOpen = value; }

        /// <summary>The height a feedback form logo is drawn at when the settings say nothing else.</summary>
        public const float DefaultFeedbackFormLogoHeight = 40f;

        /// <summary>The game's own images drawn in a row above the feedback form's title; empty draws no row.</summary>
        public Texture2D[] FeedbackFormLogos { get => feedbackFormLogos; set => feedbackFormLogos = value ?? new Texture2D[0]; }

        /// <summary>How tall each feedback form logo is drawn, in points at a 1280x720 screen, from 16 to 96.</summary>
        public float FeedbackFormLogoHeight { get => Within(feedbackFormLogoHeight, 16f, 96f, DefaultFeedbackFormLogoHeight); set => feedbackFormLogoHeight = Mathf.Clamp(value, 16f, 96f); }

        /// <summary>The height the footer logo is drawn at when the settings say nothing else.</summary>
        public const float DefaultFeedbackFormFooterLogoHeight = 22f;

        /// <summary>The game's own image drawn at the feedback form's bottom left; null draws Powered by Qwacks there.</summary>
        public Texture2D FeedbackFormFooterLogo { get => feedbackFormFooterLogo; set => feedbackFormFooterLogo = value; }

        /// <summary>How tall the footer logo is drawn, in points at a 1280x720 screen, from 12 to 48.</summary>
        public float FeedbackFormFooterLogoHeight { get => Within(feedbackFormFooterLogoHeight, 12f, 48f, DefaultFeedbackFormFooterLogoHeight); set => feedbackFormFooterLogoHeight = Mathf.Clamp(value, 12f, 48f); }

        // The asset can hold a height edited past the inspector's range, or one that is not a number.
        private static float Within(float height, float least, float most, float otherwise) => float.IsNaN(height) ? otherwise : Mathf.Clamp(height, least, most);

        /// <summary>The widest the video is, in pixels.</summary>
        public int VideoWidth { get => videoWidth; set => videoWidth = value; }

        /// <summary>The tallest the video is, in pixels.</summary>
        public int VideoHeight { get => videoHeight; set => videoHeight = value; }

        /// <summary>Frames recorded each second of play.</summary>
        public int VideoFramesPerSecond { get => videoFramesPerSecond; set => videoFramesPerSecond = value; }

        /// <summary>The video's bitrate, in kilobits a second.</summary>
        public int VideoBitrateKbps { get => videoBitrateKbps; set => videoBitrateKbps = value; }

        /// <summary>Whether a PC whose graphics card has no video encoder records with Windows' software encoder, at a cost to the game's frame rate.</summary>
        public bool AllowSoftwareEncoder { get => allowSoftwareEncoder; set => allowSoftwareEncoder = value; }

        /// <summary>Whether Android players record video at all; off, the phone is never asked for its encoders.</summary>
        public bool RecordVideoOnAndroid { get => recordVideoOnAndroid; set => recordVideoOnAndroid = value; }

        /// <summary>The longer side of an Android player's video, in pixels, whichever way the phone is held.</summary>
        public int AndroidVideoLongSide { get => androidVideoLongSide; set => androidVideoLongSide = value; }

        /// <summary>Frames an Android player records each second of play.</summary>
        public int AndroidVideoFramesPerSecond { get => androidVideoFramesPerSecond; set => androidVideoFramesPerSecond = value; }

        /// <summary>An Android player's video bitrate, in kilobits a second.</summary>
        public int AndroidVideoBitrateKbps { get => androidVideoBitrateKbps; set => androidVideoBitrateKbps = value; }

        /// <summary>Whether a phone with no hardware video encoder records with Android's software encoder, at a cost to frame rate and battery.</summary>
        public bool AndroidAllowSoftwareEncoder { get => androidAllowSoftwareEncoder; set => androidAllowSoftwareEncoder = value; }

        /// <summary>Whether an Android player's recording takes half its frame rate while the phone is warm, and stops for the launch when it is too hot.</summary>
        public bool SlowDownTheRecordingWhenThePhoneIsHot { get => slowDownTheRecordingWhenThePhoneIsHot; set => slowDownTheRecordingWhenThePhoneIsHot = value; }

        /// <summary>The battery percentage below which an Android player's recording stops for the launch while the phone is not charging; 0 never stops it.</summary>
        public int StopTheRecordingBelowBatteryPercent { get => stopTheRecordingBelowBatteryPercent; set => stopTheRecordingBelowBatteryPercent = value; }

        /// <summary>The most every recording kept on a phone may take together, in megabytes; the phone's free space can make it less.</summary>
        public int AndroidRecordingsDiskBudgetMb { get => androidRecordingsDiskBudgetMb; set => androidRecordingsDiskBudgetMb = value; }

        /// <summary>Minutes of play after which a recording stops for good.</summary>
        public float MaxRecordingMinutes { get => maxRecordingMinutes; set => maxRecordingMinutes = value; }

        /// <summary>The most every recording kept on this machine may take together, in megabytes.</summary>
        public int RecordingsDiskBudgetMb { get => recordingsDiskBudgetMb; set => recordingsDiskBudgetMb = value; }

        /// <summary>Megabytes a recording's file stops before passing.</summary>
        public int MaxRecordingSizeMb { get => maxRecordingSizeMb; set => maxRecordingSizeMb = value; }

        /// <summary>With heavy analytics on, a frame that takes this many milliseconds or longer is counted as a hitch.</summary>
        public float HitchFrameTimeMs { get => hitchFrameTimeMs; set => hitchFrameTimeMs = value; }

        /// <summary>The project's settings, or null when the project has none (which reads as playtesting off).</summary>
        public static ProtokitePlaytestSettings Load() => Resources.Load<ProtokitePlaytestSettings>(ResourceName);
    }

    /// <summary>The languages the playtest's own panels are drawn in.</summary>
    public enum ProtokitePlaytestTextLanguage
    {
        English,
        Arabic
    }

    /// <summary>Where the session timer sits on the screen, a small margin in from its edges.</summary>
    public enum ProtokitePlaytestSessionTimerPosition
    {
        TopLeft,
        TopCenter,
        TopRight,
        BottomLeft,
        BottomCenter,
        BottomRight
    }

    /// <summary>How big the session timer's digits are drawn.</summary>
    public enum ProtokitePlaytestSessionTimerSize
    {
        Small,
        Medium,
        Large
    }

    /// <summary>Draws a key setting with a Detect Key button that sets it from the next key pressed, beside the list of every key.</summary>
    internal sealed class ProtokitePlaytestKeyFieldAttribute : PropertyAttribute
    {
    }

    /// <summary>Draws the Playtest ID with the version it resolved to and what Flock said about it.</summary>
    internal sealed class ProtokitePlaytestIdFieldAttribute : PropertyAttribute
    {
    }
}
