@echo off
set "EXE=%~dp0src\AirCastWin.App\bin\x64\Debug\net8.0-windows10.0.22621.0\WinCast.exe"
if not exist "%EXE%" (
    echo Compilando WinCast...
    dotnet build "%~dp0src\AirCastWin.App\AirCastWin.App.csproj" -p:Platform=x64 -c Debug
)
start "" "%EXE%"
