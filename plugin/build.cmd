@echo off
setlocal
call "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat" >nul
pushd "%~dp0"
if not exist build mkdir build
cl /nologo /LD /EHsc /std:c++17 /W3 /I "C:\Projects\deps\scs-sdk\include" safarbus_plugin.cpp /Fobuild\ /Fe:build\safarbus_plugin.dll
if errorlevel 1 (
  echo BUILD FAILED
  popd
  exit /b 1
)
echo BUILD OK
dumpbin /exports build\safarbus_plugin.dll | findstr /i scs_
popd
