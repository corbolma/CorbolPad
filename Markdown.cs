// Da Markdown a HTML per l'anteprima: CommonMark nelle parti di uso comune, più tabelle, liste di attività,
// barrato, indirizzi automatici e riquadri [!NOTE] come su GitHub. Nessuna dipendenza esterna.
//
// Il testo può arrivare da chiunque: l'HTML scritto nel documento passa solo se il tag è nell'elenco di quelli ammessi,
// con pochi attributi controllati (niente script, stili o eventi). I collegamenti diventano "about:link/N", con
// l'indirizzo vero in Links: decide l'app se e come aprirlo. Le immagini passano da ImageSource.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace CorbolPad
{
    class Markdown
    {
        public readonly List<string> Links = new List<string>();
        public readonly List<int> Lines = new List<int>();      // righe (da 0) in cui comincia un blocco: segnate con <div id="bN">
        public Func<string, string> ImageSource;                // indirizzo scritto nel documento -> src da usare, null = non mostrare

        // Limiti alle ricerche all'indietro e in avanti: un testo fatto apposta non deve tenere occupato il processore
        const int MaxLink = 4000, MaxOpeners = 100;
        const int MaxDepth = 24;    // annidamento massimo (citazioni, liste, collegamenti): oltre resta testo

        class Ref { public string Url, Title; }
        readonly Dictionary<string, Ref> refs = new Dictionary<string, Ref>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, int> slugs = new Dictionary<string, int>();

        static Regex Rx(string p, RegexOptions o = RegexOptions.None) { return new Regex(p, o | RegexOptions.CultureInvariant); }

        static readonly Regex rxAtx = Rx(@"^ {0,3}(#{1,6})(?:[ \t]+(.*))?$");
        static readonly Regex rxHr = Rx(@"^ {0,3}([-*_])(?:[ \t]*\1){2,}[ \t]*$");
        static readonly Regex rxFence = Rx(@"^( {0,3})(`{3,}|~{3,})[ \t]*(.*)$");
        static readonly Regex rxQuote = Rx(@"^ {0,3}> ?");
        static readonly Regex rxList = Rx(@"^( {0,3})([-+*]|\d{1,9}[.)])(?:( +)(.*)|)$");
        static readonly Regex rxSetext = Rx(@"^ {0,3}(=+|-+)[ \t]*$");
        static readonly Regex rxRef = Rx(@"^ {0,3}\[([^\[\]^][^\[\]]*)\]:[ \t]*(?:<([^<>]*)>|(\S+))(?:[ \t]+(?:""([^""]*)""|'([^']*)'|\(([^()]*)\)))?[ \t]*$");
        static readonly Regex rxTableRow = Rx(@"^ {0,3}\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$");
        static readonly Regex rxAlert = Rx(@"^\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\][ \t]*$", RegexOptions.IgnoreCase);
        static readonly Regex rxHtmlBlock = Rx(@"^ {0,3}(?:<!--|</?(?:address|article|aside|blockquote|body|center|details|dd|div|dl|dt|figcaption|figure|footer|form|h[1-6]|head|header|hr|html|iframe|li|link|main|meta|nav|ol|p|pre|script|section|style|summary|table|tbody|td|tfoot|th|thead|title|tr|ul|video)(?:[ \t/>]|$))", RegexOptions.IgnoreCase);
        static readonly Regex rxTagAlone = Rx(@"^ {0,3}</?[A-Za-z][A-Za-z0-9-]*(?:[ \t][^<>]*)?>[ \t]*$");

        // Tag HTML: nome e attributi
        static readonly Regex rxTag = Rx(@"\G<(/?)([A-Za-z][A-Za-z0-9-]*)((?:\s+[A-Za-z_:@][A-Za-z0-9_:.\-]*(?:\s*=\s*(?:""[^""]*""|'[^']*'|[^\s""'=<>`]+))?)*)\s*/?>");
        static readonly Regex rxAttr = Rx(@"([A-Za-z_:@][A-Za-z0-9_:.\-]*)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'=<>`]+)))?");
        static readonly Regex rxEntity = Rx(@"\G&(?:#[0-9]{1,7}|#[xX][0-9a-fA-F]{1,6}|[A-Za-z][A-Za-z0-9]{1,31});");
        static readonly Regex rxAutolink = Rx(@"\G<([A-Za-z][A-Za-z0-9+.\-]{1,31}:[^\s<>]*|[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+)>");
        static readonly Regex rxDropBlock = Rx(@"<(script|style|iframe|object|title|textarea|noscript|svg|select)\b.*?(?:</\1\s*>|\z)", RegexOptions.IgnoreCase | RegexOptions.Singleline);

        static readonly HashSet<string> okTags = new HashSet<string>((
            "a b big blockquote br caption center cite code dd del details dfn div dl dt em figcaption figure h1 h2 h3 h4 h5 h6 hr i img ins " +
            "kbd li mark ol p pre q s samp section small span strike strong sub summary sup table tbody td tfoot th thead tr tt u ul var").Split(' '));

        public static string Esc(string s)
        {
            var o = new StringBuilder(s.Length + 16);
            foreach (char c in s) EscChar(o, c);
            return o.ToString();
        }

        static void EscChar(StringBuilder o, char c)
        {
            switch (c)
            {
                case '&': o.Append("&amp;"); break;
                case '<': o.Append("&lt;"); break;
                case '>': o.Append("&gt;"); break;
                case '"': o.Append("&quot;"); break;
                case '\'': o.Append("&#39;"); break;
                case '\0': o.Append('\uFFFD'); break;
                default: o.Append(c); break;
            }
        }

        // ======================================================================= Blocchi

        public string ToHtml(string text)
        {
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(ExpandTabs).ToList();
            var o = new StringBuilder(text.Length * 2);
            int start = 0;
            // Intestazione YAML ("---" sulla prima riga): si mostra com'è
            if (lines[0].TrimEnd() == "---")
            {
                int end = lines.FindIndex(1, l => l.TrimEnd() == "---" || l.TrimEnd() == "...");
                if (end > 1 && Regex.IsMatch(lines[1], @"^[\w\-]+\s*:"))
                {
                    Mark(o, 0);
                    o.Append("<pre class=\"meta\"><code>").Append(Esc(string.Join("\n", lines.Skip(1).Take(end - 1)))).Append("</code></pre>\n");
                    start = end + 1;
                }
            }
            CollectRefs(lines, start);
            Blocks(lines.GetRange(start, lines.Count - start), start, o, 0, false);
            return o.ToString();
        }

        void Mark(StringBuilder o, int line)
        {
            o.Append("<div id=\"b").Append(line).Append("\"></div>");
            Lines.Add(line);
        }

        // Tabulazioni iniziali in spazi (ogni 4 colonne): i rientri si contano così
        static string ExpandTabs(string s)
        {
            int i = 0;
            while (i < s.Length && s[i] == ' ') i++;
            if (i == s.Length || s[i] != '\t') return s;
            int col = 0;
            for (i = 0; i < s.Length && (s[i] == ' ' || s[i] == '\t'); i++) col += s[i] == '\t' ? 4 - col % 4 : 1;
            return new string(' ', col) + s.Substring(i);
        }

        // Definizioni "[nome]: indirizzo", anche dopo il punto in cui si usano
        void CollectRefs(List<string> lines, int start)
        {
            string fence = null;
            for (int i = start; i < lines.Count; i++)
            {
                var f = rxFence.Match(lines[i]);
                if (fence != null) { if (ClosesFence(lines[i], fence)) fence = null; continue; }
                if (f.Success && IsFence(f)) { fence = f.Groups[2].Value; continue; }
                var m = rxRef.Match(lines[i]);
                if (!m.Success) continue;
                string k = RefKey(m.Groups[1].Value);
                if (!refs.ContainsKey(k))
                    refs[k] = new Ref { Url = Unescape(m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value), Title = Unescape(m.Groups[4].Value + m.Groups[5].Value + m.Groups[6].Value) };
            }
        }

        static string RefKey(string s) { return Regex.Replace(s.Trim(), @"\s+", " "); }

        static bool IsFence(Match f) { return f.Groups[2].Value[0] == '~' || f.Groups[3].Value.IndexOf('`') < 0; }

        static bool ClosesFence(string line, string fence)
        {
            string t = line.Trim();
            return Indent(line) < 4 && t.Length >= fence.Length && t.All(c => c == fence[0]);
        }

        static int Indent(string s) { int i = 0; while (i < s.Length && s[i] == ' ') i++; return i; }
        static bool Blank(string s) { return string.IsNullOrWhiteSpace(s); }
        static string Strip(string s, int n) { return s.Substring(Math.Min(n, Indent(s))); }

        // Riga che interrompe un paragrafo
        static bool StartsBlock(string s)
        {
            if (Indent(s) >= 4) return false;
            var f = rxFence.Match(s);
            if (f.Success && IsFence(f)) return true;
            if (rxAtx.IsMatch(s) || rxHr.IsMatch(s) || rxQuote.IsMatch(s) || rxHtmlBlock.IsMatch(s)) return true;
            var m = rxList.Match(s);
            return m.Success && !Blank(m.Groups[4].Value) && (!char.IsDigit(m.Groups[2].Value[0]) || m.Groups[2].Value.TrimEnd('.', ')') == "1");
        }

        // first = riga del documento da cui comincia il blocco, -1 se annidato; tight = paragrafi senza <p> (liste compatte)
        void Blocks(List<string> l, int first, StringBuilder o, int depth, bool tight)
        {
            int i = 0;
            while (i < l.Count)
            {
                string s = l[i];
                if (Blank(s)) { i++; continue; }
                if (first >= 0) Mark(o, first + i);

                if (Indent(s) >= 4)
                {
                    var code = new List<string>();
                    while (i < l.Count && (Blank(l[i]) || Indent(l[i]) >= 4)) code.Add(Strip(l[i++], 4));
                    while (Blank(code[code.Count - 1])) code.RemoveAt(code.Count - 1);
                    o.Append("<pre><code>").Append(Esc(string.Join("\n", code))).Append("</code></pre>\n");
                    continue;
                }
                Match m = rxFence.Match(s);
                if (m.Success && IsFence(m))
                {
                    var code = new List<string>();
                    for (i++; i < l.Count && !ClosesFence(l[i], m.Groups[2].Value); i++) code.Add(Strip(l[i], m.Groups[1].Length));
                    i++;
                    o.Append("<pre><code>").Append(Esc(string.Join("\n", code))).Append("</code></pre>\n");
                    continue;
                }
                m = rxAtx.Match(s);
                if (m.Success)
                {
                    Heading(o, m.Groups[1].Length, Regex.Replace(m.Groups[2].Value.Trim(), @"(?:^|[ \t]+)#+$", ""), depth);
                    i++;
                    continue;
                }
                if (rxHr.IsMatch(s)) { o.Append("<hr>\n"); i++; continue; }
                if (rxQuote.IsMatch(s) && depth < MaxDepth) { i = Quote(l, i, o, depth); continue; }
                if (rxList.IsMatch(s) && depth < MaxDepth) { i = ListBlock(l, i, o, depth); continue; }
                if (rxHtmlBlock.IsMatch(s) || (rxTagAlone.IsMatch(s) && okTags.Contains(Regex.Match(s, "[A-Za-z][A-Za-z0-9]*").Value.ToLowerInvariant())))
                { i = HtmlBlock(l, i, o); continue; }
                if (i + 1 < l.Count && s.IndexOf('|') >= 0 && rxTableRow.IsMatch(l[i + 1]) && Cells(s).Count == Cells(l[i + 1]).Count)
                { i = Table(l, i, o, depth); continue; }
                if (rxRef.IsMatch(s)) { i++; continue; }

                // Paragrafo, o titolo sottolineato con === / ---
                var par = new List<string> { s.TrimStart() };
                int level = 0;
                for (i++; i < l.Count && !Blank(l[i]); i++)
                {
                    m = rxSetext.Match(l[i]);
                    if (m.Success) { level = m.Groups[1].Value[0] == '=' ? 1 : 2; i++; break; }
                    if (StartsBlock(l[i])) break;
                    par.Add(l[i].TrimStart());
                }
                string text = string.Join("\n", par).TrimEnd();
                if (level > 0) Heading(o, level, text, depth);
                else if (tight) o.Append(Inline(text, depth)).Append('\n');
                else o.Append("<p>").Append(Inline(text, depth)).Append("</p>\n");
            }
        }

        void Heading(StringBuilder o, int level, string text, int depth)
        {
            string html = Inline(text, depth);
            string slug = Slug(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]*>", "")));
            int n;
            if (slugs.TryGetValue(slug, out n)) { slugs[slug] = n + 1; slug += "-" + n; } else slugs[slug] = 1;
            o.Append("<h").Append(level).Append(" id=\"h-").Append(Esc(slug)).Append("\">").Append(html).Append("</h").Append(level).Append(">\n");
        }

        // Come GitHub: minuscole, solo lettere, cifre, "-" e "_", spazi in "-"
        public static string Slug(string s)
        {
            var b = new StringBuilder();
            foreach (char c in s.Trim().ToLowerInvariant())
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') b.Append(c); else if (c == ' ') b.Append('-');
            return b.ToString();
        }

        int Quote(List<string> l, int i, StringBuilder o, int depth)
        {
            var inner = new List<string>();
            for (; i < l.Count; i++)
            {
                var q = rxQuote.Match(l[i]);
                if (q.Success) inner.Add(ExpandTabs(l[i].Substring(q.Length)));
                else if (!Blank(l[i]) && !Blank(inner[inner.Count - 1]) && !StartsBlock(l[i])) inner.Add(l[i].TrimStart());   // continua senza ">"
                else break;
            }
            var a = rxAlert.Match(inner[0]);
            if (a.Success)
            {
                string k = a.Groups[1].Value.ToLowerInvariant();
                o.Append("<blockquote class=\"").Append(k).Append("\"><p class=\"alert\">").Append(AlertName(k)).Append("</p>\n");
                inner.RemoveAt(0);
            }
            else o.Append("<blockquote>\n");
            Blocks(inner, -1, o, depth + 1, false);
            o.Append("</blockquote>\n");
            return i;
        }

        static string AlertName(string k)
        {
            switch (k)
            {
                case "tip": return Esc(L.T("Suggerimento", "Tip"));
                case "important": return Esc(L.T("Importante", "Important"));
                case "warning": return Esc(L.T("Avviso", "Warning"));
                case "caution": return Esc(L.T("Attenzione", "Caution"));
                default: return Esc(L.T("Nota", "Note"));
            }
        }

        int ListBlock(List<string> l, int i, StringBuilder o, int depth)
        {
            var m = rxList.Match(l[i]);
            string mark = m.Groups[2].Value;
            char type = mark[mark.Length - 1];      // cambiando segno comincia un'altra lista
            bool ordered = char.IsDigit(mark[0]), loose = false;
            var items = new List<List<string>>();
            while (i < l.Count)
            {
                m = rxList.Match(l[i]);
                if (!m.Success || rxHr.IsMatch(l[i])) break;
                string mk = m.Groups[2].Value;
                if (mk[mk.Length - 1] != type || char.IsDigit(mk[0]) != ordered) break;
                int sp = m.Groups[3].Length;
                bool empty = Blank(m.Groups[4].Value);
                if (sp > 4 || empty) sp = 1;
                int width = m.Groups[1].Length + mk.Length + sp;
                var item = new List<string> { empty ? "" : ExpandTabs(l[i].Substring(width)) };
                string fence = OpenFence(item[0], null);
                bool blank = false;
                for (i++; i < l.Count; i++)
                {
                    if (Blank(l[i])) { item.Add(""); blank = true; continue; }
                    if (Indent(l[i]) >= width)
                    {
                        string t = l[i].Substring(width);
                        if (blank && fence == null && Indent(t) == 0) loose = true;
                        fence = OpenFence(t, fence);
                        item.Add(t);
                    }
                    else if (!blank && fence == null && !StartsBlock(l[i]) && !rxList.IsMatch(l[i])) item.Add(l[i].TrimStart());
                    else break;
                    blank = false;
                }
                while (item.Count > 1 && item[item.Count - 1] == "") item.RemoveAt(item.Count - 1);
                items.Add(item);
                if (blank && i < l.Count)
                {
                    var next = rxList.Match(l[i]);
                    if (next.Success && !rxHr.IsMatch(l[i]) && next.Groups[2].Value[next.Groups[2].Length - 1] == type) loose = true;
                }
            }
            string tag = ordered ? "ol" : "ul", num = mark.TrimEnd('.', ')').TrimStart('0');
            o.Append('<').Append(tag);
            if (ordered && num != "1") o.Append(" start=\"").Append(num.Length == 0 ? "0" : num).Append('"');
            o.Append(">\n");
            foreach (var item in items)
            {
                var task = Regex.Match(item[0], @"^\[([ xX])\][ \t]+(?=\S)");
                if (task.Success)
                {
                    item[0] = item[0].Substring(task.Length);
                    o.Append("<li class=\"task\"><input type=\"checkbox\" disabled").Append(task.Groups[1].Value == " " ? "> " : " checked> ");
                }
                else o.Append("<li>");
                Blocks(item, -1, o, depth + 1, !loose);
                o.Append("</li>\n");
            }
            o.Append("</").Append(tag).Append(">\n");
            return i;
        }

        // Blocco di codice ancora aperto dopo questa riga (null = nessuno)
        static string OpenFence(string line, string fence)
        {
            if (fence != null) return ClosesFence(line, fence) ? null : fence;
            var f = rxFence.Match(line);
            return f.Success && IsFence(f) ? f.Groups[2].Value : null;
        }

        int HtmlBlock(List<string> l, int i, StringBuilder o)
        {
            string s = l[i].TrimStart();
            var raw = Regex.Match(s, @"^<(script|style|pre|textarea)\b", RegexOptions.IgnoreCase);
            string until = s.StartsWith("<!--") ? "-->" : raw.Success ? "</" + raw.Groups[1].Value : null;
            var b = new StringBuilder();
            for (; i < l.Count; i++)
            {
                if (until == null && Blank(l[i])) break;
                b.Append(l[i]).Append('\n');
                if (until != null && l[i].IndexOf(until, StringComparison.OrdinalIgnoreCase) >= 0) { i++; break; }
            }
            o.Append(Html(b.ToString()));
            return i;
        }

        static List<string> Cells(string row)
        {
            row = row.Trim();
            if (row.StartsWith("|")) row = row.Substring(1);
            var cells = new List<string>();
            var b = new StringBuilder();
            for (int i = 0; i < row.Length; i++)
            {
                if (row[i] == '\\' && i + 1 < row.Length)
                {
                    if (row[i + 1] != '|') b.Append('\\');
                    b.Append(row[++i]);
                }
                else if (row[i] == '|') { cells.Add(b.ToString().Trim()); b.Clear(); }
                else b.Append(row[i]);
            }
            if (b.ToString().Trim().Length > 0 || !row.EndsWith("|")) cells.Add(b.ToString().Trim());
            return cells;
        }

        int Table(List<string> l, int i, StringBuilder o, int depth)
        {
            var head = Cells(l[i]);
            var align = Cells(l[i + 1]).Select(c => c.EndsWith(":") ? (c.StartsWith(":") ? " align=\"center\"" : " align=\"right\"") : "").ToList();
            o.Append("<table><thead><tr>");
            for (int c = 0; c < head.Count; c++) o.Append("<th").Append(align[c]).Append('>').Append(Inline(head[c], depth)).Append("</th>");
            o.Append("</tr></thead><tbody>\n");
            for (i += 2; i < l.Count && !Blank(l[i]) && !StartsBlock(l[i]); i++)
            {
                var row = Cells(l[i]);
                o.Append("<tr>");
                for (int c = 0; c < head.Count; c++)
                    o.Append("<td").Append(align[c]).Append('>').Append(c < row.Count ? Inline(row[c], depth) : "").Append("</td>");
                o.Append("</tr>\n");
            }
            o.Append("</tbody></table>\n");
            return i;
        }

        // ======================================================================= HTML scritto nel documento

        string Html(string s)
        {
            s = rxDropBlock.Replace(s, "");
            var o = new StringBuilder();
            for (int i = 0; i < s.Length; )
            {
                if (s[i] == '<')
                {
                    if (string.CompareOrdinal(s, i, "<!--", 0, 4) == 0)
                    {
                        int e = s.IndexOf("-->", i + 4, StringComparison.Ordinal);
                        if (e < 0) break;
                        i = e + 3;
                        continue;
                    }
                    var m = rxTag.Match(s, i);
                    if (m.Success) { o.Append(Tag(m)); i += m.Length; continue; }
                }
                else if (s[i] == '&')
                {
                    var m = rxEntity.Match(s, i);
                    if (m.Success) { o.Append(m.Value); i += m.Length; continue; }
                }
                EscChar(o, s[i++]);
            }
            return o.ToString();
        }

        // Riscrive il tag da zero: solo nomi e attributi ammessi, valori controllati
        string Tag(Match m)
        {
            string name = m.Groups[2].Value.ToLowerInvariant();
            if (!okTags.Contains(name)) return "";
            if (m.Groups[1].Length > 0) return name == "br" || name == "img" || name == "hr" ? "" : "</" + name + ">";
            var at = new Dictionary<string, string>();
            foreach (Match a in rxAttr.Matches(m.Groups[3].Value))
            {
                string k = a.Groups[1].Value.ToLowerInvariant();
                if (!at.ContainsKey(k)) at[k] = WebUtility.HtmlDecode(a.Groups[2].Value + a.Groups[3].Value + a.Groups[4].Value);
            }
            string v, alt, title;
            at.TryGetValue("title", out title);
            var o = new StringBuilder();
            if (name == "img")
            {
                at.TryGetValue("alt", out alt);
                return at.TryGetValue("src", out v) ? Image(v, Esc(alt ?? ""), title, SizeAttrs(at)) : "";
            }
            if (name == "a" && at.TryGetValue("href", out v)) return LinkOpen(v, title);
            o.Append('<').Append(name);
            string id;
            if ((at.TryGetValue("id", out id) || at.TryGetValue("name", out id)) && id.Length > 0) o.Append(" id=\"h-").Append(Esc(id)).Append('"');
            if (at.TryGetValue("align", out v) && Regex.IsMatch(v, "^(left|right|center|justify)$", RegexOptions.IgnoreCase)) o.Append(" align=\"").Append(v).Append('"');
            if (name == "td" || name == "th")
                foreach (var k in new[] { "colspan", "rowspan" })
                    if (at.TryGetValue(k, out v) && Regex.IsMatch(v, "^[0-9]{1,3}$")) o.Append(' ').Append(k).Append("=\"").Append(v).Append('"');
            return o.Append(SizeAttrs(at)).Append('>').ToString();
        }

        static string SizeAttrs(Dictionary<string, string> at)
        {
            string v, r = "";
            foreach (var k in new[] { "width", "height" })
                if (at.TryGetValue(k, out v) && Regex.IsMatch(v, "^[0-9]{1,4}(px|%)?$")) r += " " + k + "=\"" + v + "\"";
            return r;
        }

        string LinkOpen(string url, string title)
        {
            Links.Add(url);
            return "<a href=\"about:link/" + (Links.Count - 1) + "\" title=\"" + Esc(string.IsNullOrEmpty(title) ? url : title + "\n" + url) + "\">";
        }

        // altHtml è già HTML sicuro
        string Image(string url, string altHtml, string title, string attrs)
        {
            string src = ImageSource != null ? ImageSource(url) : null;
            if (src == null) return "<span class=\"noimg\" title=\"" + Esc(url) + "\">" + (altHtml.Length > 0 ? altHtml : Esc(url)) + "</span>";
            return "<img src=\"" + Esc(src) + "\" alt=\"" + altHtml + "\"" + (string.IsNullOrEmpty(title) ? "" : " title=\"" + Esc(title) + "\"") + attrs + ">";
        }

        // ======================================================================= Testo nella riga

        // Pezzo di riga già convertito, oppure una serie di * _ ~ che può aprire o chiudere un'enfasi
        class Piece
        {
            public string Html = "", Before = "", After = "";
            public char Ch;
            public int Count, Orig;
            public bool Open, Close;
        }

        const string Punct = "!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~";

        string Inline(string s, int depth, bool inLink = false)
        {
            if (depth > MaxDepth) return Esc(s);
            var parts = new List<Piece>();
            var b = new StringBuilder();
            bool noComment = false;
            var noCloser = new HashSet<int>();  // serie di ` senza chiusura: non si cercano di nuovo
            Action flush = delegate { if (b.Length > 0) { parts.Add(new Piece { Html = b.ToString() }); b.Clear(); } };
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                Match m;
                switch (c)
                {
                    case '\\':
                        if (i + 1 < s.Length && s[i + 1] == '\n') { b.Append("<br>\n"); i += 2; continue; }
                        if (i + 1 < s.Length && Punct.IndexOf(s[i + 1]) >= 0) { EscChar(b, s[i + 1]); i += 2; continue; }
                        break;
                    case '\n':
                        int sp = 0;
                        while (b.Length > 0 && b[b.Length - 1] == ' ') { b.Length--; sp++; }
                        b.Append(sp >= 2 ? "<br>\n" : "\n");
                        i++;
                        continue;
                    case '`':
                        int n = Run(s, i), close = noCloser.Contains(n) ? -1 : FindTicks(s, i + n, n);
                        if (close < 0) { noCloser.Add(n); b.Append('`', n); i += n; continue; }
                        string code = s.Substring(i + n, close - i - n).Replace('\n', ' ');
                        if (code.Length > 2 && code[0] == ' ' && code[code.Length - 1] == ' ' && code.Trim().Length > 0) code = code.Substring(1, code.Length - 2);
                        b.Append("<code>").Append(Esc(code)).Append("</code>");
                        i = close + n;
                        continue;
                    case '&':
                        m = rxEntity.Match(s, i);
                        if (m.Success) { b.Append(m.Value); i += m.Length; continue; }
                        break;
                    case '<':
                        m = rxAutolink.Match(s, i);
                        if (m.Success)
                        {
                            string u = m.Groups[1].Value;
                            Anchor(b, u.IndexOf(':') < 0 ? "mailto:" + u : u, null, Esc(u), inLink);
                            i += m.Length;
                            continue;
                        }
                        if (!noComment && string.CompareOrdinal(s, i, "<!--", 0, 4) == 0)
                        {
                            int e = s.IndexOf("-->", i + 4, StringComparison.Ordinal);
                            if (e >= 0) { i = e + 3; continue; }
                            noComment = true;
                        }
                        m = rxTag.Match(s, i);
                        if (m.Success) { b.Append(Tag(m)); i += m.Length; continue; }
                        break;
                    case '!':
                    case '[':
                        if (c == '!' && (i + 1 >= s.Length || s[i + 1] != '[')) break;
                        int next = LinkOrImage(s, i, b, depth, inLink);
                        if (next > 0) { i = next; continue; }
                        break;
                    case 'h':
                        if (inLink || (i > 0 && char.IsLetterOrDigit(s[i - 1]))) break;
                        if (string.CompareOrdinal(s, i, "http://", 0, 7) != 0 && string.CompareOrdinal(s, i, "https://", 0, 8) != 0) break;
                        int end = BareUrl(s, i);
                        if (end - i < 9) break;
                        string url = s.Substring(i, end - i);
                        Anchor(b, url, null, Esc(url), false);
                        i = end;
                        continue;
                    case '*':
                    case '_':
                    case '~':
                        int run = Run(s, i);
                        if (c == '~' && run > 2) { b.Append('~', run); i += run; continue; }
                        flush();
                        parts.Add(Delimiter(s, i, run));
                        i += run;
                        continue;
                }
                EscChar(b, c);
                i++;
            }
            flush();
            Emphasis(parts);
            foreach (var p in parts)
            {
                b.Append(p.Before).Append(p.Html);
                if (p.Count > 0) b.Append(p.Ch, p.Count);
                b.Append(p.After);
            }
            return b.ToString();
        }

        void Anchor(StringBuilder b, string url, string title, string html, bool inLink)
        {
            if (inLink) b.Append(html); else b.Append(LinkOpen(url, title)).Append(html).Append("</a>");
        }

        static int Run(string s, int i) { int e = i; while (e < s.Length && s[e] == s[i]) e++; return e - i; }

        static int FindTicks(string s, int i, int n)
        {
            while ((i = i < s.Length ? s.IndexOf('`', i) : -1) >= 0)
            {
                int r = Run(s, i);
                if (r == n) return i;
                i += r;
            }
            return -1;
        }

        static int BareUrl(string s, int i)
        {
            int e = i, open = 0, shut = 0;
            while (e < s.Length && !char.IsWhiteSpace(s[e]) && s[e] != '<' && s[e] != '`')
            {
                if (s[e] == '(') open++; else if (s[e] == ')') shut++;
                e++;
            }
            while (e > i)
            {
                char c = s[e - 1];
                if (c == ')' && shut > open) shut--;
                else if ("?!.,:;*_~'\"]".IndexOf(c) < 0) break;
                e--;
            }
            return e;
        }

        static Piece Delimiter(string s, int i, int run)
        {
            char c = s[i], prev = i > 0 ? s[i - 1] : ' ', next = i + run < s.Length ? s[i + run] : ' ';
            bool ps = char.IsWhiteSpace(prev), ns = char.IsWhiteSpace(next);
            bool pp = char.IsPunctuation(prev) || char.IsSymbol(prev), np = char.IsPunctuation(next) || char.IsSymbol(next);
            bool left = !ns && (!np || ps || pp), right = !ps && (!pp || ns || np);
            return new Piece
            {
                Ch = c, Count = run, Orig = run,
                Open = c == '_' ? left && (!right || pp) : left,
                Close = c == '_' ? right && (!left || np) : right
            };
        }

        static void Emphasis(List<Piece> parts)
        {
            var open = new List<Piece>();       // serie che possono ancora aprire, dalla più vecchia
            foreach (var p in parts)
            {
                if (p.Ch == '\0') continue;
                while (p.Close && p.Count > 0)
                {
                    int k = open.Count - 1, last = Math.Max(0, open.Count - MaxOpeners);
                    for (; k >= 0; k--)
                    {
                        if (k < last) { k = -1; break; }
                        var x = open[k];
                        if (x.Ch != p.Ch) continue;
                        if (p.Ch == '~') { if (x.Count == p.Count) break; continue; }
                        // regola del 3 di CommonMark
                        if ((x.Close || p.Open) && (x.Orig + p.Orig) % 3 == 0 && (x.Orig % 3 != 0 || p.Orig % 3 != 0)) continue;
                        break;
                    }
                    if (k < 0) break;
                    var o = open[k];
                    int n = p.Ch == '~' ? p.Count : o.Count >= 2 && p.Count >= 2 ? 2 : 1;
                    string tag = p.Ch == '~' ? "del" : n == 2 ? "strong" : "em";
                    o.After = "<" + tag + ">" + o.After;
                    p.Before += "</" + tag + ">";
                    o.Count -= n; p.Count -= n;
                    open.RemoveRange(k + 1, open.Count - k - 1);
                    if (o.Count == 0) open.RemoveAt(k);
                }
                if (p.Open && p.Count > 0) open.Add(p);
            }
        }

        // [testo](indirizzo "titolo"), [testo][nome], [nome], e lo stesso con ! davanti per le immagini.
        // Restituisce dove continuare, 0 se non è un collegamento.
        int LinkOrImage(string s, int i, StringBuilder b, int depth, bool inLink)
        {
            bool img = s[i] == '!';
            int a = img ? i + 2 : i + 1, e = a, level = 1, stop = Math.Min(s.Length, a + MaxLink);
            for (; e < stop; e++)
            {
                char c = s[e];
                if (c == '\\') e++;
                else if (c == '`') { int n = Run(s, e), t = FindTicks(s, e + n, n); e = t >= 0 ? t + n - 1 : e + n - 1; }
                else if (c == '[') level++;
                else if (c == ']' && --level == 0) break;
            }
            if (e >= stop) return 0;
            string text = s.Substring(a, e - a), url = null, title = null;
            int next = e + 1;
            if (next < s.Length && s[next] == '(')
            {
                int from = next + 1;
                next = from + Destination(s.Substring(from, Math.Min(MaxLink, s.Length - from)), 0, out url, out title);
            }
            if (url == null)
            {
                next = e + 1;
                string key = text;
                if (next < s.Length && s[next] == '[')
                {
                    int q = s.IndexOf(']', next);
                    if (q > 0) { if (q > next + 1) key = s.Substring(next + 1, q - next - 1); next = q + 1; }
                }
                Ref r;
                if (!refs.TryGetValue(RefKey(key), out r))
                {
                    if (next == e + 1 || !refs.TryGetValue(RefKey(text), out r)) return 0;
                    next = e + 1;
                }
                url = r.Url; title = r.Title;
            }
            if (img)
            {
                string alt = Esc(WebUtility.HtmlDecode(Regex.Replace(Inline(text, depth + 1, true), "<[^>]*>", "")));
                b.Append(Image(url, alt, title, ""));
            }
            else Anchor(b, url, title, Inline(text, depth + 1, true), inLink);
            return next;
        }

        // Dopo la "(": indirizzo, titolo facoltativo e ")". url = null se non torna.
        static int Destination(string s, int i, out string url, out string title)
        {
            url = title = null;
            Func<int, int> skip = p => { while (p < s.Length && char.IsWhiteSpace(s[p])) p++; return p; };
            i = skip(i);
            int a = i;
            string u;
            if (i < s.Length && s[i] == '<')
            {
                int e = s.IndexOfAny(new[] { '>', '\n' }, i);
                if (e < 0 || s[e] != '>') return 0;
                u = s.Substring(i + 1, e - i - 1);
                i = e + 1;
            }
            else
            {
                int level = 0;
                for (; i < s.Length && !char.IsWhiteSpace(s[i]); i++)
                {
                    if (s[i] == '\\' && i + 1 < s.Length && Punct.IndexOf(s[i + 1]) >= 0) i++;
                    else if (s[i] == '(') level++;
                    else if (s[i] == ')' && level-- == 0) break;
                }
                i = Math.Min(i, s.Length);
                u = s.Substring(a, i - a);
            }
            i = skip(i);
            string t = null;
            if (i < s.Length && (s[i] == '"' || s[i] == '\'' || s[i] == '('))
            {
                char q = s[i] == '(' ? ')' : s[i];
                int e = i + 1;
                while (e < s.Length && s[e] != q) e += s[e] == '\\' ? 2 : 1;
                if (e >= s.Length) return 0;
                t = s.Substring(i + 1, e - i - 1);
                i = skip(e + 1);
            }
            if (i >= s.Length || s[i] != ')') return 0;
            url = Unescape(u);
            title = t == null ? null : Unescape(t);
            return i + 1;
        }

        static string Unescape(string s)
        {
            return WebUtility.HtmlDecode(Regex.Replace(s, @"\\([!-/:-@\[-`{-~])", "$1"));
        }
    }
}
