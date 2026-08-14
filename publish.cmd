@echo off
chcp 65001 >nul
setlocal enabledelayedexpansion
cd /d "%~dp0"

rem ============================================================
rem  打包给测试机用。在装了 .NET 8 SDK 的开发机上跑。
rem
rem    publish.cmd            自包含文件夹（默认，最稳，对方无需装任何东西）
rem    publish.cmd single     自包含单文件（一个 exe，方便传）
rem    publish.cmd light      依赖框架（包小，对方需装 .NET 8 桌面运行时）
rem
rem  产物：publish\<名字>-<时间戳>\ 以及同名 .zip
rem ============================================================

set MODE=%~1
if "%MODE%"=="" set MODE=full

set PROJ=src\InkAnnotator.App\InkAnnotator.App.csproj
set RID=win-x64

for /f %%i in ('powershell -NoProfile -Command "Get-Date -Format yyyyMMdd-HHmm"') do set STAMP=%%i

if /i "%MODE%"=="full" (
    set NAME=InkAnnotator-%RID%-%STAMP%
    set ARGS=--self-contained true -p:PublishSingleFile=false -p:PublishReadyToRun=true
) else if /i "%MODE%"=="single" (
    set NAME=InkAnnotator-single-%STAMP%
    set ARGS=--self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
) else if /i "%MODE%"=="light" (
    set NAME=InkAnnotator-light-%STAMP%
    set ARGS=--self-contained false
) else (
    echo 未知参数 %MODE%，可用：full / single / light
    exit /b 1
)

set OUT=publish\%NAME%

echo.
echo === 模式 %MODE% -^> %OUT%
echo.

rem 别用 dotnet clean，bin/obj 里的旧 RID 产物会混进来
if exist "%OUT%" rmdir /s /q "%OUT%"

dotnet publish "%PROJ%" -c Release -r %RID% %ARGS% -o "%OUT%"
if errorlevel 1 (
    echo.
    echo === 发布失败
    exit /b 1
)

if exist "RUN-ME-FIRST.txt" copy /y "RUN-ME-FIRST.txt" "%OUT%\" >nul

powershell -NoProfile -Command "Compress-Archive -Path '%OUT%\*' -DestinationPath '%OUT%.zip' -Force"

echo.
echo === 完成
echo     文件夹  %OUT%
echo     压缩包  %OUT%.zip
echo.
dir /b "%OUT%\InkAnnotator.App.exe"
endlocal
