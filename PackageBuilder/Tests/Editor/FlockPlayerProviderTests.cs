using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Flock.Exceptions;
using Flock.Http;
using Flock.Models;
using Flock.Tests.Support;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Flock.Tests.Editor
{
    // PlayerProvider reads: by-id happy/not-found/validation, template-scoped fetch, and the never-cached
    // ban path (SNAP-15). CRUD writes go through FlockCommandProvider (covered in FlockCommandProviderTests).
    public class FlockPlayerProviderTests
    {
        // ---- PLYR-01 ----
        [Test]
        public void GetDataById_Success_ReturnsRow()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.PlayerDataById("pd-1"),
                FlockFakeTransport.Ok("{\"result\":{\"id\":\"pd-1\",\"player_id\":\"player-a\"}}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");

                PlayerData r = h.Run(() => h.Client.Player.GetDataByIdAsync("pd-1"));

                Assert.AreEqual("pd-1", r.Id);
            }
        }

        // ---- PLYR-02 ----
        [Test]
        public void GetDataById_NotFound_Throws()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.PlayerDataById("pd-x"), FlockFakeTransport.Coded(404, "player.not_found"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");

                Assert.Catch<FlockException>(() => h.Run(() => h.Client.Player.GetDataByIdAsync("pd-x")));
            }
        }

        // ---- PLYR (validation) ----
        [Test]
        public void GetDataById_EmptyId_ThrowsValidation_NoNetwork()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");

                Assert.Throws<FlockValidationException>(() => h.Run(() => h.Client.Player.GetDataByIdAsync("")));
                Assert.AreEqual(0, transport.Requests.Count, "Validation short-circuits before any request.");
            }
        }

        // ---- PLYR-06 ----
        [Test]
        public void GetMyDataByTemplate_Success_ReturnsRow()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On("player_data?page=",
                FlockFakeTransport.Ok("{\"items\":[{\"id\":\"pd-1\",\"player_template_id\":\"tpl-1\",\"player_id\":\"player-a\",\"data\":[]}],\"total\":1,\"page\":1,\"limit\":100}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");

                PlayerData r = h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-1"));

                Assert.IsNotNull(r);
                Assert.AreEqual("pd-1", r.Id);
            }
        }

        // ---- SNAP-15 (ban never cached): offline -> throws, never served from a snapshot ----
        [Test]
        public void GetBan_Offline_Throws_NeverServedFromCache()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                transport.GoOffline();

                Assert.Catch<FlockNetworkException>(() => h.Run(() => h.Client.Player.GetBanAsync("player-a")));
            }
        }

        // ---- PLYR (validation) ----
        [Test]
        public void GetBan_EmptyPlayerId_ThrowsValidation()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");

                Assert.Throws<FlockValidationException>(() => h.Run(() => h.Client.Player.GetBanAsync("")));
            }
        }

        // ---- The wallet: balances by currency code, from the template tagged "currency" ----
        // Both answers as the local backend sent them: the template list enveloped, each wallet category an object of integer fields.
        private const string TemplateList =
            "{\"error\":{\"code\":null},\"response\":{\"message\":null,\"code\":null},\"result\":[" +
            "{\"id\":\"tpl-progress\",\"name\":\"progress\",\"game_version_id\":\"gv-1\",\"schema\":[],\"data\":[],\"tag\":\"progress\"}," +
            "{\"id\":\"tpl-wallet\",\"name\":\"currencies\",\"game_version_id\":\"gv-1\",\"schema\":[],\"data\":[],\"tag\":\"currency\"}]}";

        private static string Currency(string code, string value)
            => "{\"type\":\"integer\",\"value\":" + value + ",\"type_name\":\"currency\",\"field_name\":\"" + code + "\"}";

        private static readonly string WalletRow =
            "{\"id\":\"pd-wallet\",\"player_template_id\":\"tpl-wallet\",\"game_id\":\"game-1\",\"player_id\":\"player-a\",\"data\":[" +
            "{\"type\":\"object\",\"value\":[" + Currency("Gold", "250") + "," + Currency("Gems", "0") + "],\"type_name\":\"wallet\",\"field_name\":\"game_currencies\"}," +
            "{\"type\":\"object\",\"value\":[" + Currency("SAR", "1200") + "],\"type_name\":\"wallet\",\"field_name\":\"real_currencies\"}]}";

        private const string ProgressRow = "{\"id\":\"pd-progress\",\"player_template_id\":\"tpl-progress\",\"player_id\":\"player-a\",\"data\":[]}";

        private static FlockFakeTransport WithRows(params string[] rows)
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On("player_data?page=", FlockFakeTransport.Ok("{\"items\":[" + string.Join(",", rows) + "],\"total\":" + rows.Length + ",\"page\":1,\"limit\":100}"));
            transport.On(FlockEndpoints.PlayerTemplate, FlockFakeTransport.Ok(TemplateList));
            return transport;
        }

        private static ShopItem WalletItem(string currency, int price) => new ShopItem { Id = "item", Currency = currency, Price = price };

        [Test]
        public void GetWallet_ReadsEachCurrencysBalance_FromTheCurrencyTemplatesRow()
        {
            using (FlockTestClient h = FlockTestClient.Create(WithRows(ProgressRow, WalletRow)))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);

                FlockWallet wallet = h.Run(() => h.Client.Player.GetWalletAsync());

                Assert.AreEqual(250, wallet.BalanceOf("Gold"));
                Assert.AreEqual(0, wallet.BalanceOf("Gems"));
                Assert.IsTrue(wallet.Holds("Gems"), "A zero balance is still held.");
                Assert.AreEqual(1200, wallet.RealCurrencies["SAR"]);
                Assert.IsFalse(wallet.GameCurrencies.ContainsKey("SAR"), "Real currencies are kept apart from the game's own.");
                Assert.AreEqual(0, wallet.BalanceOf("Shard"));
                Assert.IsFalse(wallet.Holds("Shard"));
                Assert.IsFalse(wallet.Holds("gold"), "Codes are matched exactly, as the server matches them.");
            }
        }

        // A read sent before the player's data was dropped may answer with data from before a change: it is handed back but never kept.
        [UnityTest]
        public IEnumerator AReadOnItsWay_WhenThePlayersDataIsDropped_DoesNotPutTheOldDataBack()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.PlayerTemplate, FlockFakeTransport.Ok(TemplateList));
            transport.Default(request =>
            {
                bool sentFirst = transport.AllTo("player_data?page=").IndexOf(request) == 0;
                string row = WalletRow.Replace(Currency("Gold", "250"), Currency("Gold", sentFirst ? "250" : "80"));
                return FlockFakeTransport.Ok("{\"items\":[" + row + "],\"total\":1,\"page\":1,\"limit\":100}");
            });
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                h.Run(() => h.Client.Player.GetTemplatesAsync());
                transport.GateNext("player_data?page=");

                Task<FlockWallet> before = h.Client.Player.GetWalletAsync();
                yield return FlockTestWait.Until(() => transport.CountTo("player_data?page=") == 1, "The first read is on its way");
                h.Client.Player.ForgetPlayerData("player-a");
                transport.ReleaseGate();
                yield return FlockTestWait.Until(() => before.IsCompleted, "The read from before the drop answered");

                Assert.AreEqual(250, before.Result.BalanceOf("Gold"), "Control: the earlier read answered with the earlier balance, to its caller.");
                Assert.AreEqual(80, h.Run(() => h.Client.Player.GetWalletAsync()).BalanceOf("Gold"), "The earlier answer was not kept: the next read asked the server.");
                Assert.AreEqual(2, transport.CountTo("player_data?page="));
            }
        }

        // The player's data reads: the first answers the wallet with 250 Gold, every later one with 80.
        private static FlockFakeTransport FirstReadOlderThanTheRest()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            transport.On(FlockEndpoints.PlayerTemplate, FlockFakeTransport.Ok(TemplateList));
            transport.Default(request =>
            {
                bool sentFirst = transport.AllTo("player_data?page=").IndexOf(request) == 0;
                string row = WalletRow.Replace(Currency("Gold", "250"), Currency("Gold", sentFirst ? "250" : "80"));
                return FlockFakeTransport.Ok("{\"items\":[" + row + "],\"total\":1,\"page\":1,\"limit\":100}");
            });
            return transport;
        }

        // The wallet row a purchase, consume or fund grant answers with, holding this much Gold.
        private static PlayerData WalletWithGold(string gold)
            => JsonConvert.DeserializeObject<PlayerData>(WalletRow.Replace(Currency("Gold", "250"), Currency("Gold", gold)));

        // A money answer's row is newer than a read already on its way: that read is handed back but never kept, and the row applied over cached data is.
        [UnityTest]
        public IEnumerator AReadOnItsWay_WhenAServerRowIsApplied_DoesNotPutTheOlderDataBack()
        {
            FlockFakeTransport transport = FirstReadOlderThanTheRest();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                h.Run(() => h.Client.Player.GetTemplatesAsync());
                transport.GateNext("player_data?page=");

                Task<FlockWallet> before = h.Client.Player.GetWalletAsync();
                yield return FlockTestWait.Until(() => transport.CountTo("player_data?page=") == 1, "The first read is on its way");
                h.Client.Player.ApplyServerPlayerData(WalletWithGold("80"));
                transport.ReleaseGate();
                yield return FlockTestWait.Until(() => before.IsCompleted, "The read from before the row answered");

                Assert.AreEqual(250, before.Result.BalanceOf("Gold"), "Control: the earlier read answered with the earlier balance, to its caller.");
                Assert.AreEqual(80, h.Run(() => h.Client.Player.GetWalletAsync()).BalanceOf("Gold"), "The earlier answer was not kept: the next read asked the server.");
                Assert.AreEqual(2, transport.CountTo("player_data?page="));
                h.Client.Player.ApplyServerPlayerData(WalletWithGold("40"));
                Assert.AreEqual(40, h.Run(() => h.Client.Player.GetWalletAsync()).BalanceOf("Gold"), "Control: a row applied over the cached data is kept.");
                Assert.AreEqual(2, transport.CountTo("player_data?page="), "Read from the cache.");
            }
        }

        // Two money answers can arrive out of order: the row the server changed last is the one kept.
        [Test]
        public void AServerRow_OlderThanTheOneKept_DoesNotReplaceIt()
        {
            using (FlockTestClient h = FlockTestClient.Create(WithRows(WalletRow)))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                h.Run(() => h.Client.Player.GetWalletAsync());
                PlayerData newer = WalletWithGold("40");
                newer.UpdatedAt = new DateTime(2026, 12, 29, 10, 0, 5, DateTimeKind.Utc);
                PlayerData older = WalletWithGold("80");
                older.UpdatedAt = newer.UpdatedAt.AddSeconds(-1);

                h.Client.Player.ApplyServerPlayerData(newer);
                h.Client.Player.ApplyServerPlayerData(older);
                Assert.AreEqual(40, h.Run(() => h.Client.Player.GetWalletAsync()).BalanceOf("Gold"), "The older answer came last.");

                PlayerData sameInstant = WalletWithGold("30");
                sameInstant.UpdatedAt = newer.UpdatedAt;
                h.Client.Player.ApplyServerPlayerData(sameInstant);
                Assert.AreEqual(30, h.Run(() => h.Client.Player.GetWalletAsync()).BalanceOf("Gold"), "A row as new is taken: the server can stamp a grant's answer with the time of the change before it.");
            }
        }

        // A read started once a money answer's row was applied is sent afresh, never joined to a read from before the row.
        [UnityTest]
        public IEnumerator AReadAfterAServerRowIsApplied_IsNotJoinedToAReadFromBefore()
        {
            FlockFakeTransport transport = FirstReadOlderThanTheRest();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                h.Run(() => h.Client.Player.GetTemplatesAsync());
                transport.GateNext("player_data?page=");

                Task<FlockWallet> before = h.Client.Player.GetWalletAsync();
                yield return FlockTestWait.Until(() => transport.CountTo("player_data?page=") == 1, "The first read is on its way");
                h.Client.Player.ApplyServerPlayerData(WalletWithGold("80"));
                Task<FlockWallet> after = h.Client.Player.GetWalletAsync();
                transport.ReleaseGate();
                yield return FlockTestWait.Until(() => before.IsCompleted && after.IsCompleted, "Both reads answered");

                Assert.AreEqual(250, before.Result.BalanceOf("Gold"), "Control: the read from before the row answered its caller with the earlier balance.");
                Assert.AreEqual(80, after.Result.BalanceOf("Gold"), "The read after the row asked the server.");
                Assert.AreEqual(2, transport.CountTo("player_data?page="));
            }
        }

        // Another player's row applied while this player's read is on its way: that read, once ended, leaves no place behind that later reads would join.
        [UnityTest]
        public IEnumerator AReadEndedAfterAnotherPlayersRowWasApplied_IsNotJoinedByTheNextRead()
        {
            FlockFakeTransport transport = FirstReadOlderThanTheRest();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-b");
                h.SetReachable(true);
                h.Run(() => h.Client.Player.GetTemplatesAsync());
                transport.GateNext("player_data?page=");

                Task<FlockWallet> before = h.Client.Player.GetWalletAsync();
                yield return FlockTestWait.Until(() => transport.CountTo("player_data?page=") == 1, "The first read is on its way");
                h.Client.Player.ApplyServerPlayerData(WalletWithGold("80"));
                transport.ReleaseGate();
                yield return FlockTestWait.Until(() => before.IsCompleted, "The read from before the row answered");

                Assert.AreEqual(250, before.Result.BalanceOf("Gold"), "Control: the read answered its caller.");
                Assert.AreEqual(80, h.Run(() => h.Client.Player.GetWalletAsync()).BalanceOf("Gold"), "The next read asked the server, not the ended read.");
                Assert.AreEqual(2, transport.CountTo("player_data?page="));
            }
        }

        // A read from before a row, ending while a newer read is still on its way, leaves that newer read for the next one to join.
        [UnityTest]
        public IEnumerator AReadFromBeforeARow_EndingLate_LeavesTheNewerReadForTheNextToJoin()
        {
            FlockFakeTransport transport = FirstReadOlderThanTheRest();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                h.Run(() => h.Client.Player.GetTemplatesAsync());

                TaskCompletionSource<bool> firstGate = transport.GateNext("player_data?page=");
                Task<FlockWallet> first = h.Client.Player.GetWalletAsync();
                yield return FlockTestWait.Until(() => transport.CountTo("player_data?page=") == 1, "The first read is on its way");
                h.Client.Player.ApplyServerPlayerData(WalletWithGold("80"));
                transport.GateNext("player_data?page=");
                Task<FlockWallet> second = h.Client.Player.GetWalletAsync();
                yield return FlockTestWait.Until(() => transport.CountTo("player_data?page=") == 2, "The second read is on its way");
                firstGate.TrySetResult(true);
                yield return FlockTestWait.Until(() => first.IsCompleted, "The first read ended");
                Assert.IsFalse(second.IsCompleted, "Control: the second read is still on its way.");

                Task<FlockWallet> third = h.Client.Player.GetWalletAsync();
                Assert.AreEqual(2, transport.CountTo("player_data?page="), "The third read joined the second rather than sending one of its own.");
                transport.ReleaseGate();
                yield return FlockTestWait.Until(() => second.IsCompleted && third.IsCompleted, "The second and third reads answered");

                Assert.AreEqual(250, first.Result.BalanceOf("Gold"), "Control: the first read answered its caller with the earlier balance.");
                Assert.AreEqual(80, third.Result.BalanceOf("Gold"));
            }
        }

        // A record made after the first read is found by the next one, and one that is there is still answered from memory.
        [Test]
        public void ARecordMissingFromTheKeptRows_IsAskedForAgain_AndOneThatIsThereIsNot()
        {
            FlockFakeTransport transport = WithRows(WalletRow);
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                Assert.IsNull(h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-progress")), "Control: not made yet.");
                Assert.AreEqual(1, transport.CountTo("player_data?page="), "A record missing from a fresh answer is not asked for twice.");

                transport.On("player_data?page=", FlockFakeTransport.Ok("{\"items\":[" + WalletRow + "," + ProgressRow + "],\"total\":2,\"page\":1,\"limit\":100}"));
                PlayerData made = h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-progress"));

                Assert.IsNotNull(made, "The server has it since.");
                h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-progress"));
                h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-wallet"));
                Assert.AreEqual(2, transport.CountTo("player_data?page="), "Records that are there are answered from memory.");
            }
        }

        // Answered after its player left, the read would be laid over with the next player's queued saves: it is handed back, not kept.
        [UnityTest]
        public IEnumerator ARecordAskedForAgain_AnsweredAfterASignOut_LeavesTheKeptRows()
        {
            FlockFakeTransport transport = WithRows(WalletRow);
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                PlayerData kept = h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-wallet"));
                transport.GateNext("player_data?page=");
                Task<PlayerData> missing = h.Client.Player.GetMyDataByTemplateAsync("tpl-progress");
                h.Client.Authentication.Logout();
                transport.ReleaseGate();
                yield return FlockTestWait.UntilDone(missing);
                h.LoginAs("player-a");
                Assert.AreSame(kept, h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-wallet")));
            }
        }

        // Offline the kept rows are all there is: a missing record answers null as before, and the rows stay.
        [Test]
        public void ARecordMissingFromTheKeptRows_Offline_AnswersNull_AndKeepsTheRows()
        {
            FlockFakeTransport transport = WithRows(WalletRow);
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-wallet"));
                h.SetReachable(false);

                Assert.IsNull(h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-progress")));
                Assert.IsNotNull(h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-wallet")));
                Assert.AreEqual(1, transport.CountTo("player_data?page="));
            }
        }

        // Two calls share one read: the first caller's cancel ends its own wait only.
        [UnityTest]
        public IEnumerator ASharedRead_GivenUpByOneCaller_StillAnswersTheOther([Values("data", "templates", "assets")] string kind)
        {
            FlockFakeTransport transport = WithRows(WalletRow);
            transport.On("/v1/" + FlockEndpoints.Asset, FlockFakeTransport.Ok("{\"result\":[{\"id\":\"a\",\"name\":\"a\"}]}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            using (CancellationTokenSource first = new CancellationTokenSource())
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                transport.GateNext(kind == "assets" ? FlockEndpoints.Asset : kind == "data" ? "player_data?page=" : FlockEndpoints.PlayerTemplate);
                Func<CancellationToken, Task> read = token => kind == "assets" ? h.Client.Asset.GetAllAsync(token)
                    : kind == "data" ? (Task)h.Client.Player.GetMyDataByTemplateAsync("tpl-wallet", token) : h.Client.Player.GetTemplatesAsync(token);
                Task givenUp = read(first.Token);
                Task waiting = read(CancellationToken.None);
                first.Cancel();
                Assert.IsFalse(transport.LatestCancellationToken.IsCancellationRequested, "The shared read goes on");
                float until = Time.realtimeSinceStartup + 5f;
                while (!givenUp.IsCompleted && Time.realtimeSinceStartup < until)
                    yield return null;
                Assert.IsTrue(givenUp.IsCanceled, "The one that gave up stops waiting at once");
                transport.ReleaseGate();
                while (!waiting.IsCompleted && Time.realtimeSinceStartup < until)
                    yield return null;
                Assert.AreEqual(TaskStatus.RanToCompletion, waiting.Status, waiting.Exception?.ToString());
            }
        }

        // A read cancelled before it was sent ends at once; it is never kept as the read on its way, so the next read asks the server.
        [Test]
        public void AReadCancelledBeforeItWasSent_IsNotKeptForTheNextRead()
        {
            FlockFakeTransport transport = WithRows(WalletRow);
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                CancellationTokenSource cancelled = new CancellationTokenSource();
                cancelled.Cancel();

                Assert.Catch<OperationCanceledException>(() => h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-wallet", cancelled.Token)));
                Assert.AreEqual(0, transport.CountTo("player_data?page="), "Control: nothing was sent.");

                PlayerData row = h.Run(() => h.Client.Player.GetMyDataByTemplateAsync("tpl-wallet"));

                Assert.AreEqual("pd-wallet", row.Id, "The next read asked the server rather than handing back the cancelled one.");
                Assert.AreEqual(1, transport.CountTo("player_data?page="));
            }
        }

        [Test]
        public void Wallet_CanAfford_OnlyAGameCurrencyItemItsBalanceCovers()
        {
            using (FlockTestClient h = FlockTestClient.Create(WithRows(WalletRow)))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);
                FlockWallet wallet = h.Run(() => h.Client.Player.GetWalletAsync());

                Assert.IsTrue(wallet.CanAfford(WalletItem("Gold", 250)), "Exactly the balance is enough.");
                Assert.IsFalse(wallet.CanAfford(WalletItem("Gold", 251)));
                Assert.IsFalse(wallet.CanAfford(WalletItem("Shard", 0)), "A currency the wallet does not hold buys nothing, even at no cost.");
                Assert.IsFalse(wallet.CanAfford(new ShopItem { Id = "pack", Currency = "Gold", Price = 1, IsRealMoney = true }), "A real-money item is bought through the store, never the wallet, whatever the wallet holds.");
                Assert.IsFalse(wallet.CanAfford(WalletItem("SAR", 1)), "A real currency is never spent from the wallet.");
                Assert.IsFalse(wallet.CanAfford(null));
            }
        }

        [Test]
        public void GetWallet_PlayerWithoutAWalletRow_ThrowsWithAHint()
        {
            using (FlockTestClient h = FlockTestClient.Create(WithRows(ProgressRow)))
            {
                h.LoginAs("player-a");
                h.SetReachable(true);

                FlockValidationException ex = Assert.Throws<FlockValidationException>(() => h.Run(() => h.Client.Player.GetWalletAsync()));

                StringAssert.Contains("currency template", ex.Hint);
            }
        }

        [Test]
        public void GetWallet_NotSignedIn_ThrowsBeforeReadingPlayerData()
        {
            FlockFakeTransport transport = WithRows(WalletRow);
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.SetReachable(true);

                Assert.Catch<FlockException>(() => h.Run(() => h.Client.Player.GetWalletAsync()));
                Assert.AreEqual(0, transport.CountTo("player_data?page="));
            }
        }

        [Test]
        public void Wallet_FromAPurchasesWallet_ReadsTheSameShape()
        {
            PlayerData row = Newtonsoft.Json.JsonConvert.DeserializeObject<PlayerData>(WalletRow);

            FlockWallet wallet = FlockWallet.From(row);

            Assert.AreEqual(250, wallet.BalanceOf("Gold"));
            Assert.AreEqual(0, FlockWallet.From(null).GameCurrencies.Count, "A purchase that returned no wallet reads as an empty one.");
        }
    }
}
