# Game Sidekick 本机 Web 配置与控制台

纯 Python 标准库实现（零 `pip install`、零 Node 依赖、仅监听 `127.0.0.1`），双击 `start-webui.bat` 自动打开浏览器：

```bash
python webui/server.py --port 6199 --open
```

## 功能
1. **模型与密钥配置**：一键套用 DeepSeek / 硅基流动 / OpenAI / 本地 Ollama 模板，脱敏管理 `.env` API Key，支持「一键测试模型连通性」。
2. **搭子人格与可插拔记忆**：切换人格/目标/宵禁/浮窗，切换 `local_json / hybrid / http / none` 记忆后端，浏览和删除本地记忆条目。
3. **实时联机控制**：自动连接 `CoopBridge/v1`，网页实时查看在线 AI 帮手、暂停/恢复、热切权限、设预算、发建议和聊天。
4. **AI / MCP 一键接入**：自动生成当前机器的 `mcp.json` 一键复制。

在「实时联机」选择星露谷、饥荒或 Minecraft。游戏连接、设置目录、记忆格式及快捷权限由 [games.py](games.py) 注册，前端从 `GET /api/games` 获取界面配置。Minecraft 优先显示适配器正在使用的权限，并从对应配置目录的 `memory.json` 加载记忆。

页面由 `index.html` 与 `static/` 中的 CSS 和原生 ES 模块组成，无需打包。WebUI 默认托管饥荒 Hub；只需接口时可在仓库或发行包根目录运行 `python -m hub --game dont-starve-together`。
