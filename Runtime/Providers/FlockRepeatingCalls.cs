using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Flock.Exceptions;
using Newtonsoft.Json;
using static System.FormattableString;

namespace Flock.Providers
{
    /// <summary>Every call the SDK repeats (a web checkout's outcome, search checks, heartbeats, party refreshes): one request at a time each, at a jittered interval, for the sign-in it started under. Held by the client and run on the game's frames.</summary>
    internal sealed class FlockRepeatingCalls
    {
        // A call asked for before its interval waits this long after its last request, so one that is always asked for goes once a second at most.
        internal static readonly TimeSpan ShortestWait = TimeSpan.FromSeconds(1);
        // The same for a call that hears updates: one party refresh is three requests, and the server allows a player 120 reads a minute, heartbeats included.
        internal static readonly TimeSpan ShortestWaitBetweenReads = TimeSpan.FromSeconds(2);

        private static readonly Random SharedRandom = new Random();
        private static readonly object SharedRandomLock = new object();

        private readonly FlockClient _client;
        private readonly Func<double> _nextRoll;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<FlockRepeatingCall> _calls = new List<FlockRepeatingCall>();
        // Reused every frame, so sending what is due allocates nothing while nothing is.
        private readonly List<FlockRepeatingCall> _due = new List<FlockRepeatingCall>();

        /// <param name="nextRoll">A number from 0 to 1 for each wait's jitter; null uses a shared random source.</param>
        internal FlockRepeatingCalls(FlockClient client, Func<double> nextRoll = null)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _nextRoll = nextRoll ?? NextSharedRoll;
        }

        internal int CurrentSignInNumber => _client.SignInNumber;

        /// <summary>Whether a call that hears the server's live updates runs.</summary>
        internal bool AnyHearsUpdates
        {
            get
            {
                foreach (FlockRepeatingCall call in _calls)
                {
                    if (call.Hears != null && call.IsRunning)
                        return true;
                }
                return false;
            }
        }

        /// <summary>Sends every call this update concerns as soon as it may go; a null update concerns them all.</summary>
        internal void SendThoseThatHear(LiveUpdateRecord update)
        {
            foreach (FlockRepeatingCall call in _calls)
            {
                if (call.Hears != null && call.IsRunning && call.Hears(update))
                    SendSoon(call);
            }
        }

        /// <summary>Sends the call without waiting for its interval; after the answer on its way when there is one, as that may be older than what changed.</summary>
        internal void SendSoon(FlockRepeatingCall call)
        {
            call.OwesARead = true;
            if (call.IsWaitingForAnswer)
                call.IsAskedAgain = true;
            else
                call.DueAt = Later(_clock.Elapsed, call.NotBefore);
        }

        private static TimeSpan Later(TimeSpan one, TimeSpan other) => one > other ? one : other;

        /// <summary>Starts repeating <paramref name="send"/> one jittered interval from now, under the current sign-in; refused while a call of that name runs.</summary>
        /// <param name="useAnswer">Gets each answer, never one that arrives after the call stopped or its sign-in ended.</param>
        /// <param name="stoppedByFailure">Gets the failure that ended the call: anything but no answer, a 5xx, 408, 429 or an unreadable answer.</param>
        internal FlockRepeatingCall Start<T>(
            string name,
            TimeSpan interval,
            Func<CancellationToken, Task<T>> send,
            Action<T> useAnswer,
            Action<Exception> stoppedByFailure)
        {
            if (string.IsNullOrEmpty(name))
                throw new ArgumentException("A repeating call needs a name", nameof(name));
            if (interval <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(interval), "A repeating call needs an interval above zero");
            if (send == null)
                throw new ArgumentNullException(nameof(send));

            foreach (FlockRepeatingCall running in _calls)
            {
                if (running.Name == name && running.IsRunning)
                    throw new InvalidOperationException($"The repeating call '{name}' is already running");
            }

            FlockRepeatingCall call = new FlockRepeatingCall(this, name, CurrentSignInNumber, interval);
            call.SendOnce = () => SendOnceAsync(call, send, useAnswer, stoppedByFailure);
            call.DueAt = _clock.Elapsed + Jittered(interval);
            _calls.Add(call);
            return call;
        }

        /// <summary>Sends every call that is due and not waiting for an answer; run once a frame.</summary>
        internal void SendThoseDue()
        {
            if (_calls.Count == 0)
                return;

            TimeSpan now = _clock.Elapsed;
            foreach (FlockRepeatingCall call in _calls)
            {
                if (!call.IsWaitingForAnswer && now >= call.DueAt)
                    _due.Add(call);
            }

            // Decided as each one goes, so a call stopped (or a sign-out) by a handler of one sent just before it sends nothing.
            foreach (FlockRepeatingCall call in _due)
            {
                // Stopped, or its sign-in ended: it sends nothing more.
                if (!call.IsRunning)
                {
                    _calls.Remove(call);
                    continue;
                }
                _ = call.SendOnce();
            }
            _due.Clear();
        }

        /// <summary>Stops every call: Flock shutting down, or the game quitting.</summary>
        internal void StopAll()
        {
            foreach (FlockRepeatingCall call in _calls)
                call.Stop();
            _calls.Clear();
        }

        /// <summary>The wait before a call's next request: its interval, from three quarters to one and a quarter of it.</summary>
        internal static TimeSpan JitteredWait(TimeSpan interval, double roll)
        {
            double fraction = 0.75 + (roll * 0.5);
            return TimeSpan.FromTicks((long)(interval.Ticks * fraction));
        }

