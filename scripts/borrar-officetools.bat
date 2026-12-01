@echo off
rem Borra el proyecto OfficeTools y sus tests (retirados).
rmdir /s /q "%~dp0..\OfficeTools"
rmdir /s /q "%~dp0..\OfficeTools.Tests"
