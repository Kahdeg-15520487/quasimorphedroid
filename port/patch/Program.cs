using dnlib.DotNet;
using dnlib.DotNet.Emit;

// usage: patch <gameManagedDir> <outManagedDir> <moduleManagedDir>
if (args.Length == 2 && args[0] == "--scan-imports") { Scan.Imports(args[1]); return; }
if (args.Length == 3 && args[0] == "--dump-implmap") { Dump.ImplMap(args[1], args[2]); return; }
var gameManaged = args[0];
var outManaged = args[1];
var moduleManaged = args[2];

Directory.CreateDirectory(outManaged);

static bool IsEngine(string n) => n.StartsWith("UnityEngine") || n.StartsWith("Unity.");

// dnlib marks a fresh AssemblyRef with the PublicKey flag while the blob stays empty, which Roslyn
// then rejects ("Invalid public key") when the shim is compiled against the patched game assembly.
static AssemblyRefUser ShimAssemblyRef()
{
    var r = new AssemblyRefUser("QuasimorphDroid", new Version(1, 0, 0, 0));
    r.Attributes &= ~AssemblyAttributes.PublicKey;
    r.PublicKeyOrToken = new PublicKeyToken();
    return r;
}

var engineFiles = Directory.GetFiles(moduleManaged, "*.dll")
    .Select(Path.GetFileName)
    .Where(f => f != null && IsEngine(Path.GetFileNameWithoutExtension(f)!))
    .ToHashSet(StringComparer.OrdinalIgnoreCase);

// 1) stage assemblies: game + third-party (minus the Windows Rewired backend), engine from Android module
foreach (var src in Directory.GetFiles(gameManaged, "*.dll"))
{
    var name = Path.GetFileName(src);
    if (name == "Rewired_Windows.dll") { Console.WriteLine("drop " + name); continue; }
    if (engineFiles.Contains(name)) continue;
    File.Copy(src, Path.Combine(outManaged, name), true);
}
var keepWindows = Environment.GetEnvironmentVariable("KEEP_WINDOWS_ENGINE") == "1";
if (!keepWindows)
foreach (var name in engineFiles)
    File.Copy(Path.Combine(moduleManaged, name), Path.Combine(outManaged, name), true);
Console.WriteLine("staged managed dlls: " + Directory.GetFiles(outManaged, "*.dll").Length + (keepWindows ? " (windows engine kept)" : ""));

// 2) Rewired_Core: expose the custom-platform options holder (no-op its reset).
{
    var path = Path.Combine(outManaged, "Rewired_Core.dll");
    using var mod = ModuleDefMD.Load(File.ReadAllBytes(path));
    var holder = mod.Types.FirstOrDefault(t => t.Name == "jpUoYpWDgiLEqTBhWjDbJGkEjLoh")
                 ?? throw new Exception("Rewired options holder not found");
    holder.Attributes &= ~TypeAttributes.VisibilityMask;
    holder.Attributes |= TypeAttributes.Public;
    foreach (var m in holder.Methods) { m.Attributes &= ~MethodAttributes.MemberAccessMask; m.Attributes |= MethodAttributes.Public; }
    var reset = holder.Methods.FirstOrDefault(m => m.Name == "zfjwEXWfHsUFDazoOuwIVLKRpriE");
    if (reset != null && reset.HasBody)
    {
        reset.Body.Instructions.Clear();
        reset.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
    }
    mod.Write(path + ".tmp"); File.Move(path + ".tmp", path, true);
    Console.WriteLine("publicized " + holder.FullName);
}