        private TimeSpan Jittered(TimeSpan interval) => JitteredWait(interval, _nextRoll());

        private static double NextSharedRoll()
        {
            lock (SharedRandomLock)
                return SharedRandom.NextDouble();
        }

        // Never faults: everything it can throw is caught, so nothing reaches the unobserved-task handler.
        private async Task SendOnceAsync<T>(
            FlockRepeatingCall call,
            Func<CancellationToken, Task<T>> send,
            Action<T> useAnswer,
            Action<Exception> stoppedByFailure)
        {
            call.IsWaitingForAnswer = true;
            call.NotBefore = _clock.Elapsed + (call.Hears == null ? ShortestWait : ShortestWaitBetweenReads);
            TimeSpan wait = Jittered(call.Interval);
            bool answered = false;
            try
            {
                T answer = await send(call.Cancellation);
                // Stopped, or its sign-in ended, while the answer was on its way.
                if (!call.IsRunning)
                    return;
                answered = true;
                call.OwesARead = call.IsAskedAgain;
                HandOver(call, useAnswer, answer);
            }
            catch (Exception failure)
            {
                // A failure that lands after the call ended says nothing to anyone.
                if (!call.IsRunning)
                    return;
                if (IsWorthAnotherTry(failure))
                {
                    TimeSpan? retryAfter = (failure as FlockNetworkException)?.RetryAfter;
                    if (retryAfter.HasValue)
                    {
                        call.NotBefore = _clock.Elapsed + retryAfter.Value;
                        if (retryAfter.Value > wait)
                            wait = retryAfter.Value;
                    }
                    _client.Logger.LogDebug(Invariant($"{call.Name} failed, trying again in {wait.TotalSeconds:0.#} s: {failure.Message}"));
                    return;
                }
                call.Stop();
                HandOver(call, stoppedByFailure, failure);
            }
            finally
            {
                call.IsWaitingForAnswer = false;
                call.DueAt = _clock.Elapsed + wait;
                bool askedAgain = call.IsAskedAgain;
                call.IsAskedAgain = false;
                if (answered && askedAgain)
                    SendSoon(call);
            }
        }

        // No answer, a server error, a timeout, a limit or a page that is not the server's can pass; anything else is the server's word on this call.
        private static bool IsWorthAnotherTry(Exception failure)
        {
            if (failure is FlockSerializationException)
                return true;
            if (failure is FlockNetworkException network)
                return !FlockNetworkException.IsPermanentStatus(network.StatusCode);
            return false;
        }

        // A handler the game hangs off an answer must not end the call or reach the task scheduler.
        private void HandOver<T>(FlockRepeatingCall call, Action<T> handler, T value)
        {
            if (handler == null)
                return;
            try
            {
                handler(value);
            }
            catch (Exception ex)
            {
                _client.Logger.LogError($"{call.Name}: a handler of its answer threw", ex);
            }
        }
    }

    /// <summary>One call the SDK repeats. <see cref="Stop"/> ends it, and nothing it was waiting for is used afterwards.</summary>
    internal sealed class FlockRepeatingCall
    {
        private readonly FlockRepeatingCalls _owner;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private bool _stopped;

        internal FlockRepeatingCall(FlockRepeatingCalls owner, string name, int signInNumber, TimeSpan interval)
        {
            _owner = owner;
            Name = name;
            SignInNumber = signInNumber;
            Interval = interval;
        }

        internal string Name { get; }
        internal int SignInNumber { get; }
        internal TimeSpan Interval { get; }
        internal TimeSpan DueAt { get; set; }
        internal TimeSpan NotBefore { get; set; }
        internal bool IsAskedAgain { get; set; }

        /// <summary>Asked for by <see cref="FlockRepeatingCalls.SendSoon"/> and not answered since; whoever stops the call hands it on.</summary>
        internal bool OwesARead { get; set; }

        /// <summary>Which of the server's live updates this call's answer would show; null hears none. It gets null when any update may have been missed.</summary>
        internal Func<LiveUpdateRecord, bool> Hears { get; set; }

        internal bool IsWaitingForAnswer { get; set; }
        internal Func<Task> SendOnce { get; set; }
        internal CancellationToken Cancellation => _cancellation.Token;

        /// <summary>False once stopped, or once the sign-in it started under has ended.</summary>
        internal bool IsRunning => !_stopped && SignInNumber == _owner.CurrentSignInNumber;

        internal void Stop()
        {
            if (_stopped)
                return;
            _stopped = true;
            _cancellation.Cancel();
        }
    }

    // Beside the calls that hear it, as they ship in a build without multiplayer too.
    /// <summary>Says what changed, never what it now looks like.</summary>
    internal sealed class LiveUpdateRecord
    {
        internal const string PartyChanges = "party.";
        internal const string TicketChanges = "ticket.";
        internal const string SessionChanges = "session.";
        internal const string SessionSeated = "session.seated";

        [JsonProperty("type")]
        public string Type { get; set; }

        [JsonProperty("ticket_id")]
        public string TicketId { get; set; }

        [JsonProperty("session_id")]
        public string SessionId { get; set; }

        internal bool IsAbout(string changes) => Type != null && Type.StartsWith(changes, StringComparison.Ordinal);
    }
}
