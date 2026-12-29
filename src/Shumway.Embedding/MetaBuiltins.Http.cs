using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public static partial class MetaBuiltins
{
    /// <summary><c>http_download(+URL, +File)</c> — downloads URL's raw bytes
    /// to File. Byte-fidelity is the contract: no text decoding happens, so a
    /// page in any charset round-trips exactly. Synchronous (the engine's
    /// builtins run within the interpreter thread); a network/HTTP failure is
    /// a catchable <c>existence_error(url, URL)</c>.</summary>
    public static bool HttpDownload(Activation engine)
    {
        if (!TryGetStringArg(engine, 0, out string url))
            throw new ShumwayPrologException(IsoError.InstantiationError());
        if (!TryGetStringArg(engine, 1, out string file))
            throw new ShumwayPrologException(IsoError.InstantiationError());
        engine.CheckAccess(static access => access.Network, "network");
        string target = engine.OsPath(file, FileUse.Write);
        // One client per engine, for all its downloads: a client per download
        // leaves its sockets behind, and one for the process would send the
        // cookies one engine was given with another engine's requests.
        var client = RequireHost(engine, "http_download/2").HttpClient;
        byte[] data;
        try { data = client.GetByteArrayAsync(url).GetAwaiter().GetResult(); }
        catch (System.Exception ex) when (ex is System.Net.Http.HttpRequestException
            or System.Threading.Tasks.TaskCanceledException
            or System.UriFormatException
            or System.NotSupportedException
            or System.ArgumentException
            or System.InvalidOperationException
            or System.IO.IOException
            or System.AggregateException)
        {
            throw new ShumwayPrologException(
                IsoError.ExistenceError("url", new AtomTerm(url)));
        }
        try { System.IO.File.WriteAllBytes(target, data); }
        catch (System.Exception ex) when (IsFileFailure(ex)) { throw FileError(ex, "open", "source_sink", file); }
        return true;
    }
}
