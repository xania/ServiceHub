[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)]
    [ValidatePattern('\A[0-9a-f]{40}\z', Options = 'CultureInvariant')]
    [string]$Revision
)
$ErrorActionPreference = 'Stop'
$package = (Get-Item -LiteralPath $PackagePath).FullName
$zip = [IO.Compression.ZipFile]::OpenRead($package)
try {
    $entry = $zip.GetEntry('deployment-revision.txt')
    if ($null -eq $entry -or $entry.Length -ne 40) {
        throw 'Deployment package has no valid revision marker.'
    }
    $reader = [IO.StreamReader]::new($entry.Open())
    try {
        if ($reader.ReadToEnd() -cne $Revision) {
            throw 'Deployment package does not match the verified revision.'
        }
    } finally {
        $reader.Dispose()
    }
} finally {
    $zip.Dispose()
}

$package
