$ErrorActionPreference = 'Stop'

$os = Get-CimInstance Win32_OperatingSystem
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
[pscustomobject]@{
    ComputerName      = $env:COMPUTERNAME
    WindowsName       = $os.Caption.Trim()
    Build             = [int]$os.BuildNumber
    IsServer          = $os.ProductType -ne 1
    PowerShellVersion = $PSVersionTable.PSVersion.ToString()
    IsAdministrator   = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}
