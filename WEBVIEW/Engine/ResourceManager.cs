using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Web.Http;
// Removed duplicate using Windows.Storage directive

namespace BrowserCore.Engine
{
    public sealed class ResourceManager
    {
        // Optional diagnostic sink; host can assign to surface timings in UI.
        public static System.Action<string> LogSink;
        private readonly HttpClient _http;

        private sealed class TextEntry { public string Body; public string ContentType; }
        private readonly Dictionary<string, LinkedListNode<Tuple<string, TextEntry>>> _textMap = new Dictionary<string, LinkedListNode<Tuple<string, TextEntry>>>(StringComparer.Ordinal);
        private readonly LinkedList<Tuple<string, TextEntry>> _textLru = new LinkedList<Tuple<string, TextEntry>>();
        private readonly int _textCap = 128;

        private sealed class ImgEntry { public IBuffer Buffer; public string ContentType; }
        private readonly Dictionary<string, LinkedListNode<Tuple<string, ImgEntry>>> _imgMap = new Dictionary<string, LinkedListNode<Tuple<string, ImgEntry>>>(StringComparer.Ordinal);
        private readonly LinkedList<Tuple<string, ImgEntry>> _imgLru = new LinkedList<Tuple<string, ImgEntry>>();
        private readonly int _imgCap = 64;

    public Uri LastTextResponseUri { get; private set; }

        private sealed class HstsEntry { public DateTimeOffset Expiry; public bool IncludeSub; }
        private readonly Dictionary<string, HstsEntry> _hsts = new Dictionary<string, HstsEntry>(StringComparer.OrdinalIgnoreCase);
        private const string HstsStoreKey = "hsts_store_v1";

        public ResourceManager(HttpClient http)
        {
            _http = http ?? new HttpClient();
            LoadHsts();
        }

