using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;
using static System.FormattableString;

namespace Protokite.Playtest
{
    public static partial class ProtokitePlaytest
    {
        /// <summary>Frame blocks a recording's frames wait in between arriving from the graphics card and being encoded.</summary>
        private const int VideoFrameBlocks = ProtokitePlaytestVideoRecording.MostFramesWaitingToEncode + ProtokitePlaytestScreenFrameSource.MostFramesOnTheirWay;

        private const double BytesPerMegabyte = 1024.0 * 1024.0;

        private static ProtokitePlaytestVideoRecording _videoRecording;
        // A recording the game asked for, whether the setting's one start a launch has been tried, and whether any start has been.
        private static bool _recordingAskedFor;
        private static bool _automaticRecordingTried;
        private static bool _playtestRecordingTried;
        // The Protokite session the recording goes to, fixed when it is first given one: a later session never takes it.
        private static string _recordingSessionId;
        private static string _recordingSessionApiUrl;
        private static Dictionary<string, string> _recordingSessionHeaders;
        private static Flock.Http.RetryPolicy _recordingSessionRetryPolicy;
        // Finished recordings that had no session when the next one started: held, and all given the next session started (owner, 2026-11-19).
        private static readonly List<ProtokitePlaytestRecordingRun> _recordingsWaitingForASession = new List<ProtokitePlaytestRecordingRun>();
        // This launch's own recordings handed to the earlier recordings' pass, and the session they were given, which an end waits for.
        private static readonly HashSet<string> _thisLaunchsRecordingsLetGo = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static bool _lookAgainForThisLaunchsRecordings;
        private static string _recordingsGivenSessionId;
        // Why this launch's recording did not start, and whether that is the build's nature (no encoder, nothing drawn) rather than a fault.
        private static string _videoNotStartedBecause;
        private static bool _videoNotStartedIsExpected;

        // This launch's run folder, held for the launch's whole life so no other launch touches its recording.
        private static ProtokitePlaytestRecordingRun _recordingRun;
        private static Task _earlierRecordings;
        private static TimeSpan _stopWaitingForEarlierRecordingsAt;
        // Read at launch: a platform whose video a studio turned off is never asked for its encoders.
        private static bool _videoTurnedOffOnThisPlatform;

        /// <summary>Runs on the finishing thread with each earlier launch's run held, just before it is finished; tests hold it there.</summary>
        internal static Action<string> BeforeFinishingEachEarlierRecordingForTesting;

        /// <summary>How long a recording waits for the earlier launches' recordings to be gone through, when a test sets it; 10 seconds otherwise.</summary>
        internal static TimeSpan? LongestWaitForEarlierRecordingsForTesting;

        /// <summary>Stands in for the screen, so tests record frames of their own without a window.</summary>
        internal static Func<ProtokitePlaytestVideoSettings, ProtokitePlaytestPixelFormat, IProtokitePlaytestFrameSource> VideoFrameSourceForTesting;

        /// <summary>Stands in for the encoder the platform has.</summary>
        internal static Func<IProtokitePlaytestVideoEncoder> VideoEncoderForTesting;

        /// <summary>Stands in for the file a recording is written to, so a test can give it another kind.</summary>
        internal static Func<IProtokitePlaytestRecordingFile> RecordingFileForTesting;

        /// <summary>Where recordings go instead of the game's own folder.</summary>
        internal static string RecordingsFolderForTesting;

        /// <summary>What became of this launch's recording once its file is written, or null until then.</summary>
        internal static ProtokitePlaytestVideoRecordingSummary FinishedVideo { get; private set; }

        /// <summary>Whether this launch's playtest recording is running, from its start (its encoder starting first, up to a couple of seconds) until it stops; a test video does not count. Main thread only.</summary>
        public static bool IsRecordingVideo => _videoRecording != null && _videoRecording.IsCapturing;

        /// <summary>The recording while it runs, for tests.</summary>
        internal static ProtokitePlaytestVideoRecording VideoRecordingForTesting => _videoRecording;

        /// <summary>This launch's run folder, for tests; null when no recording started this launch.</summary>
        internal static ProtokitePlaytestRecordingRun RecordingRunForTesting => _recordingRun;

        /// <summary>The folder a launch's recordings are kept in.</summary>
        internal static string RecordingsFolder => RecordingsFolderForTesting ?? Path.Combine(Application.persistentDataPath, "ProtokitePlaytest", "Recordings");

