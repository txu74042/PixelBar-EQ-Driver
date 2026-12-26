@echo off
setlocal
set ROOT=%~dp0..
dotnet exec "%ROOT%\src\PixelBar.Cli\bin\Debug\net10.0-windows\pixelbar.dll" %*
