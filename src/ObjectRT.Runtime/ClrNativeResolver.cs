using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;

namespace ObjectRT.Runtime
{


/// <summary>
/// An <see cref="INativeResolver"/> that uses CLR reflection to resolve
/// ObjectRT methods to real .NET methods on registered types.
///
/// Register types with <see cref="RegisterType{T}"/> or <see cref="RegisterType(string, Type)"/>.
/// Once registered, any ObjectRT call to "TypeName.MethodName" will be
/// dispatched via reflection to the matching .NET method.
///
/// Supports NativeAOT: disable via <see cref="AllowReflection"/> = false,
/// or inspect <see cref="RuntimeFeature.IsDynamicCodeSupported"/> at runtime.
/// </summary>
public sealed class ClrNativeResolver : INativeResolver
{
    private readonly Dictionary<string, Type> _typeMap = new(StringComparer.Ordinal);

    // Cache: qualifiedName → resolved method delegate
    // We use a sentinel object for "not found" so we can distinguish
    // between "not cached" (null) and "cached as not found".
    private readonly ConcurrentDictionary<string, object> _cache = new(StringComparer.Ordinal);

    private static readonly object s_notFoundSentinel = new();

    /// <summary>
    /// Invokes a Contract lambda handle (<c>uint</c>) from host code. Supplied
    /// by the owning runtime so a lambda passed to a CLR delegate parameter can
    /// be adapted into a real <see cref="Delegate"/> that calls back into the
    /// VM. Null disables delegate adaptation.
    /// </summary>
    public Func<object?, object?[], object?>? LambdaInvoker { get; set; }

    /// <summary>
    /// When false, <see cref="TryResolve"/> returns null without attempting
    /// reflection. Set this when running under NativeAOT where reflection
    /// is trimmed, or when you explicitly want VM-only dispatch.
    /// Default: true (reflection allowed).
    /// </summary>
    public bool AllowReflection { get; set; } = true;

    /// <summary>
    /// Register a CLR type so its static methods become callable from ObjectRT.
    /// </summary>
    /// <param name="name">Name used in ObjectRT code (e.g. "Console" or "MyApp.Helpers").</param>
    /// <param name="type">The CLR type whose static methods to expose.</param>
    public void RegisterType(string name, Type type)
    {
        _typeMap[name] = type;
    }

    /// <summary>
    /// Register a CLR type so its static methods become callable from ObjectRT.
    /// The type name defaults to <c>typeof(T).Name</c>.
    /// </summary>
    public void RegisterType<T>(string? name = null)
    {
        RegisterType(name ?? typeof(T).Name, typeof(T));
    }

    /// <summary>
    /// Returns all registered type names and their CLR types.
    /// Used by <c>--list-imports</c> to enumerate available types.
    /// </summary>
    public IReadOnlyDictionary<string, Type> GetRegisteredTypes() => _typeMap;

    /// <summary>Register all public static methods from a CLR type directly.</summary>
    public void RegisterTypeWithMethods(string name, Type type)
    {
        RegisterType(name, type);
    }

