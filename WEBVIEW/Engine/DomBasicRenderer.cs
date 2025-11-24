using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;
using Windows.UI.Xaml.Markup;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.Storage.Streams;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;

namespace BrowserCore.Engine
{
    public partial class DomBasicRenderer
    {
        private static readonly HashSet<string> FlexDisplayKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "flex",
            "inline-flex",
            "flexbox",
            "inline-flexbox",
            "-ms-flexbox",
            "-ms-inline-flexbox",
            "-webkit-flex",
            "-webkit-inline-flex"
        };

        private static string GetDisplayValue(CssComputed css)
        {
            if (css == null) return null;

            var display = css.Display;
            if (string.IsNullOrWhiteSpace(display) && css.Map != null)
            {
                string raw;
                if (css.Map.TryGetValue("display", out raw))
                {
                    display = raw;
                }
            }

            return display;
        }

        private static string NormalizeDisplayValue(string display)
        {
            return string.IsNullOrWhiteSpace(display) ? null : display.Trim().ToLowerInvariant();
        }

        private static bool IsFlexContainer(CssComputed css)
        {
            var normalized = NormalizeDisplayValue(GetDisplayValue(css));
            if (string.IsNullOrEmpty(normalized)) return false;
            if (FlexDisplayKeywords.Contains(normalized)) return true;

            // Legacy keywords occasionally appear without being in the allow-list (e.g., vendor shorthands)
            return normalized.EndsWith("flex", StringComparison.Ordinal) || normalized.EndsWith("flexbox", StringComparison.Ordinal);
        }

        private static bool IsInlineFlex(CssComputed css)
        {
            var normalized = NormalizeDisplayValue(GetDisplayValue(css));
            if (string.IsNullOrEmpty(normalized)) return false;
            return normalized == "inline-flex" || normalized == "inline-flexbox" || normalized == "-ms-inline-flexbox" || normalized == "-webkit-inline-flex";
        }

        private static bool IsGridContainer(CssComputed css)
        {
            var normalized = NormalizeDisplayValue(GetDisplayValue(css));
            return normalized == "grid" || normalized == "inline-grid";
        }

        // Some event args types on WP8.1 don't expose Handled. Use reflection to set when available.
        private static void TrySetHandled(object e)
        {
            try
            {
                if (e == null) return;
                var t = e.GetType();
                System.Reflection.PropertyInfo p = null;
                try { p = t.GetRuntimeProperty("Handled"); } catch { }
                if (p == null)
                {
                    try { var ti = t.GetTypeInfo(); if (ti != null) p = ti.GetDeclaredProperty("Handled"); } catch { }
                }
                if (p != null && p.CanWrite && p.PropertyType == typeof(bool))
                {
                    try { p.SetValue(e, true); } catch { }
                }
            }
            catch { }
        }
        // ---------- Engine integration ----------
        public event Action<string> StatusMessage;
        public event Action<Uri> LinkLongPressed;
        public event EventHandler<FormSubmitEventArgs> FormSubmit;

        // These are still optional and respected by the renderer
        public Dictionary<LiteElement, CssComputed> ComputedStyles { get; set; }
        public JavaScriptEngine Js { get; set; }
        // Optional loader to fetch HTML for iframes or embedded documents
        public Func<Uri, Task<string>> HtmlLoader { get; set; }
        public Action<Uri, string> OnPost { get; set; }
        public Func<Uri, Task<IRandomAccessStream>> ImageLoader { get; set; }

        private static readonly string[] HiddenTags = { "script", "style", "head", "title", "meta", "link" };
        private Uri _baseUriForResources; // set during BuildAsync
        private readonly System.Collections.Generic.List<System.Tuple<FrameworkElement, CssComputed>> _pendingFixed = new System.Collections.Generic.List<System.Tuple<FrameworkElement, CssComputed>>();
        private Canvas _fixedBehind;
        private Canvas _fixedFront;

