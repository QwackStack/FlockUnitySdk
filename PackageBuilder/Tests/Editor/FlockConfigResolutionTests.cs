using Flock.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using Flock.Config;
using Flock.Exceptions;
using Flock.Http;
using Flock.Models;
using NUnit.Framework;

using UnityEngine;

namespace Flock.Tests
{
    // Locks the config value resolution: GetByConfigIdAsync<T> returns the patch's data when a patch
    // exists for the game version, and falls back to the config's own data when there is no patch
    // (instead of empty defaults). Hermetic — a routing fake adapter answers both fetches.
    public class FlockConfigResolutionTests
    {
        private const string ConfigId = "cfg1";

        private class TestConfig
        {
            public int Coins { get; set; }
        }

        // Routes by URL: a /game_patch/* request gets the patches body, anything else the config body.
        private sealed class RoutingAdapter : IFlockHttpAdapter
        {
            private readonly string _patchesBody;
            private readonly string _configBody;
            private readonly int _patchesStatus;
            public RoutingAdapter(string patchesBody, string configBody, int patchesStatus = 200) { _patchesBody = patchesBody; _configBody = configBody; _patchesStatus = patchesStatus; }
            public Task<FlockHttpResponse> SendAsync(FlockHttpRequest request, CancellationToken cancellationToken)
            {
                bool patches = request.Url.Contains("/game_patch/");
                return Task.FromResult(new FlockHttpResponse { Result = FlockHttpResult.Success, StatusCode = patches ? _patchesStatus : 200, Body = patches ? _patchesBody : _configBody });
            }
        }

        private static string OnePatch(int coins) =>
            "{\"result\":[{\"id\":\"p1\",\"game_config_id\":\"" + ConfigId + "\",\"data\":[{\"field_name\":\"coins\",\"type\":\"int\",\"value\":" + coins + "}]}]}";
        private const string NoPatches = "{\"result\":[]}";
        private static string ConfigBody(int coins) =>
            "{\"result\":{\"id\":\"" + ConfigId + "\",\"name\":\"test\",\"data\":[{\"field_name\":\"coins\",\"type\":\"int\",\"value\":" + coins + "}]}}";

        [SetUp]
        public void SetUp()
        {
            FlockConfigAsset asset = ScriptableObject.CreateInstance<FlockConfigAsset>();
            asset.apiUrl = "https://test.invalid";
            asset.apiKey = "test-key";
            asset.gameId = "test-game";
            asset.gameVersion = "1.0.0";
            asset.gameVersionId = "test-gvid";
            asset.analyticsEnabled = false;
            asset.enableOfflineCache = false;
            asset.autoInitializeOnLoad = false;
            FlockClient.Create(asset.ToInitConfig(), new NullFlockLogger());
        }

        [TearDown]
        public void TearDown()
        {
            FlockClient.Shutdown();
            FlockHttpClient.Configure(TimeSpan.FromSeconds(30));
        }

        // Runs off Unity's sync-context so blocking for the result can't deadlock.
        private static T Run<T>(Func<Task<T>> action) => Task.Run(action).GetAwaiter().GetResult();

        [Test]
        public void PatchPresent_ReturnsPatchData()
        {
            FlockHttpClient.Configure(new RoutingAdapter(OnePatch(200), ConfigBody(100)));
            TestConfig result = Run(() => FlockClient.Instance.Config.GetByConfigIdAsync<TestConfig>(ConfigId, CancellationToken.None));
            Assert.AreEqual(200, result.Coins);
        }

        [Test]
        public void NoPatch_FallsBackToConfigData()
        {
            FlockHttpClient.Configure(new RoutingAdapter(NoPatches, ConfigBody(100)));
            TestConfig result = Run(() => FlockClient.Instance.Config.GetByConfigIdAsync<TestConfig>(ConfigId, CancellationToken.None));
            Assert.AreEqual(100, result.Coins);
        }

