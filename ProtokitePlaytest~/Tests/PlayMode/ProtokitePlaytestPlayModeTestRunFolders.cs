using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Flock;
using Flock.Tests.Support;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using Protokite.Playtest;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

/// <summary>
/// Outside any namespace, so it runs once around every test in this assembly: each test SDK keeps its analytics files in a folder of
/// the run's own, and so do the feedback forms waiting to be sent, which any test starting a Flock client would otherwise send, and
/// delete, from the project's own folder.
/// </summary>
[SetUpFixture, NoPlaytestPanelLeftBehind, PlaytestSettingsPutBack]
public class ProtokitePlaytestPlayModeTestRunFolders
{
    private string _feedbackForms;

#if PROTOKITE_TEST_FRAMEWORK_1_5_OR_LATER // UnityOneTimeSetUp came in Unity Test Framework 1.5.0; CI's older leg has no saved sign-in to wait for
    // The project's own client, started as Play Mode starts, refreshes its saved sign-in; with the server down its error would land in the first test's setup.
    [UnityOneTimeSetUp]
    public IEnumerator LetTheProjectsClientEndItsRestore()
    {
        LogAssert.ignoreFailingMessages = true;
        // Past the refresh's 30 s request timeout; with the server down the whole restore took 30 s (measured).
        DateTime until = DateTime.UtcNow.AddSeconds(35);
        while (FlockClient.IsInitialized && FlockClient.IsRestoringSession && DateTime.UtcNow < until)
            yield return null;
        LogAssert.ignoreFailingMessages = false;
    }
#endif

    [OneTimeSetUp]
    public void UseTestFolders()
    {
        FlockTestSavedFiles.Use();
        _feedbackForms = Path.Combine(Path.GetTempPath(), "protokite_run_forms_" + Guid.NewGuid().ToString("N"));
        ProtokitePlaytest.FeedbackFormsFolderForTesting = _feedbackForms;
    }

    [OneTimeTearDown]
    public void ReleaseTestFolders()
    {
        ProtokitePlaytest.FeedbackFormsFolderForTesting = null;
        FlockTestSavedFiles.Release();
        try
        {
            if (Directory.Exists(_feedbackForms))
                Directory.Delete(_feedbackForms, true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>After every test in this assembly, once its teardown's objects have gone: a playtest panel still there fails the test, and is taken away so the next one starts clean.</summary>
public sealed class NoPlaytestPanelLeftBehindAttribute : NUnitAttribute, IOuterUnityTestAction
{
    public IEnumerator BeforeTest(ITest test)
    {
        yield break;
    }

    public IEnumerator AfterTest(ITest test)
    {
        // Object.Destroy takes effect at the frame's end.
        yield return null;
        List<string> left = new List<string>();
        foreach (UIDocument document in Resources.FindObjectsOfTypeAll<UIDocument>())
        {
            if (document == null || !document.gameObject.scene.IsValid() || !document.gameObject.name.StartsWith("Protokite Playtest", StringComparison.Ordinal))
                continue;
            left.Add(document.gameObject.name);
            Object.Destroy(document.gameObject);
        }
        Assert.IsEmpty(left, "Playtest panels left on screen after the test: " + string.Join(", ", left));
    }
}

/// <summary>After every test in this assembly: the project's playtest settings are as they were before it; a test that left them changed fails, and they are put back for the next one.</summary>
// Unity skips a fixture's [TearDown] when its [UnitySetUp] fails, so the settings a setup changed stayed changed for every later test.
public sealed class PlaytestSettingsPutBackAttribute : NUnitAttribute, IOuterUnityTestAction
{
    private string _before;

    public IEnumerator BeforeTest(ITest test)
    {
        ProtokitePlaytestSettings settings = ProtokitePlaytestSettings.Load();
        _before = settings != null ? JsonUtility.ToJson(settings) : null;
        yield break;
    }

    public IEnumerator AfterTest(ITest test)
    {
        ProtokitePlaytestSettings settings = ProtokitePlaytestSettings.Load();
        if (settings == null || _before == null || JsonUtility.ToJson(settings) == _before)
            yield break;
        JsonUtility.FromJsonOverwrite(_before, settings);
        Assert.Fail("The test left the project's playtest settings changed (a teardown that did not run or did not put them back); they are put back for the next test.");
    }
}

/// <summary>A screenshot of the playtest's panels for a person to look at, on a screen cleared to black.</summary>
// With no camera the test scene's screen is never cleared, so it showed whatever earlier tests drew there, or nothing at all.
public static class ProtokitePlaytestPanelScreenshot
{
    public static IEnumerator Take(string folder, string fileName)
    {
        if (string.IsNullOrEmpty(folder))
            yield break;
        Directory.CreateDirectory(folder);
        GameObject cameraObject = new GameObject("Screenshot camera");
        Camera camera = cameraObject.AddComponent<Camera>();
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.black;
        camera.cullingMask = 0;
        yield return null;
        yield return new WaitForEndOfFrame();
        ScreenCapture.CaptureScreenshot(Path.Combine(folder, fileName));
        for (int frame = 0; frame < 5; frame++)
            yield return null;
        Object.Destroy(cameraObject);
    }
}
