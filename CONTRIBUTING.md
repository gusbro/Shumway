# Contributing to Shumway

Thanks for your interest in Shumway — a Prolog compiler and interpreter for
.NET. Contributions of all kinds are welcome: bug reports, failing test cases,
documentation fixes, new builtins, and engine work.

## License of contributions

Shumway is [MIT-licensed](LICENSE). By submitting a contribution you agree that
it is provided under the same MIT license (inbound = outbound). There is no
separate CLA or DCO sign-off to complete — keep it simple. Only contribute code
you have the right to license this way.

## Getting started

You need the **.NET 10 SDK** (the build targets .NET 10; the engine runs on
.NET 9+). `global.json` holds the build to the newest 10.0 SDK installed, also
on a machine that has a newer major version.

```
dotnet restore
dotnet build
dotnet test
```

The [user guide](docs/guide/user-guide.md) walks through the REPL, the
embedding API, and the `compile` → `link` → `exe` toolchain. The
[architecture overview](docs/architecture/overview.md) is the map of the engine.

## The test gate

A change is expected to keep the full gate green. It is six test projects:

```
tests/Shumway.Tests.Core/
tests/Shumway.Tests.Interpreter/
tests/Shumway.Tests.Compiler/
tests/Shumway.Tests.IsoConformance/
tests/Shumway.Tests.Embedding/
tests/Shumway.Tests.DialectInterop/
```

`DialectInterop` always runs in the gate; its deep library sweeps
additionally self-skip unless `SHUMWAY_SCRYER_LIB` / `SHUMWAY_SWI_LIB` point
at real library checkouts, so a machine without them still gets a green,
meaningful run. This section is the single source of truth for the gate —
if another document disagrees with it, this one wins.

`dotnet test` at the repository root runs them all. For engine-internal changes,
the `Embedding` project is the one that exercises Tier-1 IL and the higher-level
API, so run it even when your change looks Core-only.

When working on the engine, the `SHUMWAY_*` environment variables and the
build-time diagnostic constants (`-p:ShumwayDiag=true` and friends) are
catalogued in [`docs/guide/configuration.md`](docs/guide/configuration.md) —
the trace/dump/profile switches live there.

### Slow tests

A test that takes 4 seconds or more on its own, on a machine with nothing
else running, carries `[Trait("Category", "Slow")]` and one or more
`[Trait("Area", ...)]` traits naming what it covers: `wasm`, `il`, `bundle`,
`dynamic`, `terms`, `memory`, `attvar`, `quads`, `debugger` or
`compression`. A test whose cases each repeat an expensive setup is made
cheaper instead: the cases share the setup. When only some cases of a theory
are slow, they move to a method of their own that carries the traits.

`tests/gate.ps1` leaves the Slow tests out, except those of the areas the
change touches. The script lists the files of each area, and a changed test
file brings in the areas of its own tests; `-Areas` adds areas by hand.
`tests/gate.ps1 -Level full` runs all of them, before a merge, and so does
the CI of a pull request. A test that measures wall-clock time also carries
`[Trait("Category", "WallClock")]`: a shared runner cannot hold it, so only
the local full gate runs it.

### Suites written outside the project

Two conformance suites that this project did not write run on the built top
level: the ISO test patterns (`tests/schimpf`) and the ISO conformity suites
(`tests/conformity`). Their data is not in the repository. `tests/conformance.sh`
runs both and compares the result with the `expected.txt` of each. CI runs it
once a week and when the runners change; the `full` gate runs it for the
suites whose data is on the machine and says which it skipped.

### The NuGet package

The engine is published as one package, `Shumway` (`build/Shumway.Package`):
its seven assemblies and the source generator. The package is no part of the
gate. Before it is published, check it as an application takes it:

```
powershell -File tests/gate.ps1 -Level package
```

That runs `tests/test-package.ps1`: it packs the engine into
`artifacts/package`, checks the files the package holds, and builds and runs
`tests/Shumway.Smoke.Package` against it from a directory outside the
repository. With `-Suffix preview.1` the script packs a prerelease of the
version. The `NuGet package` workflow runs the same script by hand on GitHub,
with an application for each .NET the package is for, and leaves the package
as an artifact of the run.

### Measuring the WebAssembly tier

The wasm tier exists for the browser, so **its performance is measured in a
headless browser and nowhere else**. The desktop harness
(`DesktopWasmWorld`) is for CORRECTNESS: it runs the same modules against
the same engine, and a differential or a counter taken there is as good as
any. A TIME taken there is not comparable, because the two worlds stage the
engine's memory differently — the desktop world copies the live heap, stack
and trail into linear memory on every chain entry, and the browser pins the
engine's own arrays and copies nothing.

