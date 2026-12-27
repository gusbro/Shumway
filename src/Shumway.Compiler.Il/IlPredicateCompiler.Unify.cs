using System;
using System.Reflection;
using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Compiler.Il;

// ADR-060 stage 4: get_list, alone and in the fused windows, and SetRegister,
// emitted in the region. The helpers are marked for inlining, but their fast
// path covers only a register that holds the list itself; the cases a
// program meets most (a reference to the list, an unbound variable to bind to
// a new one) are in their NoInlining slow paths, and a large region runs out
// of inlining budget for the rest. Emitted here: the read through one
// reference and the write over a plain unbound variable, with the binding
// rule of Bind (the trail when the variable is older than HB). An
// attributed variable, a longer chain, a packed string, a register or heap
// that must grow, and the occurs check take the helper, before anything was
// written.
public sealed partial class IlPredicateCompiler
{
    private static readonly MethodInfo EngineUnifyHeapWithCellMethod =
        typeof(Activation).GetMethod(nameof(Activation.UnifyHeapWithCell),
            new[] { typeof(int), typeof(Cell) })!;
    private static readonly MethodInfo EngineTrailBindMethod =
        typeof(Activation).GetMethod(nameof(Activation.TrailBind))!;
    private static readonly MethodInfo EngineOccursModeGetter =
        typeof(Activation).GetProperty(nameof(Activation.OccursMode))!.GetGetMethod()!;
    private static readonly FieldInfo EngHeap = EngineField(nameof(Activation._heap));
    private static readonly FieldInfo EngBindingTrail = EngineField(nameof(Activation._bindingTrail));

    /// <summary>Bindings a hot method trails inline, over the methods emitted
    /// in this process.</summary>
    internal static int HotTrailSites;

    // The tags of a cell that no list unifies with: get_list's helper would
    // only say no. An attributed variable and a packed string are not among
    // them (they unify with a list), nor a reference, which may lead to one.
    private const int NeverAListTags = 1 << (int)Tag.Str | 1 << (int)Tag.Atom | 1 << (int)Tag.Int
        | 1 << (int)Tag.Float | 1 << (int)Tag.BigInt;

    // An atom or a small integer is its bits: a cell with other bits and one
    // of these tags is another term.
    private const int ImmediateTags = 1 << (int)Tag.Atom | 1 << (int)Tag.Int;
    private const int NeverAnotherImmediateTags = ImmediateTags | 1 << (int)Tag.Str | 1 << (int)Tag.Lis;

    /// <summary>Branches when the tag of the raw bits in
    /// <paramref name="bits"/> is one of <paramref name="tags"/> (1 &lt;&lt; tag each).</summary>
    private static void EmitBranchIfTagIn(IlEmit emit, IlLocal bits, int tags, IlLabel target)
    {
        emit.LoadConstant(tags);
        emit.LoadLocal(bits);
        emit.LoadConstant(Cell.TagShift);
        emit.UnsignedShiftRight();
        emit.Convert<int>();
        emit.UnsignedShiftRight();
        emit.LoadConstant(1);
        emit.And();
        emit.BranchIfTrue(target);
    }

    /// <summary>In a hot method, the trail entry of the binding about to be
    /// stored at <paramref name="home"/>, when the cell is older than HB:
    /// TrailBind inline. Emitted after the site's last exit to the cold
    /// method and before its first write: a full trail is the cold method's,
    /// which grows it and runs the instruction again. A hot method makes no
    /// call that returns (ADR-061 item 6).</summary>
    private static void EmitHotTrail(IlEmit emit, IlLocal home, IlLabel slow)
    {
        System.Threading.Interlocked.Increment(ref HotTrailSites);
        var done = emit.DefineLabel($"trail_done_{NextLabelSeq()}");
        emit.LoadLocal(home);
        EmitLoadEngineField(emit, EngHb);
        emit.BranchIfGreaterOrEqual(done);
        EmitLoadEngineField(emit, EngBindingTrailTop);
        EmitLoadEngineField(emit, EngBindingTrail);
        emit.LoadLength<int>();
        emit.Convert<int>();
        emit.BranchIfGreaterOrEqual(slow);
        EmitLoadEngineField(emit, EngBindingTrail);
        EmitLoadEngineField(emit, EngBindingTrailTop);
        emit.LoadLocal(home);
        emit.StoreElement<int>();
        emit.LoadArgument(0);
        EmitLoadEngineField(emit, EngBindingTrailTop);
        emit.LoadConstant(1);
        emit.Add();
        EmitStoreEngineField(emit, EngBindingTrailTop);
        emit.MarkLabel(done);
    }
    private static readonly FieldInfo EngWriteMode = EngineField(nameof(Activation._writeMode));
    private static readonly FieldInfo EngUnifyPointer = EngineField(nameof(Activation._unifyPointer));
    private static readonly FieldInfo EngReservedWrite = EngineField(nameof(Activation._reservedWrite));

    /// <summary>Whether get_list and SetRegister are emitted in the region. An
    /// off switch for measuring them against the helpers.</summary>
    internal static bool InlineUnify { get; set; } =
        Environment.GetEnvironmentVariable("SHUMWAY_IL_INLINE_UNIFY") != "0";

    /// <summary>Whether UnifyRegisterWithCell's fast path is emitted inline. An
    /// off switch for measuring it.</summary>
    internal static bool InlineUnifyRegisterWithCell { get; set; } =
        Environment.GetEnvironmentVariable("SHUMWAY_IL_INLINE_URC") != "0";

    /// <summary>Whether =/2, get_value_x and get_value_y unify their two cells
    /// inline (<see cref="EmitUnifyTwoCells"/>). An off switch for measuring it.</summary>
    internal static bool InlineUnifyTwoCells { get; set; } =
        Environment.GetEnvironmentVariable("SHUMWAY_IL_INLINE_UNIFY2") != "0";

    /// <summary>Whether get_value_x and get_value_y take the two-cell unify
    /// (<see cref="EmitUnifyTwoCells"/>) rather than the register-with-cell
    /// path and the register helper. An off switch for measuring it.</summary>
    internal static bool InlineGetValueTwoCells { get; set; } =
        Environment.GetEnvironmentVariable("SHUMWAY_IL_INLINE_GETVALUE") != "0";

    /// <summary>=/2 sites emitted inline, over every method compiled in this process.</summary>
    public static int InlineUnifySites;
    /// <summary>get_value_x and get_value_y sites emitted inline, over every
    /// method compiled in this process.</summary>
    public static int InlineGetValueSites;

    private const int KU = 60;

    private static long TagBits(Tag t) => (long)t << Cell.TagShift;

    private const int AttVarOrPstrTags = 1 << (int)Tag.AttVar | 1 << (int)Tag.Pstr;
    private const int CompoundTags = 1 << (int)Tag.Str | 1 << (int)Tag.Lis;

