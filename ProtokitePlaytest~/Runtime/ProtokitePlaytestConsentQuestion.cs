using System;
using UnityEngine;

namespace Protokite.Playtest
{
    public static partial class ProtokitePlaytest
    {
        private static ProtokitePlaytestConsentChoice? _savedConsent;
        private static bool _askedToChangeConsent;
        private static ProtokitePlaytestPanel _consentPanel;
        private static bool _loggedNowhereToAskForConsent;
        private static bool _loggedHoldingBackEarlierRecordings;
        private static bool _warnedCursorHeldLocked;
        private static bool _loggedNowhereToAskUploadNetwork;
        private static PlaytestQuestion _questionOnScreen;

        /// <summary>The question the panel shows: consent, then on a phone the networks recordings may upload on.</summary>
        private enum PlaytestQuestion
        {
            None,
            Consent,
            UploadNetwork
        }

        /// <summary>Where the player's answer is kept, when a test sets it; the game's persistent data folder otherwise.</summary>
        internal static string ConsentFilePathForTesting;

        /// <summary>The answer in force: the player's saved answer, or with none NotAnswered in a build that asks and VideoAndPlayData in one that does not. Main thread only.</summary>
        public static ProtokitePlaytestConsentChoice PlaytestConsent => EffectiveConsent();

        /// <summary>What the player answered on this machine, or NotAnswered when they have not; unlike <see cref="PlaytestConsent"/>, never what a build that does not ask assumes. Main thread only.</summary>
        public static ProtokitePlaytestConsentChoice PlayersConsentAnswer => SavedConsent();

        /// <summary>One sentence saying what an answer lets the playtest collect.</summary>
        public static string Describe(ProtokitePlaytestConsentChoice choice) => ProtokitePlaytestConsent.Describe(choice);

        /// <summary>Whether the consent question, or the question about upload networks that follows it on a phone, is on screen now.</summary>
        public static bool IsConsentQuestionOpen => _consentPanel != null;

        /// <summary>The question as drawn, for tests; null while it is not on screen.</summary>
        internal static UnityEngine.UIElements.VisualElement ConsentQuestionForTesting => _consentPanel?.View;

        /// <summary>Saves the player's answer and applies it at once (NotAnswered forgets it, so they are asked again); false, collecting nothing, when it could not be saved. Main thread only.</summary>
        public static bool SetPlaytestConsent(ProtokitePlaytestConsentChoice choice)
        {
            ProtokitePlaytestConsentFile file = new ProtokitePlaytestConsentFile(ConsentFilePath);
            bool saved = file.Save(choice);
            _savedConsent = saved ? choice : ProtokitePlaytestConsentChoice.NotAnswered;
            if (choice == ProtokitePlaytestConsentChoice.NotAnswered)
            {
                ForgetUnsentAnswers();
                if (SavedUploadNetwork() != ProtokitePlaytestUploadNetworkChoice.NotAnswered)
                {
                    // What is already recorded still waits for the network its player chose.
                    ProtokitePlaytestUploadNetworkChoice theirs = _uploadNetworkOfEarlierLaunches;
                    SaveUploadNetwork(ProtokitePlaytestUploadNetworkChoice.NotAnswered);
                    _uploadNetworkOfEarlierLaunches = theirs;
                }
            }
            // Asked again, a player who lets the screen be recorded is asked again about upload networks too.
            _askedToChangeUploadNetwork = saved && _askedToChangeConsent && ProtokitePlaytestConsent.AllowsVideoRecording(choice);
            if (saved)
            {
                _askedToChangeConsent = false;
                Debug.Log(LogPrefix + ProtokitePlaytestConsent.Describe(choice) + " The answer is kept in " + file.Path + ".");
            }
            else
            {
                Debug.LogWarning(LogPrefix + $"The player's answer about what this playtest may collect could not be saved to {file.Path}, so any answer saved before is forgotten and they are asked again. Nothing is collected until an answer is saved.");
            }

            if (!ProtokitePlaytestConsent.AllowsVideoRecording(EffectiveConsent()))
                WithdrawThisLaunchsRecording();
            // Decided again in full, even for the same answer: the question closes, and a session, video or measuring starts or stops.
            _stateAtLastRefresh = null;
            Refresh();
            return saved;
        }

