using System;
using System.Collections.Generic;

namespace Flock.Providers
{
    /// <summary>How a search for a match ended. The server can add others, so compare <see cref="FlockMatchmakingResult.Outcome"/> with these and treat any other as ended without a match.</summary>
    public static class FlockMatchmakingOutcome
    {
        /// <summary>Players were matched; <see cref="FlockMatchmakingResult.Session"/> is the session the match seats them in.</summary>
        public const string Matched = "matched";

        /// <summary>No match was found within the queue's Search time limit (5 minutes unless changed in the dashboard). Search again to keep looking.</summary>
        public const string Expired = "expired";

        /// <summary>A player joined or left the party while it searched, so the server stopped the search; the leader searches again.</summary>
        public const string PartyChanged = "party_changed";

        /// <summary>Stopped by another game: a party member's, or this player's on another device. A search this game cancels ends the call with a cancellation instead.</summary>
        public const string Cancelled = "cancelled";
    }

    /// <summary>What a player is matched on, for a queue that matches by region or skill (set on the queue in the Flock dashboard). Only what is set is sent.</summary>
    public class FlockMatchRules
    {
        /// <summary>The player's region, as the game names it: up to 32 characters, letter case included. A queue that matches by region needs one for every player.</summary>
        public string Region { get; set; }

        /// <summary>The player's skill on the game's own scale, from -1,000,000,000 to 1,000,000,000. A queue that matches by skill needs one for every player; a queue with teams balances them by it.</summary>
        public double? Skill { get; set; }

        /// <summary>The round trip the game measured to each region, in milliseconds (0 to 60,000), for up to 32 regions. A queue that matches by region can count a player whose ping to the match's region is low enough as being in it.</summary>
        public IReadOnlyDictionary<string, int> Pings { get; set; }
    }

    /// <summary>What the game can choose about a search: what the player is matched on, and the game's own data. For a party, the leader's values count for every member.</summary>
    public sealed class FlockMatchmakingOptions : FlockMatchRules
    {
        /// <summary>The game's own data on the search, passed to the server as given; matching does not use it.</summary>
        public IReadOnlyDictionary<string, object> Attributes { get; set; }

        /// <summary>For a party's search: a member's player id and what that member is matched on instead of the leader's values. What it leaves unset stays the leader's.</summary>
        public IReadOnlyDictionary<string, FlockMatchRules> Members { get; set; }
    }

    /// <summary>A search for a match that has ended: matched, or how it ended without one.</summary>
    public sealed class FlockMatchmakingResult
    {
        internal FlockMatchmakingResult(string outcome, FlockMultiplayerSession session, IReadOnlyList<string> playerIds)
        {
            Outcome = outcome;
            Session = session;
            PlayerIds = playerIds == null ? (IReadOnlyList<string>)Array.Empty<string>() : new List<string>(playerIds).AsReadOnly();
        }

        /// <summary>One of <see cref="FlockMatchmakingOutcome"/>.</summary>
        public string Outcome { get; }

        public bool IsMatched => Outcome == FlockMatchmakingOutcome.Matched;

        /// <summary>The session the match seats its players in, held like any other; null without a match, when the game's multiplayer settings make no session on a match, or when reading it failed (GetMySessionAsync finds it).</summary>
        public FlockMultiplayerSession Session { get; }

        /// <summary>The matched players' ids, the longest waiting first; empty without a match.</summary>
        public IReadOnlyList<string> PlayerIds { get; }
    }
}
