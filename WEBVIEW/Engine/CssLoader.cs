using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Globalization;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace BrowserCore.Engine
{
    /// <summary>
    /// Loads CSS from inline <style> and external <link rel="stylesheet">, parses rules,
    /// and produces a computed-style map for LiteElement nodes.
    ///
    /// Design goals:
    /// - Backward-compatible with DomBasicRenderer + RendererStyles (fills both typed props and Map).
    /// - Works with cookie-aware fetchers via delegate.
    /// - Handles basic selectors: tag, .class, #id, descendant/child, commas.
    /// - Handles !important, specificity, and source order.
    /// - Handles @import (bounded, cycle-safe).
    /// - Avoids throwing; logs instead.
    /// </summary>
    public static class CssLoader
    {
        // ===========================
        // Public API
        // ===========================

        /// <summary>
        /// Main entry point: fetches external styles, parses all CSS, and computes styles for the document.
        /// </summary>
        /// <param name="root">Document root (html or the parsed tree root).</param>
        /// <param name="baseUri">Base URI for resolving <link>, @import, url(...).</param>
        /// <param name="fetchExternalCssAsync">
        /// Delegate to fetch external CSS text for a given absolute URL (cookie-aware if needed).
        /// If null, external styles are skipped gracefully.
        /// </param>
        /// <param name="viewportWidth">Optional viewport width for simple media checks.</param>
        /// <param name="log">Optional logger for warnings/notes.</param>
        public static async Task<Dictionary<LiteElement, CssComputed>> ComputeAsync(
            LiteElement root,
            Uri baseUri,
            Func<Uri, Task<string>> fetchExternalCssAsync,
            double? viewportWidth = null,
            Action<string> log = null)
        {
            if (root == null)
                return new Dictionary<LiteElement, CssComputed>();

            var cssBlobs = new List<CssSource>(); // collected CSS texts with source ordering
            int sourceIndex = 0;

            // 0) UA stylesheet (very small normalize) — lowest precedence
            try
            {
                var uaCss = @"
                    /* Basic UA defaults for readability on phone */
                    html,body{background:#fff;color:#222;margin:0;padding:0;}
                    body{font:16px/1.5 'Segoe UI',Roboto,Arial,sans-serif;}
                    a{color:#1a0dab;text-decoration:underline;}\n                    /* Footer/nav polish: compact inline links with spacing */\n                    nav a, footer a, .footer a{ display:inline-block; margin:0 8px 6px 0; }\n                    nav ul, footer ul{ list-style:none; padding:0; margin:0.5em 0; }\n                    nav li, footer li{ display:inline-block; margin:0 10px 6px 0; }
                    a:focus,a:hover{ text-decoration:underline; }
                    img{border:0;max-width:100%;height:auto;}
                    input,button,select,textarea{font:inherit;}
                    /* Block semantics */
                    article,aside,nav,section,header,footer,main,figure{display:block;}
                    h1{font-size:2em;margin:0.67em 0;font-weight:600;}
                    h2{font-size:1.5em;margin:0.83em 0;font-weight:600;}
                    h3{font-size:1.17em;margin:1em 0;font-weight:600;}
                    h4{font-size:1em;margin:1.33em 0;font-weight:600;}
                    h5{font-size:0.83em;margin:1.67em 0;font-weight:600;}
                    h6{font-size:0.67em;margin:2.33em 0;font-weight:600;}
                    p{margin:1em 0;}
                    ul,ol{margin:1em 0;padding-left:2em;}
                    li{margin:0.25em 0;}
                    small{font-size:0.875em;}
                    strong,b{font-weight:600;}
                    em,i{font-style:italic;}
                    figure{margin:1em 0;}
                    figcaption{font-size:0.875em;color:#555;}
                    table{border-collapse:collapse;}
                    th{font-weight:600;text-align:left;}
                    td,th{padding:0.4em 0.6em;}
                ";
                cssBlobs.Add(new CssSource { CssText = uaCss, Origin = CssOrigin.UserAgent, SourceOrder = sourceIndex++, BaseUri = baseUri });
            }
            catch { }

            // 1) Inline <style> tags first (DOM order)
            foreach (var n in root.Descendants().Where(n => !n.IsText && n.Tag == "style"))
            {
                var text = SafeGatherText(n);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    cssBlobs.Add(new CssSource
                    {
                        CssText = text,
                        Origin = CssOrigin.Inline,
                        SourceOrder = sourceIndex++,
                        BaseUri = baseUri
                    });
                }
            }

            // 2) External <link rel="stylesheet"> (DOM order)
            // Fetch in parallel with a small concurrency limit to avoid blocking UI
            var linkNodes = root.Descendants().Where(n => !n.IsText && n.Tag == "link").ToList();
            var extTasks = new List<Task>();
            var gate = new System.Threading.SemaphoreSlim(4); // bounded parallelism
            foreach (var link in linkNodes)
            {
                if (link.Attr == null) continue;
                string rel; if (!link.Attr.TryGetValue("rel", out rel)) continue; if (!ContainsToken(rel, "stylesheet")) continue;
                string href; if (!link.Attr.TryGetValue("href", out href) || string.IsNullOrWhiteSpace(href)) continue;
                // Respect media attribute (screen/all)
                string media;
                if (link.Attr.TryGetValue("media", out media) && !string.IsNullOrWhiteSpace(media))
                {
                    var m = media.ToLowerInvariant();
                    if (!(m.Contains("all") || m.Contains("screen"))) continue;
                }
                var abs = ResolveUri(baseUri, href);
                if (abs == null || fetchExternalCssAsync == null) continue;

                await gate.WaitAsync();
                var order = sourceIndex++;
                var t = Task.Run(async () =>
                {
                    try
                    {
                        var css = await fetchExternalCssAsync(abs).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(css))
                        {
                            lock (cssBlobs)
                            {
                                cssBlobs.Add(new CssSource
                                {
                                    CssText = css,
                                    Origin = CssOrigin.External,
                                    SourceOrder = order,
                                    BaseUri = abs
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log(log, "[CssLoader] Failed to fetch CSS: " + abs + " :: " + ex.Message);
                    }
                    finally { try { gate.Release(); } catch { } }
                });
                extTasks.Add(t);
            }
            if (extTasks.Count > 0) { try { await Task.WhenAll(extTasks).ConfigureAwait(false); } catch { } }

            // 3) Expand @import (depth-bounded)
            var expanded = await ExpandImportsAsync(cssBlobs, fetchExternalCssAsync, viewportWidth, log);

            // 4) Parse rules from all sources (parallel, bounded)
            var allRules = new List<CssRule>();
            var parseGate = new System.Threading.SemaphoreSlim(4);
            var parseTasks = new List<Task>();
            foreach (var blob in expanded)
            {
                await parseGate.WaitAsync();
                parseTasks.Add(Task.Run(() =>
                {
                    try
                    {
                        var parsed = ParseRules(blob.CssText, blob.SourceOrder, blob.BaseUri, viewportWidth, log);
                        lock (allRules) allRules.AddRange(parsed);
                    }
                    catch (Exception ex)
                    {
                        Log(log, "[CssLoader] Parse error: " + ex.Message);
                    }
                    finally { try { parseGate.Release(); } catch { } }
                }));
            }
            if (parseTasks.Count > 0) { try { await Task.WhenAll(parseTasks).ConfigureAwait(false); } catch { } }

            // 5) Compute per-element cascaded styles
            var computed = CascadeIntoComputedStyles(root, allRules, log);

            return computed;
        }

        /// <summary>
        /// Overload without viewport/log parameters.
        /// </summary>
        public static Task<Dictionary<LiteElement, CssComputed>> ComputeAsync(
            LiteElement root,
            Uri baseUri,
            Func<Uri, Task<string>> fetchExternalCssAsync)
        {
            return ComputeAsync(root, baseUri, fetchExternalCssAsync, null, null);
        }

        // ===========================
        // Model & helpers
        // ===========================

        private enum CssOrigin { Inline, External, Imported,
            UserAgent
        }

        private sealed class CssSource
        {
            public string CssText;
            public CssOrigin Origin;
            public int SourceOrder;
            public Uri BaseUri;
        }

        private sealed class CssRule
        {
            public List<SelectorChain> Selectors = new List<SelectorChain>(); // comma-separated selectors
            public Dictionary<string, CssDecl> Declarations = new Dictionary<string, CssDecl>(StringComparer.OrdinalIgnoreCase);
            public int SourceOrder;    // to break ties
            public Uri BaseUri;        // for url() resolving
        }

        private sealed class CssDecl
        {
            public string Name;       // canonicalized (lowercase)
            public string Value;      // raw value
            public bool Important;    // !important
            public int Specificity;   // computed from selector where used
        }

        /// <summary>Single selector fragment with combinators, e.g. "div.foo #bar > span"</summary>
        private sealed class SelectorChain
        {
            public List<SelectorSegment> Segments = new List<SelectorSegment>(); // left-to-right parsed
            public int Specificity; // computed from segments
        }

        private enum Combinator { Descendant, Child }

        private sealed class SelectorSegment
        {
            public string Tag;                    // e.g. "div"
            public string Id;                     // e.g. "main"
            public List<string> Classes;          // e.g. ["foo","bar"]
            public Combinator? Next;              // relation to the NEXT segment (left-to-right)
        }

        // ===========================
        // Stage 1: Import expansion
        // ===========================

        private static async Task<List<CssSource>> ExpandImportsAsync(
            List<CssSource> sources,
            Func<Uri, Task<string>> fetchExternal,
            double? viewportWidth,
            Action<string> log)
        {
            var output = new List<CssSource>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var guard = new RecursionGuard();

            foreach (var s in sources)
            {
                await ExpandOneAsync(s, fetchExternal, seen, output, viewportWidth, log, guard);
                int guardCount = guard.Count;
            }
            return output;
        }
        // Tracks @import expansion guard state and de-duping.
        private sealed class ImportContext
        {
            public int GuardCount; // increment each time we expand an @import
            public readonly HashSet<string> Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        // Keeps track of @import recursion without needing ref/out on async methods
        private sealed class RecursionGuard
        {
            public int Count;
        }

        private static async Task ExpandOneAsync(
            CssSource source,
            Func<Uri, Task<string>> fetchExternal,
            HashSet<string> seenUrls,
            List<CssSource> output,
            double? viewportWidth,
            Action<string> log,
            RecursionGuard guard)
        {
            if (source == null || string.IsNullOrWhiteSpace(source.CssText))
                return;

            // Hard cap to avoid runaway recursion
            if ((guard?.Count ?? 0) > 2048)
            {
                Log(log, "[CssLoader] Import expansion limit reached.");
                return;
            }

            string text = source.CssText;
            text = StripComments(text);

            var imports = new List<string>();
            var sb = new StringBuilder();

            int idx = 0;
            while (idx < text.Length)
            {
                if (StartsWithAt(text, idx, "@import"))
                {
                    int semi = text.IndexOf(';', idx);
                    if (semi < 0) { break; }
                    var importLine = text.Substring(idx, semi - idx + 1);
                    idx = semi + 1;

                    var url = ExtractImportUrl(importLine);
                    if (!string.IsNullOrWhiteSpace(url))
                        imports.Add(url);
                }
                else
                {
                    sb.Append(text[idx]);
                    idx++;
                }
            }

            // Resolve + fetch imports (parallel, bounded)
            var gate = new System.Threading.SemaphoreSlim(4);
            var tasks = new List<System.Threading.Tasks.Task>();
            foreach (var imp in imports)
            {
                var abs = ResolveUri(source.BaseUri, imp);
                if (abs == null) continue;
                var key = abs.AbsoluteUri;
                if (seenUrls.Contains(key)) continue; // cycle
                seenUrls.Add(key);
                if (fetchExternal == null) continue;

                await gate.WaitAsync().ConfigureAwait(false);
                tasks.Add(System.Threading.Tasks.Task.Run(async () =>
                {
                    try
                    {
                        var css = await fetchExternal(abs).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(css))
                        {
                            if (guard != null) guard.Count++;
                            await ExpandOneAsync(
                                new CssSource
                                {
                                    CssText = css,
                                    Origin = CssOrigin.Imported,
                                    SourceOrder = source.SourceOrder,
                                    BaseUri = abs
                                },
                                fetchExternal,
                                seenUrls,
                                output,
                                viewportWidth,
                                log,
                                guard).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) { Log(log, "[CssLoader] @import fetch failed: " + abs + " :: " + ex.Message); }
                    finally { try { gate.Release(); } catch { } }
                }));
            }
            if (tasks.Count > 0) { try { await System.Threading.Tasks.Task.WhenAll(tasks).ConfigureAwait(false); } catch { } }

            // Keep the remainder (with @imports stripped)
            output.Add(new CssSource
            {
                CssText = sb.ToString(),
                Origin = source.Origin,
                SourceOrder = source.SourceOrder,
                BaseUri = source.BaseUri
            });
        }


        private static bool StartsWithAt(string s, int idx, string token)
        {
            if (idx + token.Length > s.Length) return false;
            return string.Compare(s, idx, token, 0, token.Length, StringComparison.OrdinalIgnoreCase) == 0;
        }

        private static string ExtractImportUrl(string importLine)
        {
            // Handles: @import "x.css";  @import url('x.css');
            var m = Regex.Match(importLine, @"@import\s+(url\((['""]?)(?<u>[^)'""]+)\2\)|(['""])(?<u2>[^'""]+)\4)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var u = !string.IsNullOrEmpty(m.Groups["u"].Value) ? m.Groups["u"].Value : m.Groups["u2"].Value;
                return u.Trim();
            }
            return null;
        }

        // ===========================
        // Stage 2: Parsing rules
        // ===========================

        private static List<CssRule> ParseRules(string css, int sourceOrder, Uri baseForUrls, double? viewportWidth, Action<string> log)
        {
            var rules = new List<CssRule>();
            if (string.IsNullOrWhiteSpace(css)) return rules;

            var text = StripComments(css);

            // (Very) basic @media handling: keep simple "screen" blocks; ignore others.
            // We flatten recognized @media blocks by inlining their contents.
            text = FlattenBasicMedia(text, viewportWidth, log);

            // Split by braces into selector/declarations pairs.
            // This is a naive parser but resistant to most content without nested braces in values.
            int i = 0;
            while (i < text.Length)
            {
                // find '{'
                int open = text.IndexOf('{', i);
                if (open < 0) break;
                var selectorText = text.Substring(i, open - i).Trim();
                int close = FindMatchingBrace(text, open);
                if (close < 0) break;

                var declText = text.Substring(open + 1, close - open - 1);
                i = close + 1;

                if (string.IsNullOrWhiteSpace(selectorText) || string.IsNullOrWhiteSpace(declText))
                    continue;

                var chains = ParseSelectors(selectorText);
                if (chains.Count == 0) continue;

                var decls = ParseDeclarations(declText);

                var rule = new CssRule { Selectors = chains, SourceOrder = sourceOrder, BaseUri = baseForUrls };
                foreach (var d in decls)
                {
                    // last declaration wins inside the same block
                    rule.Declarations[d.Name] = d;
                }
                rules.Add(rule);
            }

            return rules;
        }

        private static string FlattenBasicMedia(string text, double? viewportWidth, Action<string> log)
        {
            // Extremely conservative: we only pass through blocks like @media screen and (min-width: Xpx)/(max-width: Xpx)
            // and we do a trivial check against viewportWidth when provided.
            var sb = new StringBuilder();
            int i = 0;
            while (i < text.Length)
            {
                if (StartsWithAt(text, i, "@media"))
                {
                    int open = text.IndexOf('{', i);
                    if (open < 0) break;
                    int close = FindMatchingBrace(text, open);
                    if (close < 0) break;

                    var header = text.Substring(i, open - i).ToLowerInvariant();
                    var body = text.Substring(open + 1, close - open - 1);

                    bool keep = true;
                    if (viewportWidth.HasValue)
                    {
                        // check simple min/max-width conditions if present
                        var mw = ExtractPx(header, "min-width");
                        var xw = ExtractPx(header, "max-width");
                        if (mw.HasValue && viewportWidth.Value < mw.Value) keep = false;
                        if (xw.HasValue && viewportWidth.Value > xw.Value) keep = false;
                    }

                    if (keep) sb.Append(body);
                    i = close + 1;
                }
                else
                {
                    sb.Append(text[i]);
                    i++;
                }
            }
            return sb.ToString();
        }

        private static double? ExtractPx(string text, string prop)
        {
            var m = Regex.Match(text, prop + @"\s*:\s*(?<v>[0-9]+)px", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                double v;
                if (TryDouble(m.Groups["v"].Value, out v)) return v;
            }
            return null;
        }

        private static int FindMatchingBrace(string s, int openIdx)
        {
            int depth = 0;
            for (int i = openIdx; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        private static List<SelectorChain> ParseSelectors(string selectorText)
        {
            // Split on commas at top level (not inside anything else — here we assume plain selectors).
            var parts = selectorText.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new List<SelectorChain>();
            foreach (var p in parts)
            {
                var chain = ParseSelectorChain(p.Trim());
                if (chain != null) list.Add(chain);
            }
            return list;
        }

        private static SelectorChain ParseSelectorChain(string s)
        {
            // Supports sequences separated by space (descendant) or '>' (child)
            // Each segment supports: tag (optional), #id, .class(.class2...)
            var chain = new SelectorChain();
            var tokens = TokenizeSelector(s);
            if (tokens.Count == 0) return null;

            var seg = new SelectorSegment { Classes = new List<string>() };
            for (int i = 0; i < tokens.Count; i++)
            {
                var t = tokens[i];
                if (t == " ")
                {
                    seg.Next = Combinator.Descendant;
                    chain.Segments.Add(seg);
                    seg = new SelectorSegment { Classes = new List<string>() };
                }
                else if (t == ">")
                {
                    seg.Next = Combinator.Child;
                    chain.Segments.Add(seg);
                    seg = new SelectorSegment { Classes = new List<string>() };
                }
                else if (t.StartsWith("."))
                {
                    seg.Classes.Add(t.Substring(1));
                }
                else if (t.StartsWith("#"))
                {
                    seg.Id = t.Substring(1);
                }
                else
                {
                    seg.Tag = t;
                }
            }
            chain.Segments.Add(seg);

            // compute specificity: ids*100 + classes*10 + tags*1
            int ids = 0, cl = 0, tg = 0;
            foreach (var s2 in chain.Segments)
            {
                if (!string.IsNullOrEmpty(s2.Id)) ids++;
                if (!string.IsNullOrEmpty(s2.Tag)) tg++;
                if (s2.Classes != null) cl += s2.Classes.Count;
            }
            chain.Specificity = ids * 100 + cl * 10 + tg;

            return chain;
        }

        private static List<string> TokenizeSelector(string s)
        {
            // turns "div#main .x > span.y" into ["div","#main"," ",".x",">","span",".y"]
            var r = new List<string>();
            var sb = new StringBuilder();
            Action flush = () => { if (sb.Length > 0) { r.Add(sb.ToString()); sb.Clear(); } };

            for (int i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (char.IsWhiteSpace(c))
                {
                    flush();
                    // coalesce spaces
                    if (r.Count == 0 || r[r.Count - 1] != " ") r.Add(" ");
                }
                else if (c == '>')
                {
                    flush(); r.Add(">");
                }
                else if (c == '.' || c == '#')
                {
                    flush(); sb.Append(c);
                }
                else
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
            }
            flush();
            // trim leading/trailing spaces tokens
            if (r.Count > 0 && r[0] == " ") r.RemoveAt(0);
            if (r.Count > 0 && r[r.Count - 1] == " ") r.RemoveAt(r.Count - 1);
            return r;
        }

        private static List<CssDecl> ParseDeclarations(string declText)
        {
            var list = new List<CssDecl>();
            // naive split by ';', then split by ':'
            var parts = declText.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var p in parts)
            {
                var kv = p.Split(new[] { ':' }, 2);
                if (kv.Length != 2) continue;

                var name = kv[0].Trim().ToLowerInvariant();
                var valRaw = kv[1].Trim();

                bool important = false;
                var val = valRaw;
                var idx = valRaw.LastIndexOf("!important", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    important = true;
                    val = valRaw.Substring(0, idx).Trim();
                }

                list.Add(new CssDecl { Name = name, Value = val, Important = important });
            }
            return list;
        }

        // ===========================
        // Stage 3: Cascade
        // ===========================

        private static Dictionary<LiteElement, CssComputed> CascadeIntoComputedStyles(LiteElement root, List<CssRule> rules, Action<string> log)
        {
            var result = new Dictionary<LiteElement, CssComputed>();
            if (root == null) return result;

            // Pre-flatten the DOM into a list to avoid repeated Descendants() enumerations
            var nodes = new List<LiteElement>();
            var stack = new Stack<LiteElement>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                nodes.Add(n);
                // Push children in reverse so natural order remains pre-order in 'nodes'
                for (int i = n.Children.Count - 1; i >= 0; i--)
                    stack.Push(n.Children[i]);
            }

            // Prepare per-element candidate declarations+weights
            var perNode = new Dictionary<LiteElement, List<Tuple<CssDecl, SelectorChain, int>>>();
            foreach (var n in nodes)
            {
                if (n.IsText) continue;

                foreach (var rule in rules)
                {
                    foreach (var chain in rule.Selectors)
                    {
                        if (Matches(n, chain))
                        {
                            // weight tuple: important (1/0), specificity, sourceOrder
                            foreach (var decl in rule.Declarations.Values)
                            {
                                // NOTE: we assign specificity here; for a rule with multiple selectors we use the chain's specificity
                                var d = new CssDecl
                                {
                                    Name = decl.Name,
                                    Value = ResolveUrlIfNeeded(decl.Value, rule.BaseUri),
                                    Important = decl.Important,
                                    Specificity = chain.Specificity
                                };

                                List<Tuple<CssDecl, SelectorChain, int>> list;
                                if (!perNode.TryGetValue(n, out list))
                                {
                                    list = new List<Tuple<CssDecl, SelectorChain, int>>();
                                    perNode[n] = list;
                                }
                                list.Add(Tuple.Create(d, chain, rule.SourceOrder));
                            }
                        }
                    }
                }
            }

            // Inline style beats author rules; include as highest priority “rule”
            foreach (var n in nodes)
            {
                if (n.IsText) continue;
                string style;
                if (n.Attr != null && n.Attr.TryGetValue("style", out style) && !string.IsNullOrWhiteSpace(style))
                {
                    var decls = ParseDeclarations(style);
                    List<Tuple<CssDecl, SelectorChain, int>> list;
                    if (!perNode.TryGetValue(n, out list))
                    {
                        list = new List<Tuple<CssDecl, SelectorChain, int>>();
                        perNode[n] = list;
                    }
                    // inline specificity: max out (acts like 1000)
                    foreach (var d in decls)
                    {
                        d.Specificity = 1000;
                        list.Add(Tuple.Create(d, (SelectorChain)null, int.MaxValue));
                    }
                }
            }

            // Now resolve final property values with cascade ordering
            foreach (var n in nodes)
            {
                if (n == null || n.IsText) continue;

                List<Tuple<CssDecl, SelectorChain, int>> items;
                if (!perNode.TryGetValue(n, out items) || items == null || items.Count == 0)
                    continue;

                // group by property name
                var byProp = items.GroupBy(t => t.Item1.Name, StringComparer.OrdinalIgnoreCase);
                var chosen = new Dictionary<string, CssDecl>(StringComparer.OrdinalIgnoreCase);

                foreach (var grp in byProp)
                {
                    var ordered = grp.OrderByDescending(c => c.Item1.Important)
                                     .ThenByDescending(c => c.Item1.Specificity)
                                     .ThenBy(c => c.Item3) // lower sourceOrder came earlier in document
                                     .ToList();

                    chosen[grp.Key] = ordered[0].Item1;
                }

                CssComputed parentCss = null;
                if (n.Parent != null)
                    result.TryGetValue(n.Parent, out parentCss);

                var css = new CssComputed();
                if (parentCss != null && parentCss.CustomProperties != null)
                {
                    foreach (var kv in parentCss.CustomProperties)
                    {
                        css.CustomProperties[kv.Key] = kv.Value;
                        css.Map[kv.Key] = kv.Value;
                    }
                }

                var rawCustom = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var d in chosen.Values)
                {
                    if (IsCustomPropertyName(d.Name))
                        rawCustom[d.Name] = d.Value ?? string.Empty;
                }

                foreach (var key in rawCustom.Keys.ToList())
                {
                    var resolvedCustom = ResolveCustomPropertyReferences(rawCustom[key], css, rawCustom, new HashSet<string>(StringComparer.Ordinal) { key });
                    rawCustom[key] = resolvedCustom;
                    css.CustomProperties[key] = resolvedCustom;
                    css.Map[key] = resolvedCustom;
                }

                foreach (var d in chosen.Values)
                {
                    if (IsCustomPropertyName(d.Name)) continue;
                    var resolved = ResolveCustomPropertyReferences(d.Value ?? string.Empty, css, rawCustom, new HashSet<string>(StringComparer.Ordinal));
                    css.Map[d.Name] = resolved;
                }

                // Populate commonly-used typed props (DomBasicRenderer & RendererStyles paths)
                // display
                string disp;
                if (css.Map.TryGetValue("display", out disp)) css.Display = Safe(disp);

                // position / overflow keywords
                css.Position = Safe(DictGet(css.Map, "position"));
                css.Overflow = Safe(DictGet(css.Map, "overflow"));
                int z;
                if (int.TryParse(Safe(DictGet(css.Map, "z-index")), NumberStyles.Integer, CultureInfo.InvariantCulture, out z)) css.ZIndex = z;

                // positional offsets (px/rem/em only)
                double posVal;
                if (TryPx(DictGet(css.Map, "left"), out posVal)) css.Left = posVal;
                if (TryPx(DictGet(css.Map, "top"), out posVal)) css.Top = posVal;
                if (TryPx(DictGet(css.Map, "right"), out posVal)) css.Right = posVal;
                if (TryPx(DictGet(css.Map, "bottom"), out posVal)) css.Bottom = posVal;

                // dimensions
                double sizeVal;
                if (TryPx(DictGet(css.Map, "width"), out sizeVal)) css.Width = sizeVal;
                if (TryPx(DictGet(css.Map, "height"), out sizeVal)) css.Height = sizeVal;
                if (TryPx(DictGet(css.Map, "min-width"), out sizeVal)) css.MinWidth = sizeVal;
                if (TryPx(DictGet(css.Map, "min-height"), out sizeVal)) css.MinHeight = sizeVal;
                if (TryPx(DictGet(css.Map, "max-width"), out sizeVal)) css.MaxWidth = sizeVal;
                if (TryPx(DictGet(css.Map, "max-height"), out sizeVal)) css.MaxHeight = sizeVal;

                // gaps (gap shorthand + explicit row/column overrides)
                double gapRow, gapCol;
                if (TryGapShorthand(DictGet(css.Map, "gap"), out gapRow, out gapCol))
                {
                    css.Gap = gapRow;
                    css.RowGap = gapRow;
                    css.ColumnGap = gapCol;
                }
                double gapExplicit;
                if (TryPx(DictGet(css.Map, "row-gap"), out gapExplicit)) css.RowGap = gapExplicit;
                if (TryPx(DictGet(css.Map, "column-gap"), out gapExplicit)) css.ColumnGap = gapExplicit;
                if (!css.RowGap.HasValue && css.Gap.HasValue) css.RowGap = css.Gap;
                if (!css.ColumnGap.HasValue)
                {
                    if (css.Gap.HasValue) css.ColumnGap = css.Gap;
                    else if (css.RowGap.HasValue) css.ColumnGap = css.RowGap;
                }

                // color
                Brush fg = TryBrush(DictGet(css.Map, "color"));
                if (fg != null) css.Foreground = fg;

                // background-color / background
                Brush bg = TryBrush(ExtractBackgroundColor(css.Map));
                if (bg != null) css.Background = bg;

                // font-family (first concrete family)
                try
                {
                    var ffRaw = DictGet(css.Map, "font-family");
                    var resolved = SelectFontFamily(ffRaw);
                    if (!string.IsNullOrEmpty(resolved))
                        css.FontFamily = new FontFamily(resolved);
                }
                catch { }

                // font-size
                double px;
                if (TryPx(DictGet(css.Map, "font-size"), out px)) css.FontSize = px;

                // font-weight (keywords and numeric 100..900)
                var fwRaw = Safe(DictGet(css.Map, "font-weight"));
                if (!string.IsNullOrEmpty(fwRaw))
                {
                    var fw = fwRaw.Trim().ToLowerInvariant();
                    if (fw == "normal") css.FontWeight = MakeFontWeight(400);
                    else if (fw == "bold") css.FontWeight = MakeFontWeight(700);
                    else
                    {
                        int numeric;
                        if (int.TryParse(fw, NumberStyles.Integer, CultureInfo.InvariantCulture, out numeric))
                        {
                            css.FontWeight = MakeFontWeight(numeric);
                        }
                    }
                }

                // font-style
                var fsRaw = Safe(DictGet(css.Map, "font-style"));
                if (!string.IsNullOrEmpty(fsRaw))
                {
                    if (string.Equals(fsRaw, "italic", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(fsRaw, "oblique", StringComparison.OrdinalIgnoreCase))
                        css.FontStyle = Windows.UI.Text.FontStyle.Italic;
                    else if (string.Equals(fsRaw, "normal", StringComparison.OrdinalIgnoreCase))
                        css.FontStyle = Windows.UI.Text.FontStyle.Normal;
                }

                // text-align
                var ta = Safe(DictGet(css.Map, "text-align"));
                if (ta == "center") css.TextAlign = Windows.UI.Xaml.TextAlignment.Center;
                else if (ta == "right") css.TextAlign = Windows.UI.Xaml.TextAlignment.Right;
                else if (ta == "justify") css.TextAlign = Windows.UI.Xaml.TextAlignment.Justify;

                // margins/padding/border (kept in Map for RendererStyles, but also set typed if your CssComputed supports them)
                Thickness th;
                if (TryThickness(DictGet(css.Map, "margin"), out th)) css.Margin = th;
                if (TryThickness(DictGet(css.Map, "padding"), out th)) css.Padding = th;

                // border shorthand
                var borderColor = TryBrush(ExtractBorderColor(css.Map));
                if (borderColor != null) css.BorderBrush = borderColor;
                if (TryThickness(ExtractBorderThickness(css.Map), out th)) css.BorderThickness = th;
                CornerRadius cr;
                if (TryCornerRadius(DictGet(css.Map, "border-radius"), out cr)) css.BorderRadius = cr;

                result[n] = css;
            }

            return result;
        }

        private static FontWeight MakeFontWeight(int openTypeWeight)
        {
            if (openTypeWeight < 1) openTypeWeight = 1;
            if (openTypeWeight > 999) openTypeWeight = 999;
            return new FontWeight { Weight = (ushort)openTypeWeight };
        }

        // ===========================
        // Matching
        // ===========================

        private static bool Matches(LiteElement n, SelectorChain chain)
        {
            if (n == null || chain == null || chain.Segments.Count == 0) return false;

            // We match from the last segment back to the first, walking up the DOM for ancestor/parent checks.
            int segIndex = chain.Segments.Count - 1;
            LiteElement cur = n;

            while (segIndex >= 0 && cur != null)
            {
                if (!MatchesSingle(cur, chain.Segments[segIndex])) return false;

                var comb = chain.Segments[segIndex].Next;
                segIndex--;
                if (segIndex < 0) return true; // matched all

                if (comb == Combinator.Child)
                {
                    cur = cur.Parent; // requires you have Parent; if not, emulate via outer search
                }
                else
                {
                    // Descendant: walk up to find an ancestor that matches the next segment
                    var target = chain.Segments[segIndex];
                    cur = FindAncestorMatching(cur.Parent, target);
                    if (cur == null) return false;

                    // after finding ancestor for target, move to previous segment
                    segIndex--;
                }
            }

            return segIndex < 0;
        }

        private static LiteElement FindAncestorMatching(LiteElement start, SelectorSegment seg)
        {
            var cur = start;
            while (cur != null)
            {
                if (MatchesSingle(cur, seg)) return cur;
                cur = cur.Parent;
            }
            return null;
        }

        private static bool MatchesSingle(LiteElement n, SelectorSegment seg)
        {
            if (n == null || seg == null) return false;
            if (n.IsText) return false;

            if (!string.IsNullOrEmpty(seg.Tag))
            {
                if (!string.Equals(n.Tag, seg.Tag, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (!string.IsNullOrEmpty(seg.Id))
            {
                string id;
                if (n.Attr == null || !n.Attr.TryGetValue("id", out id) || !string.Equals(id ?? "", seg.Id, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (seg.Classes != null && seg.Classes.Count > 0)
            {
                string cls;
                if (n.Attr == null || !n.Attr.TryGetValue("class", out cls) || string.IsNullOrWhiteSpace(cls))
                    return false;

                var have = SplitTokens(cls);
                foreach (var c in seg.Classes)
                    if (!have.Contains(c, StringComparer.OrdinalIgnoreCase)) return false;
            }

            return true;
        }

        // ===========================
        // Utility helpers
        // ===========================

        private static bool IsCustomPropertyName(string name)
        {
            return !string.IsNullOrEmpty(name) && name.StartsWith("--", StringComparison.Ordinal);
        }

        private static string ResolveCustomPropertyReferences(string value, CssComputed current, Dictionary<string, string> rawCurrent, HashSet<string> seen)
        {
            if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
            if (value.IndexOf("var(", StringComparison.OrdinalIgnoreCase) < 0) return value;

            if (seen == null)
                seen = new HashSet<string>(StringComparer.Ordinal);

            var sb = new StringBuilder(value.Length);
            int idx = 0;
            while (idx < value.Length)
            {
                var pos = value.IndexOf("var(", idx, StringComparison.OrdinalIgnoreCase);
                if (pos < 0)
                {
                    sb.Append(value.Substring(idx));
                    break;
                }

                sb.Append(value.Substring(idx, pos - idx));
                int argsStart = pos + 4;
                int depth = 1;
                int i = argsStart;
                while (i < value.Length && depth > 0)
                {
                    char ch = value[i];
                    if (ch == '(') depth++;
                    else if (ch == ')') depth--;
                    if (depth == 0) break;
                    i++;
                }

                if (depth != 0)
                {
                    sb.Append(value.Substring(pos));
                    break;
                }

                var inner = value.Substring(argsStart, i - argsStart);
                var resolved = EvaluateVarExpression(inner, current, rawCurrent, seen);
                sb.Append(resolved);
                idx = i + 1;
            }

            return sb.ToString();
        }

        private static string EvaluateVarExpression(string rawArgs, CssComputed current, Dictionary<string, string> rawCurrent, HashSet<string> seen)
        {
            var trimmed = (rawArgs ?? string.Empty).Trim();
            if (trimmed.Length == 0) return string.Empty;

            int comma = FindTopLevelComma(trimmed);
            string name = comma >= 0 ? trimmed.Substring(0, comma).Trim() : trimmed;
            string fallback = comma >= 0 ? trimmed.Substring(comma + 1) : null;

            if (string.IsNullOrEmpty(name) || !name.StartsWith("--", StringComparison.Ordinal))
                return ResolveFallback(fallback, current, rawCurrent, seen);

            string resolved;
            string rawValue;
            if (rawCurrent != null && rawCurrent.TryGetValue(name, out rawValue))
            {
                if (seen == null) seen = new HashSet<string>(StringComparer.Ordinal);
                if (seen.Contains(name))
                    return ResolveFallback(fallback, current, rawCurrent, seen);

                seen.Add(name);
                resolved = ResolveCustomPropertyReferences(rawValue, current, rawCurrent, seen);
                seen.Remove(name);
                current.CustomProperties[name] = resolved;
                return resolved;
            }

            if (current != null && current.CustomProperties != null && current.CustomProperties.TryGetValue(name, out resolved))
                return resolved;

            return ResolveFallback(fallback, current, rawCurrent, seen);
        }

        private static string ResolveFallback(string fallback, CssComputed current, Dictionary<string, string> rawCurrent, HashSet<string> seen)
        {
            if (string.IsNullOrEmpty(fallback)) return string.Empty;
            return ResolveCustomPropertyReferences(fallback, current, rawCurrent, seen);
        }

        private static int FindTopLevelComma(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return -1;
            int depth = 0;
            bool inString = false;
            char stringChar = '\0';

            for (int i = 0; i < raw.Length; i++)
            {
                var ch = raw[i];
                if (inString)
                {
                    if (ch == stringChar) inString = false;
                    continue;
                }

                if (ch == '\"' || ch == '\'')
                {
                    inString = true; stringChar = ch; continue;
                }
                if (ch == '(') { depth++; continue; }
                if (ch == ')') { depth = Math.Max(0, depth - 1); continue; }
                if (ch == ',' && depth == 0) return i;
            }
            return -1;
        }

        private static List<string> SplitCssValues(string raw)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return result;

            var sb = new StringBuilder();
            int depth = 0;
            bool inString = false;
            char stringChar = '\0';

            foreach (var ch in raw)
            {
                if (inString)
                {
                    sb.Append(ch);
                    if (ch == stringChar) inString = false;
                    continue;
                }

                if (ch == '\"' || ch == '\'')
                {
                    inString = true; stringChar = ch; sb.Append(ch); continue;
                }

                if (ch == '(') { depth++; sb.Append(ch); continue; }
                if (ch == ')') { depth = Math.Max(0, depth - 1); sb.Append(ch); continue; }

                if (char.IsWhiteSpace(ch) && depth == 0)
                {
                    if (sb.Length > 0) { result.Add(sb.ToString()); sb.Clear(); }
                }
                else
                {
                    sb.Append(ch);
                }
            }

            if (sb.Length > 0) result.Add(sb.ToString());
            return result;
        }

        private static bool TryGapShorthand(string raw, out double row, out double column)
        {
            row = column = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            var parts = SplitCssValues(raw);
            if (parts.Count == 0) return false;

            double first;
            if (!TryPx(parts[0], out first)) return false;
            row = first;
            column = first;

            if (parts.Count > 1)
            {
                double second;
                if (TryPx(parts[1], out second)) column = second;
            }

            return true;
        }

        private static string StripComments(string css)
        {
            return Regex.Replace(css ?? "", @"/\*[\s\S]*?\*/", ""); // remove /* ... */
        }

        private static IEnumerable<string> SplitTokens(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) yield break;
            var parts = s.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
                yield return parts[i].Trim();
        }

        private static bool ContainsToken(string list, string token)
        {
            foreach (var t in SplitTokens(list))
                if (string.Equals(t, token, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string Safe(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

        private static bool TryCornerRadius(string raw, out CornerRadius radius)
        {
            radius = new CornerRadius(0);
            if (string.IsNullOrWhiteSpace(raw)) return false;

            var main = raw.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? raw;
            var parts = main.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

            double tl, tr, br, bl;
            switch (parts.Length)
            {
                case 1:
                    if (TryCornerComponent(parts[0], out tl))
                    {
                        radius = new CornerRadius(tl);
                        return true;
                    }
                    return false;
                case 2:
                    if (TryCornerComponent(parts[0], out tl) && TryCornerComponent(parts[1], out tr))
                    {
                        radius = new CornerRadius(tl, tr, tl, tr);
                        return true;
                    }
                    return false;
                case 3:
                    if (TryCornerComponent(parts[0], out tl) && TryCornerComponent(parts[1], out tr) && TryCornerComponent(parts[2], out br))
                    {
                        radius = new CornerRadius(tl, tr, br, tr);
                        return true;
                    }
                    return false;
                default:
                    if (TryCornerComponent(parts[0], out tl) &&
                        TryCornerComponent(parts[1], out tr) &&
                        TryCornerComponent(parts[2], out br) &&
                        TryCornerComponent(parts[3], out bl))
                    {
                        radius = new CornerRadius(tl, tr, br, bl);
                        return true;
                    }
                    return false;
            }
        }

        private static bool TryCornerComponent(string raw, out double value)
        {
            value = 0;
            if (TryPx(raw, out value)) return true;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            raw = raw.Trim();
            if (raw.EndsWith("%", StringComparison.Ordinal))
            {
                double pct;
                if (TryDouble(raw.TrimEnd('%'), out pct))
                {
                    value = Math.Max(0, pct);
                    return true;
                }
            }
            return false;
        }

        private static string SelectFontFamily(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var parts = raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                var candidate = part.Trim().Trim('\"', '\'');
                if (candidate.Length == 0) continue;
                if (IsGenericFamily(candidate)) continue;
                return candidate;
            }

            if (parts.Length == 0) return null;
            var fallback = parts[0].Trim().Trim('"', '\'');
            if (string.IsNullOrEmpty(fallback)) return null;
            return MapGenericFamily(fallback) ?? fallback;
        }

        private static bool IsGenericFamily(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            switch (name.Trim().ToLowerInvariant())
            {
                case "sans-serif":
                case "serif":
                case "monospace":
                case "cursive":
                case "fantasy":
                case "system-ui":
                case "ui-sans-serif":
                case "ui-serif":
                case "ui-monospace":
                case "ui-rounded":
                    return true;
                default:
                    return false;
            }
        }

        private static string MapGenericFamily(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            switch (name.Trim().ToLowerInvariant())
            {
                case "sans-serif":
                case "system-ui":
                case "ui-sans-serif":
                    return "Segoe UI";
                case "serif":
                case "ui-serif":
                    return "Times New Roman";
                case "monospace":
                case "ui-monospace":
                    return "Consolas";
                case "cursive":
                    return "Comic Sans MS";
                case "fantasy":
                case "ui-rounded":
                    return "Segoe UI";
                default:
                    return null;
            }
        }

        private static string SafeGatherText(LiteElement n)
        {
            if (n == null) return null;
            if (n.IsText) return n.Text ?? "";
            var sb = new StringBuilder();
            foreach (var ch in n.Children)
            {
                sb.Append(SafeGatherText(ch));
            }
            return sb.ToString();
        }

        private static string DictGet(IDictionary<string, string> map, string key)
        {
            if (map == null || key == null) return null;
            string v;
            return map.TryGetValue(key, out v) ? v : null;
        }

        private static Uri ResolveUri(Uri baseUri, string href)
        {
            if (string.IsNullOrWhiteSpace(href)) return null;
            href = href.Trim();

            if (href.StartsWith("//"))
            {
                try { return new Uri((baseUri != null ? baseUri.Scheme : "https") + ":" + href); } catch { return null; }
            }

            Uri abs;
            if (Uri.TryCreate(href, UriKind.Absolute, out abs)) return abs;
            if (baseUri != null && Uri.TryCreate(baseUri, href, out abs)) return abs;
            return null;
        }

        private static string ResolveUrlIfNeeded(string value, Uri baseUri)
        {
            if (string.IsNullOrWhiteSpace(value)) return value;
            var m = Regex.Match(value, @"url\(['""]?(?<u>[^)'""]+)['""]?\)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var u = m.Groups["u"].Value.Trim();
                var abs = ResolveUri(baseUri, u);
                if (abs != null)
                    return "url(" + abs.AbsoluteUri + ")";
            }
            return value;
        }

        // ---- CSS value parsing used for typed properties ----

        private static bool TryDouble(string s, out double v)
        {
            return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
        }

        private static bool TryPx(string s, out double px)
        {
            px = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            var sl = s.ToLowerInvariant();

            // px
            if (sl.EndsWith("px"))
            {
                var num = s.Substring(0, s.Length - 2).Trim();
                double v;
                if (TryDouble(num, out v)) { px = v; return true; }
                return false;
            }

            // rem (baseline 16px)
            if (sl.EndsWith("rem"))
            {
                var num = s.Substring(0, s.Length - 3).Trim();
                double v;
                if (TryDouble(num, out v)) { px = v * 16.0; return true; }
                return false;
            }

            // em (approximate 16px without parent context)
            if (sl.EndsWith("em"))
            {
                var num = s.Substring(0, s.Length - 2).Trim();
                double v;
                if (TryDouble(num, out v)) { px = v * 16.0; return true; }
                return false;
            }

            // raw number -> px
            {
                double v;
                if (TryDouble(sl, out v)) { px = v; return true; }
            }
            return false;
        }


        private static bool TryThickness(string s, out Thickness th)
        {
            th = new Thickness(0);
            if (string.IsNullOrWhiteSpace(s)) return false;

            var parts = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            double a, b, c, d;

            if (parts.Length == 1) { if (!TryPx(parts[0], out a)) a = 0; th = new Thickness(a); return true; }
            if (parts.Length == 2)
            {
                if (!TryPx(parts[0], out a)) a = 0;
                if (!TryPx(parts[1], out b)) b = 0;
                th = new Thickness(b, a, b, a); return true;
            }
            if (parts.Length == 3)
            {
                if (!TryPx(parts[0], out a)) a = 0;
                if (!TryPx(parts[1], out b)) b = 0;
                if (!TryPx(parts[2], out c)) c = 0;
                th = new Thickness(b, a, b, c); return true;
            }
            // 4+
            if (!TryPx(parts[0], out a)) a = 0;
            if (!TryPx(parts[1], out b)) b = 0;
            if (!TryPx(parts[2], out c)) c = 0;
            if (!TryPx(parts[3], out d)) d = 0;
            th = new Thickness(d, a, b, c); return true;
        }

        private static Windows.UI.Color FromHex(string hex)
        {
            hex = (hex ?? "").Trim().TrimStart('#');
            if (hex.Length == 3) // #abc -> #aabbcc
            {
                var r = Convert.ToByte(new string(hex[0], 2), 16);
                var g = Convert.ToByte(new string(hex[1], 2), 16);
                var b = Convert.ToByte(new string(hex[2], 2), 16);
                return Windows.UI.Color.FromArgb(255, r, g, b);
            }
            if (hex.Length == 6)
            {
                byte r = Convert.ToByte(hex.Substring(0, 2), 16);
                byte g = Convert.ToByte(hex.Substring(2, 2), 16);
                byte b = Convert.ToByte(hex.Substring(4, 2), 16);
                return Windows.UI.Color.FromArgb(255, r, g, b);
            }
            if (hex.Length == 8)
            {
                byte a = Convert.ToByte(hex.Substring(0, 2), 16);
                byte r = Convert.ToByte(hex.Substring(2, 2), 16);
                byte g = Convert.ToByte(hex.Substring(4, 2), 16);
                byte b = Convert.ToByte(hex.Substring(6, 2), 16);
                return Windows.UI.Color.FromArgb(a, r, g, b);
            }
            return Windows.UI.Colors.Black;
        }

        private static Brush TryBrush(string css)
        {
            if (string.IsNullOrWhiteSpace(css)) return null;
            css = css.Trim();

            try
            {
                if (css.StartsWith("#"))
                {
                    var c = FromHex(css);
                    return new SolidColorBrush(c);
                }

                // rgb()/rgba()
                if (css.StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
                {
                    var inside = css.Substring(css.IndexOf('(') + 1).TrimEnd(')');
                    var parts = inside.Split(',');
                    int r = 0, g = 0, b = 0; double a = 1.0;
                    if (parts.Length >= 3)
                    {
                        int.TryParse(parts[0].Trim(), out r);
                        int.TryParse(parts[1].Trim(), out g);
                        int.TryParse(parts[2].Trim(), out b);
                        if (parts.Length >= 4) TryDouble(parts[3].Trim(), out a);
                        byte ab = (byte)Math.Max(0, Math.Min(255, (int)(a * 255)));
                        return new SolidColorBrush(Windows.UI.Color.FromArgb(ab, (byte)r, (byte)g, (byte)b));
                    }
                }

                // a few named colors commonly used
                var name = css.ToLowerInvariant();
                if (name == "black") return new SolidColorBrush(Windows.UI.Colors.Black);
                if (name == "white") return new SolidColorBrush(Windows.UI.Colors.White);
                if (name == "gray" || name == "grey") return new SolidColorBrush(Windows.UI.Colors.Gray);
                if (name == "red") return new SolidColorBrush(Windows.UI.Colors.Red);
                if (name == "green") return new SolidColorBrush(Windows.UI.Colors.Green);
                if (name == "blue") return new SolidColorBrush(Windows.UI.Colors.Blue);
                if (name == "dodgerblue") return new SolidColorBrush(Windows.UI.Colors.DodgerBlue);
            }
            catch { }
            return null;
        }

        private static string ExtractBackgroundColor(Dictionary<string, string> map)
        {
            string v;
            if (map.TryGetValue("background-color", out v) && !string.IsNullOrWhiteSpace(v)) return v;
            if (map.TryGetValue("background", out v) && !string.IsNullOrWhiteSpace(v))
            {
                // naive: find first color-ish token
                var m = Regex.Match(v, @"(#[0-9a-fA-F]{3,8}|rgba?\([^)]+\)|\b[a-zA-Z]+\b)");
                if (m.Success) return m.Value;
            }
            return null;
        }

        private static string ExtractBorderColor(Dictionary<string, string> map)
        {
            string v;
            if (map.TryGetValue("border-color", out v) && !string.IsNullOrWhiteSpace(v)) return v;
            if (map.TryGetValue("border", out v) && !string.IsNullOrWhiteSpace(v))
            {
                // naive: same as background
                var m = Regex.Match(v, @"(#[0-9a-fA-F]{3,8}|rgba?\([^)]+\)|\b[a-zA-Z]+\b)");
                if (m.Success) return m.Value;
            }
            return null;
        }

        private static string ExtractBorderThickness(Dictionary<string, string> map)
        {
            string v;
            if (map.TryGetValue("border-width", out v) && !string.IsNullOrWhiteSpace(v)) return v;
            if (map.TryGetValue("border", out v) && !string.IsNullOrWhiteSpace(v))
            {
                // naive: pick first length
                var m = Regex.Match(v, @"([0-9]+)px");
                if (m.Success) return m.Groups[0].Value;
            }
            return null;
        }

        private static void Log(Action<string> log, string msg)
        {
            try { if (log != null) log(msg); } catch { }
        }
    }
}