        /// <summary>Puts the consent question on screen again so the player can change their answer, which stays in force until they choose; true when it is on screen. Main thread only.</summary>
        public static bool AskForPlaytestConsent()
        {
            if (!PlaytestIsLoaded(Status))
            {
                Debug.Log(LogPrefix + "There is nothing to ask the player about: no playtest is loaded. " + Describe(Status));
                return false;
            }
            _askedToChangeConsent = true;
            _askedToChangeUploadNetwork = false;
            ForgetUnsentAnswers();
            UpdateConsentQuestion(Status);
            return IsConsentQuestionOpen;
        }

        private static string ConsentFilePath => ConsentFilePathForTesting ?? ProtokitePlaytestConsentFile.DefaultPath;

        // Read once a launch: every feature check asks for it, and a file read each frame would be wasteful.
        private static ProtokitePlaytestConsentChoice SavedConsent()
        {
            if (!_savedConsent.HasValue)
            {
                // Asked on every launch (a machine many players share), the answer the last player saved is not this player's.
                _savedConsent = AsksOnEveryLaunch(ProtokitePlaytestSettings.Load())
                    ? ProtokitePlaytestConsentChoice.NotAnswered
                    : new ProtokitePlaytestConsentFile(ConsentFilePath).Read();
            }
            return _savedConsent.Value;
        }

        // The settings are loaded only while nobody has answered, since the video and heavy analytics ask every frame.
        private static ProtokitePlaytestConsentChoice EffectiveConsent()
        {
            ProtokitePlaytestConsentChoice saved = SavedConsent();
            if (ProtokitePlaytestConsent.IsAnswered(saved))
                return saved;
            return AsksThePlayer(ProtokitePlaytestSettings.Load())
                ? ProtokitePlaytestConsentChoice.NotAnswered
                : ProtokitePlaytestConsentChoice.VideoAndPlayData;
        }

        private static bool AsksThePlayer(ProtokitePlaytestSettings settings) => settings == null || settings.AskThePlayerForPlaytestConsent;

        // Only in a build that asks at all: with the question off, an answer already given still counts.
        private static bool AsksOnEveryLaunch(ProtokitePlaytestSettings settings)
            => settings != null && settings.AskThePlayerForPlaytestConsent && settings.AskForPlaytestConsentOnEveryLaunch;

        // The playtest's config is this build's and the playtest still collects: the question has something to be about.
        private static bool PlaytestIsLoaded(ProtokitePlaytestStatus status)
            => status == ProtokitePlaytestStatus.Ready || status == ProtokitePlaytestStatus.WaitingForPlayerConsent
               || status == ProtokitePlaytestStatus.PlayerRefusedPlaytest;

        // Nothing of an earlier launch goes while this launch's question waits for its first answer, or while the answer is nothing, or
        // while the question about upload networks may still be put: its answer says on which networks they go.
        private static bool HoldingBackEarlierRecordings()
        {
            ProtokitePlaytestConsentChoice consent = EffectiveConsent();
            if (consent == ProtokitePlaytestConsentChoice.Nothing)
            {
                if (!_loggedHoldingBackEarlierRecordings)
                {
                    _loggedHoldingBackEarlierRecordings = true;
                    Debug.Log(LogPrefix + "Nothing an earlier launch recorded is being sent: the player has asked this playtest to collect nothing. What is waiting stays on disk, and goes only if they change that answer.");
                }
                return true;
            }
            if (ProtokitePlaytestConsent.IsAnswered(consent))
                return UploadNetworkAnswerMayStillCome();
            // Nobody has answered in a build that asks. Held while the question is on screen, and while the config that decides
            // whether it is put is still on its way: uploads are ready within frames, the config a moment later. A build with
            // playtesting off, or a playtest that cannot load, never puts it, and stranding their recordings is what uploading prevents.
            ProtokitePlaytestStatus status = Status;
            return status == ProtokitePlaytestStatus.FetchingPlaytestConfig || status == ProtokitePlaytestStatus.WaitingForPlayerConsent;
        }

