@echo off
setlocal
set MSBUILD="C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
set PROJ="%~dp0MAFlow.csproj"

echo [1/2] Restoring NuGet packages...
%MSBUILD% %PROJ% /t:Restore /p:Configuration=Release;Platform=ARM /v:minimal
if errorlevel 1 exit /b 1

echo [2/2] Building Release^|ARM (.NET Native Appx)...
%MSBUILD% %PROJ% /p:Configuration=Release;Platform=ARM;AppxPackageDir="%~dp0AppPackages\\" /v:minimal
if errorlevel 1 exit /b 1

echo [DONE] Output in %~dp0AppPackages
