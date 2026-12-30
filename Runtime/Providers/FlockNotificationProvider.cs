using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Flock.Config;
using Flock.Exceptions;
using Flock.Models;
using Flock.Http;
using UnityEngine;

namespace Flock.Providers
{
    /// <summary>The player's notification inbox, plus scheduling a dashboard-authored template for them at a future time.</summary>
    /// <remarks>There is no background poll by design — the API meters these calls, so the game decides when to refresh. <see cref="FlockEvents.OnUnreadCountChanged"/> fires whenever a fetch brings back a server-reported count.</remarks>
    public class FlockNotificationProvider : FlockProviderBase
    {
        /// <summary>The category the inbox cache, and under the state scope the player's notification state, live in.</summary>
        internal const string SnapshotCategory = "notification";
        internal const string PendingSchedulesKey = "pending_schedules";
        internal const string WatermarkKey = "seen_watermark";

        // What the player has seen and the reminders they can cancel are state, not cache: kept outside every game version's
        // tree, so a new version does not delete them. Keys end with the player's id.
        private static readonly string StateScope = $"{FlockSnapshotStore.StateScope}/{SnapshotCategory}";

        // Last count the server reported and the sign-in it was read for; null until a count-bearing call succeeds.
        private int? _lastUnreadCount;
        private int? _lastUnreadCountSignIn;

        // Name+locale → template memo: scheduling resolves a name to an id first, and that shouldn't cost a round trip each time.
        private readonly Dictionary<string, NotificationTemplate> _templatesByName = new Dictionary<string, NotificationTemplate>();

        public FlockNotificationProvider(FlockClient client) : base(client) { }

        /// <summary>Drops cached inbox reads and the template memo. Pending schedules and the seen-watermark survive — neither is cache: one is the only handle on a cancellable reminder, the other decides what counts as newly received.</summary>
        public void ClearCache()
        {
            _lastUnreadCount = null;
            _lastUnreadCountSignIn = null;
            _templatesByName.Clear();

            // Only cache lives here: every player's schedules and watermarks are kept under the state scope.
            DeleteSnapshotCategory(SnapshotCategory);
        }

        /// <summary>A page of the signed-in player's inbox, newest first. Set <paramref name="unreadOnly"/> to skip already-read entries.</summary>
        public async Task<PaginatedResponse<Notification>> GetInboxAsync(
            bool unreadOnly = false,
            int page = 1,
            int limit = 50,
            CancellationToken cancellationToken = default)
        {
            RequireAuthenticated();
            int? askedFor = SignInToActFor;
            string playerId = Client.CurrentPlayerId;

            string query = $"?page={page}&limit={limit}" + (unreadOnly ? "&unread_only=true" : string.Empty);

            PaginatedResponse<Notification> inbox = await FetchWithSnapshotAsync(
                SnapshotCategory,
                PlayerScopedKey($"inbox_{unreadOnly}_p{page}_l{limit}"),
                async () => await FlockHttpClient.GetAsync<PaginatedResponse<Notification>>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.Notification}{query}", Client.GetBaseHeaders(), cancellationToken),
                "Fetch notifications", cancellationToken, actsForSignIn: askedFor);

            RaiseNewNotifications(inbox?.Items, limit, page <= 1, unreadOnly, askedFor, playerId);
            return inbox;
        }

        /// <summary>How many notifications the player hasn't read. Raises <see cref="FlockEvents.OnUnreadCountChanged"/> when the value moves.</summary>
        public async Task<int> GetUnreadCountAsync(CancellationToken cancellationToken = default)
        {
            RequireAuthenticated();
            int? askedFor = SignInToActFor;
            int dropsWhenSent = ReadsDropped;

            UnreadCount result = await FetchWithSnapshotAsync(
                SnapshotCategory,
                PlayerScopedKey("unread_count"),
                async () =>
                {
                    GenericResponse<UnreadCount> response = await FlockHttpClient.GetAsync<GenericResponse<UnreadCount>>(
                        $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.NotificationUnreadCount}", Client.GetBaseHeaders(), cancellationToken);
                    ValidateResponse(response);
                    return response.Result;
                },
                "Fetch unread notification count", cancellationToken, actsForSignIn: askedFor);

            if (dropsWhenSent == ReadsDropped)
                SetUnreadCount(result.Count, askedFor);
            return result.Count;
        }

