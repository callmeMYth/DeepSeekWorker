@echo off
chcp 65001 >nul
echo Starting Stardew Valley AI Farmhand client (shared Mods with host, DeepSeekWorker activated)...
set DEEPSEEK_AI_WORKER=1
cd /d "E:\Steam\steamapps\common\Stardew Valley"
start "" "E:\Steam\steamapps\common\Stardew Valley\StardewModdingAPI.exe"
