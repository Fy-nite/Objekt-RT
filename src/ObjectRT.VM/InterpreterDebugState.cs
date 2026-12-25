using System;
using System.Collections.Generic;
using System.Threading;
using ObjektRT.Core.Model;

namespace ObjectRT.VM;

/// <summary>Debug stepping mode.</summary>
public enum StepMode
{
    None,
    StepIn,
    StepOver,
    StepOut
}

/// <summary>
/// A breakpoint: file path + source line number.
/// The DAP server resolves these to bytecode offsets via source maps.
/// </summary>
public class Breakpoint
{
    /// <summary>Adapter-assigned id (DAP breakpoint id), 0 when anonymous.</summary>
    public int Id { get; set; }
    /// <summary>Source file path as requested by the client.</summary>
    public string File { get; set; } = "";
    /// <summary>Requested source line (1-based).</summary>
    public int Line { get; set; }
    public int Column { get; set; }
    public bool Verified { get; set; }
    /// <summary>Actual executable line the breakpoint resolved to (may differ from <see cref="Line"/> after snapping).</summary>
    public int ResolvedLine { get; set; }
    public uint? BytecodeOffset { get; set; }
    public string? FunctionName { get; set; }
    /// <summary>Resolved function (reference identity; debug names are not unique).</summary>
    public CompiledFunction? Function { get; set; }
    /// <summary>Resolved embedded block path ("" for the function's main code).</summary>
    public string BlockPath { get; set; } = "";
    /// <summary>Human-readable explanation (e.g. why the breakpoint is unverified or where it moved).</summary>
    public string? Message { get; set; }
}

/// <summary>
/// Snapshot of the current execution state, sent to the DAP client on pause/breakpoint hit.
/// </summary>
public class DebugPauseEventArgs : EventArgs
{
    public string Reason { get; set; } = "";         // "breakpoint", "step", "pause", "entry", "exception", "restart"
    public string File { get; set; } = "";
    public int Line { get; set; }
    public int Column { get; set; }
    public uint Pc { get; set; }
    public List<DebugFrame> Frames { get; set; } = new();
    /// <summary>Set for reason "exception": message and value type.</summary>
    public string? ExceptionMessage { get; set; }
    public string? ExceptionType { get; set; }
    /// <summary>DAP exception break mode: "always" or "unhandled".</summary>
    public string? ExceptionBreakMode { get; set; }
}

/// <summary>
/// A single frame in the debug call stack.
/// </summary>
public class DebugFrame
{
    public string Name { get; set; } = "";
    public string File { get; set; } = "";
    public int Line { get; set; }
    public int Column { get; set; }
    public uint FrameIndex { get; set; }
    public CompiledFunction Func { get; set; } = null!;
    public Value[] Locals { get; set; } = Array.Empty<Value>();
    public int ArgCount { get; set; }
}

/// <summary>
/// Mutable debug state shared between the interpreter and the DAP server.
/// The interpreter checks this on every instruction; the DAP server mutates it
/// from its message loop thread (all mutations are via lock).
/// </summary>
public class InterpreterDebugState
{
    private readonly object _lock = new();

    // ── Breakpoints ────────────────────────────────────────────────

    /// <summary>Breakpoints by normalized file path.</summary>
    private readonly Dictionary<string, List<Breakpoint>> _breakpoints = new();

    /// <summary>Resolved breakpoint hits: (function, block path) → bytecode offset → breakpoint.</summary>
    private readonly Dictionary<(CompiledFunction Func, string BlockPath), Dictionary<uint, Breakpoint>> _resolvedHits = new();

    private volatile bool _hasResolvedHits;

    /// <summary>Set breakpoints for a file. Replaces any existing breakpoints for that file.</summary>
    public void SetBreakpoints(string file, List<Breakpoint> bps)
    {
        lock (_lock)
            _breakpoints[NormalizePath(file)] = bps;
    }

    /// <summary>Clear all breakpoints.</summary>
    public void ClearBreakpoints()
    {
        lock (_lock)
        {
            _breakpoints.Clear();
            _resolvedHits.Clear();
            _hasResolvedHits = false;
        }
    }

