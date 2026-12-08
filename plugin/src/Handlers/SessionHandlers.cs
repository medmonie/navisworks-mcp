using System;
using System.Collections.Generic;
using System.Diagnostics;
using Autodesk.Navisworks.Api;
using NwApp = Autodesk.Navisworks.Api.Application;

namespace NavisworksMcp.Handlers
{
    internal static class SessionHandlers
    {
        /// <summary>Cheap state probe used by the MCP ping tool. Never throws NO_DOCUMENT.</summary>
        public static object GetDocumentState(Params p)
        {
            var doc = NwApp.ActiveDocument;
            bool hasDoc = doc != null && doc.Models != null && doc.Models.Count > 0;
            return new Dictionary<string, object>
            {
                { "has_document", hasDoc },
                { "title", hasDoc ? doc.Title : null },
                { "model_count", hasDoc ? doc.Models.Count : 0 }
            };
        }

        public static object GetSessionStatus(Params p)
        {
            var info = new Dictionary<string, object>();

            string product = null, version = null;
            try
            {
                using (var proc = Process.GetCurrentProcess())
                {
                    var fvi = proc.MainModule.FileVersionInfo;
                    product = fvi.ProductName;
                    version = fvi.ProductVersion;
                }
            }
            catch { }

            info["navisworks"] = new Dictionary<string, object>
            {
                { "product", product },
                { "version", version },
                { "api_assembly_version", typeof(Document).Assembly.GetName().Version.ToString() }
            };
            info["bridge"] = BridgeHost.HealthInfo();

            var doc = NwApp.ActiveDocument;
            bool hasDoc = doc != null && doc.Models != null && doc.Models.Count > 0;
            info["has_document"] = hasDoc;
            if (!hasDoc)
            {
                info["hint"] = "No model is open. Open an .nwd/.nwf/.nwc in Navisworks.";
                return info;
            }

            var models = new List<object>();
            for (int i = 0; i < doc.Models.Count; i++)
            {
                var m = doc.Models[i];
                models.Add(new Dictionary<string, object>
                {
                    { "id", "m" + i },
                    { "name", Nw.Name(m.RootItem) },
                    { "file_name", m.FileName },
                    { "source_file_name", m.SourceFileName },
                    { "units", m.Units.ToString() }
                });
            }

            int clashTests = -1;
            try { clashTests = ClashHandlers.CountTests(doc); } catch { }

            info["document"] = new Dictionary<string, object>
            {
                { "title", doc.Title },
                { "file_path", string.IsNullOrEmpty(doc.FileName) ? null : doc.FileName },
                { "units", doc.Units.ToString() },
                { "model_count", doc.Models.Count },
                { "models", models },
                { "selected_item_count", doc.CurrentSelection.SelectedItems.Count },
                { "clash_test_count", clashTests >= 0 ? (object)clashTests : null }
            };
            info["id_scheme"] = "Item ids are 'm{model}/{childIndex}/...' paths in the Selection Tree; valid until models are appended, removed, reloaded or refreshed (older ids are then refused with STALE_IDS).";
            return info;
        }
    }
}