        private static bool LooksSvg(Uri u) =>
            u != null && (u.AbsolutePath?.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) == true);

        // ---------- SVG reflection cache ----------
        private static readonly Type SvgType =
            Type.GetType("Windows.UI.Xaml.Media.Imaging.SvgImageSource, Windows, ContentType=WindowsRuntime");
        private static readonly MethodInfo SvgSetSourceAsync =
            SvgType?.GetRuntimeMethod("SetSourceAsync", new[] { typeof(IRandomAccessStream) });
        private static readonly PropertyInfo SvgUriSourceProp =
            SvgType?.GetRuntimeProperty("UriSource");
        private static readonly Type TextDecorationsType =
            Type.GetType("Windows.UI.Text.TextDecorations, Windows, ContentType=WindowsRuntime");
        private static readonly PropertyInfo TextBlockTextDecorationsProp =
            typeof(TextBlock).GetRuntimeProperty("TextDecorations");
        private static readonly int TextDecorationsValueNone =
            TextDecorationsType != null ? Convert.ToInt32(Enum.Parse(TextDecorationsType, "None")) : 0;
        private static readonly int TextDecorationsValueUnderline =
            TextDecorationsType != null ? Convert.ToInt32(Enum.Parse(TextDecorationsType, "Underline")) : 0;
        private static readonly int TextDecorationsValueStrikethrough =
            TextDecorationsType != null ? Convert.ToInt32(Enum.Parse(TextDecorationsType, "Strikethrough")) : 0;
        private static readonly bool SupportsTextDecorations =
            TextDecorationsType != null && TextBlockTextDecorationsProp != null;

        // Sticky behavior: keep an element stuck to top when scrolled past its original position
        private void AttachStickyBehavior(FrameworkElement fe, CssComputed css)
        {
            if (fe == null) return;
            fe.Loaded += (s, e) =>
            {
                try
                {
                    var scroller = FindAncestorScrollViewer(fe);
                    if (scroller == null) return;
                    double top = css != null && css.Top.HasValue ? css.Top.Value : 0;
                    double bottom = css != null && css.Bottom.HasValue ? css.Bottom.Value : double.NaN;
                    // Compute original Y relative to scroller content
                    double originY = 0;
                    try
                    {
                        var content = scroller.Content as UIElement;
                        if (content != null)
                        {
                            var pt = fe.TransformToVisual(content).TransformPoint(new Windows.Foundation.Point(0, 0));
                            originY = pt.Y;
                        }
                    }
                    catch { }

                    var trans = fe.RenderTransform as TranslateTransform;
                    if (trans == null) { trans = new TranslateTransform(); fe.RenderTransform = trans; }

                    scroller.ViewChanged += (s2, e2) =>
                    {
                        try
                        {
                            var offset = scroller.VerticalOffset;
                            if (!double.IsNaN(bottom))
                            {
                                double vh = 0, eh = 0;
                                try { vh = scroller.ViewportHeight; } catch { }
                                try { eh = fe.ActualHeight; } catch { }
                                var targetBottom = offset + Math.Max(0, vh) - bottom;
                                var defaultBottom = originY + eh;
                                var desired = targetBottom - defaultBottom;
                                if (desired < 0) desired = 0;
                                trans.Y = desired;
                            }
                            else
                            {
                                var desired = offset - (originY - top);
                                if (desired < 0) desired = 0;
                                trans.Y = desired;
                            }
                        }
                        catch { }
                    };
                }
                catch { }
            };
        }

        private static ScrollViewer FindAncestorScrollViewer(FrameworkElement fe)
        {
            try
            {
                DependencyObject cur = fe;
                while (cur != null)
                {
                    var sv = cur as ScrollViewer; if (sv != null) return sv;
                    cur = Windows.UI.Xaml.Media.VisualTreeHelper.GetParent(cur);
                }
            }
            catch { }
            return null;
        }

        // Position element on a Canvas honoring left/top/right/bottom when possible.
        private static void PositionOnCanvas(FrameworkElement fe, CssComputed css, FrameworkElement relative)
        {
            if (fe == null) return;
            Action place = () =>
            {
                try
                {
                    double left = 0, top = 0;
                    double rw = 0, rh = 0, ew = 0, eh = 0;
                    bool isFixed = css != null && string.Equals(css.Position, "fixed", StringComparison.OrdinalIgnoreCase);
                    try
                    {
                        if (isFixed)
                        {
                            var b = Window.Current.Bounds; rw = b.Width; rh = b.Height;
                        }
                        else if (relative != null)
                        {
                            rw = relative.ActualWidth; rh = relative.ActualHeight;
                        }
                    }
                    catch { }
                    try { ew = fe.ActualWidth; eh = fe.ActualHeight; } catch { }

                    if (css != null)
                    {
                        // Helper to read px or % from raw map
                        Func<string, double?, double?, double> pxOrPercent = (name, container, elem) =>
                        {
                            try
                            {
                                string raw;
                                if (css.Map != null && css.Map.TryGetValue(name, out raw) && !string.IsNullOrWhiteSpace(raw))
                                {
                                    raw = raw.Trim();
                                    if (raw.EndsWith("%"))
                                    {
                                        double p; if (double.TryParse(raw.TrimEnd('%'), out p) && container.HasValue)
                                            return Math.Max(0, (p / 100.0) * container.Value);
                                    }
                                    double px; if (double.TryParse(raw.Replace("px", "").Trim(), out px)) return px;
                                }
                            }
                            catch { }
                            return double.NaN;
                        };

                        double l = double.NaN, r = double.NaN, t = double.NaN, b = double.NaN;
                        if (css.Left.HasValue) l = css.Left.Value; else l = pxOrPercent("left", rw, ew);
                        if (css.Right.HasValue) r = css.Right.Value; else r = pxOrPercent("right", rw, ew);
                        if (css.Top.HasValue) t = css.Top.Value; else t = pxOrPercent("top", rh, eh);
                        if (css.Bottom.HasValue) b = css.Bottom.Value; else b = pxOrPercent("bottom", rh, eh);

                        if (!double.IsNaN(l)) left = l;
                        else if (!double.IsNaN(r) && rw > 0 && ew > 0) left = Math.Max(0, rw - ew - r);

                        if (!double.IsNaN(t)) top = t;
                        else if (!double.IsNaN(b) && rh > 0 && eh > 0) top = Math.Max(0, rh - eh - b);
                    }

                    Canvas.SetLeft(fe, left);
                    Canvas.SetTop(fe, top);
                    if (css != null && css.ZIndex.HasValue) Canvas.SetZIndex(fe, css.ZIndex.Value);
                }
                catch { }
            };

            fe.Loaded += (s, e) => { try { place(); } catch { } };
            fe.SizeChanged += (s, e) => { try { place(); } catch { } };
            if (relative != null) relative.SizeChanged += (s, e) => { try { place(); } catch { } };
            try
            {
                if (css != null && string.Equals(css.Position, "fixed", StringComparison.OrdinalIgnoreCase))
                    Window.Current.SizeChanged += (s, e) => { try { place(); } catch { } };
            }
            catch { }
            place();
        }

        // ---------- Helpers: URLs, text ----------
        private static Uri ResolveUri(Uri baseUri, string href)
        {
            if (string.IsNullOrWhiteSpace(href)) return null;
            href = href.Trim();

            // protocol-relative //host/path
            if (href.StartsWith("//"))
            {
                try { return new Uri((baseUri?.Scheme ?? "https") + ":" + href); } catch { return null; }
            }

            Uri abs;
            if (Uri.TryCreate(href, UriKind.Absolute, out abs)) return abs;
            if (baseUri != null && Uri.TryCreate(baseUri, href, out abs)) return abs;
            return null;
        }

        private static string GatherText(LiteElement n)
        {
            if (n == null) return "";
            if (n.IsText)
            {
                var raw = n.Text ?? string.Empty;
                if (n == null)
                    return string.Empty;
                var normalized = NormalizeTextNodeContent(raw);
                if (string.IsNullOrWhiteSpace(normalized)) return string.Empty;
                if (ShouldSuppressTextNode(normalized)) return string.Empty;

                bool leadingWs = raw.Length > 0 && char.IsWhiteSpace(raw[0]);
                bool trailingWs = raw.Length > 0 && char.IsWhiteSpace(raw[raw.Length - 1]);

                if (leadingWs) normalized = " " + normalized;
                if (trailingWs) normalized += " ";
                return normalized;
            }

            var sb = new System.Text.StringBuilder();
            if (n != null && n.Children != null)
            {
                foreach (var ch in n.Children)
                {
                    if (ch == null) continue;
                    if (!ch.IsText && HiddenTags.Contains(ch.Tag)) continue;
                    var part = GatherText(ch);
                    if (!string.IsNullOrEmpty(part)) sb.Append(part);
                }
            }
            return sb.ToString();
        }

        // faster than Regex.Replace("\\s+"," ")
        private static string CollapseWs(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = WebUtility.HtmlDecode(s);

            bool inWs = false;
            var sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (char.IsWhiteSpace(c))
                {
                    if (!inWs) { sb.Append(' '); inWs = true; }
                }
                else { sb.Append(c); inWs = false; }
            }
            var res = sb.ToString();
            int start = 0, end = res.Length - 1;
            if (start <= end && res[start] == ' ') start++;
            if (end >= start && res[end] == ' ') end--;
            return (start == 0 && end == res.Length - 1) ? res : res.Substring(start, end - start + 1);
        }

        private static string DictGet(IDictionary<string, string> d, string key)
        {
            if (d == null) return null;
            string v; return d.TryGetValue(key, out v) ? v : null;
        }

        private static bool TryGetAttr(LiteElement node, string name, out string value)
        {
            value = null;
            if (node == null || node.Attr == null) return false;
            foreach (var kv in node.Attr)
            {
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = kv.Value;
                    return true;
                }
            }
            return false;
        }

        private sealed class SvgRenderState
        {
            public Brush Fill;
            public Brush Stroke;
            public double StrokeWidth;
            public double Opacity = 1.0;

            public SvgRenderState Clone()
            {
                return new SvgRenderState
                {
                    Fill = Fill,
                    Stroke = Stroke,
                    StrokeWidth = StrokeWidth,
                    Opacity = Opacity
                };
            }
        }

        private FrameworkElement RenderInlineSvg(LiteElement svg)
        {
            if (svg == null) return null;

            var state = new SvgRenderState
            {
                Fill = new SolidColorBrush(Windows.UI.Colors.Black),
                StrokeWidth = 1.0
            };

            ApplySvgStateOverrides(svg, state);

            double width = ParseSvgLength(DictGet(svg.Attr, "width"));
            double height = ParseSvgLength(DictGet(svg.Attr, "height"));

            double vbX = 0, vbY = 0, vbW = 0, vbH = 0;
            bool hasViewBox = false;
            string viewBox;
            if (TryGetAttr(svg, "viewBox", out viewBox) || TryGetAttr(svg, "viewbox", out viewBox))
            {
                var parts = (viewBox ?? string.Empty).Split(new[] { ' ', ',', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 4)
                {
                    if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out vbX) &&
                        double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out vbY) &&
                        double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out vbW) &&
                        double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out vbH))
                    {
                        hasViewBox = vbW > 0 && vbH > 0;
                    }
                }
            }

            var canvas = new Canvas { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            if (hasViewBox)
            {
                canvas.Width = vbW;
                canvas.Height = vbH;
                if (Math.Abs(vbX) > double.Epsilon || Math.Abs(vbY) > double.Epsilon)
                {
                    canvas.RenderTransform = new TranslateTransform { X = -vbX, Y = -vbY };
                }
            }
            else
            {
                if (!double.IsNaN(width) && width > 0) canvas.Width = width;
                if (!double.IsNaN(height) && height > 0) canvas.Height = height;
            }

            if (svg.Children != null)
            foreach (var child in svg.Children)
            {
                AppendSvgElement(canvas, child, state);
            }

            FrameworkElement result = canvas;
            if (hasViewBox || !double.IsNaN(width) || !double.IsNaN(height))
            {
                var vb = new Viewbox { Stretch = Stretch.Uniform, Child = canvas };
                if (!double.IsNaN(width) && width > 0) vb.Width = width;
                if (!double.IsNaN(height) && height > 0) vb.Height = height;
                result = vb;
            }

            return result;
        }

        private void AppendSvgElement(Canvas canvas, LiteElement node, SvgRenderState inherited)
        {
            if (canvas == null || node == null) return;
            if (node.IsText) return;

            var state = inherited?.Clone() ?? new SvgRenderState();
            ApplySvgStateOverrides(node, state);

            if (string.Equals(node.Tag, "g", StringComparison.OrdinalIgnoreCase))
            {
                if (node.Children != null)
                foreach (var child in node.Children)
                {
                    AppendSvgElement(canvas, child, state);
                }
                return;
            }

            if (string.Equals(node.Tag, "path", StringComparison.OrdinalIgnoreCase))
            {
                string data;
                if (!TryGetAttr(node, "d", out data)) return;
                try
                {
                    string fillRuleAttr;
                    TryGetAttr(node, "fill-rule", out fillRuleAttr);
                    var geom = CreateSvgPathGeometry(data, fillRuleAttr);
                    if (geom == null) return;

                    var path = new Path
                    {
                        Data = geom,
                        Opacity = Clamp(state.Opacity, 0, 1),
                        Stretch = Stretch.None
                    };
                    path.Fill = state.Fill;
                    path.Stroke = state.Stroke;
                    if (path.Stroke != null)
                    {
                        path.StrokeThickness = state.StrokeWidth > 0 ? state.StrokeWidth : 1;
                    }
                    canvas.Children.Add(path);
                }
                catch { }
                return;
            }

            if (node.Children != null)
            foreach (var child in node.Children)
            {
                AppendSvgElement(canvas, child, state);
            }
        }

        private static void ApplySvgStateOverrides(LiteElement node, SvgRenderState state)
        {
            if (node == null || state == null) return;

            string fill;
            if (TryGetAttr(node, "fill", out fill))
            {
                var brush = CreateSvgBrush(fill, allowNone: true);
                if (brush != null || string.Equals((fill ?? string.Empty).Trim(), "none", StringComparison.OrdinalIgnoreCase))
                    state.Fill = brush;
            }

            string stroke;
            if (TryGetAttr(node, "stroke", out stroke))
            {
                var brush = CreateSvgBrush(stroke, allowNone: true);
                if (brush != null || string.Equals((stroke ?? string.Empty).Trim(), "none", StringComparison.OrdinalIgnoreCase))
                    state.Stroke = brush;
            }

            string strokeWidth;
            if (TryGetAttr(node, "stroke-width", out strokeWidth))
            {
                var w = ParseSvgLength(strokeWidth);
                if (!double.IsNaN(w) && w >= 0) state.StrokeWidth = w;
            }

            string opacity;
            if (TryGetAttr(node, "opacity", out opacity))
            {
                double o;
                if (double.TryParse(opacity, NumberStyles.Float, CultureInfo.InvariantCulture, out o)) state.Opacity = Clamp(o, 0, 1);
            }

            string fillOpacity;
            if (TryGetAttr(node, "fill-opacity", out fillOpacity))
            {
                double fo;
                if (double.TryParse(fillOpacity, NumberStyles.Float, CultureInfo.InvariantCulture, out fo))
                {
                    var brush = state.Fill as SolidColorBrush;
                    if (brush != null)
                    {
                        var col = brush.Color; col.A = (byte)(Clamp(fo, 0, 1) * 255);
                        state.Fill = new SolidColorBrush(col);
                    }
                }
            }

            string strokeOpacity;
            if (TryGetAttr(node, "stroke-opacity", out strokeOpacity))
            {
                double so;
                if (double.TryParse(strokeOpacity, NumberStyles.Float, CultureInfo.InvariantCulture, out so))
                {
                    var brush = state.Stroke as SolidColorBrush;
                    if (brush != null)
                    {
                        var col = brush.Color; col.A = (byte)(Clamp(so, 0, 1) * 255);
                        state.Stroke = new SolidColorBrush(col);
                    }
                }
            }
        }

        private static double ParseSvgLength(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return double.NaN;
            var s = raw.Trim();
            if (s.EndsWith("px", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 2);
            double val;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val) ? val : double.NaN;
        }

        private static Brush CreateSvgBrush(string value, bool allowNone)
        {
            if (string.IsNullOrWhiteSpace(value)) return allowNone ? null : new SolidColorBrush(Windows.UI.Colors.Black);
            var s = value.Trim();
            if (allowNone && string.Equals(s, "none", StringComparison.OrdinalIgnoreCase)) return null;
            var parsed = CssParser.ParseColor(s);
            if (parsed.HasValue) return new SolidColorBrush(parsed.Value);
            return allowNone ? null : new SolidColorBrush(Windows.UI.Colors.Black);
        }

        private static double Clamp(double v, double min, double max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        private static Geometry CreateSvgPathGeometry(string data, string fillRule)
        {
            if (string.IsNullOrWhiteSpace(data)) return null;
            try
            {
                var escaped = data.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("'", "&apos;").Replace("<", "&lt;").Replace(">", "&gt;");
                var xaml = "<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Data=\"" + escaped + "\" />";
                var obj = Windows.UI.Xaml.Markup.XamlReader.Load(xaml) as Path;
                if (obj == null) return null;
                var geom = obj.Data;
                var pg = geom as PathGeometry;
                if (pg != null)
                {
                    pg.FillRule = !string.IsNullOrWhiteSpace(fillRule) && string.Equals(fillRule.Trim(), "evenodd", StringComparison.OrdinalIgnoreCase)
                        ? FillRule.EvenOdd : FillRule.Nonzero;
                }
                return geom;
            }
            catch { return null; }
        }

        // Compose inline content as RichTextBlock Inlines for better fidelity (links, emphasis, breaks)
        private async void AppendInline(Paragraph para, LiteElement node, Uri baseUri, Action<Uri> onNavigate, string wsMode = null)
        {
            if (para == null || node == null) return;

            if (node.IsText)
            {
                var raw = node.Text ?? string.Empty;
                var normalized = NormalizeTextNodeContent(raw);
                if (string.IsNullOrWhiteSpace(normalized)) return;
                if (ShouldSuppressTextNode(normalized)) return;

                bool leadingWs = raw.Length > 0 && char.IsWhiteSpace(raw[0]);
                bool trailingWs = raw.Length > 0 && char.IsWhiteSpace(raw[raw.Length - 1]);
                var display = normalized;
                if (leadingWs) display = " " + display;
                if (trailingWs) display += " ";

                var t = TransformWhitespace(display, wsMode);
                if (t.Length > 0) para.Inlines.Add(new Run { Text = t });
                return;
            }

            // Inline-recursive builder for known inline tags
            switch (node.Tag)
            {
                case "br":
                    para.Inlines.Add(new LineBreak());
                    return;
                case "em":
                case "i":
                    {
                        var it = new Italic();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(it, css); } catch { }
                        if (node.Children != null)
                        foreach (var ch in node.Children) AppendInline(it.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(it);
                        TryAppendSpacingAfter(para, TryGetCss(node));
                        return;
                    }
                case "strong":
                case "b":
                    {
                        var b = new Bold();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(b, css); } catch { }
                        if (node.Children != null)
                        foreach (var ch in node.Children) AppendInline(b.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(b);
                        TryAppendSpacingAfter(para, TryGetCss(node));
                        return;
                    }
                case "u":
                    {
                        var u = new Underline();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(u, css); } catch { }
                        if (node.Children != null)
                        foreach (var ch in node.Children) AppendInline(u.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(u);
                        TryAppendSpacingAfter(para, TryGetCss(node));
                        return;
                    }
                case "small":
                    {
                        var sp = new Span();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(sp, css); } catch { }
                        // subtle size drop if no explicit font-size set by CSS
                        try { if (sp.FontSize <= 0) sp.FontSize = 0.875 * 16; } catch { }
                        if (node.Children != null)
                        foreach (var ch in node.Children) AppendInline(sp.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(sp);
                        TryAppendSpacingAfter(para, TryGetCss(node));
                        return;
                    }
                case "span":
                    {
                        var sp = new Span();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(sp, css); } catch { }
                        if (node.Children != null)
                        foreach (var ch in node.Children) AppendInline(sp.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(sp);
                        TryAppendSpacingAfter(para, TryGetCss(node));
                        return;
                    }
                case "sup":
                    {
                        var sp = new Span();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(sp, css); } catch { }
                        try { if (sp.FontSize <= 0) sp.FontSize = 0.75 * 16; } catch { }
                        if (node.Children != null)
                        foreach (var ch in node.Children) AppendInline(sp.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(sp);
                        return;
                    }
                case "sub":
                    {
                        var sp = new Span();
                        try { var css = TryGetCss(node); ApplyInlineTextStyle(sp, css); } catch { }
                        try { if (sp.FontSize <= 0) sp.FontSize = 0.75 * 16; } catch { }
                        if (node.Children != null)
                        foreach (var ch in node.Children) AppendInline(sp.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(sp);
                        return;
                    }
                case "a":
                    {
                        string href = DictGet(node.Attr, "href");
                        var abs = ResolveUri(baseUri, href);
                        CssComputed css = null; try { css = TryGetCss(node); } catch { }
                        string td = null; try { if (css != null && css.Map != null) css.Map.TryGetValue("text-decoration", out td); } catch { }

                        // If text-decoration: none, emulate a non-underlined link using InlineUIContainer + TextBlock
                        if (!string.IsNullOrWhiteSpace(td) && td.IndexOf("none", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            var tb = new TextBlock { TextWrapping = TextWrapping.Wrap };
                            try { RendererStyles.ApplyTextStyle(tb, css); } catch { }
                            var linkText = TransformWhitespace(GatherText(node) ?? "", wsMode);
                            if (string.IsNullOrWhiteSpace(linkText) && abs != null) linkText = abs.AbsoluteUri;
                            tb.Text = linkText ?? string.Empty;
                            // hover effect: adjust color slightly
                            var orig = tb.Foreground as SolidColorBrush;
                            var hover = TryBuildHoverBrush(orig);
                            if (hover != null)
                            {
                                tb.PointerEntered += (s, e) => { try { tb.Foreground = hover; } catch { } };
                                tb.PointerExited += (s, e) => { try { tb.Foreground = orig; } catch { } };
                            }
                            if (abs != null && onNavigate != null) tb.Tapped += (s, e) =>
                            {
                                bool cancelDom = false;
                                try
                                {
                                    if (Js != null)
                                    {
                                        string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                                        if (!string.IsNullOrWhiteSpace(id)) cancelDom = Js.RaiseElementEventSync(id, "click");
                                    }
                                }
                                catch { }
                                if (cancelDom) { TrySetHandled(e); return; }
                                onNavigate(abs);
                            };
                            // onclick support
                            string onclick = DictGet(node.Attr, "onclick");
                            if (!string.IsNullOrWhiteSpace(onclick) && Js != null)
                            {
                                tb.Tapped += (s, e) =>
                                {
                                    bool cancel = false;
                                    try
                                    {
                                        string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                                        var code = PreprocessInlineHandler(onclick, id);
                                        cancel = Js.RunInline(code, new JsContext { BaseUri = baseUri }, "click", id);
                                    }
                                    catch { }
                                    if (cancel) TrySetHandled(e);
                                };
                            }
                            para.Inlines.Add(new InlineUIContainer { Child = tb });
                            TryAppendSpacingAfter(para, css);
                            return;
                        }

                        // Default: true Hyperlink
                        var link = new Hyperlink();
                        try { ApplyInlineTextStyle(link, css); } catch { }
                        // onclick inline handler support (may cancel default)
                        string onclickH = DictGet(node.Attr, "onclick");
                        link.Click += (s, e) =>
                        {
                            bool cancel = false;
                            try
                            {
                                if (!string.IsNullOrWhiteSpace(onclickH) && Js != null)
                                {
                                    string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                                    var code = PreprocessInlineHandler(onclickH, id);
                                    cancel = Js.RunInline(code, new JsContext { BaseUri = baseUri }, "click", id);
                                }
                            }
                            catch { }
                            bool cancelDom = false; try { if (Js != null) { string id2 = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id2); } catch { } if (!string.IsNullOrWhiteSpace(id2)) cancelDom = Js.RaiseElementEventSync(id2, "click"); } } catch { }
                            if (cancel || cancelDom) { TrySetHandled(e); return; }
                            if (abs != null && onNavigate != null) onNavigate(abs);
                        };
                        if (node.Children != null)
                        foreach (var ch in node.Children) AppendInline(link.Inlines, ch, baseUri, onNavigate, wsMode);
                        if (link.Inlines.Count == 0 && abs != null) link.Inlines.Add(new Run { Text = abs.AbsoluteUri });
                        para.Inlines.Add(link);
                        TryAppendSpacingAfter(para, css);
                        return;
                    }
                case "button":
                    {
                        var btnText = CollapseWs(GatherText(node)); if (string.IsNullOrWhiteSpace(btnText)) btnText = "Button";
                        var btn = new Button
                        {
                            Content = btnText,
                            HorizontalAlignment = HorizontalAlignment.Left,
                            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 245, 245)),
                            Foreground = new SolidColorBrush(Windows.UI.Colors.Black),
                            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 210, 210, 210)),
                            Padding = new Thickness(12, 6, 12, 6),
                            MinHeight = 32,
                            Margin = new Thickness(2, 2, 2, 2)
                        };
                        // Try to apply inline styles (font/foreground)
                        try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(btn, css); } catch { }
                        // Add click event handling
                        btn.Click += (s, e) =>
                        {
                            bool cancel = false;
                            try
                            {
                                if (Js != null)
                                {
                                    string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                                    if (!string.IsNullOrWhiteSpace(id))
                                    {
                                        cancel = Js.RaiseElementEventSync(id, "click");
                                    }
                                }
                            }
                            catch { }
                            if (cancel) { TrySetHandled(e); }
                        };
                        para.Inlines.Add(new InlineUIContainer { Child = btn });
                        return;
                    }
                case "input":
                    {
                        var type = (DictGet(node.Attr, "type") ?? "text").Trim().ToLowerInvariant();
                        if (type == "button" || type == "submit")
                        {
                            var label = DictGet(node.Attr, "value") ?? "Submit";
                            var btn = new Button
                            {
                                Content = label,
                                HorizontalAlignment = HorizontalAlignment.Left,
                                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 245, 245)),
                                Foreground = new SolidColorBrush(Windows.UI.Colors.Black),
                                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 210, 210, 210)),
                                Padding = new Thickness(12, 6, 12, 6),
                                MinHeight = 32,
                                Margin = new Thickness(2, 2, 2, 2)
                            };
                            try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(btn, css); } catch { }
                            // Add click event handling
                            btn.Click += (s, e) =>
                            {
                                bool cancel = false;
                                try
                                {
                                    if (Js != null)
                                    {
                                        string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                                        if (!string.IsNullOrWhiteSpace(id))
                                        {
                                            cancel = Js.RaiseElementEventSync(id, "click");
                                        }
                                    }
                                }
                                catch { }
                                if (cancel) { TrySetHandled(e); }
                            };
                            para.Inlines.Add(new InlineUIContainer { Child = btn });
                            return;
                        }
                        if (type == "text" || type == "search" || type == "email" || type == "url")
                        {
                            double vw = 0; try { vw = Window.Current.Bounds.Width; } catch { }
                            if (vw <= 0) vw = 360;
                            var tb = new TextBox
                            {
                                Margin = new Thickness(2, 0, 2, 0),
                                Background = new SolidColorBrush(Windows.UI.Colors.White),
                                Foreground = new SolidColorBrush(Windows.UI.Colors.Black),
                                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 220, 220, 220)),
                                Height = 36,
                                Padding = new Thickness(8, 4, 8, 4)
                            };
                            try
                            {
                                string v = DictGet(node.Attr, "value"); if (!string.IsNullOrEmpty(v)) tb.Text = v;
                                string ph = DictGet(node.Attr, "placeholder"); if (!string.IsNullOrEmpty(ph)) tb.PlaceholderText = ph;
                                if (node.Attr != null && node.Attr.ContainsKey("disabled")) tb.IsEnabled = false;
                                if (node.Attr != null && node.Attr.ContainsKey("readonly")) tb.IsReadOnly = true;
                            }
                            catch { }
                            try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(tb, css); } catch { }
                            // Heuristic sizing for inline search textboxes if width not specified
                            try
                            {
                                if (double.IsNaN(tb.Width) || tb.Width <= 0)
                                {
                                    tb.MinWidth = Math.Min(480, Math.Max(160, vw * 0.5));
                                    tb.MaxWidth = Math.Min(720, Math.Max(tb.MinWidth, vw * 0.9));
                                }
                            }
                            catch { }
                            string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                            if (!string.IsNullOrWhiteSpace(id) && Js != null)
                            {
                                tb.TextChanged += (s, e) => { try { Js.RaiseElementEvent(id, "input", tb.Text ?? ""); } catch { } };
                                tb.LostFocus += (s, e) => { try { Js.RaiseElementEvent(id, "change", tb.Text ?? ""); } catch { } };
                            }
                            para.Inlines.Add(new InlineUIContainer { Child = tb });
                            return;
                        }
                        if (type == "password")
                        {
                            var pb = new PasswordBox { MinWidth = 80, Margin = new Thickness(2, 0, 2, 0) };
                            try
                            {
                                if (node.Attr != null && node.Attr.ContainsKey("disabled")) pb.IsEnabled = false;
                            }
                            catch { }
                            try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(pb, css); } catch { }
                            string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                            if (!string.IsNullOrWhiteSpace(id) && Js != null)
                            {
                                pb.PasswordChanged += (s, e) => { try { Js.RaiseElementEvent(id, "input", ""); } catch { } };
                                pb.LostFocus += (s, e) => { try { Js.RaiseElementEvent(id, "change", ""); } catch { } };
                            }
                            para.Inlines.Add(new InlineUIContainer { Child = pb });
                            return;
                        }
                        if (type == "checkbox")
                        {
                            var cb = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
                            try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(cb, css); } catch { }
                            // state
                            try { if (node.Attr != null && node.Attr.ContainsKey("checked")) cb.IsChecked = true; } catch { }
                            try { if (node.Attr != null && node.Attr.ContainsKey("disabled")) cb.IsEnabled = false; } catch { }
                            // JS bridge if element has id
                            string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                            if (!string.IsNullOrWhiteSpace(id) && Js != null)
                            {
                                cb.Click += (s, e) => { try { Js.RaiseElementEvent(id, "change", null, cb.IsChecked == true); } catch { try { Js.RaiseElementEventById(id, "change"); } catch { } } };
                            }
                            para.Inlines.Add(new InlineUIContainer { Child = cb });
                            return;
                        }
                        if (type == "radio")
                        {
                            var rb = new RadioButton { VerticalAlignment = VerticalAlignment.Center };
                            try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(rb, css); } catch { }
                            string name = DictGet(node.Attr, "name"); if (!string.IsNullOrWhiteSpace(name)) rb.GroupName = name;
                            try { if (node.Attr != null && node.Attr.ContainsKey("checked")) rb.IsChecked = true; } catch { }
                            try { if (node.Attr != null && node.Attr.ContainsKey("disabled")) rb.IsEnabled = false; } catch { }
                            string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                            string value = DictGet(node.Attr, "value");
                            if (!string.IsNullOrWhiteSpace(id) && Js != null)
                            {
                                rb.Click += (s, e) =>
                                {
                                    try { Js.RaiseElementEvent(id, "change", value ?? "", rb.IsChecked == true); }
                                    catch { try { Js.RaiseElementEventById(id, "change"); } catch { } }
                                };
                            }
                            para.Inlines.Add(new InlineUIContainer { Child = rb });
                            return;
                        }
                        // fallback: plain text
                        var t = DictGet(node.Attr, "value") ?? "";
                        if (!string.IsNullOrEmpty(t)) para.Inlines.Add(new Run { Text = t });
                        return;
                    }
                case "select":
                    {
                        var combo = new ComboBox { MinWidth = 100, Margin = new Thickness(2, 0, 2, 0) };
                        try
                        {
                            foreach (var opt in node.Children.Where(c => c.Tag == "option"))
                            {
                                var it = new OptionItem
                                {
                                    Text = CollapseWs(opt.Text ?? DictGet(opt.Attr, "label") ?? DictGet(opt.Attr, "value")),
                                    Value = DictGet(opt.Attr, "value") ?? CollapseWs(opt.Text)
                                };
                                combo.Items.Add(it);
                                // selected attribute
                                try { if (opt.Attr != null && opt.Attr.ContainsKey("selected")) combo.SelectedItem = it; } catch { }
                            }
                        }
                        catch { }
                        try { var css = TryGetCss(node); RendererStyles.ApplyTextStyle(combo, css); } catch { }
                        string id = null; try { if (node.Attr != null) node.Attr.TryGetValue("id", out id); } catch { }
                        if (!string.IsNullOrWhiteSpace(id) && Js != null)
                        {
                            combo.SelectionChanged += (s, e) =>
                            {
                                try
                                {
                                    var it = combo.SelectedItem as OptionItem;
                                    string txt = it != null ? (it.Value ?? it.Text ?? "") : (combo.SelectedItem?.ToString() ?? "");
                                    Js.RaiseElementEvent(id, "change", txt);
                                }
                                catch { try { Js.RaiseElementEventById(id, "change"); } catch { } }
                            };
                        }
                        para.Inlines.Add(new InlineUIContainer { Child = combo });
                        return;
                    }
                case "img":
                    {
                        try
                        {
                            var fe = await MakeImageAsync(node, baseUri);
                            var img = fe as Image;
                            if (img != null)
                            {
                                var ui = new InlineUIContainer { Child = img };
                                para.Inlines.Add(ui);
                                TryAppendSpacingAfter(para, TryGetCss(node));
                                return;
                            }
                        }
                        catch { }

                        var alt = DictGet(node.Attr, "alt");
                        if (!string.IsNullOrWhiteSpace(alt)) para.Inlines.Add(new Run { Text = alt });
                        return;
                    }
                case "code":
                    {
                        var sp = new Span();
                        try { sp.FontFamily = new FontFamily("Consolas, Courier New, monospace"); } catch { }
                        var codeText = TransformWhitespace(GatherText(node) ?? "", wsMode == "pre" ? "pre" : "pre-wrap");
                        if (!string.IsNullOrEmpty(codeText)) sp.Inlines.Add(new Run { Text = codeText });
                        para.Inlines.Add(sp);
                        return;
                    }
                case "mark":
                    {
                        // Highlight background via Border + TextBlock inside InlineUIContainer
                        var text = TransformWhitespace(GatherText(node) ?? "", wsMode);
                        var tb = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
                        var bd = new Border { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(128, 255, 255, 0)), Padding = new Thickness(1,0,1,0), Child = tb };
                        para.Inlines.Add(new InlineUIContainer { Child = bd });
                        return;
                    }
                case "abbr":
                    {
                        var title = DictGet(node.Attr, "title");
                        var text = TransformWhitespace(GatherText(node) ?? "", wsMode);
                        var sb = new System.Text.StringBuilder(); sb.Append(text);
                        if (!string.IsNullOrWhiteSpace(title)) sb.Append(" (" + title + ")");
                        para.Inlines.Add(new Run { Text = sb.ToString() });
                        return;
                    }
                case "kbd":
                    {
                        var text = TransformWhitespace(GatherText(node) ?? "", wsMode);
                        var tb = new TextBlock { Text = text, FontFamily = new FontFamily("Consolas, Courier New, monospace"), TextWrapping = TextWrapping.Wrap };
                        var bd = new Border { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(32, 0, 0, 0)), BorderBrush = new SolidColorBrush(Windows.UI.Colors.Gray), BorderThickness = new Thickness(1, 1, 1, 1), Padding = new Thickness(2,0,2,0), Child = tb };
                        para.Inlines.Add(new InlineUIContainer { Child = bd });
                        return;
                    }
                case "s":
                case "del":
                    {
                        var text = TransformWhitespace(GatherText(node) ?? "", wsMode);
                        var tb = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
                        try
                        {
                            var prop = tb.GetType().GetRuntimeProperty("TextDecorations");
                            if (prop != null && prop.CanWrite)
                            {
                                var t = prop.PropertyType; // avoid compile-time reference to Windows.UI.Text.TextDecorations
                                var val = Enum.Parse(t, "Strikethrough", true);
                                prop.SetValue(tb, val);
                            }
                        }
                        catch { }
                        para.Inlines.Add(new InlineUIContainer { Child = tb });
                        return;
                    }
                case "ins":
                    {
                        var u = new Underline();
                        foreach (var ch in node.Children) AppendInline(u.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(u);
                        return;
                    }
                case "q":
                    {
                        para.Inlines.Add(new Run { Text = "\u201C" });
                        foreach (var ch in node.Children) AppendInline(para, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(new Run { Text = "\u201D" });
                        return;
                    }
                case "cite":
                    {
                        var it = new Italic();
                        foreach (var ch in node.Children) AppendInline(it.Inlines, ch, baseUri, onNavigate, wsMode);
                        para.Inlines.Add(it);
                        return;
                    }
            }

            // Fallback for unrecognized inline nodes: append text content
            var fallbackText = TransformWhitespace(GatherText(node) ?? "", wsMode);
            if (!string.IsNullOrWhiteSpace(fallbackText)) para.Inlines.Add(new Run { Text = fallbackText });
        }

        // Overloads to allow building into nested Inline containers (Bold/Italic/Hyperlink/Span)
        private void AppendInline(InlineCollection col, LiteElement node, Uri baseUri, Action<Uri> onNavigate, string wsMode = null)
        {
            var tempPara = new Paragraph();
            AppendInline(tempPara, node, baseUri, onNavigate, wsMode);
            // Move produced inlines into target collection by reparenting (remove before add)
            while (tempPara.Inlines.Count > 0)
            {
                var inline = tempPara.Inlines[0];
                tempPara.Inlines.RemoveAt(0);
                try
                {
                    col.Add(inline);
                }
                catch (Exception)
                {
                    // Some WP8.1 inline types (e.g., certain nested structures) may not be addable here.
                    // Fall back to a plain-text run extracted from the inline tree so we never crash.
                    try
                    {
                        var text = TryInlineToText(inline);
                        if (!string.IsNullOrEmpty(text)) col.Add(new Run { Text = text });
                    }
                    catch { }
                }
            }
        }

        private static string TryInlineToText(Inline inline)
        {
            try
            {
                if (inline == null) return string.Empty;
                var run = inline as Run; if (run != null) return run.Text ?? string.Empty;
                var span = inline as Span;
                if (span != null)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var i in span.Inlines)
                    {
                        var t = TryInlineToText(i); if (!string.IsNullOrEmpty(t)) sb.Append(t);
                    }
                    return sb.ToString();
                }
                var link = inline as Hyperlink;
                if (link != null)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var i in link.Inlines)
                    {
                        var t = TryInlineToText(i); if (!string.IsNullOrEmpty(t)) sb.Append(t);
                    }
                    return sb.ToString();
                }
                var ui = inline as InlineUIContainer;
                if (ui != null)
                {
                    // Best-effort textual placeholder
                    return string.Empty;
                }
                return inline.ToString();
            }
            catch { return string.Empty; }
        }

        private static string NormalizeWhitespaceMode(string ws)
        {
            if (string.IsNullOrWhiteSpace(ws)) return "normal";
            ws = ws.Trim().ToLowerInvariant();
            if (ws == "nowrap" || ws == "pre" || ws == "pre-wrap") return ws;
            return "normal";
        }

        private static string TransformWhitespace(string text, string wsMode)
        {
            text = text ?? string.Empty;
            wsMode = NormalizeWhitespaceMode(wsMode);
            if (wsMode == "pre")
            {
                return ToPre(text);
            }
            if (wsMode == "pre-wrap")
            {
                return ToPreWrap(text);
            }
            // normal/nowrap: collapse
            return CollapseWs(text);
        }

        private static string ToPre(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            s = s.Replace("\t", "    ");
            return s.Replace(' ', '\u00A0');
        }

        private static string ToPreWrap(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            s = s.Replace("\t", "    ");
            var sb = new System.Text.StringBuilder(s.Length * 2);
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ')
                {
                    int j = i;
                    while (j < s.Length && s[j] == ' ') j++;
                    int count = j - i;
                    for (int k = 0; k < count; k++) sb.Append((k % 2 == 0) ? ' ' : '\u00A0');
                    i = j;
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        private static SolidColorBrush TryBuildHoverBrush(SolidColorBrush baseBrush)
        {
            try
            {
                var c = (baseBrush != null) ? baseBrush.Color : Windows.UI.Colors.DodgerBlue;
                byte a = c.A;
                // lighten by 10%
                Func<byte, byte> L = v => (byte)Math.Min(255, (int)(v + (255 - v) * 0.10));
                var hc = Windows.UI.Color.FromArgb(a, L(c.R), L(c.G), L(c.B));
                return new SolidColorBrush(hc);
            }
            catch { return baseBrush; }
        }

        private static void TryAppendSpacingAfter(Paragraph para, CssComputed css)
        {
            try
            {
                if (para == null) return;
                bool needsSpace = false;
                if (css != null && css.Map != null)
                {
                    string mr = null; css.Map.TryGetValue("margin-right", out mr);
                    double v; if (TryPx(mr, out v) && v > 0) needsSpace = true;
                    if (!needsSpace)
                    {
                        string m = null; if (css.Map.TryGetValue("margin", out m) && !string.IsNullOrWhiteSpace(m))
                        {
                            var parts = m.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length == 2) { if (TryPx(parts[1], out v) && v > 0) needsSpace = true; }
                            else if (parts.Length >= 4) { if (TryPx(parts[1], out v) && v > 0) needsSpace = true; }
                        }
                    }
                    if (!needsSpace)
                    {
                        var disp = css.Display ?? (css.Map.ContainsKey("display") ? css.Map["display"] : null);
                        if (!string.IsNullOrWhiteSpace(disp) && disp.Trim().Equals("inline-block", StringComparison.OrdinalIgnoreCase)) needsSpace = true;
                    }
                }
                if (needsSpace)
                {
                    // add a single collapsing space
                    para.Inlines.Add(new Run { Text = " " });
                }
            }
            catch { }
        }

        private static void ApplyInlineTextStyle(TextElement te, CssComputed css)
        {
            if (te == null || css == null) return;
            try
            {
                if (css.Foreground != null) te.Foreground = css.Foreground;
            }
            catch { }
            try
            {
                if (css.FontFamily != null) te.FontFamily = css.FontFamily;
            }
            catch { }
            try
            {
                if (css.FontSize.HasValue && css.FontSize.Value > 0) te.FontSize = css.FontSize.Value;
            }
            catch { }
            try
            {
                if (css.FontStyle.HasValue) te.FontStyle = css.FontStyle.Value;
            }
            catch { }
            try
            {
                if (css.FontWeight.HasValue) te.FontWeight = css.FontWeight.Value;
            }
            catch { }
        }

        // ---------- Flexbox (legacy subset) ----------
        private async Task<FrameworkElement> MakeFlexContainerLegacyAsync(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            // Legacy callers now delegate to the modern renderer to avoid duplicated logic and corruption regressions.
            return await MakeFlexContainerAsync(n, baseUri, onNavigate, js, ct);
        }

        private async Task<FrameworkElement> MakeGridFallbackAsync(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            var css = TryGetCss(n);

            double columnGap = 0, rowGap = 0;
            if (css != null)
            {
                if (css.ColumnGap.HasValue) columnGap = css.ColumnGap.Value;
                if (css.RowGap.HasValue) rowGap = css.RowGap.Value;
                if (css.Gap.HasValue)
                {
                    if (columnGap <= 0) columnGap = css.Gap.Value;
                    if (rowGap <= 0) rowGap = css.Gap.Value;
                }
            }
            if (columnGap <= 0 && rowGap > 0) columnGap = rowGap;
            if (rowGap <= 0 && columnGap > 0) rowGap = columnGap;

            var wrapPanel = new SimpleWrapPanel
            {
                Orientation = Orientation.Horizontal,
                ColumnGap = Math.Max(0, columnGap),
                RowGap = Math.Max(0, rowGap)
            };

            wrapPanel.HorizontalAlignment = HorizontalAlignment.Stretch;

            try
            {
                string justify;
                if (css != null && css.Map != null && css.Map.TryGetValue("justify-content", out justify) && !string.IsNullOrWhiteSpace(justify))
                    wrapPanel.JustifyContent = justify.Trim().ToLowerInvariant();

                string alignContent;
                if (css != null && css.Map != null && css.Map.TryGetValue("align-content", out alignContent) && !string.IsNullOrWhiteSpace(alignContent))
                {
                    wrapPanel.AlignContent = alignContent.Trim().ToLowerInvariant();
                    var ac = wrapPanel.AlignContent;
                    if (ac.Contains("center")) wrapPanel.VerticalAlignment = VerticalAlignment.Center;
                    else if (ac.Contains("flex-end") || ac.Contains("end")) wrapPanel.VerticalAlignment = VerticalAlignment.Bottom;
                    else if (ac.Contains("flex-start") || ac.Contains("start")) wrapPanel.VerticalAlignment = VerticalAlignment.Top;
                    else wrapPanel.VerticalAlignment = VerticalAlignment.Stretch;
                }
            }
            catch { }

            var absoluteItems = new List<Tuple<FrameworkElement, CssComputed>>();
            var children = n.Children ?? new List<LiteElement>();

            double minColumnWidth = ExtractMinColumnWidth(css);
            if (double.IsNaN(minColumnWidth) || minColumnWidth < 0) minColumnWidth = 0;

            foreach (var child in children)
            {
                ct.ThrowIfCancellationRequested();
                var cssChild = TryGetCss(child);
                bool isAbs = cssChild != null && string.Equals(cssChild.Position, "absolute", StringComparison.OrdinalIgnoreCase);
                bool isFixed = cssChild != null && string.Equals(cssChild.Position, "fixed", StringComparison.OrdinalIgnoreCase);
                bool isSticky = cssChild != null && string.Equals(cssChild.Position, "sticky", StringComparison.OrdinalIgnoreCase);

                if (isAbs)
                {
                    var absElt = await RenderNodeAsync(child, baseUri, onNavigate, js, ct);
                    if (absElt != null) absoluteItems.Add(Tuple.Create(absElt, cssChild));
                    continue;
                }
                if (isFixed)
                {
                    var fixedElt = await RenderNodeAsync(child, baseUri, onNavigate, js, ct);
                    if (fixedElt != null) _pendingFixed.Add(System.Tuple.Create(fixedElt, cssChild));
                    continue;
                }
                if (isSticky)
                {
                    var stickyElt = await RenderNodeAsync(child, baseUri, onNavigate, js, ct);
                    if (stickyElt != null)
                    {
                        try { AttachStickyBehavior(stickyElt, cssChild); } catch { }
                    }
                    continue;
                }

                var element = await RenderNodeAsync(child, baseUri, onNavigate, js, ct);
                if (element == null) continue;

                ApplyGridItemSizing(element, cssChild, minColumnWidth, wrapPanel.ColumnGap);

                wrapPanel.Children.Add(element);
            }

            FrameworkElement container = wrapPanel;
            if (absoluteItems.Count > 0)
            {
                var grid = new Grid();
                grid.Children.Add(wrapPanel);
                foreach (var tuple in absoluteItems)
                {
                    var fe = tuple.Item1;
                    grid.Children.Add(fe);
                    try { PositionOnCanvas(fe, tuple.Item2, wrapPanel); } catch { }
                }
                container = grid;
            }

            return container;
        }

        private static void ApplyGridItemSizing(FrameworkElement element, CssComputed css, double minColumnWidth, double columnGap)
        {
            if (element == null) return;

            if (minColumnWidth > 0 && element.MinWidth < minColumnWidth)
            {
                element.MinWidth = minColumnWidth;
            }

            if (css == null || css.Map == null) return;

            try
            {
                string gridColumn;
                if (css.Map.TryGetValue("grid-column", out gridColumn) && !string.IsNullOrWhiteSpace(gridColumn) && minColumnWidth > 0)
                {
                    var match = Regex.Match(gridColumn, @"span\s+(\d+)", RegexOptions.IgnoreCase);
                    if (match.Success)
                    {
                        int span;
                        if (int.TryParse(match.Groups[1].Value, out span) && span > 1)
                        {
                            double width = span * minColumnWidth;
                            if (columnGap > 0) width += (span - 1) * columnGap;
                            if (width > element.MinWidth) element.MinWidth = width;
                        }
                    }
                }
            }
            catch { }
        }

        private static double ExtractMinColumnWidth(CssComputed css)
        {
            if (css == null || css.Map == null) return double.NaN;

            try
            {
                string template;
                if (css.Map.TryGetValue("grid-template-columns", out template))
                {
                    double fromTemplate = ParsePreferredTrackSize(template);
                    if (!double.IsNaN(fromTemplate)) return fromTemplate;
                }

                string auto;
                if (css.Map.TryGetValue("grid-auto-columns", out auto))
                {
                    double px;
                    if (TryPx(auto, out px)) return px;
                }
            }
            catch { }

            return double.NaN;
        }

        private static double ParsePreferredTrackSize(string template)
        {
            if (string.IsNullOrWhiteSpace(template)) return double.NaN;

            try
            {
                var minmax = Regex.Match(template, @"minmax\(\s*([^,]+),", RegexOptions.IgnoreCase);
                if (minmax.Success)
                {
                    double px;
                    if (TryPx(minmax.Groups[1].Value.Trim(), out px)) return px;
                }

                var repeat = Regex.Match(template, @"repeat\(\s*[^,]+,\s*([^\)]+)\)", RegexOptions.IgnoreCase);
                if (repeat.Success)
                {
                    var inner = repeat.Groups[1].Value;
                    double px;
                    if (TryPx(inner.Trim(), out px)) return px;
                    var innerMin = Regex.Match(inner, @"minmax\(\s*([^,]+),", RegexOptions.IgnoreCase);
                    if (innerMin.Success && TryPx(innerMin.Groups[1].Value.Trim(), out px)) return px;
                }

                var simple = Regex.Match(template, @"(?<num>[-+]?[0-9]*\.?[0-9]+(?:px|rem|em)?)", RegexOptions.IgnoreCase);
                if (simple.Success)
                {
                    double px;
                    if (TryPx(simple.Groups["num"].Value, out px)) return px;
                }
            }
            catch { }

            return double.NaN;
        }

        // ---------- Image helpers (no WebView) ----------
        private static readonly string[] _supportedImgMime =
        {
            "image/png","image/jpeg","image/jpg","image/gif","image/svg+xml"
        };

        private static bool IsSupportedImageType(string typeOrUrl)
        {
            if (string.IsNullOrWhiteSpace(typeOrUrl)) return false;

            // MIME?
            if (typeOrUrl.IndexOf("/", StringComparison.Ordinal) > 0)
                return _supportedImgMime.Any(m => typeOrUrl.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0);

            // extension?
            var u = typeOrUrl.ToLowerInvariant();
            return u.EndsWith(".png") || u.EndsWith(".jpg") || u.EndsWith(".jpeg") ||
                   u.EndsWith(".gif") || u.EndsWith(".svg");
        }

        private static string RewriteImageUrlIfNeeded(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return url;

            // twitter/x pattern: ...?format=webp -> ?format=jpg
            if (url.IndexOf("format=webp", StringComparison.OrdinalIgnoreCase) >= 0)
                url = Regex.Replace(url, @"format=webp", "format=jpg", RegexOptions.IgnoreCase);

            // also skip "f=webp" style flags
            url = Regex.Replace(url, @"(\?|&)(f|fmt)=webp", "$1$2=jpg", RegexOptions.IgnoreCase);

            // common extension swap: .webp/.avif -> .png (safer alpha support)
            if (Regex.IsMatch(url, @"\.(webp|avif)(\?.*)?$", RegexOptions.IgnoreCase))
                url = Regex.Replace(url, @"\.(webp|avif)(\?.*)?$", ".png$2", RegexOptions.IgnoreCase);

            return url;
        }

        // support both width (NNw) and density (Nx) descriptors
        private static string PickSrcFromSrcset(string srcset, double deviceWidth, double deviceScale = 1.0)
        {
            if (string.IsNullOrWhiteSpace(srcset)) return null;

            var widthCands = new List<Tuple<string, int>>();
            var dppxCands = new List<Tuple<string, double>>();

            foreach (var part in srcset.Split(','))
            {
                var p = part.Trim();
                if (p.Length == 0) continue;
                var sp = p.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (sp.Length == 0) continue;

                var url = sp[0];
                if (sp.Length >= 2)
                {
                    var d = sp[1].Trim().ToLowerInvariant();
                    int w;
                    double x;
                    if (d.EndsWith("w") && int.TryParse(d.TrimEnd('w'), out w))
                        widthCands.Add(Tuple.Create(url, w));
                    else if (d.EndsWith("x") && double.TryParse(d.TrimEnd('x'), out x))
                        dppxCands.Add(Tuple.Create(url, x));
                    else
                        widthCands.Add(Tuple.Create(url, 0));
                }
                else
                {
                    widthCands.Add(Tuple.Create(url, 0));
                }
            }

            if (dppxCands.Count > 0)
            {
                var bests = dppxCands
                    .OrderBy(c => Math.Abs(c.Item2 - Math.Max(1.0, deviceScale)))
                    .First().Item1;
                return bests;
            }

            if (widthCands.Count == 0) return null;

            int dw = (int)Math.Max(320, deviceWidth <= 0 ? 360 : deviceWidth);
            var sorted = widthCands.OrderBy(c => c.Item2 == 0 ? int.MaxValue : c.Item2).ToList();
            // Prefer the largest candidate up to ~1.5x device width to balance quality
            var limit = (int)Math.Round(dw * Math.Max(1.0, deviceScale) * 1.5);
            Tuple<string,int> best = null;
            foreach (var c in sorted)
            {
                if (c.Item2 == 0) { best = c; continue; }
                if (c.Item2 <= limit) best = c; else break;
            }
            var chosen = (best ?? sorted.Last()).Item1;
            return chosen;
        }
        private Task<FrameworkElement> MakeImageAsync(LiteElement n, Uri baseUri)
            => MakeImageAsync(n, baseUri, System.Threading.CancellationToken.None);
        private async Task<FrameworkElement> MakeImageAsync(LiteElement n, Uri baseUri, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (n == null) return null;

            var candidates = ResolveImageUriCandidates(n, baseUri);
            if (candidates == null || candidates.Count == 0)
            {
                var altOnly = DictGet(n.Attr, "alt");
                if (!string.IsNullOrWhiteSpace(altOnly))
                {
                    var tb = RenderPlainTextBlock(altOnly);
                    if (tb != null) return tb;
                }
                return null;
            }

            double viewport = 0;
            try { viewport = Window.Current.Bounds.Width; } catch { viewport = 0; }
            if (viewport <= 0) viewport = 480;

            var img = new Image
            {
                Stretch = Stretch.Uniform,
                MaxWidth = Math.Max(320, viewport - 24),
                MaxHeight = 540,
                HorizontalAlignment = HorizontalAlignment.Left
            };

            // width/height hints from attributes
            int w = 0, h = 0;
            var wStr = DictGet(n.Attr, "width");
            var hStr = DictGet(n.Attr, "height");
            if (!string.IsNullOrWhiteSpace(wStr)) int.TryParse(wStr, out w);
            if (!string.IsNullOrWhiteSpace(hStr)) int.TryParse(hStr, out h);
            if (w > 0) img.Width = w;
            if (h > 0) img.Height = h;

            var alt = DictGet(n.Attr, "alt");

            Action<string, Uri> log = (prefix, uri) =>
            {
                try
                {
                    var msg = prefix;
                    if (uri != null) msg += " " + uri;
                    System.Diagnostics.Debug.WriteLine(msg);
                    BrowserCore.Engine.ResourceManager.LogSink?.Invoke(msg);
                }
                catch { }
            };

            int current = -1;
            bool switching = false;
            var reqW = (w > 0 ? w : (int)Math.Min(img.MaxWidth, viewport));

            Func<int, Task<bool>> applyCandidateAsync = null;
            applyCandidateAsync = async index =>
            {
                if (index >= candidates.Count) return false;
                current = index;
                var uri = candidates[index];
                if (uri == null) return await applyCandidateAsync(index + 1);

                if (LooksSvg(uri) && SvgType == null)
                {
                    log("[ImgSkipSvg]", uri);
                    return await applyCandidateAsync(index + 1);
                }

                try
                {
                    log("[ImgTry]", uri);
                    var source = await LoadImageSourceAsync(uri, reqW);
                    if (source == null)
                    {
                        log("[ImgTryNull]", uri);
                        return await applyCandidateAsync(index + 1);
                    }

                    try { img.Source = source; } catch { }
                    return true;
                }
                catch (Exception ex)
                {
                    log("[ImgTryError] " + ex.Message, uri);
                    return await applyCandidateAsync(index + 1);
                }
            };

            img.ImageOpened += (s, e) =>
            {
                Uri opened = (current >= 0 && current < candidates.Count) ? candidates[current] : null;
                log("[ImgOpened]", opened);
            };

            img.ImageFailed += async (s, e) =>
            {
                Uri failed = (current >= 0 && current < candidates.Count) ? candidates[current] : null;
                log("[ImgFailed]", failed);
                if (switching) return;
                switching = true;
                try
                {
                    if (!await applyCandidateAsync(current + 1))
                    {
                        log("[ImgFailedAll]", failed);
                        if (!string.IsNullOrWhiteSpace(alt))
                        {
                            try { img.Source = null; } catch { }
                            img.Visibility = Visibility.Collapsed;
                        }
                    }
                }
                finally
                {
                    switching = false;
                }
            };

            if (!await applyCandidateAsync(0))
            {
                if (!string.IsNullOrWhiteSpace(alt))
                {
                    var tbAlt = RenderPlainTextBlock(alt);
                    if (tbAlt != null) return tbAlt;
                }
                return null;
            }

            ApplyComputedStyles(img, n);
            ApplyInlineStyles(img, n);
            return img;
        }

        private async Task<FrameworkElement> MakeVideoAsync(LiteElement n, Uri baseUri, CancellationToken ct)
        {
            Uri src = null;
            string poster = null;
            bool controls = true;
            try
            {
                if (n.Attr != null)
                {
                    string s; if (n.Attr.TryGetValue("src", out s)) src = ResolveUri(baseUri, s);
                    string c; controls = !(n.Attr.TryGetValue("controls", out c) && c == null);
                    string p; if (n.Attr.TryGetValue("poster", out p)) poster = p;
                }
            }
            catch { }

            if (src == null)
            {
                try
                {
                    if (n.Children != null)
                    foreach (var ch in n.Children)
                    {
                        if (string.Equals(ch.Tag, "source", StringComparison.OrdinalIgnoreCase) && ch.Attr != null)
                        {
                            string t = null; ch.Attr.TryGetValue("type", out t);
                            string u = null; ch.Attr.TryGetValue("src", out u);
                            if (string.IsNullOrWhiteSpace(u)) continue;
                            if (string.IsNullOrWhiteSpace(t) || t.IndexOf("mp4", StringComparison.OrdinalIgnoreCase) >= 0)
                            { src = ResolveUri(baseUri, u); break; }
                        }
                    }
                }
                catch { }
            }

            var host = new BrowserCore.Engine.VideoHost();
            host.SetControls(controls);
            if (src != null) host.SetSource(src);

            var wrapped = RendererStyles.WrapWithBoxes(host, TryGetCss(n));
            return wrapped ?? (FrameworkElement)host;
        }

        private async Task<FrameworkElement> RenderPictureAsync(LiteElement picture, Uri baseUri, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (picture == null) return null;

            // Try <source> elements: prefer supported types; pick from srcset with device width
            foreach (var s in picture.Children.Where(c => c.Tag == "source"))
            {
                if (s.Attr == null) continue;

                string type = null; s.Attr.TryGetValue("type", out type);
                string srcset = null; s.Attr.TryGetValue("srcset", out srcset);

                if (!string.IsNullOrWhiteSpace(type) && !IsSupportedImageType(type))
                    continue;

                var candidate = PickSrcFromSrcset(srcset, Window.Current?.Bounds.Width ?? 360.0);
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    candidate = RewriteImageUrlIfNeeded(candidate);
                    var abs = ResolveUri(baseUri, candidate);
                    if (abs != null)
                    {
                        var img = new Image { Stretch = Stretch.Uniform };
                        var src = await LoadImageSourceAsync(abs);
                        if (src != null) { img.Source = src; return ApplyBoxesAndText(img, picture); }
                    }
                }
            }

            // Fallback to inner <img>
            var innerImg = picture.Children.FirstOrDefault(c => c.Tag == "img");
            if (innerImg != null)
                return await MakeImageAsync(innerImg, baseUri, ct);

            // Nothing usable ? keep layout stable
            return ApplyBoxesAndText(new Border { Height = 1, Opacity = 0 }, picture);
        }

        // ---------- Entry point ----------
        // Back-compat: existing signature
        public Task<FrameworkElement> BuildAsync(LiteElement root, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js = null)
            => BuildAsync(root, baseUri, onNavigate, js, CancellationToken.None);

        public async Task<FrameworkElement> BuildAsync(LiteElement root, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            // UI-thread guard: if we're off the UI thread, marshal and re-enter BuildAsync there.
            try
            {
                var disp = UiThreadHelper.TryGetDispatcher();
                if (disp != null && !UiThreadHelper.HasThreadAccess(disp))
                {
                    var tcs = new System.Threading.Tasks.TaskCompletionSource<FrameworkElement>();
                    await UiThreadHelper.RunAsyncAwaitable(disp, Windows.UI.Core.CoreDispatcherPriority.Normal, async () =>
                    {
                        try { var fe = await BuildAsync(root, baseUri, onNavigate, js, ct); tcs.TrySetResult(fe); }
                        catch (Exception ex) { tcs.TrySetException(ex); }
                    });
                    return await tcs.Task;
                }
            }
            catch { }
            ct.ThrowIfCancellationRequested();

            _renderedOneSearchForm = false;
            _baseUriForResources = baseUri;
            // expose computed styles statically for helper lookups (list-style-type bullets)
            try { _computedStylesStatic = this.ComputedStyles; } catch { }

            // Honor <base href>
            var baseTag = root.Descendants().FirstOrDefault(n => n.Tag == "base");
            if (baseTag != null && baseTag.Attr != null)
            {
                string b;
                if (baseTag.Attr.TryGetValue("href", out b))
                {
                    Uri bu;
                    if (Uri.TryCreate(b, UriKind.Absolute, out bu)) baseUri = bu;
                    else if (baseUri != null && Uri.TryCreate(baseUri, b, out bu)) baseUri = bu;
                }
            }

            // <meta http-equiv="refresh">
            var refresh = root.Descendants().FirstOrDefault(n =>
                n.Tag == "meta" && n.Attr != null &&
                n.Attr.ContainsKey("http-equiv") &&
                string.Equals(n.Attr["http-equiv"], "refresh", StringComparison.OrdinalIgnoreCase) &&
                n.Attr.ContainsKey("content"));

            if (refresh != null && onNavigate != null)
            {
                var content = refresh.Attr["content"] ?? "";
                // Common forms: "0; URL=/path" or "0;url('/path')"
                string extracted = null;
                try
                {
                    var m = Regex.Match(content, "url\\s*=\\s*([^;]+)", RegexOptions.IgnoreCase);
                    if (m.Success) extracted = m.Groups[1].Value;
                    if (string.IsNullOrWhiteSpace(extracted))
                    {
                        m = Regex.Match(content, "url\\s*\\(\\s*['\\\"]?([^'\\\")]+)['\\\"]?\\s*\\)", RegexOptions.IgnoreCase);
                        if (m.Success) extracted = m.Groups[1].Value;
                    }
                }
                catch { }

                var part = (extracted ?? string.Empty).Trim().Trim('\'', '"', ' ', ';');
                if (!string.IsNullOrWhiteSpace(part))
                {
                    var target = ResolveUri(baseUri, part);
                    if (target != null)
                    {
                        try
                        {
                            onNavigate(target);
                        }
                        catch { onNavigate(target); }
                        return new StackPanel { Margin = new Thickness(8, 8, 8, 8) };
                    }
                }
            }

            var body = root.Descendants().FirstOrDefault(n => n.Tag == "body") ?? root;

            var panel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(8, 8, 8, 24) };
            try { System.Diagnostics.Debug.WriteLine("[BuildAsync] start nodes=" + (body.Children!=null? body.Children.Count:0)); } catch { }
            if (body.Children != null)
            {
                foreach (var child in body.Children)
                {
                    ct.ThrowIfCancellationRequested();
                    var elt = await RenderNodeAsync(child, baseUri, onNavigate, js, ct);
                    if (elt != null) panel.Children.Add(elt);
                }
            }

            // Apply computed + inline styles to body container
            try
            {
                ApplyComputedStyles(panel, body);
                ApplyInlineStyles(panel, body);
            }
            catch { }

            // Wrap body/html background if present
            FrameworkElement rootVisual = panel;
            try
            {
                Brush bg = null;
                if (ComputedStyles != null)
                {
                    CssComputed cssBody;
                    if (body != null && ComputedStyles.TryGetValue(body, out cssBody) &&
                        cssBody != null && cssBody.Background != null)
                    {
                        bg = cssBody.Background;
                    }
                    else
                    {
                        var bodyKey = ComputedStyles.Keys.FirstOrDefault(k => string.Equals(k.Tag, "body", StringComparison.OrdinalIgnoreCase));
                        if (bodyKey != null && ComputedStyles.TryGetValue(bodyKey, out cssBody) &&
                            cssBody != null && cssBody.Background != null)
                            bg = cssBody.Background;
                        else
                        {
                            var htmlKey = ComputedStyles.Keys.FirstOrDefault(k => string.Equals(k.Tag, "html", StringComparison.OrdinalIgnoreCase));
                            CssComputed cssHtml;
                            if (htmlKey != null && ComputedStyles.TryGetValue(htmlKey, out cssHtml) &&
                                cssHtml != null && cssHtml.Background != null)
                                bg = cssHtml.Background;
                        }
                    }
                }
                if (bg == null)
                {
                    var panelBg = (panel as Panel)?.Background;
                    if (panelBg != null) bg = panelBg;
                }
                if (bg != null)
                {
                    var wrapper = new Border
                    {
                        Background = bg,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Stretch,
                        Padding = panel.Margin
                    };
                    panel.Margin = new Thickness(0, 0, 0, 0);
                    wrapper.Child = panel;
                    rootVisual = wrapper;
                }
            }
            catch { }

            // Synthetic search bar only if there's no visible form and the host is a search engine
            bool hasUsableForm = body.Descendants().Any(d => d.Tag == "form" && !IsHidden(d));
            if (!hasUsableForm && IsSearchHost(baseUri))
            {
                var synthetic = MakeSyntheticSearch(baseUri, onNavigate);
                if (synthetic != null) panel.Children.Add(synthetic);
            }

            // If nothing rendered, show OpenGraph preview (JS-only pages)
            if (panel.Children.Count == 0)
            {
                var og = CreateOpenGraphPreview(root, baseUri, onNavigate);
                if (og != null) panel.Children.Add(og);
            }

            // Wrap with a grid that hosts fixed-position overlays (behind and front)
            try
            {
                var grid = new Grid();
                // Order: behind overlay, main content, front overlay
                _fixedBehind = new Canvas { IsHitTestVisible = false, Background = null };
                _fixedFront = new Canvas { IsHitTestVisible = false, Background = null };
                grid.Children.Add(_fixedBehind);
                grid.Children.Add(rootVisual);
                grid.Children.Add(_fixedFront);
                // add pending fixed items to appropriate overlay based on z-index
                foreach (var kv in _pendingFixed)
                {
                    try
                    {
                        var fe = kv.Item1; var css = kv.Item2;
                        var target = (css != null && css.ZIndex.HasValue && css.ZIndex.Value < 0) ? _fixedBehind : _fixedFront;
                        target.Children.Add(fe);
                        PositionOnCanvas(fe, css, grid);
                    }
                    catch { }
                }
                _pendingFixed.Clear();
                try { System.Diagnostics.Debug.WriteLine("[BuildAsync] done children=" + panel.Children.Count); } catch { }
                return grid;
            }
            catch { return rootVisual; }
        }

        // ---------- Node renderer ----------
        private async Task<FrameworkElement> RenderNodeAsync(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            // Super-early fast-path for pure text nodes
            try {
                if (n != null && n.IsText && !string.IsNullOrWhiteSpace(n.Text))
                {
                    var raw = n.Text ?? string.Empty;
                    var normalized = NormalizeTextNodeContent(raw);
                    if (string.IsNullOrWhiteSpace(normalized)) return null;
                    if (ShouldSuppressTextNode(normalized)) return null;
                    var tb = RenderPlainTextBlock(normalized);
                    if (tb != null) return tb;
                }
            } catch { }

            ct.ThrowIfCancellationRequested();
            if (n == null) return null;

            // Allow <form> through so we can build a fallback even if the site hides it with CSS
            if (IsHidden(n) && n.Tag != "form") return null;

            // Heuristic: skip full-screen consent/cookie overlays that block content
            try
            {
                var css = TryGetCss(n);
                if (css != null && css.Position != null && (string.Equals(css.Position, "fixed", StringComparison.OrdinalIgnoreCase) || string.Equals(css.Position, "absolute", StringComparison.OrdinalIgnoreCase)))
                {
                    double vw = 0, vh = 0; try { vw = Window.Current.Bounds.Width; vh = Window.Current.Bounds.Height; } catch { }
                    double w = css.Width.HasValue ? css.Width.Value : double.NaN;
                    double h = css.Height.HasValue ? css.Height.Value : double.NaN;
                    bool fullWidth = (!double.IsNaN(w) && vw > 0 && w >= vw * 0.8) || (css.Left.HasValue && css.Left.Value <= 0 && css.Right.HasValue && css.Right.Value <= 0);
                    bool fullHeight = (!double.IsNaN(h) && vh > 0 && h >= vh * 0.6) || (css.Top.HasValue && css.Top.Value <= 0 && css.Bottom.HasValue && css.Bottom.Value <= 0);
                    if ((fullWidth && fullHeight))
                    {
                        // Check for consent keywords
                        var txt = (n.CollectText() ?? string.Empty).ToLowerInvariant();
                        if (txt.Contains("cookie") || txt.Contains("consent") || txt.Contains("privacy") || txt.Contains("accept all") || txt.Contains("sign in"))
                            return null;
                    }
                }
            }
            catch { }

            // Skip non-visual tags
            if (!n.IsText && HiddenTags.Contains(n.Tag))
                return null;

            if (n.IsText)
            {
                var t = CollapseWs(n.Text ?? "");
                if (t.Length == 0) return null;
                var tb = new TextBlock { Text = t, TextWrapping = TextWrapping.WrapWholeWords, Margin = new Thickness(0, 4, 0, 4) };
                return Finish(tb, n);
            }

            switch (n.Tag)
            {
                // blockquote handled later via MakeBlockquote
                case "dl":
                    {
                        var list = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 4, 0, 4) };
                        for (int i = 0; i < n.Children.Count; i++)
                        {
                            var ch = n.Children[i];
                            if (!ch.IsText && string.Equals(ch.Tag, "dt", StringComparison.OrdinalIgnoreCase))
                            {
                                var title = new TextBlock { Text = CollapseWs(GatherText(ch) ?? ""), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 2) };
                                list.Children.Add(title);
                            }
                            else if (!ch.IsText && string.Equals(ch.Tag, "dd", StringComparison.OrdinalIgnoreCase))
                            {
                                var sp = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(16, 0, 0, 6) };
                                foreach (var g in ch.Children)
                                {
                                    var elt = await RenderNodeAsync(g, baseUri, onNavigate, js, ct);
                                    if (elt != null) sp.Children.Add(elt);
                                }
                                list.Children.Add(sp);
                            }
                        }
                        return Finish(list, n);
                    }
                case "details":
                    {
                        var elt = await MakeDetailsAsync(n, baseUri, onNavigate, js, ct);
                        return Finish(elt, n);
                    }
                case "summary":
                    {
                        var tb = new TextBlock { Text = CollapseWs(GatherText(n) ?? ""), FontWeight = Windows.UI.Text.FontWeights.SemiBold };
                        return Finish(tb, n);
                    }
                case "progress":
                    {
                        var elt = MakeProgress(n);
                        return Finish(elt, n);
                    }
                case "meter":
                    {
                        var elt = MakeMeter(n);
                        return Finish(elt, n);
                    }

                case "pre":
                    {
                        // Preserve whitespace and newlines (best-effort)
                        var txt = TransformWhitespace(GatherText(n) ?? string.Empty, "pre");
                        var tb = new TextBlock
                        {
                            Text = txt,
                            TextWrapping = TextWrapping.NoWrap,
                            IsTextSelectionEnabled = true,
                            FontFamily = new FontFamily("Consolas, Courier New, monospace"),
                        };
                        var scroller = new ScrollViewer
                        {
                            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                            Content = tb
                        };
                        return Finish(scroller, n);
                    }
                case "h1": return Finish(MakeHeading(n, 28), n);
                case "h2": return Finish(MakeHeading(n, 24), n);
                case "h3": return Finish(MakeHeading(n, 20), n);
                case "h4": return Finish(MakeHeading(n, 18), n);
                case "h5": return Finish(MakeHeading(n, 16), n);
                case "h6": return Finish(MakeHeading(n, 14), n);

                // Treat common blocks similarly
                case "p":
                case "div":
                case "section":
                case "article":
                case "main":
                case "span":
                case "li":
                case "header":
                case "nav":
                case "footer":
                case "address":
                    {
                        // Flex container shortcut
                        var cssSelf = TryGetCss(n);
                        if (IsFlexContainer(cssSelf))
                        {
                            var flex = await MakeFlexContainerAsync(n, baseUri, onNavigate, js, ct);
                            return Finish(flex, n);
                        }
                        else if (IsGridContainer(cssSelf))
                        {
                            var gridWrap = await MakeGridFallbackAsync(n, baseUri, onNavigate, js, ct);
                            return Finish(gridWrap, n);
                        }

                        // Build flow with inline composition (RichTextBlock), inline-block rows and an absolute overlay layer when needed
                        var flowPanel = new StackPanel { Orientation = Orientation.Vertical };
                        var absoluteItems = new List<Tuple<FrameworkElement, CssComputed>>();
                        StackPanel currentInlineRow = null;

                        RichTextBlock inlineRtb = null; // created lazily for consecutive inline content
                        Paragraph currentPara = null;

                        // Determine whitespace mode from CSS (normal, nowrap, pre, pre-wrap)
                        string wsMode = null;
                        try { if (cssSelf != null && cssSelf.Map != null) cssSelf.Map.TryGetValue("white-space", out wsMode); } catch { }
                        wsMode = NormalizeWhitespaceMode(wsMode);

                        Action ensureInline = () =>
                        {
                            if (inlineRtb == null)
                            {
                                inlineRtb = new RichTextBlock { TextWrapping = (wsMode == "nowrap" || wsMode == "pre") ? TextWrapping.NoWrap : TextWrapping.Wrap, IsTextSelectionEnabled = true };
                                currentPara = new Paragraph();
                                inlineRtb.Blocks.Add(currentPara);
                            }
                        };

                        Action flushInline = () =>
                        {
                            if (inlineRtb == null || currentPara == null) return;
                            if (currentPara.Inlines != null && currentPara.Inlines.Count > 0)
                            {
                                var parentCss = cssSelf;
                                if (parentCss != null) RendererStyles.ApplyTextStyle(inlineRtb, parentCss);
                                flowPanel.Children.Add(inlineRtb);
                            }
                            inlineRtb = null; currentPara = null;
                        };

                        if (n.Children != null)
                        foreach (var ch in n.Children)
                        {
                            var cssCh = TryGetCss(ch);
                            bool isAbs = cssCh != null && string.Equals(cssCh.Position, "absolute", StringComparison.OrdinalIgnoreCase);
                            bool isInlineFlex = IsInlineFlex(cssCh);
                            bool isInlineBlock = (cssCh != null && string.Equals(cssCh.Display, "inline-block", StringComparison.OrdinalIgnoreCase)) || isInlineFlex;
                            bool isInline = (cssCh != null && string.Equals(cssCh.Display, "inline", StringComparison.OrdinalIgnoreCase)) || ch.IsText || ch.Tag == "span" || ch.Tag == "a" || ch.Tag == "em" || ch.Tag == "strong" || ch.Tag == "b" || ch.Tag == "i" || ch.Tag == "u" || ch.Tag == "br" || ch.Tag == "small" || ch.Tag == "sup" || ch.Tag == "sub" || ch.Tag == "img" || ch.Tag == "input" || ch.Tag == "button";
                            bool isFixed = cssCh != null && string.Equals(cssCh.Position, "fixed", StringComparison.OrdinalIgnoreCase);
                            bool isSticky = cssCh != null && string.Equals(cssCh.Position, "sticky", StringComparison.OrdinalIgnoreCase);

                            if (isAbs)
                            {
                                flushInline();
                                var eltAbs = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct); if (eltAbs != null) absoluteItems.Add(Tuple.Create(eltAbs, cssCh));
                                continue;
                            }
                            if (isFixed)
                            {
                                flushInline();
                                var eltFixed = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                                if (eltFixed != null)
                                {
                                    _pendingFixed.Add(System.Tuple.Create(eltFixed, cssCh));
                                }
                                continue;
                            }
                            if (isSticky)
                            {
                                flushInline();
                                var eltSticky = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                                if (eltSticky != null)
                                {
                                    try { AttachStickyBehavior(eltSticky, cssCh); } catch { }
                                }
                                continue;
                            }

                            if (isInline)
                            {
                                ensureInline();
                                AppendInline(currentPara, ch, baseUri, onNavigate, wsMode);
                                continue;
                            }

                            // Non-inline: flush inline text, then handle inline-block vs block
                            flushInline();

                            var elt = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                            if (elt == null) continue;

                            if (isInlineBlock)
                            {
                                if (currentInlineRow == null)
                                {
                                    currentInlineRow = new StackPanel { Orientation = Orientation.Horizontal };
                                    flowPanel.Children.Add(currentInlineRow);
                                }
                                currentInlineRow.Children.Add(elt);
                                try { ApplyRelativeOffset(elt, cssCh, currentInlineRow); } catch { }
                            }
                            else
                            {
                                currentInlineRow = null;
                                flowPanel.Children.Add(elt);
                                try { ApplyRelativeOffset(elt, cssCh, flowPanel); } catch { }
                            }
                        }

                        // flush trailing inline
                        flushInline();

                        if (absoluteItems.Count > 0)
                        {
                            var grid = new Grid();
                            grid.Children.Add(flowPanel);
                            var overlay = new Canvas { IsHitTestVisible = false, Background = null };
                            foreach (var it in absoluteItems.OrderBy(t => (t.Item2 != null && t.Item2.ZIndex.HasValue ? t.Item2.ZIndex.Value : 0)))
                            {
                                var fe = it.Item1;
                                var css = it.Item2;
                                overlay.Children.Add(fe);
                                PositionOnCanvas(fe, css, grid);
                            }
                            grid.Children.Add(overlay);
                            return Finish(grid, n);
                        }

                        return Finish(flowPanel, n);
                    }

                case "noscript":
                    {
                        if (Js != null && Js.AllowExternalScripts)
                        {
                            return null; // script-capable mode -> ignore server fallback
                        }
                        // We are a no-JS renderer; show <noscript> contents
                        var panel = new StackPanel();
                        if (n.Children != null)
                        foreach (var ch in n.Children)
                        {
                            var child = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                            if (child != null) panel.Children.Add(child);
                        }
                        return ApplyBoxesAndText(panel, n);
                    }

                case "picture":
                    {
                        var pic = await RenderPictureAsync(n, baseUri, ct);
                        if (pic != null) return ApplyBoxesAndText(pic, n);
                        return ApplyBoxesAndText(new Border { Height = 1, Opacity = 0 }, n);
                    }

                case "ul":
                case "ol":
                    return await MakeListAsync(n, n.Tag == "ol", baseUri, onNavigate, js, ct);

                case "a":
                    return Finish(MakeLink(n, baseUri, onNavigate, js), n);

                case "img":
                    return await MakeImageAsync(n, baseUri, ct);

                case "svg":
                    {
                        var svg = RenderInlineSvg(n);
                        if (svg != null) return Finish(svg, n);
                        goto default;
                    }

                case "iframe":
                    {
                        // Same-origin embed; cross-origin -> preview card fallback
                        Uri src = null;
                        try { if (n.Attr != null && n.Attr.ContainsKey("src")) src = ResolveUri(baseUri, n.Attr["src"]); } catch { }
                        var box = new Border
                        {
                            BorderThickness = new Thickness(1, 1, 1, 1),
                            BorderBrush = new SolidColorBrush(Windows.UI.Colors.LightGray),
                            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(8, 255, 255, 255)),
                            Padding = new Thickness(0, 0, 0, 0),
                            Margin = new Thickness(0, 6, 0, 6)
                        };

                        // Honor width/height attributes as hints
                        try
                        {
                            double w, h;
                            string sw, sh;
                            if (n.Attr != null && n.Attr.TryGetValue("width", out sw) && double.TryParse((sw ?? "").Replace("px", "").Trim(), out w)) box.Width = w;
                            if (n.Attr != null && n.Attr.TryGetValue("height", out sh) && double.TryParse((sh ?? "").Replace("px", "").Trim(), out h)) box.Height = h;
                        }
                        catch { }

                        FrameworkElement child = null;
                        bool sameOrigin = false;
                        try
                        {
                            if (src != null && baseUri != null)
                                sameOrigin = string.Equals(src.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                                             string.Equals(src.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) &&
                                             src.Port == baseUri.Port;
                        }
                        catch { }

                        if (src != null && HtmlLoader != null)
                        {
                            try
                            {
                                var html = await HtmlLoader(src);
                                if (!string.IsNullOrWhiteSpace(html))
                                {
                                    var parser = new HtmlLiteParser(html);
                                    var doc2 = parser.Parse();
                                    if (sameOrigin)
                                    {
                                        // Build a nested subtree (no external CSS recompute here)
                                        var inner = await BuildAsync(doc2, src, onNavigate, js, ct);
                                        child = inner ?? new TextBlock { Text = src.AbsoluteUri, Opacity = 0.7 };
                                    }
                                    else
                                    {
                                        // Cross-origin: show preview card
                                        child = CreateOpenGraphPreview(doc2, src, onNavigate) ?? new TextBlock { Text = src.Host, Opacity = 0.7 };
                                    }
                                }
                            }
                            catch { }
                        }

                        if (child == null)
                        {
                            // Fallback simple button to open target
                            var btn = new Button { Content = src != null ? ("Open " + (src.Host ?? "")) : "Open", HorizontalAlignment = HorizontalAlignment.Left };
                            if (src != null && onNavigate != null) btn.Click += (s, e) => onNavigate(src);
                            child = btn;
                        }

                        // Wrap in scroller to emulate iframe scrolling area
                        var scroller = new ScrollViewer
                        {
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                            Content = child
                        };
                        box.Child = scroller;
                        return Finish(box, n);
                    }

                case "hr":
                    {
                        var line = new Border { Height = 1, Background = new SolidColorBrush(Windows.UI.Colors.Gray), Opacity = 0.4 };
                        return ApplyBoxesAndText(line, n);
                    }

                case "br":
                    return ApplyBoxesAndText(new Border { Height = 8, Opacity = 0 }, n);

                case "table":
                    return await MakeTableAsync(n, baseUri, onNavigate, js, ct);

                case "video":
                    return await MakeVideoAsync(n, baseUri, ct);

                case "thead":
                case "tbody":
                case "tfoot":
                    {
                        var wrap = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 6, 0, 6) };
                        if (n.Children != null)
                        foreach (var tr in n.Children.Where(c => c.Tag == "tr"))
                        {
                            var rowElt = await RenderNodeAsync(tr, baseUri, onNavigate, js, ct);
                            if (rowElt != null) wrap.Children.Add(rowElt);
                        }
                        return Finish(wrap, n);
                    }

                case "tr":
                    {
                        var orphan = new StackPanel { Orientation = Orientation.Horizontal };
                        if (n.Children != null)
                        foreach (var cell in n.Children.Where(c => c.Tag == "td" || c.Tag == "th"))
                        {
                            var cellContent = await RenderNodeAsync(cell, baseUri, onNavigate, js, ct);
                            if (cellContent == null) cellContent = new TextBlock { Text = CollapseWs(GatherText(cell)) };
                            var border = new Border { BorderThickness = new Thickness(0.5), BorderBrush = new SolidColorBrush(Windows.UI.Colors.DimGray), Padding = new Thickness(6, 4, 6, 4), Child = cellContent };
                            orphan.Children.Add(border);
                        }
                        return Finish(orphan, n);
                    }

                case "th":
                case "td":
                    return Finish(MakeParagraph(n), n);

                case "form":
                    {
                        if (IsSearchHost(baseUri) && IsSearchForm(n))
                        {
                            if (_renderedOneSearchForm)
                                return new Border { Height = 0, Opacity = 0 }; // skip duplicates
                            _renderedOneSearchForm = true;
                        }
                        return await MakeFormAsync(n, baseUri, onNavigate, js, ct);
                    }

                case "input":
                case "button":
                case "label":
                case "select":
                case "textarea":
                    return Finish(RenderLooseInput(n), n);

                // emphasizers
                case "strong":
                case "b": return Finish(MakeHeading(n, 16), n);
                case "em":
                case "i":
                    if (IsMaterialIcon(n)) return MakeMaterialIcon(n);
                    return MakeParagraphStyled(n, isItalic: true);
                case "small": return Finish(MakeParagraphStyled(n, sizeOverride: 13), n);
                case "center":
                    {
                        var fe = MakeParagraph(n);
                        var tb = fe as TextBlock; if (tb != null) tb.TextAlignment = TextAlignment.Center;
                        return Finish(fe, n);
                    }
                case "u": return Finish(MakeParagraphStyled(n, isItalic: false), n);
                case "code": return Finish(MakeCodeInline(n), n);
                case "blockquote": return await MakeBlockquote(n, baseUri, onNavigate, js, ct);

                default:
                    {
                        var panel = new StackPanel { Orientation = Orientation.Vertical };
                        if (n.Children != null)
                        foreach (var ch in n.Children)
                        {
                            var elt = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                            if (elt != null) panel.Children.Add(elt);
                        }
                        return Finish(panel, n);
                    }
            }
        }

        // ---------- Streaming build (attach container immediately; add children incrementally) ----------
        public FrameworkElement BuildStreaming(LiteElement root, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js = null, CancellationToken ct = default(CancellationToken), int yieldEvery = 20)
        {
            _renderedOneSearchForm = false;
            _baseUriForResources = baseUri;

            // Resolve <base href>
            try
            {
                var baseTag = root.Descendants().FirstOrDefault(n => n.Tag == "base");
                if (baseTag != null && baseTag.Attr != null)
                {
                    string b; if (baseTag.Attr.TryGetValue("href", out b))
                    {
                        Uri bu; if (Uri.TryCreate(b, UriKind.Absolute, out bu)) baseUri = bu; else if (baseUri != null && Uri.TryCreate(baseUri, b, out bu)) baseUri = bu;
                    }
                }
            }
            catch { }

            var body = root.Descendants().FirstOrDefault(n => n.Tag == "body") ?? root;
            var panel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(8, 8, 8, 24) };

            // Apply computed/inline styles to body container early (background etc.)
            try { ApplyComputedStyles(panel, body); ApplyInlineStyles(panel, body); } catch { }

            FrameworkElement rootVisual = panel;
            try
            {
                // Wrap body/html background if present (same logic as BuildAsync)
                Brush bg = null;
                if (ComputedStyles != null)
                {
                    try
                    {
                        CssComputed cssBody; var bodyKey = body;
                        if (bodyKey != null && ComputedStyles.TryGetValue(bodyKey, out cssBody) && cssBody != null && cssBody.Background != null) bg = cssBody.Background;
                        if (bg == null)
                        {
                            var htmlKey = ComputedStyles.Keys.FirstOrDefault(k => string.Equals(k.Tag, "html", StringComparison.OrdinalIgnoreCase));
                            CssComputed cssHtml; if (htmlKey != null && ComputedStyles.TryGetValue(htmlKey, out cssHtml) && cssHtml != null && cssHtml.Background != null) bg = cssHtml.Background;
                        }
                    }
                    catch { }
                }
                if (bg != null)
                {
                    var wrapper = new Border { Background = bg, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Padding = panel.Margin };
                    panel.Margin = new Thickness(0, 0, 0, 0); wrapper.Child = panel; rootVisual = wrapper;
                }
            }
            catch { }

            // Host overlay for fixed elements; ensure it does not intercept input
            // AFTER (back layer + content + front layer)
            var grid = new Grid();
            if (_fixedBehind == null) _fixedBehind = new Canvas { IsHitTestVisible = false, Background = null };
            if (_fixedFront  == null) _fixedFront  = new Canvas { IsHitTestVisible = false, Background = null };
            grid.Children.Add(_fixedBehind);          // z-layer 0 (behind)
            grid.Children.Add(rootVisual);            // z-layer 1 (content)
            grid.Children.Add(_fixedFront);           // z-layer 2 (in front)


            // Stream building of body children
            int added = 0; int lastFixed = 0;
            Func<Task> stream = async () => // capture UI context; yields keep UI responsive
            {
                foreach (var child in body.Children)
                {
                    if (ct.IsCancellationRequested) break;
                    FrameworkElement elt = null;
                    try { elt = await RenderNodeAsync(child, baseUri, onNavigate, js, ct); } catch { }
                    if (elt != null)
                    {
                        try { panel.Children.Add(elt); } catch { }
                    }
                    // Move any newly queued fixed elements into overlays
                    try
                    {
                        while (lastFixed < _pendingFixed.Count)
                        {
                            var kv = _pendingFixed[lastFixed++];
                            try
                            {
                                var eltFixed = kv.Item1; var cssCh = kv.Item2;
                                var target = (cssCh != null && cssCh.ZIndex.HasValue && cssCh.ZIndex.Value < 0) ? _fixedBehind : _fixedFront;
                                target.Children.Add(eltFixed);
                                PositionOnCanvas(eltFixed, cssCh, grid);
                            }
                            catch { }
                        }
                    }
                    catch { }
                    added++;
                    if (added % Math.Max(1, yieldEvery) == 0)
                    {
                        try { await Task.Yield(); } catch { }
                    }
                }
            };
            try { var _ = stream(); } catch { }
            return grid;
        }

        // ---------- Minimal Flexbox (row/column, grow/shrink, align/justify subset) ----------
        private async Task<FrameworkElement> MakeFlexContainerAsync(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            var cssSelf = TryGetCss(n);
            string dir = "row", justify = "flex-start", align = "stretch", wrap = "nowrap";
            try { string v; if (cssSelf != null && cssSelf.Map != null && cssSelf.Map.TryGetValue("flex-direction", out v)) dir = (v ?? "row").Trim().ToLowerInvariant(); } catch { }
            try { string v; if (cssSelf != null && cssSelf.Map != null && cssSelf.Map.TryGetValue("justify-content", out v)) justify = (v ?? "flex-start").Trim().ToLowerInvariant(); } catch { }
            try { string v; if (cssSelf != null && cssSelf.Map != null && cssSelf.Map.TryGetValue("align-items", out v)) align = (v ?? "stretch").Trim().ToLowerInvariant(); } catch { }
            try { string v; if (cssSelf != null && cssSelf.Map != null && cssSelf.Map.TryGetValue("flex-wrap", out v)) wrap = (v ?? "nowrap").Trim().ToLowerInvariant(); } catch { }

            bool isRow = !string.Equals(dir, "column", StringComparison.OrdinalIgnoreCase);

            // gaps
            double rowGap = 0, colGap = 0;
            if (cssSelf != null)
            {
                if (cssSelf.RowGap.HasValue) rowGap = cssSelf.RowGap.Value;
                if (cssSelf.ColumnGap.HasValue) colGap = cssSelf.ColumnGap.Value;
                if (cssSelf.Gap.HasValue)
                {
                    if (rowGap <= 0) rowGap = cssSelf.Gap.Value;
                    if (colGap <= 0) colGap = cssSelf.Gap.Value;
                }
            }
            if (rowGap <= 0 && colGap > 0) rowGap = colGap;
            if (colGap <= 0 && rowGap > 0) colGap = rowGap;

            // Respect order property to sort items
            var orderedChildren = new List<LiteElement>(n.Children ?? new List<LiteElement>());
            try
            {
                orderedChildren.Sort((a, b) =>
                {
                    try
                    {
                        var ca = TryGetCss(a); var cb = TryGetCss(b);
                        int oa = 0, ob = 0;
                        string ova, ovb;
                        if (ca != null && ca.Map != null && ca.Map.TryGetValue("order", out ova)) int.TryParse((ova ?? "0").Trim(), out oa);
                        if (cb != null && cb.Map != null && cb.Map.TryGetValue("order", out ovb)) int.TryParse((ovb ?? "0").Trim(), out ob);
                        return oa.CompareTo(ob);
                    }
                    catch { return 0; }
                });
            }
            catch { }

            // If no grow specified, fall back to StackPanel for simplicity
            var items = new List<Tuple<FrameworkElement, double /*grow*/, LiteElement /*src*/>>();
            foreach (var ch in orderedChildren)
            {
                ct.ThrowIfCancellationRequested();
                var elt = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                if (elt == null) continue;
                var css = TryGetCss(ch);
                double grow = 0;
                try
                {
                    string fv;
                    if (css != null && css.Map != null)
                    {
                        if (css.Map.TryGetValue("flex-grow", out fv)) double.TryParse(fv, out grow);
                        else if (css.Map.TryGetValue("flex", out fv))
                        {
                            // parse "grow shrink basis" or single number
                            var parts = (fv ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length > 0) double.TryParse(parts[0], out grow);
                        }
                    }
                }
                catch { grow = 0; }
                // flex-basis (px/%)
                try
                {
                    string fb; if (css != null && css.Map != null && css.Map.TryGetValue("flex-basis", out fb) && !string.IsNullOrWhiteSpace(fb))
                    {
                        var b = fb.Trim().ToLowerInvariant();
                        if (b.EndsWith("px"))
                        {
                            double v; if (double.TryParse(b.Substring(0, b.Length - 2), out v)) { if (isRow) elt.Width = v; else elt.Height = v; }
                        }
                        else if (b.EndsWith("%"))
                        {
                            var raw = b; elt.Loaded += (s2, e2) =>
                            {
                                try
                                {
                                    var parent2 = (elt.Parent as FrameworkElement); if (parent2 == null) return;
                                    double pct = 0; double.TryParse(raw.TrimEnd('%'), out pct);
                                    var frac = Math.Max(0, pct) / 100.0;
                                    if (isRow) elt.Width = parent2.ActualWidth * frac; else elt.Height = parent2.ActualHeight * frac;
                                }
                                catch { }
                            };
                        }
                    }
                }
                catch { }

                // align-self overrides
                try
                {
                    string asv; if (css != null && css.Map != null && css.Map.TryGetValue("align-self", out asv) && !string.IsNullOrWhiteSpace(asv))
                    {
                        var v = asv.Trim().ToLowerInvariant();
                        if (isRow)
                        {
                            if (v.Contains("center")) elt.VerticalAlignment = VerticalAlignment.Center;
                            else if (v.Contains("end")) elt.VerticalAlignment = VerticalAlignment.Bottom;
                            else if (v.Contains("stretch")) elt.VerticalAlignment = VerticalAlignment.Stretch;
                            else if (v.Contains("start")) elt.VerticalAlignment = VerticalAlignment.Top;
                        }
                        else
                        {
                            if (v.Contains("center")) elt.HorizontalAlignment = HorizontalAlignment.Center;
                            else if (v.Contains("end")) elt.HorizontalAlignment = HorizontalAlignment.Right;
                            else if (v.Contains("stretch")) elt.HorizontalAlignment = HorizontalAlignment.Stretch;
                            else if (v.Contains("start")) elt.HorizontalAlignment = HorizontalAlignment.Left;
                        }
                    }
                }
                catch { }

                items.Add(Tuple.Create(elt, grow, ch));
            }

            bool anyGrow = items.Any(t => t.Item2 > 0.0);
            if (!anyGrow)
            {
                // If wrapping is requested, use a wrap panel approximation
                if (!string.Equals(wrap, "nowrap", StringComparison.OrdinalIgnoreCase))
                {
                    var wp = new SimpleWrapPanel { Orientation = isRow ? Orientation.Horizontal : Orientation.Vertical };
                    wp.RowGap = rowGap; wp.ColumnGap = colGap; wp.JustifyContent = justify; wp.AlignContent = align;
                    foreach (var it in items) { ApplyFlexChildAlignment(it.Item1, isRow, align); wp.Children.Add(it.Item1); try { var css = TryGetCss(it.Item3); ApplyRelativeOffset(it.Item1, css, wp); } catch { } }
                    // align-content approximation (cross-axis): center/end/stretch -> container alignment
                    if (isRow)
                    {
                        if (align == "center") wp.VerticalAlignment = VerticalAlignment.Center;
                        else if (align == "flex-end" || align == "end") wp.VerticalAlignment = VerticalAlignment.Bottom;
                        else wp.VerticalAlignment = VerticalAlignment.Stretch;
                    }
                    else
                    {
                        if (align == "center") wp.HorizontalAlignment = HorizontalAlignment.Center;
                        else if (align == "flex-end" || align == "end") wp.HorizontalAlignment = HorizontalAlignment.Right;
                        else wp.HorizontalAlignment = HorizontalAlignment.Stretch;
                    }
                    // justify-content space-between/around are hard with wrapping; leave as default
                    return wp;
                }

                // Single line: build using spacers for space-between/around
                if (string.Equals(justify, "space-between", StringComparison.OrdinalIgnoreCase) || string.Equals(justify, "space-around", StringComparison.OrdinalIgnoreCase))
                {
                    return BuildJustifiedLine(items.Select(t => t.Item1).ToList(), isRow, justify, align);
                }

                var sp = new StackPanel { Orientation = isRow ? Orientation.Horizontal : Orientation.Vertical };
                for (int i = 0; i < items.Count; i++)
                {
                    var fe = items[i].Item1; ApplyFlexChildAlignment(fe, isRow, align);
                    // apply gap via margin on the main axis
                    var m = fe.Margin;
                    if (isRow) { if (i < items.Count - 1) m.Right += colGap; }
                    else { if (i < items.Count - 1) m.Bottom += rowGap; }
                    fe.Margin = m; sp.Children.Add(fe);
                    try { var css = TryGetCss(items[i].Item3); ApplyRelativeOffset(fe, css, sp); } catch { }
                }
                ApplyJustify(sp, isRow, justify);
                return sp;
            }

            // Use Grid with star sizing on the primary axis to emulate flex-grow
            var grid = new Grid();
            if (isRow)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var grow = items[i].Item2;
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = grow > 0 ? new GridLength(grow, GridUnitType.Star) : GridLength.Auto });
                }
                for (int i = 0; i < items.Count; i++)
                {
                    var fe = items[i].Item1; ApplyFlexChildAlignment(fe, isRow, align);
                    // gap
                    var m = fe.Margin; if (i < items.Count - 1) m.Right += colGap; fe.Margin = m;
                    Grid.SetColumn(fe, i); grid.Children.Add(fe);
                    try { var css = TryGetCss(items[i].Item3); ApplyRelativeOffset(fe, css, grid); } catch { }
                }
                // Justify: for star sizing, spacing is handled by stars; for non-grow items, approximate via HorizontalAlignment on grid
                ApplyJustify(grid, true, justify);
            }
            else
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var grow = items[i].Item2;
                    grid.RowDefinitions.Add(new RowDefinition { Height = grow > 0 ? new GridLength(grow, GridUnitType.Star) : GridLength.Auto });
                }
                for (int i = 0; i < items.Count; i++)
                {
                    var fe = items[i].Item1; ApplyFlexChildAlignment(fe, isRow, align);
                    var m = fe.Margin; if (i < items.Count - 1) m.Bottom += rowGap; fe.Margin = m;
                    Grid.SetRow(fe, i); grid.Children.Add(fe);
                    try { var css = TryGetCss(items[i].Item3); ApplyRelativeOffset(fe, css, grid); } catch { }
                }
                ApplyJustify(grid, false, justify);
            }
            return grid;
        }

        private static void ApplyFlexChildAlignment(FrameworkElement fe, bool isRow, string align)
        {
            try
            {
                if (isRow)
                {
                    // align-items affects vertical alignment in row direction
                    if (align == "center") fe.VerticalAlignment = VerticalAlignment.Center;
                    else if (align == "flex-start" || align == "start") fe.VerticalAlignment = VerticalAlignment.Top;
                    else if (align == "flex-end" || align == "end") fe.VerticalAlignment = VerticalAlignment.Bottom;
                    else fe.VerticalAlignment = VerticalAlignment.Stretch;
                }
                else
                {
                    if (align == "center") fe.HorizontalAlignment = HorizontalAlignment.Center;
                    else if (align == "flex-start" || align == "start") fe.HorizontalAlignment = HorizontalAlignment.Left;
                    else if (align == "flex-end" || align == "end") fe.HorizontalAlignment = HorizontalAlignment.Right;
                    else fe.HorizontalAlignment = HorizontalAlignment.Stretch;
                }
            }
            catch { }
        }

        private static void ApplyJustify(FrameworkElement cont, bool isRow, string justify)
        {
            try
            {
                // Approximate: map start/center/end to container alignment; space-between/around are not precisely supported
                if (isRow)
                {
                    if (justify == "center") cont.HorizontalAlignment = HorizontalAlignment.Center;
                    else if (justify == "flex-end" || justify == "end") cont.HorizontalAlignment = HorizontalAlignment.Right;
                    else cont.HorizontalAlignment = HorizontalAlignment.Stretch;
                }
                else
                {
                    if (justify == "center") cont.VerticalAlignment = VerticalAlignment.Center;
                    else if (justify == "flex-end" || justify == "end") cont.VerticalAlignment = VerticalAlignment.Bottom;
                    else cont.VerticalAlignment = VerticalAlignment.Stretch;
                }
            }
            catch { }
        }

        private static FrameworkElement BuildJustifiedLine(List<FrameworkElement> elems, bool isRow, string mode, string align)
        {
            try
            {
                var grid = new Grid();
                if (elems == null || elems.Count == 0) return grid;
                if (isRow)
                {
                    bool around = string.Equals(mode, "space-around", StringComparison.OrdinalIgnoreCase);
                    if (around) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    for (int i = 0; i < elems.Count; i++)
                    {
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        if (i < elems.Count - 1) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    }
                    if (around) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    int col = around ? 1 : 0;
                    for (int i = 0; i < elems.Count; i++)
                    {
                        var fe = elems[i]; ApplyFlexChildAlignment(fe, true, align);
                        Grid.SetColumn(fe, col); grid.Children.Add(fe);
                        col += 2; // skip spacer
                    }
                }
                else
                {
                    bool around = string.Equals(mode, "space-around", StringComparison.OrdinalIgnoreCase);
                    if (around) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    for (int i = 0; i < elems.Count; i++)
                    {
                        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                        if (i < elems.Count - 1) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    }
                    if (around) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    int row = around ? 1 : 0;
                    for (int i = 0; i < elems.Count; i++)
                    {
                        var fe = elems[i]; ApplyFlexChildAlignment(fe, false, align);
                        Grid.SetRow(fe, row); grid.Children.Add(fe);
                        row += 2;
                    }
                }
                return grid;
            }
            catch { return new StackPanel { Orientation = isRow ? Orientation.Horizontal : Orientation.Vertical }; }
        }

        // ---------- Simple elements ----------
        private FrameworkElement MakeHeading(LiteElement n, double size)
        {
            var tb = new TextBlock
            {
                TextWrapping = TextWrapping.WrapWholeWords,
                FontWeight = FontWeights.SemiBold,
                FontSize = size,
                Text = CollapseWs(GatherText(n))
            };
            return ApplyBoxesAndText(tb, n);
        }

        private FrameworkElement MakeParagraph(LiteElement n)
        {
            var rtb = new RichTextBlock { TextWrapping = TextWrapping.WrapWholeWords };
            var p = new Paragraph();
            p.Inlines.Add(new Run { Text = CollapseWs(GatherText(n)) });
            rtb.Blocks.Add(p);
            return ApplyBoxesAndText(rtb, n);
        }

        private FrameworkElement MakeParagraphStyled(LiteElement n, bool isItalic = false, double? sizeOverride = null)
        {
            var rtb = new RichTextBlock { TextWrapping = TextWrapping.WrapWholeWords };
            var p = new Paragraph();
            Inline inline;
            if (n.Tag == "u") { var u = new Underline(); u.Inlines.Add(new Run { Text = CollapseWs(GatherText(n)) }); inline = u; }
            else { inline = new Run { Text = CollapseWs(GatherText(n)) }; }
            p.Inlines.Add(inline);
            rtb.Blocks.Add(p);
            if (isItalic) rtb.FontStyle = FontStyle.Italic;
            if (sizeOverride.HasValue) rtb.FontSize = sizeOverride.Value;
            return ApplyBoxesAndText(rtb, n);
        }

        private FrameworkElement MakeCodeInline(LiteElement n)
        {
            var tb = new TextBlock
            {
                TextWrapping = TextWrapping.WrapWholeWords,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 14,
                Text = CollapseWs(GatherText(n))
            };
            var chip = new Border
            {
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(4, 1, 4, 1),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 255, 255, 255)),
                Child = tb
            };
            return ApplyBoxesAndText(chip, n);
        }

        private FrameworkElement MakePre(LiteElement n)
        {
            var raw = n.IsText ? (n.Text ?? "") : GatherText(n);
            raw = WebUtility.HtmlDecode(raw);

            var tb = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 14,
                Text = raw,
                TextWrapping = TextWrapping.NoWrap,
                IsTextSelectionEnabled = true
            };
            var scroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = tb
            };
            var box = new Border
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Windows.UI.Colors.DimGray),
                BorderThickness = new Thickness(0.5),
                Padding = new Thickness(8, 6, 8, 6),
                Child = scroller
            };
            return ApplyBoxesAndText(box, n);
        }

        private async Task<FrameworkElement> MakeListAsync(LiteElement n, bool ordered, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            // Decide rendering mode: inline/horizontal with no bullets vs vertical with bullets
            bool listStyleNone = false;
            bool inlineItems = false;
            try
            {
                var cssUl = TryGetCss(n);
                if (cssUl != null && cssUl.Map != null)
                {
                    string ls; if (cssUl.Map.TryGetValue("list-style", out ls) && !string.IsNullOrWhiteSpace(ls) && ls.ToLowerInvariant().Contains("none")) listStyleNone = true;
                    string lst; if (cssUl.Map.TryGetValue("list-style-type", out lst) && !string.IsNullOrWhiteSpace(lst) && lst.ToLowerInvariant().Contains("none")) listStyleNone = true;
                    string disp; if (cssUl.Map.TryGetValue("display", out disp) && !string.IsNullOrWhiteSpace(disp) && disp.ToLowerInvariant().Contains("flex")) inlineItems = true;
                }
            }
            catch { }

            var liNodes = (n.Children?.Where(c => c.Tag == "li") ?? Enumerable.Empty<LiteElement>()).ToList();
            foreach (var li in liNodes)
            {
                try
                {
                    var cssLi = TryGetCss(li);
                    if (cssLi != null && cssLi.Map != null)
                    {
                        string disp; if (cssLi.Map.TryGetValue("display", out disp) && !string.IsNullOrWhiteSpace(disp))
                        {
                            var d = disp.ToLowerInvariant(); if (d.Contains("inline")) inlineItems = true;
                        }
                        string ls; if (cssLi.Map.TryGetValue("list-style", out ls) && !string.IsNullOrWhiteSpace(ls) && ls.ToLowerInvariant().Contains("none")) listStyleNone = true;
                        string lst; if (cssLi.Map.TryGetValue("list-style-type", out lst) && !string.IsNullOrWhiteSpace(lst) && lst.ToLowerInvariant().Contains("none")) listStyleNone = true;
                    }
                }
                catch { }
            }

            if (inlineItems || listStyleNone)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };
                bool first = true;
                foreach (var li in liNodes)
                {
                    ct.ThrowIfCancellationRequested();
                    var content = await RenderNodeAsync(li, baseUri, onNavigate, js, ct);
                    if (content == null) content = new TextBlock { Text = CollapseWs(GatherText(li)) };
                    if (!first) content.Margin = new Thickness(12, 0, 0, 0);
                    first = false;
                    row.Children.Add(content);
                }
                return Finish(row, n);
            }
            else
            {
                var stack = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 6, 0, 6) };
                int i = 1;
                try { if (ordered && n.Attr != null) { string st; if (n.Attr.TryGetValue("start", out st)) { int si; if (int.TryParse(st, out si) && si > 0) i = si; } } } catch { }
                foreach (var li in liNodes)
                {
                    ct.ThrowIfCancellationRequested();
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
                    try { if (ordered && li != null && li.Attr != null) { string v; if (li.Attr.TryGetValue("value", out v)) { int vi; if (int.TryParse(v, out vi) && vi > 0) i = vi; } } } catch { }
                    var bullet = new TextBlock { Text = (ordered ? (ToOrderedBullet(n, li, i)) : ToUnorderedBullet(n, li)) + " ", Width = 22, HorizontalAlignment = HorizontalAlignment.Left };
                    var content = await RenderNodeAsync(li, baseUri, onNavigate, js, ct);
                    if (content == null) content = new TextBlock { Text = CollapseWs(GatherText(li)) };
                    content.Margin = new Thickness(6, 0, 0, 0);
                    row.Children.Add(bullet);
                    row.Children.Add(content);
                    stack.Children.Add(row);
                    if (ordered) i++;
                }
            return Finish(stack, n);
        }
        }

        private static readonly Brush LinkBrush = new SolidColorBrush(Windows.UI.Colors.DodgerBlue);

    private FrameworkElement MakeLink(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js)
        {
            string text = CollapseWs(GatherText(n));
            string href = null; if (n.Attr != null) n.Attr.TryGetValue("href", out href);
            string id = null; try { if (n.Attr != null) n.Attr.TryGetValue("id", out id); } catch { }
            var abs = ResolveUri(baseUri, href);

            // Google redirector normalization: /url?url=<target> or /url?q=<target>
            try
            {
                if (abs == null && !string.IsNullOrWhiteSpace(href) && baseUri != null)
                {
                    var host = baseUri.Host ?? string.Empty;
                    if (host.IndexOf("google.", StringComparison.OrdinalIgnoreCase) >= 0 && href.StartsWith("/url", StringComparison.OrdinalIgnoreCase))
                    {
                        int qidx = href.IndexOf('?');
                        if (qidx >= 0 && qidx < href.Length - 1)
                        {
                            var query = href.Substring(qidx + 1);
                            string target = null;
                            foreach (var part in query.Split('&'))
                            {
                                var kv = part.Split(new[] { '=' }, 2);
                                if (kv.Length == 2)
                                {
                                    var name = kv[0]; var val = Uri.UnescapeDataString(kv[1]);
                                    if (string.Equals(name, "url", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "q", StringComparison.OrdinalIgnoreCase))
                                    {
                                        target = val; break;
                                    }
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(target))
                            {
                                Uri t;
                                if (Uri.TryCreate(target, UriKind.Absolute, out t)) abs = t;
                                else if (Uri.TryCreate(baseUri, target, out t)) abs = t;
                            }
                        }
                    }
                }
            }
            catch { }

            // Prefer rendering an inline image if the link wraps one (e.g., Google logo)
            FrameworkElement inlineContent = null;
            try
            {
                var imgChild0 = n.Children.FirstOrDefault(c => c.Tag == "img");
                if (imgChild0 != null)
                {
                    var u = ResolveBestImgUri(imgChild0, baseUri);
                    if (u != null)
                    {
                        var img = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
                        // Size hints from attributes or computed CSS
                        try
                        {
                            int iw = 0, ih = 0; string ws = null, hs = null;
                            if (imgChild0.Attr != null)
                            {
                                imgChild0.Attr.TryGetValue("width", out ws);
                                imgChild0.Attr.TryGetValue("height", out hs);
                            }
                            if (!string.IsNullOrWhiteSpace(ws)) int.TryParse(ws, out iw);
                            if (!string.IsNullOrWhiteSpace(hs)) int.TryParse(hs, out ih);
                            if (iw <= 0 || ih <= 0)
                            {
                                CssComputed cssImg = null; if (ComputedStyles != null) ComputedStyles.TryGetValue(imgChild0, out cssImg);
                                if (cssImg != null)
                                {
                                    if (iw <= 0 && cssImg.Width.HasValue) iw = (int)cssImg.Width.Value;
                                    if (ih <= 0 && cssImg.Height.HasValue) ih = (int)cssImg.Height.Value;
                                }
                            }
                            if (iw > 0) img.Width = iw; if (ih > 0) img.Height = ih;
                        }
                        catch { }
                        // Bind source now, then try cookie-aware loader asynchronously for fidelity
                        try { img.Source = new BitmapImage(u); } catch { }
                        var uiImg = img; var reqW = (int)(uiImg.Width > 0 ? uiImg.Width : Window.Current?.Bounds.Width ?? 360.0);
                        // NOTE: async image enhancement removed to keep link image creation strictly synchronous/UI-thread bound.
                        // Future: queue background decode, then dispatcher assign if needed.
                        inlineContent = img;
                    }
                }
            }
            catch { }
            if (inlineContent == null)
            {
                // If anchor has only a CSS background image, synthesize an inline Image so it contributes layout
                try
                {
                    CssComputed cssA = null; if (ComputedStyles != null) ComputedStyles.TryGetValue(n, out cssA);
                    string bgDecl = null;
                    if (cssA != null && cssA.Map != null)
                    {
                        if (!cssA.Map.TryGetValue("background-image", out bgDecl) || string.IsNullOrWhiteSpace(bgDecl))
                            cssA.Map.TryGetValue("background", out bgDecl);
                    }
                    if (!string.IsNullOrWhiteSpace(bgDecl) && bgDecl.IndexOf("url", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var m = System.Text.RegularExpressions.Regex.Match(bgDecl, "url\\(['\"']?(?<u>[^)\"']+)['\"']?\\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (m.Success)
                        {
                            var raw = m.Groups["u"].Value;
                            raw = RewriteImageUrlIfNeeded(raw);
                            var u = ResolveUri(baseUri, raw);
                            if (u != null)
                            {
                                var img = new Image { Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left };
                                try { img.Source = new BitmapImage(u); } catch { }
                                inlineContent = img;
                            }
                        }
                    }
                }
                catch { }

                if (inlineContent == null && string.IsNullOrWhiteSpace(text))
                {
                    var imgChild = n.Children.FirstOrDefault(c => c.Tag == "img" && c.Attr != null && c.Attr.ContainsKey("alt"));
                    if (imgChild != null) text = CollapseWs(imgChild.Attr["alt"] ?? "");
                }
            }
            if (string.IsNullOrWhiteSpace(text) && n.Attr != null)
            {
                string t;
                if (n.Attr.TryGetValue("title", out t) && !string.IsNullOrWhiteSpace(t)) text = t;
                else if (n.Attr.TryGetValue("aria-label", out t) && !string.IsNullOrWhiteSpace(t)) text = t;
            }
            if (string.IsNullOrWhiteSpace(text)) text = string.IsNullOrEmpty(href) ? "(link)" : href;

            var hb = new HyperlinkButton
            {
                Content = (object)inlineContent ?? (object)text,
                Foreground = LinkBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 4),
                Padding = new Thickness(0, 0, 0, 0)
            };
            try { Windows.UI.Xaml.Automation.AutomationProperties.SetName(hb, text); } catch { }
            try { hb.IsTabStop = true; } catch { }
            // Key handling falls through to Click via default behaviors
            ToolTipService.SetToolTip(hb, abs != null ? (object)abs.AbsoluteUri : href);

            // If CSS computed style indicates display:block (or list-item), treat this link as a block
            try
            {
                var css = TryGetCss(n);
                var disp = css != null ? (css.Map != null && css.Map.ContainsKey("display") ? (css.Map["display"] ?? "").ToLowerInvariant() : (css.Display ?? "").ToLowerInvariant()) : string.Empty;
                if (disp.Contains("block") || disp.Contains("list-item"))
                {
                    hb.HorizontalAlignment = HorizontalAlignment.Stretch;
                    hb.Margin = new Thickness(0, 6, 0, 6);
                }
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(href) && href.Trim().StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                abs = null; // strip unsafe javascript: URLs
            }

            // Additional google redirector forms (e.g., /url=/httpservice/retry/enablejs or /url=<absolute>)
            try
            {
                if (abs == null && !string.IsNullOrWhiteSpace(href) && baseUri != null)
                {
                    var host = baseUri.Host ?? string.Empty;
                    var trimmed = href.Trim();
                    if (host.IndexOf("google.", StringComparison.OrdinalIgnoreCase) >= 0 && trimmed.StartsWith("/url=", StringComparison.OrdinalIgnoreCase))
                    {
                        var after = trimmed.Substring(5); // after '/url='
                        // If it looks like an absolute URL, use it; otherwise, ignore (enablejs etc.)
                        Uri t;
                        if (Uri.TryCreate(after, UriKind.Absolute, out t)) abs = t;
                        else if (after.StartsWith("/httpservice/retry/enablejs", StringComparison.OrdinalIgnoreCase)) abs = null; // ignore JS-enabler stubs
                    }
                }
            }
            catch { }

            // Normalize Google redirectors for absolute links too (https://google.com/url?... or /url=...)
            try
            {
                if (abs != null)
                {
                    var host = abs.Host ?? string.Empty;
                    if (host.IndexOf("google.", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var path = abs.AbsolutePath ?? string.Empty;
                        Uri resolvedTarget = null;

                        if (string.Equals(path, "/url", StringComparison.OrdinalIgnoreCase))
                        {
                            var q = (abs.Query ?? string.Empty).TrimStart('?');
                            string target = null;
                            var parts = q.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries);
                            for (int i = 0; i < parts.Length; i++)
                            {
                                var kv = parts[i].Split(new[] { '=' }, 2);
                                if (kv.Length == 2)
                                {
                                    var name = kv[0];
                                    var val = Uri.UnescapeDataString(kv[1] ?? "");
                                    if (string.Equals(name, "url", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "q", StringComparison.OrdinalIgnoreCase))
                                    { target = val; break; }
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(target))
                            {
                                // Ignore JS enabler
                                if (target.StartsWith("/httpservice/retry/enablejs", StringComparison.OrdinalIgnoreCase)) { resolvedTarget = null; }
                                else
                                {
                                    Uri t;
                                    if (Uri.TryCreate(target, UriKind.Absolute, out t)) resolvedTarget = t;
                                    else if (baseUri != null && Uri.TryCreate(baseUri, target, out t)) resolvedTarget = t;
                                }
                            }
                        }
                        else if (path.StartsWith("/url=", StringComparison.OrdinalIgnoreCase))
                        {
                            var target = Uri.UnescapeDataString(path.Substring(5));
                            if (!string.IsNullOrWhiteSpace(target) && !target.StartsWith("/httpservice/retry/enablejs", StringComparison.OrdinalIgnoreCase))
                            {
                                Uri t;
                                if (Uri.TryCreate(target, UriKind.Absolute, out t)) resolvedTarget = t;
                                else if (baseUri != null && Uri.TryCreate(baseUri, target, out t)) resolvedTarget = t;
                            }
                        }

                        if (resolvedTarget != null) abs = resolvedTarget; else if (!string.Equals(path, "/url", StringComparison.OrdinalIgnoreCase) && !path.StartsWith("/url=", StringComparison.OrdinalIgnoreCase)) { /* keep abs */ }
                        else if (resolvedTarget == null) { abs = null; }
                    }
                }
            }
            catch { }

            if (abs != null && onNavigate != null)
                hb.Click += (s, e) =>
                {
                    bool cancel = false;
                    // Inline JS handler may cancel default ("return false;")
                    string onclick;
                    if (n.Attr != null && n.Attr.TryGetValue("onclick", out onclick) && Js != null)
                    {
                        string elId = null; try { if (n.Attr != null) n.Attr.TryGetValue("id", out elId); } catch { }
                        var script = PreprocessInlineHandler(onclick, elId);
                        cancel = Js.RunInline(script, new JsContext { BaseUri = baseUri }, "click", elId);
                    }
                    // Fire addEventListener listeners synchronously to honor preventDefault/stopPropagation
                    bool cancelDom = false;
                    try { if (!string.IsNullOrWhiteSpace(id) && Js != null) cancelDom = Js.RaiseElementEventSync(id, "click"); } catch { cancelDom = false; }
                    if (cancel || cancelDom)
                    {
                        TrySetHandled(e);
                        return;
                    }
                    if (abs != null) onNavigate(abs);
                };

            if (abs != null)
            {
                hb.PointerEntered += (s, e) => { StatusMessage?.Invoke(abs.AbsoluteUri); };
                hb.PointerExited += (s, e) => { StatusMessage?.Invoke(string.Empty); };
                hb.Holding += (s, e) =>
                {
                    if (e.HoldingState == Windows.UI.Input.HoldingState.Started) LinkLongPressed?.Invoke(abs);
                };
            }

            return hb;
        }

        private FrameworkElement RenderLooseInput(LiteElement n)
        {
            string type = null; if (n.Attr != null) n.Attr.TryGetValue("type", out type);
            type = (type ?? "text").ToLowerInvariant();

            if (n.Tag == "textarea")
                return new TextBox { AcceptsReturn = true, Height = 80, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6), Background = new SolidColorBrush(Windows.UI.Colors.White), Foreground = new SolidColorBrush(Windows.UI.Colors.Black), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 220, 220, 220)), Padding = new Thickness(8,4,8,4) };

            if (type == "submit" || n.Tag == "button")
            {
                var btn = new Button { Content = CollapseWs(GatherText(n)).Length > 0 ? CollapseWs(GatherText(n)) : "Submit", Margin = new Thickness(0, 4, 0, 4) };
                // Add click event handling
                btn.Click += (s, e) =>
                {
                    bool cancel = false;
                    try
                    {
                        if (Js != null)
                        {
                            string id = null; try { if (n.Attr != null) n.Attr.TryGetValue("id", out id); } catch { }
                            if (!string.IsNullOrWhiteSpace(id))
                            {
                                cancel = Js.RaiseElementEventSync(id, "click");
                            }
                        }
                    }
                    catch { }
                    if (cancel) { TrySetHandled(e); }
                };
                return btn;
            }

            return new TextBox { Margin = new Thickness(0, 4, 0, 4), Background = new SolidColorBrush(Windows.UI.Colors.White), Foreground = new SolidColorBrush(Windows.UI.Colors.Black), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 220, 220, 220)), Padding = new Thickness(8,4,8,4), Height = 36 };
        }

        private sealed class OptionItem
        {
            public string Text { get; set; }
            public string Value { get; set; }
            public override string ToString() => Text ?? Value ?? "";
        }

        private async Task<FrameworkElement> MakeFormAsync(LiteElement form, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            var panel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 2, 0, 8) };

            var inputsSingle = new Dictionary<string, Control>(StringComparer.OrdinalIgnoreCase);
            var inputsMulti = new Dictionary<string, List<Control>>(StringComparer.OrdinalIgnoreCase);
            var staticInputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string submitText = "Submit";
            var textBoxes = new List<TextBox>();

            // Flatten descendants
            var all = new List<LiteElement>();
            var stack = new Stack<LiteElement>();
            foreach (var ch in form.Children) stack.Push(ch);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                all.Add(cur);
                for (int i = cur.Children.Count - 1; i >= 0; i--) stack.Push(cur.Children[i]);
            }

            foreach (var child in all)
            {
                ct.ThrowIfCancellationRequested();
                if (child.Attr == null) continue;

                // Skip disabled
                if (child.Attr.ContainsKey("disabled")) continue;

                string name;

                if (child.Tag == "input" && child.Attr.TryGetValue("name", out name))
                {
                    string type; child.Attr.TryGetValue("type", out type);
                    type = (type ?? "text").ToLowerInvariant();

                    if (type == "hidden")
                    {
                        string val; child.Attr.TryGetValue("value", out val);
                        staticInputs[name] = val ?? "";
                        continue;
                    }

                    if (type == "checkbox")
                    {
                        var cb = new CheckBox { Margin = new Thickness(0, 4, 0, 4) };
                        string v; child.Attr.TryGetValue("value", out v);
                        cb.Content = CollapseWs(DictGet(child.Attr, "label") ?? child.Text ?? name);
                        panel.Children.Add(cb);
                        if (!inputsMulti.ContainsKey(name)) inputsMulti[name] = new List<Control>();
                        inputsMulti[name].Add(cb);
                        continue;
                    }

                    if (type == "radio")
                    {
                        var rb = new RadioButton { Margin = new Thickness(0, 4, 0, 4), GroupName = name };
                        string v; child.Attr.TryGetValue("value", out v);
                        rb.Content = CollapseWs(DictGet(child.Attr, "label") ?? child.Text ?? (v ?? name));
                        panel.Children.Add(rb);
                        if (!inputsMulti.ContainsKey(name)) inputsMulti[name] = new List<Control>();
                        inputsMulti[name].Add(rb);
                        continue;
                    }

                    if (type == "text" || type == "search" || type == "email" || type == "url" || type == "password")
                    {
                        var tb = new TextBox { Margin = new Thickness(0, 4, 0, 4) };
                        string val; if (child.Attr.TryGetValue("value", out val)) tb.Text = val;
                        panel.Children.Add(tb);
                        inputsSingle[name] = tb;
                        textBoxes.Add(tb);
                        continue;
                    }

                    if (type == "submit")
                    {
                        string value;
                        if (child.Attr.TryGetValue("value", out value) && !string.IsNullOrWhiteSpace(value))
                            submitText = value;
                        continue;
                    }
                }
                else if (child.Tag == "textarea" && child.Attr.TryGetValue("name", out name))
                {
                    var tb = new TextBox { AcceptsReturn = true, Height = 80, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
                    panel.Children.Add(tb);
                    inputsSingle[name] = tb;
                    textBoxes.Add(tb);
                }
                else if (child.Tag == "select" && child.Attr.TryGetValue("name", out name))
                {
                    bool multiple = child.Attr.ContainsKey("multiple");
                    var options = child.Children.Where(c => c.Tag == "option").ToList();

                    if (multiple)
                    {
                        var lb = new ListBox { SelectionMode = SelectionMode.Multiple, Margin = new Thickness(0, 4, 0, 4) };
                        foreach (var opt in options)
                        {
                            var it = new OptionItem
                            {
                                Text = CollapseWs(opt.Text ?? DictGet(opt.Attr, "label") ?? DictGet(opt.Attr, "value")),
                                Value = DictGet(opt.Attr, "value") ?? CollapseWs(opt.Text)
                            };
                            lb.Items.Add(it);
                        }
                        panel.Children.Add(lb);
                        if (!inputsMulti.ContainsKey(name)) inputsMulti[name] = new List<Control>();
                        inputsMulti[name].Add(lb);
                    }
                    else
                    {
                        var combo = new ComboBox { Margin = new Thickness(0, 4, 0, 4) };
                        foreach (var opt in options)
                        {
                            var it = new OptionItem
                            {
                                Text = CollapseWs(opt.Text ?? DictGet(opt.Attr, "label") ?? DictGet(opt.Attr, "value")),
                                Value = DictGet(opt.Attr, "value") ?? CollapseWs(opt.Text)
                            };
                            combo.Items.Add(it);
                        }
                        panel.Children.Add(combo);
                        inputsSingle[name] = combo;
                    }
                }
            }

            if (inputsSingle.Count == 0 && inputsMulti.Count == 0)
            {
                var tb = new TextBox { Margin = new Thickness(0, 4, 0, 4), PlaceholderText = "Search?", Background = new SolidColorBrush(Windows.UI.Colors.White), Foreground = new SolidColorBrush(Windows.UI.Colors.Black), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 220, 220, 220)), Padding = new Thickness(8,4,8,4), Height = 36 };
                panel.Children.Add(tb);
                inputsSingle["q"] = tb;
                submitText = "Search";
                textBoxes.Add(tb);
            }

            var submitBtn = new Button
            {
                Content = submitText,
                Margin = new Thickness(0, 6, 0, 6),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 245, 245)),
                Foreground = new SolidColorBrush(Windows.UI.Colors.Black),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 210, 210, 210)),
                Padding = new Thickness(12, 6, 12, 6),
                MinHeight = 32,
                HorizontalAlignment = HorizontalAlignment.Left
            };

            // Heuristic: widen primary text inputs (search box)
            try
            {
                double vw = 0; try { vw = Window.Current.Bounds.Width; } catch { }
                if (vw <= 0) vw = 360;
                double minSearch = Math.Min(720, Math.Max(220, vw * 0.75));
                double maxSearch = Math.Min(800, Math.Max(minSearch, vw * 0.95));

                // If there is exactly one text box, treat it as the main input
                if (textBoxes.Count == 1)
                {
                    var tb0 = textBoxes[0];
                    if (tb0 != null)
                    {
                        if (double.IsNaN(tb0.Width) || tb0.Width <= 0) tb0.MinWidth = minSearch;
                        tb0.MaxWidth = maxSearch;
                        tb0.HorizontalAlignment = HorizontalAlignment.Left;
                    }
                }
                else
                {
                    foreach (var tbx in textBoxes)
                    {
                        if (tbx == null) continue;
                        if (double.IsNaN(tbx.Width) || tbx.Width <= 0) tbx.MinWidth = Math.Min(560, Math.Max(180, vw * 0.55));
                        tbx.MaxWidth = Math.Min(720, Math.Max(tbx.MinWidth, vw * 0.9));
                        tbx.HorizontalAlignment = HorizontalAlignment.Left;
                    }
                }
            }
            catch { }

            // Focus first textbox if any
            TextBox firstTb = null;
            foreach (var ctrl in inputsSingle.Values) { var tb = ctrl as TextBox; if (tb != null) { firstTb = tb; break; } }
            if (firstTb != null) firstTb.Loaded += (s, e) => firstTb.Focus(FocusState.Programmatic);

            // Submit action
            Action submit = () =>
            {
                // onsubmit JS (may cancel via return false)
                string onsubmit;
                if (form.Attr != null && form.Attr.TryGetValue("onsubmit", out onsubmit) && Js != null)
                {
                    string formId = null; try { if (form.Attr != null) form.Attr.TryGetValue("id", out formId); } catch { }
                    bool cancel = Js.RunInline(onsubmit, new JsContext { BaseUri = baseUri }, "submit", formId);
                    if (cancel) return;
                }
                // Property-based handler (form.onsubmit = function(){...})
                try
                {
                    /* property onsubmit not canceling in JS-0 */
                }
                catch { }

                string action = null; if (form.Attr != null) form.Attr.TryGetValue("action", out action);
                string method = null; if (form.Attr != null) form.Attr.TryGetValue("method", out method);
                method = (method ?? "get").Trim().ToLowerInvariant();

            var qs = new System.Text.StringBuilder();

                Action<string, string> append = (k, v) =>
                {
                    if (qs.Length > 0) qs.Append("&");
                    qs.Append(Uri.EscapeDataString(k)).Append("=").Append(Uri.EscapeDataString(v ?? ""));
                };

                try
                {
                    // Compatibility hint: Google results render better in Basic HTML mode under limited JS engines
                    string host = baseUri != null ? (baseUri.Host ?? "").ToLowerInvariant() : "";
                    if (host.Contains("google."))
                    {
                        append("hl", "en");
                        append("gbv", "1");
                    }
                }
                catch { }

                foreach (var kv in staticInputs) append(kv.Key, kv.Value);

                foreach (var kv in inputsSingle)
                {
                    var ctrl = kv.Value;
                    var tbx = ctrl as TextBox;
                    var combo = ctrl as ComboBox;

                    if (tbx != null) append(kv.Key, tbx.Text ?? "");
                    else if (combo != null)
                    {
                        var it = combo.SelectedItem as OptionItem;
                        append(kv.Key, it?.Value ?? it?.Text ?? "");
                    }
                }

                foreach (var kv in inputsMulti)
                {
                    foreach (var ctrl in kv.Value)
                    {
                        var cb = ctrl as CheckBox;
                        var rb = ctrl as RadioButton;
                        var lb = ctrl as ListBox;

                        if (cb != null)
                        {
                            if (cb.IsChecked == true)
                            {
                                // value attribute if provided, else "on"
                                append(kv.Key, "on");
                            }
                        }
                        else if (rb != null)
                        {
                            if (rb.IsChecked == true)
                            {
                                append(kv.Key, (rb.Content as string) ?? "on");
                            }
                        }
                        else if (lb != null)
                        {
                            foreach (var sel in lb.SelectedItems)
                            {
                                var it = sel as OptionItem;
                                append(kv.Key, it?.Value ?? it?.Text ?? "");
                            }
                        }
                    }
                }

                string forcedAction = null;
                if (string.IsNullOrEmpty(action) && baseUri != null)
                {
                    var host = baseUri.Host.ToLowerInvariant();
                    if (host.Contains("google.")) forcedAction = baseUri.Scheme + "://www.google.com/search";
                    else if (host.Contains("bing.")) forcedAction = baseUri.Scheme + "://www.bing.com/search";
                    else if (host.Contains("duckduckgo.")) forcedAction = baseUri.Scheme + "://duckduckgo.com/";
                }

                Uri target = null;
                string actionOrForced = !string.IsNullOrEmpty(action) ? action : forcedAction;
                if (string.IsNullOrEmpty(actionOrForced)) target = baseUri;
                else
                {
                    Uri abs;
                    if (Uri.TryCreate(actionOrForced, UriKind.Absolute, out abs)) target = abs;
                    else if (baseUri != null && Uri.TryCreate(baseUri, actionOrForced, out abs)) target = abs;
                }
                if (target == null) return;

                if (method == "get")
                {
                    if (onNavigate != null)
                    {
                        string sep = (target.Query != null && target.Query.Length > 0) ? "&" : "?";
                        var nav = new Uri(target.AbsoluteUri + sep + qs.ToString());
                        onNavigate(nav);
                    }
                    return;
                }

                if (method == "post")
                {
                    if (OnPost != null)
                    {
                        OnPost(target, qs.ToString());
                        return;
                    }
                    // fallback to GET append
                    if (onNavigate != null)
                    {
                        string sep = (target.Query != null && target.Query.Length > 0) ? "&" : "?";
                        var nav = new Uri(target.AbsoluteUri + sep + qs.ToString());
                        onNavigate(nav);
                    }
                    return;
                }

                // Otherwise, safe GET fallback
                if (onNavigate != null)
                {
                    string sep = (target.Query != null && target.Query.Length > 0) ? "&" : "?";
                    var nav = new Uri(target.AbsoluteUri + sep + qs.ToString());
                    onNavigate(nav);
                }
            };

            foreach (var tb in textBoxes)
            {
                tb.KeyDown += (s, e) =>
                {
                    if (!tb.AcceptsReturn && e.Key == Windows.System.VirtualKey.Enter)
                    {
                        TrySetHandled(e);
                        submit();
                    }
                };
            }

            submitBtn.Click += (s, e) =>
            {
                bool cancel = false;
                try
                {
                    if (Js != null)
                    {
                        string id = null; try { if (form.Attr != null) form.Attr.TryGetValue("id", out id); } catch { }
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            cancel = Js.RaiseElementEventSync(id, "click");
                        }
                    }
                }
                catch { }
                if (cancel) { TrySetHandled(e); return; }
                submit();
            };

            panel.Children.Add(submitBtn);

            // Center narrow single-form pages for visibility
            try
            {
                if (textBoxes.Count <= 1 && inputsSingle.Count + inputsMulti.Count <= 2)
                {
                    var wrap = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
                    // Pull content up a bit to reduce empty top area
                    try
                    {
                        if (baseUri != null && (baseUri.Host ?? "").ToLowerInvariant().Contains("google."))
                            wrap.Margin = new Thickness(0, 12, 0, 0);
                        else
                            wrap.Margin = new Thickness(0, 8, 0, 0);
                    }
                    catch { }
                    wrap.Children.Add(panel);
                    return Finish(wrap, form);
                }
            }
            catch { }

            return Finish(panel, form);
        }

        // ---------- Tables ----------
        private sealed class CellPlacement
        {
            public LiteElement Cell;
            public int Row;
            public int Col;
            public int RowSpan = 1;
            public int ColSpan = 1;
        }

        private static int GetIntAttr(LiteElement n, string name, int fallback = 1)
        {
            if (n?.Attr == null) return fallback;
            string v; if (!n.Attr.TryGetValue(name, out v)) return fallback;
            int i; return int.TryParse(v, out i) && i > 0 ? i : fallback;
        }

        private async Task<FrameworkElement> MakeTableAsync(LiteElement table, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            var rows = new List<LiteElement>();
            foreach (var ch in table.Children)
            {
                if (ch.Tag == "tr") rows.Add(ch);
                else if (ch.Tag == "thead" || ch.Tag == "tbody" || ch.Tag == "tfoot")
                {
                    foreach (var tr in ch.Children) if (tr.Tag == "tr") rows.Add(tr);
                }
            }

            if (rows.Count == 0)
            {
                var emptyPanel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 6, 0, 6) };
                foreach (var ch in table.Children)
                {
                    var elt = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                    if (elt != null) emptyPanel.Children.Add(elt);
                }
                return Finish(emptyPanel, table);
            }

            // Compute max columns considering colspan
            int maxCols = 1;
            foreach (var r in rows)
            {
                int sum = 0;
                foreach (var c in r.Children)
                    if (c.Tag == "td" || c.Tag == "th")
                        sum += GetIntAttr(c, "colspan", 1);
                if (sum > maxCols) maxCols = sum;
            }

            // Occupancy grid to place cells with row/col spans
            int rowCount = rows.Count;
            var occ = new bool[rowCount, maxCols];
            var placements = new List<CellPlacement>();

            for (int r = 0; r < rowCount; r++)
            {
                int cIndex = 0;

                foreach (var cell in rows[r].Children.Where(c => c.Tag == "td" || c.Tag == "th"))
                {
                    int colspan = GetIntAttr(cell, "colspan", 1);
                    int rowspan = GetIntAttr(cell, "rowspan", 1);

                    // find first free slot
                    while (cIndex < maxCols && occ[r, cIndex]) cIndex++;
                    if (cIndex >= maxCols) cIndex = maxCols - 1;

                    placements.Add(new CellPlacement
                    {
                        Cell = cell,
                        Row = r,
                        Col = cIndex,
                        RowSpan = Math.Max(1, Math.Min(rowspan, rowCount - r)),
                        ColSpan = Math.Max(1, Math.Min(colspan, maxCols - cIndex))
                    });

                    // mark occupied
                    for (int rr = r; rr < r + rowspan && rr < rowCount; rr++)
                        for (int cc = cIndex; cc < cIndex + colspan && cc < maxCols; cc++)
                            occ[rr, cc] = true;

                    cIndex += colspan;
                }
            }

            // Determine header rows (contiguous from top) by <thead> or all-<th> rows
            int headerRows = 0;
            for (int r = 0; r < rowCount; r++)
            {
                var row = rows[r];
                bool inThead = (row.Parent != null && string.Equals(row.Parent.Tag, "thead", StringComparison.OrdinalIgnoreCase));
                bool allTh = true;
                foreach (var c in row.Children) { if (!(c.Tag == "th")) { allTh = false; break; } }
                if (inThead || allTh) headerRows++;
                else break;
            }

            // Build header/body grids
            var headerGrid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            var bodyGrid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            for (int c = 0; c < maxCols; c++) { headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) }); bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) }); }
            for (int r = 0; r < headerRows; r++) headerGrid.RowDefinitions.Add(new RowDefinition());
            for (int r = 0; r < (rowCount - headerRows); r++) bodyGrid.RowDefinitions.Add(new RowDefinition());

            // Helper to add a cell to a grid
            Func<Grid, int, int, int, int, FrameworkElement, Border> addCell = (g, row, col, rs, cs, content) =>
            {
                var border = new Border
                {
                    BorderBrush = new SolidColorBrush(Windows.UI.Colors.DimGray),
                    BorderThickness = new Thickness(0.5),
                    Padding = new Thickness(6, 4, 6, 4),
                    Child = content
                };
                Grid.SetRow(border, row);
                Grid.SetColumn(border, col);
                if (rs > 1) Grid.SetRowSpan(border, rs);
                if (cs > 1) Grid.SetColumnSpan(border, cs);
                g.Children.Add(border);
                return border;
            };

            foreach (var place in placements)
            {
                ct.ThrowIfCancellationRequested();

                var content = await RenderNodeAsync(place.Cell, baseUri, onNavigate, js, ct);
                if (content == null)
                {
                    content = new TextBlock
                    {
                        Text = CollapseWs(GatherText(place.Cell)),
                        TextWrapping = TextWrapping.WrapWholeWords
                    };
                }

                var tb = content as TextBlock;
                if (place.Cell.Tag == "th" && tb != null) tb.FontWeight = FontWeights.SemiBold;

                if (place.Row < headerRows)
                {
                    // Header cell (clamp row span inside header)
                    int localRow = place.Row;
                    int rs = Math.Min(place.RowSpan, Math.Max(1, headerRows - localRow));
                    var b = addCell(headerGrid, localRow, place.Col, rs, place.ColSpan, content);
                    try { b.Background = new SolidColorBrush(Windows.UI.Colors.LightGray); } catch { }
                }
                else
                {
                    // Body cell (offset rows)
                    int localRow = place.Row - headerRows;
                    int rs = Math.Min(place.RowSpan, Math.Max(1, (rowCount - headerRows) - localRow));
                    addCell(bodyGrid, localRow, place.Col, rs, place.ColSpan, content);
                }
            }

            // Root container with sticky-like header + scrollable body
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(headerGrid, 0);
            root.Children.Add(headerGrid);

            FrameworkElement bodyHost;
            {
                var scroller = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = bodyGrid
                };
                bodyHost = scroller;
            }
            Grid.SetRow(bodyHost, 1);
            root.Children.Add(bodyHost);

            // Synchronize column widths between header and body
            bool syncing = false;
            Action syncCols = () =>
            {
                if (syncing) return;
                syncing = true;
                try
                {
                    for (int i = 0; i < maxCols; i++)
                    {
                        var target = Math.Max(headerGrid.ColumnDefinitions[i].ActualWidth, bodyGrid.ColumnDefinitions[i].ActualWidth);
                        if (double.IsNaN(target) || target <= 0) continue;
                        var hCur = headerGrid.ColumnDefinitions[i].Width;
                        var bCur = bodyGrid.ColumnDefinitions[i].Width;
                        bool changeH = hCur.IsAuto || Math.Abs(hCur.Value - target) > 0.5;
                        bool changeB = bCur.IsAuto || Math.Abs(bCur.Value - target) > 0.5;
                        if (changeH) headerGrid.ColumnDefinitions[i].Width = new GridLength(target);
                        if (changeB) bodyGrid.ColumnDefinitions[i].Width = new GridLength(target);
                    }
                }
                catch { }
                finally { syncing = false; }
            };
            headerGrid.Loaded += (s, e) => { try { syncCols(); } catch { } };
            bodyGrid.Loaded += (s, e) => { try { syncCols(); } catch { } };
            // Reduce risk of layout loops: listen to one SizeChanged and throttle via guard
            bodyGrid.SizeChanged += (s, e) => { try { syncCols(); } catch { } };

            return Finish(root, table);
        }

        // ---------- Blockquote ----------
        private async Task<FrameworkElement> MakeBlockquote(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, CancellationToken ct)
        {
            var stack = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 8, 0, 8) };

            if (n.Children != null)
            foreach (var ch in n.Children)
            {
                ct.ThrowIfCancellationRequested();
                var elt = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                if (elt != null) stack.Children.Add(elt);
            }

            var adorn = new Border
            {
                BorderThickness = new Thickness(0, 0, 0, 0),
                Margin = new Thickness(0, 0, 0, 0),
                Child = stack
            };

            var wrap = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            wrap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            wrap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var bar = new Border { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(80, 180, 180, 180)), Margin = new Thickness(0, 2, 8, 2) };
            Grid.SetColumn(bar, 0);
            Grid.SetColumn(adorn, 1);

            wrap.Children.Add(bar);
            wrap.Children.Add(adorn);

            return Finish(wrap, n);
        }

        // ---------- CSS hookup & wrapping ----------
        private CssComputed TryGetCss(LiteElement n)
        {
            if (ComputedStyles == null || n == null) return null;

            CssComputed css;
            if (ComputedStyles.TryGetValue(n, out css) && css != null) return css;

            try
            {
                var k = ComputedStyles.Keys.FirstOrDefault(k2 => k2 != null &&
                    string.Equals(k2.Tag, n.Tag, StringComparison.OrdinalIgnoreCase));
                if (k != null && ComputedStyles.TryGetValue(k, out css) && css != null) return css;
            }
            catch { }

            return null;
        }

        // Back-compat shim for older call sites that still call ApplyBoxesAndText.
        // It delegates to the newer Finish(...) pipeline so you keep all styling behavior.
        private FrameworkElement ApplyBoxesAndText(FrameworkElement inner, LiteElement n)
        {
            return Finish(inner, n);
        }

        private FrameworkElement Finish(FrameworkElement content, LiteElement n)
        {
            var css = TryGetCss(n);
            if (css != null)
            {
                RendererStyles.ApplyTextStyle(content, css);
                ApplyInlineNonBoxStyles(content, n);
                content = RendererStyles.WrapWithBoxes(content, css);
            }
            else
            {
                // Fallback if no computed CSS available
                ApplyComputedStyles(content, n);
                ApplyInlineStyles(content, n);
                content = ApplyInlineOverflow(content, n);
            }

            try { BrowserCore.Engine.JavaScriptEngine.RegisterDomVisual(n, content); } catch { }

            // Minimal event bridge to JS for elements with explicit id
            string id = null;
            if (Js != null && n?.Attr != null && n.Attr.TryGetValue("id", out id) && !string.IsNullOrWhiteSpace(id))
            {
                // Taps -> "click"
                content.Tapped += (s, e) =>
                {
                    try
                    {
                        var pos = e.GetPosition(content);
                        // Raise synchronously so we can honor preventDefault
                        bool cancel = false;
                        try { cancel = Js.RaiseElementEventSync(id, "click", null, null, pos.X, pos.Y); } catch { cancel = false; }
                        if (cancel) { TrySetHandled(e); return; }
                    }
                    catch { }
                };

                // Text input -> "input"
                var tb = content as TextBox;
                if (tb != null)
                {
                    tb.TextChanged += (s, e) => { try { Js.RaiseElementEvent(id, "input", tb.Text ?? ""); } catch { } };
                    tb.LostFocus += (s, e) => { try { Js.RaiseElementEvent(id, "change", tb.Text ?? ""); } catch { } };
                }

                // Combo / Listbox / CheckBox -> "change"
                var combo = content as ComboBox;
                if (combo != null) combo.SelectionChanged += (s, e) =>
                {
                    try
                    {
                        var it = combo.SelectedItem;
                        string txt = "";
                        var feIt = it as FrameworkElement;
                        if (feIt != null)
                        {
                            var cc = feIt as ContentControl;
                            if (cc != null)
                            {
                                var cs = cc.Content as string;
                                txt = cs ?? (cc.Content != null ? cc.Content.ToString() : "");
                            }
                            else
                            {
                                txt = feIt.ToString();
                            }
                        }
                        else if (it != null)
                        {
                            txt = it.ToString();
                        }
                        Js.RaiseElementEvent(id, "change", txt);
                    }
                    catch { try { Js.RaiseElementEventById(id, "change"); } catch { } }
                };
                var list = content as ListBox;
                if (list != null) list.SelectionChanged += (s, e) =>
                {
                    try
                    {
                        var it = list.SelectedItem;
                        string txt = "";
                        var feIt = it as FrameworkElement;
                        if (feIt != null)
                        {
                            var cc = feIt as ContentControl;
                            if (cc != null)
                            {
                                var cs = cc.Content as string;
                                txt = cs ?? (cc.Content != null ? cc.Content.ToString() : "");
                            }
                            else
                            {
                                txt = feIt.ToString();
                            }
                        }
                        else if (it != null)
                        {
                            txt = it.ToString();
                        }
                        Js.RaiseElementEvent(id, "change", txt);
                    }
                    catch { try { Js.RaiseElementEventById(id, "change"); } catch { } }
                };
                var chk = content as CheckBox;
                if (chk != null) chk.Click += (s, e) => { try { Js.RaiseElementEvent(id, "change", null, chk.IsChecked == true); } catch { try { Js.RaiseElementEventById(id, "change"); } catch { } } };
            }

            // Inline on* attribute handlers (onclick/oninput/onchange)
            if (Js != null && n?.Attr != null)
            {
                string on;
                // onclick -> Tapped/Click
                if (n.Attr.TryGetValue("onclick", out on) && !string.IsNullOrWhiteSpace(on))
                {
                    var btn = content as Button;
                    var hbtn = content as HyperlinkButton;
                    var code = PreprocessInlineHandler(on, id);
                    if (btn != null) btn.Click += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }, "click", id); } catch { } };
                    else if (hbtn != null) hbtn.Click += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }, "click", id); } catch { } };
                    else content.Tapped += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }, "click", id); } catch { } };
                }

                // oninput -> TextChanged for TextBox
                if (n.Attr.TryGetValue("oninput", out on) && !string.IsNullOrWhiteSpace(on))
                {
                    var tb = content as TextBox;
                    var code = PreprocessInlineHandler(on, id);
                    if (tb != null) tb.TextChanged += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }, "input", id); } catch { } };
                }

                // onchange -> LostFocus for TextBox; SelectionChanged for ComboBox/ListBox; Click for CheckBox/Radio
                if (n.Attr.TryGetValue("onchange", out on) && !string.IsNullOrWhiteSpace(on))
                {
                    var code = PreprocessInlineHandler(on, id);
                    var tb = content as TextBox; if (tb != null) tb.LostFocus += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }, "change", id); } catch { } };
                    var combo = content as ComboBox; if (combo != null) combo.SelectionChanged += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }, "change", id); } catch { } };
                    var list = content as ListBox; if (list != null) list.SelectionChanged += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }, "change", id); } catch { } };
                    var chk = content as CheckBox; if (chk != null) chk.Click += (s, e) => { try { Js.RunInline(code, new JsContext { BaseUri = _baseUriForResources }, "change", id); } catch { } };
                }
            }

            return content;
        }

        private static string PreprocessInlineHandler(string code, string id)
        {
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(id)) return code;
            try
            {
                // Replace leading 'this.' tokens with document.getElementById('id').
                return Regex.Replace(code, @"\bthis\.", "document.getElementById('" + id.Replace("'", "\\'") + "').");
            }
            catch { return code; }
        }

        private void ApplyComputedStyles(FrameworkElement fe, LiteElement n)
        {
            if (ComputedStyles == null || n == null) return;
            CssComputed st = null;
            if (!ComputedStyles.TryGetValue(n, out st) || st == null)
            {
                try
                {
                    var byTag = ComputedStyles.Keys.FirstOrDefault(k => k != null && string.Equals(k.Tag, n.Tag, StringComparison.OrdinalIgnoreCase));
                    if (byTag != null) ComputedStyles.TryGetValue(byTag, out st);
                }
                catch { }
                if (st == null) return;
            }

            try
            {
                if (!string.IsNullOrEmpty(st.Display) && string.Equals(st.Display, "none", StringComparison.OrdinalIgnoreCase))
                {
                    fe.Visibility = Visibility.Collapsed;
                    return;
                }
            }
            catch { }

            if (st.Foreground != null)
            {
                var c1 = fe as Control;
                var tb = fe as TextBlock;
                if (c1 != null) c1.Foreground = st.Foreground;
                else if (tb != null) tb.Foreground = st.Foreground;
            }
            if (st.FontSize.HasValue)
            {
                double px = st.FontSize.Value;
                var c2 = fe as Control;
                var tb2 = fe as TextBlock;
                if (c2 != null) c2.FontSize = px;
                else if (tb2 != null) tb2.FontSize = px;
            }
            if (st.FontWeight.HasValue)
            {
                var fw = st.FontWeight.Value;
                var c3 = fe as Control;
                var tb3 = fe as TextBlock;
                if (c3 != null) c3.FontWeight = fw;
                else if (tb3 != null) tb3.FontWeight = fw;
            }
            if (st.TextAlign.HasValue)
            {
                var tb = fe as TextBlock;
                if (tb != null) tb.TextAlignment = st.TextAlign.Value;
            }
            if (st.Background != null)
            {
                var border = fe as Border;
                if (border != null) border.Background = st.Background;
                else if (fe is Panel) ((Panel)fe).Background = st.Background;
            }

            // --- background-image + size/position (best effort) ---
            try
            {
                string bgimgVal = null;
                if (st.Map != null &&
                    (st.Map.TryGetValue("background-image", out bgimgVal) ||
                     (st.Map.TryGetValue("background", out bgimgVal) &&
                      bgimgVal != null &&
                      bgimgVal.IndexOf("url(", StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    var m = Regex.Match(bgimgVal ?? "", @"url\(['""]?(?<u>[^)'""]+)['""]?\)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        var u = RewriteImageUrlIfNeeded(m.Groups["u"].Value);
                        var abs = ResolveUri(_baseUriForResources, u);
                        if (abs != null)
                        {
                            var ib = new ImageBrush { ImageSource = new BitmapImage(abs) };

                            string size, position;
                            if (st.Map.TryGetValue("background-size", out size))
                            {
                                size = (size ?? "").Trim().ToLowerInvariant();
                                ib.Stretch = size == "cover" ? Stretch.UniformToFill :
                                             size == "contain" ? Stretch.Uniform :
                                             Stretch.Fill;
                            }
                            if (st.Map.TryGetValue("background-position", out position))
                            {
                                var pos = (position ?? "").ToLowerInvariant();
                                ib.AlignmentX = pos.Contains("left") ? AlignmentX.Left :
                                                pos.Contains("right") ? AlignmentX.Right : AlignmentX.Center;
                                ib.AlignmentY = pos.Contains("top") ? AlignmentY.Top :
                                                pos.Contains("bottom") ? AlignmentY.Bottom : AlignmentY.Center;
                            }

                            var border = fe as Border;
                            if (border != null) border.Background = ib;
                            else if (fe is Panel) ((Panel)fe).Background = ib;
                        }
                    }
                }
            }
            catch { /* don't let backgrounds break layout */ }

        }

        private static void ApplyInlineNonBoxStyles(FrameworkElement fe, LiteElement n)
        {
            if (n?.Attr == null) return;
            string style;
            if (!n.Attr.TryGetValue("style", out style) || string.IsNullOrWhiteSpace(style)) return;

            var kv = ParseInlineStyle(style);
            foreach (var pair in kv)
            {
                var key = pair.Key;
                var val = pair.Value;

                if (key == "color")
                {
                    var brush = TryBrush(val);
                    var c1 = fe as Control;
                    var tb = fe as TextBlock;
                    if (c1 != null && brush != null) c1.Foreground = brush;
                    else if (tb != null && brush != null) tb.Foreground = brush;
                }
                else if (key == "font-size")
                {
                    double px;
                    if (TryPx(val, out px))
                    {
                        var c2 = fe as Control;
                        var tb2 = fe as TextBlock;
                        if (c2 != null) c2.FontSize = px;
                        else if (tb2 != null) tb2.FontSize = px;
                    }
                }
                else if (key == "font-weight")
                {
                    bool bold = string.Equals((val ?? "").Trim(), "bold", StringComparison.OrdinalIgnoreCase);
                    var c3 = fe as Control;
                    var tb3 = fe as TextBlock;
                    if (c3 != null && bold) c3.FontWeight = FontWeights.Bold;
                    else if (tb3 != null && bold) tb3.FontWeight = FontWeights.Bold;
                }
                else if (key == "font-style")
                {
                    ApplyFontStyle(fe, val);
                }
                else if (key == "text-align")
                {
                    var tb = fe as TextBlock;
                    if (tb != null)
                    {
                        var v = (val ?? "").Trim().ToLowerInvariant();
                        if (v == "center") tb.TextAlignment = TextAlignment.Center;
                        else if (v == "right") tb.TextAlignment = TextAlignment.Right;
                        else if (v == "justify") tb.TextAlignment = TextAlignment.Justify;
                        else tb.TextAlignment = TextAlignment.Left;
                    }
                }
                else if (key == "line-height")
                {
                    var tb = fe as TextBlock;
                    double px;
                    if (tb != null && TryPx(val, out px))
                    {
                        tb.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                        tb.LineHeight = px;
                    }
                }
                else if (key == "text-transform")
                {
                    var tb = fe as TextBlock;
                    if (tb != null)
                    {
                        var v = (val ?? "").Trim().ToLowerInvariant();
                        var t = tb.Text ?? "";
                        if (v == "uppercase") tb.Text = t.ToUpperInvariant();
                        else if (v == "lowercase") tb.Text = t.ToLowerInvariant();
                        else if (v == "capitalize") tb.Text = CapitalizeWords(t);
                    }
                }
                else if (key == "text-decoration")
                {
                    ApplyTextDecorations(fe, val);
                }
                else if (key == "letter-spacing")
                {
                    ApplyLetterSpacing(fe, val);
                }
                else if (key == "opacity")
                {
                    ApplyOpacity(fe, val);
                }
                else if (key == "display")
                {
                    var v = (val ?? "").Trim().ToLowerInvariant();
                    if (v == "none") fe.Visibility = Visibility.Collapsed;
                }
            }
        }

        private static void ApplyInlineStyles(FrameworkElement fe, LiteElement n)
        {
            if (n.Attr == null) return;
            string style;
            if (!n.Attr.TryGetValue("style", out style) || string.IsNullOrWhiteSpace(style)) return;

            var kv = ParseInlineStyle(style);
            foreach (var pair in kv)
            {
                var key = pair.Key;
                var val = pair.Value;

                if (key == "color")
                {
                    var brush = TryBrush(val);
                    var c1 = fe as Control;
                    var tb = fe as TextBlock;
                    if (c1 != null && brush != null) c1.Foreground = brush;
                    else if (tb != null && brush != null) tb.Foreground = brush;
                }
                else if (key == "font-size")
                {
                    double px;
                    if (TryPx(val, out px))
                    {
                        var c2 = fe as Control;
                        var tb2 = fe as TextBlock;
                        if (c2 != null) c2.FontSize = px;
                        else if (tb2 != null) tb2.FontSize = px;
                    }
                }
                else if (key == "font-weight")
                {
                    bool bold = string.Equals((val ?? "").Trim(), "bold", StringComparison.OrdinalIgnoreCase);
                    var c3 = fe as Control;
                    var tb3 = fe as TextBlock;
                    if (c3 != null && bold) c3.FontWeight = FontWeights.Bold;
                    else if (tb3 != null && bold) tb3.FontWeight = FontWeights.Bold;
                }
                else if (key == "font-style")
                {
                    ApplyFontStyle(fe, val);
                }
                else if (key == "margin")
                {
                    Thickness th;
                    if (TryThickness(val, out th)) fe.Margin = th;
                }
                else if (key == "margin-top")
                {
                    double mt;
                    if (TryPx(val, out mt)) fe.Margin = new Thickness(fe.Margin.Left, mt, fe.Margin.Right, fe.Margin.Bottom);
                }
                else if (key == "margin-bottom")
                {
                    double mb;
                    if (TryPx(val, out mb)) fe.Margin = new Thickness(fe.Margin.Left, fe.Margin.Top, fe.Margin.Right, mb);
                }
                else if (key == "margin-left")
                {
                    double ml;
                    if (TryPx(val, out ml)) fe.Margin = new Thickness(ml, fe.Margin.Top, fe.Margin.Right, fe.Margin.Bottom);
                }
                else if (key == "margin-right")
                {
                    double mr;
                    if (TryPx(val, out mr)) fe.Margin = new Thickness(fe.Margin.Left, fe.Margin.Top, mr, fe.Margin.Bottom);
                }
                else if (key == "padding")
                {
                    Thickness th;
                    if (TryThickness(val, out th))
                    {
                        var ctrl = fe as Control;
                        if (ctrl != null) ctrl.Padding = th;
                        else
                        {
                            var border = fe as Border;
                            if (border != null) border.Padding = th;
                        }
                    }
                }
                else if (key == "padding-top")
                {
                    double pt;
                    if (TryPx(val, out pt))
                    {
                        var ctrl = fe as Control;
                        if (ctrl != null)
                        {
                            var pad = ctrl.Padding;
                            ctrl.Padding = new Thickness(pad.Left, pt, pad.Right, pad.Bottom);
                        }
                        else
                        {
                            var border = fe as Border;
                            if (border != null)
                            {
                                var pad = border.Padding;
                                border.Padding = new Thickness(pad.Left, pt, pad.Right, pad.Bottom);
                            }
                        }
                    }
                }
                else if (key == "padding-bottom")
                {
                    double pb;
                    if (TryPx(val, out pb))
                    {
                        var ctrl = fe as Control;
                        if (ctrl != null)
                        {
                            var pad = ctrl.Padding;
                            ctrl.Padding = new Thickness(pad.Left, pad.Top, pad.Right, pb);
                        }
                        else
                        {
                            var border = fe as Border;
                            if (border != null)
                            {
                                var pad = border.Padding;
                                border.Padding = new Thickness(pad.Left, pad.Top, pad.Right, pb);
                            }
                        }
                    }
                }
                else if (key == "padding-left")
                {
                    double pl;
                    if (TryPx(val, out pl))
                    {
                        var ctrl = fe as Control;
                        if (ctrl != null)
                        {
                            var pad = ctrl.Padding;
                            ctrl.Padding = new Thickness(pl, pad.Top, pad.Right, pad.Bottom);
                        }
                        else
                        {
                            var border = fe as Border;
                            if (border != null)
                            {
                                var pad = border.Padding;
                                border.Padding = new Thickness(pl, pad.Top, pad.Right, pad.Bottom);
                            }
                        }
                    }
                }
                else if (key == "padding-right")
                {
                    double pr;
                    if (TryPx(val, out pr))
                    {
                        var ctrl = fe as Control;
                        if (ctrl != null)
                        {
                            var pad = ctrl.Padding;
                            ctrl.Padding = new Thickness(pad.Left, pad.Top, pr, pad.Bottom);
                        }
                        else
                        {
                            var border = fe as Border;
                            if (border != null)
                            {
                                var pad = border.Padding;
                                border.Padding = new Thickness(pad.Left, pad.Top, pr, pad.Bottom);
                            }
                        }
                    }
                }
                else if (key == "text-align")
                {
                    var tb = fe as TextBlock;
                    if (tb != null)
                    {
                        var v = (val ?? "").Trim().ToLowerInvariant();
                        if (v == "center") tb.TextAlignment = TextAlignment.Center;
                        else if (v == "right") tb.TextAlignment = TextAlignment.Right;
                        else if (v == "justify") tb.TextAlignment = TextAlignment.Justify;
                        else tb.TextAlignment = TextAlignment.Left;
                    }
                }
                else if (key == "background" || key == "background-color")
                {
                    var brush = TryBrush(val);
                    var border = fe as Border;
                    if (border != null && brush != null) border.Background = brush;
                    else if (fe is Panel && brush != null) ((Panel)fe).Background = brush;
                }
                else if (key == "line-height")
                {
                    var tb = fe as TextBlock;
                    double px;
                    if (tb != null && TryPx(val, out px)) { tb.LineStackingStrategy = LineStackingStrategy.BlockLineHeight; tb.LineHeight = px; }
                }
                else if (key == "text-transform")
                {
                    var tb = fe as TextBlock;
                    if (tb != null)
                    {
                        var v = (val ?? "").Trim().ToLowerInvariant();
                        var t = tb.Text ?? "";

                        if (v == "uppercase") tb.Text = t.ToUpperInvariant();
                        else if (v == "lowercase") tb.Text = t.ToLowerInvariant();
                        else if (v == "capitalize") tb.Text = CapitalizeWords(t);
                    }
                }
                else if (key == "text-decoration")
                {
                    ApplyTextDecorations(fe, val);
                }
                else if (key == "letter-spacing")
                {
                    ApplyLetterSpacing(fe, val);
                }
                else if (key == "opacity")
                {
                    ApplyOpacity(fe, val);
                }
                else if (key == "display")
                {
                    var v = (val ?? "").Trim().ToLowerInvariant();
                    if (v == "none") fe.Visibility = Visibility.Collapsed;
                }
                else if (key == "border")
                {
                    ApplyBorderShorthand(fe, val);
                }
                else if (key == "border-color")
                {
                    var brush = TryBrush(val);
                    if (brush != null)
                    {
                        var border = fe as Border;
                        if (border != null) border.BorderBrush = brush;
                        var ctrl = fe as Control;
                        if (ctrl != null) ctrl.BorderBrush = brush;
                    }
                }
                else if (key == "border-width")
                {
                    Thickness th;
                    if (TryThickness(val, out th))
                    {
                        var border = fe as Border;
                        if (border != null) border.BorderThickness = th;
                        var ctrl = fe as Control;
                        if (ctrl != null) ctrl.BorderThickness = th;
                    }
                }
                else if (key == "border-style")
                {
                    var v = (val ?? "").Trim().ToLowerInvariant();
                    if (v == "none" || v == "hidden")
                    {
                        var border = fe as Border;
                        if (border != null) border.BorderThickness = new Thickness(0, 0, 0, 0);
                        var ctrl = fe as Control;
                        if (ctrl != null) ctrl.BorderThickness = new Thickness(0, 0, 0, 0);
                    }
                }
                else if (key == "border-radius")
                {
                    var border = fe as Border;
                    if (border != null)
                    {
                        CornerRadius cr;
                        if (TryCornerRadius(val, out cr)) border.CornerRadius = cr;
                    }
                }
                else if (key == "border-top-left-radius")
                {
                    var border = fe as Border;
                    if (border != null)
                    {
                        double px;
                        if (TryPx(val, out px))
                        {
                            var cr = border.CornerRadius;
                            cr.TopLeft = px;
                            border.CornerRadius = cr;
                        }
                    }
                }
                else if (key == "border-top-right-radius")
                {
                    var border = fe as Border;
                    if (border != null)
                    {
                        double px;
                        if (TryPx(val, out px))
                        {
                            var cr = border.CornerRadius;
                            cr.TopRight = px;
                            border.CornerRadius = cr;
                        }
                    }
                }
                else if (key == "border-bottom-right-radius")
                {
                    var border = fe as Border;
                    if (border != null)
                    {
                        double px;
                        if (TryPx(val, out px))
                        {
                            var cr = border.CornerRadius;
                            cr.BottomRight = px;
                            border.CornerRadius = cr;
                        }
                    }
                }
                else if (key == "border-bottom-left-radius")
                {
                    var border = fe as Border;
                    if (border != null)
                    {
                        double px;
                        if (TryPx(val, out px))
                        {
                            var cr = border.CornerRadius;
                            cr.BottomLeft = px;
                            border.CornerRadius = cr;
                        }
                    }
                }
                else if (key == "background-image")
                {
                    var m = Regex.Match(val ?? "", @"url\(['""]?(?<u>[^)'""]+)['""]?\)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        var u = m.Groups["u"].Value;
                        try
                        {
                            Uri absU;
                            if (Uri.TryCreate(u, UriKind.Absolute, out absU))
                            {
                                var ib = new ImageBrush();
                                ib.ImageSource = new BitmapImage(absU);
                                var border = fe as Border;
                                if (border != null) border.Background = ib;
                                else if (fe is Panel) ((Panel)fe).Background = ib;
                            }
                        }
                        catch { }
                    }
                }
            }
        }

        private static FrameworkElement ApplyInlineOverflow(FrameworkElement content, LiteElement n)
        {
            if (content == null || n == null || n.Attr == null) return content;

            string style;
            if (!n.Attr.TryGetValue("style", out style) || string.IsNullOrWhiteSpace(style)) return content;

            var kv = ParseInlineStyle(style);
            string ov, ovx, ovy;
            kv.TryGetValue("overflow", out ov);
            kv.TryGetValue("overflow-x", out ovx);
            kv.TryGetValue("overflow-y", out ovy);

            Func<string, string> normalize = s => string.IsNullOrWhiteSpace(s) ? string.Empty : s.Trim().ToLowerInvariant();

            var overflow = normalize(ov);
            var overflowX = normalize(ovx);
            var overflowY = normalize(ovy);

            bool anyAxisScroll = (overflowX == "auto" || overflowX == "scroll") ||
                                 (overflowY == "auto" || overflowY == "scroll");

            if (overflow == "hidden" || (overflowX == "hidden" && !anyAxisScroll) || (overflowY == "hidden" && !anyAxisScroll))
            {
                Action<FrameworkElement> applyClip = fe =>
                {
                    if (fe == null) return;
                    try
                    {
                        var rect = new Rect(0, 0, fe.ActualWidth, fe.ActualHeight);
                        fe.Clip = new RectangleGeometry { Rect = rect };
                    }
                    catch { }
                };

                var target = content;
                applyClip(target);
                target.SizeChanged += (s, e) => applyClip(s as FrameworkElement);
                return target;
            }
            else if (overflow == "auto" || overflow == "scroll" || anyAxisScroll)
            {
                ScrollViewer scroller;
                var existing = content as ScrollViewer;
                if (existing != null)
                {
                    scroller = existing;
                }
                else
                {
                    scroller = new ScrollViewer { Content = content };
                }

                scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;

                if (!string.IsNullOrEmpty(overflowX))
                {
                    if (overflowX == "hidden") scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                    else if (overflowX == "scroll" || overflowX == "auto") scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                }

                if (!string.IsNullOrEmpty(overflowY))
                {
                    if (overflowY == "hidden") scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                    else if (overflowY == "scroll" || overflowY == "auto") scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                }

                return scroller;
            }

            return content;
        }

        private static bool TryPx(string s, out double px)
        {
            px = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim().ToLowerInvariant();
            if (s.EndsWith("px")) s = s.Substring(0, s.Length - 2);
            double v;
            if (double.TryParse(s, out v)) { px = v; return true; }
            return false;
        }

        private static bool TryThickness(string s, out Thickness th)
        {
            th = new Thickness(0, 0, 0, 0);
            if (string.IsNullOrWhiteSpace(s)) return false;
            var parts = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 1)
            {
                double v; TryPx(parts[0], out v);
                th = new Thickness(v); return true;
            }
            if (parts.Length == 2)
            {
                double y; TryPx(parts[0], out y);
                double x; TryPx(parts[1], out x);
                th = new Thickness(x, y, x, y); return true;
            }
            if (parts.Length == 3)
            {
                double t; TryPx(parts[0], out t);
                double x; TryPx(parts[1], out x);
                double b; TryPx(parts[2], out b);
                th = new Thickness(x, t, x, b); return true;
            }
            if (parts.Length >= 4)
            {
                double top; TryPx(parts[0], out top);
                double right; TryPx(parts[1], out right);
                double bottom; TryPx(parts[2], out bottom);
                double left; TryPx(parts[3], out left);
                th = new Thickness(left, top, right, bottom); return true;
            }
            return false;
        }

        private static bool TryCornerRadius(string s, out CornerRadius cr)
        {
            cr = new CornerRadius(0);
            if (string.IsNullOrWhiteSpace(s)) return false;
            var parts = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;

            double tl;
            if (!TryPx(parts[0], out tl)) return false;

            double tr, br, bl;
            if (parts.Length == 1)
            {
                tr = br = bl = tl;
            }
            else if (parts.Length == 2)
            {
                if (!TryPx(parts[1], out tr)) return false;
                br = tl;
                bl = tr;
            }
            else if (parts.Length == 3)
            {
                if (!TryPx(parts[1], out tr)) return false;
                if (!TryPx(parts[2], out br)) return false;
                bl = tr;
            }
            else
            {
                if (!TryPx(parts[1], out tr)) return false;
                if (!TryPx(parts[2], out br)) return false;
                if (!TryPx(parts[3], out bl)) return false;
            }

            cr = new CornerRadius(tl, tr, br, bl);
            return true;
        }

        private static void ApplyTextDecorations(FrameworkElement fe, string value)
        {
            if (!SupportsTextDecorations || string.IsNullOrWhiteSpace(value)) return;
            var tb = fe as TextBlock;
            if (tb == null) return;

            var tokens = value.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) return;

            bool underline = false;
            bool strike = false;
            bool explicitNone = false;

            foreach (var token in tokens)
            {
                var part = token.Trim().ToLowerInvariant();
                if (part == "none")
                {
                    explicitNone = true;
                    break;
                }
                if (part == "underline") underline = true;
                else if (part == "line-through" || part == "linethrough" || part == "strikethrough") strike = true;
            }

            int decoValue = TextDecorationsValueNone;

            if (explicitNone)
            {
                decoValue = TextDecorationsValueNone;
            }
            else
            {
                if (!underline && !strike) return;
                if (underline) decoValue |= TextDecorationsValueUnderline;
                if (strike) decoValue |= TextDecorationsValueStrikethrough;
            }

            var enumValue = Enum.ToObject(TextDecorationsType, decoValue);
            try { TextBlockTextDecorationsProp?.SetValue(tb, enumValue); } catch { }
        }

        private static void ApplyLetterSpacing(FrameworkElement fe, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;

            double spacingValue;
            double fontSize = 0;

            var tb = fe as TextBlock;
            if (tb != null) fontSize = tb.FontSize;
            var ctrl = fe as Control;
            if (ctrl != null && fontSize <= 0) fontSize = ctrl.FontSize;
            if (fontSize <= 0) fontSize = 14;

            bool handled = false;
            var trimmed = value.Trim().ToLowerInvariant();
            if (TryPx(trimmed, out spacingValue))
            {
                spacingValue = (spacingValue / Math.Max(1, fontSize)) * 1000.0;
                handled = true;
            }
            else if (trimmed.EndsWith("em"))
            {
                double em;
                if (double.TryParse(trimmed.Substring(0, trimmed.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out em))
                {
                    spacingValue = em * 1000.0;
                    handled = true;
                }
            }
            else if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out spacingValue))
            {
                spacingValue = (spacingValue / Math.Max(1, fontSize)) * 1000.0;
                handled = true;
            }

            if (!handled) return;

            var characterSpacing = (int)Math.Round(spacingValue);
            if (tb != null) tb.CharacterSpacing = characterSpacing;
            if (ctrl != null) ctrl.CharacterSpacing = characterSpacing;
        }

        private static void ApplyFontStyle(FrameworkElement fe, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var normalized = value.Trim().ToLowerInvariant();
            var fontStyle = (normalized == "italic" || normalized == "oblique") ? FontStyle.Italic : FontStyle.Normal;

            var ctrl = fe as Control;
            if (ctrl != null) ctrl.FontStyle = fontStyle;
            var tb = fe as TextBlock;
            if (tb != null) tb.FontStyle = fontStyle;
        }

        private static void ApplyOpacity(FrameworkElement fe, string value)
        {
            if (string.IsNullOrWhiteSpace(value) || fe == null) return;
            double parsed;
            if (!double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) return;
            if (parsed < 0) parsed = 0;
            if (parsed > 1) parsed = 1;
            fe.Opacity = parsed;
        }

        private static void ApplyBorderShorthand(FrameworkElement fe, string value)
        {
            if (fe == null || string.IsNullOrWhiteSpace(value)) return;
            var border = fe as Border;
            var ctrl = fe as Control;
            if (border == null && ctrl == null) return;

            double width = double.NaN;
            Brush brush = null;

            var tokens = value.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var raw in tokens)
            {
                var token = raw.Trim();
                if (token.Length == 0) continue;

                double px;
                if (TryPx(token, out px))
                {
                    width = px;
                    continue;
                }

                var lower = token.ToLowerInvariant();
                if (lower == "thin") { width = 1; continue; }
                if (lower == "medium") { width = 2; continue; }
                if (lower == "thick") { width = 3; continue; }
                if (lower == "none" || lower == "hidden") { width = 0; continue; }
                if (lower == "solid" || lower == "dashed" || lower == "dotted" || lower == "double" ||
                    lower == "groove" || lower == "ridge" || lower == "inset" || lower == "outset")
                {
                    continue;
                }

                var candidate = TryBrush(token);
                if (candidate != null) brush = candidate;
            }

            if (!double.IsNaN(width))
            {
                var thickness = new Thickness(width);
                if (border != null) border.BorderThickness = thickness;
                if (ctrl != null) ctrl.BorderThickness = thickness;
            }
            if (brush != null)
            {
                if (border != null) border.BorderBrush = brush;
                if (ctrl != null) ctrl.BorderBrush = brush;
            }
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
                var name = css.ToLowerInvariant();

                // rgb()/rgba() with integer 0-255 or percent
                if (name.StartsWith("rgb(") || name.StartsWith("rgba("))
                {
                    var inside = name.Substring(name.IndexOf('(') + 1).TrimEnd(')');
                    var parts = inside.Split(',');
                    try
                    {
                        int r = 0, g = 0, b = 0; double a = 1.0;
                        if (parts.Length >= 3)
                        {
                            Func<string, int> toByte = (p) =>
                            {
                                p = p.Trim();
                                if (p.EndsWith("%"))
                                {
                                    double pct; if (double.TryParse(p.TrimEnd('%'), out pct))
                                        return (int)Math.Max(0, Math.Min(255, Math.Round(255 * (pct / 100.0))));
                                }
                                int iv; if (int.TryParse(p, out iv)) return Math.Max(0, Math.Min(255, iv));
                                return 0;
                            };
                            r = toByte(parts[0]); g = toByte(parts[1]); b = toByte(parts[2]);
                            if (parts.Length >= 4) double.TryParse(parts[3].Trim(), out a);
                            byte ab = (byte)Math.Max(0, Math.Min(255, (int)(a * 255)));
                            return new SolidColorBrush(Windows.UI.Color.FromArgb(ab, (byte)r, (byte)g, (byte)b));
                        }
                    }
                    catch { }
                }

                if (name == "black") return new SolidColorBrush(Windows.UI.Colors.Black);
                if (name == "white") return new SolidColorBrush(Windows.UI.Colors.White);
                if (name == "gray") return new SolidColorBrush(Windows.UI.Colors.Gray);
                if (name == "red") return new SolidColorBrush(Windows.UI.Colors.Red);
                if (name == "green") return new SolidColorBrush(Windows.UI.Colors.Green);
                if (name == "blue") return new SolidColorBrush(Windows.UI.Colors.Blue);
                if (name == "dodgerblue") return new SolidColorBrush(Windows.UI.Colors.DodgerBlue);
            }
            catch { }
            return null;
        }

        private static Windows.UI.Color FromHex(string hex)
        {
            hex = hex.TrimStart('#');
            if (hex.Length == 3)
            {
                // #rgb
                byte r = Convert.ToByte(new string(hex[0], 2), 16);
                byte g = Convert.ToByte(new string(hex[1], 2), 16);
                byte b = Convert.ToByte(new string(hex[2], 2), 16);
                return Windows.UI.Color.FromArgb(255, r, g, b);
            }
            if (hex.Length == 4)
            {
                // #argb
                byte a = Convert.ToByte(new string(hex[0], 2), 16);
                byte r = Convert.ToByte(new string(hex[1], 2), 16);
                byte g = Convert.ToByte(new string(hex[2], 2), 16);
                byte b = Convert.ToByte(new string(hex[3], 2), 16);
                return Windows.UI.Color.FromArgb(a, r, g, b);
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

        private static Dictionary<string, string> ParseInlineStyle(string style)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var parts = style.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                var kv = part.Split(new[] { ':' }, 2);
                if (kv.Length == 2)
                {
                    var k = kv[0].Trim().ToLowerInvariant();
                    var v = kv[1].Trim();
                    if (!dict.ContainsKey(k)) dict[k] = v;
                }
            }
            return dict;
        }

        // ---------- Visibility / search helpers ----------
        // Debug: allow rendering nodes even if inline CSS hides them
        private static bool DebugShowHidden = true;

        private static bool IsHidden(LiteElement n)
        {
            if (DebugShowHidden) return false;
            if (n == null || n.Attr == null) return false;

            string v;

            if (n.Attr.ContainsKey("hidden")) return true;

            if (n.Attr.TryGetValue("aria-hidden", out v) && v != null &&
                v.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) return true;

            if (n.Attr.TryGetValue("style", out v) && !string.IsNullOrWhiteSpace(v))
            {
                var s = v.ToLowerInvariant();
                if (s.Contains("display:none") || s.Contains("visibility:hidden")) return true;
            }

            return false;
        }

        private static bool IsSearchHost(Uri u)
        {
            if (u == null) return false;
            var h = u.Host.ToLowerInvariant();
            return h.Contains("google.") || h.Contains("bing.") || h.Contains("duckduckgo.");
        }

        private FrameworkElement MakeSyntheticSearch(Uri baseUri, Action<Uri> onNavigate)
        {
            if (baseUri == null || onNavigate == null) return null;

            string endpoint = null;
            var hostName = baseUri.Host.ToLowerInvariant();

            if (hostName.Contains("google.")) endpoint = baseUri.Scheme + "://www.google.com/search";
            else if (hostName.Contains("bing.")) endpoint = baseUri.Scheme + "://www.bing.com/search";
            else if (hostName.Contains("duckduckgo.")) endpoint = baseUri.Scheme + "://duckduckgo.com/";
            else return null;

            // Centered, visible synthetic search box
            var container = new Grid { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 12) };
            var vstack = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Center };
            var caption = new TextBlock { Text = "Basic search (JS disabled)", Opacity = 0.7, Margin = new Thickness(0, 0, 0, 6) };
            vstack.Children.Add(caption);
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            var box = new Border
            {
                Background = new SolidColorBrush(Windows.UI.Colors.White),
                BorderBrush = new SolidColorBrush(Windows.UI.Colors.Gray),
                BorderThickness = new Thickness(2, 2, 2, 2),
                Padding = new Thickness(8, 8, 8, 8),
                Child = panel
            };
            vstack.Children.Add(box);
            container.Children.Add(vstack);

            var tb = new TextBox { Width = 260, Margin = new Thickness(0, 0, 8, 0), PlaceholderText = "Search the web" };
            // Make the input clearly visible even without focus
            try { tb.Background = new SolidColorBrush(Windows.UI.Colors.White); } catch { }
            try { tb.Foreground = new SolidColorBrush(Windows.UI.Colors.Black); } catch { }
            try { tb.BorderBrush = new SolidColorBrush(Windows.UI.Colors.Gray); tb.BorderThickness = new Thickness(1, 1, 1, 1); } catch { }
            try { tb.Height = 36; } catch { }
            // Focus automatically so user sees caret immediately
            tb.Loaded += (s, e) => { try { tb.Focus(Windows.UI.Xaml.FocusState.Programmatic); } catch { } };
            var btn = new Button { Content = "Search", Width = 90, HorizontalAlignment = HorizontalAlignment.Left };

            btn.Click += (s, e) =>
            {
                var q = Uri.EscapeDataString(tb.Text ?? "");
                Uri nav;
                char sep = endpoint.Contains("?") ? '&' : '?';
                if (hostName.Contains("duckduckgo."))
                {
                    nav = new Uri(endpoint + sep + "q=" + q);
                }
                else if (hostName.Contains("google."))
                {
                    nav = new Uri(endpoint + sep + "q=" + q + "&hl=en");
                }
                else
                {
                    nav = new Uri(endpoint + "?q=" + q);
                }
                onNavigate(nav);
            };

            panel.Children.Add(tb);
            panel.Children.Add(btn);
            return container;
        }

        private static bool LooksLikeSearchInput(LiteElement input)
        {
            if (input == null || input.Attr == null || input.Tag != "input") return false;

            string type; input.Attr.TryGetValue("type", out type);
            type = (type ?? "text").Trim().ToLowerInvariant();

            if (!(type == "text" || type == "search" || type == "url" || type == "email" || type == "password"))
                return false;

            string name; input.Attr.TryGetValue("name", out name);
            if (string.IsNullOrWhiteSpace(name)) return false;

            var key = name.Trim().ToLowerInvariant();
            return key == "q" || key == "query" || key == "search" || key == "s" || key == "keywords" || key == "term" || key == "text";
        }

        private static bool IsSearchForm(LiteElement form)
        {
            if (form == null || form.Tag != "form") return false;
            foreach (var d in form.Descendants())
                if (LooksLikeSearchInput(d)) return true;
            return false;
        }

        private bool _renderedOneSearchForm = false;

        // ---------- OpenGraph preview ----------
        private FrameworkElement CreateOpenGraphPreview(LiteElement doc, Uri baseUri, Action<Uri> onNavigate)
        {
            string title = GetMeta(doc, "og:title");
            string desc = GetMeta(doc, "og:description");
            string img = GetMeta(doc, "og:image");
            string url = GetMeta(doc, "og:url");

            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(desc) && string.IsNullOrWhiteSpace(img))
                return null;

            var wrap = new Grid { Margin = new Thickness(8, 12, 8, 12) };
            wrap.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            wrap.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var card = new Border
            {
                Padding = new Thickness(12, 12, 12, 12),
                BorderThickness = new Thickness(1, 1, 1, 1),
                BorderBrush = new SolidColorBrush(Windows.UI.Colors.DimGray),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(12, 255, 255, 255)),
                CornerRadius = new CornerRadius(4)
            };

            var stack = new StackPanel { Orientation = Orientation.Vertical };
            if (!string.IsNullOrWhiteSpace(title))
                stack.Children.Add(new TextBlock { Text = title.Trim(), FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4), TextWrapping = TextWrapping.WrapWholeWords });

            if (!string.IsNullOrWhiteSpace(desc))
                stack.Children.Add(new TextBlock { Text = desc.Trim(), Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.WrapWholeWords });

            if (!string.IsNullOrWhiteSpace(img))
            {
                var u = ResolveUri(baseUri, img);
                var image = new Image { Stretch = Stretch.Uniform, MaxHeight = 280, MaxWidth = 480 };
                if (u != null) image.Source = new BitmapImage(u);
                stack.Children.Add(image);
            }

            if (!string.IsNullOrWhiteSpace(url))
            {
                var abs = ResolveUri(baseUri, url);
                var btn = new Button
                {
                    Content = "Open",
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 8, 0, 0)
                };
                if (abs != null && onNavigate != null)
                    btn.Click += (s, e) => onNavigate(abs);
                stack.Children.Add(btn);
            }

            card.Child = stack;
            Grid.SetRow(card, 0);
            wrap.Children.Add(card);

            var previewMessage = "This page requires JavaScript. Showing preview.";
            if (Js != null && Js.AllowExternalScripts)
            {
                previewMessage = "This page relies on advanced scripting and may not render fully. Showing preview.";
            }

            var lbl = new TextBlock
            {
                Text = previewMessage,
                Margin = new Thickness(0, 8, 0, 0),
                Opacity = 0.7
            };
            Grid.SetRow(lbl, 1);
            wrap.Children.Add(lbl);

            return wrap;
        }

        private static string GetMeta(LiteElement root, string propertyValue)
        {
            try
            {
                var m = root.Descendants().FirstOrDefault(n =>
                    n.Tag == "meta" && n.Attr != null &&
                    ((n.Attr.ContainsKey("property") && string.Equals(n.Attr["property"], propertyValue, StringComparison.OrdinalIgnoreCase)) ||
                     (n.Attr.ContainsKey("name") && string.Equals(n.Attr["name"], propertyValue, StringComparison.OrdinalIgnoreCase)))
                    && n.Attr.ContainsKey("content"));
                if (m != null) return m.Attr["content"];
            }
            catch { }
            return null;
        }

        // ---------- Material Icons ----------
        private static bool IsMaterialIcon(LiteElement n)
        {
            if (n == null || n.Attr == null) return false;
            string cls; if (!n.Attr.TryGetValue("class", out cls) || string.IsNullOrWhiteSpace(cls)) return false;
            return cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                      .Any(c => string.Equals(c, "material-icons", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(c, "material-symbols-outlined", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(c, "material-symbols-rounded", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(c, "material-symbols-sharp", StringComparison.OrdinalIgnoreCase));
        }

        private FrameworkElement MakeMaterialIcon(LiteElement n)
        {
            var name = (CollapseWs(GatherText(n)) ?? "").Trim().ToLowerInvariant();
            string glyph;
            switch (name)
            {
                case "menu": glyph = "\u2261"; break;                 // =
                case "search": glyph = "\uD83D\uDD0D"; break;         // ??
                case "clear":
                case "close": glyph = "\u2715"; break;                 // ?
                case "more_vert": glyph = "\u22EE"; break;            // ?
                case "more_horiz": glyph = "\u22EF"; break;           // ?
                case "chevron_left": glyph = "\u2039"; break;         // ?
                case "chevron_right": glyph = "\u203A"; break;        // ?
                case "arrow_back": glyph = "\u2190"; break;           // ?
                case "arrow_forward": glyph = "\u2192"; break;        // ?
                case "play_arrow": glyph = "\u25B6"; break;           // ?
                case "pause": glyph = "\u275A\u275A"; break;          // ??
                case "home": glyph = "\u2302"; break;                 // ?
                case "share": glyph = "\u21AA"; break;                // ?
                default: glyph = name; break;                          // show token if unknown
            }

            var tb = new TextBlock
            {
                Text = glyph,
                FontSize = 20,
                Margin = new Thickness(0, 2, 0, 2),
                VerticalAlignment = VerticalAlignment.Center
            };
            ApplyComputedStyles(tb, n);
            ApplyInlineStyles(tb, n);
            return tb;
        }

        private static string CapitalizeWords(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var chars = s.ToCharArray();
            bool capNext = true;
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                if (char.IsLetter(c))
                {
                    if (capNext) chars[i] = char.ToUpperInvariant(c);
                    capNext = false;
                }
                else
                {
                    capNext = char.IsWhiteSpace(c) || c == '-' || c == '_' || c == '/';
                }
            }
            return new string(chars);
        }

        // Wrapper: ensure all UI-affinitized image object creation occurs on the UI thread.
        // Root cause of lingering RPC_E_WRONG_THREAD was BitmapImage/SVG ImageSource construction on a background pool.
        // This method now marshals to UI thread if required before creating any XAML-affinitized objects.
        private Task<ImageSource> LoadImageSourceAsync(Uri abs, int decodeWidthHint = 0)
        {
            var disp = UiThreadHelper.TryGetDispatcher();
            if (disp != null && !UiThreadHelper.HasThreadAccess(disp))
            {
                var tcs = new System.Threading.Tasks.TaskCompletionSource<ImageSource>();
                UiThreadHelper.RunAsync(disp, Windows.UI.Core.CoreDispatcherPriority.Low, async () =>
                {
                    try { var r = await LoadImageSourceUiThreadAsync(abs, decodeWidthHint); tcs.TrySetResult(r); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                });
                return tcs.Task;
            }
            // Already on UI thread
            return LoadImageSourceUiThreadAsync(abs, decodeWidthHint);
        }

        // Performs actual image source construction (must run on UI thread).
        private async Task<ImageSource> LoadImageSourceUiThreadAsync(Uri abs, int decodeWidthHint)
        {
            if (abs == null) return null;

            // Try SVG via reflection (no compile-time dependency).
            if (LooksSvg(abs) && SvgType != null)
            {
                try
                {
                    var svg = (ImageSource)Activator.CreateInstance(SvgType);

                    // Prefer cookie-aware stream provided by the host
                    if (ImageLoader != null)
                    {
                        var stream = await ImageLoader(abs);
                        if (stream != null && SvgSetSourceAsync != null)
                        {
                            var op = SvgSetSourceAsync.Invoke(svg, new object[] { stream }) as IAsyncAction;
                            if (op != null)
                            {
                                try { await op.AsTask(); } catch { }
                                return svg;
                            }
                        }
                    }

                    // Fallback: set UriSource property (may not carry cookies)
                    SvgUriSourceProp?.SetValue(svg, abs);
                    return svg;
                }
                catch
                {
                    // Fall through to raster path on any failure
                }
            }

            // Raster path
            try
            {
                // Guard: WP8.1 cannot decode SVG via BitmapImage; skip if no SvgImageSource
                if (LooksSvg(abs) && SvgType == null)
                {
                    return null; // avoid native crash on unsupported format
                }
                var bmp = new BitmapImage();
                if (decodeWidthHint > 0) bmp.DecodePixelWidth = decodeWidthHint;

                if (ImageLoader != null)
                {
                    var s = await ImageLoader(abs);
                    if (s != null) { await bmp.SetSourceAsync(s); return bmp; }
                }

                bmp.UriSource = abs; // last fallback
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        private IReadOnlyList<Uri> ResolveImageUriCandidates(LiteElement n, Uri baseUri)
        {
            var results = new List<Uri>();
            if (n == null) return results;

            string src = null;
            string srcset = null;

            if (n.Attr != null)
            {
                n.Attr.TryGetValue("src", out src);
                if (string.IsNullOrWhiteSpace(src))
                {
                    string v;
                    if (n.Attr.TryGetValue("data-src", out v) && !string.IsNullOrWhiteSpace(v)) src = v;
                    else if (n.Attr.TryGetValue("data-original", out v) && !string.IsNullOrWhiteSpace(v)) src = v;
                    else if (n.Attr.TryGetValue("data-lazy", out v) && !string.IsNullOrWhiteSpace(v)) src = v;
                    else if (n.Attr.TryGetValue("data-src-small", out v) && !string.IsNullOrWhiteSpace(v)) src = v;
                }

                if (!n.Attr.TryGetValue("srcset", out srcset) || string.IsNullOrWhiteSpace(srcset))
                {
                    string ds;
                    if (n.Attr.TryGetValue("data-srcset", out ds) && !string.IsNullOrWhiteSpace(ds))
                        srcset = ds;
                }
            }

            var candidateStrings = new List<string>();

            // gather explicit srcset entries (order preserved)
            if (!string.IsNullOrWhiteSpace(srcset))
            {
                var tokens = new List<string>();
                foreach (var part in srcset.Split(','))
                {
                    var trimmed = part.Trim();
                    if (trimmed.Length == 0) continue;
                    var firstSpace = trimmed.IndexOf(' ');
                    var url = firstSpace >= 0 ? trimmed.Substring(0, firstSpace) : trimmed;
                    if (!string.IsNullOrWhiteSpace(url)) tokens.Add(url);
                }

                var dw = 360.0;
                try { dw = Window.Current?.Bounds.Width ?? 360.0; } catch { }
                var preferred = PickSrcFromSrcset(srcset, dw);
                if (!string.IsNullOrWhiteSpace(preferred)) candidateStrings.Add(preferred);

                foreach (var token in tokens)
                {
                    if (!string.IsNullOrWhiteSpace(token)) candidateStrings.Add(token);
                }
            }

            if (!string.IsNullOrWhiteSpace(src))
                candidateStrings.Add(src);

            var seenStrings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Helper in method scope (C# 6/7 compatible): add candidate URI if valid and not duplicate
            Action<string> tryAdd = candidate =>
            {
                if (string.IsNullOrWhiteSpace(candidate)) return;
                Uri abs = ResolveUri(baseUri, candidate);
                if (abs == null) return;
                var key = abs.ToString();
                if (seenUris.Add(key)) results.Add(abs);
            };

            Action<string> addVariant = raw =>
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                if (!seenStrings.Add(raw)) return;

                var rewritten = RewriteImageUrlIfNeeded(raw);
                tryAdd(rewritten);
                if (!string.Equals(rewritten, raw, StringComparison.OrdinalIgnoreCase))
                    tryAdd(raw);
            };

            foreach (var cand in candidateStrings)
            {
                addVariant(cand);
            }

            return results;
        }

        private Uri ResolveBestImgUri(LiteElement n, Uri baseUri)
        {
            var list = ResolveImageUriCandidates(n, baseUri);
            return (list != null && list.Count > 0) ? list[0] : null;
        }
        // (continue DomBasicRenderer – removed premature class closure and duplicate partial declaration)
        
        // [NEW FEATURE] Render <details>/<summary> without external Expander dependency.
        private async System.Threading.Tasks.Task<FrameworkElement> MakeDetailsAsync(LiteElement n, Uri baseUri, Action<Uri> onNavigate, JavaScriptEngine js, System.Threading.CancellationToken ct)
        {
            var root = new StackPanel { Orientation = Orientation.Vertical };
            var headerText = "Details";
            try
            {
                var sn = default(LiteElement);
                if (n.Children != null)
                {
                    for (int k = 0; k < n.Children.Count; k++)
                    {
                        var ch = n.Children[k];
                        if (!ch.IsText && string.Equals(ch.Tag, "summary", StringComparison.OrdinalIgnoreCase)) { sn = ch; break; }
                    }
                }
                if (sn != null) headerText = CollapseWs(GatherText(sn) ?? "Details");
                else headerText = CollapseWs(GatherText(n) ?? "Details");
            } catch {}
            var btn = new Button { Content = new TextBlock { Text = headerText, FontWeight = Windows.UI.Text.FontWeights.SemiBold } };
            var content = new StackPanel { Orientation = Orientation.Vertical };
            bool isOpen = false; try { if (n.Attr != null && n.Attr.ContainsKey("open")) isOpen = true; } catch {}
            content.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;
            LiteElement summaryNode = null;
            if (n.Children != null)
            {
                for (int k = 0; k < n.Children.Count; k++)
                {
                    var ch = n.Children[k];
                    if (!ch.IsText && string.Equals(ch.Tag, "summary", StringComparison.OrdinalIgnoreCase) && summaryNode == null) { summaryNode = ch; break; }
                }
                for (int k = 0; k < n.Children.Count; k++)
                {
                    var ch = n.Children[k];
                    if (summaryNode != null && object.ReferenceEquals(ch, summaryNode)) continue;
                    var fe = await RenderNodeAsync(ch, baseUri, onNavigate, js, ct);
                    if (fe != null) content.Children.Add(fe);
                }
            }
            btn.Click += (s_, e_) => { content.Visibility = content.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible; };
            root.Children.Add(btn);
            root.Children.Add(content);
            return root;
        }

        // [NEW FEATURE] <progress> element
        private FrameworkElement MakeProgress(LiteElement n)
        {
            double value = 0, max = 1;
            try { string s; if (n.Attr != null && n.Attr.TryGetValue("value", out s)) double.TryParse(s, out value); } catch { }
            try { string s; if (n.Attr != null && n.Attr.TryGetValue("max", out s)) double.TryParse(s, out max); } catch { }
            if (max <= 0) max = 1;
            if (value < 0) value = 0; if (value > max) value = max;
            var pb = new ProgressBar { Minimum = 0, Maximum = max, Value = value, Height = 4, Margin = new Thickness(0, 4, 0, 4) };
            return pb;
        }

        // [NEW FEATURE] <meter> element
        private FrameworkElement MakeMeter(LiteElement n)
        {
            double value = 0, min = 0, max = 1, low = double.NaN, high = double.NaN, optimum = double.NaN;
            try { string s; if (n.Attr != null && n.Attr.TryGetValue("value", out s)) double.TryParse(s, out value); } catch { }
            try { string s; if (n.Attr != null && n.Attr.TryGetValue("min", out s)) double.TryParse(s, out min); } catch { }
            try { string s; if (n.Attr != null && n.Attr.TryGetValue("max", out s)) double.TryParse(s, out max); } catch { }
            try { string s; if (n.Attr != null && n.Attr.TryGetValue("low", out s)) double.TryParse(s, out low); } catch { }
            try { string s; if (n.Attr != null && n.Attr.TryGetValue("high", out s)) double.TryParse(s, out high); } catch { }
            try { string s; if (n.Attr != null && n.Attr.TryGetValue("optimum", out s)) double.TryParse(s, out optimum); } catch { }
            if (max <= min) { max = min + 1; }
            if (value < min) value = min; if (value > max) value = max;
            var pb = new ProgressBar { Minimum = min, Maximum = max, Value = value, Height = 4, Margin = new Thickness(0, 4, 0, 4) };
            try
            {
                if (!double.IsNaN(low) && !double.IsNaN(high) && !double.IsNaN(optimum))
                {
                    bool good = (optimum <= low) ? (value <= low) : (optimum >= high ? (value >= high) : (value >= low && value <= high));
                    if (!good) pb.Opacity = 0.7;
                }
            } catch {}
            return pb;
        }

        // Apply position:relative offsets using translate without removing from flow
        private static void ApplyRelativeOffset(FrameworkElement fe, CssComputed css, FrameworkElement container)
        {
            if (fe == null || css == null) return;
            try
            {
                // Only for explicitly relative; otherwise ignore
                if (!(string.Equals(css.Position, "relative", StringComparison.OrdinalIgnoreCase))) return;

                TranslateTransform tt = null;
                Action place = () =>
                {
                    try
                    {
                        double cw = 0, ch = 0;
                        try { if (container != null) { cw = container.ActualWidth; ch = container.ActualHeight; } } catch { }

                        Func<string, double?, double> pxOrPercent = (name, containerSize) =>
                        {
                            try
                            {
                                string raw;
                                if (css.Map != null && css.Map.TryGetValue(name, out raw) && !string.IsNullOrWhiteSpace(raw))
                                {
                                    raw = raw.Trim();
                                    if (raw.EndsWith("%"))
                                    {
                                        double p; if (double.TryParse(raw.TrimEnd('%'), out p) && containerSize.HasValue)
                                            return (p / 100.0) * containerSize.Value;
                                    }
                                    double px; if (double.TryParse(raw.Replace("px", "").Trim(), out px)) return px;
                                }
                            }
                            catch { }
                            return double.NaN;
                        };

                        double l = double.NaN, r = double.NaN, t = double.NaN, b = double.NaN;
                        if (css.Left.HasValue) l = css.Left.Value; else l = pxOrPercent("left", cw);
                        if (css.Right.HasValue) r = css.Right.Value; else r = pxOrPercent("right", cw);
                        if (css.Top.HasValue) t = css.Top.Value; else t = pxOrPercent("top", ch);
                        if (css.Bottom.HasValue) b = css.Bottom.Value; else b = pxOrPercent("bottom", ch);

                        double dx = 0, dy = 0;
                        if (!double.IsNaN(l)) dx += l;
                        if (!double.IsNaN(r)) dx -= r;
                        if (!double.IsNaN(t)) dy += t;
                        if (!double.IsNaN(b)) dy -= b;

                        if (tt == null)
                        {
                            tt = new TranslateTransform();
                            fe.RenderTransform = tt;
                        }
                        tt.X = dx; tt.Y = dy;

                        // z-index affects stacking where overlapping occurs (mostly in Canvas); respect if provided
                        if (css.ZIndex.HasValue) Canvas.SetZIndex(fe, css.ZIndex.Value);
                    }
                    catch { }
                };

                fe.Loaded += (s, e) => { try { place(); } catch { } };
                fe.SizeChanged += (s, e) => { try { place(); } catch { } };
                if (container != null) container.SizeChanged += (s, e) => { try { place(); } catch { } };
                place();
            }
            catch { }
        }

        // ---- List bullet helpers and CSS lookup ----
        private static string ToUnorderedBullet(LiteElement list, LiteElement li)
        {
            try
            {
                // Attribute 'type' wins over CSS for compatibility
                string type = null;
                if (list != null && list.Attr != null && list.Attr.TryGetValue("type", out type) && !string.IsNullOrWhiteSpace(type)) { }
                else if (li != null && li.Attr != null && li.Attr.TryGetValue("type", out type) && !string.IsNullOrWhiteSpace(type)) { }
                else { var cssUl = TryGetCssStatic(list); if (cssUl != null && cssUl.Map != null) cssUl.Map.TryGetValue("list-style-type", out type); }
                var cssLi = TryGetCssStatic(li); if (cssLi != null && cssLi.Map != null) { string tmp; if (cssLi.Map.TryGetValue("list-style-type", out tmp) && !string.IsNullOrWhiteSpace(tmp)) type = tmp; }
                var t = (type ?? "").Trim().ToLowerInvariant();
                if (t.Contains("circle")) return "◦";
                if (t.Contains("square")) return "▪";
                if (t.Contains("none")) return string.Empty;
                return "•";
            }
            catch { return "•"; }
        }

        private static string ToOrderedBullet(LiteElement list, LiteElement li, int idx)
        {
            try
            {
                // HTML 'type' attribute (A/a/I/i/1) has priority
                string type = null;
                if (list != null && list.Attr != null && list.Attr.TryGetValue("type", out type) && !string.IsNullOrWhiteSpace(type)) { }
                else if (li != null && li.Attr != null && li.Attr.TryGetValue("type", out type) && !string.IsNullOrWhiteSpace(type)) { }
                else { var cssOl = TryGetCssStatic(list); if (cssOl != null && cssOl.Map != null) cssOl.Map.TryGetValue("list-style-type", out type); }
                var cssLi = TryGetCssStatic(li); if (cssLi != null && cssLi.Map != null) { string tmp; if (cssLi.Map.TryGetValue("list-style-type", out tmp) && !string.IsNullOrWhiteSpace(tmp)) type = tmp; }
                var t = (type ?? "").Trim().ToLowerInvariant();
                // HTML types
                if (t == "a" || t.Contains("lower-alpha") || t.Contains("lower-latin")) return ToAlpha(idx, false) + ".";
                if (t == "A" || t.Contains("upper-alpha") || t.Contains("upper-latin")) return ToAlpha(idx, true) + ".";
                if (t == "i" || t.Contains("lower-roman")) return ToRoman(idx).ToLowerInvariant() + ".";
                if (t == "I" || t.Contains("upper-roman")) return ToRoman(idx).ToUpperInvariant() + ".";
                if (t == "1" || t.Contains("decimal")) return idx.ToString() + ".";
                return idx.ToString() + ".";
            }
            catch { return idx.ToString() + "."; }
        }

        private static string ToRoman(int n)
        {
            if (n <= 0) return n.ToString();
            int[] vals = {1000,900,500,400,100,90,50,40,10,9,5,4,1};
            string[] syms = {"M","CM","D","CD","C","XC","L","XL","X","IX","V","IV","I"};
            int i = 0; var sb = new System.Text.StringBuilder(); int x = n;
            while (x > 0) { if (x >= vals[i]) { sb.Append(syms[i]); x -= vals[i]; } else i++; }
            return sb.ToString();
        }

        private static string ToAlpha(int n, bool upper)
        {
            if (n <= 0) return n.ToString();
            n--; var sb = new System.Text.StringBuilder();
            do { int rem = n % 26; char ch = (char)((upper ? 'A' : 'a') + rem); sb.Insert(0, ch); n = n / 26 - 1; } while (n >= 0);
            return sb.ToString();
        }

        private static CssComputed TryGetCssStatic(LiteElement el)
        {
            try { return (_computedStylesStatic != null && el != null && _computedStylesStatic.ContainsKey(el)) ? _computedStylesStatic[el] : null; } catch { return null; }
        }
        private static System.Collections.Generic.Dictionary<LiteElement, CssComputed> _computedStylesStatic;

        private static string NormalizeTextNodeContent(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var trimmed = raw.Trim();

            // If there are tags, take the text after the last close-angle to prefer visible content.
            int lastTagClose = trimmed.LastIndexOf('>');
            if (lastTagClose >= 0 && lastTagClose < trimmed.Length - 1)
            {
                var after = trimmed.Substring(lastTagClose + 1).Trim();
                if (!string.IsNullOrEmpty(after)) trimmed = after;
            }

            if (string.IsNullOrWhiteSpace(trimmed)) return null;

            // Iteratively strip leading attribute-like sequences such as: key="value" or key='value' or key=value
            // and leading filename fragments like something.png or stray punctuation/quotes that often appear when markup is injected.
            // Implement with simple scanning (regex-free) to avoid escaping issues and keep behavior explicit.
            int guard = 0;
            while (guard++ < 8)
            {
                var before = trimmed;

                // Skip leading whitespace
                int idx = 0;
                while (idx < trimmed.Length && char.IsWhiteSpace(trimmed[idx])) idx++;
                if (idx >= trimmed.Length) return null;

                // Try to parse a key=value sequence at the start
                int keyStart = idx;
                while (idx < trimmed.Length && (char.IsLetterOrDigit(trimmed[idx]) || trimmed[idx] == '_' || trimmed[idx] == ':' || trimmed[idx] == '-' || trimmed[idx] == '.' || trimmed[idx] == '/')) idx++;
                if (idx < trimmed.Length && trimmed[idx] == '=')
                {
                    // consume '=' and the value (quoted or unquoted)
                    idx++; while (idx < trimmed.Length && char.IsWhiteSpace(trimmed[idx])) idx++;
                    if (idx < trimmed.Length)
                    {
                        if (trimmed[idx] == '"' || trimmed[idx] == '\'')
                        {
                            char q = trimmed[idx++];
                            while (idx < trimmed.Length && trimmed[idx] != q) idx++;
                            if (idx < trimmed.Length) idx++; // consume closing quote
                        }
                        else
                        {
                            while (idx < trimmed.Length && !char.IsWhiteSpace(trimmed[idx]) && trimmed[idx] != '>') idx++;
                        }

                        trimmed = trimmed.Substring(idx).TrimStart();
                        if (trimmed.Length == 0) return null;
                        continue;
                    }
                }

                // Try token at start (possible filename). If first token contains a known image extension, strip it.
                idx = 0; while (idx < trimmed.Length && char.IsWhiteSpace(trimmed[idx])) idx++;
                int tokenStart = idx; while (idx < trimmed.Length && !char.IsWhiteSpace(trimmed[idx])) idx++;
                if (tokenStart < idx)
                {
                    var token = trimmed.Substring(tokenStart, idx - tokenStart).ToLowerInvariant();
                    if (token.Contains(".png") || token.Contains(".jpg") || token.Contains(".jpeg") || token.Contains(".gif") || token.Contains(".svg"))
                    {
                        trimmed = trimmed.Substring(idx).TrimStart();
                        if (trimmed.Length == 0) return null;
                        continue;
                    }
                }

                // Strip leading non-alphanumeric punctuation (quotes, slashes, equals, angle brackets, etc.)
                idx = 0; while (idx < trimmed.Length && !char.IsLetterOrDigit(trimmed[idx])) idx++;
                if (idx > 0)
                {
                    trimmed = trimmed.Substring(idx).TrimStart();
                    if (trimmed.Length == 0) return null;
                    continue;
                }

                // Nothing more to strip
                if (trimmed == before) break;
            }

            // As a last resort, if there's still a closing tag later, use text after it
            int lt = trimmed.IndexOf('<');
            int gt = trimmed.LastIndexOf('>');
            if (lt >= 0 && gt >= lt)
            {
                var after = trimmed.Substring(gt + 1).Trim();
                if (!string.IsNullOrEmpty(after)) trimmed = after;
            }

            return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed.Trim();
        }

        // Heuristic: ignore text nodes that are actually CSS/JS blobs from noscript fallbacks.
        private static bool ShouldSuppressTextNode(string raw)
        {
#if DEBUG
            bool debugEnabled = true; // flip to false to silence diagnostics quickly
#else
            const bool debugEnabled = false;
#endif
            string reason = null;

            if (string.IsNullOrWhiteSpace(raw)) { reason = "empty"; return true; }

            var trimmed = raw.Trim();
            if (trimmed.Length <= 1) return false; // allow single char labels like © or ®

            int braceCount = 0, semicolonCount = 0, angleCount = 0;
            int letterDigitCount = 0, whitespaceCount = 0, otherCount = 0;
            int symbolRun = 0, maxSymbolRun = 0;
            for (int i = 0; i < trimmed.Length; i++)
            {
                var ch = trimmed[i];
                if (ch == '{' || ch == '}') braceCount++;
                else if (ch == ';') semicolonCount++;
                else if (ch == '<' || ch == '>') angleCount++;

                if (char.IsLetterOrDigit(ch))
                {
                    letterDigitCount++;
                    symbolRun = 0;
                }
                else if (char.IsWhiteSpace(ch))
                {
                    whitespaceCount++;
                    symbolRun = 0;
                }
                else
                {
                    otherCount++;
                    symbolRun++;
                    if (symbolRun > maxSymbolRun) maxSymbolRun = symbolRun;
                }
            }

            int symbolScore = braceCount + semicolonCount + angleCount;
            if (symbolScore >= Math.Max(8, trimmed.Length / 5)) reason = "symbol-score";
            else if (trimmed.Length >= 20 && maxSymbolRun >= 6) reason = "symbol-run";
            else if (trimmed.Length >= 40)
            {
                int effectiveLen = Math.Max(1, trimmed.Length - whitespaceCount);
                double letterRatio = letterDigitCount / (double)effectiveLen;
                if (letterDigitCount > 0 && letterRatio < 0.3 && otherCount > letterDigitCount) reason = "low-letter-ratio";
                else if (letterDigitCount == 0 && otherCount > 0) reason = "no-letters";
            }

            // Embedded tags/attributes only suppress if they dominate (high symbolScore)
            if (reason == null && (trimmed.Contains("</") || trimmed.Contains("/>")) && symbolScore > 4) reason = "embedded-tags";
            if (reason == null && (trimmed.Contains("=\"") || trimmed.Contains("='")) && symbolScore > 4) reason = "attributes-inline";

            var lower = trimmed.ToLowerInvariant();
            int attrHits = 0;
            if (lower.Contains(" alt=") || lower.StartsWith("alt=")) attrHits++;
            if (lower.Contains("height=")) attrHits++;
            if (lower.Contains("width=")) attrHits++;
            if (lower.Contains("style=")) attrHits++;
            if ((lower.Contains("display:") || lower.Contains("border:"))) attrHits++;
            if (reason == null && attrHits >= 2 && symbolScore > 3) reason = "attr-dump";

            bool hasImgName = lower.Contains(".png") || lower.Contains(".jpg") || lower.Contains(".jpeg") || lower.Contains(".gif") || lower.Contains("image/");
            if (reason == null && hasImgName && attrHits >= 1 && symbolScore > 4) reason = "image-meta";
            if (reason == null && lower.Contains("<img")) reason = "img-fragment";
            if (reason == null && (lower.Contains("function(") || lower.Contains("var ") || lower.Contains("let ") || lower.Contains("const "))) reason = "js-snippet";
            if (reason == null && (lower.Contains("</style>") || lower.Contains("<style") || lower.Contains("</script>"))) reason = "style-script-marker";
            if (reason == null && (lower.StartsWith("/*") || lower.StartsWith("//"))) reason = "comment";
            if (reason == null && braceCount >= 3 && lower.Contains(".")) reason = "css-js-mix";
            if (reason == null && trimmed.Length >= 80 && otherCount >= Math.Max(15, trimmed.Length / 2)) reason = "dense-symbols";

            bool suppress = reason != null;
            if (debugEnabled && suppress)
            {
                try { System.Diagnostics.Debug.WriteLine("[TextSuppress] reason=" + reason + " len=" + trimmed.Length + " sample=" + trimmed.Substring(0, Math.Min(60, trimmed.Length)).Replace('\n',' ').Replace('\r',' ')); } catch { }
            }
            return suppress;
        }

        private TextBlock RenderPlainTextBlock(string text)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(text))
                    return null;

                return new TextBlock
                {
                    Text = text.Trim(),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Windows.UI.Colors.Black),
                    FontSize = 14,
                    Margin = new Thickness(0, 0, 0, 4)
                };
            }
            catch
            {
                return null;
            }
        }
    }

    // ---------- Form submit event payload (moved outside DomBasicRenderer) ----------
    public sealed class FormSubmitEventArgs : EventArgs
    {
        public string Method { get; set; } // "post", "get", etc.
        public Uri Action { get; set; }
        public Dictionary<string, string> Fields { get; set; }
    }
}