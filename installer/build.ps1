# Publishes GenixDeploy and the sample apps, then builds the installer with the Visual Studio Installer Project.
# Needs Visual Studio with the extension "Microsoft Visual Studio Installer Projects", and Node.js for the sample frontend.
#
#   powershell -ExecutionPolicy Bypass -File installer\build.ps1
#
# The setup project lists every file by name, so this script brings that list up to date before each build.
param([switch]$SkipPublish)
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$artifacts = Join-Path $root 'artifacts'
$projectFile = Join-Path $PSScriptRoot 'GenixDeploy.Setup\GenixDeploy.Setup.vdproj'
$solutionFile = Join-Path $PSScriptRoot 'GenixDeploy.Setup.sln'
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version

function Invoke-Checked([scriptblock]$Command, [string]$What) {
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed with exit code $LASTEXITCODE." }
}

# ---- Publish ----
if (-not $SkipPublish) {
    foreach ($name in 'app', 'samples') {
        $folder = Join-Path $artifacts $name
        if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
    }
    # Self-contained: the server needs no .NET Desktop Runtime.
    Invoke-Checked { dotnet publish (Join-Path $root 'src\DeployAgent.App') -c Release -r win-x64 --self-contained -p:SatelliteResourceLanguages=en -p:DebugType=none -o (Join-Path $artifacts 'app') -v q --nologo } 'Publishing the app'
    Invoke-Checked { dotnet publish (Join-Path $root 'samples\SampleApi') -c Release -o (Join-Path $artifacts 'samples\SampleApi') -v q --nologo } 'Publishing the sample backend'
    $web = Join-Path $root 'samples\sample-web'
    Push-Location $web
    try {
        if (-not (Test-Path 'node_modules')) { Invoke-Checked { npm ci --no-audit --no-fund } 'Installing the sample frontend''s packages' }
        Invoke-Checked { npm run build --silent } 'Building the sample frontend'
    }
    finally { Pop-Location }
    Copy-Item -LiteralPath (Join-Path $web 'dist\sample-web\browser') -Destination (Join-Path $artifacts 'samples\sample-web') -Recurse
}

# ---- Bring the setup project up to date ----
function Get-Id([string]$Text) {
    # The same name gives the same id every time, so that a rebuild changes only what really changed.
    $md5 = [Security.Cryptography.MD5]::Create()
    try { [BitConverter]::ToString($md5.ComputeHash([Text.Encoding]::UTF8.GetBytes($Text))).Replace('-', '') } finally { $md5.Dispose() }
}

$lines = [Collections.Generic.List[string]](Get-Content -LiteralPath $projectFile -Encoding UTF8)
function Set-Section([string]$Name, [string[]]$Body) {
    # A section starts with its name at eight spaces and ends with a brace at the same depth.
    $start = $lines.IndexOf("        ""$Name""")
    if ($start -lt 0) { throw "The setup project has no section $Name." }
    $end = $lines.IndexOf('        }', $start)
    $lines.RemoveRange($start + 2, $end - $start - 2)
    $lines.InsertRange($start + 2, $Body)
}
function Set-Value([string]$Name, [string]$Value) {
    $index = $lines.FindIndex([Predicate[string]] { param($l) $l.StartsWith("        ""$Name"" = ") })
    if ($index -lt 0) { throw "The setup project has no value $Name." }
    $lines[$index] = "        ""$Name"" = ""$Value"""
}

$targetDir = '_' + (Get-Id 'folder:TARGETDIR')
$menu = '_' + (Get-Id 'folder:ProgramMenuFolder')
$desktop = '_' + (Get-Id 'folder:DesktopFolder')