    /// <inheritdoc />
    public Delegate? TryResolve(string qualifiedName, object?[] args)
    {
        if (!AllowReflection)
            return null;

        // The cache is keyed by name + argument types: a name like
        // "System.Math.Abs" has several overloads, and the VM may call it
        // with an int in one place and a double in another.
        string cacheKey = qualifiedName + "|" + string.Join(",", args.Select(a => a?.GetType().Name ?? "null"));

        // Check cache first (including negative cache)
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached as Delegate;

        // Parse "TypeName.MethodName". Constructors are emitted as "Type..ctor"
        // (a double dot before ".ctor"); splitting on the LAST dot would hand
        // the resolver a type name with a trailing dot ("System.Text.StringBuilder.")
        // and a methodName of "ctor". Detect that exact suffix so the type
        // parses cleanly and the method name stays ".ctor".
        string typeName;
        string methodName;
        if (qualifiedName.EndsWith("..ctor", StringComparison.Ordinal))
        {
            typeName = qualifiedName[..^".ctor".Length].TrimEnd('.');
            methodName = ".ctor";
        }
        else
        {
            var dot = qualifiedName.LastIndexOf('.');
            if (dot < 0)
            {
                _cache.TryAdd(cacheKey, s_notFoundSentinel);
                return null;
            }
            typeName = qualifiedName[..dot];
            methodName = qualifiedName[(dot + 1)..];
        }

        if (!_typeMap.TryGetValue(typeName, out var clrType))
        {
            _cache.TryAdd(cacheKey, s_notFoundSentinel);
            return null;
        }

        // ── Constructor dispatch ─────────────────────────────────
        // A ClrImport facade constructor ("Type..ctor") maps to the CLR type's
        // public constructor; the result is a new instance (an external handle).
        if (methodName == ".ctor")
        {
            var ctors = clrType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .Where(c => !c.IsStatic)
                .ToArray();
            var ctor = MatchConstructor(ctors, args);
            if (ctor == null)
            {
                _cache.TryAdd(cacheKey, s_notFoundSentinel);
                return null;
            }
            Delegate ctorDel = new Func<object?[], object?>(a =>
            {
                try { return ctor.Invoke(CoerceArgs(ctor.GetParameters(), a)); }
                catch (TargetInvocationException tie) { throw tie.InnerException ?? tie; }
            });
            _cache.TryAdd(cacheKey, ctorDel);
            return ctorDel;
        }

        // ── Instance dispatch ────────────────────────────────────
        // When the first argument is a CLR receiver object of the target type
        // (and no static method matches), treat the call as an *instance*
        // method: invoke it ON the receiver, with args[1..] as the parameters.
        // The receiver is an external object handle unmarshalled by the VM.
        if (args.Length >= 1 && args[0] != null
            && (clrType.IsInstanceOfType(args[0]) || IsAssignableFrom(clrType, args[0]!.GetType())))
        {
            var instMethods = clrType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => !m.IsStatic && m.Name == methodName)
                .ToArray();
            // Parameters for an instance call exclude the receiver (args[1..]).
            var instParams = args.Skip(1).ToArray();
            MethodInfo? instBest = MatchMethod(instMethods, instParams);
            if (instBest != null)
            {
                var target = instBest;
                // The delegate must read the CURRENT invocation args (a), not
                // capture the first-call values — the VM re-invokes the cached
                // delegate with fresh args on every call site. `target` is fixed
                // by the cache key (name + arg types), but receiver/params change.
                Delegate instDel = new Func<object?[], object?>(a =>
                {
                    try
                    {
                        var r = a.Length >= 1 ? a[0] : null;
                        var realParams = a.Skip(1).ToArray();
                        var co = CoerceArgs(target.GetParameters(), realParams);
                        var all = new object?[co.Length + 1];
                        all[0] = r;
                        for (int i = 0; i < co.Length; i++) all[i + 1] = co[i];
                        return target.Invoke(r, all[1..]);
                    }
                    catch (TargetInvocationException tie) { throw tie.InnerException ?? tie; }
                });
                _cache.TryAdd(cacheKey, instDel);
                return instDel;
            }
        }

        // ── Field access ─────────────────────────────────────────
        // "Type.Field" maps to a public instance field or property. The VM
        // calls it with the receiver as args[0] (read: args.Length == 1;
        // write: args.Length == 2 with the new value in args[1]).
        var prop = clrType.GetProperty(methodName, BindingFlags.Public | BindingFlags.Instance);
        var field = clrType.GetField(methodName, BindingFlags.Public | BindingFlags.Instance);
        if (prop != null || field != null)
        {
            var pTarget = prop;
            var fTarget = field;
            // Read when a single receiver arg is supplied ~ the receiver is
            // args[0]; write when a value is supplied alongside it (args[1]).
            Delegate fDel;
            if (pTarget != null)
            {
                fDel = new Func<object?[], object?>(a =>
                {
                    var r = a[0];
                    if (a.Length >= 2)
                    {
                        pTarget.SetValue(r, CoerceTo(pTarget.PropertyType, a[1]));
                        return null;
                    }
                    return pTarget.GetValue(r);
                });
            }
            else
            {
                fDel = new Func<object?[], object?>(a =>
                {
                    var r = a[0];
                    if (a.Length >= 2)
                    {
                        fTarget.SetValue(r, CoerceTo(fTarget.FieldType, a[1]));
                        return null;
                    }
                    return fTarget.GetValue(r);
                });
            }
            _cache.TryAdd(cacheKey, fDel);
            return fDel;
        }

