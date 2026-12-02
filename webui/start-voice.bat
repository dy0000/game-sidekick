@echo off
chcp 65001 >nul
echo Starting Game Sidekick Always-On Background Voice & TTS Companion (No browser needed)...
where py >nul 2>&1
if %errorlevel%==0 (
  py -3 "%~dp0server.py" --port 6199 --voice-only
  goto :done
)
python --version >nul 2>&1
if %errorlevel%==0 (
  python "%~dp0server.py" --port 6199 --voice-only
  goto :done
)
echo [错误] 未检测到 Python 3，请先从 https://www.python.org/downloads/ 安装 Python 3。
:done
pause
