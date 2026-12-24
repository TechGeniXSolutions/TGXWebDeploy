# Lists all websites except the named ones, and whether they run. It only reads.
param([string[]]$Names = @(), [string]$ConfigPath)
$ErrorActionPreference = 'Stop'
#include IisCommon

if (-not $ConfigPath -and -not (Test-Path -LiteralPath (Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll'))) {
    return [pscustomobject]@{ Sites = @() }
}
# The state is unknown while the IIS services are stopped, and for sites that offer only FTP.
function Read-State($Item) { try { $Item.State.ToString() } catch { 'Unknown' } }

$iis = Open-Iis
try {
    [pscustomobject]@{
        Sites = @(foreach ($site in $iis.Sites) {
                if ($Names -contains $site.Name) { continue }
                $app = $site.Applications['/']
                $pool = if ($app) { $iis.ApplicationPools[$app.ApplicationPoolName] }
                [pscustomobject]@{ Name = $site.Name; State = [string](Read-State $site); PoolState = [string]$(if ($pool) { Read-State $pool } else { 'Unknown' }) }
            })
    }
}
finally { $iis.Dispose() }