        private void LoadHsts()
        {
            try
            {
                object raw;
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue(HstsStoreKey, out raw))
                {
                    var s = raw as string; if (string.IsNullOrWhiteSpace(s)) return;
                    var lines = s.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        var parts = lines[i].Split('|');
                        if (parts.Length >= 3)
                        {
                            DateTimeOffset exp; bool inc;
                            if (DateTimeOffset.TryParse(parts[1], out exp) && bool.TryParse(parts[2], out inc))
                                _hsts[parts[0]] = new HstsEntry { Expiry = exp, IncludeSub = inc };
                        }
                    }
                }
            }
            catch { }
        }

        private void SaveHsts()
        {
            try
            {
                var sb = new StringBuilder();
                foreach (var kv in _hsts)
                    if (kv.Value != null)
                        sb.Append(kv.Key).Append('|').Append(kv.Value.Expiry.ToString("o")).Append('|').Append(kv.Value.IncludeSub ? "true" : "false").Append('\n');
                ApplicationData.Current.LocalSettings.Values[HstsStoreKey] = sb.ToString();
            }
            catch { }
        }

        private static bool LooksTextual(string contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType)) return false;
            var ct = contentType.ToLowerInvariant();
            return ct.StartsWith("text/") || ct.Contains("javascript") || ct.Contains("json");
        }

        private static void AddHeaderSafe(HttpRequestMessage req, string name, string value)
        { try { if (!string.IsNullOrWhiteSpace(value)) req.Headers.TryAppendWithoutValidation(name, value); } catch { } }

        private static string SafePartition(string origin)
        {
            return string.IsNullOrWhiteSpace(origin) ? "default" : origin.ToLowerInvariant();
        }

        private static string DetermineSecFetchSite(Uri referer, Uri request)
        {
            try
            {
                if (request == null) return "none";
                if (referer == null) return "none";
                var refHost = referer.Host ?? string.Empty;
                var reqHost = request.Host ?? string.Empty;
                if (string.Equals(refHost, reqHost, StringComparison.OrdinalIgnoreCase))
                    return "same-origin";
                if (IsSameSite(refHost, reqHost))
                    return "same-site";
                return "cross-site";
            }
            catch { return "none"; }
        }

        private static bool IsSameSite(string hostA, string hostB)
        {
            if (string.IsNullOrEmpty(hostA) || string.IsNullOrEmpty(hostB)) return false;
            if (hostA.EndsWith("." + hostB, StringComparison.OrdinalIgnoreCase)) return true;
            if (hostB.EndsWith("." + hostA, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string HashForFile(string key)
        {
            try
            {
                // Short, stable 64-bit FNV-1a hex digest to avoid PathTooLong on WP paths
                var text = key ?? string.Empty;
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                unchecked
                {
                    ulong h = 1469598103934665603UL; // FNV-1a 64 offset basis
                    for (int i = 0; i < bytes.Length; i++) { h ^= bytes[i]; h *= 1099511628211UL; }
                    return h.ToString("x16");
                }
            }
            catch { return "0"; }
        }

        private static bool IsHttps(Uri u) => u != null && string.Equals(u.Scheme, "https", StringComparison.OrdinalIgnoreCase);

        private Uri UpgradeIfHsts(Uri u)
        {
            try
            {
                if (u == null || IsHttps(u)) return u;
                var host = u.Host ?? string.Empty;
                foreach (var kv in _hsts)
                {
                    var d = kv.Value; if (d == null || d.Expiry <= DateTimeOffset.UtcNow) continue;
                    if (string.Equals(host, kv.Key, StringComparison.OrdinalIgnoreCase) || (d.IncludeSub && host.EndsWith("." + kv.Key, StringComparison.OrdinalIgnoreCase)))
                    {
                        var b = new UriBuilder(u) { Scheme = "https", Port = -1 };
                        return b.Uri;
                    }
                }
            }
            catch { }
            return u;
        }

        private void NoteHsts(HttpResponseMessage resp, Uri finalUri)
        {
            try
            {
                if (!IsHttps(finalUri) || resp == null) return;
                var headers = resp.Headers.ToString();
                var m = Regex.Match(headers ?? string.Empty, @"Strict-Transport-Security\s*:\s*(?<v>[^\r\n]+)", RegexOptions.IgnoreCase);
                if (!m.Success) return;
                var v = m.Groups["v"].Value;
                var max = Regex.Match(v, @"max-age\s*=\s*(?<s>\d+)", RegexOptions.IgnoreCase);
                long sec = 0; if (!max.Success || !long.TryParse(max.Groups["s"].Value, out sec) || sec <= 0) return;
                bool include = v.IndexOf("includesubdomains", StringComparison.OrdinalIgnoreCase) >= 0;
                _hsts[finalUri.Host ?? ""] = new HstsEntry { Expiry = DateTimeOffset.UtcNow.AddSeconds(sec), IncludeSub = include };
                SaveHsts();
            }
            catch { }
        }

        // Text with redirect + small disk cache (5m TTL)
        public async Task<string> FetchTextAsync(Uri url, Uri referer = null, string accept = null, string secFetchDest = null)
        {
            if (url == null) return null;
            
            // Handle ms-appx scheme locally
            if (string.Equals(url.Scheme, "ms-appx", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var file = await StorageFile.GetFileFromApplicationUriAsync(url);
                    return await FileIO.ReadTextAsync(file);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[FetchText] ms-appx failed: {url} {ex.Message}");
                    return null;
                }
            }

            url = UpgradeIfHsts(url);
            LastTextResponseUri = null;
            string partition = SafePartition(referer != null ? (referer.Host ?? "") : "");
            var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("cache_" + partition, CreationCollisionOption.OpenIfExists);
            var key = url.AbsoluteUri; var fname = HashForFile(key) + ".txt"; var meta = HashForFile(key) + ".meta";

            try
            {
                var item = await folder.GetItemAsync(fname) as StorageFile;
                var metaItem = await folder.GetItemAsync(meta) as StorageFile;
                if (item != null && metaItem != null)
                {
                    try
                    {
                        var metaPayload = await FileIO.ReadTextAsync(metaItem);
                        var timestampPart = metaPayload;
                        var finalPart = string.Empty;
                        if (!string.IsNullOrEmpty(metaPayload))
                        {
                            var split = metaPayload.IndexOf('|');
                            if (split >= 0)
                            {
                                timestampPart = metaPayload.Substring(0, split);
                                finalPart = metaPayload.Substring(split + 1);
                            }
                        }

                        DateTimeOffset ts;
                        if (DateTimeOffset.TryParse(timestampPart, out ts) && (DateTimeOffset.UtcNow - ts) < TimeSpan.FromMinutes(5))
                        {
                            Uri cachedFinal = null;
                            if (!string.IsNullOrWhiteSpace(finalPart))
                            {
                                try { if (!Uri.TryCreate(finalPart, UriKind.Absolute, out cachedFinal)) cachedFinal = null; } catch { cachedFinal = null; }
                            }
                            LastTextResponseUri = cachedFinal ?? url;
                            return await FileIO.ReadTextAsync(item);
                        }
                    }
                    catch { }
                }
            }
            catch { }

            var refererOriginal = referer;
            Uri previousRequest = null;

            try
            {
                var _startFetch = DateTimeOffset.UtcNow;
                Uri current = url; HttpResponseMessage resp = null; int hops = 0; HttpRequestMessage req = null;
                while (hops < 5)
                {
                    req = new HttpRequestMessage(HttpMethod.Get, current);
                    AddHeaderSafe(req, "Accept", string.IsNullOrWhiteSpace(accept) ? "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.7" : accept);
                    // Update to Chrome 131
                    var uaDesktop = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
                    var uaMobile  = "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36";
                    var destLower = (secFetchDest ?? "").ToLowerInvariant();
                    var ua = (destLower == "document" || destLower == "iframe") ? uaMobile : uaDesktop;
                    AddHeaderSafe(req, "User-Agent", ua);
                    AddHeaderSafe(req, "Accept-Language", "en-US,en;q=0.9");
                    // Let HttpClient handle encoding
                    // AddHeaderSafe(req, "Accept-Encoding", "gzip, deflate, br");
                    
                    // Remove Sec-Fetch headers as they might be incorrect and trigger WAF
                    /*
                    AddHeaderSafe(req, "Sec-Fetch-Dest", string.IsNullOrWhiteSpace(secFetchDest) ? "empty" : secFetchDest);
                    var fetchMode = "cors";
                    if (destLower == "document" || destLower == "iframe") fetchMode = "navigate";
                    else if (destLower == "style" || destLower == "script" || destLower == "image" || destLower == "font") fetchMode = "no-cors";
                    AddHeaderSafe(req, "Sec-Fetch-Mode", fetchMode);
                    var effectiveReferer = refererOriginal ?? previousRequest;
                    if (effectiveReferer != null) AddHeaderSafe(req, "Referer", effectiveReferer.AbsoluteUri);
                    AddHeaderSafe(req, "Sec-Fetch-Site", DetermineSecFetchSite(effectiveReferer, current));
                    */
                    var effectiveReferer = refererOriginal ?? previousRequest;
                    if (effectiveReferer != null) AddHeaderSafe(req, "Referer", effectiveReferer.AbsoluteUri);
                    // Per-type timeout: styles/scripts faster than docs
                    var cts = new System.Threading.CancellationTokenSource();
                    try
                    {
                        int sec = 8;
                        var d = (secFetchDest ?? "").ToLowerInvariant();
                        if (d == "document" || d == "iframe") sec = 12;
                        cts.CancelAfter(System.TimeSpan.FromSeconds(sec));
                    }
                    catch { }
                    try { resp = await _http.SendRequestAsync(req).AsTask(cts.Token); }
                    catch (Exception sendEx)
                    {
                        try { System.Diagnostics.Debug.WriteLine("[FetchTextError] send failed " + current + " ex=" + sendEx.Message); } catch { }
                        resp = null;
                    }
                    var code = (int)resp.StatusCode;
                    if (code >= 300 && code < 400 && resp.Headers.Location != null)
                    {
                        var loc = resp.Headers.Location; if (!loc.IsAbsoluteUri) loc = new Uri(current, loc);
                        previousRequest = current;
                        current = UpgradeIfHsts(loc);
                        hops++;
                        continue;
                    }
                    break;
                }
                if (resp == null || !resp.IsSuccessStatusCode)
                {
                    try { System.Diagnostics.Debug.WriteLine("[FetchTextFail] url=" + url + " hops=" + hops + " status=" + (resp!=null?(int)resp.StatusCode:0)); } catch { }
                    return null;
                }
                var finalUri = resp?.RequestMessage?.RequestUri ?? current ?? url;
                LastTextResponseUri = finalUri;
                NoteHsts(resp, finalUri ?? url);

                var ct = resp.Content != null && resp.Content.Headers != null && resp.Content.Headers.ContentType != null ? resp.Content.Headers.ContentType.MediaType : null;
                string text = null;
                try { text = await resp.Content.ReadAsStringAsync(); }
                catch (Exception bodyEx)
                {
                    try { System.Diagnostics.Debug.WriteLine("[FetchTextError] body read failed url=" + url + " ex=" + bodyEx.Message); } catch { }
                    text = null;
                }
                try { var _elapsed = DateTimeOffset.UtcNow - _startFetch; var _msg = "[FetchText] " + url + " in " + (int)_elapsed.TotalMilliseconds + "ms"; System.Diagnostics.Debug.WriteLine(_msg); if (LogSink != null) LogSink(_msg); } catch { }

                if (LooksTextual(ct))
                {
                    // memory cache
                    var entry = new TextEntry { Body = text ?? string.Empty, ContentType = ct ?? string.Empty };
                    var pair = Tuple.Create(key, entry);
                    var node = new LinkedListNode<Tuple<string, TextEntry>>(pair);
                    _textLru.AddFirst(node); _textMap[key] = node;
                    if (_textLru.Count > _textCap) { var last = _textLru.Last; if (last != null) { _textMap.Remove(last.Value.Item1); _textLru.RemoveLast(); } }

                    // disk cache
                    try
                    {
                        var file = await folder.CreateFileAsync(fname, CreationCollisionOption.ReplaceExisting);
                        await FileIO.WriteTextAsync(file, entry.Body);
                        var mfile = await folder.CreateFileAsync(meta, CreationCollisionOption.ReplaceExisting);
                        var metaPayload = DateTimeOffset.UtcNow.ToString("o") + "|" + (finalUri != null ? finalUri.AbsoluteUri : string.Empty);
                        await FileIO.WriteTextAsync(mfile, metaPayload);
                    }
                    catch { }
                }
                if (string.IsNullOrEmpty(text))
                {
                    try { System.Diagnostics.Debug.WriteLine("[FetchTextEmpty] url=" + url); } catch { }
                }
                return text;
            }
            catch (Exception ex) {
                try {
                    var msg = $"[FetchTextException] url={url} ex={ex.Message}";
                    System.Diagnostics.Debug.WriteLine(msg);
                    LogSink?.Invoke(msg);
                } catch { }
                // Return a clear error message for text resources
                return $"<!-- Resource load failed: {System.Net.WebUtility.HtmlEncode(url?.ToString() ?? "(null)")} : {System.Net.WebUtility.HtmlEncode(ex.Message)} -->";
            }
        }

        // Extended variant with explicit UA and Accept-Encoding overrides for multi-strategy fallback
        public async Task<string> FetchTextWithOptionsAsync(Uri url, Uri referer, string accept, string secFetchDest, string userAgentOverride, string acceptEncodingOverride)
        {
            if (url == null) return null;
            LastTextResponseUri = null;
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                AddHeaderSafe(req, "Accept", string.IsNullOrWhiteSpace(accept) ? "*/*" : accept);
                AddHeaderSafe(req, "User-Agent", string.IsNullOrWhiteSpace(userAgentOverride) ? "Mozilla/5.0" : userAgentOverride);
                AddHeaderSafe(req, "Accept-Language", "en-US,en;q=0.9");
                AddHeaderSafe(req, "Accept-Encoding", string.IsNullOrWhiteSpace(acceptEncodingOverride) ? "gzip, deflate" : acceptEncodingOverride);
                AddHeaderSafe(req, "Sec-Fetch-Dest", string.IsNullOrWhiteSpace(secFetchDest) ? "empty" : secFetchDest);
                var fetchMode = "cors";
                var destLower = (secFetchDest ?? string.Empty).ToLowerInvariant();
                if (destLower == "document" || destLower == "iframe") fetchMode = "navigate";
                else if (destLower == "style" || destLower == "script" || destLower == "image" || destLower == "font") fetchMode = "no-cors";
                AddHeaderSafe(req, "Sec-Fetch-Mode", fetchMode);
                if (referer != null) AddHeaderSafe(req, "Referer", referer.AbsoluteUri);
                AddHeaderSafe(req, "Sec-Fetch-Site", DetermineSecFetchSite(referer, url));
                var cts = new System.Threading.CancellationTokenSource();
                try { cts.CancelAfter(TimeSpan.FromSeconds(12)); } catch { }
                HttpResponseMessage resp = null;
                try { resp = await _http.SendRequestAsync(req).AsTask(cts.Token); } catch (Exception sendEx) { try { System.Diagnostics.Debug.WriteLine("[FetchTextOptError] send " + url + " ex=" + sendEx.Message); } catch { } }
                if (resp == null || !resp.IsSuccessStatusCode)
                { try { System.Diagnostics.Debug.WriteLine("[FetchTextOptFail] url=" + url + " status=" + (resp!=null?(int)resp.StatusCode:0)); } catch { } return null; }
                LastTextResponseUri = resp.RequestMessage != null ? resp.RequestMessage.RequestUri : url;
                string text = null; try { text = await resp.Content.ReadAsStringAsync(); } catch (Exception bodyEx) { try { System.Diagnostics.Debug.WriteLine("[FetchTextOptError] body " + url + " ex=" + bodyEx.Message); } catch { } }
                if (string.IsNullOrEmpty(text)) { try { System.Diagnostics.Debug.WriteLine("[FetchTextOptEmpty] url=" + url); } catch { } }
                return text;
            }
            catch { return null; }
        }

        // Image with redirect and memory cache; disk caching optional later
        public async Task<IRandomAccessStream> FetchImageAsync(Uri url, Uri referer = null)
        {
            if (url == null) return null;

            // Handle ms-appx scheme locally
            if (string.Equals(url.Scheme, "ms-appx", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var file = await StorageFile.GetFileFromApplicationUriAsync(url);
                    return await file.OpenReadAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[FetchImage] ms-appx failed: {url} {ex.Message}");
                    return null;
                }
            }

            // Handle data URIs (e.g., data:image/svg+xml;utf8,<svg>...</svg> or data:image/png;base64,...)
            if (string.Equals(url.Scheme, "data", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var dataUri = url.OriginalString;
                    // Format: data:[<media type>][;charset=<charset>][;base64],<data>
                    var commaIndex = dataUri.IndexOf(',');
                    if (commaIndex > 5) // "data:".Length == 5
                    {
                        var header = dataUri.Substring(5, commaIndex - 5); // Skip "data:"
                        var data = dataUri.Substring(commaIndex + 1);
                        
                        bool isBase64 = header.IndexOf("base64", StringComparison.OrdinalIgnoreCase) >= 0;
                        byte[] bytes;
                        
                        if (isBase64)
                        {
                            // Base64-encoded data
                            try
                            {
                                bytes = Convert.FromBase64String(data);
                            }
                            catch
                            {
                                System.Diagnostics.Debug.WriteLine($"[IMG FAIL] {url}: Invalid base64 encoding");
                                return null;
                            }
                        }
                        else
                        {
                            // URL-encoded text (e.g., SVG)
                            var decoded = Uri.UnescapeDataString(data);
                            bytes = Encoding.UTF8.GetBytes(decoded);
                        }
                        
                        var mem = new InMemoryRandomAccessStream();
                        await mem.WriteAsync(bytes.AsBuffer());
                        mem.Seek(0);
                        
                        System.Diagnostics.Debug.WriteLine($"[FetchImage] data URI loaded: {bytes.Length} bytes");
                        return mem;
                    }
                    else
                    {
                        System.Diagnostics.Debug.WriteLine($"[IMG FAIL] {url}: Malformed data URI");
                        return null;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[IMG FAIL] {url}: {ex.Message}");
                    return null;
                }
            }

            url = UpgradeIfHsts(url);
            var key = url.AbsoluteUri;

            LinkedListNode<Tuple<string, ImgEntry>> node;
            if (_imgMap.TryGetValue(key, out node) && node != null && node.Value != null && node.Value.Item2 != null && node.Value.Item2.Buffer != null)
            {
                var memCached = new InMemoryRandomAccessStream();
                await memCached.WriteAsync(node.Value.Item2.Buffer);
                memCached.Seek(0);
                return memCached;
            }

            var refererOriginal = referer;
            Uri previousRequest = null;

            try
            {
                var _startImg = DateTimeOffset.UtcNow;
                Uri current = url; HttpResponseMessage resp = null; int hops = 0; HttpRequestMessage req = null;
                while (hops < 5)
                {
                    req = new HttpRequestMessage(HttpMethod.Get, current);
                    // Prefer broadly supported formats to improve decode success on WP8.1
                    AddHeaderSafe(req, "Accept", "image/apng,image/png,image/jpeg,image/*,*/*;q=0.8");
                    AddHeaderSafe(req, "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/121.0.0.0 Safari/537.36");
                    AddHeaderSafe(req, "Accept-Language", "en-US,en;q=0.9");
                    AddHeaderSafe(req, "Accept-Encoding", "gzip, deflate");
                    AddHeaderSafe(req, "Sec-Fetch-Dest", "image");
                    AddHeaderSafe(req, "Sec-Fetch-Mode", "no-cors");
                    var effectiveReferer = refererOriginal ?? previousRequest;
                    if (effectiveReferer != null) AddHeaderSafe(req, "Referer", effectiveReferer.AbsoluteUri);
                    AddHeaderSafe(req, "Sec-Fetch-Site", DetermineSecFetchSite(effectiveReferer, current));
                    var cts = new System.Threading.CancellationTokenSource();
                    try { cts.CancelAfter(System.TimeSpan.FromSeconds(8)); } catch { }
                    resp = await _http.SendRequestAsync(req).AsTask(cts.Token);
                    var code = (int)resp.StatusCode;
                    if (code >= 300 && code < 400 && resp.Headers.Location != null)
                    {
                        var loc = resp.Headers.Location; if (!loc.IsAbsoluteUri) loc = new Uri(current, loc);
                        previousRequest = current;
                        current = UpgradeIfHsts(loc);
                        hops++;
                        continue;
                    }
                    break;
                }
                if (resp == null || !resp.IsSuccessStatusCode)
                {
                    try
                    {
                        var status = resp != null ? ((int)resp.StatusCode).ToString() : "0";
                        var msg = "[FetchImageFail] status=" + status + " url=" + url;
                        System.Diagnostics.Debug.WriteLine(msg);
                        LogSink?.Invoke(msg);
                    }
                    catch { }
                    // Try to load a local fallback image from Assets
                    try
                    {
                        var fallback = await Windows.Storage.StorageFile.GetFileFromApplicationUriAsync(new Uri("ms-appx:///Assets/Logo.scale-240.png"));
                        var stream = await fallback.OpenReadAsync();
                        return stream;
                    }
                    catch { }
                    return null;
                }
                NoteHsts(resp, url);

                var buf = await BrowserCore.Net.HttpCache.Instance.GetBufferWinRtAsync(_http, req) ?? await resp.Content.ReadAsBufferAsync();

                var entry = new ImgEntry { Buffer = buf, ContentType = resp.Content != null && resp.Content.Headers != null && resp.Content.Headers.ContentType != null ? resp.Content.Headers.ContentType.MediaType : null };
                var pair = Tuple.Create(key, entry);
                var n = new LinkedListNode<Tuple<string, ImgEntry>>(pair);
                _imgLru.AddFirst(n); _imgMap[key] = n;
                if (_imgLru.Count > _imgCap) { var last = _imgLru.Last; if (last != null) { _imgMap.Remove(last.Value.Item1); _imgLru.RemoveLast(); } }

                // Try Skia for modern formats and SVGs
                try
                {
                    var bytes = buf.ToArray();
                    var sk = await DecodeWithSkiaAsync(bytes, entry.ContentType, url);
                    if (sk != null) return sk;
                }
                catch { }

                var mem = new InMemoryRandomAccessStream();
                await mem.WriteAsync(buf); mem.Seek(0);
                try { var _elapsed2 = DateTimeOffset.UtcNow - _startImg; var _msg2 = "[FetchImage] " + url + " in " + (int)_elapsed2.TotalMilliseconds + "ms"; System.Diagnostics.Debug.WriteLine(_msg2); if (LogSink != null) LogSink(_msg2); } catch { }
                return mem;
            }
            catch (Exception ex) {
                try {
                    var msg = $"[FetchImageException] url={url} ex={ex.Message}";
                    System.Diagnostics.Debug.WriteLine(msg);
                    LogSink?.Invoke(msg);
                } catch { }
                // Try to load a local fallback image from Assets
                try
                {
                    var fallback = await Windows.Storage.StorageFile.GetFileFromApplicationUriAsync(new Uri("ms-appx:///Assets/Logo.scale-240.png"));
                    var stream = await fallback.OpenReadAsync();
                    return stream;
                }
                catch { }
                // If all else fails, return a 1x1 transparent PNG
                var transparentPng = new byte[] {
                    137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82,0,0,0,1,0,0,0,1,8,6,0,0,0,31,21,196,137,0,0,0,13,73,68,65,84,120,156,99,0,1,0,0,5,0,1,13,10,26,10,0,0,0,0,73,69,78,68,174,66,96,130
                };
                var mem = new InMemoryRandomAccessStream();
                await mem.WriteAsync(WindowsRuntimeBufferExtensions.AsBuffer(transparentPng, 0, transparentPng.Length));
                mem.Seek(0);
                return mem;
            }
        }

        private static bool LooksSvg(Uri u)
        {
            try { var p = u != null ? (u.AbsolutePath ?? "") : ""; return p.EndsWith(".svg", StringComparison.OrdinalIgnoreCase); } catch { return false; }
        }

        private static bool IsLikelyModernFormat(string contentType, Uri url)
        {
            var ct = (contentType ?? "").ToLowerInvariant();
            if (ct.Contains("svg") || ct.Contains("webp") || ct.Contains("avif")) return true;
            if (LooksSvg(url)) return true;
            var p = url != null ? (url.AbsolutePath ?? "") : "";
            return p.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".avif", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<IRandomAccessStream> DecodeWithSkiaAsync(byte[] data, string contentType, Uri url)
        {
            try
            {
                if (data == null || data.Length == 0) return null;
                bool trySvg = (contentType ?? "").IndexOf("svg", StringComparison.OrdinalIgnoreCase) >= 0 || LooksSvg(url);

                if (trySvg)
                {
                    // SVG rasterization via Svg.Skia is attempted reflectively in compatible envs.
                    // If not present, fall through and let native formats handle.
                    try
                    {
                        // Use non-assembly-qualified names to avoid loading attempts on devices without these libs
                        var tSvg = Type.GetType("Svg.Skia.SKSvg") ?? Type.GetType("Svg.Skia.SKSvg, Svg.Skia");
                        var tImage = Type.GetType("SkiaSharp.SKImage") ?? Type.GetType("SkiaSharp.SKImage, SkiaSharp");
                        var tData = Type.GetType("SkiaSharp.SKData") ?? Type.GetType("SkiaSharp.SKData, SkiaSharp");
                        if (tSvg != null && tImage != null && tData != null)
                        {
                            // Basic path: load into SKSvg (via SKData), then render via SKImage.Encode (if available via Svg.Skia image API)
                            var mCreateCopy = GetMethodBestEffort(tData, "CreateCopy", new[] { typeof(byte[]) });
                            var d = mCreateCopy != null ? mCreateCopy.Invoke(null, new object[] { data }) : null;
                            var svg = Activator.CreateInstance(tSvg);
                            var mLoad = GetMethodBestEffort(tSvg, "Load", new[] { tData });
                            if (svg != null && d != null && mLoad != null)
                            {
                                mLoad.Invoke(svg, new object[] { d });
                                // Some Svg.Skia builds expose a Picture that must be drawn; keeping this simple for now.
                                // Fallback: try to get an 'Image' property and encode directly if available.
                                var pImg = GetPropertyBestEffort(tSvg, "Image");
                                if (pImg != null)
                                {
                                    var imgObj = pImg.GetValue(svg);
                                    if (imgObj != null)
                                    {
                                        var tEncFmt = Type.GetType("SkiaSharp.SKEncodedImageFormat") ?? Type.GetType("SkiaSharp.SKEncodedImageFormat, SkiaSharp");
                                        var mEncode = GetMethodBestEffort(imgObj.GetType(), "Encode", new[] { tEncFmt, typeof(int) });
                                        if (tEncFmt != null && mEncode != null)
                                        {
                                            var fmtPng = Enum.Parse(tEncFmt, "Png");
                                            var skDataOut = mEncode.Invoke(imgObj, new object[] { fmtPng, 90 });
                                            if (skDataOut != null)
                                            {
                                                var mToArray = GetMethodBestEffort(skDataOut.GetType(), "ToArray", new Type[0]);
                                                var bytes = mToArray != null ? (byte[])mToArray.Invoke(skDataOut, null) : null;
                                                if (bytes != null) return await ToRandomAccessStreamAsync(bytes);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }

                if (IsLikelyModernFormat(contentType, url))
                {
                    // Reflective decode: SKData.CreateCopy(byte[]) -> SKImage.FromEncodedData(SKData) -> Encode(Png,90) -> ToArray()
                    var tData = Type.GetType("SkiaSharp.SKData") ?? Type.GetType("SkiaSharp.SKData, SkiaSharp");
                    var tImage = Type.GetType("SkiaSharp.SKImage") ?? Type.GetType("SkiaSharp.SKImage, SkiaSharp");
                    var tEncFmt = Type.GetType("SkiaSharp.SKEncodedImageFormat") ?? Type.GetType("SkiaSharp.SKEncodedImageFormat, SkiaSharp");
                    if (tData != null && tImage != null && tEncFmt != null)
                    {
                        try
                        {
                            var mCreateCopy = GetMethodBestEffort(tData, "CreateCopy", new[] { typeof(byte[]) });
                            var d = mCreateCopy != null ? mCreateCopy.Invoke(null, new object[] { data }) : null;
                            var mFrom = GetMethodBestEffort(tImage, "FromEncodedData", new[] { tData });
                            var img = (mFrom != null && d != null) ? mFrom.Invoke(null, new object[] { d }) : null;
                            if (img != null)
                            {
                                var fmtPng = Enum.Parse(tEncFmt, "Png");
                                var mEncode = GetMethodBestEffort(img.GetType(), "Encode", new[] { tEncFmt, typeof(int) });
                                if (mEncode != null)
                                {
                                    var skDataOut = mEncode.Invoke(img, new object[] { fmtPng, 90 });
                                    if (skDataOut != null)
                                    {
                                        var mToArray = GetMethodBestEffort(skDataOut.GetType(), "ToArray", new Type[0]);
                                        var bytes = mToArray != null ? (byte[])mToArray.Invoke(skDataOut, null) : null;
                                        if (bytes != null) return await ToRandomAccessStreamAsync(bytes);
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return null;
        }

        private static async Task<IRandomAccessStream> ToRandomAccessStreamAsync(byte[] bytes)
        {
            var mem = new InMemoryRandomAccessStream();
            await mem.WriteAsync(bytes.AsBuffer());
            mem.Seek(0);
            return mem;
        }

        private static PropertyInfo GetPropertyBestEffort(Type t, string name)
        {
            if (t == null || string.IsNullOrEmpty(name)) return null;
            try
            {
                var ti = t.GetTypeInfo();
                var p = ti.GetDeclaredProperty(name);
                if (p != null) return p;
                try { return t.GetRuntimeProperty(name); } catch { }
            }
            catch { }
            return null;
        }

        private static MethodInfo GetMethodBestEffort(Type t, string name, Type[] args)
        {
            if (t == null || string.IsNullOrEmpty(name)) return null;
            try
            {
                var ti = t.GetTypeInfo();
                var m = ti.GetDeclaredMethod(name);
                if (m != null) return m;
                try { return t.GetRuntimeMethod(name, args); } catch { }
            }
            catch { }
            return null;
        }

        // Generic binary fetcher for fonts and other non-text assets
        public async Task<byte[]> FetchBytesAsync(Uri url, Uri referer = null, string accept = null, string secFetchDest = null)
        {
            if (url == null) return null;
            url = UpgradeIfHsts(url);
            try
            {
                Uri current = url; HttpResponseMessage resp = null; int hops = 0; HttpRequestMessage req = null;
                while (hops < 10)
                {
                    req = new HttpRequestMessage(HttpMethod.Get, current);
                    AddHeaderSafe(req, "Accept", string.IsNullOrWhiteSpace(accept) ? "*/*" : accept);
                    if (!string.IsNullOrWhiteSpace(secFetchDest)) AddHeaderSafe(req, "Sec-Fetch-Dest", secFetchDest);
                    AddHeaderSafe(req, "Sec-Fetch-Mode", "no-cors");
                    if (referer != null) AddHeaderSafe(req, "Referer", referer.AbsoluteUri);
                    var cts = new System.Threading.CancellationTokenSource();
                    try
                    {
                        int sec = 8;
                        var d = (secFetchDest ?? "").ToLowerInvariant();
                        if (d == "font") sec = 12; // fonts can be larger
                        cts.CancelAfter(System.TimeSpan.FromSeconds(sec));
                    }
                    catch { }
                    resp = await _http.SendRequestAsync(req).AsTask(cts.Token);
                    var code = (int)resp.StatusCode;
                    if (code >= 300 && code < 400 && resp.Headers.Location != null)
                    {
                        var loc = resp.Headers.Location; if (!loc.IsAbsoluteUri) loc = new Uri(current, loc);
                        var prev = current;
                        current = UpgradeIfHsts(loc);
                        referer = prev;
                        hops++;
                        continue;
                    }
                    break;
                }
                if (resp == null || !resp.IsSuccessStatusCode) return null;
                NoteHsts(resp, url);

                var buf = await BrowserCore.Net.HttpCache.Instance.GetBufferWinRtAsync(_http, req) ?? await resp.Content.ReadAsBufferAsync();
                return buf?.ToArray();
            }
            catch { return null; }
        }
    }
}
