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
