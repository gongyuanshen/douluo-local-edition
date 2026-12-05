[CmdletBinding()]
param(
    [string]$InputApk = '',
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

if ([string]::IsNullOrWhiteSpace($InputApk)) {
    $candidates = [Collections.Generic.List[string]]::new()
    if (![string]::IsNullOrWhiteSpace($installDir)) {
        $candidates.Add((Join-Path $installDir 'client/douluo-client-template.apk'))
    }
    $candidates.Add((Join-Path $packageRoot 'client/douluo-client-template.apk'))
    $candidates.Add((Get-DeploymentFullPath (Join-Path $packageRoot '../../client/douluo-client-template.apk')))
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            $InputApk = $candidate
            break
        }
    }
    if ([string]::IsNullOrWhiteSpace($InputApk)) {
        throw 'InputApk was not specified and no bundled client/douluo-client-template.apk was found. Pass -InputApk.'
    }
}

$inputPath = Get-DeploymentFullPath $InputApk
if (!(Test-Path -LiteralPath $inputPath -PathType Leaf)) {
    throw "Input APK not found: $inputPath"
}
if ((Get-Item -LiteralPath $inputPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw "Expected a real Input APK file, not a link: $inputPath"
}

if ([string]::IsNullOrWhiteSpace($ClientAddress)) {
    throw 'Specify -ClientAddress or -InstallDirectory containing deployment.json.'
}

$null = Get-DeploymentAddress $ClientAddress 'ClientAddress'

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

$channelRoot = ''
if (![string]::IsNullOrWhiteSpace($ChannelOutput)) {
    $ChannelOutput = Get-DeploymentFullPath $ChannelOutput
} elseif (![string]::IsNullOrWhiteSpace($installDir)) {
    $channelRoot = Join-Path $installDir 'content/client-updates/channels'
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
} elseif (![string]::IsNullOrWhiteSpace($channelRoot)) {
    $pyArgs += @('--channel-root', $channelRoot)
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
