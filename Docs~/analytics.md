# Analytics

[← Back to README](../README.md)

A game reports two different things, and they land on two different dashboards:

| | Gameplay analytics | Diagnostics |
|---|---|---|
| Answers | What players did | What went wrong |
| Read on | Dashboards → Game Metrics | Diagnostics → Events and Errors |
| Calls | `TrackEvent`, `RecordScreenView`, sessions, `RecordTransactionAsync` | `LogDiagnosticEvent`, `LogDiagnosticError`, `LogDiagnosticException` |
| Custom data | Properties keep their JSON type, so a number can be charted | Extra data and error data, stored with the entry |
| Nobody signed in | Held, and credited to whoever signs in next | Sent as usual |

`TrackEvent` and the `LogDiagnostic...` calls never throw and never wait on the network: each writes one small file to a queue
on disk, on the calling thread, and returns; entries are sent on the flush triggers (every **Analytics Event Buffer Flush
Interval** seconds, default 10, and on pause, session end and sign-in). `StartSessionAsync`
and `RecordTransactionAsync` send at once and need a signed-in player: before sign-in the session runs locally (an error is
logged) and a transaction fails.

Every analytics setting is in **Flock > Settings**, **Advanced Settings** tab, **Analytics** card: **Analytics Enabled**, and
under the **Analytics Settings** foldout the session, **Exceptions** and **Caching** settings. A game that starts the SDK
itself sets the same values on `FlockInitConfig.AnalyticsConfig` (a `FlockAnalyticsConfig`).

![The Advanced Settings tab of Flock > Settings, with the Analytics Settings foldout open](images/flock-settings-advanced.png)
*Flock > Settings, Advanced Settings tab: the Analytics card with Analytics Enabled ticked and the Analytics Settings foldout open, showing its Exceptions and Caching groups.*

## Gameplay events

```csharp
using System.Collections.Generic;
using Flock;

public static class BossEvents
{
    // False when the event was refused (a warning in the console says why).
    public static bool BossDefeated(string boss, double seconds, int hitsTaken)
    {
        Dictionary<string, object> properties = new Dictionary<string, object>
        {
            { "boss", boss }, { "seconds", seconds }, { "hits_taken", hitsTaken }
        };
        return FlockClient.Instance.Analytics.TrackEvent("boss_defeated", properties, eventCategory: "gameplay");
    }
}
```

For the tracking plan's common events, use the typed calls below rather than typing their names.

- Safe offline and from any thread. Each call writes one file, so record what happened (a level completed), not every
  frame. Properties keep their keys and JSON types, 64-bit numbers included.
- Recorded while nobody is signed in, an event is held and credited to whoever signs in next; the server refuses an event
  without a player it knows.
