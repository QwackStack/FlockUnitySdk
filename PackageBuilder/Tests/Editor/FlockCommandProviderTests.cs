using UnityEngine.TestTools;
using System.Collections;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Flock.Exceptions;
using Flock.Http;
using Flock.Models;
using Flock.Models.CustomModels;
using Flock.Providers;
using Flock.Tests.Support;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Flock.Tests.Editor
{
    // Hermetic coverage of the offline write queue (catalog Feature 1 / CMD). "Offline" is the reachability
    // seam forced false; the fake transport still responds so pre-offline row resolution can succeed.
    // Overlay tests use string-typed fields so they don't couple to the numeric DataFieldValueConverter —
    // the append/replace/preserve-type mechanic is type-agnostic. CMD-04 (achievement offline) and the
    // trigger-wiring rows (CMD-19..22) are deferred to their own slices.
    public class FlockCommandProviderTests
    {
        // A refresh still on its way would hand its answer to the next test's client.
        [UnityTearDown]
        public IEnumerator EveryRefreshIsAnsweredBeforeTheNextTest()
        {
            yield return FlockTestClient.UntilEveryRefreshIsAnswered();
        }

        private static DataField Field(string name, string value, string type = "string")
            => new DataField { FieldName = name, Value = value, Type = type };

        private static string FieldJson(DataField f)
            => "{\"field_name\":\"" + f.FieldName + "\",\"type\":\"" + f.Type + "\",\"value\":\"" + f.Value + "\"}";

        private static string RowJson(string playerId, string templateId, string playerDataId, List<DataField> data)
        {
            List<string> fields = new List<string>();
            foreach (DataField f in data)
                fields.Add(FieldJson(f));
            return "{\"id\":\"" + playerDataId + "\",\"player_template_id\":\"" + templateId
                + "\",\"player_id\":\"" + playerId + "\",\"data\":[" + string.Join(",", fields) + "]}";
        }

        // Prime the player-data row cache the way a real fetch would (GetMyDataByTemplateAsync paginates
        // player_data and caches by template) so offline overlays can find the row via TryGetCachedRow.
        private static PlayerData PrimeCachedRow(FlockTestClient h, string playerId, string templateId, string playerDataId, List<DataField> data)
        {
            string page = "{\"items\":[" + RowJson(playerId, templateId, playerDataId, data) + "],\"total\":1,\"page\":1,\"limit\":100}";
            h.Transport.On("player_data?page=", FlockFakeTransport.Ok(page));
            h.SetReachable(true);
            PlayerData primed = h.Run(() => h.Client.Player.GetMyDataByTemplateAsync(templateId));
            Assert.IsNotNull(primed, "priming fetch should return the seeded row");
            return primed;
        }

        // Enqueue two offline writes to different rows (no cache needed — proves enqueue without a cached row).
        private static void EnqueueTwoOfflineUpdates(FlockTestClient h)
        {
            h.SetReachable(false);
            h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("a", "1") }));
            h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-2", new List<DataField> { Field("b", "2") }));
        }

        // ---- CMD-01: offline update enqueues + overlays the cached row in place ----
        [Test]
        public void UpdatePlayerData_Offline_Enqueues_And_OverlaysCachedRow()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "10") });
                h.SetReachable(false);

                PlayerData result = h.Run(() => h.Client.Commands.UpdatePlayerDataAsync(
                    "pd-1", new List<DataField> { Field("score", "42") }));

                Assert.IsNotNull(result, "Cached row should be returned optimistically.");
                DataField score = result.Data.Find(f => f.FieldName == "score");
                Assert.AreEqual("42", score.Value, "Optimistic overlay should win in the cached row.");
                Assert.AreEqual(0, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "No POST while offline.");
            }
        }

        // A write waiting to be sent is the player's newest change, so a read made after the cached copy was dropped shows it too.
        private static void PrimeTwoRows(FlockTestClient h)
        {
            string page = "{\"items\":[" + RowJson("player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "10") }) + "," +
                RowJson("player-a", "tpl-2", "pd-2", new List<DataField> { Field("score", "10") }) + "],\"total\":2,\"page\":1,\"limit\":100}";
            h.Transport.On("player_data?page=", FlockFakeTransport.Ok(page));
            h.SetReachable(true);
            h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-1"));
        }

        [Test]
        public void AQueuedWrite_IsLaidOverAFreshRead_AfterTheCachedCopyIsDropped()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                PrimeTwoRows(h);
                h.SetReachable(false);
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("score", "42") }));

                // As an unknown outcome does: the copy goes, and the server, which has not had the write, still holds 10.
                h.Client.Player.ForgetPlayerData("player-a");
                PlayerData mine = h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-1"));
                PlayerData other = h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-2"));

                Assert.AreEqual(2, transport.CountTo("player_data?page="), "Control: read from the server again.");
                Assert.AreEqual("42", mine.Data.Find(f => f.FieldName == "score").Value, "The queued change is laid over the server's answer.");
                Assert.AreEqual("10", other.Data.Find(f => f.FieldName == "score").Value, "Only on the row it was written to.");
                Assert.AreEqual(0, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Still waiting to be sent.");
            }
        }

        [Test]
        public void AQueuedWrite_IsLaidOverAFreshRead_AfterClearCache()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "10") });
                h.SetReachable(false);
                h.Run(() => h.Client.Commands.UpdatePlayerDataFieldAsync("pd-1", "score", "42"));

                h.Client.Player.ClearCache();
                PlayerData mine = h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-1"));

                Assert.AreEqual("42", mine.Data.Find(f => f.FieldName == "score").Value);
            }
        }

        [Test]
        public void AQueuedWrite_IsLaidOverAFreshRead_AfterARelaunch()
        {
            string sharedDir = Path.Combine(Path.GetTempPath(), "flock_relaunch_" + Guid.NewGuid().ToString("N"));
            try
            {
                FlockTestClient h1 = FlockTestClient.Create(new FlockFakeTransport(), config => config.OfflineCacheDirectory = sharedDir);
                h1.LoginAs("player-a");
                h1.SetReachable(false);
                h1.Run(() => h1.Client.Commands.UpdatePlayerDataFieldAsync("pd-1", "score", "42"));
                FlockClient.Shutdown();

                // The next launch reads before the write gets through (it keeps failing to send, so it stays queued).
                FlockFakeTransport transport2 = new FlockFakeTransport();
                transport2.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Offline());
                transport2.On("player_data?page=", FlockFakeTransport.Ok("{\"items\":[" +
                    RowJson("player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "10") }) + "],\"total\":1,\"page\":1,\"limit\":100}"));
                using (FlockTestClient h2 = FlockTestClient.Create(transport2, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h2.LoginAs("player-a");
                    h2.SetReachable(true);
                    PlayerData mine = h2.Run(() => h2.Client.Player.GetMyDataByTemplateAsync("tpl-1"));

                    Assert.AreEqual(1, transport2.CountTo("player_data?page="), "Control: read from the server.");
                    Assert.AreEqual("42", mine.Data.Find(f => f.FieldName == "score").Value?.ToString(), "The saved write is laid over the server's answer.");
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        // An unlock queued offline shows at once and on every fresh read until it is sent; one unlocked already keeps its time, as the server does.
        private const string AchievementTemplates =
            "{\"error\":{\"code\":null},\"response\":{\"message\":null,\"code\":null},\"result\":[{\"id\":\"tpl-ach\",\"name\":\"achievements\",\"schema\":[],\"data\":[],\"tag\":\"achievement\"}]}";

        private const string AchievementsPage =
            "{\"items\":[{\"id\":\"pd-ach\",\"player_template_id\":\"tpl-ach\",\"player_id\":\"player-a\",\"data\":[" +
            "{\"type\":\"datetime?\",\"value\":null,\"type_name\":\"achievement\",\"field_name\":\"FirstWin\"}," +
            "{\"type\":\"datetime?\",\"value\":\"2026-01-01T00:00:00\",\"type_name\":\"achievement\",\"field_name\":\"OldWin\"}]}],\"total\":1,\"page\":1,\"limit\":100}";

        [Test]
        public void AnUnlockQueuedOffline_ShowsAtOnce_AndOnAFreshRead_KeepingAnEarlierUnlocksTime()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.PlayerTemplate, FlockFakeTransport.Ok(AchievementTemplates));
            transport.On("player_data?page=", FlockFakeTransport.Ok(AchievementsPage));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                PlayerData primed = h.Run(() => h.Client.Player.GetMyDataByTagAsync("achievement"));
                string oldWinBefore = primed.Data.Find(f => f.FieldName == "OldWin").Value.ToString();
                h.SetReachable(false);

                PlayerData returned = h.Run(() => h.Client.Commands.UnlockAchievementAsync("FirstWin"));
                PlayerData again = h.Run(() => h.Client.Commands.UnlockAchievementAsync("OldWin"));

                Assert.IsNotNull(returned.Data.Find(f => f.FieldName == "FirstWin").Value, "Shown unlocked while it waits to be sent.");
                Assert.AreEqual(oldWinBefore, again.Data.Find(f => f.FieldName == "OldWin").Value.ToString(), "Unlocked again, it keeps its time at once too.");
                h.Client.Player.ForgetPlayerData("player-a");
                PlayerData read = h.Run(() => h.Client.Player.GetMyDataByTagAsync("achievement"));
                Assert.IsNotNull(read.Data.Find(f => f.FieldName == "FirstWin").Value, "Still shown after a fresh read: the server has not had it yet.");
                Assert.AreEqual(oldWinBefore, read.Data.Find(f => f.FieldName == "OldWin").Value.ToString(), "An earlier unlock keeps its time.");
                Assert.AreEqual(0, transport.CountTo(FlockEndpoints.CommandUnlockAchievement), "Still waiting to be sent.");
            }
        }

        // ---- CMD-02: offline update with no cached row still enqueues, returns null ----
        [Test]
        public void UpdatePlayerData_Offline_NoCachedRow_ReturnsNull_ButStillEnqueues()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(false);

                PlayerData result = h.Run(() => h.Client.Commands.UpdatePlayerDataAsync(
                    "pd-unseen", new List<DataField> { Field("score", "42") }));

                Assert.IsNull(result, "Nothing cached to overlay -> null optimistic value (documented).");

                // Reconnect + flush: the queued write must replay, proving it was enqueued despite the null return.
                transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-unseen\"}"));
                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Queued write replays on flush.");
            }
        }

        // ---- CMD-03: field update overlay keeps the existing type when the change omits it ----
        [Test]
        public void UpdatePlayerDataField_Offline_Overlay_PreservesExistingType()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-1", new List<DataField> { Field("coins", "5", "string") });
                h.SetReachable(false);

                PlayerData result = h.Run(() => h.Client.Commands.UpdatePlayerDataFieldAsync("pd-1", "coins", "9"));

                DataField coins = result.Data.Find(f => f.FieldName == "coins");
                Assert.AreEqual("string", coins.Type, "Overlay must keep the existing type when the change omits it.");
                Assert.AreEqual(0, transport.CountTo(FlockEndpoints.CommandUpdatePlayerDataKey), "No POST while offline.");
            }
        }

        // ---- CMD-05: AddGameFunds offline never grants (money is not queued) ----
        [Test]
        public void AddGameFunds_Offline_Throws_And_SendsNoFundsPost()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(false);

                // Whether the wallet resolves to null (validation) or the money gate trips (network), the invariant
                // is the same: no add_game_funds POST is ever sent offline. Assert.Catch accepts any FlockException
                // subclass (Assert.Throws is exact-type).
                Assert.Catch<FlockException>(() => h.Run(() => h.Client.Commands.AddGameFundsAsync("gold", 100, "curr-tpl-1")));
                Assert.AreEqual(0, transport.CountTo(FlockEndpoints.CommandAddGameFunds), "Money must never be granted offline.");
            }
        }

        // Retries must be raised above the harness default (FlockTestClient pins MaxRetries = 0) or a
        // "sent exactly once" assertion holds no matter what the idempotent flag says.
        private static RetryPolicy RetriesEnabled()
        {
            return new RetryPolicy { MaxRetries = 3, InitialDelay = TimeSpan.Zero };
        }

        // ---- CMD-05b: an ambiguous funds failure (5xx) is NOT re-sent — double-credit safety ----
        [Test]
        public void AddGameFunds_ServerError_NotRetried()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport, config => config.RetryPolicy = RetriesEnabled()))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "curr-tpl-1", "pd-1", new List<DataField> { Field("gold", "0") });
                transport.On(FlockEndpoints.CommandAddGameFunds, FlockFakeTransport.Status(500, "{}"));

                FlockException failed = Assert.Catch<FlockException>(() => h.Run(() => h.Client.Commands.AddGameFundsAsync("gold", 100, "curr-tpl-1")));
                Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandAddGameFunds),
                    "A 5xx is ambiguous — the grant may already have committed, so re-sending risks a double credit.");
                Assert.IsTrue(failed.OutcomeUnknown, "The grant may have been made.");
                StringAssert.StartsWith("The funds may have been added", failed.Hint, "Never the usual advice to make the call again.");
                Assert.IsNull(h.Client.Player.TryGetCachedRow("pd-1"), "The cached wallet is dropped, so the next read asks the server.");
            }
        }

        // ---- CMD-05c: contrast — a 408 is provably NOT processed, so even a money grant retries it ----
        // This is what proves CMD-05b measures the idempotency flag rather than a retry cap of zero.
        [Test]
        public void AddGameFunds_RequestTimeout_IsRetried()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport, config => config.RetryPolicy = RetriesEnabled()))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "curr-tpl-1", "pd-1", new List<DataField> { Field("gold", "0") });
                transport.On(FlockEndpoints.CommandAddGameFunds, FlockFakeTransport.Status(408, "{}"));

                Assert.Catch<FlockException>(() => h.Run(() => h.Client.Commands.AddGameFundsAsync("gold", 100, "curr-tpl-1")));
                Assert.Greater(transport.CountTo(FlockEndpoints.CommandAddGameFunds), 1,
                    "408 means the server never processed it, so re-sending can't double-credit — retries are live under this policy.");
            }
        }

        // ---- CMD-23: empty ids fail validation before any network ----
        [Test]
        public void Update_EmptyIds_ThrowValidation_WithoutNetwork()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");

                Assert.Throws<FlockValidationException>(() => h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("", new List<DataField>())));
                Assert.Throws<FlockValidationException>(() => h.Run(() => h.Client.Commands.UpdatePlayerDataFieldAsync("pd-1", "", "1")));
                Assert.AreEqual(0, transport.Requests.Count, "Validation should short-circuit before any request.");
            }
        }

        // ---- CMD wire-shape guard: the update payload's `data` must serialize as a JSON object (dict),
        // not the DataField descriptor array. Regression guard for the HTTP 422 the backend returns on an array. ----
        [Test]
        public void UpdatePlayerData_Online_SerializesDataAsObject_NotArray()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Ok(RowJson("player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "42") })));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);

                List<DataField> data = new List<DataField>
                {
                    Field("score", "42"),
                    new DataField
                    {
                        FieldName = "profile", Type = "object",
                        Value = new List<DataField> { Field("name", "neo") }
                    }
                };
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", data));

                FlockHttpRequest sent = h.Transport.LastTo(FlockEndpoints.CommandUpdatePlayerData);
                Assert.IsNotNull(sent, "Update should have hit the command endpoint.");

                JObject body = JObject.Parse(sent.JsonBody);
                Assert.AreEqual(JTokenType.Object, body["data"].Type,
                    "`data` must serialize as a JSON object, not the DataField array (backend 422s on an array).");
                Assert.AreEqual("42", (string)body["data"]["score"], "Scalar field should flatten to key -> value.");
                Assert.AreEqual(JTokenType.Object, body["data"]["profile"].Type, "Nested object field should flatten to a dict.");
                Assert.AreEqual("neo", (string)body["data"]["profile"]["name"], "Nested field should flatten by name.");
            }
        }

        // ---- CMD wire-shape guard (offline replay): the queued payload also serializes `data` as an object,
        // so a reconnect flush replays the dict shape, not the DataField array. ----
        [Test]
        public void UpdatePlayerData_OfflineReplay_SerializesDataAsObject_NotArray()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(false);
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField>
                {
                    Field("score", "42"),
                    new DataField
                    {
                        FieldName = "profile", Type = "object",
                        Value = new List<DataField> { Field("name", "neo") }
                    }
                }));

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                FlockHttpRequest replayed = h.Transport.LastTo(FlockEndpoints.CommandUpdatePlayerData);
                Assert.IsNotNull(replayed, "Queued write should replay on reconnect.");
                JObject body = JObject.Parse(replayed.JsonBody);
                Assert.AreEqual(JTokenType.Object, body["data"].Type,
                    "The offline-queued payload must also send `data` as an object (same model as the live call).");
                Assert.AreEqual("42", (string)body["data"]["score"], "Scalar flattens in the replayed payload.");
                Assert.AreEqual("neo", (string)body["data"]["profile"]["name"], "Nested object flattens in the replayed payload.");
            }
        }

        // ---- CMD same-field: two offline updates to one field overlay last-write-wins and replay FIFO, each with its own value ----
        [Test]
        public void TwoOfflineUpdates_SameField_LastWriteWins_And_ReplayInOrder()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Ok(RowJson("player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "3") })));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "1") });
                h.SetReachable(false);

                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("score", "2") }));
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("score", "3") }));

                // Optimistic overlay is in-place last-write-wins: exactly one score field, latest value.
                PlayerData overlaid = h.Client.Player.TryGetCachedRow("pd-1");
                List<DataField> scores = overlaid.Data.FindAll(f => f.FieldName == "score");
                Assert.AreEqual(1, scores.Count, "Same-field overlay replaces in place, never appends a duplicate.");
                Assert.AreEqual("3", scores[0].Value, "Last write wins in the optimistic overlay.");

                // Both replay in FIFO order, each carrying its own queued value (not the merged/last value).
                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                List<FlockHttpRequest> sent = h.Transport.AllTo(FlockEndpoints.CommandUpdatePlayerData);
                Assert.AreEqual(2, sent.Count, "Both queued writes replay.");
                Assert.AreEqual("2", (string)JObject.Parse(sent[0].JsonBody)["data"]["score"], "First queued write replays first, with value 2.");
                Assert.AreEqual("3", (string)JObject.Parse(sent[1].JsonBody)["data"]["score"], "Second queued write replays second, with value 3.");
            }
        }

        // ---- CMD-06 + CMD-07: reconnect flush replays FIFO and drains (2nd flush is a no-op) ----
        [Test]
        public void Flush_Reconnect_ReplaysAllQueuedWrites_ThenDrains()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(2, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Both queued writes replay.");

                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(2, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Drained queue -> no extra POSTs.");
            }
        }

        // ---- CMD-08: flush no-ops while the seam reports unreachable ----
        [Test]
        public void Flush_WhileUnreachable_SendsNothing()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h); // leaves reachable=false

                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                Assert.AreEqual(0, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Unreachable -> flush is a no-op.");
            }
        }

        // ---- CMD-09: a transient failure halts the flush and keeps the queue ----
        [Test]
        public void Flush_TransientFailure_HaltsAndKeepsQueue()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            // First POST hits a transport error (transient); the sequence then serves OK (its sticky).
            transport.OnSequence(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Offline(),
                FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Halt at the failed write; don't advance.");

                // Kept in the queue -> the next flush (now OK) drains both.
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(3, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Retry replays the kept writes.");
            }
        }

        // ---- CMD-10: a 401 (auth) is recoverable -> keep queued, don't drop ----
        [Test]
        public void Flush_AuthFailure_KeepsQueued()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Coded(401, "player.invalid_refresh_token"));
            // Refresh succeeds so the player stays authed; the write still 401s, isolating "auth failure keeps queued".
            string refreshOk = "{\"player_id\":\"player-a\",\"access_token\":\"" + FlockTestClient.MakeJwt("player-a", 3600, "refreshed") + "\",\"refresh_token\":\"refresh-2\"}";
            transport.On(FlockEndpoints.PlayerTokenRefresh, FlockFakeTransport.Ok(refreshOk));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                int keptBase = transport.CountTo(FlockEndpoints.CommandUpdatePlayerData);
                // Recover: neither write was dropped -> both replay once the endpoint is healthy again.
                transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                Assert.AreEqual(keptBase + 2, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Auth failure kept both writes queued for retry.");
            }
        }

        // ---- CMD-11: a permanent 4xx drops the offending write; the flush continues past it ----
        [Test]
        public void Flush_PermanentFailure_DropsWrite_And_Continues()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            // First write permanently rejected (400), second succeeds -> queue must end empty.
            transport.OnSequence(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Coded(400, "player.invalid_update"),
                FlockFakeTransport.Ok("{\"id\":\"pd-2\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(2, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Dropped write + continued to the next.");

                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(2, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Queue drained after drop+success.");
            }
        }

        // ---- CMD-11/12: a permanent drop evicts the optimistic row when no other queued write targets it ----
        [Test]
        public void Flush_PermanentFailure_EvictsOptimisticRow_WhenSoleWriteToThatRow()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Coded(400, "player.invalid_update"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "1") });
                h.SetReachable(false);
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("score", "2") }));

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                Assert.IsNull(h.Client.Player.TryGetCachedRow("pd-1"), "Rejected sole write must evict its optimistic row.");
            }
        }

        // ---- CMD-12: eviction is skipped when another still-queued write targets the same row ----
        [Test]
        public void Flush_PermanentFailure_KeepsOverlay_WhenAnotherQueuedWriteTargetsSameRow()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            // Two writes to the SAME row pd-1: first rejected (400), second succeeds.
            transport.OnSequence(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Coded(400, "player.invalid_update"),
                FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "1") });
                h.SetReachable(false);
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("score", "2") }));
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("score", "3") }));

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                Assert.IsNotNull(h.Client.Player.TryGetCachedRow("pd-1"), "Overlay row must survive while another write targets it.");
            }
        }

        // The server's answer to the first queued write knows nothing of the next one, which must still show until it is sent.
        [Test]
        public void Flush_ServerRowOfOneWrite_KeepsTheWritesQueuedBehindItLaidOver()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.OnSequence(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Ok(RowJson("player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "2") })),
                FlockFakeTransport.Offline());
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "1") });
                h.SetReachable(false);
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("score", "2") }));
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("score", "3") }));

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                Assert.AreEqual(2, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Control: the first was sent, the second failed and stays queued.");
                PlayerData cached = h.Client.Player.TryGetCachedRow("pd-1");
                Assert.AreEqual("3", cached.Data.Find(f => f.FieldName == "score").Value, "The write still queued is laid over the server's row.");
            }
        }

        // ---- CMD-13: a re-entrant flush is a no-op (single-flight guard) ----
        [Test]
        public void Flush_IsSingleFlight_NoDoublePost()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);
                h.SetReachable(true);

                Task first = h.Client.Commands.FlushPendingWritesAsync();
                Task second = h.Client.Commands.FlushPendingWritesAsync();
                h.Run(() => Task.WhenAll(first, second));

                Assert.AreEqual(2, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Single-flight -> each write POSTed exactly once.");
            }
        }

        // ---- CMD-14: an offline write survives a client relaunch (persisted to the snapshot store) ----
        [Test]
        public void OfflineWrite_SurvivesRelaunch_ThenFlushes()
        {
            string sharedDir = Path.Combine(Path.GetTempPath(), "flock_relaunch_" + Guid.NewGuid().ToString("N"));
            try
            {
                // First "launch": enqueue offline, then Shutdown (process death leaves disk intact; do NOT Dispose,
                // which would delete sharedDir).
                FlockFakeTransport transport1 = new FlockFakeTransport();
                FlockTestClient h1 = FlockTestClient.Create(transport1, config => config.OfflineCacheDirectory = sharedDir);
                h1.LoginAs("player-a");
                h1.SetReachable(false);
                h1.Run(() => h1.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("a", "1") }));
                FlockClient.Shutdown();

                // Second "launch": a fresh client on the same dir rehydrates + replays.
                FlockFakeTransport transport2 = new FlockFakeTransport();
                transport2.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
                using (FlockTestClient h2 = FlockTestClient.Create(transport2, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h2.LoginAs("player-a");
                    h2.SetReachable(true);
                    h2.Run(() => h2.Client.Commands.FlushPendingWritesAsync());
                    Assert.AreEqual(1, transport2.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Persisted write replays after relaunch.");
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        // A game updating from 1.89.2 finds its queue saved without the overlay: the write still sends, and reads before it show the server's value.
        [Test]
        public void AWriteQueuedByAnEarlierVersion_WithNoOverlay_StillSends()
        {
            string sharedDir = Path.Combine(Path.GetTempPath(), "flock_relaunch_" + Guid.NewGuid().ToString("N"));
            try
            {
                FlockTestClient h1 = FlockTestClient.Create(new FlockFakeTransport(), config => config.OfflineCacheDirectory = sharedDir);
                h1.LoginAs("player-a");
                h1.SetReachable(false);
                h1.Run(() => h1.Client.Commands.UpdatePlayerDataFieldAsync("pd-1", "score", "42"));
                FlockClient.Shutdown();
                int rewritten = 0;
                foreach (string file in Directory.GetFiles(sharedDir, "*", SearchOption.AllDirectories))
                {
                    string text = File.ReadAllText(file);
                    if (!text.Contains("PayloadJson"))
                        continue;
                    JObject saved = JObject.Parse(text);
                    foreach (JToken write in saved["data"])
                        ((JObject)write).Remove("Overlay");
                    File.WriteAllText(file, saved.ToString());
                    rewritten++;
                }
                Assert.AreEqual(1, rewritten, "Control: the saved queue was found and written in the earlier shape.");

                // The send keeps failing while the game reads, so the read finds the queue as the earlier version left it.
                FlockFakeTransport transport2 = new FlockFakeTransport();
                transport2.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Offline());
                transport2.On("player_data?page=", FlockFakeTransport.Ok("{\"items\":[" +
                    RowJson("player-a", "tpl-1", "pd-1", new List<DataField> { Field("score", "10") }) + "],\"total\":1,\"page\":1,\"limit\":100}"));
                using (FlockTestClient h2 = FlockTestClient.Create(transport2, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h2.LoginAs("player-a");
                    h2.SetReachable(true);
                    PlayerData mine = h2.Run(() => h2.Client.Player.GetMyDataByTemplateAsync("tpl-1"));
                    Assert.AreEqual("10", mine.Data.Find(f => f.FieldName == "score").Value?.ToString(), "No overlay to lay: the server's value.");

                    transport2.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
                    h2.Run(() => h2.Client.Commands.FlushPendingWritesAsync());
                    int sent = transport2.CountTo(FlockEndpoints.CommandUpdatePlayerData);
                    h2.Run(() => h2.Client.Commands.FlushPendingWritesAsync());

                    StringAssert.Contains("42", transport2.LastTo(FlockEndpoints.CommandUpdatePlayerData).JsonBody, "The earlier version's write is sent.");
                    Assert.AreEqual(sent, transport2.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Sent once it got through, then gone from the queue.");
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        // ---- CMD-15 + CMD-17: player A's offline queue never replays under player B ----
        [Test]
        public void Queue_IsPlayerScoped_DoesNotReplayUnderAnotherPlayer()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                // Player A queues one offline write.
                h.LoginAs("player-a");
                h.SetReachable(false);
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("a", "1") }));

                // Switch to B and flush online: B's queue is empty, so nothing replays under B.
                h.Client.Authentication.Logout();
                h.LoginAs("player-b");
                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(0, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Player A's writes must not replay under player B.");

                // Back to A: the persisted queue is still under A's key and now replays.
                h.Client.Authentication.Logout();
                h.LoginAs("player-a");
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Player A's own queue replays when A returns.");
            }
        }

        // ---- CMD-18: overlay appends new fields, replaces by name, and keeps type on omission ----
        [Test]
        public void Overlay_AppendsNew_ReplacesByName_KeepsTypeOnOmission()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-1", new List<DataField>
                {
                    Field("name", "duck", "string"),
                    Field("coins", "5", "string")
                });
                h.SetReachable(false);

                PlayerData result = h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField>
                {
                    new DataField { FieldName = "coins", Value = "9" }, // no Type -> should inherit "string"
                    Field("level", "3", "string")                       // new -> appended
                }));

                DataField coins = result.Data.Find(f => f.FieldName == "coins");
                DataField name = result.Data.Find(f => f.FieldName == "name");
                DataField level = result.Data.Find(f => f.FieldName == "level");

                Assert.AreEqual("9", coins.Value, "Replace-by-name: coins updated.");
                Assert.AreEqual("string", coins.Type, "Type preserved when the change omits it.");
                Assert.IsNotNull(name, "Untouched field survives.");
                Assert.AreEqual("string", name.Type, "Untouched field keeps its type.");
                Assert.IsNotNull(level, "New field appended.");
                Assert.AreEqual("3", level.Value);
            }
        }

        // ---- CMD-16: an online write never overtakes an older write still queued for the same player ----
        // The reconnect flush fails once and halts; a save made online now would reach the server first, and the
        // older write's replay would then put the old value back.
        [Test]
        public void AnOnlineWriteWaitsBehindOlderQueuedWritesInsteadOfOvertakingThem()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-1", new List<DataField> { Field("level", "4") });
                h.SetReachable(false);
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("level", "5") }));

                transport.OnSequence(FlockEndpoints.CommandUpdatePlayerData,
                    FlockFakeTransport.Status(500, "{}"),
                    FlockFakeTransport.Ok(RowJson("player-a", "tpl-1", "pd-1", new List<DataField> { Field("level", "5") })),
                    FlockFakeTransport.Ok(RowJson("player-a", "tpl-1", "pd-1", new List<DataField> { Field("level", "6") })));
                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Precondition: the flush halted with level 5 queued");

                PlayerData returned = h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("level", "6") }));

                List<FlockHttpRequest> posts = transport.AllTo(FlockEndpoints.CommandUpdatePlayerData);
                Assert.AreEqual(3, posts.Count, "The older write and then the newer one, sent at once rather than at the next trigger");
                Assert.AreEqual("5", (string)JObject.Parse(posts[1].JsonBody)["data"]["level"]);
                Assert.AreEqual("6", (string)JObject.Parse(posts[2].JsonBody)["data"]["level"]);
                Assert.AreEqual("6", returned.Data.Find(f => f.FieldName == "level").Value, "The cached row with this change applied");
            }
        }

        // Drains whatever is still queued against a working route, and reports how many writes that took.
        private static int ReplayRemaining(FlockTestClient h, FlockFakeTransport transport)
        {
            int before = transport.CountTo(FlockEndpoints.CommandUpdatePlayerData);
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));
            h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
            return transport.CountTo(FlockEndpoints.CommandUpdatePlayerData) - before;
        }

        // ---- CMD-23: an unparseable 2xx must be RETRIED, not dropped ----
        // A captive portal answering 200 with an HTML login page is the common case, and there the server never
        // saw the write — dropping it loses the player's change. The client cannot distinguish that from a
        // malformed success, so the write is kept and the attempt cap (CMD-25) bounds the stall instead.
        [Test]
        public void Flush_UnparseableSuccess_IsRetried_NotDropped()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.OnSequence(FlockEndpoints.CommandUpdatePlayerData,
                FlockFakeTransport.Ok("<html>captive portal</html>"),
                FlockFakeTransport.Ok("{\"id\":\"pd-x\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData),
                    "The flush halts on the unparseable response rather than discarding the write.");
                Assert.AreEqual(2, ReplayRemaining(h, transport),
                    "Both writes survive and replay once the portal is passed — nothing was thrown away.");
            }
        }

        // ---- CMD-24: a coded 403 is an authoritative refusal -> drop, unlike a recoverable 401 (CMD-10) ----
        [Test]
        public void Flush_CodedForbidden_DropsWrite_AndContinues()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Coded(403, "player.forbidden"));
            // Refresh succeeds, so the 403 is isolated from any token problem.
            string refreshOk = "{\"player_id\":\"player-a\",\"access_token\":\"" + FlockTestClient.MakeJwt("player-a", 3600, "refreshed") + "\",\"refresh_token\":\"refresh-2\"}";
            transport.On(FlockEndpoints.PlayerTokenRefresh, FlockFakeTransport.Ok(refreshOk));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                Assert.AreEqual(0, ReplayRemaining(h, transport),
                    "A forbidden write can never succeed on replay, so both queued writes drop rather than halting the queue.");
                Assert.IsTrue(h.Logger.Logged(h.Logger.Errors, "Dropping rejected queued write"),
                    "Discarding a player's write must be reported, not silent.");
            }
        }

        // ---- CMD-24b: a BARE 403 is infrastructure, not the backend -> keep the write ----
        // A proxy, WAF or captive gateway answers 403 with no coded body. Dropping there would destroy player
        // data over someone else's network policy, for a write the server never rejected.
        [Test]
        public void Flush_BareForbidden_KeepsQueued()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Status(403, "<html>blocked by proxy</html>"));
            string refreshOk = "{\"player_id\":\"player-a\",\"access_token\":\"" + FlockTestClient.MakeJwt("player-a", 3600, "refreshed") + "\",\"refresh_token\":\"refresh-2\"}";
            transport.On(FlockEndpoints.PlayerTokenRefresh, FlockFakeTransport.Ok(refreshOk));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                Assert.AreEqual(2, ReplayRemaining(h, transport),
                    "An uncoded 403 is not the backend's answer — both writes must survive to replay off that network.");
            }
        }

        // ---- CMD-25: the attempt cap is the backstop for anything the classifier still misreads ----
        [Test]
        public void Flush_PersistentlyTransientFailure_EventuallyDrops_InsteadOfWedgingForever()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Offline());
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);
                h.SetReachable(true);

                // Two writes, 50 attempts each; the head is retried once per flush.
                for (int i = 0; i < 110; i++)
                    h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                Assert.AreEqual(0, ReplayRemaining(h, transport),
                    "A write that never becomes deliverable must eventually drop rather than block the queue for the life of the app.");
            }
        }

        // CMD-25's counter-case: a wrong API key never spends a queued write's attempts, so it is delivered once the key is right.
        [Test]
        public void Flush_WhileTheApiKeyIsRefused_KeepsEveryWriteHoweverLong()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Coded(401, "game.invalid_api_key"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);
                h.SetReachable(true);

                for (int i = 0; i < 110; i++)
                    h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                Assert.IsTrue(h.Client.IsAuthenticated, "Still signed in");
                Assert.AreEqual(2, ReplayRemaining(h, transport), "Both writes are kept past the attempt cap.");
            }
        }

        // A 404 no route answered is a wrong API URL, and a used-up plan refuses every call: neither says anything about the write.
        [TestCase(404, "{\"detail\":\"Not Found\"}")]
        [TestCase(404, "<html>nginx</html>")]
        [TestCase(405, "<html>nginx</html>")]
        [TestCase(404, "{\"detail\":{\"code\":\"request.not_found\",\"message\":\"Not Found\"}}")]
        [TestCase(429, "{\"detail\":{\"code\":\"API_CALLS_LIMIT_EXCEEDED\",\"usage\":11,\"cap\":10}}")]
        public void Flush_WhileNothingReadsTheWrite_KeepsEveryWriteHoweverLong(int status, string body)
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Status(status, body));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);
                h.SetReachable(true);

                for (int i = 0; i < 110; i++)
                    h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                Assert.AreEqual(2, ReplayRemaining(h, transport), "Both writes are kept.");
            }
        }

        // With nobody signed in there is no player to keep an offline write for, so the call says so instead of answering as done.
        [Test]
        public void AnOfflineWriteWithNobodySignedIn_IsRefused_AndKeptForNoOne()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Coded(401, "player.missing_token"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.SetReachable(false);

                FlockAuthException refused = Assert.Throws<FlockAuthException>(() => h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("a", "1") })));
                Assert.AreEqual(FlockErrorHints.SignInFirst, refused.Hint);

                h.SetReachable(true);
                FlockAuthException answered = Assert.Throws<FlockAuthException>(() => h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("a", "1") })));
                Assert.AreEqual(401, answered.StatusCode, "Control: online, the server answers; nothing refused before was kept in front of it.");
            }
        }

        // A write an earlier version kept for nobody never holds back what the server can answer.
        [Test]
        public void AWriteAnEarlierVersionKeptForNobody_DoesNotHoldBackAnother()
        {
            string sharedDir = Path.Combine(Path.GetTempPath(), "flock_nobody_" + Guid.NewGuid().ToString("N"));
            try
            {
                FlockFakeTransport transport = new FlockFakeTransport();
                transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Coded(401, "player.missing_token"));
                using (FlockTestClient h = FlockTestClient.Create(transport, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h.SetReachable(true);
                    h.Client.SnapshotStore.Write($"{FlockSnapshotStore.StateScope}/command/", "pending_writes", new List<PendingDataWrite> { new PendingDataWrite { Path = FlockEndpoints.CommandUpdatePlayerData, PayloadJson = "{}", Context = "old" } });

                    Assert.Throws<FlockAuthException>(() => h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("a", "1") })));

                    Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "The server was asked.");
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        // The server refuses another game's version before it reads the write, so it says nothing about the write.
        [Test]
        public void Flush_WhileTheGameVersionIsAnotherGames_KeepsEveryWriteHoweverLong()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Coded(404, "game_version.game_version_not_found"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                EnqueueTwoOfflineUpdates(h);
                h.SetReachable(true);

                for (int i = 0; i < 110; i++)
                    h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(110, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "One send a flush: the first write is kept, the second waits behind it.");

                // Control: a 404 about the write itself is final at once, for both.
                transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Coded(404, "game_command.player_data_not_found"));
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.AreEqual(112, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Both writes were still there");
                Assert.AreEqual(0, ReplayRemaining(h, transport));
            }
        }

        // ---- A write reports the leaderboards that turned its score away; the cached row does not keep them ----
        [Test]
        public void UpdatePlayerDataField_ReportsTheLeaderboardsThatRefusedIt()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-1", new List<DataField> { Field("coins", "1") });
                string row = RowJson("player-a", "tpl-1", "pd-1", new List<DataField> { Field("coins", "9000") });
                string refused = row.Substring(0, row.Length - 1) + ",\"leaderboard_refusals\":[" +
                    "{\"leaderboard_id\":\"lb-1\",\"leaderboard_name\":\"Daily\",\"reason\":\"gain_limit\",\"retryable\":true,\"retry_after_seconds\":120}," +
                    "{\"leaderboard_id\":\"lb-2\",\"leaderboard_name\":\"AllTime\",\"reason\":\"score_bounds\",\"retryable\":false,\"retry_after_seconds\":null}]}";
                transport.On("game_command", FlockFakeTransport.Ok(refused));

                PlayerData written = h.Run(() => h.Client.Commands.UpdatePlayerDataFieldAsync("pd-1", "coins", 9000));

                Assert.AreEqual(2, written.LeaderboardRefusals.Count, "Both refusals are reported.");
                LeaderboardRefusal daily = written.LeaderboardRefusals[0];
                Assert.AreEqual("Daily", daily.LeaderboardName, "By the board's name.");
                Assert.AreEqual("lb-1", daily.LeaderboardId);
                Assert.AreEqual(LeaderboardRefusalReasons.GainLimit, daily.Reason, "With the reason as the server spelled it.");
                Assert.IsTrue(daily.Retryable);
                Assert.AreEqual(120, daily.RetryAfterSeconds, "In two minutes.");
                LeaderboardRefusal allTime = written.LeaderboardRefusals[1];
                Assert.AreEqual(LeaderboardRefusalReasons.ScoreBounds, allTime.Reason);
                Assert.IsFalse(allTime.Retryable);
                Assert.IsNull(allTime.RetryAfterSeconds, "With no wait to give.");

                PlayerData cached = h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-1"));
                Assert.AreEqual("9000", cached.Data[0].Value.ToString(), "Precondition: the cache holds the write.");
                Assert.AreEqual(0, cached.LeaderboardRefusals.Count, "The cached row keeps the write, not its refusals.");
                Assert.AreEqual(2, written.LeaderboardRefusals.Count, "And the caller's answer keeps them.");
                Assert.AreEqual("score_bounds", LeaderboardRefusalReasons.ScoreBounds, "The constants are the server's spelling.");
                Assert.AreEqual("gain_limit", LeaderboardRefusalReasons.GainLimit);
            }
        }

        // Values no field describes are saved as the game's own JSON; a queue that cannot be read back loses every write in it.
        [TestCase("[1,\"b\"]")]
        [TestCase("[{\"id\":\"axe\"}]")]
        [TestCase("{\"x\":1}")]
        [TestCase("{\"home\":{\"x\":1}}")]
        public void AQueuedWriteOfAnyJson_IsReadBackAfterARelaunch(string json)
        {
            string sharedDir = Path.Combine(Path.GetTempPath(), "flock_relaunch_" + Guid.NewGuid().ToString("N"));
            try
            {
                FlockTestClient h1 = FlockTestClient.Create(new FlockFakeTransport(), config => config.OfflineCacheDirectory = sharedDir);
                h1.LoginAs("player-a");
                h1.SetReachable(false);
                h1.Run(() => h1.Client.Commands.UpdatePlayerDataFieldAsync("pd-1", "bag", JToken.Parse(json)));
                h1.Run(() => h1.Client.Commands.UpdatePlayerDataFieldAsync("pd-2", "score", 42));
                FlockClient.Shutdown();

                FlockFakeTransport transport2 = new FlockFakeTransport();
                transport2.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{}"));
                using (FlockTestClient h2 = FlockTestClient.Create(transport2, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h2.LoginAs("player-a");
                    h2.SetReachable(true);
                    h2.Run(() => h2.Client.Commands.FlushPendingWritesAsync());
                    List<FlockHttpRequest> sent = transport2.AllTo(FlockEndpoints.CommandUpdatePlayerData);
                    Assert.AreEqual(2, sent.Count, "Both saves waited through the relaunch");
                    Assert.AreEqual(JToken.Parse(json).ToString(), JObject.Parse(sent[0].JsonBody)["value"].ToString());
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        // ---- the most writes the queue holds ----
        // Each write saves the whole queue, so a thousand of them take a minute.
        private const int Kept = 20;

        [Test]
        public void TheQueueHoldsAThousandWrites()
        {
            using (FlockTestClient h = FlockTestClient.Create(new FlockFakeTransport()))
                Assert.AreEqual(1000, h.Client.Commands.MostKept);
        }

        [Test]
        public void PastTheLimit_TheOldestWritesAreDropped_WithOneWarning_AndTheRestAreSentInOrder()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.Client.Commands.MostKept = Kept;
                h.LoginAs("player-a");
                h.SetReachable(false);
                for (int i = 0; i < Kept; i++)
                    h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("n", i.ToString()) }));
                Assert.IsFalse(h.Logger.Logged(h.Logger.Warnings, "the most the queue holds"), "Control: a full queue drops nothing");
                for (int i = 0; i < 2; i++)
                    h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("n", "last" + i) }));

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                List<FlockHttpRequest> sent = transport.AllTo(FlockEndpoints.CommandUpdatePlayerData);
                Assert.AreEqual(Kept, sent.Count);
                Assert.AreEqual("2", (string)JObject.Parse(sent[0].JsonBody)["data"]["n"], "The two oldest are gone");
                Assert.AreEqual("last1", (string)JObject.Parse(sent[sent.Count - 1].JsonBody)["data"]["n"]);
                Assert.AreEqual(1, h.Logger.Warnings.FindAll(line => line.Contains("the most the queue holds")).Count);
            }
        }

        [Test]
        public void PastTheLimit_ADroppedWritesValue_IsForgottenOnceTheServerAnswers()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-2\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.Client.Commands.MostKept = Kept;
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-1", new List<DataField> { Field("unlocked", "false") });
                h.SetReachable(false);
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("unlocked", "true") }));
                for (int i = 0; i < Kept; i++)
                    h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-2", new List<DataField> { Field("n", i.ToString()) }));
                Assert.IsNotNull(h.Client.Player.TryGetCachedRow("pd-1"), "Control: kept while offline, where nothing could be read in its place");

                h.SetReachable(true);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());
                Assert.IsNull(h.Client.Player.TryGetCachedRow("pd-1"));
            }
        }

        // Over frames: an answer let through the gate comes back on the main thread, which a blocking wait would hold.
        [UnityTest]
        public IEnumerator PastTheLimit_WhileTheOldestIsBeingSent_TheNextOneGoesInstead()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.CommandUpdatePlayerData, FlockFakeTransport.Ok("{\"id\":\"pd-1\"}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.Client.Commands.MostKept = Kept;
                h.LoginAs("player-a");
                PrimeCachedRow(h, "player-a", "tpl-1", "pd-9", new List<DataField> { Field("n", "server") });
                h.SetReachable(false);
                for (int i = 0; i < Kept; i++)
                    h.Run(() => h.Client.Commands.UpdatePlayerDataAsync(i == 1 ? "pd-9" : "pd-1", new List<DataField> { Field("n", i.ToString()) }));
                h.SetReachable(true);
                transport.GateNext(FlockEndpoints.CommandUpdatePlayerData);
                Task flush = h.Client.Commands.FlushPendingWritesAsync();
                Assert.AreEqual(1, transport.CountTo(FlockEndpoints.CommandUpdatePlayerData), "Control: the oldest is on its way");
                h.SetReachable(false);
                h.Run(() => h.Client.Commands.UpdatePlayerDataAsync("pd-1", new List<DataField> { Field("n", "last") }));
                h.SetReachable(true);
                transport.ReleaseGate();
                yield return FlockTestWait.Until(() => flush.IsCompleted, "the queue was sent", 30f);
                h.Run(() => h.Client.Commands.FlushPendingWritesAsync());

                List<FlockHttpRequest> sent = transport.AllTo(FlockEndpoints.CommandUpdatePlayerData);
                Assert.AreEqual(Kept, sent.Count, "Each kept write is sent once");
                Assert.AreEqual("2", (string)JObject.Parse(sent[1].JsonBody)["data"]["n"]);
                Assert.AreEqual("last", (string)JObject.Parse(sent[sent.Count - 1].JsonBody)["data"]["n"]);
                Assert.IsNull(h.Client.Player.TryGetCachedRow("pd-9"), "The dropped one's value is forgotten, not the sent one's alone");
            }
        }
    }
}
