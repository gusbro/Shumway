# The test gate, by level.
#
#   powershell -File tests/gate.ps1                 # level from the changed files
#   powershell -File tests/gate.ps1 -Level step     # Core, Interpreter, Compiler, ISO, Embedding
#   powershell -File tests/gate.ps1 -Level engine   # + the wasm tests (Release, diagnostics), the net48 build and its toolchain
#   powershell -File tests/gate.ps1 -Level full     # + the web build: before a push or a merge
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
param(
    [ValidateSet('', 'step', 'engine', 'full', 'aot', 'package')] [string] $Level = '',
    [string] $Base = 'HEAD',
    # aot: the runtime to publish for.
    [string] $Rid = 'win-x64'
)

$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if ($Level -eq '') {
    $changed = @(git diff --name-only $Base) + @(git ls-files --others --exclude-standard)
    $engine = $changed | Where-Object {
        $_ -like 'src/Shumway.Core/*' -or $_ -like 'src/Shumway.Interpreter/*' -or
        $_ -like 'src/Shumway.Compiler.Wasm/*' -or $_ -like 'src/Shumway.Web/*' -or
        $_ -like 'src/Shared/*' -or $_ -like '*.props' -or $_ -like '*.csproj'
    }
    $Level = if ($engine) { 'engine' } else { 'step' }
}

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
Step 'build' { dotnet build --nologo -v q }
Step 'core' { dotnet test tests/Shumway.Tests.Core/ --nologo -v q --no-build }
Step 'interpreter' { dotnet test tests/Shumway.Tests.Interpreter/ --nologo -v q --no-build }
Step 'compiler' { dotnet test tests/Shumway.Tests.Compiler/ --nologo -v q --no-build }
Step 'iso' { dotnet test tests/Shumway.Tests.IsoConformance/ --nologo -v q --no-build }
Step 'embedding (parallel)' { powershell -NoProfile -File tests/test-embedding-parallel.ps1 }
if ($Level -in 'engine', 'full') {
    # As CI's wasm lane runs them: in Release, with the diagnostic counters,
    # so the [DiagFact] tests run. A Debug run skips them, and the lane ran
    # them again afterwards.
    Step 'wasm (parallel)' { powershell -NoProfile -File tests/test-wasm-parallel.ps1 -Configuration Release -Diag }
    Step 'net48 build' { dotnet build -p:ShumwayNetFx=true --nologo -v q }
    Step 'net48 toolchain' { powershell -NoProfile -File tests/test-net48-toolchain.ps1 }
}
if ($Level -eq 'full') {
    Step 'web build' { dotnet build src/Shumway.Web/ --nologo -v q }
}
"gate {0} in {1:N0} s: {2}" -f $Level, $sw.Elapsed.TotalSeconds, $(if ($failed) { 'FAILED' } else { 'PASSED' })
if ($failed) { exit 1 }
