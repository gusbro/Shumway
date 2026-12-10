# Generic Prolog-term interop (the reftype tier)

This page covers passing **whole Prolog terms** (compounds, lists, nested
structures, not just scalars) between Prolog and your .NET code, the Arity
`reftype` way. It builds on [embedded native C](embedded-native-c.md) (the
`:- c` / `{ … }` machinery and `UseNativeInterop`); read that first.

> The int / float / string tier (page above) marshals a *value* in and out of a
> block. This tier hands your .NET function a **cursor over a real Prolog term** so
> it can inspect any shape and build any result, with no copy.

---

## 1. The model: a reftype is a cursor, not a copy

In Arity a `reftype` is an **opaque type for handling Prolog terms from C**. The
C is embedded in the engine itself (everything runs in one process), and the
reftype layer is a thin **convenience**: instead of C code reaching into the
engine's internal structures, a term is marshalled into the "C world"
(`fill_par`), worked on through plain C accessors, and marshalled back
(`reftype_term`). Because that interface exposes nothing of the engine's
internals, it is engine-agnostic, which is exactly why Shumway can offer the
**same interface** for functions that want to work with Prolog terms.

Shumway implements it without the intermediate marshalling where the consumer
is .NET: a `reftype` / `preftype` is a lightweight **`TermSlot`**: a cursor
over the actual term in the heap. Your .NET function reads its shape and builds
into it directly; nothing is serialized to a struct. (When the consumer is a
real C function that wants the C-world struct, §10's materializer tier performs
the same convenience marshalling Arity did.)

---

## 2. The flow

A predicate that calls into .NET with a term and gets one back has a fixed shape:

```prolog
:- set_prolog_flag(arity_compat, true).
:- c.
reftype buf;                 % a term slot (see §3)
int    swap_pair(reftype);   % your .NET function, takes the slot
:- prolog.

swap(P, Q) :-
    { Ptr: preftype; Ptr is &buf },     % 1. get the slot cursor
    fill_par(P, Ptr),                   % 2. term  → slot   (P into the cursor)
    { ret: int; ret = 'swap_pair'(buf); Ret is ret },   % 3. call .NET with the slot
    Ret =:= 1,
    reftype_term(Q, Ptr).               % 4. slot → term    (cursor into Q)
```

1. **`Ptr is &buf`**: `Ptr` becomes the cursor for the slot `buf`.
2. **`fill_par(Term, Ptr)`**: stores the Prolog term into the slot.
3. **the native call**: your function gets the slot and reads / builds the term.
4. **`reftype_term(Term, Ptr)`**: materializes the slot's term and unifies it.

`fill_par/2` and `reftype_term/2` are built in; you do not define them (their Arity
`prlg_ifce.pl` definitions, if present, are recognized and replaced).

---

## 3. Declaring term slots

A **term slot** is named, and you get it with `&name`. Slots are declared as
`reftype` globals in a `:- c` region:

```prolog
:- c.
reftype buf;          % your own slot
reftype par1ref;      % Arity's predefined buffers are just reftype globals too
:- prolog.
```

Recognition is **by type, not by name**: any global declared `reftype` (or
`preftype` / `t_reftype`) is a slot. The `par1ref … par10ref` buffers Arity
programs use are nothing special: they are `reftype` globals declared in
`prlg_ifce.pl`. Declare your own the same way and use them identically.

A slot follows C global linkage: declare it in one module, `extern reftype buf;`
to reference it from another, one shared slot per name. Slots persist across
queries (an Arity buffer is reused between calls; `fill_par` overwrites it).

---

## 4. The .NET side: two APIs over the same cursor

Your interop function receives a `Shumway.Embedding.TermSlot` for each `reftype`
parameter. There are two equivalent APIs over it; pick per function.

### 4a. The Arity `*_c` compatibility API

Static methods with the Arity names (pointers become `out`, C buffers become
`string`), so existing Arity C# runs almost unchanged. `using static`:

```csharp
namespace Shumway.Native;

using Shumway.Embedding;
using static Shumway.Embedding.ReftypeApi;

public static class Interop
{
    // swap_pair: pair(A, B) → pair(B, A)   (A, B integers)
    public static int swap_pair(TermSlot r)
    {
        if (findtype_c(r) != 5) return 0;                  // 5 = functor (§6)
        getfunctor_c(r, out var name, out var arity);
        if (name != "pair" || arity != 2) return 0;

        getfuncarg_c(r, 1, out var a); getint_c(a, out var av);   // read args
        getfuncarg_c(r, 2, out var b); getint_c(b, out var bv);

        putfunctor_c("pair", 2, r);                        // build pair(bv, av)
        getfuncarg_c(r, 1, out var n1); putint_c(bv, n1);
        getfuncarg_c(r, 2, out var n2); putint_c(av, n2);
        return 1;
    }
}
```

