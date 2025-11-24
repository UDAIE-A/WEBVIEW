using System;
using System.Globalization;

namespace BrowserCore.Engine
{
    /// <summary>
    /// Lean CSS utility providing only media environment hints and color parsing that
    /// the rest of the engine (CustomHtmlEngine, DomBasicRenderer, CssLoader) currently uses.
    /// Original CssMini.cs became irreparably corrupted (thousands of syntax errors & duplicate blocks)
    /// and has been removed for build stability. Extend cautiously as needed.
    /// </summary>
    public static class CssParser
    {
        // Media query environment hints (set externally before parsing/cascade)
        public static double? MediaViewportWidth { get; set; }
        public static double? MediaViewportHeight { get; set; }
        public static double? MediaDppx { get; set; }
        public static string MediaPrefersColorScheme { get; set; }

        /// <summary>
        /// Parse a CSS color value (#hex, rgb/rgba(), or a small set of named colors).
        /// Returns null if unsupported. Alpha defaults to 255 when omitted.
        /// </summary>
        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();

            // transparent keyword
            if (string.Equals(s, "transparent", StringComparison.OrdinalIgnoreCase))
                return Windows.UI.Color.FromArgb(0, 0, 0, 0);

            var named = GetNamedColor(s);
            if (named.HasValue) return named.Value;

            // Hex forms: #rgb #rgba #rrggbb #rrggbbaa
            if (s[0] == '#')
            {
                var hex = s.Substring(1);
                if (hex.Length == 3) hex = string.Concat(hex[0], hex[0], hex[1], hex[1], hex[2], hex[2]);
                if (hex.Length == 4) hex = string.Concat(hex[0], hex[0], hex[1], hex[1], hex[2], hex[2], hex[3], hex[3]);
                if (hex.Length == 6) hex += "ff"; // append opaque alpha
                if (hex.Length == 8)
                {
                    try
                    {
                        byte r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        byte g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        byte b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        byte a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                    catch { return null; }
                }
                return null;
            }

            // rgb()/rgba() functional notation
            if (s.StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
            {
                int open = s.IndexOf('('); int close = s.LastIndexOf(')');
                if (open > 0 && close > open)
                {
                    var inner = s.Substring(open + 1, close - open - 1);
                    var parts = inner.Split(',');
                    if (parts.Length >= 3)
                    {
                        int r = ParseComponent(parts[0]);
                        int g = ParseComponent(parts[1]);
                        int b = ParseComponent(parts[2]);
                        byte a = 255;
                        if (parts.Length >= 4)
                        {
                            var aRaw = parts[3].Trim();
                            if (aRaw.EndsWith("%"))
                            {
                                double pct;
                                if (double.TryParse(aRaw.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out pct))
                                {
                                    pct = Math.Max(0, Math.Min(100, pct));
                                    a = (byte)(pct / 100.0 * 255);
                                }
                            }
                            else
                            {
                                double alpha;
                                if (double.TryParse(aRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out alpha))
                                {
                                    alpha = Math.Max(0, Math.Min(1, alpha));
                                    a = (byte)(alpha * 255);
                                }
                            }
                        }
                        return Windows.UI.Color.FromArgb(a, (byte)r, (byte)g, (byte)b);
                    }
                }
                return null;
            }

            return null;
        }

        private static int ParseComponent(string raw)
        {
            raw = (raw ?? "").Trim();
            if (raw.EndsWith("%"))
            {
                double pct;
                if (double.TryParse(raw.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out pct))
                {
                    pct = Math.Max(0, Math.Min(100, pct));
                    return (int)(pct / 100.0 * 255);
                }
                return 0;
            }
            int v;
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
            {
                if (v < 0) v = 0; else if (v > 255) v = 255;
                return v;
            }
            double dv;
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out dv))
            {
                dv = Math.Max(0, Math.Min(255, dv));
                return (int)Math.Round(dv);
            }
            return 0;
        }

        private static Windows.UI.Color? GetNamedColor(string name)
        {
            switch (name.ToLowerInvariant())
            {
                case "black": return Windows.UI.Color.FromArgb(255, 0, 0, 0);
                case "white": return Windows.UI.Color.FromArgb(255, 255, 255, 255);
                case "red": return Windows.UI.Color.FromArgb(255, 255, 0, 0);
                case "green": return Windows.UI.Color.FromArgb(255, 0, 128, 0);
                case "blue": return Windows.UI.Color.FromArgb(255, 0, 0, 255);
                case "gray":
                case "grey": return Windows.UI.Color.FromArgb(255, 128, 128, 128);
                case "silver": return Windows.UI.Color.FromArgb(255, 192, 192, 192);
                case "maroon": return Windows.UI.Color.FromArgb(255, 128, 0, 0);
                case "yellow": return Windows.UI.Color.FromArgb(255, 255, 255, 0);
                case "orange": return Windows.UI.Color.FromArgb(255, 255, 165, 0);
                case "purple": return Windows.UI.Color.FromArgb(255, 128, 0, 128);
                case "teal": return Windows.UI.Color.FromArgb(255, 0, 128, 128);
                case "navy": return Windows.UI.Color.FromArgb(255, 0, 0, 128);
                default: return null;
            }
        }
    }
}