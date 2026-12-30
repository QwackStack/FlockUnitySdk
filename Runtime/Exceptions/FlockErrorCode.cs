using System;
using System.Text;

namespace Flock.Exceptions
{
    // Mirrors the backend's detail.code set as Tooling~/WireErrorCodes.txt records it (CI diffs the two); the spec alone misses codes.
    /// <summary>Typed view of the backend's coded-error contract (the `detail.code` string). Member name = wire code PascalCased, e.g. "player.email_already_registered" -> PlayerEmailAlreadyRegistered. Unknown = no code, or one this SDK version predates (read FlockException.Code for the raw string).</summary>
    public enum FlockErrorCode
    {
        Unknown = 0,
        //* is just the wildcard
        // analytics.*
        AnalyticsCurrencyNotFound,                  // analytics.currency_not_found
        AnalyticsInvalidCurrencyId,                 // analytics.invalid_currency_id
        AnalyticsPlayerNotFound,                    // analytics.player_not_found
        AnalyticsSessionNotFound,                   // analytics.session_not_found

        // asset.*
        AssetAssetNotFound,                         // asset.asset_not_found

        // flock.* — raised by the SDK itself, never sent by the server
        FlockPlayerAlreadySignedIn,                 // flock.player_already_signed_in

        // game.* (InvalidApiKey and MissingApiKey come from the API key check every /v1 route makes first)
        GameGameNotFound,                           // game.game_not_found
        GameInvalidApiKey,                          // game.invalid_api_key
        GameMissingApiKey,                          // game.missing_api_key
        GameMissingStudioId,                        // game.missing_studio_id

        // game_command.*
        GameCommandAchievementNotFound,             // game_command.achievement_not_found
        GameCommandCurrencyNotFound,                // game_command.currency_not_found
        GameCommandCurrencyServerOnly,              // game_command.currency_server_only
        GameCommandInvalidAmount,                   // game_command.invalid_amount
        GameCommandNotAWallet,                      // game_command.not_a_wallet
        GameCommandNotAnAchievementRecord,          // game_command.not_an_achievement_record
        GameCommandPlayerDataNotFound,              // game_command.player_data_not_found
        GameCommandPlayerDataNotLinkedToTemplate,   // game_command.player_data_not_linked_to_template
        GameCommandPlayerTemplateNotFound,          // game_command.player_template_not_found
        GameCommandRateLimited,                     // game_command.rate_limited
        GameCommandTemplateValidationFailed,        // game_command.template_validation_failed

        // game_config.*
        GameConfigConfigNotFound,                   // game_config.config_not_found
        GameConfigFeatureConfigNotFound,            // game_config.feature_config_not_found
        GameConfigInvalidTag,                       // game_config.invalid_tag
        GameConfigPlayerNoGameVersion,              // game_config.player_no_game_version
        GameConfigPlayerNotFound,                   // game_config.player_not_found

        // game_patch.*
        GamePatchGameConfigNotFound,                // game_patch.game_config_not_found
        GamePatchPatchNotFound,                     // game_patch.patch_not_found

        // game_version.*
        GameVersionGameVersionByNameNotFound,       // game_version.game_version_by_name_not_found
        GameVersionGameVersionNotFound,             // game_version.game_version_not_found

        // leaderboard.*
        // Only the by-name lookup answers with a code; the spec under-declares it, so don't drop it.
        LeaderboardNotFound,                        // leaderboard.not_found

        // log_event.*
        LogEventGameNotFound,                       // log_event.game_not_found

        // matchmaking.*
        MatchmakingAlreadyQueued,                   // matchmaking.already_queued
        MatchmakingMatchNotFound,                   // matchmaking.match_not_found
        MatchmakingNotPartyLeader,                  // matchmaking.not_party_leader
        MatchmakingPartyTooLarge,                   // matchmaking.party_too_large
        MatchmakingPlayerNotEligible,               // matchmaking.player_not_eligible
        MatchmakingQueueNotFound,                   // matchmaking.queue_not_found
        MatchmakingSearchInputRequired,             // matchmaking.search_input_required
        MatchmakingTicketNotCancelable,             // matchmaking.ticket_not_cancelable
        MatchmakingTicketNotFound,                  // matchmaking.ticket_not_found
        MatchmakingVersionMismatch,                 // matchmaking.version_mismatch

