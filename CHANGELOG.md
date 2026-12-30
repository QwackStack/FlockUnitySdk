# Changelog

All notable changes to this package will be documented in this file.

The format is based on [Keep a Changelog](http://keepachangelog.com/en/1.0.0/)
and this project adheres to [Semantic Versioning](http://semver.org/spec/v2.0.0.html).

## [1.113.0]

### Added

- `FlockErrorCode.ApiCallsLimitExceeded` and `FlockErrorCode.AnalyticsEventsLimitExceeded`, with fixes, for a studio that used up its
  Flock plan. Both were `Unknown` before.
- `FlockMultiplayerSessionEndReason.Kicked`: the host removed the player from the session. The player cannot join it again.
- `FlockErrorCode.GameCommandCurrencyServerOnly`, for a game whose currency only the server changes, and `MultiplayerKicked`, `MultiplayerSessionClosed`,
  `MultiplayerCannotKickHost` and `MultiplayerMaxPlayersBelowSeated`, each with its fix. All were `Unknown` before.
- **Public sessions.** `Multiplayer.HostSessionAsync` takes a `FlockMultiplayerSessionSettings`: public or private, open to new players or
  closed, a mode and a map players filter on, seats and data. `BrowseSessionsAsync` lists the public sessions a player could join,
  `JoinSessionByIdAsync` joins one, and `QuickJoinAsync` takes a seat in one or hosts a new one.
- **The host can change a session**: `UpdateAsync` for its settings and data, `KickAsync` to remove a player (the netcode disconnects them at
  once) and `NewJoinCodeAsync`. `Public`, `OpenToNewPlayers`, `Mode` and `Map` say how it is set, and `SettingsChanged` is raised on every player's game.
- **A party plays together without matchmaking**: `FlockParty.HostSessionAsync` hosts a session with every member seated, and `SessionHosted`
  tells their games. `FlockParty.SettingsChanged` is raised when the leader changed the party's size or settings.
- `Multiplayer.GetMatchmakingQueuesAsync` lists the game's matchmaking queues: name, players, teams and data.
- **A player can choose how notifications reach them**: `Notification.GetPreferencesAsync` reads whether push and email are on, and
  `Notification.UpdatePreferencesAsync` turns either on or off. The in-game inbox always gets them.
- **Teams and replacement players.** `FlockMultiplayerSessionPlayer.Team` is the team matchmaking put a player in. A matched session's host calls
  `FindReplacementPlayersAsync` to fill the seats of players who left, and `StopFindingReplacementPlayersAsync` to stop; `ReplacementSearch`
  and `ReplacementSearchChanged` say how it goes. Three error codes come with it: `MultiplayerBackfillUnavailable`,
  `MultiplayerNoOpenSeats` and `MultiplayerBackfillNotFound`.
- **What you need to do:** nothing, unless your code calls `HostSessionAsync(default)`, which no longer says which overload it means: call
  `HostSessionAsync()`.

### Changed

- **A save made offline with nobody signed in throws a `FlockAuthException`**, as other calls do. It answered as if the save was done,
  and the save was never sent. **What you need to do:** sign the player in before saving, or catch the exception; nothing if your game
  already signs in first.
- **One store purchase at a time.** While a phone's store purchase is under way, `Shop.PurchaseAsync` refuses another real-money
  item with a `FlockValidationException`, "Another store purchase is under way". A call that was cancelled while the store's dialog
  is still open counts until the player closes the dialog. Until now only a second purchase of the same product was refused.
  **What you need to do:** nothing if your shop waits for one purchase before starting the next; otherwise turn the buy buttons off
  while one runs. A web checkout is unchanged.
- **Changes to a party, a search or a session are heard within a second or two**, where they waited for the next background read (up to 10 seconds for a
  party). While a player holds one, the SDK keeps one request open to the server; the background reads go on at their intervals as before. A server without
  live updates changes nothing. **What you need to do:** nothing.
- **Up to 16 requests can be under way at once** outside WebGL. Unity's own limit of a few made the others in a burst wait.
- The payment errors name more causes and fixes:
  - Errors that can stop a purchase the player already paid for now say to leave it unfinished in the store, and that Google Play
    refunds it after three days: unreadable payment keys, no such payment provider, a product that does not match, no such player, no
    such shop item.
  - Refused store keys: the Google Play Android Developer API turned off, and a Google Play connection made without a key file that
    Flock can no longer use.
  - A receipt the store does not know: a wrong package name or bundle id under Monetization > Payments.
  - A purchase that belongs to another player: the game set its own value as the store's account token.
  - A player with no wallet: the wallet moves to a new Game Version when the player signs in again. The old text said to register
    the player, which makes a new player. `Player.GetWalletAsync` and `Commands.AddGameFundsAsync` say the same.
  - A web checkout refused because the player has no wallet: nothing was charged.
- The shop sample shows the SDK's own cause and fix when a purchase was not taken or got no answer.
- **A consume, a currency grant or a store redemption that got no answer names its own fix.** It could suggest making the call again, which
  could use a second item or add the currency twice. A consume now says to read the inventory first, a grant to read the wallet first,
  and a redemption to send the same receipt again.
- **Generated whole numbers are `long` and generated decimals are `double`.** They were `int` and `float`, so a value the server keeps
  could be too large to read, and a decimal lost digits each time a record was saved. **What you need to do:** run **Sync Schemas**, then fix
  the lines that no longer compile: declare the variable as `long` or `double` (`long lives = gameplay.MaxLives;`), or convert it
  where your code needs the smaller type (`(int)gameplay.MaxLives`, `(float)gameplay.SpawnRate`).
- **At most 1,000 saves wait offline.** Past that the oldest is dropped for each new one, with one warning in the log. **What you need to do:** nothing,
  unless your game saves many times a minute for hours offline: save less often.
- **A store purchase that was refunded raises no `PurchaseCompleted`** when the store hands it over again. It is still closed at the store and logged;
  `PurchaseResult.Status` says `refunded` to the call that asked. **What you need to do:** nothing.
- **A field of a type Sync does not know is generated as a `JToken`**, with a warning. It was left out, so saving the record through
  `UpdateAsync` lost it.
- **Sync writes only the generated scripts that changed** (the content catalog is made again each time), and stops with nothing
  changed when a file of your own is in the way or when the Game Version has no templates, configs or shops. It also removes what an
  earlier sync wrote in any other folder under `Assets`, such as the one before you changed Generated Code Path. **What you need to
  do:** nothing, unless you keep a second generated copy on purpose: put a backup in a folder whose name ends with `~`.
- **`FlockCodegenCli.Verify` compares the generated files themselves**, so a file edited by hand, a missing one and one from an older SDK
  count as drift. **What you need to do:** if a build server runs it, sync and commit once after this update.
- **A build stops when Game Version was renamed and its ID is still the old one's**, with **Fail build if Game Version unresolved** on.
  The game would have played on the old version.
- **Starting Flock with an API URL that names no server** ("https://" alone) throws a `FlockValidationException` that says so. Every
  call failed later instead.
- **Signing out unregisters the player's push tokens.** `Logout()` asks the server in the background to stop push for every token registered
  with this version or later; with no connection, the next player's sign-in on the device does it. **What you need to do:** register the
  token again after each sign-in. A call to `UnregisterDeviceTokenAsync` before `Logout()` still works, and is needed only for a token
  an older version registered and your game has not registered since.
- **The asset cache is never used in a WebGL player**, whatever **Enable Asset Cache** says: the browser refuses to load a saved file,
  so each asset loaded once and then failed. Each asset is downloaded when asked for. **What you need to do:** nothing.
- **Leave Enable Offline Cache on for WebGL.** The guides said to turn it off; saved reads work there and survive a closed tab. **What
  you need to do:** if you turned it off for WebGL, turn it on again.
- **`flock_platform` and `flock_language` use the words every Flock SDK sends**: `windows`, `macos`, `linux`, `android`, `ios` or `web`, and a
  language tag such as `en-US`. They were Unity's own names, such as `WindowsPlayer` and `English`. **What you need to do:** update a
  dashboard filter that names the old values; events already recorded keep them.
- **`first_launch` is not recorded for a game that already ran on the device** before the update that brought the event, or before you began to ask for
  consent. Those players were counted as new installs. A game run in the Editor sends `windows`, `macos` or `linux` too.
- **Signing out or quitting the game cancels a running search for a match**, so nobody is matched with a player who left. Quitting waits
  a second at most for the server to hear it, only while a search runs. In a party this stops the search for every member, as any member's cancel does.
  **What you need to do:** nothing.
- **A search whose cancel failed throws a `FlockException`** when it is still running on the server; it ended as cancelled, and a match it then
  found seated the player unseen. **What you need to do:** catch `FlockException` around `FindMatchAsync`, as for its other failures; the error says how to
  go on.
- **A player waiting for a host who becomes the host starts hosting** in `StartNetcodeAsync`, and `WaitForConnectionAsync` returns null for them at once.
  **What you need to do:** nothing if your game starts the netcode through `StartNetcodeAsync`. A join check of your own on the NetworkManager is refused then, as for any host.
- The fixes for a session that is not found, a full session and a search that is not found no longer tell a player to use a join code only the
  host can read.
- **A login or registration you cancel ends with an `OperationCanceledException`** instead of a `FlockAuthException`. **What you need to do:** if you cancel a sign-in, catch `OperationCanceledException` too.
- The warning for a player who is already registered says that nobody was signed in, and which login call to make.
- The fix for a game with no signing key says that only Flock support can issue one, and the SDK no longer repeats the refused call.
  Nor does it repeat one refused because the studio's Flock plan is used up.
- The matchmaking fixes for a party that is too large and for a missing region or skill name the queue's settings as the dashboard
  shows them: "Max Players", "Players per team", "Same region only", "Similar skill only".

### Fixed

- **A party that was gone could come back** in the game when an older reading arrived after the call that found it gone, and creating a party could
  replace a newer reading of it.
- **A party call you cancelled could block the next one** with `PartyAlreadyInParty`: the server had made the party, or seated the player. It is left
  before the next create or join is sent, also when the server's answer never arrives.
- **A queue made after the game's first 200 was not found** by name.
- **Texts said a search ends within 5 minutes.** Each queue has its own Search time limit in the dashboard, 5 minutes unless changed.
- **Cancelling a host or join that had reached the server left the player seated** in a session the game did not know. It is given up in the background,
  also when the server's answer never arrives. A seat that another call of your game won meanwhile is kept, and so is the next player's.
- **Hosting or joining twice in a row could leave the game in the older session** while the server had the player in the newer one, when the older
  call was answered last. The older call now answers with the session the player is in.
- **A handler that signed the player out still heard the rest of that change**: a session's or a party's other events for it. They are no longer raised.
- **A session or party joined again while a leave was under way did not stay joined** in the game, though the server had the player in it.
- **`SessionHosted` on the leader's party could carry another session**, one the leader had joined before the host call was answered.
- **Two updates of a session or a party made one right after the other could leave the older one on the server**, as could two published connections.
  They are now sent one at a time, in the order the game made them. One cancelled while it waits is never sent.
- **Stopping a search for replacement players could be followed by that search starting**, when the call that started it was waiting to be sent again.
  That call now ends as cancelled.
- **Two changes to a session at once could leave the older one showing** until the next heartbeat.
- **A save made while a browser is offline is kept and sent later.** Unity always says a browser is online, so on WebGL the save failed instead.
- **After one read with no connection, old data stayed until the game restarted.** Shop items, configs, templates, leaderboards, assets and game
  details served from disk are now asked for again once there is a connection. When the server gives no answer, the saved copy answers
  for 30 seconds before it is asked again.
- **`ClearCache` during a read could keep the old answer.** What such a read brings is handed to its caller and kept nowhere.
- **Some new notifications were never announced.** `FlockEvents.OnNotificationReceived` now fires for two that arrive in the same instant and
  with the offline cache off. When more arrive than one read shows, a later page or a larger read announces the rest; they were skipped
  for good.
- **An asset download that lost its connection said that storage refused it.** It now says that storage could not be reached.
- **With the offline cache off**, waiting reminders and which notifications were already announced are kept on the device now; before, nothing was
  announced and `GetPendingSchedules` was empty.
- **The unread count could jump back** when a count read was on its way while notifications were marked read.
- **A schedule failed until the game restarted** when its template had been deleted and made again under the same name.
- **Events and log entries could be recorded twice when the player left a phone game and closed it.** What was sent as the game went to the background
  stayed on the device until the game's next frame, which never came, so the next launch sent it again. It now leaves the device as soon as the server has it.
- **An event made after `EraseLocalAnalyticsData` could wait for the next one** before it was sent, when the erase came while earlier events were being sent.
- **A session is recorded twice less often** when the answer to its start was lost. A start that may have arrived is not sent again at once, and later
  tries wait longer each time. The server still records one session for each start that reaches it.
- **A wrong API URL no longer empties the analytics queue.** Events, log entries and session ends wait until the address is right.
- **One refused event no longer costs its whole batch** when the server answers with a conflict: the batch is split to find it.
- **Analytics start again at the normal pace as soon as any delivery works** after an outage; the next one could wait up to 15 minutes.
- **A session that ended while it was being registered** was registered a second time by its end. The end now waits for the first answer.
- **Session ends are not lost or recorded twice when the disk refuses to save them.** Each is kept until it is delivered, and an end whose session was
  registered late goes to that session.
- **Withdrawing consent also forgets a session end that could not be saved**, and what waited for a sign-in.
- **An answer to the consent question is saved even when it changes nothing now**, so a later version that requires consent does not ask again.
- **`EraseLocalAnalyticsData` also deletes what an earlier launch left behind** when the disk had refused to move it.
- Analytics used after `FlockClient.Shutdown` no longer write into a folder a later launch has taken over.
- **`StartNetcodeAsync` said it hosts after your game had stopped the netcode** while the address was being published. It now answers `CouldNotStart`.
- **A long session's relay stopped letting new players in** after about 65 different players had come and gone. The place of one who left is
  given to the next.
- **A failed direct path no longer drops packets for up to four seconds**: the player who gives it up tells the other, and both go back to the relay.
- **A player dropped or removed from a session that ended since** hears that reason instead of the session's own.
- A wrong relay login at a relay that answers it as a bad request is reported as a wrong login.
- The SDK's own messages between players from a later version no longer reach the netcode.
- The multiplayer sample shows the join code to the host alone.
- **A store purchase could answer the wrong call.** With an older unfinished purchase of the same product waiting, `PurchaseAsync`
  could end with that one's result while the store's dialog was still open. Only the dialog's own answer ends the call now; the older
  purchase is delivered through `PurchaseCompleted` as usual.
- **`PurchaseAsync` could wait forever** when the store answered with a purchase already sent in the same launch, or refused a
  product it does not have. It now ends with the delivery, or with the store's reason.
- **Code generated for a package without a provider did not compile.** Sync now leaves out what calls a missing provider, so
  `FLOCK_NO_PLAYER` is no longer needed in your project's scripting defines.
- **A template field with no fields of its own could be lost on save.** A property generated as `JObject`, `List<object>` or
  `Dictionary<string, object>` was sent as null by `UpdateAsync`; its value is now sent back as it is.
- **A Game Version changed while it was being resolved could get the old version's ID.** Nothing is saved now, and **Flock > Settings** asks
  you to resolve again.
- Two templates or configs whose names differ only in letter case no longer replace each other's generated file on Windows and macOS.
- `FlockFundId` also lists the currencies in the wallet template that no shop sells for, after the shops' own, so a value your
  game saved keeps its meaning.
- A template or config saved in the server's oldest format no longer makes Sync, or a read of it, fail.
- **Cancelling one call no longer ends another's.** Calls that asked for the same assets, configs, templates or player records shared the
  first one's cancellation.
- **An answer the SDK cannot read, such as a network's sign-in page, no longer hides saved data.** The read is answered with the saved copy,
  as with no connection.
- After `MarkAllReadAsync`, an unread count or summary read with no connection counts 0. It was the count from before.
- **An offline save of a list or an object through `UpdatePlayerDataFieldAsync` could lose every save waiting on the device** at the next
  launch: the waiting saves could not be read back.
- **On WebGL a call could wait forever**: a second call refused while the sign-in was being renewed, and a download that waited for its
  turn behind others.
- **Renewing one player's sign-in could replace or delete another's.** When another run of the game had saved another player's
  sign-in, a renewal wrote over it, and a refused renewal deleted it.
- **A renewal answered for another player turned the signed-in player into that one**, and one answered with no token (a proxy can
  answer like this) signed the player out. Neither answer is used now: the player stays signed in, an error with its fix is logged, and the next call renews again.
- Nothing is announced to the game's next start of Flock once the start before it has shut down: a sign-in, sign-out, expired sign-in,
  session or store purchase that ends late raises no event. A store purchase delivered after `Shutdown` raises none on the old
  `FlockStore` either: refresh the wallet and inventory after the next sign-in.
- **New notifications could be raised for the wrong player, or never.** When a handler of `OnNotificationReceived` signed the player out
  or shut Flock down, the rest of that player's new notifications were still raised. They are now raised by
  the first inbox or summary read after that player signs in again.
- **Saves waiting to be sent could be thrown away for a reason that had nothing to do with them.** With a wrong API URL (404 or 405), or once the
  studio's Flock plan was used up, a waiting save was dropped, or given up after 50 tries. It is now kept until the server can read it, and later
  saves wait behind it.
- **A player's record made after the first read was never found.** `GetMyDataByTemplateAsync`, and the calls that look a record up by
  its tag, answered null until `ClearCache`. A record missing from memory is now asked for again while online, so each such call is a
  server read, and can fail like one: do not make it every frame for a record the player does not have.
- A read already on its way when a local player was removed could be answered with the saved copy. It now fails like any call of a
  removed player.
- **A purchase interrupted by a sign-out, or by a sign-in that expired, waited for the next launch.** It is now sent again at the
  player's next sign-in, and no longer reported through `PurchaseNotDelivered`.
- **A purchase sent while another player was signed in waited for the next launch.** Flock refuses it as another player's; it is now
  sent again when its buyer signs in.
- **With the offline cache off, a paid purchase of an item since taken out of the shops was never delivered.** The products a store
  sold are now remembered whatever `EnableOfflineCache` says.
- Disposing `FlockStore` and connecting again no longer sends the same unfinished purchases twice in a launch. One still being sent is
  finished and reported by the new connection.
- `RestoreAsync` no longer sends a purchase that is already being sent. It waits for it and lists it, and two restores at once do the same.
  Cancelling a restore ends its wait at once; the purchase it was sending is still delivered.
- `CheckSetupAsync` no longer passes a server that accepts a made-up purchase; `ServerProblem` says so.
- `GetOwnedItemCountsAsync` and `OwnsAsync` could count two players' items together when the player changed between two pages. They now
  end as cancelled. An entry a new purchase moved onto a second page is counted once.
- A shop or item read already on its way when an item was refused as not for sale could put the old copy back in the cache.
- A wallet or player data answer the server dates before the one already kept no longer replaces it in the cache.
- A purchase with no answer, or cancelled after it was sent, is no longer recorded as a failed purchase in analytics: it may have
  gone through.
- A shop item costs real money only when the server says exactly `true`, and a store product id that is not text is left out instead of
  failing the item's read.

## [1.112.2]

### Fixed

- **An older save sent again after a failure could overwrite a newer one.** A player's saves (`UpdatePlayerDataAsync`,
  `UpdatePlayerDataFieldAsync`, `UnlockAchievementAsync`) now go out one at a time: each waits until the one before it is done,
  its retries included. A save that was refused or cancelled does not hold back the next. One still waiting when the player signs out
  or signs in again is not sent and ends as cancelled. One made offline, or still waiting when
  the connection drops, is saved on the device at once and sent after the one before it.
- A save waiting to be sent again no longer goes out with the next player's sign-in when the player changes. It ends as cancelled,
  or stays queued for its own player when it came from the queue.
- `UnlockAchievementAsync` and `AddGameFundsAsync` send nothing, and end as cancelled, when the player signs out or changes while the
  player's record is being read. They could go out with the next player's sign-in.
- Queued saves whose sending stopped while their player signed in again are sent by themselves. They waited for the next save, focus or
  reconnect.
- A save sent again sends what the game passed when it called, not what the game changed it to since.
- A queued save's text that looks like a date is sent as the game wrote it. It was rewritten in another date format.

## [1.112.1]

### Fixed

- **An analytics request waiting to be sent again still went out after the player withdrew consent or their local data was
  erased.** `SetConsent(false)` and `EraseLocalAnalyticsData()` stopped later sends, but not a request the server had just failed to
  answer: it was sent again a moment later. Both now stop it, for events, logs, session ends and session registrations. Erasing
  leaves a running session going, so its registration is still sent. `RecordTransactionAsync` is unchanged: consent does not gate it.
- **The purchase records `Shop.PurchaseAsync` makes by itself were sent without consent**, with the player's id. They are now
  not sent without it, then or later, and one still being sent stops when it is withdrawn or the local data erased. The purchase itself is unaffected.
- A session's registration still waiting to be sent again now stops when the session ends. The queued session end registers the
  session itself. With **Persist Session On Disk** off there is no queued end, and the registration of a session that ends
  first is not sent again; until now it was, and the session stayed open on the server.
- **A session could start and register after consent was withdrawn**, when the player withdrew it while `StartSessionAsync` was
  still sending the previous session's end.
- An exception thrown without consent was reported when consent was given before the next frame.
- `EraseLocalAnalyticsData()` left a few records behind: what ended launches left before anyone signed in (a crash marker, an open
  session), a session end the queue could not save, launch events waiting for a sign-in, and exceptions captured but not yet
  reported. It now erases them too.
- `OnConsentChanged(false)` is now raised once the running session is discarded. A handler that ended the session had its end
  queued, and sent when consent came back.
- **A call cancelled while it was renewing the player's sign-in could sign the player out later.** The renewal was cancelled with
  it, so the new tokens the server had already given out were lost. The call still ends at once; the new tokens are now kept.
- A session started right after consent was withdrawn and given again is registered at once, not at the next heartbeat. One that
  was starting when the player signed out no longer starts.
- A game that starts a session in its `OnSessionEnded` handler no longer has one left open after the player signs out.

## [1.112.0]

### Added

- **Netcode for GameObjects 3.x.** `StartNetcodeAsync` and the multiplayer samples now work with it, on Unity 6000.7. Until now
  Flock's netcode support was left out of a project on 3.x, so a game calling it did not compile. Checked on 6000.7.1f1 with
  Netcode 3.2.1. Its hybrid mode is not supported: with a `GhostObject` on a network prefab or the player prefab the start ends
  as `CouldNotStart`, with a warning that says so.
- `FlockNetcodeRefusedReason.OtherNetcodeVersion` (`other_netcode_version`): the host refused a player because one of the two games
  runs Netcode for GameObjects 3.x and the other 2.x. Netcode itself lets the two connect, and the player then stays stuck,
  unable to read the host's scenes. A 2.x host on a Flock SDK before 1.112.0 refuses a player on 3.x with `no_join_token`.

### Fixed

- **Two of the SDK's multiplayer connections on one device could, rarely, be given the same port** on Android and Linux.
  One of them then heard nothing: a relay did not open, or a relayed player's packets went to another player's connection. Each
  connection now keeps its port to itself.

## [1.111.1]

### Fixed

- **Saves and events waiting on the device were dropped by a build with another game's version.** When the Game Version ID
  belongs to another game than the API key, the server refuses every request with `game_version.game_version_not_found`, and the
  SDK took that as a refusal of what was sent. Queued player data writes, analytics events, logs and session ends now stay on the
  device and are sent once the build has the right version: such a refusal spends none of a queued write's 50 tries.
- `Notification.CancelAllScheduledAsync` no longer takes that same refusal for "already cancelled": it throws it, and the
  notifications this install scheduled stay listed.
- The fix given for `game_version.game_version_not_found` now also names a version of another game than the API key.

## [1.111.0]

Released together with the Protokite Playtest package, whose Arabic panels were checked on Unity 6000.6.

### Added

- **Matching by region and skill.** `FlockMatchmakingOptions` takes `Region`, `Skill` and `Pings` for a queue whose rules match
  players by them, and `Members` for a party's members with values of their own. Only what is set is sent, and a value out of
  range is refused before sending. Until now every search in such a queue was refused with `MatchmakingSearchInputRequired`.

### Fixed

- **A wrong or missing API key signed players out for good.** When the server refused the game's API key, the SDK took it as
  the player's sign-in having ended: it asked for a new token, was refused for the same key, and deleted the saved sign-in, so
  it stayed lost after the server accepted the key again. A refusal about the API key (`game.invalid_api_key`, `game.missing_api_key`) is
  now returned as it is, with no token refresh, and never ends a sign-in; nor does a 403 answering a refresh, which the Flock
  server does not send there (a proxy or a firewall does). The next refresh works once the cause is fixed. A sign-in still
  ends when the server refuses the refresh token itself.
- A player data write queued offline stays queued while the server refuses the API key, and is sent once the key works.
- The failure of `Authentication.RefreshTokenAsync()` said to sign the player in again even when the sign-in was kept. It now says
  the player is still signed in and to fix the cause logged before it. The warning of a session restore whose refresh failed no
  longer blames a missing answer from the server for every cause.

## [1.110.1]

Released together with the Protokite Playtest package's fixes for Unity 6.5 and newer.

### Fixed

- The SDK's netcode support did not compile on Unity 6.5 or newer in a project with Netcode for GameObjects 2.x (seen
  on 6000.6.7f1). From Unity 6.5 Unity Transport is built into the editor and numbered 6.x (6.6.0 on Unity 6000.6), a
  number the SDK took for Unity Transport 1.x, so it named 1.x's `NetworkEndPoint`. Unity Transport 2.0.0 or newer is
  now read as the 2.x API whatever its number. Until you update, adding `FLOCK_UNITY_TRANSPORT_2` to **Project
  Settings > Player > Scripting Define Symbols** has the same effect.

## [1.110.0]

Released together with the Protokite Playtest package's choice of when the session timer starts and its panels in Arabic,
the phone's question about upload networks among them.

### Fixed

- A sign-in refresh that could not reach the server after its client was shut down, signed out or switched player logged
  "Token refresh failed" as an error into whatever ran next; a sign-in that has ended now reports nothing, as a refusal
  answered after it already did.

## [1.109.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest package's one look for its
panels and its session timer.

## [1.108.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest package's session length setting,
its on-screen session timer and its session-ended screen.

## [1.107.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest package's calls to start and end
a playtest session and recording, and its upload status event.

## [1.106.0]

### Added

- **Local players: several players signed in at once on one machine**, for couch and booth games.
  `FlockClient.Instance.AddLocalPlayer()` returns a `FlockLocalPlayer` with its own `Authentication`, `Player`, `Commands` and
  `Leaderboard`, over a sign-in of its own kept in memory only, so one player signing in never changes who another's calls act
  for. Until now a game signing two players in turn could have the first player's "my data" read sent after the second
  sign-in, and the first player's score written to the second player's row. A local player's sign-ins are raised on its own
  `OnAuthenticated`, `OnTokenRefreshed`, `OnAuthExpired`, `OnLoggedOut`, `OnAccountLinked` and `OnAccountUnlinked`, not on
  `FlockEvents`, and analytics stays with the main player.
