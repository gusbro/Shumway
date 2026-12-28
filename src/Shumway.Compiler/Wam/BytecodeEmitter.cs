using Shumway.Core;

namespace Shumway.Compiler.Wam;

/// <summary>
/// Small helper for assembling a byte buffer of WAM bytecode. Each typed
/// <c>Emit*</c> method writes the opcode followed by its operands in the
/// little-endian unaligned encoding defined in ADR-006, matching what the
/// interpreter expects to read.
///
/// <para>The emitter doesn't validate that operand values fit in 32 bits — the
/// compiler should reject literal integers that overflow earlier. It does track
/// the current write position via the <see cref="Position"/> property so the
/// caller can record label offsets for back-patching.</para>
/// </summary>
public sealed class BytecodeEmitter
{
    private readonly Buffer _bytes = new();

    public int Position => _bytes.Count;

    public byte[] ToBytes() => _bytes.ToArray();

    /// <summary>The emitter's own array: its first <see cref="Position"/>
    /// bytes are the code so far, until the next emit or
    /// <see cref="Reset"/>. For a caller that copies the code where it goes
    /// and keeps no array of it.</summary>
    public byte[] Buffered => _bytes.Bytes;

    /// <summary>Empties the emitter for another clause: a caller that
    /// compiles clause after clause keeps one.</summary>
    public void Reset()
    {
        _bytes.Clear();
        _lastUnifyVoidPos = -1;
    }

    // The bytes so far, in an array the emitter keeps: an operand is written
    // as one word, and Reset leaves the array for the next clause.
    private sealed class Buffer
    {
        private byte[] _array = new byte[64];

        public byte[] Bytes => _array;

        public int Count { get; private set; }

        public byte this[int index]
        {
            get
            {
                if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
                return _array[index];
            }
            set
            {
                if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
                _array[index] = value;
            }
        }

        public void Add(byte value)
        {
            if (Count == _array.Length) Grow(Count + 1);
            _array[Count++] = value;
        }

        public void AddInt32(int value)
        {
            if (Count + 4 > _array.Length) Grow(Count + 4);
            BytecodeIO.WriteInt32(_array, Count, value);
            Count += 4;
        }

        public void AddInt64(long value)
        {
            if (Count + 8 > _array.Length) Grow(Count + 8);
            BytecodeIO.WriteInt64(_array, Count, value);
            Count += 8;
        }

        public void AddRange(byte[] bytes)
        {
            if (Count + bytes.Length > _array.Length) Grow(Count + bytes.Length);
            Array.Copy(bytes, 0, _array, Count, bytes.Length);
            Count += bytes.Length;
        }

        public byte[] ToArray()
        {
            var copy = new byte[Count];
            Array.Copy(_array, copy, Count);
            return copy;
        }

        // An array one large clause grew is not kept for the clauses after it.
        public void Clear()
        {
            Count = 0;
            if (_array.Length > 1 << 16) _array = new byte[64];
        }

        private void Grow(int needed) => Array.Resize(ref _array, Math.Max(needed, _array.Length * 2));
    }

    // ---------- Control flow ----------

    public void EmitHalt() => _bytes.Add((byte)Opcode.Halt);

    public void EmitProceed() => _bytes.Add((byte)Opcode.Proceed);

    public void EmitCall(int targetAddress, int numLivePermanents)
    {
        _bytes.Add((byte)Opcode.Call);
        EmitInt(targetAddress);
        EmitInt(numLivePermanents);
    }

    public void EmitExecute(int targetAddress)
    {
        _bytes.Add((byte)Opcode.Execute);
        EmitInt(targetAddress);
    }

    /// <summary>ADR-035 — the debuggable last call. Call-shaped (address + live
    /// permanent count) so the linker's in-place Call → CallBuiltin rewrite fits
    /// it; the caller must emit the return stub (deallocate_proceed) right
    /// after.</summary>
    public void EmitDebugLastCall(int targetAddress, int numLivePermanents)
    {
        _bytes.Add((byte)Opcode.DebugLastCall);
        EmitInt(targetAddress);
        EmitInt(numLivePermanents);
    }