        /// <summary>Finishes, keeps or deletes what earlier launches recorded, on a thread of its own: an hour's cut-off file takes a second or more.</summary>
        internal static void StartFinishingEarlierRecordings()
        {
#if !(UNITY_WEBGL && !UNITY_EDITOR)
            // Read here: the folder asks Unity for its data path, which only the main thread may.
            string folder = RecordingsFolder;
            // Asked of the platform now, beside the earlier recordings, so the recording does not wait for it; a build with playtesting
            // off, or video turned off for the platform, never asks.
            ProtokitePlaytestSettings settings = ProtokitePlaytestSettings.Load();
            _videoTurnedOffOnThisPlatform = !ProtokitePlaytestVideoSettings.From(settings).RecordVideo;
            if (settings != null && settings.PlaytestingEnabled && !_videoTurnedOffOnThisPlatform)
                ProtokitePlaytestVideoEncoders.StartLookingForEncoders();
            Action<string> beforeEachRun = BeforeFinishingEachEarlierRecordingForTesting;
            _stopWaitingForEarlierRecordingsAt = RealTime.Elapsed + (LongestWaitForEarlierRecordingsForTesting ?? TimeSpan.FromSeconds(10));
            _earlierRecordings = Task.Run(() => FinishEarlierRecordings(folder, beforeEachRun));
#endif
        }

        // Making room counts a run the pass has not finished at its whole reservation, so a recording waits for the pass, a while at most.
        private static bool EarlierRecordingsGoneThrough()
            => _earlierRecordings == null || _earlierRecordings.IsCompleted || RealTime.Elapsed >= _stopWaitingForEarlierRecordingsAt;

        // A recording starts once asking for its encoder takes no wait, so the main thread never waits for the platform; a stand-in
        // encoder needs no answer, and a platform whose video is turned off is not asked (its recording says why it records nothing).
        private static bool EncoderAnswerReady()
            => VideoEncoderForTesting != null || _videoTurnedOffOnThisPlatform || ProtokitePlaytestVideoEncoders.FinishedLookingForEncoders();

        /// <summary>Waits up to the timeout for the earlier launches' recordings to be gone through; true once they are, or when none were started.</summary>
        internal static bool WaitForEarlierRecordingsForTesting(TimeSpan timeout) => _earlierRecordings == null || _earlierRecordings.Wait(timeout);

        private static void FinishEarlierRecordings(string folder, Action<string> beforeEachRun)
        {
            try
            {
                ProtokitePlaytestEarlierRecordings found = ProtokitePlaytestRecordingsFolder.FinishEndedRuns(folder, beforeEachRun);
                foreach (string left in found.LeftForTheNextLaunch)
                    Debug.LogWarning(LogPrefix + "A recording an earlier launch left is kept as it is, for the next launch to try again: " + left);
                string said = DescribeEarlierRecordings(found);
                if (said != null)
                    Debug.Log(LogPrefix + said);
            }
            catch (Exception ex)
            {
                Debug.LogWarning(LogPrefix + $"The recordings earlier launches left in {folder} could not all be gone through; the next launch tries again. {ex.Message}");
            }
        }

        internal static string DescribeEarlierRecordings(ProtokitePlaytestEarlierRecordings found)
        {
            List<string> parts = new List<string>();
            if (found.CutOffVideosFinished > 0)
                parts.Add($"cut off when their game ended and now finished: {found.CutOffVideosFinished}, keeping {found.FramesKeptInFinishedVideos} whole frames");
            if (found.RecordingsWaitingToUpload > 0)
                parts.Add($"kept to be uploaded to their Protokite session: {found.RecordingsWaitingToUpload}");
            if (found.RecordingsDeletedWithNoSession > 0)
                parts.Add($"deleted because no Protokite session started for them: {found.RecordingsDeletedWithNoSession}");
            if (found.TestVideosKept > 0)
                parts.Add($"test videos kept: {found.TestVideosKept}");
            if (found.EmptyRunsRemoved > 0)
                parts.Add($"folders holding no video removed: {found.EmptyRunsRemoved}");
            return parts.Count == 0 ? null : "Recordings earlier launches left, " + string.Join("; ", parts) + ".";
        }

        /// <summary>
        /// Starts recording the screen for the playtest, for a game that turned off Start Session And Recording Automatically or stopped
        /// the last recording. It goes to the session open while it records, or the next one started (every recording made while no
        /// session is open does). The last recording must be written and uploaded first; one kept after a failed upload or waiting for
        /// Wi-Fi stays on disk for a later launch. True when
        /// it started or starts within a few frames (a failure then is logged); false, saying why in the log, when the playtest, its
        /// config or the player's answer does not allow video, one is recording or about to start, a session is ending, the last one
        /// is still being written or uploaded, or the disk has no room. Main thread only.
        /// </summary>
        public static bool StartVideoRecording()
        {
            string whyNot = WhyARecordingCannotStart(out bool expected);
            if (whyNot == null)
            {
                // Earlier launches' recordings, the platform's encoders and a test video are waited for, a few frames at most.
                if (!EarlierRecordingsGoneThrough() || !EncoderAnswerReady() || _testVideo != null)
                {
                    _recordingAskedFor = true;
                    Debug.Log(LogPrefix + "The playtest recording starts in a moment, once " +
                              (_testVideo != null ? "the test video gives way." : "the recordings earlier launches left are gone through."));
                    return true;
                }
                if (StartThePlaytestRecording(true, out whyNot, out expected))
                    return true;
            }
            string line = LogPrefix + "No playtest recording was started: " + whyNot;
            if (expected)
                Debug.Log(line);
            else
                Debug.LogWarning(line);
            return false;
        }

