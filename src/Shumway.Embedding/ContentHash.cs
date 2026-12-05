using System;
using System.Security.Cryptography;

namespace Shumway.Embedding;

/// <summary>SHA-256 over data appended piece by piece: the content keys of
/// the static links and of loaded IL.</summary>
// Not IncrementalHash on .NET Framework: there each one opens a CAPI provider
// (registry reads in the kernel, ~0.3 ms), and a static link digests every
// predicate it has not seen. SHA256.Create() is the managed implementation.
internal sealed class ContentHash : IDisposable
{
#if NETFRAMEWORK
    private readonly SHA256 _sha = SHA256.Create();

    public void AppendData(byte[] data) => _sha.TransformBlock(data, 0, data.Length, null, 0);

    public byte[] GetHashAndReset()
    {
        _sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        byte[] hash = _sha.Hash!;
        _sha.Initialize();
        return hash;
    }

    public void Dispose() => _sha.Dispose();
#else
    private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public void AppendData(byte[] data) => _sha.AppendData(data);

    public byte[] GetHashAndReset() => _sha.GetHashAndReset();

    public void Dispose() => _sha.Dispose();
#endif
}