    /// <summary>ADR-035 — the port an inline goal (`!`, `is`, `=`, a comparison)
    /// otherwise never raises. One byte, emitted in front of the goal's code,
    /// compile_mode=debug only.</summary>
    public void EmitDebugPort() => _bytes.Add((byte)Opcode.DebugPort);

    public void EmitCallBuiltin(int builtinId, int numLivePermanents)
    {
        _bytes.Add((byte)Opcode.CallBuiltin);
        EmitInt(builtinId);
        EmitInt(numLivePermanents);
    }

    public void EmitAllocate(int numPermanents)
    {
        _bytes.Add((byte)Opcode.Allocate);
        EmitInt(numPermanents);
    }

    public void EmitDeallocate() => _bytes.Add((byte)Opcode.Deallocate);

    /// <summary>fused Allocate+GetLevel (clause prologue with
    /// deep cut). Replaces the 5+5=10 bytes of two separate opcodes with
    /// a single 10-byte instruction in canonical layout
    /// <c>[op:1] [count:4] [slot:4] [Nop:1]</c>. The interpreter dispatch
    /// is halved for the most common prologue pattern in indexed
    /// predicates (14M occurrences per Blint run).</summary>
    public void EmitAllocateGetLevel(int numPermanents, int slot)
    {
        _bytes.Add((byte)Opcode.AllocateGetLevel);
        EmitInt(numPermanents);
        EmitInt(slot);
        _bytes.Add((byte)Opcode.Nop);
    }

    /// <summary>fused Deallocate+Proceed (clause epilogue
    /// when the frame was allocated). 2-byte layout
    /// <c>[op:1] [Nop:1]</c>; the interpreter handler does deallocate +
    /// the full proceed semantics (FlushPendingWakeups + SetPc(Cp), with
    /// Cp&lt;0 → Halted). 6.7M occurrences per Blint run.</summary>
    public void EmitDeallocateProceed()
    {
        _bytes.Add((byte)Opcode.DeallocateProceed);
        _bytes.Add((byte)Opcode.Nop);
    }

    // ---------- Choice-point dispatch ----------

    public void EmitTryMeElse(int nextClauseAddress, int arity)
    {
        _bytes.Add((byte)Opcode.TryMeElse);
        EmitInt(nextClauseAddress);
        EmitInt(arity);
    }

    public void EmitRetryMeElse(int nextClauseAddress)
    {
        _bytes.Add((byte)Opcode.RetryMeElse);
        EmitInt(nextClauseAddress);
    }

    public void EmitTrustMe() => _bytes.Add((byte)Opcode.TrustMe);

    /// <summary>ADR-007, amendment: the target of an index for a call no
    /// clause can match.</summary>
    public void EmitFail() => _bytes.Add((byte)Opcode.Fail);

    /// <summary>ADR-025 — unconditional intra-predicate branch. The target is a
    /// clause-local address at emit time; PredicateCompiler shifts it to
    /// predicate-local and the linker to program-absolute (dispatch site).</summary>
    public void EmitJump(int targetAddress)
    {
        _bytes.Add((byte)Opcode.Jump);
        EmitInt(targetAddress);
    }

    /// <summary>Overwrites the 4 bytes at <paramref name="position"/> with
    /// <paramref name="value"/> — back-patching a forward branch target
    /// (ADR-025 inline if-then-else).</summary>
    public void PatchInt32(int position, int value)
    {
        _bytes[position] = (byte)value;
        _bytes[position + 1] = (byte)(value >> 8);
        _bytes[position + 2] = (byte)(value >> 16);
        _bytes[position + 3] = (byte)(value >> 24);
    }

    /// <summary>1-byte no-op (ADR-015 chunk C step 4) — padding bytes for
    /// asserta's in-place rewrite of a clause's chain instruction.</summary>
    public void EmitNop() => _bytes.Add((byte)Opcode.Nop);

    /// <summary>ADR-015 chunk C — samples the host's <c>DbGeneration</c>
    /// into <c>engine.CurrentViewGen</c>. Emitted at the entry of every
    /// dynamic predicate so the surrounding <c>try_me_else</c> captures
    /// the call's view-generation into the choice point.</summary>
    public void EmitEnterDynamic() => _bytes.Add((byte)Opcode.EnterDynamic);

