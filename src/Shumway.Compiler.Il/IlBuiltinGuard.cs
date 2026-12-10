using Shumway.Core;

namespace Shumway.Compiler.Il;

/// <summary>ADR-040, amendment of 2026-12-09: the call of a builtin whose
/// error may be the failure of the call (arity_compat). Compiled code takes a
/// builtin's failure as a branch inside its method, to the next clause or the
/// else of a condition, with no choice point on the stack: an error turned
/// into a failure once it has left the method finds that branch gone. Here
/// it is turned where the call stands, and the method sees a builtin that
/// answered false.</summary>
public static class IlBuiltinGuard
{
    /// <summary>Whether what a builtin raised is, for the activation's
    /// host, the failure of its call. The engine's assembly sets it.</summary>
    public static Func<Activation, Exception, bool>? ErrorIsFailure;

    /// <summary>The errors turned into a failure here. For tests: that a
    /// call went through the guard, and not past it.</summary>
    public static long Turned;

    /// <summary>The call of a builtin that is a static method the compiled
    /// code can reach: through the method's address, so that the guard is a
    /// frame around the call the code would have made, and not a lookup in
    /// the registry and a delegate.</summary>
    // unsafe: the address is called as the function it is.
    public static unsafe bool CallDirect(Activation engine, IntPtr impl)
    {
        try
        {
            return ((delegate*<Activation, bool>)impl)(engine);
        }
        catch (Exception raised) when (ErrorIsFailure is { } fails && fails(engine, raised))
        {
            System.Threading.Interlocked.Increment(ref Turned);
            return false;
        }
    }

    /// <summary>The call of any other builtin, by its id.</summary>
    public static bool Call(Activation engine, int builtinId)
    {
        try
        {
            return Shumway.Builtins.BuiltinsRegistry.GetById(builtinId).Impl(engine);
        }
        catch (Exception raised) when (ErrorIsFailure is { } fails && fails(engine, raised))
        {
            System.Threading.Interlocked.Increment(ref Turned);
            return false;
        }
    }
}