The full set: `findtype_c`, `getint_c` / `putint_c`, `getflt_c` / `putflt_c`,
`gettxt_c` / `puttxt_c`, `putatm_c`, `getfunctor_c` / `putfunctor_c`,
`getfuncarg_c`, `equrefs_c`. The `get*` return `bool` (false when the slot isn't
that kind); the `put*` are `void`.

### 4b. The native Shumway API

The same operations as methods on `TermSlot`: idiomatic for new code:

```csharp
public static int swap_pair(TermSlot r)
{
    if (r.FindType() != TermSlot.Functor) return 0;
    r.GetFunctor(out var name, out var arity);
    if (name != "pair" || arity != 2) return 0;

    r.Arg(1)!.GetInt(out var av);
    r.Arg(2)!.GetInt(out var bv);

    r.PutFunctor("pair", 2);
    r.Arg(1)!.PutInt(bv);
    r.Arg(2)!.PutInt(av);
    return 1;
}
```

Methods: `FindType()`, `GetInt`/`PutInt`, `GetFloat`/`PutFloat`,
`GetText`/`PutAtom`, `GetFunctor`/`PutFunctor`, `Arg(n)` (the n-th argument slot,
1-based), `TermEquals`. The ntype constants are `TermSlot.Undef` … `Functor`.

Register the class before consulting / loading, exactly as for the value tier:

```csharp
engine.UseNativeInterop(typeof(Shumway.Native.Interop));
```

---

## 5. Reading and building: the cursor pattern

**Reading.** `FindType()` / `findtype_c` tells you the shape; then the matching
getter. For a compound, `Arg(n)` / `getfuncarg_c(r, n, out arg)` gives a cursor for
argument `n`, which you read recursively.

**Building.** To produce a result you build *into* the slot:

- a scalar: `PutInt` / `PutFloat` / `PutAtom` (or `put*_c`);
- a compound: `PutFunctor(name, arity)` reserves the functor and its argument
  slots; then `Arg(n)` (or `getfuncarg_c`) gives each argument slot, which you fill
  the same way, recursing for nested structure.

`reftype_term/2` then materializes whatever you built and unifies it. Building
mirrors Arity's `putfunctor` + `getfuncarg` recursion, but constructs the real
Prolog term directly: no struct in between.

A list is the functor `'.'/2` (with `[]` the empty list): `findtype_c` reports `5`,
`getfunctor_c` reports `./2`, and `getfuncarg_c` walks head / tail.

---

## 6. The ntype codes

`findtype_c` / `FindType()` return:

| code | kind | notes |
|------|------|-------|
| 0 | undef | an unbound variable |
| 1 | integer | |
| 2 | floating | |
| 3 | atom | |
| 4 | string | an atom reads back as **4** (Arity uses "string" for atoms) |
| 5 | functor | a compound; a list is `'.'/2` |
| 6 | nontype | treated as undef |

Both `putatm_c` and `puttxt_c` build an atom (in Shumway an Arity "string" is an
atom). The constants are also on `TermSlot` (`TermSlot.Integer`, `…Functor`, etc.).

---

## 7. A complete example

```csharp
// Interop.cs
namespace Shumway.Native;
using Shumway.Embedding;
using static Shumway.Embedding.ReftypeApi;

public static class Interop
{
    public static int swap_pair(TermSlot r)
    {
        if (findtype_c(r) != 5) return 0;
        getfunctor_c(r, out var name, out var arity);
        if (name != "pair" || arity != 2) return 0;
        getfuncarg_c(r, 1, out var a); getint_c(a, out var av);
        getfuncarg_c(r, 2, out var b); getint_c(b, out var bv);
        putfunctor_c("pair", 2, r);
        getfuncarg_c(r, 1, out var n1); putint_c(bv, n1);
        getfuncarg_c(r, 2, out var n2); putint_c(av, n2);
        return 1;
    }
}
```

```csharp
// Program.cs
using Shumway.Embedding;

var engine = new PrologEngine();
engine.UseNativeInterop(typeof(Shumway.Native.Interop));

engine.ConsultString("""
    :- set_prolog_flag(arity_compat, true).
    :- c.
    reftype buf;
    int     swap_pair(reftype);
    :- prolog.

    swap(P, Q) :-
        { Ptr: preftype; Ptr is &buf },
        fill_par(P, Ptr),
        { ret: int; ret = 'swap_pair'(buf); Ret is ret },
        Ret =:= 1,
        reftype_term(Q, Ptr).
    """);

System.Console.WriteLine(engine.Query("swap(pair(1, 2), Q).")["Q"]); // pair(2, 1)
```

