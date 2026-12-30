using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Flock.Tests.Editor
{
    /// <summary>How the SDK waits: the frame-by-frame wait WebGL uses, and a guard against waits WebGL can never finish.</summary>
    public class FlockWaitingTests
    {
        [UnityTest]
        public IEnumerator ACallerThatCannotGiveUp_WaitsUntilTheWorkEnds([Values] bool fails)
        {
            TaskCompletionSource<bool> work = new TaskCompletionSource<bool>();
            Task<bool> waiting = FlockWaiting.FinishedBeforeGivenUpAsync(work.Task, CancellationToken.None);
            Assert.IsFalse(waiting.IsCompleted, "The work still goes on");
            if (fails)
                work.SetException(new InvalidOperationException("the work's own failure"));
            else
                work.SetResult(true);
            yield return Await(waiting, 5);
            Assert.IsTrue(waiting.Result, "Finished, whether it worked or not");
        }

        private static IEnumerator Await(Task task, float seconds)
        {
            DateTime until = DateTime.UtcNow.AddSeconds(seconds);
            while (!task.IsCompleted && DateTime.UtcNow < until)
                yield return null;
            Assert.IsTrue(task.IsCompleted, $"Ended within {seconds} s");
        }

        [UnityTest]
        public IEnumerator WaitingInFramesLastsAtLeastTheTimeAsked()
        {
            Stopwatch clock = Stopwatch.StartNew();
            Task wait = FlockWaiting.DelayInFramesAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
            yield return Await(wait, 5);
            Assert.IsTrue(wait.Status == TaskStatus.RanToCompletion, $"Finished, not {wait.Status}");
            Assert.GreaterOrEqual(clock.ElapsedMilliseconds, 1000, "Waited the whole time");
        }

        [UnityTest]
        public IEnumerator WaitingInFramesStopsWhenCancelled()
        {
            using (CancellationTokenSource cancel = new CancellationTokenSource())
            {
                Task wait = FlockWaiting.DelayInFramesAsync(TimeSpan.FromSeconds(30), cancel.Token);
                yield return null;
                cancel.Cancel();
                yield return Await(wait, 5);
                Assert.IsTrue(wait.IsCanceled, $"Cancelled, not {wait.Status}");
            }

            using (CancellationTokenSource cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                Assert.IsTrue(FlockWaiting.DelayInFramesAsync(TimeSpan.Zero, cancelled.Token).IsCanceled, "An already cancelled wait ends at once");
            }
        }

        // SemaphoreSlim hands a turn over through the thread pool, which a WebGL player never runs.
        [UnityTest]
        public IEnumerator ATurnIsHandedToTheNextInLineAsItIsReleased()
        {
            FlockTurns turns = new FlockTurns(2);
            Task first = turns.TakeAsync(CancellationToken.None);
            Task second = turns.TakeAsync(CancellationToken.None);
            Task third = turns.TakeAsync(CancellationToken.None);
            Task fourth = turns.TakeAsync(CancellationToken.None);
            Assert.IsTrue(first.IsCompleted && second.IsCompleted, "Two at once");

            turns.Release();
            yield return Await(third, 5);
            Assert.IsFalse(fourth.IsCompleted, "In the order they asked");
            turns.Release();
            yield return Await(fourth, 5);
        }

        [UnityTest]
        public IEnumerator ACancelledWaitForATurnPassesItOn()
        {
            FlockTurns turns = new FlockTurns(1);
            using (CancellationTokenSource cancel = new CancellationTokenSource())
            {
                Task first = turns.TakeAsync(CancellationToken.None);
                Task cancelled = turns.TakeAsync(cancel.Token);
                Task third = turns.TakeAsync(CancellationToken.None);

                cancel.Cancel();
                yield return Await(cancelled, 5);
                Assert.IsTrue(cancelled.IsCanceled);
                Assert.AreEqual(cancel.Token, Assert.Catch<OperationCanceledException>(() => cancelled.GetAwaiter().GetResult()).CancellationToken, "A game can tell its own cancel");
                Assert.IsTrue(turns.TakeAsync(cancel.Token).IsCanceled, "Given up before it asked");
                Assert.IsTrue(first.IsCompleted);
                turns.Release();
                yield return Await(third, 5);
                turns.Release();
                Assert.IsTrue(turns.TakeAsync(CancellationToken.None).IsCompleted, "One turn is free again, and only one");
                Assert.IsFalse(turns.TakeAsync(CancellationToken.None).IsCompleted);
            }
        }

        // Thousands of downloads waiting for a turn, all ending at once with no connection.
        [UnityTest]
        public IEnumerator ALongLineOfTurnsNeverNestsOnOneStack()
        {
            FlockTurns turns = new FlockTurns(1);
            int nested = 0, deepest = 0;
            async Task OneTurn()
            {
                await turns.TakeAsync(CancellationToken.None);
                deepest = Math.Max(deepest, ++nested);
                turns.Release();
                nested--;
            }
            yield return Await(turns.TakeAsync(CancellationToken.None), 5);
            List<Task> line = new List<Task>();
            for (int i = 0; i < 50; i++)
                line.Add(OneTurn());
            turns.Release();
            yield return Await(Task.WhenAll(line), 30);
            Assert.AreEqual(1, deepest);
        }

        // WebGL has no thread pool and no timers (measured in a WebGL player): a continuation or delay that needs them never finishes,
        // and Task.WhenAny over a RunContinuationsAsynchronously source never finished there either.
        [Test]
        public void NothingInTheRuntimeWaitsOnAThreadOrATimerWebGLDoesNotHave()
        {
            Regex unsafeWait = new Regex(@"ConfigureAwait\(\s*(continueOnCapturedContext\s*:\s*)?false\s*\)|Task\.Delay\(|Task\.Run\(|ThreadPool\.|Threading\.Timer|new Timer\(|new Thread\(|RunContinuationsAsynchronously|SemaphoreSlim");
            // The relay client, its TCP and TLS streams, its bridge and the bridge's direct links run on threads of their own and never in a web
            // player: OpenRelayAsync refuses one before anything starts, a stream is only made by a relay connection, and a direct link by a bridge.
            List<string> found = FlockRuntimeSource.LinesMatching(unsafeWait, "FlockWaiting.cs", "FlockRelayConnection.cs", "FlockRelayStreamSocket.cs", "FlockRelayBridge.cs", "FlockDirectLink.cs");
            Assert.IsNotEmpty(FlockRuntimeSource.LinesMatchingIn("FlockRelayConnection.cs", unsafeWait), "Control: the relay's own thread is what the scan would find");
            Assert.IsNotEmpty(FlockRuntimeSource.LinesMatchingIn("FlockRelayStreamSocket.cs", unsafeWait), "Control: a stream's reading and sending threads are what the scan would find");
            Assert.IsNotEmpty(FlockRuntimeSource.LinesMatchingIn("FlockRelayBridge.cs", unsafeWait), "Control: the bridge's loopback threads are what the scan would find");
            Assert.IsNotEmpty(FlockRuntimeSource.LinesMatchingIn("FlockDirectLink.cs", unsafeWait), "Control: a direct link's own thread is what the scan would find");
            // The cancel sent while the game quits: a web player leaves the method before this line. The rest of the file is still checked.
            Assert.AreEqual(1, found.RemoveAll(line => line.Contains("FlockMatchmaking.cs") && line.Contains("Task cancel = Task.Run(() => _requests.CancelOnceAsync(ticketId, headers));")), "Control: the one line allowed is there");
            Assert.IsEmpty(found, "Wait through FlockWaiting (ResumeOnCallersThread, DelayAsync) instead:\n" + string.Join("\n", found));
        }
    }
}