    /// <summary>Two cells unified, the result left on the stack: the mirror
    /// of the wasm tier's EmitUnifyTwo. Both sides dereferenced; the same cell
    /// succeeds; a plain unbound variable binds to the other side (between
    /// two, the younger to the older, as BindVarToVar; a compound reached
    /// through a reference as a reference to its home, as BindVarToCellValue),
    /// with the trail when it is older than HB; two distinct immediates fail.
    /// An attributed variable, a packed string, two compounds, two boxed
    /// numbers and the occurs check take UnifyValues, whose answer is the
    /// same.</summary>
    private static void EmitUnifyTwoCells(IlEmit emit, RegisterFile rf, Action pushA, Action pushB)
    {
        var ca = rf.Temp(typeof(Cell), KU + 2);
        var cb = rf.Temp(typeof(Cell), KU + 3);
        var a = rf.Temp(typeof(long), KU + 2);
        var b = rf.Temp(typeof(long), KU + 3);
        var ha = rf.Temp(typeof(int), KU + 2);
        var hb = rf.Temp(typeof(int), KU + 3);
        var heap = rf.Temp(typeof(Cell[]), KU + 2);
        // One bind for the four shapes: the home that takes the bits, the
        // value's bits and home. Four binds in line cost the method four
        // TrailBind inlines per site, and a region at the cap on locals lost
        // its tail to them.
        var bindHome = rf.Temp(typeof(int), KU + 4);
        var valueHome = rf.Temp(typeof(int), KU + 5);
        var valueBits = rf.Temp(typeof(long), KU + 5);
        int n = NextLabelSeq();
        var slow = emit.DefineLabel($"u2_slow_{n}");
        var yes = emit.DefineLabel($"u2_yes_{n}");
        var no = emit.DefineLabel($"u2_no_{n}");
        var done = emit.DefineLabel($"u2_done_{n}");
        var aValue = emit.DefineLabel($"u2_avalue_{n}");
        var bothBound = emit.DefineLabel($"u2_bound_{n}");
        var aVarBValue = emit.DefineLabel($"u2_bind_ab_{n}");
        var bindBToA = emit.DefineLabel($"u2_bind_ba_{n}");
        var bindValue = emit.DefineLabel($"u2_bindv_{n}");
        var bind = emit.DefineLabel($"u2_bind_{n}");

        pushA();
        emit.StoreLocal(ca);
        pushB();
        emit.StoreLocal(cb);
        EmitLoadEngineField(emit, EngHeap);
        emit.StoreLocal(heap);
        EmitDerefBits(emit, heap, ca, a, ha);
        EmitDerefBits(emit, heap, cb, b, hb);
        // The same cell: the same variable, equal immediates, one compound.
        emit.LoadLocal(a);
        emit.LoadLocal(b);
        emit.BranchIfEqual(yes);
        emit.LoadArgument(0);
        EmitHelperCall(emit, EngineOccursModeGetter);
        emit.BranchIfTrue(slow);
        EmitTagIs(emit, a, Tag.Ref);
        emit.BranchIfFalse(aValue);
        // a is a plain unbound variable at ha.
        EmitTagIs(emit, b, Tag.Ref);
        emit.BranchIfFalse(aVarBValue);
        // Both unbound: the younger home takes the reference.
        emit.LoadLocal(ha);
        emit.LoadLocal(hb);
        emit.BranchIfLess(bindBToA);
        emit.LoadLocal(ha);
        emit.StoreLocal(bindHome);
        emit.LoadLocal(b);
        emit.StoreLocal(valueBits);
        emit.Branch(bind);
        emit.MarkLabel(bindBToA);
        emit.LoadLocal(hb);
        emit.StoreLocal(bindHome);
        emit.LoadLocal(a);
        emit.StoreLocal(valueBits);
        emit.Branch(bind);
        emit.MarkLabel(aVarBValue);
        EmitBranchIfTagIn(emit, b, AttVarOrPstrTags, slow);
        emit.LoadLocal(ha);
        emit.StoreLocal(bindHome);
        emit.LoadLocal(b);
        emit.StoreLocal(valueBits);
        emit.LoadLocal(hb);
        emit.StoreLocal(valueHome);
        emit.Branch(bindValue);
        emit.MarkLabel(aValue);
        EmitTagIs(emit, b, Tag.Ref);
        emit.BranchIfFalse(bothBound);
        // b is a plain unbound variable at hb, a a value.
        EmitBranchIfTagIn(emit, a, AttVarOrPstrTags, slow);
        emit.LoadLocal(hb);
        emit.StoreLocal(bindHome);
        emit.LoadLocal(a);
        emit.StoreLocal(valueBits);
        emit.LoadLocal(ha);
        emit.StoreLocal(valueHome);
        emit.MarkLabel(bindValue);
        EmitValueBitsToBind(emit, valueBits, valueHome);
        emit.StoreLocal(valueBits);
        emit.MarkLabel(bind);
        EmitBindBits(emit, heap, bindHome, () => emit.LoadLocal(valueBits));
        emit.Branch(yes);
        emit.MarkLabel(bothBound);
        // Two values, distinct bits: an immediate on either side is another
        // term than the other; the rest is the unifier's.
        EmitBranchIfTagIn(emit, a, AttVarOrPstrTags, slow);
        EmitBranchIfTagIn(emit, b, AttVarOrPstrTags, slow);
        EmitBranchIfTagIn(emit, a, ImmediateTags, no);
        EmitBranchIfTagIn(emit, b, ImmediateTags, no);
        emit.MarkLabel(slow);
        emit.LoadArgument(0);
        emit.LoadLocal(ca);
        emit.LoadLocal(cb);
        EmitRowCall(emit, rf, EngineUnifyValuesMethod);
        emit.Branch(done);
        emit.MarkLabel(yes);
        emit.LoadConstant(true);
        emit.Branch(done);
        emit.MarkLabel(no);
        emit.LoadConstant(false);
        emit.MarkLabel(done);
    }

