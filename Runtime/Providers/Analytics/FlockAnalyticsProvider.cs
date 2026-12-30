using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Flock.Analytics;
using Flock.Auth;
using Flock.Constants;
using Flock.Exceptions;
using Flock.Http;
using Flock.Interfaces;
using Flock.Logging;
using Flock.Models;
using Newtonsoft.Json;
using UnityEngine;
using static System.FormattableString;

namespace Flock.Providers
{
    public class FlockAnalyticsProvider : FlockProviderBase ,IAnalyticProvider
    {
        private readonly FlockAnalyticsConfig _config;
        private readonly IEventCache<AnalyticsEventRequest> _eventCache;
        private readonly IEventCache<LogEventRequest> _logEventCache;
        // Write-ahead spool: session ends hit disk before any network attempt and are
        // retried until the server confirms them.
        private readonly IEventCache<FlockSessionSnapshot> _sessionEndCache;
        private FlockSession _session;
        private readonly FlockTerminationTracker _terminationTracker;
        // This launch's own folder, and the launches that ended before it.
        private readonly FlockAnalyticsLaunches _launches;
        private bool _initialized;
        // Exception capture: the hooks, the repeat rule, and the frame and quit handlers that take what the hooks kept.
        private readonly FlockExceptionCapture _exceptionCapture;
        private readonly FlockRepeatedExceptionCounter _repeatedExceptions;
        private readonly List<FlockExceptionRepeatSummary> _repeatSummaries = new List<FlockExceptionRepeatSummary>();
        private FlockBehaviour _lifecycle;
        private double _heldBackReportedAt = double.MinValue;
        private string _currentPlayerId;
        private bool _heartbeatInFlight;
        // The sessions whose registration is on its way, each with the server's id it brings, null when it brought none.
        private readonly ConcurrentDictionary<string, Task<string>> _registering = new ConcurrentDictionary<string, Task<string>>();
        // Ends the session-end queue could not save; tried again before each session starts, until they are delivered.
        private List<FlockSessionSnapshot> _endsNotSpooled = new List<FlockSessionSnapshot>();
        // After a registration the server may have made, the next one waits longer, as the periodic flush does; on a clock any thread can read.
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private double _registrationWaitSeconds;
        private double _nextRegistrationAt;
        // What was saved before this launch started, for the session start's count of what earlier launches left.
        private readonly long _launchStamp = FlockEventCacheNames.NextStamp();
        private readonly FlockConsentStore _consentStore = new FlockConsentStore();
        private bool _hasConsent;
        // Cancelled and replaced when consent is withdrawn or local data erased, so a request still waiting to be sent again is not.
        // Every request but a transaction the game records itself (consent does not gate those) and the running session's registration (its own token
        // stops that) goes out under it. One for the process, as the answer is one for the device: a request from before a
        // Shutdown stops too.
        private static volatile CancellationTokenSource _sending = new CancellationTokenSource();
        // For the purchase records the shop makes by itself. Read before consent is.
        internal static CancellationToken StopsWithoutConsent => _sending.Token;
        // Read when a session ended, before the game heard of it: with no queue, an erase in its handler stops that end too.
        private CancellationToken _stopsTheLatestEnd;
        // This launch's device, read once on the main thread: every event's flock_ parameters come from it.
        private readonly FlockDeviceInfo _launchDevice;
        // Read once too: a game may change it, and each thread has its own.
        private readonly string _launchCulture = CultureInfo.CurrentCulture.Name;
        // app_open and first_launch are recorded once a launch, at start or when consent is given later.
        private bool _launchEventsRecorded;
        // Launch events with nowhere to wait (no event queue) and nobody signed in yet: kept until someone signs in.
        private readonly List<AnalyticsEventRequest> _launchEventsWaitingForSignIn = new List<AnalyticsEventRequest>();

        /// <summary>Tracks crashes in the editor too, where a stopped Play session is no crash; for tests of the launch's crash marker.</summary>
        internal static bool TrackTerminationInTheEditorForTesting;

        /// <summary>Whether this provider's exception capture is listening to Unity.</summary>
        internal bool IsListeningForExceptions => _exceptionCapture != null && _exceptionCapture.IsListening;

        /// <summary>What the capture hears now: nothing unless it is listening, and no logged exception while Unity's logger is off.</summary>
        public FlockExceptionCaptureCoverage GetExceptionCaptureCoverage()
            => new FlockExceptionCaptureCoverage(IsListeningForExceptions, Debug.unityLogger.logEnabled);

        public FlockAnalyticsProvider(FlockClient client) : base(client)
        {
            _config = client.InitConfig.AnalyticsConfig;
            _launches = client.AnalyticsLaunches;
            // One player's events a batch: the server refuses a whole batch for one entry whose player it does not know.
            _eventCache = TryCreateCache<AnalyticsEventRequest>(client, FlockAnalyticsLaunches.AnalyticsEventsQueueName, _config.CacheFailedEvents,
                request => request.PlayerId);
            _logEventCache = TryCreateCache<LogEventRequest>(client, FlockAnalyticsLaunches.LogEventsQueueName, _config.CacheFailedEvents);
            _sessionEndCache = TryCreateCache<FlockSessionSnapshot>(client, FlockAnalyticsLaunches.SessionEndsQueueName, _config.PersistSessionOnDisk);

            // A previously-recorded decision always wins; otherwise fall back to the
            // config's default policy (opt-out unless RequireExplicitConsent is on).
            bool? storedConsent = _consentStore.Load();
            _hasConsent = storedConsent ?? !_config.RequireExplicitConsent;
            // Before this launch leaves a trace of its own.
            bool playedBefore = storedConsent.HasValue || FlockSession.HasRunBefore || FlockDeviceIdFile.Exists;

            // Enabled is resolved once here so the tracker itself stays platform-agnostic and testable:
            // needs disk persistence, and Editor/WebGL are excluded (Stop isn't a death; WebGL has no reliable lifecycle).
            bool terminationTrackingEnabled = _config.PersistSessionOnDisk && _launches.IsHoldingItsFolder
                && (!Application.isEditor || TrackTerminationInTheEditorForTesting)
                && Application.platform != RuntimePlatform.WebGLPlayer;
            _terminationTracker = new FlockTerminationTracker(client.Logger, terminationTrackingEnabled, _launches.TerminationMarkerPath,
                _config.HeartbeatIntervalSeconds);
            if (_config.PersistSessionOnDisk && Application.platform == RuntimePlatform.WebGLPlayer)
                client.Logger.LogWarning("Termination tracking is disabled on WebGL (no reliable quit/pause lifecycle)");

            // From start-up, not sign-in: log events carry no player, and a crash before sign-in is a crash too.
            _repeatedExceptions = new FlockRepeatedExceptionCounter(_config.ExceptionRepeatWindowSeconds);
            if (_config.CaptureExceptions)
            {
                _exceptionCapture = new FlockExceptionCapture();
                _exceptionCapture.Start();
            }
            if (_hasConsent)
                _terminationTracker.BeginTracking();
            _lifecycle = FlockBehaviour.Instance;
            if (_lifecycle != null)
            {
                _lifecycle.OnTick += HandleLaunchTick;
                _lifecycle.OnQuit += HandleLaunchQuit;
                _lifecycle.OnDisabled += HandleLifecycleDisabled;
            }

            _launchDevice = FlockDeviceInfo.Capture();
            // A game that already ran here, on a version without first_launch or before consent, is not a new install.
            if (playedBefore && PlayerPrefs.GetInt(FirstLaunchRecordedPref, 0) == 0)
                NoteRecorded(FlockDefaultEvents.FirstLaunch);
            RecordLaunchEvents();
        }

        // app_open once a launch, first_launch once for this game on this device; credited to the next sign-in like any early event.
        private void RecordLaunchEvents()
        {
            if (_launchEventsRecorded || !_hasConsent || !_config.SendDefaultEvents)
                return;
            _launchEventsRecorded = true;
            RecordLaunchEvent(FlockDefaultEvents.AppOpen);
            if (PlayerPrefs.GetInt(FirstLaunchRecordedPref, 0) != FirstLaunchIsRecorded)
            {
                // Said before it is tried: a later launch would otherwise take this one's traces for a game that already ran.
                PlayerPrefs.SetInt(FirstLaunchRecordedPref, FirstLaunchIsOwed);
                PlayerPrefs.Save();
                RecordLaunchEvent(FlockDefaultEvents.FirstLaunch);
            }

            // app_update when this game's app version differs from the one it last started with here; the first start only remembers it.
            string lastVersion = PlayerPrefs.GetString(LastAppVersionPref, null);
            if (string.IsNullOrEmpty(lastVersion))
                RememberAppVersion();
            else if (lastVersion != _launchDevice.AppVersion)
                RecordLaunchEvent(FlockDefaultEvents.AppUpdate, new Dictionary<string, object> { { "previous_app_version", lastVersion } });
        }

        private const int FirstLaunchIsRecorded = 1;
        private const int FirstLaunchIsOwed = 2;
        private string FirstLaunchRecordedPref => FlockDefaultEvents.FirstLaunchRecordedPrefFor(Client.InitConfig.GameKey);
        private string LastAppVersionPref => FlockDefaultEvents.LastAppVersionPrefFor(Client.InitConfig.GameKey);

        private void RememberAppVersion()
        {
            PlayerPrefs.SetString(LastAppVersionPref, _launchDevice.AppVersion ?? "");
            PlayerPrefs.Save();
        }