        // Measured on production: the patch route answers an id no config of the game has, and the fix names that cause.
        [Test]
        public void AnIdNoConfigHas_IsRefused_WithAFixForAWrongId()
        {
            FlockHttpClient.Configure(new RoutingAdapter("{\"detail\":{\"code\":\"game_patch.game_config_not_found\",\"message\":\"Game config with ID 'cfg1' not found\"}}", ConfigBody(100), 404));
            FlockException refused = Assert.Catch<FlockException>(() => Run(() => FlockClient.Instance.Config.GetByConfigIdAsync<TestConfig>(ConfigId, CancellationToken.None)));
            Assert.AreEqual(FlockErrorCode.GamePatchGameConfigNotFound, refused.ErrorCode);
            StringAssert.Contains("No config in this game has this id", refused.Hint);
        }

        private const string OldRow = "{\"id\":\"cfg\",\"name\":\"old\",\"schema\":{\"max_health\":\"integer\",\"boss\":{\"name\":\"string\"},\"odd\":7},"
            + "\"data\":{\"max_health\":50,\"boss\":{\"name\":\"Ogre\"},\"drops\":[1,{\"id\":\"axe\"}],\"speed\":1.5,\"on\":true,\"none\":null}}";

        // Rows saved before the typed shape still answer a plain map, for the schema and the data.
        [Test]
        public void AConfigSavedInTheOldShape_IsRead()
        {
            GameConfigSchema config = Newtonsoft.Json.JsonConvert.DeserializeObject<GameConfigSchema>(OldRow);
            // As the offline copy keeps it, and reads it back.
            GameConfigSchema kept = Newtonsoft.Json.JsonConvert.DeserializeObject<GameConfigSchema>(Newtonsoft.Json.JsonConvert.SerializeObject(config));

            foreach (GameConfigSchema read in new[] { config, kept })
            {
                Newtonsoft.Json.Linq.JObject data = read.GetDataAs<Newtonsoft.Json.Linq.JObject>();
                Assert.AreEqual("{\"max_health\":50,\"boss\":{\"name\":\"Ogre\"},\"drops\":[1,{\"id\":\"axe\"}],\"speed\":1.5,\"on\":true,\"none\":null}",
                    data.ToString(Newtonsoft.Json.Formatting.None));
                Assert.AreEqual("max_health:integer boss:object odd:", string.Join(" ", read.Schema.ConvertAll(f => f.FieldName + ":" + f.Type)));
                Assert.AreEqual("name", read.Schema[1].SchemaAsList()[0].FieldName);
            }
        }

        [Test]
        public void AConfigWithNoDataOrSchema_StillReads()
        {
            GameConfigSchema config = Newtonsoft.Json.JsonConvert.DeserializeObject<GameConfigSchema>("{\"id\":\"cfg\",\"schema\":null,\"data\":null}");
            Assert.IsNull(config.Schema);
            Assert.IsNull(config.Data);
        }

        [TestCase("https://", false)]
        [TestCase("http:", false)]
        [TestCase("api-flock.qwacks.com", false)]
        [TestCase("ftp://api-flock.qwacks.com", false)]
        [TestCase(" https://api-flock.qwacks.com/ ", true)]
        [TestCase("http://localhost:8001", true)]
        [TestCase("http://192.168.1.4:8001", true)]
        public void AnApiUrlThatNamesNoServer_IsRefusedBeforeAnyCall(string apiUrl, bool good)
        {
            FlockConfigAsset asset = ScriptableObject.CreateInstance<FlockConfigAsset>();
            try
            {
                asset.apiUrl = apiUrl;
                asset.apiKey = "key";
                asset.gameId = "game";
                asset.gameVersion = "1.0";
                asset.gameVersionId = "id";
                Assert.AreEqual(good, asset.IsValid(out string why), why);
                if (good)
                    return;
                StringAssert.Contains("API URL", why);
                FlockClient.Shutdown();
                FlockValidationException refused = Assert.Throws<FlockValidationException>(() => FlockClient.Create(asset.ToInitConfig()));
                StringAssert.Contains("API URL", refused.Message);
                Assert.IsNotEmpty(refused.Hint);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }
    }
}