    /// <summary>
    /// Checks whether the current PC hits a breakpoint.
    /// Must be called from the interpreter thread.
    /// </summary>
    public bool IsBreakpointHit(CompiledFunction func, string blockPath, uint pc, out string file, out int line)
    {
        file = "";
        line = 0;
        if (!_hasResolvedHits) return false;
        lock (_lock)
        {
            if (!_resolvedHits.TryGetValue((func, blockPath ?? ""), out var byOffset)) return false;
            if (!byOffset.TryGetValue(pc, out var bp)) return false;
            file = bp.File;
            line = bp.ResolvedLine > 0 ? bp.ResolvedLine : bp.Line;
            return true;
        }
    }

    /// <summary>Convenience overload for main-function code (no embedded block).</summary>
    public bool IsBreakpointHit(CompiledFunction func, uint pc, out string file, out int line)
        => IsBreakpointHit(func, "", pc, out file, out line);

    /// <summary>
    /// Resolves breakpoints against source maps. Called by the DAP server after
    /// setBreakpoints and after the module has loaded.
    /// </summary>
    public void ResolveBreakpoints(CompiledModule mod)
    {
        lock (_lock)
        {
            _resolvedHits.Clear();

            bool moduleHasFileInfo = false;
            foreach (var f in mod.Functions)
            {
                if (f.SourceMap == null) continue;
                foreach (var e in f.SourceMap)
                {
                    if (!string.IsNullOrEmpty(e.File)) { moduleHasFileInfo = true; break; }
                }
                if (moduleHasFileInfo) break;
            }

            foreach (var kvp in _breakpoints)
            {
                string requestedFile = kvp.Key;
                foreach (var bp in kvp.Value)
                {
                    ResetBreakpoint(bp);

                    string bpFile = NormalizePath(bp.File);
                    if (string.IsNullOrEmpty(bpFile)) bpFile = requestedFile;
                    if (bp.Line <= 0) continue;

                    CompiledFunction? bestFunc = null;
                    string bestBlockPath = "";
                    SourceMapEntry? bestEntry = null;
                    int bestDelta = int.MaxValue;
                    int bestFuncIndex = int.MaxValue;

                    for (int fi = 0; fi < mod.Functions.Count; fi++)
                    {
                        var func = mod.Functions[fi];
                        void ConsiderMap(string blockPath, List<SourceMapEntry>? map)
                        {
                            if (map == null) return;
                            foreach (var entry in map)
                            {
                                if (entry.Line < bp.Line || entry.Line <= 0) continue;
                                if (!string.IsNullOrEmpty(entry.File))
                                {
                                    if (!PathEquals(entry.File, bpFile)) continue;
                                }
                                else if (moduleHasFileInfo)
                                {
                                    // Module carries file paths elsewhere; an entry
                                    // without one belongs to an unknown file.
                                    continue;
                                }

                                int delta = entry.Line - bp.Line;
                                if (delta < bestDelta
                                    || (delta == bestDelta && fi < bestFuncIndex))
                                {
                                    bestDelta = delta;
                                    bestFunc = func;
                                    bestBlockPath = blockPath;
                                    bestEntry = entry;
                                    bestFuncIndex = fi;
                                }
                            }
                        }

                        ConsiderMap("", func.SourceMap);
                        if (func.EmbeddedSourceMaps != null)
                        {
                            foreach (var (blockPath, map) in func.EmbeddedSourceMaps)
                                ConsiderMap(blockPath, map);
                        }
                    }

                    if (bestFunc != null && bestEntry != null)
                    {
                        var entry = bestEntry;
                        bp.Verified = true;
                        bp.Function = bestFunc;
                        bp.BlockPath = bestBlockPath;
                        bp.FunctionName = bestFunc.DebugName;
                        bp.BytecodeOffset = entry.Offset;
                        bp.ResolvedLine = entry.Line;
                        bp.Message = entry.Line != bp.Line
                            ? $"Breakpoint moved to line {entry.Line}"
                            : null;

                        var key = (bestFunc, bestBlockPath);
                        if (!_resolvedHits.TryGetValue(key, out var byOffset))
                        {
                            byOffset = new Dictionary<uint, Breakpoint>();
                            _resolvedHits[key] = byOffset;
                        }
                        byOffset.TryAdd(entry.Offset, bp);
                    }
                    else
                    {
                        bp.Verified = false;
                        bp.ResolvedLine = bp.Line;
                        bp.Message = "No executable statement at or after this line";
                    }
                }
            }

            _hasResolvedHits = _resolvedHits.Count > 0;
        }
    }

