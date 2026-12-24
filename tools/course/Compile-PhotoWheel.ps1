#requires -Version 7.3
# Worker called within the locked environment, after compiler activation.
param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Headers,
      [Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][string]$Output,
      [ValidateRange(1,8)][int]$Threads=2)
$ErrorActionPreference = 'Stop'
if (!$env:CONDA_PREFIX -or !(Get-Command cl.exe -ErrorAction Ignore)) {
    throw 'Install Visual Studio 2022 Build Tools with the x64 C++ workload and Windows SDK before compiling.'
}
$prefix = $env:CONDA_PREFIX
$env:CMAKE_GENERATOR = 'Ninja'
$env:CMAKE_GENERATOR_PLATFORM = $null
$env:CMAKE_GENERATOR_TOOLSET = $null
$env:CMAKE_ARGS = $null
$env:CMAKE_BUILD_PARALLEL_LEVEL = "$Threads"
$env:OMP_NUM_THREADS = $env:OPENBLAS_NUM_THREADS = $env:MKL_NUM_THREADS = '1'
$env:PYTHONNOUSERSITE = '1'
$env:PIP_NO_INDEX = '1'
$env:PROJ_NETWORK = 'OFF'
$opts = @("-Cbuild-dir=$Work/ninja", '-Ccmake.define.OPENSFM_BUILD_TESTS=OFF',
    '-Ccmake.define.CMAKE_MSVC_DEBUG_INFORMATION_FORMAT=Embedded',
    '-Ccmake.define.CMAKE_C_FLAGS_DEBUG=/Z7 /Od /RTC1',
    '-Ccmake.define.CMAKE_CXX_FLAGS_DEBUG=/Z7 /Od /RTC1',
    "-Ccmake.define.FETCHCONTENT_SOURCE_DIR_OPENCLHEADERSCPP=$Headers",
    "-Ccmake.define.CMAKE_PREFIX_PATH=$prefix/Library",
    "-Ccmake.define.LASZIP_INCLUDE_DIR=$prefix/Library/include/laszip",
    "-Ccmake.define.LASZIP_LIBRARY=$prefix/Library/lib/laszip3.lib")
& "$prefix/python.exe" -I -B -m pip --isolated --disable-pip-version-check --no-cache-dir wheel --no-index --no-deps --no-build-isolation --wheel-dir $Output @opts $Source
if ($LASTEXITCODE -ne 0) { throw "Native wheel failed with exit code $LASTEXITCODE." }
