# The test gate, by level.
#
#   powershell -File tests/gate.ps1                 # level from the changed files
#   powershell -File tests/gate.ps1 -Level step     # Core, Interpreter, Compiler, ISO, Embedding
#   powershell -File tests/gate.ps1 -Level engine   # + the wasm tests (Release, diagnostics)
#   powershell -File tests/gate.ps1 -Level full     # + every Slow test, the net48 build with its toolchain, the web build, the conformance suites: before a merge
#   powershell -File tests/gate.ps1 -Areas il,bundle   # + the Slow tests of those areas
#   powershell -File tests/gate.ps1 -Level aot      # Native AOT alone: every two weeks, or by hand
#   powershell -File tests/gate.ps1 -Level package  # the NuGet package alone: by hand, before it is published
#
# `aot` is no part of the others, and nothing picks it: the engine does not
# depend on Native AOT, and no other run pays for checking it. Nor is
# `package`: it packs the engine and runs an application on the package.
#
# Without -Level the gate compares the working tree and -Base (default HEAD)
# and picks `engine` when a change touches the engine's core, the interpreter
# or the wasm tier, `step` otherwise. A push or a merge to main runs `full`.
#
# Slow tests (Category=Slow, seconds each) run in `full`, and below it only
# for the areas the change touches: each carries an Area trait, and $areaFiles
# says which files are each area's. A changed test file brings the areas its
# own tests name. -Areas names them by hand. The net48 build runs in `full`,
# for a change to the build files or to code under NETFRAMEWORK, and on a
# branch of the Arity work, which runs on .NET Framework.
param(
    [ValidateSet('', 'step', 'engine', 'full', 'aot', 'package')] [string] $Level = '',
    [string] $Base = 'HEAD',
    # Comma-separated Slow areas to run besides the ones the change touches.
    [string] $Areas = '',
    # aot: the runtime to publish for.
    [string] $Rid = 'win-x64'
)

$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$changed = @(git diff --name-only $Base) + @(git ls-files --others --exclude-standard)
if ($Level -eq '') {
    $engine = $changed | Where-Object {
        $_ -like 'src/Shumway.Core/*' -or $_ -like 'src/Shumway.Interpreter/*' -or
        $_ -like 'src/Shumway.Compiler.Wasm/*' -or $_ -like 'src/Shumway.Web/*' -or
        $_ -like 'src/Shared/*' -or $_ -like '*.props' -or $_ -like '*.csproj'
    }
    $Level = if ($engine) { 'engine' } else { 'step' }
}

