// Assistente: impostazioni (servizio scelto, chiavi, modelli, dati personali) e chiavi cifrate.
// I servizi veri (Claude, Claude Code, compatibile OpenAI con Mistral, Groq, Ollama...) stanno in CorbolAi.cs,
// il motore comune delle app Corbol (copiato da corbolPrompt con copy-shared.ps1); l'assistente locale in LocalAi.cs.
// Verso i servizi in rete i dati personali partono come segnaposti (AnonEngine) e tornano veri solo qui.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Corbol;

namespace CorbolPad
{
    // Chiavi API in settings.txt cifrate con DPAPI: le legge solo lo stesso utente Windows sullo stesso PC
    static class Secret
    {
        // Non cambia con il nome dell'app (prima AppPad): con questa sono cifrate le chiavi già salvate
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AppPad.ai.v1");

        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            return "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));
        }

        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored) || !stored.StartsWith("dpapi:")) return "";
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored.Substring(6)), Entropy, DataProtectionScope.CurrentUser)); }
            catch { return ""; }   // copiata da un altro utente o PC: va reinserita
        }
    }

    // Impostazioni dell'assistente. Quelle dei servizi (servizio scelto, chiavi, modelli, dati personali) stanno
    // nelle impostazioni comuni delle app Corbol (CorbolAi.cs, AiStore) se l'utente le condivide ("ai.shared"),
    // altrimenti in settings.txt (chiavi "ai.*"). Accensione e assistente locale sono sempre di CorbolPad.
    // Il motore locale lo crea LocalAi.
    static class AiSettings
    {
        public const string Local = "local", Claude = "claude", ClaudeCode = "claudecode", OpenAi = "openai";

        // Impostazioni comuni a tutte le app Corbol? Chi aveva già configurato l'assistente tiene le sue finché non
        // sceglie; per chi parte da zero sono comuni.
        public static bool Shared
        {
            get { return !TestOnly && Settings.Get("ai.shared", Settings.Get("ai.provider", null) == null); }
            set { Settings.Set("ai.shared", value); }
        }
        // Durante la "Prova connessione" i valori della finestra vanno solo in memoria (settings.txt non si salva,
        // il file comune sì): così Annulla rimette tutto com'era anche con le impostazioni comuni
        public static bool TestOnly;

        static string G(string key, string def) { return Shared && AiStore.IsShared(key) ? AiStore.Get(key, def) : Settings.Get("ai." + key, def); }
        static void S(string key, string v) { if (Shared && AiStore.IsShared(key)) AiStore.Set(key, v); else Settings.Set("ai." + key, v); }
        static string GSecret(string key) { return Shared ? AiStore.GetSecret(key) : Secret.Unprotect(Settings.Get("ai." + key, "")); }
        static void SSecret(string key, string v) { if (Shared) AiStore.SetSecret(key, v); else Settings.Set("ai." + key, Secret.Protect(v)); }

        public static bool Enabled { get { return Settings.Get("ai.enabled", false); } set { Settings.Set("ai.enabled", value); } }
        public static string Provider { get { return G("provider", Local); } set { S("provider", value); } }

        public static string ClaudeKey { get { return GSecret("claude.key"); } set { SSecret("claude.key", value); } }
        public static string ClaudeModel { get { return G("claude.model", ClaudeEngine.DefaultModel); } set { S("claude.model", value); } }
        public static string ClaudeEffort { get { return G("claude.effort", ""); } set { S("claude.effort", value); } }

        // Claude Code: vuoto = modello predefinito dell'account; altrimenti "opus", "sonnet", "haiku" o un nome completo
        public static string ClaudeCodeModel { get { return G("claudecode.model", ""); } set { S("claudecode.model", value); } }
        // Claude Code: account da usare = cartella di configurazione (CLAUDE_CONFIG_DIR); vuoto = predefinito
        public static string ClaudeCodeConfig { get { return G("claudecode.config", ""); } set { S("claudecode.config", value); } }
        // Claude Code può cercare e leggere siti internet nel pannello delle domande (spento all'inizio)
        public static bool ClaudeCodeWeb { get { return G("claudecode.web", "0") == "1"; } set { S("claudecode.web", value ? "1" : "0"); } }
        // La ricerca su internet è davvero in uso: assistente acceso, con Claude Code e il permesso dato
        public static bool WebActive { get { return Enabled && Provider == ClaudeCode && ClaudeCodeWeb; } }

        // Servizio compatibile OpenAI: uno di AiPresets (Mistral, OpenAI...) o "" = indirizzo scritto a mano
        public static string OpenAiPreset { get { return G("openai.preset", ""); } set { S("openai.preset", value); } }
        public static string OpenAiUrl { get { return G("openai.url", "https://api.openai.com/v1"); } set { S("openai.url", value); } }
        public static string OpenAiKey { get { return GSecret("openai.key"); } set { SSecret("openai.key", value); } }
        public static string OpenAiModel { get { return G("openai.model", ""); } set { S("openai.model", value); } }

        // Dati personali verso i servizi in rete: "standard" (predefinito), "max" o "off"; parole riservate dell'utente
        public static string AnonLevel { get { return G("anon.level", Anonymizer.Standard); } set { S("anon.level", value); } }
        public static string AnonWords { get { return G("anon.words", ""); } set { S("anon.words", value); } }

        // Tabella dei segnaposti: la stessa per tutta la sessione, così lo stesso valore resta lo stesso segnaposto
        // (anche nelle schede del pannello rimandate). Si rifà solo se cambiano livello o parole riservate.
        static Anonymizer anon;
        static string anonKey;
        public static Anonymizer Anon
        {
            get
            {
                string k = Shared + "|" + AnonLevel + "|" + AnonWords;
                lock (typeof(AiSettings))
                {
                    if (anon == null || anonKey != k)
                    {
                        if (Shared) anon = AiStore.NewAnonymizer(AnonLevel);
                        else
                        {
                            anon = new Anonymizer(AnonLevel);
                            foreach (var w in AnonWords.Split(new[] { '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
                                if (w.Trim().Length > 1) anon.Words.Add(w.Trim());
                            anon.AddKnown();
                        }
                        anonKey = k;
                    }
                    return anon;
                }
            }
        }

        public static string LocalModel { get { return Settings.Get("ai.local.model", AiCatalog.DefaultId()); } set { Settings.Set("ai.local.model", value); } }
        public static string LocalVariant { get { return Settings.Get("ai.local.variant", "cpu"); } set { Settings.Set("ai.local.variant", value); } }

        // Servizio in rete configurato, dentro l'anonimizzazione (i dati personali partono come segnaposti e tornano
        // veri nella risposta, anche mentre arriva); null per quello locale (gestito a parte) o se manca qualcosa
        public static IAiEngine CloudProvider()
        {
            var e = RawCloudProvider();
            return e == null ? null : AnonEngine.Wrap(e, Anon);
        }

        static IAiEngine RawCloudProvider()
        {
            if (Provider == ClaudeCode) return new ClaudeCodeEngine { Model = ClaudeCodeModel, ConfigDir = ClaudeCodeConfig };
            if (Provider == Claude)
            {
                string key = ClaudeKey;
                if (key.Length == 0) return null;
                return new ClaudeEngine { ApiKey = key, Model = ClaudeModel, Effort = ClaudeEffort };
            }
            if (Provider == OpenAi)
            {
                if (OpenAiModel.Length == 0 || OpenAiUrl.Length == 0) return null;
                return new OpenAiEngine { BaseUrl = OpenAiUrl, ApiKey = OpenAiKey, Model = OpenAiModel, Local = AiCore.IsLocalUrl(OpenAiUrl) };
            }
            return null;
        }
    }
}
