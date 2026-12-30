using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Flock
{
    /// <summary>How the SDK waits. WebGL has one thread, no thread pool and no timers, so there it resumes on the main thread and waits in frames.</summary>
    internal static class FlockWaiting
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        /// <summary>Pass to ConfigureAwait: true on WebGL, where a continuation handed to the thread pool never runs.</summary>
        internal const bool ResumeOnCallersThread = true;
#else
        /// <summary>Pass to ConfigureAwait: false off WebGL, so background work does not come back to the main thread.</summary>
        internal const bool ResumeOnCallersThread = false;
#endif

        /// <summary>Task.Delay, except on WebGL, where its timer never fires and it waits a frame at a time instead.</summary>
        internal static Task DelayAsync(TimeSpan wait, CancellationToken cancellationToken)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return DelayInFramesAsync(wait, cancellationToken);
#else
            return Task.Delay(wait, cancellationToken);
#endif
        }

        /// <summary>Waits for <paramref name="work"/> until the caller gives up; true when it finished first. The work goes on either way.</summary>
        // No RunContinuationsAsynchronously: Task.WhenAny over such a source never finished in a WebGL player (measured).
        internal static async Task<bool> FinishedBeforeGivenUpAsync(Task work, CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled)
            {
                try
                {
                    await work;
                }
                catch
                {
                    // The caller hears it from the work itself.
                }
            }
            if (work.IsCompleted)
                return true;
            TaskCompletionSource<bool> givenUp = new TaskCompletionSource<bool>();
            using (cancellationToken.Register(() => givenUp.TrySetResult(true)))
                await Task.WhenAny(work, givenUp.Task);
            return work.IsCompleted;
        }

        /// <summary>Waits by yielding to the next frame until the time has passed; throws when cancelled.</summary>
        internal static async Task DelayInFramesAsync(TimeSpan wait, CancellationToken cancellationToken)
        {
            Stopwatch clock = Stopwatch.StartNew();
            cancellationToken.ThrowIfCancellationRequested();
            while (clock.Elapsed < wait)
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    /// <summary>Lets a set number of callers in at once, the rest in the order they asked. SemaphoreSlim hands a turn over through the thread pool, which a WebGL player never runs.</summary>
    internal sealed class FlockTurns
    {
        private readonly Queue<TaskCompletionSource<bool>> _waiting = new Queue<TaskCompletionSource<bool>>();
        private int _free;

        internal FlockTurns(int atOnce) => _free = atOnce;

        /// <summary>Finishes once it is the caller's turn, which it gives back with <see cref="Release"/>; cancelled, it holds none.</summary>
        internal async Task TakeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource<bool> turn = new TaskCompletionSource<bool>();
            lock (_waiting)
            {
                if (_free > 0)
                {
                    _free--;
                    return;
                }
                _waiting.Enqueue(turn);
            }
            using (cancellationToken.Register(() => turn.TrySetCanceled(cancellationToken)))
                await turn.Task;
            // On a stack of its own: a long line of callers that all end at once would otherwise nest until the stack overflows.
            await Task.Yield();
        }

        /// <summary>Runs <paramref name="work"/> once it is its turn; cancelled while it waits, it never runs.</summary>
        internal async Task RunAsync(Func<Task> work, CancellationToken cancellationToken)
        {
            await TakeAsync(cancellationToken);
            try
            {
                await work();
            }
            finally
            {
                Release();
            }
        }

        internal void Release()
        {
            while (true)
            {
                TaskCompletionSource<bool> next;
                lock (_waiting)
                {
                    if (_waiting.Count == 0)
                    {
                        _free++;
                        return;
                    }
                    next = _waiting.Dequeue();
                }
                // One that was cancelled while it waited is passed over.
                if (next.TrySetResult(true))
                    return;
            }
        }
    }
}
