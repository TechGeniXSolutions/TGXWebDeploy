# Reads what the ASP.NET Core Module and .NET wrote about one app since a moment.
param([Parameter(Mandatory)][string]$Since, [Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'

$start = [DateTime]::Parse($Since, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind).ToLocalTime()
# One source at a time: a source that this computer does not know makes the whole query fail, whatever ErrorAction says.
$events = @(foreach ($source in 'IIS AspNetCore Module V2', 'IIS Express AspNetCore Module V2', '.NET Runtime') {
        try { Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $source; StartTime = $start; Level = 1, 2, 3 } -MaxEvents 20 -ErrorAction SilentlyContinue }
        catch [Diagnostics.Eventing.Reader.EventLogException] { }
    })
# The module names the release. .NET itself names only the process, but its event has the exception.
$own = @($events | Where-Object { $_.Message -and ($_.Message.IndexOf($Path, [StringComparison]::OrdinalIgnoreCase) -ge 0 -or ($_.ProviderName -eq '.NET Runtime' -and $_.Message -match 'w3wp|iisexpress')) })
[pscustomobject]@{
    Messages = @($own | Sort-Object TimeCreated -Descending | Select-Object -First 5 | ForEach-Object { $_.Message.Substring(0, [Math]::Min(2000, $_.Message.Length)) })
}
