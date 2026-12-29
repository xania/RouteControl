$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src/RouteControl.Web/RouteControl.Web.csproj'
dotnet build $project --configuration Release
if ($LASTEXITCODE -ne 0) { throw "Release build failed: $LASTEXITCODE" }

$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$baseUrl = "http://127.0.0.1:$port"
$dll = Join-Path $PSScriptRoot 'src/RouteControl.Web/bin/Release/net10.0/RouteControl.Web.dll'
$launch = @{
    FilePath = (Get-Command dotnet).Source
    ArgumentList = @('"' + $dll + '"', '--urls', $baseUrl)
    PassThru = $true
}
if ($IsWindows) { $launch.WindowStyle = 'Hidden' }
$process = Start-Process @launch
try {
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
        throw 'Unexpected bootstrap response.'
    }
    Write-Host 'Release build and HTTP smoke tests passed.'
} finally {
    if (!$process.HasExited) { Stop-Process -Id $process.Id -ErrorAction Stop }
}