- **`FlockClient.Instance.RemoveLocalPlayer(player)`** signs the player out on this machine and ends them: every later call
  through them, a retry waiting to go out and a sign-in answered afterwards included, throws a `FlockAuthException` saying so,
  with a fix naming `AddLocalPlayer` (a board's configuration or a player template already read is still answered from memory). `FlockClient.Shutdown()` ends every local player, and their calls then say Flock was shut down.
- **A local sign-in as a player already signed in on this machine is refused** with `FlockErrorCode.FlockPlayerAlreadySignedIn`
  (`flock.player_already_signed_in`) and its fix. The server keeps one sign-in per player, so the sign-in already here is
  handed the new tokens and keeps working. The other way round, the main player signing in as a player a local player holds goes
  through and ends that local player, whose later calls say so, with a fix.

## [1.105.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest package's shorter consent
question and its "What's collected?" pop-up.

## [1.104.0]

### Added

- **The SDK records a `session_end` gameplay event when a session ends** (category `session`), so a custom dashboard can chart
  sessions by how they ended: `reason` (`quit`, `timeout`, `sign_out`, `player_changed`, `restarted`, `ended_by_the_game`, or
  `unexpected_exit` for a session a launch left open, recorded at the next launch), `duration_seconds`, `screens_viewed` and
  `is_bounce`. It is queued and sent like the game's own `TrackEvent` events, needs consent, and is credited to the player
  whose session it was. Until now the SDK recorded no gameplay event of its own. `TrackEvent("session_end")` is refused with
  a warning, as `session_started` is, so a game's own event of that name does not count each session twice; give it another
  name.

- **Default events and parameters.** The SDK also records `app_open` (each start, or when consent is given later in it), `first_launch` (once for each game on a device), `app_update`
  (`previous_app_version`, a start on another app version), `screen_view` (`screen_name`, each `RecordScreenView`; screen
  views were only counted before) and
  `store_purchase` (`outcome` cancelled, failed or deferred in the store's own dialog; `store`, `item_id`, `product_id`), and
  `session_end` also carries `session_number`, `is_first_session`, `pause_count`, `average_fps` and `min_fps`. Every analytics
  event, the game's own included, carries `flock_platform`, `flock_os`, `flock_device_model`, `flock_app_version`,
  `flock_sdk_version`, `flock_language` and, during a session, `flock_session_number`; a property the game set keeps its value.
  **Analytics Send Default Events** (`FlockAnalyticsConfig.SendDefaultEvents`, on by default) turns the SDK's own events off;
  `TrackEvent` refuses their names.

- **Typed calls for the tracking plan's common events** on `Analytics`: `TrackLevelStart`, `TrackLevelComplete`,
  `TrackLevelFail`, `TrackCheckpoint`, `TrackTutorialStep`, `TrackSettingsChange`, `TrackMatchStart` and
  `TrackMatchComplete`, sending `level_start`, `level_complete`, `level_fail`, `checkpoint_start`, `tutorial_step`,
  `settings_change`, `match_start` and `match_complete` with the plan's property names. Every argument is optional and one
  left out is not sent; `extraProperties` adds more, a named argument winning over the same key. `FlockMatchResult` holds
  `Win`, `Loss` and `Draw`. Each is a `TrackEvent` underneath, so Send Default Events does not turn them off.

### Fixed

- **A session a launch left open (a crash, or the system closing the app) is judged for bounce** when the next launch ends it;
  it always reached the server as not a bounce. Its saved record is written again once the session outlasts Analytics Bounce
  Threshold, so a crash a little later is not taken for a bounce.
- **A session no longer starts for a sign-in that ended while the SDK was reporting earlier launches** (it logged "Player must
  be authenticated for analytics" and ran a session nobody owned).
- **A session end the session-end queue could not save is sent before the next session starts**: the next session's record
  replaced the one it was kept in, so it never reached the server.
- **A session's length reaches the server rounded to whole seconds**, not cut: 0.9 s was sent as 0.
- **A session registered from the session-end queue is not registered a second time** when ending it then fails and is
  retried: the server id was never written into the queued record while it was being sent, so each retry opened another
  session on the server.
- **A stay in the background of exactly Analytics Session Timeout seconds ends the session**, as the setting says; it needed
  longer.
- **A screen view with no name is not counted** in the session's screens, and a warning says why.

## [1.103.0]

### Fixed

- **A web checkout whose read stopped before it ended no longer reads as a known outcome.** A read the server refused for good
  (a 401 that renewing the sign-in did not fix, a proxy's 403, any other refusal) ended `Shop.PurchaseAsync` with the read's own
  failure, and the checkout was counted as ended, while the player could still pay its page. The call now ends with a
  `FlockException` with `OutcomeUnknown` set (the read's code and status kept, its failure the inner exception), whose fix says to
  read `Shop.GetPurchasesAsync(PurchaseResultStatuses.Pending)` or call `FlockStore.RestoreAsync` before offering the item again,
  and a restore or the next sign-in reads the checkout again. A checkout this client opened that the server still does not know
  30 seconds later says Flock did not keep it, so the player should not pay on that page and should buy again.
- **A web checkout's purchase in a status this SDK does not know is read again.** Every status other than pending or paid ended
  the purchase as "nothing was bought"; it now ends only when paid, failed, expired or refunded (refunded with the reason
  `Unknown`, as before), since the server can add statuses.
- **`Shop.GetPurchaseAsync` refuses an answer about another purchase than the one asked for** (`FlockSerializationException`,
  ids compared letter for letter), so a web checkout reads its purchase again rather than reporting another one as paid.
- **The texts no longer promise that a web checkout paid after its wait ended is reported at the next sign-in or connect.** The
  sign-in's search lists only the checkouts still open, so one paid meanwhile, or after `FlockStore.Dispose`, is delivered by
  Flock without `PurchaseCompleted`. The cancellations of a sign-out and of `Dispose` (which now carries a message too), the
  `FlockStore` documentation and the shop guide say to refresh the wallet and inventory after each sign-in, or read
  `Shop.GetPurchasesAsync(PurchaseResultStatuses.Paid)`.
- **A second sign-in event for the same sign-in (a session restore after connecting) no longer forgets which checkouts ended**,
  so a list of open checkouts answered before one was paid cannot read and report it again; the list is forgotten only when the
  sign-in changes.
- **`FlockStoreOptions.CheckEvery` set to `TimeSpan.MaxValue`, or too long for the client's clock to count to, reads every 3
  seconds.** It read at once or never, or failed the purchase after its checkout opened.

### Added

- **`Authentication.ThisDeviceId`: a device id the SDK keeps.** Made once and kept in the SDK's saved files
  (`persistentDataPath/Flock/device_id.txt`, browser storage on WebGL) the first time it is needed, so a game no longer makes
  and saves one itself; a new one comes after a reinstall, clearing the app's data or deleting the file (on WebGL, clearing
  the site's data, a private window or another page address). `LoginWithDeviceAsync`, `RegisterWithDeviceAsync` and `LinkDeviceAsync` take the id as an optional first
  parameter: leave it out to use `ThisDeviceId`, or pass an id of your own, sent as it is (an empty string is not the same as
  leaving it out: the sign-in and registration calls send it and the server refuses it; `LinkDeviceAsync` refuses it before
  sending). **A game that already signs players
  in with an id of its own must keep passing it**, or those players get a new account. The samples now use the kept id.

### Changed

- **Config reads give a signed-in player the values Flock resolves for them.** With a player signed in, a config read (the
  generated `GetXxxAsync()` accessors) of a gameplay or feature config returns the newest patch with the overrides of the
  segments the player is in and the player's own overrides (other configs read as before), held for the sign-in once the
  server answers (with no answer, the player's saved or the game-wide values, and the player's read again after 30 seconds)
  and kept per player for offline with the offline cache on. With nobody signed in the values are the game-wide ones, as
  before, so a game that reads config before sign-in reads it again after. When the server has no Game Version for the read
  (the build sends none and none is recorded for the player), the values are the game-wide ones, with one warning saying so.
- **`FlockFundId` lists game currencies only.** A real-money item's currency (USD, SAR) became a member, so
  `AddGameFundsAsync(FlockFundId.USD, …)` compiled for a currency no wallet holds; the next Sync Schemas leaves those out. The
  Code Generation tab's drift check now notices an item becoming real money, so a project whose fund ids went stale is asked to
  sync once; a catalog with no real-money item keeps its hash.
- **Flock > Settings > Advanced Settings has an Offline Cache card** with **Enable Offline Cache** and **Offline Cache
  Directory**, beside Asset Cache. They were only in the FlockConfig asset's Inspector, so a game started by Auto-Initialize On
  Load could not find the switch the WebGL notes ask it to turn off.
- **The Advanced Settings tab shows every setting's name in full.** Its label column was Unity's default 150 points, which cut
  names such as "Analytics Require Explicit Consent" short; it is 260 points there now.
- **The Quick Start sample registers a device on its first launch.** It only logged in, so its first press on a new device
  failed with `player.invalid_login_credentials`; it now logs in and, on that code, registers the device, as the Shop and
  Multiplayer samples do. The Quick Start and Multiplayer samples' "not initialized" text and the in-editor Getting Started
  guide name the window's real buttons (**Add to Scene**, **Sync Schemas**, the **Code Generation** tab), say no bootstrap is
  needed while Auto-Initialize On Load is on, and the guide's sign-in registers a new device.

### Documentation

- **Every C# example compiles against this version.** Each block of the README, `Docs~/` and the sample READMEs is compiled
  against the package in a Unity project (as are the docs site's Unity examples); every block has its `using` lines, explicit
  types and no names it does not define. Generated names come from one example catalog.
- **Sign-in examples register a new device.** The README's Quick Start and the authentication guide log in and register on
  `PlayerInvalidLoginCredentials`, using the device id the SDK keeps (`Authentication.ThisDeviceId`).
- **Editor steps show the editor.** Screenshots of the Configuration, Code Generation and Advanced Settings tabs (taken from
  the editor, with a placeholder key); labels as the window draws them (**Game Name**, not "Game ID"; **Add to Scene**;
  **Sync Schemas**; **Generated Code Path**).
- **Corrected:** the ban example (`GetBanAsync` never returns null: read `IsBanned`), the asset cache folder
  (`persistentDataPath/Flock/flock_assets`), the analytics transaction defaults and what revoking consent does, which events are
  replayed to a late subscriber (only `OnInitialized` and `OnInitializationFailed`), how `FlockFundId` members are named, what
  `RefreshTokenAsync` does with no saved sign-in, and the WebGL advice (untick Enable Asset Cache and Enable Offline Cache in
  Advanced Settings).

## [1.102.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest package's Powered by Qwacks mark on the
feedback form.

## [1.101.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest package's footer logo on the feedback form.

## [1.100.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest package's logos of the game's own on the feedback
form.

## [1.99.0]

### Fixed

- **A renewal of the player's sign-in answered after `FlockClient.Shutdown()` saves its new tokens for the next `Create`.** The
  server keeps one refresh token per player and replaces it on every renewal, so the refresh token left saved was no longer
  taken, and the player the next `Create` restored was signed out at their next renewal. The new tokens are saved only while
  the saved sign-in is still that player's and holds the refresh token the renewal sent, so a sign-out or another sign-in since
  is left alone; the client that shut down keeps nothing and raises no event.
- **A renewal refused because another start of Flock, or another run of the game sharing the saved sign-in, renewed it first no
  longer signs the player out.** When the saved sign-in is the same player's with a newer refresh token, the sign-in carries on
  with it (`OnTokenRefreshed` is raised, and the sign-in is the same one); when its access token has run out, it is renewed once
  more with that refresh token. A saved sign-in is taken once a renewal, and one of another player, or one with no refresh
  token, is never taken.
- **Flock started again while a renewal was waiting for its answer no longer sends the same refresh token twice.** The next
  `Create` restores the same saved sign-in, and when its access token had run out it renewed with the refresh token the
  renewal on its way had sent; the server could grant both or refuse the second, leaving the player signed out. A renewal now
  waits for the answer to one sent with the same refresh token, takes the sign-in that answer saved, and sends its own only
  when nothing new was saved.
- **A sign-in answered after `FlockClient.Shutdown()` is no longer kept.** It replaced the saved sign-in the next `Create`
  restores and raised `OnAuthenticated` to the next client's listeners. The login now fails with a `FlockException` saying
  Flock was shut down before the server answered, with its fix; nothing is saved and nothing is raised.
- **A client that has shut down announces nothing to the next one's listeners**: a session restore that finishes after
  `FlockClient.Shutdown()` raises no `OnSessionRestored` and leaves `FlockClient.IsRestoringSession` to the next client's own
  restore (a shutdown ends the restore it was running), and a link or unlink answered after it raises no `OnAccountLinked` or
  `OnAccountUnlinked`; its call still returns the server's answer.

## [1.98.0]

Web checkout, and one way to pay real money on every platform: `FlockStore` pays through the store on a phone and through the
game's web payment gateway (Stripe, Tap or Moyasar) on Windows, macOS, Linux and WebGL, with the same calls everywhere.

### Added

- **Web checkout through `FlockStore`**: on a build target with no phone store, `FlockStore.ConnectAsync()` connects the game's
  web gateway, and `Shop.PurchaseAsync(shopItemId)` buys a real-money item through it: it opens a checkout, opens the gateway's
  payment page in the browser and waits until the purchase is paid (returned like any purchase), or failed or expired
  (`FlockStoreException` with `PaymentDeclined` or `Expired`; nothing is charged). `PurchaseCompleted` is raised once for every
  paid checkout: the call's own, one whose wait the game cancelled, and one found open at the player's next sign-in after a
  restart. A wait ends with the sign-in it began under, and with Flock shutting down.
- **`FlockStoreOptions`**: `PaymentProvider` (a store or a gateway; null for the build target's own), and for a web checkout the
  browser's return and cancel addresses, how often a checkout is read (3 seconds) and how the page opens (for a WebGL button,
  where a browser may block a tab opened after an answer from the network). **`FlockStore.IsWebCheckout`**, and
  **`FlockStoreSetupCheck.NotChecked`**: on a web checkout only a checkout shows whether a gateway is connected.
- **`Shop.StartCheckoutAsync`, `Shop.GetPurchaseAsync` and `Shop.GetPurchasesAsync`**, for a game that runs its own checkout flow:
  open a checkout (`FlockCheckout`: the purchase id, the gateway, the payment page, when it expires), read one of the signed-in
  player's purchases (`PlayerPurchase`), and list them by status. A checkout is never sent again after an answer that did not come,
  so it never opens twice.
- **`FlockErrorCode.ShopInvalidPurchaseStatus`** (`shop.invalid_purchase_status`): purchases listed by a status the server does not
  have; and **`FlockStoreFailureReasons.Expired`**.

### Changed

- **`FlockStore` is in the core package** and connects with `FlockStore.ConnectAsync(FlockStoreOptions)` (was
  `ConnectAsync(string store)`). With nothing named (null or empty) it pays the build target's way: Google Play on Android and
  the App Store on iOS, tvOS and visionOS, through Unity IAP 5, and a web checkout everywhere else, macOS included (a Mac App
  Store build names `PaymentProviders.AppleAppStore`). In the editor the build target decides, so with Unity IAP 5 installed an
  Android project's Play button uses Unity IAP's fake store. A store without Unity IAP 5 installed is refused with what to install, never sent to a web page. Its members mean
  the same on every platform: `GetPrice` is the item's own price through a web checkout (in its currency's digits, so 799 SAR
  reads `SAR 7.99`), `RestoreAsync` reads the open checkouts again, and `PurchaseNotDelivered` is never raised there.
- `FlockStoreException` and `FlockStoreFailureReasons` are in the core package now, so a store and a web checkout fail the same way;
  the namespace is unchanged.
- The fixes for `ShopRealCurrencyNeedsCheckout`, `ShopNotARealCurrencyItem` and `ShopWebhookProviderUnknown` name the SDK's web
  checkout calls and `FlockStoreOptions.PaymentProvider`; a real-money purchase with nothing connected says to connect
  `FlockStore`.
- The shop sample sells real-money items on every build target, with Restore purchases on a phone.
- The fix for `PaymentProviderCheckoutFailed` also names a price below the smallest amount the gateway charges (Stripe answers
  `amount_too_small`): raise the item's price.

### Fixed

- A checkout this game just opened that reads as not found is read again for up to 30 seconds: the server can save a new checkout
  a moment after answering, and the wait no longer ends with `ShopPurchaseNotFound` while the checkout is open.
- A session an earlier launch left unended, registered as its end is sent, is ended again for a few seconds when it reads as not
  found: the server saves a new session a moment after answering (184 ms measured on a phone), and its end was dropped, leaving the
  session open on the server.
- A wallet purchase whose first attempt got no answer now ends with `OutcomeUnknown` when a later attempt fails without saying
  whether anything was bought (too many requests, a sign-in that could not be refreshed, a sign-out before it was sent again): it may have been made,
  so the game reads the wallet before offering it again. A money call that fails in a way the SDK does not recognise is marked
  the same way.
- A money call cancelled by the game's token drops the cached wallet, so the next read asks the server; cancelled after an attempt
  that got no answer, it ends with that attempt's failure and `OutcomeUnknown`, never as a plain cancel.
- A wallet purchase refused (not enough currency, not for sale) after an attempt that got no answer is not `OutcomeUnknown`: the
  server checks the purchase's key first, so a refusal means nothing was bought.
- A store purchase whose player signed out or changed while the item was read buys nothing; one cancelled before the store's
  dialog opens never opens it; and its wait ends, cancelled, when the player signs out or Flock shuts down (the store's purchase,
  once paid, is delivered to the player who bought it at a later sign-in, or through Restore). Restore stops once its player signs
  out or changes.
- A player-data read cancelled before it was sent no longer stands in for every later read of that player.
- A player-data read already on its way when a purchase, consume or grant answered no longer puts the older wallet back in the
  cache.
- An offline write sent to the server no longer hides the writes still queued behind it from the cached data.

## [1.97.0]

The store release check: every player build, both install paths, codegen and the upgrade from 1.89.2, measured, with what it found.

### Changed

- **`FlockProviderBase`'s two helpers from 1.96.0 are no longer public API.** `MarkOutcomeUnknown` and `ForgetThePlayersData` were
  `protected` on a public base class, so a game could see and call them; they are now for the SDK's own providers only. No call
  a game makes changed.
- **A declined card on Google Play now gets the right fix.** Google Play answers a payment it could not charge the same way as
  purchases being unavailable, so it reaches the game as `FlockStoreFailureReasons.StoreUnavailable`, whose fix said only to
  check the device is online. The fix now also names the payment method, and the reason's description says so;
  `PaymentDeclined` comes from the App Store. The shop sample's line says the same. Measured with Google's declining test card.
- **Restore delivers a purchase Flock could not be reached for earlier in the same launch.** A store's unfinished purchase is
  sent to Flock once a launch, so after a failed send `RestoreAsync` skipped it until the next launch, though a one-time
  item's `AlreadyOwned` fix tells the game to restore. Restore now sends each such purchase again (one still being sent is
  left to its send, so it is never sent twice); it is finished once delivered and reported through `PurchaseCompleted`.
  Measured on a phone: paid while Flock was unreachable, Google's "already owned", then Restore.
- **`GamePatchGameConfigNotFound`'s fix names the cause a game meets**: a config id no config of the game has (another game's, or
  deleted), with codegen to sync; it said the patch pointed at a deleted config, which only the dashboard's patch editing meets.

### Documentation

- The shop guide says Android needs **Minimum API Level** 23 or higher with Unity IAP 5: its Google Play Billing library needs it,
  and a Unity 2021.3 project starts at 22, so its build stops at Gradle's manifest merge.

### Notes

- Measured for this release, the SDK installed from its GitHub address: Windows (Mono and IL2CPP), Android (IL2CPP) and WebGL
  players build on Unity 6000.3 and Windows and Android on 2021.3, and each Windows player and the WebGL page passes a 16-step run
  of the shop's purchase paths against a Flock backend; both `.unitypackage`s import and compile on both versions.
- A write a 1.89.2 game queued offline, saved without the overlay 1.96.0 added, still sends after the update, and reads before it
  show the server's value.
- Google Play sandbox purchases on an Android phone, from Play's internal testing: a currency pack, a consumable bought and used,
  a cancel, a declined card, a slow card approved minutes later, a payment Flock could not be reached for (delivered once at the
  next launch), an item switched off after the store connected (refused before Google's sheet) and an unfinished purchase of it
  (still delivered), and restore after the app's data was cleared.
- Production: the purchase paths' run in Windows players (Mono and IL2CPP), and the release's live checks (player data, a write
  queued offline, an event, a config), against a test game; the tests ship as `FlockReleaseLiveTests`, run by hand.

## [1.96.0]

Documentation for buying, with an example for every situation, the fix it found, the fixes a search for its kind found, and
items switched off in the dashboard, which the server now leaves out of players' shops.

### Added

- **`FlockErrorCode.ShopItemNotForSale`** (`shop.item_not_for_sale`): the item, or its shop, is set to Inactive in the Flock
  dashboard, so it is not sold and nothing was bought. A newer server sends it for a wallet purchase; the store connection sends
  it too, before the store takes any payment.

### Fixed

- **After a purchase, consume, fund grant or store redemption whose outcome is unknown, the next wallet read asks the server.**
  Reading the wallet again is what such a failure tells a game to do, and it answered with the cached balance from before the
  call. The SDK now drops its cached copy of the player's data whenever it sets `OutcomeUnknown`.
- **A player-data read sent before that copy was dropped is no longer kept** when it answers late: it may hold data from before
  the change. Its caller still gets its answer.
- **A write waiting to be sent offline still shows after the cached copy is dropped.** A read made after an unknown outcome,
  `ClearCache` or a new launch asked the server, which has not had the write yet, and showed the value from before it.
  Writes still queued are now laid over every fresh read, on the row they were written to.
- **An achievement unlocked offline shows as unlocked at once**, as the server marks it: the time now, and an achievement
  unlocked earlier keeps its time. It used to read as locked until the unlock was sent.
- **A purchase refused for not enough of the item's currency, or none of it, drops the cached wallet**, so the read its fix asks
  for shows the server's balance (spent on another device, say) instead of the cached one.
- **A real-money item switched off in the dashboard is no longer sold by a game that read the shop before.** `PurchaseAsync`
  checks with the server just before the store's dialog and refuses with `ShopItemNotForSale`; the store never charges.
  A not-for-sale refusal, wallet or store, drops the cached shops, so reading them again shows the item gone.
- **A purchase paid for and not delivered is still delivered after its item is switched off** (set to Inactive in the
  dashboard). The store connection keeps the products it sold (per game, with the offline cache on), so the store hands
  such a purchase back at the next launch and Flock delivers it; restoring delivers it too. One whose item was deleted is
  reported through `PurchaseNotDelivered` instead of being left silently.
- **Not finding a shop names its other cause:** a shop set to Inactive also answers `ShopShopNotFound` (and `GetItemsByShopAsync`
  `ShopItemShopNotFound`), and their fixes now say so.

### Changed

- The shop guide opens with a table of every situation and the call for it.

## [1.95.0]

One purchase call for every item, and plain names for the store calls. Everything renamed or removed here was new in 1.93.0
or 1.94.0, neither of which shipped.

### Added

- **`Shop.PurchaseAsync(shopItemId)` buys any item**: from the wallet when it costs a game currency, through the store when it
  costs real money, once `FlockStore.ConnectAsync` has connected it. With no store connected a real-money item is refused
  before anything is sent, saying to connect one. A store purchase still waiting for its payment answers with `Status`
  `pending`.
- **`FlockException.OutcomeUnknown`**: true when a purchase, consume, fund grant or store redemption failed with no answer
  saying whether it was done (no answer, a server error naming no cause, an answer that could not be read). Read the wallet and
  inventory before offering it again. False for a refusal and for every read.
- **`Shop.ConsumeOneAsync(shopItemId)`**: uses the first unused entry of a shop item the player holds; one used meanwhile on
  another device is passed over, any other failure stops, and a player holding none is refused before anything is used.
- **`PurchaseResult.Balances`** and **`ConsumeResult.Balances`**: the wallet after the call as a `FlockWallet`, or null when no
  currency moved.
- **`FlockStoreException`**, thrown when the store did not take the payment (nothing was charged); its `Reason` is one of
  `FlockStoreFailureReasons`, `Cancelled` included.
- In the generated code, **`ConsumeOneAsync(FlockShopItemId)`** and a public **`ShopItemId()`** for the calls that take an id.

### Changed

- **`FlockStorePurchases` is `FlockStore`**, and its purchase goes through `Shop.PurchaseAsync`: `BuyAsync` and
  `FlockStorePurchase` / `FlockStorePurchaseOutcome` are gone. `Store` is `PaymentProvider`, `GetStorePrice` is `GetPrice`,
  `PurchaseDelivered` is `PurchaseCompleted` (now raised for every real-money purchase Flock delivers, the ones the call answers
  included, with the item and the result), `PurchaseNeedsAttention` is `PurchaseNotDelivered` (raised for every paid purchase
  Flock did not deliver) with `FlockUndeliveredPurchase`, `FlockStoreRestore.Restored` lists the items and `Problems` is
  `NotDelivered`, and `FlockStoreSetupCheck` reads `NotFoundInTheStore`, `MissingProductId`, `ServerCanCheckPurchases`,
  `ServerProblem` and `IsReady`.
- **Codegen puts every item back in `FlockShopItemId`**: `FlockStoreItemId` and its assembly are gone, and a sync removes the
  `Shops/StoreItems/` folder 1.94.0 wrote. Sync again after upgrading.
- **`Shop.PurchaseAsync(shopItemId, playerId)` is obsolete**: a purchase is for the signed-in player, and the server refuses any
  other id. It still sends the player it names, from the wallet only.
- **`ConsumeAsync` refuses a 2xx that names no inventory entry** (`FlockSerializationException`, with `OutcomeUnknown` set), as a
  purchase does.
- The shop sample buys through the one call and uses a consumable it holds ("Use").
- `ShopItemTypes.Standard` and the shop guide say that only a store sells a standard item once: the wallet sells it again, so
  check `GetOwnedItemCountsAsync` before offering a wallet one.
- The errors guide's money section says which calls are sent again, which never are, and what `OutcomeUnknown` means.


## [1.94.0]

Samples and testing. A shop sample, and the calls a shop screen needs: the store's price, the wallet, what the player owns, a
restore, a setup check, the store's reason as a value, and wallet purchases that are safe to send again.

### Added

- **The shop sample**, `Samples/Shop` (`FlockShopSample`): every shop item with its price (the store's own for a real-money
  item), what the player owns, wallet items the player cannot pay for greyed out, every outcome in plain words, and Restore
  purchases and Check store setup. Real-money items need Unity IAP 5; without it the sample sells the game-currency items. It
  leaves a package with the shop.
- **`Player.GetWalletAsync()`** and **`FlockWallet`**: the signed-in player's balances by currency code (`GameCurrencies`,
  `RealCurrencies`, `BalanceOf`, `Holds`), and `CanAfford(item)` for an item paid from the wallet. `FlockWallet.From(wallet)`
  reads a purchase's `Wallet`.
- **`Shop.GetOwnedItemCountsAsync()`** and **`Shop.OwnsAsync(shopItemId)`**: how many unused inventory entries of each item the
  player holds, from every page; used and refunded entries do not count. `PlayerInventoryStatuses` names the statuses.
- **`FlockStorePurchases.GetStorePrice(shopItemId)`**: the price the store shows this player (text, amount, currency code), or
  null when the store did not find the product.
- **`FlockStorePurchases.RestoreAsync()`**: has Flock deliver the one-time purchases this store account owns; a purchase Flock
  delivered before is answered with what it granted then, and grants nothing more.
- **`FlockStorePurchases.CheckSetupAsync()`**: which real-money items the store did not find or have no product id for this
  store, and whether Flock's server can ask the store about purchases with the game's keys. It buys nothing.
- **`FlockStorePurchase.StoreFailureReason`**, one of `FlockStoreFailureReasons`, so a game tells a declined payment from an
  item already owned or a store that is down without reading the store's words.
- **`FlockStoreItemId`** in the generated code: real-money items get an enum of their own, with `BuyAsync` and
  `GetStorePrice` taking it, in an assembly compiled only with Unity IAP 5.
- **`FlockErrorCode.ShopIdempotencyKeyReused`**, with its fix.

### Changed

- **`Shop.PurchaseAsync` is sent again after an answer that never came** (a dropped connection, a timeout, a server error),
  with the key every attempt of the call carries (`idempotency_key`): the server answers a repeat with the first purchase, so
  the player pays once. A new call is a new purchase, and a purchase is still never queued offline. This needs a Flock server
  that reads the key: an older one ignores it, and there a purchase sent again can be charged twice.
- **`FlockShopItemId` lists only the items paid from the wallet**; real-money items moved to `FlockStoreItemId`. Sync the
  codegen again after upgrading.


## [1.93.0]

Buying with Unity IAP 5. A game with Unity IAP 5 sells Flock shop items for real money in one call.

### Added

- **`FlockStorePurchases`**, compiled only when Unity IAP 5 (`com.unity.purchasing` 5.x) is installed and the shop is in the
  package. `ConnectAsync()` connects Unity IAP's store, reads the game's shops and registers each item with a product id for
  this store (a currency pack or consumable as a consumable product, a standard item as a one-time product). `BuyAsync(shopItemId)`
  sets the signed-in player's account token on the store, buys, has Flock redeem the purchase, and finishes it in the store only
  once Flock delivered; it ends `Delivered`, `Pending` (slow payment, "Ask to Buy"), `Cancelled` or `Failed` (the store's reason),
  and throws `FlockException` when Flock refuses a paid purchase, which stays unfinished. Purchases left unfinished come back at
  the next launch and are sent once a launch after sign-in (Google's asked for at each sign-in); `PurchaseDelivered` and
  `PurchaseNeedsAttention` report those and pending ones paid later. Store purchases of products no Flock item sells are left to
  the game. One connection a client: a second `ConnectAsync` while one is connected is refused (`Dispose` it first), and a
  connection made before the Flock client was created again no longer acts. Built on Unity IAP 5's order API, tested with its
  fake store on 5.3.1 and 5.4.4, and bought through Google Play on a phone: a currency pack, a standard item and a consumable.
- **`Shop.GetStoreAccountTokenAsync()`**: the value to set on a store purchase for the signed-in player (Apple's
  appAccountToken, Google Play's obfuscated account id), so the server refuses a receipt that is another player's. Read once a
  sign-in.
- **A Unity IAP 4.x recipe**, `Docs~/recipes/FlockUnityIap4Store.cs`, which holds each purchase until Flock delivered it; it
  compiles against Unity IAP 4.15.1.


## [1.92.0]

Store purchase validation. A game that has an App Store or Google Play purchase in hand can have Flock check it with the store
and deliver the item.

### Added

- **`Shop.RedeemStoreReceiptAsync(shopItemId, StoreReceipt)`** redeems a store's purchase for a shop item as the signed-in
  player: the server asks the store itself, checks the product is the item's `StoreProductIds` entry for that store, and
  returns the `PurchaseResult` (what was granted, the inventory entry, the wallet, which is also written into the cached
  player data). Make the receipt with `StoreReceipt.FromAppleAppStore(transactionId)` or
  `StoreReceipt.FromGooglePlay(productId, purchaseToken)`. One store purchase makes one Flock purchase, so it may be sent
  again, unlike a wallet purchase: the SDK re-sends it after an answer that never came or a store that could not be asked,
  and a repeat returns what the first delivered. Finish the purchase in the store library only once this call returns.
  Not queued offline; it throws `FlockAuthException` with nobody signed in; a retry is never sent once the player signs out
  or changes; an id with a space before or after it is refused, not trimmed. A repeat of a receipt since refunded returns
  status `refunded`. It records no analytics transaction: the server records each delivered store purchase as revenue.

### Changed

- **The payment fixes name the call:** "send the same receipt again later with `Shop.RedeemStoreReceiptAsync`";
  `ShopRealCurrencyNeedsCheckout` points at selling the item through a store and redeeming it; `ShopItemNotFound` names it
  among the calls that take a shop item id; and the five setup faults a store purchase can meet after the player has paid
  (`ShopCurrencyTemplateNotFound`, `ShopWalletNotFound`, `ShopMalformedReward`, `ShopPackGrantsNothing`,
  `ShopRewardCurrencyNotHeld`) say the same receipt redeems once the setup is fixed.
- **A 5xx that names one of the game's own settings is not sent again**: `PaymentProviderCredentialsUnreadable` and
  `ShopRealCurrencySettlementUnavailable` stay the same until the studio fixes them.

### Fixed

- **`Shop.PurchaseAsync` no longer reads an answer that names no purchase as paid.** A 2xx without a purchase id (`{}`)
  read as a paid purchase, since `PurchaseResult.Status` defaults to `paid`; it now throws `FlockSerializationException`
  saying to check the inventory and wallet before offering the item again.


## [1.91.0]

Real-money shop items. A game can tell which shop items cost real money and read each one's product id in each store.

### Added

- **`ShopItem.IsRealMoney`**: true when the item's currency is one the game's currency config lists as real money, so the
  item is paid for through a store or a web checkout, never from the wallet (`PurchaseAsync` refuses it with
  `ShopRealCurrencyNeedsCheckout`). It is the server's own answer, sent with the catalog by every shop read; a server that
  does not send it reads false.
- **`ShopItem.StoreProductIds`**: the item's product id in each store, keyed by store name (`PaymentProviders.AppleAppStore`,
  `PaymentProviders.GooglePlay`), exactly as set in the Flock dashboard. Never null: an item with none reads an empty map, and a
  store the SDK does not know yet is kept.
- **`PaymentProviders`** and **`ShopItemTypes`**: the server's names for its stores and payment gateways (`apple_app_store`,
  `google_play`, `stripe`, `tap`, `moyasar`) and for its item kinds (`standard`, `currency_pack`, `consumable`), as string
  constants, since the server can add to either.
- **`FlockErrorCode.MatchmakingSearchInputRequired`** with its fix. Flock's matchmaking can now match by region or skill, and a
  queue given those rules refuses every search that sends neither, as this SDK's do; it read as `Unknown` until now.

### Changed

- **`ShopItem.Price` says its unit**: for a real-money item it is the currency's smallest unit (199 is USD 1.99). A phone
  shows the player the store's own price for the product.
- **`MatchmakingPartyTooLarge`'s fix covers a queue's team size**, which Flock's matchmaking now also checks a party against.


## [1.90.0]

Payment error codes. This version adds no payment call; it makes every code Flock's payment routes send readable.

### Added

- **A `FlockErrorCode` member and a fix in `FlockErrorHints` for every code Flock's payment routes send** (redeeming a store
  receipt, opening a web checkout): `PaymentProviderReceiptInvalid`, `PaymentProviderReceiptProductMismatch`,
  `PaymentProviderProviderNotSupportedHere`, `PaymentProviderProviderNotFound`, `PaymentProviderCredentialsUnreadable`,
  `PaymentProviderCheckoutFailed`, `ShopNotARealCurrencyItem`, `ShopRealCurrencySettlementUnavailable`,
  `ShopWebhookProviderUnknown` and `ShopPurchaseNotFound`. Each read as `Unknown` until now. Several have more than one cause
  that only the server's reason tells apart: a receipt the store does not know, the store refusing the game's own keys and a
  store that is down all answer `PaymentProviderReceiptInvalid`. Each fix covers every cause, quoting the server's own words,
  and `Docs~/errors.md` lists them under "One code, several causes". The tests use the bodies the server sent in a live run,
  and the server's own messages for the causes no live run reached (a store out of reach, a store answer it cannot read, a
  Google payment still pending, a receipt for another product, a provider refusing a checkout, an unknown purchase id).
- **The codes of Flock's payment hardening**, a server change that gives a receipt's causes codes of their own and makes the
  purchase routes act for the signed-in player: `PaymentProviderStoreUnavailable` (the store could not be asked) and
  `PaymentProviderReceiptPending` (Google is still waiting for the payment), whose fix is to send the same receipt again
  later; `PaymentProviderStoreCredentialsRejected` (the store refused the game's own keys, a setting the studio fixes);
  `PaymentProviderReceiptBelongsToAnotherPlayer` (the purchase was started for, or already redeemed by, another player);
  `ShopPlayerMismatch` (a purchase naming another player than the one signed in; leave `playerId` out of
  `Shop.PurchaseAsync`) and `ShopPlayerRequired` (no sign-in and no player).

### Changed

- **Three fixes follow the payment hardening.** `PaymentProviderReceiptInvalid`'s now leads with the causes it keeps (the
  receipt itself, a store answer that could not be read) and still covers the ones an older server sends it for.
  `ShopPurchaseNotFound`'s covers another player's purchase and an unknown status, and
  `PlayerInventoryInventoryEntryNotFound`'s another player's entry, which a server with the hardening answers as not found.

### Fixed

- **`Docs~/errors.md`'s code table lists every member.** It had fallen 15 behind (`GameInvalidApiKey`, `GameMissingApiKey`,
  `MultiplayerSeatMintLimit`, `PlayerExpiredToken`, `PlayerInvalidToken`, `PlayerMissingToken` and the nine `Request*`
  codes); CI now checks each row against the enum.


## [1.89.2]

### Fixed

- **A network that lets only web traffic through reaches Flock's relay in about 5 seconds, not 10.** Flock is adding the relay's
  web ports (UDP 443, TCP 80, TLS 443) beside its usual ones, and with every way 2 seconds apart a player behind such a network
  would wait about 10 seconds for TCP on 80. Another port of the same kind (the same transport, on the same IPv4 or IPv6)
  now starts half a second after one that has not answered; other ways still wait 2 seconds. A network where UDP over IPv4 works
  still opens on the relay's usual port before any web port is tried.


## [1.89.1]

### Fixed

- **A player whose network blocks UDP to Flock's relay now reaches it another way.** Until now the SDK used UDP over IPv4 alone,
  so on a network that drops it hosting or joining through the relay failed with `relay_unreachable` after about 8 seconds. A
  phone hotspot measured for this release dropped UDP over IPv4 and carried everything else. The SDK now tries UDP over IPv4,
  then UDP over IPv6, then TCP and TLS over IPv4, then over IPv6, each way Flock lists (for Flock's relay today: UDP and TCP on
  3478, TLS on 5349). Each next way starts once the one before it has failed or had 2 seconds, so a blocked way costs about 2
  seconds, and a network where UDP over IPv4 works tries nothing else. The first way to open is kept and every other is closed,
  giving back any relay address it reserved. Over TCP or TLS a lost packet holds back the ones after it until it is sent again,
  so play may stutter on a poor connection; with verbose logging, the SDK says which way it uses and why. TLS is checked by the
  platform: a network that inspects encrypted traffic is refused and told so.
- **A player on a network with IPv6 alone reaches the relay at its IPv6 address.** The relay still gives an IPv4 relay address,
  so the player plays with everyone else. Until now the relay was looked up as IPv4 only, so such a network had no way in.
- **A joining player reaches the host's relay server by any way in to it**, not only by the exact address and port the host
  used: a host on UDP and a player on TLS play together. A relay server is told apart by its name.
- **When no way in opens, `relay_unreachable` names every way tried and why each failed** (no answer within 5 s, the connection
  refused, a certificate this device does not trust), and its fix names UDP, TCP and TLS. When one way reached the relay and was
  refused (a wrong login, no room), that reason is told rather than another way's silence.
- **A relay connection over TCP or TLS that the relay closes is told lost at once** (`session.RelayLost` with `relay_lost`),
  not after the 45 seconds a silent relay is given.
- **A relay failure that quotes the platform's own words is one line.** Windows words a reset connection with line breaks at the
  end, which cut a player's log line short of the fix after it.


## [1.89.0]

Found by playing through Flock's relay on a real network (Cloudflare's relay), and by running every test many times under load.

