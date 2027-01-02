using System.IO;

namespace Shumway.Core;

/// <summary>
/// Per-engine registry of open Prolog stream handles. Lives on
/// <see cref="Shumway.Embedding.PrologEngine"/>.
///
/// <para>The registry owns:</para>
/// <list type="bullet">
/// <item>The id space — every <see cref="StreamHandle"/> gets a fresh
///   id used both as its <see cref="StreamHandle.Id"/> and as the
///   ordering key for <c>current_stream/3</c>'s enumeration.</item>
/// <item>The two terminal-default handles — <c>user_input</c> (a
///   reader wrapping <see cref="System.Console.In"/>) and
///   <c>user_output</c> (a writer initially pointing at the engine's
///   <see cref="Activation.Out"/>). They're registered with their alias
///   set to the conventional name, so a Prolog program can refer to
///   them either by handle or by atom.</item>
/// <item>The current-input / current-output cursors — updated by
///   <c>set_input/1</c> and <c>set_output/1</c>; default to
///   <c>user_input</c> / <c>user_output</c>.</item>
/// <item>An alias map so <c>open/4</c>'s <c>alias(Name)</c> option can
///   reject duplicates (ISO permission_error) and so a stream-arg
///   atom can be resolved back to its handle. <c>set_stream/2</c> can move
///   <c>user_input</c>, <c>user_output</c> and <c>user_error</c> to another
///   stream; each comes back to its terminal handle when that stream
///   closes.</item>
/// </list>
/// </summary>
public sealed class StreamRegistry
{
    private readonly Dictionary<int, StreamHandle> _byId = new();
    private readonly Dictionary<string, StreamHandle> _byAlias = new();
    private int _nextId;

    /// <summary>Default encoding (engine name) for text streams opened with
    /// no encoding option and no BOM — the `encoding` Prolog flag's
    /// stream-side mirror. Until it is set, UTF-8; under the arity_compat
    /// flag one byte a character (ADR-040).</summary>
    public string DefaultEncodingName
    {
        get => _defaultEncodingName ?? (ArityCompat?.Invoke() == true ? "iso_latin_1" : "utf8");
        set => _defaultEncodingName = value;
    }
    private string? _defaultEncodingName;

    /// <summary>Default <c>eof_action</c> for streams opened without the
    /// option: <c>error</c>, so a read on a stream already past
    /// end-of-stream raises
    /// <c>permission_error(input, past_end_of_stream, S)</c>. ISO §7.10.2.11
    /// leaves the default to the implementation. The
    /// <c>arity_compat</c> flag flips this to <c>eof_code</c>: Arity has no
    /// exceptions, and its programs retry reads past eof expecting
    /// <c>end_of_file</c> forever. The standard streams are unaffected
    /// (user_input opens with <c>reset</c> regardless).</summary>
    public string DefaultEofAction { get; set; } = "error";

    /// <summary>Arity's <c>fileerrors</c> off: a file that cannot be opened,
    /// deleted or renamed fails the call where it would raise its error.</summary>
    public bool FileErrorsOff { get; set; }

    /// <summary>Arity's <c>syntaxerrors</c> off: a term that does not parse
    /// fails its read where it would raise, and a consult skips it without
    /// reporting it.</summary>
    public bool SyntaxErrorsOff { get; set; }

    /// <summary>Arity's error code, which <c>errcode/2</c> reads and sets: that
    /// of the most recent file or syntax error, 0 for none.</summary>
    public long ErrorCode { get; set; }

    // Arity/Prolog32's numbers for the errors ErrorCode records.
    public const int SyntaxErrorCode = 1;
    public const int FileNotFoundCode = 1001;
    public const int PathNotFoundCode = 1002;
    public const int AccessDeniedCode = 1004;

    /// <summary>Whether the arity_compat flag is on now. Read at each file
    /// error, as the flag is set by a query, a directive or a bundle.</summary>
    public System.Func<bool>? ArityCompat { get; set; }

    /// <summary>Records a file error's code; true when the call is to fail
    /// where it would raise: under fileerrors off, and under the arity_compat
    /// flag in any case, as Arity raises nothing. Fails without a word: a
    /// load of Arity does not report the file it did not find.</summary>
    public bool FileErrorFails(int code)
    {
        ErrorCode = code;
        return FileErrorsOff || ArityCompat?.Invoke() == true;
    }

