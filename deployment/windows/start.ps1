[CmdletBinding(DefaultParameterSetName = 'Explicit')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Explicit')][string]$ListenAddress,
    [Parameter(Mandatory, ParameterSetName = 'Explicit')][string]$ClientAddress,
    [Parameter(Mandatory, ParameterSetName = 'Config')][string]$ConfigPath,
    [switch]$CheckOnly
)
. (Join-Path $PSScriptRoot 'common.ps1')

if ($PSCmdlet.ParameterSetName -eq 'Config') {
    $settings = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($null -eq $settings -or $null -eq $settings.PSObject.Properties['listenAddress'] -or
        $null -eq $settings.PSObject.Properties['clientAddress'] -or
        $settings.listenAddress -isnot [string] -or $settings.clientAddress -isnot [string]) {
        throw 'Deployment JSON must contain listenAddress and clientAddress as IPv4 strings.'
    }
    $ListenAddress = $settings.listenAddress
    $ClientAddress = $settings.clientAddress
}
Confirm-DeploymentAddresses $ListenAddress $ClientAddress
$dotnet = Confirm-DeploymentCore
Assert-PublicContentTree
Assert-DeploymentDirectory $defaultDataDirectory
foreach ($relative in @('local-save.json', 'local-save.json.formation-authority', 'cross-save.json', 'cross-save.json.cross-authority')) {
    if (!(Test-Path -LiteralPath (Join-Path $defaultDataDirectory $relative) -PathType Leaf)) {
        throw "Required cross-save file missing: data/$relative. Restore the entire save set; use init.ps1 only for a fresh installation."
    }
}

$allowedHosts = @($ListenAddress, $ClientAddress, '127.0.0.1', 'localhost') | Select-Object -Unique
$coreArguments = @('--LocalSavePath', (Join-Path $defaultDataDirectory 'local-save.json'),
    '--CatalogRoot', $catalogDirectory, '--LocalContentRoot', $contentDirectory,
    '--ClientReportRoot', (Join-Path $defaultDataDirectory 'client-reports'),
    '--Gateway:Host', $ListenAddress, '--Gateway:Port', '19080',
    '--Kestrel:Endpoints:Content:Url', "http://${ListenAddress}:44089",
    '--Kestrel:Endpoints:Management:Url', 'http://127.0.0.1:44090',
    '--AllowedHosts', ($allowedHosts -join ';'))
if ($CheckOnly) {
    [pscustomobject]@{
        executable = $dotnet
        workingDirectory = $serverDirectory
        arguments = @($serverAssembly) + $coreArguments
        clientGateway = "${ClientAddress}:19080"
        clientContent = "http://${ClientAddress}:44089"
    }
    return
}
Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments $coreArguments -DataDirectory $defaultDataDirectory
