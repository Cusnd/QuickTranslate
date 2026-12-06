@echo off
setlocal
pushd "%~dp0" || exit /b 1
powershell -NoProfile -Command "$ErrorActionPreference = 'Stop'; $exe = Join-Path (Get-Location).Path 'dist\QuickTranslate.exe'; Get-Process -Name QuickTranslate -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | ForEach-Object { Stop-Process -InputObject $_ -Force; $_.WaitForExit() }; exit 0"
if errorlevel 1 goto done
dotnet publish src\QuickTranslate\QuickTranslate.csproj -c Release -o dist -p:QuickTranslatePortableRelease=true
:done
set "result=%errorlevel%"
popd
exit /b %result%