    /// <summary>As <see cref="FileErrorFails(int)"/>, for a call that reports
    /// the error on user_error first when it fails under fileerrors on.</summary>
    public bool FileErrorFails(int code, string predicate, string path)
    {
        ErrorCode = code;
        if (FileErrorsOff) return true;
        if (ArityCompat?.Invoke() != true) return false;
        string reason = code switch
        {
            FileNotFoundCode => "file not found",
            PathNotFoundCode => "path not found",
            _ => "access denied",
        };
        try
        {
            UserError.Writer!.WriteLine($"file error: {predicate}: {reason}: {path}");
            UserError.Writer.Flush();
        }
        catch (System.Exception) { /* a sink that is gone must not turn the failure into a crash */ }
        return true;
    }

    /// <summary>Records a syntax error's code; true when the read is to fail
    /// where it would raise.</summary>
    public bool SyntaxErrorFails()
    {
        ErrorCode = SyntaxErrorCode;
        return SyntaxErrorsOff;
    }

    /// <summary>Under the arity_compat flag with syntaxerrors on, a read says
    /// on user_error which term it could not read and reads the next one:
    /// true then, with the report written.</summary>
    public bool SyntaxErrorReadsOn(string detail)
    {
        if (SyntaxErrorsOff || ArityCompat?.Invoke() != true) return false;
        ErrorCode = SyntaxErrorCode;
        try
        {
            UserError.Writer!.WriteLine("syntax error: " + detail);
            UserError.Writer.Flush();
        }
        catch (System.Exception) { /* a sink that is gone must not stop the read */ }
        return true;
    }

    /// <summary>As <see cref="SyntaxErrorFails"/>, for a term read from a
    /// text: under the arity_compat flag it fails whatever the setting, and
    /// says nothing.</summary>
    public bool SyntaxErrorInTextFails()
    {
        ErrorCode = SyntaxErrorCode;
        return SyntaxErrorsOff || ArityCompat?.Invoke() == true;
    }

