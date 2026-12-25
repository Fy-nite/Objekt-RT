using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ObjectRT.VM;
using ObjektRT.Core.Model;

namespace ObjectRT.Dap;

/// <summary>
/// Debug Adapter Protocol (DAP) server. Communicates over byte streams using
/// Content-Length framed UTF-8 JSON. Language-agnostic: an
/// <see cref="IDapProgramLoader"/> supplied by the host compiles the launch
/// target and wires its runtime; the adapter itself drives breakpoints,
/// stepping and inspection through
/// <see cref="ObjectRT.VM.InterpreterDebugState"/>.
/// </summary>
public class DapServer
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly IDapProgramLoader _loader;
    private readonly object _writeLock = new();
    private int _seq;

    // ── Client capabilities ────────────────────────────────────────
    private bool _linesStartAt1 = true;
    private bool _columnsStartAt1 = true;
    private string _pathFormat = "path";

    // ── Session state ──────────────────────────────────────────────
    private Interpreter? _interpreter;
    private CompiledModule? _module;
    private InterpreterDebugState? _debugState;
    private Task? _runTask;
    private CancellationTokenSource? _cts;
    private volatile bool _exitRequested;
    private string? _launchProgram;
    private string? _pendingLaunchProgram;
    private bool _programStarted;
    private bool _runActive;
    private bool _suppressRunEndEvents;
    private bool _launchStopOnEntry;
    private bool _breakOnUncaughtExceptions;
    private bool _breakOnAllExceptions;
    private int _terminatedSent;
    private Dictionary<uint, string>? _staticNames;
    private Dictionary<string, uint>? _staticSlots;

    // ── Paused snapshot / variable refs (guarded by _stateLock) ────
    private readonly object _stateLock = new();
    private PausedSnapshot? _paused;
    private readonly Dictionary<int, VarRef> _variableRefs = new();
    private int _nextVarRef = 1;   // DAP reserves 0 as "not expandable"

    // ── Breakpoints ────────────────────────────────────────────────
    private readonly Dictionary<string, List<Breakpoint>> _breakpointsByFile = new();
    private int _nextBreakpointId = 1;

    public DapServer(Stream input, Stream output, IDapProgramLoader loader)
    {
        _input = input is BufferedStream ? input : new BufferedStream(input, 8192);
        _output = output;
        _loader = loader;
    }

    // ── Message loop ───────────────────────────────────────────────

    public async Task RunAsync(CancellationToken ct = default)
    {
        DapLog.Write($"=== adapter start pid={Environment.ProcessId} cwd={Directory.GetCurrentDirectory()}");
        while (!ct.IsCancellationRequested && !_exitRequested)
        {
            DapMessage? msg;
            try
            {
                msg = await ReadMessageAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                DapLog.Write($"read failed: {ex.Message}");
                break;
            }
            if (msg == null) { DapLog.Write("stdin EOF, exiting run loop"); break; }

            try
            {
                await HandleMessageAsync(msg, ct);
            }
            catch (Exception ex)
            {
                DapLog.Write($"ERROR handling '{msg.Command}': {ex}");
                SendErrorResponse(msg.Seq, msg.Command, ex.Message);
            }
        }
        DapLog.Write("=== adapter exit");
    }

    private async Task<DapMessage?> ReadMessageAsync(CancellationToken ct)
    {
        while (true)
        {
            int? contentLength = null;
            while (true)
            {
                string? line = await ReadHeaderLineAsync(ct);
                if (line == null) return null;
                if (line.Length == 0) break; // blank line ends headers
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string name = line[..colon].Trim();
                string value = line[(colon + 1)..].Trim();
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(value, out int parsedLen) || parsedLen < 0)
                    {
                        DapLog.Write($"bad Content-Length header: {line}");
                        contentLength = -1;
                    }
                    else
                    {
                        contentLength = parsedLen;
                    }
                }
            }

            if (contentLength is null or < 0)
            {
                DapLog.Write("frame without valid Content-Length; skipping");
                continue;
            }

            int len = contentLength.Value;
            var buffer = new byte[len];
            int read = 0;
            while (read < len)
            {
                int n = await _input.ReadAsync(buffer.AsMemory(read, len - read), ct);
                if (n == 0) return null;
                read += n;
            }

            string json = Encoding.UTF8.GetString(buffer);
            DapLog.Write($">>> {json}");
            try
            {
                return JsonSerializer.Deserialize<DapMessage>(json);
            }
            catch (JsonException ex)
            {
                DapLog.Write($"malformed frame dropped: {ex.Message}");
                continue;
            }
        }
    }

    private async Task<string?> ReadHeaderLineAsync(CancellationToken ct)
    {
        var bytes = new List<byte>(64);
        var one = new byte[1];
        while (true)
        {
            int n = await _input.ReadAsync(one.AsMemory(0, 1), ct);
            if (n == 0)
                return bytes.Count == 0 ? null : Encoding.UTF8.GetString(bytes.ToArray());
            byte b = one[0];
            if (b == (byte)'\n')
            {
                if (bytes.Count > 0 && bytes[^1] == (byte)'\r') bytes.RemoveAt(bytes.Count - 1);
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
            bytes.Add(b);
            if (bytes.Count > 64 * 1024)
            {
                DapLog.Write("header line too long");
                return null;
            }
        }
    }

    /// <summary>Writes one framed message. Synchronous + serialized so events
    /// from the interpreter thread and responses from the message loop keep
    /// their real order (output before stopped before terminated).</summary>
    private void SendMessage(Func<object> makeMsg)
    {
        lock (_writeLock)
        {
            string json = JsonSerializer.Serialize(makeMsg());
            DapLog.Write($"<<< {json}");
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n");
            try
            {
                _output.Write(header, 0, header.Length);
                _output.Write(bytes, 0, bytes.Length);
                _output.Flush();
            }
            catch (Exception ex)
            {
                DapLog.Write($"send failed: {ex.Message}");
            }
        }
    }

    private void SendResponse(DapMessage request, object? body = null)
    {
        SendMessage(() => new
        {
            seq = Interlocked.Increment(ref _seq),
            request_seq = request.Seq,
            type = "response",
            command = request.Command,
            success = true,
            body
        });
    }

    private void SendErrorResponse(int seq, string command, string message)
    {
        SendMessage(() => new
        {
            seq = Interlocked.Increment(ref _seq),
            request_seq = seq,
            type = "response",
            command,
            success = false,
            message
        });
    }

    private void SendEvent(string ev, object? body = null)
    {
        SendMessage(() => new
        {
            seq = Interlocked.Increment(ref _seq),
            type = "event",
            @event = ev,
            body
        });
    }

    private void SendOutput(string category, string text)
    {
        SendEvent("output", new { category, text = text.EndsWith('\n') ? text : text + "\n" });
    }

    // ── Message dispatch ───────────────────────────────────────────

    private async Task HandleMessageAsync(DapMessage msg, CancellationToken ct)
    {
        switch (msg.Command)
        {
            case "initialize": HandleInitialize(msg); break;
            case "launch": await HandleLaunchAsync(msg, ct); break;
            case "setBreakpoints": HandleSetBreakpoints(msg); break;
            case "setExceptionBreakpoints": HandleSetExceptionBreakpoints(msg); break;
            case "configurationDone": HandleConfigurationDone(msg); break;
            case "cancel": SendResponse(msg); break;
            case "threads": HandleThreads(msg); break;
            case "stackTrace": HandleStackTrace(msg); break;
            case "scopes": HandleScopes(msg); break;
            case "variables": HandleVariables(msg); break;
            case "evaluate": HandleEvaluate(msg); break;
            case "exceptionInfo": HandleExceptionInfo(msg); break;
            case "source": HandleSource(msg); break;
            case "restart": await HandleRestartAsync(msg, ct); break;
            case "continue": HandleResume(msg, "continue"); break;
            case "next": HandleResume(msg, "next"); break;
            case "stepIn": HandleResume(msg, "stepIn"); break;
            case "stepOut": HandleResume(msg, "stepOut"); break;
            case "pause": HandlePause(msg); break;
            case "terminate": HandleTerminate(msg); break;
            case "disconnect": HandleDisconnect(msg); break;
            default:
                SendErrorResponse(msg.Seq, msg.Command, $"Unknown command: {msg.Command}");
                break;
        }
    }

    // ── Handlers ───────────────────────────────────────────────────

    private void HandleInitialize(DapMessage msg)
    {
        var args = msg.Arguments;
        _linesStartAt1 = GetBool(args, "linesStartAt1", true);
        _columnsStartAt1 = GetBool(args, "columnsStartAt1", true);
        _pathFormat = GetString(args, "pathFormat") ?? "path";

        SendResponse(msg, new
        {
            supportsConfigurationDoneRequest = true,
            supportsStepInRequest = true,
            supportsStepOutRequest = true,
            supportsSteppingGranularity = false,
            supportsEvaluateForHovers = true,
            supportsTerminateRequest = true,
            supportsRestartRequest = true,
            supportsExceptionInfoRequest = true,
            supportsCancelRequest = false,
            supportsSourceRequest = true,
            supportsModulesRequest = false,
            supportsDataBreakpoints = false,
            supportsInstructionBreakpoints = false,
            exceptionBreakpointFilters = new[]
            {
                new Dictionary<string, object>
                {
                    ["filter"] = "uncaught", ["label"] = "Uncaught Exceptions", ["default"] = true
                },
                new Dictionary<string, object>
                {
                    ["filter"] = "all", ["label"] = "All Exceptions", ["default"] = false
                }
            }
        });
    }

    private async Task HandleLaunchAsync(DapMessage msg, CancellationToken ct)
    {
        var args = msg.Arguments;
        string? program = GetString(args, "program");
        string? cwd = GetString(args, "cwd");
        bool stopOnEntry = GetBool(args, "stopOnEntry", false);

        if (program == null)
        {
            SendErrorResponse(msg.Seq, msg.Command, "Missing 'program' argument");
            return;
        }
        if (_pendingLaunchProgram != null || _runActive)
        {
            SendErrorResponse(msg.Seq, msg.Command, "A debug program is already launched");
            return;
        }

        if (!string.IsNullOrEmpty(cwd))
        {
            if (!Directory.Exists(cwd))
            {
                SendErrorResponse(msg.Seq, msg.Command, $"Working directory not found: {cwd}");
                return;
            }
            Directory.SetCurrentDirectory(cwd);
        }

        program = ClientPathToLocal(program);
        _launchProgram = program;
        DapLog.Write($"launch: program={program} cwd={cwd ?? Directory.GetCurrentDirectory()}");
        if (!File.Exists(program))
        {
            SendOutput("stderr", $"Program not found: {program}");
            SendErrorResponse(msg.Seq, msg.Command, $"Program not found: {program}");
            return;
        }

        _module = null;
        _interpreter = null;
        _staticNames = null;
        _staticSlots = null;
        ClearPausedState();

        _launchStopOnEntry = stopOnEntry;
        _suppressRunEndEvents = false;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _debugState = new InterpreterDebugState();
        _debugState.OnPause += OnDebugPause;
        _debugState.BreakOnUncaughtExceptions = _breakOnUncaughtExceptions;
        _debugState.BreakOnAllExceptions = _breakOnAllExceptions;
        if (_launchStopOnEntry) _debugState.RequestEntryStop("entry");
        foreach (var kv in _breakpointsByFile)
            _debugState.SetBreakpoints(kv.Key, kv.Value);

        Interlocked.Exchange(ref _terminatedSent, 0);
        _pendingLaunchProgram = program;
        _programStarted = false;

        SendResponse(msg);
        SendEvent("initialized");
    }

    private void HandleSetExceptionBreakpoints(DapMessage msg)
    {
        var filters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (msg.Arguments is { ValueKind: JsonValueKind.Object } args
            && args.TryGetProperty("filters", out var filterArray)
            && filterArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in filterArray.EnumerateArray())
                if (f.ValueKind == JsonValueKind.String && f.GetString() is string s)
                    filters.Add(s);
        }

        _breakOnUncaughtExceptions = filters.Contains("uncaught");
        _breakOnAllExceptions = filters.Contains("all");
        if (_debugState != null)
        {
            _debugState.BreakOnUncaughtExceptions = _breakOnUncaughtExceptions;
            _debugState.BreakOnAllExceptions = _breakOnAllExceptions;
        }

        var breakpoints = filters
            .Select(f => new { verified = f is "uncaught" or "all" })
            .ToList();
        SendResponse(msg, new { breakpoints });
    }

    private async Task HandleRestartAsync(DapMessage msg, CancellationToken ct)
    {
        JsonElement? launchArgs = null;
        if (msg.Arguments is { ValueKind: JsonValueKind.Object } outer)
        {
            if (outer.TryGetProperty("arguments", out var inner) && inner.ValueKind == JsonValueKind.Object)
                launchArgs = inner;
            else if (outer.TryGetProperty("program", out _))
                launchArgs = outer;
        }

        string? program = GetString(launchArgs, "program") ?? _launchProgram;
        if (string.IsNullOrEmpty(program))
        {
            SendErrorResponse(msg.Seq, msg.Command, "No program to restart");
            return;
        }
        string? cwd = GetString(launchArgs, "cwd");
        if (!string.IsNullOrEmpty(cwd))
        {
            if (!Directory.Exists(cwd))
            {
                SendErrorResponse(msg.Seq, msg.Command, $"Working directory not found: {cwd}");
                return;
            }
            Directory.SetCurrentDirectory(cwd);
        }
        program = ClientPathToLocal(program);
        if (!File.Exists(program))
        {
            SendErrorResponse(msg.Seq, msg.Command, $"Program not found: {program}");
            return;
        }
        bool stopOnEntry = launchArgs.HasValue
            ? GetBool(launchArgs, "stopOnEntry", _launchStopOnEntry)
            : _launchStopOnEntry;

        // Stop the current guest without emitting terminated/exited: a restart
        // replaces the run rather than ending the session.
        _suppressRunEndEvents = true;
        _cts?.Cancel();
        _debugState?.RequestAbort();
        var oldTask = _runTask;
        if (oldTask != null)
        {
            try { await Task.WhenAny(oldTask, Task.Delay(10000)); }
            catch { /* observe */ }
        }

        _suppressRunEndEvents = false;
        _pendingLaunchProgram = null;
        _programStarted = false;
        _runActive = false;
        _runTask = null;
        _module = null;
        _interpreter = null;
        _staticNames = null;
        _staticSlots = null;
        ClearPausedState();
        try { _cts?.Dispose(); } catch { }
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        _launchProgram = program;
        _launchStopOnEntry = stopOnEntry;
        _debugState = new InterpreterDebugState();
        _debugState.OnPause += OnDebugPause;
        _debugState.BreakOnUncaughtExceptions = _breakOnUncaughtExceptions;
        _debugState.BreakOnAllExceptions = _breakOnAllExceptions;
        _debugState.RequestEntryStop("restart");
        foreach (var kv in _breakpointsByFile)
            _debugState.SetBreakpoints(kv.Key, kv.Value);

        Interlocked.Exchange(ref _terminatedSent, 0);
        SendResponse(msg);

        _programStarted = true;
        _runActive = true;
        _runTask = RunProgramOnDedicatedStackAsync(program);
        _ = _runTask.ContinueWith(
            t => DapLog.Write($"restart run task faulted: {t.Exception}"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    private void HandleExceptionInfo(DapMessage msg)
    {
        var paused = GetPausedSnapshot();
        if (paused == null || paused.PauseReason != "exception" || paused.ExceptionMessage == null)
        {
            SendErrorResponse(msg.Seq, msg.Command, "Not stopped on an exception");
            return;
        }
        string type = paused.ExceptionType ?? "Exception";
        string message = paused.ExceptionMessage;
        string stack = string.Join("\n", paused.Frames.Select(f =>
        {
            string fname = string.IsNullOrEmpty(f.File) ? "<unknown>" : Path.GetFileName(f.File);
            return $"{f.Name} at {fname}:{f.Line}";
        }));
        SendResponse(msg, new
        {
            exceptionId = type,
            description = message,
            breakMode = paused.ExceptionBreakMode ?? "always",
            details = new
            {
                message,
                typeName = type,
                fullTypeName = type,
                stackTrace = stack
            }
        });
    }

    private void HandleConfigurationDone(DapMessage msg)
    {
        SendResponse(msg);
        if (_pendingLaunchProgram != null && !_programStarted)
        {
            _programStarted = true;
            _runActive = true;
            var program = _pendingLaunchProgram;
            _pendingLaunchProgram = null;
            _runTask = RunProgramOnDedicatedStackAsync(program);
            _ = _runTask.ContinueWith(
                t => DapLog.Write($"run task faulted: {t.Exception}"),
                TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private Task RunProgramOnDedicatedStackAsync(string program)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                RunProgramAsync(program).GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }, maxStackSize: 256 * 1024 * 1024);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private async Task RunProgramAsync(string program)
    {
        bool error = false;
        string? errorText = null;
        bool aborted = false;
        try
        {
            DapLog.Write($"program starting: {program}");
            var prog = await _loader.LoadAsync(program, EmitOutput, _cts?.Token ?? default);
            if (_debugState?.AbortRequested == true || _cts?.IsCancellationRequested == true)
            {
                aborted = true;
                return;
            }

            var loadedMod = prog.Module;
            var interp = prog.Interpreter;
            interp.DebugState = _debugState;
            _module = loadedMod;
            _staticNames = BuildStaticNameMap(loadedMod);
            _staticSlots = null;
            _interpreter = interp;

            _debugState!.ResolveBreakpoints(loadedMod);
            EmitAllBreakpointChangedEvents();

            var result = interp.Run();
            if (_debugState?.AbortRequested == true || _cts?.IsCancellationRequested == true)
            {
                aborted = true;
                return;
            }

            DapLog.Write($"program finished: {(result.IsError ? result.Error.Message : "ok")}");
            if (result.IsError)
            {
                error = true;
                errorText = result.Error.Message;
                SendOutput("stderr", $"runtime error: {errorText}");
            }
        }
        catch (DapLoadException ex)
        {
            error = true;
            errorText = ex.Message;
            DapLog.Write($"load failed: {ex.Message.ReplaceLineEndings(" | ")}");
            SendOutput("stderr", ex.Message);
        }
        catch (Exception ex)
        {
            error = true;
            errorText = ex.Message;
            DapLog.Write($"program crashed: {ex}");
            SendOutput("stderr", ex.Message);
        }
        finally
        {
            _runActive = false;
            if (_suppressRunEndEvents)
            {
                // A restart superseded this run; the restart handler resets
                // state and starts the replacement run.
                ClearPausedState();
            }
            else
            {
                ClearPausedState();
                if (aborted)
                {
                    SendTerminatedOnce(new { reason = "terminated" });
                }
                else
                {
                    SendMessage(() => new
                    {
                        seq = Interlocked.Increment(ref _seq),
                        type = "event",
                        @event = "exited",
                        body = new { exitCode = error ? 1 : 0 }
                    });
                    SendTerminatedOnce(new { reason = error ? "error" : "normal", text = errorText });
                }
            }
        }
    }

    private void SendTerminatedOnce(object? body = null)
    {
        if (Interlocked.Exchange(ref _terminatedSent, 1) != 0) return;
        SendEvent("terminated", body);
    }

    // ── Guest console output ───────────────────────────────────────

    /// <summary>Forwards guest program output to the client as an output event.
    /// Runs on the guest/interpreter thread; the write lock preserves order
    /// relative to stopped/terminated events.</summary>
    private void EmitOutput(string category, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { SendOutput(category, text); }
        catch (Exception ex) { DapLog.Write($"output event dropped: {ex.Message}"); }
    }

    private static Dictionary<uint, string>? BuildStaticNameMap(CompiledModule module)
    {
        if (module.FieldMap.Count == 0) return null;
        var reverse = new Dictionary<uint, string>();
        foreach (var kv in module.FieldMap)
            reverse[kv.Value] = kv.Key;
        return reverse;
    }

    private void HandleSetBreakpoints(DapMessage msg)
    {
        var args = msg.Arguments;
        string file = "";
        if (args is { ValueKind: JsonValueKind.Object } a
            && a.TryGetProperty("source", out var sourceEl)
            && sourceEl.ValueKind == JsonValueKind.Object
            && sourceEl.TryGetProperty("path", out var pathEl)
            && pathEl.ValueKind == JsonValueKind.String)
        {
            file = ClientPathToLocal(pathEl.GetString() ?? "");
        }

        var bps = new List<Breakpoint>();
        if (args is { ValueKind: JsonValueKind.Object } argsObj
            && argsObj.TryGetProperty("breakpoints", out var bpArray)
            && bpArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var bp in bpArray.EnumerateArray())
            {
                if (bp.ValueKind != JsonValueKind.Object) continue;
                int line = GetElementInt(bp, "line", 0);
                if (line <= 0) continue;
                int col = GetElementInt(bp, "column", 0);
                bps.Add(new Breakpoint
                {
                    Id = _nextBreakpointId++,
                    File = file,
                    Line = ToInternalLine(line),
                    Column = col > 0 ? ToInternalColumn(col) : 0
                });
            }
        }

        string key = NormalizePath(file);
        _breakpointsByFile[key] = bps;
        _debugState?.SetBreakpoints(file, bps);
        if (_debugState != null && _module != null)
            _debugState.ResolveBreakpoints(_module);

        var verified = bps.Select(BreakpointBody).ToList();
        SendResponse(msg, new { breakpoints = verified });
    }

    private object BreakpointBody(Breakpoint bp)
    {
        int resolved = bp.Verified && bp.ResolvedLine > 0 ? bp.ResolvedLine : bp.Line;
        return new
        {
            id = bp.Id,
            verified = bp.Verified,
            line = ToClientLine(resolved),
            column = ToClientColumn(bp.Column),
            source = new { path = SourcePathOut(bp.File) },
            message = bp.Message
        };
    }

    private void EmitAllBreakpointChangedEvents()
    {
        foreach (var bps in _breakpointsByFile.Values)
            foreach (var bp in bps)
                SendEvent("breakpoint", new { reason = "changed", breakpoint = BreakpointBody(bp) });
    }

    private void HandleThreads(DapMessage msg)
    {
        SendResponse(msg, new
        {
            threads = new[] { new { id = 1, name = "main" } }
        });
    }

    private void HandleStackTrace(DapMessage msg)
    {
        var paused = GetPausedSnapshot();
        if (paused == null || paused.Frames.Count == 0)
        {
            SendResponse(msg, new { stackFrames = Array.Empty<object>(), totalFrames = 0 });
            return;
        }

        int startFrame = Math.Max(0, GetInt(msg.Arguments, "startFrame", 0));
        int levels = GetInt(msg.Arguments, "levels", 0);
        var all = paused.Frames;
        int end = levels > 0 ? Math.Min(all.Count, startFrame + levels) : all.Count;

        var stackFrames = new List<object>();
        for (int i = startFrame; i < end; i++)
        {
            var f = all[i];
            string frameFile = !string.IsNullOrEmpty(f.File)
                ? f.File
                : (_launchProgram != null && File.Exists(_launchProgram) ? _launchProgram : "");
            if (frameFile.Length > 0)
            {
                stackFrames.Add(new
                {
                    id = (int)f.FrameIndex,
                    name = f.Name,
                    line = ToClientLine(f.Line),
                    column = ToClientColumn(f.Column),
                    source = new { path = SourcePathOut(frameFile), name = Path.GetFileName(frameFile) }
                });
            }
            else
            {
                stackFrames.Add(new
                {
                    id = (int)f.FrameIndex,
                    name = f.Name,
                    line = ToClientLine(f.Line),
                    column = ToClientColumn(f.Column)
                });
            }
        }

        SendResponse(msg, new
        {
            stackFrames,
            totalFrames = all.Count
        });
    }

    private void HandleScopes(DapMessage msg)
    {
        int frameId = GetInt(msg.Arguments, "frameId", -1);
        var paused = GetPausedSnapshot();
        if (paused == null || paused.FindFrame(frameId) == null)
        {
            SendResponse(msg, new { scopes = Array.Empty<object>() });
            return;
        }

        var scopes = new List<object>();
        int argRef = AllocateVarRef("arguments", frameId, 0);
        scopes.Add(new { name = "Arguments", variablesReference = argRef, expensive = false });
        int localRef = AllocateVarRef("locals", frameId, 0);
        scopes.Add(new { name = "Locals", variablesReference = localRef, expensive = false });
        int staticRef = AllocateVarRef("statics", frameId, 0);
        scopes.Add(new { name = "Module Statics", variablesReference = staticRef, expensive = false });

        SendResponse(msg, new { scopes });
    }

    private void HandleVariables(DapMessage msg)
    {
        int varRef = GetInt(msg.Arguments, "variablesReference", 0);
        int start = Math.Max(0, GetInt(msg.Arguments, "start", 0));
        int count = Math.Max(0, GetInt(msg.Arguments, "count", 0));

        PausedSnapshot? paused;
        VarRef info = default;
        bool hasRef;
        lock (_stateLock)
        {
            paused = _paused;
            hasRef = _variableRefs.TryGetValue(varRef, out info);
        }

        if (!hasRef || paused == null)
        {
            SendResponse(msg, new { variables = Array.Empty<object>() });
            return;
        }

        var items = BuildVariables(info, paused);
        if (start > 0 || count > 0)
        {
            var sliced = items.Skip(start);
            if (count > 0) sliced = sliced.Take(count);
            items = sliced.ToList();
        }

        var variables = items.Select(v => new
        {
            name = v.Name,
            value = v.Value,
            type = v.Type,
            variablesReference = v.VariablesReference
        }).ToList();

        SendResponse(msg, new { variables });
    }

    private List<VariableItem> BuildVariables(VarRef info, PausedSnapshot paused)
    {
        var items = new List<VariableItem>();
        if (_interpreter == null || _module == null) return items;

        switch (info.Kind)
        {
            case "arguments":
            case "locals":
            {
                var frame = paused.FindFrame(info.FrameId);
                if (frame == null) return items;
                var func = frame.Func;
                if (info.Kind == "arguments")
                {
                    for (int i = 0; i < func.NumParams && i < frame.Locals.Length; i++)
                    {
                        string name = NameOf(func.ParamNames, i, "arg");
                        items.Add(DescribeValueItem(name, frame.Locals[i]));
                    }
                }
                else
                {
                    for (int i = 0; i < func.NumLocals; i++)
                    {
                        int idx = (int)(func.NumParams + i);
                        if (idx >= frame.Locals.Length) break;
                        string name = NameOf(func.LocalNames, i, "local");
                        items.Add(DescribeValueItem(name, frame.Locals[idx]));
                    }
                }
                break;
            }

            case "statics":
            {
                var statics = paused.Statics;
                for (int i = 0; i < statics.Length; i++)
                {
                    var val = statics[i];
                    string? staticName = null;
                    _staticNames?.TryGetValue((uint)i, out staticName);
                    if (val.Tag == ValueTag.Nil && staticName == null) continue;
                    items.Add(DescribeValueItem(staticName ?? $"static{i}", val));
                }
                break;
            }

            case "object":
            {
                items.AddRange(BuildObjectChildren(info.Handle));
                break;
            }
        }
        return items;
    }

    private List<VariableItem> BuildObjectChildren(uint handle)
    {
        var items = new List<VariableItem>();
        if (_interpreter == null || _module == null) return items;
        var state = _interpreter.State;

        if (ExecutorState.IsExternal(handle))
        {
            object? obj = state.GetExternal(handle);
            if (obj is Array arr)
            {
                int limit = Math.Min(arr.Length, 1000);
                for (int i = 0; i < limit; i++)
                {
                    object? elem = arr.GetValue(i);
                    items.Add(DescribeClrValueItem($"[{i}]", elem));
                }
            }
            else if (obj != null)
            {
                items.Add(new VariableItem("Value", Truncate(FormatClrValue(obj)), ClrTypeName(obj), 0));
            }
            return items;
        }

        if (!state.TryGetObjectType(handle, out int typeIdx)
            || typeIdx < 0 || typeIdx >= _module.Types.Count
            || !state.TryGetHeapBuffer(handle, out var buf) || buf == null)
        {
            return items;
        }

        var seen = new HashSet<int>();
        int ti = typeIdx;
        int guard = 0;
        while (ti >= 0 && ti < _module.Types.Count && seen.Add(ti) && guard++ < 64)
        {
            var t = _module.Types[ti];
            for (uint i = 0; i < t.FieldCount; i++)
            {
                uint fieldIdx = t.FieldOffset + i;
                if (fieldIdx >= (uint)_module.Fields.Count) break;
                var f = _module.Fields[(int)fieldIdx];
                if (f.Offset + 16 > (uint)buf.Length) continue;
                Value v = MemoryMarshal.Read<Value>(buf.AsSpan((int)f.Offset, 16));
                items.Add(DescribeValueItem(f.DebugName, v));
            }
            ti = t.BaseType;
        }
        return items;
    }

    private void HandleEvaluate(DapMessage msg)
    {
        string? expression = GetString(msg.Arguments, "expression");
        int frameHint = GetInt(msg.Arguments, "frameId", -1);

        string result = "Unknown expression";
        string type = "";
        int varRef = 0;

        var paused = GetPausedSnapshot();
        if (paused != null && !string.IsNullOrWhiteSpace(expression) && _interpreter != null && _module != null)
        {
            var frames = paused.Frames;
            var order = new List<DebugFrame>();
            var hinted = frameHint >= 0 ? paused.FindFrame(frameHint) : null;
            if (hinted != null) order.Add(hinted);
            foreach (var f in frames)
            {
                if (!ReferenceEquals(f, hinted)) order.Add(f);
            }

            foreach (var frame in order)
            {
                if (TryResolveExpression(paused, frame, expression!.Trim(), out var value))
                {
                    var item = DescribeValueItem("", value);
                    result = item.Value;
                    type = item.Type;
                    varRef = item.VariablesReference;
                    break;
                }
            }
        }

        SendResponse(msg, new
        {
            result,
            type,
            variablesReference = varRef
        });
    }

    private void HandleSource(DapMessage msg)
    {
        var args = msg.Arguments;
        string? path = null;
        if (args is { ValueKind: JsonValueKind.Object } a
            && a.TryGetProperty("source", out var sourceEl)
            && sourceEl.ValueKind == JsonValueKind.Object
            && sourceEl.TryGetProperty("path", out var pathEl)
            && pathEl.ValueKind == JsonValueKind.String)
        {
            path = pathEl.GetString();
        }
        if (string.IsNullOrEmpty(path))
        {
            SendErrorResponse(msg.Seq, msg.Command, "Source path missing");
            return;
        }
        string local = ClientPathToLocal(path!);
        try
        {
            if (!File.Exists(local))
            {
                SendErrorResponse(msg.Seq, msg.Command, $"Source not found: {local}");
                return;
            }
            SendResponse(msg, new { content = File.ReadAllText(local), mimeType = "text/plain" });
        }
        catch (Exception ex)
        {
            SendErrorResponse(msg.Seq, msg.Command, ex.Message);
        }
    }

    private void HandleResume(DapMessage msg, string kind)
    {
        var paused = GetPausedSnapshot();
        if (paused == null || _debugState == null || _interpreter == null)
        {
            SendResponse(msg);
            return;
        }

        switch (kind)
        {
            case "continue":
                _debugState.ClearStep();
                break;
            case "next":
                _debugState.ConfigureStepOver(_interpreter.Frames.Count);
                break;
            case "stepIn":
                _debugState.ConfigureStepIn();
                break;
            case "stepOut":
                _debugState.ConfigureStepOut(_interpreter.Frames.Count);
                break;
        }

        ClearPausedState();
        SendResponse(msg);
        _debugState.Resume();
    }

    private void HandlePause(DapMessage msg)
    {
        bool canPause = _debugState != null && _interpreter != null
            && _interpreter.IsExecuting && !_debugState.IsPaused;
        SendResponse(msg);
        if (canPause) _debugState!.RequestPause();
    }

    private void HandleTerminate(DapMessage msg)
    {
        _cts?.Cancel();
        _debugState?.RequestAbort();
        SendResponse(msg);
        if (!_runActive)
        {
            ClearPausedState();
            SendTerminatedOnce(new { reason = "terminated" });
        }
    }

    private void HandleDisconnect(DapMessage msg)
    {
        DapLog.Write("disconnect requested, shutting down");
        _cts?.Cancel();
        _debugState?.RequestAbort();
        _exitRequested = true;
        SendResponse(msg);
        SendTerminatedOnce(new { reason = "disconnected" });
    }

    // ── Debug pause event handler ──────────────────────────────────

    private void OnDebugPause(object? sender, DebugPauseEventArgs e)
    {
        try
        {
            List<DebugFrame> frames = new();
            Value[] statics = Array.Empty<Value>();
            var interp = _interpreter;
            var mod = _module;
            if (interp != null && mod != null)
            {
                frames = InterpreterDebugState.BuildFrames(
                    new List<Frame>(interp.Frames), interp.CurrentPc, mod);
                if (frames.Count > 0 && e.Line > 0)
                {
                    frames[0].Line = e.Line;
                    frames[0].Column = e.Column;
                    if (!string.IsNullOrEmpty(e.File)) frames[0].File = e.File;
                }
                statics = (Value[])interp.StaticFields.Clone();
            }

            lock (_stateLock)
            {
                _paused = new PausedSnapshot(
                    frames, statics, e.Reason,
                    e.ExceptionMessage, e.ExceptionType, e.ExceptionBreakMode);
                _variableRefs.Clear();
            }

            string reason = e.Reason switch
            {
                "breakpoint" => "breakpoint",
                "step" => "step",
                "entry" => "entry",
                "restart" => "restart",
                "exception" => "exception",
                _ => "pause"
            };
            string description = reason == "exception"
                ? (e.ExceptionMessage ?? "Exception")
                : $"Paused: {reason}";

            SendEvent("stopped", new
            {
                reason,
                description,
                threadId = 1,
                allThreadsStopped = true,
                text = description
            });
        }
        catch (Exception ex)
        {
            DapLog.Write($"OnDebugPause failed: {ex}");
        }
    }

    // ── Paused state helpers ───────────────────────────────────────

    private PausedSnapshot? GetPausedSnapshot()
    {
        lock (_stateLock) return _paused;
    }

    private void ClearPausedState()
    {
        lock (_stateLock)
        {
            _paused = null;
            _variableRefs.Clear();
        }
    }

    private int AllocateVarRef(string kind, int frameId, uint handle)
    {
        lock (_stateLock)
        {
            int r = _nextVarRef++;
            _variableRefs[r] = new VarRef(kind, frameId, handle);
            return r;
        }
    }

    private sealed class PausedSnapshot
    {
        public List<DebugFrame> Frames { get; }
        public Value[] Statics { get; }
        public string PauseReason { get; }
        public string? ExceptionMessage { get; }
        public string? ExceptionType { get; }
        public string? ExceptionBreakMode { get; }

        public PausedSnapshot(
            List<DebugFrame> frames, Value[] statics,
            string pauseReason = "", string? exceptionMessage = null,
            string? exceptionType = null, string? exceptionBreakMode = null)
        {
            Frames = frames;
            Statics = statics;
            PauseReason = pauseReason;
            ExceptionMessage = exceptionMessage;
            ExceptionType = exceptionType;
            ExceptionBreakMode = exceptionBreakMode;
        }

        public DebugFrame? FindFrame(int frameId)
            => Frames.FirstOrDefault(f => f.FrameIndex == (uint)frameId);
    }

    private readonly record struct VarRef(string Kind, int FrameId, uint Handle);

    private sealed record VariableItem(string Name, string Value, string Type, int VariablesReference);

    // ── Value formatting / expansion ───────────────────────────────

    private VariableItem DescribeValueItem(string name, Value v)
    {
        string value;
        string type;
        int varRef = 0;

        switch (v.Tag)
        {
            case ValueTag.Nil:
                value = "nil";
                type = "nil";
                break;
            case ValueTag.I4:
                value = v.I4.ToString(CultureInfo.InvariantCulture);
                type = "int";
                break;
            case ValueTag.I8:
                value = v.I8.ToString(CultureInfo.InvariantCulture);
                type = "long";
                break;
            case ValueTag.R4:
                value = v.R4.ToString("G", CultureInfo.InvariantCulture);
                type = "float";
                break;
            case ValueTag.R8:
                value = v.R8.ToString("G", CultureInfo.InvariantCulture);
                type = "double";
                break;
            case ValueTag.Str:
            {
                string? s = _interpreter?.GetStringValue(v.AsStr());
                value = s != null ? QuoteString(s) : $"\"<invalid string #{v.AsStr()}>\"";
                type = "string";
                break;
            }
            case ValueTag.Obj:
            {
                uint handle = v.AsObj();
                if (ExecutorState.IsExternal(handle))
                {
                    object? obj = _interpreter?.State.GetExternal(handle);
                    if (obj == null)
                    {
                        value = "null";
                        type = "object";
                    }
                    else if (obj is Array arr)
                    {
                        type = (arr.GetType().GetElementType()?.Name ?? "object") + "[]";
                        value = $"{type}[{arr.Length}]";
                        varRef = AllocateVarRef("object", 0, handle);
                    }
                    else
                    {
                        type = ClrTypeName(obj);
                        value = Truncate(FormatClrValue(obj));
                    }
                }
                else
                {
                    string typeName = "object";
                    if (_interpreter != null && _module != null
                        && _interpreter.State.TryGetObjectType(handle, out int ti)
                        && ti >= 0 && ti < _module.Types.Count)
                    {
                        typeName = _module.Types[ti].DebugName;
                    }
                    type = typeName;
                    value = $"{typeName} #{handle}";
                    if (_module != null)
                        varRef = AllocateVarRef("object", 0, handle);
                }
                break;
            }
            default:
                value = "?";
                type = "unknown";
                break;
        }

        return new VariableItem(name, value, type, varRef);
    }

    private VariableItem DescribeClrValueItem(string name, object? obj)
    {
        if (obj == null) return new VariableItem(name, "null", "null", 0);
        return new VariableItem(name, Truncate(FormatClrValue(obj)), ClrTypeName(obj), 0);
    }

    private static string FormatClrValue(object? obj)
    {
        return obj switch
        {
            null => "null",
            string s => QuoteString(s),
            char c => $"'{c}'",
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            Array arr => $"{arr.GetType().Name}[{arr.Length}]",
            _ => obj.ToString() ?? "?"
        };
    }

    private static string ClrTypeName(object obj)
    {
        return obj switch
        {
            string => "string",
            int => "int",
            long => "long",
            float => "float",
            double => "double",
            bool => "bool",
            char => "char",
            Array arr => (arr.GetType().GetElementType()?.Name ?? "object") + "[]",
            _ => obj.GetType().Name
        };
    }

    private static string QuoteString(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        int limit = Math.Min(s.Length, 2000);
        for (int i = 0; i < limit; i++)
        {
            char c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
        if (s.Length > limit) sb.Append($"... (+{s.Length - limit} chars)");
        sb.Append('"');
        return sb.ToString();
    }

    private static string Truncate(string s, int max = 1000)
        => s.Length <= max ? s : s[..max] + $"... (+{s.Length - max} chars)";

    // ── Expression evaluation ──────────────────────────────────────

    private static string NameOf(string[]? names, int index, string fallbackPrefix) =>
        names != null && index < names.Length && !string.IsNullOrEmpty(names[index])
            ? names[index]!
            : $"{fallbackPrefix}{index}";

    private static bool TryResolveName(DebugFrame frame, string name, out Value value)
    {
        value = default;
        var func = frame.Func;
        int numParams = (int)func.NumParams;

        for (int i = 0; i < numParams && i < frame.Locals.Length; i++)
        {
            if (NameOf(func.ParamNames, i, "arg") == name || $"arg{i}" == name || $"arg_{i}" == name)
            {
                value = frame.Locals[i];
                return true;
            }
        }

        for (int i = 0; i < func.NumLocals; i++)
        {
            int idx = numParams + i;
            if (idx >= frame.Locals.Length) break;
            if (NameOf(func.LocalNames, i, "local") == name || $"local{i}" == name || $"local_{i}" == name)
            {
                value = frame.Locals[idx];
                return true;
            }
        }

        return false;
    }

    private bool TryResolveStatic(PausedSnapshot paused, string name, out Value value)
    {
        value = default;
        if (_staticNames == null || paused.Statics.Length == 0) return false;
        if (_staticSlots == null)
        {
            var slots = new Dictionary<string, uint>(StringComparer.Ordinal);
            foreach (var kv in _staticNames)
                if (kv.Value != null) slots[kv.Value] = kv.Key;
            _staticSlots = slots;
        }

        uint slot = 0;
        bool found = _staticSlots!.TryGetValue(name, out slot);
        if (!found)
        {
            // Allow a short field name when unambiguous.
            string dotSuffix = "." + name;
            string colonSuffix = "::" + name;
            uint onlySlot = 0;
            int matches = 0;
            foreach (var kv in _staticSlots)
            {
                if (kv.Key == name
                    || kv.Key.EndsWith(dotSuffix, StringComparison.Ordinal)
                    || kv.Key.EndsWith(colonSuffix, StringComparison.Ordinal))
                {
                    onlySlot = kv.Value;
                    matches++;
                }
            }
            if (matches == 1)
            {
                slot = onlySlot;
                found = true;
            }
        }

        if (!found || slot >= paused.Statics.Length) return false;
        value = paused.Statics[slot];
        return true;
    }

    private bool TryResolveExpression(PausedSnapshot paused, DebugFrame frame, string expression, out Value value)
    {
        value = default;
        if (expression.Length == 0) return false;

        int pos = 0;
        while (pos < expression.Length && (char.IsLetterOrDigit(expression[pos]) || expression[pos] == '_'))
            pos++;
        if (pos == 0) return false;

        string baseName = expression[..pos];
        bool found = TryResolveName(frame, baseName, out value)
            || TryResolveStatic(paused, baseName, out value);
        if (!found && baseName == "this" && frame.Locals.Length > 0)
        {
            value = frame.Locals[0];
            found = true;
        }
        if (!found) return false;

        while (pos < expression.Length)
        {
            char c = expression[pos];
            if (c == '.')
            {
                pos++;
                int start = pos;
                while (pos < expression.Length && (char.IsLetterOrDigit(expression[pos]) || expression[pos] == '_'))
                    pos++;
                if (pos == start) return false;
                string member = expression[start..pos];
                if (!TryGetMember(value, member, out value)) return false;
            }
            else if (c == '[')
            {
                pos++;
                int start = pos;
                while (pos < expression.Length && expression[pos] != ']') pos++;
                if (pos >= expression.Length) return false;
                string idxText = expression[start..pos].Trim();
                pos++;
                if (!int.TryParse(idxText, out int idx) || idx < 0) return false;
                if (!TryGetElement(value, idx, out value)) return false;
            }
            else
            {
                return false;
            }
        }
        return true;
    }

    private bool TryGetMember(Value receiver, string member, out Value value)
    {
        value = default;
        if (receiver.Tag != ValueTag.Obj || _interpreter == null || _module == null) return false;
        uint handle = receiver.AsObj();
        var state = _interpreter.State;

        if (ExecutorState.IsExternal(handle))
        {
            object? obj = state.GetExternal(handle);
            if (obj == null) return false;
            try
            {
                var type = obj.GetType();
                var prop = type.GetProperty(member, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop != null && prop.GetIndexParameters().Length == 0)
                {
                    value = _interpreter.MarshalValue(prop.GetValue(obj));
                    return true;
                }
                var field = type.GetField(member, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (field != null)
                {
                    value = _interpreter.MarshalValue(field.GetValue(obj));
                    return true;
                }
            }
            catch
            {
                return false;
            }
            return false;
        }

        if (!state.TryGetObjectType(handle, out int ti)
            || ti < 0 || ti >= _module.Types.Count
            || !state.TryGetHeapBuffer(handle, out var buf) || buf == null)
        {
            return false;
        }

        var seen = new HashSet<int>();
        int guard = 0;
        string dotSuffix = "." + member;
        string colonSuffix = "::" + member;
        while (ti >= 0 && ti < _module.Types.Count && seen.Add(ti) && guard++ < 64)
        {
            var t = _module.Types[ti];
            for (uint i = 0; i < t.FieldCount; i++)
            {
                uint fieldIdx = t.FieldOffset + i;
                if (fieldIdx >= (uint)_module.Fields.Count) break;
                var f = _module.Fields[(int)fieldIdx];
                if (f.DebugName == member
                    || f.DebugName.EndsWith(dotSuffix, StringComparison.Ordinal)
                    || f.DebugName.EndsWith(colonSuffix, StringComparison.Ordinal))
                {
                    if (f.Offset + 16 > (uint)buf.Length) return false;
                    value = MemoryMarshal.Read<Value>(buf.AsSpan((int)f.Offset, 16));
                    return true;
                }
            }
            ti = t.BaseType;
        }
        return false;
    }

    private bool TryGetElement(Value container, int index, out Value value)
    {
        value = default;
        if (_interpreter == null) return false;
        var state = _interpreter.State;

        if (container.Tag == ValueTag.Str)
        {
            string? s = _interpreter.GetStringValue(container.AsStr());
            if (s == null || index >= s.Length) return false;
            value = Value.FromStr(_interpreter.InternString(s[index].ToString()));
            return true;
        }

        if (container.Tag != ValueTag.Obj) return false;
        uint handle = container.AsObj();
        if (!ExecutorState.IsExternal(handle)) return false;
        object? obj = state.GetExternal(handle);
        if (obj is not Array arr || index >= arr.Length) return false;
        value = _interpreter.MarshalValue(arr.GetValue(index));
        return true;
    }

    // ── Protocol / path / number helpers ───────────────────────────

    private int ToInternalLine(int clientLine) => _linesStartAt1 ? clientLine : clientLine + 1;
    private int ToClientLine(int internalLine) => internalLine <= 0 ? 0 : (_linesStartAt1 ? internalLine : internalLine - 1);

    private int ToInternalColumn(int clientCol) => clientCol <= 0 ? 0 : (_columnsStartAt1 ? clientCol : clientCol + 1);
    private int ToClientColumn(int internalCol) => internalCol <= 0 ? 0 : (_columnsStartAt1 ? internalCol : internalCol - 1);

    private string ClientPathToLocal(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        if (_pathFormat.Equals("uri", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile)
                return Path.GetFullPath(uri.LocalPath);
        }
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private string SourcePathOut(string internalPath)
    {
        if (string.IsNullOrEmpty(internalPath)) return "";
        if (_pathFormat.Equals("uri", StringComparison.OrdinalIgnoreCase))
        {
            try { return new Uri(Path.GetFullPath(internalPath)).AbsoluteUri; }
            catch { return internalPath; }
        }
        return internalPath;
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        string p = path.Replace('\\', '/');
        return OperatingSystem.IsWindows() ? p.ToLowerInvariant() : p;
    }

    private static string? GetString(JsonElement? args, string name)
    {
        if (args is not { ValueKind: JsonValueKind.Object } a) return null;
        if (!a.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String) return null;
        return prop.GetString();
    }

    private static int GetInt(JsonElement? args, string name, int fallback = 0)
    {
        if (args is not { ValueKind: JsonValueKind.Object } a) return fallback;
        if (!a.TryGetProperty(name, out var prop)) return fallback;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v)) return v;
        return fallback;
    }

    private static bool GetBool(JsonElement? args, string name, bool fallback)
    {
        if (args is not { ValueKind: JsonValueKind.Object } a) return fallback;
        if (!a.TryGetProperty(name, out var prop)) return fallback;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback
        };
    }

    private static int GetElementInt(JsonElement obj, string name, int fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object) return fallback;
        if (!obj.TryGetProperty(name, out var prop)) return fallback;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v)) return v;
        return fallback;
    }

    // ── Message model ──────────────────────────────────────────────

    private class DapMessage
    {
        [JsonPropertyName("seq")]
        public int Seq { get; set; }

        [JsonPropertyName("type")]
        public string Type { get; set; } = "";

        [JsonPropertyName("command")]
        public string Command { get; set; } = "";

        [JsonPropertyName("arguments")]
        public JsonElement? Arguments { get; set; }
    }
}
