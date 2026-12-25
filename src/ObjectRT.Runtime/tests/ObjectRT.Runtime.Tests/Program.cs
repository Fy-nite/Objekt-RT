using ObjektRT.Core.Model;
using ObjektRT.Core.Parsing;
using ObjektRT.Core.Serialization;
using ObjectRT.Runtime;
using ObjectRT.Runtime.Reflection;
using ObjectRT.VM;

// ── Tiny assertion harness (no external test framework) ────────────────────
var failures = new List<string>();
int passed = 0;

void Check(bool condition, string name, string? detail = null)
{
    if (condition)
    {
        passed++;
        Console.WriteLine($"  PASS  {name}");
    }
    else
    {
        failures.Add(name);
        Console.WriteLine($"  FAIL  {name}{(detail != null ? $"\n        {detail}" : "")}");
    }
}

// ── Sample module: inheritance (classes), overrides, attributes ────────────

const string ShapeOil = """
module ReflectTest version 1.0.0

@Author("alice")
class Shape {
    field id: int32
    virtual method Describe(this: object) -> string {
        ldstr "shape"
        ret
    }
}

class Circle : Shape {
    override method Describe(this: object) -> string {
        ldstr "circle"
        ret
    }
}

class Square : Circle {
}

class MathBase {
    static field factor: int32
    static method Triple(x: int32) -> int32 {
        ldarg x
        ldc.i4 3
        mul
        ret
    }
}

class Calc : MathBase {
    static method Quadruple(x: int32) -> int32 {
        ldarg x
        ldc.i4 4
        mul
        ret
    }
}

class ShapeFactory {
    static method Make() -> object {
        newobj Circle
        ret
    }
}
""";

// ── 1. Module-level reflection ─────────────────────────────────────────────

Console.WriteLine("== 1. Module reflection ==");

var mod = OilFileReader.ParseString(ShapeOil);
var reflector = ModuleReflector.From(mod);

Check(reflector.ModuleName == "ReflectTest", "module name");
Check(reflector.GetTypes().Count == 6, "six types found", $"got {reflector.GetTypes().Count}");
Check(reflector.GetType("Shape") is { Name: "Shape" }, "GetType by name");
Check(reflector.GetType("Missing") == null, "GetType unknown -> null");

var shape = reflector.GetType("Shape")!;
var circle = reflector.GetType("Circle")!;
var square = reflector.GetType("Square")!;
var mathBase = reflector.GetType("MathBase")!;
var calc = reflector.GetType("Calc")!;

Check(shape.Kind == TypeKind.Class && !shape.IsInterface && !shape.IsStruct, "Shape is a class");
Check(shape.GetAttributes() is [{ Name: "Author" } attrs] && attrs.Arguments.Count == 1,
    "type attribute found", $"attrs={string.Join(";", shape.GetAttributes())}");
Check(shape.GetAttributes()[0].Arguments[0] == "alice", "attribute arg resolved (unquoted)");

// ── 1b. Fields ────────────────────────────────────────────────────────

Console.WriteLine("== 1b. Field reflection ==");

Check(shape.GetField("id") is { IsStatic: false }, "instance field IsStatic false");
Check(mathBase.GetField("factor") is { IsStatic: true }, "static field IsStatic true");
Check(calc.GetField("factor") is { IsStatic: true }, "inherited static field found via derived");
Check(shape.GetFields().Select(f => f.Name).Contains("id"), "GetFields includes declared field");
Check(calc.GetFields().Select(f => f.Name).Contains("factor"), "GetFields includes inherited field");

// ── 2. Inheritance hierarchy ───────────────────────────────────────────────

Console.WriteLine("== 2. Inheritance hierarchy ==");

