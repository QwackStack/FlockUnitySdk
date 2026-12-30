using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Flock.Logging;
using Newtonsoft.Json;
using UnityEngine;
using static System.FormattableString;

namespace Flock.Analytics
{
    internal class FlockSession
    {
        private const string PrefKeySessionNumber = "flock_session_number";
        /// <summary>Whether a session was ever started on this device.</summary>
        internal static bool HasRunBefore => PlayerPrefs.HasKey(PrefKeySessionNumber);
        // The name list is saved on every heartbeat, so it is capped;
        // ScreensViewed keeps the full count.
        private const int MaxTrackedScreenNames = 100;

        private readonly IFlockLogger _logger;
        private readonly FlockAnalyticsConfig _config;
        private readonly FlockBehaviour _behaviour;
        // The live-session record, in this launch's own folder.
        private readonly string _stateFilePath;

        private bool _active;
        private float _totalPauseDuration;
        private int _pauseCount;
        private float _lastHeartbeatTime;
        private float _lastFlushTime;

        private int _frameCount;
        private float _fpsAccumulator;
        private float _fpsSampleTimer;
        private float _fpsMin;
        private float _fpsMax;
        private float _fpsSum;
        private int _fpsSampleCount;

        private int _screensViewed;
        private readonly List<string> _screenNames = new List<string>();

        private CancellationTokenSource _sessionCts;
        // Of sessions that are over, until CancelWhatWaitsForEndedSessions.
        private readonly List<CancellationTokenSource> _endedSessions = new List<CancellationTokenSource>();

        private bool _isPaused;
        private float _pausedAtRealtime;
        private string _playerId;

        internal string SessionId { get; private set; }
        internal string ServerSessionId { get; private set; }
        /// <summary>The client's sign-in this session started under; its registration answers for that sign-in even after a player switch.</summary>
        internal int StartedUnderSignIn { get; private set; }
        internal DateTime StartTimeUtc { get; private set; }
        internal DateTime? EndTimeUtc { get; private set; }
        internal float StartRealtimeSinceStartup { get; private set; }
        internal float EndRealtimeSinceStartup { get; private set; }
        internal int SessionNumber { get; private set; }
        internal FlockDeviceInfo DeviceInfo { get; private set; }

        internal bool IsActive => _active;

        /// <summary>Why the session that is ending ended, as the session_end event names it; set before OnSessionEnded runs.</summary>
        internal string EndingReason { get; private set; }

        internal float ElapsedSeconds
        {
            get
            {
                float raw = _active
                    ? Time.realtimeSinceStartup - StartRealtimeSinceStartup
                    : EndRealtimeSinceStartup - StartRealtimeSinceStartup;

                return raw - FinalizedPauseDuration;
            }
        }

        internal float FinalizedPauseDuration
        {
            get
            {
                if (_isPaused)
                    return _totalPauseDuration + (Time.realtimeSinceStartup - _pausedAtRealtime);
                return _totalPauseDuration;
            }
        }

        internal int PauseCount => _pauseCount;
        internal int ScreensViewed => _screensViewed;

        internal CancellationToken SessionToken => _sessionCts?.Token ?? CancellationToken.None;

        internal float AverageFps => _fpsSampleCount > 0 ? _fpsSum / _fpsSampleCount : 0f;
        internal float MinFps => _fpsSampleCount > 0 ? _fpsMin : 0f;
        internal float MaxFps => _fpsSampleCount > 0 ? _fpsMax : 0f;

        internal event Action OnHeartbeat;
        internal event Action OnFlushInterval;
        internal event Action OnSessionPaused;
        internal event Action<FlockSessionSnapshot> OnSessionTimedOut;
        // Fired synchronously from inside End() for every end path (including logout via
        // Reset); handlers must persist the snapshot before returning.
        internal event Action<FlockSessionSnapshot> OnSessionEnded;

        // Set from inside OnSessionEnded when the handler could not persist the end durably.
        private bool _endSpoolFailed;
        // Set from inside OnSessionEnded when the session_end event was recorded.
        private bool _endEventRecorded;
        // The live record is saved once the session outlasts the bounce threshold, so a recovered one is judged on that.
        private bool _savedPastBounceThreshold;

