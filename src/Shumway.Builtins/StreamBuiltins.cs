using System.IO;
using Shumway.Core;

namespace Shumway.Builtins;

/// <summary>
/// File and terminal text streams, backed by the per-engine
/// <see cref="StreamRegistry"/>. The stream-term is the ordinary ground
/// compound <c>'$stream'(Id)</c> (the same shape GNU Prolog uses), whose
/// argument is the registry id; the conventional atom <c>user_input</c> /
/// <c>user_output</c> and any user-defined alias also resolve to a
/// registered handle.
/// </summary>
public static class StreamBuiltins
{
    /// <summary>The stream-term's functor name. A stream-term is an
    /// ordinary ground term on purpose: it must survive everything a term
    /// survives — <c>copy_term/2</c>, <c>findall/3</c>, and above all
    /// <c>assertz/1</c> followed by a later <c>clause</c>/<c>retract</c>,
    /// across queries. A managed handle inside a cell cannot (the payload
    /// side table is per-activation), and a foreign-cell stream-term used
    /// to lose its identity when the clause was compiled to bytecode.</summary>
    public const string StreamFunctor = "$stream";

    // ---------- Stream-arg resolution ----------

    /// <summary>Builds the stream-term for <paramref name="h"/> —
    /// <c>'$stream'(Id)</c> on the heap.</summary>
    public static Cell MakeStreamTerm(Activation engine, StreamHandle h)
    {
        int fid = FunctorTable.Intern(
            AtomTable.Intern(StreamFunctor, permanent: true).Id, 1);
        int idx = engine.AllocateHeap(2);
        engine.SetHeap(idx, Cell.Functor(fid));
        engine.SetHeap(idx + 1, Cell.Int(h.Id));
        return Cell.Str(idx);
    }

    /// <summary>Resolves a stream argument cell to its
    /// <see cref="StreamHandle"/>. Accepts the stream-term
    /// <c>'$stream'(Id)</c> or an atom matching a registered alias.
    /// Throws ISO-shaped errors for the failure modes ISO §8.11
    /// specifies, matching what GNU Prolog and SWI both raise.</summary>
    public static StreamHandle ResolveStream(Activation engine, Cell cell)
    {
        Cell d = Resolve(engine, cell);
        if (d.Tag == Tag.Ref)
            throw new PrologRuntimeException("instantiation_error");

        StreamRegistry registry = engine.Streams
            ?? throw new InvalidOperationException("Activation has no stream registry.");

        if (TryReadStreamId(engine, d, out int id))
        {
            // Well-formed stream-term: a closed / unknown id is
            // existence_error(stream, Culprit) — ISO §8.11, and what GNU
            // and SWI both raise for '$stream'(999).
            var h = registry.GetById(id);
            if (h is null || h.Closed)
                throw new PrologRuntimeException(
                    "existence_error", "stream", engine, d);
            return h;
        }
        if (d.Tag == Tag.Atom)
        {
            string name = AtomTable.GetById(d.AsAtomId)?.Name ?? "";
            var h = registry.GetByAlias(name);
            if (h is null || h.Closed)
                throw new PrologRuntimeException(
                    "existence_error", "stream", engine, d);
            return h;
        }
        // Still open, and every stream-term is an instance of it.
        if (IsPartialStreamTerm(engine, d))
            throw new PrologRuntimeException("instantiation_error");
        // Arity's handles of the standard streams: 0 the input and 1 the
        // output as see/1 and tell/1 have them now, 2 the errors.
        if (d.Tag == Tag.Int && d.AsInt is >= 0 and <= 2 && registry.ArityCompat?.Invoke() == true
            && (d.AsInt switch
                {
                    0 => registry.CurrentInput,
                    1 => registry.CurrentOutput,
                    _ => registry.GetByAlias("user_error"),
                }) is { Closed: false } standard)
            return standard;
        // Neither a stream-term nor an alias, and no instance of it could be
        // one: ISO 8.11 domain_error (`stream_or_alias` names a domain, not a
        // type).
        throw new PrologRuntimeException(
            "domain_error", "stream_or_alias", engine, d);
    }

    /// <summary>True when <paramref name="d"/> is the stream-term
    /// <c>'$stream'(Id)</c> with an integer id — a malformed
    /// <c>'$stream'(foo)</c> or <c>'$stream'(1,2)</c> is not a stream-term
    /// and falls through to the domain error.</summary>
    private static bool TryReadStreamId(Activation engine, Cell d, out int id)
    {
        id = 0;
        if (d.Tag != Tag.Str) return false;
        int fIdx = d.AsHeapIndex;
        var (atomId, arity) = FunctorTable.Lookup(engine.GetHeap(fIdx).AsFunctorId);
        if (arity != 1) return false;
        if ((AtomTable.GetById(atomId)?.Name ?? "") != StreamFunctor) return false;
        Cell arg = Resolve(engine, engine.GetHeap(fIdx + 1));
        if (arg.Tag != Tag.Int) return false;
        long v = arg.AsInt;
        if (v < 0 || v > int.MaxValue) return false;
        id = (int)v;
        return true;
    }

    /// <summary>True when <paramref name="d"/> has the stream-term shape with
    /// an unbound id. It is not a stream-term yet, but every stream-term is an
    /// instance of it, so what is wrong with it is the missing information and
    /// not the domain: an instantiation_error can be made good by binding it,
    /// a domain error says nothing ever could (stc#72).</summary>
    private static bool IsPartialStreamTerm(Activation engine, Cell d)
    {
        if (d.Tag != Tag.Str) return false;
        int fIdx = d.AsHeapIndex;
        var (atomId, arity) = FunctorTable.Lookup(engine.GetHeap(fIdx).AsFunctorId);
        if (arity != 1) return false;
        if ((AtomTable.GetById(atomId)?.Name ?? "") != StreamFunctor) return false;
        return Resolve(engine, engine.GetHeap(fIdx + 1)).Tag is Tag.Ref or Tag.AttVar;
    }

    /// <summary>True when <paramref name="cell"/> resolves to an open
    /// stream — the <c>is_stream/1</c> test, which never throws.</summary>
    public static bool IsOpenStream(Activation engine, Cell cell)
    {
        Cell d = Resolve(engine, cell);
        var registry = engine.Streams;
        if (registry is null) return false;
        if (TryReadStreamId(engine, d, out int id))
        {
            var h = registry.GetById(id);
            return h is not null && !h.Closed;
        }
        if (d.Tag == Tag.Atom)
        {
            var h = registry.GetByAlias(AtomTable.GetById(d.AsAtomId)?.Name ?? "");
            return h is not null && !h.Closed;
        }
        return false;
    }

    /// <summary>§8.11.5.3.e/f: the source/sink must be an atom (or the
    /// chars-list / PSTR spellings SourceSinkText accepts). A compound is
    /// domain_error(source_sink, S); a number is type_error(atom, S).</summary>
    private static void ValidateSourceSink(Activation engine, Cell pathCell)
    {
        switch (pathCell.Tag)
        {
            case Tag.Atom:
            case Tag.Lis:
            case Tag.Pstr:
                return;
            case Tag.Str:
                throw new PrologRuntimeException(
                    "domain_error", "source_sink", engine, pathCell);
            default:
                throw new PrologRuntimeException("type_error", "atom", engine, pathCell);
        }
    }

    private static StreamHandle ResolveReader(Activation engine, Cell cell)
    {
        var h = ResolveStream(engine, cell);
        if (!h.IsReader) throw Refused(engine, h, streamReg: 0, "input,stream");
        return h;
    }

    /// <summary>The reader of the stream a text input predicate takes: the one
    /// register <paramref name="streamReg"/> names, or the current one when it
    /// is negative. An output stream and a binary one are permission
    /// errors.</summary>
    public static PositionTrackingReader TextInput(Activation engine, int streamReg)
        => TextReaderOf(engine, streamReg < 0 ? CurrentInputOf(engine)
            : ResolveStream(engine, engine.GetRegister(streamReg)), streamReg);

    /// <summary>As <see cref="TextInput"/>, for the output predicates.</summary>
    public static TextWriter TextOutput(Activation engine, int streamReg)
        => TextWriterOf(engine, streamReg < 0 ? CurrentOutputOf(engine)
            : ResolveStream(engine, engine.GetRegister(streamReg)), streamReg);

    private static PositionTrackingReader TextReaderOf(Activation engine, StreamHandle h, int streamReg)
        => h.Reader ?? throw Refused(engine, h, streamReg, h.IsReader ? "input,binary_stream" : "input,stream");

    private static TextWriter TextWriterOf(Activation engine, StreamHandle h, int streamReg)
        => h.Writer ?? throw Refused(engine, h, streamReg, h.IsWriter ? "output,binary_stream" : "output,stream");

    private static StreamHandle CurrentInputOf(Activation engine) => engine.Streams?.CurrentInput
        ?? throw new InvalidOperationException("Activation has no stream registry.");

    private static StreamHandle CurrentOutputOf(Activation engine) => engine.Streams?.CurrentOutput
        ?? throw new InvalidOperationException("Activation has no stream registry.");

    // The culprit is the stream-or-alias argument as written (§8.12.1.3.d
    // wants user_output, not a variable), the stream when the call names none.
    private static PrologRuntimeException Refused(Activation engine, StreamHandle h, int streamReg, string what)
        => new("permission_error", what, engine, streamReg >= 0
            ? Resolve(engine, engine.GetRegister(streamReg))
            : MakeStreamTerm(engine, h));

    /// <summary>Opens a file for text I/O with <c>FileShare.ReadWrite</c>. No
    /// other Prolog locks the files it opens, and programs that reopen a file
    /// they already hold open are ordinary — the .NET convenience
    /// constructors would fail them with a sharing violation.</summary>
    private static Stream SharedFileStream(string path, FileMode fm, FileAccess fa)
        => HostFileStream.Open(path, fm, fa, FileShare.ReadWrite);

