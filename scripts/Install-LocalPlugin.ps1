<#
.SYNOPSIS
    Builds the plugin and installs it into a Jellyfin plugins folder, with the meta.json Jellyfin needs
    to recognise the plugin's id. Restart Jellyfin afterwards.

.EXAMPLE
    ./scripts/Install-LocalPlugin.ps1 -PluginsDir 'C:\ProgramData\Jellyfin\Server\plugins'
#>
param(
    [Parameter(Mandatory = $true)]
    [string] $PluginsDir,

    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'Jellyfin.Plugin.MlRecommendations/Jellyfin.Plugin.MlRecommendations.csproj'

dotnet build $project -c $Configuration
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
$target = Join-Path $PluginsDir "Sommelier_$version"
New-Item -ItemType Directory -Force -Path $target | Out-Null
Copy-Item (Join-Path $root "Jellyfin.Plugin.MlRecommendations/bin/$Configuration/net10.0/Jellyfin.Plugin.MlRecommendations.dll") $target -Force
Copy-Item (Join-Path $root 'assets/logo.svg') $target -Force

# Without meta.json Jellyfin derives the plugin id from the folder name, and the settings page
# (which looks the plugin up by its GUID) would not find it. Keep these values in sync with build.yaml.
$meta = [ordered]@{
    category    = 'General'
    changelog   = 'Local build'
    description = "Personal recommendations learned from your library's metadata and what your household watches."
    guid        = 'a962d28d-a603-415c-b277-95eedd24f32a'
    name        = 'Sommelier'
    overview    = "Personal recommendations from your library's metadata and your household's viewing"
    owner       = 'local'
    targetAbi   = '12.4.0.0'
    timestamp   = (Get-Date).ToUniversalTime().ToString('o')
    version     = $version
    status      = 'Active'
    autoUpdate  = $false
    imagePath   = 'logo.svg'
    assemblies  = @()
}

# WriteAllText writes UTF-8 without a byte order mark.
[System.IO.File]::WriteAllText((Join-Path $target 'meta.json'), ($meta | ConvertTo-Json))
Write-Host "Installed to $target. Restart Jellyfin to load it."