        /// <summary>Called by the end handler when spooling failed, so End() keeps the live marker.</summary>
        internal void ReportEndSpoolFailed() => _endSpoolFailed = true;

        /// <summary>Called by the end handler once the session_end event is recorded, so a record left behind says so.</summary>
        internal void ReportEndEventRecorded() => _endEventRecorded = true;
        // Quit-only: requests a best-effort delivery attempt before the process dies.
        internal event Action<FlockSessionSnapshot> OnQuitFlush;

        internal FlockSession(FlockAnalyticsConfig config, IFlockLogger logger, string stateFilePath)
        {
            _config = config;
            _logger = logger;
            _stateFilePath = stateFilePath;
            _behaviour = FlockBehaviour.Instance;
        }

        // Reads the live-session record a launch that has ended left, whatever this launch's own settings say.
        internal static FlockSessionSnapshot ReadOrphanedSession(string stateFilePath, IFlockLogger logger, float bounceThresholdSeconds = 0f)
        {
            string json;
            try
            {
                if (!File.Exists(stateFilePath))
                    return null;
                json = File.ReadAllText(stateFilePath);
            }
            catch (Exception ex)
            {
                logger.LogWarning($"Failed to recover orphaned session: {ex.Message}");
                return null;
            }

            try
            {
                FlockSessionSnapshot recovered = JsonConvert.DeserializeObject<FlockSessionSnapshot>(json);
                if (recovered != null && recovered.IsActive)
                {
                    // Not deleted here: the caller spools the end durably, then deletes.
                    recovered.IsActive = false;
                    // A session that ended, kept because its end could not be queued, has its own end time and bounce.
                    if (!recovered.EndTimeUtc.HasValue)
                    {
                        recovered.EndTimeUtc = recovered.LastHeartbeatUtc ?? recovered.StartTimeUtc;
                        // Its length is what the last saved record held, so a bounce is judged on that.
                        recovered.IsBounce = recovered.DurationSeconds < bounceThresholdSeconds;
                    }
                    logger.LogWarning($"Recovering orphaned session: {recovered.SessionId}");
                    return recovered;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning($"Failed to recover orphaned session: {ex.Message}");
            }

            // Corrupt or non-active payload — delete it so it can't poison future launches.
            DeleteRecord(stateFilePath, logger);
            return null;
        }

        internal string Start(string playerId, int signInNumber)
        {
            if (_active)
            {
                // The end is spooled via OnSessionEnded; callers should still End() and
                // deliver explicitly so the send is awaited.
                _logger.LogWarning("Session already active, ending previous session before starting new one");
                End(FlockSessionEndReason.Restarted);
                // A game's handler for that end may have started another.
                Discard();
            }

            _playerId = playerId;
            SessionId = Guid.NewGuid().ToString();
            ServerSessionId = null;
            StartedUnderSignIn = signInNumber;
            StartTimeUtc = DateTime.UtcNow;
            EndTimeUtc = null;
            StartRealtimeSinceStartup = Time.realtimeSinceStartup;
            EndRealtimeSinceStartup = 0f;

            _active = true;
            _isPaused = false;
            _pausedAtRealtime = 0f;
            _totalPauseDuration = 0f;
            _pauseCount = 0;
            _lastHeartbeatTime = Time.realtimeSinceStartup;
            _lastFlushTime = Time.realtimeSinceStartup;
            _savedPastBounceThreshold = false;

            _frameCount = 0;
            _fpsAccumulator = 0f;
            _fpsSampleTimer = 0f;
            _fpsMin = float.MaxValue;
            _fpsMax = 0f;
            _fpsSum = 0f;
            _fpsSampleCount = 0;

            _screensViewed = 0;
            _screenNames.Clear();

            _sessionCts = new CancellationTokenSource();

            SessionNumber = PlayerPrefs.GetInt(PrefKeySessionNumber, 0) + 1;
            PlayerPrefs.SetInt(PrefKeySessionNumber, SessionNumber);
            PlayerPrefs.Save();

            DeviceInfo = FlockDeviceInfo.Capture();

            Subscribe();
            SaveState();

            _logger.LogInfo($"Session started: {SessionId} (#{SessionNumber})");

            FlockEvents.InvokeSessionStarted(SessionId);

            string startedId = SessionId;
            CancelWhatWaitsForEndedSessions();
            return startedId;
        }

        internal void SetServerSessionId(string serverSessionId)
        {
            ServerSessionId = serverSessionId;
            // Persist immediately so a crash can't strand a registered session without its id.
            SaveState();
        }

        internal FlockSessionSnapshot End(FlockSessionEndReason reason, string endingReason = null)
        {
            FlockSessionSnapshot snapshot = EndLeavingTheCancel(reason, endingReason);
            CancelWhatWaitsForEndedSessions();
            return snapshot;
        }

        private FlockSessionSnapshot EndLeavingTheCancel(FlockSessionEndReason reason, string endingReason = null)
        {
            if (!_active)
            {
                _logger.LogWarning("No active session to end");
                return null;
            }

            _endedSessions.Add(_sessionCts);
            _sessionCts = null;

            FinalizePause();

            _active = false;
            EndTimeUtc = DateTime.UtcNow;
            EndRealtimeSinceStartup = Time.realtimeSinceStartup;

            Unsubscribe();

            FlockSessionSnapshot snapshot = TakeSnapshot();
            snapshot.IsBounce = snapshot.DurationSeconds < _config.BounceThresholdSeconds;
            EndingReason = endingReason ?? FlockSessionEndEvent.ReasonName(reason);

            // Spool-before-clear: only drop the live marker once the handler says it persisted the end.
            _endSpoolFailed = false;
            _endEventRecorded = false;
            OnSessionEnded?.Invoke(snapshot);

            // Before the delete: a record that outlives it (a failed spool, a failed delete) must not get a second event.
            if (_endEventRecorded || _endSpoolFailed)
                KeepTheEndInTheRecord(snapshot, _endEventRecorded);

            if (_endSpoolFailed)
                _logger.LogError($"Session end {SessionId} was not spooled — keeping the live marker for next-launch recovery.");
            else
                ClearPersistedState();

            _logger.LogInfo(Invariant($"Session ended: {SessionId} | Duration: {snapshot.DurationSeconds:F1}s | Screens: {snapshot.ScreensViewed} | Pauses: {snapshot.PauseCount} | AvgFPS: {snapshot.AverageFps:F0}{(snapshot.IsBounce ? " [BOUNCE]" : "")}"));

            FlockEvents.InvokeSessionEnded(new FlockSessionEndedArgs(snapshot, reason));

            return snapshot;
        }

        // Stops the session locally without spooling/sending a final record — unlike End(), this does not invoke
        // OnSessionEnded, and leaves CancelWhatWaitsForEndedSessions to the caller.
        internal void Discard()
        {
            if (!_active)
                return;

            _endedSessions.Add(_sessionCts);
            _sessionCts = null;

            FinalizePause();

            _active = false;
            EndTimeUtc = DateTime.UtcNow;
            EndRealtimeSinceStartup = Time.realtimeSinceStartup;

            Unsubscribe();
            ClearPersistedState();

            _logger.LogInfo($"Session discarded: {SessionId}");
        }

        /// <summary>Stops what still waits for a session that is over. Called last: a game waiting for StartSessionAsync goes on inside the cancel, and may do anything.</summary>
        internal void CancelWhatWaitsForEndedSessions()
        {
            CancellationTokenSource[] ended = _endedSessions.ToArray();
            _endedSessions.Clear();
            foreach (CancellationTokenSource session in ended)
            {
                session.Cancel();
                session.Dispose();
            }
        }

        // Leaves CancelWhatWaitsForEndedSessions to the caller.
        internal void Reset(FlockSessionEndReason reason)
        {
            if (_active)
                EndLeavingTheCancel(reason);
            // A game's handler for that end may have started another; ending it too could start one more.
            Discard();

            Unsubscribe();
            OnHeartbeat = null;
            OnFlushInterval = null;
            OnSessionPaused = null;
            OnSessionTimedOut = null;
            OnSessionEnded = null;
            OnQuitFlush = null;
        }

        internal void RecordScreenView(string screenName)
        {
            if (!_active || string.IsNullOrWhiteSpace(screenName))
                return;

            _screensViewed++;
            if (_screenNames.Count < MaxTrackedScreenNames)
            {
                _screenNames.Add(screenName);
                if (_screenNames.Count == MaxTrackedScreenNames)
                    _logger.LogDebug($"Screen name list reached cap ({MaxTrackedScreenNames}); further names are dropped, ScreensViewed keeps counting");
            }
        }

        internal FlockSessionSnapshot TakeSnapshot()
        {
            return new FlockSessionSnapshot
            {
                SessionId = SessionId,
                ServerSessionId = ServerSessionId,
                PlayerId = _playerId,
                SessionNumber = SessionNumber,
                StartTimeUtc = StartTimeUtc,
                EndTimeUtc = EndTimeUtc,
                LastHeartbeatUtc = DateTime.UtcNow,
                DurationSeconds = ElapsedSeconds,
                TotalPauseDurationSeconds = FinalizedPauseDuration,
                PauseCount = _pauseCount,
                ScreensViewed = _screensViewed,
                ScreenNames = new List<string>(_screenNames),
                AverageFps = AverageFps,
                MinFps = MinFps,
                MaxFps = MaxFps,
                DeviceInfo = DeviceInfo,
                IsActive = _active,
                IsBounce = false,
                IsFirstSession = SessionNumber == 1
            };
        }

        private void Subscribe()
        {
            if (_behaviour == null)
            {
                _logger.LogWarning("FlockBehaviour unavailable; session lifecycle events (tick/pause/quit) will not fire");
                return;
            }

            _behaviour.OnTick += HandleTick;
            _behaviour.OnAppBackgrounded += HandleAppBackgrounded;
            _behaviour.OnQuit += HandleQuit;
        }

        private void Unsubscribe()
        {
            // Not IsAvailable — that is false during quit, exactly when detaching must still work.
            if (_behaviour == null)
                return;

            _behaviour.OnTick -= HandleTick;
            _behaviour.OnAppBackgrounded -= HandleAppBackgrounded;
            _behaviour.OnQuit -= HandleQuit;
        }



        internal void HandleTick()
        {
            if (!_active || _isPaused)
                return;

            if (!_savedPastBounceThreshold && ElapsedSeconds >= _config.BounceThresholdSeconds)
            {
                _savedPastBounceThreshold = true;
                SaveState();
            }

            float dt = Time.unscaledDeltaTime;

            if (_config.TrackFps)
            {
                _frameCount++;
                _fpsAccumulator += dt;
                _fpsSampleTimer += dt;

                if (_fpsSampleTimer >= _config.FpsSampleIntervalSeconds && _fpsAccumulator > 0f)
                {
                    float currentFps = _frameCount / _fpsAccumulator;
                    _fpsSum += currentFps;
                    _fpsSampleCount++;

                    if (currentFps < _fpsMin) _fpsMin = currentFps;
                    if (currentFps > _fpsMax) _fpsMax = currentFps;

                    _frameCount = 0;
                    _fpsAccumulator = 0f;
                    _fpsSampleTimer = 0f;
                }
            }

            if (_config.HeartbeatIntervalSeconds > 0f)
            {
                float now = Time.realtimeSinceStartup;
                if (now - _lastHeartbeatTime >= _config.HeartbeatIntervalSeconds)
                {
                    _lastHeartbeatTime = now;
                    SaveState();
                    OnHeartbeat?.Invoke();
                }
            }

            if (_config.EventBufferFlushIntervalSeconds > 0f)
            {
                float now = Time.realtimeSinceStartup;
                if (now - _lastFlushTime >= _config.EventBufferFlushIntervalSeconds)
                {
                    _lastFlushTime = now;
                    OnFlushInterval?.Invoke();
                }
            }
        }

        private void HandleAppBackgrounded(bool isBackgrounded)
        {
            if (!_active)
                return;

            if (isBackgrounded)
            {
                _pauseCount++;
                _isPaused = true;
                _pausedAtRealtime = Time.realtimeSinceStartup;
                SaveState();
                OnSessionPaused?.Invoke();
                FlockEvents.InvokeSessionPaused();
                _logger.LogDebug($"Session backgrounded: {SessionId}");
            }
            else
            {
                if (!_isPaused)
                    return;

                float pausedDuration = Time.realtimeSinceStartup - _pausedAtRealtime;

                if (pausedDuration >= _config.SessionTimeoutSeconds)
                {
                    _logger.LogInfo(Invariant($"Session timed out: {pausedDuration:F0}s in the background, the timeout is {_config.SessionTimeoutSeconds:F0}s. A new session starts."));

                    FlockSessionSnapshot snapshot = End(FlockSessionEndReason.Timeout);
                    if (snapshot != null)
                        OnSessionTimedOut?.Invoke(snapshot);
                }
                else
                {
                    FinalizePause();
                    _isPaused = false;
                    _logger.LogDebug($"Session resumed: {SessionId}");
                    FlockEvents.InvokeSessionResumed();
                }
            }
        }

        private void HandleQuit()
        {
            if (!_active || !_config.AutoEndSessionOnQuit)
                return;

            // End() spools the snapshot (OnSessionEnded) and clears the live marker; the
            // quit flush is just the last-chance network attempt.
            FlockSessionSnapshot snapshot = End(FlockSessionEndReason.Quit);
            if (snapshot == null)
                return;

            OnQuitFlush?.Invoke(snapshot);

            _logger.LogInfo(Invariant($"Session ending on quit: {SessionId} | Duration: {snapshot.DurationSeconds:F1}s"));
        }

     
        private void FinalizePause()
        {
            if (_isPaused)
            {
                _totalPauseDuration += Time.realtimeSinceStartup - _pausedAtRealtime;
                _isPaused = false;
                _pausedAtRealtime = 0f;
            }
        }

        private void SaveState()
        {
            // No record path: a launch holding no folder keeps nothing on disk.
            if (!_config.PersistSessionOnDisk || !_active || string.IsNullOrEmpty(_stateFilePath))
                return;

            try
            {
                FlockSessionSnapshot snapshot = TakeSnapshot();
                FlockTemporaryFiles.Save(_stateFilePath, JsonConvert.SerializeObject(snapshot));
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to persist session state: {ex.Message}");
            }
        }

        /// <summary>Saves an end that was not queued in the record again, once the server has given its session an id, so a later launch does not register it a second time.</summary>
        internal void KeepServerIdInTheRecord(FlockSessionSnapshot ended)
        {
            if (!_active && ended.SessionId == SessionId)
                KeepTheEndInTheRecord(ended, _endEventRecorded);
        }

        // The record, kept recoverable, as the session ended and whether its event was recorded; nothing when the session is not kept on disk.
        private void KeepTheEndInTheRecord(FlockSessionSnapshot ended, bool endEventRecorded)
        {
            if (!_config.PersistSessionOnDisk || string.IsNullOrEmpty(_stateFilePath) || !File.Exists(_stateFilePath))
                return;

            try
            {
                FlockSessionSnapshot record = JsonConvert.DeserializeObject<FlockSessionSnapshot>(JsonConvert.SerializeObject(ended));
                record.IsActive = true;
                record.EndEventRecorded = endEventRecorded;
                FlockTemporaryFiles.Save(_stateFilePath, JsonConvert.SerializeObject(record));
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to keep the session's end in its record: {ex.Message}");
            }
        }

        internal void ClearPersistedState() => DeleteRecord(_stateFilePath, _logger);

        internal static void DeleteRecord(string stateFilePath, IFlockLogger logger)
        {
            try
            {
                if (File.Exists(stateFilePath))
                    FlockSavedFiles.Delete(stateFilePath);
            }
            catch (Exception ex)
            {
                // A record that survives is recovered by a later launch.
                logger.LogWarning($"Failed to clear persisted session state: {ex.Message}");
            }
        }
    }
}
