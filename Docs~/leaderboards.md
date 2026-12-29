# Leaderboards

[← Back to README](../README.md)

A board is a **projection over a player-data field**, configured in the dashboard. There is no score-submit
call and none is needed: write the field the board reads and the player moves up it.

```csharp
using System.Threading.Tasks;
using Flock;
using Flock.Models;
using UnityEngine;

public static class ScoreSubmit
{
    // playerDataId is the id of the player's record that holds the "score" field the board reads.
    public static async Task SubmitAsync(string playerDataId, int score)
    {
        // This is how a score is "submitted": the board reads the field.
        PlayerData written = await FlockClient.Instance.Commands.UpdatePlayerDataFieldAsync(playerDataId, "score", score);

        // The write succeeded; a board can still turn the new score away.
        foreach (LeaderboardRefusal refusal in written.LeaderboardRefusals)
        {
            if (refusal.Reason == LeaderboardRefusalReasons.GainLimit && refusal.Retryable)
                Debug.Log($"{refusal.LeaderboardName} takes it again in {refusal.RetryAfterSeconds} s");
        }
    }
}
```

`LeaderboardRefusals` lists the boards that turned the score away: `score_bounds` (outside what the board accepts;
trying again changes nothing) or `gain_limit` (the player's recent gains fill the board's allowance). Only
`UpdatePlayerDataAsync` and `UpdatePlayerDataFieldAsync` report them, so an empty list after a read, `AddGameFundsAsync`
or `UnlockAchievementAsync` means "not reported here", not "no board refused". The cached row never keeps them.

Boards are addressed by **name** — the name you gave the board in the dashboard. IDs never appear in the
read API.

```csharp
using System.Threading.Tasks;
using Flock;
using Flock.Models;
using UnityEngine;

public static class HighScores
{
    public static async Task ShowAsync()
    {
        // A ranked page. Signed-out players can read it too.
        Standings top = await FlockClient.Instance.Leaderboard.GetStandingsAsync("weekly_high_scores", page: 1, limit: 20);
        foreach (StandingEntry entry in top.Items)
            Debug.Log($"#{entry.Rank} {entry.PlayerName}: {entry.Score}");

        // The signed-in player's place. Rank and Score are null when they have no entry yet.
        PlayerRank mine = await FlockClient.Instance.Leaderboard.GetMyRankAsync("weekly_high_scores");
        Debug.Log(mine.Rank.HasValue ? $"You are #{mine.Rank}" : "You are not ranked yet");

        // A "you are here" slice: the 5 entries either side of the player.
        Standings around = await FlockClient.Instance.Leaderboard.GetAroundMeAsync("weekly_high_scores", neighbours: 5);
        Debug.Log($"{around.Items.Count} entries around you, of {around.Total}");
    }
}
```

`Standings.Total` is the board's full entry count, not the size of `Items`.

## Board configuration

`GetByNameAsync` returns how the board measures and ranks, which is what UI code needs to label and format
itself:

```csharp
using System.Threading.Tasks;
using Flock;
using Flock.Models;
using UnityEngine;

public static class LapBoard
{
    public static async Task ShowMyLapAsync()
    {
        Leaderboard board = await FlockClient.Instance.Leaderboard.GetByNameAsync("best_lap");
        PlayerRank mine = await FlockClient.Instance.Leaderboard.GetMyRankAsync("best_lap");

        string heading = board.IsHigherBetter ? "High scores" : "Best times";
        string display = board.FormatScore(mine.Score);   // "" when the player is unranked
        Debug.Log($"{heading}: {display}");
    }
}
```

| Member | Values | Meaning |
|---|---|---|
| `ValueType` | `Integer`, `Float`, `DurationSeconds` | What the score measures. **Duration scores are in seconds** — the enum name says so because the wire value (`duration`) doesn't. |
| `Direction` | `Higher`, `Lower` | Which end wins. `IsHigherBetter` is the readable form. |
| `Aggregation` | `Best`, `Latest`, `Sum` | How repeated writes to the source field fold into one score. |
| `WindowType` | `Never`, `Weekly`, `Seasonal` | How the board buckets over time. Board config — not the window you read with. |
| `Scope` | `Global`, `Country` | Whether the board ranks everyone together or per country. |

`FormatScore(double?)` renders a score the way the board measures: `12345` for `Integer`, `90.5` for
`Float`, `1:05.250` for `DurationSeconds` (gaining an `h:` field past an hour), and an empty string for a
null score. It's a convenience, not a requirement — the raw `double` is always there.

`ResolveIdAsync(name)` hands back the board's ID for logging or a deep link. Nothing in the read API takes
one.

## Windows

The `window` parameter is a window **key**, not the board's `WindowType`. `never`/`weekly`/`seasonal`
describe how a board buckets and are never sent.

| Window | Reads |
|---|---|
| `FlockLeaderboardWindow.Current` | The default: the live window (all time, this week or this season). |
| `FlockLeaderboardWindow.Season(seasonId)` | One finished season of a seasonal board. No call returns the id: copy it from the board's seasons in the Flock dashboard. |
| `FlockLeaderboardWindow.Period("2026-W31")` | One period of a weekly board, by its key. |

```csharp
using System.Threading.Tasks;
using Flock;
using Flock.Models;

public static class PastStandings
{
    // seasonId is copied from the board's seasons in the Flock dashboard, for example into a game config.
    public static Task<Standings> LastSeasonAsync(string seasonId)
    {
        return FlockClient.Instance.Leaderboard.GetStandingsAsync("season_ladder", FlockLeaderboardWindow.Season(seasonId));
    }

    public static Task<Standings> WeekAsync(string periodKey)
    {
        return FlockClient.Instance.Leaderboard.GetStandingsAsync("weekly_high_scores", FlockLeaderboardWindow.Period(periodKey));
    }

    // A Country-scoped board, for one country.
    public static Task<Standings> InCountryAsync(string countryCode)
    {
        return FlockClient.Instance.Leaderboard.GetStandingsAsync("weekly_high_scores", country: countryCode);
    }
}
```

`country` filters a `Country`-scoped board to one country code; omit it for the whole board.

## Sign-in and caching

`GetByNameAsync` and `GetStandingsAsync` work signed out. `GetMyRankAsync` and `GetAroundMeAsync` need a
signed-in player and throw `FlockAuthException` immediately when there isn't one, before any request.

Every read resolves the board name to its ID once per session and reuses it; the first read of a board
costs two calls, later ones cost one. Results are snapshot-cached like other reads — after one online
session a board still reads offline, with per-player scoping so one player's rank is never served to the
next on a shared device. `FlockClient.Instance.Leaderboard.ClearCache()` drops both the name lookups and
the snapshots.

See also: [Player Data & Game Commands](player-data.md) for the writes that move a score, and
[Error handling](errors.md) for the exception types.
