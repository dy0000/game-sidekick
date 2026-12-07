# Game Sidekick 多游戏联机 AI 统一架构方案

## 一、设计理念

Game Sidekick 面向“多游戏原生联机 AI 搭子”场景，坚持 4 条工程底线：

1. **游戏原生状态是唯一真相源**：“命令被接收 ≠ 执行成功”，所有产出、扣款、钓鱼、下矿撤退、过夜结算必须核验游戏引擎原生状态。
2. **职责清晰分层**：
   - **游戏适配器（L1）**：读取游戏原生状态，在本地执行动作、核验结果并应用权限、资源与安全限制；各游戏按自身能力实现对应的离线规则。
   - **开放协议层（L2）**：`CoopBridge/v1`（本机回环 HTTP + Bearer Token 控管与状态观测）+ `memory-provider/v1`（可插拔外部记忆服务）；
   - **可选外部中枢（L3）**：可零耦合对接任意自有直播工作室、群聊机器人（如 QQ/Discord/AstrBot）或 WebUI 看板；**关闭外部中枢时游戏端依然 100% 独立运行**。
3. **单向拉取与幂等回执**：外部中枢主动轮询 `/coop/v1/observe` 与增量 `/coop/v1/events?after=<cursor>`，控制客户端无需接收游戏端回调；有副作用命令必须带 `command_id` 并通过 `/coop/v1/receipts/{id}` 对账，严禁异常后盲目重放。
4. **双层记忆防幻觉**：历史偏好/回忆/跨游戏经验与当前游戏实时状态严格隔离，记忆永远只作背景参考，绝不覆盖此刻真实背包/血量/权限。

---

## 二、联机适配器的通用设计（以星露谷实现为例）

1. **角色自动路由（`CoopRoleRouter`）**：同一份构建自动识别 `SinglePlayer / CoopHost / CoopPartner`，无需改配置重启。
2. **三级权限矩阵 + 预算硬门控（`CoopPermissions` + `CoopSpendPolicy`）**：未授权能力从模型 ToolSpec 剔除，执行前本地二次硬拦截。
3. **多 AI 协同目标软锁（`CoopTileClaimTable`）**：带 TTL 的点对点目标软锁广播，多 AI 并行干活零抢格冲突，断线自动释放。
4. **语义决策去抖基线（`CoopDecisionBasis`）**：仅当语义状态实质变化时触发规划请求，屏蔽队友移动噪声，提升 Prompt Cache 命中率。
5. **可插拔记忆接口（`ISidekickMemory`）**：支持 `local_json` / `hybrid` / `http` / `none`，详见 [pluggable-memory.md](pluggable-memory.md)。

---

## 三、标准协议契约

- 联机桥接协议：[../protocol/coop-bridge-v1.schema.json](../protocol/coop-bridge-v1.schema.json)
  - `GET /coop/v1/capabilities`
  - `GET /coop/v1/observe`
  - `GET /coop/v1/tools`
  - `POST /coop/v1/control` + `GET /coop/v1/receipts/{id}`
  - `POST /coop/v1/chat`
  - `GET /coop/v1/events?after=<cursor>&limit=50`
- 可插拔记忆协议：[../protocol/memory-provider-v1.schema.json](../protocol/memory-provider-v1.schema.json)
  - `POST /memory/v1/note`
  - `POST /memory/v1/recall`
  - `POST /memory/v1/resolve`
  - `POST /memory/v1/forget`

---

## 四、直连适配器与推送适配器

星露谷的 SMAPI 模组和 Minecraft 的 Node.js 适配器各自提供回环 HTTP 接口。饥荒联机版的 Lua 模组运行在游戏沙箱中，由地表分片定期向 Hub 发送 `POST /api/adapter/dont-starve-together/sync`，上传快照、事件和确认，并从响应取回订单。洞穴分片通过游戏内 RPC 由地表中继。Hub 管理会话、回执、未确认订单、记忆和模型请求；Lua 保留原生执行与离线命令解析。

Hub 在 `/adapters/dont-starve-together/coop/v1/*` 提供同一套 CoopBridge/v1 接口。WebUI 默认托管 Hub，也可从仓库或发行包根目录只运行 Hub：

```bash
python -m hub --game dont-starve-together --port 6199
```

可用 `--config-dir` 指定配置目录。两种运行方式读取同一连接文件并使用相同鉴权；已有安装若使用不同端口，请传入安装时的端口。SDK 和 Studio 继续按连接文件中的 URL 工作。

| 游戏 | `capabilities.control_ops` | 记忆模式 | 多 AI | 伙伴搭话 | 真机检查入口 |
| --- | --- | --- | --- | --- | --- |
| 星露谷物语 | `pause, resume, set_goal, advise, set_perms, set_budget, summon, set_auto_summon, set_play_along` | `local_json, http, hybrid, none` | 1–3 | 支持 | [verify_coop_bridge_v1_live.py](../adapters/stardew-valley/scripts/verify_coop_bridge_v1_live.py) |
| 饥荒联机版 | `pause, resume, set_goal, advise, set_perms, summon, dismiss, set_auto_summon` | `local_json, http, hybrid, none`（Hub） | 1–4 | Hub 协调，支持离线规则和模型 | [dst-engine-check.py](../scripts/dst-engine-check.py) · [场景列表](../scripts/dst-scenarios/README.md) |
| Minecraft Java | `pause, resume, set_goal, advise, set_perms, set_budget, summon, dismiss, stop_all` | `local_json, http, hybrid, none` | 1–3 | 支持离线规则和模型 | [verify-live.mjs](../adapters/minecraft/scripts/verify-live.mjs) |

## 五、接入新游戏的 5 步清单

无论是 Minecraft（Mineflayer）、饥荒联机版（Lua Mod）还是泰拉瑞亚（tModLoader），只需实现薄 Adapter：

1. 本地只读状态观测（严格源自游戏原生 API，不凭空推断）；
2. 本地安全护栏（低血撤退、防卡过夜、断网规则兜底、权限二次门控）；
3. 声明按权限裁剪的 ToolSpec 与原生回执核验；
4. 由适配器自己提供 `CoopBridge/v1`，或为 Hub 增加推送适配器配置；在 `webui/games.py` 注册 WebUI 配置，并按需对接 `memory-provider/v1`；
5. 编写隔离测试档的真机多端验收脚本，同时验证“外接中枢联调成功 + 断开中枢独立运行成功”。