        /// <summary>
        /// Opens the panel when the playtest waits for an answer or the game asked to change one, with the question that is due, and closes it
        /// otherwise. On a phone, an answer that lets the screen be recorded is followed by the question about upload networks on the same panel.
        /// </summary>
        private static void UpdateConsentQuestion(ProtokitePlaytestStatus status)
        {
            PlaytestQuestion wanted = QuestionWanted(status);
            if (wanted == PlaytestQuestion.None)
            {
                _askedToChangeConsent = false;
                _askedToChangeUploadNetwork = false;
                CloseConsentQuestion();
                return;
            }
            if (_consentPanel != null && _questionOnScreen == wanted)
                return;
            if (_consentPanel == null)
            {
                // One panel at a time: the question opens once the feedback form closes, so neither puts back a cursor the other freed.
                // And never over the session-ended screen.
                if (_formPanel != null || _sessionEndedForTheLaunch)
                    return;
                if (!ProtokitePlaytestPanel.CanBeDrawn)
                {
                    WarnNowhereToAsk(wanted);
                    return;
                }
                _consentPanel = ProtokitePlaytestPanel.Open("Protokite Playtest Consent");
            }

            ProtokitePlaytestPanel panel = _consentPanel;
            _questionOnScreen = wanted;
            ProtokitePlaytestSettings settings = ProtokitePlaytestSettings.Load();
            // Text Language always: the player's switch on the form changes the form alone.
            ProtokitePlaytestTextLanguage language = LanguageToDraw(TextLanguageOf(settings), panel.DrawsJoinedArabic);
            if (wanted == PlaytestQuestion.Consent)
            {
                panel.Show(ProtokitePlaytestConsentQuestionView.Build(panel, choice => SetPlaytestConsent(choice), WarnThatTheGameHoldsTheCursorLocked,
                    AsksOnEveryLaunch(settings), language));
                Debug.Log(LogPrefix + "The playtest's consent question is on screen; nothing is collected until the player answers it.");
            }
            else
            {
                int megabytesAMinute = ProtokitePlaytestUploadNetwork.MegabytesAMinute(ProtokitePlaytestVideoSettings.From(settings).BitrateKbps);
                panel.Show(ProtokitePlaytestUploadNetworkQuestionView.Build(choice => SetPlaytestUploadNetwork(choice), megabytesAMinute,
                    () => panel.TheGameKeepsTheCursorLocked, WarnThatTheGameHoldsTheCursorLocked, language, AsksOnEveryLaunch(settings)));
                Debug.Log(LogPrefix + "The playtest asks the player which networks recordings may upload on; the screen is recorded meanwhile, and the Protokite session starts once they answer.");
            }
        }

        private static PlaytestQuestion QuestionWanted(ProtokitePlaytestStatus status)
        {
            if (status == ProtokitePlaytestStatus.WaitingForPlayerConsent || (_askedToChangeConsent && PlaytestIsLoaded(status)))
                return PlaytestQuestion.Consent;
            if (status == ProtokitePlaytestStatus.Ready
                && (UploadNetworkAnswerIsDue() || (_askedToChangeUploadNetwork && UploadNetworkQuestionFitsThisLaunch(ProtokitePlaytestSettings.Load()))))
                return PlaytestQuestion.UploadNetwork;
            return PlaytestQuestion.None;
        }

        private static void WarnNowhereToAsk(PlaytestQuestion question)
        {
            if (question == PlaytestQuestion.Consent && !_loggedNowhereToAskForConsent)
            {
                _loggedNowhereToAskForConsent = true;
                Debug.LogWarning(LogPrefix + "This build's playtest is loaded, but the consent question cannot be drawn here (batch mode, no graphics, or not playing). Nothing is collected until it is answered. Answer it with ProtokitePlaytest.SetPlaytestConsent, or turn off Ask The Player For Playtest Consent in Protokite > Playtest > Settings.");
            }
            else if (question == PlaytestQuestion.UploadNetwork && !_loggedNowhereToAskUploadNetwork)
            {
                _loggedNowhereToAskUploadNetwork = true;
                Debug.LogWarning(LogPrefix + "This build's playtest records the phone's screen, but the question about which networks recordings may upload on cannot be drawn here (batch mode, no graphics, or not playing). The Protokite session waits for the answer: answer it with ProtokitePlaytest.SetPlaytestUploadNetwork, or turn off Ask The Player For Playtest Consent in Protokite > Playtest > Settings.");
            }
        }

        /// <summary>Once a frame: while the question is open, the cursor stays free so the player can answer.</summary>
        internal static void KeepConsentQuestionAnswerable() => _consentPanel?.KeepCursorFree();

