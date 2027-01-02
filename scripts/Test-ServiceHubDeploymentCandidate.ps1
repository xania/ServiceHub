[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$EventName,
    [Parameter(Mandatory)][string]$Ref,
    [AllowEmptyString()][string]$Enabled,
    [Parameter(Mandatory)][string]$BuildResult,
    [AllowEmptyString()][string]$PackageId,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$Revision,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$MainRevision
)
# This deterministic gate is additional to the job condition, restricted
# environment, OIDC policy and exact verified artifact.
return ($Repository -ceq 'xania/ServiceHub' -and $EventName -ceq 'push' -and
    $Ref -ceq 'refs/heads/main' -and $Enabled -ceq 'true' -and
    $BuildResult -ceq 'success' -and $PackageId -cmatch '\A[1-9][0-9]*\z' -and
    $Revision -ceq $MainRevision)