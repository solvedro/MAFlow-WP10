@echo off
setlocal
set VC=C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Tools\MSVC\14.44.35207
set SDKLIB=C:\Program Files (x86)\Windows Kits\10\Lib\10.0.15063.0\um\arm
cd /d "%~dp0"
"%VC%\bin\Hostx64\arm\cl.exe" /nologo /c /O1 /GS- /W3 regshim.c || exit /b 1
"%VC%\bin\Hostx64\arm\link.exe" /nologo /DLL /NOENTRY /NODEFAULTLIB /APPCONTAINER /MACHINE:ARM /OUT:regshim.dll /EXPORT:ShimSetMachineValue /EXPORT:ShimFileMissing /EXPORT:ShimMachineKeyMissing /EXPORT:ShimEnumMachineValue /EXPORT:ShimApplyDeviceFormat regshim.obj "%SDKLIB%\OneCore.Lib" || exit /b 1
"%VC%\bin\Hostx64\arm\dumpbin.exe" /nologo /imports /exports regshim.dll | findstr /i "dll Shim Reg GetFile GetLast CoCreate"
