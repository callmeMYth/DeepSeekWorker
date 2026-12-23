# DeepSeekWorker 项目完整交接文档（Handoff Guide）

> **生成时间**：2026-12-22  
> **适用游戏版本**：Stardew Valley `1.6.15` + SMAPI `4.5.2` + `.NET 6.0`（`Pathoschild.Stardew.ModBuildConfig 4.4.0`）  
> **当前编译状态**：`dotnet build -c Release --nologo` **0 错误、0 警告**，已自动热部署至游戏 `Mods\DeepSeekWorker\`。

---

## 一、给下一轮 AI 对话的一键接手提示词（直接复制发送即可）

> 你可以在新对话开头直接复制下方整个代码块发送给新 AI，让它瞬间无缝接管项目：

```text
请先完整阅读项目交接文档 `E:\下载\SMAPI 4.5.2-2400-4-5-2-1773515243\SMAPI 4.5.2 installer\DeepSeekWorker\HANDOFF.md`，然后接手继续开发和维护《星露谷物语 1.6.15》纯客户端联机客机 AI Mod `DeepSeekWorker`。

必须严格遵守以下硬性约束：
1. 全程使用中文思考与中文简洁汇报。
2. 纯客户端联机兼容：房主和好友不装本 Mod；严禁修改底层数值/内存作弊，所有移动、挥工具、钓鱼、吃食物、存取箱子、商店购买必须走游戏原生 API、`NetMutex` 或 `Game1.inputSimulator`。
3. 后台无感运行不抢键鼠：禁用一切 Win32 键鼠模拟（SendInput/keybd_event/mouse_event）；保留 `DEEPSEEK_AI_WORKER=1` 双开隔离门控。
4. 聊天前缀为单字母 `a`；保持低 Token 架构（关闭深度思考 `enable_thinking=false`、固定 System Prompt + Tools 前缀命中 Prompt Cache、每 1M Token 提醒、常用指令走 0-Token 快捷通道）。
5. 严禁私自花钱：任何消耗金币操作（买种子、买水雷、买鱼竿、铁匠铺升级工具）必须经过 `SpendingGuard` 请示玩家（`a 同意` / `a 拒绝`）。
6. 数据与安全红线：
   - 绝对不要触碰或修改 `%AppData%\StardewValley\Saves\` 存档目录。
   - 保留 `E:\Steam\steamapps\common\Stardew Valley\Mods\DeepSeekWorker\` 下已有 `config.json`、`worker_memory.json`、`character_profile.json`、`token_usage.json`，绝不覆盖删除。
   - 严禁在回复、日志或源码中输出用户的明文 API Key。
7. 工程与环境规范：
   - 目标框架 `.NET 6.0`（不要用 C# 11 `required` 关键字）。
   - Windows PowerShell 5.1 语法（不要用 `&&` 或 `||`，用 `;` 分隔）。
   - 每次改动后必须执行编译验证并做到 0 错误、0 警告：
     Set-Location 'E:\下载\SMAPI 4.5.2-2400-4-5-2-1773515243\SMAPI 4.5.2 installer\DeepSeekWorker'; dotnet build -c Release --nologo

阅读完 HANDOFF.md 后回复“已接手就绪”，然后等待我的下一个需求。
```

---

## 二、运行环境、路径与双开隔离机制

| 项目 | 路径 / 说明 |
| --- | --- |
| **源码根目录** | `E:\下载\SMAPI 4.5.2-2400-4-5-2-1773515243\SMAPI 4.5.2 installer\DeepSeekWorker\` |
| **游戏与部署目录** | `E:\Steam\steamapps\common\Stardew Valley\Mods\DeepSeekWorker\`（`dotnet build` 自动热部署） |
| **AI 客机启动脚本** | `DeepSeekWorker\Launch-AI-Client.bat`（设置 `set DEEPSEEK_AI_WORKER=1` 后启动 `StardewModdingAPI.exe`） |
| **双开隔离原理** | `ModEntry.Entry()` 检查 `ModConfig.RequireLaunchEnvVar == true` 且环境变量 `DEEPSEEK_AI_WORKER=1`。用户正常启动的主窗口不带该变量，直接跳过所有 Harmony 补丁，**完全不受干扰**；双开出的客机窗口共享同一个 `Mods` 目录（兼容房主安装的 Mod）且激活 AI 控制。 |
| **已安装伴生 Mod** | `BlastFishing`（炸鱼水雷 Mod）、`Predictor`（`JoXW.Predictor` v1.2.2 矿透框架）、`GenericModConfigMenu`、`ConsoleCommands`、`SaveBackup` |
| **运行期持久化文件** | 位于游戏部署目录 `Mods\DeepSeekWorker\`：<br>- `config.json`（含主/备 API 地址、模型与 Key，**切勿覆盖或明文打印 Key**）<br>- `worker_memory.json`（专属作物箱/工具箱坐标、AI 个人工具指纹账本、未完成多步计划记忆、战地怪物遭遇/击杀统计）<br>- `character_profile.json`（AI 角色档案快照、礼包领取记录、技能等级）<br>- `token_usage.json`（累计 Token 消耗、缓存命中统计、1M 提醒里程碑）<br>- `wiki_cache.json`（Wiki 自查本地缓存，按需自动生成） |

---

## 三、总体架构与每帧主循环流程

`DeepSeekWorker` 采用**“异步云端大脑（极低 Token） + 本地条件反射层 + 本地确定性状态机四肢”**三层架构：

```text
联机聊天框 (房主 / 好友 / 客机自身)
        │  Harmony Postfix 拦截 ChatBox.receiveChatMessage
        ▼
  Brain/ChatListener  ──严格过滤前缀 "a"──▶ 入队 IncomingChatCommand
        │
        ▼  (SMAPI 主线程 OnUpdateTicked)
  ModEntry.HandleCommand
        ├── 命中 0-Token 快捷指令? ──▶ 直接实例化本地 Skill（0 Token 消耗）
        └── 自然语言复杂指令 ──▶ Task.Run 后台调用 Brain/DeepSeekClient
                                      ├── 固定 System Prompt + 固定 Tools Schema (高缓存命中)
                                      ├── 最近 5 轮滑动窗口历史
                                      ├── 末尾附带精简 Core/WorldSnapshot JSON
                                      ├── 不懂时自动调用 lookup_info (本地游戏DB + 缓存Wiki，最多2轮)
                                      └── 返回 Tool Calls ──▶ ConcurrentQueue 回到主线程入队 TaskQueue

