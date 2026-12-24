param([Parameter(Mandatory)][string]$FileName)
$ErrorActionPreference = 'Stop'

if ($FileName -ne [IO.Path]::GetFileName($FileName)) { throw 'Only a file name is allowed here.' }

# Create the folder with its permissions in one step, so that no one else can place or replace files in it.
$security = New-Object Security.AccessControl.DirectorySecurity
$security.SetAccessRuleProtection($true, $false)
$user = [Security.Principal.WindowsIdentity]::GetCurrent().User
foreach ($sid in 'S-1-5-32-544', 'S-1-5-18', $user.Value) {
    $security.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
        (New-Object Security.Principal.SecurityIdentifier $sid), 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow')))
}
$folder = Join-Path $env:ProgramData ('DeployAgent-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($folder, $security)

$path = Join-Path $folder $FileName
[IO.File]::Create($path).Dispose()
[pscustomobject]@{ Path = $path }
