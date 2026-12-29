using Flock.Config;
using Flock.Editor;
using Flock.Tests.Support;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Flock.Tests
{
    // Covers FlockBuildGuard.GetBuildBlockReason — the pure decision behind failing a player build
    // on an unresolved or drifted Game Version ID.
    public class FlockBuildGuardTests
    {
        [Test]
        public void GuardDisabled_AllowsBuild()
            => Assert.IsNull(FlockBuildGuard.GetBuildBlockReason("", null, guardEnabled: false));

        [Test]
        public void UnresolvedVersion_BlocksBuild()
        {
            string reason = FlockBuildGuard.GetBuildBlockReason("", null, guardEnabled: true);
            Assert.IsNotNull(reason);
            StringAssert.Contains("not resolved", reason);
        }

        [Test]
        public void MatchingVersions_AllowBuild()
            => Assert.IsNull(FlockBuildGuard.GetBuildBlockReason("v1", "v1", guardEnabled: true));

        [Test]
        public void DriftedVersions_BlockBuild()
        {
            string reason = FlockBuildGuard.GetBuildBlockReason("v1", "v2", guardEnabled: true);
            Assert.IsNotNull(reason);
            StringAssert.Contains("drift", reason);
        }

        [Test]
        public void NoGeneratedManifest_AllowsBuild()
        {
            // Codegen hasn't run yet (generated id null) — not drift, so don't block the build.
            Assert.IsNull(FlockBuildGuard.GetBuildBlockReason("v1", null, guardEnabled: true));
        }

        private static FlockConfigAsset Asset(string version, string id)
        {
            FlockConfigAsset asset = ScriptableObject.CreateInstance<FlockConfigAsset>();
            asset.gameVersion = version;
            asset.SetResolvedGameVersion(version, id);
            return asset;
        }

        // Renamed with no connection, the ID still names the old version.
        [Test]
        public void AVersionRenamedSinceItWasResolved_BlocksTheBuildUntilItIsResolvedAgain()
        {
            FlockConfigAsset asset = Asset("1.0", "id-1");
            try
            {
                Assert.IsNull(asset.RenamedSinceResolved(), "Control: name and ID belong together");
                asset.gameVersion = "2.0";
                Assert.AreEqual("1.0", asset.RenamedSinceResolved());
                string reason = FlockBuildGuard.GetBuildBlockReason("id-1", "id-1", true, asset.RenamedSinceResolved(), asset.gameVersion);
                StringAssert.Contains("'2.0'", reason);
                StringAssert.Contains("'1.0'", reason);
                Assert.IsNull(FlockBuildGuard.GetBuildBlockReason("id-1", "id-1", false, asset.RenamedSinceResolved(), asset.gameVersion), "The setting still turns it off");

                Assert.IsTrue(FlockVersionResolver.ApplyResult(asset, FlockVersionResolver.ResolveResult.Ok("id-1"), "2.0"), "The same ID under a new name is saved too");
                Assert.IsNull(asset.RenamedSinceResolved());
                asset.gameVersion = "3.0";
                asset.gameVersionId = "id-3";
                Assert.IsNull(asset.RenamedSinceResolved(), "A build script that sets both is not contradicted");
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void ResolvingAnAssetAnOlderSdkSaved_SavesTheNameItsIdIsFor()
        {
            FlockConfigAsset asset = ScriptableObject.CreateInstance<FlockConfigAsset>();
            try
            {
                asset.gameVersion = "1.0";
                asset.gameVersionId = "id-1";
                Assert.IsTrue(FlockVersionResolver.ApplyResult(asset, FlockVersionResolver.ResolveResult.Ok("id-1"), "1.0"), "The name is new to the asset, so it is saved");
                Assert.IsFalse(FlockVersionResolver.ApplyResult(asset, FlockVersionResolver.ResolveResult.Ok("id-1"), "1.0"), "Nothing new the second time");
                asset.gameVersion = "2.0";
                Assert.AreEqual("1.0", asset.RenamedSinceResolved());
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        // An asset an older SDK saved holds no name; the first rename in this editor still gives it away.
        [Test]
        public void AnAssetFromAnOlderSdk_IsKnownToBeRenamedOnceItsNameChangesHere()
        {
            FlockConfigAsset asset = ScriptableObject.CreateInstance<FlockConfigAsset>();
            try
            {
                SerializedObject saved = new SerializedObject(asset);
                saved.FindProperty("gameVersion").stringValue = "1.0";
                saved.FindProperty("gameVersionId").stringValue = "id-1";
                saved.ApplyModifiedProperties();
                Assert.IsNull(asset.RenamedSinceResolved());

                // The asset's own warning to sync again.
                LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("gameVersion changed"));
                saved.FindProperty("gameVersion").stringValue = "2.0";
                saved.ApplyModifiedProperties();
                Assert.AreEqual("1.0", asset.RenamedSinceResolved());
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [UnityTest]
        public System.Collections.IEnumerator ANameChangedWhileItIsResolved_IsNotGivenTheOldNamesId()
        {
            FlockFakeTransport transport = new FlockFakeTransport().On("game_version/by-name", FlockFakeTransport.Ok("{\"result\":{\"id\":\"id-1\"}}"));
            FlockConfigAsset asset = Asset("1.0", "id-0");
            asset.apiUrl = "https://test.invalid";
            asset.apiKey = "key";
            using (FlockTestClient.Create(transport))
            {
                transport.GateNext("game_version/by-name");
                System.Threading.Tasks.Task<FlockVersionResolver.ResolveResult> resolving = FlockVersionResolver.ResolveAndBakeAsync(asset);
                asset.gameVersion = "2.0";
                transport.ReleaseGate();
                float until = Time.realtimeSinceStartup + 5f;
                while (!resolving.IsCompleted && Time.realtimeSinceStartup < until)
                    yield return null;

                Assert.IsFalse(resolving.Result.Success);
                StringAssert.Contains("2.0", resolving.Result.Error);
                Assert.AreEqual("id-0", asset.gameVersionId);
                Assert.AreEqual("1.0", asset.RenamedSinceResolved(), "Still known to be the old name's");
            }
            Object.DestroyImmediate(asset);
        }

        [Test]
        public void ANameAndIdSetTogether_AreNotTakenForARename()
        {
            FlockConfigAsset asset = ScriptableObject.CreateInstance<FlockConfigAsset>();
            try
            {
                SerializedObject saved = new SerializedObject(asset);
                saved.FindProperty("gameVersion").stringValue = "1.0";
                saved.FindProperty("gameVersionId").stringValue = "id-1";
                saved.ApplyModifiedProperties();

                LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("gameVersion changed"));
                saved.FindProperty("gameVersion").stringValue = "2.0";
                saved.FindProperty("gameVersionId").stringValue = "id-2";
                saved.ApplyModifiedProperties();
                Assert.IsNull(asset.RenamedSinceResolved());
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }
    }
}