- Refused with `false` and a warning: an empty name, a name over `FlockAnalyticsProvider.MaxEventNameLength` (200)
  characters or a category over `MaxEventCategoryLength` (100) (the server cannot store either, and would fail every event
  sent with it), `session_started` (the server records it itself when a session starts), the SDK's own event names
  (`session_end`, `app_open`, `first_launch`, `app_update`, `store_purchase`, `screen_view`; see [Default events](#default-events-and-parameters)), or properties that cannot be
  written as JSON. Without consent it is refused quietly.
- With **Analytics Cache Failed Events** off (`CacheFailedEvents` in code) there is no queue: the event is sent once, straight away, while a player is signed in, and
  dropped otherwise.

## Tracking plan events

Typed calls for the events the dashboard's tracking plan suggests most often, with its event names, categories and property
names, so the plan ticks them off and its suggested dashboards chart them:

```csharp
using Flock;

public static class PlanEvents
{
    public static void LevelWon(int level, int score, int seconds, int stars)
    {
        FlockClient.Instance.Analytics.TrackLevelComplete(level: level, score: score, durationSeconds: seconds, stars: stars);
    }

    public static void MatchOver(string mode, bool won, int kills)
    {
        FlockClient.Instance.Analytics.TrackMatchComplete(mode: mode,
            result: won ? FlockMatchResult.Win : FlockMatchResult.Loss, kills: kills);
    }
}
```

| Call | Event | Category | Properties |
|---|---|---|---|
| `TrackLevelStart` | `level_start` | `gameplay` | `level`, `difficulty` |
| `TrackLevelComplete` | `level_complete` | `gameplay` | `level`, `score`, `duration_seconds`, `stars` |
| `TrackLevelFail` | `level_fail` | `gameplay` | `level`, `reason`, `duration_seconds` |
| `TrackCheckpoint` | `checkpoint_start` | `gameplay` | `level`, `checkpoint` |
| `TrackTutorialStep` | `tutorial_step` | `ui` | `step`, `step_name` |
| `TrackSettingsChange` | `settings_change` | `ui` | `setting`, `value` |
| `TrackMatchStart` | `match_start` | `gameplay` | `mode`, `map`, `team_size` |
| `TrackMatchComplete` | `match_complete` | `gameplay` | `mode`, `result`, `score`, `duration_seconds`, `kills` |

- Every argument is optional; one you leave out is not sent. Pass more properties in `extraProperties`; a named argument
  wins over the same key there, and your dictionary is not changed.
- `result` takes `FlockMatchResult.Win`, `Loss` or `Draw`, or a word of your own.
- Each is a `TrackEvent` underneath: the same consent, queue, refusals and `false` return. They are your game's events, so
  **Analytics Send Default Events** does not turn them off.
- Any other event in your plan (`zone_enter`, `hand_complete`, `scenario_start`, …) goes through `TrackEvent` with the
  plan's name and properties.

## Diagnostics

```csharp
using System;
using Flock;
using UnityEngine;

public static class Diagnostics
{
    public static void LoadSave(string json)
    {
        try
        {
            JsonUtility.FromJson<SaveData>(json);
        }
        catch (Exception exception)
        {
            // An exception you caught yourself: report it, since the SDK hears only the ones nobody caught.
            FlockClient.Instance.Analytics.LogDiagnosticException(exception);
        }
    }

    public static void ReportDesync()
    {
        FlockClient.Instance.Analytics.LogDiagnosticError("inventory desync", errorCode: "INV_001");
    }

    public static void ReportCheckpoint()
    {
        FlockClient.Instance.Analytics.LogDiagnosticEvent("checkpoint reached");
    }

    [Serializable]
    public class SaveData
    {
        public int level;
    }
}
```

The game's exceptions are captured for you (below). `LogEvent`, `LogError` and `LogException`, the former names, still work
and forward to these; they are marked obsolete, so the compiler names the replacement.

## Exceptions

From the moment the SDK is created, before anyone signs in too, it reports the game's exceptions under Diagnostics →
Errors, with nothing to call:

- an exception thrown on the main thread (`Update`, coroutines, event handlers) or passed to `Debug.LogException` on any
  thread;
- an exception no thread caught, and one thrown from an `async void` method;
- a faulted task nobody awaited, reported when the garbage collector finalizes it, so it can arrive late.

`Debug.LogError` lines are not exceptions and are not reported; call `LogDiagnosticError` for an error you want on the
dashboard. The SDK's own exceptions are not the game's and are not reported either. Each entry's extra data names where it
came from in `exception_source`: `log`, `unobserved_task` or `unhandled`.

**Repeats are counted, not sent one by one.** The first occurrence of a fault is sent at once. Its repeats within
**Analytics Exception Repeat Window** (60 s by default) are counted, and when the window closes one more entry is sent with
`repeat_count` (how many more times it happened) and `repeat_window_seconds`. An exception thrown every frame therefore
costs about two entries a minute, not one per frame. A window of 0 (or less, set from code) sends every occurrence. Two occurrences are the same
fault when their message matches, numbers and `0x` addresses in it aside, and so do the first two stack frames below
Unity's own logging. Summaries still open when the game quits are queued then, and sent like any other entry.

**A launch reports at most 100 different faults.** Past that, a new fault is only counted, and an
`exception_reports_held_back` entry (Diagnostics → Events) says how many reports were held back, at most once a minute. Faults
already reported keep sending their summaries. A burst of more than 256 exceptions between two frames is counted the same
way.

| Setting (Flock > Settings, Advanced Settings tab, Analytics card, Exceptions) | Code (`FlockAnalyticsConfig`) | Default |
|---|---|---|
| Analytics Capture Exceptions | `FlockAnalyticsConfig.CaptureExceptions` | on |
| Analytics Exception Repeat Window | `FlockAnalyticsConfig.ExceptionRepeatWindowSeconds` | 60 s |

- With capture off, `LogDiagnosticException` still records; nothing is captured on its own.
- Consent-gated like all diagnostics: an exception seen without consent is dropped, and its fault is reported in full
  the first time it happens with consent.
- With Unity's logging switched off (`Debug.unityLogger.logEnabled = false`), Unity hands over no exceptions, so only an
  exception no thread caught and a faulted task nobody awaited are reported.
- A player built with **Stack Trace** set to None for exceptions hands the SDK no stack, so it sends the frames that
  logged the exception instead, from the game's call to `Debug.LogException`. An exception Unity caught itself (thrown
  from `Update`, say) then has no frame of the game's, and the same-fault rule goes by its message alone.
- A captured exception's message is cut to 4,096 characters and its stack to 8,192, and the entry notes the full length at
  the cut (`[cut from 70000 characters]`). What you report yourself through `LogDiagnosticException` is not cut.
- An exception whose own `Message` getter throws (an override that reads a null field, say) is reported under its type
  name, with `(its message could not be read: ...)` in place of its message; one whose `StackTrace` getter throws is sent
  with no stack.

## Sessions, transactions and screen views

```csharp
using System.Threading.Tasks;
using Flock;
using Flock.Analytics;
using Flock.Models;
using UnityEngine;

public static class SessionsAndTransactions
{
    // Sessions start at sign-in when Analytics Auto Start Session is on (the default). Otherwise:
    public static async Task PlayOneSessionAsync()
    {
        await FlockClient.Instance.Analytics.StartSessionAsync();
        await FlockClient.Instance.Analytics.EndSessionAsync();
    }

    // Optional: send everything queued now (waits for a send already under way, then sends what is left).
    // The result counts what this call sent and what the server refused for good (those entries are dropped);
    // entries a passing failure left queued are in neither count.
    public static async Task SendQueuedNowAsync()
    {
        FlockFlushResult flushed = await FlockClient.Instance.Analytics.FlushAsync();
        if (!flushed.NothingLost)
            Debug.LogWarning($"{flushed.Refused} analytics entries were refused: {flushed.FirstRefusal}");
    }

    // What the exception capture hears right now (nothing with analytics or capture off): a tool that
    // provokes an exception to see it reported reads this first.
    public static bool CaptureHearsEverything()
    {
        FlockExceptionCaptureCoverage capture = FlockClient.Instance.Analytics.GetExceptionCaptureCoverage();
        return capture.IsComplete;
    }

    // Sent at once; needs a signed-in player. TransactionType and Status default to "purchase" and "completed".
    public static Task RecordPurchaseAsync()
    {
        return FlockClient.Instance.Analytics.RecordTransactionAsync(new AnalyticsTransactionRequest
        {
            Amount = 4.99, CurrencyCode = "USD", TransactionType = "purchase", Status = "completed"
        });
    }

    // Recorded as a screen_view event (Send Default Events) and counted into the session's ScreensViewed.
    public static void ShowMainMenu()
    {
        FlockClient.Instance.Analytics.RecordScreenView("MainMenu");
    }
}
```

**Session ids.** `FlockClient.Instance.CurrentSessionId` has an id from the moment a session starts: the server's once the
server has the session, the SDK's own local id until then (the one `FlockEvents.OnSessionStarted` hands over).
`FlockClient.Instance.ServerSessionId` is only ever the server's: null until the session's start has reached the server
(offline, for one), and null again once the session has ended. Read `ServerSessionId` when another service must name the
session, and read it again later while it is null; there is no event for its arrival.

## Default events and parameters

With no code, every game gets the SDK's own events, so a custom dashboard has data from the first launch. They are queued and
sent like your own `TrackEvent` events and need consent. Turn off **Analytics Send Default Events** (Flock > Settings,
**Advanced Settings** tab, **Analytics Settings** foldout; `FlockAnalyticsConfig.SendDefaultEvents` in code) to record none of
them. What the server handles (achievements unlocked, sign-ups and sign-ins, matchmaking, paid purchases) Flock records on the
server, not here.

| Event | Category | When | Properties |
|---|---|---|---|
| `app_open` | `app` | Each time the SDK starts, or when consent is given later in that launch (credited to the next player who signs in) | the parameters below |
| `first_launch` | `app` | The first start of this game on this device. A game that already ran here with Flock, on a version without this event or before consent was asked, records none | the parameters below |
| `app_update` | `app` | A start on another app version than the one this game last started with on this device | `previous_app_version` |
| `screen_view` | `screen` | Each `RecordScreenView` call that names a screen | `screen_name` |
| `session_end` | `session` | A session ends | below |
| `store_purchase` | `store` | The store's own dialog cancels, fails or defers a purchase (`Shop.PurchaseAsync` through `FlockStore`); a paid one is recorded by the server | `outcome` (`cancelled`, `failed`, `deferred`), `store`, `item_id`, `product_id` |

`TrackEvent` refuses these names, so a game's own event of the same name does not count twice; give it another name.

**Parameters on every event.** Every analytics event, your own included, carries `flock_platform`, `flock_os`,
`flock_device_model`, `flock_app_version`, `flock_sdk_version` and `flock_language`, and `flock_session_number` while a session runs. A property
your event already sets under one of these names keeps your value. They stay when Send Default Events is off. A
`session_end` for a session a crashed launch left open carries the versions that launch ran, not the updated ones.

- `flock_platform` is `windows`, `macos`, `linux`, `android`, `ios` or `web`; any other platform is Unity's name in lower case.
- `flock_language` is the device's language as a language tag, such as `en-US`, or the language alone (`en`) when its region is not known. It is left out when the device names no language.

**The `session_end` event.** It is credited to the player whose session it was. Its properties:

| Property | Value |
|---|---|
| `reason` | `quit`, `timeout` (in the background for **Analytics Session Timeout** seconds or more), `sign_out` (signed out, or the sign-in could not be renewed), `player_changed` (another player signed in), `restarted` (a new session replaced it), `ended_by_the_game` (`EndSessionAsync`), or `unexpected_exit` (the game closed without ending it, a crash or the system closing the app; recorded at the next launch) |
| `duration_seconds` | The session's length without its time in the background, in whole seconds, rounded |
| `screens_viewed` | How many `RecordScreenView` calls named a screen (one with no name is not counted) |
| `is_bounce` | Shorter than **Analytics Bounce Threshold** seconds |
| `session_number`, `is_first_session` | The session's number on this device, and whether it is the first |
| `pause_count` | How many times the game went to the background |
| `average_fps`, `min_fps` | The frame rate, when **Analytics Track Fps** sampled any |

The session itself reaches the server's session reports as before, with the same length, screens and bounce. An
`unexpected_exit` session's length is what its last saved record held, saved every **Analytics Heartbeat Interval** seconds.

## Consent

By default, analytics behaves as it always has — collection runs once a player is authenticated. Turn on **Analytics Require Explicit Consent** (Flock > Settings, **Advanced Settings** tab, **Analytics Settings** foldout; `FlockAnalyticsConfig.RequireExplicitConsent` in code) for a real opt-in gate: no session, no event tracking, no device/FPS/screen-view capture until the game calls `SetConsent(true)`.

```csharp
using Flock;

public static class ConsentScreen
{
    // Granting starts the session again when a player is signed in.
    public static void Accept()
    {
        FlockClient.Instance.Analytics.SetConsent(true);
    }

    // Revoking discards the running session (its end is never sent) and stops all sending, a request waiting to be sent again included.
    // Entries already queued on the device stay there, unsent, until consent comes back or they are erased.
    public static void Decline()
    {
        FlockClient.Instance.Analytics.SetConsent(false);
    }

    // Also deletes everything queued on the device and not yet sent.
    public static void DeclineAndErase()
    {
        FlockClient.Instance.Analytics.SetConsent(false);
        FlockClient.Instance.Analytics.EraseLocalAnalyticsData();
    }

    public static bool HasConsent => FlockClient.Instance.Analytics.HasConsent;
}
```

`FlockEvents.OnConsentChanged` is raised when the stored answer changes; see [SDK Events](events.md).

- Revoking discards the running session, so `OnSessionEnded` does not fire for it.
- The decision persists across launches — no need to call `SetConsent` again unless it changes.
- `TrackEvent` and the `LogDiagnostic...` calls are gated the same as sessions — they carry player-identifiable data too.
- `RecordTransactionAsync` is the one exception — **not** gated by consent, as a purchase record is not tracking.
- The records `Shop.PurchaseAsync` makes by itself (started, purchased, failed) do need consent: without it none is sent, then or later, and one still waiting to be sent again stops. The purchase itself is unaffected.
- `EraseLocalAnalyticsData()` is local-only: it clears events, session-end records, and log/crash events queued on-device but not yet sent, with the crash and open-session records of launches that have ended, and stops those waiting to be sent again. With consent still given, the running session goes on. It does not delete analytics already delivered to Flock's backend — there's no backend endpoint for that today.

## Unexpected-termination detection

If a run died without a clean quit (crash, hang force-kill, foreground OOM, power loss), the SDK detects it on a later launch and queues one `app_termination` diagnostic (type debug, under Diagnostics → Events) automatically — nothing to call. It is a record about a crash, so it stays off the Game Metrics dashboards.

Each launch keeps its crash marker, its live-session record and its event queues in a folder of its own under `Application.persistentDataPath/Flock/analytics/games/<game>/launches/`, locked while it runs. Each game's are kept apart (by its backend and API key), so a project that switches to another game never sends the old game's unsent analytics to the new one; what an earlier version kept for every game is taken over by the first game to start after the update. The consent answer stays the same for every game on the device. A launch takes over only the folders of launches that have ended, so two copies of a game running at once (or the Editor beside a player) never report each other as crashed, end each other's session or send each other's queued events. What an ended launch left is reported once, by whichever launch takes it over.

| Extra data | Meaning |
|---|---|
| `previous_session_id` | The session that was running; left out when none was (a crash before sign-in, or after a session ended) |
| `classification` | `background_kill` (died while backgrounded — OS eviction / swipe-close) or `abnormal` (died foregrounded without the quit path) |
| `last_alive_at` | Approximate death time (last persisted heartbeat) |
| `unhandled_exception_count` | Exceptions captured during that run, repeats included (none with capture off) — context only, not proof of a crash |
| `app_version` / `sdk_version` | Versions of the run that died |

The marker is kept from start-up to a clean quit, not only while a session runs, so a crash before sign-in or after
sign-out is reported too.

- Quitting via Alt-F4 / the window close button is a **clean** exit (Unity runs its quit path) — no event.
- Swipe-closing on mobile reports `background_kill`, because the app switcher backgrounds the app first.
- Requires **Analytics Persist Session** (`PersistSessionOnDisk` in code); the Editor and WebGL never record a marker of their own (no reliable lifecycle there). The Editor does report a standalone player's crash, since they share the folder.
- On macOS and Linux the lock may hold only within one process (unverified there), so two copies running at the same moment may not be told apart. A copy that has ended is taken over as usual.
- Consent-gated like all analytics; a dirty exit found while consent is off is discarded.

See also: [SDK Events](events.md) for the session lifecycle events (`OnSessionStarted`, `OnSessionEnded`, `OnSessionPaused`, `OnSessionResumed`).
