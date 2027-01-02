# Shumway: User Guide

Shumway is a Prolog compiler and interpreter for the .NET platform.
This guide is for developers who want to **use** Shumway: run Prolog
interactively, embed the engine in a .NET application, and ship
precompiled Prolog programs as deployable bundles.

For internal design see
[`architecture/overview.md`](../architecture/overview.md) and the ADRs in
[`architecture/adr/`](../architecture/adr/). For the predicate library
reference see [`predicates.md`](predicates.md).

---

## Contents

1. [What you get](#what-you-get)
2. [Building from source](#building-from-source)
3. [The interactive top-level (REPL)](#the-interactive-top-level-repl)
4. [Embedding Shumway in a .NET application](#embedding-shumway-in-a-net-application)
5. [Separate compilation workflow](#separate-compilation-workflow)
6. [Module directives reference](#module-directives-reference)
7. [Worked example: tiny rules engine](#worked-example-tiny-rules-engine)
8. [Native AOT publishing](#native-aot-publishing)
9. [.NET Framework hosts](#net-framework-hosts)
10. [Logtalk](#logtalk)
11. [Debugging](#debugging)
12. [Limits](#limits)

Related guides outside this document: [embedded native C](embedded-native-c.md)
(`:- c` / `{…}` blocks), [the interop guide](interop.md) (every C# ↔ Prolog
mechanism, routed), [WebShumway](webshumway.md) (the engine in a browser), and
[the Jupyter notebooks](jupyter.md) (Prolog in notebooks, in a browser).

---

## What you get

Shumway ships as several .NET projects, each with a clear role:

| Project | Output | Purpose |
|---|---|---|
| `Shumway.Embedding` | `Shumway.Embedding.dll` | Main library. Reference from your .NET app to embed the engine. |
| `Shumway.Repl` | `shumway` executable | Interactive top-level (REPL). Consults files, prints solutions, exits on `halt.` |
| `Shumway.Compile` | `shumway-compile` executable | Compiles one `.pl` to a `.shmo` (per-module compiled object). |
| `Shumway.Link` | `shumway-link` executable | Links one or more `.shmo`s into a `.shum` bundle with reachability + missing-predicate analysis. Also produces standalone executables (`--exe`). |
| `Shumway.Lib` | `shumway-lib` executable | Librarian: packages `.shmo` objects into a `.shum` **library archive** (the `ar` model: every added object kept, no reachability pruning; `create`/`add`/`delete`/`list`/`extract`). The linker pulls members from such a library on demand, like a C linker pulling from a `.a`. |
| `Shumway.Dap` | `shumway-dap` executable | Debug adapter for VS Code (ADR-036): the small executable the VS Code extension launches, forwarding the Debug Adapter Protocol to a running Shumway's `--dap` endpoint. Not run by hand. |
| `Shumway.Disasm` | `shumway-disasm` executable | Diagnostic: prints the WAM bytecode disassembly of each predicate (post-indexing dispatch + clause bodies). For inspecting code generation. |

You typically need only `Shumway.Embedding` plus one or more of the
CLI tools.

---

## Building from source

```bash
git clone <repo>
cd Shumway
dotnet build -c Release Shumway.slnx
dotnet test
```

### The toolchain directory

Each project builds to its own `src/<Project>/bin/<configuration>/net10.0/`,
and the build then collects **all of them into one directory**:

```
dist/<configuration>/
├── shumway.exe            shumway-lib.exe
├── shumway-compile.exe    shumway-disasm.exe
├── shumway-link.exe       shumway-dap.exe
├── Shumway.*.dll          the assemblies they share
├── lib/                   the shipped Prolog libraries (ADR-038)
└── examples/              example programs
```

Put it on your PATH and the tools are simply available, the layout GNU Prolog
ships:

```bash
export PATH="$PWD/dist/Release:$PATH"       # Windows: add dist\Release
shumway myprogram.pl
shumway-compile app.pl -o app.shmo
```

This is worth doing rather than `dotnet run --project ...`, which re-evaluates
the project (restore check, up-to-date check, MSBuild graph) on *every*
invocation: **about 5.8 seconds against 0.65** for the executable, paid again
at every step of a compile/link/run cycle.

The directory is collected by `build/Shumway.Dist`, which runs after the CLIs
build. `dotnet clean` removes it, so a stale executable never lingers on
someone's PATH. Under `-p:ShumwayNetFx=true` (ADR-043) the .NET Framework
flavour lands in `dist/<configuration>/net48/`.

In Release the assemblies in the directory carry native code for the machine
that built them (.NET's ReadyToRun). A tool, and an executable that
`shumway-link --exe` or `shumway --save-toplevel` builds from the directory,
starts without the JIT compiling the engine first: `shumway -g halt` takes
0.6 s instead of 1.1. The code is for the .NET the SDK ships with; on another
platform or major version the runtime compiles the IL the assemblies still
hold. The first Release build downloads the SDK's ReadyToRun compiler for the
platform (36 MB); `-p:ShumwayReadyToRun=false` keeps the directory IL only.

For a single self-contained executable instead, see
[Native AOT](native-aot.md) or `shumway-link --exe`.

---

## The interactive top-level (REPL)

The `shumway` executable is a thin client over `PrologEngine`. It
consults every file you pass on the command line, then reads queries
from stdin one at a time.

### Starting it

```bash
shumway                            # empty database
shumway util.pl rules.pl           # consult both files at startup
```

Run `shumway --help` for the full flag list. Highlights: `--clpfd` / `--clpr`
(enable a constraint library before parsing, so its operators are known),
`--foreign-dll` / `--native-dll` (interop, same names as `shumway-link`),
`-g goal` / `--goal goal` (run a goal after consulting, then stay at the
prompt; can be repeated), `-t goal` / `--toplevel goal` (run a goal instead
of the prompt, then exit), `-q` / `--quiet` (start without the banner and the
load messages), `--debug` / `--debug-wait` (Visual Studio debugging), and
`--dap <port>` / `--dap-wait <port>` (VS Code debugging: see
[`debugger-vscode.md`](debugger-vscode.md)).

```bash
shumway -g main -t halt app.pl     # run main, then exit
shumway -q app.pl                  # start without the banner
```

`-g` goals run in the order they are given. With `-t`, the exit status is 0
if the goal succeeds, 1 if it fails and 2 if it raises an exception, unless
the goal calls `halt/1` with its own status. No banner is printed with `-t`.

`-q` also sets the `verbose` flag to `silent` (the default is `normal`). A
program can check this flag to keep its own output quiet. While the flag is
`silent`, `print_message/2` does not print `informational` messages.

### A saved top level

`--save-toplevel exe` builds an executable with the top level and your
compiled code: `.shum` bundles, `.shmo` objects, or both.

```bash
shumway --save-toplevel mytop -g "set_prolog_flag(double_quotes, codes)" -q lib.shum app.shmo
```

Each time `mytop` starts, it loads `lib.shum` and `app.shmo`, in that order,
and runs the `-g` goals given when it was built. They run once each and print
nothing. If one of them fails, `mytop` exits with status 1, and if one raises
an exception, with status 2. A `-t` goal given when building replaces the
prompt, and `-q` makes `mytop` start quiet.

The `.shmo` objects are linked when the executable is built, all of them into
one bundle. That bundle loads at the position of the first object on the
command line. Every predicate in the objects is kept, even if nothing calls
it, and the libraries they use are looked up in the library search path. If
the objects call a predicate they do not define, the build prints a warning
and goes on: the predicate may be in one of the bundles, or in a file
consulted later. The call is resolved by name when it runs (see
[How a goal resolves](#how-a-goal-resolves-the-name-lookup-algorithm)).

`mytop` takes the same options as `shumway`. Files named on its command line
are consulted after the saved goals run, then its own `-g` goals run. Its
`-t` goal replaces the saved one, and the arguments after `--` go to the
`argv` flag.

Source files cannot be saved: compile them first with `shumway-compile` (see
[Separate compilation workflow](#separate-compilation-workflow)). Compiled
code also makes `mytop` start faster. Building the executable needs the .NET
SDK. Add `--self-contained` to include the .NET runtime in the executable.

### Using it

```text
?- member(X, [a, b, c]).
X = a ;
X = b ;
X = c ;
false.
?- halt.
```

- A query is terminated by a `.` (period) on the line.
- After each solution, type `;` to ask for the next. Any other input
  commits to the current answer and prompts again.
- Press `Esc` to abort a long-running query. Cancellation is cooperative:
  the engine stops at its next safe point (not instantaneous, but
  responsive) and prints `% Execution aborted.`. This covers the usual
  runaways, including failure-driven builtin loops like
  `between(0, BIG, X), fail` and `repeat, fail`.
- A program can stop its own query by calling `abort/0`. The top level
  prints `% Execution aborted.`, as it does for `Esc`, and waits for the
  next query. `catch/3` cannot catch an abort, but every cleanup set up
  with `setup_call_cleanup/3` still runs. If the abort happens while the
  files named on the command line are loading, the files after it are not
  loaded. A program built with `shumway-link --exe` exits with status 1.
- A query wider than the terminal wraps across rows; the cursor tracks
  the edit position. `↑`/`↓` walk history, `Tab` completes predicate
  names, and the usual Home/End/Ctrl-A/E/U/K editing keys work.
- `?- [file1, file2, …].` consults each file of the list, in order (the
  Edinburgh syntax). An extensionless name is retried as `name.pl`;
  `consult/1` accepts the same list.
- In a file, `:- include(File).` gives the program you would get by pasting
  the file where the directive is.
- `?- [user].` enters clauses **interactively**: each input line is read
  behind a `|: ` prompt and collected until Ctrl-D / Ctrl-Z+Enter or a
  line reading `end_of_file.`, and the collected text is then consulted
  like a file.
- End the session with `halt.` (or `halt(N).` to exit with an explicit
  exit code), or with Ctrl-D / Ctrl-Z+Enter (end of input). The files the
  program left open are closed, with what it wrote to them.
- `true` is printed for variable-less success, `false` for failure,
  otherwise `X = …, Y = …` for the binding set.
- Answers print **quoted**, so they read back as typed: an atom that
  needs quotes keeps them (`X = 'hello world'`), and a control character
  in a value appears as its escape, never as a raw byte in the
  transcript. A list of characters displays as a double-quoted string
  (`L = "abc"`, matching the default `double_quotes = chars` reading);
  a list of integer codes stays numeric. A list of characters left **open**
  displays with the double bar, `S0 = "a text"||S`, which says where the text
  ends and the tail begins. It is read back the same way: `"abc"||T` is
  `[a,b,c|T]`, the bars attach to the double-quoted literal itself (so
  `("a")||T` is a syntax error), and the tail follows the same rule, which
  makes `"a"||"b"||"c"` the list `[a,b,c]`.
- An uncaught error prints the same term that `catch/3` would have
  received. If the prompt reports
  `% error: existence_error(procedure, foo/0)`, then
  `catch(Goal, error(existence_error(procedure, foo/0), _), Recovery)`
  is a catcher that matches it; the message never shows a shape the
  catcher would miss.
- Loading a `.shum` bundle makes its program's predicates callable from the
  prompt, just as consulting the source would. For each **bare** module (one
  *without* `:- module(Name, [Exports])`) the REPL aliases the module's
  predicates into the top-level `user` module and also inherits what that
  module imported, so if it did `use_module(library(clpz))`, you can pose
  raw `X in 1..3` goals at the prompt too. It prints what it promoted
  (`%   promoted 'prog' to user: …`). Library modules (export-qualified) are
  never promoted: their names stay namespaced; reach them by importing
  (`use_module(library(X))`). If two bare modules would define the same name,
  **neither** is promoted (all-or-nothing per module, so `user` is never left
  half-populated); the REPL says so (`%   NOT promoted 'a' - name clash …`)
  and you call those by qualifying (`a:pred(…)`). A module promoted with an
  earlier bundle stays promoted when a later bundle clashes with it. This
  convenience is REPL-only; an embedded `PrologEngine.LoadBundle` leaves the namespaces
  exactly as linked.

The REPL is also AOT-publishable: see
[Native AOT publishing](#native-aot-publishing).

---

## Embedding Shumway in a .NET application

Add the `Shumway` package from NuGet, a prerelease until version 1.0:

```
dotnet add package Shumway --prerelease
```

An application built with the repository adds a project reference to
`Shumway.Embedding` and to `Shumway.Libraries`, which carries the engine's
prelude and its constraint libraries already compiled. The public surface is
small.

### Spinning up an engine and running a query

```csharp
using Shumway.Embedding;

var engine = new PrologEngine();

engine.ConsultString("""
    :- module(util).
    :- public greet/1.
    greet(X) :- member(X, [hello, world]).
""");

// First solution.
Solution s = engine.Query("greet(X).");
if (s.Success)
    Console.WriteLine($"X = {s["X"]}");   // → hello

// Every solution, lazily.
foreach (var sol in engine.QueryAll("greet(X)."))
    Console.WriteLine(sol["X"]);          // → hello, world
```

The engine is **single-threaded**: only one thread may use a given
`PrologEngine` at a time. It is **thread-agile**, so you can move it
between threads as long as access is serialised (no
`[ThreadStatic]` state).

A predicate called 32 times is compiled to Tier-1 IL on a background
thread, and the engine switches to that code once it is ready.
`engine.IlPromotion.Threshold` sets the number of calls; `0` keeps the
engine on the interpreter (Tier-0), the prelude included. A new engine
installs the prelude compiled, from `Shumway.Libraries`; without that
assembly it compiles the prelude from its text, and each new engine takes
about 10 ms longer to answer its first query.

### Working with `Solution`

| Member | What it returns |
|---|---|
| `Success` | `true` if the query had at least one answer. |
| `Bindings` | `IReadOnlyDictionary<string, Term>`: every captured variable. |
| `this[name]` | `Term?`: convenient indexer for one binding. |
| `ToString()` | `"X = 1, Y = foo(2)"` style. |

A `Term` is the parser's AST (`AtomTerm`, `IntTerm`, `FloatTerm`,
`BigIntTerm`, `CompoundTerm`, `VarTerm`). Cast / pattern-match for typed access:

```csharp
if (sol["X"] is IntTerm i) Console.WriteLine(i.Value);
if (sol["L"] is CompoundTerm cons && cons.Functor == "." && cons.Args.Length == 2)
    Console.WriteLine($"list head = {cons.Args[0]}");
```

**Text** reaches C# as one of two things, decided by what it *is* in Prolog and
never by how the engine stored it (ADR-047): text as a **value** is an atom, and
text as a **sequence** is a list. A double-quoted literal is a list, so it
arrives as one (the same list whether or not the engine packed it) and a
foreign predicate called with a packed list and with the equivalent cons list
receives the same argument.

`Term.TryAsText` reads either shape, plus an atom, when what you want is the
characters:

```csharp
if (sol["X"]!.TryAsText(out string text)) Console.WriteLine(text);
```

`Get<string>(name)` uses it, so a `string` binding works whichever way the
Prolog side produced the text.

### Constraints in an answer

A variable an answer leaves unbound reads as the variable of the query:
`engine.Query("X = f(Y).")["X"]` is `f(Y)`. What the answer leaves pending on
its variables, such as the domain of a CLP(FD) variable, is in `Residues`,
with the variables named the same way:

```csharp
var engine = new PrologEngine();
engine.UseClpfd();
Solution s = engine.Query("X #> 3, X #< 10, Y #= X + 1.");
Console.WriteLine(s);   // X in 4..9, X+1#=Y, Y in 5..10
foreach (Term goal in s.Residues.Goals)
    Console.WriteLine(AstTermRenderer.Render(goal, 1200, engine.Operators));
```

`s.Residues.Goals` is a list of terms, and `s.Residues.IsEmpty` is true when
nothing is pending.

#### Going on from an answer

Pass the residues of an answer to the next query, and it goes on from there:

```csharp
Solution s2 = engine.Query("X #> 6.", s.Residues);
Console.WriteLine(s2);   // X in 7..9, X+1#=Y, Y in 8..10
Solution s3 = engine.Query("X #\\= 8.", s2.Residues);
foreach (Solution a in engine.QueryAll("label([X, Y]).", s3.Residues))
    Console.WriteLine(a);   // X = 7, Y = 8   and then   X = 9, Y = 10
```

The residual goals run ahead of the query, so the constraints hold again. A
variable the earlier answer named is a variable of the new query too, and its
answers report it: Y above, which the text of the new query does not mention.

With the goals go the bindings that hold their variables, in
`Residues.Bindings`. After `length(L, 2), L ins 0..1`, the binding
`L = [_G7, _G9]` goes with `_G7 in 0..1` and `_G9 in 0..1`, so the next query
knows L. A binding whose value shares a variable with one that goes, goes as
well. The other bindings do not: a variable the earlier answer bound to `3`
is a new variable in the next query. A variable the earlier answer did not
name, such as `_G7`, stays apart from the variables of the next query,
whatever they are called.

`QueryAll` and `QueryAsync` take residues the same way.

#### The answer the top level prints

To get the answer as the top level prints it, use `TopLevelSession` from
`Shumway.TopLevel`:

```csharp
using Shumway.TopLevel;

var engine = new PrologEngine();
engine.UseClpfd();
var session = new TopLevelSession(engine);
using var run = session.StartQuery("X in 3..5.");
while (run.MoveNext())
    Console.WriteLine(run.Format(80));   // X in 3..5
```

`run.Residues` holds the residues of the current answer, and
`session.StartQuery(text, residues)` goes on from them.

### Loading constraint and coroutining libraries

The attributed-variable libraries are opt-in:

```csharp
engine.UseClpfd();        // module 'clpfd': finite-domain constraints
engine.UseClpr();         // module 'clpr': linear-real constraints
engine.UseCoroutining();  // module 'coroutining': freeze/2, dif/2
engine.UseReif();         // module 'reif': if_/3 and reified conditions
```

All of them can be enabled on one engine (each library owns its
`verify_attributes/4` hook, dispatched by the attribute module); keep each
variable's constraints within one library: mixed clpfd+clpr constraints
on the same variable are not supported. From Prolog source, the same
libraries load with `:- use_module(library(clpfd))` /
`library(clpr)` / `library(coroutining)` / `library(reif)`, and
`:- ensure_loaded(library(clpfd))` loads them the same way. Each is a
module with an export list: the import brings its predicates and, for
`clpfd`, its operators, and `clpfd:sum(...)` names the library's predicate
whatever the program defines under that name. The libraries' internal
predicates are their own and are not callable from outside.

The integers of `clpfd` are those from -576460752303423488 to
576460752303423487, and `inf` and `sup` stand for a side with no bound. An
integer outside that range in a constraint or a domain raises
`representation_error(max_clpfd_integer)` or
`representation_error(min_clpfd_integer)`, and so does a constraint whose
solutions all lie outside it. A bound that a propagation computes outside
the range leaves its side of the domain open:

```prolog
?- X #= 576460752303423487 + 1.
% error: representation_error(max_clpfd_integer)
%   at clpfd_dom_below/3
%   at clpfd_narrow_bounds/3
%   at clpfd_post/2
%   at #=/2

?- X in 1..1000000000, Y in 1..1000000000000, Z #= X * Y.
X in 1..1000000000,
X*Y#=Z,
Y in 1..1000000000000,
Z in 1..sup.
```

A domain is an integer, `L..H`, or a union of domains (`X in 1..3 \/ 7..9`).
Expressions may use `+`, `-`, `*`, `//` (truncating), `div` (floor), `mod`,
`rem`, `abs`, `min`, `max` and `**` with a constant exponent; dividing by
zero fails. `fd_var/1`, `fd_inf/2`, `fd_sup/2`, `fd_size/2` and `fd_dom/2`
read a variable's domain:

```prolog
?- X in 0..20, X mod 7 #= 2, fd_dom(X, D).
X in 2..16,
X mod 7#=2,
D = 2..16.
```

`@L` denotes the length of the list `L` and can appear in a constraint
wherever an integer can. Propagation works in both directions. When the list
gets more elements, the lower bound of its length rises. When the length gets
a lower bound, the list gets that many elements, and when the length is fixed
the list is closed:

```prolog
?- @L #= N, L = [foo|_].
L = [foo | _A],
N in 1..sup,
@ [foo | _A]#=N.

?- @L #> N, N #> 5.
L = [_A, _B, _C, _D, _E, _F, _G | _H],
N in 6..sup,
N#<_I,
_I in 7..sup,
@ [_A, _B, _C, _D, _E, _F, _G | _H]#=_I.

?- @L #= 3.
L = [_A, _B, _C].
```

`@A #= @B` constrains two lists to have the same length. `label/1` and
`labeling/2` accept `@L` among the variables to label: each value tried for
the length extends and closes the list accordingly. A list whose tail is
neither a variable nor `[]` raises `type_error(list, L)`, and so does a cyclic
spine: `@L` requires the spine to be acyclic and checks it as the list grows,
so a cycle raises the error right there, before the next goal runs, rather
than when something walks the list later. Only the spine is checked; an
element may be cyclic, so `L = [L]` has length 1.

```prolog
?- @L #< 3, label([@L]).
L = [] ;
L = [_A] ;
L = [_A, _B].
```

`@L` has its meaning only inside the constraints of `clpfd` (`#=`, `#\=`,
`#<`, `in`, and the rest). Elsewhere it is the term `@(L)`: `dif(@L, 2)`
compares that term with `2`, which never unify, so the goal succeeds at once
whatever the length of `L`. To state that the length of a list is not some
value, or that two lists differ in length, use the disequality of `clpfd`:

```prolog
?- @L #\= 2, L = [a,b].
false.

?- @A #\= @B, A = [1,2], B = [_|T].
A = [1, 2],
B = [_A | T],
@ [_A | T]#=_B,
_B in 1\/3..sup.
```

Besides `all_different/1`, `all_distinct/1`, `sum/3` and `scalar_product/4`,
the global constraints are `element/3`, `global_cardinality/2`, `circuit/1`,
`tuples_in/2` and `cumulative/1,2`. `cumulative(Tasks, [limit(L)])` schedules
tasks `task(Start, Duration, End, Use, Id)` on a resource of capacity `L`: at
every moment the tasks running use at most `L`. A task that lasts 0 occupies
no time, and every start needs a bounded domain. A task that surely runs over
a stretch keeps the others off it:

```prolog
?- S in 0..10, cumulative([task(2,3,_,1,_), task(S,2,_,1,_)]).
S in 0\/5..10,
cumulative([task(2, 3, 5, 1, _A), task(S, 2, _B, 1, _C)], [limit(1)]),
S+2#=_B,
_B in 2..12.
```

`labeling/2` takes `min(Expr)` and `max(Expr)`, and then gives the solutions
best first:

```prolog
?- [X,Y] ins 1..3, X #\= Y, labeling([min(X+Y)], [X,Y]).
X = 1,
Y = 2 ;
X = 2,
Y = 1 ;
X = 1,
Y = 3 ;
X = 3,
Y = 1 ;
...
```

The coroutining library provides `freeze/2` (delay a goal until a
variable is bound), `frozen/2`, `when/2` (delay on a general condition:
`nonvar/1`, `ground/1`, `?=/2`, and their `(,)`/`(;)` combinations), and
`dif/2` (a sound disequality that fails the moment its arguments become
identical). `?=/2` (decided (in)equality), `unifiable/3` (the unifier of
two terms as a `V=Value` list), `term_attvars/2` and `call_residue_vars/2`
are always available and need no library.

The reif library chooses between two branches by a truth value instead of
by success. A reified condition is a closure called with one more argument
that it binds to `true` or `false`, and `if_(If_1, Then_0, Else_0)` runs
the branch it names. When the arguments decide the condition no choice
point is left; when they do not, both branches come, each with its
constraint: `true` with the unification, `false` with `dif/2`.

```prolog
?- if_(X = a, R = yes, R = no).
X = a,
R = yes ;
dif(X, a),
R = no.
```

`(=)/3` and `dif/3` are the basic conditions, `(',')/3` and `(;)/3`
combine them, and `tfilter/3`, `tpartition/4`, `memberd_t/3`, `tmember/2`,
`tmember_t/3` and `cond_t/3` are built on them. clpfd's comparisons are
reified conditions too: `#=/3`, `#\=/3`, `#</3`, `#>/3`, `#=</3` and
`#>=/3`, and `clpfd_t(Constraint, T)` for any reifiable constraint, so
`if_(X #< 3, ..., ...)` works on finite-domain variables.

A goal woken by a binding runs at the end of the stretch of unifications
that made the binding: a clause's head unification, the `=/2` goals after
it and arithmetic on bound values, also past the end of the clause, up to
the next other goal (a call, a builtin, a cut, or arithmetic that reads an
unbound variable). The woken goal sees every binding of the stretch, and
when the stretch fails it does not run at all.

A copy does not carry constraints. `copy_term/2` copies an attributed
variable as a plain one, so the copy of a constrained term is an
unconstrained term. What carries them is `copy_term/3`, which hands back
the goals that put the attributes on the copy:

```prolog
?- freeze(X, foo), copy_term(X, Y, Goals), maplist(call, Goals).
```

leaves `Y` frozen on the same goal as `X`, while `copy_term(X, Y)` alone
leaves `Y` a plain variable. The same three-argument form is what the top
level uses to show residual constraints, and what the blackboard uses to
store a constrained value.

Everything that stores a term stores a copy, so the rule reaches further
than `copy_term/2`: a clause you `assert`, a solution `findall/3`
collects, an entry in the recorded database and a non-backtrackable
global variable all hold plain variables where the term you gave them
held constrained ones. The original is untouched, and reading a stored
term back gives no constraint. To carry one, store the goals beside the
value:

```prolog
?- freeze(X, foo), copy_term(X, Copy, Goals), assertz(p(Copy, Goals)).
?- p(Y, Goals), maplist(call, Goals).
```

`bb_put/2` does exactly that for you, which is why a value put on the
blackboard comes back constrained while the same value asserted does
not. `b_setval/2` stores the term itself rather than a copy, so a
constraint does survive it, but only for the duration of the query that
set it.

### Running quad test transcripts

A quad file is a machine-readable test transcript (queries with their
sanctioned outcomes) rather than a program, so consulting one directly
is a syntax error. `library(quads)` makes the transcript loadable: the
import activates the `?-` and `|` operators for your session, each quad
is captured as it is consulted, and `run_quads/0` runs every loaded quad
and reports a pass count with the failing ids.

```prolog
?- use_module(library(quads)).
?- consult('length_quad.pl').
?- run_quads.
quads: 37/37
```

`run_quads(Id)` runs one quad, `clear_quads/0` forgets the loaded set.
A quad whose sanctioned outcomes include looping runs under a
15-second limit; still running then counts as the looping outcome. The
same workflow runs in the browser build, and
`shumway --quads file.pl` does all of it from the command line. The
format and workflow are described in detail in [quads.md](quads.md).

### Loading third-party Prolog libraries

Beyond the baked-in libraries above, you can drop your own (or third-party)
Prolog `.pl` sources in a directory and load them with
`use_module(library(X))`: the SICStus/Scryer/SWI convention. Shumway resolves
`library(X)` to `X.pl` (or a compiled `X.shum`) on a **library search path**,
fed by all of:

- the shipped `lib/` directory next to the executable (the REPL and CLIs add it
  automatically: that is where `library(lists_ext)` lives);
- the `SHUMWAY_LIBRARY_PATH` environment variable (`;`/`:`-separated dirs);
- `file_search_path(library, Dir).` facts (SWI/Scryer) and
  `library_directory(Dir).` facts (SICStus); both are `:- dynamic`, so a
  program can add to the path at load time;
- the embedding API: `engine.AddLibraryDirectory("/path/to/libs")` (or
  `engine.AddDefaultLibraryDirectories()` for the shipped `lib/`).

The first directory with either file answers. With both `X.pl` and `X.shum`
in it, the bundle is the library when it is not older than the source; else
the source is. Editing the source therefore loads the source until the
bundle is built again. A bundle in another format of compiled code is built
again in memory from what it says it was built from, or refused with the
reason (see [the format stamp](#separate-compilation-workflow)); the source
beside a refused bundle is not loaded in its place.

A library without `:- module/2` defines predicates of `user`, whether it
loads from its source or from its bundle: the top level, other modules and
other libraries call them by name. `consult/1` of a bundle is different: a
module of it without `:- module/2` keeps its predicates, which are called
qualified (`m:pred(…)`).

```prolog
:- use_module(library(lists_ext)).      % imports its whole export surface
:- use_module(library(lists_ext), [take/3, drop/3]).  % only these
```

**Libraries from another Prolog system (ADR-040).** Shumway can host libraries
written for Scryer or SWI *side by side in one engine*: "uniting worlds". Tag a
search directory with the dialect its libraries are written in, and the
libraries loaded from it parse in that dialect (name resolution + `double_quotes`:
Scryer `chars`, SWI `codes`):

```bash
# CLI / REPL: a leading dialect: prefix on -L (or a SHUMWAY_LIBRARY_PATH entry).
shumway -L scryer:C:/Scryer/lib -L swi:C:/swipl/library
```
```csharp
// Embedding:
engine.AddLibraryDirectory("/path/to/scryer/lib", "scryer");
engine.AddLibraryDirectory("/path/to/swipl/library", "swi");
// or the preferred dialect for an ambiguous name:  set_prolog_flag(library_dialect, swi).
```

Coexistence is the default: a name unique to one system always resolves; the
dialect only disambiguates a name two systems both define. (The
`Shumway.Tests.DialectInterop` project (part of the regular test gate) 
exercises this; its deeper end-to-end sweeps against a real Scryer / SWI
checkout are the opt-in part, gated on `SHUMWAY_SCRYER_LIB` /
`SHUMWAY_SWI_LIB`.)

At the REPL you load a library the same way, as a goal:

```
?- use_module(library(lists_ext)).
?- take(2, [ann,bob,cid,dan], L).
L = [ann, bob].
```

As a goal, `use_module/2` imports into `user` only the predicates it lists,
and `current_module/1` tells whether a module is loaded:

```
?- use_module(library(lists_ext), [take/3]).
?- current_module(lists_ext).
true.
```

**Export-qualified modules.** A library that isolates its predicates uses the
two-argument module directive:

```prolog
:- module(greetings, [hello/1, bye/1]).   % ONLY hello/1 and bye/1 are importable
hello(world).
bye(gone).
detail(internal).                          % private: invisible to importers
```

Unlike `:- module(Name).` + `:- public`, which put predicates in one flat global
namespace, `:- module(Name, [Exports])` makes **every** predicate module-private
(internally renamed `Name$pred`); only the listed exports can be imported, and a
module resolves a call as *its own predicate → its imports → the global
prelude/builtins*. Two export-qualified modules can therefore export the same
name without colliding, and a library freely calls prelude predicates
(`member/2`, `append/3`, …) without importing them. Importing a name a module
does not export is an error.

Consulting a module file **directly** (on the REPL command line, via
`consult/1`, or through the embedding `ConsultFile`/`ConsultString`) imports
its whole export surface into the top level automatically (the SWI
convention) so `hello(X)` is callable right after loading the file above. A
module loaded as a *dependency* (via another module's `use_module`) feeds only
the importer's table and stays invisible at the top level.

### Catching runtime exceptions

An error the program does not catch surfaces from a query or a load as a
`Shumway.Embedding.ShumwayPrologException`, whose `Term` is the ball `catch/3`
would have unified with. It is the same for a `throw/1` of the program and for
an error a builtin raised:

```csharp
try { engine.Query("X is 1 / 0."); }
catch (Shumway.Embedding.ShumwayPrologException ex)
{
    Console.WriteLine(ex.Term);   // error(evaluation_error(zero_divisor), /(is, 2))
}
```

When a builtin or a foreign predicate raised the error, the
`Shumway.Core.PrologRuntimeException` it threw is the `InnerException`, with
the error's kind and detail as strings.

To know where the program was, read `engine.LastErrorStackTrace` after the
exception: the predicates the query was running, innermost first, as
`(Name, Arity)` pairs (`LastErrorStackTraceWithPositions` adds each one's
source position). It is set for a Prolog error and for any other exception
that leaves the query, such as one a foreign predicate of yours throws.

While the query runs, a foreign predicate can ask the same of the engine:
`engine.RunningStackTrace()`, or `engine.StackTraceOf(activation)` when it
has the activation. Call them from the thread that runs the query.

If something fails inside Shumway in a way that no standard error describes,
the program gets `error(system_error(Message), Name/Arity)`, and `catch/3` can
take it. An exception thrown by your own C# code is different. `catch/3` never
sees it, and it comes out of `Query` as you threw it. To raise an error the
program can catch, throw a `PrologRuntimeException`.

When a query calls `abort/0`, your code gets a
`Shumway.Core.PrologAbortException` instead:

```csharp
try { engine.Query("run."); }
catch (Shumway.Core.PrologAbortException)
{
    Console.WriteLine("the program aborted");
}
```

It comes out of the `Query` or `QueryAll` call you made, even when the abort
happened deeper down, for example in a file the query consulted. `catch/3` in
the program cannot stop it, and every cleanup set up with
`setup_call_cleanup/3` has already run when you receive it. Those cleanups
also run when you cancel a query through its `CancellationToken`.

### When you are done with an engine

`halt/0` ends the query and closes nothing: the engine can run another
one. When you are done with an engine, or your process ends, call
`engine.CloseStreams()`. It closes every stream the program left open, so
that what it wrote reaches its files.

### A limit on a query's memory

A query that never ends can use all the memory of the machine. You can set a
limit, in bytes, to stop it before that:

```csharp
var engine = new PrologEngine { QueryMemoryLimit = 256L * 1024 * 1024 };
```

A query that goes over the limit gets the error `resource_error(memory)`. The
program can catch it with `catch/3`, and you can keep using the engine.

- There is no limit unless you set one. The smallest limit is 1 MB.
- The limit is for each query, and applies to the queries you start after
  setting it.
- With an `EnginePool`, set it in the factory.
- It does not count asserted clauses, atoms, global variables, or the memory
  your own .NET code uses.
- For a short time the process can use more than the limit.

.NET also has a limit for the whole process, `DOTNET_GCHeapHardLimit` (not on
.NET Framework). If .NET runs out of memory, the query gets the same error. Use
`QueryMemoryLimit` when you run several queries at the same time, so that one of
them cannot take the memory of the others.

### A working directory per engine

By default an engine uses the directory of the process. Relative paths go to
the operating system as written, and `working_directory/2` moves the whole
process, so every engine of the process moves with it. That is the right
thing for a program with one engine.

A host that runs several engines at once, each on its own files, gives each
one a directory of its own:

```csharp
var engine = new PrologEngine();
engine.SetCwdScope(CwdScope.Engine, @"C:\projects\alpha");

engine.ConsultFile("rules.pl");                 // C:\projects\alpha\rules.pl
engine.Query("open('out.txt', write, S), close(S).");   // C:\projects\alpha\out.txt
engine.Query("working_directory(_, reports).");          // this engine only
Console.WriteLine(engine.WorkingDirectory);    // C:\projects\alpha\reports
```

With no directory the engine starts where it stands, which for a new engine is
the process directory at that moment. While the scope is `CwdScope.Engine`:

- The engine neither reads nor changes the process directory.
- Every relative path the engine resolves is relative to its own directory:
  `open/4`, `consult/1`, `include/1`, `absolute_file_name/2`, `see/1` and
  `tell/1`, the file-system predicates, saved states, and the host's own
  calls that take a path, such as `ConsultFile`.
- A process the program starts, with `shell/1,2` or `process_create/3`,
  starts in the engine's directory. The `cwd/1` option still chooses another,
  and a relative one is relative to the engine's.
- The read-only flag `cwd_scope` is `engine`. It is `process` for an engine
  that did not ask. A program cannot change it.

The host can change its mind at any time. `SetCwdScope(CwdScope.Process)`
takes the engine back to the process directory and drops its own, and
assigning `engine.WorkingDirectory` moves the engine without a query.

Two things run outside the engine and still see the process directory:

- **Native code.** A `:- native` function that receives a relative file name
  resolves it in the operating system. Pass it an absolute one;
  `absolute_file_name/2` makes it absolute against the engine's directory.
- **Your own foreign predicates.** `File.Open("data.txt")` inside a
  `[PrologPredicate]` is ordinary .NET. `engine.ResolvePath("data.txt")`
  returns the path as the builtins would resolve it.

An `EnginePool` needs nothing special: its factory creates the engines, so
the factory calls `SetCwdScope`.

### What a program may reach

A program has the rights of the process that runs it. It can read and delete
files, open sockets, start other programs and read the environment variables.
That is fine for your own program. For one you did not write, say what it may
reach before you load it:

```csharp
var engine = new PrologEngine
{
    Access = new EngineAccess
    {
        ReadRoots = new[] { @"C:\rules", @"C:\data" },
        WriteRoots = new[] { @"C:\data\out" },
        Network = false,
        Processes = false,
        Environment = false,
        NativeCode = false,
    },
};
```

| Property | What it limits |
|---|---|
| `ReadRoots` | The directories whose files a program may read, load or ask about |
| `WriteRoots` | The directories whose files a program may create, change or delete |
| `Network` | Sockets and `http_download/2` |
| `Processes` | `shell/1,2` and `library(process)` |
| `Environment` | `getenv/2` |
| `NativeCode` | Embedded C, native libraries, and a bundle's .NET assemblies |

A property you leave out limits nothing: every file, or `true`. An empty list
of directories means no file. `EngineAccess.None` refuses everything.

What is refused raises `permission_error`, which `catch/3` takes:

```prolog
?- catch(open('/etc/passwd', read, _), error(E, _), true).
E = permission_error(open, source_sink, '/etc/passwd').
```

Some points to know:

- A root covers everything under it. A link inside a root is followed only if
  it leads to a root. On .NET Framework every link is refused.
- A directory in `WriteRoots` is not readable by that alone. Name it in both
  lists if the program reads what it writes.
- The library directories you add with `AddLibraryDirectory` are always
  readable.
- A file you load yourself, with `ConsultFile` or `LoadBundle`, is read
  wherever it is. The files it names in turn, with `include/1` or
  `use_module/1`, have to be under a root.
- Your own code is not limited: your foreign predicates can do what you wrote
  them to do. If one takes a file name from the program, check it.
- This does not limit time or memory. Use a `CancellationToken` and
  `QueryMemoryLimit` for those.

A program allowed to start processes can do anything the process can, so
`Processes = true` makes the other limits useless against a hostile program.

### Loading a precompiled bundle

```csharp
engine.LoadBundle("app.shum");
var sol = engine.Query("main(Arg).");
```

`LoadBundle` consults every module in the bundle and compiles nothing. A
predicate starts on its WAM bytecode and switches to Tier-1 IL once it is
hot, and the compiling happens on background threads, at most half the
logical processors (1 to 4, `SHUMWAY_IL_WORKERS` sets it): the query never
waits for it.

- In a plain bundle the IL is generated then, once the predicate's call
  counter crosses the threshold.
- A **persisted** Tier-1 IL assembly (`shumway-link --with-compiled-il`)
  already holds the IL. A predicate takes it after 32 calls, as at run time,
  while the code taken stays within a budget, which a small program never
  leaves. Past the budget a predicate takes its code when its calls have
  paid for compiling it, so a short run of a large program does not spend
  its time compiling code it barely uses. `SHUMWAY_IL_BUNDLE_PROMOTE` tunes
  this (see [configuration](configuration.md)). The assembly itself loads on
  a background thread as soon as the bundle does, so the first predicate to
  take its code does not wait for it.
- With `--strip-wam` there is no bytecode to start on: each predicate
  compiles at its first call, on the thread that runs the query.

To front-load the whole set anyway (a server that will serve many queries
and wants steady-state speed from the first) call `compile_all/0` (or
`compile_all(-Count)` for how many it compiled), or the C#
`engine.WarmAllCompilable()`.

---

## Separate compilation workflow

For deployable applications you usually want to:

1. Compile each Prolog source file once, separately.
2. Link the compiled objects into a single bundle, validating that
   every reachable call resolves.
3. Ship the bundle. The runtime engine loads it without reparsing.

This is the `.pl → .shmo → .shum` pipeline.

```
┌──────────┐  shumway-compile  ┌──────────┐                  ┌──────────┐
│  lib.pl  │ ────────────────► │ lib.shmo │ ─┐               │  app.    │
└──────────┘                   └──────────┘  │ shumway-link  │  shum    │
                                             ├──────────────►│          │
┌──────────┐  shumway-compile  ┌──────────┐  │ --entry main/0│          │
│  app.pl  │ ────────────────► │ app.shmo │ ─┘               └──────────┘
└──────────┘                   └──────────┘
```

### Step 1: `shumway-compile` (per-module compilation)

```bash
shumway-compile [options] input1.pl [input2.pl ...]
```

- Accepts one *or more* source files in a single invocation.
- For each input, prints `compiling X -> Y` to stderr and emits a
  `.shmo` artifact.
- Output path: with one input, `-o file.shmo` names the file (default
  is `input.pl → input.shmo`). With multiple inputs, `-o <dir>` is
  treated as an output directory; without `-o`, each output lands
  next to its source.
- A `.shmo` carries the WAM bytecode plus the link-time metadata the
  linker needs: defined predicates with visibility, the per-predicate
  call graph, the `:- ensure_linked` set, and any module-qualified
  references.
- File header: magic bytes `SHMO` + a `uint32` version field
  (currently `4`). The format is frozen pre-release: writer and reader
  require exactly this version: there is no backward compatibility with
  older `.shmo` versions until the first public release.
- Every `.shmo` and `.shum` also records **the Shumway version that wrote
  it** (three `uint32`s at the start of the body). That is a different
  question from the format version: the format version says whether a
  reader can read the file at all, the generator version says which build
  produced it, so an old artifact can be identified and diagnosed when the
  format eventually changes, rather than only rejected. `shumway-link
  --map` prints it, and it is on `Bundle.GeneratorVersion` /
  `ShmoObject.GeneratorVersion` for embedders.
- Every `.shmo` and `.shum` carries **a stamp of its format** after the
  version field (a `uint64`): a fingerprint of the instruction set and its
  encoding, of the cell tags and of the two files' layouts. It is computed,
  not counted, so it stays the same from one release to the next for as
  long as the format does, and a bundle built once keeps loading. The code
  of a file with another stamp is not read. `BundleReader.IsCurrent`
  answers the same question from a file's first sixteen bytes.
- After the stamp, every `.shmo` and `.shum` says **how it was built**
  (ADR-076), in a part every format reads: the tool, the inputs in order,
  the options that change the product (`--library`, `--goal`, `--entry`,
  `--consult`, `--strip`, `--wasm` and the like), and for each source its
  digest and the time it was last written. Built with `--with-source`, it
  also holds a copy of each input source. `use_module(library(X))`,
  `shumway-link` and `shumway-lib` build a file with another stamp again
  from that, in memory, and say they did. A source is found by its name
  beside the file or on the library search path, or taken from the copy;
  when the two differ, the newer is compiled, with a warning. Nothing is
  written: linking again is how a rebuilt file is kept. A file that cannot
  be built again is refused, and the message says why: it was built before
  files said how they were built, a source it names is not there, a host
  or `save_state/1` wrote it, or it was built under rules this Shumway does
  not rebuild.

Flags:

| Flag | Effect |
|---|---|
| `-o, --output <path>` | Single-input output file, or multi-input output directory. |
| `-r, --release` | Release build (default). Smaller `.shmo`, no per-instruction debug info. |
| `-d, --debug` | Debug build. The build mode is recorded in the `.shmo` and surfaces in `shumway-link --map` output. |
| `--with-source` | Keep the source in a release `.shmo`. A bundle linked from it (without `--strip`) includes the source of each module, so it can be read, but the bundle still runs its compiled code, which is promoted to Tier-1 like any release code. With `--consult`, each `.shmo` keeps its module's file exactly as it is on disk. Keeping the source does not make a module debuggable: for that, compile with `--debug`. |
| `-v, --verbose` | After each file, list every `:- public` and `:- dynamic` indicator the module exports. |
| `--dump-wam <file>` | Append a readable disassembly of each predicate's WAM bytecode to `<file>` (analysis aid; see below). |
| `--dump-il <file>` | Append the Tier-1 IL the compiler generates for each predicate to `<file>` (analysis aid; see below). |
| `--regions` | With `--dump-il`, enable **region compilation** so the IL dump shows region methods (flat local code space) instead of one method per predicate. |
| `-c, --consult` | Compile by **consulting** the file(s) in an ephemeral engine (directives execute, `term_expansion` / `goal_expansion` hooks run, `use_module` dependencies load) and emit one `.shmo` per module the load brought in. Required for libraries that *generate clauses at load time* or need operators defined by their dependencies: the file-at-a-time compile above cannot run those hooks. All inputs are consulted into **one** engine, so a module several inputs share (a library and its dependencies) compiles **once**; and a dragged-in dependency's `.shmo` is **reused when up to date** (it exists, is at least as new as the module's source, and was built with the same mode and the same `--with-source` setting), so compiling `a.pl` then `b.pl` in separate runs produces the same object set as one batch. Each object is self-contained (it carries its own clauses, dynamic seeds, and operators) so any reachability-complete subset links correctly. See [Packaging a third-party library](#packaging-a-third-party-library-into-a-bundle---consult). |
| `-L, --library-dir <dir>` | An extra folder to look for libraries in. With `--consult`, `use_module(library(X))` finds a library there when it is not next to the compiled file. Without `--consult`, `exists_source(library(X))` looks there, and so does the hint about `--consult`. Can be given more than once; `SHUMWAY_LIBRARY_PATH` is read too. (The compiled file's *own* folder is always searched, so libraries next to it are found with no flag.) |
| `--encoding <name>` | Read the sources, and the files they include, in this encoding (for example `ISO-8859-1`) where no byte order mark or leading `:- encoding/1` directive says otherwise; with `--consult`, every file the consult reads. UTF-8 by default. The `.shmo` records it, and a rebuild reads the sources the same way. The names are those of [Text encodings](#text-encodings). |
| `-h, --help` | Usage summary. |

**Error handling**: the compiler is C-style, on a parse or directive
error, it resyncs to the next clause-terminator dot and keeps going,
so you see every error in one pass (up to a 100-error cap). All
diagnostics are printed in the standard `file:line:col: error: msg`
shape. Exit codes: `0` ok, `1` compile error, `3` usage error.

#### Dumping generated WAM and IL for analysis

Two analysis flags write the compiler's intermediate code to a text file
so you can read exactly what it generates for a module. They are
diagnostic aids (**they do not change the emitted `.shmo`** (always WAM)
) and both **append**, so delete the target file between runs.

```bash
# Dump both the WAM and the region-form IL for a module.
shumway-compile --dump-wam prog.wam.txt --dump-il prog.il.txt --regions \
  -o prog.shmo prog.pl
```

- **`--dump-wam <file>`** decodes the just-built module and appends a
  readable disassembly of every predicate's WAM bytecode: the same
  `switch_on_term` / `try` / `retry` / `trust` dispatch and clause bodies
  the Tier-0 interpreter runs. (For ad-hoc, stdout-only WAM inspection of
  a single predicate, [`shumway-disasm`](#inspecting-compiled-bytecode-shumway-disasm)
  (next) is often handier; `--dump-wam` is the whole-module, dump-to-file form
  that pairs with `--dump-il`.)

- **`--dump-il <file>`** runs the Tier-1 IL compiler over each predicate
 (with the whole module as the callee map, so it can see the local
  closure) and appends each generated method's IL. Without `--regions`
  you get one method per predicate; with `--regions` you get the
  **region** methods, where a predicate and its transitively-reachable
  local callees are compiled into one IL method (each member a labelled
  block, intra-region calls a `br`). This is how you inspect what
  Tier-1 actually emits, including the region dispatch `switch`, the
  per-member blocks, and the inline first-argument index decision.

Each method is preceded by a header: `;;; user$pick/2 clauses=3 …` for
WAM, `;;; ===== region root=… members=[…] =====` or `;;; ===== compile
fid=… =====` for IL. Note the dump compiles **every** predicate as a
region root, so it is a superset of what runs (at runtime only
invocation-promoted predicates become roots; many are only reached as
members of another region).

> The same hooks are reachable in-process: set
> `Shumway.Compiler.Il.IlPredicateCompiler.IlDumpPath` (and
> `.RegionCompile`) before compiling, or use the `SHUMWAY_IL_DUMP` /
> `SHUMWAY_REGION` environment variables when running the REPL.

#### Inspecting compiled bytecode (`shumway-disasm`)

`shumway-disasm` compiles the static predicates in a source file (with
first-/multi-argument indexing) and prints the WAM bytecode the Tier-0
interpreter runs: the `switch_on_term` / `try` / `retry` / `trust`
dispatch plus each clause body. It is a diagnostic aid for understanding
or optimising code generation, not part of the build pipeline.

```bash
shumway-disasm benchmarks/vanroy/nreverse.pl      # every predicate
shumway-disasm -p conc/3 benchmarks/vanroy/nreverse.pl   # one predicate
shumway-disasm -e "p(X) :- X > 0."                # inline source
```

`-p Name/Arity` restricts the output (repeatable / comma-separated);
`-e <source>` disassembles inline source instead of a file. By default
it shows **release** bytecode (what the engine runs under
`compile_mode=release`: no `meta dbg_info` markers); pass `--debug` to
include the per-clause source-position markers. DCG rules are expanded;
directives are skipped. The same functionality is available in-process
via `Shumway.Compiler.Wam.PredicateDisassembler`.

For the **Tier-1 IL** counterpart (what the IL compiler emits for a
module, including region methods) use `--dump-il`
[above](#dumping-generated-wam-and-il-for-analysis), and `--dump-wam` for
a whole-module, dump-to-file WAM disassembly.

#### Packaging a third-party library into a bundle (`--consult`)

The per-file compile above reads each `.pl` **without running it**. That is
fine for ordinary Prolog, but a real third-party library (a constraint
solver, an attributed-variable package, a DCG-heavy grammar) often does
work *at load time* that its own clauses then depend on:

- **`term_expansion` / `goal_expansion`** that generate clauses by
  *executing* a predicate defined earlier in the same file (Scryer's
  `clpz`, `dcgs`, the `atts` machinery all do this);
- **operators** (`:- op(...)`) declared by a *dependency* that the
  importing file's clauses need in order to parse;
- **goal directives** (`:- assertz(...)`, any directive that is not a
  declaration) whose effects are part of the compiled program.

A file-at-a-time compile cannot see any of that (the hooks never run), so
it either fails to parse or silently drops the generated clauses. **`--consult`
compiles by actually loading the file** in a throwaway engine (directives
execute, hooks run, `use_module` dependencies are pulled in) and then writes
**one `.shmo` per module** the load brought into memory. This is how you take
a library written for another engine (SICStus, Scryer, SWI) and turn it into a
Shumway bundle *without editing its source*.

A library whose job is to install `term_expansion` / `goal_expansion` hooks for
the programs that import it keeps them in its bundle: loading the bundle makes
them live for whatever is consulted afterwards, as consulting its source does.
Scryer's `atts` is one: its hooks are what turn `:- attribute color/1.` and
`get_atts/2` in your program into working code.

**Worked recipe: a program using Scryer's `clpz`, from an unpatched
checkout.** Point Shumway at your own copy of the library (nothing
third-party is shipped in Shumway; you supply the sources). Say `app.pl` is:

```prolog
:- use_module(library(clpz)).
main :- X #> 2, X #< 6, label([X]), write(x(X)), nl, fail ; write(done), nl.
```

`app.pl` itself cannot be compiled file-at-a-time: it uses `clpz`'s
operators (`#>`, `#<`), which only exist once `clpz` is loaded. So the whole
thing goes through **one `--consult` pass over `app.pl`**: the ephemeral
engine loads `app.pl`, which pulls in `clpz` (its operators, its
load-generated clauses) and `clpz`'s own dependency graph, and every module
that ends up in memory is emitted as its own `.shmo`.

```bash
# 1. One consult pass over your program. -L points at your Scryer lib dir so
#    use_module(library(clpz)) resolves; -o names an output directory.
shumway-compile --consult -o out/ -L /path/to/scryer/lib app.pl
#   → out/app.shmo, out/clpz.shmo, out/atts.shmo, out/lists.shmo, … (19 objects)

# 2. Link them into a bundle. --allow-undefined is needed here (see below).
shumway-link -o app.shum --entry main/0 --allow-undefined out/*.shmo

# 3. Run it: no source, no Scryer present.
echo 'main, halt.' | shumway app.shum        # → x(3) x(4) x(5) done
```

**Why `--allow-undefined`.** A library written for another engine references
*that* engine's internal builtins: Scryer's `lists` calls `$unattributed_var/1`
and `$det_length_rundown/2`, which are Scryer primitives Shumway does not
provide. Those references sit on library branches the reachable runtime path
never takes (Shumway's own prelude `length/2` wins), so the program runs
correctly; but the linker's default strict check would refuse the bundle over
them. `--allow-undefined` downgrades those to warnings and still produces the
bundle: the engine only raises `existence_error/2` if such a predicate is
*actually called*. If your workload genuinely reaches one, that error tells
you exactly which primitive to supply (as a `[PrologPredicate]` foreign, or by
providing a `.pl` definition on the library path).

The resulting `app.shum` is a normal bundle: load it in the REPL, embed it
(`PrologEngine.FromBundle`), or turn it into a native executable with `--exe`
(below). You can add `--with-compiled-il` for a Tier-1 IL bundle, but whether
it pays off is library-dependent (for `clpz` the hot predicates are dynamic,
so IL helps less than for ordinary static code: measure your own workload).

Two things to know going in:

- **The directives DO run during compilation.** `--consult` executes the
  file. Only consult sources you trust, exactly as you would only *run* a
  program you trust.
- **You do not have to know in advance when to use `--consult`.** If a file
  needs it, `shumway-compile` and `shumway-link` say so in a hint. That
  happens when:
  - the file loads a library that changes the code of the files that load
    it (the library defines `term_expansion/2` or `goal_expansion/2`);
  - the file loads a library with a directive that runs a goal, such as
    `:- assertz(...)`. Without `--consult`, that goal does not run;
  - the file does not compile because it uses an operator from a library it
    loads, such as `#=` from `library(clpfd)`;
  - the file does not compile because a declaration names another module,
    such as `:- multifile(user:portray/1)`.

  Loading a library is not a reason by itself: the linker finds the library
  and links it either way.

  Some files are refused, with a message that shows the `--consult` command:
  a file that defines `term_expansion/2` or `goal_expansion/2`, and a file
  with a clause for another module (`M:Head :- Body`). Compiled on its own,
  the hook would never run, and the clause would define a predicate named
  `:`. A file that only declares one of those hooks `multifile` or
  `dynamic`, with no clause, is not refused.
- **A file-at-a-time compile does not run directives, and carries
  `:- initialization`.** An `:- initialization(G)` goal runs when the bundle
  loads, once all of it is in and in its module, as a compiled program runs
  it when it starts. A goal directive (`:- assertz(...)`, anything that is not
  a declaration) is dropped and reported as a warning naming it: write it as
  `:- initialization(...)`, or compile with `--consult`. `--consult` runs both
  while compiling; the object then carries the state they leave in its
  dynamic predicates, and its `initialization` goals do not run again when
  the bundle loads.
- **Conditional compilation.** Some conditions of `:- if` and `:- elif` are
  answered without running the program, and a consult and a file-at-a-time
  compile answer them the same way. The answer comes from the text above the
  directive, so a predicate defined further down does not exist yet. These
  conditions are `true`, `fail`, `false`, and the ones below, alone or joined
  with `,`, `;`, `\+` and `not/1`:
  - `current_predicate(Name/Arity)`.
  - `predicate_property(Head, Property)`, where `Property` is `built_in`,
    `defined`, `dynamic`, `static`, `multifile` or a variable. `Head` can
    also be written `user:Head`. The answer is the one `predicate_property/2`
    gives with the file loaded up to the directive.
  - `current_prolog_flag(Flag, Value)`, for the flags `bounded`, `dialect`,
    `double_quotes`, `unknown`, `occurs_check` and `verbose`.
  - `exists_source(Spec)`, for a file or a library: one Shumway ships, or one
    in the `-L` folders, in `SHUMWAY_LIBRARY_PATH` or next to the file.

  Each `:- if` needs its `:- endif` in the same file. If the `:- endif` is
  missing, you get a warning and the `:- if` ends with the file. An
  `:- else`, `:- elif` or `:- endif` without an `:- if` is ignored, with a
  warning.

  A consult runs any other condition as a goal, and the goal sees the text
  above it. If the goal raises an error, the condition counts as false and
  you get a warning. A file-at-a-time compile cannot run such a condition: it
  warns and treats it as false. Compile with `--consult` to have it run the
  way a consult runs it.

### Step 2: `shumway-link` (linker)

```bash
shumway-link -o app.shum \
  --entry main/0,init/1 \
  --entry shutdown/0 \
  [--allow-undefined] [--strip] [--map app.map] [-v] \
  lib.shmo util.shmo app.shmo
```

- One or more positional inputs: `.shmo` objects, `.pl` sources (compiled on
  the fly: file-at-a-time, or through the consult pipeline with `--consult`),
  and `.shum` librarian archives (members pulled on demand).
- **Reachability root** is either `--entry pred/N` (repeatable;
  comma-separated within a flag) or `--goal Term` (see
  [Producing a runnable executable](#step-3a-producing-a-runnable-executable)).
  At least one is required, except with `--library`. A predicate of a module
  with `:- module/2` is a root only if the module exports it.

| Flag | Effect |
|---|---|
| `-o, --output <path>` | Output `.shum` path (required). |
| `--entry pred/N[,…]` | Entry-point predicates. Repeatable; comma-separated within a flag. Refused with `--library`. |
| `--goal Term` | Adds the goal's head as an implicit entry point. Required when `--exe` is set. With `--library` and no `--exe`, the goal the bundle runs when it loads (see `--library`). |
| `--library` | Keep every predicate of every input: the bundle is a library loaded whole, and nothing is pruned. A `--goal` runs when the bundle loads, as the last `initialization/1` goal of the last input, in its module. |
| `--allow-undefined` | Downgrade missing-predicate errors to warnings; still produce the bundle. The engine raises `existence_error/2` at call time if the missing predicate is actually invoked. |
| `--warn-shadow` | Warn when a module's **local** predicate shares an indicator with another linked module's public: the C `static`-shadows-global shape. Legal either way (inside its module the local wins); the `--map` file always lists these regardless of the flag. (Two *publics* with the same indicator are always a `duplicate_public` **error**.) |
| `-L, --library-dir <dir>` | Directory searched to resolve a `use_module(library(X))` dependency not passed explicitly: `X.pl`/`X.shmo` is compiled and linked in (transitively), C-linker style: already-provided inputs win, source is the last resort. A `.pl` compiled without `--consult` also looks here for `exists_source(library(X))`. Repeatable; also reads `SHUMWAY_LIBRARY_PATH`. |
| `-dl, --dynlib <lib>` | Link against a library bundle (one linked with `--library`) without linking its code in. A call the inputs leave undefined is looked up in the library; the bundle records what it uses, and when it loads it attaches the library, checks that it still offers those predicates, and loads the modules that define them. `<lib>` is a `.shum` file, or a name found as `<lib>.shum` in the `-L` directories; at load the bundle finds it next to itself or on the library search path. Repeatable. A source with `:- ensure_loaded(bundle(<lib>))` is linked the same way without the option: the compiler records the directive in its `.shmo`, and the link finds `<lib>.shum` in the `-L` directories (under `--consult`, the file the consult attached). See [ADR-075](../architecture/adr/075-dynamic-library-bundles.md). |
| `--consult` | Compile `.pl` inputs **through the consult pipeline** (directives and `term_expansion` / `goal_expansion` hooks run, `use_module` dependencies load) instead of file-at-a-time: the linker equivalent of `shumway-compile --consult`. Needed when a source uses a library's operators or generates clauses at load time; every module the load brings in is linked. Without it, each `.pl` is compiled on its own and the linker finds its libraries. When a file needs `--consult`, the linker says so: the cases are listed under Step 1. A `.pl` that defines an expansion hook or a clause for another module is refused. |
| `-s, --strip` | Remove the embedded Prolog source and the clause terms from every bundle entry. Bytecode preserved, so the program runs the same; `clause/2` and `listing/1` no longer see its static predicates. Useful for size analysis / IP-protection. Without it, a release bundle (no source) still ships each module's clause terms, so `clause/2` and `listing/1` answer exactly as they do on the consulted source. A `.shmo` always carries the clause terms: it is an *intermediate* build artifact, like an object file with embedded IR, and the linker uses them for cross-module optimization (e.g. the meta-wrapper unfold). |
| `-m, --map <path>` | Write a C-toolchain-style audit file describing what landed in the bundle: per-module sizes, exported / dynamic predicate lists, local-shadows-public listing, dropped modules, totals, and the notes of the link by kind: predicates with no clauses in the sources that were linked as dynamic, modules pulled from each library archive. |
| `-i, --with-compiled-il` | Persist a Tier-1 IL assembly inside the bundle: each predicate switches from its bytecode to that IL once it is hot, with no IL generation at run time. By default the IL uses the **region** layout with the dead-region prune applied: a predicate and its local closure share one IL method, and each absorbed-only predicate drops its standalone IL. |
| `--no-region-prune` | With `--with-compiled-il`: emit one standalone IL method per predicate instead of the default pruned region layout. Mainly for inspecting the generated code; bundles are larger and typically slower. |
| `--strip-wam` | Implies `--with-compiled-il`. Drop the redundant WAM bodies of the predicates the bundle runs as IL: standalone-IL predicates (each has its own IL delegate) and, under the default region prune, the region-absorbed members too (each is reachable by functor id through its region method's member-entry cursor). The bundle then ships IL, not WAM, except for those whose bytecode the IL continues in when a delayed goal wakes (`freeze/2`, `when/2`, `dif/2`, constraints). JIT-only (the IL must load, not for Native AOT). |
| `--prune-report` | Stage-9 dead-region dry-run: report how many standalone forms would be prunable. Info diagnostic; no change to the bundle. |
| `--native-exports <path>` | Write what the native library must export for the blocks of the predicates in the bundle, those no entry reaches included, since a goal built at run time can call any of them: each C function they call (the string intrinsics aside) and each `extern` char array or char pointer they use, marked `DATA`. One per line, sorted: the body of a `.def` file's `EXPORTS` section. A function your interop class provides is listed too. |
| `--dump-wam <path>` | Append a disassembly of the WAM the bundle **ships** (each entry's final bytecode, after `--strip-wam` / region prune) to `<path>`. See [below](#dumping-the-shipped-il--wam-from-the-linker). |
| `--dump-il <path>` | Append the Tier-1 IL the bundle **ships** to `<path>` (implies `--with-compiled-il`). See [below](#dumping-the-shipped-il--wam-from-the-linker). |
| `-e, --exe <path>` | Emit a single-file native executable. See [step 3a](#step-3a-producing-a-runnable-executable). |
| `-g, --goal Term` | The goal the `--exe` runs at startup. Trailing `.` optional. |
| `--self-contained` | Used with `--exe`: bake the .NET runtime into the binary (~70 MB exe, runs on machines without .NET). Default is framework-dependent (~5-10 MB exe, requires the .NET 10 runtime on the target, or a later major version when 10 is not installed). |
| `--debug` | Used with `--exe`: build the executable for debugging. It runs the debug code of its modules and writes their source to files at startup, so a debugger attached to the process can set breakpoints and step (see [`debugger.md`](debugger.md)). Needs at least one module compiled with `shumway-compile --debug`, and no `--strip`. |
| `--debug-wait` | Like `--debug`, but the executable also blocks at startup until a debugger has attached and armed its breakpoints, so the first goal can be stopped in. Implies `--debug`. |
| `--dap-port <port>` | With `--exe --debug`: bake a VS Code (DAP) debug endpoint into the executable: it listens on `127.0.0.1:<port>` whenever it runs. At run time `SHUMWAY_DAP_PORT` overrides the baked port (`0` disables). Implies `--debug`. See [`debugger-vscode.md`](debugger-vscode.md). |
| `-d, --dll <path>` | Emit a loadable .NET class library embedding the bundle, with a factory that hands back a ready engine. See [step 3b](#step-3b-producing-a-loadable-net-class-library---dll). Mutually exclusive with `--exe`. |
| `-n, --native-dll <path>` | A native C library (DLL/.so/.dylib) backing `:- native` functions (resolved by P/Invoke). The bundle records its name so the engine auto-loads it at runtime; `--exe` copies each next to the executable. Repeatable. |
| `--dll-namespace <ns>` | Namespace of the `--dll` factory class. Default: inferred from the DLL filename. |
| `--dll-class <name>` | Class name of the `--dll` factory. Default `Bundle`. |
| `-v, --verbose` | Print the notes of the link to stderr as it runs: modules pulled from libraries, predicates linked as dynamic, modules recompiled, what was pruned. Without it the linker prints warnings and errors only. `--map` records the notes either way. |

The linker performs three checks:

1. **Duplicate publics.** Two modules declaring the same `:- public
   foo/N` is a fatal error (`duplicate_public` code).
2. **Reachability walk.** Starting from the entry points and every
   module's `:- ensure_linked` indicators, the linker follows the call
   graph. A goal written as an argument of `call/N`, `findall/3`,
   `catch/3` and the like is followed too, and so is one given to a
   predicate the prelude declares with `meta_predicate`, in each argument
   declared a goal (`setup_call_cleanup/3`), and one in `ifthen/2` and
   `ifthenelse/3`, which are control constructs: a cut in their Then or
   Else cuts the clause they are written in.
   Each edge resolves against, in order:
   - Module-local definitions (any visibility; an export-qualified
     module's dynamics are among them).
   - The flat global namespace (`:- public` and the `:- dynamic` of legacy
     modules across all loaded `.shmo`s).
   - The builtin registry.
   - The always-loaded prelude (`member/2`, `length/2`,
     `current_predicate/1`, etc.).
   - The exports of the engine's own libraries a module imports (`clpfd`,
     `clpr`, `coroutining`, `reif`), under the library's name as the
     importer's compiled calls spell them. Their code is not linked in: the
     bundle names them, and loading it loads each from its own baked bundle
     first, importing its exports into `user`.
3. **Missing predicates.** Anything unresolved is emitted as
   `missing_predicate` (error, or warning under `--allow-undefined`).
4. **Whole modules.** A module a root reaches is in the bundle whole, and
   a goal built at run time may call any of its predicates. So every
   predicate of a module that stays is walked as the roots are, and the
   modules those reach stay too. What only a predicate no root reaches
   calls, and nothing defines, is a `missing_predicate` warning: the link
   stands.
5. **Dead-code elimination.** Modules nothing in the bundle calls are
   dropped, with an `unreachable_module` warning.

Exit codes: `0` ok, `1` link error, `3` usage error.

#### Dumping the shipped IL / WAM from the linker

`shumway-compile --dump-il` / `--dump-wam` (above) dump a single module as a
**superset**: every predicate compiled as a region root. The linker's
equivalents dump the **ground truth of what the bundle actually ships**, after
reachability + the Stage-9 region prune:

```bash
shumway-link -o app.shum --entry main/0 \
  --strip-wam \
  --dump-il app.il.txt --dump-wam app.wam.txt \
  lib.shmo app.shmo
```

- **`--dump-il <file>`** appends the persisted Tier-1 IL the bundle ships:
  post-prune, region mode + forced roots (region prune is on by default). Each method
  is headed `;;; ===== persist region root fid=… members=N [member list] =====`
  (a region) or `;;; ===== persist fid=… clauses=N =====` (standalone). Implies
  `--with-compiled-il` (there is no IL to dump otherwise). This is the IL that
  runs cross-process and as `--exe`.
- **`--dump-wam <file>`** appends the WAM of each bundle entry's **final**
  bytecode, *after* any strip. With `--strip-wam` the dump shrinks to only the
  predicates that kept a Tier-0 body (with `--strip-wam` it can
  be empty: the whole user module runs on IL; that emptiness is the
  confirmation the strip was complete).

Both **append**: delete the files between runs.

### Step 3: Load the bundle

```csharp
var engine = new PrologEngine();
engine.LoadBundle("app.shum");
foreach (var s in engine.QueryAll("main(Result).")) {
    Console.WriteLine(s["Result"]);
}
```

`LoadBundle` consults every module in the bundle. Pre-compiled
bytecode embedded in the bundle warms the runtime so the first query
hits indexed dispatch immediately.

#### Loading a file over a linked program

You can load a source file after the bundle. What happens to a predicate that
both define depends on how the linked file was written:

- **With `:- module/2`**, loading the module again replaces it. The rest of the
  linked program calls the new version.
- **Without `:- module/2`**, the linked file keeps its own predicates and goes
  on calling them. The file you load gets its own version, apart from the
  linked one, and that is the one you call from the top level and from the
  files you load later. This is also how a compiled Arity/Prolog32 program
  works.

For example, if the linked file has these clauses:

```prolog
r :- s.
s :- write(old).
```

and you load a file with `s :- write(new).`, then `?- s.` writes `new` and
`?- r.` still writes `old`. If the first file is consulted instead of linked,
`r` writes `new`.

To be able to replace a part of a linked program, write that part as a
`:- module/2` file.

`listing(s)` shows the version you call. To see the linked one, name its module,
which is the name of its file: `listing(prog:s)`.

### Step 3a: Producing a runnable executable

For deployment as a standalone binary (no host application needed),
use `--exe`:

```bash
shumway-link -o app.shum \
  --exe ./myapp \
  --goal "main" \
  lib.shmo app.shmo
```

This produces `./myapp` (or `./myapp.exe` on Windows): a single-file
native executable for the current platform. On launch it loads the
embedded bundle, runs the goal, and exits with:

- `0`: the goal succeeded
- `1`: the goal failed, or called `abort/0`
- `2`: an uncaught Prolog exception or an unexpected host error

A `halt/1` in the goal ends the executable with the status it gives.
However it ends, the files the program left open are closed, with what it
wrote to them.

The executable's arguments reach the program as the `argv` flag,
without the executable's path: `./myapp foo bar` gives `[foo, bar]`. A
`--` among them is an argument like the others.

The `--goal` accepts both `main` and `main.` (the trailing
clause-terminator dot is optional). The argument is parsed and
validated syntactically at link time, so typos surface immediately.
The goal's head predicate is also added as an implicit reachability
root, so `--goal` alone is enough: `--entry` is optional in the
`--exe` flow.

**Deployment modes:**

- **Default (framework-dependent)**: ~5-10 MB single file. Requires
  the .NET 10 runtime on the target machine, or a later major version
  when 10 is not installed (the executable rolls forward to it).
- **`--self-contained`**: ~70 MB single file. The .NET runtime is
  baked in; the binary runs on machines with nothing installed.

The build host must have the .NET 10 SDK (which it does, since
`shumway-link` is itself a .NET tool). Cross-targeting other
platforms isn't supported yet: the produced binary matches the
current platform.

### Step 3b: Producing a loadable .NET class library (`--dll`)

`--exe` is for "the whole program *is* a Prolog goal". When instead you
have a **.NET application** that wants to call into Shumway for certain
goals, use `--dll`. It emits a .NET class library that embeds the bundle
and exposes a small factory you call to get a ready-to-query engine:

```bash
shumway-link greet.shmo \
  --dll ./Greeter.dll \
  --entry greet/1
```

`--dll` needs a reachability root just like a normal link: pass
`--entry` (or `--goal`). Unlike `--exe` there is no startup goal: the
DLL never runs anything on its own; it just makes the bundle available.

This produces `Greeter.dll` plus the Shumway runtime DLLs it depends on
(all written next to the output). Your application references `Greeter.dll`
and calls the generated factory:

```csharp
// The factory type is <Namespace>.<Class>: default Greeter.Bundle here
// (namespace inferred from the DLL filename, class defaults to "Bundle").
var engine = Greeter.Bundle.CreateEngine();

foreach (var sol in engine.QueryAll("greet(X)."))
    Console.WriteLine(sol["X"]);     // hello, world
```

`CreateEngine()` returns a fresh `Shumway.Embedding.PrologEngine` with the
bundle already loaded (it calls `PrologEngine.FromBundle` internally, so the
baked prelude warms the runtime). Call it once per engine you want: engines
are single-threaded, so use one per thread (or an `EnginePool`). The bundle
itself is parsed once and cached; `GetBundle()` exposes that shared
`Shumway.Embedding.Bundle` if you want to load it into engines yourself.

**Debugging the bundled program.** Pass `debug: true` to get a source-level
debuggable engine: the same as `shumway --debug`, but for the code embedded
in your DLL:

```csharp
var engine = Greeter.Bundle.CreateEngine(debug: true);
```

Attach a debugger to your process (as Managed .NET Core) and set breakpoints
in the bundled modules; a module that still carries its source is shown from
that embedded source. Enable it only if the bundle was built debuggable
(`shumway-compile --debug`); there is one debugger per process, so a second
`CreateEngine(debug: true)` throws. See [the debugger guide](debugger.md) for
the full picture.

**Naming the factory.** By default the namespace is inferred from the DLL
filename (`Greeter.dll` → namespace `Greeter`) and the class is `Bundle`.
Override either with:

| Flag | Effect |
|------|--------|
| `--dll-namespace <ns>` | The namespace of the generated factory class. |
| `--dll-class <name>` | The factory class name (default `Bundle`). |

So `--dll ./acme.dll --dll-namespace Acme.Rules --dll-class Engine` gives
`Acme.Rules.Engine.CreateEngine()`.

Foreign-predicate DLLs passed with `--foreign-dll` are copied next to the
output and auto-loaded by the engine at `CreateEngine()` time, exactly as
with `--exe`.

`--dll` and `--exe` are mutually exclusive (one bundle, one output shape).
The same `LibraryEmitter.Emit(...)` is available as a plain .NET API for
callers that drive the linker in-process.

### Step 3c: A top level with the program loaded

A program meant to be used interactively can ship as a top level with its
objects already loaded:

```bash
shumway --save-toplevel mytop lib.shmo app.shmo
```

Running `mytop` opens the interactive top level with `lib.shmo` and
`app.shmo` loaded, linked into one bundle. Startup goals, a `-t` goal and
quiet mode can be given when building it or when running it. See
[A saved top level](#a-saved-top-level).

### In-process (no CLI)

`ShmoLinker` is also a plain .NET API: no need to shell out:

```csharp
using Shumway.Embedding;

var result = ShmoLinker.LinkFromSources(
    sources: new[]
    {
        ("lib", File.ReadAllText("lib.pl")),
        ("app", File.ReadAllText("app.pl")),
    },
    entryPoints: new[] { new PredicateRef("main", 0) });

if (!result.Success) {
    foreach (var d in result.Diagnostics)
        Console.Error.WriteLine($"{d.Severity}: {d.Message}");
    return 1;
}

var engine = new PrologEngine();
engine.LoadBundle(result.Bundle!);
```

Related entry points:

- `ShmoLinker.Link(LinkConfig)`: the core synchronous link.
- `ShmoLinker.LinkAsync(LinkConfig, CancellationToken)`: thread-pool
  wrapper.
- `ShmoLinker.LinkFromFiles(paths, entries, ...)`: reads `.shmo`s
  from disk for you.
- `ShmoCompiler.CompileSource(source, fallbackModuleName)` and
  `ShmoCompiler.CompileFile(path)`: build `.shmo`s by hand for
  custom workflows.

---

## Module directives reference

A Shumway source file is one module. The following directives carry
link-time meaning:

| Directive | Effect |
|---|---|
| `:- module(Name).` | Sets this file's module name (default: filename without extension). Predicates are local unless `:- public`. |
| `:- module(Name, [a/1, b/2]).` | **Export-qualified** module: every predicate is module-private (renamed `Name$pred`); only the listed indicators are importable via `use_module`. Nothing goes to the flat global namespace, so two such modules may export the same name. |
| `:- public Name/N.` | Exports the predicate to the global namespace. Required for any predicate called from another module. |
| `:- public [a/1, b/2].` | List form of the above. |
| `:- use_module(library(X)).` | Loads library `X` (baked-in, or `X.pl`/`X.shum` on the library search path) and imports its whole export surface. |
| `:- use_module(library(X), [a/1]).` | As above but imports only the listed indicators, `Name/Arity` or `Name//Arity`; an `op/3` element adds nothing, since the module's operators come with any import. Importing a non-exported name is an error, and so is a list that is not a list of indicators. |
| `:- dynamic Name/N.` | The predicate is modifiable at runtime (`assertz`, `retract`). In a legacy module it is global, so other modules call it bare; in an export-qualified module it is the module's own, reached from outside as `Name:pred(X)`. Even with zero clauses, the indicator counts as defined. If the file defines the predicate with single-sided rules (`Head => Body`), those rules run as written and the predicate takes no asserted clause: `assertz/1` and `asserta/1` raise `permission_error(assert, procedure, Name/N)`. |
| `:- ensure_linked Name/N.` | Tells the linker to treat this predicate as a **reachability root**. Use it when the predicate is called only via runtime meta-call (`call/1` with a constructed goal): the static call graph won't see the edge, and without this hint the linker would drop the predicate as unreachable. |
| `:- ensure_linked [a/1, b/2].` | List form of the above. |

Other directives (`set_prolog_flag/2`, etc.) are honoured at consult time
but do not affect link-time decisions. A `:- set_prolog_flag(F, V)` directive
sets the flag as the consult reads it, and as the builtin does: a flag the
engine does not know, or a value outside the flag's domain, is reported with
the builtin's error, as any directive that raises is, and the load goes on.

A `set_prolog_flag/2` directive also travels with its module, and compiled
through the consult (`--consult`), so does every call to `set_prolog_flag/2`
that succeeded while the module loaded, an `initialization` goal's among
them. Loading the `.shum` makes those calls again, in order, once the bundle
is in, so a flag such as `lenient_escapes` or `double_quotes` governs what a
linked program reads at run time as it does after consulting the source.

`?- Goal.` in Prolog text is the Edinburgh spelling of a directive and is
equivalent to `:- Goal.` so the goal runs at consult time. This makes a 
pasted top-level transcript loadable as a file: the `?-` lines execute
instead of being misread as clauses.

### The order of a file's directives

A file loads from top to bottom. A goal directive is any directive that is
not a declaration, such as `:- assertz(...)`. It runs at the point where it
appears in the file:

- It sees the clauses above it, not the ones below. If it calls a predicate
  that the file defines further down, you get an existence error.
- If it sets an operator, a flag, a library directory or an expansion hook,
  the change applies to the text below it.
- Clauses above and below it still belong to the same predicate. A clause it
  asserts goes in at that point: `d(1). :- assertz(d(x)). d(2).` gives
  `d(1)`, `d(x)` and `d(2)`, in that order. If it loads another file, that
  file's clauses also go in at that point.

`:- initialization(G)` goals run after the whole file is loaded, in the order
they appear.

When you load a file again, with `reconsult/1` or by loading a module file a
second time:

- In a file without `:- module/2`, each predicate is replaced when the load
  reaches the first place the file mentions it: its first clause or its
  `dynamic` declaration. A goal above that place still sees the old
  definition. A predicate that the new text does not mention stays as it was.
- In a module file, the previous load is removed before the new one starts.
  This includes the predicates it declared `dynamic`, with all their clauses,
  also the ones added with `assertz/1`. Dynamic predicates that were never
  declared, only created with `assertz/1`, are kept.

If a file fails to load, `ensure_loaded/1` and `use_module/1` try to load it
again the next time.

When `use_module/1,2` cannot load a file, a goal gets the error. A directive
prints a warning, and the rest of the file is loaded.

A goal can assert clauses for a predicate before the file mentions it.
`consult/1` treats them like clauses asserted before the load: it keeps them
and adds the file's clauses after them. `reconsult/1` drops them. If a
predicate is dynamic only because something asserted to it, and the file
defines it without declaring it dynamic, `reconsult/1` of the file makes it
static.

If the clauses of a predicate are not together and the file has no
`:- discontiguous` declaration for it, the load stops with an error.
Everything above the last goal directive before that clause stays loaded,
and the goals up there have already run.

Under `arity_compat` the goal directives of the program's own files do not
run, as Arity's compiler takes none. The load warns about each one and goes
on. A file that `consult/1` or `reconsult/1` loads while the program runs is
read as Arity's interpreter reads it: each goal directive runs where it
stands, after the clauses above it. The clauses of a predicate need not be
together: all of them load, in the order of the text, with no error and no
warning.

### Standard order of terms

Shumway follows ISO 13211-1 §7.2.1 exactly, which differs from SWI on one
point worth knowing: between a **float and an integer the TYPE decides,
never the value**: every float sorts before every integer. The value only
breaks ties within one type.

```prolog
?- compare(Order, 1.1, 1).      % the float first, though 1.1 > 1
Order = <.

?- msort([3, 1.5, 2, 0.5, 1], L).
L = [0.5, 1.5, 1, 2, 3].
```

This matches GNU Prolog, SICStus and Scryer (SWI orders numbers by value).
It affects everything built on the standard order: `sort/2`, `msort/2`,
`setof/3`, `keysort/2`, `@</2` and friends.

### The occurs check

By default unification builds rational trees: `X = f(X)` succeeds and yields
a cyclic term, which `write/1` and `==/2` handle safely. The `occurs_check`
flag changes what happens when a unification would bind a variable to a term
containing that same variable:

| Value | Effect |
|---|---|
| `false` | Default. The binding is made; the result is a cyclic term. |
| `true` | The unification **fails** instead. |
| `error` | The unification raises `representation_error(term)`. |

```prolog
?- set_prolog_flag(occurs_check, true), -X = X.
false.
?- set_prolog_flag(occurs_check, error), X = f(X).
% error: representation_error(term)
```

The setting covers every unification: explicit `=/2`, clause-head matching,
the implicit unifications inside builtins, and attributed variables (so a
frozen variable cannot be bound into a cycle either). It takes effect
immediately, including for the remainder of the goal that set it, and on
both execution tiers.

`unify_with_occurs_check/2` keeps its own contract regardless of the flag:
it always fails, never raises, when the check trips. Conversely, terms that
are already cyclic remain legal values under `true`; the flag guards new
bindings, it does not retroactively reject existing terms.

### A dynamic predicate that changes while a call runs

A call to a dynamic predicate sees the clauses the predicate had when the
call began, as the standard says. A clause you add or remove while the call
runs does not change what the call sees.

Under the `arity_compat` flag, a call sees each clause as it is when the call
reaches it, as Arity's interpreter does:

- The call sees a clause you add at the end.
- It does not see a clause you add at the front. It is already past it.
- It does not see a clause you remove before it gets there.
- When the call enters a clause, it picks the next clause to try: the next
  one that can match its first argument. It does not see a clause you put
  between the two. In the last clause that can match, it sees no clause you
  add later.

```prolog
p(1).
p(2).

?- p(X), write(X), nl, X < 4, Y is X + 2, assertz(p(Y)), fail.
```

Under the flag this writes the numbers 1 to 5. Without it, it writes 1 and
2. If `p(1)` is the only clause, the goal `p(X), write(X), nl, X < 3, Y is
X + 1, assertz(p(Y)), fail` writes only 1: the call is in its last clause
when it adds the new one.

`retract/1`, `clause/2` and `clause/3` see the clauses as they are too. They
go on at the clause after the one they gave, whatever its arguments are. So
`retract(q(Key, X))` in a loop that adds clauses for the same key reaches
them while some clause stands after the one it took, and stops when it took
the last one. They differ from a call in this, as they do in Arity.
`recorded/3` and `retrieveh/3` read the terms recorded under a key or in a
hash table as they are at each retry. A clause that `assert/2` puts at a position follows the same rule.
A clause that `replace/2` puts in place of another is seen by a call that
has not entered the old one yet. `restore/0` keeps the clauses a predicate
starts with in common with the state it goes back to, so a call running in
them goes on to its next clause.

The flag in force when a call begins decides which rule the call follows.

A loop that adds clauses to the predicate it walks can run for ever under
the flag, as it does in Arity's interpreter. With `p(1)` and `p(2)`, the
goal `p(X), assertz(p(X)), fail` never ends.

### Integer limits

Integers are unbounded: arithmetic promotes past 64 bits transparently
(`X is 2^100` answers exactly), and rationals (ADR-039) build on the same
representation. "Unbounded" means no bound imposed by the language. The
ceiling is the representation's, which for Shumway is .NET's
[`System.Numerics.BigInteger`](https://learn.microsoft.com/dotnet/api/system.numerics.biginteger):
Microsoft documents it as having "no theoretical upper or lower bounds",
with any operation free to fail once a value grows too large for memory.
In practice its magnitude is indexed in 32 bits (a hard format cap near
2^31 bits ≈ 256 MB ≈ 646 million decimal digits per number), and internal
buffers give out somewhat earlier: measured on this engine, `2^100000000`
(a 12.5 MB integer) computes exactly and `2^1000000000` does not.

At the ceiling the engine raises the ISO error

```prolog
?- catch(_ is 2^2147483647, error(E, _), true).
E = resource_error(memory).
```

uniformly, whichever operation hits it (`^`, `<<`, a multiplication) and
whichever tier runs it.

### Float limits

Floats are IEEE 754 doubles, so the largest finite value is about
`1.797e308`. A float literal past the representable range raises
`representation_error(max_float)`, or `min_float` for a negative literal,
wherever the literal enters: source text, `read_term/2`, `number_chars/2`
and its family.

```prolog
?- catch(number_chars(N, "9.9e999"), error(E, _), true).
E = representation_error(max_float).
```

There is a single zero: the literal `-0.0` denotes plain `0.0`, as does
any arithmetic result that would be a negative zero, so `writeq(-0.0)`
prints `0.0` and agrees with `==/2` and `compare/3`, which treat the two
spellings as the same value.

A literal that underflows (`1.0e-999`) rounds to `0.0` and succeeds.
`atom_number('9.9e999', N)` fails quietly, keeping that predicate's
no-exceptions convention. Arithmetic that overflows at run time is a
different animal: `X is 1.0e308 * 10` raises
`evaluation_error(float_overflow)`.

### Digit separators

Long numbers are easier to read in groups, so you may put an underscore
between two digits of an integer. It groups the digits and is not part of the
value:

```prolog
?- X = 1_000_000.
X = 1000000.
?- X is 0xdead_beef + 0b1_0_1.
X = 3735928564.
```

Since integers here have no size limit, a literal can outgrow a line. After
the underscore you may leave a space, a line break, or a comment before
continuing with the digits, so a very long number can be written across as
many lines as it needs:

```prolog
big(1_
    /* the next 40 digits */
    2345678901234567890123456789012345678901).
```

Two rules to keep in mind:

- A digit **must** follow. Where none does there is no separator: the
  underscore begins a variable name, just as it does anywhere else.
- They work in every number: decimal, binary, octal and hexadecimal
  integers, and both parts of a float (`1_1.2_5e1_1`).

### Options of `read_term/3`

| Option | Gives |
|---|---|
| `variables(Vars)` | The term's variables, in order of first appearance. |
| `variable_names(Pairs)` | `Name = Var` for each named variable. |
| `singletons(Pairs)` | `Name = Var` for each named variable that occurs once. |
| `line_counts(Begin, End)` | The line of the term's first token, past any layout and comments, and the line of its end dot, counting from 1. |

At end of file the three lists are empty. `double_quotes/1`,
`syntax_errors/1`, `term_position/1`, `subterm_positions/1`, `cycles/1`,
`backquoted_string/1`, `character_escapes/1`, `module/1` and `comments/1`
are accepted, so code written for other systems runs, and have no effect.

`line_count(Stream, Line)` gives the line the next character of a text
input stream will come from.

### Text encodings

Each encoding has an official name, the one IANA registers, and aliases:

| Official name | Aliases |
|---|---|
| `'UTF-8'` | `utf8` |
| `'ISO-8859-1'` | `iso_latin_1` |
| `'US-ASCII'` | `ascii` |
| `'windows-1252'` | `cp1252` |
| `'UTF-16'` | `utf16`, `'UCS-2'` |
| `'UTF-16LE'` | `utf16le`, `'UCS-2LE'`, `unicode_le` |
| `'UTF-16BE'` | `utf16be`, `'UCS-2BE'`, `unicode_be` |
| `'UTF-32'` | `utf32` |
| `'UTF-32LE'` | `utf32le` |
| `'UTF-32BE'` | `utf32be` |

Any of these names works in the `encoding/1` option of `open/4`, in the
`encoding` flag and in the `:- encoding/1` directive.

`stream_property/2` and `current_prolog_flag/2` give the official name. Asked
about a specific name, they accept any name of the encoding, so on a UTF-8
stream both of these succeed:

```prolog
stream_property(S, encoding('UTF-8')).
stream_property(S, encoding(utf8)).
```

The default encoding is the value of the `encoding` flag, which starts as
`'UTF-8'`. Setting the flag changes it for the streams opened after that and for
the source files loaded after that.

This is what `open/3` and `open/4` do when nothing else is specified. `open/3`
behaves as `open/4` with no options.

| Mode | Encoding | Byte order mark |
|---|---|---|
| `read` | The one the mark says. With no mark, `encoding/1`, or else the default encoding. | Detected. With `bom(false)` there is no detection, and a mark reads as the character U+FEFF. |
| `write` | `encoding/1`, or else the default encoding. | Written only for `'UTF-16'` and `'UTF-32'`. `bom(true)` and `bom(false)` decide otherwise. |
| `append` | `encoding/1`, or else the default encoding. | Never written. `bom/1` is ignored. |

`'UTF-16'` and `'UTF-32'` are big-endian when written, and when read from a file
with no mark. Reading a file with a mark, the stream reports the encoding the mark
says, such as `'UTF-16LE'`.

`'ISO-8859-1'`, `'US-ASCII'` and `'windows-1252'` have no mark, so `bom(true)` writes
none. `'windows-1252'` is `'ISO-8859-1'` with the bytes 0x80 to 0x9F given to printable
characters, such as the euro sign and the typographic quotes. A stream
with `type(binary)` ignores both `encoding/1` and `bom/1`.

`stream_property/2` gives both choices as `encoding(Name)` and `bom(Boolean)`.
`user_input`, `user_output` and `user_error` report the encoding of the console, or
of the reader or writer the host gave them, and no `bom/1`. It can be a name `open/4`
does not take, such as `ibm850`. A host that gives `user_input` a reader of
plain text, with no bytes behind it, leaves it with no `encoding/1`.

Text that does not fit the encoding raises `representation_error(character)`:

- Writing a character the encoding cannot hold, such as `あ` to an `'ISO-8859-1'`
  stream. The stream stays usable.
- Reading bytes that are not valid in the encoding. A peek leaves them in place,
  and a read moves past them.

A module loaded as an SWI library, from a directory given as `-L swi:dir`, gets
the first alias of each row in place of the official name, which is what
libraries written for that system compare against. The rest of the program
still gets the official names.

### Source file encoding

A source file is read as UTF-8, or as the `encoding` flag says. A byte order
mark says otherwise, and so does a leading directive with any name from
[Text encodings](#text-encodings):

```prolog
:- encoding('ISO-8859-1').
```

`shumway-compile --encoding ISO-8859-1` reads the files it compiles that
way, where nothing in them says otherwise.

Bytes that are not valid in the file's encoding are a syntax error, reported
with their line, and the clause they are in is skipped. In a comment they do
no harm and are not reported.

### Reading past the end of a stream

When nothing is left to read, the first read gives the end of the stream:
`end_of_file` from `read_term/3` and `get_char/2`, and `-1` from
`get_code/2` and `get_byte/2`. The stream is then past its end. What the
next read does depends on the stream's `eof_action`:

| `eof_action` | The next read |
|---|---|
| `error` | Raises `permission_error(input, past_end_of_stream, S)`. |
| `eof_code` | Gives the end again. |
| `reset` | Tries the source again, for a terminal where more input can come. |

A file opened with `open/3`, or with `open/4` without the option, has
`eof_action(error)`, and `user_input` has `reset`. Under the
`arity_compat` flag files open with `eof_code`. The standard leaves the
default to each system, and some use `eof_code`. A program that reads
again after it got the end should open the file with
`eof_action(eof_code)`, or stop reading at the end.

A peek at the end, such as `peek_code/2`, gives the end and does not move
the stream past it. `at_end_of_stream/1` never raises.

On the standard input, `at_end_of_stream/0,1` waits for the next character
when the input is a file or a pipe, and holds once there is none, as it does
for any file: a program that reads its requests from a pipe ends its loop on
it. At a console it does not wait for a line to be typed, and the input is
not at its end until the end has been read. The reader an embedding host
gives to `PrologEngine.In` is treated as a console unless it implements
`IEndOfInputReader`.

### A stream over a text

`open_string(Text, Stream)` opens an input stream that reads `Text`, an
atom or a list of characters or of codes. The text is copied when the
stream opens.

```prolog
open_string("foo(X). bar.", S),
read(S, T1),        % T1 = foo(_)
read(S, T2),        % T2 = bar
read(S, T3),        % T3 = end_of_file
close(S)
```

The stream reads the text as it is: a line end is not translated, and
a CR-LF pair reads as two characters. Its `eof_action` is `eof_code`, so a
read past the end gives the end again. It reports `encoding('UTF-8')`.

It can be repositioned. `stream_property(S, position(P))` gives a count of
characters, and `set_stream_position(S, P)` goes back there directly, at the
same cost however far the place is. `line_count/2` gives the line of the
new place.

### Reading one key

`get_unbuffered_char(Char)` and `get_unbuffered_code(Code)` read from the
current input stream. On a terminal they wait for one key and return at
once: no Enter is needed and the key is not shown. What was written before
is flushed first, so a prompt is on the screen.

```prolog
confirm(Question) :-
    write(Question), write(' (y/n) '),
    get_unbuffered_char(Answer),
    nl,
    Answer == y.
```

Enter gives a newline. Keys with no character, such as the arrows, are
skipped. Ctrl+D gives the end of input, and so does Ctrl+Z on Windows:
`end_of_file` for the character and `-1` for the code.

At the top level, text typed after the query on the same line is read first.
Keys pressed while a goal is working wait for its next read, so a program can
be typed at while it works. `Esc` is the exception: unless a read is waiting
for a key, it cancels the query. Keys that no read took are dropped when the
query ends.

On any other stream, such as a file, a pipe or the reader of an embedding
host, they read one character, as `get_char/1` and `get_code/1` do. That
includes line ends. A host with its own keyboard implements `IKeyReader` on
the reader it gives to `PrologEngine.In`.

### Sockets, TLS and processes

`library(sockets)`, `library(tls)` and `library(process)` connect a program to the
network and to other programs. See [network-and-processes.md](network-and-processes.md).

### `set_stream/2`

`set_stream(Stream, Property)` sets one of two properties of an open
stream:

| Property | Effect |
|---|---|
| `alias(A)` | `A` names the stream from then on, and no longer names the stream it named before. A stream can have several aliases. |
| `eof_action(Action)` | What a read past the end of the stream does: `error`, `eof_code` or `reset`. See [Reading past the end of a stream](#reading-past-the-end-of-a-stream). |

Any other property raises `domain_error(stream_property, Property)`.

`user_input`, `user_output` and `user_error` can be given to another
stream of the same direction, input or output, and name it until it is
closed. Then each one names its terminal stream again, not a stream that
had it before. This sends everything a goal writes to a file:

```prolog
redirect(File, Goal) :-
    setup_call_cleanup(
        ( open(File, write, S),
          set_stream(S, alias(current_output)),
          set_stream(S, alias(user_output)),
          set_stream(S, alias(user_error)) ),
        Goal,
        close(S)).
```

`print_message/2` writes to `user_error`, so its messages go to the file
too. `set_stream(S, alias(current_output))` is the same as
`set_output(S)`, and `alias(current_input)` the same as `set_input(S)`:
neither one is an alias. When the current input or output is closed, it
becomes the stream that `user_input` or `user_output` names.
`close(user_output)` closes the stream the alias names, and closing a
terminal stream does nothing.

### Operator atoms as operands

An atom that is an operator cannot be the bare operand of another
operator; write it in parentheses. This includes the predicate-indicator
shape, so `mod/2` and `--> /2` are syntax errors and the readable forms
are `(mod)/2` and `(-->)/2`. Delimited argument positions still take the
bare atom: `f(-->)`, `[mod, is]` and `{-->}` all read fine, and so does
the atom standing alone as a whole term.

```prolog
?- X = (mod)/2.
X = (mod)/2.
?- atom_to_term('mod/2', T, _).
% error: syntax_error(...)
```

Sources loaded under a dialect (`library_dialect` or a dialect-tagged
library) keep that dialect's laxer reading, as do `arity_compat`
sources.

### Operator scope (ADR-046)

Operator tables are **module-scoped**, following SWI/YAP/Ciao/Scryer:

- `:- op(P, T, Name)` in a module's text defines the operator for that
  module's own source only; in module-less text it is global (`user`
  table), exactly the ISO behaviour.
- `:- op(P, T, user:Name)` (from anywhere) defines in the global
  (`user`) table (SWI's escape).
- A module's export list may carry `op(P, T, Name)` terms: importing the
  module (`use_module`, either form) activates those operators for the
  importer, in the importing module's table, or in `user` when the
  import happens at the top level (goal-form `use_module/1`, or directly
  consulting the module file).
- `op(0, T, Name)` inside a module hides an inherited global operator for
  that module only.
- Runtime `op/3` and `current_op/3` inside module code use the module's
  table; at the top level they use the global one.
- Separate compilation preserves all of this: a `.shmo`/`.shum` carries
  each module's own and exported operators, and `LoadBundle` restores the
  same scoping (a bundle module's private syntax never leaks into your
  code; its exported operators arrive when you `use_module` it).

### How a goal resolves (the name-lookup algorithm)

Resolution happens in three stages. Stages 1 and 3 are **identical**
everywhere (REPL consults, embedding `ConsultString`/`ConsultFile`,
`shumway-compile`) and a query you type at the REPL is treated as a clause
of the `user` module. Only stage 2 (binding the names nothing resolved
earlier) differs between the interactive engine and `shumway-link`.

**Stage 1: compile time.** Each body goal of a clause in module *M*
(*M* = `user` for non-module files and REPL queries) is resolved in this
order; the **first match wins**:

1. **Control constructs** (`,` `;` `->` `*->` `\+` `call/1` …) are
   transparent: resolution recurses into their sub-goals.
2. A **variable goal**: a bare variable body goal, or a variable in a
   goal argument of a meta-predicate (`findall/3`, `call/N`, …): is
   tagged with *M* and deferred to stage 3, which resolves it with *M*'s
   context when it runs.
3. A predicate declared **`:- dynamic`** in a plain file or a legacy module
   is referenced bare: those dynamics live in one flat global namespace
   (their clauses can be asserted from anywhere). An export-qualified
   module's dynamic is the module's own, item 4.
4. **M's own predicates** (anything *defined in the same file*, exported
   or not, and in an export-qualified module its dynamic predicates too,
   declared or asserted into it) resolve module-locally. Locals shadow
   everything: imports, other modules' publics, the prelude, **and C#
   builtins** (a file that defines `length/2` calls its own `length/2`;
   other modules are unaffected).
5. **M's import table**: entries added by `use_module/1,2` (and, for
   `user`, by the auto-import of a directly consulted `:- module/2`
   file); resolve to the exporting module's definition.
   First-import-wins on name collisions between imports.
6. In a legacy module, anything else is left as a **bare name** for stage
   2. In an export-qualified module, a name that is not a builtin, a
   `:- public` predicate or the prelude's is the module's own, resolved
   when it runs: a dynamic asserted into the module later is found, and
   anything else is an existence error. A plain file's dynamic is reached
   from such a module as `user:p(X)`.

**Stage 2: binding bare names.**

*Interactive / embedding* (at query setup, against everything consulted so
far), a bare name binds to a **C# builtin** first; else the **global
namespace** (legacy modules' `:- public` predicates, the global dynamics,
the prelude); else it stays unresolved and, if the call is reached, the
`unknown` prolog_flag decides: `error` (default, ISO
`existence_error(procedure, N/A)`), `fail`, or `warning`.

*Compiled (`shumway-link` → `.shum`/`--exe`)*: the same binding is done
once, at link time, by the reachability walk. Each call edge resolves in
order: **module-local → the module's imports → global public → global
dynamic → builtin → prelude**. An export-qualified module does not see the
global dynamics: a name it does not define or import, and that is not
public, is its own. A name that a clause of the program asserts
(`assertz(counter(0))`) counts as defined. `user:p(X)` reaches a predicate
of a file without `:- module/2`; when two such files have a private `p/1`,
one of them has to declare it `:- public`. An edge that resolves nowhere is a
`missing_predicate` **error** (`--allow-undefined` downgrades it to a
warning and leaves the runtime `unknown`-flag behaviour). Modules nothing
reaches are dropped (dead-code elimination): entry points,
`:- ensure_linked` and imports are the roots, a module they reach brings
every module its own predicates call, and `.shum` library archives
are pulled member-by-member, first-provider-wins, only when an edge needs
them. The behaviour of a resolvable goal is therefore the same as in the
REPL; the difference is *when* you find out about an unresolvable one
(link error vs runtime error) and that unreachable code is not shipped.

**Stage 3 (runtime meta-calls.** A goal built at runtime) `call/N`, a
variable body goal, a goal from `assert`-ed clauses, an explicit
`M:Goal`; resolves the same way in the REPL and inside a linked
executable (bundles carry every module's import table):

1. Module qualification is unwrapped (`M:G`, innermost wins); on a control
   construct the module distributes into the branch goals.
2. Control constructs route to their cut-transparent helpers; `!`, `true`,
   `fail` are handled inline.
3. If the goal carries a module *M* (an `M:G`, or a variable goal that
   originated in *M*'s code): **M's own predicates** (including
   non-exported locals: `call(mymod:internal(X))` works, SWI-style) →
   **M's import table** → fall through.
4. The **C# builtin** registry.
5. The **global namespace**: `user`'s predicates, publics, the global
   dynamics, the prelude.
6. Still nothing → the `unknown` flag, as above.

An `M:Goal`, written in the code or built at run time, reaches `M`'s
predicates whether `M` exports them or not, in the REPL and in a linked
program alike: qualifying is how code outside `M` calls one of its private
predicates.

**Rules of thumb.** Nearest context wins: own module > imports > global.
A module's predicate that it does not export or declare public is private:
from outside the module it is reached only as `m:p(X)`. A goal or closure a
module passes to a meta-predicate (`maplist(check, L)`, `freeze(X, G)`)
still runs in that module. Builtins are shadowed only by a module that
*defines* the name itself. The prelude is always visible without imports.
Consulting a `:- module/2` file directly auto-imports its exports into
`user`; loading it as a `use_module` dependency does not.

**Dynamic predicates and modules.** There are two worlds. In the legacy
one, a plain file, a `:- module(Name)` module and anything compiled under
`arity_compat`, every dynamic predicate is global: any module asserts,
retracts and calls it bare. In the modern one, a `:- module/2` module owns
its dynamic predicates as it owns its statics: what the module declares
`:- dynamic` or asserts is its own, two modules with a `counter/1` each
keep their own data, and from outside the module its `p/1` is reached as
`m:p(X)`, `assertz(m:p(1))`, `retract(m:p(X))`, `clause(m:p(X), B)`,
`current_predicate(m:p/1)`. The predicate argument of `assert`,
`retract`, `retractall`, `abolish` and `clause` is a meta-argument: it
names a predicate of the module the call is written in, so
`keep(T) :- assertz(T)` in module `m` asserts `m`'s predicate, and with
`:- meta_predicate keep(:)` the caller's; `G = assertz(p(1)), call(G)`
asserts the module's too. `assertz(z:q(1))` creates the module `z`. An
exported dynamic is one predicate, shared with its importers. A plain
file's dynamic is reached from a modern module as `user:p(X)`, and the
engine's hook facts (`file_search_path/2`, `library_directory/1`,
`portray/1`) are the global module's: a module adds to them as
`user:file_search_path(...)`. `m:consult(File)` and `consult(m:File)` load
a file without a module directive into `m`, and so does `consult(File)`
called from `m`'s own code. The same rules hold on the two reference
systems for modules.

**Asking what a module has.** `current_predicate(m:Name/Arity)` enumerates
what `m` defines, private or exported. Without a module it asks the module
the call is written in: `user` at the top level and in a plain file, the
module itself in a `:- module/2` file. An import is not a definition, so it
is not listed where it is imported. `predicate_property/2` is what tells
where a predicate comes from:

```prolog
?- predicate_property(m:helper(_), exported).           % m exports it
?- predicate_property(user:helper(_), imported_from(M)). % user imports it from M
?- predicate_property(Head, defined).                   % callable from here, imports included
```

It fails for a predicate the asking module can neither call by name nor
import, another module's private among them. `current_module/1` enumerates
the modules.

The engine's own libraries are modules with export lists, so loading two
libraries with overlapping surfaces (say `clpfd` and `clpz`, which share
`#=`, `in`, …) is two imports that collide: the first import wins the bare
name, and the engine warns on stderr (aggregated per module, in either load
order), as it does when an import hides a legacy module's publics or a
legacy module's publics land under an existing import (the prelude is
exempt). To reach the other side explicitly, qualify the call:
`clpfd:sum(...)`.

### Invariants the linker enforces

- **Public predicates are globally unique.** Two modules cannot both
  declare `:- public foo/N`.
- **A local predicate is only visible inside its own module.** Calls
  from another module won't resolve and the linker reports a
  `missing_predicate` (unless a different module also declares the
  predicate public/dynamic).
- **A legacy module's dynamic predicates may share the indicator across
  modules.** All contribute to the same global dynamic store at runtime.
  An export-qualified module's dynamic predicate is its own, like a local,
  and is linked under its mangled name.

---

## Worked example: tiny rules engine

`grandparent.pl`:

```prolog
:- module(grandparent).
:- public grandparent/2.
:- public parent/2.
:- dynamic parent/2.

grandparent(X, Z) :- parent(X, Y), parent(Y, Z).
```

`facts.pl`:

```prolog
:- module(facts).
:- public load_facts/0.

load_facts :-
    assertz(parent(tom, bob)),
    assertz(parent(bob, alice)),
    assertz(parent(alice, dave)).
```

`app.pl`:

```prolog
:- module(app).
:- public main/0.

main :-
    load_facts,
    grandparent(X, Y),
    format("~w is a grandparent of ~w~n", [X, Y]),
    fail.
main.
```

Compile and link:

```bash
shumway-compile -o grandparent.shmo grandparent.pl
shumway-compile -o facts.shmo facts.pl
shumway-compile -o app.shmo app.pl

shumway-link -o demo.shum \
  --entry main/0 \
  grandparent.shmo facts.shmo app.shmo
```

Run it from a host program:

```csharp
var engine = new PrologEngine();
engine.LoadBundle("demo.shum");
engine.Query("main.");
// tom is a grandparent of alice
// bob is a grandparent of dave
```

Now try breaking it. Comment out `:- public parent/2.` in
`grandparent.pl` and re-run the pipeline:

```text
shumway-link: error: Predicate parent/2 (called by 'facts':load_facts/0) is not
                     defined in any linked .shmo, builtin, or prelude. (facts)
```

The linker catches the missing reference before deployment instead of
letting it surface as `existence_error/2` from a customer's machine.

---

## Native AOT publishing

The REPL (and any host that does not require runtime IL compilation)
can be published as a self-contained native executable:

```bash
dotnet publish src/Shumway.Repl/ -r win-x64 -c Release
```

Under AOT, Tier-1 IL promotion is cleanly skipped (the IL compiler is
never even constructed) and the engine runs on the bytecode
interpreter only. See [`native-aot.md`](native-aot.md) for the full
story, including the Windows toolchain requirements.

## .NET Framework hosts

Shumway also multi-targets **.NET Framework 4.8**, so a legacy C#
application (32-bit included) can embed the engine, promote to Tier-1 IL
at runtime, and load persisted-IL bundles (link those with the net48 build
of `shumway-link`). See [`net-framework-hosts.md`](net-framework-hosts.md)
for the deployment matrix, the app.config a Framework host wants, and the
32-bit memory limits.

## Logtalk

Shumway is a working backend for [Logtalk](https://logtalk.org/). Logtalk
3.103.0 and later support it as they come (its `shumwaylgt` script); for an
earlier release, the glue (a backend adapter and a launcher) ships in this
repository under `logtalk/`. The standard Logtalk library test suites and
benchmarks run on it (Tier-1 IL promotion included). See
[`logtalk.md`](logtalk.md).

## Debugging

Shumway has a source-level debugger with two IDE frontends over one engine
core: breakpoints (including conditional ones whose condition is a Prolog
goal) in your `.pl` files, a call stack of your own predicates, the variables
of each frame, and stepping through the Prolog ports.

- **Visual Studio 2026** (Windows), the richest integration: a program that
  calls out to C# or native C shows those frames in the *same* mixed stack.
  See [`debugger.md`](debugger.md).
- **VS Code** (Windows and Linux): cross-platform, over the Debug Adapter
  Protocol: launch or attach, Debug Console evaluation in the live engine,
  variable editing, Jump to Cursor, logpoints. Works against the REPL
  (`--dap`), any embedded host (`SHUMWAY_DAP_PORT`), and linked executables
  (`--dap-port`). See [`debugger-vscode.md`](debugger-vscode.md).

---

## Limits

Integers are unbounded; the heap, the stacks and the trails grow as a query
needs them, up to [the limit you set](#a-limit-on-a-querys-memory). Three
limits are deliberate.

| Limit | Value | At the limit |
|---|---|---|
| Arity of a compound term | none: the `max_arity` flag is `unbounded` | past address-space capacity, `resource_error(finite_memory)` |
| Arity of a predicate | 1023, the `max_procedure_arity` flag | `representation_error(max_procedure_arity)` when a clause is defined or an indicator names one |
| Expansions of one term or goal along one path | 127 | `resource_error(expansion_depth)` |
| Items shown of one answer | 100, the `answer_max_depth` flag; 0 shows all | the rest reads as `...` |

A term's arity has no limit of its own, only cost: arity N is N+1 cells of
eight bytes, and what refuses an absurd request is the address space (the
refusal comes before any allocation, so probing it returns at once). A wide
term of variables is how an array is modelled, and
`functor(A, array, 1000000)` builds one. Predicates are different: a clause
head wider than 1023 arguments cannot be defined, by `assertz/1` or by a
consulted file alike.

The expansion budget counts replacements along one path, not goals in a
clause. A hook is applied again to what it produces, so one that expands a
goal into itself never finishes; to recurse deeper on purpose, mark what is
already expanded with the identifier list of `term_expansion/6`.

Only answers are shortened. `write/1` prints what it is given.
