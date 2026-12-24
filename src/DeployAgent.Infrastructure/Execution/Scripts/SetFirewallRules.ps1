# Opens one TCP port per rule for incoming connections. Port 0 removes the rule.
param([Parameter(Mandatory)][string]$Rules)
$ErrorActionPreference = 'Stop'

foreach ($rule in (ConvertFrom-Json $Rules).Rules) {
    if ($rule.Name -notmatch '^GenixDeploy-') { throw "'$($rule.Name)' was not created by GenixDeploy." }
    Get-NetFirewallRule -Name $rule.Name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    if ($rule.Port -gt 0) {
        [void](New-NetFirewallRule -Name $rule.Name -DisplayName "GenixDeploy: $($rule.Name.Substring(12)) (TCP $($rule.Port))" `
                -Direction Inbound -Protocol TCP -LocalPort $rule.Port -Action Allow)
    }
}
[pscustomobject]@{ Done = $true }
