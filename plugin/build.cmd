@echo off
rem Builds dinput8.dll (32 bit) with the Visual Studio C++ tools. Run it from a folder where you can write.
call "%ProgramFiles%\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvarsall.bat" x86
cl /nologo /O2 /LD /MT limit.c /Fe:dinput8.dll /link /DEF:limit.def /MACHINE:X86 user32.lib
