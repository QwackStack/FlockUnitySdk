using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Flock;
using Flock.Exceptions;
using Flock.Http;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static System.FormattableString;

namespace Protokite.Playtest
{
    /// <summary>Where Protokite said a recording can be uploaded to: a presigned link, short-lived, never kept.</summary>
    internal sealed class ProtokitePlaytestRecordingLink
    {
        public string UploadUrl;

        /// <summary>The link in the route's result, or null when the result names no http or https upload_url. Its bucket and key are not needed: nothing confirms an upload.</summary>
        public static ProtokitePlaytestRecordingLink FromJson(JObject result)
        {
            string url = result?["upload_url"]?.Type == JTokenType.String ? (string)result["upload_url"] : null;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri parsed)
                || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
                return null;
            return new ProtokitePlaytestRecordingLink { UploadUrl = url };
        }
    }

    /// <summary>Where a recording's upload has got to.</summary>
    public enum ProtokitePlaytestUploadState
    {
        /// <summary>The upload began.</summary>
        Started,
        /// <summary>The storage took the whole file, and the recording is deleted from disk.</summary>
        Uploaded,
        /// <summary>It was not uploaded (see WhyNot), so it is kept on disk and a later launch tries again.</summary>
        Kept,
        /// <summary>The player chose Wi-Fi only and the device is not on Wi-Fi: it is kept, and uploads once the device is on Wi-Fi.</summary>
        WaitingForWiFi
    }

    /// <summary>One change in a recording's upload, as <see cref="ProtokitePlaytest.RecordingUploadChanged"/> hands it over.</summary>
    public sealed class ProtokitePlaytestUploadUpdate
    {
        public ProtokitePlaytestUploadState State { get; internal set; }
        /// <summary>The Protokite session the recording goes to.</summary>
        public string PlaytestSessionId { get; internal set; }
        /// <summary>True for a recording an earlier launch kept, sent as this launch starts.</summary>
        public bool FromAnEarlierLaunch { get; internal set; }
        /// <summary>The bytes the storage took, when Uploaded; 0 otherwise.</summary>
        public long BytesSent { get; internal set; }
        /// <summary>Why it is Kept or WaitingForWiFi; null otherwise.</summary>
        public string WhyNot { get; internal set; }
    }

    /// <summary>What became of one recording's upload.</summary>
    internal sealed class ProtokitePlaytestRecordingUploadOutcome
    {
        /// <summary>True only when the storage answered the file's upload with a 2xx.</summary>
        public bool Uploaded;
        /// <summary>Why it was not uploaded, or null.</summary>
        public string WhyNot;
        public long BytesSent;
        /// <summary>Whether the uploaded recording's files were all deleted; a later launch deletes what is left, but never uploads it again.</summary>
        public bool Deleted;
        /// <summary>Stopped because the device left Wi-Fi under a Wi-Fi only answer: kept, and sent again once it is back on Wi-Fi.</summary>
        public bool StoppedWhenTheDeviceLeftWiFi;
        /// <summary>Stopped because the launch ended: the next launch sends it, and nobody is told now.</summary>
        public bool LaunchEnded;
    }

    public static partial class ProtokitePlaytest
    {
        /// <summary>One try and one more with a fresh link: a link that expired before the upload began is the failure a second try mends.</summary>
        private const int MostUploadTries = 2;

        private static CancellationTokenSource _uploadsCancel = new CancellationTokenSource();
        private static bool _earlierUploadsStarted;
        private static string _recordingContentType;
        // The one the pass over earlier recordings is sending now, while it does.
        private static ProtokitePlaytestRecordingRun _earlierRecordingBeingSent;
        // Whether the game was told this launch's recording waits for Wi-Fi, since it last began uploading.
        private static bool _thisLaunchsRecordingSaidWaiting;

        /// <summary>Raised on the main thread each time a recording's upload begins, ends (Uploaded or Kept) or waits for Wi-Fi: this launch's recordings and those earlier launches kept. Not raised while the game is closing.</summary>
        public static event Action<ProtokitePlaytestUploadUpdate> RecordingUploadChanged;

        /// <summary>This launch's recording's upload, which the self-test waits for; null until one starts.</summary>
        internal static Task<ProtokitePlaytestRecordingUploadOutcome> ThisLaunchsUpload { get; private set; }

        /// <summary>The latest pass over what earlier launches left; null until one starts. Answers how many went, how many are kept, and whether the device leaving Wi-Fi stopped it.</summary>
        internal static Task<(int Uploaded, int Kept, bool StoppedWhenTheDeviceLeftWiFi)> EarlierUploads { get; private set; }

        // Once a frame: this launch's recording goes once its file is finished, its session has started and the player's answer allows the
        // network. At quit the session is no longer Started, so a recording finished then is kept for the next launch.
        private static void UploadThisLaunchsRecordingWhenReady()
        {
            if (_recordingRun == null || FinishedVideo == null || ThisLaunchsUploadIsUnderWayOrDone())
                return;
            // Before the other checks: a recording kept through quitting, or after an upload that did not go, is one a later launch
            // sends, so only deleting it honours the answer.
            if (_recordingRun.TakenBack)
            {
                DeleteWithdrawnRecording();
                return;
            }
            if (!ProtokitePlaytestConsent.AllowsVideoRecording(EffectiveConsent()))
            {
                // Let go, so the next player's own recording never waits for this one to be sent.
                if (TheRecordingsSessionHasEnded())
                    LetGoOfTheLastRecording();
                else
                    DeleteWithdrawnRecording();
                return;
            }
            // One upload a launch, but one the device leaving Wi-Fi stopped starts again once it is back on Wi-Fi. Its result is read only
            // once it has one: the main thread never waits for an upload.
            if (ThisLaunchsUpload != null
                && (ThisLaunchsUpload.Status != TaskStatus.RanToCompletion || !ThisLaunchsUpload.Result.StoppedWhenTheDeviceLeftWiFi))
                return;
            // To the session it recorded in, never a later one; none before a session starts, and none once the launch is ending.
            if (FinishedVideo.FilePath == null || _recordingSessionId == null || _uploadsCancel.IsCancellationRequested)
                return;
            if (UploadsWaitForWiFi())
            {
                SayUploadsWaitForWiFi();
                SayThisLaunchsRecordingWaits();
                return;
            }
            // The address, key and version its session started with, as the session's end uses: a Flock restart since changes none of them.
            Dictionary<string, string> headers = new Dictionary<string, string>(_recordingSessionHeaders);
            Debug.Log(LogPrefix + $"Uploading this launch's playtest recording to Protokite session {_recordingSessionId}.");
            _thisLaunchsRecordingSaidWaiting = false;
            // Read now: an upload that ends at once forgets its run and session before the call returns.
            string sessionId = _recordingSessionId;
            TellTheGameAboutTheUpload(ProtokitePlaytestUploadState.Started, sessionId, false, _launch);
            Task<ProtokitePlaytestRecordingUploadOutcome> upload = UploadThisLaunchsRecordingAsync(_recordingRun, FinishedVideo.FilePath, _recordingContentType,
                _recordingSessionApiUrl, headers, sessionId, _recordingSessionRetryPolicy, _uploadsCancel.Token, BeginUploadOnAnAllowedNetwork());
            ThisLaunchsUpload = upload;
            // Told once the upload has completed, so a game that records again from the update finds the last one settled.
            _ = TellTheGameHowThisLaunchsUploadEndedAsync(upload, sessionId, _launch);
        }

        private static async Task TellTheGameHowThisLaunchsUploadEndedAsync(Task<ProtokitePlaytestRecordingUploadOutcome> upload, string sessionId, int launch)
        {
            ProtokitePlaytestRecordingUploadOutcome outcome = await upload;
            // A frame later, as an upload that ended at once is still being taken by the frame that began it.
            await Task.Yield();
            if (outcome.LaunchEnded)
                return;
            if (outcome.StoppedWhenTheDeviceLeftWiFi)
            {
                if (ReferenceEquals(ThisLaunchsUpload, upload))
                    _thisLaunchsRecordingSaidWaiting = true;
                TellTheGameAboutTheUpload(ProtokitePlaytestUploadState.WaitingForWiFi, sessionId, false, launch, whyNot: outcome.WhyNot);
                return;
            }
            TellTheGameAboutTheUpload(outcome.Uploaded ? ProtokitePlaytestUploadState.Uploaded : ProtokitePlaytestUploadState.Kept, sessionId, false, launch,
                outcome.Uploaded ? outcome.BytesSent : 0, outcome.Uploaded ? null : outcome.WhyNot);
        }

        // Once each time this launch's recording begins to wait for Wi-Fi.
        private static void SayThisLaunchsRecordingWaits()
        {
            if (_thisLaunchsRecordingSaidWaiting)
                return;
            _thisLaunchsRecordingSaidWaiting = true;
            TellTheGameAboutTheUpload(ProtokitePlaytestUploadState.WaitingForWiFi, _recordingSessionId, false, _launch, whyNot: WhyUploadsWait());
        }

        // Each handler is called on its own, so one that throws is logged and the others still hear; never in a later launch than the upload's.
        private static void TellTheGameAboutTheUpload(ProtokitePlaytestUploadState state, string sessionId, bool fromAnEarlierLaunch, int launch,
            long bytesSent = 0, string whyNot = null)
        {
            Action<ProtokitePlaytestUploadUpdate> handlers = RecordingUploadChanged;
            if (handlers == null || launch != _launch)
                return;
            ProtokitePlaytestUploadUpdate update = new ProtokitePlaytestUploadUpdate
            {
                State = state,
                PlaytestSessionId = sessionId,
                FromAnEarlierLaunch = fromAnEarlierLaunch,
                BytesSent = bytesSent,
                WhyNot = whyNot
            };
            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<ProtokitePlaytestUploadUpdate>)handler)(update);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex);
                }
            }
        }

        // A file being sent is let finish whatever the player answers meanwhile, and an uploaded recording is sent; anything else of this
        // launch's (not begun, refused, about to be sent again, or stopped on leaving Wi-Fi) is still the player's to take back.
        private static bool ThisLaunchsUploadIsUnderWayOrDone()
            => ThisLaunchsUpload != null && (ThisLaunchsUpload.Status != TaskStatus.RanToCompletion || ThisLaunchsUpload.Result.Uploaded);

        private static async Task<ProtokitePlaytestRecordingUploadOutcome> UploadThisLaunchsRecordingAsync(ProtokitePlaytestRecordingRun run,
            string videoPath, string contentType, string apiUrl, Dictionary<string, string> headers, string sessionId, RetryPolicy retryPolicy,
            CancellationToken launchEnds, CancellationToken deviceLeavesWiFi)
        {
            ProtokitePlaytestRecordingUploadOutcome outcome = await UploadRecordingOrKeepItAsync(run, videoPath, contentType, apiUrl, headers, sessionId,
                retryPolicy, launchEnds, deviceLeavesWiFi);
            // Said when it stopped; a later frame starts it again on Wi-Fi.
            if (outcome.StoppedWhenTheDeviceLeftWiFi)
                return outcome;
            if (outcome.Uploaded && outcome.Deleted && ReferenceEquals(_recordingRun, run))
                ForgetThisLaunchsRecordingRun();
            if (outcome.Uploaded)
                Debug.Log(LogPrefix + Invariant($"Playtest recording uploaded to Protokite session {sessionId} ({outcome.BytesSent / BytesPerMegabyte:0.#} MB); ") +
                          (outcome.Deleted ? "it is no longer kept on disk." : "its files could not all be deleted now."));
            else if (!run.TakenBack)
                Debug.LogWarning(LogPrefix + "The playtest recording was not uploaded, so it is kept for a later launch to upload: " + outcome.WhyNot);
            return outcome;
        }

        // What earlier launches left goes once their recordings are gone through, Flock runs (for its API key) and the player's answer
        // allows the network; one at a time, oldest first, each held while it is sent so no other launch sends it too.
        private static void UploadEarlierRecordingsWhenReady(FlockClient running)
        {
            // One pass a launch, but one the device leaving Wi-Fi stopped goes through again once it is back on Wi-Fi.
            bool stoppedOffWiFi = EarlierUploads != null && EarlierUploads.Status == TaskStatus.RanToCompletion && EarlierUploads.Result.StoppedWhenTheDeviceLeftWiFi;
            // Again for this launch's own recordings once a session was given to those held for one, after any pass under way.
            bool lookAgain = _lookAgainForThisLaunchsRecordings && (EarlierUploads == null || EarlierUploads.IsCompleted);
            if ((_earlierUploadsStarted && !stoppedOffWiFi && !lookAgain) || running == null || _uploadsCancel.IsCancellationRequested
                || (_earlierRecordings == null && !lookAgain) || (_earlierRecordings != null && !_earlierRecordings.IsCompleted))
                return;
            // Waits rather than giving up for the launch, so a change of mind sends them in the same launch.
            if (HoldingBackEarlierRecordings())
                return;
            if (UploadsWaitForWiFi())
            {
                SayUploadsWaitForWiFi();
                return;
            }
            _earlierUploadsStarted = true;
            _lookAgainForThisLaunchsRecordings = false;
            EarlierUploads = UploadEarlierRecordingsAsync(RecordingsFolder, running.GetGameHeaders(), running.RetryPolicy, _uploadsCancel.Token,
                BeginUploadOnAnAllowedNetwork(), _launch);
        }

        private static async Task<(int Uploaded, int Kept, bool StoppedWhenTheDeviceLeftWiFi)> UploadEarlierRecordingsAsync(string folder, Dictionary<string, string> launchHeaders,
            RetryPolicy retryPolicy, CancellationToken launchEnds, CancellationToken deviceLeavesWiFi, int launch)
        {
            int uploaded = 0;
            int kept = 0;
            bool stoppedWhenTheDeviceLeftWiFi = false;
            try
            {
                foreach (string runFolder in ProtokitePlaytestRecordingsFolder.FindRuns(folder, ProtokitePlaytestRecordingKind.Playtest))
                {
                    if (launchEnds.IsCancellationRequested)
                        break;
                    if (deviceLeavesWiFi.IsCancellationRequested)
                    {
                        stoppedWhenTheDeviceLeftWiFi = true;
                        break;
                    }
                    // Answered while the one before was being sent; the rest go once the answer allows them again.
                    if (HoldingBackEarlierRecordings())
                    {
                        _lookAgainForThisLaunchsRecordings = true;
                        break;
                    }
                    using (ProtokitePlaytestRecordingRun run = ProtokitePlaytestRecordingRun.ClaimEnded(runFolder, ProtokitePlaytestRecordingKind.Playtest))
                    {
                        // Still recording, or another launch is sending it.
                        if (run == null)
                            continue;
                        ProtokitePlaytestSavedSession session = ProtokitePlaytestRecordingRun.ReadSession(run.FolderPath, out _);
                        string videoPath = ProtokitePlaytestRecordingRun.FinishedVideoPath(run.FolderPath);
                        // A run with no session it can read is the finishing pass's to settle; one with no finished video has nothing to send yet.
                        if (session == null || videoPath == null)
                            continue;

                        bool fromAnEarlierLaunch = !_thisLaunchsRecordingsLetGo.Contains(Path.GetFullPath(runFolder));
                        TellTheGameAboutTheUpload(ProtokitePlaytestUploadState.Started, session.PlaytestSessionId, fromAnEarlierLaunch, launch);
                        _earlierRecordingBeingSent = run;
                        ProtokitePlaytestRecordingUploadOutcome outcome = await UploadWaitingRecordingAsync(run, videoPath, session, launchHeaders,
                            retryPolicy, launchEnds, deviceLeavesWiFi);
                        if (ReferenceEquals(_earlierRecordingBeingSent, run))
                            _earlierRecordingBeingSent = null;
                        if (run.TakenBack && !outcome.Uploaded)
                            run.DeleteEverything();
                        if (outcome.Uploaded)
                        {
                            uploaded++;
                            TellTheGameAboutTheUpload(ProtokitePlaytestUploadState.Uploaded, session.PlaytestSessionId, fromAnEarlierLaunch, launch, outcome.BytesSent);
                        }
                        else if (outcome.StoppedWhenTheDeviceLeftWiFi)
                        {
                            stoppedWhenTheDeviceLeftWiFi = true;
                            TellTheGameAboutTheUpload(ProtokitePlaytestUploadState.WaitingForWiFi, session.PlaytestSessionId, fromAnEarlierLaunch, launch, whyNot: outcome.WhyNot);
                            break;
                        }
                        else
                        {
                            kept++;
                            if (!outcome.LaunchEnded)
                                TellTheGameAboutTheUpload(ProtokitePlaytestUploadState.Kept, session.PlaytestSessionId, fromAnEarlierLaunch, launch, whyNot: outcome.WhyNot);
                            // Not a warning: a build that never records never makes room either, so one Protokite refuses is asked for every launch.
                            Debug.Log(LogPrefix + $"A recording an earlier launch left for Protokite session {session.PlaytestSessionId} was not uploaded, so it is kept: {outcome.WhyNot}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning(LogPrefix + $"The recordings earlier launches left in {folder} could not all be gone through for upload; the next launch tries again. {ex.Message}");
            }
            if (uploaded + kept > 0)
                Debug.Log(LogPrefix + $"Recordings earlier launches left: {uploaded} uploaded, {kept} kept for a later launch.");
            return (uploaded, kept, stoppedWhenTheDeviceLeftWiFi);
        }

        private static Task<ProtokitePlaytestRecordingUploadOutcome> UploadWaitingRecordingAsync(ProtokitePlaytestRecordingRun run, string videoPath,
            ProtokitePlaytestSavedSession session, Dictionary<string, string> launchHeaders, RetryPolicy retryPolicy, CancellationToken launchEnds,
            CancellationToken deviceLeavesWiFi)
        {
            if (string.IsNullOrWhiteSpace(session.ProtokiteApiUrl))
                return Task.FromResult(new ProtokitePlaytestRecordingUploadOutcome { WhyNot = "its saved session names no Protokite API URL." });
            // By the file's ending, the one thing an earlier launch's recording still says about what kind it is.
            return UploadRecordingOrKeepItAsync(run, videoPath, ProtokitePlaytestRecordingFiles.ContentTypeFor(videoPath), session.ProtokiteApiUrl,
                HeadersNamingTheVersion(launchHeaders, session.FlockGameVersionId), session.PlaytestSessionId, retryPolicy, launchEnds, deviceLeavesWiFi);
        }

        /// <summary>This launch's API key with the Game Version ID of a playtest, which is how Protokite finds the playtest; none when it is empty.</summary>
        internal static Dictionary<string, string> HeadersNamingTheVersion(Dictionary<string, string> launchHeaders, string playtestGameVersionId)
        {
            Dictionary<string, string> headers = new Dictionary<string, string>(launchHeaders);
            if (string.IsNullOrEmpty(playtestGameVersionId))
                headers.Remove(GameVersionHeader);
            else
                headers[GameVersionHeader] = playtestGameVersionId;
            return headers;
        }

        // Asks for a link only now that the file is finished, counts the recording uploaded only on the storage's own 2xx, and
        // tries once more with a fresh link. A cancelled upload (the launch ended, or the device left Wi-Fi) keeps everything.
        private static async Task<ProtokitePlaytestRecordingUploadOutcome> UploadRecordingOrKeepItAsync(ProtokitePlaytestRecordingRun run, string videoPath,
            string contentType, string apiUrl, Dictionary<string, string> headers, string sessionId, RetryPolicy retryPolicy, CancellationToken launchEnds,
            CancellationToken deviceLeavesWiFi)
        {
            ProtokitePlaytestRecordingUploadOutcome outcome = new ProtokitePlaytestRecordingUploadOutcome();
            ProtokiteClient client = new ProtokiteClient(retryPolicy);
            using (CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(launchEnds, deviceLeavesWiFi))
            {
                CancellationToken cancellationToken = either.Token;
                try
                {
                    return await SendRecordingAsync(client, run, videoPath, contentType, apiUrl, headers, sessionId, outcome, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // The launch ending wins: what it was sending is the next launch's to send.
                    outcome.StoppedWhenTheDeviceLeftWiFi = !launchEnds.IsCancellationRequested && deviceLeavesWiFi.IsCancellationRequested;
                    outcome.LaunchEnded = launchEnds.IsCancellationRequested;
                    outcome.WhyNot = outcome.StoppedWhenTheDeviceLeftWiFi
                        ? "the device left Wi-Fi, and the player chose Wi-Fi only."
                        : "the launch ended before the upload finished.";
                    return outcome;
                }
                catch (Exception ex)
                {
                    outcome.WhyNot = "the upload failed: " + ex.Message;
                    return outcome;
                }
            }
        }

        private static async Task<ProtokitePlaytestRecordingUploadOutcome> SendRecordingAsync(ProtokiteClient client, ProtokitePlaytestRecordingRun run,
            string videoPath, string contentType, string apiUrl, Dictionary<string, string> headers, string sessionId,
            ProtokitePlaytestRecordingUploadOutcome outcome, CancellationToken cancellationToken)
        {
            for (int attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TakenBackBeforeSending(run, outcome))
                    return outcome;
                ProtokitePlaytestRecordingLink link;
                try
                {
                    link = await client.RequestRecordingUploadLinkAsync(apiUrl, headers, sessionId, contentType, cancellationToken);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    outcome.WhyNot = DescribeLinkFailure(ex);
                    return outcome;
                }

                if (TakenBackBeforeSending(run, outcome))
                    return outcome;
                FlockFileUploadOutcome sent = await FlockHttpClient.UploadFileAsync(link.UploadUrl, videoPath, contentType, cancellationToken);
                outcome.BytesSent = sent.BytesSent;
                if (sent.IsUploaded)
                {
                    outcome.Uploaded = true;
                    // Every file is tried, so the recording is never sent again once either it or its session is gone.
                    outcome.Deleted = run.DeleteEverything();
                    return outcome;
                }

                outcome.WhyNot = DescribeUploadFailure(sent);
                if (attempt >= MostUploadTries || !AFreshLinkCouldHelp(sent, videoPath))
                    return outcome;
                Debug.Log(LogPrefix + outcome.WhyNot + " Asking for a fresh link and trying once more.");
            }
        }

        private static bool TakenBackBeforeSending(ProtokitePlaytestRecordingRun run, ProtokitePlaytestRecordingUploadOutcome outcome)
        {
            if (run.TakenBack)
                outcome.WhyNot = "the player asked for the screen not to be recorded, so it is deleted.";
            return run.TakenBack;
        }

        // A fresh link mends a link that expired (a 403 not about its signature), a storage that had a moment (408, 429, 5xx), or no answer
        // while the file is still there to send. A refusal of the request itself, a content type the link was not signed for, or a file
        // gone, a second link meets the same way.
        internal static bool AFreshLinkCouldHelp(FlockFileUploadOutcome sent, string videoPath)
        {
            if (sent.Result == FlockHttpResult.Success)
            {
                if (sent.StatusCode == 403)
                    return sent.Body == null || sent.Body.IndexOf("<Code>SignatureDoesNotMatch</Code>", StringComparison.Ordinal) < 0;
                return sent.StatusCode == 408 || sent.StatusCode == 429 || sent.StatusCode >= 500;
            }
            return File.Exists(videoPath);
        }

        // From the HTTP status alone: the route's refusals carry no code, and a 403 here means the session is another game's or
        // playtest's, never a wrong key.
        private static string DescribeLinkFailure(Exception failure)
        {
            int? status = (failure as FlockException)?.StatusCode;
            switch (status)
            {
                case 401:
                case 422:
                    return $"Protokite refused the Flock API key when asked where to upload it (HTTP {status}).";
                case 403:
                    return "Protokite says its session belongs to another game or playtest than this build's API key and the session's Game Version ID name (HTTP 403).";
                case 404:
                    return "Protokite has no such session, or no playtest linked to the session's Game Version ID (HTTP 404).";
                default:
                    return "Protokite gave nowhere to upload it: " + failure.Message + (status.HasValue ? $" (HTTP {status})" : "");
            }
        }

        private static string DescribeUploadFailure(FlockFileUploadOutcome sent)
        {
            switch (sent.Result)
            {
                case FlockHttpResult.Success:
                    string storageCode = StorageErrorCode(sent.Body);
                    return $"the storage answered HTTP {sent.StatusCode}" + (storageCode != null ? $" ({storageCode})." : ".");
                case FlockHttpResult.Timeout:
                    return "the upload stalled: " + sent.Body;
                default:
                    return "the upload could not reach the storage: " + sent.Body;
            }
        }

        // An S3-style error names itself in <Code>...</Code>.
        private static string StorageErrorCode(string body)
        {
            if (string.IsNullOrEmpty(body))
                return null;
            int start = body.IndexOf("<Code>", StringComparison.Ordinal);
            int end = start < 0 ? -1 : body.IndexOf("</Code>", start, StringComparison.Ordinal);
            return start < 0 || end < 0 ? null : body.Substring(start + 6, end - start - 6);
        }

        // Anything still being sent belongs to the launch that is ending: it stops, and what it held is kept.
        private static void StopUploads()
        {
            _uploadsCancel.Cancel();
        }

        private static void ResetUploadsForNewLaunch()
        {
            StopUploads();
            _uploadsCancel = new CancellationTokenSource();
            _earlierUploadsStarted = false;
            _earlierRecordingBeingSent = null;
            _recordingContentType = null;
            ThisLaunchsUpload = null;
            EarlierUploads = null;
            _thisLaunchsRecordingSaidWaiting = false;
        }
    }
}
