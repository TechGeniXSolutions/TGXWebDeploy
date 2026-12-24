param([Parameter(Mandatory)][string[]]$Names, [string]$ConfigPath)
$ErrorActionPreference = 'Stop'
#include IisCommon

$iis = Open-Iis
try {
    [pscustomobject]@{
        Pools = @($Names | ForEach-Object { Read-Pool $iis $_ })
        Sites = @($Names | ForEach-Object { Read-Site $iis $_ })
    }
}
finally { $iis.Dispose() }