        // ── Static field access ────────────────────────────────────
        // "Type.Property" with no receiver (args.Length == 0 read, or a
        // single value arg write) maps to a public static property/field.
        // This is how singleton hops like GameRoot.Instance and other
        // static-property reads on ClrImport facade types dispatch: the
        // compiler emits them as zero-arg native calls because ClrImport
        // types carry no field records for ldsfld to resolve against.
        PropertyInfo? staticProp = null;
        FieldInfo? staticField = null;
        try
        {
            var p = clrType.GetProperty(methodName, BindingFlags.Public | BindingFlags.Static);
            if (p != null && p.GetIndexParameters().Length == 0) staticProp = p;
        }
        catch (AmbiguousMatchException) { }
        try { staticField = clrType.GetField(methodName, BindingFlags.Public | BindingFlags.Static); }
        catch (AmbiguousMatchException) { }

        if (staticProp != null || staticField != null)
        {
            var spTarget = staticProp;
            var sfTarget = staticField;
            Delegate sfDel = new Func<object?[], object?>(a =>
            {
                if (spTarget != null)
                {
                    if (a.Length >= 1 && spTarget.CanWrite)
                    {
                        spTarget.SetValue(null, CoerceTo(spTarget.PropertyType, a[0]));
                        return null;
                    }
                    return spTarget.GetValue(null);
                }
                if (a.Length >= 1)
                {
                    sfTarget!.SetValue(null, CoerceTo(sfTarget.FieldType, a[0]));
                    return null;
                }
                return sfTarget!.GetValue(null);
            });
            _cache.TryAdd(cacheKey, sfDel);
            return sfDel;
        }

        // Find matching public static method by name, then rank overloads by
        // how well their parameter types match the actual argument values
        // (exact type wins, then VM-coercible, then assignable). Falls back
        // to arity-only matching for callers that pass object handles the VM
        // can't type precisely.
        var methods = clrType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == methodName)
            .ToArray();

        MethodInfo? best = MatchMethod(methods, args);

        // Fallback: arity-only match (previous behavior) — keeps object
        // handles and untyped args working when no exact signature lines up.
        // Also matches methods whose extra parameters all have defaults.
        best ??= methods.FirstOrDefault(m =>
        {
            var ps = m.GetParameters();
            if (ps.Length == args.Length) return true;
            if (ps.Length > args.Length) return HasOptionalTail(ps, args.Length);
            return false;
        });
        best ??= methods.Length > 0 ? methods[0] : null;

        if (best == null)
        {
            _cache.TryAdd(cacheKey, s_notFoundSentinel);
            return null;
        }

