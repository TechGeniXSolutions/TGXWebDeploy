# Allows one deployment at a time on this computer, whichever computer it is started from. The lock is an open file that
# Windows closes and deletes when this session ends, so a crash cannot leave it behind.
$ErrorActionPreference = 'Stop'

$security = New-Object Security.AccessControl.FileSecurity
$security.SetAccessRuleProtection($true, $false)
$user = [Security.Principal.WindowsIdentity]::GetCurrent().User
foreach ($sid in 'S-1-5-32-544', 'S-1-5-18', $user.Value) {
    $security.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
        (New-Object Security.Principal.SecurityIdentifier $sid), 'FullControl', 'Allow')))
}
$acquired = $false
try {
    $global:DeployAgentLock = New-Object IO.FileStream(
        (Join-Path $env:ProgramData 'DeployAgent.lock'), [IO.FileMode]::OpenOrCreate, [Security.AccessControl.FileSystemRights]'Read, Write, Delete',
        [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose, $security)
    $acquired = $true
}
catch {
    # PowerShell wraps errors from constructors. In use, or held by an account that does not share it: both mean "taken".
    if ($_.Exception.GetBaseException() -isnot [IO.IOException] -and $_.Exception.GetBaseException() -isnot [UnauthorizedAccessException]) { throw }
}
[pscustomobject]@{ Acquired = $acquired }
