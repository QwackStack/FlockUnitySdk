using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Flock.Config;
using UnityEditor;
using UnityEngine;

namespace Flock.Editor.Codegen
{
    /// <summary>
    /// Headless entry points for CI. Invoke via Unity's command line, e.g.
    /// <c>Unity -batchmode -projectPath . -executeMethod Flock.Editor.Codegen.FlockCodegenCli.Verify -logFile -</c>.
    /// Do NOT pass <c>-quit</c>: each method runs async then exits the editor itself with a status code.
    /// </summary>
    public static class FlockCodegenCli
    {
        private const int ExitOk = 0;       // success / no drift
        private const int ExitError = 1;    // could not run (bad config, fetch failure, crash)
        private const int ExitDrift = 2;    // committed generated code is stale vs the backend schema

        /// <summary>CI: regenerate typed accessors from the backend schema, then exit.</summary>
        public static void Sync() => RunThenExit(SyncAsync());

        /// <summary>CI: exit non-zero when the committed generated code is stale vs the backend schema. Changes nothing in the project.</summary>
        public static void Verify() => RunThenExit(VerifyAsync());

        private static async Task<int> SyncAsync()
        {
            if (!FlockCodegenMenu.TryLoadConfig(out FlockConfigAsset config, out string error))
            {
                Debug.LogError($"[Flock Codegen] {error}");
                return ExitError;
            }
            if (!FlockCodegenMenu.TryResolveGeneratedPath(config.generatedCodePath, out string generatedRoot, out string pathError))
            {
                Debug.LogError($"[Flock Codegen] {pathError}");
                return ExitError;
            }

            try
            {
                await FlockCodegenMenu.RunCodegenAsync(config, generatedRoot, "Assets");
                Debug.Log("[Flock Codegen] CI sync complete.");
                return ExitOk;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Flock Codegen] CI sync failed: {ex.GetType().Name}: {ex.Message}");
                return ExitError;
            }
        }

        private static async Task<int> VerifyAsync()
        {
            if (!FlockCodegenMenu.TryLoadConfig(out FlockConfigAsset config, out string error))
            {
                Debug.LogError($"[Flock Codegen] {error}");
                return ExitError;
            }

            if (!FlockCodegenMenu.TryResolveGeneratedPath(config.generatedCodePath, out string generatedRoot, out string pathError))
            {
                Debug.LogError($"[Flock Codegen] {pathError}");
                return ExitError;
            }

            FlockSchemaSnapshot snapshot;
            try
            {
                snapshot = await SchemaFetcher.FetchAsync(config);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Flock Codegen] Verify could not fetch the backend schema: {ex.GetType().Name}: {ex.Message}");
                return ExitError;
            }

            string generatedId = FlockCodeGenValidator.GetGeneratedGameVersionId();
            if (string.IsNullOrEmpty(generatedId))
            {
                Debug.LogError("[Flock Codegen] Drift: no generated SchemasManifest is compiled in. Run Sync and commit the generated code.");
                return ExitDrift;
            }
            if (!string.Equals(generatedId, snapshot.GameVersionId, StringComparison.Ordinal))
            {
                Debug.LogError(
                    $"[Flock Codegen] Drift: committed schemas are for game_version_id='{generatedId}' but the backend now " +
                    $"reports '{snapshot.GameVersionId}'. Re-run Sync and commit the regenerated code.");
                return ExitDrift;
            }

            // The files themselves, so an edit by hand and an SDK that now writes other code count as drift too.
            string fresh = Path.Combine("Temp", "FlockCodegen");
            FlockCodegenMenu.Emit(snapshot, fresh);
            List<string> differing = GeneratedFiles.DifferingFiles(fresh, generatedRoot);
            if (differing.Count > 0)
            {
                Debug.LogError(
                    $"[Flock Codegen] Drift: {differing.Count} generated file(s) under {generatedRoot} are not what a sync writes now: " +
                    $"{string.Join(", ", differing)}. The dashboard's content or the SDK changed, or a file was edited. Re-run Sync and commit.");
                return ExitDrift;
            }

            Debug.Log($"[Flock Codegen] Verify OK — generated schemas match backend game_version_id='{snapshot.GameVersionId}' (every generated file matches).");
            return ExitOk;
        }

        // Drives the async work to completion, then exits the editor with the status code in batch mode.
        // Async (not a blocking .Result) so the continuation can run on Unity's main-thread context
        // without deadlocking; the finally guarantees CI never hangs waiting on a forgotten exit.
        private static async void RunThenExit(Task<int> work)
        {
            int code = ExitError;
            try
            {
                code = await work;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Flock Codegen] CLI crashed: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                code = ExitError;
            }
            finally
            {
                if (Application.isBatchMode)
                    EditorApplication.Exit(code);
                else
                    Debug.Log($"[Flock Codegen] CLI finished with exit code {code} (interactive editor left open).");
            }
        }
    }
}