        // Why StartVideoRecording cannot start one now, or null; expected when it is the player's or the playtest's choice, not a mistake.
        private static string WhyARecordingCannotStart(out bool expected)
        {
            expected = false;
            if (_sessionEnding)
                return $"session {_playtestSessionId} is ending; record again once EndPlaytestSession has said how the end went.";
            if (_videoRecording != null)
                return _videoRecording.IsCapturing ? "one is recording." : "the last recording's file is still being written; it takes a moment.";
            if (_recordingAskedFor)
                return "one is already about to start.";
            if (!VideoIsOnInTheLoadedConfig())
            {
                expected = ConfigIsLoaded() && !_playtestNoLongerCollecting;
                if (!expected)
                    return "the playtest is not ready. " + Describe(Status);
                return _config.IsFeatureEnabled(ProtokitePlaytestFeatures.VideoRecording)
                    ? "the player's answer does not allow the screen to be recorded."
                    : "this playtest does not turn video recording on in Protokite.";
            }
            if (TheLastRecordingIsUploading())
                return "the last recording is still uploading; record again once RecordingUploadChanged says it is Uploaded or Kept.";
            return null;
        }

        /// <summary>Stops the playtest's recording, for a game that ends play on its own schedule; its file is uploaded like any finished recording, and StartVideoRecording records again. False when none is capturing. Main thread only.</summary>
        public static bool StopVideoRecording()
        {
            if (!IsRecordingVideo)
                return false;
            _videoRecording.StopCapturing(ProtokitePlaytestVideoStopReason.StoppedByGame);
            return true;
        }

        /// <summary>
        /// Once a frame, at its end, with the frame's time. Starts the launch's one recording when the playtest config turns video
        /// on, even before sign-in, once earlier launches' recordings are gone through, and captures the frame when the schedule wants it.
        /// </summary>
        internal static void UpdateVideo(double frameSeconds)
        {
            KeepRecordingsWithinThePhonesLimits(frameSeconds);
            // The launch's recording belongs to the playtest: a test video gives way on the frame the playtest's could start, and the
            // playtest's starts once the test video's file is written.
            bool playtestRecordingDue = PlaytestRecordingWanted() && EarlierRecordingsGoneThrough() && EncoderAnswerReady();
            if (playtestRecordingDue)
                MakeTheTestVideoGiveWay();
            UpdateTestVideo(frameSeconds);

            if (_videoRecording == null)
            {
                if (playtestRecordingDue && _testVideo == null)
                    StartThePlaytestRecording(false, out _, out _);
                return;
            }

            if (_videoRecording.IsCapturing && VideoTurnedOffForGood())
                _videoRecording.StopCapturing(ProtokitePlaytestVideoStopReason.PlaytestStopped);
            ProtokitePlaytestVideoStopReason? stop = _videoRecording.AddFrame(frameSeconds);
            if (stop.HasValue)
                _videoRecording.StopCapturing(stop.Value);
            if (_videoRecording.HasFinishedWriting)
                ReportFinishedVideo();
        }

        /// <summary>The game left for the background or came back: the frame that carries the time away is neither recorded nor measured.</summary>
        internal static void HandleGameLeftOrCameBack()
        {
            CountTheTimeAsleep();
            _videoRecording?.LeaveOutNextFrame();
            _testVideo?.LeaveOutNextFrame();
            _performanceTimeline?.LeaveOutNextFrame();
        }

        /// <summary>The game went to the background: what each recording holds is written out, so a game Android ends while away keeps it.</summary>
        internal static void HandleGameWentToTheBackground()
        {
            _leftAt = (DateTime.UtcNow, RealTime.Elapsed);
            _videoRecording?.WriteOutEverythingHeld();
            _testVideo?.WriteOutEverythingHeld();
        }

        // A config being fetched again (after a Flock restart) is no reason to end the launch's only recording; a loaded config
        // with video off, or a playtest that closed, is.
        private static bool VideoTurnedOffForGood()
            => _playtestNoLongerCollecting || (ConfigIsLoaded() && !_config.IsFeatureEnabled(ProtokitePlaytestFeatures.VideoRecording));

        private static bool VideoIsOnInTheLoadedConfig() => FeatureIsOnInTheLoadedConfig(ProtokitePlaytestFeatures.VideoRecording);

        // Asked every frame, so read off the fetched config rather than through Status, which loads the settings asset. The player's
        // answer is the one place video and heavy analytics learn what they may do.
        private static bool FeatureIsOnInTheLoadedConfig(string feature)
            => !_playtestNoLongerCollecting && ConfigIsLoaded() && _config.IsFeatureEnabled(feature)
               && ProtokitePlaytestConsent.AllowsFeature(EffectiveConsent(), feature);

        private static bool ConfigIsLoaded() => _config != null && ConfigStateForRunningFlock() == ProtokitePlaytestConfigState.Loaded;