---

## 8. Text buffers and addresses (Arity)

Arity programs pass C strings through global buffers and their addresses, with
`make_c_string` / `make_prolog_string`. A pointer is an integer to the program,
as in Arity:

```prolog
:- c.
typedef char *pchar;
char area[100];                      % native memory
int strlen(const char*);
:- prolog.
fmt(In, Out, Len) :-
    { P: pchar; P is area },         % P = the address of area, an integer
    make_c_string(P, 100, In, _),    % In and a NUL at that address
    { Len is 'strlen'(P) },          % C reads it there
    make_prolog_string(P, Out).      % Out = the text at that address
```

- A char array, and an `extern` char pointer a native library exports, is
  memory. A variable given one (`P is area`, `P = &area`) is its address, an
  integer: it can go to another predicate, into the database with `assertz`,
  and to a later block.
- `make_c_string(Address, Length, Text, Written)` writes `Text` and a NUL at the
  address, in at most `Length` bytes (0: no limit), and unifies `Written` with
  the bytes of text written. `make_prolog_string(Address, Text)` reads the C
  string at the address. Both fail on address 0.
- Any pointer variable of a block that is not a reftype (`pchar`, `void*`, a
  typedef of one) is an address: a function's pointer result, 0 when null.
- A local of a block given a char array stands for the array: what a function
  writes through it is in the array.
- A char pointer global the program defines (`char* note;`, not `extern`) holds
  a text: a variable given one is a holder cursor, `make_c_string` stores a copy
  in it and `make_prolog_string` reads it.
- When the first argument is an atom (a text, not an address or a holder), both
  are identity: `make_prolog_string(CStr, Var)` unifies `Var = CStr`.

---

## 9. Notes and limitations

- **Set up your interop class before consulting / loading.** As for the value
  tier, an interop function is resolved at run time; a block that calls a function
  your class does not provide fails when it runs (it is never a silent no-op).
- **Bundles work unchanged.** A reftype predicate compiles into a `.shmo` / `.shum`
  like any native predicate; the block's slots are created on first reference at
  run time, so a source-stripped release bundle (and the generated `--exe`) run it
  identically: no `:- c` declarations need to ship.
- **Reftype blocks compile to IL.** On first execution a reftype block compiles to
  a delegate (no per-call dictionaries / boxing / tree-walk); and when a reftype
  predicate promotes to Tier-1 IL, the whole flow becomes one IL method: the
  blocks are inlined and `fill_par` / `reftype_term` are fused in, so there is no
  per-call dispatch. A hot loop runs the reftype flow at full IL speed. (The small
  interpreter remains only as a fallback for constructs the code generators don't
  handle and for Native AOT.)
- **Calling native C through a trampoline.** The cursor is for logic *in C#*. If
  your C# only forwards to a native C function (P/Invoke), that C cannot touch the
  Shumway heap: the **materializer tier** (§10) copies a term to and from a
  physical `Reftype` struct for that case. See
  [ADR-024](../architecture/adr/024-generic-term-interop.md).

---

## 10. The materializer tier: calling real native C (`:- native`)

The cursor (§1–§9) is for interop logic written *in C#*. When the work is a real
**native C function** (a P/Invoke target in a `.dll` / `.so` / `.dylib` that cannot
touch the Shumway heap) Shumway **materializes** each whole-term argument into a
physical `t_reftype` struct in native memory, calls the function by pointer,
then **dematerializes** the (possibly modified) struct back into the term. A managed
.NET method that wants a struct *snapshot* (a `Reftype` parameter) uses the same
machinery without leaving managed memory.

The struct layout is **Shumway's declared contract** (Arity-inspired in names and
API, but the field declaration is ours). Native C participates by **recompiling
against this declaration**:

```c
union u_crep { char* cstr; int cint; double cflt; };
typedef struct s_reftype {
    int64_t ntype;             /* +0   (ntype codes, §6)              */
    int64_t nelem;             /* +8   (arity / list len / strlen)    */
    struct s_reftype** pars;   /* +16  (array of t_reftype*)          */
    union u_crep crep;         /* +24                                 */
} t_reftype;                   /* sizeof == 32                        */
```

