param(
    [string]$CandidateRoot = $PSScriptRoot,
    [string]$Head = '',
    [switch]$AllowLocalNuGetAuditUnavailable
)

$ErrorActionPreference = 'Stop'
$structured = ![string]::IsNullOrWhiteSpace($Head)
if ($structured -and $Head -cnotmatch '^[0-9a-f]{40}\z') { throw 'Invalid candidate head.' }
$local = $AllowLocalNuGetAuditUnavailable -or $structured
if ($local -and ($env:CI -eq 'true' -or $env:GITHUB_ACTIONS -eq 'true')) {
    throw 'The local audit availability exception is not allowed in CI.'
}
if ($structured) {
    $actualHead = & git -C $CandidateRoot rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $actualHead -cne $Head) { throw 'Verification head changed.' }
}

function Invoke-VerificationDotNet([string[]]$Arguments, [bool]$ShowOutput) {
    $output = & dotnet @Arguments 2>&1
    $exitCode = $LASTEXITCODE
    if ($ShowOutput) { $output | ForEach-Object { Write-Host $_ } }
    if ($exitCode -ne 0) {
        $tail = ($output | Select-Object -Last 15) -join [Environment]::NewLine
        throw "Verification failed ($exitCode): $tail"
    }
}

# Only NU1900 is nonfatal in explicit local mode. All actual advisory
# severities and every other warning/error remain errors. Even a healthy
# local run is recorded as audit-pending: only strict CI clears that gate.
$tests = Join-Path $CandidateRoot 'tests/RouteControl.Tests/RouteControl.Tests.csproj'
$warningException = if ($local) { 'NU1900' } else { '' }
$restoreArguments = @(
    'restore', $tests, '--force-evaluate',
    '-p:NuGetAudit=true', '-p:NuGetAuditMode=all', '-p:NuGetAuditLevel=low',
    '-p:TreatWarningsAsErrors=true', '-p:NoWarn=',
    "-p:WarningsNotAsErrors=$warningException"
)
Invoke-VerificationDotNet $restoreArguments (!$structured)
Invoke-VerificationDotNet @('test', $tests, '--configuration', 'Release', '--no-restore') (!$structured)

$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$baseUrl = "http://127.0.0.1:$port"
$dll = Join-Path $CandidateRoot 'src/RouteControl.Web/bin/Release/net10.0/RouteControl.Web.dll'
$smokeDirectory = [System.IO.Directory]::CreateTempSubdirectory('routecontrol-smoke-')
$launch = @{
    FilePath = (Get-Command dotnet).Source
    ArgumentList = @('"' + $dll + '"', '--urls', $baseUrl,
        '--environment', 'Production', '--Storage:Path=data/routecontrol.db',
        '--Authentication:Google:ClientId=', '--Authentication:Google:ClientSecret=')
    PassThru = $true
    WorkingDirectory = $smokeDirectory.FullName
    RedirectStandardOutput = (Join-Path $smokeDirectory.FullName 'smoke.stdout')
    RedirectStandardError = (Join-Path $smokeDirectory.FullName 'smoke.stderr')
}
if ($IsWindows) { $launch.WindowStyle = 'Hidden' }
$process = $null
try {
    $process = Start-Process @launch
    $ok = $false
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        if ($process.HasExited) { throw 'Application exited before health check.' }
        try {
            $health = Invoke-RestMethod "$baseUrl/health" -TimeoutSec 2
        } catch {
            Start-Sleep -Milliseconds 250
            continue
        }
        if ($health.status -ne 'ok') { throw 'Unexpected health response.' }
        $ok = $true
        break
    }
    if (!$ok) { throw 'Application did not become ready.' }
    $page = Invoke-WebRequest "$baseUrl/" -TimeoutSec 5
    if ($page.StatusCode -ne 200 -or $page.Content -notmatch 'RouteControl') {
        throw 'Unexpected home page response.'
    }
    if (!$structured) { Write-Host 'Release build, integration tests and HTTP smoke tests passed.' }
} finally {
    if ($null -ne $process -and !$process.HasExited) {
        Stop-Process -Id $process.Id -ErrorAction Stop
        $process.WaitForExit()
    }
    $dataDirectory = Join-Path $smokeDirectory.FullName 'data'
    if ([System.IO.Directory]::Exists($dataDirectory)) {
        foreach ($file in [System.IO.Directory]::EnumerateFiles($dataDirectory)) {
            [System.IO.File]::Delete($file)
        }
        [System.IO.Directory]::Delete($dataDirectory)
    }
    [IO.File]::Delete((Join-Path $smokeDirectory.FullName 'smoke.stdout'))
    [IO.File]::Delete((Join-Path $smokeDirectory.FullName 'smoke.stderr'))
    $smokeDirectory.Delete()
}

if ($structured) {
    @{version=1; head=$Head; status='audit-pending'} | ConvertTo-Json -Compress
} elseif ($local) {
    Write-Host 'Local audit availability exception enabled; strict CI audit still required.'
}
