# 可插拔记忆架构指南（`ISidekickMemory` & `memory-provider/v1`）

Game Sidekick 的记忆系统设计为**完全可插拔**，同时守住一条红线：

> **记忆永远只是历史参考，不能覆盖游戏原生实时状态**；外部记忆服务断线、超时或报错时，绝不阻塞游戏帧循环。

---

## 一、4 种开箱即用的记忆模式

在适配器配置中（以星露谷 `config.json` 为例）使用以下字段：

```json
{
  "CoopRemember": true,
  "CoopPersona": "小鲸",
  "CoopSharedMemory": false,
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

### 同一个人格跨游戏共享

用任一发行包的 `start-memory.bat` / `start-memory.sh` 手动启动一份共享服务（需要 Python 3.10 或更新版本）。默认监听 `http://127.0.0.1:6191`，数据库和首次生成的 Token 分别保存在 `~/.game-sidekick/shared-memory/memory.db` 和 `~/.game-sidekick/shared-memory/token.txt`。

在 WebUI 的「人格与记忆」里，逐个选择要加入的游戏，填同一个人格名称（`CoopPersona`，例如「小鲸」），开启「这个人格的游玩记忆在所有游戏共享」（`CoopSharedMemory`）。开启时会填写 `hybrid`、共享服务地址和 Token 文件路径；页面会探测服务是否可连接。保存后，让相应适配器重新读取配置。星露谷还需启用长期记忆，独立挑战存档保持本地模式。`local_json` 和 `none` 不连接共享服务。

默认关闭。共享只发生在星露谷物语、饥荒联机版和 Minecraft 之间，包括同个游戏的其他存档或世界。服务器按命名空间最近一次请求的 `companion` 决定分组，名字区分大小写、去掉首尾空白、最多 80 字符。在 `hybrid` / `http` 下关闭开关后，该命名空间的下一次请求不再携带 `companion`，服务立即解除它的双向共享，保留记录。切换为纯本地或停用适配器不会向服务器发请求；若要退出已有分组，先在仍连接服务时关掉共享并发出一次记忆请求。

启用共享会让其他已加入的命名空间看到当前命名空间已存在于服务端的记录；`hybrid` 会同步后续写入，不会批量上传以前只保存在本地的旧笔记。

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
| `POST /memory/v1/note` | `{ ns, companion?, day, kind, text, entity?, status? }` | `{ protocol, ok: true/false }` |
| `POST /memory/v1/recall` | `{ ns, companion?, query, day, planning, limit }` | `{ protocol, entries: [...] }` |
| `POST /memory/v1/resolve` | `{ ns, companion?, day?, match?, keywords?, status }` | `{ protocol, ok: true/false }` |
| `POST /memory/v1/forget` | `{ ns, companion?, keyword }` | `{ protocol, ok: true/false, removed }` |
| `GET /health` | 无 | `{ protocol, ok: true }`（无需 Token） |

- 鉴权：如配置了 `CoopMemoryTokenFile`，客户端自动附带 `Authorization: Bearer <token>`。
- 命名空间隔离：`ns` 由游戏和各适配器的存档、服务器或玩家标识组成。启用共享的客户端在四种请求中都发送 `companion`；未启用时省略该字段。
- 三个适配器都支持 Token 文件路径以 `~/` 开头。饥荒 Hub 和 Minecraft 的相对路径以配置目录为准；未指定文件时也可用 `GAME_SIDEKICK_MEMORY_TOKEN` 或 `MEMORY_PROVIDER_TOKEN`。外部请求失败时，混合模式继续读写本地记忆。
- 召回优先按原有方式排序并填入当前命名空间的结果。其他命名空间最多补 `max(1, limit // 2)` 条，需命中查询词；未命中的偏好也可以按真实时间由近到远补入。跨命名空间按忽略大小写和多余空白的原文去重，保留本地版本。
- 规划只从别处取偏好。聊天可以回忆各类条目，文本带游戏、来源和真实时间标签（如 `【饥荒联机版·另一个世界·那边的发现·昨天】`）。外部条目带 `source_game`，`day` 只是请求方游戏日的占位值，`entity` 为空。其他存档没兑现的约定以 `find` 和空状态返回，不能进入当前待办；地点和坐标只属于来源世界。
- `resolve` 只核销本命名空间的约定。`forget` 在服务端删除当前命名空间及同组所有命名空间的匹配条目，并返回总删除数 `removed`。混合模式下，发起删除的适配器也会清理自己的本地副本；服务无法修改其他客户端磁盘上的本地 JSON。希望所有记录都由服务统一删除时使用 `http` 模式。
- 参考实现：直接查看并运行 [../examples/memory-provider-python/server.py](../examples/memory-provider-python/server.py)（零第三方依赖 SQLite 实现 + 完整单测）。

### 方式 B：在 C# 适配器内直接实现 `ISidekickMemory`

如果你在写 C# 游戏适配器，可直接实现 [SidekickMemory.cs](../adapters/stardew-valley/mod/Together/Agent/SidekickMemory.cs) 中的 `ISidekickMemory` 接口并注册到 `SidekickMemoryFactory`。