    /// <summary>ADR-015 chunk C — per-clause visibility filter for a
    /// dynamic predicate. Backtracks if the captured view-gen lies outside
    /// the half-open range <c>[born, died)</c>. <c>retract</c> patches the
    /// <c>died</c> slot in place.</summary>
    public void EmitCheckVisible(long born, long died)
    {
        _bytes.Add((byte)Opcode.CheckVisible);
        _bytes.AddInt64(born);
        _bytes.AddInt64(died);
    }

    /// <summary>Indexed try: create a CP whose BP is the next opcode and jump
    /// to <paramref name="targetAddress"/>. Used in the body of an indexing
    /// bucket where each instruction points at a specific candidate
    /// clause.</summary>
    public void EmitTry(int targetAddress, int arity)
    {
        _bytes.Add((byte)Opcode.Try);
        EmitInt(targetAddress);
        EmitInt(arity);
    }

    public void EmitRetry(int targetAddress)
    {
        _bytes.Add((byte)Opcode.Retry);
        EmitInt(targetAddress);
    }

    public void EmitTrust(int targetAddress)
    {
        _bytes.Add((byte)Opcode.Trust);
        EmitInt(targetAddress);
    }

    // ---------- First-argument indexing ----------

    public void EmitSwitchOnTerm(int varAddr, int constAddr, int listAddr, int structAddr)
    {
        _bytes.Add((byte)Opcode.SwitchOnTerm);
        EmitInt(varAddr);
        EmitInt(constAddr);
        EmitInt(listAddr);
        EmitInt(structAddr);
    }

    public void EmitSwitchOnAtom(int tableId)
    {
        _bytes.Add((byte)Opcode.SwitchOnAtom);
        EmitInt(tableId);
    }

    public void EmitSwitchOnInteger(int tableId)
    {
        _bytes.Add((byte)Opcode.SwitchOnInteger);
        EmitInt(tableId);
    }

    public void EmitSwitchOnStructure(int tableId)
    {
        _bytes.Add((byte)Opcode.SwitchOnStructure);
        EmitInt(tableId);
    }

    // ---------- Multi-arg indexing ----------

    public void EmitSwitchOnArg(int argIdx, int varAddr, int constAddr, int listAddr, int structAddr)
    {
        _bytes.Add((byte)Opcode.SwitchOnArg);
        EmitInt(argIdx);
        EmitInt(varAddr);
        EmitInt(constAddr);
        EmitInt(listAddr);
        EmitInt(structAddr);
    }

    public void EmitSwitchOnAtomArg(int argIdx, int tableId)
    {
        _bytes.Add((byte)Opcode.SwitchOnAtomArg);
        EmitInt(argIdx);
        EmitInt(tableId);
    }

    public void EmitSwitchOnIntegerArg(int argIdx, int tableId)
    {
        _bytes.Add((byte)Opcode.SwitchOnIntegerArg);
        EmitInt(argIdx);
        EmitInt(tableId);
    }

    public void EmitSwitchOnStructureArg(int argIdx, int tableId)
    {
        _bytes.Add((byte)Opcode.SwitchOnStructureArg);
        EmitInt(argIdx);
        EmitInt(tableId);
    }

    // ADR-027 — second-level (sub-argument) indexing. Dispatch on a sub-term
    // reached by a bounded path (sub0, then sub1 if >= 0) from X[argIdx].
    public void EmitSwitchOnAtomSub(int argIdx, int sub0, int sub1, int tableId)
    {
        _bytes.Add((byte)Opcode.SwitchOnAtomSub);
        EmitInt(argIdx);
        EmitInt(sub0);
        EmitInt(sub1);
        EmitInt(tableId);
    }

    public void EmitSwitchOnIntegerSub(int argIdx, int sub0, int sub1, int tableId)
    {
        _bytes.Add((byte)Opcode.SwitchOnIntegerSub);
        EmitInt(argIdx);
        EmitInt(sub0);
        EmitInt(sub1);
        EmitInt(tableId);
    }

