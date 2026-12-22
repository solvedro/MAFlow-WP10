@echo off
setlocal
set MSBUILD="C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
set PROJ="%~dp0MAFlow.csproj"

%MSBUILD% %PROJ% /t:Restore /p:Configuration=Debug;Platform=x64 /v:minimal
if errorlevel 1 exit /b 1

%MSBUILD% %PROJ% /p:Configuration=Debug;Platform=x64 /v:minimal
if errorlevel 1 exit /b 1
