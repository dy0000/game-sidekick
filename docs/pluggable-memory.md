# 可插拔记忆架构指南（`ISidekickMemory` & `memory-provider/v1`）

Game Sidekick 的记忆系统设计为**完全可插拔**，同时守住一条红线：

> **记忆永远只是历史参考，不能覆盖游戏原生实时状态**；外部记忆服务断线、超时或报错时，绝不阻塞游戏帧循环。

---

## 一、4 种开箱即用的记忆模式

在适配器配置中（以星露谷 `config.json` 为例）使用以下字段：

```json
{
  "CoopRemember": true,
  "CoopMemoryProvider": "local_json",
  "CoopMemoryEndpoint": "http://127.0.0.1:6191",
  "CoopMemoryTokenFile": ""
}
```

| `CoopMemoryProvider` | 行为说明 | 适用场景 |
| --- | --- | --- |
| `"local_json"`（默认） | 本地 4 桶原子写盘 JSON（`preference / promise / find / work_summary`），零外部依赖 | 独立联机开黑、零配置开箱即用 |
| `"hybrid"`（**外接推荐**） | 写入先保存本地 JSON，再尝试同步到外部 HTTP 记忆服务；召回合并两侧结果，服务不可用时仍可读本地记录 | 接 Mem0 / 自有 SQLite / 直播工作室 / 跨游戏长期记忆 |
| `"http"` | 完全委托给外部 `memory-provider/v1` HTTP 服务 | 统一由外部记忆中枢全权托管 |
| `"none"` | 关闭记忆的读写 | 纯无记忆测试或外部编排 |

---

WebUI 会按游戏读取本地记忆：星露谷使用 `data/farmhand/*.json`，饥荒 Hub 使用 `data/memory/*.json`，Minecraft 使用 `memory.json`（内含 `notes`）。三个游戏使用同一组提供方名称。跨语言请求与响应示例见 [memory-provider-cases.json](../protocol/fixtures/memory-provider-cases.json)。

## 二、4 类结构化记忆桶（防幻觉与防挤压）

| `kind` | 用途 | 写入来源 | 特点 |
| --- | --- | --- | --- |
| `preference` | 玩家长期偏好（如“别卖草莓种子”） | `/ai 记住 ...` | 跨日长期生效，不受高产见闻挤压 |
| `promise` | 待办与约定（如“明天先浇温室”） | `/ai 记住 明天...` | 带 `open / done / expired` 状态机，真实完成后自动核销 |
| `find` | 经原生差值核验的高光见闻（品质作物、大鱼、稀有掉落） | 游戏原生执行回执 | 仅聊天分享，不污染规划指令 |
| `work_summary` | 每日真实工作台账汇总 | 换日原生结算 | 次日问“昨天干了什么”直接按台账回答，零幻觉 |

同时支持通过 `/ai 忘掉 <关键词>`（或 `Forget(keyword)`）按关键词删除指定记忆条目。

---

## 三、两种扩展接入方式

### 方式 A：通过 `memory-provider/v1` HTTP 协议接入（语言无关，推荐）

只需实现 4 个本机回环 JSON POST 端点（完整 Schema 见 [../protocol/memory-provider-v1.schema.json](../protocol/memory-provider-v1.schema.json)）：

| 端点 | 请求体关键字段 | 响应 |
| --- | --- | --- |
| `POST /memory/v1/note` | `{ ns, day, kind, text, entity?, status? }` | `{ protocol, ok: true/false }` |
| `POST /memory/v1/recall` | `{ ns, query, day, planning, limit }` | `{ protocol, entries: [...] }` |
| `POST /memory/v1/resolve` | `{ ns, day?, match?, keywords?, status }` | `{ protocol, ok: true/false }` |
| `POST /memory/v1/forget` | `{ ns, keyword }` | `{ protocol, ok: true/false, removed }` |

- 鉴权：如配置了 `CoopMemoryTokenFile`，客户端自动附带 `Authorization: Bearer <token>`。
- 命名空间隔离：`ns` 格式为 `<game_id>:<save_id>:<host_id>:<actor_id>`，天然支持跨游戏分库或按 `actor_id` 跨游戏聚合回忆。
- 饥荒 Hub 使用 `dont-starve-together:<world_id>:<peer>`。相对 Token 文件路径以配置目录为准；未指定文件时可用 `GAME_SIDEKICK_MEMORY_TOKEN` 或 `MEMORY_PROVIDER_TOKEN`。外部请求失败后暂停请求 15 秒，混合模式继续读写本地记忆。
- 参考实现：直接查看并运行 [../examples/memory-provider-python/server.py](../examples/memory-provider-python/server.py)（零第三方依赖 SQLite 实现 + 完整单测）。

### 方式 B：在 C# 适配器内直接实现 `ISidekickMemory`

如果你在写 C# 游戏适配器（如星露谷 / 泰拉瑞亚），可直接实现 [SidekickMemory.cs](../adapters/stardew-valley/mod/Together/SidekickMemory.cs) 中的 `ISidekickMemory` 接口并注册到 `SidekickMemoryFactory`。