# What each area's Slow tests cover. A file in no area runs no Slow test
# below `full`.
$areaFiles = [ordered]@{
    wasm        = 'src/Shumway.Compiler.Wasm/*', 'src/Shumway.Web/*', 'src/Shumway.Embedding/Wasm*'
    il          = 'src/Shumway.Compiler.Il/*', 'src/Shumway.Embedding/IlCompileWorker.cs',
                  'src/Shumway.Embedding/IlPromotionStore*', 'src/Shumway.Embedding/Tier1DispatcherAdapter.cs',
                  'src/Shumway.Embedding/Prelude.cs', 'src/Shumway.Core/Activation.Tier1.cs'
    bundle      = 'src/Shumway.Embedding/Shmo*', 'src/Shumway.Embedding/Bundle*',
                  'src/Shumway.Embedding/ExecutableEmitter*', 'src/Shumway.Embedding/Library*',
                  'src/Shumway.Embedding/Librarian.cs', 'src/Shumway.Embedding/LinkPlan.cs',
                  'src/Shumway.Embedding/LinkTypes.cs', 'src/Shumway.Embedding/PrologEngine.Bundles.cs',
                  'src/Shumway.Link/*', 'src/Shumway.Compile/*', 'src/Shumway.Lib/*'
    dynamic     = 'src/Shumway.Embedding/Dynamic*', 'src/Shumway.Embedding/PrologEngine.Dynamic*',
                  'src/Shumway.Embedding/PrologEngine.Consult.cs', 'src/Shumway.Embedding/PrologEngine.CodeSpace.cs',
                  'src/Shumway.Embedding/PrologEngine.RunningCode.cs', 'src/Shumway.Embedding/PrologEngine.ModuleDynamics.cs',
                  'src/Shumway.Embedding/ConsultPipeline.cs', 'src/Shumway.Embedding/FreeCodeList.cs',
                  'src/Shumway.Embedding/StaticClausesByHead.cs', 'src/Shumway.Embedding/MetaBuiltins.Database.cs'
    terms       = 'src/Shumway.Builtins/TermRender*', 'src/Shumway.Builtins/UnifyBuiltins.cs',
                  'src/Shumway.Core/Activation.Terms.cs', 'src/Shumway.Core/Activation.UnifyOps.cs',
                  'src/Shumway.Core/TermImage*', 'src/Shumway.Core/SpineGuard.cs', 'src/Shumway.Core/RecursionGuard.cs',
                  'src/Shumway.Embedding/Materializer.cs', 'src/Shumway.Embedding/HeapTermCopy.cs',
                  'src/Shumway.Embedding/TermCodec.cs', 'src/Shumway.Embedding/AstTermRenderer.cs',
                  'src/Shumway.Embedding/ClausePortrayer.cs', 'src/Shumway.TopLevel/*'
    memory      = 'src/Shumway.Embedding/HeapBufferPool.cs', 'src/Shumway.Core/Engine.HeapGc.cs',
                  'src/Shumway.Core/HeapGcPolicy.cs'
    attvar      = 'src/Shumway.Libraries/*', 'src/Shumway.Builtins/Clpfd*', 'src/Shumway.Builtins/FdBoundBuiltins.cs',
                  'src/Shumway.Builtins/AttvarBuiltins.cs', 'src/Shumway.Core/Activation.Attr*',
                  'src/Shumway.Core/AttrSnapshot.cs', 'src/Shumway.Core/Activation.Wakeups.cs', 'src/Shumway.Core/WakeQueue.cs'
    quads       = 'src/Shumway.Embedding/CompatLibraries.cs'
    debugger    = 'src/Shumway.Dap/*', 'src/Shumway.Embedding/Debugging/*', 'src/Shumway.Core/Debugging/*'
    compression = 'src/Shumway.Embedding/Compression/*'
}
$touched = [System.Collections.Generic.List[string]]::new()
foreach ($a in ($Areas -split ',')) {
    $a = $a.Trim()
    if ($a -ne '' -and -not $touched.Contains($a)) { $touched.Add($a) }
}
foreach ($area in $areaFiles.Keys) {
    if ($touched.Contains($area)) { continue }
    $hit = $changed | Where-Object { $f = $_; @($areaFiles[$area] | Where-Object { $f -like $_ }).Count -gt 0 }
    if ($hit) { $touched.Add($area) }
}
# A changed test file: the areas of its own Slow tests.
foreach ($f in $changed | Where-Object { $_ -like 'tests/*.cs' -and (Test-Path $_) }) {
    foreach ($m in [regex]::Matches((Get-Content -Raw $f), 'Trait\("Area", "(\w+)"\)')) {
        $a = $m.Groups[1].Value
        if (-not $touched.Contains($a)) { $touched.Add($a) }
    }
}
# The filter that lets the touched areas' Slow tests through, ANDed on.
$slowFilter = '(Category!=Slow)'
foreach ($a in $touched) { $slowFilter += "|(Area=$a)" }
$slowFilter = "($slowFilter)"

$branch = git rev-parse --abbrev-ref HEAD
$netfx = $Level -eq 'full' -or ($branch -match 'arity') -or
    @($changed | Where-Object { $_ -like '*.props' -or $_ -like '*.csproj' -or $_ -match 'arity' }).Count -gt 0 -or
    @(git diff $Base --unified=0 -- '*.cs' | Select-String -Pattern '^[+-].*NETFRAMEWORK').Count -gt 0 -or
    @(git ls-files --others --exclude-standard -- '*.cs' | Where-Object { Select-String -Quiet -Path $_ -Pattern 'NETFRAMEWORK' }).Count -gt 0

$failed = $false
$sw = [System.Diagnostics.Stopwatch]::StartNew()
function Step([string] $name, [scriptblock] $body) {
    $t = [System.Diagnostics.Stopwatch]::StartNew()
    $out = & $body 2>&1
    $lines = $out | Select-String -Pattern 'error|Warning\(s\)|Error\(s\)|Passed!|Failed!|\[parallel\]|\[wasm\]|RESULT' |
        ForEach-Object { $_.Line }
    if ($LASTEXITCODE -ne 0 -or ($lines -match 'Failed!|RESULT: FAILED|[1-9]\d* Error\(s\)')) { $script:failed = $true }
    "=== {0,-22} {1,5:N0} s" -f $name, $t.Elapsed.TotalSeconds
    $lines | ForEach-Object { "    $_" }
}

