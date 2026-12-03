@echo off
rem Double-click wrapper for aec-loopback.ps1. See that file for options.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0aec-loopback.ps1" %*