    /// <summary><paramref name="bits"/> := the cell dereferenced, <paramref name="home"/>
    /// := the heap home of the last reference followed, -1 for an inline value. A
    /// plain unbound variable is left as the reference to itself.</summary>
    private static void EmitDerefBits(IlEmit emit, IlLocal heap, IlLocal cell, IlLocal bits, IlLocal home)
    {
        var t = RegisterFileOf(emit)!.Temp(typeof(long), KU + 4);
        var loop = emit.DefineLabel($"u2_deref_{NextLabelSeq()}");
        var end = emit.DefineLabel($"u2_derefed_{NextLabelSeq()}");
        emit.LoadLocal(cell);
        emit.LoadField(CellDataField);
        emit.StoreLocal(bits);
        emit.LoadConstant(-1);
        emit.StoreLocal(home);
        emit.MarkLabel(loop);
        EmitTagIs(emit, bits, Tag.Ref);
        emit.BranchIfFalse(end);
        emit.LoadLocal(bits);
        emit.Convert<int>();
        emit.StoreLocal(home);
        emit.LoadLocal(heap);
        emit.LoadLocal(home);
        emit.LoadElement<Cell>();
        emit.LoadField(CellDataField);
        emit.StoreLocal(t);
        emit.LoadLocal(t);
        emit.LoadLocal(bits);
        emit.BranchIfEqual(end);
        emit.LoadLocal(t);
        emit.StoreLocal(bits);
        emit.Branch(loop);
        emit.MarkLabel(end);
    }

    /// <summary>Whether get_value_x guards try <see cref="EmitGetValueSurelyFails"/>
    /// before they open. An off switch for measuring it.</summary>
    internal static bool GuardQuickReject { get; set; } =
        Environment.GetEnvironmentVariable("SHUMWAY_IL_GUARD_QUICKREJECT") != "0";

    /// <summary>Guards emitted with the quick reject, over every method compiled in this process.</summary>
    public static int GuardQuickRejectSites;

    // How many first arguments down the quick reject follows two compounds of
    // one functor.
    private const int QuickRejectFirstArgLevels = 2;

    /// <summary>ADR-031: a guard whose first instruction is get_value_x(Xs, Aa)
    /// branches to <paramref name="reject"/> when its two cells already differ
    /// as terms, seen without binding, so a failing head opens no guard and
    /// calls no unifier. Each side is followed one reference at most: a value
    /// further away, a variable, an attributed variable or a packed string, and
    /// the same cell, fall through to the guard. Two cells of different tags,
    /// two distinct immediates, or two compounds of different functors reject:
    /// the unifier fails each before it binds anything or queues a wakeup. Two
    /// compounds of one functor are looked at again in their first arguments,
    /// a few levels down, whatever their arity: a further look would walk the
    /// terms the unifier walks.</summary>
    private static void EmitGetValueSurelyFails(IlEmit emit, int srcReg, int argReg, IlLabel reject, string salt)
    {
        System.Threading.Interlocked.Increment(ref GuardQuickRejectSites);
        var rf = RegisterFileOf(emit);
        IlLocal Local<T>(string name, int key)
            => rf is not null ? rf.Temp(typeof(T), KU + key) : emit.DeclareLocal<T>($"qr_{name}{salt}");
        var heap = Local<Cell[]>("heap", 2);
        var a = Local<long>("a", 2);
        var b = Local<long>("b", 3);
        var level = Local<int>("level", 2);
        var go = emit.DefineLabel($"qr_go{salt}");
        var look = emit.DefineLabel($"qr_look{salt}");
        EmitLoadEngineField(emit, EngHeap);
        emit.StoreLocal(heap);
        EmitLoadRegisterConst(emit, srcReg);
        emit.LoadField(CellDataField);
        emit.StoreLocal(a);
        EmitLoadRegisterConst(emit, argReg);
        emit.LoadField(CellDataField);
        emit.StoreLocal(b);
        emit.LoadConstant(QuickRejectFirstArgLevels);
        emit.StoreLocal(level);
        // One look per level, the cells first and then their first arguments.
        emit.MarkLabel(look);
        EmitDerefOnce(emit, heap, a, go);
        EmitDerefOnce(emit, heap, b, go);
        emit.LoadLocal(a);
        emit.LoadLocal(b);
        emit.BranchIfEqual(go);
        EmitBranchIfTagIn(emit, a, AttVarOrPstrTags, go);
        EmitBranchIfTagIn(emit, b, AttVarOrPstrTags, go);
        emit.LoadLocal(a);
        emit.LoadConstant(Cell.TagShift);
        emit.UnsignedShiftRight();
        emit.LoadLocal(b);
        emit.LoadConstant(Cell.TagShift);
        emit.UnsignedShiftRight();
        emit.UnsignedBranchIfNotEqual(reject);
        EmitBranchIfTagIn(emit, a, ImmediateTags, reject);
        EmitTagIs(emit, a, Tag.Str);
        emit.BranchIfFalse(go);
        EmitFunctorCellBits(emit, heap, a);
        EmitFunctorCellBits(emit, heap, b);
        emit.UnsignedBranchIfNotEqual(reject);
        // Two compounds of one functor: their first arguments, while levels remain.
        emit.LoadLocal(level);
        emit.BranchIfFalse(go);
        emit.LoadLocal(level);
        emit.LoadConstant(1);
        emit.Subtract();
        emit.StoreLocal(level);
        EmitFirstArgumentBits(emit, heap, a);
        EmitFirstArgumentBits(emit, heap, b);
        emit.Branch(look);
        emit.MarkLabel(go);
    }

    // bits := what the reference in bits points at, when it is one; a
    // reference again (a variable, or a chain) goes to the guard.
    private static void EmitDerefOnce(IlEmit emit, IlLocal heap, IlLocal bits, IlLabel guard)
    {
        var value = emit.DefineLabel($"qr_value_{NextLabelSeq()}");
        EmitTagIs(emit, bits, Tag.Ref);
        emit.BranchIfFalse(value);
        emit.LoadLocal(heap);
        emit.LoadLocal(bits);
        emit.Convert<int>();
        emit.LoadElement<Cell>();
        emit.LoadField(CellDataField);
        emit.StoreLocal(bits);
        EmitTagIs(emit, bits, Tag.Ref);
        emit.BranchIfTrue(guard);
        emit.MarkLabel(value);
    }

    // The bits of the functor cell a compound's bits point at.
    private static void EmitFunctorCellBits(IlEmit emit, IlLocal heap, IlLocal bits)
    {
        emit.LoadLocal(heap);
        emit.LoadLocal(bits);
        emit.Convert<int>();
        emit.LoadElement<Cell>();
        emit.LoadField(CellDataField);
    }

    // bits := the first argument of the compound whose bits are in bits.
    private static void EmitFirstArgumentBits(IlEmit emit, IlLocal heap, IlLocal bits)
    {
        emit.LoadLocal(heap);
        emit.LoadLocal(bits);
        emit.Convert<int>();
        emit.LoadConstant(1);
        emit.Add();
        emit.LoadElement<Cell>();
        emit.LoadField(CellDataField);
        emit.StoreLocal(bits);
    }


