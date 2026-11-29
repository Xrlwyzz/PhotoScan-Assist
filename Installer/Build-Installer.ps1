[CmdletBinding()]
param(
    [string]$DotNet = 'dotnet',
    [string]$InnoCompiler = '',
    [string]$VcRuntimeDirectory = '',
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (!$InnoCompiler) {
    $InnoCompiler = @(
        "$env:ProgramFiles\Inno Setup 7\ISCC.exe"
        (Join-Path $projectRoot '.buildtools/innosetup-7.1.1/ISCC.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (!$InnoCompiler -or !(Test-Path -LiteralPath $InnoCompiler -PathType Leaf)) {
    throw 'Inno Setup 7 compiler not found. Pass its ISCC.exe path as -InnoCompiler.'
}

$vcFiles = @('msvcp140.dll', 'msvcp140_1.dll', 'vcruntime140.dll', 'vcruntime140_1.dll')
if (!$VcRuntimeDirectory) {
    $redistRoots = @()
    if ($env:VCToolsRedistDir) { $redistRoots += $env:VCToolsRedistDir }
    $programFilesX86 = [Environment]::GetFolderPath('ProgramFilesX86')
    $vswhere = Join-Path $programFilesX86 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        foreach ($installation in (& $vswhere -products '*' -property installationPath)) {
            $redist = Join-Path $installation 'VC/Redist/MSVC'
            if (!(Test-Path -LiteralPath $redist -PathType Container)) { continue }
            $redistRoots += (Get-ChildItem -LiteralPath $redist -Directory |
                Where-Object Name -Match '^\d+\.\d+\.\d+$' | Sort-Object { [version]$_.Name } -Descending).FullName
        }
    }
    foreach ($redist in $redistRoots) {
        $arch = Join-Path $redist 'x64'
        if (!(Test-Path -LiteralPath $arch -PathType Container)) { continue }
        $crt = Get-ChildItem -LiteralPath $arch -Directory -Filter 'Microsoft.VC*.CRT' |
            Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'msvcp140.dll') -PathType Leaf } | Select-Object -First 1
        if ($crt) { $VcRuntimeDirectory = $crt.FullName; break }
    }
}
if (!$VcRuntimeDirectory) {
    throw 'The Microsoft x64 Visual C++ runtime files were not found. Pass the Visual Studio x64 Microsoft.VC*.CRT folder with -VcRuntimeDirectory.'
}
foreach ($file in $vcFiles) {
    if (!(Test-Path -LiteralPath (Join-Path $VcRuntimeDirectory $file) -PathType Leaf)) {
        throw "Missing Microsoft Visual C++ runtime file: $file"
    }
}

$buildRoot = (New-Item -Path (Join-Path $projectRoot '.buildtools') -ItemType Directory -Force).FullName
$publish = (New-Item -Path (Join-Path $buildRoot "publish-installer-$([guid]::NewGuid().ToString('N'))") -ItemType Directory).FullName
$project = Join-Path $projectRoot 'App/PhotoScan.csproj'
$installer = Join-Path $PSScriptRoot 'out/PhotoScan-Setup.exe'
try {
    $publishArgs = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-o', $publish)
    if ($NoRestore) { $publishArgs += '--no-restore' }
    & $DotNet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "PhotoScan publish failed ($LASTEXITCODE)." }

    $requiredFiles = @(
        'PhotoScan.exe', 'PhotoScan.dll', 'coreclr.dll', 'hostfxr.dll', 'PresentationFramework.dll',
        'NAPS2.Worker.exe', 'Models/orientation-v2.onnx', 'Tools/ExifTool/exiftool.exe',
        'Tools/ExifTool/exiftool_files/perl.exe', 'Tools/ExifTool/exiftool_files/LICENSE'
    )
    foreach ($file in $requiredFiles) {
        if (!(Test-Path -LiteralPath (Join-Path $publish $file) -PathType Leaf)) {
            throw "Missing installer component: $file. See README.md for the build dependencies."
        }
    }
    $appExe = Join-Path $publish 'PhotoScan.exe'
    $stream = [IO.File]::OpenRead($appExe)
    try { $isExecutable = $stream.ReadByte() -eq 0x4D -and $stream.ReadByte() -eq 0x5A } finally { $stream.Dispose() }
    if (!$isExecutable) { throw 'The published PhotoScan.exe is not a valid Windows executable.' }
    $appVersion = (Get-Item -LiteralPath $appExe).VersionInfo.FileVersion
    if ($appVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw 'The published app has no usable version number.' }
    Get-ChildItem -LiteralPath $VcRuntimeDirectory -File -Filter '*.dll' | Copy-Item -Destination $publish

    $assets = Get-Content -LiteralPath (Join-Path $projectRoot 'App/obj/project.assets.json') -Raw | ConvertFrom-Json
    $notices = (New-Item -Path (Join-Path $publish 'Licenses') -ItemType Directory).FullName
    foreach ($library in $assets.libraries.PSObject.Properties.Value | Where-Object type -EQ 'package') {
        foreach ($packageRoot in $assets.packageFolders.PSObject.Properties.Name) {
            $package = Join-Path $packageRoot $library.path
            if (!(Test-Path -LiteralPath $package -PathType Container)) { continue }
            $licenseFiles = @(Get-ChildItem -LiteralPath $package -File | Where-Object Name -Match '^(licen[cs]e|notice|third.?party.?notices)(\..+)?$')
            if ($licenseFiles.Count) {
                $licenseDir = Join-Path $notices ($library.path -replace '[/\\]', '-')
                New-Item -Path $licenseDir -ItemType Directory -Force | Out-Null
                $licenseFiles | Copy-Item -Destination $licenseDir
            }
            break
        }
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'OrientationModel-LICENSE.txt') -Destination $notices
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Third-Party-Notices.txt') -Destination $notices

    & $InnoCompiler "/DPublishDir=$publish" "/DProductVersion=$appVersion" (Join-Path $PSScriptRoot 'PhotoScan.iss')
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed ($LASTEXITCODE)." }
    Get-Item -LiteralPath $installer
}
finally {
    $resolved = (Resolve-Path -LiteralPath $publish).Path
    $stage = Get-Item -LiteralPath $resolved
    if ($stage.Parent.FullName -eq $buildRoot -and $stage.Name -match '^publish-installer-[0-9a-f]{32}$' -and
        !$stage.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $stage.FullName -Recurse -Force
    }
}
