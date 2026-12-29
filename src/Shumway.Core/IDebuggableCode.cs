namespace Shumway.Core;

/// <summary>What an engine's host knows of the code a debugger shows (ADR-035).</summary>
public interface IDebuggableCode
{
    /// <summary>Whether a program address is in code a debugger shows. Asked only
    /// with <see cref="Activation.LastCallOptimisation"/> off, at a last goal held
    /// in a variable, which has one instruction in debug and release code.</summary>
    bool IsDebuggable(int address);
}