    /// <summary>Pushes what a variable is bound to for the value in
    /// <paramref name="bits"/>: a reference to <paramref name="home"/> for a
    /// compound reached through a reference, the cell itself otherwise.</summary>
    private static void EmitValueBitsToBind(IlEmit emit, IlLocal bits, IlLocal home)
    {
        var asRef = emit.DefineLabel($"u2_asref_{NextLabelSeq()}");
        var cell = emit.DefineLabel($"u2_ascell_{NextLabelSeq()}");
        var pushed = emit.DefineLabel($"u2_pushed_{NextLabelSeq()}");
        emit.LoadLocal(home);
        emit.LoadConstant(0);
        emit.BranchIfLess(cell);
        EmitBranchIfTagIn(emit, bits, CompoundTags, asRef);
        emit.MarkLabel(cell);
        emit.LoadLocal(bits);
        emit.Branch(pushed);
        emit.MarkLabel(asRef);
        EmitRefBitsOf(emit, home, 0);
        emit.MarkLabel(pushed);
    }

    /// <summary>heap[<paramref name="home"/>] := the bits <paramref name="pushBits"/>
    /// leaves, trailed when the home is older than HB: Bind.</summary>
    private static void EmitBindBits(IlEmit emit, IlLocal heap, IlLocal home, Action pushBits)
    {
        var trailed = emit.DefineLabel($"u2_trailed_{NextLabelSeq()}");
        EmitHeapCell(emit, heap, home, 0, pushBits);
        emit.LoadLocal(home);
        EmitLoadEngineField(emit, EngHb);
        emit.BranchIfGreaterOrEqual(trailed);
        emit.LoadArgument(0);
        emit.LoadLocal(home);
        EmitHelperCall(emit, EngineTrailBindMethod);
        emit.MarkLabel(trailed);
    }

    private enum ListWindow { Plain, VarXVarX, ValXVarX }

    /// <summary>Whether the straight code from <paramref name="start"/> leaves
    /// in register <paramref name="reg"/> what a unify_variable_x read from a
    /// term or wrote there: never the bare cell of an attributed variable,
    /// which an argument register may hold. False for any instruction not
    /// known to leave the register alone, and past a bounded walk.</summary>
    private static bool ReadFromATerm(byte[] code, int start, int pc, int reg)
    {
        bool read = false;
        int left = 32;
        for (int p = start; p < pc;)
        {
            if (left-- == 0) return false;
            var op = (Opcode)code[p];
            switch (op)
            {
                case Opcode.UnifyVariableX:
                    if (BytecodeIO.ReadInt32(code, p + 1) == reg) read = true;
                    break;
                case Opcode.GetVariableX:
                    if (BytecodeIO.ReadInt32(code, p + 1) == reg) read = false;
                    break;
                case Opcode.GetList or Opcode.GetStructure or Opcode.GetVariableY or Opcode.GetNil
                    or Opcode.GetAtom or Opcode.GetInteger or Opcode.GetConstant
                    or Opcode.UnifyValueX or Opcode.UnifyValueY or Opcode.UnifyVariableY or Opcode.UnifyVoid
                    or Opcode.UnifyNil or Opcode.UnifyAtom or Opcode.UnifyInteger or Opcode.UnifyConstant
                    or Opcode.Allocate or Opcode.AllocateGetLevel or Opcode.GetLevel:
                    break;
                default:
                    read = false;
                    break;
            }
            int size = op == Opcode.Meta ? 6 : OpcodeTable.Get((byte)op).Size;
            if (size <= 0) return false;
            p += size;
        }
        return read;
    }

