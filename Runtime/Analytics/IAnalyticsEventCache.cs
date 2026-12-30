using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Flock.Analytics
{
    // Generic write-ahead cache for any payload type — analytics events, log events, etc.
    // Each consumer constructs its own instance with a unique subfolder.
    /// <summary>How a queue's last drain ended, which sets how long the periodic flush waits before the next.</summary>
    internal enum FlockDrainEnding
    {
        /// <summary>Everything it read was delivered or refused for good, or there was nothing to send.</summary>
        Finished,
        /// <summary>It stopped on a failure the server never answered (offline, a timeout): nothing was spent on the server.</summary>
        StoppedUnanswered,
        /// <summary>It stopped on a failure the server answered (a 5xx, a 429): the server is struggling, so the next try waits longer.</summary>
        StoppedAnswered
    }

    internal interface IEventCache<T> where T : class
    {
        int PendingCount { get; }

        FlockDrainEnding LastDrainEnding { get; }

        // Returns handle the caller can pass to Remove on successful send,
        // or null if the cache is unavailable / the write failed.
        string Enqueue(T evt);

        void Remove(string handle);

        // How many entries were saved before the stamp (FlockEventCacheNames.NextStamp), and when the oldest of them was.
        int CountSavedBefore(long stamp, out DateTime? oldestUtc);

        // Walks every cached entry; for each one where `shouldRewrite` returns true,
        // applies `mutate` and atomically rewrites the file.
        // Used for retag-after-auth flows where user ID was defaulted due to auth failure.
        void Rewrite(Func<T, bool> shouldRewrite, Action<T> setAuthID);

        // Rewrite for the sender of the batch under way: entries that batch holds are rewritten too, so a retry reads the change.
        void RewriteWhileSending(Func<T, bool> shouldRewrite, Action<T> mutate);

        // Drains the cache one batch at a time via the supplied sender. With a flush already running it returns at once,
        // or, asked to wait, waits for that flush and then sends what is left. Reports what this call sent and what the
        // server refused; a flush left to one already running reports nothing.
        Task<FlockFlushResult> FlushAsync(
            Func<IReadOnlyList<T>, CancellationToken, Task> sender,
            CancellationToken cancellationToken,
            bool waitForARunningFlush);

        // The server took these, the entries a sender was given: they leave the disk at once, on whichever thread heard it.
        // Waiting for the sender to finish would wait for a frame, and a game ended in the background never runs one.
        void Delivered(IReadOnlyList<T> entries);

        void Clear();
    }
}
