using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Flock.Exceptions;
using Flock.Models;

namespace Flock.Providers
{
    /// <summary>Hears at once that the player's party, search or session changed: one request the server holds until something does, sent again after each answer while a repeating call hears updates. It only makes those calls go sooner: each keeps its own interval, whatever the server tells or loses.</summary>
    internal sealed class FlockLiveUpdates
    {
        internal const string CallName = "Live updates";
        internal const int LongestWaitSeconds = 20;
        // After a failure; an answer is followed by the next request at once.
        private static readonly TimeSpan IntervalAfterAFailure = TimeSpan.FromSeconds(5);

        private readonly FlockClient _client;
        private readonly FlockRepeatingCalls _repeatingCalls;
        private readonly Func<int, string, int, CancellationToken, Task<LiveUpdatesRecord>> _wait;
        private readonly int _waitSeconds;
        private FlockRepeatingCall _call;
        // The sign-in the cursor belongs to, and whether the server refused it for good (one without live updates).
        private int _signInNumber = -1;
        private string _cursor;
        private bool _refused;
        // Kept while nothing is held, so the pause the server asked for outlives the party or session it was heard in.
        private TimeSpan _notBefore;

        /// <param name="wait">Asks for the sign-in's updates after a cursor (null for the first call), held for so many seconds.</param>
        internal FlockLiveUpdates(FlockClient client, FlockRepeatingCalls repeatingCalls, TimeSpan httpTimeout, Func<int, string, int, CancellationToken, Task<LiveUpdatesRecord>> wait)
        {
            _client = client;
            _repeatingCalls = repeatingCalls;
            _wait = wait;
            _waitSeconds = WaitWithin(httpTimeout);
        }

        /// <summary>Two thirds of the game's request timeout, so a call held to its end is never taken for a lost one; none for a timeout too short to hold anything.</summary>
        internal static int WaitWithin(TimeSpan httpTimeout)
            => httpTimeout <= TimeSpan.Zero ? LongestWaitSeconds : (int)Math.Min(LongestWaitSeconds, httpTimeout.TotalSeconds * 2 / 3);

        /// <summary>Holds a request while any call hears updates, and none otherwise; run once a frame.</summary>
        internal void KeepListening()
        {
            if (!_repeatingCalls.AnyHearsUpdates || _waitSeconds == 0)
            {
                Stop();
                return;
            }
            if (_call != null && _call.IsRunning)
                return;
            Stop();
            int signInNumber = _repeatingCalls.CurrentSignInNumber;
            if (signInNumber != _signInNumber)
            {
                _signInNumber = signInNumber;
                _cursor = null;
                _refused = false;
                _notBefore = TimeSpan.Zero;
            }
            if (_refused)
                return;
            _call = _repeatingCalls.Start<LiveUpdatesRecord>(CallName, IntervalAfterAFailure, WaitAsync, Take, Refused);
            _call.NotBefore = _notBefore;
            _repeatingCalls.SendSoon(_call);
        }

        internal void Stop()
        {
            if (_call == null)
                return;
            _notBefore = _call.NotBefore;
            _call.Stop();
            _call = null;
        }

        private async Task<LiveUpdatesRecord> WaitAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await _wait(_signInNumber, _cursor, _waitSeconds, cancellationToken);
            }
            catch (FlockAuthException unrenewed) when (unrenewed.StatusCode == 401)
            {
                // The sign-in could not be renewed just now, which says nothing about whether this server has live updates.
                throw new FlockNetworkException(unrenewed.Message, unrenewed) { Hint = unrenewed.Hint };
            }
        }

        private void Take(LiveUpdatesRecord answer)
        {
            _cursor = answer.Cursor;
            if (answer.Resync)
                _repeatingCalls.SendThoseThatHear(null);
            foreach (LiveUpdateRecord update in answer.Events ?? new List<LiveUpdateRecord>())
            {
                if (update != null)
                    _repeatingCalls.SendThoseThatHear(update);
            }
            _repeatingCalls.SendSoon(_call);
        }

        private void Refused(Exception failure)
        {
            _refused = true;
            _client.Logger.LogDebug($"This server sends no live updates, so parties, searches and sessions are read at their intervals: {failure.Message}");
        }
    }
}