    /// <summary>A get_list at a region site: <paramref name="window"/> says
    /// whether the two unify instructions after it are part of it (the fused
    /// forms) and <paramref name="s1"/>, <paramref name="s2"/> are their
    /// registers. <paramref name="mayHoldBareCell"/>: X[s1] may hold the cell of
    /// an attributed variable, which the helper stores as a reference to it. False when the
    /// region does not take this form.</summary>
    private static bool TryEmitGetList(IlEmit emit, ListWindow window,
        int arg, int s1, int s2, IlLabel failLabel, bool mayHoldBareCell = true)
    {
        var rf = RegisterFileOf(emit);
        if (!InlineUnify || rf is null) return false;

        var regs = rf.Temp(typeof(Cell[]), KU);
        var heap = rf.Temp(typeof(Cell[]), KU + 1);
        var c = rf.Temp(typeof(long), KU);
        var d = rf.Temp(typeof(long), KU + 1);
        var home = rf.Temp(typeof(int), KU);
        var p = rf.Temp(typeof(int), KU + 1);
        var read = emit.DefineLabel($"gl_read_{NextLabelSeq()}");
        var write = emit.DefineLabel($"gl_write_{NextLabelSeq()}");
        var slow = emit.DefineLabel($"gl_slow_{NextLabelSeq()}");
        var done = emit.DefineLabel($"gl_done_{NextLabelSeq()}");
        // A hot method's slow path leaves for the cold method: a cell no list
        // unifies with fails here instead. Its test is off the paths of a
        // list and of a variable.
        bool hotFail = CpsHotExit;
        var other = hotFail ? emit.DefineLabel($"gl_other_{NextLabelSeq()}") : slow;
        var otherRef = hotFail ? emit.DefineLabel($"gl_other_ref_{NextLabelSeq()}") : slow;

        EmitLoadEngineField(emit, EngRegisters);
        emit.StoreLocal(regs);
        EmitLoadEngineField(emit, EngHeap);
        emit.StoreLocal(heap);
        if (window != ListWindow.Plain && Math.Max(s1, s2) >= Activation.MinRegisterCount)
        {
            // The window's registers must exist; growing the bank is the helper's.
            emit.LoadConstant(Math.Max(s1, s2));
            emit.LoadLocal(regs);
            emit.LoadLength<Cell>();
            emit.Convert<int>();
            emit.BranchIfGreaterOrEqual(slow);
        }

        // c := X[arg]; a list is read, a reference is followed one step.
        EmitRegisterRef(emit, () => emit.LoadLocal(regs), arg);
        emit.LoadField(CellDataField);
        emit.StoreLocal(c);
        emit.LoadLocal(c);
        emit.Convert<int>();
        emit.StoreLocal(p);
        EmitTagIs(emit, c, Tag.Lis);
        emit.BranchIfTrue(read);
        EmitTagIs(emit, c, Tag.Ref);
        emit.BranchIfFalse(other);
        // A hot method follows the whole chain of references; elsewhere the
        // second step is the helper's.
        var deref = emit.DefineLabel($"gl_deref_{NextLabelSeq()}");
        if (hotFail) emit.MarkLabel(deref);
        emit.LoadLocal(p);
        emit.StoreLocal(home);
        emit.LoadLocal(heap);
        emit.LoadLocal(home);
        emit.LoadElement<Cell>();
        emit.LoadField(CellDataField);
        emit.StoreLocal(d);
        emit.LoadLocal(d);
        emit.Convert<int>();
        emit.StoreLocal(p);
        EmitTagIs(emit, d, Tag.Lis);
        emit.BranchIfTrue(read);
        // A plain unbound variable is a Ref to itself.
        EmitTagIs(emit, d, Tag.Ref);
        emit.BranchIfFalse(otherRef);
        emit.LoadLocal(p);
        emit.LoadLocal(home);
        emit.BranchIfEqual(write);
        emit.Branch(hotFail ? deref : slow);

        // Read: p is the head's cell.
        emit.MarkLabel(read);
        switch (window)
        {
            case ListWindow.Plain:
                EmitSetUnifyMode(emit, writeMode: false, () => emit.LoadLocal(p));
                break;
            case ListWindow.VarXVarX:
                EmitRegisterFromHeap(emit, regs, heap, s1, p, 0, rf);
                EmitRegisterFromHeap(emit, regs, heap, s2, p, 1, rf);
                break;
            case ListWindow.ValXVarX:
                emit.LoadArgument(0);
                emit.LoadLocal(p);
                emit.LoadLocal(regs);
                emit.LoadConstant(s1);
                emit.LoadElement<Cell>();
                EmitHelperCall(emit, EngineUnifyHeapWithCellMethod);
                emit.BranchIfFalse(failLabel);
                // The unify may have grown the heap or the register bank.
                EmitLoadEngineField(emit, EngRegisters);
                emit.StoreLocal(regs);
                EmitLoadEngineField(emit, EngHeap);
                emit.StoreLocal(heap);
                EmitRegisterFromHeap(emit, regs, heap, s2, p, 1, rf);
                break;
        }
        emit.Branch(done);

        // Write: bind the variable at home to a list at the heap top.
        emit.MarkLabel(write);
        bool hotWrite = CpsHotExit;
        if (window == ListWindow.ValXVarX)
        {
            // The occurs check tests the head value against the variable.
            emit.LoadArgument(0);
            EmitHelperCall(emit, EngineOccursModeGetter);
            emit.BranchIfTrue(slow);
            if (mayHoldBareCell)
            {
                emit.LoadLocal(regs);
                emit.LoadConstant(s1);
                emit.LoadElement<Cell>();
                emit.LoadField(CellDataField);
                emit.StoreLocal(c);
                EmitTagIs(emit, c, Tag.AttVar);
                emit.BranchIfTrue(slow);
            }
        }
        EmitLoadEngineField(emit, EngHeapTop);
        emit.StoreLocal(p);
        if (window == ListWindow.Plain)
        {
            if (hotWrite) EmitHotTrail(emit, home, slow);
        }
        else
        {
            // The pair is allocated here: it must fit.
            emit.LoadLocal(p);
            emit.LoadConstant(2);
            emit.Add();
            emit.LoadLocal(heap);
            emit.LoadLength<Cell>();
            emit.Convert<int>();
            emit.BranchIfGreater(slow);
            if (hotWrite) EmitHotTrail(emit, home, slow);
            emit.LoadArgument(0);
            emit.LoadLocal(p);
            emit.LoadConstant(2);
            emit.Add();
            EmitStoreEngineField(emit, EngHeapTop);
            if (window == ListWindow.VarXVarX)
                EmitHeapCell(emit, heap, p, 0, () => EmitRefBitsOf(emit, p, 0));
            else
                EmitHeapCell(emit, heap, p, 0, () =>
                {
                    emit.LoadLocal(regs);
                    emit.LoadConstant(s1);
                    emit.LoadElement<Cell>();
                    emit.LoadField(CellDataField);
                });
            EmitHeapCell(emit, heap, p, 1, () => EmitRefBitsOf(emit, p, 1));
        }
        // Bind(home, Lis(p)): the store, and the trail when home is older than HB.
        var trailed = emit.DefineLabel($"gl_trailed_{NextLabelSeq()}");
        EmitHeapCell(emit, heap, home, 0, () =>
        {
            emit.LoadConstant(TagBits(Tag.Lis));
            EmitRefBitsOf(emit, p, 0);
            emit.Or();
        });
        if (!hotWrite)
        {
            emit.LoadLocal(home);
            EmitLoadEngineField(emit, EngHb);
            emit.BranchIfGreaterOrEqual(trailed);
            emit.LoadArgument(0);
            emit.LoadLocal(home);
            EmitHelperCall(emit, EngineTrailBindMethod);
        }
        emit.MarkLabel(trailed);
        switch (window)
        {
            case ListWindow.Plain:
                EmitSetUnifyMode(emit, writeMode: true, () => emit.LoadLocal(p));
                break;
            case ListWindow.VarXVarX:
                EmitRegisterBits(emit, regs, s1, () => EmitRefBitsOf(emit, p, 0));
                EmitRegisterBits(emit, regs, s2, () => EmitRefBitsOf(emit, p, 1));
                break;
            case ListWindow.ValXVarX:
                EmitRegisterBits(emit, regs, s2, () => EmitRefBitsOf(emit, p, 1));
                break;
        }
        emit.Branch(done);

        if (hotFail)
        {
            emit.MarkLabel(other);
            EmitBranchIfTagIn(emit, c, NeverAListTags, failLabel);
            emit.Branch(slow);
            emit.MarkLabel(otherRef);
            EmitBranchIfTagIn(emit, d, NeverAListTags, failLabel);
        }
        emit.MarkLabel(slow);
        if (!EmitColdExit(emit))   // ADR-061: a hot method leaves for the cold one
        {
            emit.LoadArgument(0);
            emit.LoadConstant(arg);
            if (window == ListWindow.Plain)
            {
                EmitHelperCall(emit, EngineGetListMethod);
            }
            else
            {
                emit.LoadConstant(s1);
                emit.LoadConstant(s2);
                EmitHelperCall(emit, window == ListWindow.VarXVarX
                    ? EngineGetListVarXVarXMethod : EngineGetListValXVarXMethod);
            }
            emit.BranchIfFalse(failLabel);
        }
        emit.MarkLabel(done);
        return true;
    }

    private static readonly MethodInfo RegisterAtMethod =
        typeof(Activation).GetMethod(nameof(Activation.RegisterAt))!;

    /// <summary>Pushes a reference to X[index] of the bank
    /// <paramref name="pushBank"/> leaves, for a constant index: below the
    /// bank's floor (<see cref="Activation.MinRegisterCount"/>) with no bounds
    /// check (<see cref="Activation.RegisterAt"/>), above it through
    /// <c>ldelema</c>.</summary>
    private static void EmitRegisterRef(IlEmit emit, Action pushBank, int index)
    {
        pushBank();
        emit.LoadConstant(index);
        if ((uint)index < Activation.MinRegisterCount) emit.Call(RegisterAtMethod);
        else emit.LoadElementAddress(typeof(Cell));
    }

