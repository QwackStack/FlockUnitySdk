using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Flock.Analytics;
using Flock.Http;
using Flock.Tests.Support;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Flock.Tests.PlayMode
{
    // The heartbeat the running session raises, driven by the real player loop: it heals a failed registration and records
    // nothing on the Game Metrics dashboards, which are the game's.
    public class FlockHeartbeatTests
    {
        private string _runFolder;
        private string _folder;
        private FlockTestClient _h;

        [SetUp]
        public void SetUp()
        {
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
            _runFolder = FlockAnalyticsLaunches.FolderForTesting;
            _folder = Path.Combine(Path.GetTempPath(), "flock_heartbeat_" + Guid.NewGuid().ToString("N"));
            FlockAnalyticsLaunches.FolderForTesting = _folder;
        }

        [TearDown]
        public void TearDown()
        {
            _h?.Dispose();
            _h = null;
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
            FlockAnalyticsLaunches.FolderForTesting = _runFolder;
            if (Directory.Exists(_folder))
                Directory.Delete(_folder, true);
        }

        [UnityTest]
        public IEnumerator AHeartbeatHealsTheSessionAndRecordsNoGameplayEvent()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.OnSequence(FlockEndpoints.AnalyticsSessions,
                FlockFakeTransport.Status(503, "{}"),
                FlockFakeTransport.Ok("{\"session_id\":\"01HEARTBEATSESSION00000000\"}"));
            transport.Default(request => FlockFakeTransport.Ok("{\"ok\":true}"));
            _h = FlockTestClient.Create(transport, config => config.AnalyticsConfig.HeartbeatIntervalSeconds = 0.3f);
            _h.LoginAs("player-a");
            _h.SetReachable(true);
            // What signing in runs: it wires the session and its heartbeat.
            _h.Run(() => _h.Client.Analytics.InitializeAsync(System.Threading.CancellationToken.None));
            _h.Run(() => _h.Client.Analytics.StartSessionAsync());
            Assert.AreEqual(1, transport.CountTo(FlockEndpoints.AnalyticsSessions), "Precondition: the first registration failed");

            // The heartbeat's own work, seen from outside: it registers the session again.
            yield return FlockTestWait.Until(() => transport.CountTo(FlockEndpoints.AnalyticsSessions) >= 2, "A heartbeat ran and healed the registration");

            Task flush = _h.Client.Analytics.FlushAsync();
            yield return FlockTestWait.Until(() => flush.IsCompleted, "The flush ended");

            Assert.IsFalse(transport.AllTo(FlockEndpoints.AnalyticsEvents).Any(r => r.JsonBody.Contains("sdk_heartbeat")),
                "The heartbeat records nothing on the Game Metrics dashboards");
        }

        // A phone game sent to the background runs no frame, and is often ended there: what the server took by then must be off the
        // disk already, or the next launch sends it a second time. Over a real connection; frames stop here as the test holds the main thread.
        [UnityTest]
        public IEnumerator WhatTheServerTookWhileNoFrameRan_IsNotKeptForTheNextLaunch([Values(true, false)] bool logEntry, [Values("200 OK", "503 Down")] string status)
        {
            _h = FlockTestClient.Create(new FlockFakeTransport());
            _h.LoginAs("player-a");
            _h.SetReachable(true);
            if (logEntry)
                _h.Client.Analytics.LogDiagnosticEvent("made_before_leaving");
            else
                _h.Client.Analytics.TrackEvent("made_before_leaving");
            string file = Directory.EnumerateFiles(_folder, "*.evt", SearchOption.AllDirectories).Single(path => File.ReadAllText(path).Contains("made_before_leaving"));

            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int answered = 0;
            Thread server = new Thread(() =>
            {
                try
                {
                    using (TcpClient client = listener.AcceptTcpClient())
                    {
                        client.GetStream().Read(new byte[16384], 0, 16384);
                        byte[] answer = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}");
                        client.GetStream().Write(answer, 0, answer.Length);
                        Interlocked.Increment(ref answered);
                        client.Client.Shutdown(SocketShutdown.Send);
                        client.GetStream().Read(new byte[16384], 0, 16384);
                    }
                }
                catch (Exception)
                {
                    // Stopped with the test.
                }
            }) { IsBackground = true };
            server.Start();
            try
            {
                FlockHttpClient.Configure(new ToThisMachine(((IPEndPoint)listener.LocalEndpoint).Port));
                Task flush = _h.Client.Analytics.FlushAsync();
                System.Diagnostics.Stopwatch noFrames = System.Diagnostics.Stopwatch.StartNew();
                while (noFrames.Elapsed.TotalSeconds < 10 && Volatile.Read(ref answered) == 0)
                    Thread.Sleep(10);
                Assert.AreEqual(1, answered, "Precondition: the server answered");
                noFrames.Restart();
                while (noFrames.Elapsed.TotalSeconds < (status.StartsWith("200") ? 10 : 1) && File.Exists(file))
                    Thread.Sleep(10);

                Assert.AreEqual(!status.StartsWith("200"), File.Exists(file), "Only what the server took is gone before the next frame");
                yield return FlockTestWait.Until(() => flush.IsCompleted, "The flush ended");
            }
            finally
            {
                listener.Stop();
            }
        }

        // The SDK's own connection, with the test's address in place of the made-up one.
        private sealed class ToThisMachine : IFlockHttpAdapter
        {
            private readonly SystemNetHttpAdapter _real = new SystemNetHttpAdapter(TimeSpan.FromSeconds(10));
            private readonly string _address;

            internal ToThisMachine(int port) => _address = "http://127.0.0.1:" + port;

            public Task<FlockHttpResponse> SendAsync(FlockHttpRequest request, CancellationToken cancellationToken)
            {
                request.Url = request.Url.Replace("https://test.invalid", _address);
                return _real.SendAsync(request, cancellationToken);
            }
        }
    }
}