Check(circle.BaseType == shape, "Circle : Shape");
Check(square.BaseType == circle, "Square : Circle");
Check(shape.BaseType == null, "Shape has no base");
Check(square.IsSubclassOf(shape), "Square is subclass of Shape");
Check(square.IsSubclassOf(circle), "Square is subclass of Circle");
Check(!circle.IsSubclassOf(square), "Circle is not subclass of Square");
Check(shape.IsAssignableFrom(square), "Shape assignable from Square");
Check(square.IsAssignableFrom(square), "type assignable from itself");
Check(circle.IsAssignableFrom(square), "Circle assignable from Square");
Check(!square.IsAssignableFrom(shape), "Square not assignable from Shape");
Check(square.GetHierarchy().SequenceEqual(new[] { square, circle, shape }),
    "hierarchy order most-derived first",
    string.Join(" <- ", square.GetHierarchy().Select(t => t.Name)));

// ── 3. Inheritance-aware method lookup ─────────────────────────────────────

Console.WriteLine("== 3. Method lookup through inheritance ==");

var describe = square.FindMethod("Describe");
Check(describe != null, "FindMethod finds method through base chain");
Check(describe!.DeclaringType == circle, "most-derived override wins", $"declaring={describe.DeclaringType.Name}");
Check(describe.IsOverride && !describe.IsStatic && describe.IsVirtual == false, "Describe is override, not static");
Check(describe.GetBaseDefinition()?.DeclaringType == shape, "GetBaseDefinition resolves to Shape.Describe");
Check(describe.GetBaseDefinition() is { IsVirtual: true, IsOverride: false }, "base definition is virtual, not override");
Check(square.GetMethod("Describe")?.DeclaringType == circle, "GetMethod walks inheritance");

var ownDescribe = circle.GetDeclaredMethod("Describe");
Check(ownDescribe?.DeclaringType == circle, "GetDeclaredMethod returns own only");

Check(describe.QualifiedName == "Circle.Describe", "qualified name", describe.QualifiedName);
Check(describe.ReturnTypeName == "string", "return type resolved");
Check(describe.ParameterCount == 1, "instance method declares 'this' as param 0", $"count={describe.ParameterCount}");
Check(describe.GetParameters() is [{ Name: "this" }], "parameter metadata", string.Join(",", describe.GetParameters()));

var squareMethods = square.GetMethods();
Check(squareMethods.Count(m => m.Name == "Describe") == 2,
    "GetMethods includes declared + inherited", $"count={squareMethods.Count}");

var triple = calc.FindMethod("Triple");
Check(triple?.DeclaringType == mathBase, "inherited static found via derived type", $"declaring={triple?.DeclaringType.Name}");
Check(triple is { IsStatic: true }, "Triple is static");
Check(triple?.QualifiedName == "MathBase.Triple", "inherited method's qualified name uses declaring type");

var byQualified = reflector.FindMethod("Square.Describe");
Check(byQualified?.DeclaringType == circle, "qualified name resolves through inheritance");

var quad = calc.GetDeclaredMethod("Quadruple");
Check(quad?.DeclaringType == calc && quad!.IsStatic, "own static method found");
Check(quad!.GetBaseDefinition() == quad, "non-override base definition is itself");

// ── 4. Runtime invocation (method references in action) ────────────────────

Console.WriteLine("== 4. Invocation ==");

var rt = new Runtime();
rt.LoadModule(mod);

Check(rt.GetReflector() != null, "GetReflector after load");
Check(rt.GetReflector()!.ModuleName == "ReflectTest", "reflector wraps loaded module");

Check(rt.CallMethod<int>("MathBase.Triple", 5) == 15, "direct static call");
Check(rt.CallMethod<int>("Calc.Triple", 7) == 21, "inherited static call via derived type name");
Check(rt.CallMethod<int>("Calc.Quadruple", 5) == 20, "own static call via derived type");

Check(triple!.Invoke(rt, null, 6) is int t6 && t6 == 18, "MethodInfo.Invoke static");
Check(quad!.Invoke(rt, null, 6) is int q6 && q6 == 24, "MethodInfo.Invoke own static");