        /// <summary>Unread count and the first <paramref name="limit"/> notifications in one call — the cheapest way to refresh a mailbox badge and preview together.</summary>
        public async Task<NotificationSummary> GetSummaryAsync(
            int limit = 10,
            CancellationToken cancellationToken = default)
        {
            RequireAuthenticated();
            int? askedFor = SignInToActFor;
            string playerId = Client.CurrentPlayerId;
            int dropsWhenSent = ReadsDropped;

            string savedCount = PlayerScopedKey("unread_count");
            bool answered = false;

            NotificationSummary summary = await FetchWithSnapshotAsync(
                SnapshotCategory,
                PlayerScopedKey($"summary_l{limit}"),
                async () =>
                {
                    GenericResponse<NotificationSummary> response = await FlockHttpClient.GetAsync<GenericResponse<NotificationSummary>>(
                        $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.NotificationSummary}?limit={limit}", Client.GetBaseHeaders(), cancellationToken);
                    ValidateResponse(response);
                    answered = true;
                    return response.Result;
                },
                "Fetch notification summary", cancellationToken, actsForSignIn: askedFor);

            RaiseNewNotifications(summary.Items, limit, true, false, askedFor, playerId);
            // One count is saved for every read: a saved summary may be older than it.
            if (!answered && TryReadSnapshot(SnapshotCategory, savedCount, out UnreadCount latest))
                summary.UnreadCount = latest.Count;
            if (dropsWhenSent == ReadsDropped)
            {
                if (answered && askedFor == SignInToActFor)
                    WriteSnapshot(SnapshotCategory, savedCount, new UnreadCount { Count = summary.UnreadCount });
                SetUnreadCount(summary.UnreadCount, askedFor);
            }
            return summary;
        }

        /// <summary>Marks a notification read straight from a list entry, so callers don't have to reach for <c>.Id</c>.</summary>
        public Task<Notification> MarkReadAsync(Notification notification, CancellationToken cancellationToken = default)
        {
            if (notification == null) throw new FlockValidationException("No notification was given") { Hint = "Pass a notification from the player's inbox (Notifications.GetInboxAsync)." };
            return MarkReadAsync(notification.Id, cancellationToken);
        }

        /// <summary>Marks one notification read. Does not adjust the unread count — the server doesn't report a new total here, so refresh with <see cref="GetUnreadCountAsync"/> or <see cref="GetSummaryAsync"/>.</summary>
        public async Task<Notification> MarkReadAsync(
            string notificationId,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(notificationId, "Notification ID");
            RequireAuthenticated();
            int? askedFor = SignInToActFor;

            try
            {
                return await ExecuteAsync(async () =>
                {
                    GenericResponse<Notification> response = await FlockHttpClient.PostAsync<GenericResponse<Notification>>(
                        $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.NotificationReadById(notificationId)}", EmptyBody(), Client.GetBaseHeaders(), cancellationToken);
                    ValidateResponse(response);
                    return response.Result;
                }, "Mark notification read", cancellationToken, actsForSignIn: askedFor);
            }
            finally
            {
                // The count may have changed, so one on its way is answered to its caller but neither raised nor saved.
                if (askedFor == SignInToActFor)
                    DropReadsOnTheirWay();
            }
        }

        /// <summary>Marks every unread notification read and returns how many changed. Unread is zero afterwards, so this raises <see cref="FlockEvents.OnUnreadCountChanged"/>.</summary>
        public async Task<int> MarkAllReadAsync(CancellationToken cancellationToken = default)
        {
            RequireAuthenticated();
            int? askedFor = SignInToActFor;

            MarkAllReadResult result;
            try
            {
                result = await ExecuteAsync(async () =>
                {
                    GenericResponse<MarkAllReadResult> response = await FlockHttpClient.PostAsync<GenericResponse<MarkAllReadResult>>(
                        $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.NotificationReadAll}", EmptyBody(), Client.GetBaseHeaders(), cancellationToken);
                    ValidateResponse(response);
                    return response.Result;
                }, "Mark all notifications read", cancellationToken, actsForSignIn: askedFor);
            }
            finally
            {
                // The count may have changed, so one on its way is answered to its caller but neither raised nor saved.
                if (askedFor == SignInToActFor)
                    DropReadsOnTheirWay();
            }

            // The saved count too, or a read with no connection brings the old badge back.
            if (askedFor == SignInToActFor)
                WriteSnapshot(SnapshotCategory, PlayerScopedKey("unread_count"), new UnreadCount { Count = 0 });
            SetUnreadCount(0, askedFor);
            return result.Updated;
        }

        // The sign-in's own, so a change of the last player's that got no answer never holds up the next one's.
        private FlockTurns _preferencesTurn = new FlockTurns(1);
        private int? _preferencesTurnSignIn;

        /// <summary>Whether the signed-in player gets notifications by push and by email, read now from the server.</summary>
        public Task<NotificationPreferences> GetPreferencesAsync(CancellationToken cancellationToken = default)
        {
            RequireAuthenticated();
            return ExecuteAsync(
                async () => PreferencesIn(await FlockHttpClient.GetAsync<GenericResponse<NotificationPreferences>>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.NotificationPreferences}", Client.GetBaseHeaders(), cancellationToken)),
                "Fetch notification preferences", cancellationToken, actsForSignIn: SignInToActFor);
        }