        // One recording at a time, wanted by the setting (once a launch) or the game, never while the game is ending its session.
        private static bool PlaytestRecordingWanted()
            => _videoRecording == null && !_sessionEnding && VideoIsOnInTheLoadedConfig()
               && (_recordingAskedFor || (!_automaticRecordingTried && StartsAutomatically()));

        // Starts the playtest's recording; false, with why, logged here unless the caller logs it.
        private static bool StartThePlaytestRecording(bool callerLogs, out string whyNot, out bool expected)
        {
            bool askedForByTheGame = _recordingAskedFor;
            // One attempt for each start wanted, whatever becomes of it.
            _recordingAskedFor = false;
            _automaticRecordingTried = true;
            _playtestRecordingTried = true;
            // A start the game asked for frames ago: what was true then (the last recording settled) may not be now.
            if (!callerLogs)
            {
                whyNot = WhyARecordingCannotStart(out expected);
                if (whyNot != null)
                {
                    Debug.LogWarning(LogPrefix + "No playtest recording was started: " + whyNot);
                    return false;
                }
            }
            LetGoOfTheLastRecording();
            ProtokitePlaytestVideoSettings settings = ProtokitePlaytestVideoSettings.From(ProtokitePlaytestSettings.Load());
            long sizeLimit = settings.MaxBytes;
            if (!TryStartRecording(ProtokitePlaytestRecordingKind.Playtest, settings, out ProtokitePlaytestVideoRecording recording, out ProtokitePlaytestRecordingRun run,
                    out string contentType, out string roomLimitedBy, out RecordingNotStarted notStarted, out whyNot))
            {
                // Recordings kept waiting for Wi-Fi are the player's own choice, so a launch with no room left for another is not a fault either.
                expected = notStarted == RecordingNotStarted.NoEncoder || notStarted == RecordingNotStarted.TurnedOff
                           || notStarted == RecordingNotStarted.NoRoomWhileUploadsWait
                           || (notStarted == RecordingNotStarted.NoCapture && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null);
                _videoNotStartedBecause = whyNot;
                _videoNotStartedIsExpected = expected;
                // The encoder has said why it is missing, once.
                if (callerLogs || (notStarted == RecordingNotStarted.NoEncoder && !askedForByTheGame))
                    return false;
                string line = LogPrefix + (askedForByTheGame
                    ? "No playtest recording was started: " + whyNot
                    : "This launch records no playtest video: " + whyNot + " Everything else in the playtest still runs.");
                // No capture is expected in a build that draws nothing, and nothing in one a studio turned off; loud where a studio's players should have been recorded.
                if (expected)
                    Debug.Log(line);
                else
                    Debug.LogWarning(line);
                return false;
            }

            whyNot = null;
            expected = false;
            _videoRecording = recording;
            _recordingRun = run;
            // Uploaded as the kind of file it is written as, so a platform writing another kind sends its own.
            _recordingContentType = contentType;
            SaveSessionBesideRecording();
            AskThePhoneAtTheNextFrame();
            string cutShort = roomLimitedBy != null
                ? Invariant($" (Max Recording Size Mb is {sizeLimit / BytesPerMegabyte:0.#} MB, but {roomLimitedBy} leaves only this much)")
                : "";
            Debug.Log(LogPrefix + $"Recording video for the playtest to {_videoRecording.PartPath}, at {_videoRecording.Width}x{_videoRecording.Height} and " +
                Invariant($"{settings.FramesPerSecond} frames a second, as H.264. It stops for good after {settings.MaxSeconds / 60.0:0.#} minutes of play, ") +
                Invariant($"before the file passes {settings.MaxBytes / BytesPerMegabyte:0.#} MB{cutShort}, or when the game stops it."));
            return true;
        }

        /// <summary>What stopped a recording from starting.</summary>
        private enum RecordingNotStarted
        {
            TurnedOff,
            NoEncoder,
            NoSizeTheEncoderTakes,
            NoCapture,
            NoRunOrRoom,
            NoRoomWhileUploadsWait,
            CouldNotStart
        }