// Instance round-trip: factory returns a VM object handle (boxed uint),
// which Invoke marshals back as the 'this' receiver.
var receiver = rt.CallMethod<object>("ShapeFactory.Make");
Check(receiver is uint, "factory returned an object handle", receiver?.GetType().FullName ?? "null");
var describeInfo = circle.FindMethod("Describe")!;
var result = describeInfo.Invoke(rt, receiver);
Check(result is "circle", "instance method invoked with receiver", result?.ToString() ?? "null");

// Static invocation must reject a receiver.
bool threw = false;
try { triple.Invoke(rt, new object()); }
catch (ArgumentException) { threw = true; }
Check(threw, "Invoke rejects receiver on static method");

// ── 4b. In-language Reflect binding ────────────────────────────────────────

Console.WriteLine("== 4b. Reflect binding ==");
var reflectNs = typeof(ObjektRT.Stdlib.System.Reflect);

rt.RegisterClrType("Reflect", reflectNs);
Check(reflectNs.GetProperty("Host")!.GetValue(null) != null, "reflect host attached on load");
Check(rt.CallMethod<string>("Reflect.ModuleName") == "ReflectTest", "Reflect.ModuleName via binding");

var reflectedTypes = (string[]?)rt.CallMethod<object?>("Reflect.Types");
Check(reflectedTypes != null && reflectedTypes.Contains("Circle"), "Reflect.Types lists Circle",
    string.Join(",", reflectedTypes ?? Array.Empty<string>()));
Check(rt.CallMethod<bool>("Reflect.HasType", "Shape"), "Reflect.HasType resolves short name");
Check(rt.CallMethod<string>("Reflect.Resolve", "Square.Describe") == "Circle.Describe",
    "Reflect.Resolve walks inheritance");
Check(rt.CallMethod<bool>("Reflect.IsSubclassOf", "Square", "Shape"), "Reflect.IsSubclassOf");

rt.CallMethod<object?>("Reflect.SetStatic", "MathBase", "factor", 7);
Check((int)rt.CallMethod<object>("Reflect.GetStatic", "MathBase", "factor")! == 7,
    "Reflect.GetStatic/SetStatic round-trip");

// ── 5. Static field metadata survives the ORBT binary round-trip ──────────

Console.WriteLine("== 5. ORBT binary round-trip (static fields) ==");

var binary = new ORBTWriter().WriteModule(mod);
var fromBinary = OrbtFileReader.ReadBytes(binary);
var reflBin = ModuleReflector.From(fromBinary);
Check(reflBin.GetType("MathBase")?.GetField("factor") is { IsStatic: true }, "static field survives binary round-trip");
Check(reflBin.GetType("Shape")?.GetField("id") is { IsStatic: false }, "instance field flag survives binary round-trip");
Check(reflBin.GetType("Circle")?.FindMethod("Describe")?.DeclaringType.Name == "Circle", "inheritance lookup works on binary-loaded module");

// ── 6. Optional / default parameters on CLR methods ───────────────────────

Console.WriteLine("== 6. Optional parameters ==");

// Register a CLR type whose methods and constructors use optional parameters,
// mimicking the V12.Core.Element(string? name = null, string? description = null,
// IWorldElement? parent = null) pattern.
rt.RegisterClrType("TestDefaults", typeof(TestDefaults));

// Static method with optional params: call with fewer args than declared.
Check(rt.CallMethod<string>("TestDefaults.Greet", "bob") == "hi bob",
    "static method called with one optional arg omitted");
// Call with BOTH optionals omitted.
Check(rt.CallMethod<string>("TestDefaults.Greet") == "hi anon",
    "static method called with both optional args omitted");
// Call with all args supplied (backward compatibility).
Check(rt.CallMethod<string>("TestDefaults.Greet", "eve", 42) == "hi eve age 42",
    "static method called with all args supplied");