    private static StreamWriter SharedWriter(
        string path, bool append, string encodingName, bool writeBom)
    {
        var fs = SharedFileStream(
            path, append ? FileMode.Append : FileMode.Create, FileAccess.Write);
        StreamWriter w = TextWriterOver(fs, encodingName);
        // Our encoding instances never carry a preamble — the mark is
        // written by hand, in the stream's encoding.
        if (writeBom) w.Write('\uFEFF');
        return w;
    }

    /// <summary>A text writer in the encoding, which raises for what a narrow one cannot hold.</summary>
    public static StreamWriter TextWriterOver(Stream stream, string encodingName, bool leaveOpen = false, int chars = 1024)
    {
        System.Text.Encoding enc = TextEncodings.ByName(encodingName)!;
        StreamWriter w = encodingName switch
        {
            "iso_latin_1" => new NarrowStreamWriter(stream, enc, '\u00FF', leaveOpen, chars),
            "ascii" => new NarrowStreamWriter(stream, enc, '\u007F', leaveOpen, chars),
            "cp1252" => new NarrowStreamWriter(stream, enc, '\u007F', leaveOpen, chars),
            _ => new StreamWriter(stream, enc, chars, leaveOpen),
        };
        w.NewLine = "\n";
        return w;
    }

    /// <summary>Registers a stream over a pipe or a socket. Binary with
    /// <paramref name="binary"/>; otherwise text, and in the default encoding it never
    /// raises on what it reads, since nobody can know what the other end sends. Naming
    /// an encoding asserts it, and then what does not fit it is an error.</summary>
    /// <param name="registry">Where the stream goes, and what its waits answer to.</param>
    /// <param name="connection">The pipe or socket.</param>
    /// <param name="mode"><c>read</c>, <c>write</c> or <c>readwrite</c>.</param>
    /// <param name="binary">Whether it is a byte stream.</param>
    /// <param name="encodingName">The engine name of the encoding asked for, if any.</param>
    /// <param name="alias">The alias asked for, if any.</param>
    /// <param name="eofAction">The end of stream action asked for, if any.</param>
    /// <param name="translateNewlines">Whether CR-LF reads as a newline (ADR-045).</param>
    // What a live stream's writer holds on top of the stream's own buffer. The least it takes.
    private const int LiveWriterChars = 128;

    public static StreamHandle OpenLiveStream(
        StreamRegistry registry, Stream connection, string mode, bool binary,
        string? encodingName, string? alias, string? eofAction, bool translateNewlines,
        int bufferSize = LiveStream.DefaultBufferSize, bool asynchronous = false)
    {
        var live = new LiveStream(connection, registry, bufferSize, asynchronous);
        bool reads = mode is "read" or "readwrite", writes = mode is "write" or "readwrite";
        int id = registry.NextId();
        StreamHandle handle;
        if (binary)
        {
            handle = new StreamHandle(id, live, mode, alias: alias) { BlocksOnRead = true };
        }
        else
        {
            string effective = encodingName ?? registry.DefaultEncodingName;
            PositionTrackingReader? reader = reads
                ? new PositionTrackingReader(
                    new StrictTextReader(live, effective, tolerant: encodingName is null), translateNewlines)
                : null;
            StreamWriter? writer = writes ? TextWriterOver(live, effective, chars: LiveWriterChars) : null;
            if (writer is not null)
            {
                // AutoFlush flushes the stream below too, so it cannot be how text reaches it.
                if (bufferSize == 0) writer.AutoFlush = true;
                if (reads) live.BeforeWait = writer.Flush;
            }
            handle = reader is not null && writer is not null
                ? new StreamHandle(id, reader, writer, mode, alias: alias) { BlocksOnRead = true }
                : reader is not null
                    ? new StreamHandle(id, reader, mode, alias: alias) { BlocksOnRead = true }
                    : new StreamHandle(id, writer!, mode, alias: alias) { BlocksOnRead = true };
            handle.EncodingName = effective;
            handle.NamedEncoding = encodingName;
        }
        handle.LiveConnection = live;
        handle.EofAction = eofAction ?? registry.DefaultEofAction;
        registry.Add(handle);
        return handle;
    }

    /// <summary>A writer for a text file written whole, with no stream behind it, under
    /// the rule for <c>write</c> mode with no bom/1.</summary>
    public static StreamWriter WholeFileWriter(string path, string encodingName)
        => SharedWriter(path, append: false, encodingName,
            TextEncodings.LeavesByteOrderToMark(encodingName));

    /// <summary>Opens a text stream to write or append, in the encoding given or
    /// else the default one. Writing puts a byte order mark first when bom(true)
    /// asks for one, or with no bom/1 when the encoding leaves the byte order to it.
    /// Appending never does, and an encoding with no mark ignores bom/1.</summary>
    public static StreamHandle OpenTextWriter(
        int id, string path, string? alias, string mode,
        string? encodingName, bool? bomOpt, string defaultEncoding, string? osPath = null)
    {
        string effective = encodingName ?? defaultEncoding;
        bool writeBom = mode == "write" && TextEncodings.IsUnicode(effective)
            && (bomOpt ?? TextEncodings.LeavesByteOrderToMark(effective));
        return new StreamHandle(id,
            SharedWriter(osPath ?? path, mode == "append", effective, writeBom), mode, path, alias)
        {
            EncodingName = effective,
            HadBom = writeBom,
        };
    }

    /// <summary>Opens a text read stream: BOM detection (default on, and a
    /// found BOM takes precedence over the encoding option), else the
    /// requested encoding, else the default one. An ill-formed sequence raises
    /// representation_error(character) instead of decoding to U+FFFD.
    /// bom(false) delivers a leading U+FEFF as data.</summary>
    public static StreamHandle OpenTextReader(
        int id, string path, string? alias, string? encodingName, bool? bomOpt,
        string defaultEncoding, string? osPath = null)
    {
        var fs = SharedFileStream(osPath ?? path, FileMode.Open, FileAccess.Read);
        string effective = encodingName ?? defaultEncoding;
        bool hadBom = false;
        if (bomOpt != false)
        {
            // byte[] + offset overload: net48 has no Stream.Read(Span).
            byte[] head = new byte[4];
            int got = fs.Read(head, 0, 4);
            var (bomName, bomLen) = TextEncodings.SniffBom(head, got);
            if (bomName is not null)
            {
                effective = bomName;
                hadBom = true;
                fs.Position = bomLen;
            }
            else
            {
                fs.Position = 0;
            }
        }
        return new StreamHandle(id, new StrictTextReader(fs, effective), "read", path, alias)
        {
            EncodingName = effective,
            HadBom = hadBom,
        };
    }

    private static StreamHandle ResolveWriter(Activation engine, Cell cell)
    {
        var h = ResolveStream(engine, cell);
        if (!h.IsWriter) throw Refused(engine, h, streamReg: 0, "output,stream");
        return h;
    }

    // ---------- open/3, close/1 ----------

    public static bool Open(Activation engine)
    {
        if (ArityAccess(engine) is string access) return OpenInArityOrder(engine, access);
        Cell pathCell = Resolve(engine, engine.GetRegister(0));
        Cell modeCell = Resolve(engine, engine.GetRegister(1));
        if (pathCell.Tag == Tag.Ref || modeCell.Tag == Tag.Ref)
            throw new PrologRuntimeException("instantiation_error");
        ValidateSourceSink(engine, pathCell);
        if (modeCell.Tag != Tag.Atom)
            throw new PrologRuntimeException("type_error", "atom", engine, modeCell);
        // §8.11.5.3: the Stream argument must be unbound.
        Cell streamOut = Resolve(engine, engine.GetRegister(2));
        if (streamOut.Tag is not (Tag.Ref or Tag.AttVar))
            throw new PrologRuntimeException(
                "uninstantiation_error", "", engine, streamOut);

        string path = SourceSinkText(engine, pathCell);
        string mode = AtomTable.GetById(modeCell.AsAtomId)?.Name ?? "";
        if (mode is not ("read" or "write" or "append"))
            throw new PrologRuntimeException("domain_error", "io_mode", engine, modeCell);

        StreamRegistry registry = engine.Streams
            ?? throw new InvalidOperationException("Activation has no stream registry.");

        int id = registry.NextId();
        StreamHandle? handle = OpenOrFileError(engine, registry, pathCell, path, () =>
            IsWindowsNullDevice(path)
                ? NullDeviceHandle(id, mode, path, alias: null, registry.DefaultEncodingName)
                : mode == "read"
                    ? OpenTextReader(id, path, alias: null, encodingName: null, bomOpt: null,
                        registry.DefaultEncodingName, engine.OsPath(path, FileUse.Read))
                    : OpenTextWriter(id, path, alias: null, mode, encodingName: null, bomOpt: null,
                        registry.DefaultEncodingName, engine.OsPath(path, FileUse.Write)));
        if (handle is null) return false;

        // open/3 = open/4 with an empty options list: the eof_action
        // default (error; arity_compat eof_code) applies here too.
        handle.EofAction = registry.DefaultEofAction;
        registry.Add(handle);
        return engine.UnifyRegisterWithCell(2, MakeStreamTerm(engine, handle));
    }