    /// <summary>X[index] pushed, for a constant index: a plain read of the
    /// bank, as the register helpers read it.</summary>
    private static void EmitLoadRegisterConst(IlEmit emit, int index)
    {
        EmitRegisterRef(emit, () => EmitLoadEngineField(emit, EngRegisters), index);
        emit.LoadObject(typeof(Cell));
    }

    /// <summary>X[index] := the cell <paramref name="pushValue"/> leaves, for a
    /// constant index: below the bank's floor (<see
    /// cref="Activation.MinRegisterCount"/>) a plain store, with no capacity
    /// check and no slow path. The value must not grow the register bank.</summary>
    private static void EmitSetRegisterConst(IlEmit emit, int index, Action pushValue)
    {
        if (index >= 0 && index < Activation.MinRegisterCount && RegisterFileOf(emit) is not null)
        {
            EmitRegisterRef(emit, () => EmitLoadEngineField(emit, EngRegisters), index);
            pushValue();
            emit.StoreObject(typeof(Cell));
            return;
        }
        emit.LoadArgument(0);
        emit.LoadConstant(index);
        pushValue();
        EmitHelperCall(emit, EngineSetRegisterMethod);
    }

    /// <summary>Y[slot] pushed. With the frame in the method's locals, an
    /// element load at a constant offset from E.</summary>
    private static void EmitLoadY(IlEmit emit, int slot)
    {
        if (RegisterFileOf(emit) is { } rf && rf.Holds(MachineRegs.E | MachineRegs.StackArray))
        {
            EmitYAddress(emit, rf, slot);
            emit.LoadElement<Cell>();
            return;
        }
        emit.LoadArgument(0);
        emit.LoadConstant(slot);
        EmitHelperCall(emit, EngineGetYMethod);
    }

    /// <summary>Y[slot] := the cell <paramref name="pushValue"/> pushes, which
    /// must not move the frame stack: the array is loaded before it.</summary>
    private static void EmitStoreY(IlEmit emit, int slot, Action pushValue)
    {
        if (RegisterFileOf(emit) is { } rf && rf.Holds(MachineRegs.E | MachineRegs.StackArray))
        {
            EmitYAddress(emit, rf, slot);
            pushValue();
            emit.StoreElement<Cell>();
            return;
        }
        emit.LoadArgument(0);
        emit.LoadConstant(slot);
        pushValue();
        EmitHelperCall(emit, EngineSetYMethod);
    }

    private static void EmitYAddress(IlEmit emit, RegisterFile rf, int slot)
    {
        emit.LoadLocal(rf.Local(MachineRegs.StackArray));
        emit.LoadLocal(rf.Local(MachineRegs.E));
        emit.LoadConstant(Activation.EnvY1Offset + slot);
        emit.Add();
    }

    private static readonly MethodInfo EngineCellsIdenticalMethod =
        typeof(Activation).GetMethod(nameof(Activation.AreCellsIdentical))!;

    /// <summary><c>put_value Ya, A0; put_value Yb, A1; call_builtin ==/2</c> (or
    /// <c>\==/2</c>): the two slots compared as they are. The argument registers
    /// are written only when the code after the call may read them. The goal
    /// waits for what the head woke, as at the builtin's own call: a wake runs
    /// it from its first put, where no argument register is live.</summary>
    private static bool TryEmitSlotIdentity(IlEmit emit, byte[] code, int pc,
        int end, IReadOnlyList<CallSite> callSites, IlLabel failLabel, out int next)
    {
        next = pc;
        if (RegisterFileOf(emit) is null) return false;
        int size = OpcodeTable.Get(Opcode.PutValueY).Size;
        int pc2 = pc + size, pc3 = pc2 + size;
        if (pc3 >= end || (Opcode)code[pc2] != Opcode.PutValueY || (Opcode)code[pc3] != Opcode.CallBuiltin)
            return false;
        if (BytecodeIO.ReadInt32(code, pc + 5) != 0 || BytecodeIO.ReadInt32(code, pc2 + 5) != 1) return false;
        var entry = Shumway.Builtins.BuiltinsRegistry.GetById(BytecodeIO.ReadInt32(code, pc3 + 1));
        if (entry.Arity != 2 || entry.Name is not ("==" or "\\==")) return false;
        int slotA = BytecodeIO.ReadInt32(code, pc + 1), slotB = BytecodeIO.ReadInt32(code, pc2 + 1);
        int after = pc3 + OpcodeTable.Get(Opcode.CallBuiltin).Size;
        if (!SkipWakeTest())
        {
            EmitWakePoint(emit, 0, failLabel, pc);   // ADR-049
            WakeTested();
        }

        var a = emit.DeclareLocal<Cell>($"ident_a_{NextLabelSeq()}");
        var b = emit.DeclareLocal<Cell>($"ident_b_{NextLabelSeq()}");
        EmitLoadY(emit, slotA);
        emit.StoreLocal(a);
        EmitLoadY(emit, slotB);
        emit.StoreLocal(b);
        if (!RegisterDeadAfter(code, after, end, 0, callSites))
            EmitSetRegisterConst(emit, 0, () => emit.LoadLocal(a));
        if (!RegisterDeadAfter(code, after, end, 1, callSites))
            EmitSetRegisterConst(emit, 1, () => emit.LoadLocal(b));
        emit.LoadArgument(0);
        emit.LoadLocal(a);
        emit.LoadLocal(b);
        EmitHelperCall(emit, EngineCellsIdenticalMethod);
        if (entry.Name == "==") emit.BranchIfFalse(failLabel);
        else emit.BranchIfTrue(failLabel);
        next = after;
        return true;
    }

    /// <summary>Whether no instruction from <paramref name="pc"/> on reads
    /// argument register <paramref name="reg"/> before writing it: a put into
    /// it, or a call or execute of lower arity (a call clobbers the registers
    /// above its arguments), or the end of the clause. Any other instruction
    /// counts as a read.</summary>
    private static bool RegisterDeadAfter(byte[] code, int pc, int end, int reg,
        IReadOnlyList<CallSite> callSites)
    {
        while (pc < end)
        {
            var op = (Opcode)code[pc];
            switch (op)
            {
                case Opcode.PutValueY or Opcode.PutVariableY or Opcode.PutAtom or Opcode.PutInteger
                    or Opcode.PutFloat:
                    if (BytecodeIO.ReadInt32(code, pc + 5) == reg) return true;
                    break;
                case Opcode.PutNil:
                    if (BytecodeIO.ReadInt32(code, pc + 1) == reg) return true;
                    break;
                case Opcode.PutValueX:
                    if (BytecodeIO.ReadInt32(code, pc + 1) == reg) return false;
                    if (BytecodeIO.ReadInt32(code, pc + 5) == reg) return true;
                    break;
                case Opcode.PutVariableX:
                    if (BytecodeIO.ReadInt32(code, pc + 1) == reg || BytecodeIO.ReadInt32(code, pc + 5) == reg)
                        return true;
                    break;
                case Opcode.Call or Opcode.Execute:
                {
                    int fid = FindCallSiteFunctorId(callSites, pc);
                    return fid >= 0 && reg >= FunctorTable.Lookup(fid).Arity;
                }
                case Opcode.Proceed or Opcode.DeallocateProceed:
                    return true;
                case Opcode.Deallocate or Opcode.Allocate:
                    break;
                default:
                    return false;
            }
            pc += OpcodeTable.Get(op).Size;
        }
        return false;
    }

