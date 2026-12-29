# Builds the release zips from a clean copy of the repository, so files that exist only on this
# PC and are ignored by git (the LDAC engine, the Realtek firmware) cannot end up in a package.
#
#   powershell -File release.ps1                  release zips of HEAD
#   powershell -File release.ps1 -Ref v1.2.3      of a tag or commit
#   powershell -File release.ps1 -ArmOnly         the phone package only
#
# Output: release\<App>-<version>\<App>_<version>_ARM.zip (the app and its ARM dependencies) and
# <App>_<version>_x64.zip (the PC installer folder). Signing uses <App>_Dev.pfx from this folder.
param([string]$Ref = 'HEAD', [switch]$ArmOnly)
$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
$app = [IO.Path]::GetFileNameWithoutExtension((Get-ChildItem $repo -Filter *.csproj | Select-Object -First 1).Name)
$msbuild = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe'
$commit = git -C $repo rev-parse --short $Ref
$tree = Join-Path $repo "release\tree-$commit"
if (Test-Path $tree) { git -C $repo worktree remove --force $tree }
git -C $repo worktree add --detach $tree $Ref | Out-Null
try {
    $version = ([xml](Get-Content (Join-Path $tree 'Package.appxmanifest'))).Package.Identity.Version
    $out = Join-Path $repo "release\$app-$version"
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    New-Item -ItemType Directory $out | Out-Null
    Copy-Item (Join-Path $repo "${app}_Dev.pfx") $tree    # signing key: not in git, never published
    $proj = Join-Path $tree "$app.csproj"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    foreach ($platform in @('ARM') + $(if ($ArmOnly) { @() } else { @('x64') })) {
        & $msbuild $proj /t:Restore "/p:Configuration=Release;Platform=$platform" /v:minimal /nologo | Out-Null
        & $msbuild $proj "/p:Configuration=Release;Platform=$platform;AppxPackageDir=$tree\AppPackages\" /v:minimal /nologo |
            Select-String ' error ' | ForEach-Object { Write-Host $_.Line }
        if ($LASTEXITCODE -ne 0) { throw "$platform build failed" }
        $pkg = Join-Path $tree "AppPackages\${app}_${version}_${platform}_Test"
        $appx = Join-Path $pkg "${app}_${version}_${platform}.appx"

        # refuse to make a zip of a package that carries the engine or the firmware
        $z = [IO.Compression.ZipFile]::OpenRead($appx)
        $bad = $z.Entries | Where-Object { $_.FullName -match 'ldaccast_phone|rtl8761' } | ForEach-Object FullName
        $z.Dispose()
        if ($bad) { throw "$appx contains $($bad -join ', ')" }

        $zip = Join-Path $out "${app}_${version}_${platform}.zip"
        if ($platform -eq 'ARM') {
            # the appx and the ARM dependencies only, as Dependencies\arm\
            $stage = Join-Path $tree 'zip-arm'
            New-Item -ItemType Directory (Join-Path $stage 'Dependencies\arm') -Force | Out-Null
            Copy-Item $appx $stage
            Copy-Item (Join-Path $pkg 'Dependencies\arm\*.appx') (Join-Path $stage 'Dependencies\arm')
            Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
        } else {
            # the installer folder, with only the x64 dependencies
            Get-ChildItem (Join-Path $pkg 'Dependencies') -Directory | Where-Object { $_.Name -ne 'x64' } |
                Remove-Item -Recurse -Force
            Get-ChildItem $pkg | Where-Object { $_.Name -notlike '*.appxsym' } |
                Compress-Archive -DestinationPath $zip
        }
        Write-Host "OK $zip ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB), no LDAC engine or firmware"
    }
} finally {
    git -C $repo worktree remove --force $tree
}