    /// <summary>Runs <paramref name="open"/>; a file it cannot open is an existence
    /// or a permission error, or the failure of the call that
    /// <see cref="StreamRegistry.FileErrorFails"/> makes of it (null).</summary>
    private static StreamHandle? OpenOrFileError(Activation engine, StreamRegistry registry,
        Cell pathCell, string path, Func<StreamHandle> open)
    {
        try
        {
            return open();
        }
        catch (FileNotFoundException)
        {
            if (registry.FileErrorFails(StreamRegistry.FileNotFoundCode, "open/3", path)) return null;
            throw new PrologRuntimeException("existence_error", "source_sink", engine, pathCell);
        }
        catch (DirectoryNotFoundException)
        {
            if (registry.FileErrorFails(StreamRegistry.PathNotFoundCode, "open/3", path)) return null;
            throw new PrologRuntimeException("existence_error", "source_sink", engine, pathCell);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // §8.11.5.3: a source/sink that exists and cannot be opened is a
            // permission error, whatever the host's reason (a directory, a
            // read-only file or file system, a file another handle holds).
            if (registry.FileErrorFails(StreamRegistry.AccessDeniedCode, "open/3", path)) return null;
            throw new PrologRuntimeException("permission_error", "open,source_sink",
                                             engine, pathCell);
        }
    }

    /// <summary>The access of Arity's <c>open(-Handle, +File, +Access)</c>, which
    /// the arity_compat flag alone admits (ADR-040, Arity amendment): <c>r</c>,
    /// <c>w</c>, <c>a</c>, <c>rw</c> or <c>ra</c>. Null for any other call, which
    /// is ISO's.</summary>
    private static string? ArityAccess(Activation engine)
    {
        if (engine.Streams?.ArityCompat?.Invoke() != true) return null;
        Cell access = Resolve(engine, engine.GetRegister(2));
        if (access.Tag != Tag.Atom) return null;
        string? name = AtomTable.GetById(access.AsAtomId)?.Name;
        return name is "r" or "w" or "a" or "rw" or "ra" ? name : null;
    }

    /// <summary>Arity's <c>open/3</c>: the file exists. <c>w</c> writes over it
    /// from its start and <c>a</c> at its end; <c>rw</c> and <c>ra</c> read and
    /// write it through one pointer, <c>ra</c> writing at its end.</summary>
    private static bool OpenInArityOrder(Activation engine, string access)
    {
        Cell pathCell = Resolve(engine, engine.GetRegister(1));
        string path = SourceSinkText(engine, pathCell);
        StreamRegistry registry = engine.Streams!;
        string encoding = registry.DefaultEncodingName;
        int id = registry.NextId();
        StreamHandle? handle = OpenOrFileError(engine, registry, pathCell, path, () =>
        {
            string osPath = engine.OsPath(path, access is "w" or "a" ? FileUse.Write : FileUse.Read);
            if (access is "rw" or "ra") engine.OsPath(path, FileUse.Write);
            // Arity reads a file as its bytes: a byte order mark is no mark.
            if (access == "r")
                return OpenTextReader(id, path, alias: null, encodingName: null, bomOpt: false,
                    encoding, osPath);
            if (access is "w" or "a")
            {
                Stream file = SharedFileStream(osPath, FileMode.Open, FileAccess.Write);
                if (access == "a") file.Seek(0, SeekOrigin.End);
                return new StreamHandle(id, TextWriterOver(file, encoding),
                    access == "a" ? "append" : "write", path)
                { EncodingName = encoding, HadBom = false };
            }
            Stream both = SharedFileStream(osPath, FileMode.Open, FileAccess.ReadWrite);
            var writer = new SharedPointerWriter(
                TextWriterOver(both, encoding, leaveOpen: true), both, atEnd: access == "ra");
            return new StreamHandle(id, new StrictTextReader(both, encoding), writer, "readwrite", path)
            { EncodingName = encoding, HadBom = false };
        });
        if (handle is null) return false;
        handle.EofAction = registry.DefaultEofAction;
        registry.Add(handle);
        return engine.UnifyRegisterWithCell(0, MakeStreamTerm(engine, handle));
    }

    /// <summary>The source-sink argument's text: an atom as always, or —
    /// Scryer-compat, where text is a chars list — a proper list of one-char
    /// atoms (a PSTR included). Anything else keeps the ISO
    /// type_error(atom).</summary>
    internal static string SourceSinkText(Activation engine, Cell pathCell)
    {
        if (pathCell.Tag == Tag.Atom)
            return AtomTable.GetById(pathCell.AsAtomId)?.Name ?? "";
        if (pathCell.Tag == Tag.Pstr)
        {
            string s = engine.ReadPstrChain(pathCell, out Cell tail);
            tail = Resolve(engine, tail);
            if (tail.Tag == Tag.Atom && tail.AsAtomId == AtomTable.EmptyListId)
                return s;
        }
        else if (Activation.IsListLike(pathCell))
        {
            var sb = new System.Text.StringBuilder();
            Cell cur = pathCell;
            int steps = 0, cap = engine.HeapTop + 1;
            while (ListCursor.TryUncons(engine, cur, out Cell rawHead, out Cell pTail))
            {
                if (++steps > cap) break;   // cyclic — fall to the type error
                Cell head = Resolve(engine, rawHead);
                if (head.Tag != Tag.Atom) break;
                string? c = AtomTable.GetById(head.AsAtomId)?.Name;
                if (c is null || !Utf16Text.IsOneCodePoint(c)) break;
                sb.Append(c);
                cur = ListCursor.Resolve(engine, pTail);
            }
            if (cur.Tag == Tag.Atom && cur.AsAtomId == AtomTable.EmptyListId)
                return sb.ToString();
        }
        throw new PrologRuntimeException("type_error", "atom", engine, pathCell);
    }