"gate level: $Level"
if ($Level -eq 'package') {
    Step 'package' { powershell -NoProfile -File tests/test-package.ps1 }
    "gate package in {0:N0} s: {1}" -f $sw.Elapsed.TotalSeconds, $(if ($failed) { 'FAILED' } else { 'PASSED' })
    if ($failed) { exit 1 }
    exit 0
}
if ($Level -eq 'aot') {
    # The native link finds MSVC through vswhere (docs/guide/native-aot.md).
    $env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH"
    $repl = "src/Shumway.Repl/bin/Release/net10.0/$Rid/publish/shumway"
    $smoke = "tests/Shumway.Smoke.Aot/bin/Release/net10.0/$Rid/publish/shumway-smoke-aot"
    Step 'interop by type' {
        dotnet test tests/Shumway.Tests.Embedding/ -c Release --nologo -v q --filter Category=Aot
    }
    Step 'publish repl' {
        dotnet publish src/Shumway.Repl/ -f net10.0 -r $Rid -c Release -p:PublishAot=true --nologo -v q
    }
    Step 'native repl' {
        $answer = 'X #= 1 + 2.' | & $repl --clpfd 2>&1 | Out-String
        if ($answer -match 'X = 3') { 'Passed! the native repl answers with a library loaded' }
        else { $answer; 'RESULT: FAILED' }
    }
    Step 'publish smoke' { dotnet publish tests/Shumway.Smoke.Aot -c Release -r $Rid --nologo -v q }
    Step 'native smoke' {
        & $smoke | Out-Host
        if ($LASTEXITCODE -eq 0) { 'Passed! the native embedding smoke' } else { 'Failed! the native embedding smoke' }
    }
    "gate aot in {0:N0} s: {1}" -f $sw.Elapsed.TotalSeconds, $(if ($failed) { 'FAILED' } else { 'PASSED' })
    if ($failed) { exit 1 }
    exit 0
}
if ($Level -eq 'full') { 'slow areas: all' }
elseif ($touched.Count -gt 0) { "slow areas: $($touched -join ', ')" }
else { 'slow areas: none' }
Step 'build' { dotnet build --nologo -v q }
Step 'core' { dotnet test tests/Shumway.Tests.Core/ --nologo -v q --no-build }
Step 'interpreter' { dotnet test tests/Shumway.Tests.Interpreter/ --nologo -v q --no-build }
Step 'compiler' { dotnet test tests/Shumway.Tests.Compiler/ --nologo -v q --no-build }
Step 'iso' { dotnet test tests/Shumway.Tests.IsoConformance/ --nologo -v q --no-build }
if ($Level -eq 'full') {
    # The same goals as the body of a clause, and that clause compiled.
    foreach ($form in 'clause', 'compiled') {
        $env:SHUMWAY_GOAL_FORM = $form
        Step "iso, $form" { dotnet test tests/Shumway.Tests.IsoConformance/ --nologo -v q --no-build }
        $env:SHUMWAY_GOAL_FORM = $null
    }
}
if ($Level -eq 'full') {
    Step 'embedding (parallel)' { powershell -NoProfile -File tests/test-embedding-parallel.ps1 -Full }
}
elseif ($touched.Count -gt 0) {
    Step 'embedding (parallel)' { powershell -NoProfile -File tests/test-embedding-parallel.ps1 -Areas ($touched -join ',') }
}
else {
    Step 'embedding (parallel)' { powershell -NoProfile -File tests/test-embedding-parallel.ps1 }
}
if ($Level -in 'engine', 'full') {
    # As CI's wasm lane runs them: in Release, with the diagnostic counters,
    # so the [DiagFact] tests run. A Debug run skips them, and the lane ran
    # them again afterwards.
    if ($Level -eq 'full') {
        Step 'wasm (parallel)' { powershell -NoProfile -File tests/test-wasm-parallel.ps1 -Configuration Release -Diag }
    }
    else {
        Step 'wasm (parallel)' { powershell -NoProfile -File tests/test-wasm-parallel.ps1 -Configuration Release -Diag -Filter $slowFilter }
    }
}
if ($netfx) {
    Step 'net48 build' { dotnet build -p:ShumwayNetFx=true --nologo -v q }
    Step 'net48 toolchain' { powershell -NoProfile -File tests/test-net48-toolchain.ps1 }
}
if ($Level -eq 'full') {
    Step 'web build' { dotnet build src/Shumway.Web/ --nologo -v q }
    # The conformance suites written outside the project, when their data is
    # on this machine (tests/conformance.sh). Git's bash: `bash` alone may be
    # another system's.
    Step 'conformance' {
        $bash = Join-Path (Split-Path (Split-Path (Get-Command git).Source)) 'bin\bash.exe'
        if (-not (Test-Path $bash)) { 'RESULT: SKIPPED conformance suites, no bash beside git'; $global:LASTEXITCODE = 0 }
        else {
            dotnet build -c Release --nologo -v q | Out-Null
            & $bash tests/conformance.sh --skip-missing
        }
    }
}
"gate {0} in {1:N0} s: {2}" -f $Level, $sw.Elapsed.TotalSeconds, $(if ($failed) { 'FAILED' } else { 'PASSED' })
if ($failed) { exit 1 }
