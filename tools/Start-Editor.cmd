@echo off
setlocal
set "editor=%~dp0..\artifacts\local\Graph.Editor.Wpf.dll"
if not exist "%editor%" (
    echo Editor build not found. From the repository root run:
    echo pwsh -File .\tools\build-local.ps1 -Editor
    pause
    exit /b 1
)
set "graph=%~f1"
if not defined graph set "graph=%~dp0..\examples\truss.json"
dotnet "%editor%" "%graph%"
if errorlevel 1 (
    pause
    exit /b 1
)
