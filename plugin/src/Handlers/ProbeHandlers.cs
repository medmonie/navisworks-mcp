using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NwApp = Autodesk.Navisworks.Api.Application;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// Phase 0: reports which version-sensitive API members exist in the installed Navisworks release,
    /// with their real signatures, so late-bound code paths can be confirmed or adapted in one round trip.
    /// </summary>
    internal static class ProbeHandlers
    {
        private const string Api = "Autodesk.Navisworks.Api.";
        private const string Clash = "Autodesk.Navisworks.Api.Clash.";

        private const string Parts = "Autodesk.Navisworks.Api.DocumentParts.";

        // Members the plugin relies on (verified against the Navisworks Manage 2027 API). On another release, a
        // missing entry pinpoints what to adapt.
        private static readonly string[][] Checks =
        {
            new[] { Api + "View", "GenerateImage", "GetClippingPlanes", "TrySetClippingPlanes", "Width", "Height" },
            new[] { Api + "Document", "ActiveView", "Grids", "CurrentViewpoint", "SavedViewpoints", "SelectionSets", "Models" },
            new[] { Parts + "DocumentGrids", "ActiveSystem", "Systems" },
            new[] { Api + "GridSystem", "ClosestIntersection" },
            new[] { Api + "GridIntersection", "DisplayName", "Level" },
            new[] { Api + "Viewpoint", "ZoomBox" },
            new[] { Parts + "DocumentCurrentViewpoint", "CreateCopy", "CopyFrom" },
            new[] { Api + "SavedViewpoint", ".ctor" },
            new[] { Parts + "DocumentSavedViewpoints", "Value", "AddCopy", "EditDisplayName", "Remove", "Move", "CurrentSavedViewpoint" },
            new[] { Parts + "DocumentSelectionSets", "Value", "AddCopy", "EditDisplayName", "Remove", "Move", "CreateSelectionSource" },
            new[] { Api + "SelectionSet", ".ctor", "HasSearch", "ExplicitModelItems", "GetSelectedItems" },
            new[] { Api + "SearchConditionCollection", "Add", "AddGroup" },
            new[] { Api + "SelectionSourceCollection", ".ctor", "Add" },
            new[] { Api + "Selection", "CopyFrom" },
            new[] { Api + "Comment", ".ctor" },
            new[] { Api + "CommentCollection", ".ctor", "Add" },
#if !NAVISWORKS2024
            new[] { Api + "Assignee", ".ctor", "DisplayName" },   // 2024: plain strings (see Compat.cs)
#endif
            new[] { Parts + "DocumentModels", "SetHidden", "ResetAllHidden", "OverridePermanentColor", "OverridePermanentTransparency" },
            new[] { Api + "ModelItem", "BoundingBox" },
            new[] { Api + "SavedItem", "CreateCopy", "Comments" },
            new[] { Api + "SavedItemCollection", "Add", "Clear" },
            new[] { Clash + "DocumentClashTests", "Value", "TestsAddCopy", "TestsEditTestFromCopy", "TestsRemove", "TestsRunTest",
                    "TestsEditResultStatus", "TestsEditResultAssignedTo", "TestsEditResultDescription", "TestsEditResultComments",
                    "TestsImageForResult" },
            new[] { Clash + "ClashTestsData", "TestsRoot" },
            new[] { Clash + "ClashTest", ".ctor", "LastRun", "SelectionA", "SelectionB", "TestType", "Tolerance" },
            new[] { Clash + "ClashSelection", "Selection" },
            new[] { Clash + "ClashResult", "Description", "AssignedTo", "ApprovedBy", "CreatedTime", "Center", "Item1", "Item2", "Comments" },
            new[] { Clash + "ClashResultGroup", ".ctor" },
            // Phase 3
            new[] { Api + "Document", "Database", "SaveFile", "IsModified", "FileName", "CreateCommentWithUniqueId" },
            new[] { Parts + "DocumentDatabase", "BeginTransaction", "Value" },
            new[] { Parts + "DocumentSavedViewpoints", "AddComment", "EditComments" },
            new[] { Parts + "DocumentSelectionSets", "AddComment", "EditComments", "ResolveSelectionSource" },
            new[] { Api + "SearchCondition", ".ctor", "CategoryCombinedName", "PropertyCombinedName", "Comparison", "Options", "Value" },
            new[] { Api + "ComApi.ComApiBridge", "State", "ToInwOaPath", "ToInwOpSelection" },
            new[] { Api + "Interop.ComApi.InwGUIPropertyNode2", "GUIAttributes", "SetUserDefined", "RemoveUserDefined" },
            new[] { Api + "Interop.ComApi.InwOpState10", "GetGUIPropertyNode", "ObjectFactory", "GetOverrideURL", "SetOverrideURL", "OverrideURLReset" },
            // Phase 4
            new[] { Api + "Timeliner.TimelinerDocumentExtensions", "GetTimeliner" },
            new[] { Api + "Timeliner.DocumentTimeliner", "Tasks", "TaskAddCopy", "TaskRemoveAt", "SimulationTaskTypes", "DataSources" },
            new[] { Api + "Timeliner.TimelinerTask", ".ctor", "Selection", "PlannedStartDate", "PlannedEndDate", "SimulationTaskTypeName", "DisplayId" },
            new[] { Api + "Timeliner.TimelinerSelection", "CopyFrom", "GetSelectedItems", "IsClear" }
        };

        private static readonly string[] Enums =
        {
            Api + "ImageGenerationStyle", Clash + "ClashTestType", Clash + "ClashResultStatus", Api + "CommentStatus",
            Api + "Timeliner.TaskStatus"
        };

        public static object ProbeApi(Params p)
        {
            foreach (var name in new[] { "Autodesk.Navisworks.Clash", "Autodesk.Navisworks.Timeliner", "Autodesk.Navisworks.ComApi", "Autodesk.Navisworks.Interop.ComApi" })
            {
                try { Assembly.Load(name); } catch { }
            }

            var assemblies = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a.GetName().Name.StartsWith("Autodesk.Navisworks", StringComparison.OrdinalIgnoreCase))
                .Select(a => (object)new Dictionary<string, object>
                {
                    { "name", a.GetName().Name }, { "version", a.GetName().Version.ToString() }
                }).ToList();

            var results = new List<object>();
            var missing = new List<string>();
            foreach (var check in Checks)
            {
                var type = Late.FindType(check[0]);
                foreach (var member in check.Skip(1))
                {
                    var entry = new Dictionary<string, object> { { "type", check[0].Replace(Parts, "").Replace(Api, "") }, { "member", member } };
                    if (type == null)
                    {
                        entry["found"] = false;
                        entry["note"] = "type not found";
                        missing.Add(check[0].Replace(Parts, "").Replace(Api, "") + "." + member);
                        results.Add(entry);
                        continue;
                    }
                    var sigs = Signatures(type, member);
                    entry["found"] = sigs.Count > 0;
                    if (sigs.Count > 0) entry["signatures"] = sigs;
                    else missing.Add(type.Name + "." + member);
                    results.Add(entry);
                }
            }

            var enums = new Dictionary<string, object>();
            foreach (var e in Enums)
            {
                var t = Late.FindType(e);
                enums[e.Replace(Parts, "").Replace(Api, "")] = t != null && t.IsEnum ? (object)Enum.GetNames(t) : null;
            }

            var runtime = new Dictionary<string, object>();
            var doc = NwApp.ActiveDocument;
            if (doc != null)
            {
                runtime["ActiveView"] = TypeName(Late.Get(doc, "ActiveView"));
                runtime["Grids"] = TypeName(Late.Get(doc, "Grids"));
                runtime["SavedViewpoints"] = TypeName(Late.Get(doc, "SavedViewpoints"));
                runtime["SelectionSets"] = TypeName(Late.Get(doc, "SelectionSets"));
            }

            return new Dictionary<string, object>
            {
                { "plugin_version", BridgeHost.PluginVersion },
                { "assemblies", assemblies },
                { "missing_count", missing.Count },
                { "missing", missing },
                { "checks", results },
                { "enums", enums },
                { "runtime_types", runtime },
                { "hint", missing.Count == 0
                    ? "All probed members exist."
                    : "Missing members disable only the tools that use them; send this output back so the plugin can be adapted." }
            };
        }

        private static string TypeName(object o)
        {
            return o == null ? null : o.GetType().FullName;
        }

        private static List<string> Signatures(Type type, string member)
        {
            var list = new List<string>();
            if (member == ".ctor")
            {
                foreach (var c in type.GetConstructors())
                    list.Add(type.Name + "(" + string.Join(", ", c.GetParameters().Select(x => x.ParameterType.Name)) + ")");
                return list;
            }
            foreach (var m in type.GetMember(member, BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                var mi = m as MethodInfo;
                if (mi != null)
                    list.Add(mi.ReturnType.Name + " " + mi.Name + "(" + string.Join(", ", mi.GetParameters().Select(x => x.ParameterType.Name + " " + x.Name)) + ")");
                var pi = m as PropertyInfo;
                if (pi != null)
                    list.Add(pi.PropertyType.Name + " " + pi.Name + (pi.CanWrite ? " { get; set; }" : " { get; }"));
            }
            return list;
        }
    }
}
