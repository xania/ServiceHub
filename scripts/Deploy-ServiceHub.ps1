[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A[a-z0-9][a-z0-9-]{0,62}(?:\.[a-z0-9-]+)?\.azurewebsites\.net\z', Options = 'CultureInvariant')]
    [string]$AppHostname,
    [Parameter(Mandatory)]
    [string]$PackagePath,
    [Parameter(Mandatory)]
    [ValidatePattern('\A[0-9a-f]{40}\z', Options = 'CultureInvariant')]
    [string]$Revision
)

$ErrorActionPreference = 'Stop'
$package = & (Join-Path $PSScriptRoot 'Assert-ServiceHubDeploymentPackage.ps1') -PackagePath $PackagePath -Revision $Revision

$token = az account get-access-token --resource https://management.azure.com/ --query accessToken --output tsv --only-show-errors 2>$null
if ($LASTEXITCODE -ne 0 -or !$token) {
    throw 'Could not obtain the Azure deployment access token.'
}
$scmHostname = $AppHostname -replace '^([^.]+)\.', '$1.scm.'
try {
    # Use synchronous ZIP Deploy so the job holds its deployment slot until Kudu finishes.
    $response = Invoke-WebRequest -Uri "https://$scmHostname/api/zipdeploy" -Method Post -InFile $package `
        -Authentication Bearer -Token (ConvertTo-SecureString $token -AsPlainText -Force) `
        -ContentType 'application/zip' -MaximumRedirection 0 -TimeoutSec 600
} catch {
    throw 'Azure ZIP deployment failed or timed out. Inspect the existing app deployment history.'
}
if ($response.StatusCode -ne 200) {
    throw 'Azure ZIP deployment did not confirm synchronous completion.'
}
