@echo off
:: Mock AI CLI for AiSessionManager tests.
:: Reads lines from stdin and echoes them to stdout.
:: Exits when stdin closes (EOF) or receives "exit" command.
:loop
set "line="
set /p "line="
if errorlevel 1 goto :eof
if "%line%"=="exit" goto :eof
echo echo: %line%
goto :loop
