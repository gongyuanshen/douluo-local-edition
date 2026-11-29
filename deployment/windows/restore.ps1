[CmdletBinding()]
param([Parameter(Mandatory)][string]$Archive)
. (Join-Path $PSScriptRoot 'common.ps1')
$Archive = Get-DeploymentFullPath $Archive
if (Test-Path -LiteralPath $defaultDataDirectory) {
    throw 'data/ already exists. Restore only into a fresh installation; no live saves are overwritten.'
}
if (!(Test-Path -LiteralPath $Archive -PathType Leaf)) { throw "Backup archive not found: $Archive" }
$dotnet = Confirm-DeploymentCore
Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @('--restore-cross-set', $Archive, $defaultDataDirectory) -DataDirectory $defaultDataDirectory
Write-Output "Restored and verified the complete cross-save set at $defaultDataDirectory."