    /// <summary><c>open(+File, +Mode, -Stream, +Options)</c> — ISO §8.11.5.
    /// The four-argument form takes an options list, recognising
    /// <c>alias(Name)</c> (registers the stream under a user-chosen
    /// atom), <c>type(text|binary)</c> (binary opens a raw byte
    /// stream for the §8.13 byte I/O builtins),
    /// <c>encoding(Name)</c> (any name of a text encoding; default UTF-8),
    /// <c>bom(Boolean)</c> and
    /// <c>eof_action(error|eof_code|reset)</c> (what a read past the end
    /// does; default <c>StreamRegistry.DefaultEofAction</c>). Any other option
    /// raises <c>domain_error(stream_option, _)</c>.
    /// </summary>
    public static bool OpenWithOptions(Activation engine)
    {
        Cell pathCell = Resolve(engine, engine.GetRegister(0));
        Cell modeCell = Resolve(engine, engine.GetRegister(1));
        Cell optsCell = Resolve(engine, engine.GetRegister(3));
        if (pathCell.Tag == Tag.Ref || modeCell.Tag == Tag.Ref || optsCell.Tag == Tag.Ref)
            throw new PrologRuntimeException("instantiation_error");
        ValidateSourceSink(engine, pathCell);
        if (modeCell.Tag != Tag.Atom)
            throw new PrologRuntimeException("type_error", "atom", engine, modeCell);
        // §8.11.5.3: the Stream argument must be unbound.
        Cell streamOut = Resolve(engine, engine.GetRegister(2));
        if (streamOut.Tag is not (Tag.Ref or Tag.AttVar))
            throw new PrologRuntimeException(
                "uninstantiation_error", "", engine, streamOut);

        string path = SourceSinkText(engine, pathCell);
        string mode = AtomTable.GetById(modeCell.AsAtomId)?.Name ?? "";
        if (mode is not ("read" or "write" or "append"))
            throw new PrologRuntimeException("domain_error", "io_mode", engine, modeCell);

        // Parse the options list. Each option is a 1-arg compound;
        // anything else is a stream_option domain error.
        string? alias = null;
        // Default eof_action(error), eof_code under arity_compat
        // (see StreamRegistry.DefaultEofAction).
        string eofAction = engine.Streams?.DefaultEofAction ?? "error";
        bool repositionable = true;
        bool binary = false;
        string? encodingName = null;
        bool? bomOpt = null;
        Cell cur = optsCell;
        var guard = new SpineGuard(cur);
        while (cur.Tag == Tag.Lis)
        {
            Cell head = Resolve(engine, engine.GetHeap(cur.AsHeapIndex));
            if (head.Tag == Tag.Ref)
                throw new PrologRuntimeException("instantiation_error");
            if (head.Tag != Tag.Str)
                throw new PrologRuntimeException(
                    "domain_error", "stream_option", engine, head);

            int functorIdx = head.AsHeapIndex;
            int functorId = engine.GetHeap(functorIdx).AsFunctorId;
            var (optAtomId, optArity) = FunctorTable.Lookup(functorId);
            string optName = AtomTable.GetById(optAtomId)?.Name ?? "";
            if (optArity != 1)
                throw new PrologRuntimeException(
                            "domain_error", "stream_option", engine, head);

            Cell argCell = Resolve(engine, engine.GetHeap(functorIdx + 1));
            switch (optName)
            {
                case "alias":
                    if (argCell.Tag == Tag.Ref)
                        throw new PrologRuntimeException("instantiation_error");
                    // ISO §8.11.5.3: alias(A) with A not an atom makes the whole
                    // option invalid → domain_error(stream_option, alias(A))
                    // (GNU + Neumerkel agree), not type_error(atom) — consistent
                    // with the type(...) case below.
                    if (argCell.Tag != Tag.Atom)
                        throw new PrologRuntimeException(
                            "domain_error", "stream_option", engine, head);
                    alias = AtomTable.GetById(argCell.AsAtomId)?.Name ?? "";
                    break;
                case "type":
                    if (argCell.Tag == Tag.Ref)
                        throw new PrologRuntimeException("instantiation_error");
                    if (argCell.Tag != Tag.Atom)
                        throw new PrologRuntimeException(
                            "domain_error", "stream_option", engine, head);
                    string typeName = AtomTable.GetById(argCell.AsAtomId)?.Name ?? "";
                    // A repeated option: the last one wins.
                    if (typeName is "binary" or "text") binary = typeName == "binary";
                    else
                        throw new PrologRuntimeException(
                            "domain_error", "stream_option", engine, head);
                    break;
                case "encoding":
                    // Any name of an encoding; default UTF-8. iso_latin_1 maps
                    // bytes 0x80–0xFF to the same code points (Latin-1 is the
                    // first 256 of Unicode), so reading a Latin-1 file with
                    // it is byte-value-faithful.
                    if (argCell.Tag == Tag.Ref)
                        throw new PrologRuntimeException("instantiation_error");
                    if (argCell.Tag != Tag.Atom)
                        throw new PrologRuntimeException(
                            "domain_error", "stream_option", engine, head);
                    string encName = AtomTable.GetById(argCell.AsAtomId)?.Name ?? "";
                    encodingName = TextEncodings.NameToEngineName(encName)
                        ?? throw new PrologRuntimeException(
                            "domain_error", "stream_option", engine, head);
                    break;
                case "bom":
                    // bom(false) on read disables BOM detection (a leading
                    // U+FEFF is then data). See OpenTextWriter for writing.
                    if (argCell.Tag == Tag.Ref)
                        throw new PrologRuntimeException("instantiation_error");
                    if (argCell.Tag != Tag.Atom
                        || AtomTable.GetById(argCell.AsAtomId)?.Name
                            is not ("true" or "false"))
                        throw new PrologRuntimeException(
                            "domain_error", "stream_option", engine, head);
                    bomOpt = AtomTable.GetById(argCell.AsAtomId)?.Name == "true";
                    break;
                case "eof_action":
                    if (argCell.Tag == Tag.Ref)
                        throw new PrologRuntimeException("instantiation_error");
                    if (argCell.Tag != Tag.Atom)
                        throw new PrologRuntimeException(
                            "domain_error", "stream_option", engine, head);
                    eofAction = AtomTable.GetById(argCell.AsAtomId)?.Name ?? "";
                    if (eofAction is not ("error" or "eof_code" or "reset"))
                        throw new PrologRuntimeException(
                            "domain_error", "stream_option", engine, head);
                    break;
                case "reposition":
                    // Recognised; SeekablePosition is implicit on
                    // file streams — no plumbing needed yet, but the
                    // value is still validated (§8.11.5.4).
                    if (argCell.Tag == Tag.Ref)
                        throw new PrologRuntimeException("instantiation_error");
                    if (argCell.Tag != Tag.Atom
                        || AtomTable.GetById(argCell.AsAtomId)?.Name
                            is not ("true" or "false"))
                        throw new PrologRuntimeException(
                            "domain_error", "stream_option", engine, head);
                    repositionable =
                        AtomTable.GetById(argCell.AsAtomId)?.Name == "true";
                    break;
                default:
                    throw new PrologRuntimeException(
                        "domain_error", "stream_option", engine, head);
            }
            cur = Resolve(engine, engine.GetHeap(cur.AsHeapIndex + 1));
            if (guard.Loops(cur)) throw ListCursor.CyclicList(engine, optsCell);
        }
        if (cur.Tag == Tag.Ref)
            throw new PrologRuntimeException("instantiation_error");
        if (cur.Tag != Tag.Atom || cur.AsAtomId != AtomTable.EmptyListId)
            throw new PrologRuntimeException("type_error", "list",
                engine, Resolve(engine, engine.GetRegister(3)));

        StreamRegistry registry = engine.Streams
            ?? throw new InvalidOperationException("Activation has no stream registry.");

        // ISO permission_error(open, source_sink, alias(_)) when the
        // requested alias is already taken.
        if (alias is not null && registry.IsAliasTaken(alias))
        {
            // Culprit is the option term alias(A) (§8.11.5.3.j).
            int aliasFid = FunctorTable.Intern(
                AtomTable.Intern("alias", permanent: true).Id, 1);
            int ab = engine.AllocateHeap(2);
            engine.SetHeap(ab, Cell.Functor(aliasFid));
            engine.SetHeap(ab + 1, Cell.Atom(AtomTable.Intern(alias, permanent: true).Id));
            throw new PrologRuntimeException("permission_error", "open,source_sink",
                engine, Cell.Str(ab));
        }

        int id = registry.NextId();
        StreamHandle handle;
        try
        {
            if (IsWindowsNullDevice(path))
            {
                handle = binary
                    ? new StreamHandle(id, Stream.Null, mode, path, alias)
                    : NullDeviceHandle(id, mode, path, alias, encodingName ?? registry.DefaultEncodingName);
            }
            else if (binary)
            {
                // Binary streams open the file as a raw FileStream;
                // ISO §8.13's byte I/O builtins read / write through
                // StreamHandle.BinaryStream.
                FileMode fm = mode switch
                {
                    "write"  => FileMode.Create,
                    "append" => FileMode.Append,
                    "read"   => FileMode.Open,
                    _ => throw new PrologRuntimeException(
                        "domain_error", "io_mode", engine, modeCell),
                };
                FileAccess fa = mode == "read" ? FileAccess.Read : FileAccess.Write;
                handle = new StreamHandle(id, SharedFileStream(engine.OsPath(path,
                        mode == "read" ? FileUse.Read : FileUse.Write), fm, fa),
                    mode, path, alias);
            }
            else if (mode == "read")
            {
                handle = OpenTextReader(id, path, alias, encodingName, bomOpt,
                    registry.DefaultEncodingName, engine.OsPath(path, FileUse.Read));
            }
            else
            {
                handle = OpenTextWriter(id, path, alias, mode, encodingName, bomOpt,
                    registry.DefaultEncodingName, engine.OsPath(path, FileUse.Write));
            }
        }
        catch (FileNotFoundException)
        {
            if (registry.FileErrorFails(StreamRegistry.FileNotFoundCode, "open/4", path)) return false;
            throw new PrologRuntimeException("existence_error", "source_sink", engine, pathCell);
        }
        catch (DirectoryNotFoundException)
        {
            if (registry.FileErrorFails(StreamRegistry.PathNotFoundCode, "open/4", path)) return false;
            throw new PrologRuntimeException("existence_error", "source_sink", engine, pathCell);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // §8.11.5.3: a source/sink that exists and cannot be opened is a
            // permission error, whatever the host's reason (a directory, a
            // read-only file or file system, a file another handle holds).
            if (registry.FileErrorFails(StreamRegistry.AccessDeniedCode, "open/4", path)) return false;
            throw new PrologRuntimeException("permission_error", "open,source_sink",
                                             engine, pathCell);
        }

        handle.EofAction = eofAction;
        handle.Repositionable = repositionable;
        registry.Add(handle);
        return engine.UnifyRegisterWithCell(2, MakeStreamTerm(engine, handle));
    }

    /// <summary>.NET's FileStream refuses device paths, but portable Prolog
    /// opens the platform null device by name (Logtalk os::null_device_path).
    /// "nul"/"nul:" on Windows map to <see cref="Stream.Null"/>; /dev/null
    /// opens natively on Unix so no mapping is needed there.</summary>
    private static bool IsWindowsNullDevice(string path) =>
        PrologPath.IsNullDevice(path);

    private static StreamHandle NullDeviceHandle(
        int id, string mode, string path, string? alias, string encodingName)
    {
        StreamHandle handle = mode switch
        {
            "write" or "append" => new StreamHandle(
                id, new StreamWriter(Stream.Null), mode, path, alias),
            "read" => new StreamHandle(id, new StreamReader(Stream.Null), "read", path, alias),
            _ => throw new PrologRuntimeException("domain_error",
                "stream_mode (Phase 1 supports write / append / read)"),
        };
        handle.EncodingName = encodingName;
        handle.HadBom = false;
        return handle;
    }

    public static bool Close(Activation engine)
    {
        var h = ResolveStream(engine, engine.GetRegister(0));
        // ISO §8.11.6: closing a standard stream has no effect — the
        // user streams outlive every close and stay registered.
        var st = engine.Streams!;
        if (ReferenceEquals(h, st.UserInput) || ReferenceEquals(h, st.UserOutput)
            || ReferenceEquals(h, st.UserError))
            return true;
        Release(engine, h, force: false);
        return true;
    }

    /// <summary><c>close(+Stream, +Options)</c> — ISO §8.11.6. The
    /// options list (<c>force(Bool)</c>, <c>timeout(Seconds)</c>)
    /// is parsed shallowly: <c>force(true)</c> swallows close
    /// exceptions. Other options are accepted but ignored.
    /// Without an options list, <c>close/1</c> is the entry point.</summary>
    public static bool Close2(Activation engine)
    {
        var h = ResolveStream(engine, engine.GetRegister(0));
        bool force = ParseCloseOptions(engine, engine.GetRegister(1));
        // ISO §8.11.6: closing a standard stream has no effect — the
        // user streams outlive every close and stay registered.
        var st = engine.Streams!;
        if (ReferenceEquals(h, st.UserInput) || ReferenceEquals(h, st.UserOutput)
            || ReferenceEquals(h, st.UserError))
            return true;
        Release(engine, h, force);
        return true;
    }

    // A stream that is closed lets go of its file and leaves the registry even
    // when writing what it still buffers fails: the failure is raised after,
    // and force(true) swallows it.
    private static void Release(Activation engine, StreamHandle h, bool force)
    {
        PrologRuntimeException? failed = null;
        // Still in use by a copy to or from a child: it leaves the program now and
        // closes for real when the copy ends.
        if (h.TryCloseAfterCopies(() => CloseConnections(h)))
        {
            if (h.Writer is not null) Attempt(h.Writer.Flush, ref failed);
            else if (h.BinaryStream is not null) Attempt(h.BinaryStream.Flush, ref failed);
            engine.Streams!.Remove(h);
            if (failed is not null && !force) throw failed;
            return;
        }
        // The writer first: a stream of two directions shares one connection.
        if (h.Writer is not null)
        {
            Attempt(h.Writer.Flush, ref failed);
            Attempt(h.Writer.Dispose, ref failed);
        }
        if (h.Reader is not null) Attempt(h.Reader.Dispose, ref failed);
        if (h.BinaryStream is not null)
        {
            Attempt(h.BinaryStream.Flush, ref failed);
            Attempt(h.BinaryStream.Dispose, ref failed);
        }
        engine.Streams!.Remove(h);
        if (failed is not null && !force) throw failed;
    }