    private static void ResetBreakpoint(Breakpoint bp)
    {
        bp.Verified = false;
        bp.ResolvedLine = bp.Line;
        bp.BytecodeOffset = null;
        bp.FunctionName = null;
        bp.Function = null;
        bp.BlockPath = "";
        bp.Message = null;
    }

    internal static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        string p = path.Replace('\\', '/');
        return OperatingSystem.IsWindows() ? p.ToLowerInvariant() : p;
    }

    private static bool PathEquals(string a, string b)
        => NormalizePath(a) == NormalizePath(b);

    // ── Stepping ───────────────────────────────────────────────────

    private StepMode _stepMode = StepMode.None;
    private int _stepTargetDepth;

    public StepMode StepMode
    {
        get { lock (_lock) return _stepMode; }
        set { lock (_lock) _stepMode = value; }
    }

    public int StepTargetDepth
    {
        get { lock (_lock) return _stepTargetDepth; }
        set { lock (_lock) _stepTargetDepth = value; }
    }

    /// <summary>
    /// Returns true when stepping should pause at this point.
    /// Called from the interpreter before each instruction; with a source map
    /// it pauses on statement-entry offsets (so single-line loops advance one
    /// statement at a time) and uses the depth target for step over/out.
    /// </summary>
    public bool ShouldStepPause(int currentDepth, bool isEntry, bool hasSourceMap)
    {
        lock (_lock)
        {
            return _stepMode switch
            {
                StepMode.StepIn => hasSourceMap ? isEntry : true,
                StepMode.StepOver => currentDepth <= _stepTargetDepth && (hasSourceMap ? isEntry : true),
                StepMode.StepOut => currentDepth < _stepTargetDepth && (hasSourceMap ? isEntry : true),
                _ => false
            };
        }
    }

    /// <summary>Configure step-over: pause when we return to the same or shallower depth.</summary>
    public void ConfigureStepOver(int currentDepth)
    {
        lock (_lock)
        {
            _stepMode = StepMode.StepOver;
            _stepTargetDepth = currentDepth;
        }
    }

    /// <summary>Configure step-out: pause when execution returns above the
    /// depth we are currently paused at.</summary>
    public void ConfigureStepOut(int currentDepth)
    {
        lock (_lock)
        {
            _stepMode = StepMode.StepOut;
            _stepTargetDepth = currentDepth;
        }
    }

    /// <summary>Configure step-in: pause at the next statement entry.</summary>
    public void ConfigureStepIn()
    {
        lock (_lock)
        {
            _stepMode = StepMode.StepIn;
        }
    }

    /// <summary>Clear stepping (resume normal execution).</summary>
    public void ClearStep()
    {
        lock (_lock)
        {
            _stepMode = StepMode.None;
        }
    }

    // ── Pause/Resume ───────────────────────────────────────────────

    private readonly ManualResetEventSlim _resumeEvent = new(true); // starts signaled (not paused)
    private volatile bool _pauseRequested;
    private volatile bool _abortRequested;
    private volatile bool _breakOnUncaughtExceptions;
    private volatile bool _breakOnAllExceptions;
    private volatile bool _entryStopRequested;
    private string _entryStopReason = "entry";
    private CompiledFunction? _lastExceptionFunc;
    private uint _lastExceptionPc;
    private bool _lastExceptionPaused;

    /// <summary>Pause on uncaught throw / runtime faults (DAP "uncaught" filter).</summary>
    public bool BreakOnUncaughtExceptions
    {
        get => _breakOnUncaughtExceptions;
        set => _breakOnUncaughtExceptions = value;
    }

    /// <summary>Pause on every throw, caught or not (DAP "all" filter).</summary>
    public bool BreakOnAllExceptions
    {
        get => _breakOnAllExceptions;
        set => _breakOnAllExceptions = value;
    }

    /// <summary>Pause before the first instruction executes (DAP stopOnEntry / restart).</summary>
    public void RequestEntryStop(string reason = "entry")
    {
        _entryStopReason = string.IsNullOrEmpty(reason) ? "entry" : reason;
        _entryStopRequested = true;
    }

    /// <summary>True when an exception pause just happened at this function+pc
    /// (so the same throw does not pause twice when its error unwinds).</summary>
    public bool WasJustPausedAtException(CompiledFunction? func, uint pc)
        => _lastExceptionPaused && ReferenceEquals(_lastExceptionFunc, func) && _lastExceptionPc == pc;

    /// <summary>Source line of the most recent pause.</summary>
    public int LastPausedLine { get; private set; }
    /// <summary>Source file of the most recent pause.</summary>
    public string LastPausedFile { get; private set; } = "";
    /// <summary>Bytecode PC of the most recent pause.</summary>
    public uint LastPausedPc { get; private set; }

    /// <summary>True when the interpreter is currently paused.</summary>
    public bool IsPaused => !_resumeEvent.IsSet;

    /// <summary>True when the adapter requested termination of the guest.</summary>
    public bool AbortRequested => _abortRequested;

    /// <summary>
    /// Called by the DAP server to request the interpreter to pause at the
    /// next safe point (before the next instruction).
    /// </summary>
    public void RequestPause()
    {
        if (!IsPaused) _pauseRequested = true;
    }

    /// <summary>Called by the DAP server to terminate the guest; wakes a paused interpreter.</summary>
    public void RequestAbort()
    {
        _abortRequested = true;
        _pauseRequested = false;
        ClearStep();
        _resumeEvent.Set();
    }

    /// <summary>
    /// Called by the interpreter to check if it should pause before executing.
    /// If a pause is requested, blocks until the DAP server signals resume.
    /// </summary>
    /// <param name="func">The function containing the current instruction.</param>
    /// <param name="pc">Bytecode offset of the instruction about to execute.</param>
    /// <param name="frameDepth">Current call-stack depth.</param>
    /// <param name="mod">The module being executed.</param>
    /// <param name="blockPath">Current embedded block path ("" for the function's main code).</param>
    /// <returns>True if execution stopped at a pause point, false to continue.</returns>
    public bool CheckPause(CompiledFunction func, uint pc, int frameDepth, CompiledModule mod, string blockPath = "")
    {
        if (_abortRequested) return false;

        StepMode step;
        lock (_lock) step = _stepMode;
        bool anyHits = _hasResolvedHits;

        // Fast path: no breakpoints, no stepping, no pause request — do not
        // touch source maps or take locks on the instruction hot path.
        if (!_pauseRequested && !_entryStopRequested && step == StepMode.None && !anyHits)
            return false;

        var map = GetSourceMap(func, blockPath);
        bool hasSourceMap = map != null && map.Count > 0;
        string file = "";
        int line = 0;
        int column = 0;
        bool isEntry = false;
        if (hasSourceMap)
        {
            var entry = ResolveLocation(map, pc, out isEntry);
            if (entry != null)
            {
                line = entry.Line;
                column = entry.Column;
                file = entry.File ?? "";
            }
        }

        // Entry stop (launch stopOnEntry or restart) wins over other stops at
        // the first instruction.
        if (_entryStopRequested)
        {
            _entryStopRequested = false;
            ClearStep();
            return PauseAt(_entryStopReason, file, line, column, pc, func);
        }

        // Manual pause request (Pause button / Ctrl+C).
        if (_pauseRequested)
        {
            _pauseRequested = false;
            ClearStep();
            return PauseAt("pause", file, line, column, pc, func);
        }

        if (hasSourceMap && IsBreakpointHit(func, blockPath ?? "", pc, out var bpFile, out int bpLine))
        {
            return PauseAt("breakpoint", bpFile, bpLine, column, pc, func);
        }

        if (step != StepMode.None && ShouldStepPause(frameDepth, isEntry, hasSourceMap))
        {
            ClearStep();
            return PauseAt("step", file, line, column, pc, func);
        }

        return false;
    }

    private static List<SourceMapEntry>? GetSourceMap(CompiledFunction func, string? blockPath)
    {
        if (string.IsNullOrEmpty(blockPath))
            return func.SourceMap;
        if (func.EmbeddedSourceMaps != null && func.EmbeddedSourceMaps.TryGetValue(blockPath, out var map))
            return map;
        return null;
    }

    private bool PauseAt(string reason, string file, int line, int column, uint pc, CompiledFunction func)
    {
        _resumeEvent.Reset();
        LastPausedLine = line;
        LastPausedFile = file ?? "";
        LastPausedPc = pc;
        OnPause?.Invoke(this, new DebugPauseEventArgs
        {
            Reason = reason,
            File = file ?? "",
            Line = line,
            Column = column,
            Pc = pc,
        });
        _resumeEvent.Wait();
        return true;
    }

    /// <summary>
    /// Called from the interpreter when an exception qualifies for a configured
    /// exception breakpoint. Blocks until the client resumes (or aborts).
    /// </summary>
    public void PauseForException(
        string message, string? exceptionType, string breakMode,
        CompiledFunction? func, uint pc, string file, int line, int column)
    {
        if (_abortRequested) return;
        _lastExceptionFunc = func;
        _lastExceptionPc = pc;
        _lastExceptionPaused = true;
        ClearStep();
        _resumeEvent.Reset();
        LastPausedLine = line;
        LastPausedFile = file ?? "";
        LastPausedPc = pc;
        OnPause?.Invoke(this, new DebugPauseEventArgs
        {
            Reason = "exception",
            File = file ?? "",
            Line = line,
            Column = column,
            Pc = pc,
            ExceptionMessage = message,
            ExceptionType = exceptionType ?? "Exception",
            ExceptionBreakMode = breakMode,
        });
        _resumeEvent.Wait();
    }

    /// <summary>Called by the DAP server to resume execution after a pause.</summary>
    public void Resume()
    {
        _pauseRequested = false;
        _resumeEvent.Set();
    }

    // ── Events ─────────────────────────────────────────────────────

    /// <summary>Raised when the interpreter hits a pause point (breakpoint, step, or pause request).</summary>
    public event EventHandler<DebugPauseEventArgs>? OnPause;

    // ── Helpers ────────────────────────────────────────────────────

    /// <summary>Largest source-map entry with Offset &lt;= pc; marks statement entry when Offset == pc.</summary>
    public static SourceMapEntry? ResolveLocation(CompiledFunction func, uint pc, out bool isEntry)
        => ResolveLocation(func.SourceMap, pc, out isEntry);

    /// <summary>Largest entry in an explicit source map with offset &lt;= pc.</summary>
    public static SourceMapEntry? ResolveLocation(List<SourceMapEntry>? map, uint pc, out bool isEntry)
    {
        isEntry = false;
        if (map == null || map.Count == 0) return null;
        // Maps are appended in increasing offset order: binary search for the
        // last entry whose offset is <= pc.
        int lo = 0, hi = map.Count - 1, bestIdx = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (map[mid].Offset <= pc)
            {
                bestIdx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        if (bestIdx < 0) return null;
        var best = map[bestIdx];
        if (best.Offset == pc) isEntry = true;
        return best;
    }

    /// <summary>Resolve a pc in a function's main code or one of its embedded blocks.</summary>
    public static SourceMapEntry? ResolveLocation(CompiledFunction func, string blockPath, uint pc, out bool isEntry)
        => ResolveLocation(GetSourceMap(func, blockPath), pc, out isEntry);

    private static void ResolveLocation(CompiledFunction func, string blockPath, uint pc, out int line, out int column, out string file, out bool isEntry)
    {
        var entry = ResolveLocation(func, blockPath, pc, out isEntry);
        line = entry?.Line ?? 0;
        column = entry?.Column ?? 0;
        file = entry?.File ?? "";
    }

    /// <summary>
    /// Builds a list of debug frames from the interpreter's frame stack.
    /// Locals are copied so the snapshot stays valid after execution resumes.
    /// </summary>
    public static List<DebugFrame> BuildFrames(IReadOnlyList<Frame> frames, uint currentPc, CompiledModule mod)
    {
        var result = new List<DebugFrame>(frames.Count);
        for (int i = frames.Count - 1; i >= 0; i--)
        {
            var f = frames[i];
            var pc = i == frames.Count - 1 ? currentPc : f.RetPc;
            string file = "";
            int line = 0;
            int column = 0;

            var entry = ResolveLocation(f.Func, f.BlockPath ?? "", pc, out _);
            if (entry != null)
            {
                line = entry.Line;
                column = entry.Column;
                file = entry.File ?? "";
            }

            result.Add(new DebugFrame
            {
                Name = f.Func.DebugName,
                File = file,
                Line = line,
                Column = column,
                FrameIndex = (uint)i,
                Func = f.Func,
                Locals = f.Locals != null ? (Value[])f.Locals.Clone() : Array.Empty<Value>(),
                ArgCount = (int)f.Func.NumParams
            });
        }
        return result;
    }
}
