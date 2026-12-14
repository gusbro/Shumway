using System.IO;
using System.Text;

namespace Shumway.Core;

/// <summary>
/// The writing side of a file a stream reads and writes through one pointer, as
/// Arity's <c>open/3</c> modes <c>rw</c> and <c>ra</c> do (ADR-040, Arity
/// amendment). A write goes where the program's reading stands, not where the
/// reader's read-ahead does; one of <c>ra</c> goes to the end of the file.
/// </summary>
public sealed class SharedPointerWriter : TextWriter
{
    // Flushed at each write, so that the file's position is past what was written
    // when the program reads next.
    private readonly StreamWriter _inner;
    private readonly Stream _file;
    private readonly bool _atEnd;

    /// <summary>The stream this writes for, whose reader shares the pointer.</summary>
    internal StreamHandle? Handle { get; set; }

    public SharedPointerWriter(StreamWriter inner, Stream file, bool atEnd)
    {
        _inner = inner;
        _inner.AutoFlush = true;
        _file = file;
        _atEnd = atEnd;
    }

    public override Encoding Encoding => _inner.Encoding;

    public override void Write(char value)
    {
        Place();
        _inner.Write(value);
    }

    public override void Write(char[] buffer, int index, int count)
    {
        Place();
        _inner.Write(buffer, index, count);
    }

    public override void Write(string? value)
    {
        Place();
        _inner.Write(value);
    }

    public override void Flush() => _inner.Flush();

    private void Place()
    {
        Handle?.Reader?.GiveBackReadAhead();
        if (_atEnd) _file.Seek(0, SeekOrigin.End);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}
