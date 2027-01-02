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
    & {
        # Mock Azure CLI at the command boundary: no network, credentials, or
        # production settings. Expected arguments allow only the two approved missing keys.
        $settings = @{
            Storage__Path = 'D:\home\data\ServiceHub\profiles\routecontrol.db'
            Marketplace__Directory = 'D:\home\data\ServiceHub\marketplace'
            WEBSITE_RUN_FROM_PACKAGE = '1'
            SCM_DO_BUILD_DURING_DEPLOYMENT = 'false'
        }
        $state = @{
            settings = $settings.Clone(); writes = 0; calls = 0; failSet = $false; leakResponse = $false
            hostname = 'fixture.azurewebsites.net'; reserved = $false; httpsOnly = $true; dropAfterSet = ''; duplicateSite = $false; duplicateSettings = $false
        }
        $resourceId = '/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/fixture/providers/Microsoft.Web/sites/fixture'
        $workspace = 'D:\home\data\ServiceHub\workspaces'
        $forms = 'D:\home\data\ServiceHub\forms'
        $approved = [ordered]@{Storage__WorkspaceRoot=$workspace;Forms__Directory=$forms}
        function Invoke-FixtureNativeExit([ValidateSet(0,17)][int]$ExitCode) {
            # Use the platform's harmless real native exit, not a global
            # mutable mock status. Only the two fixture constants are accepted.
            $PSNativeCommandUseErrorActionPreference = $false
            if ($IsWindows) {
                $nativeExit = Join-Path ([Environment]::GetFolderPath('System')) 'cmd.exe'
                & $nativeExit /d /c exit $ExitCode
            } else {
                & /bin/sh -c "exit $ExitCode"
            }
        }
        function az {
            $state.calls++
            # Exercise the shell's actual native exit semantics rather than
            # assigning a global mutable mock exit variable.
            $PSNativeCommandUseErrorActionPreference = $false
            Invoke-FixtureNativeExit 0
            $command = ($args[0..([Math]::Min(3,$args.Count-1))] -join ' ')
            if ($args[0] -ceq 'rest' -and $args[1] -ceq '--method' -and $args[2] -ceq 'get') {
                $endpoint = "https://management.azure.com${resourceId}?api-version=2024-11-01"
                $query = '{hostname:properties.defaultHostName,reserved:properties.reserved,httpsOnly:properties.httpsOnly}'
                if (($args -join ' ') -cne "rest --method get --url $endpoint --query $query --output json --only-show-errors") { throw 'Site lookup exceeded exact scoped read.' }
                $siteResponse = @{hostname=$state.hostname;reserved=$state.reserved;httpsOnly=$state.httpsOnly} | ConvertTo-Json -Compress
                if ($state.duplicateSite) { $siteResponse = $siteResponse.Insert(1,'"hostname":"fixture.azurewebsites.net",') }
                $siteResponse
            } elseif ($args[0] -ceq 'rest') {
                $query = $args[([array]::IndexOf($args,'--query'))+1]
                $endpoint = "https://management.azure.com${resourceId}/config/appsettings/list?api-version=2024-11-01"
                if (($args -join ' ') -cne "rest --method post --url $endpoint --query $query --output json --only-show-errors") {
                    throw 'Settings read must use only the exact approved appsettings endpoint, never a slot or arbitrary URI.'
                }
                $expectedQuery = '{ names: keys(properties), values: properties.{ Storage__Path: Storage__Path, Storage__WorkspaceRoot: Storage__WorkspaceRoot, Marketplace__Directory: Marketplace__Directory, Forms__Directory: Forms__Directory, WEBSITE_RUN_FROM_PACKAGE: WEBSITE_RUN_FROM_PACKAGE, SCM_DO_BUILD_DURING_DEPLOYMENT: SCM_DO_BUILD_DURING_DEPLOYMENT } }'
                if ($query -cne $expectedQuery) { throw 'Read exceeded the approved settings value projection.' }
                $names = @($state.settings.Keys) + 'Authentication__Google__ClientId' + 'Authentication__Google__ClientSecret'
                $values = @{}
                foreach ($settingName in @($settings.Keys) + @($approved.Keys)) {
                    $values[$settingName] = if (@($state.settings.Keys) -ccontains $settingName) { $state.settings[$settingName] } else { $null }
                }
                if ($state.leakResponse) { $values['Authentication__Google__ClientSecret'] = 'fixture-secret-never-log' }
                $settingsResponse = @{names=$names;values=$values} | ConvertTo-Json -Compress -Depth 4
                if ($state.duplicateSettings) { $settingsResponse = $settingsResponse.Replace('"values":{','"values":{"Forms__Directory":null,') }
                $settingsResponse
            } elseif ($command -ceq 'webapp config appsettings set') {
                $state.writes++
                $expectedMissing = @(foreach ($name in $approved.Keys) { if (!$state.settings.ContainsKey($name)) { "$name=$($approved[$name])" } })
                if (!$expectedMissing.Count -or ($args -join ' ') -cne "webapp config appsettings set --ids $resourceId --settings $($expectedMissing -join ' ') --output none --only-show-errors") {
                    throw 'Azure write exceeded the approved missing settings or target.'
                }
                if ($state.failSet) { Invoke-FixtureNativeExit 17; return }
                foreach ($name in $approved.Keys) { if (!$state.settings.ContainsKey($name)) { $state.settings[$name] = $approved[$name] } }
                if ($state.dropAfterSet) { $state.settings.Remove($state.dropAfterSet) }
            } else { throw 'Unexpected Azure operation.' }
        }
        $configure = Join-Path $root 'scripts/Set-ServiceHubPersistentWorkspace.ps1'
        $inputData = @{AppHostname='fixture.azurewebsites.net';AppResourceId=$resourceId;PackagePath=$package;Revision=$revision}
        & $configure @inputData
        if ($state.writes -ne 1 -or $state.settings['Storage__WorkspaceRoot'] -cne $workspace -or $state.settings['Forms__Directory'] -cne $forms) { throw 'Missing approved workspace or Forms setting.' }
        & $configure @inputData
        if ($state.writes -ne 1) { throw 'Idempotent deployment changed configuration again.' }
        foreach ($name in $settings.Keys) {
            if ($state.settings[$name] -cne $settings[$name]) { throw 'An existing setting changed.' }
        }
        foreach ($case in @(
            @{Key='Storage__WorkspaceRoot';Value='D:\home\different';Message='workspace or Forms root differs'},
            @{Key='Forms__Directory';Value='D:\home\site\wwwroot\data\forms';Message='workspace or Forms root differs'},
            @{Key='Forms__Directory';Value='D:\home\different';Message='workspace or Forms root differs'},
            @{Key='Storage__Path';Value='D:\home\site\wwwroot\bad.db';Message='differs from the approved layout'},
            @{Key='Marketplace__Directory';Value='D:\home\different';Message='differs from the approved layout'},
            @{Key='WEBSITE_RUN_FROM_PACKAGE';Value='0';Message='differs from the approved layout'}
        )) {
            $state.settings = $settings.Clone()
            $state.settings[$case.Key] = $case.Value
            $rejected = $false
            try { & $configure @inputData } catch { if ($_.Exception.Message -notlike "*$($case.Message)*") { throw }; $rejected = $true }
            if (!$rejected -or $state.writes -ne 1) { throw 'Unexpected configuration was changed.' }
        }
        $state.settings = $settings.Clone()
        $state.hostname = 'other.azurewebsites.net'
        $rejected = $false
        try { & $configure @inputData } catch { if ($_.Exception.Message -notlike '*does not match*') { throw }; $rejected = $true }
        if (!$rejected -or $state.writes -ne 1) { throw 'Wrong host was configured.' }
        $state.hostname = @($inputData.AppHostname)
        $rejected = $false
        try { & $configure @inputData } catch { if ($_.Exception.Message -notlike '*does not match*') { throw }; $rejected = $true }
        if (!$rejected -or $state.writes -ne 1) { throw 'Ambiguous site identity was accepted.' }
        $state.hostname = $inputData.AppHostname
        $state.httpsOnly = 'true'
        $rejected = $false
        try { & $configure @inputData } catch { if ($_.Exception.Message -notlike '*does not match*') { throw }; $rejected = $true }
        if (!$rejected -or $state.writes -ne 1) { throw 'Nonboolean HTTPS identity was accepted.' }
        $state.httpsOnly = $true
        foreach ($duplicate in 'duplicateSite','duplicateSettings') {
            $state[$duplicate] = $true
            $rejected = $false
            try { & $configure @inputData } catch { if ($_.Exception.Message -notlike 'Invalid * response.') { throw }; $rejected = $true }
            if (!$rejected -or $state.writes -ne 1) { throw 'Duplicate REST response key was accepted.' }
            $state[$duplicate] = $false
        }
        foreach ($case in @(
            @{Revision=$other;Message='does not match the verified revision'},
            @{PackagePath=$wrong;Message='no valid revision marker'},
            @{AppResourceId='/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/fixture';Message='Expected the existing web app resource ID'}
        )) {
            $invalid = $inputData.Clone()
            foreach ($name in $case.Keys | Where-Object { $_ -ne 'Message' }) { $invalid[$name] = $case[$name] }
            $calls = $state.calls; $rejected = $false
            try { & $configure @invalid } catch { if ($_.Exception.Message -notlike "*$($case.Message)*") { throw }; $rejected = $true }
            if (!$rejected -or $state.calls -ne $calls) { throw 'Invalid candidate or target reached Azure.' }
        }
        # A case alias or a present null is not an absent workspace setting.
        foreach ($invalidName in 'storage__workspaceroot','Storage__WorkspaceRoot','forms__directory','Forms__Directory') {
            $state.settings = $settings.Clone()
            $state.settings[$invalidName] = $null
            $rejected = $false
            try { & $configure @inputData } catch { if ($_.Exception.Message -notlike '*Unexpected app settings response*') { throw }; $rejected = $true }
            if (!$rejected -or $state.writes -ne 1) { throw 'Ambiguous existing workspace setting was overwritten.' }
        }
        $state.settings = $settings.Clone()
        $state.leakResponse = $true
        $rejected = $false
        $captured = @()
        try { $captured = @(& $configure @inputData *>&1) }
        catch {
            if ($_.Exception.Message -notlike '*Unexpected app settings response*' -or $_.Exception.Message -match 'fixture-secret-never-log') { throw }
            $rejected = $true
        }
        if (!$rejected -or $state.writes -ne 1 -or ($captured -join '') -match 'fixture-secret-never-log') {
            throw 'Unexpected secret-bearing response was emitted or accepted.'
        }
        $state.leakResponse = $false
        foreach ($flag in 'reserved','httpsOnly') {
            $state[$flag] = !$state[$flag]
            $rejected = $false
            try { & $configure @inputData } catch { if ($_.Exception.Message -notlike '*does not match*') { throw }; $rejected = $true }
            if (!$rejected -or $state.writes -ne 1) { throw 'Non-Windows or non-HTTPS app was configured.' }
            $state[$flag] = !$state[$flag]
        }
        $state.failSet = $true
        $rejected = $false
        try { & $configure @inputData } catch { if ($_.Exception.Message -notlike '*Could not configure*') { throw }; $rejected = $true }
        if (!$rejected -or $state.writes -ne 2 -or ($state.settings.ContainsKey('Storage__WorkspaceRoot') -or $state.settings.ContainsKey('Forms__Directory'))) { throw 'Failed update accepted.' }
        $state.failSet = $false
        foreach ($existing in $approved.Keys) {
            $state.settings = $settings.Clone()
            $state.settings[$existing] = $approved[$existing]
            $beforeWrites = $state.writes
            & $configure @inputData
            if ($state.writes -ne ($beforeWrites+1) -or $state.settings['Storage__WorkspaceRoot'] -cne $workspace -or $state.settings['Forms__Directory'] -cne $forms) {
                throw 'A single missing approved storage setting was not added without overwrite.'
            }
            & $configure @inputData
            if ($state.writes -ne ($beforeWrites+1)) { throw 'Already-correct storage settings were rewritten.' }
        }
        foreach ($missingReadback in $approved.Keys) {
            $state.settings = $settings.Clone()
            $state.dropAfterSet = $missingReadback
            $rejected = $false
            try { & $configure @inputData } catch { if ($_.Exception.Message -notlike '*root was not confirmed*') { throw }; $rejected = $true }
            if (!$rejected) { throw 'Missing storage readback was accepted.' }
        }
        $state.dropAfterSet = ''
    }

} finally {
    if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package }
    if (Test-Path -LiteralPath $wrong) { Remove-Item -LiteralPath $wrong }
    Remove-Item -LiteralPath $fixture.FullName
}
# The negative Azure CLI fixture intentionally leaves LASTEXITCODE nonzero.
# Only a completely successful run (including cleanup) may return zero.
Write-Host 'PASS: exact release package, revision marker, authorization and superseded revision gates; no Azure access.'
exit 0
