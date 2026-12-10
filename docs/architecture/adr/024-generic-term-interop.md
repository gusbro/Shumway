# ADR-024: Generic Prolog-Term Interop (the reftype tier)

## Status

Shipped ([Phase 30](../../history/phase-30-closure.md) cursor tier,
[Phase 32](../../history/phase-32-closure.md) materializer tier).

(Cursor tier in Phase 30; the
materializer/dematerializer tier completed in Phase 32). This is the
term/reftype tier that ADR-022 deferred: its int/float/string tier shipped
first, and whole-term marshalling — Arity's `reftype` / `preftype` machinery —
got this dedicated design ([ADR-022](022-embedded-native-c-blocks.md)).

## Context

Arity-Prolog source crosses the C↔Prolog boundary with **whole terms**, not just
scalars. The vehicle is a C struct that is an isomorphic representation of a Prolog
term — the **reftype** (`prlg_ifce.pl`):

```c
union u_crep { char* cstr; int cint; double cflt; };
typedef struct t_reftype {
    int64_t ntype;            // tag (see ntype codes below)
    int64_t nelem;            // arity (functor) | string length
    struct t_reftype** pars;  // argument array (functor)
    union u_crep crep;        // value
} *reftype, t_reftype;
typedef reftype* preftype;    // a handle (pointer to a reftype)
```

`prlg_ifce.pl` is a Prolog-level library — defined with `{ … }` native blocks that
read/write these struct fields (`(*Ref)->ntype`, `(crep)..cint`, `getargp(N,Ref)`,
`newreftype(...)`, `freepar`, `setcflt`) — that converts terms to and from the
struct:

- **`reftype_term/2`** (struct → term): reads `->ntype`, dispatches, reads the
  scalar (`cint`/`cflt`/`cstr`) or, for a functor, the name (`cstr`) + arity
  (`nelem`) and recurses over `getargp(N, Ref)` for each argument.
- **`fill_par/2` → `fill_reftype/3` → `fill_args/4`** (term → struct): `freepar`
  then `newreftype(...)` for the term's kind, recursing into the arguments.
- `reftype_functor/4`, `preftype/1` support those.

The **usage pattern** in real sources is uniform — build a struct, call C, read
the struct back; **no callback** (C never re-unifies in Prolog mid-call):

```prolog
{ PtrExp is &par1ref },                       % a global reftype buffer
fill_par(Exp, PtrExp),                        % term  → struct
{ ret = 'eval_expr'(Kind, Depth, par1ref) },  % call C with the struct
reftype_term(Exp, PtrExp),                    % struct (C modified it) → term
```

The user's C functions manipulate the reftype
through an **accessor API**: `getint_c`, `putint_c`, `gettxt_c`, `puttxt_c`,
`putatm_c`, `getflt_c`, `putflt_c`, `getfunctor_c`, `putfunctor_c`,
`getfuncarg_c`, `findtype_c`, `equrefs_c`. That accessor API is the real interface.

The buffers are a small fixed set of `extern reftype par1ref … par10ref` globals.

### The asymmetry that drives the design

The reftype apparatus is, in Arity, a thin **convenience layer**: the embedded C
runs inside the engine — one process — and rather than have C code reach into
the engine's internal structures, a term is marshalled into the "C world" and
back (`fill_par` / `reftype_term`), with plain C accessors in between. The
decoupling is the point: the interface exposes nothing engine-specific, which
is what makes the SAME interface implementable over Shumway at all.