// Constructor with optional params: omitted trailing args fill from defaults.
var objFull  = rt.CallMethod<object>("TestDefaults..ctor", "x");
var objShort = rt.CallMethod<object>("TestDefaults..ctor");
Check(objFull  != null, "constructor called with one arg");
Check(objShort != null, "constructor called with zero args");

// ── Host roots: a pinned handle survives a collection ─────────────────────

Console.WriteLine("Host roots");
var pinMod = OilFileReader.ParseString(ShapeOil);
var pinRt = new Runtime();
pinRt.LoadModule(pinMod);
var pinnedObj = pinRt.AllocateObject("Shape");
Check(pinnedObj != null, "object allocated for pinning");
if (pinnedObj != null)
{
    Check(pinRt.IsObjectAlive(pinnedObj), "allocated object is live");

    pinRt.PinObject(pinnedObj);
    Check(pinRt.PinnedObjectCount == 1, "pin records a host root");

    pinRt.CollectGC();
    Check(pinRt.IsObjectAlive(pinnedObj), "pinned object survives a collection");

    pinRt.UnpinObject(pinnedObj);
    Check(pinRt.PinnedObjectCount == 0, "unpin drops the host root");

    pinRt.CollectGC();
    Check(!pinRt.IsObjectAlive(pinnedObj), "unpinned object is reclaimed");
}

// ── 7. Debug state: file-aware breakpoints, snapping, stepping ─────────────

Console.WriteLine("== 7. Debug state ==");

const string DebugOil = """
module DebugTest version 1.0.0

class Program {
    static method Main() -> int32 {
        // #line 5:9 file "C:\src\a.ct" "var x = 1"
        ldc.i4 1
        // #line 6:9 file "C:\src\a.ct" "var y = 2"
        ldc.i4 2
        add
        ret
    }
    static method Other() -> int32 {
        // #line 5:9 file "C:\src\b.ct" "var z = 3"
        ldc.i4 3
        ret
    }
}
""";

