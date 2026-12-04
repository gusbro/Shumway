namespace Shumway.Core;

/// <summary>ADR-049 (point 14): the resume state of a builtin's choice point
/// that holds where its solutions return, a code address or a resume marker.
/// The scans of an activation's control state read it as one of its words.</summary>
public interface IReturnHolder
{
    int ReturnPc { get; }
}