        /// <summary>Turns push, email or both on or off for the signed-in player, and returns what is in force; leave one null to keep it. Notifications already waiting to be sent follow it too.</summary>
        public async Task<NotificationPreferences> UpdatePreferencesAsync(bool? pushEnabled = null, bool? emailEnabled = null, CancellationToken cancellationToken = default)
        {
            RequireAuthenticated();
            if (pushEnabled == null && emailEnabled == null)
                throw new FlockValidationException("Nothing to update: neither push nor email was given") { Hint = "Pass pushEnabled, emailEnabled or both." };
            UpdateNotificationPreferencesInput change = new UpdateNotificationPreferencesInput { PushEnabled = pushEnabled, EmailEnabled = emailEnabled };
            int? signIn = SignInToActFor;
            // In turn, so one sent again after a failure never lands on top of a newer choice.
            if (_preferencesTurnSignIn != signIn)
            {
                _preferencesTurn = new FlockTurns(1);
                _preferencesTurnSignIn = signIn;
            }
            FlockTurns turn = _preferencesTurn;
            await turn.TakeAsync(cancellationToken);
            try
            {
                return await ExecuteAsync(
                    async () => PreferencesIn(await FlockHttpClient.PutAsync<GenericResponse<NotificationPreferences>>(
                        $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.NotificationPreferences}", change, Client.GetBaseHeaders(), cancellationToken)),
                    "Update notification preferences", cancellationToken, actsForSignIn: signIn);
            }
            finally
            {
                turn.Release();
            }
        }

        private NotificationPreferences PreferencesIn(GenericResponse<NotificationPreferences> response)
        {
            ValidateResponse(response);
            return response.Result;
        }

        /// <summary>Acquires this device's push token from the OS and registers it in one call — no token argument needed.</summary>
        /// <remarks>Works on iOS when <c>com.unity.mobile.notifications</c> is installed (APNs is an OS service, so nothing else is required). Android cannot work this way: an FCM token comes from Google's messaging client, which ships as the Firebase SDK and cannot be a package dependency — fetch it yourself and use the token overload. Throws with that explanation everywhere else.</remarks>
        public async Task<DeviceToken> RegisterThisDeviceAsync(CancellationToken cancellationToken = default)
        {
            RequireAuthenticated();

#if FLOCK_MOBILE_NOTIFICATIONS && UNITY_IOS && !UNITY_EDITOR
            string token = await AcquireApnsTokenAsync();
            if (string.IsNullOrEmpty(token))
                throw new FlockValidationException("iOS returned no push token: the player declined notification permission, or the build has no push entitlement")
                {
                    Hint = "Ask the player for notification permission, and give the build the Push Notifications capability in Xcode."
                };

            return await RegisterDeviceTokenAsync(FlockDevicePlatform.Ios, token, cancellationToken);
#else
            await Task.CompletedTask;
            throw new FlockValidationException("RegisterThisDeviceAsync can only fetch a token on an iOS build with com.unity.mobile.notifications installed")
            {
                Hint = "On Android, get the token from Firebase Cloud Messaging and call RegisterDeviceTokenAsync(platform, token): the FCM "
                    + "client cannot ship as a package dependency, so the SDK cannot fetch it."
            };
#endif
        }

#if FLOCK_MOBILE_NOTIFICATIONS && UNITY_IOS && !UNITY_EDITOR
        // Asks iOS for notification permission AND remote registration in one request; the token lands on the
        // request object once it finishes. Wrapped here so the Unity.Notifications types never reach callers.
        private static async Task<string> AcquireApnsTokenAsync()
        {
            using (Unity.Notifications.iOS.AuthorizationRequest request = new Unity.Notifications.iOS.AuthorizationRequest(
                Unity.Notifications.iOS.AuthorizationOption.Alert |
                Unity.Notifications.iOS.AuthorizationOption.Badge |
                Unity.Notifications.iOS.AuthorizationOption.Sound,
                true))
            {
                while (!request.IsFinished)
                    await Task.Yield();

                return request.DeviceToken;
            }
        }
#endif

        /// <summary>Registers this device for push, detecting the platform from the running build.</summary>
        /// <remarks>The SDK cannot obtain <paramref name="token"/> itself — Unity has no first-party FCM/APNs. Get it from Firebase or com.unity.mobile.notifications and pass it here. Re-register whenever the OS issues a new token.</remarks>
        /// <exception cref="FlockValidationException">On a platform the push backend has no value for — PC, Mac, Linux, console, and the Editor.</exception>
        public Task<DeviceToken> RegisterDeviceTokenAsync(string token, CancellationToken cancellationToken = default)
        {
            return RegisterDeviceTokenAsync(CurrentDevicePlatform(), token, cancellationToken);
        }

        /// <summary>Registers this device for push against an explicit platform — for builds where the running platform isn't the one the token came from.</summary>
        public async Task<DeviceToken> RegisterDeviceTokenAsync(
            FlockDevicePlatform platform,
            string token,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(token, "Device Token");
            RequireAuthenticated();

            int? registeredFor = SignInToActFor;
            string playerId = Client.CurrentPlayerId;
            Dictionary<string, string> playersHeaders = Client.GetBaseHeaders();
            // Still being unregistered for the player before: registered now, that could reach the server second and turn it off again.
            while (_releases.TryGetValue(token, out Task release) && !release.IsCompleted)
                if (!await FlockWaiting.FinishedBeforeGivenUpAsync(release, cancellationToken))
                    throw new OperationCanceledException(cancellationToken);

            RegisterDeviceTokenInput request = new RegisterDeviceTokenInput
            {
                Platform = platform.ToWireValue(),
                Token = token
            };

            if (registeredFor == SignInToActFor)
                RememberDeviceToken(token, playerId);
            try
            {
                return await ExecuteAsync(async () =>
                {
                    GenericResponse<DeviceToken> response = await FlockHttpClient.PostAsync<GenericResponse<DeviceToken>>(
                        $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.DeviceTokenRegister}", request, Client.GetBaseHeaders(), cancellationToken);
                    ValidateResponse(response);
                    return response.Result;
                }, "Register device token", cancellationToken, actsForSignIn: registeredFor);
            }
            finally
            {
                // Ended after its player signed out, whose sign-out could not wait for it; the server may have it even without an answer.
                if (registeredFor != SignInToActFor && !LoadDeviceTokens().Exists(remembered => remembered.Token == token && remembered.PlayerId != playerId))
                {
                    RememberDeviceToken(token, playerId);
                    if (!Client.HasShutDown)
                        ReleaseDeviceToken(token, playerId, playersHeaders);
                }
            }
        }

        // Push tokens being unregistered in the background, by token.
        private readonly Dictionary<string, Task> _releases = new Dictionary<string, Task>();

        internal void ReleaseThisPlayersDeviceTokens()
        {
            if (!Client.IsAuthenticated)
                return;
            foreach (RememberedDeviceToken remembered in LoadDeviceTokens())
                if (remembered.PlayerId == Client.CurrentPlayerId)
                    ReleaseDeviceToken(remembered.Token, remembered.PlayerId, Client.GetBaseHeaders());
        }

        // A player whose sign-in expired, or who signed out offline, left theirs registered; the server takes it from any player of the game.
        internal void ReleaseOtherPlayersDeviceTokens()
        {
            if (!Client.IsAuthenticated)
                return;
            foreach (RememberedDeviceToken remembered in LoadDeviceTokens())
                if (remembered.PlayerId != Client.CurrentPlayerId)
                    ReleaseDeviceToken(remembered.Token, remembered.PlayerId, Client.GetBaseHeaders());
        }

        // One token's releases go one after the other, so a registration that waits for the last waits for all.
        private void ReleaseDeviceToken(string token, string playerId, Dictionary<string, string> headers)
        {
            _releases.TryGetValue(token, out Task earlier);
            _releases[token] = ReleaseDeviceTokenAsync(token, playerId, headers, earlier ?? Task.CompletedTask);
        }

        // Sent once with the headers given, as its player may be gone already; one that fails stays remembered for the next player's sign-in.
        private async Task ReleaseDeviceTokenAsync(string token, string playerId, Dictionary<string, string> headers, Task earlier)
        {
            await earlier;
            try
            {
                await FlockHttpClient.PostAsync<GenericResponse<UnregisterDeviceTokenResult>>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.DeviceTokenUnregister}", new UnregisterDeviceTokenInput { Token = token }, headers, CancellationToken.None);
                ForgetDeviceToken(token, playerId);
            }
            catch (Exception failure)
            {
                Client.Logger.LogDebug($"A signed-out player's push token could not be unregistered; it is tried again when another player signs in ({failure.Message})");
            }
        }