$files = @(foreach ($part in 'app', 'samples') {
        $base = (Get-Item -LiteralPath (Join-Path $artifacts $part)).FullName
        foreach ($file in Get-ChildItem -LiteralPath $base -Recurse -File | Sort-Object FullName) {
            $relative = $file.FullName.Substring($base.Length + 1)
            if ($part -eq 'samples') { $relative = "samples\$relative" }
            [pscustomobject]@{ Source = "..\..\artifacts\$part\" + $file.FullName.Substring($base.Length + 1); Folder = Split-Path $relative; Name = $file.Name; Id = '_' + (Get-Id "file:$relative") }
        }
    })
$exe = $files | Where-Object { $_.Folder -eq '' -and $_.Name -eq 'GenixDeploy.exe' }
if (-not $exe) { throw 'GenixDeploy.exe was not published.' }

function Get-FolderId([string]$Path) { if ($Path) { '_' + (Get-Id "folder:$Path") } else { $targetDir } }
Set-Section 'File' @(foreach ($file in $files) {
        "            ""{1FB2D0AE-D3B9-43D4-B9DD-F88EC61E35DE}:$($file.Id)"""
        '            {'
        "            ""SourcePath"" = ""8:$($file.Source.Replace('\', '\\'))"""
        "            ""TargetName"" = ""8:$($file.Name)"""
        '            "Tag" = "8:"'
        "            ""Folder"" = ""8:$(Get-FolderId $file.Folder)"""
        '            "Condition" = "8:"'
        '            "Transitive" = "11:FALSE"'
        '            "Vital" = "11:TRUE"'
        '            "ReadOnly" = "11:FALSE"'
        '            "Hidden" = "11:FALSE"'
        '            "System" = "11:FALSE"'
        '            "Permanent" = "11:FALSE"'
        '            "SharedLegacy" = "11:FALSE"'
        '            "PackageAs" = "3:1"'
        '            "Register" = "3:1"'
        '            "Exclude" = "11:FALSE"'
        '            "IsDependency" = "11:FALSE"'
        '            "IsolateTo" = "8:"'
        '            }'
    })

$folders = @($files | ForEach-Object { $path = $_.Folder; while ($path) { $path; $path = Split-Path $path } } | Sort-Object -Unique)
function Get-Folders([string]$Parent, [int]$Depth) {
    $pad = ' ' * $Depth
    foreach ($path in $folders | Where-Object { (Split-Path $_) -eq $Parent }) {
        "$pad""{9EF0B969-E518-4E46-987F-47570745A589}:$(Get-FolderId $path)"""
        "$pad{"
        "$pad""Name"" = ""8:$(Split-Path $path -Leaf)"""
        "$pad""AlwaysCreate"" = ""11:FALSE"""
        "$pad""Condition"" = ""8:"""
        "$pad""Transitive"" = ""11:FALSE"""
        "$pad""Property"" = ""8:_$(Get-Id "property:$path")"""
        "$pad    ""Folders"""
        "$pad    {"
        Get-Folders $path ($Depth + 8)
        "$pad    }"
        "$pad}"
    }
}
function Get-Root([string]$Type, [string]$Id, [string]$Name, [string]$Property, [string[]]$Extra, [string[]]$Children) {
    "            ""{$Type}:$Id"""
    '            {'
    $Extra
    "            ""Name"" = ""8:$Name"""
    '            "AlwaysCreate" = "11:FALSE"'
    '            "Condition" = "8:"'
    '            "Transitive" = "11:FALSE"'
    "            ""Property"" = ""8:$Property"""
    '                "Folders"'
    '                {'
    $Children
    '                }'
    '            }'
}
$special = '1525181F-901A-416C-8A58-119130FE478E'
Set-Section 'Folder' @(@(
        Get-Root $special $desktop '#1916' 'DesktopFolder' @() @()
        Get-Root '3C67513D-01DD-4637-8A68-80971EB9504F' $targetDir '#1925' 'TARGETDIR' @('            "DefaultLocation" = "8:[ProgramFiles64Folder][ProductName]"') @(Get-Folders '' 20)
        Get-Root $special $menu '#1919' 'ProgramMenuFolder' @() @()
    ) | Where-Object { $_ })

Set-Section 'Shortcut' @(foreach ($folder in $menu, $desktop) {
        "            ""{970C0BB2-C7D0-45D7-ABFA-7EC378858BC0}:_$(Get-Id "shortcut:$folder")"""
        '            {'
        '            "Name" = "8:GenixDeploy"'
        '            "Arguments" = "8:"'
        '            "Description" = "8:Deploys ASP.NET Core and Angular apps to IIS"'
        '            "ShowCmd" = "3:1"'
        '            "IconIndex" = "3:0"'
        '            "Transitive" = "11:FALSE"'
        "            ""Target"" = ""8:$($exe.Id)"""
        "            ""Folder"" = ""8:$folder"""
        "            ""WorkingFolder"" = ""8:$targetDir"""
        '            "Icon" = "8:"'
        '            "Feature" = "8:"'
        '            }'
    })

# Every version needs a product code of its own. Then a newer installer replaces an older version.
Set-Value 'ProductCode' "8:{$(([guid](Get-Id "GenixDeploy $version")).ToString().ToUpperInvariant())}"
Set-Value 'PackageCode' "8:{$([guid]::NewGuid().ToString().ToUpperInvariant())}"
Set-Value 'ProductVersion' "8:$version"
[IO.File]::WriteAllText($projectFile, ($lines -join "`r`n") + "`r`n", (New-Object Text.UTF8Encoding $true))
"Setup project: $($files.Count) files, version $version"

# ---- Build ----
$output = Join-Path $artifacts 'installer'
[void][IO.Directory]::CreateDirectory($output)
$msi = Join-Path $output 'GenixDeploy.msi'
if (Test-Path -LiteralPath $msi) { Remove-Item -LiteralPath $msi }

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$studio = & $vswhere -latest -products * -property installationVersion
if (-not $studio) { throw 'Visual Studio was not found.' }

# Building through Visual Studio's own interface avoids the error 8000000A, which "devenv /Build" gives for this project
# type unless a setting of the current user is changed. This starts an instance of its own; open windows are left alone.
$before = @(Get-Process devenv -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
$dte = New-Object -ComObject "VisualStudio.DTE.$($studio.Split('.')[0]).0"
$own = @(Get-Process devenv | Where-Object { $before -notcontains $_.Id })
try {
    $dte.Solution.Open($solutionFile)
    $dte.Solution.SolutionBuild.SolutionConfigurations.Item('Release').Activate()
    $dte.Solution.SolutionBuild.Build($true)
    $failed = $dte.Solution.SolutionBuild.LastBuildInfo
    foreach ($pane in $dte.Windows.Item('{34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3}').Object.OutputWindowPanes) {
        if ($pane.Name -ne 'Build') { continue }
        $text = $pane.TextDocument.StartPoint.CreateEditPoint().GetText($pane.TextDocument.EndPoint)
        $text -split "`r?`n" | Where-Object { $_ -match 'ERROR|WARNING|=====' } | Select-Object -Unique
    }
    $dte.Solution.Close($false)
}
finally {
    $dte.Quit()
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($dte)
    foreach ($process in $own) { if (-not $process.WaitForExit(15000)) { $process.Kill() } }
}
if ($failed -ne 0 -or -not (Test-Path -LiteralPath $msi)) { throw 'The installer was not built. See the messages above.' }
$final = Join-Path $output "GenixDeploy-$version.msi"
Move-Item -LiteralPath $msi -Destination $final -Force
"Installer: $final ({0:0.0} MB)" -f ((Get-Item $final).Length / 1MB)
"SHA-256:   $((Get-FileHash -LiteralPath $final).Hash)"