        // multiplayer.*
        MultiplayerAlreadyInSession,                // multiplayer.already_in_session
        MultiplayerBackfillNotFound,                // multiplayer.backfill_not_found
        MultiplayerBackfillUnavailable,             // multiplayer.backfill_unavailable
        MultiplayerCannotKickHost,                  // multiplayer.cannot_kick_host
        MultiplayerInvalidJoinCode,                 // multiplayer.invalid_join_code
        MultiplayerInvalidJoinToken,                // multiplayer.invalid_join_token
        MultiplayerJoinCodeUnavailable,             // multiplayer.join_code_unavailable
        MultiplayerKicked,                          // multiplayer.kicked
        MultiplayerMaxPlayersBelowSeated,           // multiplayer.max_players_below_seated
        MultiplayerMintRateLimited,                 // multiplayer.mint_rate_limited
        MultiplayerNoOpenSeats,                     // multiplayer.no_open_seats
        MultiplayerNotAParticipant,                 // multiplayer.not_a_participant
        MultiplayerNotHost,                         // multiplayer.not_host
        MultiplayerSeatMintLimit,                   // multiplayer.seat_mint_limit
        MultiplayerSessionClosed,                   // multiplayer.session_closed
        MultiplayerSessionFull,                     // multiplayer.session_full
        MultiplayerSessionNotFound,                 // multiplayer.session_not_found
        MultiplayerTargetNotAParticipant,           // multiplayer.target_not_a_participant
        MultiplayerVersionMismatch,                 // multiplayer.version_mismatch

        // notification_template.*
        NotificationTemplateNotFound,               // notification_template.not_found

        // party.*
        PartyAlreadyInParty,                        // party.already_in_party
        PartyCannotKickLeader,                      // party.cannot_kick_leader
        PartyFull,                                  // party.full
        PartyInvalidInviteCode,                     // party.invalid_invite_code
        PartyNotAMember,                            // party.not_a_member
        PartyNotFound,                              // party.not_found
        PartyNotPartyLeader,                        // party.not_party_leader
        PartyTargetNotAMember,                      // party.target_not_a_member

        // payment_provider.* (from redeeming a store receipt and opening a web checkout)
        PaymentProviderCheckoutFailed,              // payment_provider.checkout_failed
        PaymentProviderCredentialsUnreadable,       // payment_provider.credentials_unreadable
        PaymentProviderProviderNotFound,            // payment_provider.provider_not_found
        PaymentProviderProviderNotSupportedHere,    // payment_provider.provider_not_supported_here
        PaymentProviderReceiptBelongsToAnotherPlayer, // payment_provider.receipt_belongs_to_another_player
        PaymentProviderReceiptInvalid,              // payment_provider.receipt_invalid
        PaymentProviderReceiptPending,              // payment_provider.receipt_pending
        PaymentProviderReceiptProductMismatch,      // payment_provider.receipt_product_mismatch
        PaymentProviderStoreCredentialsRejected,    // payment_provider.store_credentials_rejected
        PaymentProviderStoreUnavailable,            // payment_provider.store_unavailable

        // player.* (MissingToken, ExpiredToken and InvalidToken come from the sign-in check of a route that acts as the player)
        PlayerAccountAlreadyLinked,                 // player.account_already_linked
        PlayerAccountNotLinked,                     // player.account_not_linked
        PlayerAppleAccountAlreadyRegistered,        // player.apple_account_already_registered
        PlayerCannotUnlinkLastCredential,           // player.cannot_unlink_last_credential
        PlayerDeviceAlreadyRegistered,              // player.device_already_registered
        PlayerEmailAlreadyRegistered,               // player.email_already_registered
        PlayerExpiredToken,                         // player.expired_token
        PlayerGameJwkNotConfigured,                 // player.game_jwk_not_configured
        PlayerGameVersionIdRequired,                // player.game_version_id_required
        PlayerGoogleAccountAlreadyRegistered,       // player.google_account_already_registered
        PlayerInvalidDeviceRegistrationRequest,     // player.invalid_device_registration_request
        PlayerInvalidLinkRequest,                   // player.invalid_link_request
        PlayerInvalidLoginCredentials,              // player.invalid_login_credentials
        PlayerInvalidRefreshToken,                  // player.invalid_refresh_token
        PlayerInvalidRegistrationRequest,           // player.invalid_registration_request
        PlayerInvalidResetCode,                     // player.invalid_reset_code
        PlayerInvalidToken,                         // player.invalid_token
        PlayerInvalidVerificationCode,              // player.invalid_verification_code
        PlayerMissingToken,                         // player.missing_token
        PlayerNameAlreadyRegistered,                // player.name_already_registered
        PlayerNoEmailAccount,                       // player.no_email_account
        PlayerOauthFailed,                          // player.oauth_failed
        PlayerPlayerNotFound,                       // player.player_not_found
        PlayerSteamAccountAlreadyRegistered,        // player.steam_account_already_registered

