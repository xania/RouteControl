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

# Exercise the actual smoke block using a controlled fake application, with
# real disposable nested files. No candidate-controlled tree is ever deleted.
$source = [IO.File]::ReadAllText($verifier)
$begin = $source.IndexOf('$listener = [System.Net.Sockets.TcpListener]')
$end = $source.IndexOf('$unique = @(')
if ($begin -lt 0 -or $end -le $begin) { throw 'Missing smoke verification boundary.' }
$smokeSource = $source.Substring($begin, $end - $begin)
if ($smokeSource -match '(?i)\b(?:Remove-Item|Remove-Directory|EnumerateFileSystemInfos|EnumerateFiles|EnumerateDirectories)\b|::Delete\s*\(|\.Delete\s*\(') {
    throw 'Smoke verification must not traverse or delete application artifacts.'
}
$smokeTest = [scriptblock]::Create($smokeSource)
$smokeFixture = @{fail=$false;stopCount=0;roots=[Collections.Generic.List[string]]::new();launch=$null}
function Start-Process {
    param($FilePath,$ArgumentList,[switch]$PassThru,$WorkingDirectory,$RedirectStandardOutput,$RedirectStandardError,$WindowStyle)
    $smokeFixture.roots.Add($WorkingDirectory)
    $smokeFixture.launch = @($ArgumentList)
    $nested = [IO.Directory]::CreateDirectory((Join-Path $WorkingDirectory 'data/forms/nested'))
    [IO.File]::WriteAllText((Join-Path $nested.FullName 'fixture.db'), 'retain')
    $process = [pscustomobject]@{HasExited=$false;Id=12345}
    $process | Add-Member -MemberType ScriptMethod -Name WaitForExit -Value { }
    $process
}
function Stop-Process { param($Id,$ErrorAction); if ($Id -ne 12345) { throw 'Unexpected fixture process.' }; $smokeFixture.stopCount++ }
function Invoke-RestMethod { param($Uri,$TimeoutSec); [pscustomobject]@{status=if ($smokeFixture.fail) {'failed'} else {'ok'}} }
function Invoke-WebRequest { param($Uri,$TimeoutSec,[switch]$UseBasicParsing); [pscustomobject]@{StatusCode=200;Content='ServiceHub'} }
$structured = $true
$web = [pscustomobject]@{DirectoryName=$root;BaseName='ServiceHub.Web'}
$applicationName = 'ServiceHub'
try {
    foreach ($fail in $false,$true) {
        $smokeFixture.fail = $fail
        $caught = $null
        $Head = '0123456789012345678901234567890123456789'
        try { . $smokeTest } catch { $caught = $_ }
        if ($fail -ne [bool]$caught -or ($fail -and $caught.Exception.Message -cne 'Unexpected health response.')) {
            if ($caught -and $caught.Exception.Message -ceq 'Unexpected disposable smoke artifact identity.') {
                throw 'Smoke artifact generated name was rejected.'
            }
            throw 'Real smoke assertion failure must propagate despite artifact retention.'
        }
        $artifact = $smokeFixture.roots[$smokeFixture.roots.Count - 1]
        foreach ($flag in '--Storage:Path=data/smoke.db','--contentRoot') {
            if ($flag -cnotin $smokeFixture.launch) { throw 'Smoke storage must be scoped to the isolated root.' }
        }
        $rootIndex = [array]::IndexOf($smokeFixture.launch, '--contentRoot')
        if ($smokeFixture.launch[$rootIndex + 1] -cne ('"' + $artifact + '"') -or
            [IO.File]::ReadAllText((Join-Path $artifact '.servicehub-smoke-artifact')) -cne ('Retained smoke artifact v1. Not a deletion authorization. Head=' + $Head) -or
            [IO.File]::ReadAllText((Join-Path $artifact 'data/forms/nested/fixture.db')) -cne 'retain') {
            throw 'Smoke artifact retention must be explicit and preserve nested files.'
        }
    }
    $oldOverride = [Environment]::GetEnvironmentVariable('Forms__Directory', 'Process')
    try {
        [Environment]::SetEnvironmentVariable('Forms__Directory', $root, 'Process')
        $caughtOverride = $null
        try { . $smokeTest } catch { $caughtOverride = $_ }
        if (!$caughtOverride -or $caughtOverride.Exception.Message -cne 'Unexpected inherited smoke storage override.' -or $smokeFixture.roots.Count -ne 2) {
            throw 'Inherited storage overrides must fail before launching the smoke process.'
        }
    } finally { [Environment]::SetEnvironmentVariable('Forms__Directory', $oldOverride, 'Process') }
    if ($smokeFixture.stopCount -ne 2 -or $smokeFixture.roots[0] -ceq $smokeFixture.roots[1]) {
        throw 'Smoke process termination or fresh artifact isolation failed.'
    }
} finally {
    # Fixture alone owns these exact known files and empty directories. This
    # does not exercise or authorize cleanup of arbitrary application output.
    foreach ($artifact in $smokeFixture.roots) {
        [IO.File]::Delete((Join-Path $artifact 'data/forms/nested/fixture.db'))
        [IO.File]::Delete((Join-Path $artifact '.servicehub-smoke-artifact'))
        foreach ($relative in 'data/forms/nested','data/forms','data') {
            [IO.Directory]::Delete((Join-Path $artifact $relative), $false)
        }
        [IO.Directory]::Delete($artifact, $false)
    }
}
Write-Host 'Disposable smoke artifact retention regressions passed.'