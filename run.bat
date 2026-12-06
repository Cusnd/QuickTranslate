@echo off
if not exist "%~dp0dist\QuickTranslate.exe" (
  echo Run build.bat first. 1>&2
  exit /b 1
)
start "" "%~dp0dist\QuickTranslate.exe"
