using UnityEngine.TestTools;
using System.Collections;
using Flock.Logging;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Flock.Analytics;
using Flock.Auth;
using Flock.Config;
using Flock.Exceptions;
using Flock.Http;
using Flock.Models;
using Flock.Tests.Support;
using NUnit.Framework;
using UnityEngine;

namespace Flock.Tests.Editor
{
    // Behavioral coverage for the auth feature through the real FlockClient + FlockAuthProvider,
    // driven by a scripted fake transport: login/register/logout/restore lifecycle (including the
    // login -> data -> logout -> re-login flow), silent 401 refresh, and the guard rails on the
    // password-reset / email-verification / revoke / name-available methods. Hermetic — no backend.
    public class FlockAuthProviderTests
    {
        // A refresh still on its way would hand its answer to the next test's client.
        [UnityTearDown]
        public IEnumerator EveryRefreshIsAnsweredBeforeTheNextTest()
        {
            yield return FlockTestClient.UntilEveryRefreshIsAnswered();
        }

        // The test game's own sign-in (the editor keeps each game's apart).
        private static readonly string PrefAccessToken = FlockTestGame.AccessTokenPref;
        private static readonly string PrefRefreshToken = FlockTestGame.RefreshTokenPref;
        private const string PrefAuthMethod = "flock_auth_method";    // FlockAuthProvider persisted login method

        // Scripted transport: routes each request through the test's responder and records
        // everything sent so tests can assert on URLs, Authorization headers, and bodies.
        private sealed class ScriptedAdapter : IFlockHttpAdapter
        {
            public readonly List<FlockHttpRequest> Requests = new List<FlockHttpRequest>();
            private readonly Func<FlockHttpRequest, FlockHttpResponse> _respond;
            public ScriptedAdapter(Func<FlockHttpRequest, FlockHttpResponse> respond) { _respond = respond; }

            public Task<FlockHttpResponse> SendAsync(FlockHttpRequest request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                return Task.FromResult(_respond(request));
            }
        }

        [SetUp]
        public void SetUp()
        {
            ClearAuthPrefs();
        }

        [TearDown]
        public void TearDown()
        {
            if (FlockClient.IsInitialized)
                FlockClient.Shutdown();
            ClearAuthPrefs();
            // Restore the real platform transport so a fake can't leak into the next test.
            FlockHttpClient.Configure(TimeSpan.FromSeconds(30));
        }

        private static void ClearAuthPrefs()
        {
            FlockTestGame.ForgetSavedSignIns();
            PlayerPrefs.DeleteKey(PrefAuthMethod);
        }

        // Mirrors FlockAnalyticsConsentTests: the fake adapter must be (re-)applied after Create,
        // because FlockClient's constructor rebuilds the real transport from HttpTimeout.
        private static FlockClient CreateClient(ScriptedAdapter adapter)
        {
            FlockAnalyticsConfig analyticsConfig = new FlockAnalyticsConfig
            {
                PersistSessionOnDisk = false,
                AutoStartSession = false,
                HeartbeatIntervalSeconds = 0f,
                EventBufferFlushIntervalSeconds = 0f
            };

            FlockInitConfig initConfig = new FlockInitConfig(
                "https://test.invalid", "test-key", "test-game", "1.0.0",
                analyticsConfig: analyticsConfig,
                retryPolicy: new RetryPolicy { MaxRetries = 0, InitialDelay = TimeSpan.Zero })
            {
                GameVersionId = "test-gvid",
                EnableOfflineCache = false
            };

            FlockClient client = FlockClient.Create(initConfig, new NullFlockLogger());
            FlockHttpClient.Configure(adapter);
            return client;
        }

        // Safe to block inline: the scripted adapter always returns completed tasks, so every await
        // resolves synchronously — and login touches SystemInfo/Time APIs that need the main thread.
        private static T Run<T>(Func<Task<T>> action) => action().GetAwaiter().GetResult();
        private static void Run(Func<Task> action) => action().GetAwaiter().GetResult();

        // Unsigned JWT with just the claims the SDK reads; nonce keeps two tokens for the same player distinct.
        private static string MakeJwt(string playerId, int expiresInSeconds, string nonce = "0")
        {
            long exp = DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds).ToUnixTimeSeconds();
            string payload = $"{{\"sub\":\"{playerId}\",\"exp\":{exp},\"nonce\":\"{nonce}\"}}";
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return $"header.{encoded}.signature";
        }

        private static FlockHttpResponse Ok(string body)
            => new FlockHttpResponse { Result = FlockHttpResult.Success, StatusCode = 200, Body = body };

        private static FlockHttpResponse Coded(int status, string code)
            => new FlockHttpResponse
            {
                Result = FlockHttpResult.Success,
                StatusCode = status,
                Body = "{\"detail\":{\"code\":\"" + code + "\",\"message\":\"test\"}}"
            };

        private static string LoginBody(string playerId, string jwt, string refreshToken)
            => $"{{\"player_id\":\"{playerId}\",\"access_token\":\"{jwt}\",\"refresh_token\":\"{refreshToken}\"}}";

        // Answers login with the given token, everything else with 200 {} (analytics init etc.).
        private static ScriptedAdapter LoginAdapter(string jwt, string refreshToken = "refresh-1")
            => new ScriptedAdapter(request =>
                request.Url.Contains(FlockEndpoints.PlayerLogin) || request.Url.Contains(FlockEndpoints.PlayerLoginDevice)
                    ? Ok(LoginBody("player-a", jwt, refreshToken))
                    : Ok("{}"));

