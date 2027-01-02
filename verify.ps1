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

function Get-VerificationWarnings([object[]]$Output, [string]$Root) {
    foreach ($entry in $Output) {
        $line = [string]$entry
        if ($line -notmatch '^(?<location>.+?)\s*:\s*warning\s+(?<code>[A-Z][A-Z0-9]{1,7}[0-9]{3,6})\s*:') { continue }
        $code = $Matches.code
        $path = $Matches.location -replace '\(\d+(?:,\d+){0,3}\)$',''
        $location = 'verification'
        try {
            $absolute = if ([IO.Path]::IsPathRooted($path)) { [IO.Path]::GetFullPath($path) }
                else { [IO.Path]::GetFullPath((Join-Path $Root $path)) }
            $prefix = [IO.Path]::GetFullPath($Root).TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
            $comparison = if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
            $relative = if ($absolute.StartsWith($prefix, $comparison)) { $absolute.Substring($prefix.Length).Replace('\','/') } else { '../outside' }
            if ($relative -match '^[A-Za-z0-9_. /-]{1,160}$' -and
                $relative -ne '.' -and $relative -notmatch '(^|/)\.\.(/|$)') {
                $location = $relative
            }
        } catch { }
        # The raw compiler message may contain source literals or secrets.
        # Emit a bounded, safe description rather than publishing raw logs.
        $message = switch ($code) {
            'NU1900' { 'Package vulnerability information could not be retrieved.' }
            'NU1901' { 'NuGet reported a low severity package vulnerability.' }
            'NU1902' { 'NuGet reported a moderate severity package vulnerability.' }
            'NU1903' { 'NuGet reported a high severity package vulnerability.' }
            'NU1904' { 'NuGet reported a critical severity package vulnerability.' }
            'CS1030' { 'An explicit compiler warning directive was reported.' }
            'CS0618' { 'An obsolete API was used.' }
            'CS8602' { 'A possibly null reference was dereferenced.' }
            default { 'Verification reported a warning at this location. Inspect the diagnostic code.' }
        }
        [pscustomobject]@{code=$code; message=$message; location=$location}
    }
}

function Invoke-VerificationDotNet([string[]]$Arguments, [bool]$ShowOutput, [string]$Root) {
    # Windows PowerShell turns redirected native stderr into ErrorRecords.
    # Collect it without terminating early, then use the real process exit code.
    $previousPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $output = & dotnet @Arguments 2>&1
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previousPreference
    }
    if ($ShowOutput) { $output | ForEach-Object { Write-Host $_ } }
    if ($exitCode -ne 0) {
        $tail = ($output | Select-Object -Last 15) -join [Environment]::NewLine
        throw "Verification failed ($exitCode): $tail"
    }
    Get-VerificationWarnings $output $Root
}

# NU1900-NU1904 are ordinary, nonblocking audit warnings in every mode.
# NU1905 (invalid audit source) and actual restore/build/test errors remain blocking.
# The audit stays enabled; structured verification requires full exact-commit CI before merge.
# Resolve the existing single test and web project by their layout, not their
# product name. A repository rename must not invalidate the pinned verifier.
$testProjects = @(Get-ChildItem -Path (Join-Path $CandidateRoot 'tests/*/*.csproj') -File)
$webProjects = @(Get-ChildItem -Path (Join-Path $CandidateRoot 'src/*/*.Web.csproj') -File)
if ($testProjects.Count -ne 1 -or $webProjects.Count -ne 1) {
    throw 'Expected exactly one test project and one web project in the verification layout.'
}
$tests = $testProjects[0].FullName
$web = $webProjects[0]
$applicationName = $web.BaseName -replace '\.Web$',''
$testLocation = $testProjects[0].FullName.Substring([IO.Path]::GetFullPath($CandidateRoot).TrimEnd('\','/').Length + 1).Replace('\','/')
$auditErrors = 'NU1905'
$restoreArguments = @(
    'restore', $tests, '--force-evaluate', '-m:1', '-nodeReuse:false',
    '-p:NuGetAudit=true', '-p:NuGetAuditMode=all', '-p:NuGetAuditLevel=low',
    '-p:TreatWarningsAsErrors=false', '-p:NoWarn=',
    "-p:WarningsAsErrors=$auditErrors"
)
$restoreWarnings = @(Invoke-VerificationDotNet $restoreArguments (!$structured) $CandidateRoot)
$testArguments = @('test', $tests, '--configuration', 'Release', '--no-restore', '-m:1', '-nodeReuse:false', '-p:TreatWarningsAsErrors=false')
$capabilityWarnings = @()
# MXC can forbid creating hard links even between ordinary disposable temp files.
# Probe the capability independently of production code and test results. Never
# suppress a failing assertion. Only the exact Windows access-denied error allows
# deferring the five tagged fixture cases to mandatory full CI. Strict verification
# (including CI) runs every case and never takes this path.
if ($structured -and [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
    $probe = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('servicehub-hardlink-' + [guid]::NewGuid().ToString('N'))))
    $source = Join-Path $probe.FullName 'source'
    $link = Join-Path $probe.FullName 'link'
    try {
        [IO.File]::WriteAllText($source, 'capability probe')
        try {
            New-Item -ItemType HardLink -Path $link -Target $source -ErrorAction Stop | Out-Null
        } catch {
            if ($_.Exception -isnot [ComponentModel.Win32Exception] -or $_.Exception.NativeErrorCode -ne 5) { throw }
            $testArguments += @('--filter', 'FilesystemCapability!=HardLink')
            $capabilityWarnings += [pscustomobject]@{
                code='SH1001'
                message='Local hard-link fixture creation was denied. Mandatory full CI must run the tagged tests.'
                location=$testLocation
            }
        }
    } finally {
        [IO.File]::Delete($link)
        [IO.File]::Delete($source)
        $probe.Delete()
    }
}
$testWarnings = @(Invoke-VerificationDotNet $testArguments (!$structured) $CandidateRoot) + $capabilityWarnings

$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$baseUrl = "http://127.0.0.1:$port"
$dll = Join-Path $web.DirectoryName ("bin/Release/net10.0/" + $web.BaseName + ".dll")
# Keep the normal defaults for other storage modules. Reject inherited path
# overrides that could direct this smoke outside its isolated content root.
foreach ($key in [Environment]::GetEnvironmentVariables().Keys) {
    $normalized = ([string]$key).Replace('__', ':')
    if ($normalized -imatch '(?:^|_)(Storage:WorkspaceRoot|Marketplace:Directory|Forms:Directory|Assignments:Directory)$') {
        throw 'Unexpected inherited smoke storage override.'
    }
}
$smokeDirectory = [IO.Directory]::CreateTempSubdirectory('servicehub-smoke-')
# This root is an isolated artifact, not a cleanup authorization. It contains
# only disposable smoke state. A trusted lifecycle owner may later reclaim it.
$smokeArtifactId = $smokeDirectory.Name
if ($smokeArtifactId -cnotmatch '\Aservicehub-smoke-[A-Za-z0-9]+(?:\.[A-Za-z0-9]+)?\z') {
    throw 'Unexpected disposable smoke artifact identity.'
}
$smokeMarker = Join-Path $smokeDirectory.FullName '.servicehub-smoke-artifact'
[IO.File]::WriteAllText($smokeMarker, ('Retained smoke artifact v1. Not a deletion authorization. Head=' + $Head))
$launch = @{
    FilePath = (Get-Command dotnet).Source
    ArgumentList = @(('"' + $dll + '"'), '--urls', $baseUrl,
        '--environment', 'Production', '--contentRoot', ('"' + $smokeDirectory.FullName + '"'),
        '--Storage:Path=data/smoke.db',
        '--Authentication:Google:ClientId=', '--Authentication:Google:ClientSecret=')
    PassThru = $true
    WorkingDirectory = $smokeDirectory.FullName
    RedirectStandardOutput = (Join-Path $smokeDirectory.FullName 'smoke.stdout')
    RedirectStandardError = (Join-Path $smokeDirectory.FullName 'smoke.stderr')
}
if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) { $launch.WindowStyle = 'Hidden' }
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
    $page = Invoke-WebRequest "$baseUrl/" -TimeoutSec 5 -UseBasicParsing
    if ($page.StatusCode -ne 200 -or $page.Content -notmatch [regex]::Escape($applicationName)) {
        throw 'Unexpected home page response.'
    }
    if (!$structured) { Write-Host 'Release build, integration tests and HTTP smoke tests passed.' }
} finally {
    if ($null -ne $process -and !$process.HasExited) {
        Stop-Process -Id $process.Id -ErrorAction Stop
        $process.WaitForExit()
    }
    # The application may create arbitrary descendants. Never enumerate,
    # follow, or delete its artifact tree here, even on a failed smoke test.
    # Process, application assertions and cancellation remain independent.
    if (!$structured) { Write-Host ("Disposable smoke artifacts retained. Lifecycle artifact id: " + $smokeArtifactId) }
}

$unique = @($restoreWarnings + $testWarnings | Sort-Object -Property code,location,message -Unique)
if ($env:GITHUB_ACTIONS -eq 'true') {
    foreach ($warning in @($unique | Select-Object -First 20)) {
        Write-Host "::warning file=$($warning.location),title=IssuePilot verification warning $($warning.code)::$($warning.message)"
    }
}
if ($structured) {
    @{version=2; head=$Head; status='audit-pending'; warnings=@($unique | Select-Object -First 20); warningsDropped=[Math]::Max(0, $unique.Count - 20)} | ConvertTo-Json -Depth 4 -Compress
} elseif ($local) {
    Write-Host 'Local verification complete; full CI verification is still required.'
}
