@echo off
setlocal EnableExtensions
title Orcamento Pessoal - Testes
cd /d "%~dp0"

rem Runs the automated tests (tests\Api.Tests). The importer tests use a throwaway LocalDB database
rem (created and dropped by each test) and temporary files: the real database and iCloud Drive are never touched.
dotnet test "tests\Api.Tests\Api.Tests.csproj" --nologo
set "ERR=%ERRORLEVEL%"
echo.
if "%ERR%"=="0" (echo Testes OK.) else (echo [ERRO] Ha testes a falhar - veja as mensagens acima.)
if not defined NO_PAUSE pause
exit /b %ERR%
