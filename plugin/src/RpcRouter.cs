using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using NavisworksMcp.Handlers;

namespace NavisworksMcp
{
    internal sealed class RpcMethod
    {
        public Func<Params, object> Handler;
        public bool LongRunning;
    }

    /// <summary>Maps JSON-RPC method names to handlers and wraps results in { ok, result | error } envelopes.</summary>
    internal sealed class RpcRouter
    {
        private readonly BridgeConfig _cfg;
        private readonly Dictionary<string, RpcMethod> _methods = new Dictionary<string, RpcMethod>(StringComparer.OrdinalIgnoreCase);

        public RpcRouter(BridgeConfig cfg)
        {
            _cfg = cfg;

            // Phase 0
            Add("probe_api", ProbeHandlers.ProbeApi);

            Add("get_document_state", SessionHandlers.GetDocumentState);
            Add("get_session_status", SessionHandlers.GetSessionStatus);

            Add("get_model_hierarchy", ModelHandlers.GetModelHierarchy);
            Add("find_items_by_property", ModelHandlers.FindItemsByProperty);
            Add("get_selected_items_properties", ModelHandlers.GetSelectedItemsProperties);
            Add("get_item_properties", ModelHandlers.GetItemProperties);

            Add("select_items", SelectionHandlers.SelectItems);
            Add("set_visibility_and_override", SelectionHandlers.SetVisibilityAndOverride);

            Add("list_saved_viewpoints", ViewpointHandlers.ListSavedViewpoints);
            Add("activate_saved_viewpoint", ViewpointHandlers.ActivateSavedViewpoint);

            Add("list_selection_sets", SetHandlers.ListSelectionSets);
            Add("create_search_set", SetHandlers.CreateSearchSet);

            // Phase 1 - see & locate
            Add("capture_view_image", ViewHandlers.CaptureViewImage);
            Add("get_item_bounding_box", ViewHandlers.GetItemBoundingBox);
            Add("zoom_to_items", ViewHandlers.ZoomToItems);
            Add("set_section_box", ViewHandlers.SetSectionBox);
            Add("save_viewpoint", ViewHandlers.SaveViewpoint);
            Add("audit_model_freshness", AuditHandlers.AuditModelFreshness, longRunning: true);
            Add("check_property_completeness", AuditHandlers.CheckPropertyCompleteness, longRunning: true);

            // Phase 2 - search & sets
            Add("find_items", ModelHandlers.FindItems);
            Add("create_selection_set", SetHandlers.CreateSelectionSet);
            Add("rename_set", SetHandlers.RenameSet);
            Add("move_set", SetHandlers.MoveSet);
            Add("delete_set", SetHandlers.DeleteSet);

            Add("get_clash_tests", p => ClashHandlers.GetClashTests(p));
            Add("get_clash_results", p => ClashHandlers.GetClashResults(p));
            Add("run_clash_test", p => ClashHandlers.RunClashTest(p), longRunning: true);

            // Phase 2 - clash loop
            Add("create_clash_test", p => ClashAuthoringHandlers.CreateClashTest(p));
            Add("update_clash_test", p => ClashAuthoringHandlers.UpdateClashTest(p));
            Add("delete_clash_test", p => ClashAuthoringHandlers.DeleteClashTest(p));
            Add("update_clash_results", p => ClashAuthoringHandlers.UpdateClashResults(p), longRunning: true);
            Add("group_clash_results", p => ClashAuthoringHandlers.GroupClashResults(p), longRunning: true);
            Add("get_clash_report_data", p => ClashAuthoringHandlers.ClashReportData(p), longRunning: true);

            // Phase 3 - write-back & memory (ComApi / DocumentDatabase handlers are bound on first use)
            Add("set_user_properties", p => ComApiHandlers.SetUserProperties(p), longRunning: true);
            Add("get_user_properties", p => ComApiHandlers.GetUserProperties(p));
            Add("attach_link", p => ComApiHandlers.AttachLink(p), longRunning: true);
            Add("list_links", p => ComApiHandlers.ListLinks(p));
            Add("add_comment", p => CommentHandlers.AddComment(p));
            Add("list_comments", p => CommentHandlers.ListComments(p), longRunning: true);
            Add("log_review", p => ReviewLogHandlers.LogReview(p));
            Add("query_review_log", p => ReviewLogHandlers.QueryReviewLog(p));
            Add("save_document_as", p => ReviewLogHandlers.SaveDocumentAs(p), longRunning: true);
            Add("export_template", p => TemplateHandlers.ExportTemplate(p), longRunning: true);
            Add("import_template", p => TemplateHandlers.ImportTemplate(p), longRunning: true);

            // Phase 4 - TimeLiner 4D QA
            Add("list_timeliner_tasks", p => TimelinerHandlers.ListTasks(p), longRunning: true);
            Add("find_unattached_items", p => TimelinerHandlers.FindUnattachedItems(p), longRunning: true);
            Add("check_task_links", p => TimelinerHandlers.CheckTaskLinks(p), longRunning: true);
            Add("create_timeliner_tasks", p => TimelinerHandlers.CreateTasks(p), longRunning: true);
            Add("delete_timeliner_tasks", p => TimelinerHandlers.DeleteTasks(p));
            Add("list_timeliner_data_sources", p => TimelinerHandlers.ListDataSources(p));
        }

