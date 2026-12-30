using Flock.Logging;
using System;
using System.Collections;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Flock.Analytics;
using Flock.Auth;
using Flock.Config;
using Flock.Http;
using UnityEngine;

namespace Flock.Tests.Support
{
    // Creates a real FlockClient wired to a FlockFakeTransport, with a quiet analytics config,
    // retries off, offline cache on (temp dir), and a Dispose() that tears everything down.
    // Use inside `using (FlockTestClient h = FlockTestClient.Create(transport)) { ... }`.
    public sealed class FlockTestClient : IDisposable
    {
        private const string PrefAccessToken = "Flock.AccessToken";
        private const string PrefRefreshToken = "Flock.RefreshToken";
        private const string PrefAuthMethod = "flock_auth_method";

        // What the editor itself has saved under these keys, put back when this client goes: running the suite in an
        // open editor would otherwise sign the developer's Play Mode player out and forget their consent answer.
        private static readonly string[] DevelopersPrefs =
            { PrefAccessToken, PrefRefreshToken, PrefAuthMethod, "flock_analytics_consent", "flock_analytics_consent_set",
              Flock.Analytics.FlockDefaultEvents.FirstLaunchRecordedPrefFor(FlockTestGame.Key),
              Flock.Analytics.FlockDefaultEvents.LastAppVersionPrefFor(FlockTestGame.Key) };
        private SavedPrefs _developersPrefs;

        public FlockClient Client { get; }
        public FlockFakeTransport Transport { get; }
        public string SnapshotDirectory { get; }

        /// <summary>What the SDK logged during the test — assert on it rather than letting errors vanish.</summary>
        public RecordingFlockLogger Logger { get; }

        /// <summary>Where the client keeps its saved sign-in, for a test that writes it the way another run of the game would.</summary>
        public ITokenStore TokenStore { get; }

        private readonly FlockInitConfig _config;

        private FlockTestClient(FlockClient client, FlockFakeTransport transport, string snapshotDir, RecordingFlockLogger logger, FlockInitConfig config)
        {
            Client = client;
            Transport = transport;
            SnapshotDirectory = snapshotDir;
            Logger = logger;
            _config = config;
            TokenStore = config.TokenStore;
        }

        private static readonly string[] ConsentPrefs = { "flock_analytics_consent", "flock_analytics_consent_set" };

        /// <summary>Removes this machine's saved consent answer for a test; disposing puts the developer's own answer back.</summary>
        public static IDisposable SetConsentAnswerAside() => SetAside(ConsentPrefs);

        /// <summary>Removes these saved values of this machine for a test; disposing puts them back as they were.</summary>
        public static IDisposable SetAside(params string[] prefs)
        {
            SavedPrefs saved = SavedPrefs.Take(prefs);
            foreach (string key in prefs)
                PlayerPrefs.DeleteKey(key);
            return new PrefsAside(prefs, saved);
        }

        private sealed class PrefsAside : IDisposable
        {
            private readonly string[] _prefs;
            private SavedPrefs _saved;
            public PrefsAside(string[] prefs, SavedPrefs saved)
            {
                _prefs = prefs;
                _saved = saved;
            }

            public void Dispose()
            {
                _saved?.PutBack(_prefs);
                _saved = null;
            }
        }

        // `tweak` lets a test override the config (e.g. pin a fixed snapshot dir for a relaunch test).
        public static FlockTestClient Create(FlockFakeTransport transport, Action<FlockInitConfig> tweak = null)
        {
            SavedPrefs developersPrefs = SavedPrefs.Take(DevelopersPrefs);
            ClearAuthPrefs();
            string dir = Path.Combine(Path.GetTempPath(), "flock_test_" + Guid.NewGuid().ToString("N"));

            FlockAnalyticsConfig analytics = new FlockAnalyticsConfig
            {
                PersistSessionOnDisk = false,
                AutoStartSession = false,
                // The SDK's own events (app_open at every Create) stay out of tests that count events; their own tests turn them on.
                SendDefaultEvents = false,
                HeartbeatIntervalSeconds = 0f,
                EventBufferFlushIntervalSeconds = 0f
            };

            FlockInitConfig config = new FlockInitConfig(
                "https://test.invalid", "test-key", "test-game", "1.0.0",
                analyticsConfig: analytics,
                retryPolicy: new RetryPolicy { MaxRetries = 0, InitialDelay = TimeSpan.Zero })
            {
                GameVersionId = "test-gvid",
                EnableOfflineCache = true,
                OfflineCacheDirectory = dir
            };
            tweak?.Invoke(config);

            // Recording, not silent: keeps Debug.LogError out of the run (the framework fails a test on an
            // unexpected one) while still letting a test assert what the SDK reported.
            RecordingFlockLogger logger = new RecordingFlockLogger();
            FlockClient client = FlockClient.Create(config, logger);
            // The constructor rebuilds the real transport from HttpTimeout — re-apply the fake after Create.
            FlockHttpClient.Configure(transport);
            return new FlockTestClient(client, transport, config.OfflineCacheDirectory, logger, config) { _developersPrefs = developersPrefs };
        }