That difference is structural rather than a choice. In the browser the
.NET runtime is itself compiled to wasm, so the engine's arrays already
live inside the linear memory the module imports: pinning one and handing
over its address gives the module the real array, and there is nothing to
copy because there is one memory. On the desktop the module runs against a
private memory block while the arrays are managed objects in the CLR heap,
two address spaces, and wasm code can only address offsets into its own
memory. Pinning there would stop the GC moving an array; it would not move
the array inside the block, so it buys nothing. Closing the gap would mean
allocating the engine's areas in unmanaged memory inside that block, which
is surgery on the interpreter and the heap GC for a harness's benefit.

The gap is not a constant factor, which is why this is a rule and not a
caveat. Measured on clpr, whose heap grows as it runs: on the desktop the
per-crossing cost grew with the problem (35, 52, 91 us as the work doubled
twice), making the tier look 5x SLOWER than Tier-0 and getting worse; in
the browser the same program and the same counts came out 1.1-2.2x FASTER.
The desktop number was not pessimistic, it was measuring the harness.

Browser measurements go through the page's probes (`#wasmbench`,
`#wasmgrain`), driven headless; see `docs/benchmarks/browser.md`. The
counters (chains, deopts, builtin exits, hops) ARE comparable between the
two worlds — they are counts, not times, and they come out identical.

Guidelines for tests:

- **Every WAM instruction and every builtin** carries tests for its semantics;
  new ones should too.
- **Builtins with ISO semantics** get conformance tests under
  `tests/Shumway.Tests.IsoConformance/`. Ask their goals with `Ask` and
  `AskAll`, so that the run with `SHUMWAY_GOAL_FORM=clause` (or `compiled`)
  asks them from a clause too.
- **Cut and backtracking** are easy to get subtly wrong — a change there wants
  dedicated coverage.

## Coding conventions

- **Zero warnings — enforced.** The build treats warnings as errors
  (`Directory.Build.props`). Fix a warning at its source; do not suppress it
  wholesale. A genuinely unavoidable case is silenced narrowly and locally
  (a targeted `#pragma warning disable <code>` with a comment), never by
  relaxing the invariant.
- **Standard .NET naming**: PascalCase types/methods, camelCase locals,
  `_camelCase` private fields.
- **Avoid LINQ and allocation in hot paths** (interpreter dispatch, unification,
  trail unwind). Use plain indexed loops; reach for `Span<T>` / `ref struct`
  for zero-allocation slices; prefer small immutable `struct`s for the value
  types (`Cell`, `FunctorId`, `AtomId`).
- **No `async` in the interpreter core** and **no `[ThreadStatic]` for engine
  state** — engines must stay thread-agile.

### Comments

A comment states something the code cannot show: an invariant, a constraint, a
non-obvious trick, or a trap ("don't simplify this to X — it breaks Y because
Z"). One to three lines. Not a narrative of what the code does, not history
(that lives in git), not measurement archaeology. Reference an ADR when the
rationale has one.

## Invariants and major decisions

Some things are load-bearing across the whole engine and are **not** changed as
a side effect of a feature. Before touching engine internals, read
[`docs/architecture/invariants.md`](docs/architecture/invariants.md) — the
consolidated catalog (cell layout, the two trails, atom-id stability, the
module model, dense bytecode, the logical update view, tier boundaries, GC).

A change that would break an invariant — or that is otherwise a **major
decision** (a new cell tag, a trail-format change, a new top-level opcode, an
atom-GC strategy change, a module-resolution change, a backtracking/choice-point
model change, a new external dependency, a threading-model change) — should
**stop and propose an [ADR](docs/architecture/adr/)** before implementation.
The process is described in
[`docs/architecture/decision-policy.md`](docs/architecture/decision-policy.md).

When you describe a change, it helps to say which kind it is:

- **fix** — corrects an existing implementation against its intended behaviour;
- **extension** — a new capability within the current design;
- **redesign** — changes an ADR (needs the ADR amended first).

## Dependencies

All dependencies must be permissively licensed (MIT, MS-PL, Apache-2.0, BSD).
No GPL/LGPL/AGPL. Adding a dependency is a major decision (see above).

## Commits and pull requests

- Write clear commit messages: what changed and why, in prose.
- Keep a PR focused on one logical change; include the tests that validate it.
- State plainly if something is left unfinished or a test is skipped — an honest
  "this part isn't covered yet" is better than a green wall that hides a gap.

## Reporting bugs

A failing Prolog program is the best bug report. The most useful form is a
minimal snippet plus what you expected and what Shumway did — ideally as a query
that reproduces it in the REPL, or a small xUnit test. If it is a conformance
divergence, a pointer to the relevant ISO clause or the behaviour of another
Prolog system (SWI, GNU, Scryer) helps a lot.