### Fixed

- **A relay that stops answering this device is told lost within a minute** (`session.RelayLost` with `relay_lost`, the log
  saying the relay has answered nothing for 45 s), so starting the netcode again opens another. A relay's own packets can keep
  arriving after this device's stop reaching it (a router that moved the game to another port, a network that changed); until
  now nothing asked the relay while the game's packets went, so it was told lost only when an opening was renewed, minutes
  later, the player meanwhile timed out by the netcode. The relay is now asked every 15 s whatever else goes (a binding request,
  which also keeps the way open through a router); any answer counts, and a relay that never answered an ask is not judged by
  its silence.
- **The warning a lost relay logs now says how to fix it** (start the netcode again), as every failure does; it used to name
  the cause alone.
- **A playtest recording on Windows lets go of a graphics card's encoder only once the encoder has finished its own work.**
  NVIDIA's encoder still works on Windows' threads for a moment after it says it has handed every frame back, and let go then
  it could crash the game (measured with two editors recording at once: every run crashed). The encoder now hands back what it
  holds, sends nothing for 200 ms, stops streaming and is shut down, as Windows asks of such an encoder, before it is let go;
  1,500 encoders let go under the same load held. The recording's file is finished first, so it takes none of that time.
- **Analytics events queued within one tick of the clock are sent in the order they came.** Each queued event's file is named
  for the time, and Windows' clock moves only every millisecond or more, so events queued in one tick went in a random order;
  a clock that steps back did the same. The names now always grow within a launch.
- **Log lines and failure messages read the same on every machine**: a number with decimals is written with a point whatever
  the machine's culture (`within 2.5 s`, never `within 2,5 s`), and a launch folder or playtest form is named for the Gregorian
  date on a machine set to another calendar (a Thai or Saudi Windows wrote another year).


## [1.88.1]

Each game keeps its own saved sign-in and analytics, and three relay fixes.

### Fixed

- **A project whose game changes no longer sends the old game's analytics to the new one.** Each game's crash marker,
  live-session record and queued events are kept apart, under its backend and API key
  (`persistentDataPath/Flock/analytics/games/<key>/`). Every game a project ran used to share one folder, and a changed game
  sent the old one's unsent sessions and events to its own backend, which refused and dropped them. The launches an earlier
  build kept are taken over by the first game to start after the update. Consent stays per install.
- **A saved sign-in is restored only by the game it was made with.** Each game keeps its own, under its backend and API key;
  the one an earlier build kept for every game is taken over by the first game to read one, so nobody is signed out by
  updating (on macOS, where the login Keychain is the user's and may hold another studio's game's, it is left alone and the
  player signs in once more). `TokenStoreFactory.Create()` still returns the store every game shares; a config's default store
  keeps one sign-in for each game, so a check of `FlockInitConfig.TokenStore` for a platform store's type no longer matches.
- **The relay gives its address back when it answers the release's stale nonce at once.** The release is known as such
  before it goes; an answer that came before the closing thread went on was ignored, and the address was kept until it lapsed.
- **A relay closed while its reservation is being sent keeps no address.** The reservation is marked before it goes and the
  stop ends the sending before it asks, so the address is either given back or never reserved.
- **No request but the release goes after the relay stops**: a renewal or keep-alive in the turn that stopped it is dropped, and
  a request already past the check goes out before the release, so the release never reaches the relay ahead of it.

## [1.88.0]

Every failure says what is wrong and how to fix it.

### Changed

- **A failure's text names its cause and its fix.** An answer that gave no reason of its own reads as the plain meaning of
  its status (`The server found nothing at this address`) instead of `HTTP request failed`, `Authentication failed` or
  `Validation failed`; a bare 403 is a refusal, no longer called an authentication failure; a timeout, no connection, an
  empty answer and an unreadable one each say what happened.
- **`FlockException.Hint` is never empty**: the advice given where the failure was thrown, else its code's, else the advice
  for its kind of failure (`FlockErrorHints.ForFailure`): an answer without a Flock code (a proxy, a captive portal, an API URL
  pointing elsewhere), a code newer than this SDK (named in the fix), a server failure, a timeout (a change may already have
  been made, so read before re-sending), no connection. `Message` always ends with its `Fix:` line.
- **Every failure the SDK finds itself names what to do**: an empty argument says what to pass, a call with nobody signed in
  says to sign in, a session or party that has ended names how to get another, an answer missing what the call reads says it
  did not come from Flock's game API. CI fails on a `Flock*Exception` thrown without a `Hint` outside the HTTP client.
- **An unexpected exception inside a call** keeps its own message; it read `"<call> failed"` alone.
- **A failed download of an asset's file** read `"<call> failed"` alone; it names the storage that serves it and
  storage's own fix (`FlockErrorHints.ForStorageDownload`: a missing file is uploaded again, an expired link read again).
- **A relay failure carries the fix for its reason** (`FlockRelayFailure`), set where the exception is made.
- **A board read's 404 is the caller's mistake only when it is the board's** (`leaderboard.not_found`), and keeps the
  server's code; a wrong API URL's `request.not_found` keeps its own reason and fix rather than blaming the name.

### Added

- `FlockErrorCode` members for the codes the server sends on any route: `RequestNotFound` (no route at that address, or a record a route did not find; a wrong API URL lands here, as when
  the API URL ends in `/v1`), `RequestMethodNotAllowed`, `RequestValidationFailed` (a member missing from the body, named in
  the message), `RequestUnauthorized`, `RequestForbidden`, `RequestConflict`, `RequestPayloadTooLarge`, `RequestRateLimited`
  and `RequestFailed`; the API key check's `GameMissingApiKey` and `GameInvalidApiKey`; and the sign-in check's
  `PlayerMissingToken`, `PlayerInvalidToken` and `PlayerExpiredToken`. Each has a hint.
- `FlockErrorHints.ForFailure` and the fixes several failures share: `SignInFirst`, `InitializeFlockFirst`, `NotFlocksAnswer`,
  `NoAnswerInTime`, `CouldNotReachTheServer`, `ReportSdkFault`, `FindAnotherSession`, `FindAnotherParty`.

### Fixed

- **A purchase given the item's name or the shop's id** read only that a request had failed. The shop item hints now say
  `Shop.PurchaseAsync` takes `ShopItem.Id`, read from the shop, not the item's name or the shop's id, and the shop guide shows
  reading it.
- **The wallet hints** told a player with no wallet, or no balance in a currency, to call `Commands.AddGameFundsAsync` to
  create it, which refuses the same way: a wallet is made when the player registers, from the Game Version's currency
  template. `ShopWalletNotFound`, `ShopCurrencyNotHeld`, `ShopRewardCurrencyNotHeld`, `ShopCurrencyTemplateNotFound` and
  `GameCommandCurrencyNotFound` now say so.
- `ShopShopNotFound` names the Game Version a shop belongs to, and `ShopPlayerNotFound` the player a purchase acts on.
- **The warning for an unknown public address** said no STUN server answered also when Flock's list of STUN servers could
  not be read and none was asked; it now names both causes.

## [1.87.0]

Follow-ups to the 1.86.0 review. Two API changes, both in `Analytics`.

### Changed

- **`FlushAsync` returns a `FlockFlushResult`** instead of nothing: `Sent` counts the queued entries the server took,
  `Refused` the entries dropped because the server refused them for good, `FirstRefusal` says why the first went, and
  `NothingLost` is the one answer most callers want. An `await FlushAsync()` that ignores the result still compiles; a type
  implementing `IAnalyticProvider` has to return it.
- **`GetExceptionCaptureCoverage()`** on `Analytics` says what the exception capture hears right now (`Enabled`,
  `LoggedExceptions`, `UnhandledExceptions`, `UnobservedTaskExceptions`, `IsComplete`): everything false with analytics off,
  Capture Exceptions off in Flock > Settings, or before the SDK runs. A tool that provokes an exception to see it reported
  reads it first.
- **CI** runs the suites in two legs, each as a studio would have them: Unity 6000.3.16f1 with Netcode for GameObjects
  2.13.3 and Unity Transport 2.7.3, and Unity 2021.3.45f2 with 1.14.1 and 1.5.0, with the Protokite Playtest package
  installed in both, so the netcode PlayMode tests and the playtest's tests compile and run; each leg checks that every test
  assembly ran, and that the netcode tests did, and names every failed test with why, in its log and on the run's page. Tests
  that measure a Windows file hold run in the Windows editor, the taken-port test holds its port so Linux refuses a second
  socket too, and the relay's no-garbage tests judge every sending frame but the noisiest.

### Fixed

- **The periodic flush's wait** no longer doubles for a queue the pass did not drain: with nobody signed in, the gameplay
  events queue kept the ending of an older drain, and every interval read it as the server failing again, up to the
  15-minute wait. And a 401 no longer counts as the server struggling: it is about the sign-in.
- **Diagnostic entries sent past a queue that cannot keep them** (a disk refusing every write) are bounded at 100 a launch;
  past that they are dropped with one warning, so a failing disk never turns every entry into a metered request.
- **A saved sign-in file that cannot be read** is said out loud (a warning naming the file) rather than read silently as "no
  saved sign-in".
- **Batches of one player's events** no longer parse a queued file they skip on every batch that skips it: a file read once keeps
  its player's key for the drain. Seen with three or more players' events queued at once (a file of the third player was parsed
  by the first player's batch and again by the second's).
- **The Package Builder** puts `package.json` back byte for byte after a failed build (its byte order mark included).
- **Player features** are documented as kept in memory per player for the run (`Docs~/game-config.md` and the provider),
  which is what the code has done since they were added; nothing changed in behaviour.
- **A `FindMatchAsync` still searching when the game quits** now ends as cancelled. The search was cancelled on the server,
  but the task the game awaited never finished, so code after the `await` never ran.
- **A party member's `FindMatchAsync` waiting for the leader** now ends (`FlockValidationException`) when the party ends first,
  or when the player comes to lead it. It waited for good, checked every 3 seconds, and refused every later search.
- **A search being made when the player signs out or another signs in** no longer refuses the next player's `FindMatchAsync`
  until its first request answers.
- **A queue deleted and made again under the same name** is found by its new id: the queue list kept for the launch is read
  again when the server no longer knows an id from it. Before, every search of that name was refused until a relaunch.
- **A party call no longer waits out retries of the player's search reading**: the reading a create, join or `GetMyPartyAsync`
  makes is sent once (its callers repeat it), so a failing matchmaking route no longer delays every party call.
- **A matched answer that carries no match** is logged as such, not blamed on the dashboard's "make a session on a match"
  setting.
- **A shop item priced in real money** sent through `PurchaseAsync` now fails with its own code,
  `FlockErrorCode.ShopRealCurrencyNeedsCheckout`, and a hint, instead of `Unknown`: the server refuses it because the call only
  spends game currencies from the wallet. The shop guide no longer says such a purchase can come back `pending`; it never
  could through this call.
- **The docs' purchase examples** (README, `Docs~/errors.md`) called `PurchaseAsync(shopId, itemId)`, which sends the item id as
  the player id; they now pass the shop item id alone. `Docs~/codegen.md` shows the typed purchase returning `PurchaseResult`.
- **Purchase and consume made offline** are tested: each is sent at most once, throws, and is not sent when the network
  comes back.

## [1.86.0]

Fixes found while writing the SDK guide, across the core, the editor and the Protokite Playtest package. The minimum
Unity version is now 2021.3, the oldest one built and tested.

### Added
- `PlayerData.LeaderboardRefusals`: the boards that turned away the score an update fed them, each with a reason
  (`LeaderboardRefusalReasons`, an open set), whether it can be retried and when.
- `PurchaseResult.Status` (`PurchaseResultStatuses`) and `IsPaid`.
- `FlockInitConfig.TokenStore` can be set, and a `FlockInitConfig` built by hand starts the SDK.

### Changed
- `"unity": "2021.3"` in package.json (was 2020.3, which nothing built or tested).
- `ResetPasswordAsync` works signed out: the route needs no sign-in.
- `PurchaseAsync` no longer waits for its analytics records, and a transaction is sent once (only 408 and 429 are retried),
  so revenue is never counted twice.
- `FlockClient.Shutdown()` keeps the saved sign-in.
- Log events carry the Game Version's id, as the dashboard reads it.

### Fixed
- **Core**: a negative `Retry-After` means now instead of throwing; a retry wait never passes `MaxDelay`; an expired sign-in
  whose refresh cannot reach the server stays signed in until the server says otherwise.
- **Analytics**: with Cache Failed Events off a diagnostic entry is sent at once (it was dropped); an entry whose data JSON
  cannot hold is sent without it rather than throwing; a crash report names the ended launch's versions and the server's
  session id; a batch the server refuses for what it holds is sent one entry at a time, and two players' events never share
  a batch; the periodic flush waits longer after an answered failure; a launch that cannot hold a folder keeps nothing on disk.
- **Shop**: a purchase and a consume write their wallet into the cached player data.
- **Notifications**: one unread count per player; a reply landing after another sign-in raises nothing and is tracked for
  the player who asked; cancel-all and a schedule never act for the next player; the seen marker and pending reminders
  survive a new game version, and an earlier build's are rescued.
- **Assets**: `IsCached` no longer changes what is evicted next; a file larger than the budget is not kept, and making
  room never evicts the file just kept; offline, a by-id read is served from the disk index.
- **Editor**: the Play guard checks the Game Version ID is baked, as init needs; Verify no longer says a key was accepted
  by a check that does not use it; hints name the Code Generation tab; the generated-code path may not leave Assets; the
  content catalog saves itself, not every unsaved asset; generated shop comments no longer print prices the drift hash
  leaves out; the Package Builder drops its Documentation switch (a .unitypackage cannot carry `Documentation~`), puts
  package.json back when a build fails, and keeps an error on screen.
- **Tests**: a test's client puts back the editor's own saved sign-in and consent answer.

## [1.85.0]

How a session or party ending is read, the order a session's and a party's events are raised in, and a refusal the SDK warned
about only under some retry settings.

### Fixed
- A session or party could end with the wrong reason when the game had left another one and that leave had not answered yet.
  The game's own leave (or a party's disband) counted for whatever session or party ended next, so a session the server
  ended or a party the player was removed from read as `Left`. A leave now counts only for the session or party it was for.
- An earlier leave answering late made the SDK forget a newer one, so a session or party the game had just left or disbanded
  could end with the server's reason (`host_left`, `Removed`) instead of `Left` or `Disbanded`. Only a leave's own answer
  forgets it now.
- Three more ways a party or session ended ignored the game's own leave still on its way, and now give it: a party replaced by
  creating or joining another (it ended `Removed`), a party call answered `party.not_found` (it ended `Removed`; a disband answered
  so ends `Disbanded`), and a session that could not be read to learn why it ended (it ended `dropped`). Each now ends as `Left`
  (or `Disbanded`).
- `GetSessionAsync` of a session the player is no longer seated in was sent again whenever the held session's heartbeat or a
  change answered while it was on its way, and could fail with "The session kept changing" after five tries. It is now taken
  as it was read: such a session cannot change the one held.
- A session's `PlayersChanged`, `HostChanged` and `ConnectionChanged` were raised before the heartbeats followed a new interval
  from the same reading, and before a host's relay was asked to let in the players that reading newly seated. They are now
  raised once both have followed the reading, so a handler that calls back into the SDK finds it up to date.
- A party's `MembersChanged` and `LeaderChanged` from a party refresh were raised before the same refresh's search was taken in,
  so on a member's game a handler read `IsSearching` from before it (true for a search the refresh showed ended as
  `party_changed`). They are now raised after the search state follows the refresh; `SearchStarted` and `SearchEnded` come first.
- A failure the SDK never retries (a refusal such as 404 or 409, a validation or sign-in failure, or an ambiguous failure of a
  call that must not be sent twice) was logged as the warning "Operation failed after N attempt(s)" when retries were off or
  when it came on the last try, and was not logged otherwise. It is now never logged by the retry handling, whatever the retry
  setting; the call still fails with it. A failure that is retried and runs out of tries is still logged. A heartbeat finding the
  player's seat gone, which ends the session as `Dropped`, so logs nothing at warning or error level with any retry setting.


## [1.84.0]

