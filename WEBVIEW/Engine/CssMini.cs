using Windows.UI;

namespace BrowserCore.Engine
{
    /// <summary>
    /// Backward-compatible shim for legacy CssMini API. Original implementation corrupted; replaced with
    /// thin delegating layer to current minimal parser logic in <see cref="CssParser"/>.
    /// </summary>
    public static class CssMini
    {
        /// <summary>
        /// Delegate color parsing to the maintained CssParser.
        /// </summary>
        public static Color? ParseColor(string value) => CssParser.ParseColor(value);

        /// <summary>
        /// Legacy Parse entry point. Returns an empty stylesheet placeholder while full selector/rule
        /// parsing is reintroduced incrementally.
        /// </summary>
        public static CssStylesheet Parse(string css, int sourceIndex)
        {
            return new CssStylesheet { SourceIndex = sourceIndex };
        }
    }

    /// <summary>
    /// Placeholder stylesheet type for compatibility.
    /// </summary>
    public class CssStylesheet
    {
        public int SourceIndex { get; set; }
    }
}
        // Helpers for :nth-*
        private static bool ParseNthArgument(string arg, out int a, out int b)
        {
            a = 0; b = 0;
            if (string.IsNullOrWhiteSpace(arg)) return false;
            var s = arg.Replace(" ", "").ToLowerInvariant();
            if (s == "odd") { a = 2; b = 1; return true; }
            if (s == "even") { a = 2; b = 0; return true; }
            if (s == "n") { a = 1; b = 0; return true; }
            int posN = s.IndexOf('n');
            if (posN >= 0)
            {
                var aPart = s.Substring(0, posN);
                var bPart = s.Substring(posN + 1);
                if (aPart == "+" || aPart == "" ) a = 1;
                else if (aPart == "-") a = -1;
                else if (!int.TryParse(aPart, out a)) return false;
                if (string.IsNullOrEmpty(bPart)) { b = 0; return true; }
                if (!int.TryParse(bPart, out b)) return false;
                return true;
            }
            return int.TryParse(s, out b) ? (a = 0) == 0 : false;
        }
        private static bool MatchesAnPlusB(int index1Based, int a, int b)
        {
            if (a == 0) return index1Based == b;
            var diff = index1Based - b;
            if (a > 0) return diff >= 0 && diff % a == 0;
            return diff <= 0 && diff % a == 0;
        }

        public bool Matches(LiteElement el)
        {
            if (el == null || el.IsText) return false;
            // If we failed to parse and only have Raw, fall back to previous conservative heuristic
            if ((Parts == null || Parts.Count == 0) && !string.IsNullOrEmpty(Raw))
            {
                try
                {
                    // special-case :root to match the document root (html)
                    if (string.Equals(Raw.Trim(), ":root", StringComparison.OrdinalIgnoreCase))
                    {
                        return string.Equals(el.Tag, "html", StringComparison.OrdinalIgnoreCase);
                    }
                    // try id
                    var m = System.Text.RegularExpressions.Regex.Match(Raw, "#([A-Za-z0-9_-]+)");
                    if (m.Success)
                    {
                        string vid;
                        if (el.Attr != null && el.Attr.TryGetValue("id", out vid) && string.Equals(vid ?? "", m.Groups[1].Value, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    // try class presence (any one of many classes)
                    var clsMatches = System.Text.RegularExpressions.Regex.Matches(Raw, "\\.([A-Za-z0-9_-]+)");
                    if (clsMatches.Count > 0 && el.Attr != null)
                    {
                        string cls;
                        if (el.Attr.TryGetValue("class", out cls) && !string.IsNullOrWhiteSpace(cls))
                        {
                            var set = new HashSet<string>(cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                            for (int i = 0; i < clsMatches.Count; i++)
                            {
                                var name = clsMatches[i].Groups[1].Value;
                                if (set.Contains(name)) { return true; }
                            }
                        }
                    }

                    // try tag token at start
                    var mt = System.Text.RegularExpressions.Regex.Match(Raw.TrimStart(), "^([a-zA-Z0-9_-]+)");
                    if (mt.Success)
                    {
                        if (string.Equals(mt.Groups[1].Value, el.Tag, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                catch { }
                return false;
            }

            // Matching algorithm: start from the right-most part and walk the DOM according to combinators
            int idx = Parts.Count - 1;
            LiteElement current = el;
            if (!MatchSimplePart(Parts[idx], current)) return false;

            for (int p = idx; p > 0; p--)
            {
                var comb = Parts[p].CombinatorToPrev ?? ' ';
                var prevPart = Parts[p - 1];

                if (comb == ' ')
                {
                    // descendant: find an ancestor that matches
                    var anc = current.Parent;
                    bool found = false;
                    while (anc != null)
                    {
                        if (MatchSimplePart(prevPart, anc)) { found = true; current = anc; break; }
                        anc = anc.Parent;
                    }
                    if (!found) return false;
                }
                else if (comb == '>')
                {
                    var par = current.Parent;
                    if (par == null || !MatchSimplePart(prevPart, par)) return false;
                    current = par;
                }
                else if (comb == '+')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    if (idxChild <= 0) return false;
                    var sibling = par.Children[idxChild - 1];
                    if (!MatchSimplePart(prevPart, sibling)) return false;
                    current = sibling;
                }
                else if (comb == '~')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    bool found = false;
                    for (int s = idxChild - 1; s >= 0; s--)
                    {
                        var sib = par.Children[s];
                        if (MatchSimplePart(prevPart, sib)) { found = true; current = sib; break; }
                    }
                    if (!found) return false;
                }
                else
                {
                    // unknown combinator
                    return false;
                }
            }

            return true;
        }
    }

    public sealed class CssDecl
    {
        public string Name;
        public string Value;
        public bool Important;
    }

    // ---------------- Parser (basic) ----------------
public static class CssParser
{
    // Culture-invariant numeric parse helper (local to CssParser)
    private static bool TryDouble(string s, out double v)
    {
        return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
    }
        // Optional viewport width used for simple @media (min/max-width) evaluation.
        public static double? MediaViewportWidth { get; set; }
        public static double? MediaViewportHeight { get; set; }
        public static double? MediaDppx { get; set; }
        // Optional color-scheme preference: "dark" or "light"
        public static string MediaPrefersColorScheme { get; set; }
        public static CssStylesheet Parse(string css, int sourceIndex)
        {
            var sheet = new CssStylesheet { SourceIndex = sourceIndex };
            if (string.IsNullOrWhiteSpace(css)) return sheet;
            // Preprocess: strip comments and process @media wrappers (min/max-width only)
            try
            {
                // remove /* comments */
                css = System.Text.RegularExpressions.Regex.Replace(css, @"/\*.*?\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);
                // remove @charset and @namespace rules
                css = System.Text.RegularExpressions.Regex.Replace(css, "@charset[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                css = System.Text.RegularExpressions.Regex.Replace(css, "@namespace[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                // (Very) basic @media handling
                css = FlattenSimpleMedia(css, MediaViewportWidth);
                // Keep @supports/@layer by simply flattening their wrappers (ignore conditions)
                css = System.Text.RegularExpressions.Regex.Replace(css, "@(supports|layer)[^{]*\\{", "{", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            catch { }

            int order = 0;
            int i = 0;
            while (i < css.Length)
            {
                int brace = css.IndexOf('{', i);
                if (brace < 0) break;

                string selectorPart = css.Substring(i, brace - i).Trim();
                int close = FindMatchingBrace(css, brace);
                if (close < 0) break;

                string body = css.Substring(brace + 1, close - brace - 1);
                var rule = new CssRule { SourceOrder = order++ };

                // selectors (comma-separated)
                var sels = selectorPart.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int s = 0; s < sels.Length; s++)
                {
                    var selText = sels[s].Trim();
                    // Handle pseudo-elements by attaching them to the last part of the selector
                    string pseudoElement = null;
                    if (selText.Contains("::"))
                    {
                        var parts = selText.Split(new[] { "::" }, StringSplitOptions.None);
                        selText = parts[0];
                        pseudoElement = parts[1];
                    }

                    var sel = ParseSelector(selText);
                    if (sel != null)
                    {
                        if (!string.IsNullOrEmpty(pseudoElement) && sel.Parts.Count > 0)
                        {
                            sel.Parts[sel.Parts.Count - 1].Pseudos.Add(new CssSelector.Pseudo { Name = pseudoElement });
                        }
                        rule.Selectors.Add(sel);
                    }
                }

                // declarations
                var decls = body.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int d = 0; d < decls.Length; d++)
                {
                    var part = decls[d].Trim();
                    if (part.Length == 0) continue;
                    int colon = part.IndexOf(':');
                    if (colon <= 0) continue;

                    var name = part.Substring(0, colon).Trim().ToLowerInvariant();
                    var value = part.Substring(colon + 1).Trim();
                    bool important = false;

                    int bang = value.LastIndexOf("!important", StringComparison.OrdinalIgnoreCase);
                    if (bang >= 0) { important = true; value = value.Remove(bang).Trim(); }

                    var cd = new CssDecl { Name = name, Value = value, Important = important };
                    rule.Decls.Add(cd);
                }

                if (rule.Selectors.Count > 0 && rule.Decls.Count > 0)
                    sheet.Rules.Add(rule);

                i = close + 1;
            }

            return sheet;
        }

        private static int FindMatchingBrace(string s, int open)
        {
            int depth = 0;
            for (int i = open; i < s.Length; i++)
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

        // Parse an+b arguments for :nth-*, supports 'odd', 'even', 'n', 'an+b', and integer.
        private static bool ParseNthArgument(string arg, out int a, out int b)
        {
            a = 0; b = 0;
            if (string.IsNullOrWhiteSpace(arg)) return false;
            var s = arg.Replace(" ", "").ToLowerInvariant();
            if (s == "odd") { a = 2; b = 1; return true; }
            if (s == "even") { a = 2; b = 0; return true; }
            if (s == "n") { a = 1; b = 0; return true; }
            int posN = s.IndexOf('n');
            if (posN >= 0)
            {
                var aPart = s.Substring(0, posN);
                var bPart = s.Substring(posN + 1);
                if (aPart == "+" || aPart == "" ) a = 1;
                else if (aPart == "-") a = -1;
                else if (!int.TryParse(aPart, out a)) return false;
                if (string.IsNullOrEmpty(bPart)) { b = 0; return true; }
                if (!int.TryParse(bPart, out b)) return false;
                return true;
            }
            return int.TryParse(s, out b) ? (a = 0) == 0 : false;
        }

        private static bool MatchesAnPlusB(int index1Based, int a, int b)
        {
            if (a == 0) return index1Based == b;
            var diff = index1Based - b;
            if (a > 0) return diff >= 0 && diff % a == 0;
            return diff <= 0 && diff % a == 0;
        }

        public static bool Matches(LiteElement el)
        {
            if (el == null || el.IsText) return false;
            // If we failed to parse and only have Raw, fall back to previous conservative heuristic
            if ((Parts == null || Parts.Count == 0) && !string.IsNullOrEmpty(Raw))
            {
                try
                {
                    // special-case :root to match the document root (html)
                    if (string.Equals(Raw.Trim(), ":root", StringComparison.OrdinalIgnoreCase))
                    {
                        return string.Equals(el.Tag, "html", StringComparison.OrdinalIgnoreCase);
                    }
                    // try id
                    var m = System.Text.RegularExpressions.Regex.Match(Raw, "#([A-Za-z0-9_-]+)");
                    if (m.Success)
                    {
                        string vid;
                        if (el.Attr != null && el.Attr.TryGetValue("id", out vid) && string.Equals(vid ?? "", m.Groups[1].Value, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    // try class presence (any one of many classes)
                    var clsMatches = System.Text.RegularExpressions.Regex.Matches(Raw, "\\.([A-Za-z0-9_-]+)");
                    if (clsMatches.Count > 0 && el.Attr != null)
                    {
                        string cls;
                        if (el.Attr.TryGetValue("class", out cls) && !string.IsNullOrWhiteSpace(cls))
                        {
                            var set = new HashSet<string>(cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                            for (int i = 0; i < clsMatches.Count; i++)
                            {
                                var name = clsMatches[i].Groups[1].Value;
                                if (set.Contains(name)) { return true; }
                            }
                        }
                    }

                    // try tag token at start
                    var mt = System.Text.RegularExpressions.Regex.Match(Raw.TrimStart(), "^([a-zA-Z0-9_-]+)");
                    if (mt.Success)
                    {
                        if (string.Equals(mt.Groups[1].Value, el.Tag, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                catch { }
                return false;
            }

            // Matching algorithm: start from the right-most part and walk the DOM according to combinators
            int idx = Parts.Count - 1;
            LiteElement current = el;
            if (!MatchSimplePart(Parts[idx], current)) return false;

            for (int p = idx; p > 0; p--)
            {
                var comb = Parts[p].CombinatorToPrev ?? ' ';
                var prevPart = Parts[p - 1];

                if (comb == ' ')
                {
                    // descendant: find an ancestor that matches
                    var anc = current.Parent;
                    bool found = false;
                    while (anc != null)
                    {
                        if (MatchSimplePart(prevPart, anc)) { found = true; current = anc; break; }
                        anc = anc.Parent;
                    }
                    if (!found) return false;
                }
                else if (comb == '>')
                {
                    var par = current.Parent;
                    if (par == null || !MatchSimplePart(prevPart, par)) return false;
                    current = par;
                }
                else if (comb == '+')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    if (idxChild <= 0) return false;
                    var sibling = par.Children[idxChild - 1];
                    if (!MatchSimplePart(prevPart, sibling)) return false;
                    current = sibling;
                }
                else if (comb == '~')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    bool found = false;
                    for (int s = idxChild - 1; s >= 0; s--)
                    {
                        var sib = par.Children[s];
                        if (MatchSimplePart(prevPart, sib)) { found = true; current = sib; break; }
                    }
                    if (!found) return false;
                }
                else
                {
                    // unknown combinator
                    return false;
                }
            }

            return true;
        }
    }

    public sealed class CssDecl
    {
        public string Name;
        public string Value;
        public bool Important;
    }

    // ---------------- Parser (basic) ----------------
public static class CssParser
{
    // Culture-invariant numeric parse helper (local to CssParser)
    private static bool TryDouble(string s, out double v)
    {
        return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
    }
        // Optional viewport width used for simple @media (min/max-width) evaluation.
        public static double? MediaViewportWidth { get; set; }
        public static double? MediaViewportHeight { get; set; }
        public static double? MediaDppx { get; set; }
        // Optional color-scheme preference: "dark" or "light"
        public static string MediaPrefersColorScheme { get; set; }
        public static CssStylesheet Parse(string css, int sourceIndex)
        {
            var sheet = new CssStylesheet { SourceIndex = sourceIndex };
            if (string.IsNullOrWhiteSpace(css)) return sheet;
            // Preprocess: strip comments and process @media wrappers (min/max-width only)
            try
            {
                // remove /* comments */
                css = System.Text.RegularExpressions.Regex.Replace(css, @"/\*.*?\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);
                // remove @charset and @namespace rules
                css = System.Text.RegularExpressions.Regex.Replace(css, "@charset[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                css = System.Text.RegularExpressions.Regex.Replace(css, "@namespace[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                // (Very) basic @media handling
                css = FlattenSimpleMedia(css, MediaViewportWidth);
                // Keep @supports/@layer by simply flattening their wrappers (ignore conditions)
                css = System.Text.RegularExpressions.Regex.Replace(css, "@(supports|layer)[^{]*\\{", "{", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            catch { }

            int order = 0;
            int i = 0;
            while (i < css.Length)
            {
                int brace = css.IndexOf('{', i);
                if (brace < 0) break;

                string selectorPart = css.Substring(i, brace - i).Trim();
                int close = FindMatchingBrace(css, brace);
                if (close < 0) break;

                string body = css.Substring(brace + 1, close - brace - 1);
                var rule = new CssRule { SourceOrder = order++ };

                // selectors (comma-separated)
                var sels = selectorPart.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int s = 0; s < sels.Length; s++)
                {
                    var selText = sels[s].Trim();
                    // Handle pseudo-elements by attaching them to the last part of the selector
                    string pseudoElement = null;
                    if (selText.Contains("::"))
                    {
                        var parts = selText.Split(new[] { "::" }, StringSplitOptions.None);
                        selText = parts[0];
                        pseudoElement = parts[1];
                    }

                    var sel = ParseSelector(selText);
                    if (sel != null)
                    {
                        if (!string.IsNullOrEmpty(pseudoElement) && sel.Parts.Count > 0)
                        {
                            sel.Parts[sel.Parts.Count - 1].Pseudos.Add(new CssSelector.Pseudo { Name = pseudoElement });
                        }
                        rule.Selectors.Add(sel);
                    }
                }

                // declarations
                var decls = body.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int d = 0; d < decls.Length; d++)
                {
                    var part = decls[d].Trim();
                    if (part.Length == 0) continue;
                    int colon = part.IndexOf(':');
                    if (colon <= 0) continue;

                    var name = part.Substring(0, colon).Trim().ToLowerInvariant();
                    var value = part.Substring(colon + 1).Trim();
                    bool important = false;

                    int bang = value.LastIndexOf("!important", StringComparison.OrdinalIgnoreCase);
                    if (bang >= 0) { important = true; value = value.Remove(bang).Trim(); }

                    var cd = new CssDecl { Name = name, Value = value, Important = important };
                    rule.Decls.Add(cd);
                }

                if (rule.Selectors.Count > 0 && rule.Decls.Count > 0)
                    sheet.Rules.Add(rule);

                i = close + 1;
            }

            return sheet;
        }

        private static int FindMatchingBrace(string s, int open)
        {
            int depth = 0;
            for (int i = open; i < s.Length; i++)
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

        // Parse an+b arguments for :nth-*, supports 'odd', 'even', 'n', 'an+b', and integer.
        private static bool ParseNthArgument(string arg, out int a, out int b)
        {
            a = 0; b = 0;
            if (string.IsNullOrWhiteSpace(arg)) return false;
            var s = arg.Replace(" ", "").ToLowerInvariant();
            if (s == "odd") { a = 2; b = 1; return true; }
            if (s == "even") { a = 2; b = 0; return true; }
            if (s == "n") { a = 1; b = 0; return true; }
            int posN = s.IndexOf('n');
            if (posN >= 0)
            {
                var aPart = s.Substring(0, posN);
                var bPart = s.Substring(posN + 1);
                if (aPart == "+" || aPart == "" ) a = 1;
                else if (aPart == "-") a = -1;
                else if (!int.TryParse(aPart, out a)) return false;
                if (string.IsNullOrEmpty(bPart)) { b = 0; return true; }
                if (!int.TryParse(bPart, out b)) return false;
                return true;
            }
            return int.TryParse(s, out b) ? (a = 0) == 0 : false;
        }

        private static bool MatchesAnPlusB(int index1Based, int a, int b)
        {
            if (a == 0) return index1Based == b;
            var diff = index1Based - b;
            if (a > 0) return diff >= 0 && diff % a == 0;
            return diff <= 0 && diff % a == 0;
        }

        public static bool Matches(LiteElement el)
        {
            if (el == null || el.IsText) return false;
            // If we failed to parse and only have Raw, fall back to previous conservative heuristic
            if ((Parts == null || Parts.Count == 0) && !string.IsNullOrEmpty(Raw))
            {
                try
                {
                    // special-case :root to match the document root (html)
                    if (string.Equals(Raw.Trim(), ":root", StringComparison.OrdinalIgnoreCase))
                    {
                        return string.Equals(el.Tag, "html", StringComparison.OrdinalIgnoreCase);
                    }
                    // try id
                    var m = System.Text.RegularExpressions.Regex.Match(Raw, "#([A-Za-z0-9_-]+)");
                    if (m.Success)
                    {
                        string vid;
                        if (el.Attr != null && el.Attr.TryGetValue("id", out vid) && string.Equals(vid ?? "", m.Groups[1].Value, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    // try class presence (any one of many classes)
                    var clsMatches = System.Text.RegularExpressions.Regex.Matches(Raw, "\\.([A-Za-z0-9_-]+)");
                    if (clsMatches.Count > 0 && el.Attr != null)
                    {
                        string cls;
                        if (el.Attr.TryGetValue("class", out cls) && !string.IsNullOrWhiteSpace(cls))
                        {
                            var set = new HashSet<string>(cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                            for (int i = 0; i < clsMatches.Count; i++)
                            {
                                var name = clsMatches[i].Groups[1].Value;
                                if (set.Contains(name)) { return true; }
                            }
                        }
                    }

                    // try tag token at start
                    var mt = System.Text.RegularExpressions.Regex.Match(Raw.TrimStart(), "^([a-zA-Z0-9_-]+)");
                    if (mt.Success)
                    {
                        if (string.Equals(mt.Groups[1].Value, el.Tag, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                catch { }
                return false;
            }

            // Matching algorithm: start from the right-most part and walk the DOM according to combinators
            int idx = Parts.Count - 1;
            LiteElement current = el;
            if (!MatchSimplePart(Parts[idx], current)) return false;

            for (int p = idx; p > 0; p--)
            {
                var comb = Parts[p].CombinatorToPrev ?? ' ';
                var prevPart = Parts[p - 1];

                if (comb == ' ')
                {
                    // descendant: find an ancestor that matches
                    var anc = current.Parent;
                    bool found = false;
                    while (anc != null)
                    {
                        if (MatchSimplePart(prevPart, anc)) { found = true; current = anc; break; }
                        anc = anc.Parent;
                    }
                    if (!found) return false;
                }
                else if (comb == '>')
                {
                    var par = current.Parent;
                    if (par == null || !MatchSimplePart(prevPart, par)) return false;
                    current = par;
                }
                else if (comb == '+')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    if (idxChild <= 0) return false;
                    var sibling = par.Children[idxChild - 1];
                    if (!MatchSimplePart(prevPart, sibling)) return false;
                    current = sibling;
                }
                else if (comb == '~')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    bool found = false;
                    for (int s = idxChild - 1; s >= 0; s--)
                    {
                        var sib = par.Children[s];
                        if (MatchSimplePart(prevPart, sib)) { found = true; current = sib; break; }
                    }
                    if (!found) return false;
                }
                else
                {
                    // unknown combinator
                    return false;
                }
            }

            return true;
        }
    }

    public sealed class CssDecl
    {
        public string Name;
        public string Value;
        public bool Important;
    }

    // ---------------- Parser (basic) ----------------
public static class CssParser
{
    // Culture-invariant numeric parse helper (local to CssParser)
    private static bool TryDouble(string s, out double v)
    {
        return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
    }
        // Optional viewport width used for simple @media (min/max-width) evaluation.
        public static double? MediaViewportWidth { get; set; }
        public static double? MediaViewportHeight { get; set; }
        public static double? MediaDppx { get; set; }
        // Optional color-scheme preference: "dark" or "light"
        public static string MediaPrefersColorScheme { get; set; }
        public static CssStylesheet Parse(string css, int sourceIndex)
        {
            var sheet = new CssStylesheet { SourceIndex = sourceIndex };
            if (string.IsNullOrWhiteSpace(css)) return sheet;
            // Preprocess: strip comments and process @media wrappers (min/max-width only)
            try
            {
                // remove /* comments */
                css = System.Text.RegularExpressions.Regex.Replace(css, @"/\*.*?\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);
                // remove @charset and @namespace rules
                css = System.Text.RegularExpressions.Regex.Replace(css, "@charset[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                css = System.Text.RegularExpressions.Regex.Replace(css, "@namespace[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                // (Very) basic @media handling
                css = FlattenSimpleMedia(css, MediaViewportWidth);
                // Keep @supports/@layer by simply flattening their wrappers (ignore conditions)
                css = System.Text.RegularExpressions.Regex.Replace(css, "@(supports|layer)[^{]*\\{", "{", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            catch { }

            int order = 0;
            int i = 0;
            while (i < css.Length)
            {
                int brace = css.IndexOf('{', i);
                if (brace < 0) break;

                string selectorPart = css.Substring(i, brace - i).Trim();
                int close = FindMatchingBrace(css, brace);
                if (close < 0) break;

                string body = css.Substring(brace + 1, close - brace - 1);
                var rule = new CssRule { SourceOrder = order++ };

                // selectors (comma-separated)
                var sels = selectorPart.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int s = 0; s < sels.Length; s++)
                {
                    var selText = sels[s].Trim();
                    // Handle pseudo-elements by attaching them to the last part of the selector
                    string pseudoElement = null;
                    if (selText.Contains("::"))
                    {
                        var parts = selText.Split(new[] { "::" }, StringSplitOptions.None);
                        selText = parts[0];
                        pseudoElement = parts[1];
                    }

                    var sel = ParseSelector(selText);
                    if (sel != null)
                    {
                        if (!string.IsNullOrEmpty(pseudoElement) && sel.Parts.Count > 0)
                        {
                            sel.Parts[sel.Parts.Count - 1].Pseudos.Add(new CssSelector.Pseudo { Name = pseudoElement });
                        }
                        rule.Selectors.Add(sel);
                    }
                }

                // declarations
                var decls = body.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int d = 0; d < decls.Length; d++)
                {
                    var part = decls[d].Trim();
                    if (part.Length == 0) continue;
                    int colon = part.IndexOf(':');
                    if (colon <= 0) continue;

                    var name = part.Substring(0, colon).Trim().ToLowerInvariant();
                    var value = part.Substring(colon + 1).Trim();
                    bool important = false;

                    int bang = value.LastIndexOf("!important", StringComparison.OrdinalIgnoreCase);
                    if (bang >= 0) { important = true; value = value.Remove(bang).Trim(); }

                    var cd = new CssDecl { Name = name, Value = value, Important = important };
                    rule.Decls.Add(cd);
                }

                if (rule.Selectors.Count > 0 && rule.Decls.Count > 0)
                    sheet.Rules.Add(rule);

                i = close + 1;
            }

            return sheet;
        }

        private static int FindMatchingBrace(string s, int open)
        {
            int depth = 0;
            for (int i = open; i < s.Length; i++)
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

        // Parse an+b arguments for :nth-*, supports 'odd', 'even', 'n', 'an+b', and integer.
        private static bool ParseNthArgument(string arg, out int a, out int b)
        {
            a = 0; b = 0;
            if (string.IsNullOrWhiteSpace(arg)) return false;
            var s = arg.Replace(" ", "").ToLowerInvariant();
            if (s == "odd") { a = 2; b = 1; return true; }
            if (s == "even") { a = 2; b = 0; return true; }
            if (s == "n") { a = 1; b = 0; return true; }
            int posN = s.IndexOf('n');
            if (posN >= 0)
            {
                var aPart = s.Substring(0, posN);
                var bPart = s.Substring(posN + 1);
                if (aPart == "+" || aPart == "" ) a = 1;
                else if (aPart == "-") a = -1;
                else if (!int.TryParse(aPart, out a)) return false;
                if (string.IsNullOrEmpty(bPart)) { b = 0; return true; }
                if (!int.TryParse(bPart, out b)) return false;
                return true;
            }
            return int.TryParse(s, out b) ? (a = 0) == 0 : false;
        }

        private static bool MatchesAnPlusB(int index1Based, int a, int b)
        {
            if (a == 0) return index1Based == b;
            var diff = index1Based - b;
            if (a > 0) return diff >= 0 && diff % a == 0;
            return diff <= 0 && diff % a == 0;
        }

        public static bool Matches(LiteElement el)
        {
            if (el == null || el.IsText) return false;
            // If we failed to parse and only have Raw, fall back to previous conservative heuristic
            if ((Parts == null || Parts.Count == 0) && !string.IsNullOrEmpty(Raw))
            {
                try
                {
                    // special-case :root to match the document root (html)
                    if (string.Equals(Raw.Trim(), ":root", StringComparison.OrdinalIgnoreCase))
                    {
                        return string.Equals(el.Tag, "html", StringComparison.OrdinalIgnoreCase);
                    }
                    // try id
                    var m = System.Text.RegularExpressions.Regex.Match(Raw, "#([A-Za-z0-9_-]+)");
                    if (m.Success)
                    {
                        string vid;
                        if (el.Attr != null && el.Attr.TryGetValue("id", out vid) && string.Equals(vid ?? "", m.Groups[1].Value, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    // try class presence (any one of many classes)
                    var clsMatches = System.Text.RegularExpressions.Regex.Matches(Raw, "\\.([A-Za-z0-9_-]+)");
                    if (clsMatches.Count > 0 && el.Attr != null)
                    {
                        string cls;
                        if (el.Attr.TryGetValue("class", out cls) && !string.IsNullOrWhiteSpace(cls))
                        {
                            var set = new HashSet<string>(cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                            for (int i = 0; i < clsMatches.Count; i++)
                            {
                                var name = clsMatches[i].Groups[1].Value;
                                if (set.Contains(name)) { return true; }
                            }
                        }
                    }

                    // try tag token at start
                    var mt = System.Text.RegularExpressions.Regex.Match(Raw.TrimStart(), "^([a-zA-Z0-9_-]+)");
                    if (mt.Success)
                    {
                        if (string.Equals(mt.Groups[1].Value, el.Tag, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                catch { }
                return false;
            }

            // Matching algorithm: start from the right-most part and walk the DOM according to combinators
            int idx = Parts.Count - 1;
            LiteElement current = el;
            if (!MatchSimplePart(Parts[idx], current)) return false;

            for (int p = idx; p > 0; p--)
            {
                var comb = Parts[p].CombinatorToPrev ?? ' ';
                var prevPart = Parts[p - 1];

                if (comb == ' ')
                {
                    // descendant: find an ancestor that matches
                    var anc = current.Parent;
                    bool found = false;
                    while (anc != null)
                    {
                        if (MatchSimplePart(prevPart, anc)) { found = true; current = anc; break; }
                        anc = anc.Parent;
                    }
                    if (!found) return false;
                }
                else if (comb == '>')
                {
                    var par = current.Parent;
                    if (par == null || !MatchSimplePart(prevPart, par)) return false;
                    current = par;
                }
                else if (comb == '+')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    if (idxChild <= 0) return false;
                    var sibling = par.Children[idxChild - 1];
                    if (!MatchSimplePart(prevPart, sibling)) return false;
                    current = sibling;
                }
                else if (comb == '~')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    bool found = false;
                    for (int s = idxChild - 1; s >= 0; s--)
                    {
                        var sib = par.Children[s];
                        if (MatchSimplePart(prevPart, sib)) { found = true; current = sib; break; }
                    }
                    if (!found) return false;
                }
                else
                {
                    // unknown combinator
                    return false;
                }
            }

            return true;
        }
    }

    public sealed class CssDecl
    {
        public string Name;
        public string Value;
        public bool Important;
    }

    // ---------------- Parser (basic) ----------------
public static class CssParser
{
    // Culture-invariant numeric parse helper (local to CssParser)
    private static bool TryDouble(string s, out double v)
    {
        return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
    }
        // Optional viewport width used for simple @media (min/max-width) evaluation.
        public static double? MediaViewportWidth { get; set; }
        public static double? MediaViewportHeight { get; set; }
        public static double? MediaDppx { get; set; }
        // Optional color-scheme preference: "dark" or "light"
        public static string MediaPrefersColorScheme { get; set; }
        public static CssStylesheet Parse(string css, int sourceIndex)
        {
            var sheet = new CssStylesheet { SourceIndex = sourceIndex };
            if (string.IsNullOrWhiteSpace(css)) return sheet;
            // Preprocess: strip comments and process @media wrappers (min/max-width only)
            try
            {
                // remove /* comments */
                css = System.Text.RegularExpressions.Regex.Replace(css, @"/\*.*?\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);
                // remove @charset and @namespace rules
                css = System.Text.RegularExpressions.Regex.Replace(css, "@charset[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                css = System.Text.RegularExpressions.Regex.Replace(css, "@namespace[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                // (Very) basic @media handling
                css = FlattenSimpleMedia(css, MediaViewportWidth);
                // Keep @supports/@layer by simply flattening their wrappers (ignore conditions)
                css = System.Text.RegularExpressions.Regex.Replace(css, "@(supports|layer)[^{]*\\{", "{", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            catch { }

            int order = 0;
            int i = 0;
            while (i < css.Length)
            {
                int brace = css.IndexOf('{', i);
                if (brace < 0) break;

                string selectorPart = css.Substring(i, brace - i).Trim();
                int close = FindMatchingBrace(css, brace);
                if (close < 0) break;

                string body = css.Substring(brace + 1, close - brace - 1);
                var rule = new CssRule { SourceOrder = order++ };

                // selectors (comma-separated)
                var sels = selectorPart.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int s = 0; s < sels.Length; s++)
                {
                    var selText = sels[s].Trim();
                    // Handle pseudo-elements by attaching them to the last part of the selector
                    string pseudoElement = null;
                    if (selText.Contains("::"))
                    {
                        var parts = selText.Split(new[] { "::" }, StringSplitOptions.None);
                        selText = parts[0];
                        pseudoElement = parts[1];
                    }

                    var sel = ParseSelector(selText);
                    if (sel != null)
                    {
                        if (!string.IsNullOrEmpty(pseudoElement) && sel.Parts.Count > 0)
                        {
                            sel.Parts[sel.Parts.Count - 1].Pseudos.Add(new CssSelector.Pseudo { Name = pseudoElement });
                        }
                        rule.Selectors.Add(sel);
                    }
                }

                // declarations
                var decls = body.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int d = 0; d < decls.Length; d++)
                {
                    var part = decls[d].Trim();
                    if (part.Length == 0) continue;
                    int colon = part.IndexOf(':');
                    if (colon <= 0) continue;

                    var name = part.Substring(0, colon).Trim().ToLowerInvariant();
                    var value = part.Substring(colon + 1).Trim();
                    bool important = false;

                    int bang = value.LastIndexOf("!important", StringComparison.OrdinalIgnoreCase);
                    if (bang >= 0) { important = true; value = value.Remove(bang).Trim(); }

                    var cd = new CssDecl { Name = name, Value = value, Important = important };
                    rule.Decls.Add(cd);
                }

                if (rule.Selectors.Count > 0 && rule.Decls.Count > 0)
                    sheet.Rules.Add(rule);

                i = close + 1;
            }

            return sheet;
        }

        private static int FindMatchingBrace(string s, int open)
        {
            int depth = 0;
            for (int i = open; i < s.Length; i++)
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

        // Parse an+b arguments for :nth-*, supports 'odd', 'even', 'n', 'an+b', and integer.
        private static bool ParseNthArgument(string arg, out int a, out int b)
        {
            a = 0; b = 0;
            if (string.IsNullOrWhiteSpace(arg)) return false;
            var s = arg.Replace(" ", "").ToLowerInvariant();
            if (s == "odd") { a = 2; b = 1; return true; }
            if (s == "even") { a = 2; b = 0; return true; }
            if (s == "n") { a = 1; b = 0; return true; }
            int posN = s.IndexOf('n');
            if (posN >= 0)
            {
                var aPart = s.Substring(0, posN);
                var bPart = s.Substring(posN + 1);
                if (aPart == "+" || aPart == "" ) a = 1;
                else if (aPart == "-") a = -1;
                else if (!int.TryParse(aPart, out a)) return false;
                if (string.IsNullOrEmpty(bPart)) { b = 0; return true; }
                if (!int.TryParse(bPart, out b)) return false;
                return true;
            }
            return int.TryParse(s, out b) ? (a = 0) == 0 : false;
        }

        private static bool MatchesAnPlusB(int index1Based, int a, int b)
        {
            if (a == 0) return index1Based == b;
            var diff = index1Based - b;
            if (a > 0) return diff >= 0 && diff % a == 0;
            return diff <= 0 && diff % a == 0;
        }

        public static bool Matches(LiteElement el)
        {
            if (el == null || el.IsText) return false;
            // If we failed to parse and only have Raw, fall back to previous conservative heuristic
            if ((Parts == null || Parts.Count == 0) && !string.IsNullOrEmpty(Raw))
            {
                try
                {
                    // special-case :root to match the document root (html)
                    if (string.Equals(Raw.Trim(), ":root", StringComparison.OrdinalIgnoreCase))
                    {
                        return string.Equals(el.Tag, "html", StringComparison.OrdinalIgnoreCase);
                    }
                    // try id
                    var m = System.Text.RegularExpressions.Regex.Match(Raw, "#([A-Za-z0-9_-]+)");
                    if (m.Success)
                    {
                        string vid;
                        if (el.Attr != null && el.Attr.TryGetValue("id", out vid) && string.Equals(vid ?? "", m.Groups[1].Value, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    // try class presence (any one of many classes)
                    var clsMatches = System.Text.RegularExpressions.Regex.Matches(Raw, "\\.([A-Za-z0-9_-]+)");
                    if (clsMatches.Count > 0 && el.Attr != null)
                    {
                        string cls;
                        if (el.Attr.TryGetValue("class", out cls) && !string.IsNullOrWhiteSpace(cls))
                        {
                            var set = new HashSet<string>(cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                            for (int i = 0; i < clsMatches.Count; i++)
                            {
                                var name = clsMatches[i].Groups[1].Value;
                                if (set.Contains(name)) { return true; }
                            }
                        }
                    }

                    // try tag token at start
                    var mt = System.Text.RegularExpressions.Regex.Match(Raw.TrimStart(), "^([a-zA-Z0-9_-]+)");
                    if (mt.Success)
                    {
                        if (string.Equals(mt.Groups[1].Value, el.Tag, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                catch { }
                return false;
            }

            // Matching algorithm: start from the right-most part and walk the DOM according to combinators
            int idx = Parts.Count - 1;
            LiteElement current = el;
            if (!MatchSimplePart(Parts[idx], current)) return false;

            for (int p = idx; p > 0; p--)
            {
                var comb = Parts[p].CombinatorToPrev ?? ' ';
                var prevPart = Parts[p - 1];

                if (comb == ' ')
                {
                    // descendant: find an ancestor that matches
                    var anc = current.Parent;
                    bool found = false;
                    while (anc != null)
                    {
                        if (MatchSimplePart(prevPart, anc)) { found = true; current = anc; break; }
                        anc = anc.Parent;
                    }
                    if (!found) return false;
                }
                else if (comb == '>')
                {
                    var par = current.Parent;
                    if (par == null || !MatchSimplePart(prevPart, par)) return false;
                    current = par;
                }
                else if (comb == '+')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    if (idxChild <= 0) return false;
                    var sibling = par.Children[idxChild - 1];
                    if (!MatchSimplePart(prevPart, sibling)) return false;
                    current = sibling;
                }
                else if (comb == '~')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    bool found = false;
                    for (int s = idxChild - 1; s >= 0; s--)
                    {
                        var sib = par.Children[s];
                        if (MatchSimplePart(prevPart, sib)) { found = true; current = sib; break; }
                    }
                    if (!found) return false;
                }
                else
                {
                    // unknown combinator
                    return false;
                }
            }

            return true;
        }
    }

    public sealed class CssDecl
    {
        public string Name;
        public string Value;
        public bool Important;
    }

    // ---------------- Parser (basic) ----------------
public static class CssParser
{
    // Culture-invariant numeric parse helper (local to CssParser)
    private static bool TryDouble(string s, out double v)
    {
        return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
    }
        // Optional viewport width used for simple @media (min/max-width) evaluation.
        public static double? MediaViewportWidth { get; set; }
        public static double? MediaViewportHeight { get; set; }
        public static double? MediaDppx { get; set; }
        // Optional color-scheme preference: "dark" or "light"
        public static string MediaPrefersColorScheme { get; set; }
        public static CssStylesheet Parse(string css, int sourceIndex)
        {
            var sheet = new CssStylesheet { SourceIndex = sourceIndex };
            if (string.IsNullOrWhiteSpace(css)) return sheet;
            // Preprocess: strip comments and process @media wrappers (min/max-width only)
            try
            {
                // remove /* comments */
                css = System.Text.RegularExpressions.Regex.Replace(css, @"/\*.*?\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);
                // remove @charset and @namespace rules
                css = System.Text.RegularExpressions.Regex.Replace(css, "@charset[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                css = System.Text.RegularExpressions.Regex.Replace(css, "@namespace[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                // (Very) basic @media handling
                css = FlattenSimpleMedia(css, MediaViewportWidth);
                // Keep @supports/@layer by simply flattening their wrappers (ignore conditions)
                css = System.Text.RegularExpressions.Regex.Replace(css, "@(supports|layer)[^{]*\\{", "{", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            catch { }

            int order = 0;
            int i = 0;
            while (i < css.Length)
            {
                int brace = css.IndexOf('{', i);
                if (brace < 0) break;

                string selectorPart = css.Substring(i, brace - i).Trim();
                int close = FindMatchingBrace(css, brace);
                if (close < 0) break;

                string body = css.Substring(brace + 1, close - brace - 1);
                var rule = new CssRule { SourceOrder = order++ };

                // selectors (comma-separated)
                var sels = selectorPart.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int s = 0; s < sels.Length; s++)
                {
                    var selText = sels[s].Trim();
                    // Handle pseudo-elements by attaching them to the last part of the selector
                    string pseudoElement = null;
                    if (selText.Contains("::"))
                    {
                        var parts = selText.Split(new[] { "::" }, StringSplitOptions.None);
                        selText = parts[0];
                        pseudoElement = parts[1];
                    }

                    var sel = ParseSelector(selText);
                    if (sel != null)
                    {
                        if (!string.IsNullOrEmpty(pseudoElement) && sel.Parts.Count > 0)
                        {
                            sel.Parts[sel.Parts.Count - 1].Pseudos.Add(new CssSelector.Pseudo { Name = pseudoElement });
                        }
                        rule.Selectors.Add(sel);
                    }
                }

                // declarations
                var decls = body.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int d = 0; d < decls.Length; d++)
                {
                    var part = decls[d].Trim();
                    if (part.Length == 0) continue;
                    int colon = part.IndexOf(':');
                    if (colon <= 0) continue;

                    var name = part.Substring(0, colon).Trim().ToLowerInvariant();
                    var value = part.Substring(colon + 1).Trim();
                    bool important = false;

                    int bang = value.LastIndexOf("!important", StringComparison.OrdinalIgnoreCase);
                    if (bang >= 0) { important = true; value = value.Remove(bang).Trim(); }

                    var cd = new CssDecl { Name = name, Value = value, Important = important };
                    rule.Decls.Add(cd);
                }

                if (rule.Selectors.Count > 0 && rule.Decls.Count > 0)
                    sheet.Rules.Add(rule);

                i = close + 1;
            }

            return sheet;
        }

        private static int FindMatchingBrace(string s, int open)
        {
            int depth = 0;
            for (int i = open; i < s.Length; i++)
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

        // Parse an+b arguments for :nth-*, supports 'odd', 'even', 'n', 'an+b', and integer.
        private static bool ParseNthArgument(string arg, out int a, out int b)
        {
            a = 0; b = 0;
            if (string.IsNullOrWhiteSpace(arg)) return false;
            var s = arg.Replace(" ", "").ToLowerInvariant();
            if (s == "odd") { a = 2; b = 1; return true; }
            if (s == "even") { a = 2; b = 0; return true; }
            if (s == "n") { a = 1; b = 0; return true; }
            int posN = s.IndexOf('n');
            if (posN >= 0)
            {
                var aPart = s.Substring(0, posN);
                var bPart = s.Substring(posN + 1);
                if (aPart == "+" || aPart == "" ) a = 1;
                else if (aPart == "-") a = -1;
                else if (!int.TryParse(aPart, out a)) return false;
                if (string.IsNullOrEmpty(bPart)) { b = 0; return true; }
                if (!int.TryParse(bPart, out b)) return false;
                return true;
            }
            return int.TryParse(s, out b) ? (a = 0) == 0 : false;
        }

        private static bool MatchesAnPlusB(int index1Based, int a, int b)
        {
            if (a == 0) return index1Based == b;
            var diff = index1Based - b;
            if (a > 0) return diff >= 0 && diff % a == 0;
            return diff <= 0 && diff % a == 0;
        }

        public static bool Matches(LiteElement el)
        {
            if (el == null || el.IsText) return false;
            // If we failed to parse and only have Raw, fall back to previous conservative heuristic
            if ((Parts == null || Parts.Count == 0) && !string.IsNullOrEmpty(Raw))
            {
                try
                {
                    // special-case :root to match the document root (html)
                    if (string.Equals(Raw.Trim(), ":root", StringComparison.OrdinalIgnoreCase))
                    {
                        return string.Equals(el.Tag, "html", StringComparison.OrdinalIgnoreCase);
                    }
                    // try id
                    var m = System.Text.RegularExpressions.Regex.Match(Raw, "#([A-Za-z0-9_-]+)");
                    if (m.Success)
                    {
                        string vid;
                        if (el.Attr != null && el.Attr.TryGetValue("id", out vid) && string.Equals(vid ?? "", m.Groups[1].Value, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    // try class presence (any one of many classes)
                    var clsMatches = System.Text.RegularExpressions.Regex.Matches(Raw, "\\.([A-Za-z0-9_-]+)");
                    if (clsMatches.Count > 0 && el.Attr != null)
                    {
                        string cls;
                        if (el.Attr.TryGetValue("class", out cls) && !string.IsNullOrWhiteSpace(cls))
                        {
                            var set = new HashSet<string>(cls.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                            for (int i = 0; i < clsMatches.Count; i++)
                            {
                                var name = clsMatches[i].Groups[1].Value;
                                if (set.Contains(name)) { return true; }
                            }
                        }
                    }

                    // try tag token at start
                    var mt = System.Text.RegularExpressions.Regex.Match(Raw.TrimStart(), "^([a-zA-Z0-9_-]+)");
                    if (mt.Success)
                    {
                        if (string.Equals(mt.Groups[1].Value, el.Tag, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                catch { }
                return false;
            }

            // Matching algorithm: start from the right-most part and walk the DOM according to combinators
            int idx = Parts.Count - 1;
            LiteElement current = el;
            if (!MatchSimplePart(Parts[idx], current)) return false;

            for (int p = idx; p > 0; p--)
            {
                var comb = Parts[p].CombinatorToPrev ?? ' ';
                var prevPart = Parts[p - 1];

                if (comb == ' ')
                {
                    // descendant: find an ancestor that matches
                    var anc = current.Parent;
                    bool found = false;
                    while (anc != null)
                    {
                        if (MatchSimplePart(prevPart, anc)) { found = true; current = anc; break; }
                        anc = anc.Parent;
                    }
                    if (!found) return false;
                }
                else if (comb == '>')
                {
                    var par = current.Parent;
                    if (par == null || !MatchSimplePart(prevPart, par)) return false;
                    current = par;
                }
                else if (comb == '+')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    if (idxChild <= 0) return false;
                    var sibling = par.Children[idxChild - 1];
                    if (!MatchSimplePart(prevPart, sibling)) return false;
                    current = sibling;
                }
                else if (comb == '~')
                {
                    var par = current.Parent;
                    if (par == null) return false;
                    int idxChild = par.Children.IndexOf(current);
                    bool found = false;
                    for (int s = idxChild - 1; s >= 0; s--)
                    {
                        var sib = par.Children[s];
                        if (MatchSimplePart(prevPart, sib)) { found = true; current = sib; break; }
                    }
                    if (!found) return false;
                }
                else
                {
                    // unknown combinator
                    return false;
                }
            }

            return true;
        }
    }

    public sealed class CssDecl
    {
        public string Name;
        public string Value;
        public bool Important;
    }

    // ---------------- Parser (basic) ----------------
public static class CssParser
{
    // Culture-invariant numeric parse helper (local to CssParser)
    private static bool TryDouble(string s, out double v)
    {
        return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
    }
        // Optional viewport width used for simple @media (min/max-width) evaluation.
        public static double? MediaViewportWidth { get; set; }
        public static double? MediaViewportHeight { get; set; }
        public static double? MediaDppx { get; set; }
        // Optional color-scheme preference: "dark" or "light"
        public static string MediaPrefersColorScheme { get; set; }
        public static CssStylesheet Parse(string css, int sourceIndex)
        {
            var sheet = new CssStylesheet { SourceIndex = sourceIndex };
            if (string.IsNullOrWhiteSpace(css)) return sheet;
            // Preprocess: strip comments and process @media wrappers (min/max-width only)
            try
            {
                // remove /* comments */
                css = System.Text.RegularExpressions.Regex.Replace(css, @"/\*.*?\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);
                // remove @charset and @namespace rules
                css = System.Text.RegularExpressions.Regex.Replace(css, "@charset[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                css = System.Text.RegularExpressions.Regex.Replace(css, "@namespace[^;]*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                // (Very) basic @media handling
                css = FlattenSimpleMedia(css, MediaViewportWidth);
                // Keep @supports/@layer by simply flattening their wrappers (ignore conditions)
                css = System.Text.RegularExpressions.Regex.Replace(css, "@(supports|layer)[^{]*\\{", "{", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            catch { }

            int order = 0;
            int i = 0;
            while (i < css.Length)
            {
                int brace = css.IndexOf('{', i);
                if (brace < 0) break;

                string selectorPart = css.Substring(i, brace - i).Trim();
                int close = FindMatchingBrace(css, brace);
                if (close < 0) break;

                string body = css.Substring(brace + 1, close - brace - 1);
                var rule = new CssRule { SourceOrder = order++ };

                // selectors (comma-separated)
                var sels = selectorPart.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                for (int s = 0; s < sels.Length; s++)
                {
                    var selText = sels[s].Trim();
                    // Handle pseudo-elements by attaching them to the last part of the selector
                    string pseudoElement = null;
                    if (selText.Contains("::"))
                    {
                        var parts = selText.Split(new[] { "::" }, StringSplitOptions.None);
                        selText = parts[0];
                        pseudoElement = parts[1];
                    }

                    var sel = ParseSelector(selText);
                    if (sel != null)
                    {
                        if (!string.IsNullOrEmpty(pseudoElement) && sel.Parts.Count > 0)
                        {
                            sel.Parts[sel.Parts.Count - 1].Pseudos.Add(new CssSelector.Pseudo { Name = pseudoElement });
                        }
                        rule.Selectors.Add(sel);
                    }
                }

                // declarations
                var decls = body.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int d = 0; d < decls.Length; d++)
                {
                    var part = decls[d].Trim();
                    if (part.Length == 0) continue;
                    int colon = part.IndexOf(':');
                    if (colon <= 0) continue;

                    var name = part.Substring(0, colon).Trim().ToLowerInvariant();
                    var value = part.Substring(colon + 1).Trim();
                    bool important = false;

                    int bang = value.LastIndexOf("!important", StringComparison.OrdinalIgnoreCase);
                    if (bang >= 0) { important = true; value = value.Remove(bang).Trim(); }

                    var cd = new CssDecl { Name = name, Value = value, Important = important };
                    rule.Decls.Add(cd);
                }

                if (rule.Selectors.Count > 0 && rule.Decls.Count > 0)
                    sheet.Rules.Add(rule);

                i = close + 1;
            }

            return sheet;
        }

        private static int FindMatchingBrace(string s, int open)
        {
            int depth = 0;
            for (int i = open; i < s.Length; i++)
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

        // Parse an+b arguments for :nth-*, supports 'odd', 'even', 'n', 'an+b', and integer.
        private static bool ParseNthArgument(string arg, out int a, out int b)
        {
            a = 0; b = 0;
            if (string.IsNullOrWhiteSpace(arg)) return false;
            var s = arg.Replace(" ", "").ToLowerInvariant();
            if (s == "odd") { a = 2; b = 1; return true; }
            if (s == "even") { a = 2; b = 0; return true; }
            if (s == "n") { a = 1; b = 0; return true; }
            int posN = s.IndexOf('n');
            if (posN >= 0)
            {
                var aPart = s.Substring(0, posN);
                var bPart = s.Substring(posN + 1);
                if (aPart == "+" || aPart == "" ) a = 1;
                else if (aPart == "-") a = -1;
                else if (!int.TryParse(aPart, out a)) return false;
                if (string.IsNullOrEmpty(bPart)) { b = 0; return true; }
                if (!int.TryParse(bPart, out b)) return false;
                return true;
            }
            return int.TryParse(s, out b) ? (a = 0) == 0 : false;
        }

        private static bool MatchesAnPlusB(int index1Based, int a, int b)
        {
            if (a == 0) return index1Based == b;
            var diff = index1Based - b;
            if (a > 0) return diff >= 0 && diff % a == 0;
            return diff <= 0 && diff % a == 0;
        }

        // Minimal media flattener: inline contents of @media blocks that match
        // Supports (max-width:Npx) and (min-width:Npx), optionally with 'screen' via 'and'.
        private static string FlattenSimpleMedia(string text, double? viewportWidth)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var s = text;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().ToLowerInvariant();

            // Named colors
            var named = GetNamedColor(s);
            if (named.HasValue) return named;

            // Hex: #rgb, #rgba, #rrggbb, #rrggbbaa
            if (s.StartsWith("#"))
            {
                try
                {
                    var hex = s.Substring(1);
                    if (hex.Length == 3) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
                    if (hex.Length == 4) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
                    if (hex.Length == 6) hex += "ff";
                    if (hex.Length == 8)
                    {
                        var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        var a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                }
                catch { }
            }

            // rgb(r,g,b) or rgba(r,g,b,a)
            if (s.StartsWith("rgb"))
            {
                try
                {
                    int open = s.IndexOf('('); int close = s.LastIndexOf(')');
                    if (open < 0 || close < 0) return null;
                    var parts = s.Substring(open + 1, close - open - 1).Split(',');
                    var r = ParseColorPart(parts[0]);
                    var g = ParseColorPart(parts[1]);
                    var b = ParseColorPart(parts[2]);
                    var a = parts.Length > 3 ? ParseAlphaPart(parts[3]) : 255;
                    return Windows.UI.Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b);
                }
                catch { }
            }

            return null;
        }

        private static int ParseColorPart(string s)
        {
            s = s.Trim();
            if (s.EndsWith("%"))
            {
                double p;
                if (TryDouble(s.TrimEnd('%'), out p)) return (int)Math.Max(0, Math.Min(255, p * 2.55));
            }
            int i; if (int.TryParse(s, out i)) return Math.Max(0, Math.Min(255, i));
            return 0;
        }

        private static int ParseAlphaPart(string s)
        {
            s = s.Trim();
            double d;
            if (TryDouble(s, out d)) return (int)Math.Max(0, Math.Min(255, d * 255));
            return 255;
        }

        private static Windows.UI.Color? GetNamedColor(string name)
        {
            switch (name)
            {
                case "transparent": return Windows.UI.Colors.Transparent;
                case "black": return Windows.UI.Colors.Black;
                case "white": return Windows.UI.Colors.White;
                case "red": return Windows.UI.Colors.Red;
                case "green": return Windows.UI.Colors.Green;
                case "blue": return Windows.UI.Colors.Blue;
                // Add more common colors
                case "silver": return Windows.UI.Color.FromArgb(255, 192, 192, 192);
                case "gray": return Windows.UI.Color.FromArgb(255, 128, 128, 128);
                case "maroon": return Windows.UI.Color.FromArgb(255, 128, 0, 0);
                case "yellow": return Windows.UI.Colors.Yellow;
                case "olive": return Windows.UI.Color.FromArgb(255, 128, 128, 0);
                case "purple": return Windows.UI.Colors.Purple;
                case "fuchsia": return Windows.UI.Color.FromArgb(255, 255, 0, 255);
                case "lime": return Windows.UI.Color.FromArgb(255, 0, 255, 0);
                case "teal": return Windows.UI.Color.FromArgb(255, 0, 128, 128);
                case "aqua": return Windows.UI.Color.FromArgb(255, 0, 255, 255);
                case "navy": return Windows.UI.Color.FromArgb(255, 0, 0, 128);
                default: return null;
            }
        }

        private static bool EvaluateMedia(string cond, double? viewportWidth)
        {
            try
            {
                var c = (cond ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(c)) return false;
                var parts = c.Split(new[] { "and" }, StringSplitOptions.RemoveEmptyEntries);
                bool ok = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i].Trim();
                    if (p == "screen" || p == "all") continue;
                    if (p.StartsWith("(") && p.EndsWith(")"))
                    {
                        var inner = p.Substring(1, p.Length - 2).Trim();
                        int colon = inner.IndexOf(':');
                        string name, val;
                        if (colon >= 0) { name = inner.Substring(0, colon).Trim(); val = inner.Substring(colon + 1).Trim(); }
                        else { name = inner.Trim(); val = string.Empty; }

                        if (name == "max-width" || name == "min-width")
                        {
                            double px = 0; var t = val;
                            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
                            TryDouble(t, out px);
                            var vw = viewportWidth ?? 0;
                            if (vw <= 0) { ok = false; break; }
                            if (name == "max-width") ok &= (vw <= px + 0.1); else ok &= (vw >= px - 0.1);
                            continue;
                        }
                        if (name == "max-device-width" || name == "min-device-width")
                        {
                            double px = 0; var t2 = val;
                            if (t2.EndsWith("px", System.StringComparison.OrdinalIgnoreCase)) t2 = t2.Substring(0, t2.Length - 2);
                            TryDouble(t2, out px);
                            var dvw = MediaViewportWidth ?? viewportWidth ?? 0;
                            if (dvw <= 0) { ok = false; break; }
                            if (name == "max-device-width") ok &= (dvw <= px + 0.1); else ok &= (dvw >= px - 0.1);
                            continue;
                        }
                        if (name == "orientation")
                        {
                            var vh = MediaViewportHeight ?? 0; var vw = MediaViewportWidth ?? 0;
                            if (vw <= 0 || vh <= 0) { ok = false; break; }
                            var v = (val ?? "").Trim();
                            bool isLandscape = vw >= vh;
                            if (string.Equals(v, "landscape", StringComparison.OrdinalIgnoreCase)) ok &= isLandscape;
                            else if (string.Equals(v, "portrait", StringComparison.OrdinalIgnoreCase)) ok &= !isLandscape;
                            else ok = false;
                            continue;
                        }
                        if (name == "min-resolution" || name == "max-resolution")
                        {
                            double want = 0; var s = (val ?? "").Trim().ToLowerInvariant();
                            if (s.EndsWith("dppx")) double.TryParse(s.Substring(0, s.Length - 4), out want);
                            else if (s.EndsWith("dpi")) { double t; if (double.TryParse(s.Substring(0, s.Length - 3), out t)) want = t / 96.0; }
                            var have = MediaDppx ?? 1.0; if (have <= 0) have = 1.0;
                            if (name == "min-resolution") ok &= (have >= want - 1e-3); else ok &= (have <= want + 1e-3);
                            continue;
                        }
                        if (name == "prefers-color-scheme")
                        {
                            var want = (val ?? "").Trim().ToLowerInvariant();
                            var have = (MediaPrefersColorScheme ?? "").Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(have)) have = "light";
                            ok &= (want == have);
                            continue;
                        }
                        ok = false; break;
                    }
                    ok = false; break;
                }
                return ok;
            }
            catch { return false; }
        }

        private static CssSelector ParseSelector(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var sel = new CssSelector { Raw = s };
            var parts = s.Split(new[] { ' ', '>', '+', '~' }, StringSplitOptions.RemoveEmptyEntries);
            int currentPos = 0;

            foreach (var pstr in parts)
            {
                var part = new CssSelector.Part();
                if (currentPos > 0)
                {
                    // Find the combinator that preceded this part
                    var combIndex = s.LastIndexOf(pstr, currentPos) - 1;
                    while (combIndex > 0 && char.IsWhiteSpace(s[combIndex])) combIndex--;
                    part.CombinatorToPrev = s[combIndex];
                }

                var remainder = pstr;
                // Basic parsing for tag, id, classes
                var m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]*)?#([a-zA-Z0-9_-]+)");
                if (m.Success)
                {
                    part.Tag = string.IsNullOrEmpty(m.Groups[1].Value) ? null : m.Groups[1].Value;
                    part.Id = m.Groups[2].Value;
                    remainder = remainder.Substring(m.Index + m.Length);
                }
                else
                {
                    m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]+)");
                    if (m.Success)
                    {
                        part.Tag = m.Groups[1].Value == "*" ? null : m.Groups[1].Value;
                        remainder = remainder.Substring(m.Index + m.Length);
                    }
                }

                var classMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\.([a-zA-Z0-9_-]+)");
                foreach (System.Text.RegularExpressions.Match cm in classMatches)
                {
                    part.Classes.Add(cm.Groups[1].Value);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\.([a-zA-Z0-9_-]+)", "");

                var attrMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\[([^\]]+)\]");
                foreach (System.Text.RegularExpressions.Match am in attrMatches)
                {
                    var attrContent = am.Groups[1].Value;
                    var attr = new CssSelector.AttrSelector();
                    var opMatch = System.Text.RegularExpressions.Regex.Match(attrContent, @"([a-zA-Z0-9_-]+)\s*([~|^$*]?=)\s*['""]?([^'""]+)['""]?");
                    if (opMatch.Success)
                    {
                        attr.Name = opMatch.Groups[1].Value;
                        attr.Op = opMatch.Groups[2].Value;
                        attr.Value = opMatch.Groups[3].Value;
                    }
                    else
                    {
                        attr.Name = attrContent;
                    }
                    part.Attrs.Add(attr);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\[([^\]]+)\]", "");

                var pseudoMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @":([a-zA-Z-]+)(?:\(([^)]+)\))?");
                foreach (System.Text.RegularExpressions.Match pm in pseudoMatches)
                {
                    var pseudo = new CssSelector.Pseudo { Name = pm.Groups[1].Value, Arg = pm.Groups[2].Value };
                    var name = (pseudo.Name ?? "").ToLowerInvariant();
                    if (name == "not" || name == "is" || name == "where" || name == "has")
                    {
                        pseudo.AnyInner = new List<CssSelector>();
                        var innerSelectors = pseudo.Arg.Split(',');
                        foreach (var innerSelStr in innerSelectors)
                        {
                            var innerSel = ParseSelector(innerSelStr.Trim());
                            if (innerSel != null)
                            {
                                pseudo.AnyInner.Add(innerSel);
                            }
                        }
                    }
                    part.Pseudos.Add(pseudo);
                }

                sel.Parts.Add(part);
                currentPos += pstr.Length;
            }

            return sel;
        }

        private static string FlattenSimpleMedia(string css, double? viewportWidth)
        {
            if (string.IsNullOrWhiteSpace(css)) return css;
            var s = css;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().ToLowerInvariant();

            // Named colors
            var named = GetNamedColor(s);
            if (named.HasValue) return named;

            // Hex: #rgb, #rgba, #rrggbb, #rrggbbaa
            if (s.StartsWith("#"))
            {
                try
                {
                    var hex = s.Substring(1);
                    if (hex.Length == 3) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
                    if (hex.Length == 4) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
                    if (hex.Length == 6) hex += "ff";
                    if (hex.Length == 8)
                    {
                        var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        var a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                }
                catch { }
            }

            // rgb(r,g,b) or rgba(r,g,b,a)
            if (s.StartsWith("rgb"))
            {
                try
                {
                    int open = s.IndexOf('('); int close = s.LastIndexOf(')');
                    if (open < 0 || close < 0) return null;
                    var parts = s.Substring(open + 1, close - open - 1).Split(',');
                    var r = ParseColorPart(parts[0]);
                    var g = ParseColorPart(parts[1]);
                    var b = ParseColorPart(parts[2]);
                    var a = parts.Length > 3 ? ParseAlphaPart(parts[3]) : 255;
                    return Windows.UI.Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b);
                }
                catch { }
            }

            return null;
        }

        private static int ParseColorPart(string s)
        {
            s = s.Trim();
            if (s.EndsWith("%"))
            {
                double p;
                if (TryDouble(s.TrimEnd('%'), out p)) return (int)Math.Max(0, Math.Min(255, p * 2.55));
            }
            int i; if (int.TryParse(s, out i)) return Math.Max(0, Math.Min(255, i));
            return 0;
        }

        private static int ParseAlphaPart(string s)
        {
            s = s.Trim();
            double d;
            if (TryDouble(s, out d)) return (int)Math.Max(0, Math.Min(255, d * 255));
            return 255;
        }

        private static Windows.UI.Color? GetNamedColor(string name)
        {
            switch (name)
            {
                case "transparent": return Windows.UI.Colors.Transparent;
                case "black": return Windows.UI.Colors.Black;
                case "white": return Windows.UI.Colors.White;
                case "red": return Windows.UI.Colors.Red;
                case "green": return Windows.UI.Colors.Green;
                case "blue": return Windows.UI.Colors.Blue;
                // Add more common colors
                case "silver": return Windows.UI.Color.FromArgb(255, 192, 192, 192);
                case "gray": return Windows.UI.Color.FromArgb(255, 128, 128, 128);
                case "maroon": return Windows.UI.Color.FromArgb(255, 128, 0, 0);
                case "yellow": return Windows.UI.Colors.Yellow;
                case "olive": return Windows.UI.Color.FromArgb(255, 128, 128, 0);
                case "purple": return Windows.UI.Colors.Purple;
                case "fuchsia": return Windows.UI.Color.FromArgb(255, 255, 0, 255);
                case "lime": return Windows.UI.Color.FromArgb(255, 0, 255, 0);
                case "teal": return Windows.UI.Color.FromArgb(255, 0, 128, 128);
                case "aqua": return Windows.UI.Color.FromArgb(255, 0, 255, 255);
                case "navy": return Windows.UI.Color.FromArgb(255, 0, 0, 128);
                default: return null;
            }
        }

        private static bool EvaluateMedia(string cond, double? viewportWidth)
        {
            try
            {
                var c = (cond ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(c)) return false;
                var parts = c.Split(new[] { "and" }, StringSplitOptions.RemoveEmptyEntries);
                bool ok = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i].Trim();
                    if (p == "screen" || p == "all") continue;
                    if (p.StartsWith("(") && p.EndsWith(")"))
                    {
                        var inner = p.Substring(1, p.Length - 2).Trim();
                        int colon = inner.IndexOf(':');
                        string name, val;
                        if (colon >= 0) { name = inner.Substring(0, colon).Trim(); val = inner.Substring(colon + 1).Trim(); }
                        else { name = inner.Trim(); val = string.Empty; }

                        if (name == "max-width" || name == "min-width")
                        {
                            double px = 0; var t = val;
                            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
                            TryDouble(t, out px);
                            var vw = viewportWidth ?? 0;
                            if (vw <= 0) { ok = false; break; }
                            if (name == "max-width") ok &= (vw <= px + 0.1); else ok &= (vw >= px - 0.1);
                            continue;
                        }
                        if (name == "max-device-width" || name == "min-device-width")
                        {
                            double px = 0; var t2 = val;
                            if (t2.EndsWith("px", System.StringComparison.OrdinalIgnoreCase)) t2 = t2.Substring(0, t2.Length - 2);
                            TryDouble(t2, out px);
                            var dvw = MediaViewportWidth ?? viewportWidth ?? 0;
                            if (dvw <= 0) { ok = false; break; }
                            if (name == "max-device-width") ok &= (dvw <= px + 0.1); else ok &= (dvw >= px - 0.1);
                            continue;
                        }
                        if (name == "orientation")
                        {
                            var vh = MediaViewportHeight ?? 0; var vw = MediaViewportWidth ?? 0;
                            if (vw <= 0 || vh <= 0) { ok = false; break; }
                            var v = (val ?? "").Trim();
                            bool isLandscape = vw >= vh;
                            if (string.Equals(v, "landscape", StringComparison.OrdinalIgnoreCase)) ok &= isLandscape;
                            else if (string.Equals(v, "portrait", StringComparison.OrdinalIgnoreCase)) ok &= !isLandscape;
                            else ok = false;
                            continue;
                        }
                        if (name == "min-resolution" || name == "max-resolution")
                        {
                            double want = 0; var s = (val ?? "").Trim().ToLowerInvariant();
                            if (s.EndsWith("dppx")) double.TryParse(s.Substring(0, s.Length - 4), out want);
                            else if (s.EndsWith("dpi")) { double t; if (double.TryParse(s.Substring(0, s.Length - 3), out t)) want = t / 96.0; }
                            var have = MediaDppx ?? 1.0; if (have <= 0) have = 1.0;
                            if (name == "min-resolution") ok &= (have >= want - 1e-3); else ok &= (have <= want + 1e-3);
                            continue;
                        }
                        if (name == "prefers-color-scheme")
                        {
                            var want = (val ?? "").Trim().ToLowerInvariant();
                            var have = (MediaPrefersColorScheme ?? "").Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(have)) have = "light";
                            ok &= (want == have);
                            continue;
                        }
                        ok = false; break;
                    }
                    ok = false; break;
                }
                return ok;
            }
            catch { return false; }
        }

        private static CssSelector ParseSelector(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var sel = new CssSelector { Raw = s };
            var parts = s.Split(new[] { ' ', '>', '+', '~' }, StringSplitOptions.RemoveEmptyEntries);
            int currentPos = 0;

            foreach (var pstr in parts)
            {
                var part = new CssSelector.Part();
                if (currentPos > 0)
                {
                    // Find the combinator that preceded this part
                    var combIndex = s.LastIndexOf(pstr, currentPos) - 1;
                    while (combIndex > 0 && char.IsWhiteSpace(s[combIndex])) combIndex--;
                    part.CombinatorToPrev = s[combIndex];
                }

                var remainder = pstr;
                // Basic parsing for tag, id, classes
                var m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]*)?#([a-zA-Z0-9_-]+)");
                if (m.Success)
                {
                    part.Tag = string.IsNullOrEmpty(m.Groups[1].Value) ? null : m.Groups[1].Value;
                    part.Id = m.Groups[2].Value;
                    remainder = remainder.Substring(m.Index + m.Length);
                }
                else
                {
                    m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]+)");
                    if (m.Success)
                    {
                        part.Tag = m.Groups[1].Value == "*" ? null : m.Groups[1].Value;
                        remainder = remainder.Substring(m.Index + m.Length);
                    }
                }

                var classMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\.([a-zA-Z0-9_-]+)");
                foreach (System.Text.RegularExpressions.Match cm in classMatches)
                {
                    part.Classes.Add(cm.Groups[1].Value);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\.([a-zA-Z0-9_-]+)", "");

                var attrMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\[([^\]]+)\]");
                foreach (System.Text.RegularExpressions.Match am in attrMatches)
                {
                    var attrContent = am.Groups[1].Value;
                    var attr = new CssSelector.AttrSelector();
                    var opMatch = System.Text.RegularExpressions.Regex.Match(attrContent, @"([a-zA-Z0-9_-]+)\s*([~|^$*]?=)\s*['""]?([^'""]+)['""]?");
                    if (opMatch.Success)
                    {
                        attr.Name = opMatch.Groups[1].Value;
                        attr.Op = opMatch.Groups[2].Value;
                        attr.Value = opMatch.Groups[3].Value;
                    }
                    else
                    {
                        attr.Name = attrContent;
                    }
                    part.Attrs.Add(attr);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\[([^\]]+)\]", "");

                var pseudoMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @":([a-zA-Z-]+)(?:\(([^)]+)\))?");
                foreach (System.Text.RegularExpressions.Match pm in pseudoMatches)
                {
                    var pseudo = new CssSelector.Pseudo { Name = pm.Groups[1].Value, Arg = pm.Groups[2].Value };
                    var name = (pseudo.Name ?? "").ToLowerInvariant();
                    if (name == "not" || name == "is" || name == "where" || name == "has")
                    {
                        pseudo.AnyInner = new List<CssSelector>();
                        var innerSelectors = pseudo.Arg.Split(',');
                        foreach (var innerSelStr in innerSelectors)
                        {
                            var innerSel = ParseSelector(innerSelStr.Trim());
                            if (innerSel != null)
                            {
                                pseudo.AnyInner.Add(innerSel);
                            }
                        }
                    }
                    part.Pseudos.Add(pseudo);
                }

                sel.Parts.Add(part);
                currentPos += pstr.Length;
            }

            return sel;
        }

        private static string FlattenSimpleMedia(string css, double? viewportWidth)
        {
            if (string.IsNullOrWhiteSpace(css)) return css;
            var s = css;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().ToLowerInvariant();

            // Named colors
            var named = GetNamedColor(s);
            if (named.HasValue) return named;

            // Hex: #rgb, #rgba, #rrggbb, #rrggbbaa
            if (s.StartsWith("#"))
            {
                try
                {
                    var hex = s.Substring(1);
                    if (hex.Length == 3) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
                    if (hex.Length == 4) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
                    if (hex.Length == 6) hex += "ff";
                    if (hex.Length == 8)
                    {
                        var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        var a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                }
                catch { }
            }

            // rgb(r,g,b) or rgba(r,g,b,a)
            if (s.StartsWith("rgb"))
            {
                try
                {
                    int open = s.IndexOf('('); int close = s.LastIndexOf(')');
                    if (open < 0 || close < 0) return null;
                    var parts = s.Substring(open + 1, close - open - 1).Split(',');
                    var r = ParseColorPart(parts[0]);
                    var g = ParseColorPart(parts[1]);
                    var b = ParseColorPart(parts[2]);
                    var a = parts.Length > 3 ? ParseAlphaPart(parts[3]) : 255;
                    return Windows.UI.Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b);
                }
                catch { }
            }

            return null;
        }

        private static int ParseColorPart(string s)
        {
            s = s.Trim();
            if (s.EndsWith("%"))
            {
                double p;
                if (TryDouble(s.TrimEnd('%'), out p)) return (int)Math.Max(0, Math.Min(255, p * 2.55));
            }
            int i; if (int.TryParse(s, out i)) return Math.Max(0, Math.Min(255, i));
            return 0;
        }

        private static int ParseAlphaPart(string s)
        {
            s = s.Trim();
            double d;
            if (TryDouble(s, out d)) return (int)Math.Max(0, Math.Min(255, d * 255));
            return 255;
        }

        private static Windows.UI.Color? GetNamedColor(string name)
        {
            switch (name)
            {
                case "transparent": return Windows.UI.Colors.Transparent;
                case "black": return Windows.UI.Colors.Black;
                case "white": return Windows.UI.Colors.White;
                case "red": return Windows.UI.Colors.Red;
                case "green": return Windows.UI.Colors.Green;
                case "blue": return Windows.UI.Colors.Blue;
                // Add more common colors
                case "silver": return Windows.UI.Color.FromArgb(255, 192, 192, 192);
                case "gray": return Windows.UI.Color.FromArgb(255, 128, 128, 128);
                case "maroon": return Windows.UI.Color.FromArgb(255, 128, 0, 0);
                case "yellow": return Windows.UI.Colors.Yellow;
                case "olive": return Windows.UI.Color.FromArgb(255, 128, 128, 0);
                case "purple": return Windows.UI.Colors.Purple;
                case "fuchsia": return Windows.UI.Color.FromArgb(255, 255, 0, 255);
                case "lime": return Windows.UI.Color.FromArgb(255, 0, 255, 0);
                case "teal": return Windows.UI.Color.FromArgb(255, 0, 128, 128);
                case "aqua": return Windows.UI.Color.FromArgb(255, 0, 255, 255);
                case "navy": return Windows.UI.Color.FromArgb(255, 0, 0, 128);
                default: return null;
            }
        }

        private static bool EvaluateMedia(string cond, double? viewportWidth)
        {
            try
            {
                var c = (cond ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(c)) return false;
                var parts = c.Split(new[] { "and" }, StringSplitOptions.RemoveEmptyEntries);
                bool ok = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i].Trim();
                    if (p == "screen" || p == "all") continue;
                    if (p.StartsWith("(") && p.EndsWith(")"))
                    {
                        var inner = p.Substring(1, p.Length - 2).Trim();
                        int colon = inner.IndexOf(':');
                        string name, val;
                        if (colon >= 0) { name = inner.Substring(0, colon).Trim(); val = inner.Substring(colon + 1).Trim(); }
                        else { name = inner.Trim(); val = string.Empty; }

                        if (name == "max-width" || name == "min-width")
                        {
                            double px = 0; var t = val;
                            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
                            TryDouble(t, out px);
                            var vw = viewportWidth ?? 0;
                            if (vw <= 0) { ok = false; break; }
                            if (name == "max-width") ok &= (vw <= px + 0.1); else ok &= (vw >= px - 0.1);
                            continue;
                        }
                        if (name == "max-device-width" || name == "min-device-width")
                        {
                            double px = 0; var t2 = val;
                            if (t2.EndsWith("px", System.StringComparison.OrdinalIgnoreCase)) t2 = t2.Substring(0, t2.Length - 2);
                            TryDouble(t2, out px);
                            var dvw = MediaViewportWidth ?? viewportWidth ?? 0;
                            if (dvw <= 0) { ok = false; break; }
                            if (name == "max-device-width") ok &= (dvw <= px + 0.1); else ok &= (dvw >= px - 0.1);
                            continue;
                        }
                        if (name == "orientation")
                        {
                            var vh = MediaViewportHeight ?? 0; var vw = MediaViewportWidth ?? 0;
                            if (vw <= 0 || vh <= 0) { ok = false; break; }
                            var v = (val ?? "").Trim();
                            bool isLandscape = vw >= vh;
                            if (string.Equals(v, "landscape", StringComparison.OrdinalIgnoreCase)) ok &= isLandscape;
                            else if (string.Equals(v, "portrait", StringComparison.OrdinalIgnoreCase)) ok &= !isLandscape;
                            else ok = false;
                            continue;
                        }
                        if (name == "min-resolution" || name == "max-resolution")
                        {
                            double want = 0; var s = (val ?? "").Trim().ToLowerInvariant();
                            if (s.EndsWith("dppx")) double.TryParse(s.Substring(0, s.Length - 4), out want);
                            else if (s.EndsWith("dpi")) { double t; if (double.TryParse(s.Substring(0, s.Length - 3), out t)) want = t / 96.0; }
                            var have = MediaDppx ?? 1.0; if (have <= 0) have = 1.0;
                            if (name == "min-resolution") ok &= (have >= want - 1e-3); else ok &= (have <= want + 1e-3);
                            continue;
                        }
                        if (name == "prefers-color-scheme")
                        {
                            var want = (val ?? "").Trim().ToLowerInvariant();
                            var have = (MediaPrefersColorScheme ?? "").Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(have)) have = "light";
                            ok &= (want == have);
                            continue;
                        }
                        ok = false; break;
                    }
                    ok = false; break;
                }
                return ok;
            }
            catch { return false; }
        }

        private static CssSelector ParseSelector(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var sel = new CssSelector { Raw = s };
            var parts = s.Split(new[] { ' ', '>', '+', '~' }, StringSplitOptions.RemoveEmptyEntries);
            int currentPos = 0;

            foreach (var pstr in parts)
            {
                var part = new CssSelector.Part();
                if (currentPos > 0)
                {
                    // Find the combinator that preceded this part
                    var combIndex = s.LastIndexOf(pstr, currentPos) - 1;
                    while (combIndex > 0 && char.IsWhiteSpace(s[combIndex])) combIndex--;
                    part.CombinatorToPrev = s[combIndex];
                }

                var remainder = pstr;
                // Basic parsing for tag, id, classes
                var m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]*)?#([a-zA-Z0-9_-]+)");
                if (m.Success)
                {
                    part.Tag = string.IsNullOrEmpty(m.Groups[1].Value) ? null : m.Groups[1].Value;
                    part.Id = m.Groups[2].Value;
                    remainder = remainder.Substring(m.Index + m.Length);
                }
                else
                {
                    m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]+)");
                    if (m.Success)
                    {
                        part.Tag = m.Groups[1].Value == "*" ? null : m.Groups[1].Value;
                        remainder = remainder.Substring(m.Index + m.Length);
                    }
                }

                var classMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\.([a-zA-Z0-9_-]+)");
                foreach (System.Text.RegularExpressions.Match cm in classMatches)
                {
                    part.Classes.Add(cm.Groups[1].Value);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\.([a-zA-Z0-9_-]+)", "");

                var attrMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\[([^\]]+)\]");
                foreach (System.Text.RegularExpressions.Match am in attrMatches)
                {
                    var attrContent = am.Groups[1].Value;
                    var attr = new CssSelector.AttrSelector();
                    var opMatch = System.Text.RegularExpressions.Regex.Match(attrContent, @"([a-zA-Z0-9_-]+)\s*([~|^$*]?=)\s*['""]?([^'""]+)['""]?");
                    if (opMatch.Success)
                    {
                        attr.Name = opMatch.Groups[1].Value;
                        attr.Op = opMatch.Groups[2].Value;
                        attr.Value = opMatch.Groups[3].Value;
                    }
                    else
                    {
                        attr.Name = attrContent;
                    }
                    part.Attrs.Add(attr);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\[([^\]]+)\]", "");

                var pseudoMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @":([a-zA-Z-]+)(?:\(([^)]+)\))?");
                foreach (System.Text.RegularExpressions.Match pm in pseudoMatches)
                {
                    var pseudo = new CssSelector.Pseudo { Name = pm.Groups[1].Value, Arg = pm.Groups[2].Value };
                    var name = (pseudo.Name ?? "").ToLowerInvariant();
                    if (name == "not" || name == "is" || name == "where" || name == "has")
                    {
                        pseudo.AnyInner = new List<CssSelector>();
                        var innerSelectors = pseudo.Arg.Split(',');
                        foreach (var innerSelStr in innerSelectors)
                        {
                            var innerSel = ParseSelector(innerSelStr.Trim());
                            if (innerSel != null)
                            {
                                pseudo.AnyInner.Add(innerSel);
                            }
                        }
                    }
                    part.Pseudos.Add(pseudo);
                }

                sel.Parts.Add(part);
                currentPos += pstr.Length;
            }

            return sel;
        }

        private static string FlattenSimpleMedia(string css, double? viewportWidth)
        {
            if (string.IsNullOrWhiteSpace(css)) return css;
            var s = css;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().ToLowerInvariant();

            // Named colors
            var named = GetNamedColor(s);
            if (named.HasValue) return named;

            // Hex: #rgb, #rgba, #rrggbb, #rrggbbaa
            if (s.StartsWith("#"))
            {
                try
                {
                    var hex = s.Substring(1);
                    if (hex.Length == 3) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
                    if (hex.Length == 4) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
                    if (hex.Length == 6) hex += "ff";
                    if (hex.Length == 8)
                    {
                        var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        var a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                }
                catch { }
            }

            // rgb(r,g,b) or rgba(r,g,b,a)
            if (s.StartsWith("rgb"))
            {
                try
                {
                    int open = s.IndexOf('('); int close = s.LastIndexOf(')');
                    if (open < 0 || close < 0) return null;
                    var parts = s.Substring(open + 1, close - open - 1).Split(',');
                    var r = ParseColorPart(parts[0]);
                    var g = ParseColorPart(parts[1]);
                    var b = ParseColorPart(parts[2]);
                    var a = parts.Length > 3 ? ParseAlphaPart(parts[3]) : 255;
                    return Windows.UI.Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b);
                }
                catch { }
            }

            return null;
        }

        private static int ParseColorPart(string s)
        {
            s = s.Trim();
            if (s.EndsWith("%"))
            {
                double p;
                if (TryDouble(s.TrimEnd('%'), out p)) return (int)Math.Max(0, Math.Min(255, p * 2.55));
            }
            int i; if (int.TryParse(s, out i)) return Math.Max(0, Math.Min(255, i));
            return 0;
        }

        private static int ParseAlphaPart(string s)
        {
            s = s.Trim();
            double d;
            if (TryDouble(s, out d)) return (int)Math.Max(0, Math.Min(255, d * 255));
            return 255;
        }

        private static Windows.UI.Color? GetNamedColor(string name)
        {
            switch (name)
            {
                case "transparent": return Windows.UI.Colors.Transparent;
                case "black": return Windows.UI.Colors.Black;
                case "white": return Windows.UI.Colors.White;
                case "red": return Windows.UI.Colors.Red;
                case "green": return Windows.UI.Colors.Green;
                case "blue": return Windows.UI.Colors.Blue;
                // Add more common colors
                case "silver": return Windows.UI.Color.FromArgb(255, 192, 192, 192);
                case "gray": return Windows.UI.Color.FromArgb(255, 128, 128, 128);
                case "maroon": return Windows.UI.Color.FromArgb(255, 128, 0, 0);
                case "yellow": return Windows.UI.Colors.Yellow;
                case "olive": return Windows.UI.Color.FromArgb(255, 128, 128, 0);
                case "purple": return Windows.UI.Colors.Purple;
                case "fuchsia": return Windows.UI.Color.FromArgb(255, 255, 0, 255);
                case "lime": return Windows.UI.Color.FromArgb(255, 0, 255, 0);
                case "teal": return Windows.UI.Color.FromArgb(255, 0, 128, 128);
                case "aqua": return Windows.UI.Color.FromArgb(255, 0, 255, 255);
                case "navy": return Windows.UI.Color.FromArgb(255, 0, 0, 128);
                default: return null;
            }
        }

        private static bool EvaluateMedia(string cond, double? viewportWidth)
        {
            try
            {
                var c = (cond ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(c)) return false;
                var parts = c.Split(new[] { "and" }, StringSplitOptions.RemoveEmptyEntries);
                bool ok = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i].Trim();
                    if (p == "screen" || p == "all") continue;
                    if (p.StartsWith("(") && p.EndsWith(")"))
                    {
                        var inner = p.Substring(1, p.Length - 2).Trim();
                        int colon = inner.IndexOf(':');
                        string name, val;
                        if (colon >= 0) { name = inner.Substring(0, colon).Trim(); val = inner.Substring(colon + 1).Trim(); }
                        else { name = inner.Trim(); val = string.Empty; }

                        if (name == "max-width" || name == "min-width")
                        {
                            double px = 0; var t = val;
                            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
                            TryDouble(t, out px);
                            var vw = viewportWidth ?? 0;
                            if (vw <= 0) { ok = false; break; }
                            if (name == "max-width") ok &= (vw <= px + 0.1); else ok &= (vw >= px - 0.1);
                            continue;
                        }
                        if (name == "max-device-width" || name == "min-device-width")
                        {
                            double px = 0; var t2 = val;
                            if (t2.EndsWith("px", System.StringComparison.OrdinalIgnoreCase)) t2 = t2.Substring(0, t2.Length - 2);
                            TryDouble(t2, out px);
                            var dvw = MediaViewportWidth ?? viewportWidth ?? 0;
                            if (dvw <= 0) { ok = false; break; }
                            if (name == "max-device-width") ok &= (dvw <= px + 0.1); else ok &= (dvw >= px - 0.1);
                            continue;
                        }
                        if (name == "orientation")
                        {
                            var vh = MediaViewportHeight ?? 0; var vw = MediaViewportWidth ?? 0;
                            if (vw <= 0 || vh <= 0) { ok = false; break; }
                            var v = (val ?? "").Trim();
                            bool isLandscape = vw >= vh;
                            if (string.Equals(v, "landscape", StringComparison.OrdinalIgnoreCase)) ok &= isLandscape;
                            else if (string.Equals(v, "portrait", StringComparison.OrdinalIgnoreCase)) ok &= !isLandscape;
                            else ok = false;
                            continue;
                        }
                        if (name == "min-resolution" || name == "max-resolution")
                        {
                            double want = 0; var s = (val ?? "").Trim().ToLowerInvariant();
                            if (s.EndsWith("dppx")) double.TryParse(s.Substring(0, s.Length - 4), out want);
                            else if (s.EndsWith("dpi")) { double t; if (double.TryParse(s.Substring(0, s.Length - 3), out t)) want = t / 96.0; }
                            var have = MediaDppx ?? 1.0; if (have <= 0) have = 1.0;
                            if (name == "min-resolution") ok &= (have >= want - 1e-3); else ok &= (have <= want + 1e-3);
                            continue;
                        }
                        if (name == "prefers-color-scheme")
                        {
                            var want = (val ?? "").Trim().ToLowerInvariant();
                            var have = (MediaPrefersColorScheme ?? "").Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(have)) have = "light";
                            ok &= (want == have);
                            continue;
                        }
                        ok = false; break;
                    }
                    ok = false; break;
                }
                return ok;
            }
            catch { return false; }
        }

        private static CssSelector ParseSelector(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var sel = new CssSelector { Raw = s };
            var parts = s.Split(new[] { ' ', '>', '+', '~' }, StringSplitOptions.RemoveEmptyEntries);
            int currentPos = 0;

            foreach (var pstr in parts)
            {
                var part = new CssSelector.Part();
                if (currentPos > 0)
                {
                    // Find the combinator that preceded this part
                    var combIndex = s.LastIndexOf(pstr, currentPos) - 1;
                    while (combIndex > 0 && char.IsWhiteSpace(s[combIndex])) combIndex--;
                    part.CombinatorToPrev = s[combIndex];
                }

                var remainder = pstr;
                // Basic parsing for tag, id, classes
                var m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]*)?#([a-zA-Z0-9_-]+)");
                if (m.Success)
                {
                    part.Tag = string.IsNullOrEmpty(m.Groups[1].Value) ? null : m.Groups[1].Value;
                    part.Id = m.Groups[2].Value;
                    remainder = remainder.Substring(m.Index + m.Length);
                }
                else
                {
                    m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]+)");
                    if (m.Success)
                    {
                        part.Tag = m.Groups[1].Value == "*" ? null : m.Groups[1].Value;
                        remainder = remainder.Substring(m.Index + m.Length);
                    }
                }

                var classMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\.([a-zA-Z0-9_-]+)");
                foreach (System.Text.RegularExpressions.Match cm in classMatches)
                {
                    part.Classes.Add(cm.Groups[1].Value);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\.([a-zA-Z0-9_-]+)", "");

                var attrMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\[([^\]]+)\]");
                foreach (System.Text.RegularExpressions.Match am in attrMatches)
                {
                    var attrContent = am.Groups[1].Value;
                    var attr = new CssSelector.AttrSelector();
                    var opMatch = System.Text.RegularExpressions.Regex.Match(attrContent, @"([a-zA-Z0-9_-]+)\s*([~|^$*]?=)\s*['""]?([^'""]+)['""]?");
                    if (opMatch.Success)
                    {
                        attr.Name = opMatch.Groups[1].Value;
                        attr.Op = opMatch.Groups[2].Value;
                        attr.Value = opMatch.Groups[3].Value;
                    }
                    else
                    {
                        attr.Name = attrContent;
                    }
                    part.Attrs.Add(attr);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\[([^\]]+)\]", "");

                var pseudoMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @":([a-zA-Z-]+)(?:\(([^)]+)\))?");
                foreach (System.Text.RegularExpressions.Match pm in pseudoMatches)
                {
                    var pseudo = new CssSelector.Pseudo { Name = pm.Groups[1].Value, Arg = pm.Groups[2].Value };
                    var name = (pseudo.Name ?? "").ToLowerInvariant();
                    if (name == "not" || name == "is" || name == "where" || name == "has")
                    {
                        pseudo.AnyInner = new List<CssSelector>();
                        var innerSelectors = pseudo.Arg.Split(',');
                        foreach (var innerSelStr in innerSelectors)
                        {
                            var innerSel = ParseSelector(innerSelStr.Trim());
                            if (innerSel != null)
                            {
                                pseudo.AnyInner.Add(innerSel);
                            }
                        }
                    }
                    part.Pseudos.Add(pseudo);
                }

                sel.Parts.Add(part);
                currentPos += pstr.Length;
            }

            return sel;
        }

        private static string FlattenSimpleMedia(string css, double? viewportWidth)
        {
            if (string.IsNullOrWhiteSpace(css)) return css;
            var s = css;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().ToLowerInvariant();

            // Named colors
            var named = GetNamedColor(s);
            if (named.HasValue) return named;

            // Hex: #rgb, #rgba, #rrggbb, #rrggbbaa
            if (s.StartsWith("#"))
            {
                try
                {
                    var hex = s.Substring(1);
                    if (hex.Length == 3) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
                    if (hex.Length == 4) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
                    if (hex.Length == 6) hex += "ff";
                    if (hex.Length == 8)
                    {
                        var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        var a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                }
                catch { }
            }

            // rgb(r,g,b) or rgba(r,g,b,a)
            if (s.StartsWith("rgb"))
            {
                try
                {
                    int open = s.IndexOf('('); int close = s.LastIndexOf(')');
                    if (open < 0 || close < 0) return null;
                    var parts = s.Substring(open + 1, close - open - 1).Split(',');
                    var r = ParseColorPart(parts[0]);
                    var g = ParseColorPart(parts[1]);
                    var b = ParseColorPart(parts[2]);
                    var a = parts.Length > 3 ? ParseAlphaPart(parts[3]) : 255;
                    return Windows.UI.Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b);
                }
                catch { }
            }

            return null;
        }

        private static int ParseColorPart(string s)
        {
            s = s.Trim();
            if (s.EndsWith("%"))
            {
                double p;
                if (TryDouble(s.TrimEnd('%'), out p)) return (int)Math.Max(0, Math.Min(255, p * 2.55));
            }
            int i; if (int.TryParse(s, out i)) return Math.Max(0, Math.Min(255, i));
            return 0;
        }

        private static int ParseAlphaPart(string s)
        {
            s = s.Trim();
            double d;
            if (TryDouble(s, out d)) return (int)Math.Max(0, Math.Min(255, d * 255));
            return 255;
        }

        private static Windows.UI.Color? GetNamedColor(string name)
        {
            switch (name)
            {
                case "transparent": return Windows.UI.Colors.Transparent;
                case "black": return Windows.UI.Colors.Black;
                case "white": return Windows.UI.Colors.White;
                case "red": return Windows.UI.Colors.Red;
                case "green": return Windows.UI.Colors.Green;
                case "blue": return Windows.UI.Colors.Blue;
                // Add more common colors
                case "silver": return Windows.UI.Color.FromArgb(255, 192, 192, 192);
                case "gray": return Windows.UI.Color.FromArgb(255, 128, 128, 128);
                case "maroon": return Windows.UI.Color.FromArgb(255, 128, 0, 0);
                case "yellow": return Windows.UI.Colors.Yellow;
                case "olive": return Windows.UI.Color.FromArgb(255, 128, 128, 0);
                case "purple": return Windows.UI.Colors.Purple;
                case "fuchsia": return Windows.UI.Color.FromArgb(255, 255, 0, 255);
                case "lime": return Windows.UI.Color.FromArgb(255, 0, 255, 0);
                case "teal": return Windows.UI.Color.FromArgb(255, 0, 128, 128);
                case "aqua": return Windows.UI.Color.FromArgb(255, 0, 255, 255);
                case "navy": return Windows.UI.Color.FromArgb(255, 0, 0, 128);
                default: return null;
            }
        }

        private static bool EvaluateMedia(string cond, double? viewportWidth)
        {
            try
            {
                var c = (cond ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(c)) return false;
                var parts = c.Split(new[] { "and" }, StringSplitOptions.RemoveEmptyEntries);
                bool ok = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i].Trim();
                    if (p == "screen" || p == "all") continue;
                    if (p.StartsWith("(") && p.EndsWith(")"))
                    {
                        var inner = p.Substring(1, p.Length - 2).Trim();
                        int colon = inner.IndexOf(':');
                        string name, val;
                        if (colon >= 0) { name = inner.Substring(0, colon).Trim(); val = inner.Substring(colon + 1).Trim(); }
                        else { name = inner.Trim(); val = string.Empty; }

                        if (name == "max-width" || name == "min-width")
                        {
                            double px = 0; var t = val;
                            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
                            TryDouble(t, out px);
                            var vw = viewportWidth ?? 0;
                            if (vw <= 0) { ok = false; break; }
                            if (name == "max-width") ok &= (vw <= px + 0.1); else ok &= (vw >= px - 0.1);
                            continue;
                        }
                        if (name == "max-device-width" || name == "min-device-width")
                        {
                            double px = 0; var t2 = val;
                            if (t2.EndsWith("px", System.StringComparison.OrdinalIgnoreCase)) t2 = t2.Substring(0, t2.Length - 2);
                            TryDouble(t2, out px);
                            var dvw = MediaViewportWidth ?? viewportWidth ?? 0;
                            if (dvw <= 0) { ok = false; break; }
                            if (name == "max-device-width") ok &= (dvw <= px + 0.1); else ok &= (dvw >= px - 0.1);
                            continue;
                        }
                        if (name == "orientation")
                        {
                            var vh = MediaViewportHeight ?? 0; var vw = MediaViewportWidth ?? 0;
                            if (vw <= 0 || vh <= 0) { ok = false; break; }
                            var v = (val ?? "").Trim();
                            bool isLandscape = vw >= vh;
                            if (string.Equals(v, "landscape", StringComparison.OrdinalIgnoreCase)) ok &= isLandscape;
                            else if (string.Equals(v, "portrait", StringComparison.OrdinalIgnoreCase)) ok &= !isLandscape;
                            else ok = false;
                            continue;
                        }
                        if (name == "min-resolution" || name == "max-resolution")
                        {
                            double want = 0; var s = (val ?? "").Trim().ToLowerInvariant();
                            if (s.EndsWith("dppx")) double.TryParse(s.Substring(0, s.Length - 4), out want);
                            else if (s.EndsWith("dpi")) { double t; if (double.TryParse(s.Substring(0, s.Length - 3), out t)) want = t / 96.0; }
                            var have = MediaDppx ?? 1.0; if (have <= 0) have = 1.0;
                            if (name == "min-resolution") ok &= (have >= want - 1e-3); else ok &= (have <= want + 1e-3);
                            continue;
                        }
                        if (name == "prefers-color-scheme")
                        {
                            var want = (val ?? "").Trim().ToLowerInvariant();
                            var have = (MediaPrefersColorScheme ?? "").Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(have)) have = "light";
                            ok &= (want == have);
                            continue;
                        }
                        ok = false; break;
                    }
                    ok = false; break;
                }
                return ok;
            }
            catch { return false; }
        }

        private static CssSelector ParseSelector(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var sel = new CssSelector { Raw = s };
            var parts = s.Split(new[] { ' ', '>', '+', '~' }, StringSplitOptions.RemoveEmptyEntries);
            int currentPos = 0;

            foreach (var pstr in parts)
            {
                var part = new CssSelector.Part();
                if (currentPos > 0)
                {
                    // Find the combinator that preceded this part
                    var combIndex = s.LastIndexOf(pstr, currentPos) - 1;
                    while (combIndex > 0 && char.IsWhiteSpace(s[combIndex])) combIndex--;
                    part.CombinatorToPrev = s[combIndex];
                }

                var remainder = pstr;
                // Basic parsing for tag, id, classes
                var m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]*)?#([a-zA-Z0-9_-]+)");
                if (m.Success)
                {
                    part.Tag = string.IsNullOrEmpty(m.Groups[1].Value) ? null : m.Groups[1].Value;
                    part.Id = m.Groups[2].Value;
                    remainder = remainder.Substring(m.Index + m.Length);
                }
                else
                {
                    m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]+)");
                    if (m.Success)
                    {
                        part.Tag = m.Groups[1].Value == "*" ? null : m.Groups[1].Value;
                        remainder = remainder.Substring(m.Index + m.Length);
                    }
                }

                var classMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\.([a-zA-Z0-9_-]+)");
                foreach (System.Text.RegularExpressions.Match cm in classMatches)
                {
                    part.Classes.Add(cm.Groups[1].Value);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\.([a-zA-Z0-9_-]+)", "");

                var attrMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\[([^\]]+)\]");
                foreach (System.Text.RegularExpressions.Match am in attrMatches)
                {
                    var attrContent = am.Groups[1].Value;
                    var attr = new CssSelector.AttrSelector();
                    var opMatch = System.Text.RegularExpressions.Regex.Match(attrContent, @"([a-zA-Z0-9_-]+)\s*([~|^$*]?=)\s*['""]?([^'""]+)['""]?");
                    if (opMatch.Success)
                    {
                        attr.Name = opMatch.Groups[1].Value;
                        attr.Op = opMatch.Groups[2].Value;
                        attr.Value = opMatch.Groups[3].Value;
                    }
                    else
                    {
                        attr.Name = attrContent;
                    }
                    part.Attrs.Add(attr);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\[([^\]]+)\]", "");

                var pseudoMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @":([a-zA-Z-]+)(?:\(([^)]+)\))?");
                foreach (System.Text.RegularExpressions.Match pm in pseudoMatches)
                {
                   
                    var pseudo = new CssSelector.Pseudo { Name = pm.Groups[1].Value, Arg = pm.Groups[2].Value };
                    var name = (pseudo.Name ?? "").ToLowerInvariant();
                    if (name == "not" || name == "is" || name == "where" || name == "has")
                    {
                        pseudo.AnyInner = new List<CssSelector>();
                        var innerSelectors = pseudo.Arg.Split(',');
                        foreach (var innerSelStr in innerSelectors)
                        {
                            var innerSel = ParseSelector(innerSelStr.Trim());
                            if (innerSel != null)
                            {
                                pseudo.AnyInner.Add(innerSel);
                            }
                        }
                    }
                    part.Pseudos.Add(pseudo);
                }

                sel.Parts.Add(part);
                currentPos += pstr.Length;
            }

            return sel;
        }

        private static string FlattenSimpleMedia(string css, double? viewportWidth)
        {
            if (string.IsNullOrWhiteSpace(css)) return css;
            var s = css;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().ToLowerInvariant();

            // Named colors
            var named = GetNamedColor(s);
            if (named.HasValue) return named;

            // Hex: #rgb, #rgba, #rrggbb, #rrggbbaa
            if (s.StartsWith("#"))
            {
                try
                {
                    var hex = s.Substring(1);
                    if (hex.Length == 3) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
                    if (hex.Length == 4) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
                    if (hex.Length == 6) hex += "ff";
                    if (hex.Length == 8)
                    {
                        var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        var a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                }
                catch { }
            }

            // rgb(r,g,b) or rgba(r,g,b,a)
            if (s.StartsWith("rgb"))
            {
                try
                {
                    int open = s.IndexOf('('); int close = s.LastIndexOf(')');
                    if (open < 0 || close < 0) return null;
                    var parts = s.Substring(open + 1, close - open - 1).Split(',');
                    var r = ParseColorPart(parts[0]);
                    var g = ParseColorPart(parts[1]);
                    var b = ParseColorPart(parts[2]);
                    var a = parts.Length > 3 ? ParseAlphaPart(parts[3]) : 255;
                    return Windows.UI.Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b);
                }
                catch { }
            }

            return null;
        }

        private static int ParseColorPart(string s)
        {
            s = s.Trim();
            if (s.EndsWith("%"))
            {
                double p;
                if (TryDouble(s.TrimEnd('%'), out p)) return (int)Math.Max(0, Math.Min(255, p * 2.55));
            }
            int i; if (int.TryParse(s, out i)) return Math.Max(0, Math.Min(255, i));
            return 0;
        }

        private static int ParseAlphaPart(string s)
        {
            s = s.Trim();
            double d;
            if (TryDouble(s, out d)) return (int)Math.Max(0, Math.Min(255, d * 255));
            return 255;
        }

        private static Windows.UI.Color? GetNamedColor(string name)
        {
            switch (name)
            {
                case "transparent": return Windows.UI.Colors.Transparent;
                case "black": return Windows.UI.Colors.Black;
                case "white": return Windows.UI.Colors.White;
                case "red": return Windows.UI.Colors.Red;
                case "green": return Windows.UI.Colors.Green;
                case "blue": return Windows.UI.Colors.Blue;
                // Add more common colors
                case "silver": return Windows.UI.Color.FromArgb(255, 192, 192, 192);
                case "gray": return Windows.UI.Color.FromArgb(255, 128, 128, 128);
                case "maroon": return Windows.UI.Color.FromArgb(255, 128, 0, 0);
                case "yellow": return Windows.UI.Colors.Yellow;
                case "olive": return Windows.UI.Color.FromArgb(255, 128, 128, 0);
                case "purple": return Windows.UI.Colors.Purple;
                case "fuchsia": return Windows.UI.Color.FromArgb(255, 255, 0, 255);
                case "lime": return Windows.UI.Color.FromArgb(255, 0, 255, 0);
                case "teal": return Windows.UI.Color.FromArgb(255, 0, 128, 128);
                case "aqua": return Windows.UI.Color.FromArgb(255, 0, 255, 255);
                case "navy": return Windows.UI.Color.FromArgb(255, 0, 0, 128);
                default: return null;
            }
        }

        private static bool EvaluateMedia(string cond, double? viewportWidth)
        {
            try
            {
                var c = (cond ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(c)) return false;
                var parts = c.Split(new[] { "and" }, StringSplitOptions.RemoveEmptyEntries);
                bool ok = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i].Trim();
                    if (p == "screen" || p == "all") continue;
                    if (p.StartsWith("(") && p.EndsWith(")"))
                    {
                        var inner = p.Substring(1, p.Length - 2).Trim();
                        int colon = inner.IndexOf(':');
                        string name, val;
                        if (colon >= 0) { name = inner.Substring(0, colon).Trim(); val = inner.Substring(colon + 1).Trim(); }
                        else { name = inner.Trim(); val = string.Empty; }

                        if (name == "max-width" || name == "min-width")
                        {
                            double px = 0; var t = val;
                            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
                            TryDouble(t, out px);
                            var vw = viewportWidth ?? 0;
                            if (vw <= 0) { ok = false; break; }
                            if (name == "max-width") ok &= (vw <= px + 0.1); else ok &= (vw >= px - 0.1);
                            continue;
                        }
                        if (name == "max-device-width" || name == "min-device-width")
                        {
                            double px = 0; var t2 = val;
                            if (t2.EndsWith("px", System.StringComparison.OrdinalIgnoreCase)) t2 = t2.Substring(0, t2.Length - 2);
                            TryDouble(t2, out px);
                            var dvw = MediaViewportWidth ?? viewportWidth ?? 0;
                            if (dvw <= 0) { ok = false; break; }
                            if (name == "max-device-width") ok &= (dvw <= px + 0.1); else ok &= (dvw >= px - 0.1);
                            continue;
                        }
                        if (name == "orientation")
                        {
                            var vh = MediaViewportHeight ?? 0; var vw = MediaViewportWidth ?? 0;
                            if (vw <= 0 || vh <= 0) { ok = false; break; }
                            var v = (val ?? "").Trim();
                            bool isLandscape = vw >= vh;
                            if (string.Equals(v, "landscape", StringComparison.OrdinalIgnoreCase)) ok &= isLandscape;
                            else if (string.Equals(v, "portrait", StringComparison.OrdinalIgnoreCase)) ok &= !isLandscape;
                            else ok = false;
                            continue;
                        }
                        if (name == "min-resolution" || name == "max-resolution")
                        {
                            double want = 0; var s = (val ?? "").Trim().ToLowerInvariant();
                            if (s.EndsWith("dppx")) double.TryParse(s.Substring(0, s.Length - 4), out want);
                            else if (s.EndsWith("dpi")) { double t; if (double.TryParse(s.Substring(0, s.Length - 3), out t)) want = t / 96.0; }
                            var have = MediaDppx ?? 1.0; if (have <= 0) have = 1.0;
                            if (name == "min-resolution") ok &= (have >= want - 1e-3); else ok &= (have <= want + 1e-3);
                            continue;
                        }
                        if (name == "prefers-color-scheme")
                        {
                            var want = (val ?? "").Trim().ToLowerInvariant();
                            var have = (MediaPrefersColorScheme ?? "").Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(have)) have = "light";
                            ok &= (want == have);
                            continue;
                        }
                        ok = false; break;
                    }
                    ok = false; break;
                }
                return ok;
            }
            catch { return false; }
        }

        private static CssSelector ParseSelector(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var sel = new CssSelector { Raw = s };
            var parts = s.Split(new[] { ' ', '>', '+', '~' }, StringSplitOptions.RemoveEmptyEntries);
            int currentPos = 0;

            foreach (var pstr in parts)
            {
                var part = new CssSelector.Part();
                if (currentPos > 0)
                {
                    // Find the combinator that preceded this part
                    var combIndex = s.LastIndexOf(pstr, currentPos) - 1;
                    while (combIndex > 0 && char.IsWhiteSpace(s[combIndex])) combIndex--;
                    part.CombinatorToPrev = s[combIndex];
                }

                var remainder = pstr;
                // Basic parsing for tag, id, classes
                var m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]*)?#([a-zA-Z0-9_-]+)");
                if (m.Success)
                {
                    part.Tag = string.IsNullOrEmpty(m.Groups[1].Value) ? null : m.Groups[1].Value;
                    part.Id = m.Groups[2].Value;
                    remainder = remainder.Substring(m.Index + m.Length);
                }
                else
                {
                    m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]+)");
                    if (m.Success)
                    {
                        part.Tag = m.Groups[1].Value == "*" ? null : m.Groups[1].Value;
                        remainder = remainder.Substring(m.Index + m.Length);
                    }
                }

                var classMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\.([a-zA-Z0-9_-]+)");
                foreach (System.Text.RegularExpressions.Match cm in classMatches)
                {
                    part.Classes.Add(cm.Groups[1].Value);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\.([a-zA-Z0-9_-]+)", "");

                var attrMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\[([^\]]+)\]");
                foreach (System.Text.RegularExpressions.Match am in attrMatches)
                {
                    var attrContent = am.Groups[1].Value;
                    var attr = new CssSelector.AttrSelector();
                    var opMatch = System.Text.RegularExpressions.Regex.Match(attrContent, @"([a-zA-Z0-9_-]+)\s*([~|^$*]?=)\s*['""]?([^'""]+)['""]?");
                    if (opMatch.Success)
                    {
                        attr.Name = opMatch.Groups[1].Value;
                        attr.Op = opMatch.Groups[2].Value;
                        attr.Value = opMatch.Groups[3].Value;
                    }
                    else
                    {
                        attr.Name = attrContent;
                    }
                    part.Attrs.Add(attr);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\[([^\]]+)\]", "");

                var pseudoMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @":([a-zA-Z-]+)(?:\(([^)]+)\))?");
                foreach (System.Text.RegularExpressions.Match pm in pseudoMatches)
                {
                    var pseudo = new CssSelector.Pseudo { Name = pm.Groups[1].Value, Arg = pm.Groups[2].Value };
                    var name = (pseudo.Name ?? "").ToLowerInvariant();
                    if (name == "not" || name == "is" || name == "where" || name == "has")
                    {
                        pseudo.AnyInner = new List<CssSelector>();
                        var innerSelectors = pseudo.Arg.Split(',');
                        foreach (var innerSelStr in innerSelectors)
                        {
                            var innerSel = ParseSelector(innerSelStr.Trim());
                            if (innerSel != null)
                            {
                                pseudo.AnyInner.Add(innerSel);
                            }
                        }
                    }
                    part.Pseudos.Add(pseudo);
                }

                sel.Parts.Add(part);
                currentPos += pstr.Length;
            }

            return sel;
        }

        private static string FlattenSimpleMedia(string css, double? viewportWidth)
        {
            if (string.IsNullOrWhiteSpace(css)) return css;
            var s = css;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().ToLowerInvariant();

            // Named colors
            var named = GetNamedColor(s);
            if (named.HasValue) return named;

            // Hex: #rgb, #rgba, #rrggbb, #rrggbbaa
            if (s.StartsWith("#"))
            {
                try
                {
                    var hex = s.Substring(1);
                    if (hex.Length == 3) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
                    if (hex.Length == 4) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
                    if (hex.Length == 6) hex += "ff";
                    if (hex.Length == 8)
                    {
                        var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        var a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                }
                catch { }
            }

            // rgb(r,g,b) or rgba(r,g,b,a)
            if (s.StartsWith("rgb"))
            {
                try
                {
                    int open = s.IndexOf('('); int close = s.LastIndexOf(')');
                    if (open < 0 || close < 0) return null;
                    var parts = s.Substring(open + 1, close - open - 1).Split(',');
                    var r = ParseColorPart(parts[0]);
                    var g = ParseColorPart(parts[1]);
                    var b = ParseColorPart(parts[2]);
                    var a = parts.Length > 3 ? ParseAlphaPart(parts[3]) : 255;
                    return Windows.UI.Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b);
                }
                catch { }
            }

            return null;
        }

        private static int ParseColorPart(string s)
        {
            s = s.Trim();
            if (s.EndsWith("%"))
            {
                double p;
                if (TryDouble(s.TrimEnd('%'), out p)) return (int)Math.Max(0, Math.Min(255, p * 2.55));
            }
            int i; if (int.TryParse(s, out i)) return Math.Max(0, Math.Min(255, i));
            return 0;
        }

        private static int ParseAlphaPart(string s)
        {
            s = s.Trim();
            double d;
            if (TryDouble(s, out d)) return (int)Math.Max(0, Math.Min(255, d * 255));
            return 255;
        }

        private static Windows.UI.Color? GetNamedColor(string name)
        {
            switch (name)
            {
                case "transparent": return Windows.UI.Colors.Transparent;
                case "black": return Windows.UI.Colors.Black;
                case "white": return Windows.UI.Colors.White;
                case "red": return Windows.UI.Colors.Red;
                case "green": return Windows.UI.Colors.Green;
                case "blue": return Windows.UI.Colors.Blue;
                // Add more common colors
                case "silver": return Windows.UI.Color.FromArgb(255, 192, 192, 192);
                case "gray": return Windows.UI.Color.FromArgb(255, 128, 128, 128);
                case "maroon": return Windows.UI.Color.FromArgb(255, 128, 0, 0);
                case "yellow": return Windows.UI.Colors.Yellow;
                case "olive": return Windows.UI.Color.FromArgb(255, 128, 128, 0);
                case "purple": return Windows.UI.Colors.Purple;
                case "fuchsia": return Windows.UI.Color.FromArgb(255, 255, 0, 255);
                case "lime": return Windows.UI.Color.FromArgb(255, 0, 255, 0);
                case "teal": return Windows.UI.Color.FromArgb(255, 0, 128, 128);
                case "aqua": return Windows.UI.Color.FromArgb(255, 0, 255, 255);
                case "navy": return Windows.UI.Color.FromArgb(255, 0, 0, 128);
                default: return null;
            }
        }

        private static bool EvaluateMedia(string cond, double? viewportWidth)
        {
            try
            {
                var c = (cond ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(c)) return false;
                var parts = c.Split(new[] { "and" }, StringSplitOptions.RemoveEmptyEntries);
                bool ok = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i].Trim();
                    if (p == "screen" || p == "all") continue;
                    if (p.StartsWith("(") && p.EndsWith(")"))
                    {
                        var inner = p.Substring(1, p.Length - 2).Trim();
                        int colon = inner.IndexOf(':');
                        string name, val;
                        if (colon >= 0) { name = inner.Substring(0, colon).Trim(); val = inner.Substring(colon + 1).Trim(); }
                        else { name = inner.Trim(); val = string.Empty; }

                        if (name == "max-width" || name == "min-width")
                        {
                            double px = 0; var t = val;
                            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
                            TryDouble(t, out px);
                            var vw = viewportWidth ?? 0;
                            if (vw <= 0) { ok = false; break; }
                            if (name == "max-width") ok &= (vw <= px + 0.1); else ok &= (vw >= px - 0.1);
                            continue;
                        }
                        if (name == "max-device-width" || name == "min-device-width")
                        {
                            double px = 0; var t2 = val;
                            if (t2.EndsWith("px", System.StringComparison.OrdinalIgnoreCase)) t2 = t2.Substring(0, t2.Length - 2);
                            TryDouble(t2, out px);
                            var dvw = MediaViewportWidth ?? viewportWidth ?? 0;
                            if (dvw <= 0) { ok = false; break; }
                            if (name == "max-device-width") ok &= (dvw <= px + 0.1); else ok &= (dvw >= px - 0.1);
                            continue;
                        }
                        if (name == "orientation")
                        {
                            var vh = MediaViewportHeight ?? 0; var vw = MediaViewportWidth ?? 0;
                            if (vw <= 0 || vh <= 0) { ok = false; break; }
                            var v = (val ?? "").Trim();
                            bool isLandscape = vw >= vh;
                            if (string.Equals(v, "landscape", StringComparison.OrdinalIgnoreCase)) ok &= isLandscape;
                            else if (string.Equals(v, "portrait", StringComparison.OrdinalIgnoreCase)) ok &= !isLandscape;
                            else ok = false;
                            continue;
                        }
                        if (name == "min-resolution" || name == "max-resolution")
                        {
                            double want = 0; var s = (val ?? "").Trim().ToLowerInvariant();
                            if (s.EndsWith("dppx")) double.TryParse(s.Substring(0, s.Length - 4), out want);
                            else if (s.EndsWith("dpi")) { double t; if (double.TryParse(s.Substring(0, s.Length - 3), out t)) want = t / 96.0; }
                            var have = MediaDppx ?? 1.0; if (have <= 0) have = 1.0;
                            if (name == "min-resolution") ok &= (have >= want - 1e-3); else ok &= (have <= want + 1e-3);
                            continue;
                        }
                        if (name == "prefers-color-scheme")
                        {
                            var want = (val ?? "").Trim().ToLowerInvariant();
                            var have = (MediaPrefersColorScheme ?? "").Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(have)) have = "light";
                            ok &= (want == have);
                            continue;
                        }
                        ok = false; break;
                    }
                    ok = false; break;
                }
                return ok;
            }
            catch { return false; }
        }

        private static CssSelector ParseSelector(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var sel = new CssSelector { Raw = s };
            var parts = s.Split(new[] { ' ', '>', '+', '~' }, StringSplitOptions.RemoveEmptyEntries);
            int currentPos = 0;

            foreach (var pstr in parts)
            {
                var part = new CssSelector.Part();
                if (currentPos > 0)
                {
                    // Find the combinator that preceded this part
                    var combIndex = s.LastIndexOf(pstr, currentPos) - 1;
                    while (combIndex > 0 && char.IsWhiteSpace(s[combIndex])) combIndex--;
                    part.CombinatorToPrev = s[combIndex];
                }

                var remainder = pstr;
                // Basic parsing for tag, id, classes
                var m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]*)?#([a-zA-Z0-9_-]+)");
                if (m.Success)
                {
                    part.Tag = string.IsNullOrEmpty(m.Groups[1].Value) ? null : m.Groups[1].Value;
                    part.Id = m.Groups[2].Value;
                    remainder = remainder.Substring(m.Index + m.Length);
                }
                else
                {
                    m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]+)");
                    if (m.Success)
                    {
                        part.Tag = m.Groups[1].Value == "*" ? null : m.Groups[1].Value;
                        remainder = remainder.Substring(m.Index + m.Length);
                    }
                }

                var classMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\.([a-zA-Z0-9_-]+)");
                foreach (System.Text.RegularExpressions.Match cm in classMatches)
                {
                    part.Classes.Add(cm.Groups[1].Value);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\.([a-zA-Z0-9_-]+)", "");

                var attrMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\[([^\]]+)\]");
                foreach (System.Text.RegularExpressions.Match am in attrMatches)
                {
                    var attrContent = am.Groups[1].Value;
                    var attr = new CssSelector.AttrSelector();
                    var opMatch = System.Text.RegularExpressions.Regex.Match(attrContent, @"([a-zA-Z0-9_-]+)\s*([~|^$*]?=)\s*['""]?([^'""]+)['""]?");
                    if (opMatch.Success)
                    {
                        attr.Name = opMatch.Groups[1].Value;
                        attr.Op = opMatch.Groups[2].Value;
                        attr.Value = opMatch.Groups[3].Value;
                    }
                    else
                    {
                        attr.Name = attrContent;
                    }
                    part.Attrs.Add(attr);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\[([^\]]+)\]", "");

                var pseudoMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @":([a-zA-Z-]+)(?:\(([^)]+)\))?");
                foreach (System.Text.RegularExpressions.Match pm in pseudoMatches)
                {
                    var pseudo = new CssSelector.Pseudo { Name = pm.Groups[1].Value, Arg = pm.Groups[2].Value };
                    var name = (pseudo.Name ?? "").ToLowerInvariant();
                    if (name == "not" || name == "is" || name == "where" || name == "has")
                    {
                        pseudo.AnyInner = new List<CssSelector>();
                        var innerSelectors = pseudo.Arg.Split(',');
                        foreach (var innerSelStr in innerSelectors)
                        {
                            var innerSel = ParseSelector(innerSelStr.Trim());
                            if (innerSel != null)
                            {
                                pseudo.AnyInner.Add(innerSel);
                            }
                        }
                    }
                    part.Pseudos.Add(pseudo);
                }

                sel.Parts.Add(part);
                currentPos += pstr.Length;
            }

            return sel;
        }

        private static string FlattenSimpleMedia(string css, double? viewportWidth)
        {
            if (string.IsNullOrWhiteSpace(css)) return css;
            var s = css;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().ToLowerInvariant();

            // Named colors
            var named = GetNamedColor(s);
            if (named.HasValue) return named;

            // Hex: #rgb, #rgba, #rrggbb, #rrggbbaa
            if (s.StartsWith("#"))
            {
                try
                {
                    var hex = s.Substring(1);
                    if (hex.Length == 3) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
                    if (hex.Length == 4) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
                    if (hex.Length == 6) hex += "ff";
                    if (hex.Length == 8)
                    {
                        var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        var a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                }
                catch { }
            }

            // rgb(r,g,b) or rgba(r,g,b,a)
            if (s.StartsWith("rgb"))
            {
                try
                {
                    int open = s.IndexOf('('); int close = s.LastIndexOf(')');
                    if (open < 0 || close < 0) return null;
                    var parts = s.Substring(open + 1, close - open - 1).Split(',');
                    var r = ParseColorPart(parts[0]);
                    var g = ParseColorPart(parts[1]);
                    var b = ParseColorPart(parts[2]);
                    var a = parts.Length > 3 ? ParseAlphaPart(parts[3]) : 255;
                    return Windows.UI.Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b);
                }
                catch { }
            }

            return null;
        }

        private static int ParseColorPart(string s)
        {
            s = s.Trim();
            if (s.EndsWith("%"))
            {
                double p;
                if (TryDouble(s.TrimEnd('%'), out p)) return (int)Math.Max(0, Math.Min(255, p * 2.55));
            }
            int i; if (int.TryParse(s, out i)) return Math.Max(0, Math.Min(255, i));
            return 0;
        }

        private static int ParseAlphaPart(string s)
        {
            s = s.Trim();
            double d;
            if (TryDouble(s, out d)) return (int)Math.Max(0, Math.Min(255, d * 255));
            return 255;
        }

        private static Windows.UI.Color? GetNamedColor(string name)
        {
            switch (name)
            {
                case "transparent": return Windows.UI.Colors.Transparent;
                case "black": return Windows.UI.Colors.Black;
                case "white": return Windows.UI.Colors.White;
                case "red": return Windows.UI.Colors.Red;
                case "green": return Windows.UI.Colors.Green;
                case "blue": return Windows.UI.Colors.Blue;
                // Add more common colors
                case "silver": return Windows.UI.Color.FromArgb(255, 192, 192, 192);
                case "gray": return Windows.UI.Color.FromArgb(255, 128, 128, 128);
                case "maroon": return Windows.UI.Color.FromArgb(255, 128, 0, 0);
                case "yellow": return Windows.UI.Colors.Yellow;
                case "olive": return Windows.UI.Color.FromArgb(255, 128, 128, 0);
                case "purple": return Windows.UI.Colors.Purple;
                case "fuchsia": return Windows.UI.Color.FromArgb(255, 255, 0, 255);
                case "lime": return Windows.UI.Color.FromArgb(255, 0, 255, 0);
                case "teal": return Windows.UI.Color.FromArgb(255, 0, 128, 128);
                case "aqua": return Windows.UI.Color.FromArgb(255, 0, 255, 255);
                case "navy": return Windows.UI.Color.FromArgb(255, 0, 0, 128);
                default: return null;
            }
        }

        private static bool EvaluateMedia(string cond, double? viewportWidth)
        {
            try
            {
                var c = (cond ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(c)) return false;
                var parts = c.Split(new[] { "and" }, StringSplitOptions.RemoveEmptyEntries);
                bool ok = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i].Trim();
                    if (p == "screen" || p == "all") continue;
                    if (p.StartsWith("(") && p.EndsWith(")"))
                    {
                        var inner = p.Substring(1, p.Length - 2).Trim();
                        int colon = inner.IndexOf(':');
                        string name, val;
                        if (colon >= 0) { name = inner.Substring(0, colon).Trim(); val = inner.Substring(colon + 1).Trim(); }
                        else { name = inner.Trim(); val = string.Empty; }

                        if (name == "max-width" || name == "min-width")
                        {
                            double px = 0; var t = val;
                            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
                            TryDouble(t, out px);
                            var vw = viewportWidth ?? 0;
                            if (vw <= 0) { ok = false; break; }
                            if (name == "max-width") ok &= (vw <= px + 0.1); else ok &= (vw >= px - 0.1);
                            continue;
                        }
                        if (name == "max-device-width" || name == "min-device-width")
                        {
                            double px = 0; var t2 = val;
                            if (t2.EndsWith("px", System.StringComparison.OrdinalIgnoreCase)) t2 = t2.Substring(0, t2.Length - 2);
                            TryDouble(t2, out px);
                            var dvw = MediaViewportWidth ?? viewportWidth ?? 0;
                            if (dvw <= 0) { ok = false; break; }
                            if (name == "max-device-width") ok &= (dvw <= px + 0.1); else ok &= (dvw >= px - 0.1);
                            continue;
                        }
                        if (name == "orientation")
                        {
                            var vh = MediaViewportHeight ?? 0; var vw = MediaViewportWidth ?? 0;
                            if (vw <= 0 || vh <= 0) { ok = false; break; }
                            var v = (val ?? "").Trim();
                            bool isLandscape = vw >= vh;
                            if (string.Equals(v, "landscape", StringComparison.OrdinalIgnoreCase)) ok &= isLandscape;
                            else if (string.Equals(v, "portrait", StringComparison.OrdinalIgnoreCase)) ok &= !isLandscape;
                            else ok = false;
                            continue;
                        }
                        if (name == "min-resolution" || name == "max-resolution")
                        {
                            double want = 0; var s = (val ?? "").Trim().ToLowerInvariant();
                            if (s.EndsWith("dppx")) double.TryParse(s.Substring(0, s.Length - 4), out want);
                            else if (s.EndsWith("dpi")) { double t; if (double.TryParse(s.Substring(0, s.Length - 3), out t)) want = t / 96.0; }
                            var have = MediaDppx ?? 1.0; if (have <= 0) have = 1.0;
                            if (name == "min-resolution") ok &= (have >= want - 1e-3); else ok &= (have <= want + 1e-3);
                            continue;
                        }
                        if (name == "prefers-color-scheme")
                        {
                            var want = (val ?? "").Trim().ToLowerInvariant();
                            var have = (MediaPrefersColorScheme ?? "").Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(have)) have = "light";
                            ok &= (want == have);
                            continue;
                        }
                        ok = false; break;
                    }
                    ok = false; break;
                }
                return ok;
            }
            catch { return false; }
        }

        private static CssSelector ParseSelector(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var sel = new CssSelector { Raw = s };
            var parts = s.Split(new[] { ' ', '>', '+', '~' }, StringSplitOptions.RemoveEmptyEntries);
            int currentPos = 0;

            foreach (var pstr in parts)
            {
                var part = new CssSelector.Part();
                if (currentPos > 0)
                {
                    // Find the combinator that preceded this part
                    var combIndex = s.LastIndexOf(pstr, currentPos) - 1;
                    while (combIndex > 0 && char.IsWhiteSpace(s[combIndex])) combIndex--;
                    part.CombinatorToPrev = s[combIndex];
                }

                var remainder = pstr;
                // Basic parsing for tag, id, classes
                var m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]*)?#([a-zA-Z0-9_-]+)");
                if (m.Success)
                {
                    part.Tag = string.IsNullOrEmpty(m.Groups[1].Value) ? null : m.Groups[1].Value;
                    part.Id = m.Groups[2].Value;
                    remainder = remainder.Substring(m.Index + m.Length);
                }
                else
                {
                    m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]+)");
                    if (m.Success)
                    {
                        part.Tag = m.Groups[1].Value == "*" ? null : m.Groups[1].Value;
                        remainder = remainder.Substring(m.Index + m.Length);
                    }
                }

                var classMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\.([a-zA-Z0-9_-]+)");
                foreach (System.Text.RegularExpressions.Match cm in classMatches)
                {
                    part.Classes.Add(cm.Groups[1].Value);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\.([a-zA-Z0-9_-]+)", "");

                var attrMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\[([^\]]+)\]");
                foreach (System.Text.RegularExpressions.Match am in attrMatches)
                {
                    var attrContent = am.Groups[1].Value;
                    var attr = new CssSelector.AttrSelector();
                    var opMatch = System.Text.RegularExpressions.Regex.Match(attrContent, @"([a-zA-Z0-9_-]+)\s*([~|^$*]?=)\s*['""]?([^'""]+)['""]?");
                    if (opMatch.Success)
                    {
                        attr.Name = opMatch.Groups[1].Value;
                        attr.Op = opMatch.Groups[2].Value;
                        attr.Value = opMatch.Groups[3].Value;
                    }
                    else
                    {
                        attr.Name = attrContent;
                    }
                    part.Attrs.Add(attr);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\[([^\]]+)\]", "");

                var pseudoMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @":([a-zA-Z-]+)(?:\(([^)]+)\))?");
                foreach (System.Text.RegularExpressions.Match pm in pseudoMatches)
                {
                    var pseudo = new CssSelector.Pseudo { Name = pm.Groups[1].Value, Arg = pm.Groups[2].Value };
                    var name = (pseudo.Name ?? "").ToLowerInvariant();
                    if (name == "not" || name == "is" || name == "where" || name == "has")
                    {
                        pseudo.AnyInner = new List<CssSelector>();
                        var innerSelectors = pseudo.Arg.Split(',');
                        foreach (var innerSelStr in innerSelectors)
                        {
                            var innerSel = ParseSelector(innerSelStr.Trim());
                            if (innerSel != null)
                            {
                                pseudo.AnyInner.Add(innerSel);
                            }
                        }
                    }
                    part.Pseudos.Add(pseudo);
                }

                sel.Parts.Add(part);
                currentPos += pstr.Length;
            }

            return sel;
        }

        private static string FlattenSimpleMedia(string css, double? viewportWidth)
        {
            if (string.IsNullOrWhiteSpace(css)) return css;
            var s = css;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().ToLowerInvariant();

            // Named colors
            var named = GetNamedColor(s);
            if (named.HasValue) return named;

            // Hex: #rgb, #rgba, #rrggbb, #rrggbbaa
            if (s.StartsWith("#"))
            {
                try
                {
                    var hex = s.Substring(1);
                    if (hex.Length == 3) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
                    if (hex.Length == 4) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
                    if (hex.Length == 6) hex += "ff";
                    if (hex.Length == 8)
                    {
                        var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        var a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                }
                catch { }
            }

            // rgb(r,g,b) or rgba(r,g,b,a)
            if (s.StartsWith("rgb"))
            {
                try
                {
                    int open = s.IndexOf('('); int close = s.LastIndexOf(')');
                    if (open < 0 || close < 0) return null;
                    var parts = s.Substring(open + 1, close - open - 1).Split(',');
                    var r = ParseColorPart(parts[0]);
                    var g = ParseColorPart(parts[1]);
                    var b = ParseColorPart(parts[2]);
                    var a = parts.Length > 3 ? ParseAlphaPart(parts[3]) : 255;
                    return Windows.UI.Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b);
                }
                catch { }
            }

            return null;
        }

        private static int ParseColorPart(string s)
        {
            s = s.Trim();
            if (s.EndsWith("%"))
            {
                double p;
                if (TryDouble(s.TrimEnd('%'), out p)) return (int)Math.Max(0, Math.Min(255, p * 2.55));
            }
            int i; if (int.TryParse(s, out i)) return Math.Max(0, Math.Min(255, i));
            return 0;
        }

        private static int ParseAlphaPart(string s)
        {
            s = s.Trim();
            double d;
            if (TryDouble(s, out d)) return (int)Math.Max(0, Math.Min(255, d * 255));
            return 255;
        }

        private static Windows.UI.Color? GetNamedColor(string name)
        {
            switch (name)
            {
                case "transparent": return Windows.UI.Colors.Transparent;
                case "black": return Windows.UI.Colors.Black;
                case "white": return Windows.UI.Colors.White;
                case "red": return Windows.UI.Colors.Red;
                case "green": return Windows.UI.Colors.Green;
                case "blue": return Windows.UI.Colors.Blue;
                // Add more common colors
                case "silver": return Windows.UI.Color.FromArgb(255, 192, 192, 192);
                case "gray": return Windows.UI.Color.FromArgb(255, 128, 128, 128);
                case "maroon": return Windows.UI.Color.FromArgb(255, 128, 0, 0);
                case "yellow": return Windows.UI.Colors.Yellow;
                case "olive": return Windows.UI.Color.FromArgb(255, 128, 128, 0);
                case "purple": return Windows.UI.Colors.Purple;
                case "fuchsia": return Windows.UI.Color.FromArgb(255, 255, 0, 255);
                case "lime": return Windows.UI.Color.FromArgb(255, 0, 255, 0);
                case "teal": return Windows.UI.Color.FromArgb(255, 0, 128, 128);
                case "aqua": return Windows.UI.Color.FromArgb(255, 0, 255, 255);
                case "navy": return Windows.UI.Color.FromArgb(255, 0, 0, 128);
                default: return null;
            }
        }

        private static bool EvaluateMedia(string cond, double? viewportWidth)
        {
            try
            {
                var c = (cond ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(c)) return false;
                var parts = c.Split(new[] { "and" }, StringSplitOptions.RemoveEmptyEntries);
                bool ok = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i].Trim();
                    if (p == "screen" || p == "all") continue;
                    if (p.StartsWith("(") && p.EndsWith(")"))
                    {
                        var inner = p.Substring(1, p.Length - 2).Trim();
                        int colon = inner.IndexOf(':');
                        string name, val;
                        if (colon >= 0) { name = inner.Substring(0, colon).Trim(); val = inner.Substring(colon + 1).Trim(); }
                        else { name = inner.Trim(); val = string.Empty; }

                        if (name == "max-width" || name == "min-width")
                        {
                            double px = 0; var t = val;
                            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
                            TryDouble(t, out px);
                            var vw = viewportWidth ?? 0;
                            if (vw <= 0) { ok = false; break; }
                            if (name == "max-width") ok &= (vw <= px + 0.1); else ok &= (vw >= px - 0.1);
                            continue;
                        }
                        if (name == "max-device-width" || name == "min-device-width")
                        {
                            double px = 0; var t2 = val;
                            if (t2.EndsWith("px", System.StringComparison.OrdinalIgnoreCase)) t2 = t2.Substring(0, t2.Length - 2);
                            TryDouble(t2, out px);
                            var dvw = MediaViewportWidth ?? viewportWidth ?? 0;
                            if (dvw <= 0) { ok = false; break; }
                            if (name == "max-device-width") ok &= (dvw <= px + 0.1); else ok &= (dvw >= px - 0.1);
                            continue;
                        }
                        if (name == "orientation")
                        {
                            var vh = MediaViewportHeight ?? 0; var vw = MediaViewportWidth ?? 0;
                            if (vw <= 0 || vh <= 0) { ok = false; break; }
                            var v = (val ?? "").Trim();
                            bool isLandscape = vw >= vh;
                            if (string.Equals(v, "landscape", StringComparison.OrdinalIgnoreCase)) ok &= isLandscape;
                            else if (string.Equals(v, "portrait", StringComparison.OrdinalIgnoreCase)) ok &= !isLandscape;
                            else ok = false;
                            continue;
                        }
                        if (name == "min-resolution" || name == "max-resolution")
                        {
                            double want = 0; var s = (val ?? "").Trim().ToLowerInvariant();
                            if (s.EndsWith("dppx")) double.TryParse(s.Substring(0, s.Length - 4), out want);
                            else if (s.EndsWith("dpi")) { double t; if (double.TryParse(s.Substring(0, s.Length - 3), out t)) want = t / 96.0; }
                            var have = MediaDppx ?? 1.0; if (have <= 0) have = 1.0;
                            if (name == "min-resolution") ok &= (have >= want - 1e-3); else ok &= (have <= want + 1e-3);
                            continue;
                        }
                        if (name == "prefers-color-scheme")
                        {
                            var want = (val ?? "").Trim().ToLowerInvariant();
                            var have = (MediaPrefersColorScheme ?? "").Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(have)) have = "light";
                            ok &= (want == have);
                            continue;
                        }
                        ok = false; break;
                    }
                    ok = false; break;
                }
                return ok;
            }
            catch { return false; }
        }

        private static CssSelector ParseSelector(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var sel = new CssSelector { Raw = s };
            var parts = s.Split(new[] { ' ', '>', '+', '~' }, StringSplitOptions.RemoveEmptyEntries);
            int currentPos = 0;

            foreach (var pstr in parts)
            {
                var part = new CssSelector.Part();
                if (currentPos > 0)
                {
                    // Find the combinator that preceded this part
                    var combIndex = s.LastIndexOf(pstr, currentPos) - 1;
                    while (combIndex > 0 && char.IsWhiteSpace(s[combIndex])) combIndex--;
                    part.CombinatorToPrev = s[combIndex];
                }

                var remainder = pstr;
                // Basic parsing for tag, id, classes
                var m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]*)?#([a-zA-Z0-9_-]+)");
                if (m.Success)
                {
                    part.Tag = string.IsNullOrEmpty(m.Groups[1].Value) ? null : m.Groups[1].Value;
                    part.Id = m.Groups[2].Value;
                    remainder = remainder.Substring(m.Index + m.Length);
                }
                else
                {
                    m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]+)");
                    if (m.Success)
                    {
                        part.Tag = m.Groups[1].Value == "*" ? null : m.Groups[1].Value;
                        remainder = remainder.Substring(m.Index + m.Length);
                    }
                }

                var classMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\.([a-zA-Z0-9_-]+)");
                foreach (System.Text.RegularExpressions.Match cm in classMatches)
                {
                    part.Classes.Add(cm.Groups[1].Value);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\.([a-zA-Z0-9_-]+)", "");

                var attrMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\[([^\]]+)\]");
                foreach (System.Text.RegularExpressions.Match am in attrMatches)
                {
                    var attrContent = am.Groups[1].Value;
                    var attr = new CssSelector.AttrSelector();
                    var opMatch = System.Text.RegularExpressions.Regex.Match(attrContent, @"([a-zA-Z0-9_-]+)\s*([~|^$*]?=)\s*['""]?([^'""]+)['""]?");
                    if (opMatch.Success)
                    {
                        attr.Name = opMatch.Groups[1].Value;
                        attr.Op = opMatch.Groups[2].Value;
                        attr.Value = opMatch.Groups[3].Value;
                    }
                    else
                    {
                        attr.Name = attrContent;
                    }
                    part.Attrs.Add(attr);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\[([^\]]+)\]", "");

                var pseudoMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @":([a-zA-Z-]+)(?:\(([^)]+)\))?");
                foreach (System.Text.RegularExpressions.Match pm in pseudoMatches)
                {
                    var pseudo = new CssSelector.Pseudo { Name = pm.Groups[1].Value, Arg = pm.Groups[2].Value };
                    var name = (pseudo.Name ?? "").ToLowerInvariant();
                    if (name == "not" || name == "is" || name == "where" || name == "has")
                    {
                        pseudo.AnyInner = new List<CssSelector>();
                        var innerSelectors = pseudo.Arg.Split(',');
                        foreach (var innerSelStr in innerSelectors)
                        {
                            var innerSel = ParseSelector(innerSelStr.Trim());
                            if (innerSel != null)
                            {
                                pseudo.AnyInner.Add(innerSel);
                            }
                        }
                    }
                    part.Pseudos.Add(pseudo);
                }

                sel.Parts.Add(part);
                currentPos += pstr.Length;
            }

            return sel;
        }

        private static string FlattenSimpleMedia(string css, double? viewportWidth)
        {
            if (string.IsNullOrWhiteSpace(css)) return css;
            var s = css;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().ToLowerInvariant();

            // Named colors
            var named = GetNamedColor(s);
            if (named.HasValue) return named;

            // Hex: #rgb, #rgba, #rrggbb, #rrggbbaa
            if (s.StartsWith("#"))
            {
                try
                {
                    var hex = s.Substring(1);
                    if (hex.Length == 3) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
                    if (hex.Length == 4) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
                    if (hex.Length == 6) hex += "ff";
                    if (hex.Length == 8)
                    {
                        var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        var a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                }
                catch { }
            }

            // rgb(r,g,b) or rgba(r,g,b,a)
            if (s.StartsWith("rgb"))
            {
                try
                {
                    int open = s.IndexOf('('); int close = s.LastIndexOf(')');
                    if (open < 0 || close < 0) return null;
                    var parts = s.Substring(open + 1, close - open - 1).Split(',');
                    var r = ParseColorPart(parts[0]);
                    var g = ParseColorPart(parts[1]);
                    var b = ParseColorPart(parts[2]);
                    var a = parts.Length > 3 ? ParseAlphaPart(parts[3]) : 255;
                    return Windows.UI.Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b);
                }
                catch { }
            }

            return null;
        }

        private static int ParseColorPart(string s)
        {
            s = s.Trim();
            if (s.EndsWith("%"))
            {
                double p;
                if (TryDouble(s.TrimEnd('%'), out p)) return (int)Math.Max(0, Math.Min(255, p * 2.55));
            }
            int i; if (int.TryParse(s, out i)) return Math.Max(0, Math.Min(255, i));
            return 0;
        }

        private static int ParseAlphaPart(string s)
        {
            s = s.Trim();
            double d;
            if (TryDouble(s, out d)) return (int)Math.Max(0, Math.Min(255, d * 255));
            return 255;
        }

        private static Windows.UI.Color? GetNamedColor(string name)
        {
            switch (name)
            {
                case "transparent": return Windows.UI.Colors.Transparent;
                case "black": return Windows.UI.Colors.Black;
                case "white": return Windows.UI.Colors.White;
                case "red": return Windows.UI.Colors.Red;
                case "green": return Windows.UI.Colors.Green;
                case "blue": return Windows.UI.Colors.Blue;
                // Add more common colors
                case "silver": return Windows.UI.Color.FromArgb(255, 192, 192, 192);
                case "gray": return Windows.UI.Color.FromArgb(255, 128, 128, 128);
                case "maroon": return Windows.UI.Color.FromArgb(255, 128, 0, 0);
                case "yellow": return Windows.UI.Colors.Yellow;
                case "olive": return Windows.UI.Color.FromArgb(255, 128, 128, 0);
                case "purple": return Windows.UI.Colors.Purple;
                case "fuchsia": return Windows.UI.Color.FromArgb(255, 255, 0, 255);
                case "lime": return Windows.UI.Color.FromArgb(255, 0, 255, 0);
                case "teal": return Windows.UI.Color.FromArgb(255, 0, 128, 128);
                case "aqua": return Windows.UI.Color.FromArgb(255, 0, 255, 255);
                case "navy": return Windows.UI.Color.FromArgb(255, 0, 0, 128);
                default: return null;
            }
        }

        private static bool EvaluateMedia(string cond, double? viewportWidth)
        {
            try
            {
                var c = (cond ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(c)) return false;
                var parts = c.Split(new[] { "and" }, StringSplitOptions.RemoveEmptyEntries);
                bool ok = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    var p = parts[i].Trim();
                    if (p == "screen" || p == "all") continue;
                    if (p.StartsWith("(") && p.EndsWith(")"))
                    {
                        var inner = p.Substring(1, p.Length - 2).Trim();
                        int colon = inner.IndexOf(':');
                        string name, val;
                        if (colon >= 0) { name = inner.Substring(0, colon).Trim(); val = inner.Substring(colon + 1).Trim(); }
                        else { name = inner.Trim(); val = string.Empty; }

                        if (name == "max-width" || name == "min-width")
                        {
                            double px = 0; var t = val;
                            if (t.EndsWith("px", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 2);
                            TryDouble(t, out px);
                            var vw = viewportWidth ?? 0;
                            if (vw <= 0) { ok = false; break; }
                            if (name == "max-width") ok &= (vw <= px + 0.1); else ok &= (vw >= px - 0.1);
                            continue;
                        }
                        if (name == "max-device-width" || name == "min-device-width")
                        {
                            double px = 0; var t2 = val;
                            if (t2.EndsWith("px", System.StringComparison.OrdinalIgnoreCase)) t2 = t2.Substring(0, t2.Length - 2);
                            TryDouble(t2, out px);
                            var dvw = MediaViewportWidth ?? viewportWidth ?? 0;
                            if (dvw <= 0) { ok = false; break; }
                            if (name == "max-device-width") ok &= (dvw <= px + 0.1); else ok &= (dvw >= px - 0.1);
                            continue;
                        }
                        if (name == "orientation")
                        {
                            var vh = MediaViewportHeight ?? 0; var vw = MediaViewportWidth ?? 0;
                            if (vw <= 0 || vh <= 0) { ok = false; break; }
                            var v = (val ?? "").Trim();
                            bool isLandscape = vw >= vh;
                            if (string.Equals(v, "landscape", StringComparison.OrdinalIgnoreCase)) ok &= isLandscape;
                            else if (string.Equals(v, "portrait", StringComparison.OrdinalIgnoreCase)) ok &= !isLandscape;
                            else ok = false;
                            continue;
                        }
                        if (name == "min-resolution" || name == "max-resolution")
                        {
                            double want = 0; var s = (val ?? "").Trim().ToLowerInvariant();
                            if (s.EndsWith("dppx")) double.TryParse(s.Substring(0, s.Length - 4), out want);
                            else if (s.EndsWith("dpi")) { double t; if (double.TryParse(s.Substring(0, s.Length - 3), out t)) want = t / 96.0; }
                            var have = MediaDppx ?? 1.0; if (have <= 0) have = 1.0;
                            if (name == "min-resolution") ok &= (have >= want - 1e-3); else ok &= (have <= want + 1e-3);
                            continue;
                        }
                        if (name == "prefers-color-scheme")
                        {
                            var want = (val ?? "").Trim().ToLowerInvariant();
                            var have = (MediaPrefersColorScheme ?? "").Trim().ToLowerInvariant();
                            if (string.IsNullOrEmpty(have)) have = "light";
                            ok &= (want == have);
                            continue;
                        }
                        ok = false; break;
                    }
                    ok = false; break;
                }
                return ok;
            }
            catch { return false; }
        }

        private static CssSelector ParseSelector(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var sel = new CssSelector { Raw = s };
            var parts = s.Split(new[] { ' ', '>', '+', '~' }, StringSplitOptions.RemoveEmptyEntries);
            int currentPos = 0;

            foreach (var pstr in parts)
            {
                var part = new CssSelector.Part();
                if (currentPos > 0)
                {
                    // Find the combinator that preceded this part
                    var combIndex = s.LastIndexOf(pstr, currentPos) - 1;
                    while (combIndex > 0 && char.IsWhiteSpace(s[combIndex])) combIndex--;
                    part.CombinatorToPrev = s[combIndex];
                }

                var remainder = pstr;
                // Basic parsing for tag, id, classes
                var m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]*)?#([a-zA-Z0-9_-]+)");
                if (m.Success)
                {
                    part.Tag = string.IsNullOrEmpty(m.Groups[1].Value) ? null : m.Groups[1].Value;
                    part.Id = m.Groups[2].Value;
                    remainder = remainder.Substring(m.Index + m.Length);
                }
                else
                {
                    m = System.Text.RegularExpressions.Regex.Match(remainder, @"^([a-zA-Z0-9*_-]+)");
                    if (m.Success)
                    {
                        part.Tag = m.Groups[1].Value == "*" ? null : m.Groups[1].Value;
                        remainder = remainder.Substring(m.Index + m.Length);
                    }
                }

                var classMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\.([a-zA-Z0-9_-]+)");
                foreach (System.Text.RegularExpressions.Match cm in classMatches)
                {
                    part.Classes.Add(cm.Groups[1].Value);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\.([a-zA-Z0-9_-]+)", "");

                var attrMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @"\[([^\]]+)\]");
                foreach (System.Text.RegularExpressions.Match am in attrMatches)
                {
                    var attrContent = am.Groups[1].Value;
                    var attr = new CssSelector.AttrSelector();
                    var opMatch = System.Text.RegularExpressions.Regex.Match(attrContent, @"([a-zA-Z0-9_-]+)\s*([~|^$*]?=)\s*['""]?([^'""]+)['""]?");
                    if (opMatch.Success)
                    {
                        attr.Name = opMatch.Groups[1].Value;
                        attr.Op = opMatch.Groups[2].Value;
                        attr.Value = opMatch.Groups[3].Value;
                    }
                    else
                    {
                        attr.Name = attrContent;
                    }
                    part.Attrs.Add(attr);
                }
                remainder = System.Text.RegularExpressions.Regex.Replace(remainder, @"\[([^\]]+)\]", "");

                var pseudoMatches = System.Text.RegularExpressions.Regex.Matches(remainder, @":([a-zA-Z-]+)(?:\(([^)]+)\))?");
                foreach (System.Text.RegularExpressions.Match pm in pseudoMatches)
                {
                    var pseudo = new CssSelector.Pseudo { Name = pm.Groups[1].Value, Arg = pm.Groups[2].Value };
                    var name = (pseudo.Name ?? "").ToLowerInvariant();
                    if (name == "not" || name == "is" || name == "where" || name == "has")
                    {
                        pseudo.AnyInner = new List<CssSelector>();
                        var innerSelectors = pseudo.Arg.Split(',');
                        foreach (var innerSelStr in innerSelectors)
                        {
                            var innerSel = ParseSelector(innerSelStr.Trim());
                            if (innerSel != null)
                            {
                                pseudo.AnyInner.Add(innerSel);
                            }
                        }
                    }
                    part.Pseudos.Add(pseudo);
                }

                sel.Parts.Add(part);
                currentPos += pstr.Length;
            }

            return sel;
        }

        private static string FlattenSimpleMedia(string css, double? viewportWidth)
        {
            if (string.IsNullOrWhiteSpace(css)) return css;
            var s = css;
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    sb.Append(s.Substring(i));
                    break;
                }

                // copy prefix
                sb.Append(s.Substring(i, at - i));

                // read condition up to the next '{'
                int condStart = at + 6; // after '@media'
                while (condStart < s.Length && char.IsWhiteSpace(s[condStart])) condStart++;
                int brace = s.IndexOf('{', condStart);
                if (brace < 0)
                {
                    sb.Append(s.Substring(at));
                    break;
                }

                string cond = s.Substring(condStart, brace - condStart).Trim();
                int close = FindMatchingBrace(s, brace);
                if (close < 0)
                {
                    i = brace + 1;
                    continue;
                }

                string body = s.Substring(brace + 1, close - brace - 1);

                bool include = EvaluateMedia(cond, viewportWidth);
                if (include) sb.Append(body);

                i = close + 1;
            }
            return sb.ToString();
        }

        public static Windows.UI.Color? ParseColor(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().ToLowerInvariant();

            // Named colors
            var named = GetNamedColor(s);
            if (named.HasValue) return named;

            // Hex: #rgb, #rgba, #rrggbb, #rrggbbaa
            if (s.StartsWith("#"))
            {
                try
                {
                    var hex = s.Substring(1);
                    if (hex.Length == 3) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
                    if (hex.Length == 4) hex = "" + hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3];
                    if (hex.Length == 6) hex += "ff";
                    if (hex.Length == 8)
                    {
                        var r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
                        var g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
                        var b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
                        var a = byte.Parse(hex.Substring(6, 2), NumberStyles.HexNumber);
                        return Windows.UI.Color.FromArgb(a, r, g, b);
                    }
                }
                catch { }
            }

            // rgb(r,g,b) or rgba(r,g,b,a)
            if (s.StartsWith("rgb"))
            {
                try
                {
                    int open = s.IndexOf('(');
                    int close = s.LastIndexOf(')');
                    if (open > 0 && close > open)
                    {
                        var inner = s.Substring(open + 1, close - open - 1);
                        var parts = inner.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 3)
                        {
                            Func<string, byte> comp = (raw) =>
                            {
                                raw = (raw ?? "").Trim();
                                if (raw.EndsWith("%", StringComparison.Ordinal))
                                {
                                    double p;
                                    if (double.TryParse(raw.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out p))
                                    {
                                        p = Math.Max(0, Math.Min(100, p));
                                        return (byte)Math.Round(255.0 * (p / 100.0));
                                    }
                                    return (byte)0;
                                }
                                double v;
                                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                                {
                                    v = Math.Max(0, Math.Min(255, v));
                                    return (byte)Math.Round(v);
                                }
                                int iv;
                                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                                {
                                    iv = Math.Max(0, Math.Min(255, iv));
                                    return (byte)iv;
                                }
                                return (byte)0;
                            };

                            var r = comp(parts[0]);
                            var g = comp(parts[1]);
                            var b = comp(parts[2]);
                            byte a = 255;
                            if (parts.Length >= 4)
                            {
                                var aRaw = (parts[3] ?? "").Trim();
                                if (aRaw.EndsWith("%", StringComparison.Ordinal))
                                {
                                    double p;
                                    if (double.TryParse(aRaw.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out p))
                                    {
                                        p = Math.Max(0, Math.Min(100, p));
                                        a = (byte)Math.Round(255.0 * (p / 100.0));
                                    }
                                }
                                else
                                {
                                    double av;
                                    if (double.TryParse(aRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out av))
                                    {
                                        av = Math.Max(0, Math.Min(1, av));
                                        a = (byte)Math.Round(255.0 * av);
                                    }
                                }
                            }
                            return Windows.UI.Color.FromArgb(a, r, g, b);
                        }
                    }
                }
                catch { }
            }

            return null;
        }

    } // end class CssParser

} // end namespace