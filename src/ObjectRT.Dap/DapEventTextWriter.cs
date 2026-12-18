using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ObjectRT.Dap;

/// <summary>
/// TextWriter that forwards written lines to the debug console as DAP output
/// events. Partial writes are buffered; a line is emitted on newline or when
/// the writer is flushed. The handler is never invoked while holding the
/// internal buffer lock.
/// </summary>
public sealed class DapEventTextWriter : TextWriter
{
    private readonly string _category;
    private readonly DapOutputHandler _handler;
    private readonly StringBuilder _pending = new();

    public DapEventTextWriter(string category, DapOutputHandler handler)
    {
        _category = category;
        _handler = handler;
    }

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        string? line = null;
        if (value == '\n')
        {
            lock (_pending) line = TakePending();
        }
        else if (value != '\r')
        {
            lock (_pending) _pending.Append(value);
        }
        if (line != null) _handler(_category, line + "\n");
    }

    public override void Write(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        List<string>? lines = null;
        lock (_pending)
        {
            foreach (char c in value)
            {
                if (c == '\r') continue;
                if (c == '\n')
                {
                    var line = TakePending();
                    if (line != null) (lines ??= new()).Add(line);
                }
                else
                {
                    _pending.Append(c);
                }
            }
        }
        Emit(lines);
    }

    public override void WriteLine()
    {
        string text;
        lock (_pending) text = TakePending() ?? "";
        _handler(_category, text + "\n");
    }

    public override void WriteLine(string? value)
    {
        List<string> lines = new();
        lock (_pending)
        {
            if (value != null)
            {
                foreach (char c in value)
                {
                    if (c == '\r') continue;
                    if (c == '\n')
                    {
                        var flushed = TakePending();
                        if (flushed != null) lines.Add(flushed);
                    }
                    else
                    {
                        _pending.Append(c);
                    }
                }
            }
            var last = TakePending() ?? "";
            lines.Add(last);
        }
        Emit(lines);
    }

    public override void Flush()
    {
        string? text = null;
        lock (_pending) text = TakePending();
        if (text != null) _handler(_category, text + "\n");
    }

    private void Emit(List<string>? lines)
    {
        if (lines == null) return;
        foreach (var line in lines) _handler(_category, line + "\n");
    }

    private string? TakePending()
    {
        if (_pending.Length == 0) return null;
        var text = _pending.ToString();
        _pending.Clear();
        return text;
    }
}