Players connect through Flock's relay when it runs on Cloudflare's managed relay, which gives each player's relay address an IP of its
own and, from some networks, answers only some of the ports a device sends from.

### Added
- `FlockErrorCode.MultiplayerSeatMintLimit` (`multiplayer.seat_mint_limit`), with a hint: a seat in a session may draw at most 10
  relay logins.

### Fixed
- A relayed player could not reach its host on a relay that gives each address an IP of its own: the host let in only addresses on
  its own relay IP. A player now tells Flock its relay address for its seat before connecting, and the host lets each seated
  player's address in. While the host takes players through its relay, it reads the session every 2 seconds for this (these reads
  are not billed, and share the 120 a minute each player may make); heartbeats alone come every 20 seconds.
- Opening the relay failed from networks where the relay server answers only some of a device's ports (measured with Cloudflare's
  from two networks: about one port in three, each port every time or never). The address is now reserved from whichever of
  several sockets the server answers first; a relay that answers none of them is still asked from a new socket, as before.
- A relayed player's direct path learned no address of its own on such a relay, so it offered its LAN address alone. Each direct
  path now also asks the STUN servers Flock lists.
- A phone on mobile data never heard Cloudflare's STUN server, so it could not learn its public address and reached other
  players directly less often (measured on one carrier: no answer to the SDK's IPv4 sockets, every answer to dual-stack ones, on the
  same phone and network). The SDK's sockets to relay servers, STUN servers and other players are now dual-stack (IPv6 carrying IPv4)
  where the platform allows, and plain IPv4 where it does not; every address the SDK publishes or offers is still IPv4.
- Flock refusing relay logins because the player's seat has drawn the most it may (10) now fails with `relay_too_many_logins` and
  says so, rather than as any other refusal.

### Changed
- A player whose relay address Flock will not take (a Flock from before this version, or none reachable at that moment) still
  connects, and the log says so: on a relay that gives every address one IP (coturn) it is let in as before. It is asked once,
  without retries, so the connect never waits on it.
- A host's relay address is let open to at most 65 other relay IPs (the most players a host takes through its relay, and the host);
  a seated player's address past that is refused without asking the relay, and the log says so once.
- A host on 1.83.0 or earlier does not read players' relay addresses, so players on another relay IP cannot reach it; on a relay
  that gives every address one IP nothing changes.

### Documentation
- A [Multiplayer guide](Docs~/multiplayer.md): which setup fits each kind of game (local co-op, online co-op with friends,
  matchmaking with strangers, friends matched together, streamers and competitive play, other networking), then parties,
  matchmaking, sessions, connecting players over Netcode for GameObjects, the relay and direct paths, host changes, what is
  billed and today's limits. Every example compiles against Netcode for GameObjects 1.x and 2.x.
- The README has a Multiplayer section and feature, and names Netcode for GameObjects 1.x or 2.x as the one extra package
  multiplayer needs to connect players.

Released together with the Protokite Playtest at the same version (no changes to it).

## [1.83.0]

With `FlockNetcodeOptions.Relay` left at `WhenNeeded`, a player who connected through Flock's relay now moves to a direct path
to the host when the two can reach each other, and keeps the relay ready in case that path stops.

### Added
- Direct paths for relayed players, with nothing for the game to change. Once the host has let a relayed player in, each side asks
  Flock's relay server where it sees it, the two swap those addresses (and their LAN ones) through the relay, and each sends small
  probes to the other's; once a probe is answered both ways, the netcode's packets go directly. When none is answered (a router
  that gives each destination a port of its own on both sides, or a firewall that drops them), the packets stay on the relay. A
  direct path that goes quiet for 4 seconds goes back to the relay, and the other end follows. With Enable Debug Logs on, the log
  says which happened.
- Only with `WhenNeeded`: `Always` keeps every player on the relay, and players on the host's network still connect directly as
  before.

### Changed
- With `WhenNeeded`, the host learns a relayed player's address once it has let the player in, and the player the host's (the host
  already published its own). Use `Always` to keep addresses hidden.
- A game on 1.82.0 or earlier in the same session as one on 1.83.0 stays on the relay with it; the messages it is handed are dropped
  by Unity Transport without a log line.

### Fixed
- A relayed player whose game started its netcode again before the host noticed the old connection was gone could not connect with
  Netcode for GameObjects 1.x: when the host let the old connection go while the new one was still being checked, it closed the
  socket the new one came through. The host now keeps that socket for the new connection and lets it in there; a relay address
  is forgotten only once no connection comes through it. With 2.x the new connection moved to another socket and connected.

Released together with the Protokite Playtest at the same version (no changes to it).

## [1.82.0]

A game follows a change of host, or a relay that stopped working, by shutting its netcode down and calling `StartNetcodeAsync`
again: the new host hosts and the other players connect to it.

### Added
- `FlockMultiplayerSession.RelayLost`, raised once on the main thread when this device's address on Flock's relay stops working
  mid-session, with a `FlockRelayFailure` reason (such as `relay_lost`). Connections through it are gone; start the netcode again
  to open another. It is not raised when the session ends.
- `FlockNetcodeStartOutcome.Restarted`: a start the game replaced by starting the netcode again on the same NetworkManager.

### Changed
- `StartNetcodeAsync` waits (at most 5 seconds) for a shutdown of the NetworkManager already under way, so `Shutdown()` and
  `StartNetcodeAsync` can follow each other in one frame; it used to refuse. After such a wait, a netcode still running, or a
  ConnectionApprovalCallback of the game's own on a host, is refused through the returned task rather than thrown at the call.
- Starting the netcode again on a NetworkManager while an earlier start is still under way ends the earlier one with `restarted`
  (or as cancelled, when its own caller cancelled it) and waits for it to stop what it started.
- After a change of host, `StartNetcodeAsync` takes the part the session gives this device once any shutdown has finished: the new
  host hosts on the relay address it had as a player, with no new relay login, and the others wait for it to say where it is.
- Relay channels are renewed only while they are used: a player who left, or a netcode that stopped, lets its channel lapse.

Released together with the Protokite Playtest at the same version (no changes to it).

## [1.81.0]

A player who shares the host's public address but cannot reach the host on that network now connects through Flock's relay
instead of failing.

### Fixed
- With `FlockNetcodeOptions.Relay` left at `WhenNeeded`, a player sharing the host's public address connected only to the host's
  address on that network, and failed once Unity Transport's connect attempts ran out (a minute by default) wherever that address
  does not answer: Wi-Fi that keeps its devices apart (schools, offices, hotels), or a mobile carrier putting many phones behind one
  address. It now tries that address for at least two of Unity Transport's connect attempts and 3 seconds, then goes through the
  relay. A host that answered is never left for the relay: one that refuses the player, or checks it slowly, is waited for there, and
  a netcode the game stopped is not started again.
- A host that knew only its LAN address no longer counts as being on this player's network: a `WhenNeeded` player goes through the
  relay. `FlockDirectAddress.IsLan` is unchanged; its description now says it is also true for the only address the host knew.

- A session that ends while a player tries the host's network ends `StartNetcodeAsync` with `session_ended`.

### Changed
- When the try on the host's network is given up, Netcode for GameObjects raises its own stop for it (`OnClientStopped`) before
  the relay's connection starts. A game whose own connect attempts run out first (a short `MaxConnectAttempts`) also sees Unity
  Transport's "Failed to connect to server." error then, though the player goes on to connect through the relay.

Released together with the Protokite Playtest at the same version (no changes to it).

## [1.80.0]

Players on different networks can now play together without forwarding a port: `StartNetcodeAsync` connects them through Flock's
relay. Players on the host's own network still connect directly, and a game can send every player through the relay, or none.

### Added
- `FlockNetcodeOptions.Relay`, a `FlockRelayUse`: `WhenNeeded` (the default: players on the host's network connect directly,
  everyone else through Flock's relay), `Always` (every player through the relay; the host publishes no address of its own and
  listens on its loopback only) or `Never` (direct connections only). Set it the same on every player of a game.
- `FlockNetcodeStartResult.ThroughRelay` and `RelayFailureReason`, the outcome `relay_failed`, the connection mode
  `FlockMultiplayerConnectionMode.Relay`, and `FlockRelayFailure`, the reasons the relay could not be used.
- A host opens its address on the relay as it starts and publishes it with the relay server it is on, where players reserve
  theirs. Relayed packets reach Unity Transport through sockets on the device's own loopback, so its secure mode, timeouts and
  simulator work as on a direct connection.
- The host checks a relayed player's Flock join token like any other's, and binds a relay channel only to a player it let in; a
  stranger on the relay is refused, and in a host full of them one never let in makes way after 30 seconds.

### Changed
- By default, a player off the host's network now connects through the relay instead of the host's public address (which only
  worked where the host forwarded its port). Set `Relay` to `Never` for the earlier behaviour.
- A host asks Flock for relay logins as it starts, unless `Relay` is `Never`. A game whose relay is switched off in the dashboard
  publishes its direct address as before, without a warning; one whose studio's relay is paused publishes it and says why.
- `FlockMultiplayerSessionConnection.FindDirectAddressAsync` also reads the direct addresses a relay connection holds.

Released together with the Protokite Playtest at the same version (no changes to it).

## [1.79.0]

The groundwork for Flock's relay, which connects players on different networks: the SDK can now reserve an address on the relay
for a session, open it to the host's relay address, and send and receive packets through it. Nothing public uses it yet; the next
release plugs it into Netcode for GameObjects.

### Added
- An internal relay connection for a session, over UDP: logins Flock mints for the session's seat, the relay server's name looked up
  within 5 s, an address reserved (answering the relay's login challenge, and its stale nonce with the new one; a request lost on
  the way is sent again under its transaction, and given up on after 5 s), opened to the host's relay address, and kept alive on a
  thread of its own (the address, the opening and each channel renewed before the relay lets them go). Packets ride in 4-byte
  channel frames once a channel is bound to the peer; sending and taking one makes no garbage and never holds the game's thread.
  The session's end gives the address back before `Ended` is raised, answering a stale nonce on the way. Each failure has a reason
  of its own: a web player, a relay paused for the studio's bill, none offered for the game, too many logins in a minute, no seat
  in the session, Flock or the relay out of reach, a refused login, a full relay, a refused opening, a lost relay.

Released together with the Protokite Playtest's fix to its check of which video encoders the machine has (see its changelog).

## [1.78.0]

Two multiplayer samples, each one component to drop on an empty GameObject: play with friends by a session's code, or quick
match.

### Added
- `Samples/Multiplayer`, compiled only with Netcode for GameObjects 1.x or 2.x installed and left out of a package built
  without Multiplayer. `FlockPlayWithFriendsSample`: **Host** shows the session's code, **Join** takes a friend's.
  `FlockQuickMatchSample`: **Find Match** searches the queue named in **Queue Name**, and **Cancel** stops the search. Both sign
  in with the device (registering it the first time), start Netcode for GameObjects for the session with `StartNetcodeAsync`
  (the NetworkManager given, else the scene's, else one they make on **Port**), list the players, send a **Wave** over the
  netcode that the host passes on to the others, and **Leave** (**End Session** for the host). A start that fails gives the
  seat up. Each says it connects on a LAN or where the host's port is forwarded to it.

### Fixed
- The Quick Start sample's README named `Analytics.LogEvent` and a **Flock > Sync Schemas** menu that no longer exist.

## [1.77.0]

A host started with `StartNetcodeAsync` lets in only the session's players: each joining player's game sends a join token
Flock gives it, and the host checks it with Flock before the player is in.

### Added
- On the host, `StartNetcodeAsync` installs Netcode for GameObjects' connection approval: a joining player is held while Flock
  checks their join token (the frame is never held), then let in or refused with a reason the player's game is told. One
  connection a player: the same player connecting again while still connected is refused. When Flock's answer does not come in
  time (2 s before the NetworkManager's Client Connection Buffer Timeout, and at most 8 s, so a player on the default 10 s hears
  it), or cannot be read, the player is refused rather than let in unchecked.
- On a joining player, `StartNetcodeAsync` asks Flock for a join token once the host is known and sends it in front of the
  game's own `NetworkConfig.ConnectionData`, with connection approval turned on as the host needs; both are put back once the
  connect has ended. A refused player gets the new outcome `FlockNetcodeStartOutcome.Refused` with
  `FlockNetcodeStartResult.RefusedReason`, a `FlockNetcodeRefusedReason` value (`no_join_token`, `join_token_invalid`,
  `already_connected`, `flock_unreachable`, `session_ended`, `not_host`, `refused_by_the_game`, `game_check_failed`), the
  game's own reason, or Netcode for GameObjects' own words when the host's netcode turned the player away itself (such as
  "Client-1 disconnected by server." between builds whose netcode settings differ).
- `FlockNetcodeOptions.ApproveJoiningPlayer`: the game's own check on the host, run once Flock has let a player in, with a
  `FlockJoiningPlayer` (`PlayerId`, `ClientId`, and the game's own `ConnectionData` without the token) and Netcode for
  GameObjects' approval response, which arrives approved with the player object the config names.
- `session.PlayerForConnection(clientId)`: the Flock player behind a Netcode for GameObjects connection on the host, the host's
  own included.

### Changed
- A NetworkManager that already has a `ConnectionApprovalCallback` is refused by `StartNetcodeAsync` on the host, with a message
  naming `FlockNetcodeOptions.ApproveJoiningPlayer`. When the netcode stops, the NetworkManager's approval is put back as the
  game had it, unless the game set a check of its own meanwhile.
- A host on this version refuses players on 1.76.0, which connect with connection approval off.

## [1.76.0]

A session's players can connect their netcode directly: the host says where it is, and the others wait for that and connect.
With Netcode for GameObjects installed, one call does both.

### Added
- `FlockMultiplayerSession.PublishDirectConnectionAsync(port, cancellationToken)`: the host publishes how to reach it, mode
  `FlockMultiplayerConnectionMode.Direct`, with its public address (one request to the STUN server Flock lists) or, when that
  is unknown, its LAN address, and the port. Outside a LAN, players reach it only when that port is forwarded to the host.
- `FlockMultiplayerSession.WaitForConnectionAsync(timeout, cancellationToken)`: waits until the host has published and returns
  `Connection`, or null when the time runs out or the session ends. The session is read every 2 s while it waits.
- `FlockMultiplayerSessionConnection.FindDirectAddressAsync(cancellationToken)`: where this device connects, a
  `FlockDirectAddress` (`Address`, `Port`, `IsLan`): the host's LAN address when this device shares its public address, the
  published address otherwise; null for a connection that is not a usable direct one.
- With Netcode for GameObjects 1.x or 2.x installed: `session.StartNetcodeAsync(networkManager, options, cancellationToken)`.
  The host starts as host on Unity Transport's port and publishes; a player waits for the host (`FlockNetcodeOptions.WaitForHost`,
  60 s), connects to it and returns once connected. `FlockNetcodeStartResult.Outcome` says how it ended
  (`FlockNetcodeStartOutcome`: `started_as_host`, `connected`, `host_never_published`, `session_ended`, `could_not_connect`,
  `could_not_start`, `not_direct`). The package does not depend on Netcode for GameObjects: these calls exist only where it is
  installed. Not in a web player.

### Fixed
- `TryGetValue` and `TryGetData` return false for a number too large for the type asked for, instead of throwing.

## [1.75.0]

A game can find a match by queue name, alone or as a party, and gets the session the match seats its players in.

### Added
- `FlockClient.Instance.Multiplayer.FindMatchAsync(queueName, options, cancellationToken)`: searches alone in the queue with
  that exact name and hands back a `FlockMatchmakingResult`. When players are matched, its `Session` is the session the match
  seats them in, held like any other (the longest waiting player hosts), and `PlayerIds` lists them. A search that ends
  without a match is an outcome, not an error: `FlockMatchmakingOutcome.Expired` (nobody found within 5 minutes),
  `PartyChanged` or `Cancelled` (stopped by another game). Cancelling the token cancels the search on the server, and a
  match that landed meanwhile gives its seat up; the game can search again at once. A search of the player's own left by an
  earlier launch is cancelled first.
- `FlockParty.FindMatchAsync(queueName, options, cancellationToken)`: the leader's game searches as the party, matched as
  one unit and never split; another member's game waits for the leader's search and gets the same match.
- `FlockParty.SearchStarted`, `SearchEnded` and `IsSearching`: every member's game hears the party's search, through its
  own call or the party's refresh, including a party matched between two refreshes. A search that ended before the game
  got the party is not reported; one still running then is. `SearchEnded` is raised before the game's `FindMatchAsync`
  returns.
- `FlockMatchmakingOptions.Attributes`, passed to the server as given.

### Changed
- The party refresh also reads the player's own matchmaking ticket, one more request each refresh while in a party.
- `CreatePartyAsync`, `JoinPartyAsync` and `GetMyPartyAsync` read the player's own matchmaking ticket once when they hand
  over a party the game did not hold yet, so a search the leader makes right after is never taken for an old one.
  Cancelling the call's token stops only that read; the party is handed over.
- Quitting cancels a running search without waiting, so it matches nobody who has gone.
- The `MatchmakingAlreadyQueued` hint now says what is left once the SDK replaces the player's own earlier search.

## [1.74.0]

Sessions keep their players seated for as long as the game runs, and a game can find its session again after a restart.
Players on different builds of a game no longer end up in one session unless the host allows it.

### Added
- Heartbeats: while a session is held, the SDK keeps the player's seat with a heartbeat at the interval the server gives
  for the game's timeouts (set in the game's multiplayer settings in the Flock dashboard). Each heartbeat's answer updates
  the session, so `PlayersChanged`, `HostChanged` and `ConnectionChanged` are raised without the game reading it. Nothing to
  call or set. A heartbeat the server refuses for a reason other than the seat being gone logs one warning and stops; the
  next `GetSessionAsync` or `GetMySessionAsync` starts them again.
