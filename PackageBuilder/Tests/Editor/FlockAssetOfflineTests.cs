using System;
using System.Collections.Generic;
using System.IO;
using Flock;
using Flock.Exceptions;
using Flock.Http;
using Flock.Models;
using Flock.Providers;
using Flock.Tests.Support;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Flock.Tests.Editor
{
    // Asset metadata offline behaviour (ASST): the asset index is persisted to the snapshot store on the online
    // fetch, then served from disk on a later offline launch. The FlockAssetCache file cache itself is covered by
    // FlockAssetProviderTests. "Offline" here is the reachability seam.
    public class FlockAssetOfflineTests
    {
        private const string SharedPrefix = "flock_asset_";

        // Launch 1 fetches the asset list online (persisting the disk index); returns the shared cache dir.
        private static string FetchOnlineThenShutdown(params string[] assetIds)
        {
            string sharedDir = Path.Combine(Path.GetTempPath(), SharedPrefix + Guid.NewGuid().ToString("N"));

            List<string> items = new List<string>();
            foreach (string id in assetIds)
                items.Add("{\"id\":\"" + id + "\"}");

            FlockFakeTransport t1 = new FlockFakeTransport();
            t1.On(FlockEndpoints.Asset, FlockFakeTransport.Ok("{\"result\":[" + string.Join(",", items) + "]}"));
            FlockTestClient h1 = FlockTestClient.Create(t1, config => config.OfflineCacheDirectory = sharedDir);
            h1.SetReachable(true);
            List<AssetSchema> online = h1.Run(() => h1.Client.Asset.GetAllAsync());
            Assert.AreEqual(assetIds.Length, online.Count, "Online fetch returns the full list.");
            FlockClient.Shutdown(); // relaunch: leave the disk index intact (do NOT Dispose -> would delete the dir)
            return sharedDir;
        }

        // ---- ASST-03: metadata served from the disk index on a later offline launch ----
        [Test]
        public void GetAll_Offline_ServedFromDiskIndex_NoNetwork()
        {
            string sharedDir = FetchOnlineThenShutdown("a1", "a2");
            try
            {
                FlockFakeTransport t2 = new FlockFakeTransport();
                using (FlockTestClient h2 = FlockTestClient.Create(t2, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h2.SetReachable(false);

                    List<AssetSchema> offline = h2.Run(() => h2.Client.Asset.GetAllAsync());

                    Assert.AreEqual(2, offline.Count, "Metadata served from the disk index while offline.");
                    Assert.AreEqual(0, t2.CountTo(FlockEndpoints.Asset), "No network fetch when offline with a disk index.");
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        // ---- ASST-06: an offline read must not pin the catalog for the rest of the process ----
        // The offline branch returns before its first await, so the fetch method's finally had already cleared the
        // in-flight field by the time the caller assigned it — leaving a completed task pinned and every later read
        // served from it, reconnection or not. ClearCache() did not reset it either.
        [Test]
        public void GetAll_OfflineThenReconnect_RefetchesFromServer()
        {
            string sharedDir = FetchOnlineThenShutdown("a1", "a2");
            try
            {
                FlockFakeTransport t2 = new FlockFakeTransport();
                // The catalog gained an asset while the player was offline.
                t2.On(FlockEndpoints.Asset, FlockFakeTransport.Ok("{\"result\":[{\"id\":\"a1\"},{\"id\":\"a2\"},{\"id\":\"a3\"}]}"));
                using (FlockTestClient h2 = FlockTestClient.Create(t2, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h2.SetReachable(false);
                    List<AssetSchema> offline = h2.Run(() => h2.Client.Asset.GetAllAsync());
                    Assert.AreEqual(2, offline.Count, "Offline read is served from the disk index.");
                    Assert.AreEqual(0, t2.CountTo(FlockEndpoints.Asset), "No network call while offline.");

                    h2.SetReachable(true);
                    List<AssetSchema> online = h2.Run(() => h2.Client.Asset.GetAllAsync());

                    Assert.AreEqual(3, online.Count, "Reconnecting refetches — an offline read must not pin the catalog.");
                    Assert.AreEqual(1, t2.CountTo(FlockEndpoints.Asset), "Exactly one fetch, made after reconnecting.");
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        // ---- ASST-04: after the catalog is loaded offline, a by-id read is served without the network ----
        [Test]
        public void GetById_Offline_AfterCatalogLoad_ServedWithoutNetwork()
        {
            string sharedDir = FetchOnlineThenShutdown("a1", "a2");
            try
            {
                FlockFakeTransport t2 = new FlockFakeTransport();
                using (FlockTestClient h2 = FlockTestClient.Create(t2, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h2.SetReachable(false);

                    // Load the catalog from disk (offline) — proven by GetAll_Offline — then read a single asset.
                    h2.Run(() => h2.Client.Asset.GetAllAsync());
                    AssetSchema a = h2.Run(() => h2.Client.Asset.GetByIdAsync("a1"));

                    Assert.IsNotNull(a, "By-id read served from the offline-loaded catalog.");
                    Assert.AreEqual(0, t2.CountTo(FlockEndpoints.AssetById("a1")), "No network for a by-id read after the catalog is loaded offline.");
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        [Test]
        public void GetById_TheServerGivesNoAnswer_TheSavedRecordStandsInForAWhile()
        {
            string sharedDir = FetchOnlineThenShutdown("a1", "a2");
            try
            {
                FlockFakeTransport t2 = new FlockFakeTransport().Default(request => FlockFakeTransport.Offline());
                using (FlockTestClient h2 = FlockTestClient.Create(t2, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h2.SetReachable(true);
                    Assert.AreEqual("a1", h2.Run(() => h2.Client.Asset.GetByIdAsync("a1")).Id);
                    Assert.AreEqual("a1", h2.Run(() => h2.Client.Asset.GetByIdAsync("a1")).Id);
                    Assert.AreEqual("a2", h2.Run(() => h2.Client.Asset.GetByIdAsync("a2")).Id);
                    Assert.AreEqual(1, t2.Requests.Count, "Asked once, not at every read.");
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        [Test]
        public void GetByName_TheServerGivesNoAnswer_TheSavedListStandsInForAWhile()
        {
            string sharedDir = FetchOnlineThenShutdown("a1", "a2");
            try
            {
                FlockFakeTransport t2 = new FlockFakeTransport().Default(request => FlockFakeTransport.Offline());
                using (FlockTestClient h2 = FlockTestClient.Create(t2, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h2.SetReachable(true);
                    Assert.AreEqual(2, h2.Run(() => h2.Client.Asset.GetAllAsync()).Count);
                    Assert.AreEqual(2, h2.Run(() => h2.Client.Asset.GetAllAsync()).Count);
                    Assert.AreEqual("a1", h2.Run(() => h2.Client.Asset.GetByIdAsync("a1")).Id);
                    Assert.AreEqual(1, t2.Requests.Count, "Asked once, not at every read.");
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        [UnityTest]
        public System.Collections.IEnumerator GetByName_WhenTheCacheIsClearedMeanwhile_StillFindsTheAsset()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On(FlockEndpoints.Asset, FlockFakeTransport.Ok("{\"result\":[{\"id\":\"a1\",\"name\":\"sword\"}]}"));
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                h.SetReachable(true);
                transport.GateNext(FlockEndpoints.Asset);
                System.Threading.Tasks.Task<AssetSchema> reading = h.Client.Asset.GetByNameAsync("sword");
                h.Client.Asset.ClearCache();
                transport.ReleaseGate();
                yield return FlockTestWait.Until(() => reading.IsCompleted, "The read ends");
                Assert.AreEqual("a1", reading.Result.Id);
            }
        }

        [Test]
        public void GetById_OfflineThenReconnect_AsksTheServerOnce()
        {
            string sharedDir = FetchOnlineThenShutdown("a1", "a2");
            try
            {
                FlockFakeTransport t2 = new FlockFakeTransport().On(FlockEndpoints.AssetById("a1"), FlockFakeTransport.Ok("{\"result\":{\"id\":\"a1\",\"name\":\"new\"}}"));
                using (FlockTestClient h2 = FlockTestClient.Create(t2, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h2.SetReachable(false);
                    Assert.IsNull(h2.Run(() => h2.Client.Asset.GetByIdAsync("a1")).Name, "Precondition: the saved record");
                    h2.SetReachable(true);
                    Assert.AreEqual("new", h2.Run(() => h2.Client.Asset.GetByIdAsync("a1")).Name);
                    Assert.AreEqual("new", h2.Run(() => h2.Client.Asset.GetByIdAsync("a1")).Name);
                    Assert.AreEqual(1, t2.CountTo(FlockEndpoints.AssetById("a1")), "The server's answer is kept.");
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        // ---- A by-id read with the network down is served from the disk index, read from the client's own reachability ----
        [Test]
        public void GetById_Offline_ServedFromTheDiskIndexWithoutTheCatalog()
        {
            string sharedDir = FetchOnlineThenShutdown("a1", "a2");
            try
            {
                FlockFakeTransport t2 = new FlockFakeTransport();
                using (FlockTestClient h2 = FlockTestClient.Create(t2, config => config.OfflineCacheDirectory = sharedDir))
                {
                    h2.SetReachable(false);

                    AssetSchema a = h2.Run(() => h2.Client.Asset.GetByIdAsync("a1"));

                    Assert.AreEqual("a1", a.Id, "Served from the disk index.");
                    Assert.AreEqual(0, t2.Requests.Count, "Nothing was sent: the client said the network is down.");
                }
            }
            finally
            {
                if (Directory.Exists(sharedDir))
                    Directory.Delete(sharedDir, true);
            }
        }

        // ---- ASST: cold cache + offline -> throws (nothing to serve) ----
        [Test]
        public void GetAll_ColdOffline_Throws()
        {
            FlockFakeTransport transport = new FlockFakeTransport();
            using (FlockTestClient h = FlockTestClient.Create(transport))
            {
                transport.GoOffline(); // transport-level failure, no disk index yet

                Assert.Catch<FlockNetworkException>(() => h.Run(() => h.Client.Asset.GetAllAsync()));
            }
        }

        [Test]
        public void InABrowser_TheAssetCacheIsNeverUsed()
        {
            using (FlockTestClient h = FlockTestClient.Create(new FlockFakeTransport()))
            {
                DateTime updatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                AssetSchema asset = new AssetSchema { Id = "a", UpdatedAt = updatedAt };
                new FlockAssetCache(h.Client.InitConfig.AssetCacheDirectory, 0).Write("a", updatedAt, new byte[] { 1 });
                Assert.IsTrue(h.Client.Asset.IsCached(asset), "Control: on disk, and used on every other platform.");
                h.Client.Asset.RunsInABrowser = true;
                Assert.IsFalse(h.Client.Asset.IsCached(asset));
                Assert.AreEqual(1, h.Client.Asset.GetUncached(new[] { asset }).Count);
            }
        }
    }
}
