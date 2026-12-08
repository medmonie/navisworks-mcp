using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Autodesk.Navisworks.Api;
using NwApp = Autodesk.Navisworks.Api.Application;

namespace NavisworksMcp
{
    /// <summary>
    /// Item ids ("m0/3/1") are child-index paths, so after a model is appended, removed, reloaded or refreshed, or
    /// another file is opened, an old id can point at a different element (audit H7). Every reply carries the current
    /// generation token; the server records the token each id was issued under and sends it back with that id. A call
    /// whose ids come from another generation is refused with STALE_IDS before anything runs.
    /// Token = process nonce (changes on every Navisworks start) + document fingerprint + change counter.
    /// All members run on the Navisworks UI thread.
    /// </summary>
    internal static class IdGeneration
    {
        private static readonly string Nonce = Guid.NewGuid().ToString("N").Substring(0, 6);
        private static int _counter;
        private static Document _hooked;
        private static bool _appHooked;

        public static string Current()
        {
            Hook();
            var doc = NwApp.ActiveDocument;
            string fp;
            if (doc == null) fp = "nodoc";
            else
            {
                int models = 0;
                try { models = doc.Models.Count; } catch { }
                fp = RuntimeHelpers.GetHashCode(doc).ToString("x", CultureInfo.InvariantCulture) + "." +
                     models.ToString(CultureInfo.InvariantCulture);
            }
            return Nonce + "-" + fp + "-" + _counter.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Throws STALE_IDS when any of the generations sent with the request differs from the current one.</summary>
        public static void Check(Params p)
        {
            var sent = p.StrList("id_generations");
            if (sent.Count == 0) return;
            var now = Current();
            foreach (var g in sent)
                if (!string.Equals(g, now, StringComparison.Ordinal))
                    throw new RpcException("STALE_IDS",
                        "The model changed after these item ids were returned (a model was appended, removed, reloaded or " +
                        "refreshed, or another file was opened), so they may now point at different elements. Nothing was changed.",
                        "Run the query that produced the ids again (find_items, get_model_hierarchy, get_clash_results...) and use the new ids.");
        }

        private static void Bump(object sender, EventArgs e)
        {
            _counter++;
            Handlers.Nw.ClearCaches();
        }

        public static void Unhook()
        {
            if (_appHooked)
            {
                try { NwApp.ActiveDocumentChanged -= Bump; NwApp.MainDocumentChanged -= Bump; } catch { }
                _appHooked = false;
            }
            if (_hooked != null)
            {
                try { _hooked.Models.CollectionChanged -= Bump; } catch { }
                try { _hooked.FilesUpdated -= OnFilesUpdated; } catch { }
                _hooked = null;
            }
            Handlers.Nw.ClearCaches();
        }

        private static void Hook()
        {
            if (!_appHooked)
            {
                try { NwApp.ActiveDocumentChanged += Bump; NwApp.MainDocumentChanged += Bump; } catch { }
                _appHooked = true;
            }
            var doc = NwApp.ActiveDocument;
            if (ReferenceEquals(doc, _hooked)) return;
            if (_hooked != null)
            {
                try { _hooked.Models.CollectionChanged -= Bump; } catch { }
                try { _hooked.FilesUpdated -= OnFilesUpdated; } catch { }
            }
            _hooked = doc;
            if (doc != null)
            {
                try { doc.Models.CollectionChanged += Bump; } catch { }
                try { doc.FilesUpdated += OnFilesUpdated; } catch { }
            }
            _counter++;
            Handlers.Nw.ClearCaches();
        }

        private static void OnFilesUpdated(object sender, FileUpdateEventArgs e)
        {
            _counter++;
            Handlers.Nw.ClearCaches();
        }
    }
}
