// Quel che CorbolPad mette nella finestra comune delle impostazioni dell'assistente (CorbolAiForm.cs, uguale in tutte le
// app Corbol): il testo introduttivo, le sue opzioni, settings.txt e il suo assistente locale.
using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Corbol;

namespace CorbolPad
{
    static class AiSettingsForm
    {
        public static void ShowFor(IWin32Window owner) { AiSettingsWindow.ShowFor(owner, Host()); }

        static AiFormHost Host()
        {
            var h = new AiFormHost
            {
                App = "CorbolPad",
                Intro = L.T("L'assistente lavora sul testo che scegli (la selezione, il documento o le schede del pannello). Con i servizi in rete il testo esce dal PC, con l'assistente locale resta sul PC. Le chiavi API restano cifrate sul PC. Con Claude Code, se lo permetti, può anche cercare su internet.",
                             "The assistant works on the text you choose (the selection, the document or the tabs in the panel). With online services the text leaves this PC; with the local assistant it stays here. API keys are stored encrypted on this PC. With Claude Code, if you allow it, it can also search the internet."),
                EnableText = L.T("Usa l'assistente IA in CorbolPad", "Use the AI assistant in CorbolPad"),
                DefaultEnabled = false, DefaultProvider = AiSettings.Local, DefaultEffort = "",
                Get = k => Settings.Get(k, (string)null), Set = (k, v) => Settings.Set(k, v), Remove = Settings.Remove, Save = Settings.Save,
                Protect = Secret.Protect, Unprotect = Secret.Unprotect,
                Anon = () => AiSettings.Anon,
                Local = new LocalHost(),
                LocalNote = L.T("Qwen3.5 (Alibaba) o Ministral 3 (Mistral AI) con llama.cpp, o un tuo file .gguf. Più lento e meno preciso di Claude. Serve un PC con almeno 8 GB di RAM, meglio 16.",
                                "Qwen3.5 (Alibaba) or Ministral 3 (Mistral AI) with llama.cpp, or your own .gguf file. Slower and less precise than Claude. Needs a PC with at least 8 GB of RAM, better 16.")
            };
            return h;
        }
    }

    // Il catalogo e il llama-server di CorbolPad (AiLocal.cs) visti dalla finestra comune
    sealed class LocalHost : AiLocalHost
    {
        // uno solo per tutta l'app: uno scaricamento fermato deve finire prima che ne parta un altro
        static readonly AiDownloader dl = new AiDownloader();
        static LocalHost current;

        static LocalHost()
        {
            dl.Progress += st =>
            {
                var h = current != null ? current.Progress : null;
                if (h != null) h(new AiLocalProgress { Text = st.Text, Error = st.Error, Done = st.Done, Total = st.Total, Finished = st.Finished });
            };
        }

        public LocalHost()
        {
            current = this;
            DefaultModel = AiCatalog.DefaultId();
            GpuVariant = "vulkan"; DefaultGpu = false;   // qui di base c'è il processore
            CpuEngineIsEnough = false;
        }

        static string Variant(bool gpu) { return gpu ? "vulkan" : "cpu"; }

        public override AiLocalModel[] Models()
        {
            var rec = AiCatalog.Recommended();
            return AiCatalog.Models.Select(m => new AiLocalModel
            {
                Id = m.Id, Name = m.Name, Size = m.Size, Info = null, Why = AiCatalog.Unsuitable(m), Recommended = m == rec
            }).ToArray();
        }

        // null per un file .gguf dell'utente: non c'è niente da scaricare
        static AiModel Catalog(string id) { return IsOwnFile(id) ? null : AiCatalog.Find(id); }

        public override long ModelMissing(string id)
        {
            var m = Catalog(id);
            return m == null ? 0 : AiDownloader.ModelPath(m) == null ? m.Size : 0;
        }
        public override bool EngineReady(bool gpu) { return AiDownloader.LlamaReady(Variant(gpu)); }
        public override long EngineSize(bool gpu) { return AiDownloader.LlamaSize(Variant(gpu)); }
        public override string SharedFrom(string id, bool gpu) { return AiDownloader.SharedFrom(Catalog(id), Variant(gpu)); }
        public override long UsedBytes() { return AiDownloader.UsedBytes(); }
        public override void RemoveAll() { AiDownloader.RemoveAll(); }
        public override bool Busy { get { return dl.Busy; } }
        public override void Start(string id, bool gpu) { dl.Start(Catalog(id), Variant(gpu)); }
        public override void Cancel() { dl.Cancel(); }
        public override IAiEngine Engine { get { return LocalAi.Instance; } }
        public override void Stop() { LocalAi.Instance.Stop(); }
        public override double MeasureSpeed(bool gpu, CancellationToken cancel) { return LocalAi.Instance.MeasureSpeed(gpu, cancel); }
    }
}