Shumway keeps the interface and drops the marshalling where the consumer is
.NET: managed code can work against the engine's heap safely through a cursor,
so the convenience copy becomes pure overhead there — and eliminating it is
exactly the interop advantage over GNU Prolog the project targets. The
marshalling survives, deliberately, where it is still the right convenience: a
real C function via P/Invoke gets the C-world struct from the materializer tier
(ADR-024's Phase-32 arc).

### ntype codes (the shared source of truth)

| ntype | kind     | Shumway mapping |
|-------|----------|-----------------|
| 0     | undef    | unbound variable |
| 1     | integer  | integer cell |
| 2     | floating | float cell |
| 3     | atom     | atom (same as 4 — see below) |
| 4     | string   | atom (Arity "string" is an atom) |
| 5     | functor  | compound (functor + args) |
| 6     | nontype  | treated as undef |

These codes are the contract shared by both the cursor API (`findtype_c`) and the
future materializer, so the two never diverge.

## Decision

A reftype/preftype is a **cursor over a Prolog term in the heap**, not a copied
struct. Whole-term interop is zero-copy: the .NET side reads and builds the real
term directly.

### 1. `TermSlot` — a cursor, not a struct

`reftype` / `preftype` map to a lightweight **`TermSlot`** cursor. It references
the term at the AST `Term` level (a `TermSlot` with a `TermSlot[]` of argument
cursors) rather than copying the whole term across the boundary. A slot holds
the term's root — or, during construction, an argument position to be filled.
(A later refinement can push the cursor down to raw heap cells; the public
contract is the same either way.)

### 2. Any `reftype` global is a runtime term slot

A global declared with type `reftype` / `t_reftype` in a `:- c` region is a
**runtime-owned term slot** — NOT a field of the user's interop class, and NOT a
fixed hard-coded list. Recognition is **by type, not by name**: at consult / load
the runtime creates one slot per such global and maps `name → slot`; `&name`
resolves to that slot's `TermSlot`.

The `par1ref … par10ref` globals are simply the ones declared in `prlg_ifce.pl`
(`extern reftype par1ref;` …) — the library's buffers, captured by the general
rule like any other. A program declares its **own** extra slots the same way:

```prolog
:- c.
reftype my_buffer;        % a term slot of one's own
:- prolog.
m(T, R) :-
    { Ptr: preftype; Ptr is &my_buffer },
    fill_par(T, Ptr), { R is 'my_c_fn'(my_buffer) }, reftype_term(T2, Ptr).
```

**Scope** follows C global linkage (ADR-022): the owning module declares
`reftype my_buffer;`, another module references it with `extern reftype
my_buffer;`, and there is one shared slot per name (as for `par1ref`). There is no
separate module-private slot — Arity's C globals have none either; a unique name
per module suffices.

There is no manual memory management: the heap GC owns the cells; `freepar` /
`newreftype` become slot operations.

### 3. The interface predicates are intrinsics (recognized by name)

`reftype_term/2`, `reftype_term/3`, `reftype_functor/4`, `fill_par/2`,
`fill_reftype/3`, `fill_args/4`, and `preftype/1` are recognized **by name/arity**
as a built-in *Arity term-interface prelude*. When `prlg_ifce.pl` is consulted,
those predicates resolve to the builtins and **the source clauses are dropped**
(with an INFO diagnostic). This is what avoids ever compiling the reftype-struct
operators (`->`, `..`, `getargp`, `newreftype`, `freepar`, `setcflt`) — they only
ever appear inside the predicates we replace.

- `fill_par(Term, Ref)` — put `Term` into slot `Ref`.
- `reftype_term(Term, Ref)` — unify `Term` with whatever the slot points at.

### 4. Two accessor APIs over the same `TermSlot`

Both sit on the same zero-copy cursor; the user picks per function.

- **Native Shumway API** — idiomatic, as methods on a `TermSlot`: `FindType()`,
  `GetInt(out v)`, `GetFloat(out v)`, `GetText(out s)`,
  `GetFunctor(out name, out arity)`, `Arg(n)` (the child cursor), `PutInt(v)`,
  `PutAtom(s)`, `PutFunctor(name, arity)` (then fill each argument via `Arg(n)`),
  and `Materialize()` (cursor → `Term`).
- **Arity `*_c` compatibility API** — same signatures as Arity, implemented on top
  of the native API, so existing C# written against it runs almost unchanged:
  `findtype_c`, `getint_c`, `putint_c`, `getflt_c`, `putflt_c`, `gettxt_c`,
  `puttxt_c`, `putatm_c`, `getfunctor_c`, `putfunctor_c`, `getfuncarg_c`,
  `equrefs_c`.

### 5. Construction maps to incremental heap building

A term is immutable in Shumway, so the Arity "modify the struct in place" idiom
maps to a build cursor:

- `putint_c(v, ref)` / `putflt_c` / `putatm_c` / `puttxt_c` — allocate the cell,
  point the slot at it.
- `putfunctor_c(name, arity, ref)` — allocate the functor cell + `arity` argument
  slots (fresh variables); point the slot at the functor.
- `getfuncarg_c(ref, n, &argref)` — return a sub-`TermSlot` for argument slot `n`,
  filled recursively with `put*`.
- `reftype_term(Term, ref)` at the end unifies `Term` with the built root.

This is the exact Arity pattern (`putfunctor` + `getfuncarg` + recursion) realized
as zero-copy heap construction.

### 6. Minor mappings

- **Atom vs string.** A Shumway atom reads back as ntype **4 (STRING)** from
  `findtype_c` (Arity uses "string" for nearly everything). Building with either
  `putatm_c` or `puttxt_c` produces an atom.
- **Lists.** A list is the functor `'.'/2` (and `[]`), transparent: `findtype_c` →
  5, `getfunctor_c` → `./2`, `getfuncarg_c` walks head/tail. The cursor derefs
  Shumway's inline-list representation (ADR-017) under the hood.
- **Variables.** An unbound variable reads as ntype **0 (UNDEF)**; the slot points
  at the REF cell. A `put*` builds a value and `reftype_term` binds the variable.

## The materializer ↔ dematerializer tier (designed here; shipped in Phase 32)

The cursor is for logic that lives **in C#**. When C# is only a **trampoline to a
native C function** (P/Invoke), the native C **cannot touch the Shumway heap** —
the cross-language copy problem returns. For that case this second tier (delivered in Phase 32, with `:- native` P/Invoke and the managed `Reftype` snapshot path) adds:

- a physical .NET `Reftype` struct (ntype/nelem/pars/crep — identical layout to
  Arity's `t_reftype`, blittable for marshalling to native C);
- **Materialize**: Prolog term → `Reftype` struct (a real copy), to hand to native C;
- **Dematerialize**: `Reftype` struct (native C modified it) → Prolog term. Here
  **ntype 3 (atom) and ntype 4 (string) both become a Prolog atom** — they are the
  same thing in Shumway.

This is the ADR-022 "option B" as an **optional** layer on top of the cursor, not a
replacement. It bolted on without reworking the cursor: the ntype-code table (§ ntype
codes) is the shared contract, and the `t_reftype` field layout is **Shumway's own
declaration** (Arity-inspired names/API — `fill_par`, `newreftype`, `freepar` — but
the Arity material we hold does not declare the struct, and the reference corpus's
`:- c` prototypes treat `reftype` as opaque, so the 64-bit-ready `int64 ntype; int64 nelem`
fields are ours; native C interops by recompiling against our declaration).
**Shipped in Phase 32** — see the `Reftype` / `NativeReftype` types and the
`:- native` P/Invoke path.

## Documentation (required at implementation close)

Done — the programmer-facing guide is [`docs/generic-term-interop.md`](../../guide/generic-term-interop.md):
declaring `reftype` term slots (including one's own), the `fill_par` /
`reftype_term` flow, both accessor APIs (native Shumway + the `*_c` compatibility
layer) with a worked C# example each, the ntype codes, and the build-cursor
pattern. The worked example (`swap_pair`) is kept honest by a test
(`NativeReftypeTests.DocExample_SwapPair_Works`).

## Performance (the IL path)

A reftype block is not tree-walked on a hot path. On first execution it compiles
to a delegate (Expression → JIT IL); and when a reftype predicate promotes to
Tier-1 IL the whole flow becomes one IL method — the blocks are inlined and
`fill_par` / `reftype_term` are fused in (the term ↔ slot marshalling emitted
inline), so there is no per-call `$native_run` / builtin dispatch. Measured on a
3M-iteration warm loop with a trivial interop method (the mechanism dominates):
interpreter 2180 ns/iter, compiled delegate 1225 ns/iter (1.78×), Tier-1 inline +
fusion 481 ns/iter (4.53× over the interpreter, 2.55× over the delegate). As one
IL method the JIT optimizes the slot operations, marshalling and calls together,
well beyond removing the dispatch hops alone.

## Consequences

- Whole-term interop is zero-copy: a .NET interop function reads and builds the
  real Prolog term in the heap. This is the read/build path the project's
  "outperform GProlog in interop-heavy workloads" goal needs.
- `prlg_ifce.pl` consults cleanly without compiling the reftype-struct tier — its
  interface predicates become builtins; its native blocks are never reached.
- The engine gains a per-engine `TermSlot` slot table, the named-interface builtins,
  and the two accessor APIs.
- A new ADR (this one) governs the term-interface surface; the future materializer
  tier extends it rather than changing it.

## Alternatives considered

- **Auto-map the struct to a .NET `Reftype` and marshal recursively (ADR-022
  option B) as the primary path.** Rejected as primary: it reintroduces the full
  recursive term↔struct copy that the cursor eliminates, for no benefit when the
  logic is in C#. Kept as the **future materializer tier** for the native-C
  trampoline case, where a physical struct is genuinely required.
- **Compile the reftype-struct tier directly (the `{ … }` blocks with `->`, `..`,
  `getargp`, `newreftype`).** Rejected: it would compile a faithful copy of Arity's
  manual struct machinery — heap-allocated tagged structs, pointer arrays, manual
  free — when the engine already has the term in the heap. The named-intrinsic
  replacement makes the entire tier unnecessary.
- **A single accessor API.** Rejected: the requirement is BOTH the `*_c`
  compatibility layer, so existing C# runs unchanged, AND the option to write
  against the native API for new code. Both over one `TermSlot` cost nothing (the `*_c` layer is thin).

## Amendment (2026-12-07): the text of a returned char*

Replaced by the amendment of 2026-12-10: the variable is the address.

A native library function that returns a `char*` hands the block its
address, a pointer the block can compare with 0 or pass on. Where the block
makes text of it (a `pchar` local it reaches a Prolog variable through,
`MakePrologString`, a Prolog variable assigned from it) the text is the C
string at that address, decoded as a `char*` argument is encoded; it was a
cast of the address to text, which failed. `MakePrologString` given a call
in place, as in `'MakePrologString'('f'(X), &S)`, passes the call its
arguments: they were not read, and the call received nothing.

Tests: `NativeCharPointerReturnTests`.

## Amendment (2026-12-07): a prototype makes a function native

A function a block calls is resolved in this order: a string intrinsic, a
public static method of the interop class, an export of a registered native
library. The last step was open only to a function declared `:- native`: any
other was an error when the interop class did not provide it. The
declaration repeated what the prototype in a `:- c` region already says.

A function with a prototype in a `:- c` region is a native function, with
or without the declaration. The order does not change, so a function the
interop class provides resolves to that method as before, and one can be
moved from a native library to the interop class without touching a
declaration.

- The string intrinsics (`MakeCString`, `MakePrologString`,
  `MakePrologStringEx`) stay the engine's whatever prototype a header gives
  them.
- The prototypes are the engine's, not a module's: a block may call a
  function whose prototype another module's region declares.
- A call that nothing provides is still an error when the source is
  consulted: the interop class does not have it, and no registered library
  exports it. A linked bundle, whose blocks were compiled without an
  interop class in sight, finds out at the first call, as before.
- A managed method of such a function that takes a `Reftype` receives the
  snapshot, as a declared one does.

Tests: `NativePrototypeTests`.

## Amendment (2026-12-09): a prototype says its calling convention

Every native function was called as cdecl. A prototype that named another
convention (`void _stdcall pause_ms(long);`) was not read at all: the word was
taken for the function's name and the declaration dropped.

`_stdcall` or `__stdcall` between the type and the name makes the call a
stdcall one, where the function pops its arguments. `WINAPI`, `APIENTRY`,
`CALLBACK` and `PASCAL`, the Windows headers' names for it, count the same.
`_cdecl`, `__cdecl` and `WINAPIV` say cdecl, which stays the default. A
variadic function is cdecl whatever its prototype says: only its caller
knows how many arguments to pop.

The difference is real on x86 alone, where a stdcall function called as
cdecl leaves the stack off by its arguments' size. On the 64-bit targets
the two are one convention. The code that makes the call is shared by the
functions of one shape and one convention.

Tests: `NativeCallingConventionTests`.

## Amendment (2026-12-09): a C long is as wide as the platform's

A `long` in a prototype was marshalled as 64 bits everywhere. A C `long` is
32 bits on Windows, on 64-bit Windows too, and on every 32-bit target; it is
64 bits on the 64-bit Unix targets. Read as 64 bits where it is 32, a
function that returned a negative `long` gave a large positive number
(`atol("-5")` was 4294967291), a `long*` out-parameter was read eight bytes
wide, and on x86 a `long` argument took eight bytes of the stack where the
function read four.

A `long` parameter, result and out-parameter are of the platform's width.
`long long`, `__int64`, `int64_t` and `int64` are 64 bits everywhere: a
prototype that used `long` for a 64-bit value on Windows says one of those.

An integer wider than the parameter it is passed to, `int`, `short` or a
32-bit `long`, keeps its low bits, as in C. It raised an overflow error.

This is the native call's marshalling. A method of the interop class
declares its own .NET types, and nothing changes for it.

Tests: `NativeCLongTests`.

## Amendment (2026-12-09): a null char* is 0 to the program

Since the amendment of 2026-12-10 every pointer variable is an address, and a
null one 0.

A `pchar` variable of a block that reaches a Prolog variable is the text at
the address a function returned (amendment of 2026-12-07). For a null
pointer that text was the empty atom, which a function may return as a text
too: a program that ends an iteration on `Ptr \= 0`, as Arity's do, went on
past the last element and called the next function with nothing to read.

A text variable a block gives no text is the integer 0 when the block ends:
the null result of a native function, and the null a method of the interop
class returns. An empty text stays the empty atom. The interpreter of
blocks, the delegate and the block inlined in its predicate's IL agree.

Tests: `NativeNullTextTests`.

## Amendment (2026-12-09): every integer type of C, at its own width

A prototype of a native export took `int`, `short`, `long` and the 64-bit
names as parameters, and read every integer result but `long` as a whole
32-bit register. So a `char`, `unsigned int` or `size_t` parameter and an
`unsigned long` result were refused, and a `char` or `short` result came
back as the value with whatever the register held above it.

A prototype may name any integer type of C, signed or unsigned, spelled as
C spells it (`unsigned long int`, `long unsigned`), as a parameter, a result
or the cell of an out-pointer:

| C type | bits |
|---|---|
| `char`, `signed char`, `int8_t` / `unsigned char`, `uint8_t` | 8 |
| `short`, `int16_t` / `unsigned short`, `uint16_t` | 16 |
| `int`, `int32_t` / `unsigned`, `unsigned int`, `uint32_t` | 32 |
| `long` / `unsigned long` | 32 on Windows and 32-bit targets, 64 on 64-bit Unix |
| `long long`, `__int64`, `int64_t` / `unsigned long long`, `uint64_t` | 64 |
| `size_t`, `uintptr_t` / `ssize_t`, `ptrdiff_t`, `intptr_t` | a pointer's |

An argument keeps the low bits the type has. A result is read at the type's
width and extended by its sign: only that much of the register is the
function's. An unsigned 64-bit value above the largest signed one reaches
the program as the negative number with the same bits.

A pointer to a character type, `unsigned char*` included, is text; a pointer
to any other of these is an out-parameter of that width.

Tests: `NativeScalarTypesTests` (system functions declared at each width; a
library compiled for the test, on 64 and on 32 bits, when a C compiler is at
hand).

## Amendment (2026-12-09): a pointer local is the address it was given

A block may keep the address of a local in a pointer local and pass the
pointer, as C does: `pw = &w; r = 'f'(a, pw)`. The address of a name was
read as a reftype cursor whatever the name was, so the pointer held a
cursor, and the call failed trying to put it in the out-parameter's cell.
Only `&w` written in the call itself worked.

A variable the block declares with a type that is no reftype, given the
address of another variable by `=` or by `is` (`Line is &text_kept`), is a
pointer at that variable from there until it is given another value: at a
local of the block, at a scalar global, at a char pointer or a char array of
the program. A call that passes the pointer passes the variable's address.
This is resolved once, where a block is registered (`NativePointerLocals`):
the statement is taken out and the pointer in each call becomes `&name`, the
form the interpreter of blocks and the compiled block already hand to a
function. A bundle registers its blocks through the same place.

A variable declared a reftype holds a cursor, as it did: `Ptr is &par1ref`
with `Ptr: preftype` is untouched, whether the type is named so or reached
through a typedef.

Two cases come with it:

- A `char*` parameter given the address of a local that is one character is
  an out-parameter of one character, of the parameter's own type: signed for
  `char`, unsigned for `unsigned char`. Given the address of a char array of
  the program it is the array, as by its name.
- A scalar global a function wrote through its address keeps the value, as
  one assigned in the block does (ADR-022).

Tests: `NativePointerLocalTests`, each case with the block interpreted and
compiled to a delegate, and a library compiled for the test when a C
compiler is at hand.

## Amendment (2026-12-09): a prototype with no result type answers an int

`count_rows(int table);` is a prototype in the C that Arity/Prolog32 reads:
a function that names no result type answers an `int`. The reader of a
`:- c` region took the function's name for a type with no name after it and
dropped the line without a word. The function was then no native one, and a
block that called it failed when it ran, looking for it in the interop
class.

Such a line is a prototype whose result is `int`, with `extern` or a calling
convention before the name as any other.

Tests: `NativeUntypedPrototypeTests`.

## Amendment (2026-12-10): a pointer is an address, an integer to the program

In Arity/Prolog32 a pointer variable of a block is an integer to the
program. `P is area` gives the address of the array `area`;
`make_c_string/4` writes a text at an address and `make_prolog_string/2`
reads one there; a program passes the integer from one predicate to
another, keeps it in the database, and gives it to a later block. Here a
pointer variable was text: `P is area` made `P` a holder cursor, a `pchar`
result reached the program as the text at the address, and an integer given
to `make_c_string/4` raised an error.

A variable of a block whose type is a pointer other than a reftype (`pchar`,
`void*`, `int*`, a typedef of one) is an address (`NativeKind.Pointer`,
appended to the kinds a bundle records). It leaves the block as an integer,
0 for a null pointer. A text a method of the interop class gives it leaves as
the atom: the class has no memory to point into.

- Given a char global that has memory, a char array or an `extern` char
  pointer a library exports, by `is`, `=` or `&`: the address of that memory.
  A char pointer the program defines, with no `extern`, stays a holder of
  text.
- `make_c_string(Address, Length, Text, Written)` writes the text and a NUL
  at the address, in at most `Length` bytes (0 sets no limit), and gives the
  bytes of text written; `make_prolog_string(Address, Text)` reads the C
  string there. Both fail on 0. Their forms on atoms and holders do not
  change. `MakeCString` and `MakePrologString` in a block do the same on a
  pointer variable, one that comes into the block included.
- A pointer variable passes its address to any pointer parameter. A char
  global with memory passes its memory to any pointer parameter, `void*` and
  `int*` included, as its name does in C. An integer given to a `char*` is an
  address; an atom is copied for the call.
- A parameter that points at neither a character nor a scalar (`void*`, a
  pointer to a pointer or to a struct) takes an address. It was refused.
- A local of a block declared a pointer and given a char global stands for
  the global in the statements after it (`NativePointerLocals`): what a
  function writes through it is in the global's memory. It held a copy of
  the text, and a function's writes through it were lost.
- A Prolog variable passed as it is to a parameter of a prototype has the
  parameter's type when nothing else in the block gives it one: an address
  that comes from another predicate is typed so.
- A name with a variable's spelling, bound with `is` in one block of a
  clause and read in another, is a variable of the clause, also when nothing
  between the blocks names it.

This replaces the amendment of 2026-12-07 on the text of a returned
`char*`: the variable is the address, and `make_prolog_string/2` makes the
text. The null pointer is 0, as the amendment of 2026-12-09 has it.

Limits:

- An atom given to a `char*` is copied for the call, and an address the
  function returns into the copy is not valid after it. An Arity atom's text
  stays where it is; here a program that keeps such an address copies the
  atom into a char array first.
- A char array declared again with a larger size moves to new memory, and an
  address taken before points at the old.

Costs, measured against the code before (bytes and time per call, the CPU
held at 99%, base and new back to back): no pattern allocates more. A
pointer returned and read with `make_prolog_string/2` takes about half the
time in compiled code, 1060 bytes down to 428. `strlen` of an atom and of an
array cost what they did.

Tests: `NativePointerAddressTests`, each case with the block interpreted,
compiled to a delegate and run from Tier-1 code, and a bundle;
`NativeNullTextTests`, `NativeCharPointerReturnTests`, `NativePInvokeTests`.