        // Kept per game (API URL and key) and outside the offline cache: a token still registered must outlive the launch.
        private const string DeviceTokensKey = "device_tokens";
        private const int MaxTokensPerPlayer = 8;

        private List<RememberedDeviceToken> LoadDeviceTokens()
            => TryReadState(FlockGameKey.Named(DeviceTokensKey, Client.InitConfig.GameKey), out List<RememberedDeviceToken> stored) && stored != null
                ? stored : new List<RememberedDeviceToken>();

        private void SaveDeviceTokens(List<RememberedDeviceToken> tokens)
            => WriteState(FlockGameKey.Named(DeviceTokensKey, Client.InitConfig.GameKey), tokens);

        private void RememberDeviceToken(string token, string playerId)
        {
            List<RememberedDeviceToken> tokens = LoadDeviceTokens();
            tokens.RemoveAll(entry => entry.Token == token);
            tokens.Add(new RememberedDeviceToken { Token = token, PlayerId = playerId });
            if (tokens.Count(entry => entry.PlayerId == playerId) > MaxTokensPerPlayer)
                tokens.Remove(tokens.Find(entry => entry.PlayerId == playerId));
            SaveDeviceTokens(tokens);
        }

        private void ForgetDeviceToken(string token, string playerId)
        {
            List<RememberedDeviceToken> tokens = LoadDeviceTokens();
            if (tokens.RemoveAll(entry => entry.Token == token && entry.PlayerId == playerId) > 0)
                SaveDeviceTokens(tokens);
        }

        /// <summary>Stops push going to this token. Returns whether the server deactivated one.</summary>
        /// <remarks>Signing out does this for every token registered through the SDK; call it when the player turns push off while signed in.</remarks>
        public async Task<bool> UnregisterDeviceTokenAsync(
            string token,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(token, "Device Token");
            RequireAuthenticated();

            string playerId = Client.CurrentPlayerId;
            UnregisterDeviceTokenInput request = new UnregisterDeviceTokenInput { Token = token };

            UnregisterDeviceTokenResult result = await ExecuteAsync(async () =>
            {
                GenericResponse<UnregisterDeviceTokenResult> response = await FlockHttpClient.PostAsync<GenericResponse<UnregisterDeviceTokenResult>>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.DeviceTokenUnregister}", request, Client.GetBaseHeaders(), cancellationToken);
                ValidateResponse(response);
                return response.Result;
            }, "Unregister device token", cancellationToken, actsForSignIn: SignInToActFor);