// 3) Assembly-CSharp: platform -> Custom, ICustomPlatformInitializer on Rewired.InputManager, stub Windows initializer
{
    var path = Path.Combine(outManaged, "Assembly-CSharp.dll");
    using var asm = ModuleDefMD.Load(File.ReadAllBytes(path));

    var rewiredAsmRef = asm.GetAssemblyRefs().FirstOrDefault(a => a.Name == "Rewired_Core")
                        ?? throw new Exception("Rewired_Core assembly reference missing");
    var ifaceRef = new TypeRefUser(asm, "Rewired.Platforms.Custom", "ICustomPlatformInitializer", rewiredAsmRef);
    var optionsRef = new TypeRefUser(asm, "Rewired.Platforms.Custom", "CustomPlatformInitOptions", rewiredAsmRef);

    var inputManager = asm.Find("Rewired.InputManager", false) ?? throw new Exception("Rewired.InputManager not found");
    var shimAsmRef = ShimAssemblyRef();
    var shimTypeRef = new TypeRefUser(asm, "QuasimorphDroid", "DroidPlatform", shimAsmRef);

    // a) DetectPlatform asks the shim: Platform.Android when a physical controller is connected
    //    (Rewired's own Android Unity-Input source drives it, the on-screen gamepad stays off),
    //    Platform.Custom otherwise (our virtual gamepad in DroidInputSource).
    var detect = inputManager.FindMethod("DetectPlatform") ?? throw new Exception("DetectPlatform not found");
    var platformRef = new TypeRefUser(asm, "Rewired.Platforms", "Platform", rewiredAsmRef);
    var detectPlatformRef = new MemberRefUser(asm, "DetectPlatform",
        MethodSig.CreateStatic(new ValueTypeSig(platformRef)), shimTypeRef);
    int patched = 0;
    var instrs = detect.Body.Instructions;
    for (int i = 0; i < instrs.Count; i++)
    {
        var ins = instrs[i];
        if (ins.OpCode == OpCodes.Stfld && ins.Operand is IField f
            && f.Name == "platform" && f.DeclaringType.Name == "InputManager_Base")
        {
            var prev = i > 0 ? instrs[i - 1] : null;
            if (prev != null && prev.OpCode == OpCodes.Ldc_I4_1)
            {
                prev.OpCode = OpCodes.Call;
                prev.Operand = detectPlatformRef;
                patched++;
            }
        }
    }
    if (patched != 1) throw new Exception("expected exactly one platform assignment, got " + patched);
    Console.WriteLine("DetectPlatform -> DroidPlatform.DetectPlatform() (Android with a physical controller, Custom otherwise)");

    // b) implement ICustomPlatformInitializer on the Rewired InputManager behaviour
    var sig = MethodSig.CreateStatic(optionsRef.ToTypeSig());
    var shimMethodRef = new MemberRefUser(asm, "GetCustomPlatformInitOptions", sig, shimTypeRef);

    if (!inputManager.Interfaces.Any(x => x.Interface.Name == "ICustomPlatformInitializer"))
        inputManager.Interfaces.Add(new InterfaceImplUser(ifaceRef));

    var method = new MethodDefUser("GetCustomPlatformInitOptions",
        MethodSig.CreateInstance(optionsRef.ToTypeSig()),
        MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot |
        MethodAttributes.Virtual | MethodAttributes.Final)
    {
        ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed
    };
    var body = new CilBody();
    body.Instructions.Add(Instruction.Create(OpCodes.Call, shimMethodRef));
    body.Instructions.Add(Instruction.Create(OpCodes.Ret));
    method.Body = body;
    inputManager.Methods.Add(method);
    Console.WriteLine("Rewired.InputManager now implements ICustomPlatformInitializer");

    // c) Windows-only platform initializer -> null
    var externalTools = asm.Find("Rewired.Utils.ExternalTools", false);
    var gpi = externalTools?.FindMethod("GetPlatformInitializer");
    if (gpi != null && gpi.HasBody)
    {
        gpi.Body.Instructions.Clear();
        gpi.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
        gpi.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        Console.WriteLine("stubbed ExternalTools.GetPlatformInitializer -> null");
    }

    // d) input-mode auto-detect: on Android a touch is also reported as mouse button 0, so the
    //    game's AnyKeyboardOrMouseKeyPressed (InputHelper._allKeyCodes includes Mouse0..Mouse6) was
    //    true for any finger on the screen. Holding an on-screen gamepad button then flipped the
    //    input mode Controller <-> KeyboardAndMouse every frame: a held button read as repeated
    //    press/release (tooltip hold prompt flickering, Confirm retriggering, ...). The shim's
    //    version ignores the mouse keys; the title screen accepts a touch as "press any key" again.
    var booleanSig = MethodSig.CreateStatic(asm.CorLibTypes.Boolean);
    var inputController = asm.Find("MGSC.InputController", false) ?? throw new Exception("MGSC.InputController not found");
    var kbGetter = inputController.FindMethod("get_AnyKeyboardOrMouseKeyPressed")
                   ?? throw new Exception("InputController.get_AnyKeyboardOrMouseKeyPressed not found");
    var kbRef = new MemberRefUser(asm, "AnyKeyboardKeyPressed", booleanSig, shimTypeRef);
    var kbBody = kbGetter.Body;
    kbBody.ExceptionHandlers.Clear();
    kbBody.Instructions.Clear();
    kbBody.Variables.Clear();
    kbBody.Instructions.Add(Instruction.Create(OpCodes.Call, kbRef));
    kbBody.Instructions.Add(Instruction.Create(OpCodes.Ret));
    kbBody.MaxStack = 1;
    Console.WriteLine("InputController.AnyKeyboardOrMouseKeyPressed -> DroidPlatform.AnyKeyboardKeyPressed() (mouse keys ignored)");

    var pressScreen = asm.Find("MGSC.PressAnyKeyScreen", false) ?? throw new Exception("MGSC.PressAnyKeyScreen not found");
    var titleUpdate = pressScreen.FindMethod("Update") ?? throw new Exception("PressAnyKeyScreen.Update not found");
    var titleRef = new MemberRefUser(asm, "TitleInputPressed", booleanSig, shimTypeRef);
    int titlePatched = 0;
    var tIns = titleUpdate.Body.Instructions;
    for (int i = 0; i < tIns.Count; i++)
    {
        if (tIns[i].OpCode == OpCodes.Callvirt && tIns[i].Operand is IMethod tcm
            && tcm.Name == "get_AnyKeyboardOrMouseKeyPressed")
        {
            tIns[i].OpCode = OpCodes.Pop;
            tIns[i].Operand = null;
            tIns.Insert(i + 1, Instruction.Create(OpCodes.Call, titleRef));
            titlePatched++;
            break;
        }
    }
    if (titlePatched != 1) throw new Exception("PressAnyKeyScreen.Update: expected one get_AnyKeyboardOrMouseKeyPressed call, got " + titlePatched);
    Console.WriteLine("PressAnyKeyScreen.Update -> DroidPlatform.TitleInputPressed() (+ touch)");

    // e) 1.1 loads mod assemblies through UnityEngine.Assemblies.CurrentAssemblies.LoadFromPath,
    //    which calls a Mono-scripting-backend internal call (LoadAssemblyFromPathMono) the IL2CPP
    //    player's libunity never registers: "cant resolve internal call to
    //    UnityEngine.Assemblies.CurrentAssemblies::LoadAssemblyFromPathMono_Injected" -> every
    //    assembly mod fails with MissingMethodException. The arm64m build runs the game on Mono, so
    //    plain Assembly.LoadFrom (the 1.0.4 route) works: rewrite the call in UserModSystem.
    var modSystem = asm.Find("MGSC.UserModSystem", false) ?? throw new Exception("MGSC.UserModSystem not found");
    var loadModAsms = modSystem.FindMethod("LoadModAssemblies") ?? throw new Exception("UserModSystem.LoadModAssemblies not found");
    var asmTypeRef = new TypeRefUser(asm, "System.Reflection", "Assembly", asm.CorLibTypes.AssemblyRef);
    var loadFromRef = new MemberRefUser(asm, "LoadFrom",
        MethodSig.CreateStatic(asmTypeRef.ToTypeSig(), asm.CorLibTypes.String), asmTypeRef);
    int modPatched = 0;
    foreach (var ins in loadModAsms.Body.Instructions)
    {
        if (ins.OpCode == OpCodes.Call && ins.Operand is IMethod cma && cma.Name == "LoadFromPath"
            && cma.DeclaringType.Name == "CurrentAssemblies")
        {
            ins.Operand = loadFromRef;
            modPatched++;
        }
    }
    if (modPatched != 1) throw new Exception("UserModSystem.LoadModAssemblies: expected one CurrentAssemblies.LoadFromPath call, got " + modPatched);
    Console.WriteLine("UserModSystem.LoadModAssemblies -> Assembly.LoadFrom (Mono)");

    // f) on-screen gamepad touches are real touches, so Android also mirrors them as legacy mouse
    //    input (Input.GetMouseButton(0)). DragController.Update/LateUpdate read that directly and in
    //    Controller mode RaycastSlotUnderCursor() returns UI.Navigation.Selected instead of raycasting
    //    the pointer: touching D-pad/A on the overlay therefore began dragging the selected cargo
    //    item ("held with the cursor") and a quick tap on D-pad left it dragging. Skip the legacy
    //    mouse handlers whenever the emulated mouse comes from an overlay control; real touches on
    //    the inventory keep the normal mouse-emulated drag/drop.
    var drag = asm.Find("MGSC.DragController", false) ?? throw new Exception("MGSC.DragController not found");
    var overlayTypeRef = new TypeRefUser(asm, "QuasimorphDroid", "DroidOverlay", shimAsmRef);
    var overlayMouseRef = new MemberRefUser(asm, "get_OverlayOwnsMouse", booleanSig, overlayTypeRef);
    void SuppressOverlayMouse(MethodDef m, string label)
    {
        if (m == null || !m.HasBody || m.Body.Instructions.Count == 0)
            throw new Exception("DragController." + label + " missing/empty");
        if (m.Body.HasExceptionHandlers)
            throw new Exception("DragController." + label + " has exception handlers");
        var ins = m.Body.Instructions;
        var first = ins[0];
        ins.Insert(0, Instruction.Create(OpCodes.Call, overlayMouseRef));
        ins.Insert(1, Instruction.Create(OpCodes.Brfalse, first));
        ins.Insert(2, Instruction.Create(OpCodes.Ret));
        if (m.Body.MaxStack < 1) m.Body.MaxStack = 1;
    }
    SuppressOverlayMouse(drag.FindMethod("Update"), "Update");
    SuppressOverlayMouse(drag.FindMethod("LateUpdate"), "LateUpdate");
    Console.WriteLine("DragController.Update/LateUpdate -> skipped while the mouse is an overlay-control touch");

    asm.Write(path + ".tmp"); File.Move(path + ".tmp", path, true);
}