        private void Add(string name, Func<Params, object> handler, bool longRunning = false)
        {
            _methods[name] = new RpcMethod { Handler = handler, LongRunning = longRunning };
        }

        public Dictionary<string, object> Dispatch(string body)
        {
            var sw = Stopwatch.StartNew();
            object id = null;
            string method = null;
            try
            {
                var req = Json.ParseObject(body);
                req.TryGetValue("id", out id);
                method = new Params(req).RequireStr("method");

                RpcMethod m;
                if (!_methods.TryGetValue(method, out m))
                    throw new RpcException("UNKNOWN_METHOD", "Unknown method '" + method + "'.",
                        "Available: " + string.Join(", ", _methods.Keys));

                object rawParams;
                req.TryGetValue("params", out rawParams);
                var p = new Params(rawParams as IDictionary<string, object>);

                // Stale-id check before the handler and the generation stamp after it run on the UI thread with the
                // handler itself, so nothing can change the model in between (audit H7).
                string generation = null;
                object result = UiDispatcher.Invoke(() =>
                {
                    IdGeneration.Check(p);
                    var r = m.Handler(p);
                    generation = IdGeneration.Current();
                    return r;
                }, m.LongRunning ? _cfg.LongOperationTimeoutMs : _cfg.UiTimeoutMs);

                return new Dictionary<string, object>
                {
                    { "id", id }, { "ok", true }, { "result", result }, { "id_generation", generation },
                    { "elapsed_ms", sw.ElapsedMilliseconds }
                };
            }
            catch (Exception ex)
            {
                var rpc = Translate(ex);
                if (rpc.Code == "INTERNAL_ERROR") Log.Write("Method '" + method + "' failed: " + Unwrap(ex));
                return new Dictionary<string, object>
                {
                    { "id", id }, { "ok", false }, { "code", rpc.Code }, { "error", rpc.Message },
                    { "hint", rpc.Hint }, { "elapsed_ms", sw.ElapsedMilliseconds }
                };
            }
        }

        private static Exception Unwrap(Exception ex)
        {
            while (true)
            {
                if (ex is UiWorkException && ex.InnerException != null) { ex = ex.InnerException; continue; }
                if (ex is TargetInvocationException && ex.InnerException != null) { ex = ex.InnerException; continue; }
                var agg = ex as AggregateException;
                if (agg != null && agg.InnerExceptions.Count == 1) { ex = agg.InnerExceptions[0]; continue; }
                return ex;
            }
        }

        private static RpcException Translate(Exception ex)
        {
            ex = Unwrap(ex);
            var rpc = ex as RpcException;
            if (rpc != null) return rpc;

            var fnf = ex as FileNotFoundException;
            if (fnf != null && (fnf.FileName ?? fnf.Message).IndexOf("Navisworks.Clash", StringComparison.OrdinalIgnoreCase) >= 0)
                return new RpcException("CLASH_UNAVAILABLE", "Clash Detective assembly is not available in this Navisworks product.",
                    "Clash tools need Navisworks Manage (not Simulate/Freedom).");

            if (fnf != null && (fnf.FileName ?? fnf.Message).IndexOf("Navisworks.Timeliner", StringComparison.OrdinalIgnoreCase) >= 0)
                return new RpcException("TIMELINER_UNAVAILABLE", "The TimeLiner assembly is not available in this Navisworks product.",
                    "TimeLiner tools need Navisworks Manage or Simulate.");
            if (fnf != null && (fnf.FileName ?? fnf.Message).IndexOf("ComApi", StringComparison.OrdinalIgnoreCase) >= 0)
                return new RpcException("COMAPI_UNAVAILABLE", "The Navisworks COM API assembly could not be loaded.",
                    "User properties and hyperlinks need Autodesk.Navisworks.ComApi.dll from the Navisworks install folder.");

            if (ex is ObjectDisposedException)
                return new RpcException("STALE_OBJECT", "A Navisworks object was disposed while the request ran: " + ex.Message,
                    "The document probably changed (file opened/closed). Re-query and retry.");

            if (ex is System.Runtime.InteropServices.COMException)
                return new RpcException("NAVISWORKS_COM_ERROR", ex.Message,
                    "Navisworks rejected the operation. Check that the model is fully loaded and not read-only.");

            return new RpcException("INTERNAL_ERROR", ex.GetType().Name + ": " + ex.Message,
                "See the bridge log at " + Log.FilePath);
        }
    }
}
