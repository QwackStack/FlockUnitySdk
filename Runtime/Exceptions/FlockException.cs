using System;
using System.Text;

namespace Flock.Exceptions
{
    public class FlockException : Exception
    {
        /// <summary>Raw server response body, kept off Message so error trackers bucket by type instead of payload.</summary>
        public string Body { get; set; }

        /// <summary>HTTP status from the server response when the error came from one; null for client-side or transport failures.</summary>
        public int? StatusCode { get; set; }

        /// <summary>Server's machine-readable error code from the coded-error body (e.g. "player.email_already_registered"); null when the body had none.</summary>
        public string Code { get; set; }

        /// <summary>Server's human-readable reason from the coded-error body (`detail.message`); null when the body had none.</summary>
        public string ServerMessage { get; set; }

        private string _hint;

        /// <summary>How to fix this failure, written by the SDK: the advice given where it was thrown, else its code's, else the advice for its kind of failure (<see cref="FlockErrorHints.ForFailure"/>). Never empty.</summary>
        public string Hint
        {
            get => string.IsNullOrEmpty(_hint) ? FlockErrorHints.ForFailure(this) : _hint;
            set => _hint = value;
        }

        /// <summary>Short label of the SDK call that failed (e.g. "Device login"), stamped by the provider that issued it.</summary>
        public string Operation { get; set; }

        /// <summary>True when a purchase, fund grant, consume or store redemption failed with no answer saying whether it was done (no answer, a server error naming no cause, an answer that could not be read, or a web checkout that could no longer be read before it ended): read the player's inventory and wallet before offering it again (the SDK drops its cached copy of the player's data, so the next read asks the server). A call cancelled through its token after an attempt with no answer ends with that attempt's failure, this set; with none, it ends with OperationCanceledException and may still have been done.</summary>
        public bool OutcomeUnknown { get; set; }

        /// <summary>Typed form of <see cref="Code"/> for readable checks/switches; <see cref="FlockErrorCode.Unknown"/> when there was no code or this SDK version doesn't recognize it.</summary>
        public FlockErrorCode ErrorCode => FlockErrorCodes.Parse(Code);

        // Another game's version than the API key's: refused before the server reads what was sent, so it says nothing about that.
        internal bool IsAboutTheGameVersion => ErrorCode == FlockErrorCode.GameVersionGameVersionNotFound;

        // A 404 or 405 no route answered (a wrong API URL, a server without the route), so it says nothing about what was sent.
        internal bool IsAboutTheAddress => StatusCode == 405 || (StatusCode == 404 && (string.IsNullOrEmpty(Code) || ErrorCode == FlockErrorCode.RequestNotFound));

        /// <summary>Composed from <see cref="Operation"/>, the server's reason, the code/status tag and <see cref="Hint"/> so one console line names both the problem and the fix.</summary>
        public override string Message => ComposeMessage();

        public FlockException(string message) : base(message) { }
        public FlockException(string message, Exception innerException) : base(message, innerException) { }

        /// <summary>Appends <see cref="Body"/> to the standard exception text so logs show the raw payload too.</summary>
        public override string ToString()
        {
            return string.IsNullOrEmpty(Body) ? base.ToString() : $"{base.ToString()}\nResponse body: {Body}";
        }

        // What is wrong is the server's own reason when the body carried one, the cause the SDK names otherwise; the fix follows.
        private string ComposeMessage()
        {
            StringBuilder text = new StringBuilder();

            if (!string.IsNullOrEmpty(Operation))
                text.Append(Operation).Append(" failed: ");

            text.Append(string.IsNullOrEmpty(ServerMessage) ? base.Message : ServerMessage);

            string tag = ComposeTag();
            if (tag.Length > 0)
                text.Append(' ').Append(tag);

            if (!string.IsNullOrEmpty(Hint))
                text.Append("\nFix: ").Append(Hint);

            return text.ToString();
        }

        // Bounded, low-cardinality identifiers only — keeps error-tracker grouping meaningful.
        private string ComposeTag()
        {
            bool hasCode = !string.IsNullOrEmpty(Code);
            if (hasCode && StatusCode.HasValue)
                return $"[{Code}, HTTP {StatusCode.Value}]";
            if (hasCode)
                return $"[{Code}]";
            if (StatusCode.HasValue)
                return $"[HTTP {StatusCode.Value}]";
            return string.Empty;
        }
    }

    public class FlockNetworkException : FlockException
    {
        /// <summary>Server-provided Retry-After hint (429/503); honored by the retry handler when set.</summary>
        public TimeSpan? RetryAfter { get; set; }

        public FlockNetworkException(string message) : base(message) { }
        public FlockNetworkException(string message, Exception innerException) : base(message, innerException) { }

        public FlockNetworkException(string message, int statusCode) : base(message)
        {
            StatusCode = statusCode;
        }

        public FlockNetworkException(string message, int statusCode, Exception innerException) : base(message, innerException)
        {
            StatusCode = statusCode;
        }

        // Permanent 4xx is an authoritative server answer; 408/429 are 4xx but transient by spec.
        public static bool IsPermanentStatus(int? statusCode)
        {
            if (!statusCode.HasValue)
                return false;

            int code = statusCode.Value;
            if (code == 408 || code == 429)
                return false;

            return code >= 400 && code < 500;
        }
    }

    public class FlockAuthException : FlockException
    {
        public FlockAuthException(string message) : base(message) { }
        public FlockAuthException(string message, Exception innerException) : base(message, innerException) { }

        // The server checks the key before it reads the player's token or the request, and codes such a refusal game.*.
        internal bool IsAboutTheGamesApiKey => StatusCode == 401 && Code != null && Code.StartsWith("game.", StringComparison.Ordinal);

        // Not a 403 ("not allowed"), nor a 401 about the game's API key.
        internal bool IsAboutThePlayersSignIn => StatusCode != 403 && !IsAboutTheGamesApiKey;
    }

    public class FlockValidationException : FlockException
    {
        public FlockValidationException(string message) : base(message) { }
        public FlockValidationException(string message, Exception innerException) : base(message, innerException) { }
    }

    /// <summary>The server's response could not be turned into the expected type — malformed JSON or an empty body. Permanent, so it is not retried.</summary>
    public class FlockSerializationException : FlockException
    {
        public FlockSerializationException(string message) : base(message) { }
        public FlockSerializationException(string message, Exception innerException) : base(message, innerException) { }
    }
}
