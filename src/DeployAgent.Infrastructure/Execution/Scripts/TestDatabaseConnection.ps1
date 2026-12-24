param([Parameter(Mandatory)][string]$ConnectionString)
$ErrorActionPreference = 'Stop'

$connection = New-Object System.Data.SqlClient.SqlConnection
try {
    $connection.ConnectionString = $ConnectionString
    $connection.Open()
    [pscustomobject]@{ Connected = $true; Error = $null }
}
catch { [pscustomobject]@{ Connected = $false; Error = $_.Exception.GetBaseException().Message } }
finally { $connection.Dispose() }
