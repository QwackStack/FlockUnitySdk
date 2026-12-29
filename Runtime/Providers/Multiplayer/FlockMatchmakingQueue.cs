using System.Collections.Generic;
using Flock.Models;

namespace Flock.Providers
{
    /// <summary>One of the game's matchmaking queues, as <see cref="FlockMultiplayerProvider.GetMatchmakingQueuesAsync"/> lists it.</summary>
    public sealed class FlockMatchmakingQueue
    {
        internal FlockMatchmakingQueue(MatchmakingQueue queue)
        {
            Name = queue.Name;
            MinPlayers = queue.MinPlayers;
            MaxPlayers = queue.MaxPlayers;
            TeamCount = queue.TeamCount;
            TeamSize = queue.TeamSize;
            Data = FlockJsonValues.ReadOnlyCopy(queue.Data);
        }

        /// <summary>The name <see cref="FlockMultiplayerProvider.FindMatchAsync"/> takes, letter case included.</summary>
        public string Name { get; }

        /// <summary>The fewest players a match in this queue is made with.</summary>
        public int MinPlayers { get; }

        /// <summary>The most players a match in this queue is made with.</summary>
        public int MaxPlayers { get; }

        /// <summary>How many teams each match has, or null in a queue without teams.</summary>
        public int? TeamCount { get; }

        /// <summary>How many players each team has, or null in a queue without teams.</summary>
        public int? TeamSize { get; }

        /// <summary>The studio's own data on the queue, as set in the Flock dashboard. Read one value with <see cref="TryGetData{T}"/>.</summary>
        public IReadOnlyDictionary<string, object> Data { get; }

        /// <summary>Reads one <see cref="Data"/> value as <typeparamref name="T"/>. False when the key is absent or the value cannot become a T.</summary>
        public bool TryGetData<T>(string key, out T value) => FlockJsonValues.TryRead(Data, key, out value);
    }
}