每帧执行顺序 (OnUpdateTicked):
  1. 消费后台线程回传的 _mainThreadQueue 回调
  2. VirtualPlayer.OnUpdateTicked() + ChatListener.OnUpdateTicked()
  3. 首次进档自动拆小屋新手礼包 + 晴天早起自动浇水调度
  4. Core/ReflexGuard.Tick() 【最高优先级，接管则本帧跳过普通任务】
       ├─ 自动跳过/推进过场动画 & 后台无焦点清理被动弹窗
       ├─ 00:00 宵禁持续兜底睡觉（矿洞附近优先睡矿洞床/门口帐篷，否则回小屋）
       ├─ 血量/体力监控：矿洞中 <65% 积极吃海草/绿藻，极危才撤退，背包没食但家里有食优先回家补给
       └─ 28 种矿洞怪物差异化走 A 防身 + 破石打怪 + 遇玩家发联机 Emoji
  5. Core/TaskQueue.Tick() 【若 ReflexGuard 未接管，执行当前 IBotTask】
       ├─ 支持多步顺序执行 + 持久化记忆（跨夜不断档）
       └─ 支持高优先级插队挂起/恢复（存箱子、补海草、躺床回体力、造箱子、拿工具等）
  6. 底层移动与操控：
       ├─ Movement/LocationGraph（跨地图 Warp/门/矿梯 BFS 路由）
       ├─ Movement/TilePathfinder（A* 寻路 + 0.46s 侧滑脱卡 + 0.92s 破障 + 1.75s 拉黑卡点绕出 5 条替代路线）
       └─ Input/VirtualPlayer（IInputSimulator + 失焦防暂停 + 失焦键鼠隔离 + 合法 1 格精准瞄准 + 钓鱼拉杆/绿条驱动）