var debugMod = OilFileReader.ParseString(DebugOil);
var vmCompiled = VmCompiler.Compile(debugMod);
Check(!vmCompiled.IsError, "debug test module compiles", vmCompiled.IsError ? vmCompiled.Error?.Message : null);
if (!vmCompiled.IsError)
{
    var vmMod = vmCompiled.Value;
    var mainFunc = vmMod.Functions.First(f => f.DebugName.EndsWith("Main"));
    var otherFunc = vmMod.Functions.First(f => f.DebugName.EndsWith("Other"));
    Check(mainFunc.SourceMap.Count == 2 && mainFunc.SourceMap[0].File == @"C:\src\a.ct",
        "source map carries source file path");
    Check(otherFunc.SourceMap.Count == 1 && otherFunc.SourceMap[0].File == @"C:\src\b.ct",
        "second function carries its own file path");

    var dbg = new InterpreterDebugState();
    var bpA = new Breakpoint { File = @"C:\src\a.ct", Line = 4 }; // snaps to line 5
    var bpB = new Breakpoint { File = @"C:\src\b.ct", Line = 5 };
    dbg.SetBreakpoints(@"C:\src\a.ct", new List<Breakpoint> { bpA });
    dbg.SetBreakpoints(@"C:\src\b.ct", new List<Breakpoint> { bpB });
    dbg.ResolveBreakpoints(vmMod);

    Check(bpA.Verified && bpA.ResolvedLine == 5 && bpA.Function == mainFunc,
        "breakpoint snaps forward and resolves to the matching file's function");
    Check(bpB.Verified && bpB.Function == otherFunc,
        "same line number in another file resolves to that file's function");
    var dbgOnlyB = new InterpreterDebugState();
    var bpOnlyB = new Breakpoint { File = @"C:\src\b.ct", Line = 5 };
    dbgOnlyB.SetBreakpoints(@"C:\src\b.ct", new List<Breakpoint> { bpOnlyB });
    dbgOnlyB.ResolveBreakpoints(vmMod);
    Check(!dbgOnlyB.IsBreakpointHit(mainFunc, 0, out _, out _),
        "b.ct breakpoint does not fire in a.ct function at the same offset");
    Check(dbg.IsBreakpointHit(otherFunc, 0, out var hitFile, out int hitLine) && hitLine == 5 && hitFile.EndsWith("b.ct"),
        "b.ct breakpoint fires at its own function offset");

    // Stepping: pauses on statement entry even on the same source line.
    dbg.ConfigureStepIn();
    Check(dbg.ShouldStepPause(1, isEntry: true, hasSourceMap: true), "step-in pauses at statement entry");
    Check(!dbg.ShouldStepPause(1, isEntry: false, hasSourceMap: true), "step-in skips mid-statement instructions");

    // Embedded try/catch/finally blocks carry their own block-path source maps
    // so breakpoints inside them resolve instead of snapping past the block.
    const string DebugTryOil = """
module DebugTry version 1.0.0

class Program {
    static method Main() -> int32 {
        try {
            // #line 20:9 file "C:\src\t.ct" "inside try"
            ldc.i4 1
            pop
        } catch {
            // #line 22:9 file "C:\src\t.ct" "inside catch"
            ldc.i4 2
            pop
        }
        // #line 24:5 file "C:\src\t.ct" "after"
        ldc.i4 0
        ret
    }
}
""";
    var tryMod = OilFileReader.ParseString(DebugTryOil);
    var tryCompiled = VmCompiler.Compile(tryMod);
    Check(!tryCompiled.IsError, "debug try/catch module compiles", tryCompiled.IsError ? tryCompiled.Error?.Message : null);
    if (!tryCompiled.IsError)
    {
        var tryVm = tryCompiled.Value;
        var tryMain = tryVm.Functions.First(f => f.DebugName.EndsWith("Main"));
        Check(tryMain.EmbeddedSourceMaps is { Count: >= 2 }
              && tryMain.EmbeddedSourceMaps.ContainsKey("/0/0")
              && tryMain.EmbeddedSourceMaps.ContainsKey("/0/1"),
            "embedded try/catch source maps keyed by block path");
        var tryDbg = new InterpreterDebugState();
        var bpTry = new Breakpoint { File = @"C:\src\t.ct", Line = 20 };
        var bpCatch = new Breakpoint { File = @"C:\src\t.ct", Line = 22 };
        tryDbg.SetBreakpoints(@"C:\src\t.ct", new List<Breakpoint> { bpTry, bpCatch });
        tryDbg.ResolveBreakpoints(tryVm);
        Check(bpTry.Verified && bpTry.BlockPath == "/0/0", "breakpoint inside try body resolves to its block");
        Check(bpCatch.Verified && bpCatch.BlockPath == "/0/1", "breakpoint inside catch resolves to its block");
    }
}

// ── Summary ────────────────────────────────────────────────────────────────

Console.WriteLine();
if (failures.Count == 0)
{
    Console.WriteLine($"ALL {passed} CHECKS PASSED");
    return 0;
}

Console.WriteLine($"{failures.Count} FAILED / {passed + failures.Count} total:");
foreach (var f in failures) Console.WriteLine($"  - {f}");
return 1;

// ── Helper CLR type with optional/default parameters ───────────────────────

class TestDefaults
{
    // Static method exercising optional parameters — mirrors the
    // Element(string? name = null, string? description = null) pattern.
    public static string Greet(string? name = null, int? age = null)
    {
        if (name is null && age is null) return "hi anon";
        if (name is null) return $"hi anon age {age}";
        if (age is null) return $"hi {name}";
        return $"hi {name} age {age}";
    }

    // Constructor with optional parameters — mirrors
    // Element(string? name = null, string? description = null, IWorldElement? parent = null).
    public string? Name { get; }
    public int? Age { get; }

    public TestDefaults(string? name = null, int? age = null)
    {
        Name = name;
        Age = age;
    }
}