    // ADR-028 — structure-keyed sub: same walk, functor-keyed table.
    public void EmitSwitchOnStructureSub(int argIdx, int sub0, int sub1, int tableId)
    {
        _bytes.Add((byte)Opcode.SwitchOnStructureSub);
        EmitInt(argIdx);
        EmitInt(sub0);
        EmitInt(sub1);
        EmitInt(tableId);
    }

    // ---------- Cut family ----------

    public void EmitNeckCut() => _bytes.Add((byte)Opcode.NeckCut);

    public void EmitGetLevel(int permSlot)
    {
        _bytes.Add((byte)Opcode.GetLevel);
        EmitInt(permSlot);
    }

    /// <summary>ADR-025 — capture current B (not B0) as the inline-ITE
    /// commit barrier.</summary>
    public void EmitGetLevelB(int permSlot)
    {
        _bytes.Add((byte)Opcode.GetLevelB);
        EmitInt(permSlot);
    }

    public void EmitCut(int permSlot)
    {
        _bytes.Add((byte)Opcode.Cut);
        EmitInt(permSlot);
    }

    /// <summary>ADR-037 — soft cut: neutralise the else choice point named by
    /// <paramref name="permSlot"/> (captured by a <c>get_level_b</c> emitted
    /// after the <c>try_me_else</c>), committing an inline
    /// <c>( Cond *-&gt; Then ; Else )</c> while leaving the condition's choice
    /// points intact.</summary>
    public void EmitSoftCut(int permSlot)
    {
        _bytes.Add((byte)Opcode.SoftCut);
        EmitInt(permSlot);
    }