    // How long the end of a program waits for what it wrote to pipes and
    // sockets to be taken, all of them together.
    private const int LastWriteMs = 2000;

    /// <summary>Closes every stream but the standard ones, for the end of a
    /// program: what it wrote reaches its files. A failure is ignored, and a
    /// pipe or a socket whose other end takes nothing holds the end for two
    /// seconds at most.</summary>
    public static void CloseAll(StreamRegistry streams)
    {
        long deadline = System.Environment.TickCount64 + LastWriteMs;
        foreach (bool live in new[] { false, true })
            foreach (StreamHandle h in streams.All())
            {
                if ((h.LiveConnection is not null) != live || h.Closed
                    || ReferenceEquals(h, streams.UserInput) || ReferenceEquals(h, streams.UserOutput)
                    || ReferenceEquals(h, streams.UserError))
                    continue;
                if (h.LiveConnection is { } connection)
                    connection.TimeoutMs = (int)System.Math.Max(1, deadline - System.Environment.TickCount64);
                try { CloseConnections(h); }
                catch (System.Exception ex) when (ex is System.IO.IOException
                    or System.ObjectDisposedException or System.UnauthorizedAccessException) { }
                streams.Remove(h);
            }
    }

    private static void CloseConnections(StreamHandle h)
    {
        PrologRuntimeException? ignored = null;
        if (h.Writer is not null)
        {
            Attempt(h.Writer.Flush, ref ignored);
            Attempt(h.Writer.Dispose, ref ignored);
        }
        if (h.Reader is not null) Attempt(h.Reader.Dispose, ref ignored);
        if (h.BinaryStream is not null)
        {
            Attempt(h.BinaryStream.Flush, ref ignored);
            Attempt(h.BinaryStream.Dispose, ref ignored);
        }
    }

    private static void Attempt(System.Action step, ref PrologRuntimeException? failed)
    {
        try { step(); }
        catch (PrologRuntimeException ex) { failed ??= ex; }
    }

    private static Cell DerefLocal(Activation engine, Cell c)
    {
        if (c.Tag != Tag.Ref) return c;
        return engine.GetHeap(engine.Deref(c.AsHeapIndex));
    }

    // ---------- write/2, nl/1, get_char/2, peek_char/2 ----------

    /// <summary><c>write(Stream, Term)</c> — renders Term to the
    /// stream's writer as write/1 does to the current output (ISO §8.14.2).</summary>
    public static bool WriteToStream(Activation engine)
    {
        TermRenderer.Render(engine, engine.GetRegister(1), TextOutput(engine, streamReg: 0),
            IOBuiltins.WriteOptions(engine));
        return true;
    }

    /// <summary><c>nl(Stream)</c> — writes a newline to the given stream.</summary>
    public static bool NlOnStream(Activation engine)
    {
        TextOutput(engine, streamReg: 0).Write('\n');   // LF on every platform (ADR-045)
        return true;
    }

    /// <summary><c>get_char(Stream, Char)</c> — reads one character from
    /// the stream and unifies the result with <c>Char</c> as a
    /// single-character atom. End of stream returns the atom
    /// <c>end_of_file</c>.</summary>
    public static bool GetChar(Activation engine)
    {
        var h = ResolveReader(engine, engine.GetRegister(0));
        return ReadCharInto(engine, h, regOut: 1);
    }

    /// <summary><c>peek_char(Stream, Char)</c> — returns the next char
    /// without consuming it. EOF yields <c>end_of_file</c>.</summary>
    public static bool PeekChar(Activation engine)
    {
        var h = ResolveReader(engine, engine.GetRegister(0));
        return PeekCharInto(engine, h, regOut: 1);
    }

    // ---------- §8.12 character / code I/O ----------

    /// <summary><c>get_char/1</c> — reads one character from the
    /// current input stream. ISO §8.12.1.</summary>
    public static bool GetChar0(Activation engine)
    {
        var h = CurrentInputOf(engine);
        return ReadCharInto(engine, h, regOut: 0);
    }

    /// <summary><c>peek_char/1</c> — peeks one character from the
    /// current input stream. ISO §8.12.2.</summary>
    public static bool PeekChar0(Activation engine)
    {
        var h = CurrentInputOf(engine);
        return PeekCharInto(engine, h, regOut: 0);
    }

    /// <summary><c>put_char/1</c> — writes a single-character atom to
    /// the current output stream. ISO §8.12.3.</summary>
    public static bool PutChar1(Activation engine)
    {
        var h = CurrentOutputOf(engine);
        WriteOneChar(engine, h, regChar: 0);
        return true;
    }

    /// <summary><c>put_char(+Stream, +Char)</c> — ISO §8.12.3.</summary>
    public static bool PutChar2(Activation engine)
    {
        var h = ResolveWriter(engine, engine.GetRegister(0));
        WriteOneChar(engine, h, regChar: 1);
        return true;
    }

    /// <summary><c>get_code/1</c> — reads one character code from
    /// current input. EOF returns -1. ISO §8.12.1.</summary>
    public static bool GetCode0(Activation engine)
    {
        var h = CurrentInputOf(engine);
        return ReadCodeInto(engine, h, regOut: 0);
    }

    /// <summary><c>get_unbuffered_char/1</c>: one character of the current
    /// input; on a terminal, one key with no Enter and no echo.</summary>
    public static bool GetUnbufferedChar(Activation engine)
    {
        var h = UnbufferedInput(engine);
        CheckOutArgIsInCharacter(engine, 0);
        CheckPastEof(engine, h);
        int c = ReadUnbuffered(engine, h);
        int atomId = c < 0 ? _eofAtomId : AtomTable.GetSingleCharAtomId(c);
        if (atomId < 0)
            atomId = AtomTable.Intern(Utf16Text.FromCodePoint(c), permanent: false).Id;
        return engine.UnifyRegisterWithCell(0, Cell.Atom(atomId));
    }

    /// <summary><c>get_unbuffered_code/1</c>: as
    /// <see cref="GetUnbufferedChar"/>, for the character code (-1 at the
    /// end).</summary>
    public static bool GetUnbufferedCode(Activation engine)
    {
        var h = UnbufferedInput(engine);
        CheckOutArgIsInCharacterCode(engine, 0);
        CheckPastEof(engine, h);
        return engine.UnifyRegisterWithCell(0, Cell.Int(ReadUnbuffered(engine, h)));
    }

    private static StreamHandle UnbufferedInput(Activation engine)
    {
        var h = CurrentInputOf(engine);
        TextReaderOf(engine, h, streamReg: -1);
        return h;
    }

    private static int ReadUnbuffered(Activation engine, StreamHandle h)
    {
        // What was written before is usually the prompt for this key: it has
        // to be on the screen before the wait.
        var streams = engine.Streams!;
        Flush(streams.CurrentOutput);
        Flush(streams.UserOutput);
        Flush(streams.UserError);
        int c = h.Reader!.ReadKeyOrCodePoint();
        if (c < 0) h.PastEof = true;
        return c;
    }

    /// <summary><c>get_code(+Stream, -Code)</c> — ISO §8.12.1.</summary>
    public static bool GetCode2(Activation engine)
    {
        var h = ResolveReader(engine, engine.GetRegister(0));
        return ReadCodeInto(engine, h, regOut: 1);
    }

    /// <summary><c>peek_code/1</c> — ISO §8.12.2.</summary>
    public static bool PeekCode0(Activation engine)
    {
        var h = CurrentInputOf(engine);
        return PeekCodeInto(engine, h, regOut: 0);
    }

    /// <summary><c>peek_code(+Stream, -Code)</c> — ISO §8.12.2.</summary>
    public static bool PeekCode2(Activation engine)
    {
        var h = ResolveReader(engine, engine.GetRegister(0));
        return PeekCodeInto(engine, h, regOut: 1);
    }

    /// <summary><c>put_code(+Code)</c> — writes the character with the
    /// given code to current output. ISO §8.12.3.</summary>
    public static bool PutCode1(Activation engine)
    {
        var h = CurrentOutputOf(engine);
        WriteOneCode(engine, h, regCode: 0);
        return true;
    }

    /// <summary><c>put_code(+Stream, +Code)</c> — ISO §8.12.3.</summary>
    public static bool PutCode2(Activation engine)
    {
        var h = ResolveWriter(engine, engine.GetRegister(0));
        WriteOneCode(engine, h, regCode: 1);
        return true;
    }

    // ---------- §8.13 byte I/O ----------

    /// <summary><c>get_byte/1</c> — reads one byte from current
    /// input. EOF returns -1. ISO §8.13.1.</summary>
    public static bool GetByte0(Activation engine)
    {
        var h = CurrentInputOf(engine);
        return ReadByteInto(engine, h, regOut: 0);
    }

    /// <summary><c>get_byte(+Stream, -Byte)</c> — ISO §8.13.1.</summary>
    public static bool GetByte2(Activation engine)
    {
        var h = ResolveReader(engine, engine.GetRegister(0));
        return ReadByteInto(engine, h, regOut: 1);
    }

    /// <summary><c>peek_byte/1</c> — ISO §8.13.2.</summary>
    public static bool PeekByte0(Activation engine)
    {
        var h = CurrentInputOf(engine);
        return PeekByteInto(engine, h, regOut: 0);
    }

    /// <summary><c>peek_byte(+Stream, -Byte)</c> — ISO §8.13.2.</summary>
    public static bool PeekByte2(Activation engine)
    {
        var h = ResolveReader(engine, engine.GetRegister(0));
        return PeekByteInto(engine, h, regOut: 1);
    }