    /// <summary>SetRegister over the register array's field (or the region's
    /// local, when it holds it): the store when the index is in the bank, the
    /// method when the bank must grow. The stack holds [activation, index, cell].</summary>
    private static bool TryEmitSetRegister(IlEmit emit, RegisterFile rf)
    {
        if (!InlineUnify) return false;
        var value = rf.Temp(typeof(Cell), KU);
        var idx = rf.Temp(typeof(int), KU + 2);
        var act = rf.Temp(typeof(Activation), 0);
        var regs = rf.Temp(typeof(Cell[]), KU);
        var slow = emit.DefineLabel($"setreg_slow_{NextLabelSeq()}");
        var done = emit.DefineLabel($"setreg_done_{NextLabelSeq()}");
        emit.StoreLocal(value);
        emit.StoreLocal(idx);
        emit.StoreLocal(act);
        EmitLoadEngineField(emit, EngRegisters);
        emit.StoreLocal(regs);
        emit.LoadLocal(idx);
        emit.LoadLocal(regs);
        emit.LoadLength<Cell>();
        emit.Convert<int>();
        emit.BranchIfGreaterOrEqual(slow);
        emit.LoadLocal(regs);
        emit.LoadLocal(idx);
        emit.LoadLocal(value);
        emit.StoreElement<Cell>();
        emit.Branch(done);
        emit.MarkLabel(slow);
        if (!EmitColdExit(emit))
        {
            emit.LoadLocal(act);
            emit.LoadLocal(idx);
            emit.LoadLocal(value);
            EmitRowCall(emit, rf, EngineSetRegisterMethod);
        }
        emit.MarkLabel(done);
        return true;
    }

    /// <summary>UnifyRegisterWithCell(reg, value), with the activation, the
    /// register and the cell on the stack: a register holding the value, or a
    /// reference to a plain unbound variable (bound here, with the trail when
    /// it is older than HB) or to the value. Anything else takes the helper.
    /// Leaves the result.</summary>
    private static bool TryEmitUnifyRegisterWithCell(IlEmit emit, RegisterFile rf)
    {
        if (!InlineUnify || !InlineUnifyRegisterWithCell) return false;
        // ADR-061: where a slow path calls anyway (no cold exit: an inlined
        // fact), one copy per method, entered by a branch and left by a switch.
        if (_cps is { } shared && !CpsHotExit)
        {
            shared.UrcValue ??= emit.DeclareLocal<Cell>("urc_shared_value");
            shared.UrcReg ??= emit.DeclareLocal<int>("urc_shared_reg");
            shared.UrcRet ??= emit.DeclareLocal<int>("urc_shared_ret");
            shared.UrcResult ??= emit.DeclareLocal<bool>("urc_shared_result");
            shared.UrcEntry ??= emit.DefineLabel("urc_shared");
            var back = emit.DefineLabel($"urc_back_{NextLabelSeq()}");
            emit.StoreLocal(shared.UrcValue);
            emit.StoreLocal(shared.UrcReg);
            emit.Pop();
            emit.LoadConstant(shared.UrcReturns.Count);
            emit.StoreLocal(shared.UrcRet);
            shared.UrcReturns.Add(back);
            emit.Branch(shared.UrcEntry);
            emit.MarkLabel(back);
            emit.LoadLocal(shared.UrcResult);
            return true;
        }
        EmitUnifyRegisterWithCellBody(emit, rf, sharedIn: null);
        return true;
    }

    /// <summary>The shared copy, after the method's code (see above).</summary>
    private static void EmitSharedUnifyRegisterWithCell(IlEmit emit, CpsEmitContext c)
    {
        if (c.UrcEntry is not { } entry || c.UrcReturns.Count == 0) return;
        var rf = RegisterFileOf(emit)!;
        emit.MarkLabel(entry);
        emit.LoadArgument(0);
        emit.LoadLocal(c.UrcReg!);
        emit.LoadLocal(c.UrcValue!);
        EmitUnifyRegisterWithCellBody(emit, rf, sharedIn: c);
        emit.StoreLocal(c.UrcResult!);
        emit.LoadLocal(c.UrcRet!);
        emit.Switch(c.UrcReturns.ToArray());
        emit.Branch(c.UrcReturns[0]);   // out of range: no site stores one
    }

