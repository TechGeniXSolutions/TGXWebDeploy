# Returns the account under which this computer's services appear on other computers of its domain.
$ErrorActionPreference = 'Stop'

$account = $null
$system = Get-CimInstance Win32_ComputerSystem
if ($system.PartOfDomain) {
    # Translate there and back to get the short domain name that SQL Server uses.
    $name = New-Object Security.Principal.NTAccount "$($system.Domain)\$env:COMPUTERNAME$"
    $account = $name.Translate([Security.Principal.SecurityIdentifier]).Translate([Security.Principal.NTAccount]).Value
}
[pscustomobject]@{ ComputerName = $env:COMPUTERNAME; Account = $account }
