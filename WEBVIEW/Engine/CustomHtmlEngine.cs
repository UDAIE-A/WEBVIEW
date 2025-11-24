using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Windows.Storage.Streams;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using BrowserCore.Api;

namespace BrowserCore.Engine
{
    /// <summary>
    /// Lightweight orchestrator that composes HtmlLiteParser + CssLoader + DomBasicRenderer.
    /// Clean, dependency-free wrapper suitable for WP8.1 without WebView.
    /// </summary>
    public sealed class CustomHtmlEngine : IDisposable
    {
        public event EventHandler<bool> LoadingChanged;

        public bool EnableJavaScript { get; set; } = true;

        public Func<Uri, Task<string>> ScriptFetcher { get; set; }

        public event Action<FrameworkElement> RepaintReady;

        private LiteElement _activeDom;
        private Uri _activeBaseUri;
        private Func<Uri, Task<string>> _activeFetchCss;
        private Func<Uri, Task<IRandomAccessStream>> _activeImageLoader;
        private Action<Uri> _activeOnNavigate;
        private double? _activeViewportWidth;
        private Action<Brush> _activeFixedBackground;
        private JavaScriptEngine _activeJs;
        private readonly CookieContainer _jsCookieJar = new CookieContainer();
        private readonly System.Threading.SemaphoreSlim _repaintGate = new System.Threading.SemaphoreSlim(1, 1);
        private int _repaintScheduled;

        private static readonly System.Collections.Generic.HashSet<string> _loadingTokens =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "loading",
                "loaded",
                "pleasewait",
                "justamoment",
                "holdtight",
                "hangtight",
                "stillworking"
            };

        public void Dispose()
        {
            try
            {
                _repaintGate.Dispose();
                // Unsubscribe events if necessary or clean up JS engine
                _activeJs = null; 
                _activeDom = null;
            }
            catch { }
        }

        private async Task RaiseLoadingChangedAsync(bool isLoading)
        {
            var handler = LoadingChanged;
            if (handler == null) return;
            try
            {
                var disp = UiThreadHelper.TryGetDispatcher();
                if (disp != null && !UiThreadHelper.HasThreadAccess(disp))
                {
                    await UiThreadHelper.RunAsyncAwaitable(disp, CoreDispatcherPriority.Normal, () =>
                    {
                        try { handler(this, isLoading); }
                        catch { }
                    });
                }
                else
                {
                    handler(this, isLoading);
                }
            }
            catch { }
        }

