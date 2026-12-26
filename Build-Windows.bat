@echo off
setlocal
echo WYLAS Photogrammetry - Windows x64 local build
echo Read COURSE.md and the dependency notices before starting.
echo This downloads third-party dependencies and builds in C:\WYPhoto.
echo Requires Git, .NET 10 SDK, Visual Studio 2022 C++ tools, Windows SDK and OpenCL
where.exe pwsh.exe >nul 2>nul
if errorlevel 1 (
    echo Install PowerShell 7.3 or newer and reopen this folder.
    goto failed
)
if exist "C:\WYPhoto" (
    echo C:\WYPhoto already exists. Use the manual setup with a new work folder.
    goto failed
)
choice /M "Download dependencies and build on this computer"
if errorlevel 2 exit /b 0
if errorlevel 1 goto build
exit /b 1
:build
pwsh.exe -NoProfile -File "%~dp0Setup.ps1" -Work "C:\WYPhoto" -Download -LocalPortable
if errorlevel 1 goto failed
if not exist "C:\WYPhoto\portable\WYLAS-PhotogrammetryOpenSFM\Wylas.Photogrammetry.exe" goto failed
echo Ready. Open C:\WYPhoto\portable\WYLAS-PhotogrammetryOpenSFM\Wylas.Photogrammetry.exe
echo Keep the whole application folder together.
pause
exit /b 0
:failed
echo Setup stopped. See COURSE.md and the messages above.
pause
exit /b 1
