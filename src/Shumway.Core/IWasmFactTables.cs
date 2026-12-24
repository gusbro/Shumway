namespace Shumway.Core;

/// <summary>The fact tables of an activation's host as a WebAssembly module
/// reads them (ADR-054, fact tables amendment): a directory by call marker of
/// descriptors (<see cref="WasmAbi.FactArity"/> and on), each holding the
/// addresses of a table's arrays. The host writes it while no module runs.
/// A world that shares the engine's memory takes the arrays where they are;
/// one with a memory of its own takes a copy.</summary>
public interface IWasmFactTables
{
    /// <summary>Moves when the image a staging would give differs from the
    /// one before. No two images share a value.</summary>
    long Version { get; }

    /// <summary>The bytes a copy of the image takes.</summary>
    int ImageBytes { get; }

    /// <summary>Writes a copy of the image at <paramref name="at"/>, which
    /// the module sees at <paramref name="address"/>.</summary>
    void CopyImage(System.IntPtr at, long address, out long directoryBase, out int directoryMask);

    /// <summary>The image over the tables' own arrays, which stay pinned
    /// for the next staging: the pins are the image's, and it frees them
    /// when its tables are dropped.</summary>
    void PinImage(out long directoryBase, out int directoryMask);
}
