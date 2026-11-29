[CmdletBinding()]
param([Parameter(Mandatory)][string]$Archive, [string]$DataDirectory)
. (Join-Path $PSScriptRoot 'common.ps1')
if (!$PSBoundParameters.ContainsKey('DataDirectory')) { $DataDirectory = $defaultDataDirectory }
$DataDirectory = Get-DeploymentFullPath $DataDirectory
$Archive = Get-DeploymentFullPath $Archive
$primary = Join-Path $DataDirectory 'local-save.json'
if (!(Test-Path -LiteralPath $primary -PathType Leaf) -or
    [IO.Path]::GetExtension($Archive) -ne '.zip' -or (Test-Path -LiteralPath $Archive) -or
    !(Test-Path -LiteralPath (Split-Path -Parent $Archive) -PathType Container)) {
    throw 'Stop the server, then provide an existing cross-save directory and a new .zip under an existing directory.'
}
$dotnet = Confirm-DeploymentCore
Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @('--backup-cross-set', $primary, $Archive) -DataDirectory $DataDirectory
Get-FileHash -LiteralPath $Archive
