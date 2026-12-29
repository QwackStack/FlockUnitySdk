using Flock.Logging;
using System;
using System.Collections;
using System.Threading;
using System.Threading.Tasks;
using Flock.Analytics;
using Flock.Config;
using Flock.Http;
using Flock.Providers;
using Flock.Tests.Support;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Flock.Tests.Editor
{
    // Locks the consent gate end-to-end through the real FlockAnalyticsProvider: no
    // session without consent when RequireExplicitConsent is on, revoke pauses without
    // deleting anything, and the decision persists across a FlockClient recreation
    // (simulating a relaunch).
    public class FlockAnalyticsConsentTests
    {
        private const string KeyGranted = "flock_analytics_consent";
        private const string KeySet = "flock_analytics_consent_set";

        // Answers any session-start POST with a fixed server session id so StartSessionAsync's
        // registration attempt succeeds instead of retrying against a real (fake) host.
        private sealed class AlwaysSuccessAdapter : IFlockHttpAdapter
        {
            public Task<FlockHttpResponse> SendAsync(FlockHttpRequest request, CancellationToken cancellationToken)
            {
                string body = request.Url.Contains("/analytics/sessions")
                    ? "{\"session_id\":\"srv-session-1\"}"
                    : "{}";
                return Task.FromResult(new FlockHttpResponse { Result = FlockHttpResult.Success, StatusCode = 200, Body = body });
            }
        }

        [SetUp]
        public void SetUp()
        {
            PlayerPrefs.DeleteKey(KeyGranted);
            PlayerPrefs.DeleteKey(KeySet);
            FlockHttpClient.Configure(new AlwaysSuccessAdapter());
        }

        [TearDown]
        public void TearDown()
        {
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
            PlayerPrefs.DeleteKey(KeyGranted);
            PlayerPrefs.DeleteKey(KeySet);
            FlockHttpClient.Configure(TimeSpan.FromSeconds(30));
        }

        private static FlockClient CreateClient(bool requireExplicitConsent)
        {
            FlockAnalyticsConfig analyticsConfig = new FlockAnalyticsConfig
            {
                RequireExplicitConsent = requireExplicitConsent,
                PersistSessionOnDisk = false,
                AutoStartSession = false,
                HeartbeatIntervalSeconds = 0f,
                EventBufferFlushIntervalSeconds = 0f
            };

            FlockInitConfig initConfig = new FlockInitConfig(
                "https://test.invalid", "test-key", "test-game", "1.0.0",
                analyticsConfig: analyticsConfig,
                // Bounds worst-case blocking time to near-zero if the fake adapter below is
                // ever misconfigured again — defense in depth, not the primary fix.
                retryPolicy: new RetryPolicy { MaxRetries = 0, InitialDelay = TimeSpan.Zero })
            {
                GameVersionId = "test-gvid",
                EnableOfflineCache = false
            };

            FlockClient client = FlockClient.Create(initConfig, new NullFlockLogger());

            // FlockClient's constructor calls FlockHttpClient.Configure(initConfig.HttpTimeout),
            // which rebuilds a real network adapter and overwrites whatever [SetUp] configured.
            // The fake adapter has to be (re-)applied after Create, not just before it — mirrors
            // how FlockConfigResolutionTests configures its fake adapter per-test, after Create.
            FlockHttpClient.Configure(new AlwaysSuccessAdapter());

            // Mirrors what a real login does (FlockAuthProvider calls this on success): wires
            // FlockAnalyticsProvider's private _session to Client.Session. Without it, _session
            // stays null and StartSessionAsync always no-ops regardless of consent — these
            // tests call StartSessionAsync directly without a real login, so this has to be
            // done explicitly. AutoStartSession is false above, so this does not itself start
            // a session.
            client.Analytics.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();

            return client;
        }

        // Runs inline on the calling (Unity main) thread, unlike the Task.Run-based helper
        // used elsewhere in this test suite — StartSessionAsync touches Time.realtimeSinceStartup,
        // which throws off the main thread. Safe to block synchronously here because
        // AlwaysSuccessAdapter always returns an already-completed task, so every await in
        // this chain resolves inline with no real suspension point to deadlock on.
        private static T Run<T>(Func<Task<T>> action) => action().GetAwaiter().GetResult();

        [Test]
        public void RequireExplicitConsent_NoDecisionYet_HasConsentFalse()
        {
            FlockClient client = CreateClient(requireExplicitConsent: true);
            Assert.IsFalse(client.Analytics.HasConsent);
        }

        [Test]
        public void RequireExplicitConsent_False_DefaultsToConsentTrue()
        {
            FlockClient client = CreateClient(requireExplicitConsent: false);
            Assert.IsTrue(client.Analytics.HasConsent);
        }

        [Test]
        public void StartSessionAsync_NoConsent_NoOpsAndReturnsNull()
        {
            FlockClient client = CreateClient(requireExplicitConsent: true);

            string sessionId = Run(() => client.Analytics.StartSessionAsync());

            Assert.IsNull(sessionId);
            Assert.IsFalse(client.HasActiveSession);
        }

        [Test]
        public void SetConsent_Grant_AllowsSessionToStart()
        {
            FlockClient client = CreateClient(requireExplicitConsent: true);

            client.Analytics.SetConsent(true);
            Assert.IsTrue(client.Analytics.HasConsent);

            string sessionId = Run(() => client.Analytics.StartSessionAsync());

            Assert.IsNotNull(sessionId);
            Assert.IsTrue(client.HasActiveSession);
        }

        [Test]
        public void SetConsent_Revoke_StopsActiveSession()
        {
            FlockClient client = CreateClient(requireExplicitConsent: false);
            Run(() => client.Analytics.StartSessionAsync());
            Assert.IsTrue(client.HasActiveSession);

            client.Analytics.SetConsent(false);

            Assert.IsFalse(client.Analytics.HasConsent);
            Assert.IsFalse(client.HasActiveSession);
        }

        [Test]
        public void SetConsent_SameValueTwice_IsIdempotent()
        {
            FlockClient client = CreateClient(requireExplicitConsent: false);

            client.Analytics.SetConsent(true);
            client.Analytics.SetConsent(true);

            Assert.IsTrue(client.Analytics.HasConsent);
        }

        [Test]
        public void ConsentDecision_PersistsAcrossClientRecreation()
        {
            FlockClient first = CreateClient(requireExplicitConsent: true);
            first.Analytics.SetConsent(true);
            FlockClient.Shutdown();

            FlockClient second = CreateClient(requireExplicitConsent: true);

            Assert.IsTrue(second.Analytics.HasConsent);
        }

        // An answer that matches the current default is still the player's: a later version asking first must not ask again, or take silence for it.
        [Test]
        public void AnAnswerThatChangesNothingNow_IsSavedAllTheSame([Values] bool answer)
        {
            using (FlockTestClient.SetConsentAnswerAside())
            {
                using (FlockTestClient h = FlockTestClient.Create(new FlockFakeTransport(), config => config.AnalyticsConfig.RequireExplicitConsent = !answer))
                {
                    Assert.AreEqual(answer, h.Client.Analytics.HasConsent, "Precondition: the default already says it");
                    h.Client.Analytics.SetConsent(answer);
                    Assert.AreEqual(answer, new FlockConsentStore().Load());
                }
            }
        }

        [Test]
        public void EraseLocalAnalyticsData_DoesNotThrow_RegardlessOfConsentState()
        {
            FlockClient client = CreateClient(requireExplicitConsent: false);

            client.Analytics.EraseLocalAnalyticsData();

            client.Analytics.SetConsent(false);
            client.Analytics.EraseLocalAnalyticsData();
        }

        // LogException/LogError/LogEvent are gated the same as TrackEvent (soft no-op, not a
        // throw). Unlike TrackEvent, these are public on IAnalyticProvider, so we can call them
        // directly here — but _logEventCache is still private, so (same limitation as
        // _eventCache) this only proves the call is safe with no consent, not that nothing was
        // enqueued; that part is verified by code inspection of EnqueueLog's consent guard.
        [Test]
        public void LogMethods_NoConsent_DoNotThrow()
        {
            FlockClient client = CreateClient(requireExplicitConsent: true);

            Assert.DoesNotThrow(() => client.Analytics.LogDiagnosticEvent("test event"));
            Assert.DoesNotThrow(() => client.Analytics.LogDiagnosticException("boom", "at Foo.Bar()"));
            Assert.DoesNotThrow(() => client.Analytics.LogDiagnosticError("bad state"));
        }

        // The one deliberate exclusion: unaffected by consent regardless of state, since
        // purchase records need financial/tax retention independent of tracking consent.
        [UnityTest]
        public IEnumerator RecordTransactionAsync_NoConsent_StillSucceeds()
        {
            FlockClient client = CreateClient(requireExplicitConsent: true);

            yield return Finished(client.Analytics.RecordTransactionAsync(1.0));
        }

        [Test]
        public void LogMethods_WithConsent_DoNotThrow()
        {
            FlockClient client = CreateClient(requireExplicitConsent: true);
            client.Analytics.SetConsent(true);

            Assert.DoesNotThrow(() => client.Analytics.LogDiagnosticEvent("test event"));
            Assert.DoesNotThrow(() => client.Analytics.LogDiagnosticException("boom", "at Foo.Bar()"));
            Assert.DoesNotThrow(() => client.Analytics.LogDiagnosticError("bad state"));
        }

        // Locks the never-throws contract: empty caches resolve immediately, no consent needed.
        [UnityTest]
        public IEnumerator FlushAsync_NoConsent_DoesNotThrow()
        {
            FlockClient client = CreateClient(requireExplicitConsent: true);

            yield return Finished(client.Analytics.FlushAsync());
        }

        // Waits frame by frame rather than blocking, which could stall a task that finishes on the main thread; Unity 2021.3's NUnit has no DoesNotThrowAsync.
        private static IEnumerator Finished(Task task)
        {
            DateTime giveUp = DateTime.UtcNow.AddSeconds(10);
            while (!task.IsCompleted && DateTime.UtcNow < giveUp)
                yield return null;
            Assert.IsTrue(task.IsCompleted, "Finished within 10 s");
            Assert.IsFalse(task.IsFaulted, "Did not throw: " + task.Exception?.GetBaseException().Message);
            Assert.IsFalse(task.IsCanceled, "Was not cancelled");
        }

        // ---- A request waiting to be sent again when the player says stop ----

        /// <summary>What the player does while a request the server answered 503 (or 429) waits to be sent again.</summary>
        public enum WhileItWaits { Nothing, WithdrawsConsent, ErasesLocalData, WithdrawsAndGivesConsentAgain, WithdrawsAfterFlockStartedAgain }

        private const string LogEvents = "log_event";
        private const string Events = "analytics/events";
        private const string Sessions = "analytics/sessions";
        private const string SessionEnd = "analytics/sessions/srv-1";
        private const string Transactions = "analytics/transactions";

        // One retry, long enough after the first try for the test to act in between.
        private static FlockTestClient CreateRetryingClient(FlockFakeTransport transport, bool queuesOnDisk)
        {
            FlockTestClient h = FlockTestClient.Create(transport, config =>
            {
                config.RetryPolicy = new RetryPolicy { MaxRetries = 1, InitialDelay = TimeSpan.FromMilliseconds(300), UseJitter = false };
                config.AnalyticsConfig.CacheFailedEvents = queuesOnDisk;
                config.AnalyticsConfig.PersistSessionOnDisk = queuesOnDisk;
            });
            // What another test's launch left on disk is taken over at the start.
            h.Client.Analytics.EraseLocalAnalyticsData();
            h.LoginAs("player-a");
            h.Run(async () => await h.Client.Analytics.InitializeAsync(CancellationToken.None));
            return h;
        }

        private static void Act(FlockTestClient h, WhileItWaits action)
        {
            switch (action)
            {
                case WhileItWaits.WithdrawsConsent:
                    h.Client.Analytics.SetConsent(false);
                    break;
                case WhileItWaits.ErasesLocalData:
                    h.Client.Analytics.EraseLocalAnalyticsData();
                    break;
                case WhileItWaits.WithdrawsAndGivesConsentAgain:
                    h.Client.Analytics.SetConsent(false);
                    h.Client.Analytics.SetConsent(true);
                    break;
                case WhileItWaits.WithdrawsAfterFlockStartedAgain:
                    FlockClient.Shutdown();
                    h.CreateAgain().Analytics.SetConsent(false);
                    break;
            }
        }

        // Counts the requests to urlFragment: the first try, then what goes out after the player acted and the wait is well over.
        private static IEnumerator ActWhileItWaits(FlockTestClient h, string urlFragment, WhileItWaits action, int expected)
        {
            yield return FlockTestWait.Until(() => h.Transport.CountTo(urlFragment) == 1, "The first try went out");
            int logged = h.Logger.Warnings.Count + h.Logger.Errors.Count;
            Act(h, action);
            DateTime until = DateTime.UtcNow.AddSeconds(1);
            while (DateTime.UtcNow < until)
                yield return null;
            Assert.AreEqual(expected, h.Transport.CountTo(urlFragment), $"Requests to {urlFragment} in all ({action})");
            if (expected == 1)
                Assert.AreEqual(logged, h.Logger.Warnings.Count + h.Logger.Errors.Count, "A stopped request logs no warning or error");
        }

        private static int RetriedOnlyWhenNothingHappens(WhileItWaits action) => action == WhileItWaits.Nothing ? 2 : 1;

        [UnityTest]
        public IEnumerator QueuedLogEvents_AreNotSentAgain([Values] WhileItWaits action)
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(LogEvents, FlockFakeTransport.Status(503, "{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                h.Client.Analytics.LogDiagnosticEvent("queued");
                Task flush = h.Client.Analytics.FlushAsync();
                yield return ActWhileItWaits(h, LogEvents, action, RetriedOnlyWhenNothingHappens(action));
                yield return Finished(flush);
            }
        }

        [UnityTest]
        public IEnumerator QueuedEvents_AreNotSentAgain([Values] WhileItWaits action)
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Events, FlockFakeTransport.Status(503, "{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                Assert.IsTrue(h.Client.Analytics.TrackEvent("level_done"));
                Task flush = h.Client.Analytics.FlushAsync();
                yield return ActWhileItWaits(h, Events, action, RetriedOnlyWhenNothingHappens(action));
                yield return Finished(flush);
            }
        }

        [UnityTest]
        public IEnumerator ALogEventWithNoQueue_IsNotSentAgain([Values] WhileItWaits action)
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(LogEvents, FlockFakeTransport.Status(503, "{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: false))
            {
                h.Client.Analytics.LogDiagnosticEvent("sent at once");
                yield return ActWhileItWaits(h, LogEvents, action, RetriedOnlyWhenNothingHappens(action));
            }
        }

        // An event with no queue is retried only after an answer that proves the server did not store it, such as 429.
        [UnityTest]
        public IEnumerator AnEventWithNoQueue_IsNotSentAgain([Values] WhileItWaits action)
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Events, FlockFakeTransport.Status(429, "{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: false))
            {
                Assert.IsTrue(h.Client.Analytics.TrackEvent("level_done"));
                yield return ActWhileItWaits(h, Events, action, RetriedOnlyWhenNothingHappens(action));
            }
        }

        [UnityTest]
        public IEnumerator ASessionEnd_IsNotSentAgain([Values] WhileItWaits action, [Values] bool queuesOnDisk)
        {
            // The end's address first: the other one is part of it.
            FlockFakeTransport transport = new FlockFakeTransport()
                .On(SessionEnd, FlockFakeTransport.Status(503, "{}"))
                .On(Sessions, FlockFakeTransport.Ok("{\"session_id\":\"srv-1\"}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk))
            {
                Assert.AreEqual("srv-1", h.Run(() => h.Client.Analytics.StartSessionAsync()));
                Task end = h.Client.Analytics.EndSessionAsync();
                yield return ActWhileItWaits(h, SessionEnd, action, RetriedOnlyWhenNothingHappens(action));
                yield return Finished(end);
            }
        }

        // Erasing stops nothing here: the session goes on, so its registration is not something recorded before the erase.
        [UnityTest]
        public IEnumerator ARunningSessionsRegistration_IsNotSentAgainOnceConsentIsWithdrawn(
            [Values(WhileItWaits.Nothing, WhileItWaits.WithdrawsConsent, WhileItWaits.ErasesLocalData, WhileItWaits.WithdrawsAndGivesConsentAgain)] WhileItWaits action)
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Sessions, FlockFakeTransport.Status(429, "{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                Task start = h.Client.Analytics.StartSessionAsync();
                yield return ActWhileItWaits(h, Sessions, action, action == WhileItWaits.Nothing || action == WhileItWaits.ErasesLocalData ? 2 : 1);
                yield return Finished(start);
            }
        }

        // Only what was already being sent stops: what is recorded afterwards goes out.
        [Test]
        public void WhatIsRecordedAfterwards_IsSent([Values(WhileItWaits.ErasesLocalData, WhileItWaits.WithdrawsAndGivesConsentAgain)] WhileItWaits action,
            [Values] bool queuesOnDisk)
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk))
            {
                Act(h, action);
                h.Client.Analytics.LogDiagnosticEvent("recorded afterwards");
                Assert.IsTrue(h.Client.Analytics.TrackEvent("level_done"));
                h.Run(() => h.Client.Analytics.FlushAsync());
                Assert.AreEqual(1, transport.CountTo(LogEvents));
                Assert.AreEqual(1, transport.CountTo(Events));
            }
        }

        // Stopped by the end itself, so an erase that follows has nothing left to stop.
        [UnityTest]
        public IEnumerator ARegistrationStillWaiting_StopsWithItsSession()
        {
            FlockFakeTransport transport = new FlockFakeTransport()
                .OnSequence(Sessions, FlockFakeTransport.Status(429, "{}"), FlockFakeTransport.Ok("{\"session_id\":\"srv-1\"}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: false))
            {
                Task start = h.Client.Analytics.StartSessionAsync();
                int Registrations() => transport.AllTo(Sessions).FindAll(request => request.Method == "POST").Count;
                Assert.AreEqual(1, Registrations(), "The first try went out");
                Task end = h.Client.Analytics.EndSessionAsync();
                yield return FlockTestWait.UntilDone(end);
                yield return Finished(start);
                DateTime until = DateTime.UtcNow.AddSeconds(1);
                while (DateTime.UtcNow < until)
                    yield return null;
                Assert.AreEqual(2, Registrations(), "The first try, then the end's own: the start is not sent again once its session ended");
            }
        }

        [UnityTest]
        public IEnumerator AQueuedEnd_WaitsWhenTheServerMayHaveItsSession()
        {
            FlockFakeTransport transport = new FlockFakeTransport()
                .On(SessionEnd, FlockFakeTransport.Ok("{}"))
                .OnSequence(Sessions, FlockFakeTransport.Status(503, "{}"), FlockFakeTransport.Ok("{\"session_id\":\"srv-1\"}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                Task start = h.Client.Analytics.StartSessionAsync();
                Task end = h.Client.Analytics.EndSessionAsync();
                yield return Finished(end);
                yield return Finished(start);
                DateTime until = DateTime.UtcNow.AddSeconds(1);
                while (DateTime.UtcNow < until)
                    yield return null;
                Assert.AreEqual(1, transport.AllTo(Sessions).FindAll(request => request.Method == "POST").Count, "Not asked for again at once: the server may have made it");
                Assert.AreEqual(0, transport.CountTo(SessionEnd));
            }
        }

        // The game's code after its await runs inside the end or the withdrawal, and must find the session over.
        [UnityTest]
        public IEnumerator CodeWaitingForTheStart_FindsTheSessionOver([Values] bool withdrawsConsent)
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Sessions, FlockFakeTransport.Status(429, "{}"));
            int ended = 0;
            Action<FlockSessionEndedArgs> count = _ => ended++;
            FlockEvents.OnSessionEnded += count;
            try
            {
                using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
                {
                    async Task StartThenEnd()
                    {
                        await h.Client.Analytics.StartSessionAsync();
                        await h.Client.Analytics.EndSessionAsync();
                    }
                    Task game = StartThenEnd();
                    Assert.AreEqual(1, transport.CountTo(Sessions), "The first try went out");
                    Task end = Task.CompletedTask;
                    if (withdrawsConsent)
                        h.Client.Analytics.SetConsent(false);
                    else
                        end = h.Client.Analytics.EndSessionAsync();
                    yield return Finished(game);
                    yield return Finished(end);
                    Assert.AreEqual(withdrawsConsent ? 0 : 1, ended, "Session ends raised");
                }
            }
            finally
            {
                FlockEvents.OnSessionEnded -= count;
            }
        }

        [UnityTest]
        public IEnumerator CodeWaitingForTheStart_FindsTheSignInOver()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Sessions, FlockFakeTransport.Status(429, "{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                bool signedIn = true;
                async Task StartThenLook()
                {
                    await h.Client.Analytics.StartSessionAsync();
                    signedIn = h.Client.IsAuthenticated;
                }
                Task game = StartThenLook();
                Assert.AreEqual(1, transport.CountTo(Sessions), "The first try went out");
                h.Client.Authentication.Logout();
                yield return Finished(game);
                Assert.IsFalse(signedIn);
            }
        }

        [UnityTest]
        public IEnumerator CodeWaitingForTheStart_MayStartFlockAgainInsideAShutdown()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Sessions, FlockFakeTransport.Status(429, "{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                FlockClient next = null;
                async Task StartThenRestartFlock()
                {
                    await h.Client.Analytics.StartSessionAsync();
                    FlockClient.Shutdown();
                    next = h.CreateAgain();
                }
                Task game = StartThenRestartFlock();
                FlockClient.Shutdown();
                yield return Finished(game);
                Assert.IsNotNull(next);
                Assert.AreSame(next, FlockClient.Instance, "The one the game started stays");
            }
        }

        [UnityTest]
        public IEnumerator ASessionStartingWhenThePlayerSignsOut_DoesNotStart()
        {
            FlockFakeTransport transport = new FlockFakeTransport()
                .On(SessionEnd, FlockFakeTransport.Status(503, "{}"))
                .On(Sessions, FlockFakeTransport.Ok("{\"session_id\":\"srv-1\"}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                h.Run(() => h.Client.Analytics.StartSessionAsync());
                Task restart = h.Client.Analytics.StartSessionAsync();
                yield return FlockTestWait.Until(() => transport.CountTo(SessionEnd) == 1, "The earlier session's end went out");
                h.Client.Authentication.Logout();
                yield return Finished(restart);
                Assert.IsFalse(h.Client.HasActiveSession);
            }
        }

        // A session that timed out starts the next one once its end was sent, which may be after the game shut Flock down.
        [Test]
        public void ASessionStartingOnAClientThatShutDown_DoesNotStart()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Sessions, FlockFakeTransport.Ok("{\"session_id\":\"srv-1\"}"));
            int started = 0;
            Action<string> heard = _ => started++;
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                FlockClient ended = h.Client;
                h.Run(() => ended.Analytics.StartSessionAsync());
                FlockClient.Shutdown();
                FlockEvents.OnSessionStarted += heard;
                try
                {
                    Assert.IsNull(h.Run(() => ended.Analytics.StartSessionAsync()));
                    Assert.AreEqual(0, started);
                }
                finally { FlockEvents.OnSessionStarted -= heard; }
            }
        }

        [UnityTest]
        public IEnumerator ASessionStartedWhileAWithdrawnOnesRegistrationIsOnItsWay_IsRegisteredAtOnce()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Sessions, FlockFakeTransport.Ok("{\"session_id\":\"srv-1\"}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                transport.GateNext(Sessions);
                Task first = h.Client.Analytics.StartSessionAsync();
                h.Client.Analytics.SetConsent(false);
                h.Client.Analytics.SetConsent(true);
                Task second = h.Client.Analytics.StartSessionAsync();
                Assert.AreEqual(2, transport.CountTo(Sessions));
                transport.ReleaseGate();
                yield return Finished(first);
                yield return Finished(second);
            }
        }

        [UnityTest]
        public IEnumerator ConsentGivenAgainByCodeWaitingForTheStart_KeepsTheCrashMarker()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Sessions, FlockFakeTransport.Status(429, "{}"));
            FlockAnalyticsProvider.TrackTerminationInTheEditorForTesting = true;
            try
            {
                using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
                {
                    string marker = System.IO.Path.Combine(h.Client.AnalyticsLaunches.Folder, FlockAnalyticsLaunches.TerminationMarkerFileName);
                    Assert.IsTrue(System.IO.File.Exists(marker), "Precondition");
                    async Task StartThenConsent()
                    {
                        await h.Client.Analytics.StartSessionAsync();
                        h.Client.Analytics.SetConsent(true);
                    }
                    Task game = StartThenConsent();
                    h.Client.Analytics.SetConsent(false);
                    yield return Finished(game);
                    Assert.IsTrue(h.Client.Analytics.HasConsent);
                    Assert.IsTrue(System.IO.File.Exists(marker), "This launch is still watched for a crash");
                }
            }
            finally
            {
                FlockAnalyticsProvider.TrackTerminationInTheEditorForTesting = false;
            }
        }

        [Test]
        public void ASessionEndedByAHandlerOfTheWithdrawal_IsDiscarded()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Sessions, FlockFakeTransport.Ok("{\"session_id\":\"srv-1\"}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                h.Run(() => h.Client.Analytics.StartSessionAsync());
                Action<bool> endIt = granted => { if (!granted) h.Run(() => h.Client.Analytics.EndSessionAsync()); };
                FlockEvents.OnConsentChanged += endIt;
                try { h.Client.Analytics.SetConsent(false); }
                finally { FlockEvents.OnConsentChanged -= endIt; }
                h.Client.Analytics.SetConsent(true);
                h.Run(() => h.Client.Analytics.FlushAsync());
                Assert.AreEqual(0, transport.CountTo(SessionEnd));
            }
        }

        [Test]
        public void AnEndWithNoQueueErasedByItsOwnHandler_IsNotSent([Values] bool erases)
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Sessions, FlockFakeTransport.Ok("{\"session_id\":\"srv-1\"}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: false))
            {
                h.Run(() => h.Client.Analytics.StartSessionAsync());
                Action<FlockSessionEndedArgs> erase = _ => { if (erases) h.Client.Analytics.EraseLocalAnalyticsData(); };
                FlockEvents.OnSessionEnded += erase;
                try { h.Run(() => h.Client.Analytics.EndSessionAsync()); }
                finally { FlockEvents.OnSessionEnded -= erase; }
                Assert.AreEqual(erases ? 0 : 1, transport.CountTo(SessionEnd));
            }
        }

        [Test]
        public void ASignOut_LeavesNoSessionWhenTheGameStartsOneAtEveryEnd()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(Sessions, FlockFakeTransport.Ok("{\"session_id\":\"srv-1\"}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                h.Run(() => h.Client.Analytics.StartSessionAsync());
                int ended = 0;
                Action<FlockSessionEndedArgs> startAnother = _ =>
                {
                    ended++;
                    h.Run(() => h.Client.Analytics.StartSessionAsync());
                };
                FlockEvents.OnSessionEnded += startAnother;
                try { h.Client.Authentication.Logout(); }
                finally { FlockEvents.OnSessionEnded -= startAnother; }
                Assert.AreEqual(1, ended, "Sessions ended");
                Assert.IsFalse(h.Client.HasActiveSession);
            }
        }

        [UnityTest]
        public IEnumerator ASessionStartingWhenConsentIsWithdrawn_DoesNotStart([Values] bool withdraws)
        {
            FlockFakeTransport transport = new FlockFakeTransport()
                .On(SessionEnd, FlockFakeTransport.Status(503, "{}"))
                .On(Sessions, FlockFakeTransport.Ok("{\"session_id\":\"srv-1\"}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                h.Run(() => h.Client.Analytics.StartSessionAsync());
                Task restart = h.Client.Analytics.StartSessionAsync();
                yield return FlockTestWait.Until(() => transport.CountTo(SessionEnd) == 1, "The earlier session's end went out");
                if (withdraws)
                    h.Client.Analytics.SetConsent(false);
                yield return Finished(restart);
                Assert.AreEqual(withdraws ? 1 : 2, transport.AllTo(Sessions).FindAll(request => request.Method == "POST").Count, "Registrations");
                Assert.AreEqual(!withdraws, h.Client.HasActiveSession, "No session runs without consent");
            }
        }

        // Withdrawing keeps the queue for a player who consents again; erasing empties it.
        [UnityTest]
        public IEnumerator WhatWasQueued_IsKeptUnlessErased(
            [Values(WhileItWaits.ErasesLocalData, WhileItWaits.WithdrawsAndGivesConsentAgain)] WhileItWaits action)
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(LogEvents, FlockFakeTransport.Status(503, "{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                h.Client.Analytics.LogDiagnosticEvent("queued");
                Task flush = h.Client.Analytics.FlushAsync();
                yield return ActWhileItWaits(h, LogEvents, action, 1);
                yield return Finished(flush);
                transport.On(LogEvents, FlockFakeTransport.Ok("{}"));
                h.Run(() => h.Client.Analytics.FlushAsync());
                Assert.AreEqual(action == WhileItWaits.ErasesLocalData ? 1 : 2, transport.CountTo(LogEvents));
            }
        }

        // A queued end registers its session first; answered only after the player acted, the end must not follow.
        [UnityTest]
        public IEnumerator AQueuedEndWhoseRegistrationWasOnItsWay_IsNotSent([Values] WhileItWaits action)
        {
            FlockFakeTransport transport = new FlockFakeTransport()
                .On(SessionEnd, FlockFakeTransport.Ok("{}"))
                .On(Sessions, FlockFakeTransport.Status(400, "{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                h.Run(() => h.Client.Analytics.StartSessionAsync());
                transport.On(Sessions, FlockFakeTransport.Ok("{\"session_id\":\"srv-1\"}"));
                transport.GateNext(Sessions);
                Task end = h.Client.Analytics.EndSessionAsync();
                yield return FlockTestWait.Until(() => transport.CountTo(Sessions) == 2, "The end's registration went out");
                Act(h, action);
                transport.ReleaseGate();
                yield return Finished(end);
                Assert.AreEqual(action == WhileItWaits.Nothing ? 1 : 0, transport.CountTo(SessionEnd), $"Session ends sent ({action})");
            }
        }

        // Consent does not gate a purchase record, so nothing the player does about analytics stops it.
        [UnityTest]
        public IEnumerator ATransaction_IsSentAgainWhateverThePlayerDoes([Values] WhileItWaits action)
        {
            FlockFakeTransport transport = new FlockFakeTransport()
                .OnSequence(Transactions, FlockFakeTransport.Status(429, "{}"), FlockFakeTransport.Ok("{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                Task transaction = h.Client.Analytics.RecordTransactionAsync(4.99);
                yield return ActWhileItWaits(h, Transactions, action, 2);
                yield return Finished(transaction);
            }
        }

        // The records a purchase makes by itself need consent, unlike the one above; the purchase goes through either way.
        [UnityTest]
        public IEnumerator AShopsOwnRecords_StopWithConsentOrTheLocalData([Values] WhileItWaits action)
        {
            FlockFakeTransport transport = WithAPurchase().On(Transactions, FlockFakeTransport.Status(429, "{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                h.Run(() => h.Client.Shop.PurchaseAsync("item-1"));
                yield return FlockTestWait.Until(() => transport.CountTo(Transactions) == 2, "Started and Purchased went out once");
                int logged = h.Logger.Warnings.Count + h.Logger.Errors.Count;
                Act(h, action);
                DateTime until = DateTime.UtcNow.AddSeconds(1);
                while (DateTime.UtcNow < until)
                    yield return null;
                Assert.AreEqual(action == WhileItWaits.Nothing ? 4 : 2, transport.CountTo(Transactions), $"Records sent in all ({action})");
                if (action != WhileItWaits.Nothing)
                    Assert.AreEqual(logged, h.Logger.Warnings.Count + h.Logger.Errors.Count, "A stopped record logs no warning or error");
            }
        }

        [Test]
        public void AShopsOwnRecords_AreSentOnlyWithConsent([Values(true, false)] bool consents)
        {
            FlockFakeTransport transport = WithAPurchase().On(Transactions, FlockFakeTransport.Ok("{}"));
            using (FlockTestClient h = CreateRetryingClient(transport, queuesOnDisk: true))
            {
                h.Client.Analytics.SetConsent(consents);
                Assert.AreEqual("pur-1", h.Run(() => h.Client.Shop.PurchaseAsync("item-1")).PurchaseId, "The purchase goes through");
                Assert.AreEqual(consents ? 2 : 0, transport.CountTo(Transactions), "Records a purchase makes by itself");
                h.Run(async () => await h.Client.Analytics.RecordTransactionAsync(4.99));
                Assert.AreEqual(consents ? 3 : 1, transport.CountTo(Transactions), "One the game records itself is sent either way");
            }
        }

        private static FlockFakeTransport WithAPurchase() => new FlockFakeTransport()
            .On(FlockEndpoints.ShopItemById("item-1"), FlockFakeTransport.Ok("{\"id\":\"item-1\",\"name\":\"Gold Pack\",\"type\":\"currency_pack\",\"price\":100,\"currency\":\"USD\"}"))
            .On(FlockEndpoints.ShopTransaction, FlockFakeTransport.Ok("{\"purchase_id\":\"pur-1\",\"item_type\":\"currency_pack\"}"));

        [Test]
        public void OnConsentChanged_FiresOnGrantAndRevoke()
        {
            FlockClient client = CreateClient(requireExplicitConsent: true);
            bool? lastValue = null;
            Action<bool> handler = granted => lastValue = granted;
            FlockEvents.OnConsentChanged += handler;

            try
            {
                client.Analytics.SetConsent(true);
                Assert.AreEqual(true, lastValue);

                client.Analytics.SetConsent(false);
                Assert.AreEqual(false, lastValue);
            }
            finally
            {
                FlockEvents.OnConsentChanged -= handler;
            }
        }
    }
}
