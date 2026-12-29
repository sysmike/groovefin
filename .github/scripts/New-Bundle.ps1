<#
.SYNOPSIS
Bundles MSIX packages into one .msixbundle with makeappx.

.DESCRIPTION
The bundle takes the packages' own version, which carries the pre-release in its fourth part
(Directory.Build.targets, #426), so all packages must have the same one. release.yml bundles the
GitHub packages and the Store packages (#67) with it.
#>
param(
    [Parameter(Mandatory)]
    [string[]] $Package,

    [Parameter(Mandatory)]
    [string] $Destination
)

$ErrorActionPreference = 'Stop'

# makeappx bundles every file in a folder: give it one that holds only these packages.
$folder = New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "bundle-$([guid]::NewGuid())")
try {
    Copy-Item $Package $folder

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $versions = @(Get-ChildItem $folder -Filter *.msix | ForEach-Object {
        $zip = [IO.Compression.ZipFile]::OpenRead($_.FullName)
        try {
            $reader = [IO.StreamReader]::new($zip.GetEntry('AppxManifest.xml').Open())
            try { ([xml]$reader.ReadToEnd()).Package.Identity.Version } finally { $reader.Dispose() }
        } finally { $zip.Dispose() }
    } | Sort-Object -Unique)
    if ($versions.Count -ne 1) {
        throw "Expected one package version, found: $($versions -join ', ')."
    }

    $numeric = $versions[0]
    Write-Output "Bundle version: $numeric"
    $makeappx = & "$PSScriptRoot/Find-WindowsSdkTool.ps1" -Name makeappx.exe
    & $makeappx bundle /bv $numeric /d $folder /p $Destination /o
    if ($LASTEXITCODE -ne 0) {
        throw "makeappx failed with exit code $LASTEXITCODE."
    }
} finally {
    # The packages' copies are as large as the bundle; a self-hosted runner keeps its temp folder.
    Remove-Item $folder -Recurse -Force
}
