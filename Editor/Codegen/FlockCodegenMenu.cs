using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Flock.Config;

namespace Flock.Editor.Codegen
{
    internal static class FlockCodegenMenu
    {
        private const string DefaultGeneratedPath = "Assets/Flock/Generated";
        private const string TemplatesSubdir = "Player";
        private const string ConfigsSubdir = "Configs";
        private const string CommandsSubdir = "Commands";
        private const string ShopsSubdir = "Shops";
        private const string AchievementsSubdir = "Achievements";

        internal static async void SyncSchemas()
        {
#if FLOCK_NO_SCHEMA
            // Schema provider is excluded from this SDK build, so codegen has nothing to drive.
            // Defines flow in via Editor/csc.rsp written by the Package Builder when SCHEMA is
            // deselected. Await a completed task to keep the async signature warning-free.
            Debug.Log("[Flock Codegen] Schema provider is excluded from this SDK build — codegen does nothing.");
            await System.Threading.Tasks.Task.CompletedTask;
#else
            if (!TryLoadConfig(out FlockConfigAsset config, out string error))
            {
                Debug.LogError($"[Flock Codegen] {error}");
                return;
            }

            if (!TryResolveGeneratedPath(config.generatedCodePath, out string generatedRoot, out string pathError))
            {
                Debug.LogError($"[Flock Codegen] {pathError}");
                return;
            }

            Debug.Log(
                "[Flock Codegen] Sync starting\n" +
                $"  ApiUrl:      {config.apiUrl}\n" +
                $"  Game Name:   {config.gameId}\n" +
                $"  GameVersion: {config.gameVersion}\n" +
                $"  Output:      {generatedRoot}");

            try
            {
                CodegenResult result = await RunCodegenAsync(config, generatedRoot, "Assets");
                Debug.Log(
                    "[Flock Codegen] Sync complete\n" +
                    $"  GameVersionId:    {result.Snapshot.GameVersionId}\n" +
                    $"  Templates:        {result.TemplateCount}\n" +
                    $"  Player accessors: {result.PlayerAccessorCount}\n" +
                    $"  Command methods:  {result.CommandMethodCount}\n" +
                    $"  Configs:          {result.ConfigCount}\n" +
                    $"  Config accessors: {result.ConfigAccessorCount}\n" +
                    $"  Achievements:     {result.AchievementCount}\n" +
                    $"  Output:           {generatedRoot}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Flock Codegen] Sync failed: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            }
#endif
        }

        // Shared fetch + emit core used by the editor button and the CI entry points.
        // SchemaFetcher throws on fetch failure, so a failed sync never reaches the emitters.
        // What an earlier sync wrote elsewhere under searchedFolder goes.
        internal static async Task<CodegenResult> RunCodegenAsync(FlockConfigAsset config, string generatedRoot, string searchedFolder)
        {
            FlockSchemaSnapshot snapshot = await SchemaFetcher.FetchAsync(config);

            Debug.Log(
                "[Flock Codegen] Snapshot fetched\n" +
                $"  PlayerTemplates: {snapshot.PlayerTemplates.Count}\n" +
                $"  GameConfigs:     {snapshot.GameConfigs.Count}\n" +
                $"  Shops:           {snapshot.Shops.Count}");

            string fresh = Path.Combine("Temp", "FlockCodegen");
            CodegenResult result = Emit(snapshot, fresh);
            // Found first: the new folder may hold an earlier one, whose manifest goes with the publish.
            List<string> earlierOutputs = GeneratedFiles.EarlierOutputs(searchedFolder, generatedRoot);
            GeneratedFiles.Publish(fresh, generatedRoot);
            RemoveEarlierOutputs(earlierOutputs, generatedRoot);

            // Skip the import in batch mode: the files are already on disk for CI to commit, and a
            // script-recompile domain reload here could preempt the editor exit and hang the run.
            if (!Application.isBatchMode)
            {
                AssetDatabase.Refresh();
                // Catalog runs post-refresh so its folder is imported; it's an editor-only browse aid, so CI skips it.
                CatalogEmitter.Emit(snapshot, config.gameVersion, generatedRoot);
            }
            return result;
        }

        // The Generated Code Path was changed since the last sync: the old folder's types would clash with the new ones.
        internal static void RemoveEarlierOutputs(List<string> earlierOutputs, string generatedRoot)
        {
            foreach (string earlier in earlierOutputs)
            {
                // One folder can hold the other, and only the earlier sync's files go.
                int removed = CleanGeneratedFolder(earlier, generatedRoot);
                Debug.Log($"[Flock Codegen] Removed {removed} generated file(s) from {earlier}, where an earlier sync wrote them.");
            }
        }

        /// <summary>Writes everything a sync makes into <paramref name="generatedRoot"/>, emptied first: a folder of codegen's own, never the project's.</summary>
        internal static CodegenResult Emit(FlockSchemaSnapshot snapshot, string generatedRoot)
        {
            if (Directory.Exists(generatedRoot))
                Directory.Delete(generatedRoot, true);
            Directory.CreateDirectory(generatedRoot);

            PlayerTemplateEmitter.EmitResult templateResult = PlayerTemplateEmitter.Emit(
                snapshot.PlayerTemplates, Path.Combine(generatedRoot, TemplatesSubdir));
            int playerAccessors = 0;
            int commandAccessors = 0;
            int configAccessors = 0;
            // A provider left out of this package has no type for its generated code to call.
#if !FLOCK_NO_PLAYER
            playerAccessors = PlayerAccessorEmitter.Emit(
                snapshot.PlayerTemplates, templateResult.ClassNamesById, Path.Combine(generatedRoot, TemplatesSubdir));
#endif
#if !FLOCK_NO_COMMANDS
            commandAccessors = CommandAccessorEmitter.Emit(
                snapshot.PlayerTemplates, templateResult.ClassNamesById, Path.Combine(generatedRoot, CommandsSubdir));
#endif
            // Achievements first: the FlockAchievementId enum it generates is referenced by the
            // achievement-tagged game config's typed name field, so it must exist before configs emit.
            int achievements = AchievementEmitter.Emit(
                snapshot.PlayerTemplates, Path.Combine(generatedRoot, AchievementsSubdir));
            GameConfigEmitter.EmitResult configResult = GameConfigEmitter.Emit(
                snapshot.GameConfigs, Path.Combine(generatedRoot, ConfigsSubdir), achievements > 0);
#if !FLOCK_NO_CONFIG
            configAccessors = ConfigAccessorEmitter.Emit(
                snapshot.GameConfigs, configResult.ClassNamesById, Path.Combine(generatedRoot, ConfigsSubdir));
#endif
#if !FLOCK_NO_SHOP
            ShopEmitter.Emit(
                snapshot.Shops, snapshot.PlayerTemplates, Path.Combine(generatedRoot, ShopsSubdir));
#endif
            ManifestEmitter.Emit(snapshot, generatedRoot, achievements);
            return new CodegenResult(snapshot, templateResult.Count, playerAccessors, commandAccessors, configResult.Count, configAccessors, achievements);
        }

        internal readonly struct CodegenResult
        {
            public readonly FlockSchemaSnapshot Snapshot;
            public readonly int TemplateCount;
            public readonly int PlayerAccessorCount;
            public readonly int CommandMethodCount;
            public readonly int ConfigCount;
            public readonly int ConfigAccessorCount;
            public readonly int AchievementCount;

            public CodegenResult(FlockSchemaSnapshot snapshot, int templateCount, int playerAccessorCount,
                int commandMethodCount, int configCount, int configAccessorCount, int achievementCount)
            {
                Snapshot = snapshot;
                TemplateCount = templateCount;
                PlayerAccessorCount = playerAccessorCount;
                CommandMethodCount = commandMethodCount;
                ConfigCount = configCount;
                ConfigAccessorCount = configAccessorCount;
                AchievementCount = achievementCount;
            }
        }

        internal static void CleanGenerated()
        {
            // Clean falls back to the default path so it still works
            // in fresh projects with no config asset.
            string configuredPath = TryLoadConfig(out FlockConfigAsset config, out _) ? config.generatedCodePath : null;
            if (!TryResolveGeneratedPath(configuredPath, out string generatedFolder, out string pathError))
            {
                Debug.LogError($"[Flock Codegen] Clean aborted: {pathError}");
                return;
            }

            bool confirmed = EditorUtility.DisplayDialog(
                "Flock — Clean Generated",
                $"This deletes the files Flock codegen wrote under:\n\n{generatedFolder}\n\nFiles of your own there are kept. Continue?",
                "Delete", "Cancel");
            if (!confirmed) return;

            if (!Directory.Exists(generatedFolder))
            {
                Debug.Log($"[Flock Codegen] No generated folder at {generatedFolder} — nothing to delete.");
                return;
            }

            try
            {
                int removed = CleanGeneratedFolder(generatedFolder);
                Debug.Log($"[Flock Codegen] Clean complete ({removed} generated file(s) removed).");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Flock Codegen] Clean stopped, some generated files may remain: {ex.Message}");
            }
            AssetDatabase.Refresh();
        }

        /// <summary>Deletes what codegen wrote under the folder, and the folders that leaves empty; a game's own files there stay. Returns how many generated files went.</summary>
        internal static int CleanGeneratedFolder(string generatedFolder, string exceptUnder = null)
        {
            int removed = CatalogEmitter.DeleteCatalog(generatedFolder) + GeneratedFiles.DeleteUnder(generatedFolder, exceptUnder);
            if (removed > 0)
                GeneratedFiles.DeleteFolderIfEmpty(generatedFolder);
            return removed;
        }

        internal static bool TryResolveGeneratedPath(string configured, out string resolved, out string error)
        {
            resolved = null;
            string raw = string.IsNullOrWhiteSpace(configured) ? DefaultGeneratedPath : configured.Trim();
            string normalized = string.Join("/", raw.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries));

            if (!normalized.Equals("Assets", StringComparison.OrdinalIgnoreCase) &&
                !normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Generated Code Path must start with 'Assets/'. Got: '{raw}'.";
                return false;
            }
            // A sync wipes this folder, so a path that climbs back out of Assets would wipe something else.
            if (Array.Exists(normalized.Split('/'), part => part == ".." || part == "."))
            {
                error = $"Generated Code Path may not contain '.' or '..'. Got: '{raw}'.";
                return false;
            }

            resolved = normalized;
            error = null;
            return true;
        }

        internal static bool TryLoadConfig(out FlockConfigAsset config, out string error)
        {
            config = null;
            string[] guids = AssetDatabase.FindAssets("t:FlockConfigAsset");
            if (guids == null || guids.Length == 0)
            {
                error = "No FlockConfigAsset found. Open Flock > Settings and save a configuration first.";
                return false;
            }

            if (guids.Length > 1)
                Debug.LogWarning($"[Flock Codegen] Found {guids.Length} FlockConfigAsset instances; using the first.");

            string path = AssetDatabase.GUIDToAssetPath(guids[0]);
            config = AssetDatabase.LoadAssetAtPath<FlockConfigAsset>(path);
            if (config == null)
            {
                error = $"Failed to load FlockConfigAsset at {path}.";
                return false;
            }

            return config.IsValid(out error);
        }
    }
}
