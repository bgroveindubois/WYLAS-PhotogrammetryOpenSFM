#requires -Version 7.3
<#
.SYNOPSIS
Compile the Windows course app against this computer's locally built engine.
.DESCRIPTION
Wheel bytes depend on the compiler and build location. Record their actual
fingerprints in a private source copy, preserving all runtime checks and Git files.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Work,
      [switch]$LocalPortable)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").ProviderPath
$root = (Resolve-Path -LiteralPath $Work).ProviderPath
$app = Join-Path $root 'app'
$engine = Join-Path $app 'runtime/opensfm'
$evidence = Get-Content -LiteralPath "$engine/local-engine.json" -Raw | ConvertFrom-Json
if ($evidence.source -cne 'dfa8f1cd692161831f3649f1d17700534ca8c951') { throw 'Engine source revision mismatch.' }
if (!(Test-Path -LiteralPath "$repo/COURSE.md") -or (Test-Path -LiteralPath "$repo/apps/studio")) {
    throw 'Use a standalone course checkout for the course build.'
}
$wheel = 'opensfm-0.5.2-cp310-cp310-win_amd64.whl'
$records = [ordered]@{
    WheelSha256 = @('built-compat', $evidence.stock)
    CanonicalTrialWheelSha256 = @('determinism-v2/bootstrap-order/wheels', $evidence.canonical)
    TrialLockWheelSha256 = @('experiments/exact-camera-position', $evidence.locked)
}
foreach ($inputSet in $records.Values) {
    if ($inputSet[1] -cnotmatch '^[0-9a-f]{64}$' -or
        (Get-FileHash -LiteralPath "$engine/$($inputSet[0])/$wheel").Hash -ne $inputSet[1]) {
        throw "Local wheel differs from its build receipt in $($inputSet[0]). Compile again in a new workspace."
    }
}
$build = Join-Path $root ('managed-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $build
foreach ($folder in 'apps/photogrammetry','core/Wylas.Gnss.Core','shared_gui') {
    $base = Join-Path $repo $folder
    foreach ($file in Get-ChildItem -LiteralPath $base -File -Recurse) {
        $rel = [IO.Path]::GetRelativePath($repo, $file.FullName)
        if ($rel -match '(^|[/\\])(bin|obj|\.vs|\.git)([/\\]|$)' -or $file.Extension -notin '.csproj','.cs','.py','.ico') { continue }
        $out = Join-Path $build $rel
        $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $out))
        [IO.File]::Copy($file.FullName, $out)
    }
}
$worker = Join-Path $build 'core/Wylas.Gnss.Core/Photogrammetry'
foreach ($constant in $records.Keys) {
    $file = if ($constant -eq 'TrialLockWheelSha256') { 'OpenSfmInitialWorker.ExactCameraPosition.cs' } else { 'OpenSfmInitialWorker.cs' }
    $inputFile = Join-Path $worker $file
    $source = [IO.File]::ReadAllText($inputFile)
    $pattern = [regex]('(?<=const string ' + $constant + ' = ")[0-9a-f]{64}(?=";)')
    if ($pattern.Matches($source).Count -ne 1) { throw "The declaration for $constant has changed." }
    [IO.File]::WriteAllText($inputFile, $pattern.Replace($source, $records[$constant][1]))
}
$project = Join-Path $build 'apps/photogrammetry/Wylas.Photogrammetry.csproj'
$destination = if ($LocalPortable) { Join-Path $root 'portable/WYLAS-PhotogrammetryOpenSFM' } else { $app }
if ($LocalPortable -and (Test-Path -LiteralPath $destination)) { throw 'The portable folder already exists. Keep earlier builds in their own workspace.' }
$mode = if ($LocalPortable) { @('-r','win-x64','--self-contained','true') } else { @('--self-contained','false') }
& dotnet publish $project -c Release @mode --output $destination -p:Version=1.0.6-course.1 -p:DebugType=None -p:DebugSymbols=false -p:NuGetAudit=false -p:RestoreIgnoreFailedSources=true -p:UseSharedCompilation=false --disable-build-servers -m:1
if ($LASTEXITCODE -or !(Test-Path -LiteralPath "$destination/Wylas.Photogrammetry.exe")) { throw 'Windows application compilation failed.' }
Copy-Item -LiteralPath "$repo/LICENSE","$repo/COURSE.md","$repo/THIRD_PARTY.md" -Destination $destination -Force
if ($LocalPortable) {
    $to = Join-Path $destination 'runtime/opensfm'
    $null = [IO.Directory]::CreateDirectory($to)
    function Copy-Part([string]$Relative,[scriptblock]$Select = { $true }) {
        $base = Join-Path $engine $Relative
        if (!(Test-Path -LiteralPath $base -PathType Container)) { return }
        foreach ($f in Get-ChildItem -LiteralPath $base -File -Recurse -Force) {
            $path = [IO.Path]::GetRelativePath($engine,$f.FullName).Replace('\','/')
            if ($path -match '(^|/)(__pycache__|\.git)(/|$)|\.pdb$|\.pyc$|/direct_url\.json$' -or !(& $Select $f)) { continue }
            if ($f.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Expected a plain runtime file: $path" }
            $target = Join-Path $to $path
            $null = [IO.Directory]::CreateDirectory((Split-Path $target -Parent))
            [IO.File]::Copy($f.FullName,$target)
        }
    }
    foreach ($part in 'built-compat','compat-src','determinism-v2','experiments','runtime/DLLs',
           'runtime/Lib','runtime/fonts','runtime/Library/etc','runtime/Library/ssl','runtime/Library/share/gdal',
           'runtime/Library/share/proj','runtime/Library/share/fontconfig','runtime/Library/share/licenses',
           'runtime/Library/lib/gdalplugins') { Copy-Part $part }
    Copy-Part 'runtime/Library/bin' {
        param($file)
        $file.DirectoryName -eq (Join-Path $engine 'runtime/Library/bin') -and
            ($file.Extension -eq '.dll' -or $file.Name -in 'projinfo.exe','gdaltransform.exe','gdalsrsinfo.exe','gdalinfo.exe','ogrinfo.exe','ogr2ogr.exe')
    }
    foreach ($f in Get-ChildItem -LiteralPath "$engine/runtime" -File) {
        if ($f.Extension -eq '.dll' -or $f.Name -in 'python.exe','LICENSE_PYTHON.txt') {
            [IO.File]::Copy($f.FullName, (Join-Path $to "runtime/$($f.Name)"))
        }
    }
    Copy-Item -LiteralPath "$engine/local-engine.json","$engine/OpenSfM-LICENSE.txt" -Destination $to
    if (Test-Path -LiteralPath "$app/runtime/ncat") {
        Copy-Item -LiteralPath "$app/runtime/ncat" -Destination "$destination/runtime/ncat" -Recurse
    }
    Set-Content -LiteralPath "$destination/LOCAL-BUILD.txt" -Value 'Local course build. Keep this folder private. See THIRD_PARTY.md. Keep runtime beside the app.'
    Write-Host "Local Windows x64 portable folder at $destination. Test a relocated copy before field use."
} else {
    Write-Host "Private build at $app. Keep the folder at this location. Run Test-CoursePhoto.ps1 before using it."
}
