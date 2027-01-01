# Offline regression: verify the real Release ZIP and reject unapproved,
# unsuccessful or superseded candidates without access to Azure.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$revision = git -C $root rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $revision -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Fixture revision unavailable.' }
$other = if ($revision -ceq ('a'*40)) { 'b'*40 } else { 'a'*40 }
$gate = Join-Path $root 'scripts/Test-ServiceHubDeploymentCandidate.ps1'
$valid = @{Repository='xania/ServiceHub';EventName='push';Ref='refs/heads/main';Enabled='true';BuildResult='success';PackageId='123';Revision=$revision;MainRevision=$revision}
if (!(& $gate @valid)) { throw 'The verified current main revision was rejected.' }
foreach ($invalid in @(
    @{Repository='fixture/fork'}, @{EventName='pull_request'}, @{Ref='refs/heads/feature'},
    @{Enabled=''}, @{Enabled='false'}, @{BuildResult='failure'}, @{BuildResult='cancelled'},
    @{PackageId=''}, @{PackageId='invalid'}, @{MainRevision=$other})) {
    $inputData = $valid.Clone()
    foreach ($key in $invalid.Keys) { $inputData[$key] = $invalid[$key] }
    if (& $gate @inputData) { throw "Deployment accepted mismatched $($invalid.Keys -join ',')." }
}
$fixture = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid()))
$package = Join-Path $fixture.FullName 'servicehub.zip'
$wrong = Join-Path $fixture.FullName 'invalid.zip'
try {
    & (Join-Path $root 'scripts/Publish-ServiceHub.ps1') -Revision $revision -PackagePath $package
    if (!(Test-Path -LiteralPath $package)) { throw 'Verified ZIP was not created.' }
    $zip = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        $marker = $zip.GetEntry('deployment-revision.txt')
        if (!$marker -or $marker.Length -ne 40) { throw 'Missing exact revision marker.' }
        $reader = [IO.StreamReader]::new($marker.Open())
        try { if ($reader.ReadToEnd() -cne $revision) { throw 'Revision mismatch.' } } finally { $reader.Dispose() }
        if (!@($zip.Entries | Where-Object FullName -like '*.Web.dll').Count) { throw 'Package has no web application.' }
    } finally { $zip.Dispose() }
    $zip = [IO.Compression.ZipFile]::Open($wrong,[IO.Compression.ZipArchiveMode]::Create)
    try { $null = $zip.CreateEntry('not-the-marker.txt') } finally { $zip.Dispose() }
    & {
        # Test-only mocks: reaching Azure CLI/network is an immediate failure.
        function az { throw 'Invalid deployment reached Azure token acquisition.' }
        function Invoke-WebRequest { throw 'Invalid deployment reached network.' }
        foreach ($case in @(@{Path=$package;Revision=$other;Message='does not match the verified revision'},@{Path=$wrong;Revision=$revision;Message='no valid revision marker'})) {
            $rejected = $false
            try { & (Join-Path $root 'scripts/Deploy-ServiceHub.ps1') -AppHostname 'fixture.azurewebsites.net' -PackagePath $case.Path -Revision $case.Revision }
            catch { if ($_.Exception.Message -notlike "*$($case.Message)*") { throw }; $rejected = $true }
            if (!$rejected) { throw 'Invalid package was accepted.' }
        }
    }
    Write-Host 'PASS: exact release package, revision marker, authorization and superseded revision gates; no Azure access.'
} finally {
    if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package }
    if (Test-Path -LiteralPath $wrong) { Remove-Item -LiteralPath $wrong }
    Remove-Item -LiteralPath $fixture.FullName
}