    /// <summary>The code for a file that is not there: path not found when
    /// its directory is missing too.</summary>
    public static int MissingFileCode(string osPath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(osPath));
        return dir is null || Directory.Exists(dir) ? FileNotFoundCode : PathNotFoundCode;
    }

    /// <summary>The activation running a query now. A read that waits on a pipe or a
    /// socket does not know it otherwise, and it answers for cancellation and for the
    /// time limit.</summary>
    public Activation? Running { get; set; }

    private const int WaitStepMs = 50;

    /// <summary>Waits for an operation that may take as long as the other end wants, in
    /// steps, so that the running query can be cancelled or run out of time while it
    /// waits. A timeout of zero waits for as long as it takes, and one that passes raises
    /// <c>timeout_error(Operation)</c>. What the operation fails with arrives as
    /// <c>system_error</c>.</summary>
    public void Wait(System.Threading.Tasks.Task task, int timeoutMs = 0, string operation = "read")
    {
        long deadline = timeoutMs > 0 ? System.Environment.TickCount64 + timeoutMs : long.MaxValue;
        try
        {
            while (!task.Wait(WaitStepMs))
            {
                Running?.WaitSafePoint();
                if (System.Environment.TickCount64 >= deadline)
                    throw new PrologRuntimeException("timeout_error", operation);
            }
        }
        catch (AggregateException ex) when (ex.InnerException is not null)
        {
            throw new PrologRuntimeException("system_error", ex.InnerException.Message);
        }
    }

    public StreamHandle CurrentInput { get; private set; }
    public StreamHandle CurrentOutput { get; private set; }

    /// <summary>The terminal handle of <c>user_input</c>, the
    /// terminal-default reader. Always registered; its underlying
    /// reader is the host's (<see cref="SetUserInput"/>), or
    /// <see cref="System.Console.In"/> when it gave none. While
    /// <c>set_stream/2</c> has moved the alias to another stream, this
    /// handle has no alias.</summary>
    public StreamHandle UserInput { get; }

    /// <summary>The terminal handle of <c>user_output</c>, the
    /// terminal-default writer. Always registered; its underlying
    /// writer starts as the engine's <see cref="Activation.Out"/>. While
    /// <c>set_stream/2</c> has moved the alias to another stream, this
    /// handle has no alias.</summary>
    public StreamHandle UserOutput { get; }

    /// <summary>The terminal handle of <c>user_error</c>, the ISO
    /// standard-error writer (`write(user_error,
    /// …)` / `display(user_error, …)` are the conventional diagnostics
    /// channel). Always registered; writes to the host's error writer,
    /// <see cref="System.Console.Error"/> when it gave none. While
    /// <c>set_stream/2</c> has moved the alias to another stream, this
    /// handle has no alias.</summary>
    public StreamHandle UserError { get; }

    public StreamRegistry(TextWriter defaultOut, TextReader? defaultIn = null,
        TextWriter? defaultError = null)
    {
        ArgumentNullException.ThrowIfNull(defaultOut);

        // Wrapped in a PositionTrackingReader so user_input has a stream
        // position (the position(N) property; GNU and SWI report one for
        // stdin too). No newline translation: the console reader's chars
        // pass through exactly as before.
        UserInput = new StreamHandle(
            id: AllocateId(),
            reader: new PositionTrackingReader(
                defaultIn ?? HostInput(), translateNewlines: false)
            {
                ReadsHostInput = defaultIn is null
            },
            mode: "read", filename: null, alias: "user_input");
        // ISO §7.10.2.4: the standard streams report eof_action(reset)
        // (a tty read past eof may succeed again).
        UserInput.EofAction = "reset";
        Register(UserInput);

        UserOutput = new StreamHandle(
            id: AllocateId(), writer: defaultOut,
            // ISO §7.10.2.4: standard output has mode append.
            mode: "append", filename: null, alias: "user_output");
        Register(UserOutput);

        UserError = new StreamHandle(
            id: AllocateId(), writer: defaultError ?? System.Console.Error,
            mode: "append", filename: null, alias: "user_error");
        Register(UserError);

        CurrentInput = UserInput;
        CurrentOutput = UserOutput;
    }

    /// <summary>The engine name of a stream's encoding: the one it was opened with, or
    /// for a standard stream the one of what stands behind it, which a host or the console
    /// can change at any time. Null when there is none, as behind a reader of text that
    /// never was bytes.</summary>
    public string? EncodingOf(StreamHandle h)
    {
        if (h.EncodingName is string name) return name;
        try
        {
            System.Text.Encoding? encoding = null;
            if (ReferenceEquals(h, UserOutput) || ReferenceEquals(h, UserError))
                encoding = h.Writer?.Encoding;
            else if (ReferenceEquals(h, UserInput) && h.Reader is PositionTrackingReader reader)
                encoding = reader.Inner switch
                {
                    IEncodedReader known => known.Encoding,
                    StreamReader file => file.CurrentEncoding,
                    _ => reader.ReadsHostInput ? System.Console.InputEncoding : null,
                };
            return encoding is null ? null : TextEncodings.NameOf(encoding);
        }
        // A host with no console, or a writer that names no encoding.
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException
            or NotImplementedException or IOException)
        {
            return null;
        }
    }

    /// <summary>Makes <c>user_input</c> read from <paramref name="input"/>, or
    /// from the host's standard input when null, from its next read on. The
    /// handle stays the one the program holds, aliases and position
    /// included.</summary>
    public void SetUserInput(TextReader? input)
        => UserInput.Reader!.Rebind(input ?? HostInput(), readsHostInput: input is null);

    /// <summary>The host's standard input, or an empty reader when it has none.
    /// A browser-wasm host has no stdin at all: <c>Console.In</c> does not return
    /// an exhausted reader there, it throws — which would take down the first
    /// query of every program, since this registry is built during query setup.
    /// Reading <c>user_input</c> as immediate end-of-file is the honest answer,
    /// and it is what a redirected-from-/dev/null desktop run already does.</summary>
    private static TextReader HostInput()
    {
        try { return System.Console.In; }
        catch (PlatformNotSupportedException) { return TextReader.Null; }
    }

    private int AllocateId() => _nextId++;

    private void Register(StreamHandle h)
    {
        _byId[h.Id] = h;
        foreach (string alias in h.Aliases) _byAlias[alias] = h;
    }

    /// <summary>Registers a freshly-built handle, returning the same
    /// instance for chaining.</summary>
    public StreamHandle Add(StreamHandle h)
    {
        Register(h);
        return h;
    }

    /// <summary>Allocates a new id for a handle the caller is about
    /// to build. Use this rather than reaching into <c>_nextId</c>
    /// directly so registries stay consistent.</summary>
    public int NextId() => AllocateId();

    /// <summary>Removes a handle from the registry. Idempotent.
    /// Marks the handle <c>Closed</c> rather than disposing — the
    /// caller owns disposal of the underlying reader/writer.
    ///
    /// <para>Closing the current input or output moves that cursor back to
    /// <c>user_input</c> / <c>user_output</c> (ISO §8.11.6, and what GNU and
    /// SWI both do). Without it the cursor keeps naming a handle that is no
    /// longer registered, so the very next <c>current_output/1</c> hands the
    /// program a stream term that resolves to nothing — a dangling reference
    /// it can only discover by failing to use it. Done here rather than in
    /// each caller so no future one can forget.</para>
    ///
    /// <para>A standard alias the stream held goes back to its terminal handle,
    /// not to a stream that held it before: there is no stack of
    /// redirections. A cursor on the closed stream moves to the stream the
    /// standard alias names then.</para></summary>
    public void Remove(StreamHandle h)
    {
        h.Closed = true;
        _byId.Remove(h.Id);
        foreach (string alias in h.Aliases) _byAlias.Remove(alias);
        Reclaim("user_input", UserInput);
        Reclaim("user_output", UserOutput);
        Reclaim("user_error", UserError);
        if (ReferenceEquals(CurrentInput, h)) CurrentInput = _byAlias["user_input"];
        if (ReferenceEquals(CurrentOutput, h)) CurrentOutput = _byAlias["user_output"];
    }

    private void Reclaim(string alias, StreamHandle terminal)
    {
        if (_byAlias.ContainsKey(alias)) return;
        _byAlias[alias] = terminal;
        terminal.AddAlias(alias);
    }

    /// <summary>Makes <paramref name="alias"/> name <paramref name="h"/>,
    /// taking it from the stream it named before (<c>set_stream/2</c>'s
    /// <c>alias(A)</c>). The caller checks that a standard alias gets a
    /// stream of its direction.</summary>
    public void SetAlias(StreamHandle h, string alias)
    {
        if (_byAlias.TryGetValue(alias, out var holder))
        {
            if (ReferenceEquals(holder, h)) return;
            holder.RemoveAlias(alias);
        }
        _byAlias[alias] = h;
        h.AddAlias(alias);
    }

    /// <summary>Looks up a handle by its alias; returns null when
    /// none.</summary>
    public StreamHandle? GetByAlias(string alias) =>
        _byAlias.TryGetValue(alias, out var h) ? h : null;

    /// <summary>Looks up a handle by the id its stream-term carries
    /// (<c>'$stream'(Id)</c>); null once the stream is closed. Ids are
    /// allocated monotonically and never reused, so a stale id can never
    /// name a different stream — it just stops resolving.</summary>
    public StreamHandle? GetById(int id) =>
        _byId.TryGetValue(id, out var h) ? h : null;

    /// <summary>True iff <paramref name="alias"/> is already taken —
    /// used by <c>open/4</c> to enforce ISO uniqueness.</summary>
    public bool IsAliasTaken(string alias) => _byAlias.ContainsKey(alias);

    /// <summary>Snapshot of every live handle, ordered by id. Used
    /// by <c>current_stream/3</c> and <c>stream_property/2</c>.</summary>
    public IEnumerable<StreamHandle> All() =>
        _byId.Values.OrderBy(h => h.Id);

    public void SetCurrentInput(StreamHandle h)
    {
        if (!h.IsReader)
            throw new PrologRuntimeException("permission_error", "input,stream") { Origin = ErrorOrigin.Engine };
        CurrentInput = h;
    }

    public void SetCurrentOutput(StreamHandle h)
    {
        if (!h.IsWriter)
            throw new PrologRuntimeException("permission_error", "output,stream") { Origin = ErrorOrigin.Engine };
        CurrentOutput = h;
    }
}
