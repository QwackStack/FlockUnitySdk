using System;
using System.Collections.Generic;
using Flock.Models;

namespace Flock.Providers
{
    /// <summary>One public session as <see cref="FlockMultiplayerProvider.BrowseSessionsAsync"/> listed it: enough to choose one, then join it with <see cref="FlockMultiplayerProvider.JoinSessionByIdAsync"/>. By then it may be full, closed or private, and the join says which.</summary>
    public sealed class FlockMultiplayerSessionListing
    {
        internal FlockMultiplayerSessionListing(SessionListingRecord listed)
        {
            Id = listed.Id;
            HostPlayerId = listed.HostPlayerId;
            MaxPlayers = listed.MaxPlayers;
            PlayersSeated = listed.SeatedCount;
            FreeSeats = listed.FreeSeats;
            Mode = listed.Mode;
            Map = listed.Map;
            Data = FlockJsonValues.ReadOnlyCopy(listed.Data);
            GameVersionId = listed.GameVersionId;
            SameVersionOnly = listed.SameVersionOnly;
        }

        public string Id { get; }

        public string HostPlayerId { get; }

        public int MaxPlayers { get; }

        public int PlayersSeated { get; }

        public int FreeSeats { get; }

        /// <summary>Its first label, or null.</summary>
        public string Mode { get; }

        /// <summary>Its second label, or null.</summary>
        public string Map { get; }

        /// <summary>The game's own data on it. Read one value with <see cref="TryGetData{T}"/>.</summary>
        public IReadOnlyDictionary<string, object> Data { get; }

        /// <summary>The Game Version it was hosted on, or null when the host's game sent none.</summary>
        public string GameVersionId { get; }

        /// <summary>True when only players on <see cref="GameVersionId"/> may join. The list leaves out one this player's build may not join.</summary>
        public bool SameVersionOnly { get; }

        /// <summary>Reads one <see cref="Data"/> value as <typeparamref name="T"/>. False when the key is absent or the value cannot become a T.</summary>
        public bool TryGetData<T>(string key, out T value) => FlockJsonValues.TryRead(Data, key, out value);
    }

    /// <summary>One page of the public sessions <see cref="FlockMultiplayerProvider.BrowseSessionsAsync"/> lists, newest first.</summary>
    public sealed class FlockMultiplayerSessionListPage
    {
        internal FlockMultiplayerSessionListPage(PaginatedResponse<SessionListingRecord> page)
        {
            Items = Array.AsReadOnly(Array.ConvertAll(page.Items, listed => new FlockMultiplayerSessionListing(listed)));
            Page = page.Page;
            Limit = page.Limit;
            Total = page.Total;
        }

        public IReadOnlyList<FlockMultiplayerSessionListing> Items { get; }

        /// <summary>Which page this is, counted from 1.</summary>
        public int Page { get; }

        /// <summary>How many sessions a full page holds.</summary>
        public int Limit { get; }

        /// <summary>How many sessions are listed across every page.</summary>
        public int Total { get; }

        /// <summary>True when sessions are listed beyond this page.</summary>
        public bool HasMore => (long)Page * Limit < Total;
    }
}