        // player_ban.*
        PlayerBanPlayerNotFound,                    // player_ban.player_not_found

        // player_data.*
        PlayerDataNotFound,                         // player_data.not_found
        PlayerDataPlayerNotFound,                   // player_data.player_not_found

        // player_inventory.*
        PlayerInventoryAlreadyUsed,                 // player_inventory.already_used
        PlayerInventoryInventoryEntryNotFound,      // player_inventory.inventory_entry_not_found
        PlayerInventoryPlayerNotFound,              // player_inventory.player_not_found

        // player_template.*
        PlayerTemplateNotFound,                     // player_template.not_found
        PlayerTemplateNotFoundByName,               // player_template.not_found_by_name

        // request.* — the server's own codes for a failure no route raised itself: a route that does not exist, a request
        // the framework refused before any route code ran, and the stock code for each status. Every /v1 failure carries
        // a code, so an exception with none did not come from Flock's game API.
        RequestConflict,                            // request.conflict
        RequestFailed,                              // request.failed
        RequestForbidden,                           // request.forbidden
        RequestMethodNotAllowed,                    // request.method_not_allowed
        RequestNotFound,                            // request.not_found
        RequestPayloadTooLarge,                     // request.payload_too_large
        RequestRateLimited,                         // request.rate_limited
        RequestUnauthorized,                        // request.unauthorized
        RequestValidationFailed,                    // request.validation_failed

        // The studio's Flock plan: the server writes these two in capitals.
        AnalyticsEventsLimitExceeded,               // ANALYTICS_EVENTS_LIMIT_EXCEEDED
        ApiCallsLimitExceeded,                      // API_CALLS_LIMIT_EXCEEDED

        // shop.* (PlayerMismatch and PlayerRequired come from the purchase routes' check of which player a call acts for)
        ShopCurrencyNotHeld,                        // shop.currency_not_held
        ShopCurrencyTemplateNotFound,               // shop.currency_template_not_found
        ShopIdempotencyKeyReused,                   // shop.idempotency_key_reused
        ShopInsufficientFunds,                      // shop.insufficient_funds
        ShopInvalidPurchaseStatus,                  // shop.invalid_purchase_status
        ShopItemNotFound,                           // shop.item_not_found
        ShopItemNotForSale,                         // shop.item_not_for_sale
        ShopMalformedReward,                        // shop.malformed_reward
        ShopNotARealCurrencyItem,                   // shop.not_a_real_currency_item
        ShopPackGrantsNothing,                      // shop.pack_grants_nothing
        ShopPlayerMismatch,                         // shop.player_mismatch
        ShopPlayerNotFound,                         // shop.player_not_found
        ShopPlayerRequired,                         // shop.player_required
        ShopPurchaseNotFound,                       // shop.purchase_not_found
        ShopRealCurrencyNeedsCheckout,              // shop.real_currency_needs_checkout
        ShopRealCurrencySettlementUnavailable,      // shop.real_currency_settlement_unavailable
        ShopRewardCurrencyNotHeld,                  // shop.reward_currency_not_held
        ShopShopNotFound,                           // shop.shop_not_found
        ShopWalletNotFound,                         // shop.wallet_not_found
        ShopWebhookProviderUnknown,                 // shop.webhook_provider_unknown

        // shop_item.*
        ShopItemShopItemNotFound,                   // shop_item.shop_item_not_found
        ShopItemShopNotFound,                       // shop_item.shop_not_found
    }

    public static class FlockErrorCodes
    {
        /// <summary>Maps a wire code ("namespace.reason_words") to <see cref="FlockErrorCode"/> by PascalCasing it; returns Unknown for null/empty or any code not in the enum.</summary>
        public static FlockErrorCode Parse(string code)
        {
            if (string.IsNullOrEmpty(code))
                return FlockErrorCode.Unknown;

            string[] parts = code.Replace('.', '_').Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries);
            StringBuilder name = new StringBuilder(code.Length);
            foreach (string part in parts)
            {
                name.Append(char.ToUpperInvariant(part[0]));
                if (part.Length > 1)
                    name.Append(part.Substring(1).ToLowerInvariant());
            }

            bool tryParse = Enum.TryParse<FlockErrorCode>(name.ToString(), false, out FlockErrorCode parsed);
            bool defined = Enum.IsDefined(typeof(FlockErrorCode), parsed);
            bool isDefined = tryParse && defined;
            return isDefined ? parsed : FlockErrorCode.Unknown;
        }
    }
}
