using System.Threading.Tasks;
using Windows.Storage.Streams;
using Windows.Web.Http;

namespace BrowserCore.Net
{
    // Minimal stub to satisfy Engine references when a full cache implementation
    // is not present. Always returns null so callers fall back to live HTTP.
    public sealed class HttpCache
    {
        private static readonly HttpCache _instance = new HttpCache();
        public static HttpCache Instance { get { return _instance; } }

        // WinRT HttpClient
        public Task<string> GetStringAsync(HttpClient client, HttpRequestMessage req)
        {
            return Task.FromResult<string>(null);
        }

        public Task<IBuffer> GetBufferWinRtAsync(HttpClient client, HttpRequestMessage req)
        {
            return Task.FromResult<IBuffer>(null);
        }

        // System.Net.Http overloads (used by some engine code paths)
        public System.Threading.Tasks.Task<string> GetStringAsync(System.Net.Http.HttpClient client, System.Net.Http.HttpRequestMessage req)
        {
            return System.Threading.Tasks.Task.FromResult<string>(null);
        }
        public System.Threading.Tasks.Task<byte[]> GetBufferAsync(System.Net.Http.HttpClient client, System.Net.Http.HttpRequestMessage req)
        {
            return System.Threading.Tasks.Task.FromResult<byte[]>(null);
        }
    }
}
