#if !UNITY_WEBGL || UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Flock.Http
{
    /// <summary>System.Net.Http transport. Used on every platform except WebGL builds, where HttpClient has no transport.</summary>
    public sealed class SystemNetHttpAdapter : IFlockHttpAdapter
    {
        // Unity's own limit is under four a server (measured), and live updates keep one held: a burst of others, or the cancel sent while the game quits, would wait.
        private const int ConnectionsAServer = 16;

        private readonly HttpClient _client;

        public SystemNetHttpAdapter(TimeSpan timeout)
        {
            _client = new HttpClient();
            if (timeout > TimeSpan.Zero)
                _client.Timeout = timeout;
        }

        public async Task<FlockHttpResponse> SendAsync(FlockHttpRequest request, CancellationToken cancellationToken)
        {
            using (HttpRequestMessage message = new HttpRequestMessage(new HttpMethod(request.Method), request.Url))
            {
                // Set with each request, as a server's connections are forgotten when idle. HttpClientHandler's own setting is not implemented in Unity.
                ServicePointManager.FindServicePoint(message.RequestUri, WebRequest.DefaultWebProxy).ConnectionLimit = ConnectionsAServer;
                ApplyHeaders(message, request.Headers);
                if (request.JsonBody != null)
                    message.Content = new StringContent(request.JsonBody, Encoding.UTF8, "application/json");

                try
                {
                    using (HttpResponseMessage response = await _client.SendAsync(message, cancellationToken).ConfigureAwait(FlockWaiting.ResumeOnCallersThread))
                    {
                        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(FlockWaiting.ResumeOnCallersThread);
                        return new FlockHttpResponse
                        {
                            Result = FlockHttpResult.Success,
                            StatusCode = (int)response.StatusCode,
                            Body = body,
                            RetryAfterHeader = ReadRetryAfter(response)
                        };
                    }
                }
                catch (HttpRequestException ex)
                {
                    return new FlockHttpResponse
                    {
                        Result = FlockHttpResult.ConnectionError,
                        Body = (ex.InnerException ?? ex).Message
                    };
                }
                catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // HttpClient.Timeout fired (the user's token did not) — surface as a retryable timeout.
                    return new FlockHttpResponse { Result = FlockHttpResult.Timeout };
                }
            }
        }

        private static string ReadRetryAfter(HttpResponseMessage response)
        {
            if (response.Headers.TryGetValues("Retry-After", out IEnumerable<string> values))
            {
                foreach (string value in values)
                    return value;
            }
            return null;
        }

        private static void ApplyHeaders(HttpRequestMessage message, Dictionary<string, string> headers)
        {
            if (headers == null)
                return;
            foreach (KeyValuePair<string, string> kvp in headers)
            {
                if (!string.IsNullOrEmpty(kvp.Value))
                    message.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
            }
        }
    }
}
#endif
