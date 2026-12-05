[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InputApk,
    [string]$InstallDirectory = '',
    [string]$ClientAddress = '',
    [string]$OutputApk = '',
    [string]$ChannelOutput = '',
    [string]$KeysDirectory = '',
    [string]$PythonExe = '',
    [string]$JavaHome = '',
    [string]$AndroidBuildTools = '',
    [string]$DotnetExe = ''
)
. (Join-Path $PSScriptRoot 'common.ps1')

$inputPath = Get-DeploymentFullPath $InputApk
if (!(Test-Path -LiteralPath $inputPath -PathType Leaf)) {
    throw "Input APK not found: $inputPath"
}

$installDir = ''
$deploymentConfigPath = ''
$deploymentConfig = $null
if (![string]::IsNullOrWhiteSpace($InstallDirectory)) {
    $installDir = Get-DeploymentFullPath $InstallDirectory
    Assert-DeploymentDirectory $installDir
    $deploymentConfigPath = Join-Path $installDir 'deployment.json'
    if (!(Test-Path -LiteralPath $deploymentConfigPath -PathType Leaf)) {
        throw "InstallDirectory does not contain deployment.json: $deploymentConfigPath"
    }
    $deploymentConfig = Get-Content -LiteralPath $deploymentConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($null -eq $deploymentConfig -or $null -eq $deploymentConfig.PSObject.Properties['clientAddress'] -or
        $deploymentConfig.clientAddress -isnot [string]) {
        throw "Invalid deployment.json (missing clientAddress): $deploymentConfigPath"
    }
    if ([string]::IsNullOrWhiteSpace($ClientAddress)) {
        $ClientAddress = $deploymentConfig.clientAddress
    } elseif ($ClientAddress -cne $deploymentConfig.clientAddress) {
        throw "ClientAddress '$ClientAddress' does not match deployment.json clientAddress '$($deploymentConfig.clientAddress)'."
    }
}

if ([string]::IsNullOrWhiteSpace($ClientAddress)) {
    throw 'Specify -ClientAddress or -InstallDirectory containing deployment.json.'
}

$parsedAddress = Get-DeploymentAddress $ClientAddress 'ClientAddress'
$isLoopback = [Net.IPAddress]::IsLoopback($parsedAddress)
if ($isLoopback -and $ClientAddress -cne '127.0.0.1') {
    throw "Loopback APK retargeting requires canonical 127.0.0.1, got: $ClientAddress"
}
$channelName = if ($isLoopback) { 'local' } else { 'lan' }

$relativeApkForConfig = $null
if ([string]::IsNullOrWhiteSpace($OutputApk)) {
    if ([string]::IsNullOrWhiteSpace($installDir)) {
        throw 'Specify -OutputApk or -InstallDirectory.'
    }
    $relativeApkForConfig = 'client/huanghun-local-4.2.apk'
    $OutputApk = Join-Path $installDir $relativeApkForConfig
} else {
    $OutputApk = Get-DeploymentFullPath $OutputApk
}

if ([string]::IsNullOrWhiteSpace($ChannelOutput) -and ![string]::IsNullOrWhiteSpace($installDir)) {
    $ChannelOutput = Join-Path $installDir "content/client-updates/channels/$channelName/shell-4.json"
} elseif (![string]::IsNullOrWhiteSpace($ChannelOutput)) {
    $ChannelOutput = Get-DeploymentFullPath $ChannelOutput
}

if ([string]::IsNullOrWhiteSpace($KeysDirectory)) {
    $KeysDirectory = if (![string]::IsNullOrWhiteSpace($installDir)) {
        Join-Path $installDir 'secrets/packaging'
    } else {
        Join-Path $packageRoot 'secrets/packaging'
    }
}
$keysDir = Get-DeploymentFullPath $KeysDirectory

if ([string]::IsNullOrWhiteSpace($PythonExe)) {
    $pyCmd = Get-Command python.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$pyCmd) { throw 'Python 3 with UnityPy 1.25.4 is required. Put python.exe on PATH or pass -PythonExe.' }
    $PythonExe = $pyCmd.Source
} else {
    $PythonExe = Get-DeploymentFullPath $PythonExe
    if (!(Test-Path -LiteralPath $PythonExe -PathType Leaf)) { throw "Python executable not found: $PythonExe" }
}

$java = Resolve-JavaTool 'java.exe' $JavaHome
$androidTools = Resolve-AndroidBuildToolsDir $AndroidBuildTools
$tool = Get-ClientPackageTool $DotnetExe
$scriptPath = Join-Path $PSScriptRoot 'retarget_apk.py'
if (!(Test-Path -LiteralPath $scriptPath -PathType Leaf)) {
    throw "retarget_apk.py not found: $scriptPath"
}

$pyArgs = @(
    '-B', '-X', 'utf8', $scriptPath,
    '--input-apk', $inputPath,
    '--output-apk', $OutputApk,
    '--client-address', $ClientAddress,
    '--keys-dir', $keysDir,
    '--dotnet', $tool.dotnet,
    '--tool-dll', $tool.dll,
    '--java', $java,
    '--android-tools', $androidTools
)
if (![string]::IsNullOrWhiteSpace($ChannelOutput)) {
    $pyArgs += @('--channel-output', $ChannelOutput)
}

$prevEap = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
try {
    $pyOut = & $PythonExe @pyArgs 2>&1
    $pyExit = $LASTEXITCODE
} finally {
    $ErrorActionPreference = $prevEap
}
if ($pyExit -ne 0) {
    throw ("retarget_apk.py failed with exit code $pyExit`:`n" + ($pyOut -join "`n"))
}
Write-Output ($pyOut -join "`n")

if (![string]::IsNullOrWhiteSpace($installDir)) {
    $apkConfigValue = if ($null -ne $relativeApkForConfig) { $relativeApkForConfig } else { $OutputApk }
    $updatedConfig = [ordered]@{
        listenAddress = $deploymentConfig.listenAddress
        clientAddress = $deploymentConfig.clientAddress
        apkPath = $apkConfigValue
    }
    [IO.File]::WriteAllText($deploymentConfigPath, ($updatedConfig | ConvertTo-Json) + "`n", [Text.UTF8Encoding]::new($false))
    Write-Output "Updated $deploymentConfigPath with apkPath=$apkConfigValue"
}