    /// <summary><c>put_byte/1</c> — writes one byte to current
    /// output. ISO §8.13.3.</summary>
    public static bool PutByte1(Activation engine)
    {
        var h = CurrentOutputOf(engine);
        WriteOneByte(engine, h, regByte: 0);
        return true;
    }

    /// <summary><c>put_byte(+Stream, +Byte)</c> — ISO §8.13.3.</summary>
    public static bool PutByte2(Activation engine)
    {
        var h = ResolveStream(engine, engine.GetRegister(0));
        WriteOneByte(engine, h, regByte: 1);
        return true;
    }

    // ---------- byte helpers ----------

    // §8.13.1.3.g: bytes of a text stream are permission_error(input, text_stream, S).
    private static void CheckByteInput(Activation engine, StreamHandle h, int streamReg)
    {
        if (!h.IsReader) throw Refused(engine, h, streamReg, "input,stream");
        if (!h.IsBinary) throw Refused(engine, h, streamReg, "input,text_stream");
    }

    private static bool ReadByteInto(Activation engine, StreamHandle h, int regOut)
    {
        CheckByteInput(engine, h, streamReg: regOut - 1);
        CheckOutArgIsInByte(engine, regOut);
        CheckPastEof(engine, h);
        int b = h.ReadByte();
        if (b < 0) h.PastEof = true;
        return engine.UnifyRegisterWithCell(regOut, Cell.Int(b));
    }

    private static bool PeekByteInto(Activation engine, StreamHandle h, int regOut)
    {
        CheckByteInput(engine, h, streamReg: regOut - 1);
        CheckOutArgIsInByte(engine, regOut);
        CheckPastEof(engine, h);
        return engine.UnifyRegisterWithCell(regOut, Cell.Int(h.PeekByte()));
    }

    private static void WriteOneByte(
        Activation engine, StreamHandle h, int regByte)
    {
        int streamReg = regByte - 1;
        if (!h.IsWriter) throw Refused(engine, h, streamReg, "output,stream");
        // §8.13.3.3.g
        if (!h.IsBinary) throw Refused(engine, h, streamReg, "output,text_stream");
        Cell c = Resolve(engine, engine.GetRegister(regByte));
        if (c.Tag == Tag.Ref)
            throw new PrologRuntimeException("instantiation_error");
        if (c.Tag != Tag.Int)
            throw new PrologRuntimeException("type_error", "byte", engine, c);
        long v = c.AsInt;
        if (v < 0 || v > 255)
            throw new PrologRuntimeException("type_error", "byte", engine, c);
        h.BinaryStream!.WriteByte((byte)v);
    }

    // ---------- character / code helpers ----------

    /// <summary>§8.12.1.3.c: a bound output argument that could never be a
    /// read result is a type error up front — get_char(S, 1) raises
    /// type_error(in_character, 1), it does not just fail. in_character =
    /// one-char atom or end_of_file.</summary>
    private static void CheckOutArgIsInCharacter(Activation engine, int regOut)
    {
        Cell c = Resolve(engine, engine.GetRegister(regOut));
        if (c.Tag == Tag.Ref || c.Tag == Tag.AttVar) return;
        if (c.Tag == Tag.Atom)
        {
            string? n = AtomTable.GetById(c.AsAtomId)?.Name;
            if (n is not null && (n.Length == 1 || n == "end_of_file"
                || (n.Length == 2 && char.IsSurrogatePair(n[0], n[1]))))
                return;
        }
        throw new PrologRuntimeException("type_error", "in_character", engine, c);
    }

    /// <summary>§8.12.1.3: in_character_code = a char code or -1.</summary>
    private static void CheckOutArgIsInCharacterCode(Activation engine, int regOut)
    {
        Cell c = Resolve(engine, engine.GetRegister(regOut));
        if (c.Tag == Tag.Ref || c.Tag == Tag.AttVar) return;
        if (c.Tag != Tag.Int)
            throw new PrologRuntimeException("type_error", "integer", engine, c);
        long v = c.AsInt;
        if (v == -1 || (v >= 0 && v <= 0x10FFFF)) return;
        throw new PrologRuntimeException("representation_error", "in_character_code");
    }

    /// <summary>§8.13.1.3.c: in_byte = 0..255 or -1.</summary>
    private static void CheckOutArgIsInByte(Activation engine, int regOut)
    {
        Cell c = Resolve(engine, engine.GetRegister(regOut));
        if (c.Tag == Tag.Ref || c.Tag == Tag.AttVar) return;
        if (c.Tag == Tag.Int && (c.AsInt == -1 || (c.AsInt >= 0 && c.AsInt <= 255)))
            return;
        throw new PrologRuntimeException("type_error", "in_byte", engine, c);
    }

    /// <summary>§8.11.6 close-option list validation: the list and every
    /// option must be instantiated; the only recognised option is
    /// <c>force(true|false)</c> — anything else is
    /// <c>domain_error(close_option, Culprit)</c>.</summary>
    private static bool ParseCloseOptions(Activation engine, Cell optsCell)
    {
        bool force = false;
        Cell given = Resolve(engine, optsCell);
        Cell cur = given;
        var guard = new SpineGuard(cur);
        while (true)
        {
            if (cur.Tag is Tag.Ref or Tag.AttVar)
                throw new PrologRuntimeException("instantiation_error");
            if (cur.Tag == Tag.Atom && cur.AsAtomId == AtomTable.EmptyListId)
                return force;
            if (cur.Tag != Tag.Lis)
                // Culprit is the whole options argument, not the improper
                // tail alone (same rule as §8.16.7.3's list culprits).
                throw new PrologRuntimeException("type_error", "list", engine, given);
            Cell head = Resolve(engine, engine.GetHeap(cur.AsHeapIndex));
            if (head.Tag is Tag.Ref or Tag.AttVar)
                throw new PrologRuntimeException("instantiation_error");
            bool ok = false;
            if (head.Tag == Tag.Str)
            {
                Cell f = engine.GetHeap(head.AsHeapIndex);
                var (aid, ar) = FunctorTable.Lookup(f.AsFunctorId);
                if (ar == 1 && AtomTable.GetById(aid)?.Name == "force")
                {
                    Cell arg = Resolve(engine, engine.GetHeap(head.AsHeapIndex + 1));
                    if (arg.Tag == Tag.Atom)
                    {
                        string? an = AtomTable.GetById(arg.AsAtomId)?.Name;
                        if (an == "true") { force = true; ok = true; }
                        else if (an == "false") ok = true;
                    }
                }
            }
            if (!ok)
                throw new PrologRuntimeException(
                    "domain_error", "close_option", engine, head);
            cur = Resolve(engine, engine.GetHeap(cur.AsHeapIndex + 1));
            if (guard.Loops(cur)) throw ListCursor.CyclicList(engine, given);
        }
    }

    /// <summary>The pre-read gate: a read on a stream already past
    /// end-of-stream raises <c>permission_error(input, past_end_of_stream, S)</c>
    /// under <c>eof_action(error)</c>, and under <c>reset</c> tries the source
    /// again, telling a source that waits for that (<see cref="IReopenableInput"/>).
    /// Public: the term readers of the embedding layer share it.</summary>
    public static void CheckPastEof(Activation engine, StreamHandle h)
    {
        if (h.PastEof && h.EofAction == "error")
            throw new PrologRuntimeException("permission_error",
                "input,past_end_of_stream", engine, MakeStreamTerm(engine, h));
        if (h.PastEof && h.EofAction == "reset")
        {
            h.PastEof = false;
            if (h.Reader?.Inner is IReopenableInput source) source.Reopen();
        }
    }

    /// <summary><c>'$lazy_window'(+Stream, +Offset, +N, +Kind, -Window, -Length)</c>
    /// — the up-to-N characters of the stream starting at character
    /// <paramref name="Offset"/>, as a packed list, plus how many there are
    /// (0 at end of input).
    ///
    /// <para>Idempotent, which is the whole point. Reading is a side effect and
    /// backtracking cannot undo it: a grammar that tries one clause, fails and
    /// tries the next wakes the same lazy cell twice, and a plain read would
    /// hand it the next characters the second time — silently parsing a
    /// different input. One window is cached per stream, keyed by its offset,
    /// so a re-run gets the same characters back and the memory stays
    /// bounded.</para>
    ///
    /// <para>It reads through the stream's own reader, so the encoding declared
    /// in <c>open/4</c> and the ADR-045 newline translation both apply.</para></summary>
    public static bool LazyWindow(Activation engine)
    {
        var h = ResolveReader(engine, engine.GetRegister(0));
        TextReaderOf(engine, h, streamReg: 0);

        long offset = RequireInt(engine, 1, "offset");
        int want = (int)System.Math.Min(RequireInt(engine, 2, "window size"), 1 << 20);
        if (want <= 0) throw new PrologRuntimeException("type_error", "positive_integer");

        Cell kindCell = Resolve(engine, engine.GetRegister(3));
        TextKind kind = kindCell.Tag == Tag.Atom
            && AtomTable.GetById(kindCell.AsAtomId)?.Name == "codes"
            ? TextKind.Codes
            : TextKind.Chars;

        string window;
        if (h.LazyWindowOffset == offset && h.LazyWindow is { } cached)
        {
            window = cached;                       // the re-run: same characters
        }
        else if (offset == h.LazyRead)
        {
            // +1: a window must not end mid-surrogate-pair — the chars
            // presentation would see two malformed halves across chunks.
            var buf = new char[want + 1];
            int got = 0;
            while (got < want)
            {
                int c = h.Reader!.Read();
                if (c < 0) { h.PastEof = true; break; }
                buf[got++] = (char)c;
            }
            if (got == want && char.IsHighSurrogate(buf[got - 1]))
            {
                int c = h.Reader!.Read();
                if (c < 0) h.PastEof = true;
                else buf[got++] = (char)c;
            }
            window = new string(buf, 0, got);
            h.LazyWindowOffset = offset;
            h.LazyWindow = window;
            h.LazyRead = offset + got;
        }
        else
        {
            // Asked for a window the stream has already read past and no longer
            // holds. Only a lazy list kept across an unrelated read of the same
            // stream can produce this.
            throw new PrologRuntimeException("permission_error", "reposition,stream");
        }

        return engine.UnifyRegisterWithHeapAt(4, engine.MakeTextList(window, kind))
            && engine.UnifyRegisterWithCell(5, Cell.Int(window.Length));
    }

