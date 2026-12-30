using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Flock.Interfaces;

namespace Flock.Providers
{
    /// <summary>Sends the calls that seat the player somewhere (a party, a session). One the game gives up on its way ends at once, and what it brought is undone before the next is sent. Main thread only.</summary>
    internal sealed class FlockSeatingCalls<TRecord, THeld> where TRecord : class where THeld : class
    {
        /// <summary>One call: whether the server may have done it although no answer said so.</summary>
        internal sealed class Call
        {
            internal int Number;
            internal CancellationToken GivenUp;
            internal bool BeingUndone;
            internal bool MayBeDone;
            // What the game held when this was sent, by id: joining it again changes nothing.
            internal string HeldBefore;
            internal int TakenBefore;
            internal void GotNoAnswer() => MayBeDone = true;
        }

        private readonly FlockClient _client;
        // The sign-in these calls are for: the next player waits for none of the last one's.
        private int _signInNumber;
        private List<Call> _onTheirWay = new List<Call>();
        private Task _undone = Task.CompletedTask;
        private int _sent;
        private int _newestTaken;
        private THeld _lastTaken;

        /// <summary>How many calls were handed to the game: a leave whose answer finds more than when it was sent was overtaken.</summary>
        internal int Taken { get; private set; }

        /// <summary>Whether <paramref name="held"/> is the game's whatever becomes of <paramref name="call"/>: held before it was sent, or won by another call since.</summary>
        internal bool IsKept(Call call, THeld held, string id) => call.HeldBefore == id || (Taken != call.TakenBefore && ReferenceEquals(_lastTaken, held));

        internal FlockSeatingCalls(FlockClient client) => _client = client;

        /// <param name="take">Hands the answer to the game; told whether a call sent after this one was taken first. If it fails, the call is undone.</param>
        /// <param name="undo">Undoes what the call brought: its answer, or null when the answer was lost and the server may have done it.</param>
        internal async Task<THeld> SendAsync(Func<Call, Task<TRecord>> send, Func<TRecord, bool, Task<THeld>> take, Func<Call, TRecord, Task> undo, CancellationToken cancellationToken)
        {
            await UndoneAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            List<Call> onTheirWay = _onTheirWay;
            Call call = new Call { Number = ++_sent, GivenUp = cancellationToken, TakenBefore = Taken };
            Task<TRecord> answer = send(call);
            onTheirWay.Add(call);
            bool leavesNothing = false;
            try
            {
                if (!await FlockWaiting.FinishedBeforeGivenUpAsync(answer, cancellationToken))
                    throw new OperationCanceledException(cancellationToken);
                // A refusal, or a failure the game hears of, is the game's to act on.
                leavesNothing = true;
                TRecord brought = await answer;
                leavesNothing = false;
                THeld held = await take(brought, call.Number < _newestTaken);
                _newestTaken = Math.Max(_newestTaken, call.Number);
                Taken++;
                _lastTaken = held;
                leavesNothing = true;
                return held;
            }
            finally
            {
                if (leavesNothing)
                    onTheirWay.Remove(call);
                else
                {
                    Task undone = UndoAsync(call, answer, undo, onTheirWay);
                    // One of a sign-in that has ended holds nobody up.
                    if (onTheirWay == _onTheirWay)
                        _undone = Task.WhenAll(_undone, undone);
                }
            }
        }

        /// <summary>Finishes once nothing the game gave up is still to be undone; until then the server would answer about that.</summary>
        internal async Task UndoneAsync(CancellationToken cancellationToken)
        {
            if (_signInNumber != _client.SignInNumber)
            {
                _signInNumber = _client.SignInNumber;
                _onTheirWay = new List<Call>();
                _undone = Task.CompletedTask;
            }
            while (true)
            {
                // A call given up in this frame starts its undoing on the next.
                while (_onTheirWay.Exists(call => call.GivenUp.IsCancellationRequested && !call.BeingUndone))
                    await Task.Yield();
                Task undone = _undone;
                if (undone.IsCompleted)
                    return;
                if (!await FlockWaiting.FinishedBeforeGivenUpAsync(undone, cancellationToken))
                    throw new OperationCanceledException(cancellationToken);
            }
        }

        private async Task UndoAsync(Call call, Task<TRecord> answer, Func<Call, TRecord, Task> undo, List<Call> onTheirWay)
        {
            call.BeingUndone = true;
            TRecord brought = null;
            try
            {
                brought = await answer;
            }
            catch (Exception failure)
            {
                _client.Logger.LogDebug($"A call that was given up failed: {failure.Message}");
            }
            onTheirWay.Remove(call);
            if (brought == null && !call.MayBeDone)
                return;
            // A call still on its way may have been given the same seat, or the one a lost answer is about: only its own answer says so.
            while (onTheirWay.Count > 0)
                await Task.Yield();
            try
            {
                await undo(call, brought);
            }
            catch (Exception failure)
            {
                _client.Logger.LogDebug($"What a call that was given up brought could not be undone: {failure.Message}");
            }
        }
    }
}
