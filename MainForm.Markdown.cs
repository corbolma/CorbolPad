// Anteprima Markdown: pannello a destra dell'editor con il testo impaginato (Ctrl+Maiusc+M), aggiornato mentre si scrive.
// Il disegno è affidato al controllo WebBrowser di Windows, a cui arriva solo l'HTML già filtrato da Markdown.cs.
// L'anteprima non va mai su internet da sola: le immagini in rete non si caricano e i collegamenti si aprono solo con un clic.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace CorbolPad
{
    partial class MainForm
    {
        const long MdMaxBytes = 2 * 1024 * 1024;        // oltre, l'anteprima non si crea
        const long MdMaxImage = 8 * 1024 * 1024, MdMaxImages = 32 * 1024 * 1024;

        readonly Panel mdPanel = new Panel(), mdBox = new Panel();
        readonly Splitter mdSplit = new Splitter();
        readonly Label mdTitle = new Label();
        readonly Button mdClose = new Button();
        readonly ContextMenuStrip mdMenu = new ContextMenuStrip();
        readonly Timer mdTimer = new Timer { Interval = 300 };
        ToolStripMenuItem miPreview;
        WebBrowser mdWeb;                       // creato alla prima anteprima
        bool mdReady, mdBusy, mdAgain;          // pagina pronta; conversione in corso; da rifare appena finita
        Doc mdShown;                            // scheda a cui si riferisce la pagina
        string mdHtml = "";
        List<string> mdLinks = new List<string>();
        List<int> mdLines = new List<int>();
        long mdTopLine = -1;

        class MdImage { public DateTime Time; public long Size; public string Src; }
        readonly Dictionary<string, MdImage> mdImages = new Dictionary<string, MdImage>(StringComparer.OrdinalIgnoreCase);  // solo dal thread della conversione

        static bool IsMarkdown(Doc d)
        {
            string e = Path.GetExtension(d.Path ?? d.Name ?? "").ToLowerInvariant();
            return e == ".md" || e == ".markdown" || e == ".mdown" || e == ".mkd";
        }

        // Per i file Markdown la scelta è comune a tutti e resta nelle impostazioni; per le altre schede vale solo per quella
        bool PreviewOn(Doc d) { return d != null && (IsMarkdown(d) ? Settings.Get("md.preview", false) : d.Preview); }

        void BuildPreview()
        {
            mdPanel.Visible = mdSplit.Visible = false;
            mdPanel.Dock = mdSplit.Dock = DockStyle.Right;
            var head = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(S(6), S(2), S(2), S(2)) };
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            mdTitle.AutoSize = true; mdTitle.Anchor = AnchorStyles.Left;
            mdTitle.Font = new Font(Font.FontFamily, Font.Size, FontStyle.Bold);
            SetupFlat(mdClose, "×", null);
            mdClose.MinimumSize = new Size(S(28), S(26));
            mdClose.Click += delegate { TogglePreview(); };
            head.Controls.Add(mdTitle, 0, 0);
            head.Controls.Add(mdClose, 1, 0);
            mdBox.Dock = DockStyle.Fill;
            mdPanel.Controls.Add(mdBox);
            mdPanel.Controls.Add(head);

            mdSplit.MinSize = S(160);
            mdSplit.MinExtra = S(160);
            // In percentuale: resta metà e metà anche se la finestra cambia misura
            mdSplit.SplitterMoved += delegate { Settings.Set("md.width", Math.Max(10, Math.Min(90, mdPanel.Width * 100 / Math.Max(1, mdPanel.Width + host.Width)))); };
            host.Resize += delegate { if (mdPanel.Visible && mdPanel.Width > S(160) && host.Width < S(120)) LayoutPreview(); };
            mdTimer.Tick += delegate { mdTimer.Stop(); RenderPreview(); };
            mdMenu.Opening += delegate
            {
                mdMenu.Items.Clear();
                mdMenu.Items.Add(Mi(L.T("Copia", "Copy"), Keys.None, delegate { PreviewCmd(Sci.SCI_COPY); }, "Ctrl+C"));
                mdMenu.Items.Add(Mi(L.T("Seleziona tutto", "Select all"), Keys.None, delegate { PreviewCmd(Sci.SCI_SELECTALL); }, "Ctrl+A"));
            };
            mdMenu.Items.Add("-");      // perché Opening arrivi anche la prima volta
        }

        void LayoutPreview()
        {
            int all = mdPanel.Visible ? mdPanel.Width + host.Width : host.Width;
            int pct = Math.Max(10, Math.Min(90, Settings.Get("md.width", 50)));
            mdPanel.Width = Math.Max(S(120), all * pct / 100);
        }

        void TogglePreview()
        {
            var d = active;
            if (d == null) return;
            bool on = !PreviewOn(d);
            if (IsMarkdown(d)) Settings.Set("md.preview", on); else d.Preview = on;
            SyncPreview();
            if (!on && d.Loaded) d.Editor.Focus();
        }

        // Mostra o nasconde il pannello secondo la scheda attiva; chiamato a ogni cambio di scheda, nome o contenuto caricato
        void SyncPreview()
        {
            bool on = PreviewOn(active);
            if (on != mdPanel.Visible)
            {
                SuspendLayout();
                if (on)
                {
                    mdTitle.Text = L.T("Anteprima", "Preview");
                    tips.SetToolTip(mdClose, L.T("Chiudi l'anteprima (Ctrl+Maiusc+M)", "Close the preview (Ctrl+Shift+M)"));
                    LayoutPreview();
                }
                mdPanel.Visible = mdSplit.Visible = on;
                ResumeLayout();
            }
            if (!on) { mdTimer.Stop(); mdShown = null; return; }
            if (mdWeb == null) CreatePreviewBrowser();
            if (mdShown != active) RenderPreview();
        }

        void PreviewChanged(Doc d) { if (d == active && mdPanel.Visible) { mdTimer.Stop(); mdTimer.Start(); } }

        void PreviewReloaded(Doc d) { if (mdShown == d) mdShown = null; }

        void CreatePreviewBrowser()
        {
            mdWeb = new WebBrowser
            {
                Dock = DockStyle.Fill, ScriptErrorsSuppressed = true, AllowWebBrowserDrop = false,
                IsWebBrowserContextMenuEnabled = false, WebBrowserShortcutsEnabled = false, ContextMenuStrip = mdMenu
            };
            mdWeb.Navigating += (s, e) =>
            {
                string u = e.Url.OriginalString;
                if (u == "about:blank") return;     // la pagina vuota in cui scriviamo l'anteprima
                e.Cancel = true;
                var m = Regex.Match(u, @"^about:link/(\d+)$");
                int n;
                if (m.Success && int.TryParse(m.Groups[1].Value, out n) && n < mdLinks.Count)
                {
                    string link = mdLinks[n];
                    BeginInvoke(new Action(delegate { OpenPreviewLink(link); }));
                }
            };
            mdWeb.NewWindow += (s, e) => { e.Cancel = true; };
            mdWeb.DocumentCompleted += delegate { mdReady = true; ShowPreview(); };
            mdBox.Controls.Add(mdWeb);
            LoadPreviewPage();
        }

        static string Css(Color c) { return ColorTranslator.ToHtml(Color.FromArgb(c.R, c.G, c.B)); }

        // Pagina vuota con i colori del tema; il testo si cambia poi senza ricaricarla, così non sfarfalla e non perde la posizione
        void LoadPreviewPage()
        {
            if (mdWeb == null) return;
            var t = theme;
            string border = Css(t.Border), dim = Css(t.ChromeTextDim), back = Css(t.EditorBack), code = Css(t.Chrome), link = Css(t.Accent);
            mdReady = false;
            mdWeb.DocumentText = "<!DOCTYPE html><html><head><meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\"><meta charset=\"utf-8\"><style>" +
                "html{background:" + back + ";color:" + Css(t.EditorFore) + ";scrollbar-base-color:" + code + ";scrollbar-face-color:" + Css(t.Pressed) + ";scrollbar-track-color:" + code + ";scrollbar-arrow-color:" + dim +
                    ";scrollbar-shadow-color:" + code + ";scrollbar-highlight-color:" + code + ";scrollbar-3dlight-color:" + code + ";scrollbar-darkshadow-color:" + code + "}" +
                "body{font-family:'Segoe UI',sans-serif;line-height:1.55;margin:0;padding:.8em 1.4em 3em;word-wrap:break-word}" +
                "h1,h2,h3,h4,h5,h6{line-height:1.25;margin:1.3em 0 .6em;font-weight:600}h1{font-size:1.9em}h2{font-size:1.5em}h3{font-size:1.25em}h4{font-size:1em}h5{font-size:.9em}h6{font-size:.85em;color:" + dim + "}" +
                "h1,h2{border-bottom:1px solid " + border + ";padding-bottom:.25em}" +
                "p,ul,ol,pre,table,blockquote{margin:0 0 1em}ul,ol{padding-left:2em}li{margin:.2em 0}li>ul,li>ol{margin-bottom:0}" +
                "li.task{list-style:none}li.task input{margin:0 .3em 0 -1.4em;vertical-align:middle}" +
                "a{color:" + link + ";text-decoration:none}a:hover{text-decoration:underline}" +
                "code,pre,kbd,samp,tt{font-family:Consolas,monospace;font-size:.92em}code,kbd{background:" + code + ";padding:.15em .35em;border-radius:3px}kbd{border:1px solid " + border + "}" +
                "pre{background:" + code + ";padding:.8em 1em;overflow:auto;border-radius:4px;word-wrap:normal}pre code{background:none;padding:0;font-size:1em}pre.meta{color:" + dim + "}" +
                "blockquote{border-left:.25em solid " + border + ";padding:0 1em;color:" + dim + ";margin-left:0}" +
                "blockquote.note,blockquote.tip,blockquote.important,blockquote.warning,blockquote.caution{color:inherit}p.alert{font-weight:600;margin-bottom:.3em}" +
                "blockquote.note{border-color:#2f81f7}blockquote.tip{border-color:#2ea043}blockquote.important{border-color:#a371f7}blockquote.warning{border-color:#d29922}blockquote.caution{border-color:#f85149}" +
                "table{border-collapse:collapse}th,td{border:1px solid " + border + ";padding:.35em .8em}th{background:" + code + "}" +
                "hr{border:0;border-top:1px solid " + border + ";margin:1.6em 0}img{max-width:100%}" +
                ".noimg{border:1px dashed " + border + ";color:" + dim + ";padding:0 .4em}.msg{color:" + dim + "}" +
                "</style></head><body style=\"font-size:" + PreviewFontPx() + "px\"></body></html>";
        }

        // Segue lo zoom dell'editor
        int PreviewFontPx() { return Math.Max(6, (int)Math.Round(S(15) * Math.Max(1f, fontSize + zoom) / fontSize)); }

        void ZoomPreview()
        {
            if (mdWeb != null && mdReady && mdWeb.Document != null && mdWeb.Document.Body != null) mdWeb.Document.Body.Style = "font-size:" + PreviewFontPx() + "px";
        }

        // Converte il testo della scheda attiva in un altro thread, una conversione alla volta
        void RenderPreview()
        {
            var d = active;
            if (!PreviewOn(d) || !d.Loaded) return;
            if (mdBusy) { mdAgain = true; return; }
            if (d.Editor.Length > MdMaxBytes)
            {
                SetPreview(d, "<p class=\"msg\">" + Markdown.Esc(L.F("Il documento è troppo grande per l'anteprima (massimo {0}).", "The document is too large for the preview ({0} at most).", Util.FormatBytes(MdMaxBytes))) + "</p>", new Markdown());
                return;
            }
            string text = d.Editor.Text_, path = d.Path;
            mdBusy = true;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                long total = 0;
                var md = new Markdown { ImageSource = u => PreviewImage(u, path, ref total) };
                string html;
                try { html = md.ToHtml(text); }
                catch (Exception ex) { html = "<p class=\"msg\">" + Markdown.Esc(ex.Message) + "</p>"; }
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        mdBusy = false;
                        bool again = mdAgain || d != active;
                        mdAgain = false;
                        if (d == active && PreviewOn(d)) SetPreview(d, html, md);
                        if (again) RenderPreview();
                    }));
                }
                catch { }
            });
        }

        void SetPreview(Doc d, string html, Markdown md)
        {
            if (mdShown != d) mdTopLine = -1;       // altra scheda: si riparte dalla posizione dell'editor
            mdShown = d;
            mdHtml = html;
            mdLinks = md.Links;
            mdLines = md.Lines;
            ShowPreview();
        }

        void ShowPreview()
        {
            if (!mdReady || mdWeb.Document == null || mdWeb.Document.Body == null) return;
            mdWeb.Document.Body.InnerHtml = mdHtml;
            if (mdTopLine < 0) ScrollPreview();
        }

        // L'anteprima segue lo scorrimento dell'editor: si allinea al blocco che contiene la prima riga visibile
        void ScrollPreview()
        {
            var d = active;
            if (!mdPanel.Visible || !mdReady || d == null || d != mdShown || !d.Loaded) return;
            var ed = d.Editor;
            long line = ed.Send(Sci.SCI_DOCLINEFROMVISIBLE, ed.Send(Sci.SCI_GETFIRSTVISIBLELINE));
            if (line == mdTopLine) return;
            mdTopLine = line;
            int k = mdLines.BinarySearch((int)line);
            if (k < 0) k = ~k - 1;
            int y = 0;
            if (line > 0 && k >= 0)
            {
                int a = PreviewTop("b" + mdLines[k]);
                y = a;
                if (k + 1 < mdLines.Count)
                    y += (int)((PreviewTop("b" + mdLines[k + 1]) - a) * (line - mdLines[k]) / (mdLines[k + 1] - mdLines[k]));
            }
            mdWeb.Document.Window.ScrollTo(0, Math.Max(0, y));
        }

        int PreviewTop(string id)
        {
            int y = 0;
            for (var el = mdWeb.Document.GetElementById(id); el != null; el = el.OffsetParent) y += el.OffsetRectangle.Top;
            return y;
        }

        // Copia e Seleziona tutto quando il cursore è nell'anteprima
        bool PreviewCmd(int msg)
        {
            if (mdWeb == null || !mdReady || (msg != Sci.SCI_COPY && msg != Sci.SCI_SELECTALL)) return false;
            mdWeb.Document.ExecCommand(msg == Sci.SCI_COPY ? "Copy" : "SelectAll", false, null);
            return true;
        }

        bool PreviewFocused { get { return mdWeb != null && mdPanel.Visible && mdWeb.ContainsFocus; } }

        // Percorso scritto nel documento -> file sul PC. Un percorso di rete vale solo se il documento sta nella stessa
        // condivisione: altrimenti basterebbe aprire un file per collegarsi (con il proprio utente) a un server scelto da altri.
        static string PreviewPath(string url, string docPath)
        {
            try
            {
                int cut = url.IndexOfAny(new[] { '?', '#' });
                string p = Uri.UnescapeDataString(cut >= 0 ? url.Substring(0, cut) : url);
                if (p.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) p = p.Substring(8);
                p = p.Replace('/', '\\');
                if (p.Length == 0) return null;
                if (docPath != null) p = Path.Combine(Path.GetDirectoryName(docPath), p);
                else if (!Regex.IsMatch(p, @"^[A-Za-z]:\\")) return null;
                p = Path.GetFullPath(p);
                bool local = Regex.IsMatch(p, @"^[A-Za-z]:\\");
                if (!local && (docPath == null || p.StartsWith(@"\\.\") || p.StartsWith(@"\\?\") ||
                               !string.Equals(Path.GetPathRoot(p), Path.GetPathRoot(docPath), StringComparison.OrdinalIgnoreCase))) return null;
                return p;
            }
            catch { return null; }
        }

        // Immagini: solo file sul PC, messi dentro la pagina (data:). Quelle in rete restano un segnaposto con il testo alternativo.
        string PreviewImage(string url, string docPath, ref long total)
        {
            if (Regex.IsMatch(url, @"^data:image/(png|jpeg|gif|bmp|webp);base64,[A-Za-z0-9+/=]+$")) return url;
            string f = PreviewPath(url, docPath), type;
            if (f == null) return null;
            switch (Path.GetExtension(f).ToLowerInvariant())
            {
                case ".png": type = "png"; break;
                case ".jpg": case ".jpeg": type = "jpeg"; break;
                case ".gif": type = "gif"; break;
                case ".bmp": type = "bmp"; break;
                case ".ico": type = "x-icon"; break;
                case ".svg": type = "svg+xml"; break;
                default: return null;
            }
            try
            {
                var fi = new FileInfo(f);
                if (!fi.Exists || fi.Length > MdMaxImage || (total += fi.Length) > MdMaxImages) return null;
                MdImage im;
                if (mdImages.TryGetValue(f, out im) && im.Time == fi.LastWriteTimeUtc && im.Size == fi.Length) return im.Src;
                if (mdImages.Values.Sum(x => x.Size) + fi.Length > MdMaxImages) mdImages.Clear();
                im = new MdImage { Time = fi.LastWriteTimeUtc, Size = fi.Length, Src = "data:image/" + type + ";base64," + Convert.ToBase64String(File.ReadAllBytes(f)) };
                mdImages[f] = im;
                return im.Src;
            }
            catch { return null; }
        }

        void OpenPreviewLink(string url)
        {
            if (url.StartsWith("#"))
            {
                string id;
                try { id = Uri.UnescapeDataString(url.Substring(1)); } catch { return; }
                foreach (var x in new[] { "h-" + id, "h-" + id.ToLowerInvariant() })
                    if (mdWeb.Document.GetElementById(x) != null) { mdWeb.Document.Window.ScrollTo(0, PreviewTop(x)); return; }
                return;
            }
            if (Regex.IsMatch(url, "^(https?|mailto):", RegexOptions.IgnoreCase)) { Util.OpenUrl(url); return; }
            // File: i testi si aprono in una scheda, gli altri si mostrano nella cartella (non si avvia mai niente)
            string f = PreviewPath(url, mdShown != null ? mdShown.Path : null);
            if (f == null) return;
            if (Directory.Exists(f) || (File.Exists(f) && !LooksText(f))) Util.SelectInExplorer(f);
            else OpenFiles(new[] { f });
        }

        static bool LooksText(string f)
        {
            try
            {
                using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var b = new byte[8192];
                    int n = fs.Read(b, 0, b.Length);
                    return (n >= 2 && ((b[0] == 0xFF && b[1] == 0xFE) || (b[0] == 0xFE && b[1] == 0xFF))) || Array.IndexOf(b, (byte)0, 0, n) < 0;
                }
            }
            catch { return true; }      // l'errore lo mostra l'apertura
        }

        void ApplyPreviewTheme(Theme t)
        {
            mdPanel.BackColor = t.Chrome;
            mdBox.BackColor = t.EditorBack;
            mdSplit.BackColor = t.Border;
            mdTitle.ForeColor = t.ChromeText;
            mdTitle.Text = L.T("Anteprima", "Preview");     // anche dopo un cambio di lingua
            mdMenu.Renderer = new ThemedRenderer(t);
            StyleFlat(mdClose, t);
            mdTopLine = -1;
            LoadPreviewPage();
        }
    }
}
