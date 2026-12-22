@echo off
setlocal
rem Usage: deploy.cmd [ip] [pin]   (no args = USB / IP-over-USB on 127.0.0.1)
rem Updates the installed app in place so saved settings survive; falls back to a
rem fresh install when the app is not on the device yet.
set WINAPPDEPLOY="C:\Program Files (x86)\Windows Kits\10\bin\10.0.15063.0\x86\WinAppDeployCmd.exe"
set APPX="%~dp0AppPackages\MAFlow_1.1.27.0_ARM_Test\MAFlow_1.1.27.0_ARM.appx"
set DEPS="%~dp0AppPackages\MAFlow_1.1.27.0_ARM_Test\Dependencies\arm\Microsoft.NET.Native.Framework.1.7.appx" "%~dp0AppPackages\MAFlow_1.1.27.0_ARM_Test\Dependencies\arm\Microsoft.NET.Native.Runtime.1.7.appx" "%~dp0AppPackages\MAFlow_1.1.27.0_ARM_Test\Dependencies\arm\Microsoft.VCLibs.ARM.14.00.appx"

set TARGET=-ip 127.0.0.1
if not "%~1"=="" set TARGET=-ip %~1
if not "%~2"=="" set TARGET=%TARGET% -pin %~2

rem WinAppDeployCmd exits 0 even when it fails, so detect failure from its output.
set LOG="%TEMP%\maflow_deploy.log"

%WINAPPDEPLOY% update -file %APPX% %TARGET% > %LOG% 2>&1
type %LOG%
findstr /c:"0x8" %LOG% >nul || exit /b 0

echo Update failed; trying a fresh install...
%WINAPPDEPLOY% install -file %APPX% -dependency %DEPS% %TARGET% > %LOG% 2>&1
type %LOG%
findstr /c:"0x8" %LOG% >nul || exit /b 0

echo Deploy failed.
exit /b 1
