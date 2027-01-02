[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A[0-9a-f]{40}\z', Options = 'CultureInvariant')]
    [string]$Revision,
    [Parameter(Mandatory)]
    [string]$PackagePath
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$head = git -C $root rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -cne $Revision) {
    throw 'The checkout does not match the requested package revision.'
}

$projects = @(Get-ChildItem -Path (Join-Path $root 'src/*/*.Web.csproj') -File)
if ($projects.Count -ne 1) {
    throw 'Expected exactly one web project in the verification layout.'
}

$package = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PackagePath)
$staging = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid()))
try {
    dotnet publish $projects[0].FullName --configuration Release --no-build --no-restore --output $staging.FullName -p:UseAppHost=false
    if ($LASTEXITCODE -ne 0) {
        throw 'Packaging the verified Release build failed.'
    }

    [IO.File]::WriteAllText((Join-Path $staging.FullName 'deployment-revision.txt'), $Revision)
    [IO.Compression.ZipFile]::CreateFromDirectory($staging.FullName, $package)
} finally {
    $staging.Delete($true)
}
