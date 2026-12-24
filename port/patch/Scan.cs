using dnlib.DotNet;
using System.Collections.Generic;

public static class Scan
{
    public static void Imports(string dir)
    {
        var map = new SortedDictionary<string, SortedSet<string>>();
        foreach (var f in Directory.GetFiles(dir, "*.dll"))
        {
            ModuleDefMD m;
            try { m = ModuleDefMD.Load(File.ReadAllBytes(f)); } catch (Exception e) { Console.WriteLine("skip " + f + ": " + e.Message); continue; }
            using (m)
            {
                foreach (var t in m.GetTypes())
                    foreach (var met in t.Methods)
                    {
                        var im = met.ImplMap;
                        if (im == null) continue;
                        var mod = im.Module?.Name ?? "?";
                        if (!map.TryGetValue(mod, out var set)) map[mod] = set = new SortedSet<string>();
                        set.Add(Path.GetFileNameWithoutExtension(f) + "::" + t.Name + "." + met.Name);
                    }
            }
        }
        foreach (var kv in map)
        {
            Console.WriteLine($"### {kv.Key}  ({kv.Value.Count} imports)");
            foreach (var s in kv.Value) Console.WriteLine("    " + s);
        }
    }
}
