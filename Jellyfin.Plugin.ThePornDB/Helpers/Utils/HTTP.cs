using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ComposableAsync;
using Microsoft.Extensions.Caching.Abstractions;
using RateLimiter;

namespace ThePornDB.Helpers.Utils
{
    internal static class HTTP
    {
        static HTTP()
        {
            Http.Timeout = Timeout.InfiniteTimeSpan;
        }

        private static CookieContainer CookieContainer { get; } = new CookieContainer();

#if __EMBY__
        private static StandardSocketsHttpHandler SocketsHttpHandler { get; } = new StandardSocketsHttpHandler()
#else
        private static SocketsHttpHandler SocketsHttpHandler { get; } = new SocketsHttpHandler()
#endif
        {
            CookieContainer = CookieContainer,
            PooledConnectionLifetime = TimeSpan.FromSeconds(300),
        };

        private static IDictionary<HttpStatusCode, TimeSpan> CacheExpirationPerHttpResponseCode { get; } = CacheExpirationProvider.CreateSimple(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));

        private static RateLimitCachingHandler RateLimitCachingHandler { get; } = new RateLimitCachingHandler(SocketsHttpHandler, CacheExpirationPerHttpResponseCode, TimeLimiter.GetFromMaxCountByInterval(10, TimeSpan.FromSeconds(10)));

        private static HttpClient Http { get; } = new HttpClient(RateLimitCachingHandler);

        public static async Task<HTTPResponse> Request(string url, HttpMethod method, HttpContent param, IDictionary<string, string> headers, IDictionary<string, string> cookies, CancellationToken cancellationToken)
        {
            var result = new HTTPResponse
            {
                IsOK = false,
            };

            method ??= HttpMethod.Get;

            var uri = new Uri(url);

            Logger.Debug(string.Format(CultureInfo.InvariantCulture, "Requesting {1} \"{0}\"", uri.AbsoluteUri, method.Method));

            byte[] contentBytes = null;
            List<KeyValuePair<string, string[]>> contentHeaders = null;

            if (param != null)
            {
#if __EMBY__
                contentBytes = await param.ReadAsByteArrayAsync().ConfigureAwait(false);
#else
                contentBytes = await param.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
#endif

                contentHeaders = param.Headers.Select(h => new KeyValuePair<string, string[]>(h.Key, h.Value.ToArray())).ToList();
            }

            if (cookies != null)
            {
                foreach (var cookie in cookies)
                {
                    CookieContainer.Add(uri, new Cookie(cookie.Key, cookie.Value));
                }
            }

            const int maxAttempts = 5;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                using (var request = new HttpRequestMessage(method, uri))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", Consts.UserAgent);

                    if (headers != null)
                    {
                        foreach (var header in headers)
                        {
                            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                        }
                    }

                    if (contentBytes != null)
                    {
                        request.Content = new ByteArrayContent(contentBytes);

                        foreach (var header in contentHeaders)
                        {
                            request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                        }
                    }

                    HttpResponseMessage response = null;

                    try
                    {
                        response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        Logger.Error($"Request error: {e.Message}");
                        return result;
                    }

                    using (response)
                    {
                        bool shouldRetry = response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.InternalServerError || response.StatusCode == HttpStatusCode.BadGateway || response.StatusCode == HttpStatusCode.ServiceUnavailable || response.StatusCode == HttpStatusCode.GatewayTimeout;
                        if (shouldRetry && attempt < maxAttempts)
                        {
                            var delay = TimeSpan.FromSeconds(Math.Min(60, 10 * Math.Pow(2, attempt - 1)));
                            if (response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.ServiceUnavailable)
                            {
                                var retryAfter = response.Headers.RetryAfter;
                                if (retryAfter?.Delta is TimeSpan retryAfterDelta)
                                {
                                    delay = retryAfterDelta;
                                }
                                else if (retryAfter?.Date is DateTimeOffset retryAfterDate)
                                {
                                    delay = retryAfterDate - DateTimeOffset.UtcNow;
                                }
                            }

                            delay = TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 0, 60));
                            delay = TimeSpan.FromMilliseconds(delay.TotalMilliseconds * ((Random.NextDouble() * 0.2) + 1.0));

                            Logger.Debug(string.Format(CultureInfo.InvariantCulture, "HTTP {0}. Retry {1}/{2} after {3:F2} seconds.", (int)response.StatusCode, attempt, maxAttempts - 1, delay.TotalSeconds));
                            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

                            continue;
                        }

                        result.IsOK = response.IsSuccessStatusCode;
                        result.StatusCode = response.StatusCode;

#if __EMBY__
                        var requestContentBytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        result.Content = Encoding.UTF8.GetString(contentBytes);
                        result.ContentStream = new MemoryStream(contentBytes);
#else
                        var requestContentBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                        result.Content = Encoding.UTF8.GetString(contentBytes);
                        result.ContentStream = new MemoryStream(contentBytes);
#endif

                        result.Headers = response.Headers;
                        result.Cookies = CookieContainer.GetCookies(uri).Cast<Cookie>();

                        return result;
                    }
                }
            }

            return result;
        }

        public static async Task<HTTPResponse> Request(string url, HttpMethod method, HttpContent param, CancellationToken cancellationToken, IDictionary<string, string> headers = null, IDictionary<string, string> cookies = null)
            => await Request(url, method, param, headers, cookies, cancellationToken).ConfigureAwait(false);

        public static async Task<HTTPResponse> Request(string url, HttpMethod method, CancellationToken cancellationToken, IDictionary<string, string> headers = null, IDictionary<string, string> cookies = null)
            => await Request(url, method, null, headers, cookies, cancellationToken).ConfigureAwait(false);

        public static async Task<HTTPResponse> Request(string url, CancellationToken cancellationToken, IDictionary<string, string> headers = null, IDictionary<string, string> cookies = null)
            => await Request(url, null, null, headers, cookies, cancellationToken).ConfigureAwait(false);

        internal struct HTTPResponse
        {
            public string Content { get; set; }

            public Stream ContentStream { get; set; }

            public bool IsOK { get; set; }

            public HttpStatusCode StatusCode { get; set; }

            public IEnumerable<Cookie> Cookies { get; set; }

            public HttpResponseHeaders Headers { get; set; }
        }
    }
}