            ForgetDeviceToken(token, playerId);
            return result.Deactivated;
        }

        // The API accepts android/ios/web only. Anything else is refused outright rather than mapped to a
        // plausible-looking value — a token registered under the wrong platform fails silently at delivery time.
        private static FlockDevicePlatform CurrentDevicePlatform()
        {
            switch (Application.platform)
            {
                case RuntimePlatform.Android: return FlockDevicePlatform.Android;
                case RuntimePlatform.IPhonePlayer: return FlockDevicePlatform.Ios;
                case RuntimePlatform.WebGLPlayer: return FlockDevicePlatform.Web;
                default:
                    throw new FlockValidationException($"Push notifications are not available on {Application.platform}: the server takes android, ios and web only")
                {
                    Hint = "Register a device token only on an Android, iOS or web build, or call the overload taking a FlockDevicePlatform for a token from elsewhere."
                };
            }
        }

        /// <summary>Every active template this game can schedule, name-ascending. Open to signed-out players — the catalog is game-scoped, not per-player.</summary>
        /// <remarks>A game holding one template in several locales gets one entry per locale, sharing a name and differing only by id. Use <see cref="GetTemplateByNameAsync"/> when the locale matters.</remarks>
        public async Task<List<NotificationTemplate>> GetTemplatesAsync(CancellationToken cancellationToken = default)
        {
            return await FetchWithSnapshotAsync(
                SnapshotCategory,
                "templates",
                async () =>
                {
                    GenericResponse<List<NotificationTemplate>> response = await FlockHttpClient.GetAsync<GenericResponse<List<NotificationTemplate>>>(
                        $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.NotificationTemplate}", Client.GetBaseHeaders(), cancellationToken);
                    ValidateResponse(response);
                    return response.Result;
                },
                "Fetch notification templates", cancellationToken);
        }

        /// <summary>One active template by name. Open to signed-out players; memoized for the session after the first call.</summary>
        /// <param name="locale">Picks a specific localisation. Omitted, the server prefers English and falls back to the first locale on file.</param>
        public async Task<NotificationTemplate> GetTemplateByNameAsync(
            string templateName,
            string locale = null,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(templateName, "Template Name");

            string memoKey = TemplateMemoKey(templateName, locale);
            if (_templatesByName.TryGetValue(memoKey, out NotificationTemplate memoized))
                return memoized;

            return await FetchToKeepAsync(
                SnapshotCategory,
                TemplateSnapshotKey(templateName, locale),
                async () =>
                {
                    GenericResponse<NotificationTemplate> response = await FlockHttpClient.GetAsync<GenericResponse<NotificationTemplate>>(
                        $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.NotificationTemplateByName(templateName, locale)}", Client.GetBaseHeaders(), cancellationToken);
                    ValidateResponse(response);
                    return response.Result;
                },
                "Fetch notification template",
                template =>
                {
                    if (!string.IsNullOrEmpty(template.Id))
                        _templatesByName[memoKey] = template;
                }, cancellationToken);
        }

        private static string TemplateMemoKey(string templateName, string locale) => $"{templateName}|{locale}";
        private static string TemplateSnapshotKey(string templateName, string locale) => $"template_name_{templateName}_{locale}";

        /// <summary>The template's id, for logging or a deep link. Scheduling takes the name — nothing in this provider consumes an id.</summary>
        public async Task<string> ResolveTemplateIdAsync(
            string templateName,
            string locale = null,
            CancellationToken cancellationToken = default)
        {
            NotificationTemplate template = await GetTemplateByNameAsync(templateName, locale, cancellationToken);
            return template?.Id;
        }

        /// <summary>Schedules the template to arrive after <paramref name="delay"/> — the shape most games want ("energy full in 4 hours").</summary>
        public Task<ScheduledNotification> ScheduleAsync(
            string templateName,
            TimeSpan delay,
            Dictionary<string, object> variables = null,
            FlockNotificationChannels channels = FlockNotificationChannels.None,
            string locale = null,
            CancellationToken cancellationToken = default)
        {
            return ScheduleAsync(templateName, DateTime.UtcNow + delay, variables, channels, locale, cancellationToken);
        }

        /// <summary>Schedules a notification template to reach the signed-in player at <paramref name="deliverAtUtc"/>.</summary>
        /// <param name="templateName">The template's name as authored on the dashboard; it resolves to an id on the way through.</param>
        /// <param name="locale">Picks a specific localisation. Omitted, the server prefers English and falls back to the first locale on file.</param>
        /// <remarks>Keep the returned Id to cancel; the SDK also tracks it locally, see <see cref="GetPendingSchedules"/>.</remarks>
        public async Task<ScheduledNotification> ScheduleAsync(
            string templateName,
            DateTime deliverAtUtc,
            Dictionary<string, object> variables = null,
            FlockNotificationChannels channels = FlockNotificationChannels.None,
            string locale = null,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(templateName, "Template Name");
            RequireAuthenticated();
            // Taken before the template lookup, so a player who signs in meanwhile never gets this reminder or its tracking.
            int? scheduler = SignInToActFor;
            string playerId = Client.CurrentPlayerId;

            // Resolved before the write, so a name this game doesn't have never leaves a schedule behind.
            string templateId = await RequireTemplateIdAsync(templateName, locale, cancellationToken);
            ScheduledNotification scheduled;
            try
            {
                scheduled = await SendScheduleAsync(templateId, deliverAtUtc, variables, channels, scheduler, cancellationToken);
            }
            catch (FlockNetworkException gone) when (gone.StatusCode == 404 && !gone.IsAboutTheGameVersion)
            {
                // The template was made again under the same name since its id was kept. Nothing was scheduled, so it is asked for once more.
                _templatesByName.Remove(TemplateMemoKey(templateName, locale));
                DeleteSnapshot(SnapshotCategory, TemplateSnapshotKey(templateName, locale));
                string currentId = await RequireTemplateIdAsync(templateName, locale, cancellationToken);
                if (currentId == templateId)
                    throw;
                templateId = currentId;
                scheduled = await SendScheduleAsync(templateId, deliverAtUtc, variables, channels, scheduler, cancellationToken);
            }

            TrackPending(playerId, scheduled, templateName, templateId);
            return scheduled;
        }

        private async Task<ScheduledNotification> SendScheduleAsync(string templateId, DateTime deliverAtUtc, Dictionary<string, object> variables,
            FlockNotificationChannels channels, int? scheduler, CancellationToken cancellationToken)
        {
            ScheduleNotificationInput request = new ScheduleNotificationInput
            {
                TemplateId = templateId,
                DeliverAt = deliverAtUtc.ToUniversalTime().ToString("o"),
                Variables = variables != null && variables.Count > 0 ? variables : null,
                Channels = channels.ToWireValues()
            };

            return await ExecuteAsync(async () =>
            {
                GenericResponse<ScheduledNotification> response = await FlockHttpClient.PostAsync<GenericResponse<ScheduledNotification>>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.NotificationSchedule}", request, Client.GetBaseHeaders(), cancellationToken);
                ValidateResponse(response);
                return response.Result;
            },
            // Not idempotent: a re-sent schedule after an ambiguous failure creates a second reminder the game
            // can't cancel, because it only ever learns one scheduled id. Surface the failure instead.
            "Schedule notification", cancellationToken, idempotent: false, actsForSignIn: scheduler);
        }

        // A name this game doesn't have is a caller mistake, not an empty result.
        private async Task<string> RequireTemplateIdAsync(string templateName, string locale, CancellationToken cancellationToken)
        {
            string templateId = await ResolveTemplateIdAsync(templateName, locale, cancellationToken);
            if (string.IsNullOrEmpty(templateId))
                throw new FlockValidationException($"No notification template named '{templateName}'") { Hint = "Create it in the Flock dashboard and make it active; names match exactly, letter case included." };
            return templateId;
        }

        /// <summary>Scheduled notifications this install created that haven't reached their delivery time yet.</summary>
        /// <remarks>Local bookkeeping, not a server query: it only knows what THIS install scheduled, and it infers delivery from the clock. Prefer <see cref="GetScheduledAsync"/>, which asks the server and so survives a reinstall or a second device; this stays for offline reads.</remarks>
        public List<PendingSchedule> GetPendingSchedules()
        {
            RequireAuthenticated();
            return LoadPendingSchedules(Client.CurrentPlayerId);
        }

        /// <summary>The player's scheduled notifications as the server knows them — unlike <see cref="GetPendingSchedules"/> this survives a reinstall and sees schedules made on another device.</summary>
        /// <param name="status">Which schedules to return; defaults to pending.</param>
        public async Task<PaginatedResponse<ScheduledNotification>> GetScheduledAsync(
            string status = ScheduledNotificationStatuses.Pending, int page = 1, int limit = 100,
            CancellationToken cancellationToken = default)
        {
            RequireAuthenticated();
            return await GetScheduledForAsync(SignInToActFor, status, page, limit, cancellationToken);
        }

        private async Task<PaginatedResponse<ScheduledNotification>> GetScheduledForAsync(
            int? signIn, string status, int page, int limit, CancellationToken cancellationToken)
        {
            // Schedules change whenever one is created, cancelled or delivered — always read fresh, never cached.
            return await ExecuteAsync(async () =>
            {
                string url = $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.NotificationSchedule}?page={page}&limit={limit}" +
                             (!string.IsNullOrEmpty(status) ? $"&status={Uri.EscapeDataString(status)}" : "");

                return await FlockHttpClient.GetAsync<PaginatedResponse<ScheduledNotification>>(
                    url, Client.GetBaseHeaders(), cancellationToken);
            }, "List scheduled notifications", cancellationToken, actsForSignIn: signIn);
        }

        /// <summary>Cancels every pending schedule the player has and returns how many the server actually cancelled. Entries the server no longer recognises are dropped rather than failing the batch.</summary>
        /// <remarks>Asks the server which schedules are pending, so it also cancels ones made before a reinstall or on another device. Falls back to this install's local list if that read fails, except when the API key is refused or the Game Version ID belongs to another game: that is thrown, as every cancel would be refused too.</remarks>
        public async Task<int> CancelAllScheduledAsync(CancellationToken cancellationToken = default)
        {
            RequireAuthenticated();
            // Every step goes out for the sign-in that asked, so a player who signs in meanwhile never has their reminders
            // cancelled: once it ends the walk stops, cancelled.
            int? asker = SignInToActFor;
            string playerId = Client.CurrentPlayerId;

            List<string> ids = await ResolveCancellableScheduleIdsAsync(asker, playerId, cancellationToken);
            int cancelled = 0;

            foreach (string id in ids)
            {
                try
                {
                    await CancelScheduledForAsync(id, asker, playerId, cancellationToken);
                    cancelled++;
                }
                catch (FlockNetworkException ex) when (FlockNetworkException.IsPermanentStatus(ex.StatusCode) && !ex.IsAboutTheGameVersion)
                {
                    // Already delivered, already cancelled, or unknown to the server — it isn't pending either way.
                    UntrackPending(playerId, id);
                }
            }

            return cancelled;
        }

        // Server list is authoritative (it spans devices and installs); local bookkeeping, the asking player's own, is the offline fallback.
        private async Task<List<string>> ResolveCancellableScheduleIdsAsync(int? asker, string playerId, CancellationToken cancellationToken)
        {
            List<string> ids = new List<string>();
            try
            {
                PaginatedResponse<ScheduledNotification> pending = await GetScheduledForAsync(
                    asker, ScheduledNotificationStatuses.Pending, 1, 100, cancellationToken);

                if (pending != null && pending.Items != null)
                {
                    foreach (ScheduledNotification entry in pending.Items)
                        if (entry != null && !string.IsNullOrEmpty(entry.Id))
                            ids.Add(entry.Id);
                    return ids;
                }
            }
            // Another game's version refuses every cancel too, so it is thrown.
            catch (FlockNetworkException ex) when (!ex.IsAboutTheGameVersion)
            {
                Client.Logger.LogWarning("Could not read scheduled notifications from the server; cancelling only what this install tracked.");
            }

            foreach (PendingSchedule entry in LoadPendingSchedules(playerId))
                if (!string.IsNullOrEmpty(entry.Id))
                    ids.Add(entry.Id);
            return ids;
        }

        /// <summary>Cancels the notification returned by <see cref="ScheduleAsync"/>, so callers can hold the object rather than its id.</summary>
        public Task<ScheduledNotification> CancelScheduledAsync(ScheduledNotification scheduled, CancellationToken cancellationToken = default)
        {
            if (scheduled == null) throw new FlockValidationException("No scheduled notification was given") { Hint = "Pass one that ScheduleAsync or GetScheduledAsync handed back." };
            return CancelScheduledAsync(scheduled.Id, cancellationToken);
        }

        /// <summary>Cancels a pending scheduled notification by the Id returned from <see cref="ScheduleAsync"/>.</summary>
        public async Task<ScheduledNotification> CancelScheduledAsync(
            string scheduledId,
            CancellationToken cancellationToken = default)
        {
            RequireNotEmpty(scheduledId, "Scheduled Notification ID");
            RequireAuthenticated();
            return await CancelScheduledForAsync(scheduledId, SignInToActFor, Client.CurrentPlayerId, cancellationToken);
        }

        private async Task<ScheduledNotification> CancelScheduledForAsync(
            string scheduledId, int? signIn, string playerId, CancellationToken cancellationToken)
        {
            ScheduledNotification cancelled = await ExecuteAsync(async () =>
            {
                GenericResponse<ScheduledNotification> response = await FlockHttpClient.DeleteAsync<GenericResponse<ScheduledNotification>>(
                    $"{Client.GetVersionedApiUrl()}/{FlockEndpoints.NotificationScheduleById(scheduledId)}", Client.GetBaseHeaders(), cancellationToken);
                ValidateResponse(response);
                return response.Result;
            }, "Cancel scheduled notification", cancellationToken, actsForSignIn: signIn);

            UntrackPending(playerId, scheduledId);
            return cancelled;
        }

        // local pending-schedule bookkeeping 
        // The id from ScheduleAsync is the only handle on a pending reminder. GetScheduledAsync reads the player's
        // schedules from the server; this list, kept as the SDK schedules, is the fallback when that read fails.
        // Player-scoped: a second player on the same device must not see, or be able to cancel, the first player's reminders.

        private List<PendingSchedule> LoadPendingSchedules(string playerId)
        {
            List<PendingSchedule> stored;
            if (!TryReadState(StateKey(PendingSchedulesKey, playerId), out stored) || stored == null)
                return new List<PendingSchedule>();

            // Delivery can only be inferred from the clock — nothing to query — so a passed entry stops being pending.
            List<PendingSchedule> live = new List<PendingSchedule>();
            foreach (PendingSchedule entry in stored)
            {
                if (entry != null && !HasElapsed(entry.DeliverAt))
                    live.Add(entry);
            }

            if (live.Count != stored.Count)
                SavePendingSchedules(playerId, live);
            return live;
        }

        private void SavePendingSchedules(string playerId, List<PendingSchedule> pending)
        {
            WriteState(StateKey(PendingSchedulesKey, playerId), pending);
        }

        private void TrackPending(string playerId, ScheduledNotification scheduled, string templateName, string templateId)
        {
            if (scheduled == null || string.IsNullOrEmpty(scheduled.Id)) return;

            List<PendingSchedule> pending = LoadPendingSchedules(playerId);
            pending.Add(new PendingSchedule
            {
                Id = scheduled.Id,
                TemplateName = templateName,
                TemplateId = templateId,
                DeliverAt = scheduled.DeliverAt
            });
            SavePendingSchedules(playerId, pending);
        }

        private void UntrackPending(string playerId, string scheduledId)
        {
            List<PendingSchedule> pending = LoadPendingSchedules(playerId);
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                if (pending[i].Id == scheduledId)
                    pending.RemoveAt(i);
            }
            SavePendingSchedules(playerId, pending);
        }

        // seen-watermark bookkeeping
        // "Received" is fetch-derived: there is no realtime channel and the SDK never polls, so the watermark is
        // what separates a notification the game has already been told about from a genuinely new one.

        private NotificationWatermark LoadWatermark(string playerId)
        {
            NotificationWatermark stored;
            if (!TryReadState(StateKey(WatermarkKey, playerId), out stored) || stored == null)
                return new NotificationWatermark();
            return stored;
        }

        private void SaveWatermark(string playerId, NotificationWatermark mark)
        {
            WriteState(StateKey(WatermarkKey, playerId), mark);
        }

        private bool TryReadState<T>(string key, out T value) where T : class
        {
            return Client.StateStore.TryRead(StateScope, key, out value);
        }

        private void WriteState<T>(string key, T value) where T : class
        {
            Client.StateStore.Write(StateScope, key, value);
        }

        private static string StateKey(string key, string playerId)
        {
            return $"{key}_{playerId}";
        }

        // Raises once per notification newer than the watermark, oldest first. The first fetch for a player seeds
        // silently — replaying a whole existing inbox as a burst of events is worse than not reporting its history.
        // A reply that lands after another sign-in raises nothing: those rows are another player's, and moving the next
        // player's watermark past them would hide that player's own mail.
        private void RaiseNewNotifications(IList<Notification> items, int limit, bool firstPage, bool unreadOnly, int? askedFor, string playerId)
        {
            if (askedFor != SignInToActFor)
                return;
            NotificationWatermark mark = LoadWatermark(playerId);
            List<Notification> fresh = mark.TakeNew(items, limit, firstPage, unreadOnly, out bool changed);

            // Persisted before anything is raised, so a handler that throws can't make the same one fire twice.
            NotificationWatermark before = fresh.Count > 1 ? LoadWatermark(playerId) : null;
            if (changed)
                SaveWatermark(playerId, mark);

            // A handler that ends the sign-in (a sign-out, a shutdown) stops it, and the rest is raised at the player's next one.
            for (int i = 0; i < fresh.Count; i++)
            {
                if (askedFor != SignInToActFor)
                {
                    before.Announced.AddRange(fresh.Take(i).Select(entry => entry.Id));
                    SaveWatermark(playerId, before);
                    return;
                }
                FlockEvents.InvokeNotificationReceived(fresh[i]);
            }
        }

        // Unparseable timestamps are kept rather than silently dropped — losing a cancellable id is the worse failure.
        private static bool HasElapsed(string deliverAt)
        {
            DateTime parsed;
            if (!NotificationWatermark.TryParseUtc(deliverAt, out parsed))
                return false;
            return parsed <= DateTime.UtcNow;
        }

        // The read routes take no body, but PostAsync always serializes one — send {} rather than a bare
        // `null`, which strict server-side validation is more likely to reject. First bodyless POSTs in the SDK.
        private static Dictionary<string, object> EmptyBody()
        {
            return new Dictionary<string, object>();
        }

        // Only fires when the number actually moves for the player it belongs to, so a repeated refresh doesn't spam a badge
        // and the next player's first count is always reported. A count read for a sign-in that has ended is dropped.
        private void SetUnreadCount(int count, int? askedFor)
        {
            if (askedFor != SignInToActFor) return;
            if (_lastUnreadCountSignIn == askedFor && _lastUnreadCount == count) return;
            _lastUnreadCount = count;
            _lastUnreadCountSignIn = askedFor;
            FlockEvents.InvokeUnreadCountChanged(count);
        }

        // Bearer-only endpoints — fail fast instead of a guaranteed server 401.
        private void RequireAuthenticated()
        {
            if (!Client.IsAuthenticated)
                throw new FlockAuthException("No player is signed in") { Hint = FlockErrorHints.SignInFirst };
        }

        // Player-scoped so one player's inbox can't be served to the next player on a shared device.
        private string PlayerScopedKey(string key)
        {
            return $"{key}_{Client.CurrentPlayerId}";
        }
    }
}