    private static void EmitUnifyRegisterWithCellBody(IlEmit emit, RegisterFile rf,
        CpsEmitContext? sharedIn)
    {
        var value = rf.Temp(typeof(Cell), KU);
        var reg = rf.Temp(typeof(int), KU);
        var home = rf.Temp(typeof(int), KU + 1);
        var bits = rf.Temp(typeof(long), KU);
        var c = rf.Temp(typeof(long), KU + 1);
        var regs = rf.Temp(typeof(Cell[]), KU);
        var heap = rf.Temp(typeof(Cell[]), KU + 1);
        var bind = emit.DefineLabel($"urc_bind_{NextLabelSeq()}");
        var yes = emit.DefineLabel($"urc_yes_{NextLabelSeq()}");
        var slow = emit.DefineLabel($"urc_slow_{NextLabelSeq()}");
        var done = emit.DefineLabel($"urc_done_{NextLabelSeq()}");
        var trailed = emit.DefineLabel($"urc_trailed_{NextLabelSeq()}");
        // A hot method's slow path leaves for the cold method: two distinct
        // constants fail here instead. The test is off the paths of the same
        // constant and of a variable.
        bool hot = sharedIn is null && CpsHotExit;
        var other = hot ? emit.DefineLabel($"urc_other_{NextLabelSeq()}") : slow;

        emit.StoreLocal(value);
        emit.StoreLocal(reg);
        emit.Pop();
        emit.LoadLocal(value);
        emit.LoadField(CellDataField);
        emit.StoreLocal(bits);
        EmitLoadEngineField(emit, EngRegisters);
        emit.StoreLocal(regs);
        emit.LoadLocal(reg);
        emit.LoadLocal(regs);
        emit.LoadLength<Cell>();
        emit.Convert<int>();
        emit.BranchIfGreaterOrEqual(slow);
        // c := X[reg]; the value itself, or a reference followed one step.
        emit.LoadLocal(regs);
        emit.LoadLocal(reg);
        emit.LoadElement<Cell>();
        emit.LoadField(CellDataField);
        emit.StoreLocal(c);
        emit.LoadLocal(c);
        emit.LoadLocal(bits);
        emit.BranchIfEqual(yes);
        EmitTagIs(emit, c, Tag.Ref);
        emit.BranchIfFalse(other);
        EmitLoadEngineField(emit, EngHeap);
        emit.StoreLocal(heap);
        // As get_list: a hot method follows the whole chain.
        var deref = emit.DefineLabel($"urc_deref_{NextLabelSeq()}");
        if (hot) emit.MarkLabel(deref);
        emit.LoadLocal(c);
        emit.Convert<int>();
        emit.StoreLocal(home);
        emit.LoadLocal(heap);
        emit.LoadLocal(home);
        emit.LoadElement<Cell>();
        emit.LoadField(CellDataField);
        emit.StoreLocal(c);
        emit.LoadLocal(c);
        emit.LoadLocal(bits);
        emit.BranchIfEqual(yes);
        // A plain unbound variable is a Ref to itself.
        EmitTagIs(emit, c, Tag.Ref);
        emit.BranchIfFalse(other);
        emit.LoadLocal(c);
        emit.Convert<int>();
        emit.LoadLocal(home);
        emit.BranchIfEqual(bind);
        emit.Branch(hot ? deref : slow);

        // Bind(home, value): the store, and the trail when home is older than HB.
        emit.MarkLabel(bind);
        if (hot) EmitHotTrail(emit, home, slow);
        EmitHeapCell(emit, heap, home, 0, () => emit.LoadLocal(bits));
        if (!hot)
        {
            emit.LoadLocal(home);
            EmitLoadEngineField(emit, EngHb);
            emit.BranchIfGreaterOrEqual(trailed);
            emit.LoadArgument(0);
            emit.LoadLocal(home);
            EmitHelperCall(emit, EngineTrailBindMethod);
        }
        emit.MarkLabel(trailed);
        emit.MarkLabel(yes);
        emit.LoadConstant(true);
        emit.Branch(done);

        if (hot)
        {
            // c is neither the constant nor a reference: with an atom or a
            // small integer for the constant (it is its bits), a cell of
            // these tags is another term.
            var no = emit.DefineLabel($"urc_no_{NextLabelSeq()}");
            var immediate = emit.DefineLabel($"urc_imm_{NextLabelSeq()}");
            emit.MarkLabel(other);
            EmitBranchIfTagIn(emit, bits, ImmediateTags, immediate);
            emit.Branch(slow);
            emit.MarkLabel(immediate);
            EmitBranchIfTagIn(emit, c, NeverAnotherImmediateTags, no);
            emit.Branch(slow);
            emit.MarkLabel(no);
            emit.LoadConstant(false);
            emit.Branch(done);
        }

        emit.MarkLabel(slow);
        if (sharedIn is not null || !EmitColdExit(emit))
        {
            emit.LoadArgument(0);
            emit.LoadLocal(reg);
            emit.LoadLocal(value);
            EmitRowCall(emit, rf, EngineUnifyMethod);
        }
        emit.MarkLabel(done);
    }

    /// <summary>Pushes whether the tag of the raw bits in <paramref name="bits"/> is <paramref name="tag"/>.</summary>
    private static void EmitTagIs(IlEmit emit, IlLocal bits, Tag tag)
    {
        emit.LoadLocal(bits);
        emit.LoadConstant(Cell.TagShift);
        emit.UnsignedShiftRight();
        emit.LoadConstant((long)tag);
        emit.CompareEqual();
    }

    /// <summary>Ref(base + offset) as raw bits: the Ref tag is 0.</summary>
    private static void EmitRefBitsOf(IlEmit emit, IlLocal @base, int offset)
    {
        emit.LoadLocal(@base);
        if (offset != 0)
        {
            emit.LoadConstant(offset);
            emit.Add();
        }
        emit.Convert<uint>();
        emit.Convert<ulong>();
    }

    /// <summary>heap[base + offset] := a cell of the raw bits <paramref name="pushBits"/> leaves.</summary>
    private static void EmitHeapCell(IlEmit emit, IlLocal heap,
        IlLocal @base, int offset, Action pushBits)
    {
        var cell = RegisterFileOf(emit)!.Temp(typeof(Cell), KU + 1);
        emit.LoadLocalAddress(cell);
        pushBits();
        emit.StoreField(CellDataField);
        emit.LoadLocal(heap);
        emit.LoadLocal(@base);
        if (offset != 0)
        {
            emit.LoadConstant(offset);
            emit.Add();
        }
        emit.LoadLocal(cell);
        emit.StoreElement<Cell>();
    }

    /// <summary>X[slot] := a cell of the raw bits <paramref name="pushBits"/> leaves.</summary>
    private static void EmitRegisterBits(IlEmit emit, IlLocal regs,
        int slot, Action pushBits)
    {
        EmitRegisterRef(emit, () => emit.LoadLocal(regs), slot);
        pushBits();
        emit.StoreField(CellDataField);
    }

    /// <summary>X[slot] := heap[p + offset], a bare ATTVAR taken as a Ref to
    /// its home, as unify_variable_x reads it.</summary>
    private static void EmitRegisterFromHeap(IlEmit emit, IlLocal regs,
        IlLocal heap, int slot, IlLocal p, int offset, RegisterFile rf)
    {
        var bits = rf.Temp(typeof(long), KU + 2);
        var plain = emit.DefineLabel($"glv_plain_{NextLabelSeq()}");
        emit.LoadLocal(heap);
        emit.LoadLocal(p);
        if (offset != 0)
        {
            emit.LoadConstant(offset);
            emit.Add();
        }
        emit.LoadElement<Cell>();
        emit.LoadField(CellDataField);
        emit.StoreLocal(bits);
        EmitTagIs(emit, bits, Tag.AttVar);
        emit.BranchIfFalse(plain);
        EmitRefBitsOf(emit, p, offset);
        emit.StoreLocal(bits);
        emit.MarkLabel(plain);
        EmitRegisterBits(emit, regs, slot, () => emit.LoadLocal(bits));
    }

    /// <summary>The unify mode get_list leaves: reserved write off, write mode
    /// as given, the unify pointer at the value <paramref name="pushPointer"/> pushes.</summary>
    private static void EmitSetUnifyMode(IlEmit emit, bool writeMode, Action pushPointer)
    {
        emit.LoadArgument(0);
        emit.LoadConstant(false);
        emit.StoreField(EngReservedWrite);
        emit.LoadArgument(0);
        emit.LoadConstant(writeMode);
        emit.StoreField(EngWriteMode);
        emit.LoadArgument(0);
        pushPointer();
        emit.StoreField(EngUnifyPointer);
    }
}
