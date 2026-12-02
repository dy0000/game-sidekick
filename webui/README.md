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