// 4) optional: disable the ProPixelizer/pixelization renderer feature (env NO_PIXELIZER=1).
//    Its passes rebuild an object-ID + depth buffer every frame; on GLES 3.0 (no ES 3.1 image
//    load/store) the metadata buffer can come back garbage, which turns the whole 3D scene into
//    blocky colour noise. Disabling it leaves the game's own pixel art intact.
if (Environment.GetEnvironmentVariable("NO_PIXELIZER") == "1")
{
    var path = Path.Combine(outManaged, "Assembly-CSharp.dll");
    using var mod = ModuleDefMD.Load(File.ReadAllBytes(path));
    int hits = 0;
    foreach (var t in mod.GetTypes())
    {
        if (!t.Name.String.StartsWith("Pixelizator")) continue;
        foreach (var m in t.Methods)
        {
            if (!m.HasBody) continue;
            var ins = m.Body.Instructions;
            if (m.Name == "AddRenderPasses")
            {
                ins.Clear();
                ins.Add(Instruction.Create(OpCodes.Ret));            // renderer adds nothing
                Console.WriteLine("pixelizator: " + t.Name + "." + m.Name + " -> ret");
                hits++;
            }
            else if (m.Name == "Create" && t.Name == "PixelizatorSRF")
            {
                // Create() looks up the four pro pixelizer shaders; keep it, the pass list is empty now.
            }
        }
    }
    if (hits == 0) Console.WriteLine("WARNING: PixelizatorSRF.AddRenderPasses not found");
    mod.Write(path + ".tmp"); File.Move(path + ".tmp", path, true);
}

Console.WriteLine("patch done");