        /// <summary>Sets up a recording of this kind, its run and room included; false, with why and at which step, leaving nothing behind.</summary>
        private static bool TryStartRecording(ProtokitePlaytestRecordingKind kind, ProtokitePlaytestVideoSettings settings, out ProtokitePlaytestVideoRecording recording,
            out ProtokitePlaytestRecordingRun run, out string contentType, out string roomLimitedBy, out RecordingNotStarted notStarted, out string whyNot)
        {
            recording = null;
            run = null;
            contentType = null;
            roomLimitedBy = null;
            notStarted = RecordingNotStarted.TurnedOff;
            whyNot = null;
            // A studio's off switch, for the playtest's recording and a test video alike: off at launch holds for the launch (the phone
            // was never asked, and asking now would make this frame wait for it), and off now is off.
            if (!settings.RecordVideo || _videoTurnedOffOnThisPlatform)
            {
                whyNot = ProtokitePlaytestVideoEncoders.VideoTurnedOffOnAndroid;
                return false;
            }
            notStarted = RecordingNotStarted.NoEncoder;
            // Read here, on the main thread: the encoder tries the game's graphics card maker's encoder first.
            settings.GraphicsCardVendorId = SystemInfo.graphicsDeviceVendorID;
            IProtokitePlaytestVideoEncoder encoder = VideoEncoderForTesting != null ? VideoEncoderForTesting() : ProtokitePlaytestVideoEncoders.Create(settings.AllowSoftwareEncoder, out whyNot);
            if (encoder == null)
            {
                whyNot = whyNot ?? "this build has no video encoder.";
                return false;
            }

            // Fitted before the capture is made at that size: a phone's encoder may not take what the settings make of this screen.
            if (!ProtokitePlaytestVideoEncoders.FitTheEncoder(encoder, settings, Screen.width, Screen.height, out string fitted, out whyNot))
            {
                encoder.Dispose();
                notStarted = RecordingNotStarted.NoSizeTheEncoderTakes;
                return false;
            }
            if (fitted != null)
                Debug.Log(LogPrefix + fitted);

            IProtokitePlaytestFrameSource source = VideoFrameSourceForTesting != null
                ? VideoFrameSourceForTesting(settings, encoder.InputPixelFormat)
                : ProtokitePlaytestScreenFrameSource.Create(settings, encoder.InputPixelFormat, VideoFrameBlocks, out whyNot);
            if (source == null)
            {
                encoder.Dispose();
                notStarted = RecordingNotStarted.NoCapture;
                whyNot = whyNot ?? "no frames can be captured.";
                return false;
            }

            IProtokitePlaytestRecordingFile file = RecordingFileForTesting != null ? RecordingFileForTesting() : ProtokitePlaytestRecordingFiles.Create();
            if (!StartRecordingRun(kind, settings, file, out run, out roomLimitedBy, out bool roomKeptForWaitingUploads, out whyNot))
            {
                file.Dispose();
                source.Dispose();
                encoder.Dispose();
                notStarted = roomKeptForWaitingUploads ? RecordingNotStarted.NoRoomWhileUploadsWait : RecordingNotStarted.NoRunOrRoom;
                return false;
            }

            recording = ProtokitePlaytestVideoRecording.Start(source, encoder, file, settings, run.VideoPath(file.FileExtension), out whyNot);
            if (recording == null)
            {
                run.DeleteEverything();
                run = null;
                source.Dispose();
                encoder.Dispose();
                notStarted = RecordingNotStarted.CouldNotStart;
                return false;
            }
            contentType = file.ContentType;
            return true;
        }

        /// <summary>The room a recording of this kind reserves when it starts.</summary>
        // A test video's first frame alone can pass what a second at the bitrate comes to, so it reserves at least what any recording starts with.
        private static long RoomToReserve(ProtokitePlaytestRecordingKind kind, ProtokitePlaytestVideoSettings settings, IProtokitePlaytestRecordingFile file)
        {
            long wanted = settings.BytesToMakeRoomFor(file.BytesAddedToEachFrame);
            return kind == ProtokitePlaytestRecordingKind.TestVideo
                ? Math.Min(settings.MaxBytes, Math.Max(wanted, ProtokitePlaytestRecordingsFolder.SmallestRoomForARecording))
                : wanted;
        }

