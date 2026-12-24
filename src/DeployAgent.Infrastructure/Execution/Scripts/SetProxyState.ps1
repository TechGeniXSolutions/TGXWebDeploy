param([Parameter(Mandatory)][bool]$Enabled, [string]$ConfigPath)
$ErrorActionPreference = 'Stop'
#include IisCommon

$iis = Open-Iis
try {
    $iis.GetApplicationHostConfiguration().GetSection('system.webServer/proxy')['enabled'] = $Enabled
    $iis.CommitChanges()
}
finally { $iis.Dispose() }
[pscustomobject]@{ Installed = $true; Enabled = $Enabled }
