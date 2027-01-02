$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$verifier = Join-Path $root 'verify.ps1'
$previousCI = $env:CI
$previousActions = $env:GITHUB_ACTIONS
$previousExitCode = $global:LASTEXITCODE
$fixture = @{restoreCode=0; calls=[Collections.Generic.List[object]]::new()}

# Deliberately fail the second native command so no actual build or smoke
# server is launched by this policy-only test. Real verification runs separately.
function dotnet {
    $fixture.calls.Add(@($args))
    if ($args[0] -ceq 'restore') {
        $global:LASTEXITCODE = $fixture.restoreCode
        if ($fixture.restoreCode -eq 0) {
            foreach ($code in 'NU1900','NU1901','NU1902','NU1903','NU1904') {
                "tests/test.csproj : warning $($code): synthetic diagnostic"
            }
        }
        else { 'tests/test.csproj : error NU1905: synthetic invalid audit source' }
    }
    else { $global:LASTEXITCODE = 42; 'synthetic test failure' }
}
try {
    foreach ($ci in $false,$true) {
        $env:CI = if ($ci) {'true'} else {$null}
        $env:GITHUB_ACTIONS = $env:CI
        foreach ($restoreExit in 0,17) {
            $fixture.restoreCode = $restoreExit
            $fixture.calls.Clear()
            $caught = $null
            try { & $verifier } catch { $caught = $_ }
            $expected = if ($restoreExit -eq 0) {42} else {17}
            if (!$caught -or $caught.Exception.Message -notlike "Verification failed ($expected)*") {
                throw "Expected real nonzero process exit $expected in CI=$ci. Actual: $caught"
            }
            $restore = $fixture.calls[0]
            if ('-p:NuGetAudit=true' -notin $restore -or '-p:NuGetAuditMode=all' -notin $restore -or
                '-p:NuGetAuditLevel=low' -notin $restore -or '-p:TreatWarningsAsErrors=false' -notin $restore -or
                '-p:WarningsAsErrors=NU1905' -notin $restore -or '-p:NoWarn=' -notin $restore) {
                throw 'Audit must run, all vulnerability severities must warn, and invalid audit sources must fail.'
            }
            $expectedCalls = if ($restoreExit -eq 0) {2} else {1}
            if ($fixture.calls.Count -ne $expectedCalls) {throw 'Unexpected continuation after restore.'}
            foreach ($invocation in $fixture.calls) {
                if ('-m:1' -notin $invocation -or '-nodeReuse:false' -notin $invocation) {
                    throw 'Verification must use one MSBuild node without node reuse.'
                }
            }
        }
    }
} finally {
    $env:CI = $previousCI
    $env:GITHUB_ACTIONS = $previousActions
    $global:LASTEXITCODE = $previousExitCode
}
Write-Host 'Verification warning policy regressions passed (local and CI).'

# Exercise the exact cleanup block with disposable nested data and an alias.
$source = [IO.File]::ReadAllText($verifier)
$begin = $source.IndexOf('# BEGIN disposable smoke cleanup')
$end = $source.IndexOf('# END disposable smoke cleanup')
if ($begin -lt 0 -or $end -le $begin) { throw 'Missing smoke cleanup regression boundary.' }
$cleanup = [scriptblock]::Create($source.Substring($begin, $end - $begin))
$smokeDirectory = [IO.Directory]::CreateTempSubdirectory('servicehub-smoke-policy-')
$smokeRoot = $smokeDirectory.FullName
$smokeRootCreated = $smokeDirectory.CreationTimeUtc
$outside = [IO.Directory]::CreateTempSubdirectory('servicehub-smoke-policy-outside-')
try {
    $sample = [IO.Directory]::CreateDirectory((Join-Path $smokeRoot 'data/forms/nested'))
    [IO.File]::WriteAllText((Join-Path $sample.FullName 'forms.db'), 'fixture')
    [IO.File]::WriteAllText((Join-Path $smokeRoot 'smoke.stdout'), 'fixture')
    & $cleanup
    if ([IO.Directory]::Exists($smokeRoot)) { throw 'Nested disposable smoke data was not removed.' }
    $smokeDirectory = [IO.Directory]::CreateTempSubdirectory('servicehub-smoke-policy-')
    $smokeRoot = $smokeDirectory.FullName
    $smokeRootCreated = $smokeDirectory.CreationTimeUtc
    $sentinel = Join-Path $outside.FullName 'sentinel'
    [IO.File]::WriteAllText($sentinel, 'preserve')
    $inside = Join-Path $smokeRoot 'ordinary-file'
    [IO.File]::WriteAllText($inside, 'preserve until validation')
    $link = Join-Path $smokeRoot 'alias'
    try {
        if ($IsWindows) { New-Item -ItemType Junction -Path $link -Target $outside.FullName -ErrorAction Stop | Out-Null }
        else { New-Item -ItemType SymbolicLink -Path $link -Target $outside.FullName -ErrorAction Stop | Out-Null }
        $caught = $null
        try { & $cleanup } catch { $caught = $_ }
        if (!$caught -or $caught.Exception.Message -cne 'Unsafe entry in disposable smoke directory.' -or
            ![IO.File]::Exists($inside) -or [IO.File]::ReadAllText($sentinel) -cne 'preserve') {
            throw 'Smoke cleanup must reject aliases before deleting any entries.'
        }
    } finally {
        # Remove the known fixture link itself, never follow it.
        if (Test-Path -LiteralPath $link) { [IO.Directory]::Delete($link, $false) }
    }
    & $cleanup
    if ([IO.Directory]::Exists($smokeRoot) -or [IO.File]::ReadAllText($sentinel) -cne 'preserve') {
        throw 'Smoke cleanup changed external data.'
    }
} finally {
    # Only known fixture paths; do not recursively delete failed fixtures.
    if ([IO.File]::Exists((Join-Path $outside.FullName 'sentinel'))) {
        [IO.File]::Delete((Join-Path $outside.FullName 'sentinel'))
    }
    $outside.Delete()
}
Write-Host 'Disposable smoke cleanup regressions passed.'