# Says for each port who uses it, or nothing when it is free, and which higher port is free. OwnSites may keep their ports.
param([Parameter(Mandatory)][int[]]$Ports, [string[]]$OwnSites = @(), [string]$ConfigPath)
$ErrorActionPreference = 'Stop'
#include IisCommon

$taken = @{}
$own = @{}
$iis = $null
try { $iis = Open-Iis } catch { }
if ($iis) {
    try {
        foreach ($site in $iis.Sites) {
            foreach ($binding in $site.Bindings) {
                if ($binding.Protocol -notin 'http', 'https') { continue }
                $port = 0
                # The port is the part after the address, which can itself contain colons.
                if ($binding.BindingInformation -notmatch ':(\d+):[^:]*$') { continue }
                $port = [int]$Matches[1]
                if ($OwnSites -contains $site.Name) { $own[$port] = $true } else { $taken[$port] = "the IIS website ""$($site.Name)""" }
            }
        }
    }
    finally { $iis.Dispose() }
}

foreach ($listener in Get-NetTCPConnection -State Listen) {
    $port = [int]$listener.LocalPort
    if ($taken.ContainsKey($port) -or $own.ContainsKey($port)) { continue }
    if ($listener.OwningProcess -eq 4) { $taken[$port] = 'a Windows web service (HTTP.sys)'; continue }
    $process = Get-Process -Id $listener.OwningProcess -ErrorAction SilentlyContinue
    $taken[$port] = if ($process) { "the program ""$($process.ProcessName)""" } else { 'another program' }
}

$excluded = @(foreach ($family in 'ipv4', 'ipv6') {
        foreach ($line in netsh.exe int $family show excludedportrange protocol=tcp) {
            if ($line -match '^\s*(\d+)\s+(\d+)') { [pscustomobject]@{ Start = [int]$Matches[1]; End = [int]$Matches[2] } }
        }
    })
function Get-User([int]$Port) {
    if ($own.ContainsKey($Port)) { return $null }
    if ($taken.ContainsKey($Port)) { return $taken[$Port] }
    if ($excluded | Where-Object { $Port -ge $_.Start -and $Port -le $_.End }) { return 'a port range that Windows has reserved' }
}

[pscustomobject]@{
    Ports = @(foreach ($port in $Ports) {
            # A function that returns nothing gives a special value that would not become null in the result.
            $user = [string](Get-User $port)
            if (-not $user) { [pscustomobject]@{ Port = $port; UsedBy = $null; Suggestion = $null }; continue }
            $free = $port + 1
            while ($free -le 65535 -and ($Ports -contains $free -or (Get-User $free))) { $free++ }
            if ($free -gt 65535) { $free = $null }
            [pscustomobject]@{ Port = $port; UsedBy = $user; Suggestion = $free }
        })
}
