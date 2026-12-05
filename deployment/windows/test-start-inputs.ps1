. (Join-Path $PSScriptRoot 'common.ps1')

function Assert-Rejected([scriptblock]$Action, [string]$MessagePattern) {
    try { $null = & $Action }
    catch {
        if ($_.Exception.Message -notmatch $MessagePattern) { throw }
        return
    }
    throw "Expected rejection matching: $MessagePattern"
}

foreach ($address in @('10.0.0.1', '172.16.0.1', '172.31.255.254', '192.168.1.20', '100.64.0.1', '203.0.113.10', '1.1.1.1', '127.0.0.1')) {
    if ((Get-DeploymentAddress $address 'test').ToString() -cne $address) {
        throw "Accepted address changed: $address"
    }
}
foreach ($address in @('0.0.0.0', '0.1.2.3', '127.0.0.2', '169.254.1.1', '224.0.0.1', '240.0.0.1', '255.255.255.255',
    '::1', 'localhost', '127.1', '192.168.001.20', ' 10.0.0.1')) {
    Assert-Rejected { Get-DeploymentAddress $address 'test' } '^test must be '
}

$start = Join-Path $PSScriptRoot 'start.ps1'
Assert-Rejected { & $start -ListenAddress '127.0.0.1' -ClientAddress '192.168.1.20' -CheckOnly } '^ListenAddress and ClientAddress must both be '
Assert-Rejected { & $start -ListenAddress '127.0.0.1' -ClientAddress '203.0.113.10' -CheckOnly } '^ListenAddress and ClientAddress must both be '
Assert-Rejected { & $start -ListenAddress '203.0.113.10' -ClientAddress '127.0.0.1' -CheckOnly } '^ListenAddress and ClientAddress must both be '
$config = [IO.Path]::GetTempFileName()
$dummyApk = [IO.Path]::GetTempFileName()
try {
    Set-Content -LiteralPath $config -Encoding UTF8 -Value '{"listenAddress":"127.0.0.1"}'
    Assert-Rejected { & $start -ConfigPath $config -CheckOnly } '^Deployment JSON must contain '
    Set-Content -LiteralPath $config -Encoding UTF8 -Value '{"listenAddress":"127.0.0.1","clientAddress":"192.168.1.20"}'
    Assert-Rejected { & $start -ConfigPath $config -CheckOnly } '^ListenAddress and ClientAddress must both be '
    Set-Content -LiteralPath $config -Encoding UTF8 -Value '{"listenAddress":"127.0.0.1","clientAddress":"127.0.0.1","apkPath":123}'
    Assert-Rejected { & $start -ConfigPath $config -CheckOnly } '^Deployment JSON apkPath must be '
    Set-Content -LiteralPath $config -Encoding UTF8 -Value '{"listenAddress":"127.0.0.1","clientAddress":"127.0.0.1","apkPath":"missing-client.apk"}'
    Assert-Rejected { & $start -ConfigPath $config -CheckOnly } '^Configured APK file not found:'

    $resolved = Resolve-DeploymentApkPath $dummyApk
    if ($resolved -ne (Get-Item -LiteralPath $dummyApk).FullName) {
        throw "Unexpected resolved APK path: $resolved"
    }
} finally {
    Remove-Item -LiteralPath $config, $dummyApk -ErrorAction SilentlyContinue
}
Write-Output 'PASS: canonical IPv4, allowed address ranges, config schema, optional apkPath validation and mixed route rejection.'
