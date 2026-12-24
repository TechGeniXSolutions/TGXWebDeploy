# Creates folders and sets who may use them. With Apply = false it only reports what would change.
param([Parameter(Mandatory)][string]$Folders, [bool]$Apply)
$ErrorActionPreference = 'Stop'

$inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
$sidType = [Security.Principal.SecurityIdentifier]
function Get-Key($Rule) { '{0}|{1}|{2}' -f $Rule.IdentityReference.Value, [int]$Rule.FileSystemRights, [int]$Rule.InheritanceFlags }

$results = @(foreach ($folder in (ConvertFrom-Json $Folders).Items) {
        $existed = Test-Path -LiteralPath $folder.Path
        if ($existed -and ((Get-Item -LiteralPath $folder.Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "$($folder.Path) is a link to another folder. Remove the link first."
        }
        $rules = @(foreach ($grant in $folder.Grants) {
                New-Object Security.AccessControl.FileSystemAccessRule(
                    (New-Object Security.Principal.SecurityIdentifier $grant.Sid), $grant.Rights, $inherit, 'None', 'Allow')
            })
        $before = ''
        $change = $true
        if ($existed) {
            $security = (New-Object IO.DirectoryInfo $folder.Path).GetAccessControl('Access')
            $before = $security.GetSecurityDescriptorSddlForm('Access')
            $has = @($security.GetAccessRules($true, $false, $sidType) | ForEach-Object { Get-Key $_ })
            $wants = @($rules | ForEach-Object { Get-Key $_ })
            $change = @($wants | Where-Object { $has -notcontains $_ }).Count -gt 0
            # A private folder accepts exactly these accounts; any other one keeps what it has.
            if ($folder.Private) { $change = $change -or -not $security.AreAccessRulesProtected -or @($has | Where-Object { $wants -notcontains $_ }).Count -gt 0 }
        }
        if ($Apply -and $change) {
            if (-not $existed) { [void][IO.Directory]::CreateDirectory($folder.Path) }
            $info = New-Object IO.DirectoryInfo $folder.Path
            $security = $info.GetAccessControl('Access')
            if ($folder.Private) {
                $security.SetAccessRuleProtection($true, $false)
                foreach ($rule in @($security.GetAccessRules($true, $false, $sidType))) { [void]$security.RemoveAccessRuleSpecific($rule) }
            }
            foreach ($rule in $rules) { $security.AddAccessRule($rule) }
            $info.SetAccessControl($security)
        }
        [pscustomobject]@{ Path = $folder.Path; Existed = $existed; Changed = $change; Before = $before }
    })
[pscustomobject]@{ Items = $results }