        /// <summary>Makes a run of this kind and room for it in the budget, and cuts the size limit to the room left; false, with why, under a megabyte.</summary>
        private static bool StartRecordingRun(ProtokitePlaytestRecordingKind kind, ProtokitePlaytestVideoSettings settings, IProtokitePlaytestRecordingFile file,
            out ProtokitePlaytestRecordingRun startedRun, out string roomLimitedBy, out bool roomKeptForWaitingUploads, out string error)
        {
            startedRun = null;
            roomLimitedBy = null;
            roomKeptForWaitingUploads = false;
            string folder = RecordingsFolder;
            bool testVideo = kind == ProtokitePlaytestRecordingKind.TestVideo;
            long wanted = RoomToReserve(kind, settings, file);
            // The run and its reservation come first, so a game starting at the same moment counts this one before making room of its own.
            ProtokitePlaytestRecordingRun run = ProtokitePlaytestRecordingRun.Start(folder, kind, wanted, out error);
            if (run == null)
                return false;

            // A phone's recordings never take its free space below where Android warns that storage is running out.
            long? freeBytesRecordingsMayTake = null;
            string phoneSpace = null;
            if (settings.ForAndroid)
            {
                (long FreeBytes, long TotalBytes)? space = ProtokitePlaytestPhoneConditions.ReadDiskSpace(folder, out string whyNotRead);
                if (space.HasValue)
                {
                    long line = ProtokitePlaytestPhoneConditions.LowStorageLine(space.Value.TotalBytes);
                    freeBytesRecordingsMayTake = space.Value.FreeBytes - line;
                    phoneSpace = Invariant($"the phone has {space.Value.FreeBytes / BytesPerMegabyte:0.#} MB free, and recordings leave {line / BytesPerMegabyte:0.#} MB of it, ") +
                                 "where Android warns that storage is running out";
                }
                else
                {
                    Debug.LogWarning(LogPrefix + $"The phone's free space could not be read, so {(testVideo ? "a test video" : "this launch's recording")} is kept to " +
                        "Android Recordings Disk Budget Mb alone: " + whyNotRead);
                }
            }

            // While uploads wait on the player's network answer, a recording waiting to upload is never deleted for a new one (owner, 2026-10-04):
            // a Wi-Fi only player would otherwise lose the last session's video each time they played again on mobile data.
            bool keepWaitingRecordings = !testVideo && RecordingsWaitForThePlayersNetwork();
            ProtokitePlaytestRoomMade room = ProtokitePlaytestRecordingsFolder.MakeRoom(folder, run, settings.DiskBudgetBytes, wanted, settings.MaxBytes,
                freeBytesRecordingsMayTake, keepWaitingRecordings);
            roomKeptForWaitingUploads = room.KeptRecordingsWaitingToUpload;
            string budgetName = BudgetSettingName(settings);
            string budget = room.LimitedByTheDisk
                ? $"the room the phone's free space leaves ({phoneSpace})"
                : Invariant($"{budgetName} ({settings.DiskBudgetBytes / BytesPerMegabyte:0.#} MB)");
            string forWhat = testVideo ? "a test video" : "this launch's recording";
            if (room.WaitingRecordingsDeleted > 0)
                Debug.LogWarning(LogPrefix + $"Deleted {room.WaitingRecordingsDeleted} recording(s) earlier launches kept to be uploaded, the oldest first, to make room in {budget} for {forWhat}.");
            if (room.TestVideosDeleted > 0)
                Debug.Log(LogPrefix + $"Deleted {room.TestVideosDeleted} test video(s), the oldest first, to make room in {budget} for {forWhat}.");
            foreach (string notDeleted in room.CouldNotDelete)
                Debug.LogWarning(LogPrefix + $"{notDeleted} could not all be deleted to make room; the next launch tries again.");

            if (room.BytesLeft < ProtokitePlaytestRecordingsFolder.SmallestRoomForARecording)
            {
                run.DeleteEverything();
                error = room.KeptRecordingsWaitingToUpload
                    ? Invariant($"the recordings in {folder} take {room.BytesUsedByOtherRuns / BytesPerMegabyte:0.#} MB of {budget}, and those waiting to upload are kept ") +
                      "while the player's answer holds them back (Wi-Fi only, and the device is not on Wi-Fi, or the question is still to be answered). " +
                      "They upload on Wi-Fi, which makes room again."
                    : room.LimitedByTheDisk
                    ? Invariant($"{phoneSpace}, which leaves {room.BytesLeft / BytesPerMegabyte:0.#} MB for {forWhat} once the recordings in {folder} ") +
                      Invariant($"({room.BytesUsedByOtherRuns / BytesPerMegabyte:0.#} MB) are counted. Free some of the phone's storage.")
                    : Invariant($"the recordings in {folder} take {room.BytesUsedByOtherRuns / BytesPerMegabyte:0.#} MB of {budget}, and ") +
                      (testVideo
                          ? "a test video makes room by deleting older test videos only, never a recording waiting to upload."
                          : "none of them can be deleted now, because their games are still running or another program is using them.") +
                      $" Raise {budgetName} in Protokite > Playtest > Settings.";
                return false;
            }

            // A recording may grow into all the room left, a test video only into what it reserved; others count either at what it saved.
            long maxBytes = Math.Min(testVideo ? wanted : settings.MaxBytes, room.BytesLeft);
            // Named only when the room may stop it before its length limit, so a budget above what it will record says nothing.
            if (maxBytes < wanted)
                roomLimitedBy = room.LimitedByTheDisk ? "the phone's free space"
                    : room.KeptRecordingsWaitingToUpload ? budgetName + ", beside the recordings kept until the player's answer lets them upload,"
                    : budgetName;
            if (maxBytes != wanted && !run.SaveReservedBytes(maxBytes, out string saveError))
            {
                maxBytes = Math.Min(maxBytes, wanted);
                Debug.LogWarning(LogPrefix + Invariant($"The room {forWhat} may take could not be saved, so it stops at the {maxBytes / BytesPerMegabyte:0.#} MB saved before: {saveError}"));
            }
            settings.MaxBytes = maxBytes;
            startedRun = run;
            return true;
        }

        // The disk budget setting a recording of these settings is held to.
        private static string BudgetSettingName(ProtokitePlaytestVideoSettings settings)
            => settings.ForAndroid ? "Android Recordings Disk Budget Mb" : "Recordings Disk Budget Mb";

