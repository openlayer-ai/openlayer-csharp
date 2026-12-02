using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Openlayer
{
    /// <summary>
    /// Debug output for the SDK. It is off by default. Turn it on with <c>OPENLAYER_LOG=debug</c>
    /// (the same variable as the Python and TypeScript SDKs) or with a <c>Debug</c> option.
    /// Messages go to stderr, or to the <c>Logger</c> option when it is set.
    /// </summary>
    internal static class DebugLog
    {
        internal const string EnvironmentVariable = "OPENLAYER_LOG";
        private const int MaxBodyLength = 2000;

        internal static bool IsEnabled(bool? option)
        {
            if (option.HasValue)
            {
                return option.Value;
            }

            var value = Environment.GetEnvironmentVariable(EnvironmentVariable)?.Trim();
            return string.Equals(value, "debug", StringComparison.OrdinalIgnoreCase);
        }

        internal static void Write(Action<string>? logger, string message)
        {
            var line = "[openlayer] " + message;
            try
            {
                if (logger != null)
                {
                    logger(line);
                }
                else
                {
                    Console.Error.WriteLine(line);
                }
            }
            catch
            {
                // Debug output must never break the app.
            }
        }

        /// <summary>Show only the end of a secret, for example <c>...a1b2</c>.</summary>
        internal static string Mask(string? secret)
        {
            if (string.IsNullOrWhiteSpace(secret))
            {
                return "<missing>";
            }

            var s = secret!.Trim();
            return s.Length <= 8 ? "<set>" : "..." + s.Substring(s.Length - 4);
        }

        internal static string Truncate(string text) =>
            text.Length <= MaxBodyLength ? text : text.Substring(0, MaxBodyLength) + $"... ({text.Length} chars)";

        /// <summary>
        /// Logs each HTTP attempt: method, URL, status and time, and the response body when the
        /// status is not a success. It never logs headers, so the API key stays out of the logs.
        /// </summary>
        internal sealed class HttpHandler : DelegatingHandler
        {
            private readonly Action<string>? _logger;

            internal HttpHandler(Action<string>? logger)
            {
                _logger = logger;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var watch = Stopwatch.StartNew();
                var size = request.Content?.Headers.ContentLength;
                HttpResponseMessage response;
                try
                {
                    response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Write(_logger, $"HTTP {request.Method} {request.RequestUri} failed after {watch.ElapsedMilliseconds} ms: {ex.GetType().Name}: {ex.Message}");
                    throw;
                }

                var line = $"HTTP {request.Method} {request.RequestUri} -> {(int)response.StatusCode} {response.StatusCode} ({watch.ElapsedMilliseconds} ms";
                line += size.HasValue ? $", request body {size} bytes)" : ")";
                if (!response.IsSuccessStatusCode && response.Content != null)
                {
                    try
                    {
                        await response.Content.LoadIntoBufferAsync().ConfigureAwait(false);
                        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        line += ": " + Truncate(body);
                    }
                    catch (Exception ex)
                    {
                        line += $": <could not read the response body: {ex.Message}>";
                    }
                }

                Write(_logger, line);
                return response;
            }
        }
    }
}
