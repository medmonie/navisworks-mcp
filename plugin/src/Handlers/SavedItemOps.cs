using System;
using System.Linq;
using Autodesk.Navisworks.Api;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// Folder / insert / rename / move / delete for saved-item trees (DocumentSelectionSets, DocumentSavedViewpoints).
    /// All edits go through the document part's own methods (undo-aware), late-bound across the overloads
    /// different releases expose.
    /// </summary>
    internal static class SavedItemOps
    {
        public static SavedItemCollection Top(object part)
        {
            var v = Late.Get(part, "Value") as SavedItemCollection;
            if (v != null) return v;
            var root = Late.Get(part, "RootItem") as GroupItem;
            if (root != null) return root.Children;
            throw Late.Unsupported(part.GetType(), "Value");
        }

        private static GroupItem RootGroup(object part)
        {
            return Late.Get(part, "RootItem") as GroupItem;
        }

        public static GroupItem FindFolder(object part, string path)
        {
            var parts = Split(path);
            GroupItem parent = null;
            foreach (var seg in parts)
            {
                var children = parent == null ? Top(part) : parent.Children;
                parent = children.Cast<SavedItem>()
                    .FirstOrDefault(s => IsFolder(s) && string.Equals(s.DisplayName, seg, StringComparison.OrdinalIgnoreCase)) as GroupItem;
                if (parent == null) return null;
            }
            return parent;
        }

        public static GroupItem EnsureFolder(object part, string path, bool create)
        {
            var parts = Split(path);
            GroupItem parent = null;
            for (int i = 0; i < parts.Length; i++)
            {
                var sub = string.Join("/", parts.Take(i + 1).Select(NamePath.Escape));
                var existing = FindFolder(part, sub);
                if (existing == null)
                {
                    if (!create)
                        throw new RpcException("NOT_FOUND", "Folder '" + sub + "' does not exist.",
                            "Set create_folder=true, or list the tree first.");
                    Insert(part, parent, new FolderItem { DisplayName = parts[i] });
                    existing = FindFolder(part, sub); // inserted items are copies: re-fetch the live one
                    if (existing == null)
                        throw new RpcException("INTERNAL_ERROR", "Folder '" + sub + "' was created but could not be found again.");
                }
                parent = existing;
            }
            return parent;
        }

        public static bool IsFolder(SavedItem s)
        {
            return s is FolderItem || (s.IsGroup && s.GetType().Name == "GroupItem");
        }

        public static void Insert(object part, GroupItem parent, SavedItem item)
        {
            object ignored;
            if (parent == null)
            {
                if (Late.TryCall(part, "AddCopy", out ignored, item)) return;
                parent = RootGroup(part);
                if (parent == null) throw Late.Unsupported(part.GetType(), "AddCopy(SavedItem)");
            }
            if (Late.TryCall(part, "AddCopy", out ignored, parent, item)) return;
            if (Late.TryCall(part, "InsertCopy", out ignored, parent, parent.Children.Count, item)) return;
            throw new RpcException("UNSUPPORTED", "This Navisworks API does not expose inserting into a folder.",
                "Create it at the top level and move it in the Navisworks window, or run probe_api and report the result.");
        }

        public static void Rename(object part, SavedItem item, string newName)
        {
            object ignored;
            if (Late.TryCall(part, "EditDisplayName", out ignored, item, newName)) return;
            throw Late.Unsupported(part.GetType(), "EditDisplayName");
        }

        /// <summary>
        /// Removes a saved item and checks that it is gone. Remove(item) only removes top-level items and returns false
        /// for anything inside a folder (it used to be reported as deleted while it stayed): items in a folder go through
        /// Remove(folder, item), then RemoveAt(folder, index).
        /// </summary>
        public static void Remove(object part, ViewpointHandlers.SavedEntry e)
        {
            object r;
            if (e.Parent != null)
            {
                if (Late.TryCall(part, "Remove", out r, e.Parent, e.Item) && Gone(part, e, r)) return;
                if (Late.TryCall(part, "RemoveAt", out r, e.Parent, e.Index) && Gone(part, e, null)) return;
            }
            else
            {
                if (Late.TryCall(part, "Remove", out r, e.Item) && Gone(part, e, r)) return;
                if (Late.TryCall(part, "RemoveAt", out r, e.Index) && Gone(part, e, null)) return;
            }
            throw new RpcException("NOT_REMOVED", "Navisworks did not remove '" + e.Path + "'; nothing was deleted.",
                "Delete it in the Navisworks window, or run probe_api and report the result.");
        }

        /// <summary>True when the call reported success (or returns nothing) and the item is no longer in the tree.</summary>
        private static bool Gone(object part, ViewpointHandlers.SavedEntry e, object callResult)
        {
            if (callResult is bool && !(bool)callResult) return false;
            var guid = e.Item.Guid;
            var all = ViewpointHandlers.Flatten(Top(part));
            if (guid != Guid.Empty) return !all.Any(x => x.Item.Guid == guid);
            return !all.Any(x => string.Equals(x.Path, e.Path, StringComparison.OrdinalIgnoreCase));
        }

        public static void Move(object part, ViewpointHandlers.SavedEntry e, GroupItem newParent)
        {
            object ignored;
            var oldParent = e.Parent ?? RootGroup(part);
            var target = newParent ?? RootGroup(part);
            if (oldParent != null && target != null)
            {
                var count = (newParent == null ? Top(part) : newParent.Children).Count;
                if (Late.TryCall(part, "Move", out ignored, oldParent, e.Index, target, count)) return;
            }
            // Fallback: copy into the new folder, then re-locate and remove the original (Insert shifts indices).
            var origPath = e.Path;
            var origGuid = e.Item.Guid;
            Insert(part, newParent, e.Item);
            var liveOrig = ViewpointHandlers.Flatten(Top(part))
                .FirstOrDefault(x => NamePath.Same(x.Path, origPath) && (origGuid == Guid.Empty || x.Item.Guid == origGuid));
            Remove(part, liveOrig ?? e);
        }

        private static string[] Split(string path)
        {
            return NamePath.Split(path).ToArray();
        }
    }
}