    private static long RequireInt(Activation engine, int reg, string what)
    {
        Cell c = Resolve(engine, engine.GetRegister(reg));
        if (c.Tag is Tag.Ref or Tag.AttVar)
            throw new PrologRuntimeException("instantiation_error");
        if (c.Tag != Tag.Int)
            throw new PrologRuntimeException("type_error", "integer");
        return c.AsInt;
    }

    /// <summary><c>partial_string(+Text, ?Ls, ?Ls0)</c> — <c>Ls</c> is the
    /// packed list of <c>Text</c>'s characters with <c>Ls0</c> as its tail
    /// (Scryer's <c>library(iso_ext)</c> primitive). An empty <c>Text</c> makes
    /// <c>Ls</c> and <c>Ls0</c> the same list.</summary>
    public static bool PartialString(Activation engine)
    {
        Cell src = ListCursor.Resolve(engine, engine.GetRegister(0));
        if (src.Tag is Tag.Ref or Tag.AttVar)
            throw new PrologRuntimeException("instantiation_error");

        var sb = new System.Text.StringBuilder();
        TextKind kind = TextKind.Chars;
        bool sawAny = false;
        Cell cur = src;
        var guard = new SpineGuard(cur);
        while (ListCursor.TryUncons(engine, cur, out Cell rawHead, out Cell tail))
        {
            Cell head = Resolve(engine, rawHead);
            if (head.Tag == Tag.Atom
                && AtomTable.GetById(head.AsAtomId)?.Name is { } n1
                && Utf16Text.IsOneCodePoint(n1))
            {
                if (sawAny && kind != TextKind.Chars)
                    throw new PrologRuntimeException("type_error", "character", engine, head);
                kind = TextKind.Chars;
                sb.Append(n1);
            }
            else if (head.Tag == Tag.Int && Utf16Text.IsScalarValue(head.AsInt))
            {
                if (sawAny && kind != TextKind.Codes)
                    throw new PrologRuntimeException("type_error", "character_code", engine, head);
                kind = TextKind.Codes;
                Utf16Text.AppendCodePoint(sb, (int)head.AsInt);
            }
            else
            {
                throw new PrologRuntimeException("type_error", "character", engine, head);
            }
            sawAny = true;
            cur = ListCursor.Resolve(engine, tail);
            if (guard.Loops(cur)) throw ListCursor.CyclicList(engine, src);
        }
        if (!ListCursor.IsNil(cur))
            throw new PrologRuntimeException("type_error", "list", engine, src);

        if (!sawAny) return engine.UnifyRegisters(1, 2);
        int hdr = engine.MakePstrOpen(sb.ToString(), kind);
        return engine.UnifyRegisterWithHeapAt(1, hdr)
            && engine.UnifyRegisterWithHeapAt(2, engine.GetPstrTailIndex(hdr));
    }

    private static bool ReadCharInto(Activation engine, StreamHandle h, int regOut)
    {
        // The argument before the character's names the stream, when there is one.
        var reader = TextReaderOf(engine, h, streamReg: regOut - 1);
        CheckOutArgIsInCharacter(engine, regOut);
        CheckPastEof(engine, h);
        int c = reader.ReadCodePoint();
        if (c < 0) h.PastEof = true;
        // Same single-char-atom cache as PeekCharInto.
        int atomId = c < 0
            ? _eofAtomId
            : AtomTable.GetSingleCharAtomId(c);
        if (atomId < 0)
            atomId = AtomTable.Intern(Utf16Text.FromCodePoint(c), permanent: false).Id;
        return engine.UnifyRegisterWithCell(regOut, Cell.Atom(atomId));
    }

    private static bool PeekCharInto(Activation engine, StreamHandle h, int regOut)
    {
        var reader = TextReaderOf(engine, h, streamReg: regOut - 1);
        CheckOutArgIsInCharacter(engine, regOut);
        CheckPastEof(engine, h);
        int c = reader.PeekCodePoint();
        // Hot path: the cached single-char atom id is a pure array
        // index — saves the lock + dictionary probe + 1-char string
        // allocation that AtomTable.Intern would have done. EOF is a
        // 10-char atom that doesn't fit the cache; interned once as
        // permanent.
        int atomId = c < 0
            ? _eofAtomId
            : AtomTable.GetSingleCharAtomId(c);
        if (atomId < 0)
            atomId = AtomTable.Intern(Utf16Text.FromCodePoint(c), permanent: false).Id;
        return engine.UnifyRegisterWithCell(regOut, Cell.Atom(atomId));
    }

    private static readonly int _eofAtomId =
        AtomTable.Intern("end_of_file", permanent: true).Id;

    private static bool ReadCodeInto(Activation engine, StreamHandle h, int regOut)
    {
        var reader = TextReaderOf(engine, h, streamReg: regOut - 1);
        CheckOutArgIsInCharacterCode(engine, regOut);
        CheckPastEof(engine, h);
        int c = reader.ReadCodePoint();
        if (c < 0) h.PastEof = true;
        // ISO §8.12.1: EOF is the integer -1.
        return engine.UnifyRegisterWithCell(regOut, Cell.Int(c));
    }

    private static bool PeekCodeInto(Activation engine, StreamHandle h, int regOut)
    {
        var reader = TextReaderOf(engine, h, streamReg: regOut - 1);
        CheckOutArgIsInCharacterCode(engine, regOut);
        CheckPastEof(engine, h);
        int c = reader.PeekCodePoint();
        return engine.UnifyRegisterWithCell(regOut, Cell.Int(c));
    }

    private static void WriteOneChar(Activation engine, StreamHandle h, int regChar)
    {
        var writer = TextWriterOf(engine, h, streamReg: regChar - 1);
        Cell c = Resolve(engine, engine.GetRegister(regChar));
        if (c.Tag == Tag.Ref)
            throw new PrologRuntimeException("instantiation_error");
        if (c.Tag != Tag.Atom)
            throw new PrologRuntimeException("type_error", "character", engine, c);
        string name = AtomTable.GetById(c.AsAtomId)?.Name ?? "";
        if (!Utf16Text.IsOneCodePoint(name))
            throw new PrologRuntimeException("type_error", "character", engine, c);
        writer.Write(name);
    }

    private static void WriteOneCode(Activation engine, StreamHandle h, int regCode)
    {
        var writer = TextWriterOf(engine, h, streamReg: regCode - 1);
        Cell c = Resolve(engine, engine.GetRegister(regCode));
        if (c.Tag == Tag.Ref)
            throw new PrologRuntimeException("instantiation_error");
        if (c.Tag != Tag.Int)
            throw new PrologRuntimeException("type_error", "integer", engine, c);
        long code = c.AsInt;
        if (!Utf16Text.IsScalarValue(code))
            throw new PrologRuntimeException("representation_error", "character_code");
        writer.Write(Utf16Text.FromCodePoint((int)code));
    }

    // ---------- current_input / current_output / set_input / set_output ----------

    /// <summary><c>current_input(Stream)</c> — ISO §8.11.1. Unifies
    /// <c>Stream</c> with the current input handle (a Foreign cell
    /// wrapping its <see cref="StreamHandle"/>).</summary>
    public static bool CurrentInput(Activation engine)
    {
        StreamRegistry registry = engine.Streams
            ?? throw new InvalidOperationException("Activation has no stream registry.");
        RequireStreamOrVar(engine, engine.GetRegister(0));
        return engine.UnifyRegisterWithCell(
            0, MakeStreamTerm(engine, registry.CurrentInput));
    }

    /// <summary>current_input/1 and current_output/1 take a variable or a
    /// stream-term; their domain is `stream`, not `stream_or_alias`, so an
    /// alias atom is domain_error(stream, X) too. A closed stream is still a
    /// stream-term, so it passes here and the unification below simply fails:
    /// these are queries about a stream, and ISO 8.11.1.3 lists no
    /// existence_error for them. Only a term that can never be a stream-term
    /// is a domain error, and that is decided by form alone: 7.10.2.1 makes
    /// the shape of a stream-term implementation defined, and ours is
    /// '$stream'(Integer). Whether that id names a live stream is a question
    /// about existence, not about the domain, exactly as it is for an alias
    /// atom -- which is why a never-opened '$stream'(53) behaves like a closed
    /// one rather than like '$stream'(foo). Deciding it by consulting the
    /// registry would make the domain vary as the program runs.
    /// </summary>
    private static void RequireStreamOrVar(Activation engine, Cell cell)
    {
        Cell d = Resolve(engine, cell);
        if (d.Tag is Tag.Ref or Tag.AttVar) return;
        if (TryReadStreamId(engine, d, out _)) return;
        if (IsPartialStreamTerm(engine, d))
            throw new PrologRuntimeException("instantiation_error");
        throw new PrologRuntimeException("domain_error", "stream", engine, d);
    }

    /// <summary><c>current_output(Stream)</c> — ISO §8.11.2.</summary>
    public static bool CurrentOutput(Activation engine)
    {
        StreamRegistry registry = engine.Streams
            ?? throw new InvalidOperationException("Activation has no stream registry.");
        RequireStreamOrVar(engine, engine.GetRegister(0));
        return engine.UnifyRegisterWithCell(
            0, MakeStreamTerm(engine, registry.CurrentOutput));
    }

