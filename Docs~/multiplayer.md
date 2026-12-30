# Multiplayer

[← Back to README](../README.md)

Friends form a **party**, the party or a lone player **finds a match** (or joins a friend's game by code), and every game
is a **session**: one player hosts, the others hold seats. The SDK then **connects the players** over Netcode for
GameObjects. Players on the host's network connect to it directly; everyone else goes through **Flock's relay**, so
nobody forwards a port, and moves to a direct path to the host when the two can reach each other. When the host leaves,
another player takes over.

Every call is on `FlockClient.Instance.Multiplayer`, or on an object it returns. The step-by-step guides with dashboard
screenshots are on [docs.qwacks.com](https://docs.qwacks.com/guides/multiplayer).

## Setting up

In the dashboard, open **Multiplayer → Sessions → Multiplayer settings**. The defaults suit most games:

| Setting | Default | What it does |
| --- | --- | --- |
| Max players per session | 8 | Seats in a session a player hosts or a match makes, from 2 to 16. |
| Participant timeout (seconds) | 90 | A player silent for longer than this loses their seat. |
| Host timeout (seconds) | 60 | A host silent for longer than this is replaced by the player seated longest. |
| Session max age (seconds) | 14400 | Every session ends after this long (4 hours), however busy it is. |
| Create a session when a match forms | On | Matched players get a session to play in. |
| Hand out relay credentials | On | Players on different networks connect through Flock's relay. When off, only players on the host's network, or on a port forwarded to it, can connect. |

Then make a queue for each mode under **Multiplayer → Matchmaking** (see [Matchmaking](#matchmaking)).

In Unity:

1. Install **Netcode for GameObjects** 1.x, 2.x or 3.x. Flock's netcode support is its own assembly and compiles only when one
   of them is installed. Every player of a game must use the same major version. Verified on Unity 2021.3 with Netcode
   1.14, on Unity 6000.3 with Netcode 2.13 and on Unity 6000.7 with Netcode 3.2.
2. In **Flock > Settings**, **Advanced Settings** tab, **Multiplayer** card, set **Party Refresh Seconds**: how often the
   SDK reads the player's party in the background, beside hearing of its changes from the server (10 by default; 0 turns both
   off). In code it is
   `FlockInitConfig.PartyRefreshInterval`.
3. Use one `NetworkManager` with Unity Transport, left at its default message size.
4. Sign the player in before any multiplayer call (see [Authentication](authentication.md)), and make every call from the
   main thread. Every multiplayer event is
   raised on the main thread.
5. Scripts that use multiplayer start with `using Flock;` and `using Flock.Providers;` (add `using Flock.Exceptions;` for
   `FlockErrorCode` and `using Unity.Netcode;` for `NetworkManager`). A script in an assembly definition of its own
   references `Flock.Runtime`, and `Flock.Multiplayer.Netcode` for `StartNetcodeAsync`.

The package's `Samples/Multiplayer` folder has two one-screen samples: `FlockPlayWithFriendsSample` (host, read out the
code, a friend joins it) and `FlockQuickMatchSample` (players find each other in a queue). Add either to an empty
GameObject and press Play in two copies of the game. Two copies on one computer share the device id Flock keeps, so
type a different id in the sample's **Device id** field in one of them, or they sign in as one player.

The examples below log with `Debug.Log` where your game would show something on screen.

## Which setup fits your game

| Your game | Players meet by | Relay (`FlockNetcodeOptions.Relay`) | Sample |
| --- | --- | --- | --- |
| Local co-op: devices on one network (a LAN party, one Wi-Fi) | A session's join code | `WhenNeeded` (connects directly on the network), or `Never` for no relay at all | `FlockPlayWithFriendsSample` |
| Online co-op with friends on other networks | A session's join code | `WhenNeeded` | `FlockPlayWithFriendsSample` |
| Online matchmaking with strangers | A queue | `WhenNeeded` | `FlockQuickMatchSample` |
| Friends matched together against or with others | A party, then a queue | `WhenNeeded` | |
| Streamers and competitive play, where nobody may see another's IP address | Any of the above | `Always`, on every game | |
| Steam, Epic Online Services or your own networking | Any of the above | Not used | |

Several players on **one** device (split screen, shared controllers) need none of this: that is one game with one Flock
player, and Flock's multiplayer connects devices.

### Local co-op: devices on one network

Dashboard: nothing beyond the multiplayer settings. One player hosts and reads out the code; the others join with it.
Players who share the host's network connect to it directly, so no packet leaves the network.

```csharp
using System.Threading.Tasks;
using Flock;
using Flock.Providers;
using Unity.Netcode;
using UnityEngine;

public static class LocalCoop
{
    // The host's game: up to 4 players.
    public static async Task HostAsync()
    {
        FlockMultiplayerSession session = await FlockClient.Instance.Multiplayer.HostSessionAsync(4);
        Debug.Log($"Join code: {session.JoinCode}");
        await session.StartNetcodeAsync(NetworkManager.Singleton);
    }

    // Each other player's game, with the code the host read out.
    public static async Task JoinAsync(string typedCode)
    {
        FlockMultiplayerSession joined = await FlockClient.Instance.Multiplayer.JoinSessionAsync(typedCode);
        FlockNetcodeStartResult started = await joined.StartNetcodeAsync(NetworkManager.Singleton);
        // ThroughRelay is false for a player on the host's network.
        Debug.Log($"{started.Outcome}, through the relay: {started.ThroughRelay}");
    }
}
```

To keep every game off the relay (a LAN-only game, or a network that must not reach the internet), pass
`new FlockNetcodeOptions { Relay = FlockRelayUse.Never }` on every game; a player elsewhere then cannot connect
(`CouldNotConnect`) unless a port is forwarded to the host.

### Online co-op with friends on other networks

Dashboard: leave **Hand out relay credentials** on. The code is the same as local co-op: the host hosts and shares the
join code however your game lets friends talk (a lobby screen, your own friends list, a chat message), and the friends
join with it. With the default `WhenNeeded`, a friend on another network comes through Flock's relay, then moves to a
direct path to the host when the two can reach each other. Phones and PCs play together the same way, as long as every
game uses the same major version of Netcode for GameObjects.

For friends who play match after match together, make them a [party](#parties) first and search as the party (below).

### Online matchmaking with strangers

Dashboard: one queue per mode under **Multiplayer → Matchmaking**, with its smallest and largest match.

```csharp
using System.Threading.Tasks;
using Flock;
using Flock.Providers;
using Unity.Netcode;
using UnityEngine;

public static class QuickMatch
{
    public static async Task FindAsync()
    {
        FlockMatchmakingResult found = await FlockClient.Instance.Multiplayer.FindMatchAsync("casual-1v1");
        if (found.IsMatched && found.Session != null)
            await found.Session.StartNetcodeAsync(NetworkManager.Singleton);   // the player who waited longest hosts
        else
            Debug.Log("No match: " + found.Outcome);
    }
}
```

### Friends matched together

Dashboard: a queue whose largest match holds the whole party. The friends form a party with its invite code, and the
leader searches for all of them; every member's game hears the result.

```csharp
using System.Threading.Tasks;
using Flock;
using Flock.Providers;
using Unity.Netcode;
using UnityEngine;

public class SquadSearch : MonoBehaviour
{
    private FlockParty _party;

    // Every member's game, once it holds the party.
    public void Follow(FlockParty party)
    {
        _party = party;
        _party.SearchEnded += HandleSearchEnded;
    }

    private void OnDestroy()
    {
        if (_party != null)
            _party.SearchEnded -= HandleSearchEnded;
    }

    // The leader's game starts the search for everyone.
    public async Task SearchAsync()
    {
        if (_party.IsLeader)
            await _party.FindMatchAsync("squads");
    }

    private async void HandleSearchEnded(FlockMatchmakingResult result)
    {
        if (result.IsMatched && result.Session != null)
            await result.Session.StartNetcodeAsync(NetworkManager.Singleton);
    }
}
```

Have every member's game call `GetMyPartyAsync` once it is running, so a "Same game version only" queue knows its build.

### Streamers and competitive play

Start the netcode with `Always` on every game, the host's included: every packet then goes through Flock's relay, and no
game learns another's IP address. Each packet takes the relay's extra hop.

```csharp
using System.Threading.Tasks;
using Flock.Providers;
using Unity.Netcode;

public static class RelayChoice
{
    public static Task<FlockNetcodeStartResult> StartThroughTheRelayAsync(FlockMultiplayerSession session)
    {
        return session.StartNetcodeAsync(NetworkManager.Singleton, new FlockNetcodeOptions { Relay = FlockRelayUse.Always });
    }

    // A LAN-only game: nobody goes through the relay.
    public static Task<FlockNetcodeStartResult> StartOnThisNetworkOnlyAsync(FlockMultiplayerSession session)
    {
        return session.StartNetcodeAsync(NetworkManager.Singleton, new FlockNetcodeOptions { Relay = FlockRelayUse.Never });
    }
}
```

### Steam, Epic Online Services or your own networking

Use Flock's parties, matchmaking and sessions to bring players together, then publish and read the connection yourself and
check each player with a join token; see [Other networking](#other-networking).

## Parties

A party is a group of friends who play together: one leader and up to 63 others, joined with the party's invite code. It
lasts until its players leave it, across games and launches. A player is in one party at a time.

```csharp
using System.Collections.Generic;
using System.Threading.Tasks;
using Flock;
using Flock.Providers;
using UnityEngine;

public class PartyScreen : MonoBehaviour
{
    private FlockParty _party;

    // The party from last time, or a new one: 2 to 64 players, 4 when not given.
    public async Task OpenAsync()
    {
        FlockMultiplayerProvider multiplayer = FlockClient.Instance.Multiplayer;
        FlockParty party = await multiplayer.GetMyPartyAsync()
            ?? await multiplayer.CreatePartyAsync(4, new Dictionary<string, object> { ["mode"] = "coop" });
        Follow(party);
        Debug.Log($"Invite code: {party.InviteCode}");
    }

    // A friend's game joins with the code; letter case does not matter.
    public async Task JoinAsync(string typedCode)
    {
        FlockParty joined = await FlockClient.Instance.Multiplayer.JoinPartyAsync(typedCode);
        if (joined.TryGetSetting("mode", out string mode))
            Debug.Log($"Mode: {mode}");
        Follow(joined);
    }

    // The leader manages the party.
    public async Task ManageAsync(string playerId)
    {
        await _party.UpdateAsync(settings: new Dictionary<string, object> { ["mode"] = "hard" });   // replaces all settings
        await _party.KickAsync(playerId);
        await _party.MakeLeaderAsync(playerId);
    }

    public Task DisbandAsync()
    {
        return _party.DisbandAsync();
    }

    // Anyone can leave; when the leader leaves, the first of the others leads.
    public Task LeaveAsync()
    {
        return _party.LeaveAsync();
    }

    private void Follow(FlockParty party)
    {
        _party = party;
        _party.MembersChanged += HandleMembersChanged;
        _party.LeaderChanged += HandleLeaderChanged;
        _party.Ended += HandleEnded;
    }

    private void OnDestroy()
    {
        if (_party == null)
            return;
        _party.MembersChanged -= HandleMembersChanged;
        _party.LeaderChanged -= HandleLeaderChanged;
        _party.Ended -= HandleEnded;
    }

    // In the order they joined.
    private void HandleMembersChanged()
    {
        foreach (FlockPartyMember member in _party.Members)
            Debug.Log(member.PlayerId);
    }

    private void HandleLeaderChanged()
    {
        Debug.Log(_party.IsLeader ? "You lead the party" : $"{_party.LeaderPlayerId} leads the party");
    }

    private void HandleEnded(FlockPartyEndReason reason)
    {
        Debug.Log($"Party over: {reason}");
    }
}
```

The SDK hears of a change to the party, a search or a session from the server within a second or two, and reads it then. It also reads the
party every Party Refresh Seconds and after each change your game makes. It raises `MembersChanged`,
`LeaderChanged` and `SettingsChanged` (the size or the settings) when something moved. `Ended` is raised once, with a `FlockPartyEndReason`:

| Reason | When |
| --- | --- |
| `Left` | The player left with `LeaveAsync`. |
| `Disbanded` | The player disbanded it. |
| `Removed` | The server no longer lists the player: removed by the leader, the party disbanded by someone else, or the player left from another device. |
| `SignedOut` | The player signed out, or another player signed in. The player is still in the party on the server; call `LeaveAsync` first when the player means to leave. |

Errors: `PartyInvalidInviteCode` (no party has that code), `PartyFull`, `PartyAlreadyInParty` (leave the other party
first), `PartyNotPartyLeader` (a call only the leader can make), `PartyCannotKickLeader`.

## Sessions

A session is one game: one player hosts it and the others hold seats, up to 16 in all. A player holds one seat at a time;
hosting or joining another session gives up the one held. When the host leaves, the player seated longest becomes the
host.

```csharp
using System.Collections.Generic;
using System.Threading.Tasks;
using Flock;
using Flock.Providers;
using UnityEngine;

public class SessionScreen : MonoBehaviour
{
    private FlockMultiplayerSession _session;

    // 2 to 16 seats (the game's setting when not given), and the game's own data.
    public async Task HostAsync()
    {
        FlockMultiplayerSession session = await FlockClient.Instance.Multiplayer.HostSessionAsync(
            4, new Dictionary<string, object> { ["map"] = "crypt" });
        Follow(session);
        Debug.Log($"Join code: {session.JoinCode}");
    }

    // A friend's game joins with the code; letter case does not matter.
    public async Task JoinAsync(string typedCode)
    {
        FlockMultiplayerSession joined = await FlockClient.Instance.Multiplayer.JoinSessionAsync(typedCode);
        if (joined.TryGetData("map", out string map))
            Debug.Log($"Map: {map}");
        Follow(joined);
    }

    // After the game restarts, find the seat the player still holds (null when seated nowhere).
    public async Task FindMySeatAsync()
    {
        FlockMultiplayerSession held = await FlockClient.Instance.Multiplayer.GetMySessionAsync();
        if (held != null)
            Follow(held);
    }

    public Task LeaveAsync() => _session.LeaveAsync();                          // anyone
    public Task EndAsync() => _session.EndAsync();                              // the host only: ends it for everyone
    public Task HandOverAsync(string playerId) => _session.MakeHostAsync(playerId);   // the host only

    private void Follow(FlockMultiplayerSession session)
    {
        _session = session;
        _session.PlayersChanged += HandlePlayersChanged;
        _session.HostChanged += HandleHostChanged;
        _session.Ended += HandleEnded;
    }

    private void OnDestroy()
    {
        if (_session == null)
            return;
        _session.PlayersChanged -= HandlePlayersChanged;
        _session.HostChanged -= HandleHostChanged;
        _session.Ended -= HandleEnded;
    }

    // Seated longest first.
    private void HandlePlayersChanged()
    {
        foreach (FlockMultiplayerSessionPlayer player in _session.Players)
            Debug.Log(player.PlayerId);
    }

    // Start the netcode again: see "When the host changes".
    private void HandleHostChanged()
    {
        Debug.Log($"{_session.HostPlayerId} hosts now");
    }

    private void HandleEnded(string reason)
    {
        Debug.Log($"Session over: {reason}");
    }
}
```

Only the host reads a private session's join code; `JoinCode` is empty for the other players, so the host gives it out. Every seated player
reads a public session's.

A session takes only players on the host's Game Version unless the host passes `sameVersionOnly: false`; a player on
another build is refused with `MultiplayerVersionMismatch`.

The SDK sends the session's heartbeat every 20 seconds while the game runs, so a playing player never times out:

| What happened | What Flock does | What players see |
| --- | --- | --- |
| A player quits the game | Gives the seat up at once | `PlayersChanged` |
| A player's game crashes or loses its network | Gives the seat up after the Participant timeout (90 s) | `PlayersChanged` |
| A phone goes to the home screen | The game stops, so its heartbeats stop; after the Participant timeout the seat is given up | Back in the game, the session ends as `dropped` |
| The host leaves | Makes the player seated longest the host at once | `HostChanged` |
| The host's game crashes | Replaces the host after the Host timeout (60 s) | `HostChanged`, about a minute later |
| The game restarts within the timeout | Keeps the seat | `GetMySessionAsync` finds it |

`Ended` is raised once with one of `FlockMultiplayerSessionEndReason`'s reasons (`EndedByHost`, `HostLeft`, `Empty`,
`Expired`, `Left`, `Dropped`, `Kicked`, `MovedToAnotherSession`, `SignedOut`). `Kicked` says the host removed the player, who
cannot join that session again. The server can add reasons, so keep a default.
`Ended` is not raised when the game quits.

Errors: `MultiplayerInvalidJoinCode`, `MultiplayerSessionFull`, `MultiplayerSessionNotFound`,
`MultiplayerVersionMismatch`, `MultiplayerNotHost` (a call only the host can make).

### Public sessions: a list, and quick join

A session is private unless you say otherwise: only its join code lets players in. A public one is listed for every player.

```csharp
using System.Threading.Tasks;
using Flock;
using Flock.Providers;
using UnityEngine;

public class SessionList : MonoBehaviour
{
    // Public: listed for every player, and joined by its id or with a quick join. Mode and Map are labels players filter on.
    public Task<FlockMultiplayerSession> HostAsync()
    {
        return FlockClient.Instance.Multiplayer.HostSessionAsync(new FlockMultiplayerSessionSettings
        {
            Public = true,
            Mode = "duel",
            Map = "crypt",
            MaxPlayers = 4,
        });
    }

    // Newest first, 20 a page unless you ask for another number (50 at most).
    public async Task ShowAsync()
    {
        FlockMultiplayerSessionListPage page = await FlockClient.Instance.Multiplayer.BrowseSessionsAsync(mode: "duel");
        foreach (FlockMultiplayerSessionListing listed in page.Items)
            Debug.Log($"{listed.Id}: {listed.PlayersSeated} of {listed.MaxPlayers} on {listed.Map}");
    }

    public Task<FlockMultiplayerSession> JoinAsync(FlockMultiplayerSessionListing chosen)
    {
        return FlockClient.Instance.Multiplayer.JoinSessionByIdAsync(chosen.Id);
    }

    // A seat in the fullest public "duel" session, or a new one this player hosts when none has a seat.
    public Task<FlockMultiplayerSession> PlayNowAsync()
    {
        return FlockClient.Instance.Multiplayer.QuickJoinAsync(new FlockMultiplayerSessionSettings { Mode = "duel" });
    }
}
```

The list holds what the player could join now: public, open to new players, with a free seat, and on a Game Version their build may join.
By the time they choose one it may be full or closed, and the join says so (`MultiplayerSessionFull`, `MultiplayerSessionClosed`).
A player may ask for the list 30 times a minute, unless your server is set otherwise: ask when the player opens or refreshes it.

A quick join is for one player. Friends play together through their party: see below.

### Changing a session

The host's game can change everything the session was hosted with, except `SameVersionOnly`:

```csharp
await session.UpdateAsync(new FlockMultiplayerSessionSettings { OpenToNewPlayers = false });   // only what you set changes
await session.KickAsync(playerId);      // they cannot come back to this session
await session.NewJoinCodeAsync();       // the old code stops working; seated players stay
```

An empty `Mode` or `Map` clears the label, `Data` replaces all of the old data, and `MaxPlayers` cannot go below the players seated. The
other players' games raise `SettingsChanged` within seconds. A removed player's session ends as `Kicked`; when the netcode was started
with `StartNetcodeAsync`, the host's game disconnects them at once.

### A session for a party

The leader hosts, and every member gets a seat:

```csharp
party.SessionHosted += session => Follow(session);   // raised on every member's game, the leader's included

if (party.IsLeader)
    await party.HostSessionAsync(new FlockMultiplayerSessionSettings { Mode = "coop" });
```

A member's game hears it within a second or two, or at the party's next reading (Party Refresh Seconds; with 0 it never does). A seat a member held in another session
is given up.

## Matchmaking

Each mode of your game is a **queue** with a smallest and largest number of players, made in the dashboard. A player, or
a whole party, searches in a queue by its name (letter for letter, case included); once the queue holds enough players,
Flock makes a match and seats the players in a session. A party is matched as one group and never split. Players are
matched in the order they search. A search that ends without a match is an outcome, not an exception.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Flock;
using Flock.Exceptions;
using Flock.Providers;
using UnityEngine;

public class MatchSearch : MonoBehaviour
{
    private CancellationTokenSource _searching;

    public async Task SearchAsync()
    {
        _searching = new CancellationTokenSource();
        try
        {
            FlockMatchmakingResult found = await FlockClient.Instance.Multiplayer.FindMatchAsync("coop-4", null, _searching.Token);
            if (found.IsMatched && found.Session != null)
                Debug.Log($"Matched with {found.PlayerIds.Count - 1} others");   // start the netcode with found.Session
            else if (found.Outcome == FlockMatchmakingOutcome.Expired)
                Debug.Log("Nobody found in time. Search again?");
            else
                Debug.Log("The search stopped.");
        }
        catch (OperationCanceledException)
        {
            Debug.Log("Search cancelled.");   // the search is cancelled on the server too
        }
        catch (FlockException ex) when (ex.ErrorCode == FlockErrorCode.MatchmakingQueueNotFound)
        {
            Debug.Log("No queue is named coop-4.");
        }
    }

    // A Cancel button calls this.
    public void Cancel()
    {
        _searching?.Cancel();
    }
}
```

Search as a party: the leader's game starts the search, and every member's game hears it through the party, so handle
the result in one place. `SearchEnded` is raised on every member's game, the leader's included.

```csharp
using System.Threading.Tasks;
using Flock.Providers;
using UnityEngine;

public class PartySearch : MonoBehaviour
{
    private FlockParty _party;

    // Every member's game, once it holds the party.
    public void Follow(FlockParty party)
    {
        _party = party;
        _party.SearchStarted += HandleSearchStarted;
        _party.SearchEnded += HandleSearchEnded;
    }

    private void OnDestroy()
    {
        if (_party == null)
            return;
        _party.SearchStarted -= HandleSearchStarted;
        _party.SearchEnded -= HandleSearchEnded;
    }

    public async Task SearchAsync()
    {
        if (_party.IsLeader)
            await _party.FindMatchAsync("coop-4");
    }

    private void HandleSearchStarted()
    {
        Debug.Log("Searching...");
    }

    private void HandleSearchEnded(FlockMatchmakingResult result)
    {
        if (result.IsMatched && result.Session != null)
            Debug.Log("Matched");   // start the netcode with result.Session
        else
            Debug.Log("Back to the lobby");
    }
}
```

Signing out and quitting the game cancel a running search too; quitting waits up to a second for the server to hear it. When a cancel
fails and the search is still running, the call throws a `FlockException` whose fix says what to do, instead of ending as cancelled:
the search may still find a match. Signing out or quitting after that cancels it once more. One member's cancel, sign-out or quit stops a
party's search for every member.

The SDK checks a search every 3 seconds. `FlockMatchmakingOptions.Attributes` passes your own data with a search;
matching does not use it.

### Listing the queues

`GetMatchmakingQueuesAsync` reads the game's queues, to offer them to the player or to check a name before searching:

```csharp
using System.Collections.Generic;
using Flock;
using Flock.Providers;
using UnityEngine;

IReadOnlyList<FlockMatchmakingQueue> queues = await FlockClient.Instance.Multiplayer.GetMatchmakingQueuesAsync();
foreach (FlockMatchmakingQueue queue in queues)
    Debug.Log($"{queue.Name}: {queue.MinPlayers} to {queue.MaxPlayers} players");
```

### Teams, and replacements for players who left

`Team` on each of `session.Players` is the team matchmaking put the player on, from 1. It is 0 when no match with teams made the session, and for a player who joined it another
way.

When a matched player leaves, the host can have matchmaking fill the free seats from the match's own queue:

```csharp
using System.Threading.Tasks;
using Flock.Exceptions;
using Flock.Providers;
using UnityEngine;

public static class Replacements
{
    // On the host, when a matched player has left and the match should go on.
    public static async Task FindAsync(FlockMultiplayerSession session)
    {
        session.ReplacementSearchChanged += () => Debug.Log($"Replacements: {session.ReplacementSearch.Status}, {session.ReplacementSearch.SeatsFilled} seated");
        try
        {
            await session.FindReplacementPlayersAsync(timeLimitSeconds: 60);
        }
        catch (FlockException noSearch) when (noSearch.ErrorCode == FlockErrorCode.MultiplayerNoOpenSeats)
        {
            Debug.Log("Every seat is taken.");
        }
    }
}
```

A replacement's own search ends matched, as any search does; they take a free seat on the team with room, and `PlayersChanged` is raised.
The time limit is 15 to 3600 seconds; without one the search runs as long as the queue's own. `ReplacementSearch.Status` is then `Filled`, `Expired`, `Cancelled` or `Ended`
(`FlockReplacementSearchStatus`), and `StopFindingReplacementPlayersAsync` stops it early; a start still being tried again then ends with an
`OperationCanceledException`. `MultiplayerNoOpenSeats` means every seat is taken, and
`MultiplayerBackfillUnavailable` that no match made this session, so it has no queue to search.

### Region and skill

A queue can match players by region or by skill, set on the queue in the Flock dashboard. Send what it matches on with
the search:

```csharp
using System.Collections.Generic;
using Flock;
using Flock.Providers;

FlockMatchmakingOptions options = new FlockMatchmakingOptions
{
    Region = "eu-west",
    Skill = 1450,
    Pings = new Dictionary<string, int> { { "eu-west", 32 }, { "us-east", 95 } },
};
FlockMatchmakingResult result = await FlockClient.Instance.Multiplayer.FindMatchAsync("ranked", options);
```

| Value | What it is |
| --- | --- |
| `Region` | A name your game chooses, up to 32 characters, letter case included. |
| `Skill` | A number on your own scale, from -1,000,000,000 to 1,000,000,000. A queue with teams balances them by it. |
| `Pings` | The round trip your game measured to each region, in milliseconds (0 to 60,000), for up to 32 regions. A queue can count a player whose ping to the match's region is low enough as being in it. |

Only what you set is sent. A queue that matches by region needs a `Region` for every player, and one that matches by skill
a `Skill`: a search without it is refused with `MatchmakingSearchInputRequired`. A value out of range is refused before
sending, with a `FlockValidationException`.

For a party, the leader's values count for every member. `Members` gives a member their own; what you leave unset there
stays the leader's. Options passed by a member's game are not sent, so the leader's game puts them in `Members`:

```csharp
using System.Collections.Generic;
using Flock.Providers;

FlockMatchmakingOptions options = new FlockMatchmakingOptions
{
    Region = "eu-west",
    Skill = 1450,
    Members = new Dictionary<string, FlockMatchRules> { { friendPlayerId, new FlockMatchRules { Skill = 1720 } } },
};
FlockMatchmakingResult result = await party.FindMatchAsync("ranked", options);
```

| `FlockMatchmakingOutcome` | When |
| --- | --- |
| `Matched` | `Session` is where the players play; `PlayerIds` lists them, the longest waiting first. If `Session` is null, `GetMySessionAsync` finds it; with "Create a session when a match forms" off, there is none and your game makes one. |
| `Expired` | Nobody was found within the queue's Search time limit in the dashboard, 5 minutes unless changed. |
| `PartyChanged` | A player joined or left the party during the search; the leader searches again. |
| `Cancelled` | Another game stopped it: a party member's, or the player's own on another device. |

A search your game cancels through its token ends the call with an `OperationCanceledException` instead, or
with a `FlockException` when the cancel failed and the search still runs. The server can
add outcomes, so treat any other as ended without a match. On a "Same game version only" queue, each member's version is
taken from their game's last read of the party: have every member's game call `GetMyPartyAsync` once it is running.

Errors: `MatchmakingQueueNotFound`, `MatchmakingPlayerNotEligible` (not in the queue's allowed segments),
`MatchmakingPartyTooLarge` (more players than the queue, or one of its teams, holds), `MatchmakingNotPartyLeader`,
`MatchmakingVersionMismatch`, `MatchmakingSearchInputRequired` (the queue matches by region or skill, and a
player in the search sent none: see [Region and skill](#region-and-skill)).

## Connecting players

One call does the whole hand-shake, for the host and for each player. On the host it starts Netcode for GameObjects as
host and says where to reach it. On a player it waits for that (up to 60 seconds, `FlockNetcodeOptions.WaitForHost`),
connects, and proves the player's seat.

```csharp
using System.Threading.Tasks;
using Flock.Providers;
using Unity.Netcode;
using UnityEngine;

public static class Connect
{
    public static async Task StartAsync(FlockMultiplayerSession session)
    {
        FlockNetcodeStartResult started = await session.StartNetcodeAsync(NetworkManager.Singleton);
        switch (started.Outcome)
        {
            case FlockNetcodeStartOutcome.Restarted:
                return;   // a newer start on this NetworkManager took over
            case FlockNetcodeStartOutcome.StartedAsHost:
                Debug.Log("Hosting. Code: " + session.JoinCode);
                break;
            case FlockNetcodeStartOutcome.Connected:
                Debug.Log(started.ThroughRelay ? "Connected through Flock's relay." : "Connected.");
                break;
            case FlockNetcodeStartOutcome.Refused:
                Debug.Log("The host refused you: " + started.RefusedReason);
                break;
            case FlockNetcodeStartOutcome.RelayFailed:
                Debug.Log("The relay could not be used: " + started.RelayFailureReason);
                break;
            default:
                Debug.Log("Could not connect: " + started.Outcome);
                break;
        }
    }
}
```

| `FlockNetcodeStartOutcome` | Meaning |
| --- | --- |
| `StartedAsHost` | This device hosts, and players can reach it. A player waiting for a host who becomes the host starts hosting. |
| `Connected` | This device joined the host. `ThroughRelay` says whether through the relay. |
| `Refused` | The host refused this player; `RefusedReason` says why. |
| `RelayFailed` | The relay was needed and could not be used; `RelayFailureReason` says why. |
| `HostNeverPublished` | The host did not say where to reach it within `WaitForHost`. |
| `CouldNotConnect` | The host did not answer, or its netcode turned this player away without a reason. |
| `CouldNotStart` | Your game stopped the netcode before the start ended, or Netcode for GameObjects refused to start, such as when the port is in use, or a network prefab or the player prefab has a `GhostObject` (see [Limits today](#limits-today)). |
| `SessionEnded` | The session ended while waiting. |
| `NotDirect` | The host published a connection of its own kind; see [Other networking](#other-networking). |
| `Restarted` | The game started the netcode again before this start ended, and the newer start took over. |

A start that neither hosts nor connects keeps the player's seat; call `session.LeaveAsync()` if the player cannot play.

### Through the relay, or directly

Flock's relay runs on Cloudflare's network and is on for every game until it is switched off under **Multiplayer
settings**. With it switched off, or while a studio's relay is paused until its bill is paid, players connect on the
host's network or through a port forwarded to the host, and a player on another network gets `RelayFailed` with
`relay_not_offered` or `relay_paused`.

`FlockNetcodeOptions.Relay` chooses who goes through Flock's relay:

| `FlockRelayUse` | Who goes through the relay |
| --- | --- |
| `WhenNeeded` (default) | Players on the host's network try its local address for a few seconds, then the relay if it does not answer. Everyone else goes through the relay, then moves to a direct path when they and the host can reach each other. |
| `Always` | Every player, and they stay on the relay. Players never learn the host's IP address, nor the host theirs. |
| `Never` | Nobody. Players reach the host on its network, or on a port forwarded to it. |

```csharp
using System.Threading.Tasks;
using Flock.Providers;
using Unity.Netcode;

public static class RelayChoice
{
    public static Task<FlockNetcodeStartResult> StartThroughTheRelayAsync(FlockMultiplayerSession session)
    {
        return session.StartNetcodeAsync(NetworkManager.Singleton, new FlockNetcodeOptions { Relay = FlockRelayUse.Always });
    }

    // A LAN-only game: nobody goes through the relay.
    public static Task<FlockNetcodeStartResult> StartOnThisNetworkOnlyAsync(FlockMultiplayerSession session)
    {
        return session.StartNetcodeAsync(NetworkManager.Singleton, new FlockNetcodeOptions { Relay = FlockRelayUse.Never });
    }
}
```

With `WhenNeeded`, once the host has let a relayed player in, the two learn where each other can be reached (from the
relay, or a STUN server Flock lists) and try a direct path. When it works both ways, the game's packets go directly; a
direct path that goes quiet for 4 seconds hands them back to the relay. The game does nothing in either case. The
trade-off is that the host and a relayed player learn each other's IP address; use `Always` to keep them hidden.

The relay is reached over UDP. On a network that blocks UDP to it (some phone hotspots, offices, schools and hotels), the
SDK reaches the same relay over UDP on IPv6, then TCP, then TLS, on every port Flock lists (the web ports 80 and 443 too, where
listed): each starts once the one before it has failed or had its time, half a second for another port of the same kind and 2
seconds otherwise, so a blocked way costs the player about that. The host and a player need not use the same way. Over
TCP or TLS a lost packet holds back the ones after it until it is sent again, so play may stutter on a poor connection;
with verbose logging on, the SDK says which way it uses when it is not UDP over IPv4. UDP is tried over IPv6 as well before any
TCP or TLS (a phone hotspot that dropped UDP over IPv4 carried it over IPv6), and every way is tried over IPv6 for a network with
IPv6 alone; the relay still gives an IPv4 relay address, so such a player plays with everyone else.

When the relay cannot be used, `RelayFailureReason` is one of `FlockRelayFailure`'s reasons. The server can add reasons,
so keep a default:

| Reason | When |
| --- | --- |
| `relay_not_offered` | Hand out relay credentials is off for the game, or Flock lists no relay. |
| `relay_not_offered_by_host` | The host takes nobody through the relay: its `Relay` is `Never`, or its relay could not be opened. |
| `relay_server_not_listed` | Flock does not list, for this player, the relay server the host uses. |
| `relay_paused` | The studio's relay is paused until its bill is paid. |
| `relay_too_many_logins` | More than 12 relay logins in a minute, or 10 for one seat in a session: do not start the netcode in a loop. |
| `relay_not_in_session` | Flock says the player has no seat in the session. |
| `flock_unreachable` | Flock did not answer the request for relay logins. |
| `relay_logins_refused` | Flock refused the request for relay logins for another reason. |
| `relay_unreachable` | No way in to the relay worked: UDP, TCP and TLS, each way Flock lists, over IPv4 and IPv6, and the reason names every way tried and why it failed. A network that blocks all of them, or inspects encrypted traffic, leaves none. |
| `relay_wrong_login` | The relay refused the login Flock minted. |
| `relay_full` | The relay has no room for another address. |
| `relay_open_refused` | The relay refused to let packets in from the host's relay address, or from a player's. |
| `relay_refused` | The relay refused a request for another reason. |
| `relay_lost` | The relay let the address go, or has answered nothing for 45 s (this device's packets no longer reach it). |
| `relay_closed` | The relay connection was closed by the session's end before the call. |
| `relay_not_on_this_platform` | A web player: a browser cannot open the UDP or TCP connections the relay needs. |

### Who is joining

The host started by `StartNetcodeAsync` lets in only players whose seat Flock confirms, one connection each. Name players
by their connection, never by what a player's game sends:

```csharp
using Flock.Providers;

public static class Connections
{
    // On the host: the Flock player behind a netcode connection.
    public static string PlayerOf(FlockMultiplayerSession session, ulong clientId)
    {
        return session.PlayerForConnection(clientId);
    }
}
```

Add your own check after Flock's, such as a ban list or a team limit:

```csharp
using System.Collections.Generic;
using System.Threading.Tasks;
using Flock.Providers;
using Unity.Netcode;

public static class HostWithBanList
{
    // bannedPlayers holds the Flock player ids your game refuses.
    public static Task<FlockNetcodeStartResult> StartAsync(FlockMultiplayerSession session, HashSet<string> bannedPlayers)
    {
        FlockNetcodeOptions options = new FlockNetcodeOptions
        {
            ApproveJoiningPlayer = (player, response) =>
            {
                if (bannedPlayers.Contains(player.PlayerId))
                {
                    response.Approved = false;
                    response.Reason = "banned";
                }
            },
        };
        return session.StartNetcodeAsync(NetworkManager.Singleton, options);
    }
}
```

A refused player's `RefusedReason` is one of `FlockNetcodeRefusedReason`'s: `no_join_token`,
`other_netcode_version`, `join_token_invalid`, `already_connected`, `flock_unreachable`, `session_ended`, `not_host`,
`refused_by_the_game` or `game_check_failed`.
Both ends of a game must run Flock SDK 1.77.0 or later, and the same major version of Netcode for GameObjects: a host
refuses players on an older Flock SDK, or on another major version of Netcode.

After you move a game from Netcode 2.x to 3.x, a player still on the old build is refused with `other_netcode_version`: tell
them to update. A 2.x host whose build has a Flock SDK before 1.112.0 answers `no_join_token` to a player on Netcode 3.x
instead. Between Netcode 1.x and a later version, or when the two builds' network prefabs or netcode settings differ, the
player's start ends as `CouldNotConnect`. To keep two builds apart, give the new one a Game Version of its own: a session takes only players on its host's Game Version unless the host passes
`sameVersionOnly: false`, and a queue does the same when it is set to "Same game version only".

### When the host changes

When the host leaves or its game stops, Flock makes the player seated longest the host and raises `HostChanged` on every
game. Netcode for GameObjects cannot move a running game to a new host, so each game shuts its netcode down and starts it
again: the new host hosts, and the others join it. Do the same on `RelayLost`, raised once when this device's relay stops
working.

```csharp
using Flock.Providers;
using Unity.Netcode;
using UnityEngine;

public class HostChanges : MonoBehaviour
{
    private FlockMultiplayerSession _session;

    // Call once the netcode has started for this session.
    public void Follow(FlockMultiplayerSession session)
    {
        _session = session;
        _session.HostChanged += StartAgain;
        _session.RelayLost += HandleRelayLost;
    }

    private void OnDestroy()
    {
        if (_session == null)
            return;
        _session.HostChanged -= StartAgain;
        _session.RelayLost -= HandleRelayLost;
    }

    private void HandleRelayLost(string reason)
    {
        Debug.Log($"Relay lost: {reason}");
        StartAgain();
    }

    private async void StartAgain()
    {
        if (_session.HasEnded)
            return;
        NetworkManager.Singleton.Shutdown();
        await _session.StartNetcodeAsync(NetworkManager.Singleton);   // waits for the shutdown to finish
    }
}
```

Players are back about 20 seconds after a host leaves, and about a minute after a host's game crashes (the Host timeout).
Everything the old host held is gone: its spawned objects, network variables and scene state. Keep what a new host needs
on every player, such as a snapshot of the game the host sends every few seconds, and rebuild from it.

### Other networking

Games on Steam, Epic Online Services or their own networking still use Flock's parties, matchmaking, sessions and join
check, and publish and read the connection themselves:

```csharp
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Flock.Providers;
using UnityEngine;

public static class OwnNetworking
{
    // The host says how to reach it: a kind of its own and the values it needs, under 4 KB.
    public static Task PublishAsync(FlockMultiplayerSession session, ulong lobbyId)
    {
        return session.PublishConnectionAsync("steam", new Dictionary<string, object> { ["lobby"] = lobbyId.ToString() });
    }

    // A player waits for it (null when the time passes or the session ends), then asks for a join token.
    public static async Task<string> JoinAsync(FlockMultiplayerSession session)
    {
        FlockMultiplayerSessionConnection connection = await session.WaitForConnectionAsync(TimeSpan.FromSeconds(60));
        if (connection == null || !connection.TryGetValue("lobby", out string lobby))
            return null;
        Debug.Log($"Joining lobby {lobby}");

        // The player proves its seat with this token, good for 60 seconds, sent over your own networking.
        FlockMultiplayerSessionJoinToken token = await session.RequestJoinTokenAsync();
        return token.Token;
    }

    // The host checks a token a player sent and learns who it is; a bad token throws MultiplayerInvalidJoinToken.
    public static Task<string> CheckAsync(FlockMultiplayerSession session, string tokenFromPlayer)
    {
        return session.VerifyJoinTokenAsync(tokenFromPlayer);
    }
}
```

`PublishDirectConnectionAsync(port)` publishes this device's own address, and a player's
`connection.FindDirectAddressAsync()` picks the one to use: the host's local address on a shared network, its public
address otherwise. Outside a local network, players reach that address only through a port forwarded to the host.

## What counts as an API call

The background reads (the party, a search, the session, waiting for the host to say where it is), heartbeats and the request held for live
updates are not billed. The reads and heartbeats share a limit of 120 a minute per player: the SDK's defaults use under 60, and more while changes keep
arriving. The held request has a limit of its own. Actions are billed as usual:
making or joining a party or session, starting a search, leaving, the host's check of each joining player, relay logins,
and a relayed player telling the host its relay address (once for each address).

## Limits today

- **No dedicated servers.** A player hosts every session.
- **Netcode for GameObjects 1.x, 2.x and 3.x only.** Other networking uses the session's published connection and join token
  directly; see [Other networking](#other-networking).
- **No hybrid mode in Netcode 3.x.** With a `GhostObject` on any network prefab or the player prefab, `StartNetcodeAsync` stops
  the netcode and ends as `CouldNotStart`: Netcode then uses a transport of its own, which Flock cannot give players the address of.
- **Web players** can use parties, matchmaking and sessions, but not the relay: a browser cannot open the UDP or TCP connections it needs.