        /// <summary>Saves this launch's Protokite session beside its recording, so a later launch uploads the recording to it rather than delete it.</summary>
        private static void SaveSessionBesideRecording()
        {
            // A recording the player took the screen back from is never given a session, or a later launch would send it. One that has a
            // session keeps it; one that finished before any started takes the next.
            if (_recordingRun == null || _recordingRun.TakenBack || _recordingSessionId != null || _sessionState != ProtokitePlaytestSessionState.Started
                || !ProtokitePlaytestConsent.AllowsVideoRecording(EffectiveConsent()))
                return;
            _recordingSessionId = _playtestSessionId;
            _recordingSessionApiUrl = _sessionApiUrl;
            _recordingSessionHeaders = _sessionHeaders;
            _recordingSessionRetryPolicy = _sessionRetryPolicy;
            if (!_recordingRun.SaveSession(TheOpenSessionToSave(), out string error))
                Debug.LogWarning(LogPrefix + $"Protokite session {_playtestSessionId} could not be saved beside this launch's recording, so a later launch deletes the recording rather than upload it. {error}");
        }

        private static ProtokitePlaytestSavedSession TheOpenSessionToSave()
        {
            string gameVersionId = null;
            _sessionHeaders?.TryGetValue(GameVersionHeader, out gameVersionId);
            return new ProtokitePlaytestSavedSession { PlaytestSessionId = _playtestSessionId, ProtokiteApiUrl = _sessionApiUrl, FlockGameVersionId = gameVersionId };
        }

        /// <summary>The session just started: recordings held for a session are given it, let go, and sent by the earlier recordings' pass, one at a time.</summary>
        private static void GiveTheHeldRecordingsThisSession()
        {
            if (_recordingsWaitingForASession.Count == 0)
                return;
            ProtokitePlaytestSavedSession session = TheOpenSessionToSave();
            foreach (ProtokitePlaytestRecordingRun run in _recordingsWaitingForASession)
            {
                if (!run.SaveSession(session, out string error))
                    Debug.LogWarning(LogPrefix + $"Protokite session {_playtestSessionId} could not be saved beside a recording made before it, so a later launch deletes that recording rather than upload it. {error}");
                _thisLaunchsRecordingsLetGo.Add(Path.GetFullPath(run.FolderPath));
                run.Dispose();
            }
            Debug.Log(LogPrefix + $"{_recordingsWaitingForASession.Count} recording(s) made before Protokite session {_playtestSessionId} started go to it.");
            _recordingsWaitingForASession.Clear();
            _recordingsGivenSessionId = _playtestSessionId;
            _lookAgainForThisLaunchsRecordings = true;
        }

        // Held recordings with no session: let go, so the next launch deletes them; or deleted now, when the player took the screen back.
        private static void LetGoOfTheHeldRecordings(bool delete)
        {
            foreach (ProtokitePlaytestRecordingRun run in _recordingsWaitingForASession)
            {
                if (delete)
                    run.DeleteEverything();
                else
                    run.Dispose();
            }
            _recordingsWaitingForASession.Clear();
        }

        private static void ReportFinishedVideo()
        {
            ProtokitePlaytestVideoRecordingSummary summary = _videoRecording.Summary();
            _videoRecording = null;
            FinishedVideo = summary;
            string why = ProtokitePlaytestVideoRecordingSummary.Describe(summary.StopReason);
            if (summary.Error != null && summary.FilePath == null)
            {
                Debug.LogWarning(LogPrefix + $"The playtest video could not be written, so no finished file was kept: {summary.Error}. It had stopped because {why}.");
            }
            else if (summary.Error != null)
            {
                Debug.LogWarning(LogPrefix + $"The playtest video could not be written to the end: {summary.Error}. The {summary.FramesWritten} frames written before, " +
                    Invariant($"{summary.VideoSeconds:0.0} seconds, are kept in {summary.FilePath}.") + summary.DescribeTimesInTheBackground());
            }
            else if (summary.FilePath == null)
            {
                Debug.Log(LogPrefix + $"The playtest video stopped because {why} before any frame was captured, so no file was kept.");
            }
            else
            {
                Debug.Log(LogPrefix + Invariant($"Playtest video saved to {summary.FilePath}: {summary.VideoSeconds:0.0} seconds, {summary.FramesWritten} frames, ") +
                    Invariant($"{summary.BytesWritten / (1024.0 * 1024.0):0.0} MB. It stopped because {why}. Encoding with {summary.EncodedBy} took {summary.AverageEncodeMs:0.00} ms a frame on average ") +
                    Invariant($"and {summary.LongestEncodeMs:0.00} ms at most, and one write took at most {summary.LongestWriteMs:0.00} ms. Frames dropped: ") +
                    $"{summary.FramesDroppedBecauseEncodingFellBehind} because encoding fell behind, {summary.FramesDroppedBecauseWritingFellBehind} because writing " +
                    $"fell behind, {summary.FramesNotReadyInTime} because earlier frames were still on their way, {summary.FramesLostOnTheGraphicsCard} lost on the " +
                    $"graphics card, {summary.FramesDroppedForWantOfABlock} for want of room and {summary.FramesOutOfOrder} handed over out of order." + summary.DescribeTimesInTheBackground());
            }
            UploadThisLaunchsRecordingWhenReady();
        }

