# Native AOT

Shumway can be published as a self-contained **Native AOT** executable:
a single native binary with no .NET runtime dependency and no JIT.

## What runs under AOT

- **Tier-0 (the bytecode interpreter) is AOT-compatible** and runs the
  full engine: the compiler, builtins, the prelude, CLP(FD) and CLP(R).
- **Tier-1 (IL promotion) is not**: it is runtime code generation
  (`System.Reflection.Emit`), which Native AOT does not support
  by design. Under AOT the engine cleanly stays on Tier-0:
  - `IlPromotionStore` checks `RuntimeFeature.IsDynamicCodeSupported`
    and, when false, never compiles and never even constructs the IL
    compiler (so its reflection-heavy type initialiser is never reached).
  - `PrologEngine.LoadBundle` skips a persisted-IL blob under AOT and
    uses the bundle entry's bytecode instead.

  Tier-1 is a performance tier, on by default where the runtime can
  generate code (`engine.IlPromotion.Threshold`, 0 to turn it off); the
  interpreter answers every query correctly without it.

## What does not work in a native program

These give an error with a message:

- A `:- native` call into a native library (`UseNativeLibrary`,
  `--native-dll`). Calls to the interop class (`UseNativeInterop`) work.
- `--foreign-dll`. Use the framework-dependent `shumway`.
- `--save-toplevel`. Use the framework-dependent `shumway`.

A bundle written by a native program has bytecode only, without compiled IL.
`shumway-link --with-compiled-il` gives a warning (`no_compiled_il`) when it
runs natively.

## Publishing

The REPL project (`src/Shumway.Repl/`) is the AOT publish target. AOT is
**opt-in at publish time**: the `.csproj` does not set `<PublishAot>`, so an
ordinary build stays a normal managed binary; pass `-p:PublishAot=true` to
`dotnet publish` to produce the native `shumway` executable:

```
dotnet publish src/Shumway.Repl/ -r win-x64 -c Release -p:PublishAot=true
```

The output is `src/Shumway.Repl/bin/Release/net10.0/win-x64/publish/shumway.exe`:
a self-contained native binary of about 22 MB, libraries included. The
publish turns off Tier-1 (the `Shumway.RuntimeCodegen` switch), so the binary
does not include the IL compiler. The Native AOT workflow publishes and runs
it on Linux every two weeks.

## Windows native-link requirement

Native AOT compiles managed code to native object code (ILC) and then
**links it with the platform C/C++ linker**. On Windows that linker is
MSVC `link.exe`, which comes with the **Visual C++ build tools**
("Desktop development with C++": either Visual Studio or the standalone
Build Tools).

The publish locates the C++ toolchain by running `vswhere.exe`. If
`vswhere.exe` is not on `PATH`, the link step fails with, e.g.:

```
'vswhere.exe' is not recognized as an internal or external command
error MSB3073: ... link.exe ... exited with code 123
```

`vswhere.exe` ships at:

```
C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe
```

Two reliable ways to make the link step succeed:

1. Run `dotnet publish` from a **Developer Command Prompt / Developer
   PowerShell for VS**: these put the toolchain on `PATH`.
2. Prepend the VS Installer directory to `PATH` for the publish, e.g. in
   PowerShell:

   ```
   $env:PATH = "C:\Program Files (x86)\Microsoft Visual Studio\Installer;$env:PATH"
   dotnet publish src/Shumway.Repl/ -r win-x64 -c Release -p:PublishAot=true
   ```

The ILC (managed → native) step itself has no such dependency; only the
final native link does. On Linux/macOS the system `clang`/`ld` toolchain
is used and no equivalent setup is needed.

## Embedding the engine in a native program

The host references `Shumway.Embedding` and `Shumway.Libraries`. It must keep
`Shumway.Libraries` in the publish, because the engine loads it by name:

```xml
<PublishAot>true</PublishAot>
...
<ItemGroup>
  <TrimmerRootAssembly Include="Shumway.Libraries" />
  <RuntimeHostConfigurationOption Include="Shumway.RuntimeCodegen" Value="false" Trim="true" />
</ItemGroup>
```

The `RuntimeHostConfigurationOption` line is optional. It removes Tier-1,
which does not run in a native program.

Typed conversions (`ToTerm<T>`, `FromTerm<T>`, typed queries) have these
limits:

- Scalars, strings, `Term`, arrays, `Nullable<T>`, `[PrologTerm]` types and
  types with a converter (`RegisterConverter`) work in both directions, also
  as array elements.
- `List<T>`, tuples and dictionaries convert to a term, but not back.
  `FromTerm<List<int>>` throws `NotSupportedException`. Use an array, or
  register a converter.
- `KeyValuePair` does not convert in either direction.
- A `[PrologTerm]` type inside a collection is not found. Register a
  converter for it.
- `ToTerm<T>` or `FromTerm<T>` with an array type gives an IL3050 warning
  about `Array.CreateInstance`. Shumway does not call it, so the warning can
  be ignored.
- `RegisterPredicates(object)` may lose methods to trimming. Use
  `RegisterPredicates(Type)` or `RegisterPredicates<T>()`.

`tests/Shumway.Smoke.Aot` checks these cases.

## Debugging under AOT

The VS Code (DAP) debugging endpoint survives an AOT publish: the DAP layer
is deliberately reflection-free (hand-rolled JSON over
`JsonDocument`/`Utf8JsonWriter`: see `Debugging/Dap/DapWire.cs`), so an
AOT-published binary built from debug-compiled sources still serves
`--dap` / `SHUMWAY_DAP_PORT`. The Visual Studio (Concord) frontend also
works (its channel is plain pinned memory) with the usual AOT caveat that
everything runs Tier-0.