        // A game that locks the cursor again every frame puts every click at the screen's centre: never taken as an answer.
        private static void WarnThatTheGameHoldsTheCursorLocked()
        {
            if (_warnedCursorHeldLocked)
                return;
            _warnedCursorHeldLocked = true;
            Debug.LogWarning(LogPrefix + "A click on one of the playtest's questions was not taken as an answer: the game keeps locking the cursor, so each click lands at the screen's centre rather than where the player aimed. The question frees the cursor each frame while it is open; a game that locks it again every frame must stop while ProtokitePlaytest.IsConsentQuestionOpen is true.");
        }

        private static void CloseConsentQuestion()
        {
            _consentPanel?.Close();
            _consentPanel = null;
            _questionOnScreen = PlaytestQuestion.None;
        }

        /// <summary>
        /// The player took the screen back: this launch's recordings of the open session are never uploaded or kept. The saved session goes at
        /// once, so no later launch sends them; a finished file is deleted now, one still being written once it is. A file already being sent is
        /// let finish, but is not sent a second time.
        /// </summary>
        private static void WithdrawThisLaunchsRecording()
        {
            LetGoOfTheHeldRecordings(true);
            DeleteTheOpenSessionsOtherRecordings();
            if (_recordingRun == null || TheRecordingsSessionHasEnded())
                return;
            if (!_recordingRun.ForgetSession(out string error))
                Debug.LogWarning(LogPrefix + $"The session saved beside this launch's recording could not be removed ({error}); the recording is deleted instead of uploaded all the same.");
            if (_videoRecording != null)
            {
                // Deleted when its file is written, where an upload would have begun.
                if (_videoRecording.IsCapturing)
                    _videoRecording.StopCapturing(ProtokitePlaytestVideoStopReason.PlayerTookTheScreenBack);
                return;
            }
            if (!ThisLaunchsUploadIsUnderWayOrDone())
                DeleteWithdrawnRecording();
        }

        // Recorded earlier in the session still open, and waiting for a later try to send them.
        private static void DeleteTheOpenSessionsOtherRecordings()
        {
            if (_sessionEnding || _sessionState != ProtokitePlaytestSessionState.Started)
                return;
            foreach (string folder in _thisLaunchsRecordingsLetGo)
            {
                if (ProtokitePlaytestRecordingRun.ReadSession(folder, out _)?.PlaytestSessionId != _playtestSessionId)
                    continue;
                // The one being sent now is deleted by the pass that sends it.
                if (_earlierRecordingBeingSent != null && string.Equals(_earlierRecordingBeingSent.FolderPath, folder, StringComparison.OrdinalIgnoreCase))
                {
                    _earlierRecordingBeingSent.ForgetSession(out _);
                    continue;
                }
                using (ProtokitePlaytestRecordingRun run = ProtokitePlaytestRecordingRun.ClaimEnded(folder, ProtokitePlaytestRecordingKind.Playtest))
                    run?.DeleteEverything();
            }
        }

        // The game ended that session, so its player agreed to the recording and the next answer may be another player's: it is kept for a later launch to send.
        private static bool TheRecordingsSessionHasEnded()
            => _recordingSessionId != null && (_sessionEnding || _sessionState != ProtokitePlaytestSessionState.Started
               || !string.Equals(_recordingSessionId, _playtestSessionId, StringComparison.Ordinal));

        private static void DeleteWithdrawnRecording()
        {
            bool deleted = _recordingRun.DeleteEverything();
            // Let go either way: its session is gone, so a later launch deletes what is left rather than upload it.
            ForgetThisLaunchsRecordingRun();
            if (deleted)
                Debug.Log(LogPrefix + "The player asked for the screen not to be recorded, so what this launch recorded was deleted instead of uploaded.");
            else
                Debug.LogWarning(LogPrefix + "The player asked for the screen not to be recorded, and what this launch recorded could not all be deleted now; it is not uploaded, and a later launch deletes the rest.");
        }

        private static void ResetConsentForNewLaunch()
        {
            CloseConsentQuestion();
            _savedConsent = null;
            _askedToChangeConsent = false;
            _loggedNowhereToAskForConsent = false;
            _loggedNowhereToAskUploadNetwork = false;
            _loggedHoldingBackEarlierRecordings = false;
            _warnedCursorHeldLocked = false;
        }
    }
}
