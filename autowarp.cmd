@echo off
setlocal
where node >nul 2>&1
if errorlevel 1 (
  echo autowarp: Node.js 18+ nao encontrado no PATH. Instale em https://nodejs.org
  exit /b 1
)
node "%~dp0autowarp.mjs" %*
exit /b %ERRORLEVEL%
