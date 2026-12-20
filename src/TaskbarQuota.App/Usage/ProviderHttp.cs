using System;
using System.Net;
using System.Net.Http;

namespace TaskbarQuota.Usage
{
    /// <summary>
    /// Shared HTTP handler and timeout-scoped clients for provider usage requests.
    /// Uses a finite pooled connection lifetime so DNS updates are observed by a long-running process,
    /// and disables automatic cookies so per-request Cookie headers are never polluted by a shared jar.
    /// </summary>
    internal static class ProviderHttp
    {
        internal static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(5);
        internal const DecompressionMethods Decompression =
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli;

        internal static readonly SocketsHttpHandler SharedHandler = CreateHandler();

        internal static readonly HttpClient Client15s = CreateClient(TimeSpan.FromSeconds(15));
        internal static readonly HttpClient Client20s = CreateClient(TimeSpan.FromSeconds(20));
        internal static readonly HttpClient Client30s = CreateClient(TimeSpan.FromSeconds(30));

        internal static SocketsHttpHandler CreateHandler() => new()
        {
            PooledConnectionLifetime = PooledConnectionLifetime,
            AutomaticDecompression = Decompression,
            UseCookies = false,
        };

        private static HttpClient CreateClient(TimeSpan timeout) => new(SharedHandler, disposeHandler: false)
        {
            Timeout = timeout,
        };
    }
}
