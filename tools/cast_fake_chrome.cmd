@echo off
rem Stands in for chrome.exe in the tests: runs the fake DevTools server with the same arguments.
"%FAKE_CHROME_PY%" "%~dp0cast_fake_chrome.py" %*
