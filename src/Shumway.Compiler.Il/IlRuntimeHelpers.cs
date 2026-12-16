using Shumway.Core;

namespace Shumway.Compiler.Il;

/// <summary>
/// Runtime helpers called from IL-emitted code for the literal opcodes:
/// packed text and term images (ADR-063). Plain static methods keep the IL
/// of each emitted predicate small.
///
/// <para>Each comes in two forms: one for IL emitted at run time, which
/// holds the literal in its method's table, and one for persisted IL, which
/// holds the packed text itself and, for an image, the id the loader's patch
/// gave it in the process's image table.</para>
/// </summary>
public static class IlRuntimeHelpers
{
    /// <summary>IL <c>get_pstr</c>: build a PSTR cell from the packed text
    /// <paramref name="literal"/> (a <see cref="TextLiteral"/> the method's
    /// table holds) and unify it with <c>X[<paramref name="argReg"/>]</c>.</summary>
    public static bool GetPstrLiteral(Activation engine, object literal, int argReg)
    {
        var lit = (TextLiteral)literal;
        int headerIdx = engine.MakePstr(lit.Text, lit.Kind);
        return engine.UnifyRegisterWithHeapAt(argReg, headerIdx);
    }

    /// <summary>IL <c>put_pstr</c>: as <see cref="GetPstrLiteral"/>, the REF
    /// written to the register (a fresh argument slot).</summary>
    public static void PutPstrLiteral(Activation engine, object literal, int argReg)
    {
        var lit = (TextLiteral)literal;
        int headerIdx = engine.MakePstr(lit.Text, lit.Kind);
        engine.SetRegister(argReg, Cell.Ref(headerIdx));
    }

    /// <summary>Persisted IL's <c>get_pstr</c>: the packed text the method
    /// holds, which no engine's literal pool numbers the same way.</summary>
    public static bool GetPstr(Activation engine, string text, TextKind kind, int argReg)
    {
        int headerIdx = engine.MakePstr(text, kind);
        return engine.UnifyRegisterWithHeapAt(argReg, headerIdx);
    }

    /// <summary>Persisted IL's <c>put_pstr</c>.</summary>
    public static void PutPstr(Activation engine, string text, TextKind kind, int argReg)
    {
        int headerIdx = engine.MakePstr(text, kind);
        engine.SetRegister(argReg, Cell.Ref(headerIdx));
    }

    /// <summary>ADR-063: IL <c>put_blit</c>, the image (a <see cref="TermImage"/>
    /// the method's table holds) copied at the heap top and the register set
    /// to the term.</summary>
    public static void PutBlitLiteral(Activation engine, object image, int argReg)
        => engine.SetRegister(argReg, engine.BuildImage((TermImage)image));

    /// <summary>ADR-063: persisted IL's <c>put_blit</c>, whose id names the
    /// process's image table (a persisted module is loaded once per process
    /// and shared by every engine; the loader's patch interned the image).</summary>
    public static void PutBlitGlobal(Activation engine, int imageId, int argReg)
        => engine.SetRegister(argReg, engine.BuildImage(TermImageTable.Get(imageId)));

    /// <summary>ADR-063, heads: true when the argument was unbound and now
    /// holds the copy; the caller then skips the matching stream.</summary>
    public static bool GetBlitLiteral(Activation engine, object image, int argReg)
        => engine.GetBlit((TermImage)image, argReg);

    public static bool GetBlitGlobal(Activation engine, int imageId, int argReg)
        => engine.GetBlit(TermImageTable.Get(imageId), argReg);

    /// <summary>ADR-063, heads: whether the register holds the copy mark.</summary>
    public static bool IsCopied(Activation engine, int reg)
        => Activation.IsCopiedMark(engine.GetRegister(reg));

    /// <summary>ADR-063, heads: IL <c>unify_blit</c>; false is failure.</summary>
    public static bool UnifyBlitLiteral(Activation engine, object image, int reg)
        => engine.UnifyBlit((TermImage)image, reg);

    public static bool UnifyBlitGlobal(Activation engine, int imageId, int reg)
        => engine.UnifyBlit(TermImageTable.Get(imageId), reg);

    /// <summary>ADR-063, the read-only stream: <see cref="Activation.ReadNested"/>
    /// on the image the method's table holds.</summary>
    public static int ReadNestedLiteral(Activation engine, long cell, int functorId, object image, int offset)
        => engine.ReadNested(cell, functorId, (TermImage)image, offset);

    public static int ReadNestedGlobal(Activation engine, long cell, int functorId, int imageId, int offset)
        => engine.ReadNested(cell, functorId, TermImageTable.Get(imageId), offset);

    public static int ReadNestedListLiteral(Activation engine, long cell, object image, int offset)
        => engine.ReadNestedList(cell, (TermImage)image, offset);

    public static int ReadNestedListGlobal(Activation engine, long cell, int imageId, int offset)
        => engine.ReadNestedList(cell, TermImageTable.Get(imageId), offset);
}
