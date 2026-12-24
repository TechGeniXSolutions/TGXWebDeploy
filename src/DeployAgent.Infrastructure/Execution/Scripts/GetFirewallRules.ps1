param([Parameter(Mandatory)][string[]]$Names)
$ErrorActionPreference = 'Stop'

[pscustomobject]@{
    Rules = @(foreach ($name in $Names) {
            $rule = Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue
            $port = if ($rule) { ($rule | Get-NetFirewallPortFilter).LocalPort | Select-Object -First 1 }
            [pscustomobject]@{ Name = $name; Port = [int]$(if ($port -match '^\d+$') { $port } else { 0 }); Enabled = $rule -and $rule.Enabled -eq 'True' }
        })
}
