using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Flock.Models
{
    /// <summary>Reads one value of a free-form JSON object the server sent, as the type the game asks for.</summary>
    internal static class FlockJsonValues
    {
        // JSON round-tripping into Dictionary<string, object> leaves whole numbers as long, decimals as
        // double, and anything nested as JObject/JArray — so a plain (int) cast on a JSON 7 throws. Going
        // back through JToken normalises all of those, and keeps Newtonsoft's types out of the public API.
        internal static bool TryConvert<T>(object raw, out T value)
        {
            value = default;
            if (raw == null) return false;

            if (raw is T direct)
            {
                value = direct;
                return true;
            }

            try
            {
                JToken token = raw as JToken ?? JToken.FromObject(raw);
                value = token.ToObject<T>();
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
            catch (InvalidCastException)
            {
                return false;
            }
            catch (FormatException)
            {
                return false;
            }
            catch (OverflowException)
            {
                // A number too large for T, such as a port published as 99999999999 read as an int.
                return false;
            }
        }

        /// <summary>Reads one value of <paramref name="values"/> as T; false when the key is absent or the value cannot become a T.</summary>
        internal static bool TryRead<T>(IReadOnlyDictionary<string, object> values, string key, out T value)
        {
            value = default;
            return !string.IsNullOrEmpty(key) && values.TryGetValue(key, out object raw) && TryConvert(raw, out value);
        }

        internal static IReadOnlyDictionary<string, object> ReadOnlyCopy(Dictionary<string, object> source)
            => new ReadOnlyDictionary<string, object>(source == null ? new Dictionary<string, object>() : new Dictionary<string, object>(source));

        /// <summary>Whether two objects the server sent hold the same values, whatever the order of their keys.</summary>
        internal static bool Same(IReadOnlyDictionary<string, object> one, IReadOnlyDictionary<string, object> other)
            => JToken.DeepEquals(JToken.FromObject(one), JToken.FromObject(other));
    }
}