        // ---- Login happy path & failure shapes ----

        [Test]
        public void LoginWithEmail_Success_SetsSession_And_FiresOnAuthenticated()
        {
            string jwt = MakeJwt("player-a", 3600);
            ScriptedAdapter adapter = LoginAdapter(jwt);
            FlockClient client = CreateClient(adapter);

            FlockAuthInfo received = null;
            Action<FlockAuthInfo> handler = info => received = info;
            FlockEvents.OnAuthenticated += handler;
            try
            {
                PlayerLoginResponse response = Run(() => client.Authentication.LoginWithEmailAsync("p@x.com", "pw"));

                Assert.AreEqual(jwt, response.AccessToken);
                Assert.IsTrue(client.IsAuthenticated);
                Assert.AreEqual("player-a", client.CurrentPlayerId);
                Assert.IsNotNull(received);
                Assert.AreEqual("player-a", received.PlayerId);
                Assert.AreEqual(FlockAuthMethod.Email, received.Method);

                FlockHttpRequest login = adapter.Requests.Find(r => r.Url.Contains(FlockEndpoints.PlayerLogin));
                StringAssert.Contains("\"login_type\":\"email\"", login.JsonBody);
                Assert.IsFalse(login.Headers.ContainsKey("Authorization"), "Login must be pre-auth (API key only).");
            }
            finally
            {
                FlockEvents.OnAuthenticated -= handler;
            }
        }