    /// <summary><c>set_input(Stream)</c> — ISO §8.11.3. Reassigns the
    /// current input cursor; <c>set_input(user_input)</c> resets to
    /// the terminal default.</summary>
    public static bool SetInput(Activation engine)
    {
        var h = ResolveStream(engine, engine.GetRegister(0));
        engine.Streams!.SetCurrentInput(h);
        return true;
    }

    /// <summary><c>set_output(Stream)</c> — ISO §8.11.4.</summary>
    public static bool SetOutput(Activation engine)
    {
        var h = ResolveStream(engine, engine.GetRegister(0));
        engine.Streams!.SetCurrentOutput(h);
        return true;
    }

    /// <summary><c>set_stream(+Stream, +Property)</c>, for <c>alias(A)</c>
    /// and <c>eof_action(Action)</c>. With <c>alias(A)</c>, A names the stream
    /// from then on, and no longer the stream it named before.
    /// <c>user_input</c>, <c>user_output</c> and <c>user_error</c> come back
    /// to their terminal streams when the stream is closed.
    /// <c>current_input</c> and <c>current_output</c> are not aliases: they
    /// make the stream the current input or output, as <c>set_input/1</c> and
    /// <c>set_output/1</c> do. A standard alias needs a stream of its
    /// direction: permission_error(input|output, stream, S).
    /// <c>eof_action(Action)</c> sets what <c>open/4</c>'s option of that
    /// name sets: error, eof_code or reset.</summary>
    public static bool SetStream(Activation engine)
    {
        Cell streamArg = engine.GetRegister(0);
        var h = ResolveStream(engine, streamArg);
        Cell p = Resolve(engine, engine.GetRegister(1));
        if (p.Tag is Tag.Ref or Tag.AttVar)
            throw new PrologRuntimeException("instantiation_error");
        if (IsUnaryProperty(engine, p, "eof_action", out Cell action))
        {
            if (action.Tag is Tag.Ref or Tag.AttVar)
                throw new PrologRuntimeException("instantiation_error");
            string? name = action.Tag == Tag.Atom ? AtomTable.GetById(action.AsAtomId)?.Name : null;
            if (name is not ("error" or "eof_code" or "reset"))
                throw new PrologRuntimeException("domain_error", "stream_property", engine, p);
            h.EofAction = name;
            return true;
        }
        if (!IsUnaryProperty(engine, p, "alias", out Cell a))
            throw new PrologRuntimeException("domain_error", "stream_property", engine, p);
        if (a.Tag is Tag.Ref or Tag.AttVar)
            throw new PrologRuntimeException("instantiation_error");
        if (a.Tag != Tag.Atom)
            throw new PrologRuntimeException("type_error", "atom", engine, a);
        string alias = AtomTable.GetById(a.AsAtomId)?.Name ?? "";
        if (alias is ("user_input" or "current_input") && !h.IsReader)
            throw new PrologRuntimeException("permission_error", "input,stream",
                engine, Resolve(engine, streamArg));
        if (alias is ("user_output" or "user_error" or "current_output") && !h.IsWriter)
            throw new PrologRuntimeException("permission_error", "output,stream",
                engine, Resolve(engine, streamArg));
        var registry = engine.Streams!;
        switch (alias)
        {
            case "current_input": registry.SetCurrentInput(h); break;
            case "current_output": registry.SetCurrentOutput(h); break;
            default: registry.SetAlias(h, alias); break;
        }
        return true;
    }

    private static bool IsUnaryProperty(Activation engine, Cell p, string name, out Cell arg)
    {
        arg = default;
        if (p.Tag != Tag.Str) return false;
        int fIdx = p.AsHeapIndex;
        var (atomId, arity) = FunctorTable.Lookup(engine.GetHeap(fIdx).AsFunctorId);
        if (arity != 1 || (AtomTable.GetById(atomId)?.Name ?? "") != name) return false;
        arg = Resolve(engine, engine.GetHeap(fIdx + 1));
        return true;
    }

    // ---------- flush_output ----------

    /// <summary><c>flush_output/0</c> — ISO §8.11.7. Flushes the
    /// current output stream.</summary>
    public static bool FlushOutput0(Activation engine)
    {
        var h = engine.Streams?.CurrentOutput ?? throw new InvalidOperationException(
            "Activation has no stream registry.");
        Flush(h);
        return true;
    }

    /// <summary><c>flush_output(Stream)</c> — ISO §8.11.7.</summary>
    public static bool FlushOutput1(Activation engine)
    {
        var h = ResolveWriter(engine, engine.GetRegister(0));
        Flush(h);
        return true;
    }

    // An output stream writes text through its writer, or bytes (type(binary)).
    private static void Flush(StreamHandle h)
    {
        if (h.Writer is not null) h.Writer.Flush();
        else h.BinaryStream?.Flush();
    }

    /// <summary><c>'$arity_read_line'(+Stream, -Line)</c>, under
    /// library(arity_compat)'s read_line/2: the text up to the next line end as an
    /// atom, the line end read and left out. Fails at the end of the stream,
    /// where there is no line to give.</summary>
    public static bool ArityReadLine(Activation engine)
    {
        var h = ResolveReader(engine, engine.GetRegister(0));
        if (h.IsBinary)
            throw new PrologRuntimeException("permission_error", "input,binary_stream");
        if (h.PastEof) return false;
        var line = new System.Text.StringBuilder();
        bool readAny = false;
        while (true)
        {
            int c = h.Reader!.ReadCodePoint();
            if (c < 0) { h.PastEof = true; break; }
            readAny = true;
            if (c == '\n') break;
            // A stream read without line-end translation (ADR-045).
            if (c == '\r')
            {
                if (h.Reader.PeekCodePoint() == '\n') h.Reader.ReadCodePoint();
                break;
            }
            Utf16Text.AppendCodePoint(line, c);
        }
        if (!readAny) return false;
        return engine.UnifyRegisterWithCell(
            1, Cell.Atom(AtomTable.Intern(line.ToString(), permanent: false).Id));
    }

    /// <summary><c>'$arity_seek'(+Handle, +Offset, +Method, -NewLoc)</c>, for
    /// library(arity_compat)'s seek/4: moves the pointer of a file to Offset
    /// bytes from its start (<c>bof</c>), its end (<c>eof</c>) or where it
    /// stands (<c>current</c>), and gives the new position. Fails for a
    /// stream that is no file and for a place before the start.</summary>
    public static bool AritySeek(Activation engine)
    {
        StreamHandle h;
        try { h = ResolveStream(engine, engine.GetRegister(0)); }
        catch (PrologRuntimeException) { return false; }
        Cell offsetCell = Resolve(engine, engine.GetRegister(1));
        long offset;
        if (offsetCell.Tag == Tag.Int) offset = offsetCell.AsInt;
        else if (offsetCell.Tag == Tag.Float
                 && Cell.DecodeFloat(offsetCell, engine.GetHeap(offsetCell.FloatPairedIndex)) is var d
                 && d == Math.Truncate(d) && Math.Abs(d) < 1e15)
            offset = (long)d;
        else return false;
        Cell method = Resolve(engine, engine.GetRegister(2));
        if (method.Tag != Tag.Atom) return false;
        SeekOrigin origin;
        switch (AtomTable.GetById(method.AsAtomId)?.Name)
        {
            case "bof": origin = SeekOrigin.Begin; break;
            case "eof": origin = SeekOrigin.End; break;
            case "current": origin = SeekOrigin.Current; break;
            default: return false;
        }
        long at = -1;
        try
        {
            if (h.Reader is { } reader)
            {
                h.Writer?.Flush();
                at = reader.SeekFile(offset, origin,
                    TextEncodings.ByName(h.EncodingName ?? "utf8") ?? System.Text.Encoding.UTF8);
                if (at >= 0) h.PastEof = false;
            }
            else if (h.Writer is StreamWriter { BaseStream: { CanSeek: true } file } writer)
            {
                writer.Flush();
                long target = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => file.Position + offset,
                    _ => file.Length + offset,
                };
                if (target >= 0) file.Position = at = target;
            }
        }
        catch (Exception e) when (e is IOException or NotSupportedException or ObjectDisposedException) { return false; }
        return at >= 0 && engine.UnifyRegisterWithCell(3, Cell.Int(at));
    }

    // ---------- at_end_of_stream ----------

    /// <summary><c>at_end_of_stream(Stream)</c> — ISO §8.11.8. An output
    /// stream raises permission_error(input, stream, S), as every input
    /// predicate does. Not a failure: that reads as "not at end yet", and a
    /// loop waiting for the end of a stream opened for writing never ends.</summary>
    public static bool AtEndOfStream1(Activation engine)
    {
        var h = ResolveReader(engine, engine.GetRegister(0));
        return AtEnd(engine, h);
    }

    /// <summary><c>at_end_of_stream/0</c> — ISO §8.11.8. Checks current_input.</summary>
    public static bool AtEndOfStream0(Activation engine)
    {
        var h = engine.Streams?.CurrentInput;
        return h is not null && AtEnd(engine, h);
    }

    /// <summary>True when the position is at or past end (§8.11.8). A
    /// binary reader has no TextReader — probe the seekable stream.</summary>
    private static bool AtEnd(Activation engine, StreamHandle h)
    {
        if (!h.IsReader) return false;            // a writer is never "at end"
        if (h.PastEof) return true;
        // user_input: a console cannot be asked without stopping until a
        // line is typed, so it is not at its end until the end was read. A
        // source that can be waited on says.
        if (ReferenceEquals(h, engine.Streams!.UserInput))
            return h.Reader is { } input && input.TryAtEndOfInput(out bool atEnd) && atEnd;
        if (h.Reader is not null) return h.Reader.Peek() < 0;
        return h.PeekByte() < 0;
    }

    // ---------- Helpers ----------

    private static Cell Resolve(Activation engine, Cell c)
    {
        if (c.Tag != Tag.Ref) return c;
        return engine.GetHeap(engine.Deref(c.AsHeapIndex));
    }
}
