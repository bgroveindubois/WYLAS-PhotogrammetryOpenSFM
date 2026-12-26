@echo off
setlocal
echo Create and process 12 fictional images on this PC. Use a fresh C:\WYFlights\Lesson01.
echo This check uses the default build locations in COURSE.md.
choice /M "Run the classroom exercise"
if errorlevel 2 exit /b 0
if not errorlevel 1 exit /b 1
pwsh.exe -NoProfile -File "%~dp0tools\course\synthetic\New-CourseFlight.ps1" -AppRoot "C:\WYPhoto\app" -OutputDirectory "C:\WYFlights\Lesson01" -ThroughStep 3
if errorlevel 1 (
    echo Exercise stopped. Keep your existing files and see COURSE.md.
    pause
    exit /b 1
)
echo Open C:\WYFlights\Lesson01\SyntheticCourse.pwylas to review. Keep the whole lesson folder.
pause
exit /b 0