        // Resolve a possibly relative URL against a base
        private static Uri ResolveUri(Uri baseUri, string href)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(href)) return null;
                href = href.Trim();
                if (href.StartsWith("//"))
                {
                    var scheme = baseUri != null ? baseUri.Scheme : "https";
                    return new Uri(scheme + ":" + href);
                }
                Uri abs;
                if (Uri.TryCreate(href, UriKind.Absolute, out abs)) return abs;
                if (baseUri != null && Uri.TryCreate(baseUri, href, out abs)) return abs;
            }
            catch { }
            return null;
        }

        // ---------------------------------------------------------
        // Helper: Image Logic (Consolidated for Performance/DRY)
        // ---------------------------------------------------------

        private static string RewriteWebPToJpg(string u)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(u)) return u;
                
                // Quick check before regex to save CPU on WP8.1
                if (u.IndexOf("webp", StringComparison.OrdinalIgnoreCase) < 0 && 
                    u.IndexOf("avif", StringComparison.OrdinalIgnoreCase) < 0) 
                    return u;

                if (u.IndexOf("format=webp", StringComparison.OrdinalIgnoreCase) >= 0)
                    u = System.Text.RegularExpressions.Regex.Replace(u, @"format=webp", "format=jpg", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                
                u = System.Text.RegularExpressions.Regex.Replace(u, @"(\?|&)(f|fmt)=webp", "$1$2=jpg", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                
                if (System.Text.RegularExpressions.Regex.IsMatch(u, @"\.(webp|avif)(\?.*)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    u = System.Text.RegularExpressions.Regex.Replace(u, @"\.(webp|avif)(\?.*)?$", ".jpg$2", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            catch { }
            return u;
        }

        private static string PickBestImageFromSrcSet(string srcset, double viewportWidth)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(srcset)) return null;
                
                // Optimization: Avoid LINQ overhead on hot paths if possible, but here LINQ is readable.
                // Split by comma
                var candidates = srcset.Split(',')
                    .Select(s => s.Trim())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s =>
                    {
                        var parts = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        var url = parts[0];
                        int width = 0;
                        if (parts.Length > 1)
                        {
                             var d = parts[1].Trim().ToLowerInvariant();
                             if (d.EndsWith("w")) int.TryParse(d.TrimEnd('w'), out width);
                        }
                        return new { url, width };
                    })
                    .OrderBy(s => s.width) // Sort smallest to largest
                    .ToList();

                // Logic: Find first image >= viewport width. If none, use the largest available.
                var bestCandidate = candidates.FirstOrDefault(c => c.width >= viewportWidth) ?? candidates.LastOrDefault();
                
                return RewriteWebPToJpg(bestCandidate?.url);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[WARN] Srcset parsing failed: {ex.Message}");
                return null;
            }
        }

        // ---------------------------------------------------------
        // End Helper
        // ---------------------------------------------------------

        // Kick off background image fetches early (img/srcset/background-image)
        private static void PrewarmImages(LiteElement root, Uri baseUri, Func<Uri, Task<IRandomAccessStream>> imageLoader, double? viewportWidth)
        {
            if (root == null || imageLoader == null) return;
            try
            {
                var tasks = new List<Task>();
                var gate = new System.Threading.SemaphoreSlim(6);
                int budget = 32; // avoid over-queuing
                double dw = viewportWidth ?? 0; 
                try { if (dw <= 0) dw = Windows.UI.Xaml.Window.Current.Bounds.Width; } catch { }
                if (dw <= 0) dw = 480;

                // Helper to execute load
                Action<string> queueLoad = (rawUrl) => 
                {
                    if (budget <= 0) return;
                    var clean = RewriteWebPToJpg(rawUrl);
                    var abs = ResolveUri(baseUri, clean);
                    if (abs != null)
                    {
                        budget--;
                        tasks.Add(Task.Run(async () => 
                        { 
                            try 
                            { 
                                await gate.WaitAsync(); 
                                try { await imageLoader(abs); } 
                                finally { gate.Release(); } 
                            } 
                            catch { } 
                        }));
                    }
                };

                // Preload/Prefetch links
                foreach (var link in root.Descendants().Where(n => n.Tag == "link" && n.Attr != null))
                {
                    string rel;
                    if (link.Attr.TryGetValue("rel", out rel) && (rel == "preload" || rel == "prefetch"))
                    {
                        string href;
                        if (link.Attr.TryGetValue("href", out href))
                        {
                            string asAttr;
                            if (link.Attr.TryGetValue("as", out asAttr) && asAttr == "image")
                            {
                                queueLoad(href);
                            }
                        }
                    }
                }

                // Images and Backgrounds
                foreach (var n in root.SelfAndDescendants())
                {
                    if (budget <= 0) break;
                    try
                    {
                        if (n.IsText) continue;
                        if (n.Tag == "img" && n.Attr != null)
                        {
                            string src = null; n.Attr.TryGetValue("src", out src);
                            if (string.IsNullOrWhiteSpace(src))
                            {
                                string v; 
                                if (n.Attr.TryGetValue("data-src", out v)) src = v; 
                                else if (n.Attr.TryGetValue("data-original", out v)) src = v; 
                                else if (n.Attr.TryGetValue("data-lazy", out v)) src = v;
                            }

                            string srcset = null; n.Attr.TryGetValue("srcset", out srcset);
                            string chosen = null;
                            if (!string.IsNullOrWhiteSpace(srcset)) 
                            {
                                chosen = PickBestImageFromSrcSet(srcset, dw);
                            }
                            
                            if (string.IsNullOrWhiteSpace(chosen)) chosen = src;
                            queueLoad(chosen);
                        }
                        else if (n.Attr != null)
                        {
                            string style; 
                            if (n.Attr.TryGetValue("style", out style) && !string.IsNullOrWhiteSpace(style))
                            {
                                // background-image/background shorthand regex
                                var m = System.Text.RegularExpressions.Regex.Match(style, "url\\(['\"']?(?<u>[^)\"']+)['\"']?\\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                if (m.Success)
                                {
                                    queueLoad(m.Groups["u"].Value);
                                }
                            }
                        }
                    }
                    catch { }
                }
                // Fire-and-forget; we do not await prewarm tasks to avoid blocking render
            }
            catch { }
        }

        private static string GatherPlainText(LiteElement n)
        {
            if (n == null) return string.Empty;
            var sb = new System.Text.StringBuilder();
            Action<LiteElement> walk = null;
            walk = (el) =>
            {
                if (el == null) return;
                if (el.IsText) { var t = el.Text ?? string.Empty; sb.Append(t); return; }
                if (el.Children != null)
                {
                    for (int i = 0; i < el.Children.Count; i++) walk(el.Children[i]);
                }
            };
            walk(n);
            var s = sb.ToString();
            // collapse whitespace lightly
            bool inWs = false; var outSb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (char.IsWhiteSpace(c)) { if (!inWs) { outSb.Append(' '); inWs = true; } }
                else { outSb.Append(c); inWs = false; }
            }
            return outSb.ToString().Trim();
        }

        private void CaptureActiveContext(
            LiteElement dom,
            Uri baseUri,
            Func<Uri, Task<string>> fetchExternalCssAsync,
            Func<Uri, Task<IRandomAccessStream>> imageLoader,
            Action<Uri> onNavigate,
            double? viewportWidth,
            Action<Brush> onFixedBackground,
            JavaScriptEngine js)
        {
            _activeDom = dom;
            _activeBaseUri = baseUri;
            _activeFetchCss = fetchExternalCssAsync;
            _activeImageLoader = imageLoader;
            _activeOnNavigate = onNavigate;
            _activeViewportWidth = viewportWidth;
            _activeFixedBackground = onFixedBackground;
            _activeJs = js;
            if (_activeJs != null)
            {
                try { _activeJs.FetchOverride = ScriptFetcher; }
                catch { }
            }
        }

        private void ConfigureMedia(double? viewportWidth)
        {
            try
            {
                CssParser.MediaViewportWidth = viewportWidth;
                try { CssParser.MediaViewportHeight = (double?)Windows.UI.Xaml.Window.Current.Bounds.Height; } catch { }
                try { CssParser.MediaDppx = 1.0; } catch { }
                try { CssParser.MediaPrefersColorScheme = ((Application.Current != null && Application.Current.RequestedTheme == ApplicationTheme.Dark) ? "dark" : "light"); }
                catch { CssParser.MediaPrefersColorScheme = "light"; }
            }
            catch { }
        }

        private async Task<FrameworkElement> BuildVisualTreeAsync(
            LiteElement dom,
            Uri baseUri,
            Func<Uri, Task<string>> fetchExternalCssAsync,
            Func<Uri, Task<IRandomAccessStream>> imageLoader,
            Action<Uri> onNavigate,
            JavaScriptEngine js,
            double? viewportWidth,
            Action<Brush> onFixedBackground,
            bool includeDiagnosticsBanner)
        {
            if (dom == null) return null;

            ConfigureMedia(viewportWidth);

            var cssFetcher = fetchExternalCssAsync ?? (async _ => string.Empty);
            var computed = await CssLoader.ComputeAsync(dom, baseUri, cssFetcher, viewportWidth, null);

            try
            {
                if (onFixedBackground != null && computed != null)
                {
                    Windows.UI.Xaml.Media.Brush fixedBg = null;
                    bool bgFixed = false;
                    Func<string, string[]> splitLayers = (raw) =>
                    {
                        if (string.IsNullOrWhiteSpace(raw)) return new string[0];
                        var list = new System.Collections.Generic.List<string>();
                        var sb = new System.Text.StringBuilder(); int depth = 0; bool inQ = false; char qc = '\0';
                        foreach (var ch in raw)
                        {
                            if ((ch == '\'' || ch == '"')) { if (!inQ) { inQ = true; qc = ch; } else if (qc == ch) inQ = false; }
                            else if (!inQ && ch == '(') depth++; else if (!inQ && ch == ')') depth = Math.Max(0, depth - 1);
                            if (!inQ && depth == 0 && ch == ',') { list.Add(sb.ToString()); sb.Clear(); }
                            else sb.Append(ch);
                        }
                        if (sb.Length > 0) list.Add(sb.ToString());
                        return list.ToArray();
                    };
                    Func<LiteElement, bool> check = (el) =>
                    {
                        if (el == null) return false;
                        CssComputed c; if (!computed.TryGetValue(el, out c) || c == null) return false;
                        if (c.Background != null)
                        {
                            string att; if (c.Map != null && c.Map.TryGetValue("background-attachment", out att))
                            {
                                var atts = splitLayers(att);
                                foreach (var a in atts)
                                {
                                    if ((a ?? string.Empty).IndexOf("fixed", StringComparison.OrdinalIgnoreCase) >= 0)
                                    { fixedBg = c.Background; return true; }
                                }
                            }
                            string bg; if (c.Map != null && c.Map.TryGetValue("background", out bg))
                            {
                                if (!string.IsNullOrWhiteSpace(bg))
                                {
                                    var layers = splitLayers(bg);
                                    foreach (var raw in layers)
                                    {
                                        var layer = (raw ?? string.Empty).Trim();
                                        if (layer.IndexOf("fixed", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            fixedBg = c.Background; return true;
                                        }
                                    }
                                }
                            }
                        }
                        return false;
                    };
                    var htmlNode = dom.Descendants().FirstOrDefault(n => n.Tag == "html");
                    var bodyNode = dom.Descendants().FirstOrDefault(n => n.Tag == "body");
                    bgFixed = check(bodyNode) || check(htmlNode);
                    onFixedBackground(bgFixed ? fixedBg : null);
                }
            }
            catch { }

            if (imageLoader == null)
                imageLoader = _ => Task.FromResult<IRandomAccessStream>(null);

            var renderer = new DomBasicRenderer
            {
                ComputedStyles = computed,
                ImageLoader = imageLoader,
                Js = js
            };

            FrameworkElement element = null;
            try
            {
                var disp = UiThreadHelper.TryGetDispatcher();
                if (disp != null)
                {
                    var tcs = new TaskCompletionSource<FrameworkElement>();
                    await UiThreadHelper.RunAsyncAwaitable(disp, CoreDispatcherPriority.Normal, () =>
                    {
                        try
                        {
                            var _ = renderer.BuildAsync(dom, baseUri, onNavigate, js).ContinueWith(t =>
                            {
                                if (t.IsFaulted)
                                {
                                    var ex = t.Exception;
                                    tcs.TrySetException(ex.InnerExceptions.Count == 1 ? ex.InnerException : ex);
                                }
                                else if (t.IsCanceled)
                                {
                                    tcs.TrySetCanceled();
                                }
                                else
                                {
                                    tcs.TrySetResult(t.Result);
                                }
                            });
                        }
                        catch (Exception ex)
                        {
                            tcs.TrySetException(ex);
                        }
                    });
                    element = await tcs.Task.ConfigureAwait(false);
                }
                else
                {
                    element = await renderer.BuildAsync(dom, baseUri, onNavigate, js).ConfigureAwait(false);
                }
            }
            catch (Exception threadEx)
            {
                var sp = new StackPanel { Margin = new Thickness(12, 12, 12, 12) };
                sp.Children.Add(new TextBlock { Text = "Render thread error", FontSize = 18, FontWeight = Windows.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Windows.UI.Colors.Black) });
                string detail = threadEx.Message;
                try { detail += "\n" + (threadEx.StackTrace ?? "(no stack)" ); } catch { }
                sp.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Windows.UI.Colors.Black), Margin = new Thickness(0,6,0,0) });
                try { System.Diagnostics.Debug.WriteLine("[THREAD-EX] " + detail); } catch { }
                element = new Border { Background = new SolidColorBrush(Windows.UI.Colors.White), Child = sp };
            }

            try
            {
                if (computed != null && element != null)
                {
                    var bodyNode = dom.Descendants().FirstOrDefault(n => n.Tag == "body");
                    var htmlNode = dom.Descendants().FirstOrDefault(n => n.Tag == "html");
                    CssComputed cb = null;
                    if (bodyNode != null && computed.TryGetValue(bodyNode, out cb) && cb != null && cb.Background != null)
                    {
                        element = new Border { Background = cb.Background, Child = element };
                        TryApplyContrastForeground(element, cb.Background);
                    }
                    else if (htmlNode != null && computed.TryGetValue(htmlNode, out cb) && cb != null && cb.Background != null)
                    {
                        element = new Border { Background = cb.Background, Child = element };
                        TryApplyContrastForeground(element, cb.Background);
                    }
                    else
                    {
                        var bg = new SolidColorBrush(Windows.UI.Colors.White);
                        element = new Border { Background = bg, Child = element };
                        TryApplyContrastForeground(element, bg);
                    }
                }
            }
            catch { }

            if (element == null || IsEffectivelyEmpty(element))
            {
                var fallback = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(12, 12, 12, 12) };
                var fg = new SolidColorBrush(Windows.UI.Colors.White);
                string title = null;
                try { var tnode = dom.Descendants().FirstOrDefault(n => n.Tag == "title"); if (tnode != null) title = tnode.Text; } catch { }
                if (string.IsNullOrWhiteSpace(title)) title = baseUri != null ? baseUri.Host : "This page";
                fallback.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6), Foreground = fg });
                fallback.Children.Add(new TextBlock { Text = baseUri != null ? baseUri.AbsoluteUri : string.Empty, TextWrapping = TextWrapping.Wrap, Foreground = fg });
                element = new Border { Background = new SolidColorBrush(Windows.UI.Colors.Black), Child = fallback };
            }

            if (includeDiagnosticsBanner)
            {
                try
                {
                    var wrap = new StackPanel { Orientation = Orientation.Vertical };
                    var banner = new Border
                    {
                        Background = new SolidColorBrush(Windows.UI.Colors.Black),
                        Child = new TextBlock { Text = "[Rendered]", Foreground = new SolidColorBrush(Windows.UI.Colors.White), Margin = new Thickness(0, 0, 0, 6) }
                    };
                    wrap.Children.Add(banner);
                    if (element != null) wrap.Children.Add(element);
                    element = wrap;
                }
                catch { }
            }

            return element;
        }

        private async Task<FrameworkElement> RefreshAsyncInternal(bool includeDiagnosticsBanner)
        {
            if (_activeDom == null)
                return null;

            var fetchCss = _activeFetchCss ?? (async _ => string.Empty);
            return await BuildVisualTreeAsync(
                _activeDom,
                _activeBaseUri,
                fetchCss,
                _activeImageLoader,
                _activeOnNavigate,
                _activeJs,
                _activeViewportWidth,
                _activeFixedBackground,
                includeDiagnosticsBanner).ConfigureAwait(false);
        }

        private async Task DispatchRepaintAsync(FrameworkElement element)
        {
            if (element == null) return;
            var handler = RepaintReady;
            if (handler == null) return;

            try
            {
                var disp = UiThreadHelper.TryGetDispatcher();
                if (disp != null && !UiThreadHelper.HasThreadAccess(disp))
                {
                    await UiThreadHelper.RunAsyncAwaitable(disp, CoreDispatcherPriority.Normal, () =>
                    {
                        try { handler(element); }
                        catch { }
                    }).ConfigureAwait(false);
                }
                else
                {
                    handler(element);
                }
            }
            catch { }
        }

        private void ScheduleRepaintFromJs()
        {
            if (!EnableJavaScript) return;
            if (_activeDom == null) return;

            if (System.Threading.Interlocked.Exchange(ref _repaintScheduled, 1) == 1)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await _repaintGate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        var element = await RefreshAsyncInternal(includeDiagnosticsBanner: false).ConfigureAwait(false);
                        await DispatchRepaintAsync(element).ConfigureAwait(false);
                    }
                    finally
                    {
                        _repaintGate.Release();
                    }
                }
                catch { }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _repaintScheduled, 0);
                }
            });
        }

        public async Task<FrameworkElement> RefreshAsync(bool includeDiagnosticsBanner = false)
        {
            await _repaintGate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await RefreshAsyncInternal(includeDiagnosticsBanner).ConfigureAwait(false);
            }
            finally
            {
                _repaintGate.Release();
            }
        }

        /// <summary>
        /// Render HTML into a XAML element using the managed engine pipeline.
        /// </summary>
        public async Task<FrameworkElement> RenderAsync(
            string html,
            Uri baseUri,
            Func<Uri, Task<string>> fetchExternalCssAsync,
            Func<Uri, Task<IRandomAccessStream>> imageLoader,
            Action<Uri> onNavigate,
            double? viewportWidth = null,
            Action<Windows.UI.Xaml.Media.Brush> onFixedBackground = null,
            bool? forceJavascript = null,
            bool disableAutoFallback = false)
        {
            await RaiseLoadingChangedAsync(true);

            // 1) Parse DOM
            var parser = new HtmlLiteParser(html ?? string.Empty);
            var dom = parser.Parse();

            // Declarative Shadow DOM: Find templates and attach them as shadow roots
            try
            {
                var templates = dom.Descendants().Where(n => n.Tag == "template" && n.Attr != null && n.Attr.ContainsKey("shadowrootmode")).ToList();
                foreach (var template in templates)
                {
                    var parent = template.Parent;
                    if (parent != null)
                    {
                        // The template content becomes the shadow root
                        parent.ShadowRoot = template.Children; 
                        // Detach the template itself from the main DOM
                        parent.Children.Remove(template);
                    }
                }
            }
            catch { }


            // Hint CSS that JS is enabled: swap 'no-js' -> 'js' on <html> element if present
            try
            {
                var htmlNode0 = dom.Descendants().FirstOrDefault(n => n.Tag == "html");
                if (htmlNode0 != null)
                {
                    string cls = null; if (htmlNode0.Attr != null && htmlNode0.Attr.TryGetValue("class", out cls))
                    {
                        var parts = (cls ?? string.Empty).Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                        bool changed = false;
                        if (parts.RemoveAll(s => string.Equals(s, "no-js", StringComparison.OrdinalIgnoreCase)) > 0) changed = true;
                        if (!parts.Any(s => string.Equals(s, "js", StringComparison.OrdinalIgnoreCase))) { parts.Add("js"); changed = true; }
                        if (changed)
                        {
                            htmlNode0.SetAttribute("class", string.Join(" ", parts));
                        }
                    }
                    else
                    {
                        htmlNode0.SetAttribute("class", "js");
                    }
                }
            }
            catch { }

            // 1.25) Prewarm images in the background so first paint can swap in sooner
            try { PrewarmImages(dom, baseUri, imageLoader, viewportWidth); } catch { }

            bool allowJs = EnableJavaScript;
            if (forceJavascript.HasValue)
            {
                allowJs = forceJavascript.Value;
            }
            try { System.Diagnostics.Debug.WriteLine("[JS ENABLE] initial EnableJavaScript=" + EnableJavaScript + " baseUri=" + (baseUri!=null? baseUri.AbsoluteUri: "(null)")); } catch { }

            var jsOverride = BrowserCoreHelpers.GetJsQueryOverride(baseUri);
            if (jsOverride.HasValue)
            {
                allowJs = jsOverride.Value;
                try { System.Diagnostics.Debug.WriteLine("[JS ENABLE] query override detected -> " + allowJs); } catch { }
            }

            try { System.Diagnostics.Debug.WriteLine("[JS ENABLE] final allowJs=" + allowJs); } catch { }

            if (allowJs)
            {
                try
                {
                    var noscripts = dom.Descendants()
                        .Where(n => string.Equals(n.Tag, "noscript", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    int removed = 0;
                    foreach (var node in noscripts)
                    {
                        node.Remove(); removed++;
                    }
                    try { System.Diagnostics.Debug.WriteLine("[JS ENABLE] removed noscript count=" + removed); } catch { }
                }
                catch { }
            }

            var cssFetcher = fetchExternalCssAsync ?? (async _ => string.Empty);

            var js = new JavaScriptEngine(new JsHostAdapter(
                navigate: onNavigate,
                post: (_, __) => { },
                status: _ => { },
                requestRender: ScheduleRepaintFromJs,
                invokeOnUiThread: action =>
                {
                    try
                    {
                        var disp = UiThreadHelper.TryGetDispatcher();
                        // Fix: Never block threads with .Wait() in WP8.1
                        if (disp != null && !UiThreadHelper.HasThreadAccess(disp))
                        {
                            var _ = disp.RunAsync(CoreDispatcherPriority.Normal, () => { try { action(); } catch { } });
                        }
                        else action();
                    }
                    catch { action(); }
                }))
            {
                Sandbox = allowJs ? SandboxPolicy.AllowAll : SandboxPolicy.NoScripts,
                AllowExternalScripts = allowJs,
                SubresourceAllowed = (u, kind) => allowJs,
                ExecuteInlineScriptsOnInnerHTML = allowJs
            };

            js.CookieBridge = scope => _jsCookieJar;
#if USE_NILJS
            js.UseMiniPrattEngine = false;
#else
            js.UseMiniPrattEngine = true;
#endif

            CaptureActiveContext(dom, baseUri, cssFetcher, imageLoader, onNavigate, viewportWidth, onFixedBackground, js);

            if (allowJs)
            {
                try { await js.RunScriptsAsync(dom, baseUri).ConfigureAwait(false); } catch { }
            }

            var element = await BuildVisualTreeAsync(dom, baseUri, cssFetcher, imageLoader, onNavigate, js, viewportWidth, onFixedBackground, includeDiagnosticsBanner: true).ConfigureAwait(false);

            if (allowJs && !disableAutoFallback)
            {
                bool isEmpty;
                try { isEmpty = element == null || IsEffectivelyEmpty(element); }
                catch { isEmpty = element == null; }

                if (isEmpty)
                {
                    try { System.Diagnostics.Debug.WriteLine("[RENDER] JS path empty, retrying without scripts"); } catch { }
                    await RaiseLoadingChangedAsync(false);
                    return await RenderAsync(html, baseUri, fetchExternalCssAsync, imageLoader, onNavigate, viewportWidth, onFixedBackground, forceJavascript: false, disableAutoFallback: true).ConfigureAwait(false);
                }
            }

            await RaiseLoadingChangedAsync(false);
            try { System.Diagnostics.Debug.WriteLine("[RENDER] Final element null=" + (element == null) + " empty=" + (element != null && IsEffectivelyEmpty(element))); } catch { }
            return element;
        }

        /// <summary>
        /// Convenience wrapper to kick off a render without awaiting the resulting element.
        /// Useful for non-visual navigations when only DOM/state is needed.
        /// </summary>
        public void LoadHtml(
            string html,
            Uri baseUri,
            Func<Uri, Task<string>> fetchExternalCssAsync,
            Func<Uri, Task<IRandomAccessStream>> imageLoader,
            Action<Uri> onNavigate,
            double? viewportWidth = null,
            Action<Windows.UI.Xaml.Media.Brush> onFixedBackground = null)
        {
            try { var _ = RenderAsync(html, baseUri, fetchExternalCssAsync, imageLoader, onNavigate, viewportWidth, onFixedBackground); }
            catch { }
        }

        /// <summary>Expose the current active Lite DOM (last parsed).</summary>
        public LiteElement GetActiveDom()
        {
            return _activeDom;
        }

        // ---------------- Cookie helpers for host APIs ----------------
        public IReadOnlyDictionary<string,string> GetCookieSnapshot(Uri scope)
        {
            var dict = new Dictionary<string,string>(StringComparer.Ordinal);
            try
            {
                var u = scope ?? _activeBaseUri; if (u == null) return dict;
                var coll = _jsCookieJar.GetCookies(u);
                if (coll != null)
                {
                    foreach (System.Net.Cookie c in coll)
                    {
                        if (!dict.ContainsKey(c.Name)) dict[c.Name] = c.Value ?? string.Empty;
                    }
                }
            }
            catch { }
            return dict;
        }

        public void SetCookie(Uri scope, string name, string value, string path = "/")
        {
            try
            {
                var u = scope ?? _activeBaseUri; if (u == null) return;
                var cookie = new System.Net.Cookie(name ?? string.Empty, value ?? string.Empty, path ?? "/", u.Host);
                _jsCookieJar.Add(u, cookie);
            }
            catch { }
        }

        public void DeleteCookie(Uri scope, string name)
        {
            try
            {
                var u = scope ?? _activeBaseUri; if (u == null) return;
                // Overwrite with expired cookie
                var expired = new System.Net.Cookie(name ?? string.Empty, string.Empty, "/", u.Host) { Expires = DateTime.UtcNow.AddDays(-1) };
                _jsCookieJar.Add(u, expired);
            }
            catch { }
        }

        private static bool IsEffectivelyEmpty(FrameworkElement fe)
        {
            try
            {
                if (fe == null) return true;
                // Deep inspect: if only canvases with no children or no text/images, treat as empty
                return !HasMeaningfulContent(fe);
            }
            catch { return false; }
        }

        private static string NormalizeLoadingKey(string value)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(value)) return string.Empty;
                var trimmed = value.Trim();
                if (trimmed.Length == 0) return string.Empty;
                var filtered = new string(trimmed.Where(char.IsLetterOrDigit).ToArray());
                return filtered.ToLowerInvariant();
            }
            catch { return string.Empty; }
        }

        private static bool HasMeaningfulContent(DependencyObject node)
        {
            try
            {
                if (node == null) return false;
                if (node is ProgressRing || node is ProgressBar) return false;
                var progressIndicatorType = node.GetType().Name;
                if (progressIndicatorType.IndexOf("Progress", StringComparison.OrdinalIgnoreCase) >= 0 && !(node is Button))
                    return false;
                // Text presence
                var tb = node as TextBlock;
                if (tb != null)
                {
                    var candidate = tb.Text ?? string.Empty;
                    if (tb.Inlines != null && tb.Inlines.Count > 0)
                    {
                        var sb = new System.Text.StringBuilder();
                        foreach (var inline in tb.Inlines.OfType<Run>())
                        {
                            if (!string.IsNullOrWhiteSpace(inline.Text)) sb.Append(inline.Text);
                        }
                        if (sb.Length > 0) candidate = sb.ToString();
                    }
                    if (string.IsNullOrWhiteSpace(candidate)) return false;
                    return !_loadingTokens.Contains(NormalizeLoadingKey(candidate));
                }
                var rtb = node as RichTextBlock;
                if (rtb != null)
                {
                    if (rtb.Blocks == null || rtb.Blocks.Count == 0) return false;
                    foreach (var block in rtb.Blocks.OfType<Paragraph>())
                    {
                        foreach (var inline in block.Inlines.OfType<Run>())
                        {
                            if (string.IsNullOrWhiteSpace(inline.Text)) continue;
                            if (!_loadingTokens.Contains(NormalizeLoadingKey(inline.Text))) return true;
                        }
                    }
                    return false;
                }
                // Images or controls indicate content
                if (node is Image || node is Button || node is HyperlinkButton || node is RichEditBox) return true;
                // Border: check child
                var border = node as Border; if (border != null) return HasMeaningfulContent(border.Child);
                // ScrollViewer: check content
                var sv = node as ScrollViewer; if (sv != null) return HasMeaningfulContent(sv.Content as DependencyObject);
                // Panel: check children, but ignore pure overlay canvases with no children
                var panel = node as Panel;
                if (panel != null)
                {
                    bool any = false;
                    for (int i = 0; i < panel.Children.Count; i++)
                    {
                        var ch = panel.Children[i];
                        // ignore empty canvas overlays
                        var c = ch as Canvas; if (c != null && c.Children != null && c.Children.Count == 0) continue;
                        if (HasMeaningfulContent(ch)) { any = true; break; }
                    }
                    return any;
                }
                // Grid etc: fall back to visual tree walk
                int count = Windows.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(node);
                if (count == 0)
                {
                    // No children; not meaningful by default
                    return false;
                }
                for (int i = 0; i < count; i++)
                {
                    if (HasMeaningfulContent(Windows.UI.Xaml.Media.VisualTreeHelper.GetChild(node, i))) return true;
                }
                return false;
            }
            catch { return true; }
        }

        private static void TryApplyContrastForeground(FrameworkElement container, Brush background)
        {
            try
            {
                var scb = background as SolidColorBrush;
                if (scb == null) return;

                var c = scb.Color;
                double lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

                // dark bg -> use white text; light bg -> use black text
                var desired = (lum < 0.5)
                    ? new SolidColorBrush(Windows.UI.Colors.White)
                    : new SolidColorBrush(Windows.UI.Colors.Black);

                ApplyReadableForeground(container, desired, scb);
            }
            catch { }
        }

        private static bool NeedsOverride(Brush fgBrush, SolidColorBrush bg)
        {
            var fg = fgBrush as SolidColorBrush;
            if (fg == null) return true; // no solid fg set → override

            // relative luminance (approx)
            double lumFg = (0.2126 * fg.Color.R + 0.7152 * fg.Color.G + 0.0722 * fg.Color.B) / 255.0;
            double lumBg = (0.2126 * bg.Color.R + 0.7152 * bg.Color.G + 0.0722 * bg.Color.B) / 255.0;
            double L1 = (lumFg > lumBg ? lumFg : lumBg) + 0.05;
            double L2 = (lumFg > lumBg ? lumBg : lumFg) + 0.05;
            double contrast = L1 / L2;

            // 2.0 is a gentle threshold; raise to 3.0/4.5 if you want stricter contrast.
            return contrast < 2.0;
        }

        private static void ApplyReadableForeground(DependencyObject node, SolidColorBrush desired, SolidColorBrush bg)
        {
            try
            {
                if (node == null || desired == null || bg == null) return;

                var tb = node as TextBlock;
                if (tb != null)
                {
                    if (tb.Foreground == null || NeedsOverride(tb.Foreground, bg))
                        tb.Foreground = desired;
                    return;
                }

                var rtb = node as RichTextBlock;
                if (rtb != null)
                {
                    if (rtb.Foreground == null || NeedsOverride(rtb.Foreground, bg))
                        rtb.Foreground = desired;
                    return;
                }

                var border = node as Border;
                if (border != null)
                {
                    if (border.Child != null)
                        ApplyReadableForeground(border.Child, desired, bg);
                    return;
                }

                var panel = node as Panel;
                if (panel != null)
                {
                    if (panel.Children != null)
                        foreach (var ch in panel.Children)
                            ApplyReadableForeground(ch as DependencyObject, desired, bg);
                    return;
                }

                var contentCtrl = node as ContentControl;
                if (contentCtrl != null)
                {
                    var d = contentCtrl.Content as DependencyObject;
                    if (d != null) ApplyReadableForeground(d, desired, bg);
                    return;
                }

                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                    ApplyReadableForeground(VisualTreeHelper.GetChild(node, i), desired, bg);
            }
            catch { /* swallow — never break rendering */ }
        }

        private static void ApplyDefaultForeground(DependencyObject node, SolidColorBrush desired)
        {
            try
            {
                if (node == null || desired == null) return;
                var tb = node as TextBlock; if (tb != null) { if (tb.Foreground == null) tb.Foreground = desired; }
                var rtb = node as RichTextBlock; if (rtb != null) { if (rtb.Foreground == null) rtb.Foreground = desired; }
                var border = node as Border; if (border != null) { if (border.Child != null) ApplyDefaultForeground(border.Child, desired); return; }
                var panel = node as Panel; if (panel != null && panel.Children != null)
                {
                    for (int i = 0; i < panel.Children.Count; i++) ApplyDefaultForeground(panel.Children[i], desired);
                    return;
                }
                var contentCtrl = node as ContentControl;
                if (contentCtrl != null)
                {
                    var d = contentCtrl.Content as DependencyObject;
                    if (d != null) ApplyDefaultForeground(d, desired);
                    return;
                }
                // Fallback: walk visual children when possible
                int count = Windows.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++) ApplyDefaultForeground(Windows.UI.Xaml.Media.VisualTreeHelper.GetChild(node, i), desired);
            }
            catch { }
        }
    }
}