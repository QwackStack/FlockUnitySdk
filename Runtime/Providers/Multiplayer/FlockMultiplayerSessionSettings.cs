using System.Collections.Generic;
using Flock.Exceptions;

namespace Flock.Providers
{
    /// <summary>How a session is set up: who can find and join it, the two labels players filter on, its seats and the game's own data. Set only what the call should change: a member left null takes the server's default when hosting, and stays as it is in <see cref="FlockMultiplayerSession.UpdateAsync"/>.</summary>
    // A struct, so that a HostSessionAsync(null) written before this type still means the call that takes the number of players.
    public struct FlockMultiplayerSessionSettings
    {
        internal const int FewestPlayers = 2;
        internal const int MostPlayers = 16;
        internal const int LongestMode = 32;
        internal const int LongestMap = 64;
        internal const string PublicSession = "public";
        private const string PrivateSession = "private";

        /// <summary>True lists the session in <see cref="FlockMultiplayerProvider.BrowseSessionsAsync"/>, lets any player join it by its id or with <see cref="FlockMultiplayerProvider.QuickJoinAsync"/>, and lets every seated player read its join code. False (the default when hosting) keeps it to players with the join code, which only the host reads.</summary>
        public bool? Public { get; set; }

        /// <summary>False closes the session to new players: nobody joins it by code, by id or with a quick join. True (the default when hosting) opens it.</summary>
        public bool? OpenToNewPlayers { get; set; }

        /// <summary>A label players filter on, such as the game's mode; 32 characters at most. An empty one clears it in an update.</summary>
        public string Mode { get; set; }

        /// <summary>A second label players filter on, such as the map's name; 64 characters at most. An empty one clears it in an update.</summary>
        public string Map { get; set; }

        /// <summary>From 2 to 16 players; null for the game's default. An update cannot set it below the players seated.</summary>
        public int? MaxPlayers { get; set; }

        /// <summary>The game's own data on the session, under 4 KB as JSON. In an update it replaces all of the old data; an empty one clears it.</summary>
        public IReadOnlyDictionary<string, object> Data { get; set; }

        /// <summary>When hosting: true (the default) keeps out players on another Game Version, false lets every version join. A session keeps what it was hosted with, so an update refuses it.</summary>
        public bool? SameVersionOnly { get; set; }

        internal SessionSettingsBody ForHosting(string partyId = null)
        {
            SessionSettingsBody body = Checked("HostSessionAsync");
            body.PartyId = partyId;
            // Only the change from the server's default is sent.
            body.SameVersionOnly = SameVersionOnly == false ? (bool?)false : null;
            return body;
        }

        internal SessionSettingsBody ForQuickJoin()
        {
            if (Public == false || OpenToNewPlayers == false)
                throw new FlockValidationException("QuickJoinAsync was given settings that make the session private or closed, and it always hosts a public one open to new players")
                {
                    Hint = "Leave Public and OpenToNewPlayers null, or host a private or closed session with HostSessionAsync."
                };
            SessionSettingsBody body = Checked("QuickJoinAsync");
            body.Visibility = null;
            body.Joinable = null;
            body.SameVersionOnly = SameVersionOnly == false ? (bool?)false : null;
            return body;
        }

        internal SessionSettingsBody ForUpdate()
        {
            if (SameVersionOnly.HasValue)
                throw new FlockValidationException("A session keeps the SameVersionOnly it was hosted with") { Hint = "Leave SameVersionOnly null in an update, or host a new session with the other choice." };
            if (Public == null && OpenToNewPlayers == null && Mode == null && Map == null && MaxPlayers == null && Data == null)
                throw new FlockValidationException("Nothing to update: no session setting was given") { Hint = "Set at least one member of FlockMultiplayerSessionSettings." };
            return Checked("UpdateAsync");
        }

        private SessionSettingsBody Checked(string call)
        {
            if (MaxPlayers < FewestPlayers || MaxPlayers > MostPlayers)
                throw new FlockValidationException($"A session seats {FewestPlayers} to {MostPlayers} players; {call} was given {MaxPlayers}") { Hint = $"Set MaxPlayers from {FewestPlayers} to {MostPlayers}, or leave it null." };
            return new SessionSettingsBody
            {
                Visibility = Public == null ? null : Public.Value ? PublicSession : PrivateSession,
                Joinable = OpenToNewPlayers,
                Mode = Label(Mode, "mode", LongestMode, call),
                Map = Label(Map, "map", LongestMap, call),
                MaxPlayers = MaxPlayers,
                // A copy: the call may wait its turn, and the game may change its own meanwhile.
                Data = Data == null ? null : new Dictionary<string, object>(Data),
            };
        }

        /// <summary>A label as the server stores it, without the spaces around it; refused when it is too long.</summary>
        internal static string Label(string label, string name, int longest, string call)
        {
            string trimmed = label?.Trim();
            if (trimmed != null && trimmed.Length > longest)
                throw new FlockValidationException($"{call} was given a {name} of {trimmed.Length} characters; a session's {name} holds {longest} at most")
                {
                    Hint = $"Use a short label, such as \"duel\" or \"dunes\", and put anything longer in the session's data."
                };
            return trimmed;
        }

        internal static bool IsPublic(string visibility) => visibility == PublicSession;
    }
}
