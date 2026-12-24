# Collects facts only and changes nothing. The app decides what they mean.
$ErrorActionPreference = 'Stop'

$os = Get-CimInstance Win32_OperatingSystem
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()

# InstallState 1 means enabled.
$features = @(Get-CimInstance Win32_OptionalFeature -Filter "Name LIKE 'IIS-%'" |
    ForEach-Object { [pscustomobject]@{ Name = $_.Name; Enabled = $_.InstallState -eq 1 } })

$runtimeFolder = Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.AspNetCore.App'
$runtimes = @()
if (Test-Path -LiteralPath $runtimeFolder) {
    $runtimes = @(Get-ChildItem -LiteralPath $runtimeFolder -Directory | ForEach-Object { $_.Name })
}

$registered = $null
$iisConfig = Join-Path $env:windir 'System32\inetsrv\config\applicationHost.config'
try {
    $registered = [IO.File]::ReadAllText($iisConfig).Contains('AspNetCoreModuleV2')
}
catch [UnauthorizedAccessException], [IO.IOException] {
    # Not an administrator, or IIS is not installed. Null means "unknown".
}

$rewriteVersion = $null
$rewrite = Join-Path $env:windir 'System32\inetsrv\rewrite.dll'
if (Test-Path -LiteralPath $rewrite) {
    $rewriteVersion = (Get-Item -LiteralPath $rewrite).VersionInfo.ProductVersion
}

$drive = New-Object IO.DriveInfo $env:SystemDrive
[pscustomobject]@{
    Server                     = [pscustomobject]@{
        ComputerName      = $env:COMPUTERNAME
        WindowsName       = $os.Caption.Trim()
        Build             = [int]$os.BuildNumber
        IsServer          = $os.ProductType -ne 1
        PowerShellVersion = $PSVersionTable.PSVersion.ToString()
        IsAdministrator   = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }
    IisFeatures                = $features
    AspNetCoreRuntimes         = $runtimes
    AspNetCoreModuleInstalled  = Test-Path -LiteralPath (Join-Path $env:ProgramFiles 'IIS\Asp.Net Core Module\V2\aspnetcorev2.dll')
    AspNetCoreModuleRegistered = $registered
    UrlRewriteVersion          = $rewriteVersion
    Drive                      = $env:SystemDrive.TrimEnd(':')
    FreeBytes                  = $drive.AvailableFreeSpace
    TotalBytes                 = $drive.TotalSize
}
