@echo off
setlocal
set VC=C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Tools\MSVC\14.44.35207
set SDKLIB=C:\Program Files (x86)\Windows Kits\10\Lib\10.0.15063.0\um\arm
cd /d "%~dp0"
"%VC%\bin\Hostx64\arm\cl.exe" /nologo /c /O1 /GS- /W3 regshim.c || exit /b 1
"%VC%\bin\Hostx64\arm\link.exe" /nologo /DLL /NOENTRY /NODEFAULTLIB /APPCONTAINER /MACHINE:ARM /OUT:..\regshim.dll /EXPORT:ShimSetMachineValue /EXPORT:ShimFileMissing /EXPORT:ShimMachineKeyMissing /EXPORT:ShimEnumMachineValue /EXPORT:ShimEnumMachineSubKey /EXPORT:ShimApplyDeviceFormat regshim.obj "%SDKLIB%\OneCore.Lib" || exit /b 1
"%VC%\bin\Hostx64\arm\dumpbin.exe" /nologo /imports /exports ..\regshim.dll | findstr /i "dll Shim Reg GetFile GetLast CoCreate"

rem LDAC through a USB Bluetooth adapter: the engine is built in LdacCast-Desktop (build_phone.cmd).
rem The adapter's Realtek firmware comes from this PC's driver package, via LdacCast-Desktop's first
rem run; both stay out of git (see .gitignore).
set LDACCAST=%~dp0..\..\LdacCast-Desktop
call "%LDACCAST%\build_phone.cmd" || exit /b 1
copy /y "%LDACCAST%\build-phone\ldaccast_phone.dll" "%~dp0..\ldaccast_phone.dll" >nul || exit /b 1
if not exist "%~dp0..\LdacCast" mkdir "%~dp0..\LdacCast"
if exist "%APPDATA%\LdacCast\firmware\rtl8761bu_fw" (
    copy /y "%APPDATA%\LdacCast\firmware\rtl8761bu_fw" "%~dp0..\LdacCast\rtl8761bu_fw" >nul
) else (
    echo No Realtek firmware in %APPDATA%\LdacCast\firmware: run LdacCast-Desktop once with the adapter.
)
