[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A[a-z0-9][a-z0-9-]{0,62}(?:\.[a-z0-9-]+)?\.azurewebsites\.net\z', Options = 'CultureInvariant')]
    [string]$AppHostname,
    [Parameter(Mandatory)][string]$AppResourceId,
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)]
    [ValidatePattern('\A[0-9a-f]{40}\z', Options = 'CultureInvariant')]
    [string]$Revision
)

$ErrorActionPreference = 'Stop'
# Do not reach Azure if the exact verified package is missing or invalid.
$null = & (Join-Path $PSScriptRoot 'Assert-ServiceHubDeploymentPackage.ps1') -PackagePath $PackagePath -Revision $Revision
if ($AppResourceId -notmatch '\A/subscriptions/(?<subscription>[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/resourceGroups/(?<group>[a-z0-9][a-z0-9._()-]{0,89})/providers/Microsoft\.Web/sites/(?<site>[a-z0-9][a-z0-9-]{0,62})\z') {
    throw 'Expected the existing web app resource ID, not a resource group, slot or subscription.'
}

# This is the approved persistent Windows App Service data layout. The pipeline
# only adds the missing workspace setting; it must never move existing data.
$workspace = 'D:\home\data\ServiceHub\workspaces'
$expected = @{
    'Storage__Path' = 'D:\home\data\ServiceHub\profiles\routecontrol.db'
    'Marketplace__Directory' = 'D:\home\data\ServiceHub\marketplace'
    'WEBSITE_RUN_FROM_PACKAGE' = '1'
    'SCM_DO_BUILD_DURING_DEPLOYMENT' = 'false'
}

function Read-ApplicationSettings {
    # The high-level appsettings list command also reads slotConfigNames.
    # Use the exact app settings list endpoint via Azure CLI instead; the
    # approved role has no general configuration read or slot permissions.
    # Return names to distinguish absence from null and case aliases, but
    # project only the five storage/package values. Never emit this response.
    $query = '{ names: keys(properties), values: properties.{ Storage__Path: Storage__Path, Storage__WorkspaceRoot: Storage__WorkspaceRoot, Marketplace__Directory: Marketplace__Directory, WEBSITE_RUN_FROM_PACKAGE: WEBSITE_RUN_FROM_PACKAGE, SCM_DO_BUILD_DURING_DEPLOYMENT: SCM_DO_BUILD_DURING_DEPLOYMENT } }'
    $endpoint = "https://management.azure.com${AppResourceId}/config/appsettings/list?api-version=2024-11-01"
    $raw = & az rest --method post --url $endpoint --query $query --output json --only-show-errors 2>$null
    if ($LASTEXITCODE -ne 0 -or !$raw) { throw 'Could not read the required app settings.' }
    try { $response = $raw | ConvertFrom-Json -AsHashtable -ErrorAction Stop } catch { throw 'Invalid app settings response.' }
    if ($response -isnot [System.Collections.IDictionary] -or $response.Count -ne 2 -or
        $response.names -isnot [array] -or $response.values -isnot [System.Collections.IDictionary]) {
        throw 'Unexpected app settings response.'
    }
    $allowed = @($expected.Keys) + 'Storage__WorkspaceRoot'
    $values = $response.values
    if ($values.Count -ne $allowed.Count -or @($values.Keys | Where-Object { $_ -cnotin $allowed }).Count) {
        throw 'Unexpected app settings response.'
    }
    $settings = @{}
    foreach ($name in $response.names) {
        if ($name -isnot [string]) { throw 'Unexpected app settings response.' }
        if ($name -notin $allowed) { continue }
        if ($name -cnotin $allowed -or $settings.ContainsKey($name) -or
            !$values.ContainsKey($name) -or $values[$name] -isnot [string]) {
            throw 'Unexpected app settings response.'
        }
        $settings[$name] = $values[$name]
    }
    # The projection returns null for an absent exact key. A non-null value
    # with no matching name would be an ambiguous response, not absence.
    foreach ($name in $allowed) {
        if (!$settings.ContainsKey($name) -and $null -ne $values[$name]) {
            throw 'Unexpected app settings response.'
        }
    }
    return $settings
}
function Confirm-ExistingStorage($settings) {
    foreach ($name in $expected.Keys) {
        if (!$settings.ContainsKey($name) -or $settings[$name] -ine $expected[$name]) {
            throw 'Existing persistent storage or package configuration differs from the approved layout. No settings may be migrated by deployment.'
        }
    }
}

# Confirm the configured resource ID and hostname name the same existing,
# HTTPS-only Windows app before reading or changing its settings.
$raw = & az webapp show --ids $AppResourceId --query '{hostname:defaultHostName,reserved:reserved,httpsOnly:httpsOnly}' --output json --only-show-errors 2>$null
if ($LASTEXITCODE -ne 0 -or !$raw) { throw 'Could not verify the existing Azure web app.' }
try { $app = $raw | ConvertFrom-Json -ErrorAction Stop } catch { throw 'Invalid Azure web app response.' }
if ($app.hostname -cne $AppHostname -or $app.reserved -isnot [bool] -or $app.reserved -or $app.httpsOnly -ne $true) {
    throw 'The configured resource does not match the approved HTTPS Windows app.'
}

$before = Read-ApplicationSettings
Confirm-ExistingStorage $before
if ($before.ContainsKey('Storage__WorkspaceRoot')) {
    if ($before['Storage__WorkspaceRoot'] -ine $workspace) {
        throw 'An existing workspace root differs from the approved path. No settings were changed.'
    }
    Write-Host 'The persistent workspace root is already configured.'
    return
}

# Azure CLI merges the one named app setting with the existing settings. The
# output is suppressed even on success, because Azure can return secret values.
& az webapp config appsettings set --ids $AppResourceId --settings "Storage__WorkspaceRoot=$workspace" --output none --only-show-errors 2>$null | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not configure the persistent workspace root.' }
$after = Read-ApplicationSettings
Confirm-ExistingStorage $after
if ($after['Storage__WorkspaceRoot'] -ine $workspace) { throw 'Persistent workspace root was not confirmed.' }
Write-Host 'The persistent workspace root was configured.'