        // Build a delegate
        var result = CreateInvokeDelegate(best, qualifiedName);
        if (result != null)
            _cache.TryAdd(cacheKey, result);
        return result;
    }

    /// <summary>
    /// Returns true if every parameter from <paramref name="startIndex"/> onward
    /// has a default value (IsOptional) or the last parameter is a params array.
    /// This lets callers omit trailing arguments when the CLR signature provides defaults.
    /// </summary>
    private static bool HasOptionalTail(ParameterInfo[] parameters, int startIndex)
    {
        for (int i = startIndex; i < parameters.Length; i++)
        {
            if (parameters[i].IsOptional) continue;
            if (parameters[i].IsDefined(typeof(System.ParamArrayAttribute))) return true;
            return false;
        }
        return true;
    }

    /// <summary>Ranks and selects the best matching method for the supplied arguments.</summary>
    private static MethodInfo? MatchMethod(IEnumerable<MethodInfo> methods, object?[] args)
    {
        MethodInfo? best = null;
        int bestScore = -1;
        foreach (var m in methods)
        {
            var ps = m.GetParameters();

            // Accept fewer args when trailing parameters have defaults
            // (or when a params array absorbs the shortfall).
            if (ps.Length > args.Length)
            {
                if (!HasOptionalTail(ps, args.Length)) continue;
            }
            // Reject too many args unless the last parameter is a params array.
            else if (ps.Length < args.Length)
            {
                if (ps.Length == 0 || !ps[^1].IsDefined(typeof(System.ParamArrayAttribute))) continue;
            }

            int score = 0;
            bool compatible = true;
            // Only rank the arguments that were actually supplied; the
            // remainder will be filled from defaults at invocation time.
            for (int i = 0; i < args.Length && compatible; i++)
            {
                var target = ps[i].ParameterType;
                var v = args[i];
                if (v == null)
                {
                    if (!target.IsValueType || Nullable.GetUnderlyingType(target) != null)
                        score += 1;
                    else
                        compatible = false;
                    continue;
                }

                var vt = v.GetType();
                if (target == vt) score += 3;
                else if (target == typeof(bool) && v is int) score += 2;            // VM bools arrive as I4
                else if (target == typeof(int) && v is bool) score += 2;
                else if (typeof(Delegate).IsAssignableFrom(target) && v is uint) score += 2; // Contract lambda handle → CLR delegate
                else if (target == typeof(double) && (v is int or float or long)) score += 2; // numeric widening
                else if (target == typeof(float) && v is int) score += 2;
                else if (target == typeof(float) && v is double) score += 2;       // Contract numeric literals arrive as f64
                else if (target == typeof(long) && v is int) score += 2;
                else if (v is int && Array.IndexOf(NarrowIntegralTypes, target) >= 0) score += 2; // narrow integral (byte/short/uint/...)
                else if (target.IsEnum && (v is int or long)) score += 2; // Contract enum values arrive as integers
                else if (target.IsAssignableFrom(vt)) score += 1;
                else compatible = false;
            }

            if (compatible && score > bestScore)
            {
                bestScore = score;
                best = m;
            }
        }
        return best;
    }

    private static ConstructorInfo? MatchConstructor(IEnumerable<ConstructorInfo> ctors, object?[] args)
    {
        ConstructorInfo? best = null;
        int bestScore = -1;
        foreach (var c in ctors)
        {
            var ps = c.GetParameters();
            // Accept fewer args when trailing parameters have defaults
            // (or when a params array absorbs the shortfall).
            if (ps.Length > args.Length)
            {
                if (!HasOptionalTail(ps, args.Length)) continue;
            }
            else if (ps.Length < args.Length)
            {
                if (ps.Length == 0 || !ps[^1].IsDefined(typeof(System.ParamArrayAttribute))) continue;
            }
            int score = 0;
            bool compatible = true;
            // Only rank the arguments that were actually supplied.
            for (int i = 0; i < args.Length && compatible; i++)
            {
                var target = ps[i].ParameterType;
                var v = args[i];
                if (v == null)
                {
                    if (!target.IsValueType || Nullable.GetUnderlyingType(target) != null) score += 1;
                    else compatible = false;
                    continue;
                }
                var vt = v.GetType();
                if (target == vt) score += 3;
                else if (target == typeof(double) && (v is int or float or long)) score += 2;
                else if (target == typeof(float) && v is int) score += 2;
                else if (target == typeof(float) && v is double) score += 2;       // Contract numeric literals arrive as f64
                else if (target == typeof(long) && v is int) score += 2;
                else if (v is int && Array.IndexOf(NarrowIntegralTypes, target) >= 0) score += 2; // narrow integral (byte/short/uint/...)
                else if (target.IsEnum && (v is int or long)) score += 2; // Contract enum values arrive as integers
                else if (target.IsAssignableFrom(vt)) score += 1;
                else compatible = false;
            }
            if (compatible && score > bestScore) { bestScore = score; best = c; }
        }
        return best;
    }

    private static bool IsAssignableFrom(Type target, Type actual)
    {
        try { return target.IsAssignableFrom(actual); }
        catch { return false; }
    }

    /// <summary>
    /// Coerces VM-marshaled argument values to a method's declared parameter types.
    /// If fewer args are supplied than parameters, pads the returned array with
    /// CLR default values so that MethodInfo.Invoke accepts optional parameters.
    /// </summary>
    private object?[] CoerceArgs(ParameterInfo[] parameters, object?[] args)
    {
        if (args.Length < parameters.Length)
        {
            var padded = new object?[parameters.Length];
            for (int i = 0; i < args.Length; i++)
                padded[i] = CoerceTo(parameters[i].ParameterType, args[i]);
            for (int i = args.Length; i < parameters.Length; i++)
            {
                if (parameters[i].IsOptional)
                    padded[i] = parameters[i].DefaultValue;
                else if (parameters[i].IsDefined(typeof(System.ParamArrayAttribute)))
                    padded[i] = Array.CreateInstance(parameters[i].ParameterType, 0);
                else
                    padded[i] = null;
            }
            return padded;
        }

        for (int i = 0; i < parameters.Length && i < args.Length; i++)
            args[i] = CoerceTo(parameters[i].ParameterType, args[i]);
        return args;
    }

    /// <summary>Coerces a single value to a target CLR type (numeric widening, bool, string, arrays).</summary>
    private object? CoerceTo(Type target, object? v)
    {
        if (v == null) return null;
        if (target.IsInstanceOfType(v)) return v;
        if (typeof(Delegate).IsAssignableFrom(target) && LambdaInvoker != null && v is uint lambdaHandle)
        {
            var adapted = BuildLambdaDelegate(target, lambdaHandle, LambdaInvoker);
            if (adapted != null) return adapted;
        }
        if (target.IsEnum) return Enum.ToObject(target, Convert.ToInt64(v));
        if (target == typeof(bool) && v is int i0) return i0 != 0;
        if (target == typeof(int) && v is bool b0) return b0 ? 1 : 0;
        if (target == typeof(double) && v is int i1) return (double)i1;
        if (target == typeof(double) && v is long l1) return (double)l1;
        if (target == typeof(double) && v is float f1) return (double)f1;
        if (target == typeof(float) && v is int i2) return (float)i2;
        if (target == typeof(float) && v is long l2) return (float)l2;
        if (target == typeof(float) && v is double d2) return (float)d2;
        if (target == typeof(long) && v is int i3) return (long)i3;
        if (target == typeof(string)) return v.ToString();
        if (target.IsArray && v is System.Array srcArr) return CoerceArray(srcArr, target.GetElementType()!);
        if (Array.IndexOf(NarrowIntegralTypes, target) >= 0) return CoerceNarrowIntegral(target, v);
        return v;
    }

    /// <summary>
    /// Wraps a Contract lambda handle in a CLR delegate of <paramref name="delegateType"/>
    /// so host APIs that take <c>Action&lt;T&gt;</c>/<c>Func&lt;...&gt;</c> can be called from
    /// Contract with a plain <c>fun</c> value.
    /// </summary>
    private static Delegate? BuildLambdaDelegate(Type delegateType, uint handle, Func<object?, object?[], object?> invoker)
    {
        try
        {
            var invoke = delegateType.GetMethod("Invoke");
            if (invoke == null) return null;

            var parameters = invoke.GetParameters();
            var argsParam = System.Linq.Expressions.Expression.Parameter(typeof(object[]), "args");
            var argElements = new System.Linq.Expressions.Expression[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                argElements[i] = System.Linq.Expressions.Expression.Convert(
                    System.Linq.Expressions.Expression.ArrayIndex(argsParam, System.Linq.Expressions.Expression.Constant(i)),
                    typeof(object));
            }

            var invokeMethod = typeof(Func<object?, object?[], object?>).GetMethod("Invoke")!;
            var call = System.Linq.Expressions.Expression.Call(
                System.Linq.Expressions.Expression.Constant(invoker),
                invokeMethod,
                System.Linq.Expressions.Expression.Constant(handle, typeof(object)),
                System.Linq.Expressions.Expression.NewArrayInit(typeof(object), argElements));

            System.Linq.Expressions.Expression body;
            if (invoke.ReturnType == typeof(void))
            {
                body = System.Linq.Expressions.Expression.Block(call, System.Linq.Expressions.Expression.Empty());
            }
            else
            {
                body = System.Linq.Expressions.Expression.Convert(call, invoke.ReturnType);
            }

            // Bind the outer args array to the delegate's own parameters.
            var lambdaParams = new System.Linq.Expressions.ParameterExpression[parameters.Length];
            var bodyWithArgs = body;
            if (parameters.Length == 0)
            {
                bodyWithArgs = System.Linq.Expressions.Expression.Block(
                    new[] { argsParam },
                    System.Linq.Expressions.Expression.Assign(
                        argsParam, System.Linq.Expressions.Expression.NewArrayInit(typeof(object))),
                    body);
            }
            else
            {
                for (int i = 0; i < parameters.Length; i++)
                    lambdaParams[i] = System.Linq.Expressions.Expression.Parameter(parameters[i].ParameterType, parameters[i].Name ?? "arg" + i);
                bodyWithArgs = System.Linq.Expressions.Expression.Block(
                    new[] { argsParam },
                    System.Linq.Expressions.Expression.Assign(
                        argsParam,
                        System.Linq.Expressions.Expression.NewArrayInit(
                            typeof(object),
                            lambdaParams.Select(p => (System.Linq.Expressions.Expression)System.Linq.Expressions.Expression.Convert(p, typeof(object))))),
                    body);
            }

            return System.Linq.Expressions.Expression.Lambda(delegateType, bodyWithArgs, lambdaParams).Compile();
        }
        catch
        {
            return null;
        }
    }

    private Delegate? CreateInvokeDelegate(MethodInfo method, string qualifiedName)
    {
        var parameters = method.GetParameters();
        // Wrap MethodInfo.Invoke in a lambda so any caller can invoke it
        // with object?[] args. This works in NativeAOT as long as the
        // method wasn't trimmed, and avoids DynamicInvoke signature issues.
        return new Func<object?[], object?>(args =>
        {
            try
            {
                // Coerce VM-marshaled values to the declared parameter types.
                // The VM tags bools as I4 (1/0), so reflection Invoke would
                // reject Debug.Assert(bool, ...) with an int argument.
                // Also pad with default values for optional parameters
                // that were omitted by the caller.
                args = CoerceArgs(parameters, args);
                return method.Invoke(null, args);
            }
            catch (TargetInvocationException tie)
            {
                throw tie.InnerException ?? tie;
            }
        });
    }

    /// <summary>
    /// Clear the resolver's type registry and method cache.
    /// Useful when hot-reloading modules.
    /// </summary>
    public void Reset()
    {
        _typeMap.Clear();
        _cache.Clear();
    }

    /// <summary>
    /// Converts a VM array (stored as <c>object[]</c>) to a typed array of the
    /// declared element type, coercing each element (e.g. <c>object[]</c> of
    /// ints → <c>int[]</c>, or of strings → <c>string[]</c>). Returns the
    /// original array when the element types already match.
    /// </summary>
    private static System.Array CoerceArray(System.Array src, System.Type elementType)
    {
        if (src.GetType().GetElementType() == elementType) return src;
        var dst = System.Array.CreateInstance(elementType, src.Length);
        for (int i = 0; i < src.Length; i++)
        {
            var v = src.GetValue(i);
            dst.SetValue(CoerceScalar(v, elementType), i);
        }
        return dst;
    }

    /// <summary>Coerces a single value to a target scalar type (numeric widening, bool, string).</summary>
    private static object? CoerceScalar(object? v, System.Type target)
    {
        if (v == null) return null;
        if (target.IsInstanceOfType(v)) return v;
        if (target.IsEnum) return Enum.ToObject(target, Convert.ToInt64(v));
        if (target == typeof(bool) && v is int i) return i != 0;
        if (target == typeof(int) && v is bool b) return b ? 1 : 0;
        if (target == typeof(double) && v is int i2) return (double)i2;
        if (target == typeof(double) && v is long l2) return (double)l2;
        if (target == typeof(double) && v is float f2) return (double)f2;
        if (target == typeof(float) && v is int i3) return (float)i3;
        if (target == typeof(float) && v is long l3) return (float)l3;
        if (target == typeof(float) && v is double d3) return (float)d3;
        if (target == typeof(long) && v is int i4) return (long)i4;
        // Narrow integral targets: the VM marshals every byte/sbyte/short/ushort
        // element/argument as a boxed int (I4), so convert it down to the declared
        // element type here. Without this, Array.SetValue / reflection Invoke
        // reject the boxed source with "Cannot widen from source type...".
        if (target == typeof(byte) && v is int ib) return (byte)ib;
        if (target == typeof(sbyte) && v is int isb) return (sbyte)isb;
        if (target == typeof(short) && v is int ish) return (short)ish;
        if (target == typeof(ushort) && v is int iush) return (ushort)iush;
        if (target == typeof(uint) && v is int iui) return (uint)iui;
        if (target == typeof(byte) && v is long lb) return (byte)lb;
        if (target == typeof(sbyte) && v is long lsb) return (sbyte)lsb;
        if (target == typeof(short) && v is long lsh) return (short)lsh;
        if (target == typeof(ushort) && v is long lush) return (ushort)lush;
        if (target == typeof(string)) return v.ToString();
        return v;
    }

    #region Narrow integral coercion
private static System.Type[] NarrowIntegralTypes { get; } =
    new[] { typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(uint) };

/// <summary>Converts a boxed integral value to a narrow integral target type.</summary>
private static object? CoerceNarrowIntegral(System.Type target, object v)
{
    if (target == typeof(byte))
        return v is int ib ? (byte)ib : v is long lb ? (byte)lb : (byte)Convert.ToInt64(v);
    if (target == typeof(sbyte))
        return v is int isb ? (sbyte)isb : v is long lsb ? (sbyte)lsb : (sbyte)Convert.ToInt64(v);
    if (target == typeof(short))
        return v is int ish ? (short)ish : v is long lsh ? (short)lsh : (short)Convert.ToInt64(v);
    if (target == typeof(ushort))
        return v is int iush ? (ushort)iush : v is long lush ? (ushort)lush : (ushort)Convert.ToInt64(v);
    if (target == typeof(uint))
        return v is int iui ? (uint)iui : (uint)Convert.ToInt64(v);
    return v;
}
#endregion
}
}
