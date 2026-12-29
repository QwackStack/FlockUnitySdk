using System;
using Flock.Models;

namespace Flock.Providers
{
    /// <summary>Where a search for replacement players stands. An open set: the server can add statuses, so compare with these and keep a default.</summary>
    public static class FlockReplacementSearchStatus
    {
        /// <summary>Searching: players waiting in the queue that made the session take its free seats.</summary>
        public const string Open = "open";
        /// <summary>Every seat the queue's match holds is taken.</summary>
        public const string Filled = "filled";
        /// <summary>The host stopped it with <see cref="FlockMultiplayerSession.StopFindingReplacementPlayersAsync"/>.</summary>
        public const string Cancelled = "cancelled";
        /// <summary>Its time limit passed.</summary>
        public const string Expired = "expired";
        /// <summary>The session ended.</summary>
        public const string Ended = "ended";
    }

    /// <summary>A search for players to fill a matched session's free seats, as the session last read it. A new object on every reading.</summary>
    public sealed class FlockReplacementSearch
    {
        internal FlockReplacementSearch(ReplacementSearchRecord search)
        {
            Status = search.Status;
            SeatsOpen = search.SeatsOpen;
            SeatsFilled = search.SeatsFilled;
            ExpiresAt = search.ExpiresAt.UtcDateTime;
        }

        /// <summary>A <see cref="FlockReplacementSearchStatus"/> value, or a status the server added.</summary>
        public string Status { get; }

        /// <summary>How many seats are still to fill while it is open; 0 once it is not.</summary>
        public int SeatsOpen { get; }

        /// <summary>How many players it has seated.</summary>
        public int SeatsFilled { get; }

        /// <summary>When it stops searching (UTC): its time limit, never past the session's own end.</summary>
        public DateTime ExpiresAt { get; }

        internal static bool Same(FlockReplacementSearch one, FlockReplacementSearch other)
        {
            if (one == null || other == null)
                return one == other;
            return one.Status == other.Status && one.SeatsOpen == other.SeatsOpen && one.SeatsFilled == other.SeatsFilled && one.ExpiresAt == other.ExpiresAt;
        }
    }
}
