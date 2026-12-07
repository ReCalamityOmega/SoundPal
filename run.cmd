@echo off
setlocal
set DOTNET_ROOT=D:\Tools\dotnet
set PATH=D:\Tools\dotnet;%PATH%
start "" "%~dp0src\SoundPal.App\bin\Debug\net8.0-windows\SoundPal.exe"
