@echo off
setlocal
rem 기본 엔진으로 합성하고 임시 WAV 경로를 반환한다.
set "engine=%~dp0..\publish\full\DK-TTS-Engine.exe"
if not "%~1"=="" set "engine=%~1"
if not exist "%engine%" exit /b 2
"%engine%" --mode render --text "123" --return-path
exit /b %errorlevel%