- `FlockClient.Instance.Multiplayer.GetMySessionAsync`: the session the player is seated in, found without its id (after a
  restart, or one a party leader's game made), or null when seated nowhere. A session held until then that the player is no
  longer seated in ends, with the reason the server gives.
- `HostSessionAsync(sameVersionOnly: false)` lets players on any build join. By default a session keeps to its host's Game
  Version, and a player whose game sends another one is refused with `MultiplayerVersionMismatch`.
- `FlockErrorCode.MultiplayerVersionMismatch` and `MatchmakingVersionMismatch`, with hints.

### Changed
- When hosting moves, `Connection` is cleared until the new host publishes, and `ConnectionChanged` is raised for it.
- A game paused past the timeouts (a phone on the home screen, a browser tab in the background, a desktop window that lost
  focus with Run In Background off) sends no heartbeats, so the server gives its seat up; the first heartbeat after it comes
  back ends the session, as `dropped` while others kept it going, or with the session's own reason if it closed meanwhile.

### Removed
- `FlockErrorCode.MultiplayerExtrasPaused`: the server no longer sends it.

## [1.73.0]

Sessions: a player hosts a game others join with a code, says how to reach it, and the SDK keeps the session up to date
from every answer. Heartbeats are not in this version yet, so after about a minute the server moves hosting on and then
gives the seats up.

### Added
- `FlockClient.Instance.Multiplayer.HostSessionAsync` (seats 2 to 16, 8 when not given, and the game's own data),
  `JoinSessionAsync` (by join code; letter case does not matter) and `GetSessionAsync` (a session the player holds or once
  held a seat in; one that is over gives the session's own reason, so a host who left last reads `host_left`). A player
  holds one seat at a time: hosting or joining another session ends the one held.
- `FlockMultiplayerSession`: `JoinCode`, `HostPlayerId`, `IsHost`, `Players` (longest seated first; when the host leaves,
  the first of the others hosts), `MaxPlayers`, `Data` (read one value with `TryGetData<T>`), `Connection` (how to reach
  the host: a `Mode` and its `Values`, null until the host publishes), and `LeaveAsync`, `EndAsync`, `MakeHostAsync`,
  `PublishConnectionAsync`, `RequestJoinTokenAsync` (a token proving the player's seat, good for 60 s) and
  `VerifyJoinTokenAsync` (the host learns which player a token belongs to).
- `FlockMultiplayerSession` events: `PlayersChanged`, `HostChanged`, `ConnectionChanged`, and `Ended` with a reason from
  `FlockMultiplayerSessionEndReason` (`ended_by_host`, `host_left`, `expired`, `empty`, `left`, `dropped`,
  `moved_to_another_session`, `signed_out`; the server can add reasons, so keep a default). `Ended` is raised once, and not
  when Flock shuts down or the game quits. A session that has ended refuses its calls.
- Quitting the game gives the player's seat up without waiting, so the other players see it at once.

### Changed
- The session error hints name the calls to use (`JoinSessionAsync`, `GetSessionAsync`, `RequestJoinTokenAsync`,
  `HostSessionAsync`).

### Fixed
- A party whose player signed out, or another signed in, could end as `Left` or `Disbanded` after it had already read as
  `SignedOut`, when a leave or disband answered in the same frame. It now stays `SignedOut`.
- An answer to a party change that landed after another player signed in made that player's party read go out again.

### Known limits
- No heartbeats yet: by default the server hands hosting on from a host it has not heard from in 60 seconds and gives up
  a seat it has not heard from in 90 (the game's multiplayer settings in the Flock dashboard can change both), so a session
  lasts about a minute for its players. Heartbeats come in a later version and will be sent for you.
- The session changes only when a call answers (any call, or `GetSessionAsync`); nothing reads it in the background yet.
- After hosting moves, `Connection` can still show the previous host's address until the new host publishes.

## [1.72.0]

Parties: players group up with an invite code, and the SDK keeps the party up to date. And a retried call never goes
out as a player who signed in after it was made.

### Added
- `FlockClient.Instance.Multiplayer.CreatePartyAsync`, `JoinPartyAsync` (by invite code; letter case does not matter) and
  `GetMyPartyAsync` (the player's party, or null). A party lasts until the player leaves it, across launches, so call
  `GetMyPartyAsync` after signing in; it returns the same `FlockParty` object while the party lasts.
- `FlockParty`: `InviteCode`, `LeaderPlayerId`, `IsLeader`, `Members` (in the order they joined), `MaxSize`, `Settings`
  (read one value with `TryGetSetting<T>`), and `LeaveAsync`, `KickAsync`, `MakeLeaderAsync`, `UpdateAsync` and
  `DisbandAsync`. New settings replace all of the old ones.
- `FlockParty` events: `MembersChanged`, `LeaderChanged`, and `Ended` with a `FlockPartyEndReason` (`Left`, `Disbanded`,
  `Removed` when the server no longer lists the player, `SignedOut` when the sign-in ended). `Ended` is raised once, and
  not when Flock shuts down. A party that has ended refuses its calls.
- **Party Refresh Seconds** in **Flock > Settings** (`FlockInitConfig.PartyRefreshInterval`, default 10): how often a held
  party is read again. Each read is one API call per player; 0 turns it off, and the party then changes only when the game
  calls `GetMyPartyAsync`. A party is also read again after each change the game makes, so its events come the same way
  whether this game or another player changed it.

- `FlockProviderBase`: `SignInToActFor` and an `actsForSignIn` argument on `ExecuteAsync`, `ExecuteWithoutResultAsync` and
  the snapshot reads, for a provider of your own whose calls act as the signed-in player.

### Changed
- The party error hints name the calls to use (`GetMyPartyAsync`, `LeaveAsync`, `MakeLeaderAsync`, `DisbandAsync`).

### Fixed
- A call that acts as the signed-in player, retried after a timeout, a 5xx, a 408 or a 429, could go out as the next
  player when another signed in (or this one signed out) while it waited, since each try takes the sign-in current at that
  moment: an account link or unlink, a token revoke, a password reset or email verification, any notification call, the
  leaderboard's "my rank" and "around me", a shop purchase or consume. Such a try is now cancelled
  (`OperationCanceledException`) and never sent. Calls that need only the game's key (catalogs, config, public boards) and
  player-data writes, which name their row, still retry as before. A shop purchase also takes its sign-in with its player
  id, and records its analytics only for that sign-in, so neither the purchase nor its started, failed or completed record
  goes to a player who signed in after it began.

## [1.71.0]

The multiplayer entry point, ahead of its calls, and one fewer wasted request for every refusal that means "not allowed".

### Added
- `FlockClient.Instance.Multiplayer`, the entry point for multiplayer. It has no calls of its own in this version.

### Changed
- A request refused with 403 is no longer answered with a token refresh and sent again. A 403 means the player may not do
  this (for example, a player who is not the host), never that the sign-in has lapsed, which the backend answers with 401.
  Such a refusal is now one request, where it also cost a token refresh and a second send; the debug log no longer says the
  access token expired; and a 403 that came while the refresh token had lapsed no longer signs the player out. The
  exception is still a `FlockAuthException` with `StatusCode` 403.

## [1.70.0]

The first step of matchmaking and multiplayer support: the SDK now recognises every refusal the matchmaking, party and
multiplayer session services send, ahead of the calls that use them.

### Added
- `FlockErrorCode` members for the 27 refusals those services can send: 8 `Matchmaking...` (for example
  `MatchmakingAlreadyQueued`), 11 `Multiplayer...` (for example `MultiplayerSessionFull`, `MultiplayerNotHost`) and 8
  `Party...` (for example `PartyInvalidInviteCode`), each with a hint saying what to do next. The two "not the party
  leader" refusals have separate members: `MatchmakingNotPartyLeader` for a search, `PartyNotPartyLeader` for the party.
- A 404 from these services usually means "not yours, or no longer live" (a session the player has no seat in, a search
  that belongs to someone else), and their hints say so.

## [1.69.0]

No changes for games. Every release now carries `FlockSDK-<version>.unitypackage` and `ProtokitePlaytest-<version>.unitypackage`
from the moment it is published: the release builds them itself, in a Unity editor, and reads them back before it publishes. So
**Install Protokite Playtest** on the **Playtesting** tab of **Flock > Settings** can install the playtest from the first minute
of a release. A release is published only under a tag of the form `v<version>`, the address the tab downloads from.

## [1.68.0]

Released together with the Protokite Playtest's Playtest ID setting (see its changelog). With a Playtest ID set, the Flock SDK
keeps its own Game Version and every request it makes.

### Added
- `FlockClient.GameVersion`: the Game Version name the client was initialized with, beside `GameVersionId`.

## [1.67.0]

Released together with the Protokite Playtest's fix for the shader warnings an Android build logged (see its changelog).
Nothing in the Flock SDK itself changed.

## [1.66.0]

Released together with the Protokite Playtest's question about which networks a phone's recordings upload on (see its
changelog). Nothing in the Flock SDK itself changed.

## [1.65.0]

Released together with the Protokite Playtest's handling of a phone's background, heat, battery and free space (see its
changelog). Nothing in the Flock SDK itself changed.

## [1.64.0]

Released together with the Protokite Playtest's video recording on Android (see its changelog).

### Fixed
- **Signing in on Android no longer logs Unity's "using Byte parameters is obsolete" warnings.** The Android token store passed
  byte arrays to Java and read them back, which Unity 2022 and later warn about on every call: about 12 warnings, with their
  stack traces, at each sign-in (measured on a Galaxy S23 Ultra). Bytes now cross to Java as Java's own signed type, bit for bit,
  so tokens saved by an earlier version still read back: measured by installing this version over a build with the earlier store
  that had signed in, and the same player was restored. The store also lets go of the Java class handles it used to leave to the garbage
  collector.

## [1.63.0]

Released together with the Protokite Playtest's move to Windows' own video encoder, which ships no native file (see its
changelog: a breaking change to the playtest's video settings only).

### Fixed
- **A Mono player stripped at High could not start the SDK.** The first request failed with "The type initializer for
  'System.Net.HttpWebRequest' threw an exception": the linker removed .NET's configuration host and its `system.net` section types,
  which .NET builds by reflection the first time a web request is used, so the SDK could make no request at all. Every player build
  now keeps `System.Configuration.ExeConfigurationHost` and the `System.Net.Configuration` namespace. Measured in Mono players on
  Unity 2021.3 and 6000.3, which now sign in and send their events at High; IL2CPP players at High were not affected.
- The SDK's own tests compile on Unity 2021.3 again: two used `PlayerSettings.insecureHttpOption` (2022.1 and later) and NUnit's
  `Assert.DoesNotThrowAsync`, which 2021.3's test framework does not have.

## [1.62.0]

No changes to the Flock SDK's code. The README's playtesting section links the Protokite Playtest's new step-by-step guide,
released together with this version.

## [1.61.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest's live self-test.

## [1.60.0]

### Changed
- **The SDK adds no Qwacks Dev menu to your project.** The Package Builder and the Protokite Playtest release builder are the
  SDK maintainers' tools; a project installing the SDK from its git URL used to show them under **Qwacks Dev**. Nothing in a
  studio's use of the SDK changes. Released together with the Protokite Playtest's C# surface and sample.

## [1.59.0]

### Added
- **Check Playtest Setup** on the **Playtesting** tab of **Flock > Settings**, once the Protokite Playtest is installed:
  opens its setup checks. Released together with the Protokite Playtest's setup checks and test videos.

### Fixed
- **Flock > Settings no longer logs "Invalid GUILayout state" when it opens after Game Version was changed elsewhere.** The
  automatic Game Version resolve started while the window was laying itself out, after its status line had been laid out,
  so the window drew a line its layout had no room for. It now starts before the status line is laid out.

## [1.58.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest's feedback form, and its fix that
keeps the playtest's own files on WebGL.

## [1.57.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest's consent question.

## [1.56.0]

### Fixed
- **An exception whose own `Message` getter throws no longer escapes exception capture.** A game's exception type can
  throw from its getters, for example one whose `Message` reads a field that is null. With Unity's logging off, such an
  exception left uncaught on a thread ended an IL2CPP player through the capture's hook, where without capture the player
  kept running. From a faulted task nobody awaited, the capture threw on the finalizer thread, and that fault was lost. Such
  an exception is now reported under its type name, with `(its message could not be read: ...)` in place of its message.
  `LogDiagnosticException(Exception)` records it the same way instead of throwing back at the caller. A `FlockEvents`
  subscriber that throws one is logged instead of throwing out of the SDK code that raised the event.

### Changed
- **A captured exception's message is cut to 4,096 characters and its stack to 8,192**, with the text's full length noted
  at the cut. Up to 256 exceptions wait between frames. Before this change they were limited in number only, so a thread
  logging exceptions with 64 KB messages while the main thread was busy held 18 MB until the next frame. Captured
  exceptions are sent as cut; what a game reports itself through `LogDiagnosticException` is not cut.

## [1.55.0]

### Added
- **The game's exceptions are captured from start-up and from every thread.** Capture used to start at sign-in and hear
  only what Unity logged on the main thread. It now also hears exceptions logged or left uncaught on other threads and faulted
  tasks nobody awaited; one raised before sign-in is kept and sent once a player signs in. `Debug.LogError` lines are still not reported, and neither are the SDK's own exceptions. Each entry names where
  it came from in its extra data's `exception_source`.
- **Repeats of an exception are counted rather than sent one by one.** The first occurrence is sent at once; its repeats
  within 60 s are sent as one entry with `repeat_count` when the window closes. An exception thrown every frame used to
  queue an entry per frame, 216,000 an hour at 60 frames a second, and now costs about two a minute.
- **A launch reports at most 100 different faults.** Past that, a new fault is counted, and an
  `exception_reports_held_back` entry says how many reports were held back, at most once a minute.
- **Analytics Capture Exceptions** (on) and **Analytics Exception Repeat Window** (60 s) in Flock > Settings, and
  `FlockAnalyticsConfig.CaptureExceptions` and `ExceptionRepeatWindowSeconds` in code. With capture off,
  `LogDiagnosticException` still records.

### Changed
- **The crash marker is kept from start-up to a clean quit**, not only while a session runs, so a crash before sign-in or
  after sign-out is reported on the next launch. Its `app_termination` entry leaves out `previous_session_id` when no
  session was running, and `unhandled_exception_count` counts every captured exception, repeats and other threads included (none with
  capture off).

## [1.54.0]

### Changed
- The Playtesting tab will not install the Protokite Playtest into a Flock SDK exported without Analytics, and says why: the
  playtest calls the Flock SDK's analytics and would not compile there.

## [1.53.0]

### Fixed
- **WebGL: events recorded before sign-in were sent again on every later visit, credited to whoever signed in.** A WebGL
  player keeps its files in memory and copies them to the browser's storage only when asked, and only the sign-in save
  asked; so what the SDK sent and deleted afterwards came back on the next visit. Every change the SDK makes to its saved
  files now asks for that copy, so queued events, session records and the rest survive a reload as they last stood.
  A game that turns on `autoSyncPersistentDataPath` in its WebGL template keeps Unity's own copying. Two tabs of one game
  share the browser's storage, and the last to save wins.
- **`FlushAsync` could return without sending.** When another flush was already sending, an awaited `FlushAsync` returned
  at once with its events still queued. It now waits for that flush and then sends what is left. Flushes the SDK starts
  itself still leave the queue to the one already running.

## [1.52.0]

### Added
- **`Analytics.TrackEvent(eventName, properties, eventCategory)`** records a gameplay event for the Game Metrics
  dashboards. It never touches the network: the event is queued on disk and sent on the flush triggers while a player is
  signed in, so it is safe on a hot path, offline and from any thread; one recorded while nobody is signed in is held and
  credited to whoever signs in next. Properties keep their JSON types. It answers false, with a warning, for an empty name,
  a name over 200 characters or a category over 100 (the server cannot store either and fails every event sent with it),
  `session_started` (the server records it itself), properties that cannot be written as JSON, or no consent. With
  `CacheFailedEvents` off it sends the event once, straight away, while a player is signed in.

### Changed
- **The diagnostics calls are named for the dashboard they write to**: `LogDiagnosticEvent`, `LogDiagnosticError` and
  `LogDiagnosticException` replace `LogEvent`, `LogError` and `LogException`, which read like gameplay analytics while
  writing under Diagnostics. The former names still work, forward to the new ones and are marked `[Obsolete]`, so the
  compiler names the replacement. `IAnalyticProvider` gains the new members, so a class of your own implementing it needs them.
- **The SDK records no gameplay events of its own.** The heartbeat sent an `sdk_heartbeat` event every interval, which
  showed up on the Game Metrics dashboards among the game's own events; it no longer sends anything. The report of an
  earlier crash, `app_termination`, is now a diagnostic (type debug, under Diagnostics → Events) with the same data.
- **Gameplay events are sent only while a player is signed in.** `FlushAsync` called while signed out used to send events
  still carrying the pre-sign-in placeholder, which the server refuses together with every event sent beside them.
- The QuickStart sample's test event is a gameplay event (`TrackEvent`).

### Fixed
- **WebGL: analytics stopped after their first send, and a retry never came back.** WebGL runs everything on one thread
  with no thread pool and no timers, and the analytics queues resumed on the thread pool after each send, so each queue
  sent one batch per page and was then stuck; `FlushAsync` never finished; and on every visit after the first, the
  previous visit's session end hung sign-in, so `await` on a sign-in call never returned. A request the SDK retried
  waited on a timer that never fires. On WebGL the SDK now resumes on the main thread and waits between retries a frame
  at a time. Other platforms are unchanged.

## [1.51.0]

### Fixed
- **Nullable list, dict and object fields are generated, read and saved.** A player-template or game-config field typed
  `list?`, `dict?` or `object?` (the dashboard's nullable marker, which the backend also writes itself when it converts an
  older template) was skipped by codegen, so the generated class had no property for it and a typed `UpdateAsync` sent
  `null` in its place; the update replaces the whole row, so every typed save erased that field. Such fields are now
  generated as `List<T>`, `Dictionary<string, T>` or a nested class, like their non-nullable forms, read back as plain
  values, and saved with what they hold. Run **Codegen > Sync** again to get the new properties.
- **A write made online no longer overtakes an older write still queued.** After a reconnect the queued writes wait for a
  flush; a save made online in the meantime went straight to the server, and the older write's replay then put the old
  value back. `UpdatePlayerDataAsync`, `UpdatePlayerDataFieldAsync` and `UnlockAchievementAsync` now queue behind any write
  of the same player still waiting, and start a flush. The call then returns the cached row with the change applied (null
  when the row is not cached), as it does offline; with nothing waiting it goes straight to the server as before.
- **A flush under way when the signed-in player changes no longer takes a write off the next player's queue.** It stops;
  the write it was sending stays queued for its own player and is sent again when they next sign in (a queued write may
  reach the server twice; money is never queued), and the next player's own queue is sent straight after.
- **A token refresh answered after the player signed out, or after another player signed in, changes nothing.** It used to
  sign the old player back in and save their tokens (so the next launch restored them), replace the new player's tokens,
  or sign the new player out when it failed; and a request refused as one player could be sent again as the next. Each
  sign-in (a login, a restored session) and each sign-out now ends the sign-in before it, and a refresh or a retry for one
  that ended is dropped.
- **An asset download whose link has expired fetches a fresh link and tries once more.** A download link is signed for a
  few minutes, while an asset's record is kept for the whole session and reloaded on the next launch, so a download some
  minutes after the list was read failed with 403 until `ClearCache()`. A 401 or 403 from storage now reads that asset's
  record again, keeps it, and tries once more (`DownloadAsync` and `PreloadAsync`); when that read fails, the download's
  own failure is reported.
- **Codegen deletes only the files it wrote.** Sync deleted its `Player`, `Configs`, `Commands`, `Shops` and `Achievements`
  folders whole, and **Delete Generated Code** the whole output folder, so an output path shared with the game (such as
  `Assets/Scripts`) lost the game's own scripts. Both now delete only `.g.cs` files that carry codegen's header, with their
  `.meta`, and only the folders that leaves empty. The `Catalog/` folder older versions wrote goes only when the catalog
  was all that was in it, and the Codegen tab reads "generated" only when a sync's manifest is there.

## [1.50.0]

### Added
- **`FlockHttpClient.UploadFileAsync(url, filePath, contentType)`** streams a file from disk to a URL with a PUT, the way a
  presigned storage link wants it: the file is read as it is sent and is never whole in memory (measured: 1.5 GiB on Mono and
  IL2CPP), the request carries the Content-Type it is given and no other header of the SDK's, and a whole upload has no time
  limit, while one that sends nothing and gets no answer for 60 seconds is given up. It answers a `FlockFileUploadOutcome`:
  the storage's status and body when it answered, and `IsUploaded` only for a 2xx. Cancelling throws; every other failure
  comes back in the outcome, including a missing file and an upload Unity will not begin (an address it cannot parse, or a
  file another program holds open to itself). Call it on the main thread. On WebGL, which cannot stream a file, it sends
  nothing and says so, rather than reading the file into memory.
- **`IFlockFileUploader`** is the seam behind it, kept apart from `IFlockHttpAdapter` so an adapter a studio wrote needs no
  change; `FlockHttpClient.UseFileUploader` puts a stand-in in place for tests (null goes back to the platform's own
  `UnityWebRequestFileUploader`).

## [1.49.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest package's recordings kept on disk
across crashes, and its disk budget.

## [1.48.0]

### Fixed
- **Two copies of one game on one machine no longer disturb each other's analytics.** Every copy of a game, and the Editor
  beside a player, shares `Application.persistentDataPath` and PlayerPrefs, and the SDK kept one crash marker, one
  live-session record and one set of event queues for all of them. A second copy read the first's live marker as a crash,
  ended the first's session on the server, and sent the events the first had queued, a second time. Each launch now keeps
  those files in a folder of its own under `Flock/analytics/launches/`, locked while it runs, and takes over only the
  folders of launches that have ended, however they ended: their queued events are sent once and their crash and open
  session are reported once. Consent and the saved sign-in stay one per install.
- **Every file the SDK saves through a temporary file now has a temporary file of its own** (the event queues, the offline
  snapshots, the asset cache), and only temporary files over a minute old are deleted as left over. Two copies saving the
  same file no longer write, move or delete each other's, and a fresh temporary file (another copy still writing) survives.
  The offline snapshots and the asset cache now delete their left-over temporary files at all.
- **A package built without the Commands provider now compiles.** `FlockClient` named the commands queue's snapshot
  category outside the Commands guard, so every such export failed with CS0103. Every other single provider left out, and
  all of them at once, compiled already.

### Changed
- The crash marker and the live-session record are files in the launch's folder rather than PlayerPrefs keys. The first
  launch of this version takes over what an earlier version left, once: its queued events, its crash marker and its open
  session.
- The Editor now reports a crash of a standalone player of the same game, since they share the folder. The Editor still
  never records a crash marker of its own.

## [1.47.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest package's video recording.

## [1.46.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest package's recording files.

## [1.45.0]

No changes to the Flock SDK: this version is released together with the Protokite Playtest package's video encoder.

## [1.44.0]

### Added
- **`FlockClient.ServerSessionId`**: the id the server gave the current analytics session, or null until that session has
  reached the server (and once it has ended). `CurrentSessionId` still falls back to the local id; this one never does, so
  a service that must name the server's session can tell the two apart.

## [1.43.0]

### Added
- **`FlockClient.GetGameHeaders()`**: a copy of the headers that identify your game to another Qwacks service (your API
  key and Game Version ID). It never carries the player's sign-in.
- **`FlockClient.RetryPolicy`**: a copy of the retry settings the client was initialized with, so a service that calls its
  own API can retry the way the SDK does. Changing the copy changes nothing in the client.

## [1.42.0]

### Added
- **A Playtesting tab in Flock > Settings** that installs the Protokite Playtest package in one click: it downloads the
  version released with your Flock SDK and imports it, with no Git needed and however you installed Flock. Once
  installed, the tab opens its settings, warns when its version differs from Flock's (and updates it), and removes it.
  The SDK's runtime never depends on the playtest; only the editor tab knows it exists.
- **The Protokite Playtest package** ships in the same release, as its own `.unitypackage` and as a Package Manager
  package (`?path=/ProtokitePlaytest~`). This first version sets it up: settings with playtesting off, and a status
  that says what it is waiting for. See its own CHANGELOG.

### Fixed
- **Installing the SDK by git URL no longer warns that `Runtime/Docs` has no `.meta` file.** A `.gitignore` rule meant for a
  folder at the repository root matched that file too, and Package Manager leaves out ignored files when it installs a git
  package, so the folder's `.meta` never reached studios. The rule is anchored to the root, and CI now fails any tracked
  file an ignore rule matches.

## [1.41.0]

### Fixed
- **Games built with IL2CPP at Medium or High managed stripping can sign players in and send analytics again.**
  At those levels the linker removed what only the JSON serializer reaches: the constructors and property getters of
  the SDK's models. Every request reached the server without its fields (sign-in, session start and log events were
  refused), responses could not be read, and queued log events were dropped as refused. The SDK now keeps its own
  models in every player build, at every stripping level. Minimal and Low were never affected.
  - **Code generated with Codegen is kept too**, with nothing to regenerate: the classes under `Flock.Generated` are
    kept in whichever assembly they compile into, and the rest of your game is stripped as before.
  - This happens in the build itself. A `link.xml` shipped inside a package is not read by Unity's linker, so the SDK
    hands the linker its list on every player build instead.
- **A success with nothing in its body is now a success.** A `204 No Content`, or a `200` with an empty body, from a
  route that has nothing to return (analytics events, log events, transactions, ending a session) used to raise
  `FlockSerializationException: Empty response from server`, and a batch of queued events answered that way was
  deleted as unreadable. Reads that exist for their answer still fail on an empty body, as before.
- **Queued events are kept when the answer is not the server's.** A `200` whose body is not JSON (a captive portal's
  sign-in page, say) used to delete the batch it answered as unreadable, though the server never saw it. The batch now
  stays queued and goes out on a later flush.

### Added
- **`FlockHttpClient.PostAsync`, `PutAsync`, `PatchAsync` and `DeleteAsync` without a type argument**, for a route
  whose answer has nothing to read: a 2xx with no body or a JSON body is a success, a 204 included. A body that is
  not JSON raises `FlockSerializationException`, and every refusal is raised exactly as the reading overloads raise it.
- **`FlockProviderBase.ExecuteWithoutResultAsync`**, for a provider of your own: runs a call that returns nothing with
  the same retry, token refresh and error rules as `ExecuteAsync`.

## [1.40.0]

### Fixed
- **`Player.GetBanAsync` no longer throws for a player who is not banned.** The server answers a 2xx with
  `result: null` for anyone with no ban — the ordinary state of almost every player — and that was going
  through the shared null-result check and surfacing as
  `FlockNetworkException("Invalid response from server")`. The message compounded it: the caller was told
  the *network* had failed and the *server* had misbehaved, when the request had in fact succeeded.
  The call now returns an empty `PlayerBan` for that answer and **never returns null**.
- **Shipping a build with a new Game Version no longer discards the player's queued offline writes.** A
  write made with no reachable server is kept on disk and replayed when one comes back — but the queue
  was stored under the game version, and the SDK deletes every *other* version's stored data at startup.
  So a player who saved offline and then took an app update lost those writes: no error, no log. The
  queue now lives outside the version-scoped tree, where that cleanup cannot reach it.

  **A queue written by an older build is moved for you, once, on the next `FlockClient.Create`** — nothing
  is lost by upgrading. A write queued under an older version still routes and still addresses the right
  row; if its template changed in the meantime the server refuses the replay and the queue reports that
  and drops it, which is a far better outcome than deleting the write unasked.

### Added
- **`PlayerBan.IsBanned`** — the only test for whether a record describes a real ban, since `GetBanAsync`
  now always returns a record. **`PlayerBan.IsBannedFrom(feature)`** for the per-feature question, because
  a player can be banned from one feature and not others.
- **`FlockSnapshotStore.StateScope`**, the reserved place for things that are not re-fetchable. The
  offline cache is scoped by game version and pruned when that version changes, which is right for a
  cached response and wrong for anything the server has never seen. Anything written under this scope
  survives a version change.

### Notes
- **Cached answers behave exactly as before**: a new game version still drops the previous one's
  snapshots, so a running build picks up dashboard changes rather than serving stale content.

## [1.39.0]

### Changed
- The doc comment on `FlockClient.ApiVersion` no longer carries a maintenance note that was aimed at SDK maintainers rather than at callers. The const, its value and its behaviour are unchanged — only the text that shows in tooling differs.
- The assets guide drops a stale sentence about where uploaded content can be reused. The asset surface itself is unchanged.

## [1.38.0]

### Added
- **Eight error codes the backend can send but the SDK could not name.** `FlockErrorCode` had drifted behind the API, so these failures arrived as `Unknown` and read exactly like an error the server had chosen not to code. Five of them belong to the shop surface added in 1.36.0 — `ShopMalformedReward`, `ShopPackGrantsNothing`, `ShopRewardCurrencyNotHeld`, `PlayerInventoryAlreadyUsed` and `PlayerInventoryInventoryEntryNotFound` — so purchase and consume now have typed outcomes for their own failures. The rest are `LeaderboardNotFound` (an unknown board name, which had never had a code), `GameCommandRateLimited` and `AnalyticsInvalidCurrencyId`.
- **Every error code now carries a `Fix:` hint.** 24 codes had none, including all eight above and 16 that had shipped unhinted since 1.35.0 — among them `PlayerOauthFailed`, `PlayerInvalidRegistrationRequest`, `GameConfigInvalidTag` and the four "player not found" variants. Coverage is now complete: every member of `FlockErrorCode` has a hint except `Unknown`, which has nothing to advise.
- A test that walks `FlockErrorCode` and fails if any member is missing a hint, so a code added later cannot ship silently unhinted.

### Fixed
- `FlockErrorCodes.Parse` now resolves these eight codes to their typed member instead of falling through to `FlockErrorCode.Unknown`. Code that branches on `ErrorCode` sees the real outcome; callers matching on the raw `Code` string are unaffected.

## [1.37.0]

### Added
- **`GetScheduledAsync` reads the player's scheduled notifications from the server.** Until now the only list was local bookkeeping of what *this install* had scheduled, so a reinstall or a second device lost the handle and the player could not cancel their own reminders. The server route now exists and the SDK uses it. Filter by state with `ScheduledNotificationStatuses.Pending` / `Delivered` / `Canceled`; pending is the default.

### Changed
- **`CancelAllScheduledAsync` now cancels everything the *player* has pending, not just what this install tracked.** It reads the server list first and falls back to local bookkeeping only if that read fails, so an offline caller still cancels what it knows about.
- `GetPendingSchedules()` is unchanged and still local/no-network, but is now the fallback rather than the primary — [the guide](Docs~/notifications.md) says which to reach for.

### Fixed
- Schedule states are modelled as string constants rather than an enum, so a state added server-side later cannot break deserialization.

## [1.36.0]

### Added
- **Shop items can grant rewards, and the SDK now surfaces what was granted.** A purchase or a consume returns the rewards it handed out alongside the updated wallet, so a game can show "+500 Gold" without a follow-up read. `ShopItemReward` carries the reward `Type`, the currency `Code`, and the `Amount`; `ShopItem.Rewards` advertises what an item will grant before it is bought.
- `FlockShopProvider.ConsumeAsync(inventoryId)` consumes an owned inventory item and returns the updated row plus its granted rewards. Consuming moves currency, so it carries the same money safety as a purchase: an ambiguous failure surfaces instead of being re-sent, and only provably-unprocessed failures (408/429) retry.

### Changed
- **BREAKING: `PurchaseAsync` now returns `PurchaseResult` instead of `PlayerInventory`.** The inventory row moved to `result.Inventory`, joined by `PurchaseId`, `ItemType`, `Granted` and `Wallet`. The server had already moved to this shape, so the previous return type no longer matched the wire. Update call sites to read `result.Inventory` where they used the returned value directly.
- Reward types are modelled as strings against `ShopItemRewardTypes.Currency`, not a C# enum — the API stores rewards as typed entries so new kinds can ship without a schema migration, and an unknown value must not break deserialization.
- `Granted` and `Rewards` default to empty lists rather than null, so callers can iterate without a null check on items that grant nothing.

### Fixed
- **`GetPlayerInventoryAsync` works again** — the backend route that returned HTTP 500 unconditionally has been fixed server-side and verified returning 200. The 1.35.0 caveat in [Shop](Docs~/shop.md) has been removed. The SDK call was correct throughout and is unchanged; only the documentation moved.

## [1.35.0]

### Changed
- **Errors now say what went wrong and what to do about it.** A failed call used to surface as `Validation failed (HTTP 400)` — a message that named neither the cause nor the fix, with the server's own explanation buried in the raw response body. `FlockException.Message` is now composed from the call that failed, the server's reason, the coded identifier, and an SDK-authored next step. A device login against an unregistered device reads:

  ```
  Device login failed: Invalid login credentials [player.invalid_login_credentials, HTTP 400]
  Fix: This device is not registered yet. Call Authentication.RegisterWithDeviceAsync(deviceId) once to create the account, then Authentication.LoginWithDeviceAsync(deviceId) on later launches.
  ```

  Client-side throws (`"deviceId cannot be null or empty"`) are unaffected — with no status, code or server reason to add, the message stays exactly as it was.
- **FastAPI's own 422 field errors are now readable.** Those responses put an array in `detail`, which the coded-error parser could not read, so the SDK reported a bare `Validation failed` with no reason at all. They now surface as `body.player_data: Input should be a valid dictionary`, naming the offending field.

### Added
- **`FlockException.ServerMessage`, `.Hint` and `.Operation`.** The server's human reason, the SDK's suggested next step, and a label for the call that failed. All three feed `Message`; `Body`, `StatusCode`, `Code` and `ErrorCode` are unchanged.
- **`FlockErrorHints`** — the `FlockErrorCode`→next-step table behind `Hint`, public so callers can reuse the same wording in their own UI. Hints are keyed on the error code, never on message text. `FlockErrorHints.ForAuth` additionally takes the credential, because one code means different things per method: `player.invalid_login_credentials` means "register this device first" for device login but "wrong password" for email.
- **Dashboard-authored content now points at the sync step.** A missing template, achievement, currency or config reports that it must be authored in the dashboard *and* that `Flock > Settings > Codegen > Sync` has to run afterwards — the sequence newcomers miss.
- **`FlockErrorMessageTests`** — 10 EditMode tests locking the composed message, the hint table, the credential-specific auth hints, FastAPI field-error parsing, and that a client-side throw's text is untouched.
- **A Console hint when a compile error looks like un-synced schemas.** Calling a generated accessor before codegen has run is a *compile* error (`'PlayerProvider' does not contain a definition for 'GetPlayerProgressAsync'`), so no SDK exception can ever fire for it — the SDK now watches compilation instead and says what the compiler can't:

  ```
  [Flock] Codegen has never run in this project, and these compile errors look like generated code that doesn't exist yet:
    - PlayerProvider.GetPlayerProgressAsync

  Typed accessors like these are generated from the schemas you author in the Flock dashboard — they do not exist in the SDK until codegen runs.
  Fix: author the schema in the Flock dashboard, then run Flock > Settings > Codegen > Sync Schemas.
  ```

  It recognises unresolved members on the four providers codegen extends, the `Flock.Generated` namespaces, and the generated id types — and stays silent on ordinary compile errors. Once codegen *has* run, the wording changes to ask for a re-sync and names the game version it last synced for. Toggle in **Flock > Settings > Codegen > Status**; stored per machine in `EditorPrefs`.
- **A Status card on the Codegen tab** — says plainly when codegen has never run (and that missing accessors fail at compile time, not runtime), when the generated code was synced for a different game version than the project targets, and otherwise which version it matches.
- **`FlockCodegenHintTests`** — 14 EditMode tests over real Roslyn error text: what the classifier recognises, what it ignores, both hint wordings, per-pass de-duplication, and that the compilation hook is actually subscribed.

### Known limitation
- **The Console hint fires on recompiles inside a running Editor, not on a cold start.** Unity compiles before `[InitializeOnLoad]` can subscribe, so errors that already exist when the Editor opens produce no hint. That is the case the Codegen tab's Status card covers.

### Documentation
- [Error handling](Docs~/errors.md): documents `ServerMessage`, `Hint` and `Operation`, what the composed `Message` looks like, that a client-side throw's text is untouched, and `FlockErrorHints.For` — with the caveat that `Hint` is written for developers, not players.
- **Corrected a `Docs~/errors.md` example that could never fire.** It showed catching `ex.IsAlreadyRegistered()` around `RegisterWithEmailAsync`, but `RegisterWith*` *swallows* those codes and returns `null` rather than throwing, so the catch was unreachable. It now shows the `null`-check-then-login pattern, and notes that a successful register does sign the player in — so the login call is only needed on the `null` path. `IsAlreadyRegistered()` is still documented for calls that don't swallow, such as `Link*Async`.
- README "Error handling" shows the composed message and states the branch-on-`ErrorCode`-not-text rule.
- **Swept every `Docs~/` guide for examples that can't run**, after the one above. Checked mechanically: every `*Async` and `Flock*` identifier against the real public surface, every call's argument count against the real overloads, every cited editor menu path against the actual `MenuItem` attributes, and every `catch` against whether that call can throw what it catches. All clean except one:
- **[Shop](Docs~/shop.md) documented `GetPlayerInventoryAsync` as a working call.** `GET /v1/player_inventory/player/{id}` returns **HTTP 500 unconditionally** — a backend fault, verified against a live server, with the SDK call itself correct. The guide now says so and points at the workarounds (read the `PlayerInventory` a purchase returns, or track ownership in player data). Nothing about the SDK changed.

## [1.34.0]

### Fixed
- **An offline first launch pinned the asset catalog for the whole process.** `FetchAllAssetsAsync`'s offline branch returns before its first `await`, so the method ran synchronously and its `finally` cleared the in-flight field *before* `GetAllAsync` assigned it — leaving a completed task pinned and every later read served from it, reconnection or not. `ClearCache()` reset the flags but not that field, so the documented recovery lever did not work either. The same latent shape in `PlayerProvider` and `FlockConfigProvider` is fixed alongside it.
- **One unparseable response wedged the offline write queue permanently.** A malformed or empty 2xx — a captive-portal login page is the everyday case — produced an error the queue classifier read as transient, so the write parked at the head of the queue, was re-sent on every flush trigger for the life of the app, and blocked every write behind it across relaunches, with no public API to clear it. The classifier now treats an unparseable body as permanent (matching `RetryPolicy`, which already did — the two layers disagreed) and distinguishes a recoverable 401 from an authoritative 403. A generous per-write attempt cap backstops anything the classifier still misreads, so no single write can block the queue forever.
- **`FlockEvents.ClearAll()` cleared 16 of its 17 events**, leaking `OnNotificationReceived` across `Shutdown()` and across every play session when Domain Reload is disabled — the delegate kept a destroyed object and the next invoke threw from inside the SDK.
- **Two codegen emitters were non-deterministic.** `PlayerAccessorEmitter` and `ConfigAccessorEmitter` iterated the raw server response while every sibling sorted, so identical schema content could emit byte-different files. Worse, with two names that sanitize alike, `UnDuplicate` assigns `Foo` and `Foo_2` in iteration order — a reorder silently rebound an accessor to a different template, and `ContentHash` could not see it because the hasher sorts, so `Verify` reported no drift.
- **A failed session-end spool lost the session and logged success.** `End()` clears the live marker on the invariant that the handler persisted the end durably; the handler discarded the value telling it whether that worked and logged "Session end spooled" either way. On a disk or permissions failure the session vanished from both places at once. The marker is now kept so the next launch recovers it.
- **Withdrawn analytics consent did not stop transmission of already-queued data.** Every ingress was consent-gated but the flush was not, so revoking consent and signing in again shipped everything spooled beforehand. Egress is now gated too. Nothing is deleted — queued records stay on disk and deliver normally if consent is granted again.
- **`Notification.ClearCache()` destroyed every other player's pending schedules.** The snapshot scope is shared across players on a device; the method deleted it wholesale and restored only the signed-in player's rows, orphaning reminders that still fire server-side and can no longer be cancelled. It now preserves every player's schedules and watermarks, which also makes it safe to call signed out.

### Added
- **EditMode tests covering the fixes above.** Most fail against the previous code; the successful-spool case is a non-regression guard rather than a mechanism test: the asset catalog refetching after an offline launch; an unparseable 2xx dropping instead of wedging the write queue; a 403 dropping where a 401 is kept; the attempt cap draining a permanently-stuck queue; `ClearAll` dropping every event (asserted by reflecting over the hub, so a future event is covered automatically) plus a count guard that fails when an event is added; a failed session-end spool leaving a recoverable marker and a successful one clearing it; and one player's pending reminders surviving another player clearing cache.

### Notes
- **Consent egress gating is implemented but not yet locked by a test.** `FlockAnalyticsConsentTests` runs on a fake that records nothing, so asserting "no request was sent" needs that suite moved onto the shared recording transport first.
- The write-queue attempt cap is a backstop, not the primary policy — the classifier fix handles the known causes. It is set generously because dropping a queued write is data loss, so a genuine multi-day outage must not trigger it.

## [1.33.0]

### Fixed
- **Leaderboard reads addressed routes that do not exist — `GetStandingsAsync`, `GetMyRankAsync` and `GetAroundMeAsync` could not succeed against any backend.** Each resolved the board name to an ID and then requested `/v1/leaderboard/{id}`, `/{id}/me` or `/{id}/around-me`; the `/v1` surface has no by-id read routes, so every call 404'd (confirmed against a live backend, which answers 404 on all three and serves the by-name equivalents). All three now call `/v1/leaderboard/by-name/{name}/standings`, `/me` and `/around-me` directly, and the whole read surface is verified end-to-end against a live backend — standings, my-rank, around-me and the unknown-name rejection all returning real data. Query parameters, response envelopes and every public signature are unchanged — including `FlockValidationException` for a name this game doesn't have, which now comes from the read's own 404 instead of a preceding lookup. Reads no longer spend a name→ID round trip at all, so the first read of a session is one call rather than two.
- **The refresh token was serialized into the log on every refresh.** `Debug.Log` reaches `Player.log`, logcat, and any crash reporter subscribed to `Application.logMessageReceived`, so a long-lived credential was leaving the device in plaintext — and since `Logout()` is local-only by design, it stayed valid. The refresh log line now carries the URL and player ID only.
- **Errors and warnings were silenced in every default build.** `EnableDebugLogs` defaults to false and selected a logger that no-oped `LogError`, `LogWarning` and `LogException` as well as debug output, so failures like a token store rejected by an invalidated Android Keystore, a failed refresh, or analytics failing to initialize reported nothing at all. Severity is now separate from verbosity: errors, warnings and exceptions always reach the console, and `EnableDebugLogs` adds info and debug on top. `NullFlockLogger` is unchanged and still available for total silence.
- **The package used editor APIs newer than the Unity version it declares support for.** `Object.FindAnyObjectByType` (2021.3.18+) and `EditorStyles.linkLabel` were referenced while `package.json` declares `2020.3`, so `Flock.Editor` failed to compile for anyone on an older editor — taking **Flock > Settings** down with it. Both now go through `FlockEditorCompat`, which selects the available API.

### Added
- **EditMode test `Endpoints_MatchTheLiveV1Paths`** asserts the four leaderboard paths as literal strings. Every other route test stubs the fake transport with the same `FlockEndpoints` helper the provider builds its URL from, so the expectation is derived from the code under test and a wrong path is invisible to it — which is how the by-id routing above survived a green suite.
- **`FlockLoggerTests`** pins the logging contract that had none. `DebugLogsDisabled_StillSelectsAReportingLogger` is the guard that matters: it fails if the default config ever again selects a logger that swallows errors. The rest bracket it — `LogAssert.Expect` proving the quiet logger's error and warning paths are not no-ops, direct `Application.logMessageReceived` capture proving info and debug really are suppressed rather than merely not throwing, and `NullFlockLogger` pinned as a deliberate total-silence opt-out so it is not "fixed" into reporting.

## [1.32.0]

### Added
- **Notification template catalog.** `FlockClient.Instance.Notification` can now read the templates a game has authored: `GetTemplatesAsync()` for the active catalog, `GetTemplateByNameAsync(name, locale)` for one, and `ResolveTemplateIdAsync(name, locale)` when you want the raw ID for logging or a deep link. `NotificationTemplate` carries `Id`, `Name` and `Category` — authoring content (title, body, data) stays server-side. See the [Notifications guide](Docs~/notifications.md).
- **Both template reads are game-scoped, not player-scoped.** They authenticate with the API key alone, so unlike everything else on this provider they work signed out, and they cache per game rather than per player.
- **`PendingSchedule.TemplateName`**, so a locally tracked reminder can be identified by the name it was scheduled with. `TemplateId` remains, now carrying the ID that name resolved to.
- **`FlockErrorCode.NotificationTemplateNotFound`** (`notification_template.not_found`), returned when the game has no active template of that name.
- **`FlockEvents.OnNotificationReceived`** (`Action<Notification>`) — raised for each notification the SDK hasn't surfaced before, seen during `GetInboxAsync` or `GetSummaryAsync`, once each and **oldest first**. Not a poller: it rides the fetches the game already makes and adds no traffic, because there is no realtime channel and the SDK deliberately doesn't poll. The **first fetch for a player is silent**, seeding a watermark so an existing inbox doesn't arrive as a burst on launch. One event covers schedules, triggers and campaigns alike — the payload already separates them (`CampaignId`, or `trigger_id` in `Data`), so three events would triple the surface to express what one `if` answers.
- **The seen-watermark is player-scoped state, not cache** — it survives `ClearCache()` alongside the pending-schedule list, so dropping cache can't replay notifications the game already handled.
- **EditMode tests**: the resolved ID — never the name — reaching `template_id`, the name escaped into the query rather than a path segment, `locale` forwarded only when supplied, the session memo collapsing repeated lookups into one round trip, an unknown name failing before anything is scheduled, and the catalog read working signed out. Plus the received-event contract: the silent first fetch, one raise per new notification, no re-raise on refetch, oldest-first ordering, the summary read raising it too, and the watermark surviving `ClearCache()`.
- **`Docs~/events.md` gained a Notifications section.** It documented neither notification event before — `OnUnreadCountChanged` had shipped in 1.29.0 undocumented there.

### Changed
- **BREAKING: `ScheduleAsync` now takes the template's *name*, not its ID.** The parameter is still a string in the same position, so existing calls keep compiling and fail at runtime instead — a call that passes an ID now raises `notification_template.not_found`. Swap the ID for the template's dashboard name. This retires the documented limitation that IDs had to be obtained out-of-band: `/v1` had no route exposing them until now, which is why the surface shipped ID-based in 1.29.0.
- **`ScheduleAsync` gained an optional `locale`** — the `by-name` route's own query parameter, threaded through so a name-only surface can still reach a specific localisation. It sits after `channels` and before the `CancellationToken`; a caller that passed a `CancellationToken` positionally into that slot gets a compile error, not a silent behaviour change.
- **`ClearCache()` now also drops the template memo.** Pending schedules still survive it.

### Notes
- Resolution costs one extra round trip the first time a name is used and is memoized for the rest of the session, so scheduling the same template repeatedly does not pay it again. The lookup runs after the empty-name and signed-in guards, so neither spends a request.
- A template may exist in several locales under one name; the server prefers English and falls back to the first locale on file. The client projection carries no `locale` field, so `GetTemplatesAsync` returns one entry per locale sharing a name and differing only by ID — use `GetTemplateByNameAsync(name, locale)` when that matters.

## [1.31.0]

### Added
- **Account linking.** `FlockClient.Instance.Authentication` can now attach extra credentials to the signed-in player — the "I played as a guest, now let me keep my progress" flow: `LinkEmailAsync`, `LinkDeviceAsync`, `LinkGoogleAsync`, `LinkAppleAsync`, `LinkSteamAsync`, `LinkFacebookAsync`, `LinkDiscordAsync`, plus `UnlinkAsync(FlockCredentialProvider)` and `GetLinkedAccountsAsync()`. See the [Authentication guide](Docs~/authentication.md).
- **Every call returns the player's full updated credential list**, so a link or unlink doubles as a refresh. `PlayerLinkedAccount` carries the provider, the provider-side user id, the email, and `EmailVerified` — plus `ProviderType`, a typed view you can hand straight to `UnlinkAsync`.
- **`FlockEvents.OnAccountLinked` / `OnAccountUnlinked`.** `Action<FlockCredentialProvider>`, raised only on success — one place to refresh an account-settings screen.
- **Four new `FlockErrorCode` members**: `PlayerAccountAlreadyLinked`, `PlayerAccountNotLinked`, `PlayerCannotUnlinkLastCredential`, `PlayerInvalidLinkRequest`. The two worth handling are the credential already belonging to another player, and the server refusing to remove a player's last remaining way back in.
- **EditMode tests**: exact request-body shape per route (including the OAuth routes' bare `token`, which is *not* the login routes' `id_token`/`session_ticket`), the `device_id` wire segment, the root — not enveloped — response contract, the bearer-only guards firing before any request, the events, the coded-error mapping, and the password-reset gate opening and re-closing.

### Changed
- **`ResetPasswordAsync` now accepts a linked email**, not only an email sign-in. It previously required `_currentAuthMethod == Email` and threw for a device or social session even when the account had an email credential the server would have honoured. The check is scoped to the current session and never persisted — it resets on logout and on every new session (login *or* restore), so one player's linked email can't leak into the next player's session on a shared device. After a restore the SDK doesn't know what's linked until you call `GetLinkedAccountsAsync()`. This only widens the gate — nothing that worked before now throws.

### Notes
- Credential state is **never cached** — same rule as bans and inventory — and linking is **never queued offline**: a link that may have landed is never re-sent, since the retry would come back as `account_already_linked`.
- There is no account-merge flow. When a credential already belongs to another player the server returns `account_already_linked` and the choice (sign in as that player instead, or cancel) belongs to your game.
- The unversioned `POST /player/{player_id}/link-oauth/{login_type}` route is superseded by `/v1/player/link/oauth/{provider}` and is deliberately not called.

### Fixed
- **Package Builder crash on the provider-stripping UI.** The Leaderboard manifest entry had been fused with the Notification entry and left `DependsOn` null, which the dependency walk dereferences unguarded.

## [1.30.0]

### Added
- **Leaderboards.** `FlockClient.Instance.Leaderboard` reads standings, the signed-in player's rank, and an around-me slice, all addressed by **board name**: `GetByNameAsync`, `GetStandingsAsync`, `GetMyRankAsync`, `GetAroundMeAsync`, `ResolveIdAsync`. There is no score-submit call by design — a board projects over a player-data field, so writing that field through the command surface is what moves a player. See the [Leaderboards guide](Docs~/leaderboards.md).
- **Board configuration and formatting helpers.** `GetByNameAsync` returns the board's `ValueType` / `Direction` / `Aggregation` / `WindowType` / `Scope` as typed enums, plus `IsHigherBetter` (high-score vs best-time) and `FormatScore(double?)`, which renders a score the way the board measures it — including `m:ss.fff` for duration boards, whose scores are **seconds** (hence `FlockLeaderboardValueType.DurationSeconds`). A null score, meaning an unranked player, formats as an empty string.
- **Window selection.** `FlockLeaderboardWindow.Current` (default, the board's live window), `.Season("id")` for a finished season, and `.Period("2026-W31")` for a raw period key. The window is a *key*, not the board's `WindowType`.
- **EditMode tests**: envelope handling on all four routes, query/window/paging wire shape, name encoding, resolve memoization, the bearer-only guards firing before any request, unknown-name short-circuit, offline relaunch (resolve *and* data served from snapshots), per-player rank scoping, and the formatting helpers.

### Notes
- Reads are snapshot-cached like the rest of the SDK, with my-rank/around-me scoped per player. The first read of a board costs two calls (name lookup + data) and later reads cost one; `Leaderboard.ClearCache()` drops both layers.

## [1.29.0]

### Added
- **Notification inbox.** `FlockClient.Instance.Notification` exposes `GetInboxAsync`, `GetUnreadCountAsync`, `GetSummaryAsync`, `MarkReadAsync` and `MarkAllReadAsync`. Reads are snapshot-cached per player, so one player's inbox is never served to the next on a shared device. See the [Notifications guide](Docs~/notifications.md).
- **`FlockEvents.OnUnreadCountChanged`.** Drives a mailbox badge without any polling: the SDK deliberately runs no background loop (these calls are metered), so the event fires whenever a call returns a server-reported count, and only when the value changes.
- **Notification scheduling.** `ScheduleAsync` asks the server to deliver a dashboard-authored template to the signed-in player later — by `TimeSpan` delay or an absolute `DateTime` — with `CancelScheduledAsync` to undo it. Channels are a `[Flags]` enum (`FlockNotificationChannels`); leaving it `None` uses the template's own channels.
- **Pending-schedule tracking.** `GetPendingSchedules()` and `CancelAllScheduledAsync()`. The id returned by `ScheduleAsync` is the only handle on a pending notification and the API has no route to list them, so the SDK persists its own record (player-scoped, dropped once the delivery time passes, preserved across `ClearCache()`).
- **Typed accessors for a notification's `data` payload.** `TryGetData<T>`, `GetData<T>` and `GetDataAs<T>` on `Notification`. JSON round-trips into `Dictionary<string, object>` as `long` for whole numbers, `double` for decimals and `JObject`/`JArray` for nested values, so a direct `(int)` cast throws on an ordinary payload and nested access leaks `Newtonsoft.Json.Linq` into consumer code. These normalise it and never throw — a missing key, null `data`, or an unconvertible value returns the fallback.
- **One-call push registration on iOS.** `RegisterThisDeviceAsync()` requests permission, registers with APNs, obtains the token and sends it — no token argument. Enabled by installing `com.unity.mobile.notifications`; the SDK's asmdef carries a `versionDefines` entry so the define appears automatically and consumers without the package are unaffected. It stays an **optional** dependency: the SDK still ships with `com.unity.nuget.newtonsoft-json` as its only hard requirement. Android can't work this way — an FCM token comes from Google's messaging client, which ships as the Firebase SDK and cannot be a package dependency — so there it throws with that explanation and you use the token overload.
- **Push device-token registration.** `RegisterDeviceTokenAsync` and `UnregisterDeviceTokenAsync`. The platform is detected from the running build, with an explicit `FlockDevicePlatform` overload when the token comes from elsewhere. On a platform the push backend has no value for — PC, Mac, Linux, console, and the Editor — registration **throws instead of guessing**, because a token filed under the wrong platform fails silently at delivery time rather than at the call site. The SDK cannot obtain the token itself (Unity has no first-party FCM/APNs): get it from Firebase or `com.unity.mobile.notifications` and pass it in. Logout does not unregister — `Logout()` is local-only by design, so call `UnregisterDeviceTokenAsync` first on a shared device.

### Fixed
- **Money-safety retry tests could not fail.** The shared test harness pins `MaxRetries = 0`, so `Purchase_ServerError_NotRetried_Throws` held regardless of the `idempotent:` flag it claimed to verify. Those tests now raise the retry cap through the existing config hook and are paired with a 408 contrast case (provably-unprocessed failures *do* retry), which is what proves the assertion measures idempotency. `AddGameFunds` had no non-retry test at all and now has both halves. No runtime change.

### Known limitations
- **`ScheduleAsync` requires the notification template's ID, not its name** — a name returns `404 "Notification template not found"`. No `/v1` route exposes template IDs and the dashboard does not display them, so the ID must be obtained out-of-band. Backend gap, tracked separately.
- **Push delivery exists server-side** (confirmed 2026-08-05), but no push has yet been observed landing on a physical device from this SDK. The registration call is wired; obtaining the token is still the game's job (Firebase on Android, `com.unity.mobile.notifications` on iOS).
- **Desktop cannot receive push at all**, and no backend change can fix it: push requires an OS-level service (FCM / APNs / Web Push), and Windows standalone, Linux, and console have none reachable from a generic backend. The API's platforms are `android`, `ios`, `web`. On desktop the inbox and email are the only delivery paths.


## [1.28.0]

### Fixed
- **WebGL: a stray space in the configured API URL no longer breaks all requests.** `FlockInitConfig` now trims `apiUrl`. A leading space made WebGL's `UnityWebRequest` fail its `http://` absolute-URL check, so calls resolved relative to the page origin and 404'd against the host server. `HttpClient` on Editor/standalone tolerated it, so it only surfaced in WebGL builds. One-line guard at the single config chokepoint — no API change.

### Changed
- **"Game ID" → "Game Name" in user-facing copy.** Config tooltip and validation message, the editor window, the bootstrap log line, the README, and the in-editor guide now read "Game Name" (the value is the game's dashboard name). Label and documentation only — the `gameId` field and public API are unchanged (non-breaking).

### Added
- **Command offline-queue tests.** EditMode: `update_player_data` offline replay serializes `data` as an object (not the `DataField` array), and repeated offline writes to the same field are last-write-wins in replay order. PlayMode `FlockCommandConcurrencyTests`: the flush single-flight guard makes a second flush invoked during an in-flight POST a no-op, so the queue is never double-POSTed.

## [1.27.0]

### Fixed
- **`Commands.UpdatePlayerDataAsync` no longer fails with HTTP 422.** The update payload's `data` was serialized as the internal `DataField` descriptor array rather than the flat `{field: value}` object the backend requires — a regression from the codegen-command rework that retyped the request model to `List<DataField>`. It now flattens to the expected object, so the live call *and* the offline-queued replay send the correct shape. No API change: `UpdatePlayerDataAsync(playerDataId, List<DataField>)` and the generated typed `UpdateAsync()` accessors are unchanged; only the wire payload is corrected.

### Added
- **Per-feature EditMode/PlayMode test suite.** Catalog-driven coverage across the SDK surface (auth/init guards, player-data reads, game/config, shop, offline assets, snapshot store, retry, 401→refresh, command offline-queue, session snapshot) on a shared `Flock.Tests.Support` harness (`FlockFakeTransport` + `FlockTestClient`), with a PlayMode assembly for the concurrency cases. Includes a wire-shape guard asserting the `update_player_data` payload serializes as an object, locking in the fix above.

## [1.26.0]

### Added
- **Complete coded-error coverage.** `FlockErrorCode` now mirrors the backend OpenAPI `detail.code` set (57 codes). Added the five previously-missing player codes: `player.invalid_reset_code`, `player.invalid_verification_code`, `player.no_email_account`, `player.player_not_found`, and the now-shipped name conflict. Every server error carries a typed `FlockException.ErrorCode` — catch and branch on it (e.g. `catch (FlockException ex) when (ex.ErrorCode == FlockErrorCode.ShopInsufficientFunds)`).
- **`FlockException.IsAlreadyRegistered()` extension.** A readable check for the register/login "this identity already belongs to an account" group (email/device/OAuth). A taken display name is deliberately excluded — it's a different fix.
- **EditMode tests**: name-conflict pipeline path (`player.name_already_registered` → `FlockValidationException`) and direct coverage for the `IsAlreadyRegistered()` grouping.

### Changed
- **Name conflict is now a coded error.** The provisional `FlockErrorCode.PlayerNameAlreadyTaken` is replaced by the shipped `FlockErrorCode.PlayerNameAlreadyRegistered` (HTTP 400 → `FlockValidationException`). Registering with a taken `name` throws with this code instead of the earlier unhandled `500`; catch it to prompt for another name. Migration: if you referenced `PlayerNameAlreadyTaken`, switch to `PlayerNameAlreadyRegistered`.
- `FlockAuthProvider`'s internal already-registered check now delegates to the shared `IsAlreadyRegistered()` extension (one source of truth).

### Documentation
- New [Error handling](Docs~/errors.md) guide: the `FlockException` hierarchy, `.Code`/`.ErrorCode`, the full `FlockErrorCode` list, and the throw-vs-branch pattern. Linked from the README feature guides.
- README gains a short "Error handling" section.
- [Authentication guide](Docs~/authentication.md): the `name` registration note now documents catching `PlayerNameAlreadyRegistered`.
- [ARCHITECTURE.md](ARCHITECTURE.md): removed the resolved name-collision entry from the backend-backlog list.

## [1.25.0]

### Added
- **Password reset.** `Authentication.ForgotPasswordAsync(email)` emails a reset code (the backend always reports success, so account existence is never revealed); `ResetPasswordAsync(email, code, newPassword)` sets the new password and throws on a bad or expired code.
- **Email verification.** `Authentication.SendEmailVerificationAsync()` emails a verification code; `VerifyEmailAsync(code)` marks the address verified. Neither enforces a sign-in client-side (the spec marks the bearer token optional on both routes; it's attached automatically when a player is signed in). Note: the backend does not yet expose a readable "is verified" flag, so verification can't be queried back — tracked as a backend gap.
- **Server-side token revocation.** `Authentication.RevokeTokenAsync()` kills the signed-in player's refresh token on the server (logout hardening / stolen-token response); already-issued access tokens live out their TTL. `Logout()` stays local-only, matching the Firebase/PlayFab/UGS convention — compose `await RevokeTokenAsync(); Logout();` for a full sign-out.
- **Name preflight.** `Authentication.IsNameAvailableAsync(name)` checks display-name availability before registering (advisory — a race can still lose at register time).
- **EditMode tests**: `FlockAuthEndpointsTests` (endpoint path constants incl. offline-replay paths and query escaping, request/response wire contracts for the new auth calls); `FlockAuthProviderTests` (behavioral coverage through the real client with a scripted fake transport — the full login → get data → logout → re-login → get data lifecycle, silent 401→refresh→retry, session restore incl. expired-token refresh and relaunch persistence, already-registered swallow, logout event/persistence semantics, email-gated password reset, revoke confirmation/fail-fast, and the Facebook/Discord `login_type` literals).

### Changed
- **Endpoint paths centralized.** Every relative API path the SDK calls now lives in the internal `FlockEndpoints` class (`Runtime/Http/FlockEndpoints.cs`) instead of ~55 scattered string literals — one place to view or diff the wire surface against backend spec updates. Pure refactor; no wire behavior change. Codegen-generated command paths remain dynamic by design.

## [1.24.0]

### Added
- **Unexpected-termination detection.** If the previous run died without a clean quit (crash, hang force-kill, foreground OOM, power loss), the SDK detects it on the next launch and queues one `app_termination` analytics event: `previous_session_id`, `classification` (`background_kill` = died while backgrounded — OS eviction / swipe-close; `abnormal` = died foregrounded without Unity's quit path), `last_alive_at`, `unhandled_exception_count` (context only — an unhandled managed exception does not crash a Unity app, so it never drives classification), `app_version`, `sdk_version`. Implemented as a tombstone marker in PlayerPrefs owned by the new internal `FlockTerminationTracker` — `FlockSession` and its wire payloads are untouched. Alt-F4 / window close is a clean exit (no event); mobile swipe-close reports `background_kill` (the app switcher backgrounds the app first). Requires `PersistSessionOnDisk`; disabled in the Editor and on WebGL; consent-gated like all analytics. The marker clears only after the event's durable enqueue, so a failed write retries next launch.
- **`Analytics.FlushAsync(ct)`.** Awaitable drain of everything queued (session ends first, then events, then logs) for the rare "make sure it landed before X" moment — the one real await in the tracking surface. Automatic flushing (interval/pause/session end/login) makes calling it optional. Transient failures keep records queued; never throws.
- **EditMode tests**: `FlockTerminationTrackerTests` (classifier matrix, marker round-trip, malformed-marker tolerance, lifecycle persistence); `FlockAnalyticsConsentTests` gained `FlushAsync_NoConsent_DoesNotThrow` and moved the log-method assertions to the new sync API.

### Changed
- **BREAKING: enqueue-only log APIs are now synchronous.** `LogExceptionAsync` (both overloads) → `LogException`, `LogErrorAsync` → `LogError`, `LogEventAsync` → `LogEvent` — all `void`, `CancellationToken` parameters removed. These methods only ever wrote to the on-disk queue; the old `await` resolved on enqueue, not on delivery, which read as a false server acknowledgment. This matches the fire-and-forget convention of GameAnalytics / Firebase / Unity Analytics; delivery still happens on the flush triggers, and `FlushAsync` is the explicit await when delivery matters. Migration: drop the `await` and the `Async` suffix at each call site.
- The internal tracking path follows suit: `TrackEventAsync` → private `TrackEvent` (returns the cache enqueue handle), `EnqueueAndSendLogAsync` → `EnqueueLog`, and the global Unity exception handler is a plain sync handler instead of `async void`.

### Fixed
- **Version drift.** `package.json` stayed at `1.19.0` while releases `1.20.0`–`1.23.0` shipped (changelog numbering was correct; the manifest bump was skipped four times). Realigned: `package.json` and `FlockSdkVersion.Current` now both say `1.24.0`. The bump-together-in-one-commit rule now genuinely includes the changelog entry as the third leg.

### Documentation
- README Analytics section rewritten around the real public surface: sync log examples, the new `FlushAsync`, and a new "Unexpected-termination detection" subsection. Removed `TrackEventAsync`/`TrackEventsAsync` examples — those methods were never public (commented out in `IAnalyticProvider` pending the analytics cleanup), so the examples couldn't compile for a consumer.
- [ARCHITECTURE.md](ARCHITECTURE.md): `FlockTerminationTracker` / `FlockTerminationMarker` entries under Runtime/Analytics.
- QuickStart sample and its README updated to the sync `LogEvent` (status line now says "queued", which is the truth the old await obscured).

## [1.23.0]

### Added
- **Analytics consent gate.** `FlockClient.Instance.Analytics` gains `HasConsent`, `SetConsent(bool)`, and `EraseLocalAnalyticsData()`. The switch gates session lifecycle (device/FPS/screen-view capture), behavioral event tracking, and log/crash events (`LogExceptionAsync`, `LogErrorAsync`, `LogEventAsync`) — all carry player-identifiable data. `RecordTransactionAsync` is the one exception, unaffected by consent, since purchase records typically need financial/tax retention independent of tracking consent. `FlockAnalyticsConfig.RequireExplicitConsent` (default `false`) switches between today's opt-out behavior (collection runs once authenticated, unchanged for existing integrations) and a real opt-in gate where no session/event/log tracking starts until the game calls `SetConsent(true)`. The decision persists across launches. New `FlockEvents.OnConsentChanged` event. `EraseLocalAnalyticsData()` is local-only — it clears events, session-end records, and log/crash events queued on-device but not yet sent; there's no backend endpoint yet to delete analytics already ingested by the server. Editor: new checkbox in Qwacks > Flock's Analytics section.
- `FlockSession.Discard()` — internal session-stop path used by consent revoke; stops the session without spooling a final session-end record (distinct from `End()`/`Reset()`, which do).
- **EditMode tests**: `FlockConsentStoreTests`, `FlockEventCacheClearTests` (first coverage for the existing, previously-unused `IEventCache<T>.Clear()`), `FlockSessionDiscardTests`, `FlockAnalyticsConsentTests`.

### Fixed
- `FlockBehaviour.Instance` called `DontDestroyOnLoad` unconditionally, which throws outside Play Mode — guarded with `Application.isPlaying`. Unmasked by the first EditMode tests to construct a live session; no behavior change in Play Mode.

### Documentation
- README: new "Consent" subsection under Analytics.

## [1.22.0]

### Added
- **Achievement codegen.** Sync now generates `Flock.Generated.Achievements.FlockAchievementId` — an enum of the fields on the player template tagged `achievement` (each member carries a `/// <summary>raw_name</summary>` doc) — plus an **additive** `UnlockAchievementAsync(FlockAchievementId)` extension on `FlockCommandProvider` that resolves the achievements row and maps the enum back to the raw `achievement_name`. The raw-string overload stays public (same additive pattern as the shop `FlockFundId` methods); the typed one is the recommended, typo-proof path. No new endpoint — achievements come from the player-template fetch already in the sync.
- **Achievement details config.** A game config tagged `achievement` (a list of entries, each with a `name`) wires to the enum: the entry's `name` is generated as `FlockAchievementId` via a generated `FlockAchievementIdConverter`, and a `GetAchievementDetailsAsync(FlockAchievementId)` extension on `FlockConfigProvider` returns the matching entry. (The canonical `/achievement` resource is OAuth2/dashboard-only, so codegen sources details from a game config it can reach with the API key.)
- **Catalog achievements section.** `FlockContentCatalog` gained an `achievements` list (name + type), surfaced as its own foldout in the inspector, so designers can see the available `FlockAchievementId` members without reading generated C#. The `achievement`-tagged template is no longer also duplicated under Player Templates.
- **`SchemasManifest.AchievementCount`** const, alongside the existing template/config/shop counts.

### Changed
- **Cache normalization in `FlockConfigProvider` / `FlockShopProvider`.** Each now keeps one canonical id-keyed dictionary per entity (configs, patches, shops, shop items); by-name/by-tag/by-schema/by-version lookups are id indexes into that store instead of separate copies of the full objects. A side effect: fetching by one key now warms the others for free (e.g. `GetGameConfigsAsync` also satisfies a later `GetConfigByIdAsync` for the same id without a new request), and list-returning methods always hand back a fresh `List<T>` instead of the cached reference.
- **`FlockProviderBase` snapshot-scope helpers.** `FetchWithSnapshotAsync(category, ...)` now resolves `{GameVersionId}/{category}` internally instead of every call site spelling out `GetSnapshotScope(SnapshotCategory)`; added matching `DeleteSnapshotCategory` / `TryReadSnapshot` / `WriteSnapshot` wrappers for the callers that weren't going through `FetchWithSnapshotAsync`. The one caller needing a raw, pre-composed scope (`FlockGameProvider`'s by-name version lookup, which intentionally stays on `BootstrapScope` instead of nesting under `GameVersionId`) now calls a separate `FetchAtScopeAsync`, so that exception stays explicit instead of relying on parameter-shape coincidence.

### Removed
- **`FlockSchemaProvider` / `Client.Schema`.** Dead code — unreferenced anywhere in the SDK or codegen, and 3 of its 4 methods duplicated endpoints `FlockConfigProvider` already fetches and caches. `ISchemaProvider`'s `SchemaTag` enum and the `SCHEMA` provider-strip unit (still gating the codegen tree) are unaffected.

### Fixed
- **Offline write queue is now player-scoped.** The pending-writes queue was keyed only by game version and its in-memory copy survived a player switch, so Player A's queued offline writes could replay under Player B after an account switch. The queue is now keyed by player id and reloads whenever the signed-in player changes — each player's writes stay isolated and replay only when that player signs back in.
- **`FlushPendingWritesAsync` single-flight guard** moved into the method itself, so a manual call can no longer race the auto-flush and double-POST a non-idempotent queued command.
- **Analytics auth-id rewrite race.** Stamping the player id onto anonymously-cached events at login could race an in-flight flush and delete freshly-attributed files before they were sent (attribution lost). The flush now marks its batch in flight and the rewrite skips in-flight files.
- **Token-refresh piggyback** no longer assumes the refresh token rotates: queued waiters detect a completed refresh via a generation counter, so a backend that re-issues the same refresh token won't cause redundant refresh POSTs.
- **Atomic snapshot writes.** `FlockSnapshotStore.Write` uses `File.Replace` instead of delete-then-move, closing the crash window that could lose the prior snapshot.
- **Optimistic-row eviction** on a permanently-rejected queued write no longer discards sibling writes' overlays for the same `player_data_id`.
- Removed a dead, never-read `etag` field from the snapshot envelope.

### Documentation
- README codegen section: achievement enum generation, the achievement details config + `GetAchievementDetailsAsync`, and a `FLOCK_NO_PLAYER` + codegen note; the quick-start examples now use `FlockAchievementId`.
- [ARCHITECTURE.md](ARCHITECTURE.md): dropped the `FlockSchemaProvider` entry from the Runtime/Providers list and folder overview (removed above).

## [1.21.0]

### Added
- **Download progress.** `DownloadAsync<T>` and `PreloadAsync` now accept an `IProgress<float>` parameter (0 → 1); batch and predicate overloads aggregate across all assets via `Interlocked.Increment`.
- **Concurrent download throttle.** `FlockInitConfig.AssetMaxConcurrentDownloads` (default `4`) caps parallel S3 fetches during batch calls via `SemaphoreSlim`. Set `0` or negative to remove the limit.
- **Predicate-based preload.** `PreloadAsync(Func<AssetSchema, bool> predicate, IProgress<float>, CancellationToken)` warms the disk cache for any matching assets in the catalog without decoding into a Unity type.
- **`GetUncached(IEnumerable<AssetSchema>)`** — filters a list to only entries not yet on disk; useful for building a targeted prefetch queue.
- **EditMode tests** (`FlockAssetProviderTests`) — cache hit/miss/eviction and `GetUncached` coverage; `Runtime/AssemblyInfo.cs` adds `InternalsVisibleTo("Flock.Tests.Editor")` so `FlockAssetCache` is reachable from tests without becoming public.

### Changed
- `GetByNameAsync` now **throws `FlockException`** when the asset is not found instead of returning `null`. Update any `if (asset == null)` guards to `try/catch`.
- `DownloadToCacheAsync` (the internal preload path) writes directly via `UnityWebRequest.Get` without a `byte[]` intermediate copy — lower peak memory on large assets.
- `FlockSession` is only constructed when `AnalyticsConfig.Enabled = true`; previously it was always created, which called `DontDestroyOnLoad` at init time and crashed EditMode tests.

### Documentation
- README asset section updated: `GetByNameAsync` throw-on-miss note, progress overload example, predicate preload example, `GetUncached` example, batch concurrency note.

## [1.20.0]

### Added
- **`PurchaseStatus.Failed`.** `PurchaseAsync` now fires a `Failed` analytics transaction event before re-throwing on any purchase error — the `Started → Purchased / Failed` triangle is complete. Catch `FlockException` and inspect `ErrorCode` for the reason (e.g. `FlockErrorCode.ShopInsufficientFunds`, `ShopWalletNotFound`).
- **`GetMyInventoryAsync()` generated extension.** Codegen always emits a zero-arg `GetMyInventoryAsync(page, limit)` extension on `FlockShopProvider` that uses the signed-in player's id — no need to pass `CurrentPlayerId` manually.
- **`FlockShopItemId` XML doc comments.** Each generated enum member now carries `/// <summary>price currency — shop</summary>` (e.g. `100 Coins — Starter Pack`), visible on hover in the IDE.

### Changed
- `GetPlayerInventoryAsync` `playerId` is now optional (`= null`), defaulting to `CurrentPlayerId` — consistent with `PurchaseAsync`.
- Analytics `Amount` guard relaxed from `> 0` to `>= 0` so free (0-price) items no longer silently break `Started` / `Purchased` transaction recording.
- Removed stale "Tracking transactions is Not Supported" debug log from `RecordTransactionAsync`.
- Codegen (`ShopEmitter`): internal variable names corrected from `currencyIds`/`currencyId` to `currencyNames`/`currencyName`; `FlockFundId` members map currency names (not ids — the id endpoint is OAuth2/admin-only).

### Documentation
- README shop section: `GetPlayerInventoryAsync()` no longer passes `CurrentPlayerId` explicitly; added note that a `Failed` analytics event fires automatically on throw.

### Known issues / Backend backlog
- **IAP receipt validation absent.** No `/v1/shop/validate-receipt` endpoint — real-money Apple/Google purchases cannot be server-verified. SDK tracks `payment_provider` + `external_transaction_id` fields on analytics for when the endpoint lands.
- **`currency_id` analytics FK.** `POST /v1/analytics/transactions` rejects a null `currency_id` at the DB level despite the schema marking it optional; the SDK only has the currency name. Fix is backend-side (resolve name → id). Transaction analytics are swallowed via try/catch so purchases succeed.
- **Item stacks/quantities backend-blocked.** `PlayerInventorySchema` has no `quantity` field; one purchase = one record.
- **`MarkItemUsedAsync` not implementable.** `used_at` exists on the model but there is no PUT/PATCH inventory endpoint.
- Bundles, subscriptions, localized pricing, fraud/chargeback hooks, drop tables, and player-to-player trading are absent from the backend spec.

## [1.19.0]

### Added
- **Coded error contract.** Server 4xx/5xx responses now carry a machine-readable `{ "detail": { "code", "message" } }` envelope, surfaced on `FlockException.Code` (raw string, e.g. `player.email_already_registered`) and `FlockException.ErrorCode` (typed `FlockErrorCode`). The code is parsed once in the HTTP layer and stamped on every thrown `FlockException` (auth / validation / network). The new `FlockErrorCode` enum covers the current `/v1` codes with an `Unknown` fallback for an absent code or one this SDK version predates — `switch` on `ErrorCode` for handled cases, read `Code` for logging / forward-compat. Adds `FlockErrorCodes.Parse` and the `CodedErrorResponse` / `CodedErrorDetail` models.
- `client.Shop.GetByNameAsync(name)` — fetch a shop by name via `GET /v1/shop/by-name/{name}`; snapshot-cached and name-keyed like the other shop reads.
- EditMode tests: `FlockErrorPipelineTests` drives every `FlockException` type through a fake `IFlockHttpAdapter` and asserts the parsed `ErrorCode` (plus `FlockErrorCodes.Parse` unit checks); `FlockConfigResolutionTests` asserts patch-wins and no-patch → config-fallback through a URL-routing fake adapter.
- `ARCHITECTURE.md` — a contributor-facing code map plus "Backend backlog / known constraints", moved out of the README.

### Changed
- **`RegisterWith*` duplicate-skip is now code-based.** `IsAlreadyRegisteredError` matches the backend's coded `player.*_already_registered` errors via `FlockErrorCode` instead of substring-matching the message / body. (Tradeoff: drops tolerance for older backends that returned uncoded plain-text errors — intended for this release.)
- **Config values now resolve "patch, else config".** The generated `client.Config.Get<Name>Async()` accessors return the current game version's patch data, falling back to the config's own data when no patch exists (previously returned `default` / null). `ConfigAccessorEmitter` now emits a one-line `=> GetByConfigIdAsync<T>(SourceId, ct)` — re-sync to regenerate.
- **Breaking: config / schema / template reads are codegen-only.** The raw getters are now `internal`: `client.Config.GetAllAsync` / `GetByIdAsync` / `GetBySchemaAsync` / `GetGameConfigs*` / `GetPlayerFeaturesAsync`, all of `client.Schema.*`, and `client.Player.GetTemplates*` / `GetTemplateByIdAsync` / `GetTemplateByNameAsync` / `GetTemplateByTagAsync` / `GetTemplatePlayerDataAsync` are no longer public. Use the generated `Get<Config>Async()` / `Get<Template>Async()` accessors instead. Player **data** reads (`GetDataByIdAsync`, `GetAllDataAsync`, `GetBanAsync`) stay public.
- Internal: the `FlockEvents` internal raisers were renamed `Raise*` → `Invoke*` (no public surface change).

### Removed
- **Breaking**: the `ISchemaProvider` interface (the public `SchemaTag` enum stays). `IConfigProvider` is trimmed to `GetByConfigIdAsync<T>` and `IPlayerService` to the data / ban getters, matching the now-internal raw getters above.

### Documentation
- README — "Services" rewritten around the codegen accessors (raw getters described as internal); the registration note updated to the coded-error behavior and the duplicate-name caveat; the Offline-caching section condensed (full refresh table now in `ARCHITECTURE.md`); the "Backend backlog" section moved to `ARCHITECTURE.md`.

### Known issues / Backend backlog
- **Duplicate display name still isn't coded.** A unique-constraint collision on the player `name` currently comes back as an unhandled `500` (raw traceback), so it is *not* swallowed by `IsAlreadyRegisteredError` and surfaces as a thrown `FlockException` with `ErrorCode == Unknown`. A provisional `FlockErrorCode.PlayerNameAlreadyTaken` is reserved for when the backend returns a coded `400` (also an info-disclosure fix). Until then, pass `null` for `name` on `RegisterWith*` and collect the display name on a separate post-registration screen. See [ARCHITECTURE.md](ARCHITECTURE.md).

## [1.18.0]

### Changed
- **Money mutations no longer auto-retry ambiguous failures.** `client.Commands.AddGameFundsAsync` and `client.Shop.PurchaseAsync` are non-idempotent and carry no idempotency key, so on a lost response a blind retry could double-credit / double-charge. They now retry only failures the server *provably didn't process* — HTTP `408` / `429`, honoring `Retry-After` — and surface ambiguous failures (client timeout, dropped connection, `5xx`) to the caller, so wrap these calls in `try/catch`. Reads and the idempotent commands (`UpdatePlayerData`, `UpdatePlayerDataField`, `UnlockAchievement`) are unchanged.
- **Generated `UpdateAsync` is now an instance method** on each template type instead of an extension method, so it's available on the object with no extra `using Flock.Generated.Templates;`. The call site is unchanged (`await progress.UpdateAsync()`) and existing code keeps compiling; re-sync to regenerate. (Generated file renamed `FlockTemplateCommands.g.cs`.)
- `client.Shop.PurchaseAsync` — `playerId` is now optional and defaults to the signed-in player (`CurrentPlayerId`); existing two-arg calls still compile.

### Added
- **Shop codegen.** `Sync Schemas` now generates `Flock.Generated.Shops`: a typed `Get<Shop>ShopAsync()` accessor per shop, plus `FlockShopItemId` / `FlockFundId` enums of the available ids and generated `PurchaseAsync(FlockShopItemId)` / `AddGameFundsAsync(FlockFundId)` extension methods. `FlockFundId` members are the currency id (e.g. `_100`; currency names live only on an OAuth2 admin endpoint, unreachable with the SDK API key); the generated `AddGameFunds` sends the currency id and resolves `player_data_id` from the player's currency wallet (the row for the player template tagged `currency`) — codegen bakes that template's id so the row resolves directly, skipping a runtime template scan. The enum-typed methods exist only after a sync; the raw string methods remain. Shop changes are covered by the content-hash drift check.
- **`client.Commands.AddGameFundsAsync` and `UnlockAchievementAsync(achievementName)` no longer take `player_data_id`** — they resolve the current player's row from the player-template **tag** (`currency` / `achievement`). `AddGameFunds` has two public overloads: `(currency, amount)` resolves the `currency`-tagged template at runtime (`client.Player.GetTemplateByTagAsync`), and `(currency, amount, currencyTemplateId)` takes a known template id (codegen passes the baked id). (Breaking: the prior `(playerDataId, …)` signatures are removed.)
- EditMode tests (`RetryHandlerTests`) for the retry decision: idempotent ops retry transient failures; non-idempotent ops surface ambiguous failures and `5xx` but still retry `408` / `429`; permanent `4xx` is never retried.

### Fixed
- Generated command accessor XML doc no longer drops a word ("Send updated  of {Type}" → "Send the updated {Type}").

## [1.17.0]

### Added
- **Headless codegen for CI.** `Flock.Editor.Codegen.FlockCodegenCli.Sync` and `.Verify` run codegen from the command line (`-batchmode -executeMethod …`, without `-quit`). `Verify` writes nothing and exits non-zero when the committed generated code is stale versus the backend — usable as a PR gate. Exit codes: `0` ok / no drift, `1` could not run, `2` drift.
- **Schema content hash.** The generated `SchemasManifest` now bakes a `ContentHash` of the schema content (each template/config's id, name, tag, and field tree). `Verify` re-fetches and compares it, so field/type/tag edits *within* the same Game Version are detected — drift the Game Version ID check alone misses.
- EditMode tests (`Flock.Tests.Editor`) for the codegen pure logic: `SchemaHasher`, `CodeGenNamingHelpers`, `TypeMap`, and `FlockBuildGuard.GetBuildBlockReason`.

### Changed
- **Codegen sync is now fail-closed.** A failed schema fetch (offline, bad key, server error) throws instead of returning an empty snapshot, so the emitters no longer wipe `Templates/` / `Commands/` / `Configs/` and overwrite the manifest with empty stubs on a transient failure. Legitimately empty results still generate normally.

### Fixed
- In-product references to the editor window now use its real menu path, **Qwacks > Flock** (previously "Qwacks > Editor", which is not a menu), and codegen instructions point to its **Codegen** tab (previously "Flock > Sync Schemas", a menu that never existed) — across the README, runtime error messages, tooltips, the in-editor guide, and the Quick Start sample.

## [1.16.0] - 2026-06-19

### Added
- `client.Authentication.LoginWithFacebookAsync(facebookId)` and `LoginWithDiscordAsync(discordId)` — Facebook and Discord sign-in via the generic `POST /v1/player/login` route (the backend validates the provider id). Login only; see Known issues.
- `FlockAuthMethod.Facebook` and `FlockAuthMethod.Discord` — new auth-method enum values, surfaced on `FlockAuthInfo` through `FlockEvents.OnAuthenticated`.

### Documentation
- README — Facebook/Discord added to the auth provider list, the usage examples (login-only), and the `OnAuthenticated` event description.
- In-editor SDK Guide — provider list updated to include Facebook/Discord.

### Known issues / Backend backlog
- **Facebook/Discord are login-only.** There is no `register/facebook|discord` route, and the generic `/v1/player/register` accepts only email/password/name — so unlike Google/Apple/Steam these two have no registration method. Pending backend confirmation of whether first-time login auto-creates the player; if it does not, a register route is needed.

## [1.15.0] - 2026-06-18

### Added
- **WebGL HTTP support.** SDK HTTP now runs through an `IFlockHttpAdapter` seam selected per platform — `UnityWebRequest` on WebGL builds (where `System.Net.Http.HttpClient` has no transport), `HttpClient` everywhere else. The `FlockHttpClient` facade and all providers are unchanged. A custom transport can be injected via `FlockHttpClient.Configure(IFlockHttpAdapter)` (e.g. to mock HTTP in tests).
- `FlockInitConfig.HttpTimeout` (default 30s) — per-request timeout for API calls; the underlying client previously defaulted to 100s. Mirrored on the config asset and editor (Advanced > HTTP Retry Policy).
- `FlockInitConfig.AssetDownloadTimeout` (default off) and `FlockInitConfig.AssetDownloadRetryCount` (default 3) — opt-in per-download timeout and a download-specific retry count, independent of the API `RetryPolicy`. Modeled on Unity Addressables' `Timeout` / `RetryCount`. Mirrored on the config asset and editor (Asset Cache).
- `FlockSerializationException` — thrown when a 2xx response can't be turned into the expected type (malformed JSON or empty body). Non-retryable.
- `FlockException.Body` (raw server response body) and `FlockException.StatusCode` (moved to the base type, so auth/validation errors carry it too); `FlockNetworkException.RetryAfter`.
- Server `Retry-After` (delta-seconds or HTTP-date) is now honored on retry, bounded by `RetryPolicy.MaxDelay`.
- Asset downloads now retry transient failures through `RetryHandler` (backoff + jitter + permanent-4xx skip), re-issuing a fresh `UnityWebRequest` per attempt.

### Changed
- Error messages are stabilized and status-coded (e.g. `HTTP request failed (HTTP 500)`); the raw server body moved off the message onto `FlockException.Body` so error trackers bucket by type instead of payload. `FlockException.ToString()` appends `Body`, so console logs still show the server's reason.
- Malformed/empty 2xx responses now throw the non-retryable `FlockSerializationException` instead of a retried `FlockNetworkException`, and no longer trigger the offline snapshot fallback (which stays gated on `internetReachability` — the network is up in this case).
- Asset-download failures now carry `StatusCode` + `Body` and a stable message.

### Fixed
- Request cancellation now propagates as `OperationCanceledException` instead of being logged as a failed retry and surfaced as a `FlockNetworkException` (fixed in `RetryHandler` and `FlockProviderBase`).
- `IsAlreadyRegisteredError` now matches the server's "already registered" detail on `FlockException.Body` as well as the message, restoring the duplicate-registration skip after the body was moved off the message.
- `RetryHandler`'s jitter RNG is now thread-safe for concurrent retries (e.g. parallel asset downloads).
- `HttpRequestMessage` / `HttpResponseMessage` are now disposed per request.

### Documentation
- README "Platform notes" — WebGL note corrected: SDK HTTP works on WebGL via `UnityWebRequest`; only the asset/offline disk caches need disabling.

## [1.14.0] - 2026-06-17

### Added
- **Auto-Initialize On Load** (on by default): with `FlockConfig` set up, the SDK initializes itself at startup from `Assets/Resources/FlockConfig.asset` — no `FlockBootstrap` or `Create()` call — and restores a saved session in the background. Turn it off in Advanced Settings > Tools to drive init yourself (e.g. defer past a splash/EULA via `FlockBootstrap` or a manual `Create()`).
- **Lifecycle event replay.** `FlockEvents.OnInitialized` and `OnInitializationFailed` now replay to handlers that subscribe after init, so they fire reliably under auto-init (which initializes before scene scripts can subscribe).
- `FlockClient.InitializationError` exposes the last init failure (null after success), so a failed auto-init — which logs instead of throwing — is observable alongside `IsInitialized`.

### Changed — BREAKING
- **Synchronous init.** `FlockClient.CreateAsync` is replaced by synchronous `FlockClient.Create(config)`. The Game Version ID is now resolved at **edit time** (Qwacks > Editor) and baked into `FlockConfig`; runtime init makes no server call and works offline, including first launch. `FlockBootstrap.InitializeAsync()` is replaced by synchronous `Initialize()`; persisted-session restore runs in the background and reports via `FlockEvents.OnSessionRestored` (plus the `FlockClient.IsRestoringSession` flag), with no dependency on `FlockBootstrap`.
- A build guard fails the player build if the Game Version ID is unresolved (empty) **or has drifted from the generated schemas** (toggle in Advanced Settings > Tools).

### Removed
- Runtime Game Version name→ID resolution (`ResolveGameVersionAsync`) and its bootstrap-scope version snapshot. The codegen drift check now runs editor-side.

## [1.13.0] - 2026-06-16

### Added
- Editor Play-mode setup guard: entering Play with Flock not set up (missing/invalid `FlockConfig`, or a `FlockBootstrap` with no/invalid config) now shows a fixable dialog instead of failing silently at runtime. Per-project toggle via **Play-Mode Setup Guard** in Qwacks > Editor. Editor-only; no build impact.
- Quick-Start sample (`Samples/QuickStart/`): a single IMGUI script — with a `FlockBootstrap` in the scene it logs in with the device id, shows the player, fires a test analytics event, and reads player data. Bundled in the package and the `.unitypackage`.
- Setup checklist: the **Qwacks > Editor** Configuration tab now opens with a one-look **Setup** panel (FlockConfig asset · credentials · connection · scene bootstrap · schemas), each with a one-click fix. Consolidates the previously-scattered status signals; the connection check is cached per session and invalidated when credentials change.
- Qwacks > Editor: optional/tuning settings (debug logs, analytics, asset cache, HTTP retry, tools) moved to a new **Advanced** tab; the Configuration tab now focuses on the Setup checklist + credentials.

## [1.12.0] - 2026-06-12

### Added
- `FlockEvents` — static hub exposing 11 public SDK lifecycle events: `OnInitialized`, `OnInitializationFailed`, `OnShutdown`, `OnAuthenticated`, `OnTokenRefreshed`, `OnAuthExpired`, `OnLoggedOut`, `OnSessionStarted`, `OnSessionEnded`, `OnSessionPaused`, `OnSessionResumed`. Subscribe anytime (the hub never throws, unlike `FlockClient.Instance` pre-init); events are raised on the Unity main thread; a throwing subscriber is logged and never breaks the SDK or other subscribers. All subscriptions are cleared automatically on `Shutdown()` and on play-session start with domain reload disabled. Every raise is debug-logged with its subscriber count when `EnableDebugLogs` is on.
- Event payload types: `FlockAuthInfo` (`PlayerId` + `FlockAuthMethod`: Email/Device/Google/Apple/Steam/SessionRestore) and `FlockSessionEndedArgs` (`FlockSessionSnapshot` + `FlockSessionEndReason`: Logout/Timeout/Quit/Restarted/Manual). Sessions recovered from a crashed previous launch do not raise `OnSessionEnded`.
- `IAnalyticProvider.StartSessionAsync` / `EndSessionAsync` — manual session control is now on the public interface (`StartSessionAsync` was previously private on the concrete provider), making `AutoStartSession = false` actually usable and the existing README session examples compile. For game-defined session boundaries (foreground idle, kiosk user switching, consent toggles) — not needed on quit/logout, which end the session automatically. Manual end raises `OnSessionEnded` with reason `Manual`.

### Changed
- `FlockClient.OnSessionExpired` still works unchanged; its doc now points at `FlockEvents.OnAuthExpired` (same moment, clearer name — the old name collided with the analytics session concept).
- Internal: `FlockSession.End`/`Reset` now require an explicit end reason at every call site (no public API impact).

### Documentation
- README — "Events" subsection under Analytics: the full event table (lifecycle/auth/session), subscription contract, and an OnEnable/OnDisable example.

## [1.11.0] - 2026-06-10

### Added
- Offline caching layer: read-API responses are snapshotted to disk (`persistentDataPath/Flock/snapshots/{gameVersionId}/`) and served when the device is offline or the server is transiently unreachable. Online calls are unchanged — the server is always fetched first, and there are no TTL/freshness settings by design.
- `FlockInitConfig.EnableOfflineCache` (default `true`; set `false` on WebGL) and `FlockInitConfig.OfflineCacheDirectory`, mirrored on the config asset under "Offline Cache".
- Offline SDK init: `FlockClient.CreateAsync` snapshots the GameVersion name→id resolve and uses the last-known id when the network is unavailable, instead of failing after retry backoff. A first-ever run still requires network once. Authoritative 4xx responses (e.g. deleted version name) still fail init.
- Asset metadata index (memory + disk, merged on write): previously downloaded assets load fully offline, and `DownloadAsync` no longer pays a metadata round trip for known assets. `Asset.GetByNameAsync` resolves from the index after the first fetch instead of re-downloading the full list per call.
- Once-per-run caching for the `Schema`, `Game`, and `Shop` providers (`Config` and `Player` templates already had it), each with a `ClearCache()` that also deletes its disk snapshots. Schema shares the config snapshot scope — same endpoints, stored once.
- Command write-through: every game command applies its server-returned `PlayerData` row to the player cache (`PlayerProvider.ApplyServerPlayerData`), so reads after writes are current without manual `ClearCache()` or a refetch.
- `FlockNetworkException.IsPermanentStatus(int?)` — single shared transient-vs-permanent HTTP status rule (no status / 5xx / 408 / 429 are transient; other 4xx are authoritative).

### Changed
- `Shop.PurchaseAsync` reads the shop item from the cache after warmup (4 → 3 round trips). The purchase POST itself is never cached or queued; ban status, inventory, and transactions remain uncached and always live.
- `RetryHandler` and `FlockEventCache` now call the shared status rule instead of private duplicates (behavior unchanged).



## [1.10.0] - 2026-06-09

### Added
- `AssetSchema.ExtensionType` (string, nullable) and `AssetSchema.SizeBytes` (long?, nullable) — populated from the matching OpenAPI fields on `GET /v1/asset` / `GET /v1/asset/{id}` responses. Lets consumers inspect file type and size without downloading.
- `client.Asset.IsCached(string assetId, DateTime updatedAt)` and `client.Asset.IsCached(AssetSchema asset)` — predicate that returns `true` when a cache entry for the given asset + `UpdatedAt` exists on disk. Reports literal on-disk state and does NOT consult `EnableAssetCache`. Side effect: bumps the cached file's `LastWriteTimeUtc` on hit (matches the existing LRU lookup behavior).
- `client.Asset.PreloadAsync(string assetId, ...)` and `PreloadAsync(AssetSchema asset, ...)` — warms the disk cache without decoding into a Unity type. Internally routes through `DownloadAsync<byte[]>` but returns `Task` so the bytes don't leak through the API surface. Cache-hit short-circuits, so calling twice for an unchanged asset is cheap.

### Changed
- `AudioClip` downloads now resolve their Unity `AudioType` from `AssetSchema.ExtensionType` (`mp3` → `MPEG`, `wav` → `WAV`, `ogg` → `OGGVORBIS`, `aif`/`aiff` → `AIFF`) instead of always passing `AudioType.UNKNOWN`. Falls back to `UNKNOWN` when `ExtensionType` is null or unrecognized. Improves audio decode reliability on WebGL and mobile where `UNKNOWN` is brittle.
- Asset download now does a preflight cache-cap check using `asset.SizeBytes`: when `EnableAssetCache=true`, `AssetCacheMaxSizeMB > 0`, and `asset.SizeBytes > MaxSizeBytes`, caching is disabled for that specific download with a warning. The asset still downloads — only the cache write is skipped. Prevents the previous LRU-evict-every-other-asset thrash when one oversized asset alone exceeded the cap.

### Documentation
- README — short note above the asset examples framing Flock assets as "files on a CDN with metadata," not Unity bundles, and pointing prefab/scene/material use cases at Addressables. Helps new consumers avoid trying to use the SDK for content it isn't designed for.
- README — usage examples for `PreloadAsync` and `IsCached`.


## [1.9.0] - 2026-06-03

### Added
- `FlockAnalyticsConfig.EventBufferFlushIntervalSeconds` (default `10f`) — interval for the periodic analytics flush. The disk-backed event cache is now the single send path; entries drain on this interval plus session pause / session end / online-event triggers.
- `FlockClient.ApiVersion` const and `FlockClient.GetVersionedApiUrl()` (also on `IFlockClient`) — single source of truth for the `/v1` segment. Bump `ApiVersion` once when the backend cuts a new major API version.
- `client.Player.GetBanAsync(playerId)` — moved from `client.Ban.GetPlayerBanAsync(playerId)`. Endpoint (`GET /v1/player-ban`) unchanged.
- General `GameHub` changes for Editor, analytics logic, and `FlockClient`.
- `Flock.Models.TypedSchema` and `Flock.Models.DataField` — shared model types for the backend's new flattened typed-schema shape (one item per schema field with `Type` / `FieldName` / `TypeName`, recursively nested via `Schema` for objects/lists/dicts).
- `IList<DataField>.ToFlatObject()` extension — rebuilds a `JObject` from a flattened DataField list so generated `Get*Async` template accessors can deserialize the payload into a strongly-typed POCO via `.ToObject<T>()`.
- `IReadOnlyList<TypedSchema>.ToDataFieldList(object poco)` extension — inverse of `ToFlatObject`, walks the schema + a JObject view of a populated POCO to produce the flattened wire shape. Powers the generated command write path.
- Generated player template classes now expose `public static IReadOnlyList<TypedSchema> Schema { get; }`, initialized at codegen time from the template's typed schema. No runtime JSON parsing.
- Generated command accessors — one `UpdateAsync` extension method per template, declared on the template type itself so it lights up in IntelliSense on the instance: `await test.UpdateAsync()`. The method validates `template.PlayerDataId`, builds the flattened DataField list via `{Template}.Schema.ToDataFieldList(template)`, and routes through `FlockCommandProvider.UpdatePlayerDataAsync`.
- `client.Commands.UnlockAchievementAsync(playerDataId, achievementName)` — wraps the new `POST /v1/game_command/unlock_achievement` typed endpoint, returns the updated `PlayerData`.

### Changed
- **Behavior**: `TrackEventAsync` and the log-event tracking path no longer attempt a live send — every call enqueues to disk and returns. Drain happens via the new flush triggers, so server-side visibility lags by up to `EventBufferFlushIntervalSeconds` after a tracked event. Quit and end-session paths do a best-effort 2s flush before completing.
- `FlockSession.RecoverCrashedSession` → `RecoverOrphanedSession`. Recovered sessions are no longer flagged as crashes (see Removed).
- **Breaking**: `PlayerTemplateSchema.Schema` is now `List<TypedSchema>` (was `Dictionary<string, object>`), matching the OpenAPI flattened typed-schema shape on `GET /v1/player_template*`.
- **Breaking**: `PlayerTemplateSchema.Data` is now `List<DataField>` (was `Dictionary<string, object>`).
- **Breaking**: `PlayerData.Data` is now `List<DataField>` (was `Dictionary<string, object>`).
- **Breaking**: `GameConfigSchema.Schema` is now `List<TypedSchema>` (was `Dictionary<string, object>`); `GameConfigSchema.Data` and `GamePatchSchema.Data` are now `List<DataField>`. `GetDataAs<T>` routes through `Data.ToFlatObject().ToObject<T>()` to preserve the existing typed-deserialization contract.
- GameConfig codegen is back on the same walker player templates use — `GameConfigEmitter` emits typed `*Config` partial classes with `SourceId` / `SourceName` / `SourceTag` constants and a static `IReadOnlyList<TypedSchema> Schema { get; }` initialized at codegen time. `ConfigAccessorEmitter` re-emits `client.Config.Get{Name}Async()` extensions.
- **Breaking**: `FlockCommandProvider` posts to typed per-command endpoints (`/v1/game_command/update_player_data`, `/update_player_data_key`, `/add_game_funds`, `/unlock_achievement`) instead of going through `/v1/game_command/execute` with a `game_command_id` payload. All four methods drop the leading `gameCommandId` parameter and return `Task<PlayerData>` instead of `Task<List<GameCommandExecutionResult>>`. `UpdatePlayerDataAsync` also takes `List<DataField> data` instead of `Dictionary<string, object> data`.
- Codegen — `SchemaPropertyEmitter` walks the flattened `IList<TypedSchema>` shape recursively. `object` fields emit a nested partial class, `list`/`array` fields emit `List<T>`, `dict` fields emit `Dictionary<string, T>`, all resolved through the same walker. `TypeMap.MapTypeString` was renamed to `MapPrimitiveTypeString` and trimmed to primitive types only — composites are handled structurally by the walker.
- Codegen — generated `.g.cs` files use `using` directives (`System`, `System.Collections.Generic`, `Flock.Models`, `Newtonsoft.Json`, `Newtonsoft.Json.Linq`) instead of `global::`-qualified types in the body.
- Internal: `Editor/Codegen/Naming.cs` renamed to `Editor/Codegen/CodeGenNamingHelpers.cs`.

### Removed
- **Breaking**: `FlockBanProvider`, `client.Ban`, and the `FLOCK_NO_BAN` compile flag — folded into `PlayerProvider` (covered by `FLOCK_NO_PLAYER`). Migration: `client.Ban.GetPlayerBanAsync(id)` → `client.Player.GetBanAsync(id)`.
- `FlockSessionSnapshot.WasCrash` — session analytics no longer asserts crash status. A real crash reporter is out of scope for this layer.
- **Breaking**: `PlayerTemplateTag` enum. The `tag` field on `PlayerTemplateSchema` is `string` on the wire; the enum (used only by request-side models the SDK doesn't currently expose) will return when create/update endpoints are added.
- Dead internal models `PlayerDataRequest` and `UpdatePlayerDataRequest` — neither had callers.
- `FlockCommandProvider.ExecuteCommandAsync`, the `GameCommandExecutionRequest` / `GameCommandExecutionResult` models, and the `ICommandPayload` interface — the generic `/v1/game_command/execute` indirection is no longer in OpenAPI and is replaced by per-command typed endpoints.
- `Editor/Codegen/CommandLookup.cs` — placeholder command IDs are obsolete now that the SDK calls each command endpoint by name. Drop the file (and its `.meta`) from your project.
- The `Update{Template}FieldAsync(template, key, value)` extensions are no longer emitted — the simpler `Update{Template}Async(template)` method covers the typed-write use case end-to-end. Single-key writes remain available on `FlockCommandProvider.UpdatePlayerDataFieldAsync` directly.

### Known issues / Backend backlog
- **Registration error codes are unstructured.** `POST /v1/player/register*` failures come back as plain text with no error-code field. The SDK uses a temporary string-match heuristic (`IsAlreadyRegisteredError`) that detects "already / registered / exists / in use / taken" and returns `null` from `RegisterWith*` instead of throwing. This conflates name collisions with credential collisions, and breaks the moment the backend changes its error wording. **Workaround until the backend ships structured codes (e.g. `NAME_TAKEN`, `EMAIL_REGISTERED`):** pass `null` for `name` on `RegisterWith*` and collect the display name on a separate post-registration screen where retry-on-collision UX is natural. See [README "Backend backlog"](README.md#backend-backlog).

## [1.8.0] - 2026-05-01

### Added
- Codegen — `Flock > Sync Schemas` (or the editor window's Codegen tab) fetches player templates and game configs from the backend and writes typed C# accessors. Output defaults to `Assets/Flock/Generated/`; configurable per project via `FlockConfigAsset.generatedCodePath`.
  - One class per player template under `Flock.Generated.Templates.*Template` with `[JsonProperty]` fields matching the schema
  - One class per game config under `Flock.Generated.Configs.*Config`
  - `FlockPlayerProviderExtensions.Get*Async()` — typed wrapper that resolves the current player's PlayerData for the template via `Client.CurrentPlayerId`. No `playerDataId` argument needed at the call site.
  - `FlockConfigProviderExtensions.Get*Async()` — typed wrapper over `client.Config.GetByIdAsync<T>` using the config's `SourceId`
  - `FlockCommandProviderExtensions.Update*Async(template)` and `Update*FieldAsync(template, key, value)` — execute backend `UpdatePlayerData` / `UpdatePlayerDataKey` commands with the typed payload (requires `Editor/Codegen/CommandLookup.cs` to be filled in — see Backend backlog in the README)
  - `Flock.Generated.SchemasManifest` — records the `GameVersionId` the code was generated for
- `CodeGenValidator` — runs at SDK init and warns when the generated `SchemasManifest.GameVersionId` does not match the configured game version (re-run sync to clear it). Replaces the previous `SchemasManifestProbe`.
- `Flock > Clean Generated` — wipes the generated folder. Also exposed as a button in the editor window.
- `FlockConfigAsset.generatedCodePath` — project-relative output folder for codegen (default `Assets/Flock/Generated`). Must start with `Assets/`.
- `FlockBootstrap` MonoBehaviour — drop-in scene component that calls `FlockClient.CreateAsync(asset.ToInitConfig())` for you. References a `FlockConfigAsset` by reference, never copies values, so the asset stays the single source of truth.
  - `initializeOnAwake` toggle — disable to call `bootstrap.InitializeAsync()` yourself (e.g. after a splash screen or EULA gate)
  - `dontDestroyOnLoad` toggle — survives scene loads when the GameObject is at the scene root
  - `OnInitialized` / `OnInitializationFailed` events
  - Static instance check destroys duplicates with a warning
- `Qwacks > Editor` — new editor window with Configuration and Codegen tabs. Renders `FlockConfigAsset` directly via `SerializedObject`, so edits save into the asset with no separate Save step. Includes Test Connection, Locate Asset, Add Flock Bootstrap to Scene, Sync Schemas, and Delete Generated Code actions.
- `client.Player.GetMyDataByTemplateAsync(templateId)` — resolves the current authenticated player's PlayerData for a given template via `Client.CurrentPlayerId`. Per-player snapshot cache + in-flight de-duplication so concurrent reads share a single round-trip. Generated `Get*Async` extensions delegate to this.
- Codegen — `SchemaPropertyEmitter` now generates typed list classes for JArray schema fields. `[{ "field": "type" }]` becomes `List<*Item>` with a generated nested class for the element shape; `["typename"]` becomes `List<csType>`. Empty / mixed-shape arrays are skipped with a warning.

### Changed
- `FlockBehaviour.OnPause` event renamed to `OnAppBackgrounded` to disambiguate from gameplay pause. The Unity callback name (`OnApplicationPause`) is unchanged — it's just the SDK-internal event that was renamed. Internal-only API; no public surface affected.
- Editor window is now a thin view of `FlockConfigAsset`. The previous `EditorPrefs` mirror (`Flock_ApiUrl`, `Flock_ApiKey`, `Flock_GameId`, `Flock_GameVersion`, `Flock_EnableDebugLogs`, `Flock_GeneratedCodePath`) and the manual Save / Reset buttons have been removed — there's only one place values live now.
- Codegen output is sorted by source ID for stable diffs across server reorderings.
- Internal: `AccessorEmitter` renamed to `ConfigAccessorEmitter` for symmetry with `PlayerAccessorEmitter`.

### Removed
- `Qwacks > Configuration` menu item — replaced by `Qwacks > Editor`. The asset path is unchanged (`Assets/Resources/FlockConfig.asset`); existing saved assets continue to work.
- `ConfigPatchMerger` — was unused. Game patches are returned as-is from the backend.

## [1.7.0] - 2026-04-26

### Added
- `FlockAssetProvider` — new provider exposed as `client.Asset`
- `client.Asset.GetAllAsync` — list all assets for the game via `GET /v1/asset`
- `client.Asset.GetByIdAsync` — fetch a single asset by ID via `GET /v1/asset/{asset_id}`
- `client.Asset.DownloadAsync<T>` — generic typed download helper with four overloads:
  - `(string assetId)` — fetches the schema then downloads
  - `(AssetSchema asset)` — skips the lookup when the caller already has the schema
  - `(IEnumerable<string> assetIds)` — batch download in parallel
  - `(IEnumerable<AssetSchema> assets)` — batch download in parallel from pre-fetched schemas
  - Supported `T`: `Texture2D`, `Sprite`, `AudioClip`, `string`, `byte[]`
- `client.Asset.GetByNameAsync` — client-side stopgap that fetches all assets and filters by name (O(N) until a backend `/v1/asset/by-name/{name}` endpoint exists)
- Disk cache for asset downloads under `Application.persistentDataPath/flock_assets/`, keyed by asset ID + `UpdatedAt`. Subsequent downloads of the same asset version are loaded from disk via `file://` URLs so all `T` types still go through the existing `UnityWebRequest` extractor.
- `FlockInitConfig.EnableAssetCache` — toggle the disk cache (default `true`)
- `FlockInitConfig.AssetCacheDirectory` — override the cache directory; defaults to `Application.persistentDataPath/flock_assets/` when null/empty
- `FlockInitConfig.AssetCacheMaxSizeMB` — cap total cache size in MB; oldest entries are evicted (LRU) when exceeded. Default `100` MB; set to `0` for unlimited
- `client.Asset.CacheDirectory` — resolved absolute path of the active cache directory
- `client.Asset.ClearCache` — wipe the on-disk cache
- Cache safety: atomic writes (`.tmp` + move), automatic deletion of older versions of the same asset on `UpdatedAt` change, and asset ID sanitization to prevent path traversal
- README "Platform notes" — documents that the disk cache should be disabled on WebGL builds (`Application.persistentDataPath` is IndexedDB-backed and doesn't support synchronous file writes)
- `AssetSchema` model with `S3DownloadUrl` for direct downloads
- `IAssetProvider` interface
- `client.Config.GetPlayerFeaturesAsync` — get the feature config for the game version a player was last logged into via `GET /v1/game_config/player/{player_id}/features`, with typed `<T>` overload
- `client.Game.GetGameVersionByNameAsync` — fetch a game version by name via `GET /v1/game_version/by-name/{name}`
- `client.RefreshTokenAsync` — explicit token refresh via `POST /v1/player/token/refresh`; the SDK already refreshes silently on 401, this exposes manual control
- `client.OnSessionExpired` event — fires when a refresh attempt fails so the game can show a re-login UI
- `FlockBanProvider` — exposed as `client.Ban`
- `client.Ban.GetPlayerBanAsync` — fetch the active ban (if any) for a player via `GET /v1/player-ban`
- `PlayerBan` and `FeatureBan` models
- `IFlockClient` now exposes `Ban` and `Asset`

### Changed
- `IConfigProvider` extended with `GetPlayerFeaturesAsync` (and typed overload)
- All v1 endpoints in the OpenAPI spec are now implemented in the SDK

## [1.6.0] - 2026-04-22

### Added
- `FlockAuthProvider` — dedicated provider for all authentication flows, exposed as `client.Authentication`
- `client.Authentication.LoginWithGoogleAsync` / `RegisterWithGoogleAsync` — Google auth via `POST /v1/player/login/google` and `/v1/player/register/google`
- `client.Authentication.LoginWithAppleAsync` / `RegisterWithAppleAsync` — Apple auth via `POST /v1/player/login/apple` and `/v1/player/register/apple`
- `client.Authentication.LoginWithSteamAsync` / `RegisterWithSteamAsync` — Steam auth via `POST /v1/player/login/steam` and `/v1/player/register/steam`
- `client.Authentication.Logout` — clears local authentication state
- Models: `PlayerGoogleLoginRequest`, `PlayerGoogleRegistrationRequest`, `PlayerAppleLoginRequest`, `PlayerAppleRegistrationRequest`, `PlayerSteamLoginRequest`, `PlayerSteamRegistrationRequest`

### Changed
- **Breaking**: `LoginWithEmailAsync`, `LoginWithDeviceAsync`, `RegisterWithEmailAsync`, `RegisterWithDeviceAsync` moved from `FlockClient` to `FlockAuthProvider` — call via `client.Authentication.X` instead of `client.X`
- Token state on `FlockClient` is now only settable through the internal `SetTokens` entry point used by `FlockAuthProvider`; raw tokens remain private

### Removed
- **Breaking**: `client.ClearTokens()` — use `client.Authentication.Logout()` instead. Removed from `IFlockClient`.

## [1.5.0] - 2026-04-20

### Added
- `GetGameConfigsAsync(SchemaTag)` and `GetGameConfigsByVersionAsync(SchemaTag)` on `FlockConfigProvider` — fetch game configs filtered by tag (`currency`, `gameplay`, etc.) via `GET /v1/game_config` and `GET /v1/game_config/version`
- Both methods have typed `<T>` overloads using `GetDataAs<T>()`
- `PlayerProvider` — centralized provider for all player data and player template operations, replaces `PlayerDataProvider`
- `client.Player.GetTemplatesAsync` — list all player templates for the game version
- `client.Player.GetTemplateByIdAsync` — get a single player template by ID
- `client.Player.GetTemplateByNameAsync` — get a single player template by name
- `client.Player.GetTemplatePlayerDataAsync` — get all player data records for a template
- `PlayerTemplateSchema` model with `GetDataAs<T>()` helper
- `PlayerTemplateTag` enum (`gameplay`, `currency`, `achievement`)
- `IAnalyticProvider` interface — decouples analytics callers from the concrete provider
- `NullAnalyticsProvider` — no-op implementation used when analytics is disabled, eliminates null checks on `client.Analytics`

### Changed
- `PlayerDataProvider` renamed to `PlayerProvider`, exposed on `FlockClient` as `client.Player` (was `client.PlayerData`)
- `IPlayerService` updated to include all player template methods
- `IFlockClient.Analytics` now typed as `IAnalyticProvider` instead of `FlockAnalyticsProvider`
- `FlockAnalyticsProvider` now implements `IAnalyticProvider`
- Analytics no longer requires a null check before use — when `Enabled: false`, `client.Analytics` returns a `NullAnalyticsProvider` that silently no-ops all calls

## [1.4.0] - 2026-04-01

### Added
- Analytics system (`FlockAnalyticsProvider`) with full v1 endpoint coverage
- `client.Analytics.StartSessionAsync` — start a player session
- `client.Analytics.EndSessionAsync` — end the current session
- `client.Analytics.TrackEventAsync` — track a single event
- `client.Analytics.TrackEventsAsync` — track events in batch
- `client.Analytics.RecordTransactionAsync` — record a purchase/transaction
- `client.Analytics.RecordScreenView` — manually record a screen view
- `FlockBehaviour` — DontDestroyOnLoad singleton for Unity lifecycle events
- `FlockSession` — session state with pause tracking, FPS sampling, heartbeat, crash recovery
- `FlockAnalyticsConfig` — configurable session timeout, heartbeat interval, bounce threshold, FPS tracking
- `FlockSessionSnapshot` — serializable session state for persistence and server calls
- `FlockDeviceInfo` — captures platform, OS, device model, screen, memory, SDK version
- `FlockSdkVersion` — SDK version constant sent with session start requests
- `PatchAsync` on `FlockHttpClient` for the session end endpoint
- Session crash recovery via PlayerPrefs on next launch
- Session timeout detection on app resume (configurable, default 30s)
- Automatic analytics transaction recording on `Shop.PurchaseAsync`
- Analytics config exposed on `FlockConfigAsset` ScriptableObject

### Changed
- Renamed `Services` folder to `Providers` (`FlockGameService` → `FlockGameProvider`, `PlayerDataService` → `PlayerDataProvider`)
- `FlockInitConfig` now accepts `FlockAnalyticsConfig`
- `ClearTokens` resets the active analytics session
- `IFlockClient` now exposes `Analytics`, `HasActiveSession`, `CurrentSessionId`

## [1.3.0] - 2026-03-14

### Added
- Shop system (`FlockShopProvider`) with full v1 endpoint coverage
- `client.Shop.GetAllAsync` — list shops (paginated)
- `client.Shop.GetByIdAsync` — get shop by ID
- `client.Shop.GetItemAsync` — get shop item by ID
- `client.Shop.GetItemsByShopAsync` — get items by shop (with optional patch_id filter)
- `client.Shop.PurchaseAsync` — execute shop transaction
- `client.Shop.GetPlayerInventoryAsync` — get player inventory (paginated)
- Models: `Shop`, `ShopItem`, `ShopData`

### Changed
- Moved `PurchaseShopItemAsync` and `GetPlayerInventoryAsync` from `FlockCommandProvider` to `FlockShopProvider`
- `PlayerDataService` is now read-only (removed `CreateAsync` and `UpdateAsync` — use game commands instead)
- `PlayerDataService` uses API key headers instead of bearer auth (matching spec)

## [1.2.0] - 2026-03-07

### Added
- Game commands (`FlockCommandProvider`) for server-side operations via `POST /v1/game_command/execute`
- `client.Commands.UpdatePlayerDataAsync` — update player data through a backend command
- `client.Commands.UpdatePlayerDataFieldAsync` — update a single field in player data
- `client.Commands.AddGameFundsAsync` — add currency funds to a player
- `ICommandPayload` internal interface for type-safe command inputs
- Models: `GameCommandExecutionResult`, `PlayerInventory`

## [1.1.0] - 2026-02-25

### Changed
- Restructured config system: `client.Config` now returns game configuration data from `/v1/game_patch` endpoints
- `client.Patches` replaced by `client.Schema` for config schema validation (`/v1/game_config` endpoints)
- `IConfigProvider` now wraps game patch endpoints (returns `GamePatchSchema`)
- Removed automatic patch merging from config provider (patches ARE the config)

### Added
- `FlockSchemaProvider` and `ISchemaProvider` for config schema validation endpoints

### Removed
- `FlockGamePatchProvider` (replaced by `FlockConfigProvider`)
- Auto-merge logic (`ApplyPatchToConfigAsync`, `ApplyPatchesToConfigsAsync`)
- Achievements (`FlockAchievementProvider`, `IAchievementProvider`, achievement models)
- Leaderboards (`FlockLeaderboardProvider`, `ILeaderboardProvider`, leaderboard models)

## [1.0.0] - 2025-02-13

### Added
- **Authentication**: Email login and registration (`LoginWithEmailAsync`, `RegisterWithEmailAsync`)
- **Authentication**: Device login and registration (`LoginWithDeviceAsync`, `RegisterWithDeviceAsync`)
- **Token Management**: JWT access token parsing with expiration checks
- **Game Configuration**: Fetch all configs, by ID, by schema ID (`FlockConfigProvider`)
- **Config Schema Validation**: Fetch schemas, by version, by ID (`FlockSchemaProvider`)
- **Game Info**: Fetch game and game version metadata (`FlockGameService`)
- **Player Data**: Create, read, update, list with pagination (`PlayerDataService`)
- **HTTP Layer**: `FlockHttpClient` with GET, POST, PUT and typed error handling
- **Retry Logic**: Exponential backoff with jitter via `RetryPolicy` and `RetryHandler`
- **Exception Hierarchy**: `FlockException`, `FlockAuthException`, `FlockNetworkException`, `FlockValidationException`
- **Editor Tools**: Configuration window (`Qwacks > Configuration`) and package builder (`Qwacks > Package Builder`)
- **Configuration**: `FlockConfigAsset` ScriptableObject and `FlockInitConfig` for code-based setup
- **Logging**: `IFlockLogger` interface with `UnityFlockLogger` and `NullFlockLogger` implementations
- **Interfaces**: `IFlockClient`, `IConfigProvider`, `IPlayerDataService`
- **Models**: Domain-specific model files for auth, game, config, and player data
- **Generic Response**: `GenericResponse<T>` envelope wrapping API results with error and response metadata
- **Paginated Response**: `PaginatedResponse<T>` for list endpoints
- **Sample**: `FlockExample.cs` demonstrating SDK usage
