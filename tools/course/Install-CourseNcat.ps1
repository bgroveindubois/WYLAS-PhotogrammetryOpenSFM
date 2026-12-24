#requires -Version 7.3
<#
.SYNOPSIS
Builds the optional offline NCAT worker on the Windows user's own machine.
.DESCRIPTION
Supply a locally installed Windows x64 Temurin JDK 21.0.13.1+2 via JAVA_HOME or -JavaHome.
Supply the upstream NOAA source ZIP via -SourceZip or explicitly request -DownloadSource.
Use a new local destination. Keep generated binaries on this machine. To enable the worker
outside the portable folder, set WYLAS_NCAT_DIRECTORY to the printed path before starting Studio.
.EXAMPLE
./Install-CourseNcat.ps1 -JavaHome $env:JAVA_HOME -SourceZip ./ncat-source.zip -OutputDirectory ./runtime/ncat
#>
[CmdletBinding(DefaultParameterSetName = 'Local')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Local')] [string] $SourceZip,
    [Parameter(Mandatory, ParameterSetName = 'Download')] [switch] $DownloadSource,
    [string] $JavaHome = $env:JAVA_HOME,
    [Parameter(Mandatory)] [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This course worker build is verified on Windows x64 only.' }
$revision = '77bcff1ce4a78fe06d0312102ada008aefcc2c62'
$sourceHash = '93b151308ae4a234ce2e80a101387e91715157afef5f5676349fec2119d9e609'
$workerHash = '75c7e3519a945ee6adf1ee7194ed06de0016891c7e7800ab9b4e653f0dd392af'
if ([string]::IsNullOrWhiteSpace($JavaHome)) { throw 'Specify the locally installed JDK root with -JavaHome or JAVA_HOME.' }
$jdk = (Resolve-Path -LiteralPath $JavaHome).ProviderPath
$release = Get-Content -LiteralPath (Join-Path $jdk 'release')
if ($release -notcontains 'IMAGE_TYPE="JDK"' -or $release -notcontains 'OS_ARCH="x86_64"' -or
    $release -notcontains 'IMPLEMENTOR_VERSION="Temurin-21.0.13.1+2"') {
    throw 'Use the Windows x64 Temurin 21.0.13.1+2 JDK to reproduce the verified worker. A JRE alone cannot compile it.'
}
foreach ($tool in 'javac', 'java', 'jar', 'jlink') {
    if (-not (Test-Path -LiteralPath (Join-Path $jdk "bin/$tool.exe") -PathType Leaf)) { throw "Missing JDK tool: $tool" }
}
foreach ($option in 'JAVA_TOOL_OPTIONS', 'JDK_JAVA_OPTIONS', '_JAVA_OPTIONS', 'JDK_JAVAC_OPTIONS', 'JDK_JAR_OPTIONS') {
    if ([Environment]::GetEnvironmentVariable($option)) { throw "Clear $option for this build before continuing." }
}
$destination = [IO.Path]::GetFullPath($OutputDirectory, $PWD.ProviderPath)
if (Test-Path -LiteralPath $destination) { throw "Select a new installation directory. Already exists: $destination" }
$parent = [IO.Path]::GetDirectoryName($destination)
[void][IO.Directory]::CreateDirectory($parent)
$work = [IO.Path]::Combine($parent, '.nc-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
try {
    $archive = Join-Path $work 'source.zip'
    if ($DownloadSource) {
        Invoke-WebRequest -Uri "https://codeload.github.com/noaa-ngs/ncat-lib/zip/$revision" -OutFile $archive
    } elseif ($SourceZip) {
        Copy-Item -LiteralPath $SourceZip -Destination $archive
    } else { throw 'Choose -SourceZip or explicitly request -DownloadSource.' }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $sourceHash) {
        throw 'The NOAA archive differs from the verified upstream source. No sources will be compiled.'
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $work
    $source = Join-Path $work "ncat-lib-$revision"
    $transform = Join-Path $source 'src/gov/noaa/ngs/transform'
    $files = (Get-ChildItem -LiteralPath $transform -File -Filter '*.java' | Sort-Object Name).FullName
    $classes = Join-Path $work 'classes'
    [void][IO.Directory]::CreateDirectory($classes)
    $bridge = Join-Path $PSScriptRoot 'ncat/NcatStatePlane.java'
    & "$jdk/bin/javac.exe" --release 17 -encoding UTF-8 -d $classes $files $bridge
    if ($LASTEXITCODE) { throw 'The local Java compiler could not build the NOAA projection modules and Studio bridge.' }
    $resources = Join-Path $classes 'gov/noaa/ngs/transform/resources'
    [void][IO.Directory]::CreateDirectory($resources)
    Get-ChildItem -LiteralPath (Join-Path $transform 'resources') -File -Filter '*.properties' | Copy-Item -Destination $resources
    & "$jdk/bin/java.exe" -cp $classes gov.noaa.ngs.transform.Util (Join-Path $resources 'nad83ZoneConstants') (Join-Path $resources 'nad27ZoneConstants')
    if ($LASTEXITCODE) { throw 'Generating NCAT projection constants failed.' }
    foreach ($name in 'nad83ZoneConstants.properties', 'nad27ZoneConstants.properties') {
        $path = Join-Path $resources $name
        $lines = [IO.File]::ReadAllLines($path, [Text.Encoding]::Latin1)
        if (-not $lines[0].StartsWith('#')) { throw "Missing generated header in $name" }
        $lines[0] = '# NOAA NCAT projection constants'
        [IO.File]::WriteAllLines($path, $lines, [Text.Encoding]::Latin1)
    }
    $stage = Join-Path $work 'ready'
    [void][IO.Directory]::CreateDirectory($stage)
    $worker = Join-Path $stage 'ncat-state-plane.jar'
    & "$jdk/bin/jar.exe" --create --date '2020-01-01T00:00:00Z' --file $worker --main-class NcatStatePlane -C $classes .
    if ($LASTEXITCODE -or (Get-FileHash -LiteralPath $worker -Algorithm SHA256).Hash -ne $workerHash) {
        throw 'This worker differs from the fingerprint required by Studio. The installation was not activated.'
    }
    $java = Join-Path $stage 'java'
    & "$jdk/bin/jlink.exe" --module-path (Join-Path $jdk 'jmods') --add-modules java.base,java.logging --output $java
    if ($LASTEXITCODE) { throw 'Building the local Java image failed.' }
    Copy-Item -LiteralPath (Join-Path $source 'license.txt') -Destination (Join-Path $stage 'NCAT-LICENSE.txt')
    if (Test-Path -LiteralPath "$jdk/NOTICE") { Copy-Item -LiteralPath "$jdk/NOTICE" -Destination $java }
    $exe = Join-Path $java 'bin/java.exe'
    $check = '-113.75 31' | & $exe -XX:ActiveProcessorCount=2 -jar $worker
    if ($LASTEXITCODE -or $check -cne ('213360.000000' + [char]9 + '0.000000')) { throw 'NCAT Arizona West origin verification failed.' }
    [ordered]@{
        schema = 1
        provider = 'NOAA NGS NCAT'
        source = "https://github.com/noaa-ngs/ncat-lib/tree/$revision"
        sourceRevision = $revision
        sourceArchiveSha256 = $sourceHash
        workerSha256 = $workerHash
        javaVersion = '21.0.13.1+2'
        javaExecutableSha256 = (Get-FileHash -LiteralPath $exe).Hash.ToLowerInvariant()
        localRuntimeModules = @('java.base','java.logging')
        inputCrs = 'EPSG:6318'
        supportedOutputCrs = @('EPSG:6408 (m)', 'EPSG:6409 (international ft)')
        zone = '0203'
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stage 'runtime-manifest.json') -Encoding utf8NoBOM
    [IO.Directory]::Move($stage, $destination)
    Write-Output "Offline NCAT ready for local use at $destination"
    Write-Output "Verified worker SHA-256 $workerHash"
}
finally {
    $resolved = (Resolve-Path -LiteralPath $work).ProviderPath
    if ([IO.Path]::GetDirectoryName($resolved) -eq $parent -and [IO.Path]::GetFileName($resolved) -match '^\.nc-[0-9a-f]{32}$' -and
        ((Get-Item -LiteralPath $resolved -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
