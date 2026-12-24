using System;
using System.Collections.Generic;

namespace Quasimorph.Companion
{
    public static class CompanionRegistry
    {
        static readonly Dictionary<string, Func<ICompanionElement>> _factories = new Dictionary<string, Func<ICompanionElement>>();
        static readonly List<string> _ids = new List<string>();

        public static IReadOnlyList<string> Ids { get { return _ids; } }

        public static void Register(string id, Func<ICompanionElement> factory)
        {
            if (string.IsNullOrEmpty(id) || factory == null) return;
            if (_factories.ContainsKey(id))
            {
                CompanionDiagnostics.Report("register",
                    hint: "Element id '" + id + "' is already registered; keep the first registration and use a namespaced id.",
                    element: id, title: "ELEMENT REGISTRATION ERROR");
                return;
            }
            _factories[id] = factory;
            _ids.Add(id);
        }

        public static bool Contains(string id)
        {
            return !string.IsNullOrEmpty(id) && _factories.ContainsKey(id);
        }

        public static ICompanionElement Create(string id)
        {
            Func<ICompanionElement> f;
            if (string.IsNullOrEmpty(id) || !_factories.TryGetValue(id, out f)) return null;
            return f();
        }

        internal static void ClearNonBuiltin() { }
    }
}