        [Test]
        public void Login_EmptyAccessTokenInResponse_ThrowsAuth()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Ok(LoginBody("player-a", "", "r")));
            FlockClient client = CreateClient(adapter);

            Assert.Throws<FlockAuthException>(() => Run(() => client.Authentication.LoginWithEmailAsync("p@x.com", "pw")));
            Assert.IsFalse(client.IsAuthenticated);
        }

        [Test]
        public void Login_UnparseableJwt_ThrowsAuth()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Ok(LoginBody("player-a", "not-a-jwt", "r")));
            FlockClient client = CreateClient(adapter);

            Assert.Throws<FlockAuthException>(() => Run(() => client.Authentication.LoginWithEmailAsync("p@x.com", "pw")));
            Assert.IsFalse(client.IsAuthenticated);
        }

        // ---- Register: already-registered swallow ----

        [Test]
        public void Register_AlreadyRegisteredCode_ReturnsNullInsteadOfThrowing()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Coded(400, "player.email_already_registered"));
            FlockClient client = CreateClient(adapter);

            PlayerLoginResponse response = Run(() => client.Authentication.RegisterWithEmailAsync("p@x.com", "pw"));
            Assert.IsNull(response);
        }

        [Test]
        public void Register_OtherCodedError_Throws()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Coded(400, "player.invalid_registration_request"));
            FlockClient client = CreateClient(adapter);

            Assert.Throws<FlockValidationException>(() => Run(() => client.Authentication.RegisterWithEmailAsync("p@x.com", "pw")));
        }

        // The empty answer alone tells the developer nothing.
        [Test]
        public void Register_EmailAlreadyRegistered_WarnsToSignInInstead()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.PlayerRegister, FlockFakeTransport.Coded(400, "player.email_already_registered"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                Assert.IsNull(h.Run(() => h.Client.Authentication.RegisterWithEmailAsync("p@x.com", "pw")));

                Assert.IsTrue(h.Logger.Logged(h.Logger.Warnings, "That email already has an account"), string.Join("\n", h.Logger.Warnings));
                Assert.IsTrue(h.Logger.Logged(h.Logger.Warnings, "LoginWithEmailAsync"));
                Assert.IsFalse(h.Logger.Logged(h.Logger.Warnings, "p@x.com"), "Never the address itself");
            }
        }

        // A game's own cancel is not a failure of the sign-in, nor a fault to report.
        [TestCase(true)]
        [TestCase(false)]
        public void ACancelledSignIn_EndsAsCancelled(bool login)
        {
            using (CancellationTokenSource cancel = new CancellationTokenSource())
            using (FlockTestClient h = FlockTestClient.Create(new FlockFakeTransport().Default(request =>
            {
                cancel.Cancel();
                cancel.Token.ThrowIfCancellationRequested();
                return null;
            })))
            {
                Assert.Catch<OperationCanceledException>(() => h.Run(() => login
                    ? h.Client.Authentication.LoginWithEmailAsync("p@x.com", "pw", cancel.Token)
                    : h.Client.Authentication.RegisterWithEmailAsync("p@x.com", "pw", cancellationToken: cancel.Token)));

                Assert.IsFalse(h.Client.IsAuthenticated);
                CollectionAssert.IsEmpty(h.Logger.Errors, "Nothing to report");
            }
        }

        // Documented on the public docs site, so lock it: register goes through the same path as login.
        [Test]
        public void Register_Success_SignsThePlayerIn()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Ok(LoginBody("player-a", MakeJwt("player-a", 3600), "r")));
            FlockClient client = CreateClient(adapter);

            PlayerLoginResponse response = Run(() => client.Authentication.RegisterWithEmailAsync("p@x.com", "pw"));

            Assert.IsNotNull(response);
            Assert.IsTrue(client.IsAuthenticated, "Register returned a session but left the client signed out.");
            Assert.AreEqual("player-a", client.CurrentPlayerId);
        }

        // The already-registered swallow returns null WITHOUT signing in — the docs tell callers to follow with a login.
        [Test]
        public void Register_AlreadyRegistered_LeavesThePlayerSignedOut()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Coded(400, "player.device_already_registered"));
            FlockClient client = CreateClient(adapter);

            Assert.IsNull(Run(() => client.Authentication.RegisterWithDeviceAsync("device-1")));
            Assert.IsFalse(client.IsAuthenticated);
        }

        // ---- Logout ----

        [Test]
        public void Logout_ClearsSession_FiresOnLoggedOut_And_ClearsPersistedState()
        {
            FlockClient client = CreateClient(LoginAdapter(MakeJwt("player-a", 3600)));
            Run(() => client.Authentication.LoginWithEmailAsync("p@x.com", "pw"));
            Assert.IsTrue(PlayerPrefs.HasKey(PrefAccessToken), "Login should persist tokens via the editor store.");

            int loggedOutCount = 0;
            Action handler = () => loggedOutCount++;
            FlockEvents.OnLoggedOut += handler;
            try
            {
                client.Authentication.Logout();
            }
            finally
            {
                FlockEvents.OnLoggedOut -= handler;
            }

            Assert.AreEqual(1, loggedOutCount);
            Assert.IsFalse(client.IsAuthenticated);
            Assert.IsNull(client.CurrentPlayerId);
            Assert.IsFalse(PlayerPrefs.HasKey(PrefAccessToken));
            Assert.IsFalse(PlayerPrefs.HasKey(PrefAuthMethod));
        }

        [Test]
        public void Logout_WhenSignedOut_IsSafe_And_FiresNoEvent()
        {
            FlockClient client = CreateClient(new ScriptedAdapter(request => Ok("{}")));

            int loggedOutCount = 0;
            Action handler = () => loggedOutCount++;
            FlockEvents.OnLoggedOut += handler;
            try
            {
                client.Authentication.Logout();
            }
            finally
            {
                FlockEvents.OnLoggedOut -= handler;
            }

            Assert.AreEqual(0, loggedOutCount);
        }

        // ---- The lifecycle flow: login -> get data -> logout -> re-login -> get data ----

        [Test]
        public void FullLifecycle_Login_GetData_Logout_Relogin_GetsDataWithFreshToken()
        {
            string jwtFirst = MakeJwt("player-a", 3600, "first");
            string jwtSecond = MakeJwt("player-a", 3600, "second");
            int loginCount = 0;
            ScriptedAdapter adapter = new ScriptedAdapter(request =>
            {
                if (request.Url.Contains(FlockEndpoints.PlayerLogin))
                {
                    loginCount++;
                    return Ok(LoginBody("player-a", loginCount == 1 ? jwtFirst : jwtSecond, $"refresh-{loginCount}"));
                }
                if (request.Url.Contains("player_data/pd-1"))
                    return Ok("{\"result\":{\"id\":\"pd-1\",\"player_id\":\"player-a\"}}");
                return Ok("{}");
            });
            FlockClient client = CreateClient(adapter);

            // Login and read data as player-a.
            Run(() => client.Authentication.LoginWithEmailAsync("p@x.com", "pw"));
            PlayerData first = Run(() => client.Player.GetDataByIdAsync("pd-1"));
            Assert.AreEqual("pd-1", first.Id);
            FlockHttpRequest firstGet = adapter.Requests.Find(r => r.Url.Contains("player_data/pd-1"));
            Assert.AreEqual($"Bearer {jwtFirst}", firstGet.Headers["Authorization"]);

            // Logout: session gone locally.
            client.Authentication.Logout();
            Assert.IsFalse(client.IsAuthenticated);

            // Re-login: same player, fresh token — data reads again under the new credentials only.
            Run(() => client.Authentication.LoginWithEmailAsync("p@x.com", "pw"));
            Assert.AreEqual("player-a", client.CurrentPlayerId);
            PlayerData second = Run(() => client.Player.GetDataByIdAsync("pd-1"));
            Assert.AreEqual("pd-1", second.Id);

            FlockHttpRequest lastGet = adapter.Requests.FindLast(r => r.Url.Contains("player_data/pd-1"));
            Assert.AreEqual($"Bearer {jwtSecond}", lastGet.Headers["Authorization"]);
        }

        // ---- Silent 401 -> refresh -> retry plumbing ----

        [Test]
        public void DataRequest_401_SilentlyRefreshes_And_Retries()
        {
            string jwtOld = MakeJwt("player-a", 3600, "old");
            string jwtNew = MakeJwt("player-a", 3600, "new");
            int dataCalls = 0;
            ScriptedAdapter adapter = new ScriptedAdapter(request =>
            {
                if (request.Url.Contains(FlockEndpoints.PlayerLogin))
                    return Ok(LoginBody("player-a", jwtOld, "refresh-1"));
                if (request.Url.Contains(FlockEndpoints.PlayerTokenRefresh))
                    return Ok(LoginBody("player-a", jwtNew, "refresh-2"));
                if (request.Url.Contains("player_data/pd-1"))
                {
                    dataCalls++;
                    return dataCalls == 1 ? Coded(401, "player.invalid_refresh_token") : Ok("{\"result\":{\"id\":\"pd-1\"}}");
                }
                return Ok("{}");
            });
            FlockClient client = CreateClient(adapter);
            Run(() => client.Authentication.LoginWithEmailAsync("p@x.com", "pw"));

            PlayerData data = Run(() => client.Player.GetDataByIdAsync("pd-1"));

            Assert.AreEqual("pd-1", data.Id);
            Assert.AreEqual(2, dataCalls, "Expected the 401'd request to be retried once after refresh.");
            Assert.IsTrue(adapter.Requests.Exists(r => r.Url.Contains(FlockEndpoints.PlayerTokenRefresh)));
            FlockHttpRequest retried = adapter.Requests.FindLast(r => r.Url.Contains("player_data/pd-1"));
            Assert.AreEqual($"Bearer {jwtNew}", retried.Headers["Authorization"]);
        }

        // ---- Session restore ----

        [Test]
        public void TryRestoreSession_NoStoredTokens_ReturnsFalse_And_ReportsIt()
        {
            FlockClient client = CreateClient(new ScriptedAdapter(request => Ok("{}")));

            bool? reported = null;
            Action<bool> handler = restored => reported = restored;
            FlockEvents.OnSessionRestored += handler;
            try
            {
                bool restored = Run(() => client.Authentication.TryRestoreSessionAsync());
                Assert.IsFalse(restored);
                Assert.AreEqual(false, reported);
            }
            finally
            {
                FlockEvents.OnSessionRestored -= handler;
            }
        }

        [Test]
        public void TryRestoreSession_GarbageStoredTokens_ClearsThem_And_ReturnsFalse()
        {
            PlayerPrefs.SetString(PrefAccessToken, "garbage-token");
            PlayerPrefs.SetString(PrefRefreshToken, "garbage-refresh");
            FlockClient client = CreateClient(new ScriptedAdapter(request => Ok("{}")));

            bool restored = Run(() => client.Authentication.TryRestoreSessionAsync());

            Assert.IsFalse(restored);
            Assert.IsFalse(PlayerPrefs.HasKey(PrefAccessToken), "Unusable tokens should be cleared, not kept for a retry loop.");
        }

        [Test]
        public void TryRestoreSession_ValidStoredTokens_RestoresPlayer()
        {
            PlayerPrefs.SetString(PrefAccessToken, MakeJwt("player-r", 3600));
            PlayerPrefs.SetString(PrefRefreshToken, "refresh-r");
            FlockClient client = CreateClient(new ScriptedAdapter(request => Ok("{}")));

            bool restored = Run(() => client.Authentication.TryRestoreSessionAsync());

            Assert.IsTrue(restored);
            Assert.AreEqual("player-r", client.CurrentPlayerId);
        }

        [Test]
        public void TryRestoreSession_ExpiredToken_RefreshesThenRestores()
        {
            string jwtNew = MakeJwt("player-r", 3600, "renewed");
            PlayerPrefs.SetString(PrefAccessToken, MakeJwt("player-r", -3600, "expired"));
            PlayerPrefs.SetString(PrefRefreshToken, "refresh-r");
            ScriptedAdapter adapter = new ScriptedAdapter(request =>
                request.Url.Contains(FlockEndpoints.PlayerTokenRefresh)
                    ? Ok(LoginBody("player-r", jwtNew, "refresh-r2"))
                    : Ok("{}"));
            FlockClient client = CreateClient(adapter);

            bool restored = Run(() => client.Authentication.TryRestoreSessionAsync());

            Assert.IsTrue(restored);
            Assert.IsTrue(adapter.Requests.Exists(r => r.Url.Contains(FlockEndpoints.PlayerTokenRefresh)));
            Assert.AreEqual("player-r", client.CurrentPlayerId);
        }

        // No network at launch is no sign-out: a refresh that never reached the server keeps the sign-in, reported as
        // restored, and the next call refreshes the token again.
        [Test]
        public void TryRestoreSession_ExpiredToken_RefreshUnreachable_KeepsTheSignIn()
        {
            PlayerPrefs.SetString(PrefAccessToken, MakeJwt("player-r", -3600, "expired"));
            PlayerPrefs.SetString(PrefRefreshToken, "refresh-r");
            ScriptedAdapter adapter = new ScriptedAdapter(request =>
                request.Url.Contains(FlockEndpoints.PlayerTokenRefresh)
                    ? new FlockHttpResponse { Result = FlockHttpResult.ConnectionError, StatusCode = 0, Body = null }
                    : Ok("{}"));
            FlockClient client = CreateClient(adapter);
            int authenticated = 0;
            bool? restoredEvent = null;
            Action<FlockAuthInfo> onAuthenticated = _ => authenticated++;
            Action<bool> onRestored = value => restoredEvent = value;
            FlockEvents.OnAuthenticated += onAuthenticated;
            FlockEvents.OnSessionRestored += onRestored;
            try
            {
                bool restored = Run(() => client.Authentication.TryRestoreSessionAsync());

                Assert.IsTrue(restored);
                Assert.IsTrue(client.IsAuthenticated);
                Assert.AreEqual("player-r", client.CurrentPlayerId);
                Assert.AreEqual(1, authenticated);
                Assert.AreEqual(true, restoredEvent);
                Assert.IsTrue(PlayerPrefs.HasKey(PrefRefreshToken), "The saved sign-in is kept for the next try.");
            }
            finally
            {
                FlockEvents.OnAuthenticated -= onAuthenticated;
                FlockEvents.OnSessionRestored -= onRestored;
            }
        }

        [Test]
        public void Relaunch_LoginThenRecreateClient_RestoreSucceeds()
        {
            // First "launch": login persists tokens through the real editor store.
            FlockClient first = CreateClient(LoginAdapter(MakeJwt("player-a", 3600)));
            Run(() => first.Authentication.LoginWithEmailAsync("p@x.com", "pw"));

            // A real relaunch is process death — Shutdown() never runs and tokens stay on disk.
            // Shutdown() is an explicit teardown that clears the persisted session (FlockClient.Shutdown
            // -> ClearTokens -> store.Clear), so capture and re-seed what a dead process leaves behind.
            string savedAccess = PlayerPrefs.GetString(PrefAccessToken);
            string savedRefresh = PlayerPrefs.GetString(PrefRefreshToken);
            FlockClient.Shutdown();
            PlayerPrefs.SetString(PrefAccessToken, savedAccess);
            PlayerPrefs.SetString(PrefRefreshToken, savedRefresh);

            // Second "launch": a fresh client restores the same player from disk.
            FlockClient second = CreateClient(new ScriptedAdapter(request => Ok("{}")));
            bool restored = Run(() => second.Authentication.TryRestoreSessionAsync());

            Assert.IsTrue(restored);
            Assert.AreEqual("player-a", second.CurrentPlayerId);
        }

        // ---- Password reset: works signed out ----

        // The email and code name the account and the route takes no token, so a player who forgot their password resets it
        // from the sign-in screen.
        [Test]
        public void ResetPassword_SignedOut_Succeeds()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Ok("{\"success\":true}"));
            FlockClient client = CreateClient(adapter);

            Assert.DoesNotThrow(() => Run(() => client.Authentication.ResetPasswordAsync("p@x.com", "123456", "new-pw")));
            FlockHttpRequest reset = adapter.Requests.Find(r => r.Url.Contains(FlockEndpoints.PlayerPasswordReset));
            Assert.IsNotNull(reset);
            StringAssert.Contains("\"email\":\"p@x.com\"", reset.JsonBody);
            StringAssert.Contains("\"code\":\"123456\"", reset.JsonBody);
            StringAssert.Contains("\"new_password\":\"new-pw\"", reset.JsonBody);
            Assert.IsFalse(reset.Headers.ContainsKey("Authorization"));
        }

        [Test]
        public void ResetPassword_DeviceLogin_Succeeds()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request =>
                request.Url.Contains(FlockEndpoints.PlayerLogin)
                    ? Ok(LoginBody("player-a", MakeJwt("player-a", 3600), "r1"))
                    : Ok("{\"success\":true}"));
            FlockClient client = CreateClient(adapter);
            Run(() => client.Authentication.LoginWithDeviceAsync("device-1"));

            Assert.DoesNotThrow(() => Run(() => client.Authentication.ResetPasswordAsync("p@x.com", "123456", "new-pw")));
        }

        [Test]
        public void ResetPassword_EmptyCode_ThrowsWithoutHittingNetwork()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Ok("{}"));
            FlockClient client = CreateClient(adapter);

            Assert.Throws<FlockValidationException>(() => Run(() => client.Authentication.ResetPasswordAsync("p@x.com", "", "new-pw")));
            Assert.IsFalse(adapter.Requests.Exists(r => r.Url.Contains(FlockEndpoints.PlayerPasswordReset)));
        }

        // ---- Revoke ----

        [Test]
        public void RevokeToken_SignedOut_FailsFast_WithoutHittingNetwork()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Ok("{}"));
            FlockClient client = CreateClient(adapter);

            Assert.Throws<FlockAuthException>(() => Run(() => client.Authentication.RevokeTokenAsync()));
            Assert.IsFalse(adapter.Requests.Exists(r => r.Url.Contains(FlockEndpoints.PlayerTokenRevoke)));
        }

        [Test]
        public void RevokeToken_NotConfirmed_Throws()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request =>
                request.Url.Contains(FlockEndpoints.PlayerLogin)
                    ? Ok(LoginBody("player-a", MakeJwt("player-a", 3600), "r1"))
                    : Ok("{\"revoked\":false}"));
            FlockClient client = CreateClient(adapter);
            Run(() => client.Authentication.LoginWithEmailAsync("p@x.com", "pw"));

            Assert.Throws<FlockAuthException>(() => Run(() => client.Authentication.RevokeTokenAsync()));
        }

        [Test]
        public void RevokeToken_Confirmed_SendsBearer_And_KeepsLocalSession()
        {
            string jwt = MakeJwt("player-a", 3600);
            ScriptedAdapter adapter = new ScriptedAdapter(request =>
                request.Url.Contains(FlockEndpoints.PlayerLogin)
                    ? Ok(LoginBody("player-a", jwt, "r1"))
                    : Ok("{\"revoked\":true}"));
            FlockClient client = CreateClient(adapter);
            Run(() => client.Authentication.LoginWithEmailAsync("p@x.com", "pw"));

            Run(() => client.Authentication.RevokeTokenAsync());

            FlockHttpRequest revoke = adapter.Requests.Find(r => r.Url.Contains(FlockEndpoints.PlayerTokenRevoke));
            Assert.AreEqual($"Bearer {jwt}", revoke.Headers["Authorization"]);
            Assert.IsTrue(client.IsAuthenticated, "Revoke is server-side only; local session is Logout()'s job.");
        }

        // ---- Forgot password / verify email / name availability ----

        [Test]
        public void ForgotPassword_WorksSignedOut_And_ReturnsSuccessFlag()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Ok("{\"success\":true}"));
            FlockClient client = CreateClient(adapter);

            bool success = Run(() => client.Authentication.ForgotPasswordAsync("p@x.com"));

            Assert.IsTrue(success);
            FlockHttpRequest forgot = adapter.Requests.Find(r => r.Url.Contains(FlockEndpoints.PlayerPasswordForgot));
            StringAssert.Contains("\"email\":\"p@x.com\"", forgot.JsonBody);
        }

        [Test]
        public void EmailVerification_NoClientAuthGuard_WorksSignedOut()
        {
            // Intentional (decisions.md §2): the spec marks Authorization optional on both routes,
            // so the SDK sends them signed-out too instead of guarding stricter than the wire contract.
            ScriptedAdapter adapter = new ScriptedAdapter(request => Ok("{\"success\":true}"));
            FlockClient client = CreateClient(adapter);

            Assert.DoesNotThrow(() => Run(() => client.Authentication.SendEmailVerificationAsync()));
            Assert.DoesNotThrow(() => Run(() => client.Authentication.VerifyEmailAsync("123456")));

            FlockHttpRequest send = adapter.Requests.Find(r => r.Url.Contains(FlockEndpoints.PlayerEmailSendVerification));
            FlockHttpRequest verify = adapter.Requests.Find(r => r.Url.Contains(FlockEndpoints.PlayerEmailVerify));
            Assert.IsNotNull(send);
            Assert.IsNotNull(verify);
            Assert.IsFalse(send.Headers.ContainsKey("Authorization"));
            Assert.IsFalse(verify.Headers.ContainsKey("Authorization"));
        }

        [Test]
        public void EmptyArguments_ThrowValidation_WithoutHittingNetwork()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Ok("{}"));
            FlockClient client = CreateClient(adapter);

            Assert.Throws<FlockValidationException>(() => Run(() => client.Authentication.ForgotPasswordAsync("")));
            Assert.Throws<FlockValidationException>(() => Run(() => client.Authentication.VerifyEmailAsync("")));
            Assert.Throws<FlockValidationException>(() => Run(() => client.Authentication.IsNameAvailableAsync("")));
            Assert.AreEqual(0, adapter.Requests.Count);
        }

        [Test]
        public void IsNameAvailable_ReturnsFlag_And_EscapesName()
        {
            ScriptedAdapter adapter = new ScriptedAdapter(request => Ok("{\"name\":\"duck x\",\"available\":false}"));
            FlockClient client = CreateClient(adapter);

            bool available = Run(() => client.Authentication.IsNameAvailableAsync("duck x"));

            Assert.IsFalse(available);
            StringAssert.Contains("player/name-available?name=duck%20x", adapter.Requests[0].Url);
        }

        // ---- Facebook / Discord ride the generic login route with assumed type literals ----

        [Test]
        public void FacebookAndDiscordLogins_SendGenericRoute_WithTypeLiterals()
        {
            ScriptedAdapter adapter = LoginAdapter(MakeJwt("player-a", 3600));
            FlockClient client = CreateClient(adapter);

            Run(() => client.Authentication.LoginWithFacebookAsync("fb-1"));
            FlockHttpRequest facebook = adapter.Requests.FindLast(r => r.Url.Contains(FlockEndpoints.PlayerLogin));
            StringAssert.Contains("\"login_type\":\"facebook\"", facebook.JsonBody);
            StringAssert.Contains("\"facebook_id\":\"fb-1\"", facebook.JsonBody);

            Run(() => client.Authentication.LoginWithDiscordAsync("dc-1"));
            FlockHttpRequest discord = adapter.Requests.FindLast(r => r.Url.Contains(FlockEndpoints.PlayerLogin));
            StringAssert.Contains("\"login_type\":\"discord\"", discord.JsonBody);
            StringAssert.Contains("\"discord_id\":\"dc-1\"", discord.JsonBody);
        }

        // ---- Shutdown and configs built by hand ----

        // Shutdown ends this client, not the player's sign-in: no sign-out is raised, the saved sign-in stays, and the next
        // Create restores the player.
        [Test]
        public void Shutdown_KeepsTheSavedSignIn()
        {
            FlockClient client = CreateClient(LoginAdapter(MakeJwt("player-a", 3600)));
            Run(() => client.Authentication.LoginWithDeviceAsync("device-1"));
            int loggedOut = 0;
            Action onLoggedOut = () => loggedOut++;
            FlockEvents.OnLoggedOut += onLoggedOut;

            FlockClient.Shutdown();

            Assert.AreEqual(0, loggedOut, "A shutdown is not a sign-out.");
            Assert.IsTrue(PlayerPrefs.HasKey(PrefAccessToken), "The saved sign-in stays for the next Create.");
            FlockClient second = CreateClient(new ScriptedAdapter(request => Ok("{}")));
            Assert.IsTrue(Run(() => second.Authentication.TryRestoreSessionAsync()));
            Assert.AreEqual("player-a", second.CurrentPlayerId);
        }

        // A login answered after Shutdown would overwrite the saved sign-in the next Create restores, and be announced to that
        // client's listeners. Its caller is told why the player is not signed in instead.
        [Test]
        public void ALoginAnsweredAfterShutdownKeepsNoSignInAndRaisesNothing()
        {
            string savedA = MakeJwt("player-a", 3600);
            int authenticated = 0;
            Action<FlockAuthInfo> onAuthenticated = _ => authenticated++;
            FlockClient client = CreateClient(new ScriptedAdapter(request =>
            {
                if (!request.Url.Contains(FlockEndpoints.PlayerLoginDevice))
                    return Ok("{}");
                FlockClient.Shutdown();
                // Shutdown clears every subscription, so this listens as the next client's listener would.
                FlockEvents.OnAuthenticated += onAuthenticated;
                return Ok(LoginBody("player-b", MakeJwt("player-b", 3600), "refresh-b"));
            }));
            client.SetTokens(savedA, "refresh-a");
            try
            {
                FlockException failure = Assert.Throws<FlockException>(() => Run(() => client.Authentication.LoginWithDeviceAsync("device-1")));

                StringAssert.Contains("shut down before the server answered", failure.Message);
                StringAssert.Contains("FlockClient.Create", failure.Hint, "It says how to fix it");
                Assert.IsFalse(client.IsAuthenticated, "The client that shut down keeps no sign-in");
                Assert.AreEqual(savedA, PlayerPrefs.GetString(PrefAccessToken), "The saved sign-in the next Create restores is untouched");
                Assert.AreEqual(0, authenticated, "No sign-in is announced");
            }
            finally
            {
                FlockEvents.OnAuthenticated -= onAuthenticated;
            }
        }

        // The restore's outcome, and whether a restore is under way, belong to the client running now.
        [Test]
        public void ARestoreWhoseRefreshAnswersAfterShutdownRaisesNothing()
        {
            int restoredRaised = 0;
            int authenticated = 0;
            Action<bool> onRestored = _ => restoredRaised++;
            Action<FlockAuthInfo> onAuthenticated = _ => authenticated++;
            bool restoringRightAfterShutdown = true;
            FlockClient client = CreateClient(new ScriptedAdapter(request =>
            {
                if (!request.Url.Contains(FlockEndpoints.PlayerTokenRefresh))
                    return Ok("{}");
                FlockClient.Shutdown();
                restoringRightAfterShutdown = FlockClient.IsRestoringSession;
                // The next client's restore is under way, and its listeners are subscribed.
                FlockClient.IsRestoringSession = true;
                FlockEvents.OnSessionRestored += onRestored;
                FlockEvents.OnAuthenticated += onAuthenticated;
                return Ok(LoginBody("player-a", MakeJwt("player-a", 3600, "renewed"), "refresh-2"));
            }));
            PlayerPrefs.SetString(PrefAccessToken, MakeJwt("player-a", -60));
            PlayerPrefs.SetString(PrefRefreshToken, "refresh-1");
            try
            {
                Assert.IsFalse(Run(() => client.Authentication.TryRestoreSessionAsync()), "Flock shut down before the sign-in was restored");

                Assert.IsFalse(restoringRightAfterShutdown, "Shutdown ends the restore it was running");
                Assert.IsTrue(FlockClient.IsRestoringSession, "The next client's restore still shows as under way");
                Assert.AreEqual(0, restoredRaised, "No restore outcome is announced");
                Assert.AreEqual(0, authenticated, "Nor a sign-in");
            }
            finally
            {
                FlockEvents.OnSessionRestored -= onRestored;
                FlockEvents.OnAuthenticated -= onAuthenticated;
                FlockClient.IsRestoringSession = false;
            }
        }

        // A restore asked of a client that has already shut down shows no restore under way and announces nothing.
        [Test]
        public void ARestoreAskedOfAClientThatHasShutDownLeavesNoRestoreShowing()
        {
            string savedA = MakeJwt("player-a", 3600);
            FlockClient client = CreateClient(new ScriptedAdapter(request => Ok("{}")));
            PlayerPrefs.SetString(PrefAccessToken, savedA);
            PlayerPrefs.SetString(PrefRefreshToken, "refresh-1");
            FlockClient.Shutdown();
            int restoredRaised = 0;
            Action<bool> onRestored = _ => restoredRaised++;
            FlockEvents.OnSessionRestored += onRestored;
            try
            {
                try
                {
                    Run(() => client.Authentication.TryRestoreSessionAsync());
                }
                catch (FlockException)
                {
                    // This client keeps no sign-in; what it says is the login test's to check.
                }

                Assert.IsFalse(FlockClient.IsRestoringSession, "No restore shows as under way");
                Assert.AreEqual(0, restoredRaised, "No restore outcome is announced");
                Assert.AreEqual(savedA, PlayerPrefs.GetString(PrefAccessToken), "The saved sign-in is untouched");
            }
            finally
            {
                FlockEvents.OnSessionRestored -= onRestored;
                FlockClient.IsRestoringSession = false;
            }
        }

        // The link was made, so its answer is handed back, but the next client's listeners do not hear of this client's player.
        [TestCase(true)]
        [TestCase(false)]
        public void ALinkOrUnlinkAnsweredAfterShutdownRaisesNoEvent(bool link)
        {
            int raised = 0;
            Action<FlockCredentialProvider> count = _ => raised++;
            string route = link ? FlockEndpoints.PlayerLinkDevice : FlockEndpoints.PlayerUnlink("device_id");
            FlockClient client = CreateClient(new ScriptedAdapter(request =>
            {
                if (!request.Url.Contains(route))
                    return Ok("{}");
                FlockClient.Shutdown();
                FlockEvents.OnAccountLinked += count;
                FlockEvents.OnAccountUnlinked += count;
                return Ok("{\"accounts\":[]}");
            }));
            client.SetTokens(MakeJwt("player-a", 3600), "refresh-a");
            try
            {
                List<PlayerLinkedAccount> accounts = link
                    ? Run(() => client.Authentication.LinkDeviceAsync("device-2"))
                    : Run(() => client.Authentication.UnlinkAsync(FlockCredentialProvider.DeviceId));

                Assert.IsNotNull(accounts, "The server's answer is still handed back");
                Assert.AreEqual(0, raised, "No account change is announced");
            }
            finally
            {
                FlockEvents.OnAccountLinked -= count;
                FlockEvents.OnAccountUnlinked -= count;
            }
        }

        private sealed class MemoryTokenStore : ITokenStore
        {
            public StoredTokens Saved;
            public Action Changed;
            public override void Save(string accessToken, string refreshToken)
            {
                Saved = new StoredTokens { AccessToken = accessToken, RefreshToken = refreshToken };
                Changed?.Invoke();
            }
            public override StoredTokens Load() => Saved;
            public override void Clear()
            {
                Saved = null;
                Changed?.Invoke();
            }
        }

        // The game's own code runs inside a sign-in and a sign-out (here its token store); the next start's listeners hear nothing of one it shut down.
        [Test]
        public void ASignInOrOutThatShutsFlockDown_IsNotAnnouncedToTheNextStart([Values] bool signsOut, [Values] bool shutsDown)
        {
            MemoryTokenStore store = new MemoryTokenStore();
            using (FlockTestClient h = FlockTestClient.Create(new FlockFakeTransport().Default(request =>
                FlockFakeTransport.Ok("{\"access_token\":\"" + MakeJwt("player-a", 3600) + "\",\"refresh_token\":\"r-1\"}")), config => config.TokenStore = store))
            {
                if (signsOut)
                    h.LoginAs("player-a");
                int announced = 0;
                Action<FlockAuthInfo> signedIn = _ => announced++;
                Action signedOut = () => announced++;
                store.Changed = () =>
                {
                    store.Changed = null;
                    if (shutsDown)
                        FlockClient.Shutdown();
                    FlockEvents.OnAuthenticated += signedIn;
                    FlockEvents.OnLoggedOut += signedOut;
                };
                try
                {
                    if (signsOut)
                        h.Client.Authentication.Logout();
                    else
                        h.Run(() => h.Client.Authentication.LoginWithDeviceAsync("device-1"));
                }
                catch (FlockException) when (shutsDown)
                {
                }
                finally
                {
                    FlockEvents.OnAuthenticated -= signedIn;
                    FlockEvents.OnLoggedOut -= signedOut;
                }
                Assert.AreEqual(shutsDown ? 0 : 1, announced);
            }
        }

        // A game can build its own config: it sets the Game Version ID and a token store of its own, a null analytics config
        // reads as the defaults, and a pasted URL with a space or a trailing slash reaches the same routes.
        [Test]
        public void AConfigBuiltByHand_StartsTheSdk_WithItsOwnTokenStore()
        {
            Assert.IsTrue(typeof(FlockInitConfig).GetProperty(nameof(FlockInitConfig.GameVersionId)).SetMethod.IsPublic);
            Assert.IsTrue(typeof(FlockInitConfig).GetProperty(nameof(FlockInitConfig.TokenStore)).SetMethod.IsPublic);

            MemoryTokenStore store = new MemoryTokenStore();
            FlockInitConfig config = new FlockInitConfig(" https://test.invalid// ", "test-key", "test-game", "1.0.0")
            {
                GameVersionId = "test-gvid",
                EnableOfflineCache = false,
                TokenStore = store,
                AnalyticsConfig = null,
                RetryPolicy = new RetryPolicy { MaxRetries = 0, InitialDelay = TimeSpan.Zero },
            };
            Assert.AreEqual("https://test.invalid", config.ApiUrl);
            Assert.IsNotNull(config.AnalyticsConfig, "A null analytics config reads as the defaults.");
            config.AnalyticsConfig.Enabled = false;

            FlockClient client = FlockClient.Create(config, new NullFlockLogger());
            ScriptedAdapter adapter = LoginAdapter(MakeJwt("player-a", 3600));
            FlockHttpClient.Configure(adapter);
            Run(() => client.Authentication.LoginWithDeviceAsync("device-1"));

            Assert.IsNotNull(store.Saved, "The game's own store keeps the sign-in.");
            Assert.IsFalse(PlayerPrefs.HasKey(PrefAccessToken), "Nothing goes to the default store.");
            StringAssert.StartsWith("https://test.invalid/v1/", adapter.Requests[adapter.Requests.Count - 1].Url);
        }
    }
}
