$ErrorActionPreference = 'Stop'
$tests = Join-Path $PSScriptRoot 'tests/RouteControl.Tests/RouteControl.Tests.csproj'
dotnet test $tests --configuration Release
if ($LASTEXITCODE -ne 0) { throw "Release build or tests failed: $LASTEXITCODE" }

$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$baseUrl = "http://127.0.0.1:$port"
$dll = Join-Path $PSScriptRoot 'src/RouteControl.Web/bin/Release/net10.0/RouteControl.Web.dll'
$smokeDirectory = [System.IO.Directory]::CreateTempSubdirectory('routecontrol-smoke-')
$launch = @{
    FilePath = (Get-Command dotnet).Source
    ArgumentList = @('"' + $dll + '"', '--urls', $baseUrl,
        '--environment', 'Production', '--Storage:Path=data/routecontrol.db',
        '--Authentication:Google:ClientId=', '--Authentication:Google:ClientSecret=')
    PassThru = $true
    WorkingDirectory = $smokeDirectory.FullName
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
    Write-Host 'Release build, integration tests and HTTP smoke tests passed.'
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
    $smokeDirectory.Delete()
}
