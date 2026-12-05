[CmdletBinding()]
param(
    [string]$KeysDirectory = '',
    [string]$JavaHome = '',
    [string]$DotnetExe = ''
)
. (Join-Path $PSScriptRoot 'common.ps1')

if ([string]::IsNullOrWhiteSpace($KeysDirectory)) {
    $KeysDirectory = Join-Path $packageRoot 'secrets/packaging'
}
$keysDir = Get-DeploymentFullPath $KeysDirectory
$keytool = Resolve-JavaTool 'keytool.exe' $JavaHome
$tool = Get-ClientPackageTool $DotnetExe

$privatePath = Join-Path $keysDir 'channel-signing-private.pem'
$publicPath = Join-Path $keysDir 'channel-public-key.json'
$keystorePath = Join-Path $keysDir 'apk-signing.p12'
$passwordPath = Join-Path $keysDir 'apk-signing.password'

foreach ($p in @($privatePath, $publicPath, $keystorePath, $passwordPath)) {
    if (Test-Path -LiteralPath $p) {
        throw "Refusing to overwrite existing key file: $p"
    }
}

$createdByKeygen = $false
try {
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $keygenOutput = & $tool.dotnet $tool.dll keygen $keysDir 2>&1
        $keygenExit = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEap
    }
    if ($keygenExit -ne 0) {
        throw ("ClientPackageTool keygen failed:`n" + ($keygenOutput -join "`n"))
    }
    $createdByKeygen = $true

    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $ktOutput = & $keytool -genkeypair -alias local-apk -keyalg RSA -keysize 4096 -sigalg SHA256withRSA -validity 3650 -dname 'CN=Douluo Local Edition' -storetype PKCS12 -keystore $keystorePath -storepass:file $passwordPath -keypass:file $passwordPath 2>&1
        $ktExit = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEap
    }
    if ($ktExit -ne 0) {
        throw ("keytool failed with exit code $ktExit`:`n" + ($ktOutput -join "`n"))
    }

    foreach ($p in @($privatePath, $publicPath, $keystorePath, $passwordPath)) {
        if (!(Test-Path -LiteralPath $p -PathType Leaf) -or (Get-Item -LiteralPath $p).Length -eq 0) {
            throw "Expected generated key file is missing or empty: $p"
        }
    }
    Write-Output "Created independent 4096-bit channel and APK signing keys in $keysDir"
} catch {
    if ($createdByKeygen) {
        foreach ($p in @($privatePath, $publicPath, $keystorePath, $passwordPath)) {
            if (Test-Path -LiteralPath $p) {
                Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
            }
        }
    }
    throw
}