        // Starts Flock again after a shutdown, with the same config, saved sign-in and transport, the way a game's next Create does;
        // Dispose shuts it down. Client stays the first one.
        public FlockClient CreateAgain()
        {
            FlockClient client = FlockClient.Create(_config, Logger);
            FlockHttpClient.Configure(Transport);
            return client;
        }

        // Force the reachability seam. false = the SDK treats the network as down.
        public void SetReachable(bool reachable) => Client.ReachabilityProbe = () => reachable;

        // Establish an authenticated player without the login round-trip (SetTokens is internal to Runtime).
        public void LoginAs(string playerId) => LoginWithToken(MakeJwt(playerId, 3600), "refresh-" + playerId);

        // Signs in with exactly this access token (an expired one included), for a test that reads it back off a request.
        public void LoginWithToken(string accessToken, string refreshToken) => Client.SetTokens(accessToken, refreshToken);

        // Safe to block inline: the fake always returns completed tasks, so every await resolves synchronously.
        public T Run<T>(Func<Task<T>> action) => action().GetAwaiter().GetResult();
        public void Run(Func<Task> action) => action().GetAwaiter().GetResult();

        /// <summary>Yields frames until no client's token refresh is on its way, so an answer lands in the test that sent it, never in the next test's client.</summary>
        public static IEnumerator UntilEveryRefreshIsAnswered(float seconds = 5f)
            => FlockTestWait.Until(() => !FlockClient.AnyRefreshOnItsWay, "Every token refresh a test sent was answered before the next test began", seconds);

        // Unsigned JWT with just the claims the SDK reads; nonce keeps two tokens for the same player distinct.
        public static string MakeJwt(string playerId, int expiresInSeconds, string nonce = "0")
        {
            long exp = DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds).ToUnixTimeSeconds();
            string payload = $"{{\"sub\":\"{playerId}\",\"exp\":{exp},\"nonce\":\"{nonce}\"}}";
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return $"header.{encoded}.signature";
        }

        public void Dispose()
        {
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
            ClearAuthPrefs();
            _developersPrefs?.PutBack(DevelopersPrefs);
            FlockHttpClient.Configure(TimeSpan.FromSeconds(30)); // restore real transport
            try
            {
                if (Directory.Exists(SnapshotDirectory))
                    Directory.Delete(SnapshotDirectory, true);
            }
            catch (Exception)
            {
                // temp-dir cleanup is best-effort
            }
        }

        /// <summary>PlayerPrefs values as they were, of whichever type each was saved with.</summary>
        internal sealed class SavedPrefs
        {
            private const string NotThere = "\u0001";
            private readonly System.Collections.Generic.List<(string Key, string Text, int Number, float Fraction)> _values =
                new System.Collections.Generic.List<(string, string, int, float)>();

            public static SavedPrefs Take(string[] keys)
            {
                SavedPrefs saved = new SavedPrefs();
                foreach (string key in keys)
                {
                    if (PlayerPrefs.HasKey(key))
                        saved._values.Add((key, PlayerPrefs.GetString(key, NotThere), PlayerPrefs.GetInt(key, int.MinValue), PlayerPrefs.GetFloat(key, float.NaN)));
                }
                return saved;
            }

            public void PutBack(string[] keys)
            {
                foreach (string key in keys)
                    PlayerPrefs.DeleteKey(key);
                foreach ((string key, string text, int number, float fraction) in _values)
                {
                    if (text != NotThere)
                        PlayerPrefs.SetString(key, text);
                    else if (number != int.MinValue)
                        PlayerPrefs.SetInt(key, number);
                    else if (!float.IsNaN(fraction))
                        PlayerPrefs.SetFloat(key, fraction);
                }
                PlayerPrefs.Save();
            }
        }

        private static void ClearAuthPrefs()
        {
            PlayerPrefs.DeleteKey(PrefAccessToken);
            PlayerPrefs.DeleteKey(PrefRefreshToken);
            PlayerPrefs.DeleteKey(FlockTestGame.AccessTokenPref);
            PlayerPrefs.DeleteKey(FlockTestGame.RefreshTokenPref);
            PlayerPrefs.DeleteKey(PrefAuthMethod);
        }
    }

    /// <summary>Shuts down a client a test left behind (a UnityTest whose wait failed inside a nested coroutine never runs its Dispose), so only that test fails.</summary>
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class ShutDownAClientLeftBehindAttribute : Attribute, NUnit.Framework.ITestAction
    {
        public NUnit.Framework.ActionTargets Targets => NUnit.Framework.ActionTargets.Test;

        public void BeforeTest(NUnit.Framework.Interfaces.ITest test)
        {
        }

        public void AfterTest(NUnit.Framework.Interfaces.ITest test)
        {
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
        }
    }
}
