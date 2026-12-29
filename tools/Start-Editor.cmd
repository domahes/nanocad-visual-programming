@echo off
setlocal
set "editor=%~dp0..\artifacts\local\Graph.Editor.Wpf.dll"
set "example=%~dp0..\examples\truss.json"
if exist "%~dp0Graph.Editor.Wpf.dll" (
    set "editor=%~dp0Graph.Editor.Wpf.dll"
    set "example=%~dp0..\..\examples\truss.json"
    if exist "%~dp0examples\truss.json" set "example=%~dp0examples\truss.json"
)
if not exist "%editor%" (
    echo Editor build not found. From the repository root run:
    echo pwsh -File .\tools\build-local.ps1 -Editor
    pause
    exit /b 1
)
set "graph=%~f1"
if not defined graph if exist "%example%" set "graph=%example%"
if defined graph (
    dotnet "%editor%" "%graph%"
) else (
    dotnet "%editor%"
)
if errorlevel 1 (
    pause
    exit /b 1
)
