using dnlib.DotNet;
public static class Dump
{
    public static void ImplMap(string dir, string moduleName)
    {
        var seen = new SortedSet<string>();
        foreach (var f in Directory.GetFiles(dir, "*.dll"))
        {
            ModuleDefMD m;
            try { m = ModuleDefMD.Load(File.ReadAllBytes(f)); } catch { continue; }
            using (m)
            {
                foreach (var t in m.GetTypes())
                    foreach (var met in t.Methods)
                    {
                        var im = met.ImplMap;
                        if (im == null) continue;
                        var mod = im.Module?.Name?.String;
                        if (mod == null) continue;
                        if (string.Equals(mod, moduleName, StringComparison.OrdinalIgnoreCase))
                            seen.Add(im.Name?.String ?? met.Name);
                    }
            }
        }
        foreach (var s in seen) Console.WriteLine(s);
        Console.Error.WriteLine($"{seen.Count} symbols for {moduleName}");
    }
}
