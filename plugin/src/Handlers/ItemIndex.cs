using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.Navisworks.Api;
using NwApp = Autodesk.Navisworks.Api.Application;

namespace NavisworksMcp.Handlers
{
    /// <summary>
    /// Stable-per-session item ids of the form "m{model}/{child}/{child}..." (indices in the Selection Tree).
    /// Ids stay valid until models are appended/removed/reloaded. Child-index maps are cached per request.
    /// </summary>
    internal sealed class ItemIndex
    {
        // [0-9]{1,9}: ASCII digits only (\d also matches Arabic-Indic digits, which int.Parse rejects) and at most
        // 9 of them, so int.Parse below cannot overflow. A malformed id is "not found", not INTERNAL_ERROR.
        private static readonly Regex IdPattern = new Regex(@"^m([0-9]{1,9})((?:/[0-9]{1,9})*)$", RegexOptions.Compiled);

        private readonly List<ModelItem> _roots = new List<ModelItem>();
        private readonly Dictionary<ModelItem, Dictionary<ModelItem, int>> _childMaps =
            new Dictionary<ModelItem, Dictionary<ModelItem, int>>();

        public ItemIndex(Document doc)
        {
            for (int i = 0; i < doc.Models.Count; i++) _roots.Add(doc.Models[i].RootItem);
        }

        public string IdOf(ModelItem item)
        {
            var parts = new List<int>();
            var cur = item;
            while (cur.Parent != null)
            {
                parts.Add(IndexInParent(cur));
                cur = cur.Parent;
            }
            int modelIndex = -1;
            for (int i = 0; i < _roots.Count; i++)
                if (_roots[i].Equals(cur)) { modelIndex = i; break; }

            parts.Reverse();
            var sb = new StringBuilder("m").Append(modelIndex);
            foreach (var p in parts) sb.Append('/').Append(p);
            return sb.ToString();
        }

        private int IndexInParent(ModelItem item)
        {
            var parent = item.Parent;
            Dictionary<ModelItem, int> map;
            if (!_childMaps.TryGetValue(parent, out map))
            {
                map = new Dictionary<ModelItem, int>();
                int i = 0;
                foreach (ModelItem c in parent.Children)
                {
                    if (!map.ContainsKey(c)) map[c] = i;
                    i++;
                }
                _childMaps[parent] = map;
            }
            int idx;
            if (map.TryGetValue(item, out idx)) return idx;

            // Fallback if hashing of wrapper objects is not identity-stable: linear Equals scan.
            int j = 0;
            foreach (ModelItem c in parent.Children)
            {
                if (c.Equals(item)) return j;
                j++;
            }
            return -1;
        }

        public ModelItem TryResolve(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            var m = IdPattern.Match(id.Trim());
            if (!m.Success) return null;
            int modelIndex = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            if (modelIndex < 0 || modelIndex >= _roots.Count) return null;
            var cur = _roots[modelIndex];
            var rest = m.Groups[2].Value;
            if (rest.Length == 0) return cur;
            foreach (var part in rest.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int idx = int.Parse(part, CultureInfo.InvariantCulture);
                cur = cur.Children.ElementAtOrDefault(idx);
                if (cur == null) return null;
            }
            return cur;
        }

        public ModelItem Resolve(string id)
        {
            var item = TryResolve(id);
            if (item == null)
                throw new RpcException("ITEM_NOT_FOUND", "Item id '" + id + "' does not exist in the current document.",
                    "Ids look like 'm0/2/5' and change when models are appended or reloaded. Re-query with get_model_hierarchy or find_items_by_property.");
            return item;
        }
    }
}