```

---

## 四、全量代码文件逐一详解（共 44 个文件）

### 4.1 工程与入口（5 个文件）

| 文件 | 行数 | 核心职责与关键实现 |
| --- | ---: | --- |
| `DeepSeekWorker.csproj` | 21 | `.NET 6.0` 项目配置，引用 `Pathoschild.Stardew.ModBuildConfig 4.4.0` 与游戏内置 `Newtonsoft.Json.dll`，启用 `<EnableHarmony>true</EnableHarmony>` 自动部署至游戏 `Mods\DeepSeekWorker\`。 |
| `manifest.json` | 10 | SMAPI 清单文件：`UniqueID = "DeepSeekWorker.AiFarmhand"`，`MinimumApiVersion = "4.0.0"`。 |
| `Launch-AI-Client.bat` | 6 | AI 客机双开启动器：设置 `DEEPSEEK_AI_WORKER=1` 并启动游戏根目录的 `StardewModdingAPI.exe`，与主窗口共用同一套 Mod。 |
| `ModConfig.cs` | 128 | 配置模型（映射 `config.json`）。涵盖：`Enabled`、`RequireLaunchEnvVar`、`ApiKey`/`BaseUrl`/`Model`、`ProxyUrl`、`FallbackBaseUrl`/`FallbackApiKey`/`FallbackModel`、`EnableThinking(false)`、`TriggerPrefix("a")`、`ReplyPrefix("[AI] ")`、`SilentMode(false)`、`TokenAlertInterval(1_000_000)`、`MaxHistoryTurns(5)`、`EnableWikiLookup`、`AutoWaterEveryMorning`、`AutoRunDailySchedule(true)`、`EnableSocialEmotes`、`MinStaminaRatio(0.25)`、`MinHealthRatio(0.50)`、`EnableMinePredictor(true)`、`AllowBuiltInMinePredictor(true)`、`MineAvoidCombat(true)`、`AutoRestockFoodForMining(true)`、`PreferMineCampSleep(true)`、`CurfewTime(2400)`、`PreferredChestMap("Farm")`、`FoodReserveStacks(2)`、`AllowSelfChatCommands`、`DisableBackgroundPause`、`IsolateUnfocusedInput`。 |
| `ModEntry.cs` | 1130 | SMAPI 主入口与总调度器：<br>- 双开环境变量门控检查，初始化所有组件并应用 Harmony 补丁；<br>- `OnGameLaunched`：初始化 `BlastFishingBridge` 与 `MinePredictorHelper`；<br>- `OnSaveLoaded` / `OnDayStarted` / `OnDayEnding`：同步工具账本与角色档案，首次进档自动触发 `ClaimStarterGiftTask`，晴天早起自动调度浇水，提醒未完成的跨夜多步计划与铁匠铺可领工具；<br>- `OnUpdateTicked`：驱动主线程队列、聊天收发、`ReflexGuard` 与 `TaskQueue`；<br>- `TryHandleZeroTokenCommand`：内置 40+ 条常用 0-Token 快捷指令与调试指令；<br>- `ApplyBrainPlanResult`：消费大模型规划结果，处理多步追加/替换、1M Token 里程碑必达提醒。 |

---

### 4.2 进程内输入与防暂停层 `Input/`（1 个文件）

| 文件 | 行数 | 核心职责与关键实现 |
| --- | ---: | --- |
| `Input/VirtualPlayer.cs` | 830 | **零 Win32 键鼠模拟**的进程内虚拟控制器，实现游戏原生 `IInputSimulator` 并注入 6 组 Harmony 补丁：<br>- 失焦防暂停、失焦真实键鼠隔离、聊天打字保护、后台精准 1 格工具瞄准、钓鱼抛竿/拉条驱动；<br>- **完整蓄力工具生命周期控制器 + 动作完整度保护 (`IsActionBusy`)**：支持铜/铁/金/铱浇水壶与锄头的单格速放与多格原生蓄力释放（带防卡蓄力保险丝），挥工具期间拒绝中途切槽并提供自然收招缓冲，消除抽搐与卡蓄力。 |

---

### 4.3 大脑、通信与知识层 `Brain/`（5 个文件）

| 文件 | 行数 | 核心职责与关键实现 |
| --- | ---: | --- |
| `Brain/ChatListener.cs` | 199 | Patch `ChatBox.receiveChatMessage` 监听房主与所有联机客机的聊天消息；严格校验 `TriggerPrefix`（单字母 `a`，支持 `a xxx` 与无空格中文 `a回家`，避免英文单词误触发）；忽略自身机器人回复防死循环；线程安全发送队列（自动按 150 字分段、15 帧限流、防 `/` 斜杠误解析）。 |
| `Brain/DeepSeekClient.cs` | 1045 | 异步 OpenAI 兼容大脑客户端（`Task.Run` 不阻塞游戏主线程）：<br>- 固定 `StaticSystemPrompt` + `StaticToolsSchema` 在请求最前端最大化 Prompt Cache 命中；<br>- 支持主/备 API 自动故障切换（5xx/429/408/网络错误切 `FallbackBaseUrl`）；<br>- 默认下发 `enable_thinking: false`、`temperature: 0.2`、`max_tokens: 480`；<br>- 最多 2 轮 `lookup_info` 自查闭环后再输出行动工具；<br>- **异常复盘与自主变通（`TryStartFailureRecoveryAsync`）**：本地技能失败时复用同一缓存前缀分析故障与实时 `WorldSnapshot`，自动前插前置/替代方案或输出人工解锁建议，玩家发新指令时立即取消在途复盘；<br>- 支持将多条 Tool Call 拆解为顺序多步任务，识别“接着/然后/顺便/做完再”或 `append_plan` 自动追加计划，并提供 `CreateTaskFromSavedStep` 用于跨夜恢复。 |
| `Brain/NetworkHttpHelper.cs` | 263 | 智能 HTTP 连接工具：自动读取当前 Windows 注册表/系统代理配置，同时支持“有代理先试代理、代理断开或无代理自动回落直连”，即使你在游玩中途关掉系统代理也能无缝直连不报错。 |
| `Brain/KnowledgeHelper.cs` | 263 | AI 本地+在线自查工具：`LookupLocalGameDataOnMainThread` 直接读取游戏内存资产（鱼类出没时间/地点/天气、农作物、物品数据、28 种矿洞怪物攻略与击杀数）；若本地查不到且 `EnableWikiLookup=true`，异步检索 Stardew Valley Wiki 并将结果持久化缓存至 `wiki_cache.json` 省流省 Token。 |
| `Brain/TokenTracker.cs` | 105 | 持久化记录累计 `PromptTokens`、`CompletionTokens`、`TotalTokens`、`CachedTokens` 与请求次数至 `token_usage.json`，每跨过 `TokenAlertInterval`（默认 1,000,000）返回强制播报提醒（即便开启静默模式也会提醒）。 |

---

### 4.4 核心框架、生存反射与记忆层 `Core/`（8 个文件）

| 文件 | 行数 | 核心职责与关键实现 |
| --- | ---: | --- |
| `Core/TaskQueue.cs` | 317 | 定义 `IBotTask`、`BotContext`、`TaskTickResult` 与 `TaskQueue` 状态机：支持顺序队列（`_pending`）、高优先级中断挂起栈（`_suspended`，如临时存箱/补海草/躺床回体力后自动恢复原任务）、多步追加（`EnqueueRange`）、以及实时同步持久化计划到 `WorkerMemory` 实现跨夜记忆。 |
| `Core/ReflexGuard.cs` | 1390 | **0-Token 底层条件反射守卫**（每帧优先执行）：<br>- 自动跳过可跳过过场动画、自动点击被动确认框/信件/升级结算/出货结算；<br>- `00:00 (2400)` 宵禁持续重试兜底睡觉，绝不被卡死在矿洞过夜；<br>- **低掉血智能吃药与补给**：矿洞/战斗中 `<65%` 血积极吃海草/绿藻（吃前有怪贴脸先击退或拉开身位，防联机咀嚼白挨打）；极危 `<34%` 吃大药；背包无食且血量 `<44%` 时优先回家补海草，无食且血量 `<28%/<=25` 立即撤退睡觉保命；<br>- **实时敌方弹幕躲避 + 双态矿洞生存战斗**：自动检测并垂直侧滑躲避骷髅骨头/火球/暗影箭等射弹；**本层有矿且血量健康时**启用全 28 种怪物战术走A补刀清场（绝不放跑残血怪反复骚扰，且不主动惹缩壳未动石蟹）；**本层没矿/推层/奔梯切层/低血保命时**自动切换 `TickEvasiveMineSurvival` 极速避战求生模式（绝不破石追怪、绝不罚站等怪，仅对贴脸/飞扑威胁给一记瞬时击退或侧滑脱身，立刻切回镐子切层）；<br>- 遇到房主或队友时自动发联机 Emoji 气泡打招呼，并统计本层遭遇/击杀怪物写入记忆。 |
| `Core/MonsterCatalog.cs` | 435 | 星露谷 1.6 全图鉴 **28 种矿洞/骷髅洞穴/火山怪物** 百科、实时战术引擎（`AnalyzeLiveTactic` 返回警戒距、先手挥刀距、安全身位、撤退帧数、是否需镐破壳、是否禁砍躲避），以及 `BuildMonsterStatsReport` 读取 `Game1.stats.specificMonstersKilled` 与冒险家公会全部杀怪目标进度。 |
| `Core/WorkerMemory.cs` | 860 | 按“存档名 + 客机 UniqueMultiplayerID”隔离持久化存储到 `worker_memory.json` 与 `character_profile.json`：记录专属作物箱/专属工具箱坐标、AI 个人工具指纹账本（**确保绝不误拿房主或朋友的工具**）、独立赚钱作业区（`IndependentZone`）、持久化每日自动日程清单（`DailySchedule`）、未完成多步计划 `SavedPlan`、怪物战地统计与角色完整档案快照。 |
| `Core/WorldSnapshot.cs` | 214 | 导出超精简 JSON 状态快照供大模型决策（时间、第几年/季/日/累计天数/换季倒计时、天气、运势、血量体力、金币、地图坐标、工具及等级、背包物品汇总、周围树/石/草/箱/怪数量、当前任务与多步计划队列、待批准花钱申请），同时提供 0-Token `FormatDateSummary()`。 |
| `Core/SpendingGuard.cs` | 69 | **花钱硬审批闸门**：所有需要花金币的操作必须先调用 `RequestApproval(...)` 注册待审批任务并在聊天框汇报原因、金额与当前资源状况；只有玩家发送 `a 同意` 后才释放任务，`a 拒绝` 则取消。 |
| `Core/InventoryHelper.cs` | 470 | 智能堆叠满包判定 + **全项目统一最强工具/武器评分选择器**（`FindBestWeaponSlot` / `FindBestPickaxeSlot` / `FindBestAxeSlot` / `FindBestWateringCanSlot` / `FindBestHoeSlot` / `FindBestFishingRodSlot` / `FindBestScytheSlot`）+ **实时背包指纹检测与快照捕获**（0.5s 实时跟踪背包变化与最强装备）。 |
| `Core/DialogueHelper.cs` | 79 | **后台无焦点弹窗点击工具**：先设置 `db.selectedResponse` 再通过 `receiveLeftClick` 精准确认第一项/最后一项或推进纯文本对话，彻底解决离开矿洞（`ExitMine`）、睡觉（`Sleep_Yes`/`SleepTent`）确认框需要窗口置顶才能点的痛点。 |
| `Core/DebrisPickupHelper.cs` | 240 | **通用地面掉落物主动拾取器**：完整识别星露谷 1.6 所有可拾取资源掉落物（`d.item != null` 及 `d.itemId.Value` 下的 `OBJECT/RESOURCE/ARCHAEOLOGY`），自动校验背包容量/堆叠、主动走过去拾取挖矿与砍树弹出的矿石/煤炭/石头/木头/硬木/晶球，最多重试 2 次自动跳过墙缝死角掉落物防卡死。 |
| `Core/SessionLogger.cs` | 280 | **结构化行为日志 + 脱敏 Bug 诊断报告器**：按天将任务/寻路/异常/复盘事件写入 `Mods\DeepSeekWorker\logs\session_YYYY-MM-DD.jsonl`（自动保留 7 天并脱敏屏蔽任何 API Key），支持 `a 报bug [描述]` 与未恢复故障自动导出 Markdown 诊断报告（含前后 45 条行为时间线、角色/弹窗/任务队列现场与脱敏 SMAPI 报错片段），并提供每日极简晚报统计。 |
| `Core/GameAdvisor.cs` | 480 | **0-Token 实用攻略与玩法建议助手**：每日清晨主动检查今日/明日 NPC 生日并扫描背包/农场箱子/冰箱是否已有最爱或喜欢礼物、提醒进行中任务与特别订单、扫描社区中心收集包已有可交物品与差 1-2 样缺口、结合当前季节剩余天数计算最赚钱作物 Top 3 与雨天/货车/节日/大吉日玩法建议。 |

---

### 4.5 跨图路由与图内寻路层 `Movement/`（2 个文件）

| 文件 | 行数 | 核心职责与关键实现 |
| --- | ---: | --- |
| `Movement/LocationGraph.cs` | 392 | 全游戏动态跨图拓扑与 BFS 路由规划器：自动扫描各图 `warps`、`LockedDoorWarp`、农场建筑门（自动定位该客机自己的联机小屋 `Home`）以及矿洞 `MineShaft` 全部退出点（同时扫描 `115` 入口梯子与 `112` 楼层电梯），内置丰富中英文地图别名解析。 |
| `Movement/TilePathfinder.cs` | 1020 | 图内 A\* 寻路 + 平滑像素中心跟随器：<br>- 支持边界越界 Warp 钳制（如 `X=-1`/`X=LayerWidth`）、多候选出口最近目标寻路、真实 `32x24` 脚底碰撞盒检测；<br>- **怪物危险代价软避让 A\* (`avoidMonsters`)**：根据怪物类型/自爆读条构建实时软代价场绕怪寻路，并提供 `HasMonsterBlockingAhead` 动态感知前方移动怪重规划路线；<br>- **两阶段破障 A\***：无纯通路径时自动计算带权破障路线（仅破自然杂物/石头/落木/矿洞木桶，绝不破坏箱子/机器/围栏/活作物；低体力 `≤14` 停破障）；<br>- **三级联动多路线脱卡引擎**：卡住 `0.46s` 垂直侧滑摆脱树干墙角 → 卡住 `0.92s` 主动切工具破障 → 卡住 `1.75s` 将卡点与受阻侧加入 `_tempAvoidTiles` 强制 A\* 绕出全新替代路线（最多尝试 5 条不同路径）。 |

---

### 4.6 技能与执行层 `Skills/`（23 个文件）

| 文件 | 行数 | 核心职责与关键实现 |
| --- | ---: | --- |
| `Skills/NavigationTasks.cs` | 679 | 包含 4 个基础导航任务：<br>- `MoveToTileTask`：图内坐标寻路；<br>- `TravelToLocationTask`：跨图 BFS 导航（自动处理过图加载、商店门、矿洞退出问询框与 0 层电梯退出）；<br>- `ComeToPlayerTask`：跨图跑到指定玩家身边打招呼；<br>- `ReturnHomeTask`：回家待命或睡觉（**已升级矿洞就近睡觉**：在矿洞附近优先睡矿洞大厅床或矿洞门口原生 1.6 帐篷，背包带着 `TentKit` 会自动去矿洞门口支帐篷睡；失败自动回退回自己联机小屋，深夜最多 12 次重试绝不放弃）。 |
| `Skills/MineSkill.cs` | 1500 | 多层矿洞攻略与双态高收益挖矿核心技能：<br>- **双态策略（有矿尽量杀完全挖 / 没矿直接避战切层）**：实时检测本层是否还有目标矿石/宝石/晶球/地面矿物；**有矿且血量健康时**优先挖安全矿再清理守矿怪物将本层矿一网打尽；**本层无矿、矿已挖光、推层冲进度或低血无食物时**立即切换避战切层模式，开启避怪 A\* 直奔最安全梯子或矿透一镐必出梯石秒换下一层；<br>- **感染层智能分流**：刷矿模式遇到无矿感染层直接避战爬入口梯回大厅坐电梯刷新，绝不白耗时间血量；<br>- **敲矿防漏包 + 零停顿衔接**：修复战斗/闪避结束后寻路发呆问题，并在刚敲碎矿石后等待短暂磁铁窗口确保掉落矿石入包再下梯子；<br>- 铜矿电梯优选 20 层（避开 31-39 黑暗层）；保留联机共享深度电梯、Predictor 矿透、10 层宝箱自动领取换靴与 11 秒无进展看门狗。 |
| `Skills/MinePredictorHelper.cs` | 305 | 矿透预测桥接引擎：自动检测 `JoXW.Predictor` 模组，精确复刻星露谷 `1.6.15` `MineShaft.checkStoneForItems` 确定性 RNG 公式，支持 1.6 全部矿石/宝石/全晶球/放射性节点，并提供实时格子怪物威胁评估 `ComputeTileMonsterDanger` 实现“安全优先选矿 + 远离怪物选一镐必出梯石”。 |
| `Skills/MineCampHelper.cs` | 360 | 矿洞露营助手 + `SetupMineCampSkill`：检测 `Mine` 大厅内的 `BedFurniture` 与 `Mountain` 矿洞门口的 1.6 原生 `Tent`；自动从背包/农场箱子拿 `(O)TentKit` 或原生合成 `CraftingRecipe("Tent Kit")` 去矿洞门口空地支帐篷，暂缺时给出多步骤人工指引。 |
| `Skills/RestockFoodSkill.cs` | 380 | 回家自动补给技能与全项目统一饮食白名单：严格只允许消耗和补给 **海草 (`152`)** 与 **Joja 可乐 (`167`)**（绝不吃鱼或其他任何食物），扫描农场箱子、小屋箱子/冰箱与主屋冰箱（跳过个人工具箱）经 `NetMutex` 补给，并为 `ReflexGuard`、`ChestSkill`、`EarnMoneySkill`、`MineSkill`、`WorldSnapshot` 提供权威判定 `IsAllowedConsumptionFood`。 |
| `Skills/ProtectPlayerSkill.cs` | 802 | 贴身保镖技能：跨地图、跨矿洞楼层（自动坐电梯/上下梯追层）陪伴指定玩家；宽半径优先拦截靠近目标玩家的怪物，卡位在玩家与怪物之间，运用 `MonsterCatalog` 全 28 种战术主动破石追杀并保持走 A 贴脸先手击退。 |
| `Skills/RestInBedTask.cs` | 425 | 联机躺床回体力技能：体力耗尽且无食物时自动回自己小屋上床；若检测到其他联机玩家也上床准备过夜则直接确认睡觉不起身；若无人睡觉则原生回满体力后自动下床继续未完成任务。 |
| `Skills/GatherSkill.cs` | 621 | 资源收集技能：按品类/名称收集木头、硬木、石头、纤维（杂草）、采集物、海边贝壳等，自动选图与切对应工具；遇到矿石自动委托 `MineSkill`；遇到无法自动采集的稀缺/前置未解锁物品输出清晰多步骤人工指南。 |
| `Skills/FishSkill.cs` | 790 | 全自动钓鱼技能：缺鱼竿自动先去获取，支持单图及 `multi` 多环境轮换（山脉/沙滩/森林/小镇），自动找水边、蓄力抛竿、监听咬钩、通过 `BobberBar` 稳定拉条并在进度安全时用滞回控制主动抓钓鱼宝箱；使用原生 `FishingRod.doneHoldingFish(who, false)` 干净收尾新鱼/新纪录/普通鱼举鱼展示并防重复计数，安全收取并关闭宝箱/满包 `ItemGrabMenu` 且等待 `recastTimerMs` 再抛下一杆。 |
| `Skills/BlastFishingBridge.cs` | 180 | 兼容检测已安装的 `BlastFishing` Mod，封装炸鱼水雷（Water Mine）物品 ID 常量与价格/可用性查询。 |
| `Skills/BlastFishSkill.cs` | 812 | 炸鱼水雷全流程技能：水雷不足自动找威利买（30 个起步，经 `SpendingGuard` 请示批准），多环境轮换或指定水域抛投水雷引爆鱼雨，逐一跑去捡起所有掉落鱼，捡不到重试 2 次自动跳过防卡死。 |
| `Skills/FarmSkill.cs` | 1290 | 综合种地技能（`Harvest` / `Water` / `Plant` / `All`）：支持普通农场模式与**独立作业区模式 (`useIndependentZone`)**——自动远离房主主院子在独立方阵清杂开垦、按当季剩余天数与酿酒搭配智能挑选最优高利种子（买种必经 `SpendingGuard` 请示）、浇水补水（雨天自动跳过）与收获存专属作物箱/出货。 |
| `Skills/IndependentZoneHelper.cs` | 395 | AI 独立赚钱作业区规划器：在农场自动避开主农舍/已有建筑/箱子与房主好友耕地划定规整矩形作业区（左种植方阵 + 中走廊 + 右工坊隔列留道摆放区 + 预留鸡舍参考坐标），支持 `a 设独立区` 手动指定并持久化保存。 |
| `Skills/BrewingSkill.cs` | 640 | 独立区酿酒与工匠加工技能（小桶/腌菜桶/蛋黄酱机/芝士压榨机/烘干机/陈酿桶）：自动清理工坊区杂物、原生合成已解锁机器并隔列整齐摆放、原生 `checkForAction` 收获成品酒/果酱/蛋黄酱/果干、经 `NetMutex` 从作物箱拉取高价值果蔬/蛋奶并通过 1.6 `performObjectDropInAction` 续满机器、将成品投入出货箱赚钱并自动加入每日日程。 |
| `Skills/MoneyPlanSkill.cs` | 190 | 多样赚钱计划总控技能：一键划定独立赚钱作业区、组合启动“喂鸡畜牧 + 独立区开垦选种种植 + 独立区酿酒加工 + 采集/钓鱼”，并自动把全部可持续赚钱项目登记进 AI 的持久化每日日程清单。 |
| `Skills/DailyScheduleHelper.cs` | 355 | AI 持久化每日日程清单调度引擎 + `ManageScheduleTask`：管理 6 大预设日程（喂鸡/独立种地/浇水/酿酒/采集/钓鱼），每天早上自动过滤今日可执行项（如无鸡舍跳过、雨天免浇水、冬季免露天种）并按优先级排进任务队列。 |
| `Skills/CraftItemSkill.cs` | 730 | **工作台自动寻料合成 + 独立赚钱区设施配齐引擎**（`CraftItemSkill` + `EquipMoneyZoneSkill`）：支持全部 1.6 合成配方中英文识别，自动定位最优工作台（优先 3×3 联动箱子最多），按“背包+工作台3×3箱子 → 其他箱子(`NetMutex`) → 自动砍树/挖石/下矿采基础料”补齐材料，在工作台原生打开 `CraftingPage` 合法扣料合成，并自动把小桶/腌菜桶/蛋黄酱机/芝士机/烘干机/洒水器/稻草人/木箱/树液采集器匹配安放到独立赚钱区对应位置！ |
| `Skills/ClearFarmSkill.cs` | 308 | 农场清理开荒技能：自动按区域或全农场清理碎石（镐）、落木/小树枝（斧）、杂草/纤维（镰刀）、枯死作物及当前工具等级允许砍凿的树桩/圆木/巨石，保护活作物与玩家放置物。 |
| `Skills/DeliverBundlesSkill.cs` | 430 | **社区中心自动交收集包技能**：扫描已解锁且未完成的收集包，经 `NetMutex` 从农场/小屋箱子取齐满足数量与品质的物品，走进社区中心卷轴调用原生 `cc.checkBundle(area)` + `Bundle.tryToDepositThisItem` 联机同步提交，并自动领取收集包奖励。 |
| `Skills/GeodeAndMuseumSkill.cs` | 450 | **铁匠铺敲晶球 + 博物馆捐献领奖技能**：从箱子携带晶球与未捐献文物/矿物，9:00-16:00 去铁匠铺敲晶球（合法扣 25g/颗），8:00-18:00 去博物馆原生捐献进 `museumPieces`（联机同步）并通过 `OnRewardCollected` 领完所有博物馆奖励。 |
| `Skills/SocializeSkill.cs` | 380 | **轻量镇上社交技能**：自动从背包/箱子拿最爱/喜欢礼物给今日过生日的村民原生送礼（`npc.receiveGift`），或在晚上/空闲时逛星之果实餐吧与小镇和未聊过天的村民原生打招呼刷好感（`grantConversationFriendship`）。 |
| `Skills/AnimalCareSkill.cs` | 910 | 鸡舍/畜棚全自动维护技能：晴天开畜门、逐一抚摸室内外动物、检查料槽（优先鸡舍内箱子 → 筒仓漏斗 → 农场/小屋玩家箱子 `NetMutex` 取干草 `178` 喂鸡）、收集鸡蛋/鸭蛋/兔脚/羊毛/牛奶/自动采集器与室外松露，并妥善存放产出。 |
| `Skills/EatFoodSkill.cs` | 350 | 玩家指定吃/喝技能：支持任意中英文食物/饮品名（如 `鳟鱼汤`/`沙拉`/`咖啡`/`海草`/`可乐` 等），直接从背包原地食用或自动从农场/小屋箱子/冰箱经 `NetMutex` 取出食用，并支持将食物加入持久化自定义自动饮食白名单。 |
| `Skills/FertilizeFarmSkill.cs` | 540 | 批量制作肥料与已开垦土地施肥技能：扫描农场（或独立区）未施肥且可合法施肥（`HoeDirt.CanApplyFertilizer`）的开垦耕地，先取箱子现成肥料再从箱子拉材料（树液/石头等）原生批量合成更多肥料，最后逐格合法施肥（`dirt.plant(..., isFertilizer: true)`）。 |
| `Skills/WildForageSkill.cs` | 415 | 全山谷野外自然采集巡游技能：自动巡游森林、沙滩、山脉、小镇、巴士站、深山小路（默认排除 `Farm`/`Greenhouse`，并硬跳过家里农田及周边野种/茶树，绝不采摘家里农作物分走经验），捡取自然刷新采集物、大葱、花期浆果灌木、海边贝壳以及蚯蚓点/种子点。 |
| `Skills/ChestSkill.cs` | 576 | 联机安全存取箱子技能（严格使用 `NetMutex`）：支持 4 种模式——普通存资源（保留海草/绿藻等常备口粮、水雷、帐篷工具包）、仅存成熟作物进专属作物箱、把自己的工具存进专属工具箱并记账、按指纹只取回自己的工具；缺箱子时自动插队 `BuildOwnChestSkill` 自己造箱。 |
| `Skills/BuildOwnChestSkill.cs` | 334 | 自给自足造箱子技能：木头不足 50 先去砍树，原生合成木箱并精准放到自己小屋旁空地，自动按用途染色（作物箱翠绿、个人工具箱蓝色）并登记到 `WorkerMemory`。 |
| `Skills/OrganizeChestsSkill.cs` | 1043 | 智能分类整理仓库技能：扫描玩家所在图/农场/小屋/棚屋的全部箱子，自动寻找工作台（`Workbench`）并优先把**材料类**放入工作台周围 3×3 范围内的箱子，把**工具装备、食物、材料、作物、鱼类、杂物** 6 大类自动分箱归类、给未染色箱子按类别上色并在箱内自动排序整理（全程 `NetMutex` 安全锁定）。 |
| `Skills/AcquireToolSkill.cs` | 347 | 自动获取缺失工具技能：优先查自己专属工具箱取回自己的工具（绝不碰别人工具）；缺鱼竿第 2 天起去海边触发威利免费领竹鱼竿（或请示买竿）；缺武器第 5 天起去矿洞领马龙免费生锈剑。 |
| `Skills/UpgradeToolSkill.cs` | 925 | 全自动工具升级规划器：自动检查克林特是否已有升级完工的工具可免费领取；否则规划下一件待升级工具，先从农场通用箱子拉取已有金属锭/矿石/煤，缺矿自动下矿、缺锭自动用熔炉烧锭（没熔炉会合成）、缺钱自动调用 `EarnMoneySkill` 攒钱，备齐后经 `SpendingGuard` 批准再去铁匠铺提交升级；若前置受阻则输出多步骤人工指引。 |
| `Skills/EarnMoneySkill.cs` | 306 | 自动赚钱技能：缺鱼竿先自动领鱼竿，自动去最优水域钓鱼并把渔获投入农场出货箱（ShippingBin）直至达到目标金币数。 |
| `Skills/ClaimStarterGiftTask.cs` | 164 | 首次进入联机小屋自动拆开新手礼包（防风草种子）并保存角色档案快照到 `character_profile.json`。 |
| `Skills/ShopHelper.cs` | 134 | 商店购买通用工具（皮埃尔杂货店、威利渔具店、铁匠铺克林特等）：封装营业时间/周三休店检查、柜台寻路、打开 `ShopMenu` 及原生安全扣钱购买方法。 |

---

## 五、提示词（Prompt）与 Function Calling 完整设计

### 5.1 架构与缓存设计原则
位于 `Brain/DeepSeekClient.cs`：
1. **Prompt Cache 前缀固定**：`messages[0]` 永远是不可变常量 `StaticSystemPrompt`，紧接不可变静态 `StaticToolsSchema`（全部 22 个 Function Calling 工具定义）。
2. **动态数据置尾**：每轮变化的游戏状态 JSON（`WorldSnapshot.BuildCompactJson(...)`）拼接在最后一条 `user` 消息的最末尾：`Player({senderName}): {instruction}\nState:{snapshotJson}`，避免破坏前缀缓存。
3. **关闭深度思考 + 低输出预算**：`enable_thinking: false`、`temperature: 0.2`、`max_tokens: 480`，历史对话仅保留最近 `MaxHistoryTurns = 5` 轮紧凑摘要。
4. **内部自查闭环**：模型不懂鱼类/作物/材料出处时可先调用 `lookup_info`（最多 2 轮），查到后再直接输出行动工具。

### 5.2 当前 `StaticSystemPrompt` 原文（12 条规则）

> 源码位置：`Brain/DeepSeekClient.cs` 第 39~53 行。调整提示词时请注意保持英文精简风格（省 Token 且与 JSON 工具 Schema 对齐度最高）。

```text
You are a dedicated Stardew Valley 1.6 AI farmhand worker whose core mission is EARNING MONEY (farming crops, fishing & shipping) and GATHERING RESOURCES (wood, stone, ores, forage) for the team. RULES:
1. When the player gives a work/movement command, call the matching action tool(s). You may also include a VERY short Chinese reply (<=20 chars) saying where you are going and what you will do, or leave content empty.
2. When the player asks a question or chats with you (no movement/work needed), reply directly in concise natural Chinese (1-2 short sentences).
3. MULTI-STEP PLANS: You MUST decompose multi-step player orders (e.g. '先收集硬木和铜矿再是石头' -> 1. gather(hardwood, 20), 2. mine(copper, 20), 3. gather(stone, 40)) into MULTIPLE ordered tool calls in a SINGLE response! The local TaskQueue remembers and persists every step in order across chest detours, bed rests, and even overnight sleep. If the player wants to ADD follow-up steps after what you're currently doing (e.g. '做完再顺便...', '接着再去...', '等下再...'), ALSO call append_plan alongside the new task tool(s) so existing steps are kept!
4. Local ReflexGuard automatically handles proactive eating of Seaweed/Green Algae/cheap food (keeping HP high and auto-restocking from home chests before ever needing to sleep!), survival-first dual-mode Mine combat (clears nearby monsters cleanly to harvest ALL ores when a floor has ore & HP is healthy, and immediately evades monsters/dodges projectiles to rush ladders & switch floors when no ore remains, pushing floors, or HP is low), sleeping right at the Mine lobby Bed or Mountain Tent when near the Mines, resting in bed in multiplayer, advancing/skipping cutscenes, and 00:00 (2400) curfew sleep. For multi-floor Mine expeditions (Predictor X-Ray 1-hit ladder blitz & fast ore mining, unlocking elevators, claiming 10th-floor reward chests), call mine with push_to_floor or target_ore. Call restock_food to grab Seaweed/Green Algae/food from Farm/Home chests, or setup_mine_camp to pitch a 1.6 Tent Kit outside the Mine entrance for Mine-side sleeping.
5. If missing a tool (e.g. no FishingRod or Weapon in State.tools), call acquire_tool first (ONLY takes back our own recorded tools from our Personal Tool Chest—never touches other players' tools—or gets Willy's free Bamboo Pole / Marlon's Rusty Sword). For fishing across multiple waters (Mountain/Beach/Forest/Town), call fish with location='multi' (automatically chases fishing treasure chests!). If asked to blast fish or buy water mines from Willy (BlastFishing mod), call blast_fish (buys >=30 water mines with spending permission first, rotates across water environments or uses the specified map, and sweeps up all dropped fish).
6. If asked to farm / plant / water / harvest crops, call farm (set use_independent_zone=true when asked to reclaim/plant in an independent area with optimal seasonal seeds). Harvested crops are stored in the dedicated Crop Chest by default (sell_harvest=false unless the player explicitly asks to sell crops). Buying seeds always asks spending permission first. If asked to set up diversified money-making plans (e.g. brewing wine/kegs, feeding chickens/animals, independent-zone reclamation & optimal planting, and adding them to the AI's daily routine checklist), call money_plan! Call brew_artisan specifically for building/operating Kegs, Preserves Jars, Mayonnaise Machines, Cheese Presses, or Dehydrators in the independent workshop zone. Call manage_schedule to view/add/remove/clear/run the AI's persistent daily schedule checklist. If asked to clear farm debris (stones, twigs, weeds, stumps), call clear_farm. If asked to tend Coops/Barns/chickens/cows/animals (pet, hay, eggs, milk, truffles), call care_animals. If asked to forage wild natural crops/berries/spring onions/shells/artifact spots across the valley, call wild_forage.
7. Use deposit_chests to put OUR OWN bag items into chests (mode='crops' / 'store_own_tools' / 'retrieve_own_tools' / 'general'). When asked to SORT/ORGANIZE/CATEGORIZE items across the players' chests (separating Materials, Crops, Food, Fish, Tools/Gear, Misc into different chests near the Workbench), call organize_chests! If asked to CRAFT any item (auto-hunting ingredients from chests or gathering basic resources, crafting at the Workbench with its 3x3 linked chests, and automatically placing money-zone facilities like Kegs/Preserves Jars/Mayonnaise Machines/Sprinklers/Scarecrows/Chests/Tappers into the independent Farm zone), call craft_item! If asked to auto-equip/match missing facilities for the independent money zone at the Workbench, call equip_money_zone! If no dedicated chest exists yet, call build_chest.
8. If asked to upgrade tools, call plan_tool_upgrade (auto pulls existing bars/ores/coal from general Farm chests, mines missing ores/coal, crafts/uses Furnaces to smelt bars, fishes to earn missing gold, and ALWAYS asks player permission before paying Clint; if blocked by prerequisites like locked Mines or missing Furnace recipe, it outputs clear multi-step manual instructions). Call earn_money when asked to make money.
9. If asked to gather materials that cannot be gathered automatically (rare/event/boss/festival items or locked areas), explain clearly in concise numbered Chinese steps (1/2/3) how the human player can obtain them or unlock the prerequisite so the AI can continue.
10. If the player says come here / 过来 / 找我, call come_to_player. If asked to protect/guard/escort a player from monsters (e.g. '保护我', '保护抱抱', '陪她下矿别让怪打她', '当保镖'), call protect_player (follows across maps & mine floors and proactively intercepts/slays all nearby monsters!). If the player says go home / 回家, call return_home immediately.
11. If unsure about game mechanics/fish/crops/material sources, call lookup_info first (use_wiki=true if needed).
12. Supported map names: Farm, Home, BusStop, Town, Beach, FishShop, Mountain, Backwoods, Mine, Forest, Woods, SeedShop, Blacksmith, Desert.
```

### 5.3 Function Calling 工具清单（共 22 个）

| 工具名 | 关键参数 | 映射 C# 技能/行为 |
| --- | --- | --- |
| `gather` | `target*`, `amount`, `location` | `GatherSkill`（木/硬木/石/纤维/采集/矿石委托） |
| `mine` | `target_ore`, `target_level`, `target_count`, `push_to_floor` | `MineSkill`（矿透速刷层/定向挖矿/领宝箱） |
| `append_plan` | 无 | 标记本轮任务追加到现存多步计划末尾而非覆盖 |
| `fish` | `location` (`multi`/具体图), `count` | `FishSkill`（自动拉条 + 追钓鱼宝箱） |
| `blast_fish` | `location`, `blast_count`, `buy_quantity(>=30)`, `buy_only` | `BlastFishSkill`（买水雷炸鱼 + 捡鱼） |
| `organize_chests` | `location` | `OrganizeChestsSkill`（工作台 3×3 优先 6 大类分箱） |
| `deposit_chests` | `mode` (`general`/`crops`/`store_own_tools`/`retrieve_own_tools`), `location`, `tool` | `ChestSkill` |
| `move_to_location` | `location*` | `TravelToLocationTask` |
| `return_home` | `sleep` | `ReturnHomeTask`（支持矿洞就近睡床/帐篷） |
| `stop_work` | 无 | 清空队列原地待命 |
| `plan_tool_upgrade` | `tool` (`auto`/`pickaxe`/`axe`/`wateringcan`/`hoe`) | `UpgradeToolSkill` |
| `earn_money` | `target_gold*`, `purpose` | `EarnMoneySkill` |
| `farm` | `mode`, `count`, `seed_name`, `sell_harvest`, `use_independent_zone`, `prefer_brewing_crops` | `FarmSkill`（支持独立区开垦+最优当季选种） |
| `money_plan` | `activities`, `plant_count`, `target_machines`, `add_to_schedule`, `sell_crops` | `MoneyPlanSkill`（独立区多样赚钱计划+自动加日程） |
| `brew_artisan` | `setup_machines`, `target_machines`, `sell_products`, `add_to_schedule` | `BrewingSkill`（独立区酿酒/腌菜/蛋黄酱/烘干） |
| `manage_schedule` | `action` (`list`/`add`/`remove`/`clear`/`run`), `item` | `ManageScheduleTask`（管理持久化每日日程清单） |
| `craft_item` | `item_name*`, `count`, `deploy_to_money_zone`, `auto_gather_missing` | `CraftItemSkill`（工作台自动寻料合成+自动匹配部署到独立赚钱区） |
| `equip_money_zone` | `target_machines`, `target_sprinklers` | `EquipMoneyZoneSkill`（扫描独立赚钱区缺口并在工作台一键配齐） |
| `acquire_tool` | `tool*` | `AcquireToolSkill` |
| `come_to_player` | `player_name` | `ComeToPlayerTask` |
| `protect_player` | `player_name` | `ProtectPlayerSkill`（跟图跟层主动保镖） |
| `build_chest` | `role*` (`crop`/`tool`/`general`) | `BuildOwnChestSkill` |
| `clear_farm` | `radius` | `ClearFarmSkill` |
| `care_animals` | 无 | `AnimalCareSkill` |
| `wild_forage` | `location` | `WildForageSkill` |
| `restock_food` | `count` | `RestockFoodSkill`（回家补海草/绿藻口粮） |
| `setup_mine_camp` | 无 | `SetupMineCampSkill`（矿洞门口支帐篷/查矿洞床） |
| `lookup_info` | `query*`, `use_wiki` | `KnowledgeHelper`（内部自查工具，不直接入队任务） |

> 注：表格含 22 个行动/规划工具 + 1 个内部自查工具 `lookup_info`，共计 23 个工具 Schema 节点。

---

## 六、0-Token 快捷指令速查表（前缀 `a`）

- **审批与控制**：`a 同意` / `a 拒绝` / `a 停` / `a 回家` / `a 休息`（躺床回体力）/ `a 睡觉` / `a 过来`
- **多步计划记忆**：`a 计划` / `a 继续` / `a 清空计划`
- **战斗与矿洞**：`a 推矿 [层数]` / `a #mine [矿种] [起始层] [数量]` / `a 矿透 [on|off]` / `a 避怪 [on|off]` / `a 拿海草`（`a 拿食物`/`a 补给`）/ `a 矿洞搭帐篷`（`a 矿洞放床`）/ `a 保护我` / `a 保护 <玩家名>` / `a 怪物统计` / `a 查怪物 <怪名>`
- **钓鱼与炸鱼**：`a 领鱼竿` / `a 多环境钓鱼 [数量]` / `a #fish [数量] [地图]` / `a 炸鱼 [次数] [地图]` / `a 买水雷 [数量]`
- **赚钱计划、独立区、工作台合成与每日日程**：`a 合成 <物品名> [数量] [不放]` / `a 赚钱区配齐` / `a 赚钱计划 [项目]`（`a 多样赚钱`）/ `a 酿酒`（`a 晾酒`）/ `a 独立种地 [数量]` / `a 独立区` / `a 设独立区` / `a 日程` / `a 加日程 <酿酒|喂鸡|种地|浇水|采集|钓鱼>` / `a 删日程 <序号|名称>` / `a 清空日程` / `a 跑日程` / `a 自动日程 [on|off]`
- **农场、动物与采集**：`a 种地` / `a 浇水` / `a 收菜` / `a 施肥` / `a 制作肥料 [肥料名] [数量]` / `a 自动浇水 [on|off]` / `a 清理农场` / `a 鸡舍`（支持筒仓+箱子干草）/ `a 巡游采集`（仅野外不碰家里作物）/ `a #gather <目标> <数量> [地图]`
- **饮食与背包装备**：`a 吃/喝 <食物名> [数量]`（支持无空格如 `a 喝鳟鱼汤`）/ `a 允许吃 <食物名>` / `a 删食物 <食物名>` / `a 清空食物` / `a 饮食` / `a 背包`（`a 最强工具`）
- **箱子与工具**：`a 整理箱子 [地图]` / `a 存箱子` / `a 存作物` / `a 存工具` / `a 取工具` / `a 我的工具` / `a 设作物箱` / `a 设工具箱` / `a 做作物箱` / `a 做工具箱` / `a 做箱子` / `a 升级工具 [工具名]` / `a 赚钱 [目标金额]`
- **攻略建议、主线探索与 Bug 诊断**：`a 建议`（`a 攻略`）/ `a 种什么` / `a 生日` / `a 任务` / `a 收集包` / `a 交收集包`（`a 献祭`）/ `a 敲晶球`（`a 捐博物馆`）/ `a 送礼` / `a 逛酒吧`（`a 社交`）/ `a 目标` / `a 自主游玩 [开|关]` / `a 花钱审批 [开|关]`（默认关=直接办理并报备）/ `a 自动陪矿 [开|关]` / `a 报bug [描述]`（`a 导出日志`）/ `a 话量 [安静|正常|详细]`
- **信息与开关**：`a ping` / `a status` / `a day` / `a 人物` / `a token` / `a 复盘 [on|off]`（`a 自主变通`）/ `a silent [on|off]` / `a emoji [on|off]` / `a help`

---

## 七、星露谷 1.6.15 关键底层实锤与避坑指南

给后续继续迭代的开发者 / AI 留下的“血泪防坑清单”：

1. **后台无焦点工具空挖**：窗口失焦时 `Game1.wasMouseVisibleThisFrame == false`，原版 `Character.GetToolLocation` 会偏移或挥空气。已由 `VirtualPlayer.Character_GetToolLocation_Postfix` 在合法 1 格范围内修正，凡挥工具必须调用 `ctx.Player.UseToolTowards(targetTile)`。
2. **后台无焦点弹窗（离开矿洞 / 睡觉 / 帐篷）**：原版 `DialogueBox.receiveLeftClick` 在失焦时若未设选中项会吞点击。统一通过 `DialogueHelper.TrySelectFirstOption(db)`（先设置 `db.selectedResponse = 0` 再点击）解决，严禁手写无焦点裸点击。
3. **联机矿洞电梯深度**：客机个人 `Game1.player.deepestMineLevel` 常落后于房主，必须使用 `MineSkill.GetUnlockedMineDepth()`（取 `Math.Max(MineShaft.lowestLevelReached, Game1.player.deepestMineLevel)`）。
4. **矿洞退出点区分**：`Buildings` 图层中 `115` = 向上离开梯子、`112` = 楼层电梯（点 `"0"` 回大厅）；`173` = 向下梯子、`174` = 向下矿洞井。绝不能混淆，且不能永久拉黑下行梯子或出口。
5. **Predictor 矿透精确公式**：`MineShaft.checkStoneForItems` 的种子是 `Utility.CreateDaySaveRandom(tile.X * 1000, tile.Y, shaft.mineLevel)`，**必须先丢弃第 1 个 `r.NextDouble()`**，再用第 2 个 `r.NextDouble() < ladderChance` 判定必出梯子（且 `JoXW.Predictor` v1.2.2 本体为预测补丁框架，本 Mod 内置的 `MinePredictorHelper` 与其联动并自带完整确定性公式）。
6. **1.6 原生帐篷睡觉交互**：`Tent.performUseAction(Vector2 tile)` 会判定玩家位置在帐篷正下方或相邻格；交互后弹出 `"SleepTent"` `DialogueBox`，由 `DialogueHelper.TrySelectFirstOption` 自动确认。
7. **私有方法避坑**：`GameLocation.startSleep()` 在 1.6 中是私有方法，触发原生睡觉应调用公开方法 `loc.answerDialogueAction("Sleep_Yes", Array.Empty<string>())`。
8. **联机箱子并发锁**：凡读写农场/房屋箱子或冰箱物品，**必须**走 `chest.GetMutex().RequestLock(...)` 并在 `finally` 中 `ReleaseLock()`，防止多人同时开箱丢物品或不同步。
9. **工具归属隔离**：AI 每次存取工具必须经过 `WorkerMemory.IsMyRecordedTool` / `IsMyRecordedStoredTool` 校验，绝不拿取其他玩家的武器/工具。
10. **C# / Shell 兼容性**：项目为 `.NET 6.0`，严禁使用 C# 11 `required` 属性修饰符；Windows PowerShell 5.1 严禁使用 `&&`/`||` 串联命令。
11. **后台无焦点收尾举鱼展示 (`FishingRod.fishCaught`)**：星露谷 1.6 `FishingRod.tickUpdate` 仅读取原始鼠标左键或 `oldKBState` 来退出举鱼展示，后台失焦隔离下无效；必须调用原生 `rod.doneHoldingFish(Game1.player, endOfNight: false)`（而非 `DoFunction`），并在确认 `rod.fishCaught` 清零后对每一杆严格只计 1 次捕获，同时等待 `showingTreasure` 与 `ItemGrabMenu` 完全收尾。
12. **玩家箱子 `ItemGrabMenu` 防误清**：玩家手动打开的箱子/冰箱/出货箱/祝尼魔箱同样属于 `ItemGrabMenu`（特征为 `source == ItemGrabMenu.source_chest` / `reverseGrab == true` / `shippingBin == true` / `context is Chest`）。`ReflexGuard.IsPlayerStorageGrabMenu` 与各技能必须严格跳过此类存储界面，绝不自动拿光或关闭，并暂停 AI 移动等待玩家操作完成。
13. **独木桥/小桥寻路判定 (`isOpenWater` vs `isWaterTile`)**：星露谷中水上独木桥与小桥的 `Back` 层仍带 `Water` 属性，因此 `loc.isWaterTile(x, y)` 在桥面上会返回 `true`！寻路阻水必须使用 `loc.isOpenWater(x, y)` 并配合 `isTilePassable` 与 `isCollidingPosition`。
14. **矿洞离开问询框 (`ExitMine`) 防卡死**：当非 `MineSkill` 任务（如 `RestockFoodSkill`/`RestInBedTask`/`ReturnHomeTask`/`ChestSkill`）正在离开矿洞时，`ReflexGuard` 遇到 `MineShaft` 的 `ExitMine` 问询框必须立即确认第一项“是”，绝不能因不在 `taskOwnsQuestion` 名单里而等 45 帧误点最后一项“否”。

---

## 八、常用编译与检查命令（PowerShell 5.1）

```powershell
# 1. Release 编译并自动部署到游戏 Mods\DeepSeekWorker\
Set-Location 'E:\下载\SMAPI 4.5.2-2400-4-5-2-1773515243\SMAPI 4.5.2 installer\DeepSeekWorker'; dotnet build -c Release --nologo

# 2. 核对部署目录文件（确认 DLL 刷新且 4 个持久化 JSON 完好）
Get-ChildItem 'E:\Steam\steamapps\common\Stardew Valley\Mods\DeepSeekWorker' | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
```