    /// <summary>Appends a raw byte sequence (typically a single clause's compiled
    /// bytecode) to the emitter's buffer. Used by <c>PredicateCompiler</c> when
    /// inlining each clause's body between the choice-point dispatch
    /// instructions.</summary>
    public void AppendBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        _bytes.AddRange(bytes);
    }

    // ---------- Meta ----------

    /// <summary>Emits a <see cref="Opcode.Meta"/> instruction carrying a
    /// <see cref="MetaSubOpcode.DbgInfo"/> sub-byte and a 4-byte entry id
    /// payload. The interpreter treats Meta as a runtime no-op; the
    /// payload is consumed by the stack-trace path to find each clause's
    /// source position.</summary>
    public void EmitMetaDbgInfo(int entryId)
    {
        _bytes.Add((byte)Opcode.Meta);
        _bytes.Add((byte)MetaSubOpcode.DbgInfo);
        EmitInt(entryId);
    }

    // ---------- Get-family (head matching) ----------

    public void EmitGetVariableX(int destSlot, int argSlot)
    {
        _bytes.Add((byte)Opcode.GetVariableX);
        EmitInt(destSlot);
        EmitInt(argSlot);
    }

    public void EmitGetValueX(int srcSlot, int argSlot)
    {
        _bytes.Add((byte)Opcode.GetValueX);
        EmitInt(srcSlot);
        EmitInt(argSlot);
    }

    public void EmitGetAtom(int atomId, int argSlot)
    {
        _bytes.Add((byte)Opcode.GetAtom);
        EmitInt(atomId);
        EmitInt(argSlot);
    }

    public void EmitGetInteger(int value, int argSlot)
    {
        _bytes.Add((byte)Opcode.GetInteger);
        EmitInt(value);
        EmitInt(argSlot);
    }

    public void EmitGetNil(int argSlot)
    {
        _bytes.Add((byte)Opcode.GetNil);
        EmitInt(argSlot);
    }

    public void EmitGetStructure(int functorId, int argSlot)
    {
        _bytes.Add((byte)Opcode.GetStructure);
        EmitInt(functorId);
        EmitInt(argSlot);
    }

    public void EmitGetList(int argSlot)
    {
        _bytes.Add((byte)Opcode.GetList);
        EmitInt(argSlot);
    }

    public void EmitGetFloat(int floatLitId, int argSlot)
    {
        _bytes.Add((byte)Opcode.GetFloat);
        EmitInt(floatLitId);
        EmitInt(argSlot);
    }

    public void EmitGetBigInt(int bigIntLitId, int argSlot)
    {
        _bytes.Add((byte)Opcode.GetBigInt);
        EmitInt(bigIntLitId);
        EmitInt(argSlot);
    }

    /// <summary>ADR-039: the two ids name the numerator and the denominator in
    /// the BigInt pool.</summary>
    public void EmitGetRational(int numLitId, int denLitId, int argSlot)
    {
        _bytes.Add((byte)Opcode.GetRational);
        EmitInt(numLitId);
        EmitInt(denLitId);
        EmitInt(argSlot);
    }

    public void EmitGetPstr(int stringLitId, int argSlot)
    {
        _bytes.Add((byte)Opcode.GetPstr);
        EmitInt(stringLitId);
        EmitInt(argSlot);
    }

    public void EmitGetVariableY(int destPermSlot, int argSlot)
    {
        _bytes.Add((byte)Opcode.GetVariableY);
        EmitInt(destPermSlot);
        EmitInt(argSlot);
    }

    public void EmitGetValueY(int srcPermSlot, int argSlot)
    {
        _bytes.Add((byte)Opcode.GetValueY);
        EmitInt(srcPermSlot);
        EmitInt(argSlot);
    }

    // ---------- Put-family (argument preparation for calls) ----------

    public void EmitPutVariableX(int destSlot, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutVariableX);
        EmitInt(destSlot);
        EmitInt(argSlot);
    }

    public void EmitPutValueX(int srcSlot, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutValueX);
        EmitInt(srcSlot);
        EmitInt(argSlot);
    }

    public void EmitPutAtom(int atomId, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutAtom);
        EmitInt(atomId);
        EmitInt(argSlot);
    }

    public void EmitPutInteger(int value, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutInteger);
        EmitInt(value);
        EmitInt(argSlot);
    }

    // ADR-018 — arithmetic instruction set. kind/op/rel are widened to 4-byte
    // ints so the uniform int-operand framework reads them.
    public void EmitAEvalPush(int kind, int operand)
    {
        _bytes.Add((byte)Opcode.AEvalPush);
        EmitInt(kind);
        EmitInt(operand);
    }

    public void EmitAEvalBin(int op)
    {
        _bytes.Add((byte)Opcode.AEvalBin);
        EmitInt(op);
    }

    public void EmitAEvalUn(int op)
    {
        _bytes.Add((byte)Opcode.AEvalUn);
        EmitInt(op);
    }

    public void EmitAEvalIs(int kind, int target)
    {
        _bytes.Add((byte)Opcode.AEvalIs);
        EmitInt(kind);
        EmitInt(target);
    }

    public void EmitAEvalCmp(int rel)
    {
        _bytes.Add((byte)Opcode.AEvalCmp);
        EmitInt(rel);
    }

    // Compact encoding: the three operand kinds (each ≤ 6) and the
    // op / rel (each ≤ a byte) pack into a single 32-bit word; only the three
    // values keep their own 4-byte words. a_int_bin: 29 → 17 bytes; a_int_cmp:
    // 21 → 13. Packed word — a_int_bin: aKind | bKind<<8 | tKind<<16 | op<<24;
    // a_int_cmp: aKind | bKind<<8 | rel<<16. Decoders mask with >>shift & 0xFF.
    public void EmitAIntBin(int op, int aKind, int aVal, int bKind, int bVal, int tKind, int tVal)
    {
        _bytes.Add((byte)Opcode.AIntBin);
        EmitInt(aKind | (bKind << 8) | (tKind << 16) | (op << 24));
        EmitInt(aVal);
        EmitInt(bVal);
        EmitInt(tVal);
    }

    public void EmitAIntCmp(int rel, int aKind, int aVal, int bKind, int bVal)
    {
        _bytes.Add((byte)Opcode.AIntCmp);
        EmitInt(aKind | (bKind << 8) | (rel << 16));
        EmitInt(aVal);
        EmitInt(bVal);
    }

    public void EmitPutNil(int argSlot)
    {
        _bytes.Add((byte)Opcode.PutNil);
        EmitInt(argSlot);
    }

    public void EmitPutStructure(int functorId, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutStructure);
        EmitInt(functorId);
        EmitInt(argSlot);
    }

    public void EmitPutList(int argSlot)
    {
        _bytes.Add((byte)Opcode.PutList);
        EmitInt(argSlot);
    }

    /// <summary>The widest structure <see cref="EmitPutStructureR"/> has room
    /// for in its operand.</summary>
    public const int MaxReservedArity = 127;

    /// <summary>ADR-020 <c>put_structure_r</c>: reserve-upfront root for a term
    /// tree with a non-last nested compound. The reserve size (<paramref
    /// name="argCount"/> = the structure's arity) is baked, packed with the
    /// register index into one word (reg in the low 24 bits, count in the high
    /// byte, which is read with its sign). The runtime never looks the arity
    /// up.</summary>
    public void EmitPutStructureR(int functorId, int argSlot, int argCount)
    {
        if (argCount > MaxReservedArity) throw new ArgumentOutOfRangeException(nameof(argCount));
        _bytes.Add((byte)Opcode.PutStructureR);
        EmitInt(functorId);
        EmitInt((argSlot & 0xFFFFFF) | (argCount << 24));
    }

    /// <summary>ADR-020 <c>put_list_r</c>: reserve-upfront cons root (always
    /// reserves 2 cells).</summary>
    public void EmitPutListR(int argSlot)
    {
        _bytes.Add((byte)Opcode.PutListR);
        EmitInt(argSlot);
    }

    public void EmitPutFloat(int floatLitId, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutFloat);
        EmitInt(floatLitId);
        EmitInt(argSlot);
    }

    public void EmitPutRational(int numLitId, int denLitId, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutRational);
        EmitInt(numLitId);
        EmitInt(denLitId);
        EmitInt(argSlot);
    }

    public void EmitPutBigInt(int bigIntLitId, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutBigInt);
        EmitInt(bigIntLitId);
        EmitInt(argSlot);
    }

    public void EmitPutPstr(int stringLitId, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutPstr);
        EmitInt(stringLitId);
        EmitInt(argSlot);
    }

    /// <summary>ADR-063: <c>put_blit</c>, the image to copy and the register
    /// that takes the term.</summary>
    public void EmitPutBlit(int imageLitId, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutBlit);
        EmitInt(imageLitId);
        EmitInt(argSlot);
    }

    /// <summary>ADR-063, heads. Returns the instruction's position: the image
    /// id (at +1) and the skip target (at +9) are patched after the stream.</summary>
    public int EmitGetBlit(int imageLitId, int argSlot)
    {
        int pos = Position;
        _bytes.Add((byte)Opcode.GetBlit);
        EmitInt(imageLitId);
        EmitInt(argSlot);
        EmitInt(0);
        return pos;
    }

    /// <summary>ADR-063, heads. Returns the instruction's position: the target
    /// (at +5) is patched after the part's stream.</summary>
    public int EmitSkipIfCopied(int slot)
    {
        int pos = Position;
        _bytes.Add((byte)Opcode.SkipIfCopied);
        EmitInt(slot);
        EmitInt(0);
        return pos;
    }

    /// <summary>ADR-063, heads. Returns the instruction's position: the image
    /// id (at +1) and the target (at +9) are patched after the part's stream.</summary>
    public int EmitUnifyBlit(int imageLitId, int slot)
    {
        int pos = Position;
        _bytes.Add((byte)Opcode.UnifyBlit);
        EmitInt(imageLitId);
        EmitInt(slot);
        EmitInt(0);
        return pos;
    }

    public void EmitPutVariableY(int destPermSlot, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutVariableY);
        EmitInt(destPermSlot);
        EmitInt(argSlot);
    }

    public void EmitPutValueY(int srcPermSlot, int argSlot)
    {
        _bytes.Add((byte)Opcode.PutValueY);
        EmitInt(srcPermSlot);
        EmitInt(argSlot);
    }

    // ---------- Unify-mode family (compound / list args) ----------

    public void EmitUnifyAtom(int atomId)
    {
        _bytes.Add((byte)Opcode.UnifyAtom);
        EmitInt(atomId);
    }

    public void EmitUnifyConstant(int atomId)
    {
        _bytes.Add((byte)Opcode.UnifyConstant);
        EmitInt(atomId);
    }

    public void EmitUnifyInteger(int value)
    {
        _bytes.Add((byte)Opcode.UnifyInteger);
        EmitInt(value);
    }

    public void EmitUnifyNil() => _bytes.Add((byte)Opcode.UnifyNil);

    // ADR-019: inline nested compound build/match in the current unify stream.
    public void EmitUnifyStructure(int functorId)
    {
        _bytes.Add((byte)Opcode.UnifyStructure);
        EmitInt(functorId);
    }

    public void EmitUnifyList() => _bytes.Add((byte)Opcode.UnifyList);

    public void EmitUnifyVariableX(int slot)
    {
        _bytes.Add((byte)Opcode.UnifyVariableX);
        EmitInt(slot);
    }

    public void EmitUnifyValueX(int slot)
    {
        _bytes.Add((byte)Opcode.UnifyValueX);
        EmitInt(slot);
    }

    public void EmitUnifyVariableY(int permSlot)
    {
        _bytes.Add((byte)Opcode.UnifyVariableY);
        EmitInt(permSlot);
    }

    public void EmitUnifyValueY(int permSlot)
    {
        _bytes.Add((byte)Opcode.UnifyValueY);
        EmitInt(permSlot);
    }

    // Position of the most recently emitted unify_void opcode, for coalescing.
    private int _lastUnifyVoidPos = -1;

    public void EmitUnifyVoid(int count)
    {
        // Coalesce consecutive void unifications into one unify_void(N), as
        // GProlog does: a compound's anonymous arguments (house(red, _, _, _))
        // become a single instruction rather than one per void. Safe because a
        // merge only fires when this call lands exactly at the end of the last
        // unify_void (nothing emitted in between — within one structure's
        // argument run); any intervening instruction, label or clause boundary
        // moves the write position past it.
        if (_lastUnifyVoidPos >= 0 && _bytes.Count == _lastUnifyVoidPos + 5
            && _bytes[_lastUnifyVoidPos] == (byte)Opcode.UnifyVoid)
        {
            int op = _lastUnifyVoidPos + 1;
            int merged = (_bytes[op] | (_bytes[op + 1] << 8)
                          | (_bytes[op + 2] << 16) | (_bytes[op + 3] << 24)) + count;
            _bytes[op]     = (byte)(merged & 0xFF);
            _bytes[op + 1] = (byte)((merged >> 8) & 0xFF);
            _bytes[op + 2] = (byte)((merged >> 16) & 0xFF);
            _bytes[op + 3] = (byte)((merged >> 24) & 0xFF);
            return;
        }
        _lastUnifyVoidPos = _bytes.Count;
        _bytes.Add((byte)Opcode.UnifyVoid);
        EmitInt(count);
    }

    public void EmitUnifyFloat(int floatLitId)
    {
        _bytes.Add((byte)Opcode.UnifyFloat);
        EmitInt(floatLitId);
    }

    public void EmitUnifyRational(int numLitId, int denLitId)
    {
        _bytes.Add((byte)Opcode.UnifyRational);
        EmitInt(numLitId);
        EmitInt(denLitId);
    }

    public void EmitUnifyBigInt(int bigIntLitId)
    {
        _bytes.Add((byte)Opcode.UnifyBigInt);
        EmitInt(bigIntLitId);
    }

    // ---------- Helpers ----------

    /// <summary>Overwrites a 4-byte little-endian integer at
    /// <paramref name="offset"/>. Used for back-patching forward branch
    /// addresses once their targets are known.</summary>
    public void WriteIntAt(int offset, int value)
    {
        _bytes[offset]     = (byte)(value & 0xFF);
        _bytes[offset + 1] = (byte)((value >> 8) & 0xFF);
        _bytes[offset + 2] = (byte)((value >> 16) & 0xFF);
        _bytes[offset + 3] = (byte)((value >> 24) & 0xFF);
    }

    private void EmitInt(int value) => _bytes.AddInt32(value);
}