The same offsets hold in a **32-bit** build: MSVC x86 aligns the `int64_t`/`double`
members at 8, so `pars` is a 4-byte pointer at +16 (followed by 4 bytes of padding)
and `crep` stays at +24: one declaration serves both bitnesses.

### 10a. Declaring a native function

Give the function a `:- c` prototype. The prototype is what makes it a native
function; the `:- native` declaration says the same and is optional:

```prolog
:- native star_label/2.
:- c.
char* star_label(short, short);   % a real native export
:- prolog.
```

A prototype that names no result type, `count_rows(int table);`, answers an
`int`.

A native export is called as cdecl. For a stdcall one, say so in the
prototype, between the type and the name: `void __stdcall pause_ms(long);`
(`_stdcall`, and the Windows headers' `WINAPI`, read the same). It matters on
x86, where the two conventions differ.

The prototype of a native export may name any integer type of C, signed or
unsigned (`char`, `unsigned short`, `unsigned int`, `size_t`, ...), as a
parameter, a result or an out-pointer's cell. Each is passed and read at its
own width and sign, so declare what the C function declares: a result
declared wider than it is reads bytes the function did not set. A `long` is
a C `long`: 32 bits on Windows, 64 on 64-bit Linux and macOS. For a 64-bit
value on every platform write `long long` or `int64_t`.

An out-parameter takes the address of a local of the block. Write it in the
call, or keep it in a pointer local first:

```prolog
:- c.
typedef int *pint;
int measure(int id, int *width, short *kind);
:- prolog.
measured(Id, W, K) :-
    integer(Id),
    { r:int; w:int; pw:pint; pw = &w; k:short;
      r = 'measure'(Id, pw, &k);
      W is w; K is k }.
```

The pointer may be bound with `is` as well (`Pw is &w`), and may hold the
address of a global: of a scalar one, which the function then writes, or of
a char pointer the function leaves a text in, for `MakePrologString` to read
after the call. A `char*` parameter given the address of a `char` local
receives one character there.

A function with a prototype is a *materializer-protocol function*: at the call site
Shumway decides, **once and caches**, whether it resolves to a registered C# interop
method (→ managed `Reftype` snapshot) or to an export of a native library (→
P/Invoke), in that order. The string intrinsics are neither, whatever prototype a
header gives them, and a prototype in one module's `:- c` region serves a block
of any module. Register the library with `engine.UseNativeLibrary("mylib.dll")`, or at
link time with `shumway-link --native-dll mylib.dll` (recorded in the bundle and
auto-loaded by `LoadBundle`). The native library is copied next to the output for
both `--exe` (the published executable) and `--dll` (the generated class library, so
a consumer that calls the factory's `CreateEngine()` finds it). The `:- native`
indicators and `:- c` prototypes travel in the bundle, so a source-stripped release
bundle resolves them with no source; verified end-to-end through both a native
`--exe` and a `--dll` consumer.

### 10b. Parameter and return marshalling

| `:- c` type | Direction | Marshalling |
|---|---|---|
| `int` / `short` / `long` / `double` | in | by value |
| `reftype` / `preftype` | in/out | materialized to a `t_reftype*`; modified struct written back |
| `char*` | **in** | an atom → NUL-terminated native bytes (engine encoding), for the call; an integer → the address, as it is; a char array → its memory |
| `char*` | **return** | a raw pointer integer; read with `make_prolog_string(Ptr, X)` |
| `void*`, a pointer to a pointer or to a struct | in | an address (an integer), as it is; a char array → its memory |
| `char**` (`&local`) | out | the native side writes a (borrowed) `char*`; decoded into the block-local string, marshalled out with `MakePrologString` |
| `short*` / `int*` / `long*` / `double*` (`&local`) | out | scalar written through the pointer, read back into the block-local |

`char*` text uses the engine's `NativeTextEncoding` (default **UTF-8**; set per
engine: must be byte-oriented; UTF-16/32 are rejected). For a text node the
struct's `nelem` is the **encoded byte length**: the invariant native C can rely
on is `nelem == strlen(crep.cstr)`. Under single-byte encodings (Arity's
original world) that equals the character count; under UTF-8 it stays the
`strlen`, by design. A `char*`-returning function yields a raw pointer, so the
classic Arity idiom works directly:

```prolog
star_name(Catalog, Index, Name) :-
    integer(Catalog), integer(Index),
    { Ptr is 'star_label'(Catalog, Index) },  % Ptr is the returned char* (a pointer)
    Ptr =\= 0,                                % NULL check
    make_prolog_string(Ptr, Name).            % copy the native string into an atom
```

Declared `{ Ptr:pchar; Ptr is 'star_label'(Catalog, Index) }`, the variable is
the same address. An address a function returns into the copy of an atom given
to a `char*` is not valid after the call: copy the atom into a char array first
when the address is kept.

### 10c. Memory ownership: who frees what

This is the contract. Read it before passing pointers.

| Memory | Owner / who frees | Lifetime |
|---|---|---|
| **`char*` input arg** | **Shumway**: allocated for the call, freed right after. | The single call. |
| **`reftype` materialized for the call** | **Shumway**: freed after dematerializing (`FreeHGlobal`, or the library's `freepar` when the library allocated sub-nodes). | The single call. |
| **out-scalar slot** (`&local`) | **Shumway**: allocated, passed, read back, freed. | The single call. |
| **`char*` *return* value** | **The native side: borrowed.** Shumway **copies** the bytes into a Prolog atom and **never frees** the pointer. | Owned by the callee. |
| **`char**` out-string** | **Split:** Shumway owns the pointer *cell* (allocated and freed around the call); the `char*` written into it is **borrowed** (native-owned), copied out, never freed. | Cell: the call. String: the callee. |

The **borrowed** rule for returned strings matches Arity: `char*`-returning
functions like `star_label` above typically return pointers into **static
buffers or internal tables**
the library owns and reuses: Shumway must *not* free them (doing so would be a
double-free or corrupt the library's state), and must copy the bytes before the next
call can overwrite the buffer (which `make_prolog_string` does immediately).

**Consequence: a `malloc`'d return leaks.** If a native function returns memory it
expects the *caller* to free (a "caller-owns" convention), Shumway has no hook to
free it and the block leaks. There is deliberately no automatic free for return
strings: supporting caller-owns returns would need an explicit paired-free
annotation (e.g. a `:- native_free fn/1` naming the deallocator), not added until a
real case requires it. For now: **return strings must be borrowed** (static /
internal / pooled on the native side).

### 10c-bis. Snapshot vs borrow: choosing the parameter type

A `:- native` C# interop method chooses its access mode by its **parameter type**:

- **`TermSlot`**: the *borrow* path, the live cursor over the actual term, zero
  copy in either direction. Use it for **read-only** methods (or ones that build
  through the cursor). Nothing is materialized and nothing is written back.
- **`Reftype`**: the *snapshot* path, in which the whole term is materialized to a managed
  snapshot before the call and dematerialized back after, by contract. Use it when
  the method mutates the struct the Arity way. A read-only method taking `Reftype`
  pays a full copy both ways it doesn't need: take `TermSlot` instead.

### 10d. IL emit

Both backends compile to IL rather than the interpreter. A managed-snapshot
(`Reftype`-param) call emits inline (materialize → call → write-back). A P/Invoke
call dispatches through the cached `calli` invoker over pre-evaluated args, so
scalar work *around* the native call runs as IL too. Out-scalar and `char**`
out-string write-backs (which target a block-local) are threaded through a read-back
array the emitted IL stores from, so those calls compile to IL as well.

### 10e. Native-library lifetime and thread-safety: read this

A registered native library (`UseNativeLibrary` / `--native-dll`) is **loaded once
per path for the whole process** and **shared across all engines**: the OS maps the
module once, and Shumway deduplicates the load, so creating many engines that use the
same library costs one mapping, not one per engine. The mapping is **never unloaded**;
it lives until the process exits (there is no `Free` / `Dispose` hook).

Two consequences follow from "one shared native module", and they are **your**
responsibility, not the engine's:

- **`:- native` calls are not serialized.** Shumway's "one engine, one thread at a
  time" rule governs *engine* state; it does **not** extend into the native library.
  If two engines on two threads call the same native function concurrently, the C
  runs concurrently. That is safe only if the **library is reentrant / thread-safe**.
  In particular a **borrowed static-buffer return** (a `char*` into a reused internal
  buffer: the classic style of `char*`-returning C APIs) is **not** safe
  under parallel calls: two threads race on the one buffer. Either keep such calls on
  a single engine/thread, or ensure the native side is thread-safe.

- **Native global state is process-global and shared between engines.** Shumway's
  per-engine isolation (including the per-engine `:- c` *scalar globals*) does **not**
  reach inside the library: a C `static` / global the native code mutates persists
  across engines and is **not** reset when you move from one engine to the next in the
  same process. If a library accumulates state, a fresh `PrologEngine` inherits it.

So: for parallel multi-engine use, the native library must be thread-safe and
preferably stateless; for sequential engine-after-engine use in one process, expect
native global state to carry over.

See `docs/architecture/adr/024-generic-term-interop.md` for the design and
rationale.
