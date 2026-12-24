param([string]$ConfigPath)
$ErrorActionPreference = 'Stop'
#include IisCommon

$installed = Test-Path -LiteralPath (Join-Path $env:ProgramFiles 'IIS\Application Request Routing\requestRouter.dll')
$enabled = $false
if ($installed) {
    $iis = Open-Iis
    try { $enabled = [bool]$iis.GetApplicationHostConfiguration().GetSection('system.webServer/proxy')['enabled'] } finally { $iis.Dispose() }
}
[pscustomobject]@{ Installed = $installed; Enabled = $enabled }