        private void RecordLaunchEvent(string eventName, Dictionary<string, object> properties = null)
        {
            AnalyticsEventRequest request = NewDefaultEvent(eventName, FlockDefaultEvents.AppCategory, properties ?? new Dictionary<string, object>());
            if (_eventCache == null && string.IsNullOrEmpty(Client.CurrentPlayerId))
            {
                _launchEventsWaitingForSignIn.Add(request);
                return;
            }
            if (QueueOrSendOnce(request, CurrentSessionNumber))
                NoteRecorded(eventName);
        }

        // At sign-in: the launch events that had nowhere to wait go out for the player who signed in.
        private void RecordLaunchEventsWaitingForSignIn(string playerId)
        {
            if (_launchEventsWaitingForSignIn.Count == 0)
                return;
            List<AnalyticsEventRequest> waiting = new List<AnalyticsEventRequest>(_launchEventsWaitingForSignIn);
            _launchEventsWaitingForSignIn.Clear();
            if (!_hasConsent)
                return;
            foreach (AnalyticsEventRequest request in waiting)
            {
                request.PlayerId = playerId;
                if (QueueOrSendOnce(request, CurrentSessionNumber))
                    NoteRecorded(request.EventName);
            }
        }

        // first_launch and app_update are marked only once they went out or were queued, so a launch that lost one tries again.
        private void NoteRecorded(string eventName)
        {
            if (eventName == FlockDefaultEvents.AppUpdate)
            {
                RememberAppVersion();
                return;
            }
            if (eventName != FlockDefaultEvents.FirstLaunch)
                return;
            PlayerPrefs.SetInt(FirstLaunchRecordedPref, FirstLaunchIsRecorded);
            PlayerPrefs.Save();
        }

        /// <summary>One of the SDK's own events, behind consent and Send Default Events; true once queued or sent.</summary>
        internal bool RecordDefaultEvent(string eventName, string category, Dictionary<string, object> properties)
        {
            if (!_hasConsent || !_config.SendDefaultEvents)
                return false;
            return QueueOrSendOnce(NewDefaultEvent(eventName, category, properties), CurrentSessionNumber);
        }

        private AnalyticsEventRequest NewDefaultEvent(string eventName, string category, Dictionary<string, object> properties)
        {
            return new AnalyticsEventRequest
            {
                PlayerId = Client.CurrentPlayerId ?? FlockConstant.DummyUserID,
                EventName = eventName,
                EventCategory = category,
                SessionId = CurrentSessionId,
                Timestamp = DateTime.UtcNow.ToString("o"),
                Properties = properties
            };
        }

        private int? CurrentSessionNumber => _session != null && _session.IsActive ? _session.SessionNumber : (int?)null;

        private IEventCache<T> TryCreateCache<T>(FlockClient client, string subfolder, bool enabled, Func<T, string> sendTogetherKey = null) where T : class
        {
            // A launch that holds no folder keeps nothing on disk: no later launch could take a lockless folder over.
            if (!enabled || !_launches.IsHoldingItsFolder)
                return null;

            try
            {
                return new FlockEventCache<T>(
                    _launches.Folder,
                    subfolder,
                    _config.MaxCachedEvents, _config.CacheFlushBatchSize, client.Logger, sendTogetherKey,
                    () => _launches.IsHoldingItsFolder);
            }
            catch (Exception ex)
            {
                client.Logger.LogWarning($"Event cache '{subfolder}' unavailable, falling back to direct send: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Server-issued id of the active session, or null until registration succeeds.
        /// Narrower than <see cref="FlockClient.CurrentSessionId"/> (which falls back to
        /// the local id): events must never carry an id the server hasn't issued.
        /// </summary>
        public string CurrentSessionId => _session?.ServerSessionId;
        private bool HasActiveSession => _session?.IsActive ?? false;
        public FlockSessionSnapshot CurrentSnapshot => _session?.IsActive == true ? _session.TakeSnapshot() : null;

        public bool HasConsent => _hasConsent;

        public void SetConsent(bool granted)
        {
            // Also when it changes nothing now: an answer that matches the default must survive a later default.
            _consentStore.Save(granted);
            if (granted == _hasConsent)
                return;

            _hasConsent = granted;

            if (granted)
            {
                // Before the event: what a handler of it throws came with consent.
                ForgetCapturedExceptions();
                FlockEvents.InvokeConsentChanged(true);
                Client.Logger.LogInfo("Analytics consent granted");
                // Not after a shutdown: the folder may be a later start's by now.
                if (_launches.IsHoldingItsFolder)
                    _terminationTracker.BeginTracking();
                // Nothing was recorded before consent; this launch's app_open and first_launch are recorded now.
                RecordLaunchEvents();

                if (Client.IsAuthenticated && _config.AutoStartSession && (_session == null || !_session.IsActive))
                    ResumeSessionOnConsentGranted();

                return;
            }

            CancellationTokenSource stopped = ReplaceSending();
            FlockSession session = _session;
            session?.Discard();
            ForgetEndsNotSpooled();
            // This launch's app_open and first_launch were never sent, so they are recorded again if consent comes back.
            if (_launchEventsWaitingForSignIn.Count > 0)
                _launchEventsRecorded = false;
            _launchEventsWaitingForSignIn.Clear();

            // Nothing is collected without consent, a crash marker included.
            _terminationTracker.StopTracking();

            _initialized = false;
            Client.Logger.LogInfo("Analytics consent revoked");

            // The game's own code last: a handler, and what goes on inside a cancel after an await, may give consent again.
            FlockEvents.InvokeConsentChanged(false);
            session?.CancelWhatWaitsForEndedSessions();
            stopped.Cancel();
        }

        // What is sent from here on goes out under a new one; the caller cancels the one returned.
        private static CancellationTokenSource ReplaceSending() => Interlocked.Exchange(ref _sending, new CancellationTokenSource());

        // Fire-and-forget resume: SetConsent is a synchronous API surface (matching every
        // competitor's consent toggle), and StartSessionAsync already swallows registration
        // failures internally, so nothing here can throw uncaught.
        private async void ResumeSessionOnConsentGranted()
        {
            try
            {
                await StartSessionAsync();
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"Resuming session after consent grant failed: {ex.Message}");
            }
        }

        // Local-only: purges the on-disk queue of events not yet delivered to Flock's
        // backend, including crash/log events (gated by consent same as behavioral events —
        // both carry player-identifiable data). Does not touch anything already ingested by
        // the server — there's no backend endpoint that could do that from the client SDK today.
        public void EraseLocalAnalyticsData()
        {
            ForgetCapturedExceptions();
            _eventCache?.Clear();
            _sessionEndCache?.Clear();
            _logEventCache?.Clear();
            _launchEventsWaitingForSignIn.Clear();
            ForgetEndsNotSpooled();
            _launches.EraseEndedLaunches();
            // After the queues are empty, so a flush that starts in between finds nothing old to send.
            CancellationTokenSource stopped = ReplaceSending();
            Client.Logger.LogInfo("Local analytics data erased (queued events + session-end spool + log events)");
            stopped.Cancel();
        }

        // An end the queue could not save is kept here and in the session's record, which a later launch would report.
        private void ForgetEndsNotSpooled()
        {
            _endsNotSpooled.Clear();
            if (!HasActiveSession)
                _session?.ClearPersistedState();
        }

        private bool ConsentGiven()
        {
            if (_hasConsent)
                return true;

            Client.Logger.LogDebug("Analytics consent not granted; call SetConsent(true) to enable tracking");
            return false;
        }

        public async Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            if (!_config.Enabled)
                return;

            string newPlayerId = Client.CurrentPlayerId ?? FlockConstant.DummyUserID;
            int signIn = Client.SignInNumber;

            if (_initialized && _currentPlayerId != newPlayerId)
            {
                Client.Logger.LogInfo($"Player changed ({_currentPlayerId} -> {newPlayerId}), resetting analytics session");

                if (_session != null)
                {
                    if (_session.IsActive)
                    {
                        FlockSessionSnapshot oldSnapshot = _session.End(FlockSessionEndReason.Restarted, FlockSessionEndEvent.PlayerChanged);
                        if (oldSnapshot != null)
                            await DeliverSessionEndAsync(oldSnapshot, cancellationToken);
                    }

                    _session.Reset(FlockSessionEndReason.Restarted);
                }

                _initialized = false;
                _session?.CancelWhatWaitsForEndedSessions();
            }

            if (_initialized)
                return;

            _session = Client.Session;
            if (_session == null)
                return;

            _initialized = true;
            _currentPlayerId = newPlayerId;

            // -= first — a logout with no active session leaves these attached (Reset never ran).
            _session.OnHeartbeat -= HandleHeartbeat;
            _session.OnHeartbeat += HandleHeartbeat;
            _session.OnFlushInterval -= HandleFlushInterval;
            _session.OnFlushInterval += HandleFlushInterval;
            _session.OnSessionPaused -= HandleSessionPaused;
            _session.OnSessionPaused += HandleSessionPaused;
            _session.OnSessionTimedOut -= HandleSessionTimedOut;
            _session.OnSessionTimedOut += HandleSessionTimedOut;
            _session.OnSessionEnded -= HandleSessionEnded;
            _session.OnSessionEnded += HandleSessionEnded;
            _session.OnQuitFlush -= HandleQuitFlush;
            _session.OnQuitFlush += HandleQuitFlush;

            // Before any await: a flush in between would send the placeholder's events, which the server refuses with their batch.
            if (_eventCache != null && Client.IsAuthenticated)
            {
                _eventCache.Rewrite(
                    evt => evt.PlayerId == FlockConstant.DummyUserID, evt => evt.PlayerId = newPlayerId);
            }
            if (Client.IsAuthenticated)
                RecordLaunchEventsWaitingForSignIn(newPlayerId);

            await ReportWhatEndedLaunchesLeftAsync(cancellationToken);

            // Deliver unconfirmed ends from previous runs before a new session registers.
            // When offline, the spool drains on later flush triggers instead.
            if (_sessionEndCache != null && _sessionEndCache.PendingCount > 0 && IsServerReachable())
            {
                Client.Logger.LogInfo($"Delivering {_sessionEndCache.PendingCount} pending session end(s)");
                await FlushSessionEndsAsync(cancellationToken);
            }

            // Not for a sign-in that ended while the earlier launches were reported: nobody would own the session.
            if (_config.AutoStartSession && Client.IsAuthenticated && Client.SignInNumber == signIn)
                await StartSessionAsync(cancellationToken);

            // What was captured before sign-in waits in the log queue until now.
            FlushCacheInBackground();
        }

        // Logout funnel (ClearTokens): session handlers were detached — force a full re-wire on next InitializeAsync.
        internal void HandleAuthCleared()
        {
            _initialized = false;
        }

        /// <summary>A diagnostic saying how many different exceptions were counted rather than reported, past the launch's limit.</summary>
        internal const string ExceptionReportsHeldBackEvent = "exception_reports_held_back";

        // The held-back count goes out at most this often, and whatever is left at quit.
        private const double HeldBackReportIntervalSeconds = 60.0;

        /// <summary>The Flock SDK shuts down: capture stops, what it kept is queued, and the launch's crash marker is cleared.</summary>
        internal void StopForShutdown()
        {
            if (_lifecycle != null)
            {
                _lifecycle.OnTick -= HandleLaunchTick;
                _lifecycle.OnQuit -= HandleLaunchQuit;
                _lifecycle.OnDisabled -= HandleLifecycleDisabled;
                _lifecycle = null;
            }
            StopListeningForExceptions();
            ReportCapturedExceptions(Time.realtimeSinceStartupAsDouble, true);
            // A clean end: a marker left behind would read as a crash to the next Create.
            _terminationTracker.StopTracking();
        }

        /// <summary>Takes the hooks off Unity's static events, which outlive a Play session when domain reload is off.</summary>
        internal void StopListeningForExceptions() => _exceptionCapture?.Stop();

        /// <summary>Every frame: what the capture hooks kept, then the crash marker's heartbeat, which saves their count.</summary>
        internal void HandleLaunchTick()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            ReportCapturedExceptions(now, false);
            _terminationTracker.HandleTick(now);
        }

