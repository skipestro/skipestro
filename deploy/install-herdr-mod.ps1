#Requires -Version 7
<#
.SYNOPSIS
    Copies the projects panel and the overview into the Herdr app of the current user, over an earlier copy.

.DESCRIPTION
    The app's own layouts are read-only, so the panel goes into a copy of its default one, named "projects": made
    and switched to if it is not there yet. The list of workers is put below the other lists of its side bar whenever
    it is missing there; otherwise the layout is left as it is.

    The projects themselves are in projects.json in the app's folder, which this script never touches;
    herdr/projects.example.json shows its form.
#>
[CmdletBinding()]
param(
    # The app's folder.
    [string] $AppHome = ($env:HERDR_APP_HOME ? $env:HERDR_APP_HOME : (Join-Path $HOME '.config/herdr-app'))
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath (Join-Path $AppHome 'mods') -PathType Container)) {
    throw "No Herdr app in $AppHome. Start it once, or pass its folder as -AppHome."
}

$source = Join-Path $PSScriptRoot '../herdr/mods/projects'
$target = Join-Path $AppHome 'mods/projects'
New-Item -ItemType Directory -Force -Path $target | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $target -Force

# By which the overview tells that it is behind the master, whose build makes the same of the same files (HerdrMod.cs).
$names = [string[]]@(Get-ChildItem $source -File | Where-Object Extension -In '.js', '.svg' | ForEach-Object Name)
[Array]::Sort($names, [StringComparer]::Ordinal)
$all = ($names | ForEach-Object { "$_`n$([IO.File]::ReadAllText((Join-Path $source $_)).Replace("`r`n", "`n"))`n" }) -join ''
$hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($all)))
Set-Content -LiteralPath (Join-Path $target 'revision.txt') -Value $hash.Substring(0, 12).ToLowerInvariant()
Write-Host "Installed the projects panel and the overview into $target"

$projects = Join-Path $AppHome 'projects.json'
if (-not (Test-Path -LiteralPath $projects)) {
    Write-Host "List your projects in $projects, as in herdr/projects.example.json."
}

# The side bar's column of lists, or nothing in a layout that was made over.
function Find-SidebarLists($Root) {
    $sidebar = @($Root['children']).Where({ $_ -and $_['id'] -eq 'sidebar' })[0]
    if ($sidebar) { @($sidebar['children']).Where({ $_ -and $_['id'] -eq 'sidebar-lists' })[0] }
}

$layout = Join-Path $AppHome 'layouts/projects.json'
if (-not (Test-Path -LiteralPath $layout)) {
    $env:HERDR_APP_HOME = $AppHome
    # A windowed program: PowerShell does not wait for it, nor for its output, by itself.
    $clone = Start-Process herdr-app -ArgumentList 'do', 'layout.clone', '--name', 'main', '--as', 'projects' -Wait -PassThru -NoNewWindow
    if ($clone.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $layout)) { throw 'Herdr did not copy its layout; is the app running?' }

    $root = Get-Content -LiteralPath $layout -Raw | ConvertFrom-Json -AsHashtable
    $root['title'] = 'Projects'
    $lists = Find-SidebarLists $root
    if (-not $lists) { throw "Herdr's main layout has no list of spaces to put the projects above; add the mod to $layout by hand." }

    $block = [ordered]@{ id = 'projects'; type = 'block'; size = @{ weight = 1 }; content = @{ mod = 'projects' } }
    $lists['children'] = @($block) + $lists['children']
    $root | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $layout
    Write-Host 'Made the layout "projects"; ctrl-shift-l switches between layouts.'
}

$text = Get-Content -LiteralPath $layout -Raw
if ($text -notmatch '"view"\s*:\s*"workers"') {
    $root = $text | ConvertFrom-Json -AsHashtable
    $lists = Find-SidebarLists $root
    if ($lists) {
        $props = @{ view = 'workers' }
        $block = [ordered]@{ id = 'workers'; type = 'block'; size = @{ weight = 1 }; min = 90; content = [ordered]@{ mod = 'projects'; props = $props } }
        $lists['children'] = @($lists['children']) + $block
        $root | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $layout
        Write-Host 'Put the list of workers into the layout "projects".'
    }
    else {
        Write-Warning "$layout has no lists in a side bar to put the workers below; add a block with the mod ""projects"" and the props { ""view"": ""workers"" } by hand."
    }
}
