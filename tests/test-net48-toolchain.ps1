# The .NET Framework toolchain, run: compile two modules, package them with the
# librarian, list and extract the archive, and link a program against it. The
# tools are the ones `dotnet build -p:ShumwayNetFx=true` collects in
# dist/<Configuration>/net48.
#
#   powershell -File tests/test-net48-toolchain.ps1
#   powershell -File tests/test-net48-toolchain.ps1 -Configuration Release
param([string] $Configuration = 'Debug')

$root = Split-Path -Parent $PSScriptRoot
$tools = Join-Path $root "dist/$Configuration/net48"
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("shumway-net48-tools-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$failures = @()

function Run([string] $tool, [string[]] $toolArgs) {
    $exe = Join-Path $tools "$tool.exe"
    if (-not (Test-Path $exe)) { return [pscustomobject]@{ Code = -1; Out = "$tool.exe is not in $tools" } }
    Push-Location $work
    try { $out = & $exe @toolArgs 2>&1 | Out-String } finally { Pop-Location }
    [pscustomobject]@{ Code = $LASTEXITCODE; Out = $out }
}

function Check([string] $what, [bool] $ok, [string] $detail) {
    if ($ok) { "[net48 tools] ok: $what" }
    else { "[net48 tools] FAILED: $what"; $detail.Trim(); $script:failures += $what }
}

try {
    Set-Content -Path (Join-Path $work 'first.pl') -Value ":- public first/1.`nfirst(1)."
    Set-Content -Path (Join-Path $work 'second.pl') -Value ":- public second/1.`nsecond(X) :- first(X)."
    Set-Content -Path (Join-Path $work 'main.pl') -Value ":- public main/1.`nmain(X) :- second(X)."

    $r = Run 'shumway-compile' @('first.pl', 'second.pl', 'main.pl')
    Check 'shumway-compile makes the objects' ($r.Code -eq 0 -and (Test-Path (Join-Path $work 'main.shmo'))) $r.Out

    $r = Run 'shumway-lib' @('create', 'both.shum', 'first.shmo', 'second.shmo')
    Check 'shumway-lib create makes the archive' ($r.Code -eq 0 -and (Test-Path (Join-Path $work 'both.shum'))) $r.Out

    $r = Run 'shumway-lib' @('list', 'both.shum')
    Check 'shumway-lib list names both modules' ($r.Code -eq 0 -and $r.Out -match 'first' -and $r.Out -match 'second' -and $r.Out -match '2 module') $r.Out

    $r = Run 'shumway-lib' @('extract', 'both.shum', 'second', '-C', 'out')
    $same = (Test-Path (Join-Path $work 'out/second.shmo')) -and
        ([Convert]::ToBase64String([System.IO.File]::ReadAllBytes((Join-Path $work 'out/second.shmo'))) -eq
         [Convert]::ToBase64String([System.IO.File]::ReadAllBytes((Join-Path $work 'second.shmo'))))
    Check 'shumway-lib extract gives the object back as it went in' ($r.Code -eq 0 -and $same) $r.Out

    # The wasm baker is of .NET 10 alone: the option is refused, and said so.
    $r = Run 'shumway-lib' @('create', 'wasm.shum', 'first.shmo', '--wasm')
    Check 'shumway-lib refuses --wasm' ($r.Code -eq 3 -and $r.Out -match 'not available in the \.NET Framework build' -and -not (Test-Path (Join-Path $work 'wasm.shum'))) $r.Out

    $r = Run 'shumway-link' @('main.shmo', 'both.shum', '--entry', 'main/1', '-o', 'app.shum')
    Check 'shumway-link links against the archive' ($r.Code -eq 0 -and (Test-Path (Join-Path $work 'app.shum'))) $r.Out
}
catch {
    # A step that could not even run is a failure, not the end of the checks.
    "[net48 tools] FAILED: $($_.Exception.Message)"
    $failures += 'the script'
}
finally {
    Remove-Item -Recurse -Force -Confirm:$false $work -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) { "[net48 tools] RESULT: FAILED"; exit 1 }
"[net48 tools] RESULT: PASSED"
exit 0
