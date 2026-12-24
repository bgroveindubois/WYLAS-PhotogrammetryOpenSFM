#requires -Version 7.3
# Build the private worker on this computer. Keep the entire work directory outside Git.
[CmdletBinding(DefaultParameterSetName='Cached')]
param(
    [Parameter(Mandatory)][string]$Work,
    [Parameter(Mandatory,ParameterSetName='Cached')][string]$Micromamba,
    [Parameter(Mandatory,ParameterSetName='Cached')][string]$Archives,
    [Parameter(Mandatory,ParameterSetName='Online')][switch]$Download,
    [ValidateRange(1,8)][int]$Threads=2
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$root=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Work)
$engine=Join-Path $root 'app/runtime/opensfm'
$prefix=Join-Path $engine 'runtime'
$research=Join-Path $PSScriptRoot '../photogrammetry/research'
$scratch=Join-Path $root 'native'
$commit='dfa8f1cd692161831f3649f1d17700534ca8c951'
$cl='2a608428f725cad7903ef55e1ce5b995895838f5'
$name="OpenSfM-$commit"
$wheel='opensfm-0.5.2-cp310-cp310-win_amd64.whl'
function Assert-Digest($File,$Expected) {
    if ((Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash -ne $Expected) {
        throw "Unexpected input digest for $(Split-Path $File -Leaf)."
    }
}
function Expand-Input($Archive,$Destination) {
    & tar.exe -xzf $Archive -C $Destination
    if ($LASTEXITCODE) { throw "Cannot unpack $Archive." }
}
function Update-NativeSource($Patch) {
    & git -C $source -c core.autocrlf=false apply --no-index --whitespace=nowarn (Resolve-Path -LiteralPath $Patch).Path
    if ($LASTEXITCODE) { throw "Patch did not apply cleanly: $Patch." }
}
function Build-Variant($Target) {
    & $mamba --no-rc run --prefix $prefix $pwsh -NoProfile -File "$PSScriptRoot/Compile-PhotoWheel.ps1" -Source $source -Headers $headers -Work $scratch -Output $Target -Threads $Threads | Out-Host
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath "$Target/$wheel")) {
        throw "Could not build $Target. Check the Visual Studio 2022 x64 toolchain and SDK."
    }
    (Get-FileHash -LiteralPath "$Target/$wheel").Hash.ToLowerInvariant()
}
function Expand-Variant($Folder,$Destination) {
    [IO.Compression.ZipFile]::ExtractToDirectory("$Folder/$wheel",$Destination)
}
if ($root.Length -gt 65 -or $root -notmatch '^[A-Za-z]:[\\/][a-zA-Z0-9_./\\-]+$') {
    throw 'Use a short local Windows path without spaces, such as D:\WYPhoto.'
}
if (!(Test-Path -LiteralPath "$prefix/python.exe")) { throw 'Run Install-PhotoDependencies.ps1 for this build first.' }
if (Test-Path -LiteralPath $scratch) { throw 'This native build folder is already in use. Choose a new work folder.' }
foreach ($path in 'built-compat','determinism-v2','experiments','compat-src','runtime/Lib/site-packages/opensfm') {
    if (Test-Path -LiteralPath (Join-Path $engine $path)) { throw "An engine component already exists: $path." }
}
Assert-Digest "$prefix/python.exe" '8d66e60a031f65b88158b2c25a3b7cf2c0b4b160488be75c89f45fee28d10189'
$pwsh=(Get-Process -Id $PID).Path
$null=New-Item -ItemType Directory -Path $scratch
if ($Download) {
    $Archives=Join-Path $scratch 'inputs'
    $null=New-Item -ItemType Directory -Path $Archives
    $Micromamba=Join-Path $root 'cache/micromamba.exe'
    Invoke-WebRequest "https://codeload.github.com/OpenSfM/OpenSfM/tar.gz/$commit" -OutFile "$Archives/opensfm-v1.0.tar.gz"
    Invoke-WebRequest "https://codeload.github.com/KhronosGroup/OpenCL-CLHPP/tar.gz/$cl" -OutFile "$Archives/opencl-clhpp-v2025.07.22.tar.gz"
    Invoke-WebRequest 'https://cdn.proj.org/us_noaa_g2018u0.tif' -OutFile "$Archives/us_noaa_g2018u0.tif"
}
$mamba=(Resolve-Path -LiteralPath $Micromamba).Path
Assert-Digest $mamba '56e3a55be1d8858f51ec9902bbc0825d7a18dc43c8558cd8d8b4e1f3d9af7bb4'
$archives=(Resolve-Path -LiteralPath $Archives).Path
$grid="$archives/us_noaa_g2018u0.tif"
Assert-Digest $grid 'fa9a407ac7ee3f5a3694008e4bcd09ce9cc250452f0c3b11700a4960340abce2'
Assert-Digest "$archives/opensfm-v1.0.tar.gz" '16774d149fbce5538ccb074b969622c124f94fcca82053fbc3fe3395585e9b1d'
Assert-Digest "$archives/opencl-clhpp-v2025.07.22.tar.gz" '45e578d655c2a12c67c84c93820f4e3de6652c1133409acb06ef7ba5aa382657'
$source=Join-Path $scratch $name
$headers=Join-Path $scratch "OpenCL-CLHPP-$cl"
$stock=Join-Path $engine 'built-compat'
$canonical=Join-Path $engine 'determinism-v2/bootstrap-order'
$locked=Join-Path $engine 'experiments/exact-camera-position'
$saved=@{}
foreach ($key in 'TEMP','TMP','MAMBA_ROOT_PREFIX','GIT_CEILING_DIRECTORIES') {
    $saved[$key]=[Environment]::GetEnvironmentVariable($key)
}
try {
    $env:TEMP=$env:TMP=$scratch
    $env:MAMBA_ROOT_PREFIX=Join-Path $scratch 'mamba'
    $env:GIT_CEILING_DIRECTORIES=$scratch
    Expand-Input "$archives/opensfm-v1.0.tar.gz" $scratch
    Expand-Input "$archives/opencl-clhpp-v2025.07.22.tar.gz" $scratch
    Assert-Digest "$source/bin/opensfm_main.py" 'ca96fd8883d7ace146c021cb6016699532071fa27c029f20657fccad3e146575'
    Update-NativeSource "$PSScriptRoot/1385c06d58d7834c13be0e57be03dc49bdc79d46.patch"
    Update-NativeSource "$PSScriptRoot/63569e7bc6849927b839393fd444dcacc15bbb69.patch"
    $dense="$source/opensfm/src/lib/dense"
    foreach ($item in 'svo_opencl_kernels.h','depthmap_bind.h','src/svo_opencl.cc') {
        $path=Join-Path $dense $item
        [IO.File]::WriteAllText($path, [IO.File]::ReadAllText($path).Replace("`r`n","`n"))
    }
    Assert-Digest "$dense/svo_opencl_kernels.h" 'fbfacdccf215364137022b647d8c2afa2e5fec96d535c8276a30f208f74e6c78'
    Assert-Digest "$dense/depthmap_bind.h" '2144918289224695d1225e9511cac5355fc3e5608e50e3b6ea3fdea6048bbc8b'
    Assert-Digest "$dense/src/svo_opencl.cc" 'c67ee030ed4784aad6027c2f352a69882576acfa68998d84277510e7dfa04e62'
    foreach ($d in "$engine/compat-src/$name/bin","$canonical/$name/bin") {
        $null=New-Item -ItemType Directory -Path $d
        Copy-Item -LiteralPath "$source/bin/opensfm_main.py" -Destination $d
    }
    Copy-Item -LiteralPath "$source/LICENSE" -Destination "$engine/OpenSfM-LICENSE.txt"
    $proj="$prefix/Library/share/proj/us_noaa_g2018u0.tif"
    if (Test-Path -LiteralPath $proj) { Assert-Digest $proj (Get-FileHash $grid).Hash }
    else { Copy-Item -LiteralPath $grid -Destination $proj }
    $baseHash=Build-Variant $stock
    & "$prefix/python.exe" -I -B -m pip --isolated --disable-pip-version-check install --no-cache-dir --no-deps --no-compile --no-index "$stock/$wheel"
    if ($LASTEXITCODE) { throw 'Failed to install the locally compiled base wheel.' }
    $sfm="$source/opensfm/src/lib/sfm/src"
    # These three source pins are over LF content, independent of Git for Windows settings.
    foreach ($item in 'ba_helpers.cc','reconstruction_grower.cc','retriangulation.cc') {
        $path=Join-Path $sfm $item
        [IO.File]::WriteAllText($path, [IO.File]::ReadAllText($path).Replace("`r`n","`n"))
    }
    foreach ($file in 'repeat-candidate-native','canonical-bundle-order','canonical-bootstrap-order') {
        Update-NativeSource "$research/$file.patch"
    }
    Assert-Digest "$sfm/reconstruction_grower.cc" '2f81234a20fd15cce476b73dbb53df4692b44162d9cb842d8b27f00138920387'
    Assert-Digest "$sfm/retriangulation.cc" '1b09c1ac73630793a642e6bc56f72daef61d57c9bacb8ac421fcdfe94730a031'
    Assert-Digest "$sfm/ba_helpers.cc" '0f310624b95529324a9f93f4a96fe0700cc40b9767754aebec0b4eacd5f24e4f'
    $canonicalHash=Build-Variant "$canonical/wheels"
    Expand-Variant "$canonical/wheels" "$canonical/package"
    Update-NativeSource "$research/exact-camera-centres.patch"
    Assert-Digest "$sfm/ba_helpers.cc" '94a2cad5b3ffd74f1723d8dc2213d1c0ce32ad223bc283d0c5cef342281a512c'
    $lockHash=Build-Variant $locked
    Expand-Variant $locked "$locked/package"
    [ordered]@{
        source=$commit
        stock=$baseHash
        canonical=$canonicalHash
        locked=$lockHash
    } | ConvertTo-Json | Set-Content -LiteralPath "$engine/local-engine.json" -Encoding utf8NoBOM
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key,$saved[$key]) }
}