        // A clean quit: open repeat counts are queued, since no later frame will close them, and the crash marker goes.
        private void HandleLaunchQuit()
        {
            ReportCapturedExceptions(Time.realtimeSinceStartupAsDouble, true);
            _terminationTracker.StopTracking();
        }

        /// <summary>Unity disables the SDK's object at quit after every script's OnApplicationQuit, whose exceptions no frame will take.</summary>
        internal void HandleLifecycleDisabled() => ReportCapturedExceptions(Time.realtimeSinceStartupAsDouble, true);

        // Main thread: what was captured without consent, or before an erase, and the repeats counted then, are never reported.
        private void ForgetCapturedExceptions()
        {
            if (_exceptionCapture == null)
                return;
            while (_exceptionCapture.TryTake(out _))
                _terminationTracker.NoteException();
            _terminationTracker.NoteExceptions(_exceptionCapture.TakeLost());
            _repeatedExceptions.TakeHeldBack();
            _repeatedExceptions.CollectAll(_repeatSummaries);
            _repeatSummaries.Clear();
        }

        /// <summary>Main thread: what the hooks kept goes through the repeat rule into the log queue. Nothing is made when there is nothing to do.</summary>
        internal void ReportCapturedExceptions(double nowSeconds, bool quitting)
        {
            if (_exceptionCapture == null)
                return;

            try
            {
                while (_exceptionCapture.TryTake(out FlockCapturedException captured))
                {
                    // Every occurrence counts toward the next launch's crash report, repeats included.
                    _terminationTracker.NoteException();
                    if (!_hasConsent)
                        continue;
                    string key = FlockRepeatedExceptionCounter.MakeSameFaultKey(captured.Source, captured.Message, captured.StackTrace);
                    if (_repeatedExceptions.ShouldReportNow(key, captured, nowSeconds))
                        EnqueueLog(BuildCapturedException(captured.Message, captured.StackTrace, captured.Source, null));
                }
                int lost = _exceptionCapture.TakeLost();
                _terminationTracker.NoteExceptions(lost);
                _repeatedExceptions.CountHeldBack(lost);

                if (quitting)
                    _repeatedExceptions.CollectAll(_repeatSummaries);
                else
                    _repeatedExceptions.CollectFinished(nowSeconds, _repeatSummaries);
                if (_repeatSummaries.Count > 0)
                {
                    foreach (FlockExceptionRepeatSummary summary in _repeatSummaries)
                        EnqueueLog(BuildCapturedException(summary.Message, summary.StackTrace, summary.Source, summary.Repeats));
                    _repeatSummaries.Clear();
                }

                if (_repeatedExceptions.HeldBack > 0 && (quitting || nowSeconds - _heldBackReportedAt >= HeldBackReportIntervalSeconds))
                {
                    _heldBackReportedAt = nowSeconds;
                    EnqueueLog(BuildLogEvent(LogEventType.Debug, ExceptionReportsHeldBackEvent, extraData: new Dictionary<string, object>
                    {
                        { "held_back_count", _repeatedExceptions.TakeHeldBack() },
                        { "most_different_faults_per_launch", FlockRepeatedExceptionCounter.MostDifferentFaultsPerLaunch }
                    }));
                }
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"A captured exception could not be queued: {ex.Message}");
            }
        }

        // A captured exception; a repeat summary also says how many more times it happened in its window.
        private LogEventRequest BuildCapturedException(string message, string stackTrace, string source, int? repeats)
        {
            Dictionary<string, object> extraData = new Dictionary<string, object> { { "exception_source", source } };
            if (repeats.HasValue)
            {
                extraData["repeat_count"] = repeats.Value;
                extraData["repeat_window_seconds"] = _repeatedExceptions.WindowSeconds;
            }
            return BuildLogEvent(
                LogEventType.Exception,
                message: message,
                errorMessage: message,
                errorTraceback: stackTrace,
                errorTracebackLines: SplitStackTrace(stackTrace),
                extraData: extraData);
        }

        public async Task<string> StartSessionAsync(CancellationToken cancellationToken = default)
        {
            RequireAuth();

            if (!ConsentGiven())
                return null;

            if (_session == null)
            {
                Client.Logger.LogWarning("Analytics is disabled, cannot start session");
                return null;
            }

            bool wasSignedIn = Client.IsAuthenticated;
            // Deliver the previous session's end before the new one registers.
            if (_session.IsActive)
            {
                FlockSessionSnapshot stale = _session.End(FlockSessionEndReason.Restarted);
                if (stale != null)
                    await DeliverSessionEndAsync(stale, cancellationToken);
            }

            // The next session's record replaces the one an unspooled end was kept in, so that end goes out first, the one above included.
            await DeliverEndsNotSpooledAsync(cancellationToken);

            // Consent can be withdrawn, the player signed out, or Flock shut down, while the earlier ends are being sent.
            if (!_hasConsent || Client.HasShutDown || (wasSignedIn && !Client.IsAuthenticated))
                return null;

            string localId = _session.Start(Client.CurrentPlayerId ?? FlockConstant.DummyUserID, Client.SignInNumber);
            _terminationTracker.NoteSessionStarted(localId);

            string serverId = await TryRegisterSessionAsync(cancellationToken);
            return serverId ?? localId;
        }

        private async Task DeliverEndsNotSpooledAsync(CancellationToken cancellationToken)
        {
            if (_endsNotSpooled.Count == 0)
                return;
            CancellationToken stopToken = _sending.Token;
            List<FlockSessionSnapshot> unspooled = _endsNotSpooled;
            _endsNotSpooled = new List<FlockSessionSnapshot>();
            bool queued = false;
            bool failed = false;
            foreach (FlockSessionSnapshot end in unspooled)
            {
                // Erased, or consent withdrawn, while an earlier one was sent.
                if (stopToken.IsCancellationRequested)
                    return;
                if (_sessionEndCache?.Enqueue(end) != null)
                {
                    queued = true;
                    continue;
                }
                // The new session waits for these, so the first that fails leaves the rest for the next time.
                failed = failed || (string.IsNullOrEmpty(end.ServerSessionId) && RegistrationMustWait) || !await TrySendSessionEndAsync(end, cancellationToken);
                if (failed && !stopToken.IsCancellationRequested)
                    _endsNotSpooled.Add(end);
            }
            if (queued)
                await FlushSessionEndsAsync(cancellationToken);
        }