        /// <summary>Stops capturing, so the recordings' threads finish their files while the rest of quitting goes on.</summary>
        private static void StopVideoForQuitting()
        {
            if (IsRecordingVideo)
                _videoRecording.StopCapturing(ProtokitePlaytestVideoStopReason.GameQuitting);
            StopTestVideoForQuitting();
        }

        /// <summary>Waits what is left of the quit's time for the files, then for their encoders to let go; a file not finished by then stays as its ".part" file.</summary>
        private static void WaitForVideoAtQuit(TimeSpan timeLeft)
        {
            TimeSpan until = RealTime.Elapsed + timeLeft;
            // Held here: reporting a finished recording forgets it, and its encoder may still be letting go.
            ProtokitePlaytestVideoRecording video = _videoRecording;
            ProtokitePlaytestVideoRecording testVideo = _testVideo;
            if (_videoRecording != null)
            {
                if (_videoRecording.WaitUntilWritten(timeLeft))
                    ReportFinishedVideo();
                else
                    Debug.LogWarning(LogPrefix + $"The playtest video could not be finished before the game closed; what was recorded stays in {_videoRecording.PartPath}.");
            }
            WaitForTestVideoAtQuit(Remaining(until));
            // The files first; what is left lets each encoder end its own work before the game closes around it.
            video?.WaitUntilEnded(Remaining(until));
            testVideo?.WaitUntilEnded(Remaining(until));
        }

        // At quit nothing more is saved into the run, so a written one is let go now: the Editor stays open after Play Mode ends.
        // A file still being written keeps its run held until a new launch has waited for it.
        private static void LetGoOfRecordingRunOnceWritten()
        {
            LetGoOfTheHeldRecordings(false);
            if (_videoRecording != null)
                return;
            _recordingRun?.Dispose();
            ForgetThisLaunchsRecordingRun();
        }

        // Before the next recording: the last one's run is let go, so it is kept on disk for a later launch like any ended run (its
        // session saved beside it), or deleted by the next launch when no session started for it. Uploaded ones are already gone.
        private static void LetGoOfTheLastRecording()
        {
            if (_recordingRun != null)
            {
                bool uploaded = ThisLaunchsUpload != null && ThisLaunchsUpload.Status == TaskStatus.RanToCompletion && ThisLaunchsUpload.Result.Uploaded;
                if (_recordingSessionId == null && FinishedVideo?.FilePath != null)
                {
                    // Held, so it can still be given the next session started.
                    _recordingsWaitingForASession.Add(_recordingRun);
                    Debug.Log(LogPrefix + "The last recording has no Protokite session yet; it goes to the next one started.");
                }
                else
                {
                    if (!uploaded && _recordingSessionId != null)
                    {
                        Debug.Log(LogPrefix + $"The last recording was not uploaded, so it is kept for a later launch to upload to Protokite session {_recordingSessionId}.");
                        _thisLaunchsRecordingsLetGo.Add(Path.GetFullPath(_recordingRun.FolderPath));
                    }
                    _recordingRun.Dispose();
                }
            }
            ForgetThisLaunchsRecordingRun();
            FinishedVideo = null;
            ThisLaunchsUpload = null;
            _thisLaunchsRecordingSaidWaiting = false;
        }

        // The run and the session it goes to are forgotten together.
        private static void ForgetThisLaunchsRecordingRun()
        {
            _recordingRun = null;
            _recordingSessionId = null;
            _recordingSessionApiUrl = null;
            _recordingSessionHeaders = null;
            _recordingSessionRetryPolicy = null;
        }

        // A second Play with domain reload off is a new launch: the last one's recording is stopped and waited for first.
        private static void ResetVideoForNewLaunch()
        {
            if (_videoRecording != null)
            {
                _videoRecording.StopCapturing(ProtokitePlaytestVideoStopReason.GameQuitting);
                // Its encoder let go too, so this launch's never starts beside one still ending.
                _videoRecording.WaitUntilEnded(TimeSpan.FromSeconds(5));
            }
            _videoRecording = null;
            // Let go once the last launch's recording has been waited for, so this launch's pass may finish or keep it.
            _recordingRun?.Dispose();
            ForgetThisLaunchsRecordingRun();
            LetGoOfTheHeldRecordings(false);
            _thisLaunchsRecordingsLetGo.Clear();
            _lookAgainForThisLaunchsRecordings = false;
            _recordingsGivenSessionId = null;
            ResetTestVideoForNewLaunch();
            // The last launch's pass is let finish (5 s at most) before this launch's driver starts its own, then forgotten.
            _earlierRecordings?.Wait(TimeSpan.FromSeconds(5));
            _earlierRecordings = null;
            _recordingAskedFor = false;
            _automaticRecordingTried = false;
            _playtestRecordingTried = false;
            _videoNotStartedBecause = null;
            _videoNotStartedIsExpected = false;
            _videoTurnedOffOnThisPlatform = false;
            FinishedVideo = null;
            ResetPhoneLimitsForNewLaunch();
        }
    }
}