        // Non-fatal registration: on failure the session continues locally and the
        // heartbeat retries until a server id is obtained. Never throws.
        private async Task<string> TryRegisterSessionAsync(CancellationToken cancellationToken = default)
        {
            if (_session == null || !_session.IsActive)
                return null;

            if (!string.IsNullOrEmpty(_session.ServerSessionId))
                return _session.ServerSessionId;

            string localSessionId = _session.SessionId;
            TaskCompletionSource<string> registered = new TaskCompletionSource<string>();
            if (!_registering.TryAdd(localSessionId, registered.Task))
                return null;

            // Cancelled when the session ends or consent is withdrawn. An end queued without a server id registers its session itself.
            CancellationToken sessionToken = _session.SessionToken;
            CancellationToken stopToken = _sending.Token;
            string serverSessionId = null;

            try
            {
                // The session's end stops the next try, never the one on its way: the server may have it already, and its end needs the id.
                using (CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                // Consent withdrawn ends the session first; an erase while it goes on leaves its registration alone.
                using (stopToken.Register(() => { if (!_session.IsActive || _session.SessionId != localSessionId) request.Cancel(); }))
                using (CancellationTokenSource nextTry = CancellationTokenSource.CreateLinkedTokenSource(request.Token, sessionToken))
                    serverSessionId = await PostSessionStartAsync(BuildSessionStartRequest(_session.TakeSnapshot(), WhatEarlierLaunchesLeft()), request.Token, nextTry.Token);
                if (Client.HasShutDown)
                    return null;

                // Adopt the id only if the session didn't rotate or end while the POST was in flight.
                if (_session.IsActive && _session.SessionId == localSessionId)
                {
                    _session.SetServerSessionId(serverSessionId);
                    _terminationTracker.NoteSessionRegistered(serverSessionId);
                    Client.Logger.LogInfo($"Session registered with server: {serverSessionId}");
                    return serverSessionId;
                }

                GiveServerIdToTheEnd(localSessionId, serverSessionId);
                Client.Logger.LogDebug($"Session '{localSessionId}' ended while it was being registered; its end goes to server session '{serverSessionId}'");
                return null;
            }
            catch (OperationCanceledException) when (sessionToken.IsCancellationRequested || stopToken.IsCancellationRequested)
            {
                Client.Logger.LogDebug($"Session '{localSessionId}' was over before its registration was answered");
                return null;
            }
            catch (Exception ex)
            {
                WaitBeforeTheNextRegistration(ex);
                Client.Logger.LogWarning($"Failed to register session with server, continuing locally: {ex.Message}");
                return null;
            }
            finally
            {
                _registering.TryRemove(localSessionId, out _);
                registered.TrySetResult(serverSessionId);
            }
        }

        private const double RegistrationWaitWithoutHeartbeats = 30.0;

        private bool RegistrationMustWait => _clock.Elapsed.TotalSeconds < _nextRegistrationAt;

        private void WaitBeforeTheNextRegistration(Exception failure)
        {
            if (!MayHaveMadeASession(failure))
                return;
            // Heartbeats may be turned off, with an interval of 0.
            double shortest = _config.HeartbeatIntervalSeconds > 0f ? _config.HeartbeatIntervalSeconds : RegistrationWaitWithoutHeartbeats;
            _registrationWaitSeconds = Math.Min(Math.Max(_registrationWaitSeconds, shortest) * 2.0, Math.Max(MaxFlushWaitSeconds, shortest));
            _nextRegistrationAt = _clock.Elapsed.TotalSeconds + _registrationWaitSeconds;
        }

        // The id a registration still on its way brings for this session; null when none is, or it brought none.
        private async Task<string> IdOnItsWayAsync(string localSessionId, CancellationToken cancellationToken)
        {
            if (!_registering.TryGetValue(localSessionId, out Task<string> registration))
                return null;
            if (!await FlockWaiting.FinishedBeforeGivenUpAsync(registration, cancellationToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread))
                throw new OperationCanceledException(cancellationToken);
            return await registration.ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
        }

        // Every kept copy of an end whose session was registered after it ended, so none of them registers it a second time.
        private void GiveServerIdToTheEnd(string localSessionId, string serverSessionId)
        {
            _sessionEndCache?.RewriteWhileSending(
                record => record.SessionId == localSessionId && string.IsNullOrEmpty(record.ServerSessionId),
                record => record.ServerSessionId = serverSessionId);
            foreach (FlockSessionSnapshot end in _endsNotSpooled)
            {
                if (end.SessionId != localSessionId || !string.IsNullOrEmpty(end.ServerSessionId))
                    continue;
                end.ServerSessionId = serverSessionId;
                _session.KeepServerIdInTheRecord(end);
            }
        }

        // The events, log entries and session ends earlier launches left unsent here; null when there are none.
        private SessionPending WhatEarlierLaunchesLeft()
        {
            DateTime? oldest = null;
            int Count<T>(IEventCache<T> cache, long savedBefore) where T : class
            {
                if (cache == null || cache.PendingCount == 0)
                    return 0;
                int count = cache.CountSavedBefore(savedBefore, out DateTime? oldestHere);
                if (oldest == null || oldestHere < oldest)
                    oldest = oldestHere ?? oldest;
                return count;
            }

            SessionPending pending = new SessionPending
            {
                Events = Count(_eventCache, _launchStamp),
                LogEvents = Count(_logEventCache, _launchStamp),
                // Every end is a session this one does not cover, an earlier launch's recovered just now included.
                SessionEnds = Count(_sessionEndCache, long.MaxValue)
            };
            if (pending.Events + pending.LogEvents + pending.SessionEnds == 0)
                return null;
            pending.OldestAt = oldest?.ToString("o");
            return pending;
        }

        // A request the server never received, or refused, registered nothing.
        private static bool MayHaveMadeASession(Exception failure)
            => !(failure is FlockException sent && (sent.Hint == FlockErrorHints.CouldNotReachTheServer || (sent.StatusCode >= 400 && sent.StatusCode < 500)));

        private SessionStartRequest BuildSessionStartRequest(FlockSessionSnapshot snapshot, SessionPending pending = null)
        {
            return new SessionStartRequest
            {
                // Snapshots persisted by older SDK versions carry no player id.
                PlayerId = snapshot.PlayerId ?? Client.CurrentPlayerId ?? FlockConstant.DummyUserID,
                Platform = snapshot.DeviceInfo?.Platform,
                DeviceType = snapshot.DeviceInfo?.DeviceType,
                GameVersionId = Client.GameVersionId,
                StartedAt = snapshot.StartTimeUtc.ToString("o"),
                SdkVersion = snapshot.DeviceInfo?.SdkVersion,
                Pending = pending
            };
        }

        // Throws on failure; shared by live registration and spool recovery. Not sent again after an answer that never came: the server makes a session each time.
        private async Task<string> PostSessionStartAsync(SessionStartRequest request, CancellationToken cancellationToken, CancellationToken nextTryToken)
        {
            SessionStartResponse response = await ExecuteAsync(
                () => FlockHttpClient.PostAsync<SessionStartResponse>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.AnalyticsSessions}",
                    request, Client.GetBaseHeaders(), cancellationToken),
                "Start session", nextTryToken, idempotent: false).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);

            if (response == null || string.IsNullOrEmpty(response.SessionId))
                throw new FlockNetworkException("The server's answer to the session registration has no session id") { Hint = FlockErrorHints.NotFlocksAnswer };

            _registrationWaitSeconds = 0.0;
            _nextRegistrationAt = 0.0;
            return response.SessionId;
        }

        public async Task EndSessionAsync(CancellationToken cancellationToken = default)
        {
            if (_session == null || !_session.IsActive)
            {
                Client.Logger.LogWarning("No active session to end");
                return;
            }

            FlockSessionSnapshot snapshot = _session.End(FlockSessionEndReason.Manual);
            if (snapshot != null)
                await DeliverSessionEndAsync(snapshot, cancellationToken);
        }

        public void RecordScreenView(string screenName)
        {
            if (!ConsentGiven())
                return;

            // The session decides what counts; this only tells the developer why one did not.
            if (string.IsNullOrWhiteSpace(screenName))
            {
                Client.Logger.LogWarning("Screen view not counted: a screen view needs the screen's name.");
                return;
            }

            RecordDefaultEvent(FlockDefaultEvents.ScreenView, FlockDefaultEvents.ScreenCategory,
                new Dictionary<string, object> { { "screen_name", screenName } });

            if (_session == null || !_session.IsActive)
                return;
            _session.RecordScreenView(screenName);

            Client.Logger.LogDebug($"Screen view recorded: {screenName}");
        }

        /// <summary>The longest event name the server can store; a longer one fails every event sent with it.</summary>
        public const int MaxEventNameLength = 200;

        /// <summary>The longest event category the server can store; a longer one fails every event sent with it.</summary>
        public const int MaxEventCategoryLength = 100;

        /// <summary>Reserved: the server records this event itself when a session starts.</summary>
        public const string ReservedSessionStartedEvent = "session_started";

        // The old diagnostics names wrote to Diagnostics while reading like gameplay analytics.
        internal const string ObsoleteDiagnosticsMessage =
            "It writes to Diagnostics, never to the Game Metrics dashboards (a gameplay event is TrackEvent). Renamed to ";

        public bool TrackEvent(
            string eventName,
            Dictionary<string, object> properties = null,
            string eventCategory = null)
        {
            if (!ConsentGiven())
                return false;

            string refusal = WhyEventCannotBeRecorded(eventName, eventCategory);
            if (refusal != null)
            {
                Client.Logger.LogWarning($"Track event refused: {refusal}");
                return false;
            }

            // Written to JSON before this returns, so a dictionary the game changes afterwards is not what is sent.
            AnalyticsEventRequest request = new AnalyticsEventRequest
            {
                PlayerId = Client.CurrentPlayerId ?? FlockConstant.DummyUserID,
                EventName = eventName,
                EventCategory = eventCategory,
                SessionId = CurrentSessionId,
                Timestamp = DateTime.UtcNow.ToString("o"),
                // A copy: the flock_ parameters are added to it, never to the game's own dictionary.
                Properties = properties != null ? new Dictionary<string, object>(properties) : new Dictionary<string, object>()
            };

            try
            {
                EnsureSerializable(request, eventName);
            }
            catch (FlockValidationException ex)
            {
                Client.Logger.LogWarning($"Track event refused: {ex.Message}");
                return false;
            }

            return QueueOrSendOnce(request, CurrentSessionNumber);
        }

        // Queued on disk; with no queue, or a write that failed, sent once while someone is signed in. Every event gets the flock_ parameters.
        private bool QueueOrSendOnce(AnalyticsEventRequest request, int? sessionNumber, FlockDeviceInfo device = null)
        {
            FlockDefaultEvents.AddParameters(request.Properties, device ?? _launchDevice, sessionNumber, _launchCulture);
            string eventName = request.EventName;
            if (_eventCache?.Enqueue(request) != null)
            {
                Client.Logger.LogDebug($"Event queued: {eventName}");
                return true;
            }

            // Not queued; with nobody signed in the server would refuse it, so it is dropped.
            if (string.IsNullOrEmpty(Client.CurrentPlayerId))
            {
                if (_eventCache != null)
                    Client.Logger.LogWarning($"Event '{eventName}' dropped: the event queue could not save it, and with nobody signed in it cannot be sent.");
                else
                    Client.Logger.LogDebug($"Event '{eventName}' dropped: nobody is signed in and the event queue is off (CacheFailedEvents).");
                return false;
            }
            SendEventOnceInBackground(request);
            return true;
        }

        // The session_end event, for the player whose session it was; quietly nothing without consent. True once recorded.
        private bool RecordSessionEndEvent(FlockSessionSnapshot snapshot, string reason)
        {
            if (!_hasConsent || !_config.SendDefaultEvents || snapshot == null || snapshot.EndEventRecorded)
                return false;

            string playerId = snapshot.PlayerId ?? Client.CurrentPlayerId ?? FlockConstant.DummyUserID;
            // The session's own device and versions: a session recovered after an update ran on the older build.
            return QueueOrSendOnce(FlockSessionEndEvent.Build(snapshot, reason, playerId), snapshot.SessionNumber, snapshot.DeviceInfo);
        }

        // Why the server would store an event wrongly or fail its whole batch; null when it can be recorded.
        private static string WhyEventCannotBeRecorded(string eventName, string eventCategory)
        {
            if (string.IsNullOrWhiteSpace(eventName))
                return "an event needs a name.";
            if (eventName.Length > MaxEventNameLength || (eventCategory?.Length ?? 0) > MaxEventCategoryLength)
                return $"its name has {eventName.Length} characters and its category {eventCategory?.Length ?? 0}, and the server stores at most {MaxEventNameLength} and {MaxEventCategoryLength}. Name: '{eventName.Substring(0, Math.Min(eventName.Length, MaxEventNameLength))}'.";
            if (string.Equals(eventName, ReservedSessionStartedEvent, StringComparison.Ordinal))
                return $"'{ReservedSessionStartedEvent}' is reserved; the server records it when a session starts.";
            if (FlockDefaultEvents.IsTheSdks(eventName))
                return $"'{eventName}' is reserved; the SDK records it itself (Send Default Events). Give the game's own event another name.";
            return null;
        }

        // Sent once, never retried: an ambiguous failure may already be stored, and a second copy would count twice.
        private async void SendEventOnceInBackground(AnalyticsEventRequest request)
        {
            // Read before consent is, as in TryFlush.
            CancellationToken stopToken = _sending.Token;
            if (!_hasConsent)
                return;
            try
            {
                await PostEventsAsync(new List<AnalyticsEventRequest> { request }, false, stopToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"Event '{request.EventName}' could not be queued or sent: {ex.Message}");
            }
        }
        public void LogDiagnosticException(
            Exception exception,
            Dictionary<string, object> errorData = null,
            Dictionary<string, object> extraData = null)
        {
            if (exception == null)
                return;

            // A game's exception type may throw from its own getters; a report must not throw back at the game.
            LogDiagnosticException(FlockExceptionText.MessageOf(exception), FlockExceptionText.StackTraceOf(exception), errorData, extraData);
        }

        public void LogDiagnosticException(
            string message,
            string stackTrace,
            Dictionary<string, object> errorData = null,
            Dictionary<string, object> extraData = null)
        {
            LogEventRequest request = BuildLogEvent(
                LogEventType.Exception,
                message: message,
                errorMessage: message,
                errorTraceback: stackTrace,
                errorTracebackLines: SplitStackTrace(stackTrace),
                errorData: errorData,
                extraData: extraData);

            EnqueueLog(request);
        }

        public void LogDiagnosticError(
            string message,
            string logicalExpression = null,
            string errorCode = null,
            string errorMessage = null,
            Dictionary<string, object> errorData = null,
            Dictionary<string, object> extraData = null)
        {
            LogEventRequest request = BuildLogEvent(
                LogEventType.LogicError,
                message: message,
                logicalExpression: logicalExpression,
                errorCode: errorCode,
                errorMessage: errorMessage,
                errorData: errorData,
                extraData: extraData);

            EnqueueLog(request);
        }

        public void LogDiagnosticEvent(string message,
            Dictionary<string, object> extraData = null)
        {
            LogEventRequest request = BuildLogEvent(
                LogEventType.Debug,
                message: message,
                logicalExpression: null,
                errorCode: null,
                errorMessage: null,
                errorData: null,
                extraData: extraData);

            EnqueueLog(request);
        }

        [Obsolete(ObsoleteDiagnosticsMessage + "LogDiagnosticException.")]
        public void LogException(Exception exception, Dictionary<string, object> errorData = null, Dictionary<string, object> extraData = null)
            => LogDiagnosticException(exception, errorData, extraData);

        [Obsolete(ObsoleteDiagnosticsMessage + "LogDiagnosticException.")]
        public void LogException(string message, string stackTrace, Dictionary<string, object> errorData = null, Dictionary<string, object> extraData = null)
            => LogDiagnosticException(message, stackTrace, errorData, extraData);

        [Obsolete(ObsoleteDiagnosticsMessage + "LogDiagnosticError.")]
        public void LogError(string message, string logicalExpression = null, string errorCode = null, string errorMessage = null,
            Dictionary<string, object> errorData = null, Dictionary<string, object> extraData = null)
            => LogDiagnosticError(message, logicalExpression, errorCode, errorMessage, errorData, extraData);

        [Obsolete(ObsoleteDiagnosticsMessage + "LogDiagnosticEvent.")]
        public void LogEvent(string message, Dictionary<string, object> extraData = null)
            => LogDiagnosticEvent(message, extraData);

        private LogEventRequest BuildLogEvent(
            LogEventType type,
            string message,
            string logicalExpression = null,
            string errorCode = null,
            string errorMessage = null,
            string errorTraceback = null,
            List<string> errorTracebackLines = null,
            Dictionary<string, object> errorData = null,
            Dictionary<string, object> extraData = null)
        {
            return new LogEventRequest
            {
                Message = message ?? string.Empty,
                Timestamp = DateTime.UtcNow.ToString("o"),
                Data = new LogEventDataSchema
                {
                    Type = type,
                    // The ID, as the request's X-Game-Version-ID header: the server stores the header's and falls back to this.
                    GameVersion = Client.InitConfig.GameVersionId,
                    LogicalExpression = logicalExpression,
                    ErrorMessage = errorMessage,
                    ErrorCode = errorCode,
                    ErrorData = errorData,
                    ErrorTraceback = errorTraceback,
                    ErrorTracebackLines = errorTracebackLines,
                    ExtraData = extraData
                }
            };
        }

        private static List<string> SplitStackTrace(string stackTrace)
        {
            if (string.IsNullOrEmpty(stackTrace))
                return null;

            string[] lines = stackTrace.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            return new List<string>(lines);
        }

        /// <summary>The most entries a launch sends at once past a queue that could not keep them; log events are metered, and a disk that refuses every write must not turn each entry into a request.</summary>
        internal const int MostSentPastAFailedQueue = 100;
        private int _sentPastAFailedQueue;

        // Queued, and delivered on the flush triggers (interval/pause/end/login). With no queue (CacheFailedEvents off, or a
        // launch holding no folder) it is sent at once, and a failure loses it. With a queue that could not keep it (a disk
        // refusing the write) it is sent at once too, up to MostSentPastAFailedQueue a launch, and dropped past that. Never throws.
        private void EnqueueLog(LogEventRequest request)
        {
            if (!ConsentGiven())
                return;

            if (!TryKeepWritable(request))
                return;
            if (_logEventCache == null)
            {
                SendLogEventAtOnce(request);
                return;
            }
            if (_logEventCache.Enqueue(request) != null)
            {
                Client.Logger.LogDebug("Log event queued");
                return;
            }
            if (_sentPastAFailedQueue >= MostSentPastAFailedQueue)
            {
                if (_sentPastAFailedQueue == MostSentPastAFailedQueue)
                    Client.Logger.LogWarning($"Log event '{request.Message}' dropped: the queue cannot keep entries and {MostSentPastAFailedQueue} were already sent past it this launch, the most a launch sends that way. Later ones this launch are dropped.");
                _sentPastAFailedQueue++;
                return;
            }
            _sentPastAFailedQueue++;
            SendLogEventAtOnce(request);
        }

        // A diagnostics call never throws into the game: data JSON cannot hold is left out, and the entry still goes.
        private bool TryKeepWritable(LogEventRequest request)
        {
            try
            {
                EnsureSerializable(request, "log_event");
                return true;
            }
            catch (FlockValidationException ex)
            {
                Client.Logger.LogWarning($"Log event '{request.Message}': its extra and error data were left out, since {ex.Message}");
                request.Data.ExtraData = null;
                request.Data.ErrorData = null;
            }
            try
            {
                EnsureSerializable(request, "log_event");
                return true;
            }
            catch (FlockValidationException ex)
            {
                Client.Logger.LogWarning($"Log event dropped: {ex.Message}");
                return false;
            }
        }

        private async void SendLogEventAtOnce(LogEventRequest request)
        {
            // Read before consent is, as in TryFlush.
            CancellationToken stopToken = _sending.Token;
            if (!_hasConsent)
                return;
            try
            {
                await SendLogEventsAsync(new List<LogEventRequest> { request }, stopToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
                Client.Logger.LogDebug("Log event sent (nothing queues it)");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"Log event '{request.Message}' could not be sent, and nothing queues it: {ex.Message}");
            }
        }

        private Task SendLogEventsAsync(IReadOnlyList<LogEventRequest> requests, CancellationToken cancellationToken)
        {
            // Server expects { "events": [...] }, not a bare array.
            LogEventsRequest payload = new LogEventsRequest
            {
                Events = requests as List<LogEventRequest> ?? new List<LogEventRequest>(requests)
            };

            return ExecuteWithoutResultAsync(
                async () =>
                {
                    await FlockHttpClient.PostAsync(
                        $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.LogEvent}",
                        payload, Client.GetBaseHeaders(), cancellationToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
                    _logEventCache?.Delivered(requests);
                },
                "Log events (batch)", cancellationToken);
        }
        // Catches non-serializable values (Unity objects, circular refs)
        private static void EnsureSerializable(object payload, string label)
        {
            try
            {
                JsonConvert.SerializeObject(payload);
            }
            catch (Exception ex)
            {
                throw new FlockValidationException($"'{label}' has parameters that cannot be written as JSON: {ex.Message}", ex) { Hint = "Pass plain values: numbers, strings, booleans, and lists and dictionaries of them." };
            }
        }
        private Task SendEventsAsync(
            IReadOnlyList<AnalyticsEventRequest> events,
            CancellationToken cancellationToken)
        {
            return PostEventsAsync(events, true, cancellationToken);
        }

        private Task PostEventsAsync(IReadOnlyList<AnalyticsEventRequest> events, bool idempotent, CancellationToken cancellationToken)
        {
            // Server expects { "events": [...] }, not a bare array.
            AnalyticsEventsRequest payload = new AnalyticsEventsRequest
            {
                Events = events as List<AnalyticsEventRequest> ?? new List<AnalyticsEventRequest>(events)
            };

            return ExecuteWithoutResultAsync(
                async () =>
                {
                    await FlockHttpClient.PostAsync(
                        $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.AnalyticsEvents}",
                        payload, Client.GetBaseHeaders(), cancellationToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
                    _eventCache?.Delivered(events);
                },
                "Track events", cancellationToken, idempotent);
        }

        // Drains every cache the provider owns. Each cache flushes to its own endpoint —
        // analytics events to /v1/analytics/events, log events to /v1/log_event — but the
        // trigger is unified so a single online-event empties both.
        // async void is intentional fire-and-forget; try/catch is non-negotiable because
        // any escaping exception would land at the SynchronizationContext root unhandled.
        // Off WebGL a flush resumes on any thread, as it touches no Unity API; WebGL has only the main thread (FlockWaiting).
        private async void FlushCacheInBackground()
        {
            try
            {
                CancellationToken token = _session?.SessionToken ?? CancellationToken.None;
                await FlushAllAsync(token, false).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"Background flush failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Awaitable drain of everything queued (session ends, events, logs) to the server
        /// now, instead of waiting for the next flush trigger. The one real await in the
        /// tracking surface — resolves when the send attempts finish, a flush already
        /// running included. Transient failures keep records queued for a later flush; never throws.
        /// The result counts what this call sent and what the server refused for good.
        /// </summary>
        public async Task<FlockFlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            FlushPass pass = await FlushAllAsync(cancellationToken, true).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
            return pass.Result;
        }

        /// <summary>One pass over the queues: what it sent and refused, and which queues it drained at all.</summary>
        private struct FlushPass
        {
            public FlockFlushResult Result;
            public bool SessionEndsDrained;
            public bool EventsDrained;
            public bool LogEventsDrained;

            public bool AnythingDrained => SessionEndsDrained || EventsDrained || LogEventsDrained;
        }

        /// <summary>One queue's part of a pass: whether it was drained at all, and what that sent and refused.</summary>
        private struct QueueDrain
        {
            public bool Drained;
            public FlockFlushResult Result;
        }

        private async Task<FlushPass> FlushAllAsync(CancellationToken token, bool waitForRunningFlushes)
        {
            FlushPass pass = new FlushPass { Result = FlockFlushResult.Nothing };
            // Session ends first: rare, small, and the most important record — the quit
            // time budget must not be spent draining a large event backlog before them.
            QueueDrain ends = await TryFlush(_sessionEndCache, SendSessionEndsAsync, token, waitForRunningFlushes).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
            pass.SessionEndsDrained = ends.Drained;
            pass.Result = pass.Result.Plus(ends.Result);
            // Gameplay events wait for a signed-in player: a pre-sign-in placeholder is refused (404) with its whole batch.
            if (Client.IsAuthenticated)
            {
                QueueDrain events = await TryFlush(_eventCache, SendEventsAsync, token, waitForRunningFlushes).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
                pass.EventsDrained = events.Drained;
                pass.Result = pass.Result.Plus(events.Result);
            }
            QueueDrain logs = await TryFlush(_logEventCache, SendLogEventsAsync, token, waitForRunningFlushes).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
            pass.LogEventsDrained = logs.Drained;
            pass.Result = pass.Result.Plus(logs.Result);
            EndTheFlushWaitAfterADelivery(pass);
            return pass;
        }

        private async Task<QueueDrain> TryFlush<T>(
            IEventCache<T> cache,
            Func<IReadOnlyList<T>, CancellationToken, Task> sender,
            CancellationToken token,
            bool waitForARunningFlush = false) where T : class
        {
            QueueDrain drain = new QueueDrain { Drained = false, Result = FlockFlushResult.Nothing };
            // Read before consent is, so a withdrawal in between is seen by one of the two.
            CancellationToken stopToken = _sending.Token;
            // Egress is consent-gated too - withdrawal stops transmission, not just collection. Gated here and
            // not in FlushAllAsync because session ends also flush directly. Nothing is deleted (decisions.md 5).
            if (!_hasConsent)
                return drain;

            if (cache == null || cache.PendingCount == 0)
                return drain;

            drain.Drained = true;
            try
            {
                using (CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(token, stopToken))
                    drain.Result = await cache.FlushAsync(sender, either.Token, waitForARunningFlush).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Client.Logger.LogDebug($"Cache flush deferred: {ex.Message}");
            }
            return drain;
        }

        public async Task RecordTransactionAsync(
            double amount,
            string currencyCode = "USD",
            string shopItemId = null,
            int quantity = 1,
            string transactionType = "purchase",
            string status = "completed",
            string paymentProvider = null,
            string externalTransactionId = null,
            string currencyId = null,
            CancellationToken cancellationToken = default)
        {
            AnalyticsTransactionRequest request = new AnalyticsTransactionRequest
            {
                Amount = amount,
                CurrencyCode = currencyCode,
                CurrencyId = currencyId,
                ShopItemId = shopItemId,
                Quantity = quantity,
                TransactionType = transactionType,
                Status = status,
                PaymentProvider = paymentProvider,
                ExternalTransactionId = externalTransactionId
            };
            
            await RecordTransactionAsync(request, cancellationToken);
        }

        /// <summary>
        /// Records a monetary transaction. <b>Requires an authenticated session</b> — unlike
        /// <see cref="TrackEvent"/> this is sent immediately and is not queued, so pre-auth
        /// calls will fail with a 401 from the server. Call after a successful
        /// <see cref="FlockAuthProvider"/> login.
        /// </summary>
        public async Task RecordTransactionAsync(
            AnalyticsTransactionRequest request,
            CancellationToken cancellationToken = default)
        {
            RequireAuth();

            if (request.Amount < 0)
                throw new FlockValidationException(Invariant($"The transaction amount is below zero: {request.Amount}")) { Hint = "Pass an amount of zero or more." };

            if (string.IsNullOrEmpty(request.PlayerId))
                request.PlayerId = Client.CurrentPlayerId ??FlockConstant.DummyUserID;
            if (string.IsNullOrEmpty(request.SessionId))
                request.SessionId = CurrentSessionId;
            if (string.IsNullOrEmpty(request.CreatedAt))
                request.CreatedAt = DateTime.UtcNow.ToString("o");

            await ExecuteWithoutResultAsync(
                () => FlockHttpClient.PostAsync(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.AnalyticsTransactions}",
                    request, Client.GetBaseHeaders(), cancellationToken),
                // Sent like a purchase: a transaction the server may already hold is never sent again (only 408 and 429 are),
                // or its revenue would count twice.
                "Record transaction", cancellationToken, idempotent: false);

            Client.Logger.LogDebug(Invariant($"Transaction recorded: {request.Amount} {request.CurrencyCode}"));
        }

        /// <summary>The longest the periodic flush waits, however long the server has been failing.</summary>
        internal const double MaxFlushWaitSeconds = 900.0;

        // The periodic flush waits longer each time it meets a failure the server answered, doubling up to MaxFlushWaitSeconds,
        // so an outage is not met with a request every interval from every player; a delivery, or an empty queue, brings it back.
        private readonly object _flushWaitLock = new object();
        private double _flushWaitSeconds;
        private double _nextIntervalFlushAt;

        internal double FlushWaitSecondsForTesting
        {
            get { lock (_flushWaitLock) return _flushWaitSeconds; }
        }

        private void HandleFlushInterval()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            lock (_flushWaitLock)
            {
                if (now < _nextIntervalFlushAt)
                    return;
            }
            FlushOnTheIntervalInBackground(now);
        }

        private async void FlushOnTheIntervalInBackground(double startedAt)
        {
            try
            {
                await FlushOnTheIntervalAsync(startedAt).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"Background flush failed: {ex.Message}");
            }
        }

        internal int PendingAnalyticsEventCountForTesting => _eventCache?.PendingCount ?? 0;

        /// <summary>The periodic flush, then the wait before the next one, from what it met.</summary>
        internal async Task FlushOnTheIntervalAsync(double startedAt)
        {
            FlushPass pass = default;
            try
            {
                CancellationToken token = _session?.SessionToken ?? CancellationToken.None;
                pass = await FlushAllAsync(token, false).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
            }
            catch (OperationCanceledException)
            {
            }
            UpdateFlushWait(startedAt, pass);
        }

        // Whatever started the flush: the server takes entries again, or nothing waits.
        private void EndTheFlushWaitAfterADelivery(FlushPass pass)
        {
            if (!pass.AnythingDrained || AnyEnded(pass, FlockDrainEnding.StoppedAnswered) || AnyEnded(pass, FlockDrainEnding.StoppedUnanswered)
                || (pass.Result.Sent == 0 && AnythingQueued))
                return;
            lock (_flushWaitLock)
            {
                _flushWaitSeconds = 0.0;
                _nextIntervalFlushAt = 0.0;
            }
        }

        private bool AnythingQueued => (_sessionEndCache?.PendingCount ?? 0) + (_eventCache?.PendingCount ?? 0) + (_logEventCache?.PendingCount ?? 0) > 0;

        // Only a queue this pass drained says anything about the server now: one it skipped (the events queue with nobody
        // signed in) keeps the ending of an older drain, which must not stretch the wait pass after pass.
        private bool AnyEnded(FlushPass pass, FlockDrainEnding ending)
            => (pass.SessionEndsDrained && Ended(_sessionEndCache, ending))
                || (pass.EventsDrained && Ended(_eventCache, ending))
                || (pass.LogEventsDrained && Ended(_logEventCache, ending));

        private void UpdateFlushWait(double startedAt, FlushPass pass)
        {
            bool answered = AnyEnded(pass, FlockDrainEnding.StoppedAnswered);
            bool unanswered = AnyEnded(pass, FlockDrainEnding.StoppedUnanswered);
            bool stillQueued = AnythingQueued;
            double interval = _config.EventBufferFlushIntervalSeconds;
            lock (_flushWaitLock)
            {
                if (!stillQueued || (pass.AnythingDrained && !answered && !unanswered))
                    _flushWaitSeconds = 0.0;
                // An unanswered failure spent nothing on the server, and a pass that drained nothing learnt nothing: the wait stays.
                else if (answered)
                    _flushWaitSeconds = Math.Min(Math.Max(_flushWaitSeconds, interval) * 2.0, Math.Max(MaxFlushWaitSeconds, interval));
                _nextIntervalFlushAt = startedAt + _flushWaitSeconds;
            }
        }

        private static bool Ended<T>(IEventCache<T> cache, FlockDrainEnding ending) where T : class
            => cache != null && cache.PendingCount > 0 && cache.LastDrainEnding == ending;

        private void HandleSessionPaused()
        {
            FlushCacheInBackground();
        }

        private async void HandleHeartbeat()
        {
            if (!HasActiveSession || string.IsNullOrEmpty(Client.CurrentPlayerId))
                return;

            if (_heartbeatInFlight)
                return;

            if (!IsServerReachable())
                return;

            FlushCacheInBackground();

            _heartbeatInFlight = true;

            try
            {
                // Heal a failed startup registration; the heartbeat records no event, the Game Metrics dashboards are the game's.
                if (string.IsNullOrEmpty(_session.ServerSessionId) && !RegistrationMustWait)
                    await TryRegisterSessionAsync();
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"Heartbeat session registration failed: {ex.Message}");
            }
            finally
            {
                _heartbeatInFlight = false;
            }
        }

        // Sole spool entry point — fired synchronously from inside FlockSession.End() for
        // every end path, including logout (ClearTokens -> Reset), before the live marker
        // is cleared. A logout end delivers on the next login's drain.
        private void HandleSessionEnded(FlockSessionSnapshot snapshot)
        {
            _stopsTheLatestEnd = _sending.Token;
            // The launch goes on after a session ends, and its crash marker with it; only a clean quit or shutdown clears it.
            _terminationTracker.NoteSessionEnded();

            // Recorded whatever happens to the end itself; the session marks a record it keeps, so no launch records it again.
            if (RecordSessionEndEvent(snapshot, _session.EndingReason))
                _session.ReportEndEventRecorded();

            if (_sessionEndCache == null)
                return;

            // A null handle means it never reached disk - say so, or End() clears the marker and the session is gone.
            string handle = _sessionEndCache.Enqueue(snapshot);
            if (string.IsNullOrEmpty(handle))
            {
                Client.Logger.LogError($"Session end {snapshot.SessionId} was NOT spooled — trying again before the next session starts, else on the next launch.");
                _session.ReportEndSpoolFailed();
                _endsNotSpooled.Add(snapshot);
                return;
            }

            Client.Logger.LogDebug($"Session end spooled: {snapshot.SessionId}");
        }

        // Once per launch, before this launch's session starts: the crash marker and the open session of every launch
        // that ended, each reported once. A launch whose records could not be queued keeps its folder for a later launch.
        private async Task ReportWhatEndedLaunchesLeftAsync(CancellationToken cancellationToken)
        {
            // Handed over before the first await, so a second initialization reports none of them again.
            List<FlockEndedLaunch> endedLaunches = _launches.TakeEndedLaunches();
            CancellationToken stopToken = _sending.Token;
            foreach (FlockEndedLaunch ended in endedLaunches)
            {
                // Erased while an earlier one was being reported.
                if (stopToken.IsCancellationRequested && _hasConsent)
                {
                    ended.Erase();
                    continue;
                }
                bool reported = EmitSurvivingTermination(ended.TerminationMarkerPath);
                reported &= await RecoverOrphanedSessionAsync(ended.SessionStatePath, cancellationToken);
                if (reported)
                    ended.DeleteEverything();
                else
                    ended.Dispose();
            }
        }

        // Returns false when the end could not reach the spool, so the ended launch is kept for a later one.
        private async Task<bool> RecoverOrphanedSessionAsync(string sessionStatePath, CancellationToken cancellationToken)
        {
            FlockSessionSnapshot orphaned = FlockSession.ReadOrphanedSession(sessionStatePath, Client.Logger, _config.BounceThresholdSeconds);
            if (orphaned == null)
                return true;

            if (_sessionEndCache == null)
            {
                FlockSession.DeleteRecord(sessionStatePath, Client.Logger);
                RecordSessionEndEvent(orphaned, FlockSessionEndEvent.UnexpectedExit);
                await TrySendSessionEndAsync(orphaned, cancellationToken);
                return true;
            }

            // Spooled before the record is deleted — deleting first loses the session if the write fails.
            if (_sessionEndCache.Enqueue(orphaned) == null)
            {
                Client.Logger.LogWarning($"Could not spool the end of orphaned session '{orphaned.SessionId}'; keeping it for the next launch");
                return false;
            }
            FlockSession.DeleteRecord(sessionStatePath, Client.Logger);
            RecordSessionEndEvent(orphaned, FlockSessionEndEvent.UnexpectedExit);
            Client.Logger.LogDebug($"Orphaned session end spooled: {orphaned.SessionId}");
            return true;
        }

        // An ended launch's marker is a crash: reported under Diagnostics (type debug), false when kept for a later launch.
        private bool EmitSurvivingTermination(string markerPath)
        {
            FlockTerminationMarker marker = FlockTerminationTracker.ReadMarker(markerPath, Client.Logger);
            if (marker == null)
                return true;

            // No consent means the data must be discarded: drop the marker instead of retrying.
            if (!_hasConsent)
            {
                FlockTerminationTracker.DeleteMarker(markerPath, Client.Logger);
                return true;
            }

            string classification = FlockTerminationTracker.Classify(marker);
            Dictionary<string, object> details = new Dictionary<string, object>
            {
                { "classification", classification },
                { "last_alive_at", marker.LastAliveUtc.ToString("o") },
                { "unhandled_exception_count", marker.ExceptionCount }
            };
            // The ended launch's own versions, which a marker from before 1.86.0 does not hold.
            if (!string.IsNullOrEmpty(marker.AppVersion))
                details["app_version"] = marker.AppVersion;
            if (!string.IsNullOrEmpty(marker.SdkVersion))
                details["sdk_version"] = marker.SdkVersion;
            // The server's id when the session registered, else the local one; left out when no session was running.
            string previousSessionId = string.IsNullOrEmpty(marker.ServerSessionId) ? marker.SessionId : marker.ServerSessionId;
            if (!string.IsNullOrEmpty(previousSessionId))
                details["previous_session_id"] = previousSessionId;
            LogEventRequest report = BuildLogEvent(LogEventType.Debug, FlockTerminationTracker.EventName, extraData: details);

            // With no queue it is sent at once, as every log event is then, and the marker goes after it was handed over.
            if (_logEventCache == null)
            {
                SendLogEventAtOnce(report);
                FlockTerminationTracker.DeleteMarker(markerPath, Client.Logger);
                return true;
            }
            string handle = _logEventCache.Enqueue(report);
            if (handle != null)
            {
                // Deleted only after the durable enqueue — a failed write retries next launch.
                FlockTerminationTracker.DeleteMarker(markerPath, Client.Logger);
                string during = string.IsNullOrEmpty(marker.SessionId) ? "with no session running" : $"during session {marker.SessionId}";
                Client.Logger.LogInfo($"Previous run terminated dirty ({classification}) {during}; app_termination queued under Diagnostics");
                return true;
            }

            Client.Logger.LogWarning("app_termination enqueue failed; marker kept for retry next launch");
            return false;
        }

        // Quit path: the end is already spooled by HandleSessionEnded. Best-effort delivery
        // within the timeout; the next launch drains whatever didn't finish.
        private async void HandleQuitFlush(FlockSessionSnapshot snapshot)
        {
            try
            {
                using (CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                {
                    await FlushAllAsync(cts.Token, false).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);

                    if (_sessionEndCache == null && !_stopsTheLatestEnd.IsCancellationRequested)
                        await TrySendSessionEndAsync(snapshot, cts.Token).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"End session on quit failed: {ex.Message}");
            }
        }

        private async void HandleSessionTimedOut(FlockSessionSnapshot snapshot)
        {
            try
            {
                await DeliverSessionEndAsync(snapshot, CancellationToken.None);
                await StartSessionAsync();
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"Session timeout rotation failed: {ex.Message}");
            }
        }

        // Awaited delivery attempt for an end that HandleSessionEnded already spooled.
        // Falls back to a one-shot send when the spool is unavailable.
        private async Task DeliverSessionEndAsync(FlockSessionSnapshot snapshot, CancellationToken cancellationToken)
        {
            if (snapshot == null)
                return;

            if (_sessionEndCache == null)
            {
                if (!_stopsTheLatestEnd.IsCancellationRequested)
                    await TrySendSessionEndAsync(snapshot, cancellationToken);
                return;
            }

            await FlushSessionEndsAsync(cancellationToken);
        }

        private Task FlushSessionEndsAsync(CancellationToken cancellationToken)
        {
            return TryFlush(_sessionEndCache, SendSessionEndsAsync, cancellationToken);
        }

        // Spool sender. A record without a server id was never registered — register it
        // first (the POST accepts a historical started_at) and rewrite the spooled file so
        // a retry can't register twice. Permanent rejections are logged and skipped so the
        // batch can clear; transient failures propagate so the cache defers the batch.
        private async Task SendSessionEndsAsync(
            IReadOnlyList<FlockSessionSnapshot> batch,
            CancellationToken cancellationToken)
        {
            HashSet<string> deliveredSessionIds = new HashSet<string>();

            foreach (FlockSessionSnapshot snapshot in batch)
            {
                // A quit and a crash recovery can both spool the same session. The batch is
                // ordered oldest-first and the older record is the accurate one (the quit
                // record precedes its heartbeat-stale recovery copy), so later ones are skipped.
                if (!deliveredSessionIds.Add(snapshot.SessionId))
                {
                    Client.Logger.LogDebug($"Skipping duplicate spooled end: {snapshot.SessionId}");
                    continue;
                }

                try
                {
                    string serverSessionId = snapshot.ServerSessionId;
                    bool registeredNow = string.IsNullOrEmpty(serverSessionId);
                    if (registeredNow)
                        serverSessionId = await IdOnItsWayAsync(snapshot.SessionId, cancellationToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
                    if (string.IsNullOrEmpty(serverSessionId))
                    {
                        // Left in the queue: the server may have the last one asked for, and would make another.
                        if (RegistrationMustWait)
                            throw new OperationCanceledException("The next session registration waits after the last one.");
                        try
                        {
                            serverSessionId = await PostSessionStartAsync(
                                BuildSessionStartRequest(snapshot), cancellationToken, cancellationToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
                        }
                        catch (FlockException ex) when (!FlockNetworkException.IsPermanentStatus(ex.StatusCode))
                        {
                            WaitBeforeTheNextRegistration(ex);
                            throw;
                        }

                        string localSessionId = snapshot.SessionId;
                        // This batch is being sent, so a plain rewrite would skip the record and a retry would register the session again.
                        _sessionEndCache.RewriteWhileSending(
                            record => record.SessionId == localSessionId && string.IsNullOrEmpty(record.ServerSessionId),
                            record => record.ServerSessionId = serverSessionId);

                        Client.Logger.LogInfo($"Spooled session registered with server: {localSessionId} -> {serverSessionId}");
                    }

                    await EndSpooledSessionAsync(serverSessionId, snapshot, registeredNow, cancellationToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (FlockValidationException ex)
                {
                    Client.Logger.LogWarning($"Session end for '{snapshot.SessionId}' dropped (validation): {ex.Message}");
                }
                catch (FlockNetworkException ex) when (FlockNetworkException.IsPermanentStatus(ex.StatusCode) && !ex.IsAboutTheGameVersion && !ex.IsAboutTheAddress)
                {
                    Client.Logger.LogWarning($"Session end for '{snapshot.SessionId}' rejected by server (HTTP {ex.StatusCode}), dropping");
                }
            }
        }

        // The server saves a session just after answering its registration (184 ms measured), so the end of one registered a moment ago
        // may read as not found: it is sent again after each of these waits before the not found counts.
        internal static TimeSpan[] NewSessionSavedWithin = { TimeSpan.FromSeconds(0.25), TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) };

        private async Task EndSpooledSessionAsync(string serverSessionId, FlockSessionSnapshot snapshot, bool registeredNow, CancellationToken cancellationToken)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await PatchSessionEndAsync(serverSessionId, snapshot, cancellationToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
                    return;
                }
                catch (FlockNetworkException notSavedYet) when (registeredNow && notSavedYet.StatusCode == 404 && attempt < NewSessionSavedWithin.Length)
                {
                    Client.Logger.LogDebug($"Session '{serverSessionId}' is not saved yet, ending it again");
                    await FlockWaiting.DelayAsync(NewSessionSavedWithin[attempt], cancellationToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
                }
            }
        }

        // One-shot best-effort send, used only when the spool is unavailable. Never throws; false when it is worth another try.
        private async Task<bool> TrySendSessionEndAsync(
            FlockSessionSnapshot snapshot,
            CancellationToken cancellationToken = default)
        {
            CancellationToken stopToken = _sending.Token;
            // Sends one end directly, bypassing the caches, so it needs its own consent gate.
            if (!_hasConsent)
                return false;

            try
            {
                using (CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopToken))
                {
                    // The server does not know a session that was never registered.
                    bool registeredNow = string.IsNullOrEmpty(snapshot.ServerSessionId);
                    if (registeredNow)
                        snapshot.ServerSessionId = await IdOnItsWayAsync(snapshot.SessionId, either.Token)
                            ?? await PostSessionStartAsync(BuildSessionStartRequest(snapshot), either.Token, either.Token);
                    await EndSpooledSessionAsync(snapshot.ServerSessionId, snapshot, registeredNow, either.Token);
                }
                return true;
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                Client.Logger.LogWarning($"Failed to end session on server: {ex.Message}");
                // Refused for good, it would be refused again.
                return ex is FlockException refused && FlockNetworkException.IsPermanentStatus(refused.StatusCode)
                    && !refused.IsAboutTheGameVersion && !refused.IsAboutTheAddress;
            }
        }

        // Throws on failure; shared by the spool sender and the one-shot path.
        private async Task PatchSessionEndAsync(
            string sessionId,
            FlockSessionSnapshot snapshot,
            CancellationToken cancellationToken)
        {
            SessionEndRequest request = new SessionEndRequest
            {
                DurationSeconds = FlockSessionEndEvent.WholeSeconds(snapshot.DurationSeconds),
                ScreensViewed = snapshot.ScreensViewed,
                IsBounce = snapshot.IsBounce,
                EndedAt = (snapshot.EndTimeUtc ?? DateTime.UtcNow).ToString("o")
            };

            await ExecuteWithoutResultAsync(
                () => FlockHttpClient.PatchAsync(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.AnalyticsSessionById(sessionId)}",
                    request, Client.GetBaseHeaders(), cancellationToken),
                "End session", cancellationToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread);

            Client.Logger.LogInfo($"Session ended on server: {sessionId}");
        }

        private void RequireAuth()
        {
            if (!Client.IsAuthenticated)
                Client.Logger.LogError("Player must be authenticated for analytics");
        }
    }
}
