# P9.1 / P9.2 主动式调查真实模型与浏览器端到端验证报告

- **验证日期**：2026-11-27
- **模型与链路**：`OpenAiCompatible` · `gpt-6.2-sol`（`investigation-advice-v3.20`）
- **外部请求授权账本**：`artifacts/investigation-quality/p9_20261127_50/ledger.jsonl`
  - **授权上限**：50 次
  - **已预留 / 使用**：**11 次**（序列 1–11）
  - **剩余额度**：**39 次**

---

## 1. 分层验证结论汇总

按照仓库工程约束，离线确定性检查、真实模型隔离库 API 验收与全栈浏览器端到端联调分别报告：

| 层级 | 范围与条件 | 外部模型调用 | 结果 |
| --- | --- | --- | --- |
| 离线与 Fake 隔离库 | `PlantOps.sln` 全量回归（`plantops_tests` schema `p9_full_20261127`，commit `b7ee025`）+ 前端构建/单测 + 3 项安全与账本防护脚本 | 0 | 后端 **912 通过 / 0 失败 / 14 跳过**（共 926 项）；前端 **63 通过 / 0 失败**；3 项防护脚本全部 PASS |
| 真实模型 API 验收 | `ProactiveInvestigationLiveTests` 3 场景（`deploy/Test-ProactiveReal.ps1`，`plantops_tests` 隔离库） | 5 次（Seq 1–5） | **3 / 3 通过**，反例场景保持 0 次外部请求 |
| 浏览器端到端（SSE 开启） | 前两次全栈尝试（`AI__StreamResponses=true`，`plantops_tests` schemas `p9_browser_20261127` / `_b`） | 4 次（Seq 6–9） | **失败（第 2 轮 SSE 缺 `[DONE]` 断流）**，无 `src/` 代码缺陷；详见第 4 节根因定位 |
| 浏览器端到端（默认非流式） | 第三次全栈联调（`AI__StreamResponses=false`，本地 `plantops` 库 `public`） | 2 次（Seq 10–11） | **全流程通过**：策略启用 → 主动触发 → `调查完成` → 人工审批建单 `WO-1ec75f93d551421f861e23dceb96ad5e`，告警保持 `未确认` |

---

## 2. 账本明细（`p9_20261127_50/ledger.jsonl`）

| 序列 | UTC 时间 | 所属运行 | 配置模式 | 消耗 | 结果 |
| --- | --- | --- | --- | --- | --- |
| 1–3 | `07:47:28Z`–`07:48:08Z` | `p9_20261127_proc_acl` (`ProcedureAclDemo`) | `StreamResponses=true` | 3 | PASS（3/3 HTTP 200） |
| 4–5 | `07:49:45Z`–`07:50:05Z` | `p9_20261127_budget_cool` (`BudgetCooldown`) | `StreamResponses=true` | 2 | PASS（2/2 HTTP 200，冷却与超预算均为 0 外部调用） |
| — | — | `p9_20261127_counterexamples` (`ZeroCallCounterexamples`) | — | 0 | PASS（`aiRunsCount=0`） |
| 6–7 | `07:54:34Z`–`07:55:09Z` | Browser Attempt 1 (`p9_browser_20261127`) | `StreamResponses=true` | 2 | 第 1 轮 200（5 工具），第 2 轮 `InvalidResponse; stage=missing-done`（515,539 B / 2,517 events / 91s） |
| 8–9 | `08:02:38Z`–`08:02:54Z` | Browser Attempt 2 (`p9_browser_20261127_b`) | `StreamResponses=true` | 2 | 第 1 轮 200（5 工具），第 2 轮 `InvalidResponse; stage=missing-done`（130,275 B / 637 events / 15.3s） |
| 10–11 | `08:34:35Z`–`08:34:42Z` | Browser Attempt 3 (`plantops` / `public`) | `StreamResponses=false` | 2 | **PASS**（2 轮 / 6 工具 / 草稿工单已建 / 告警未确认） |

---

## 3. 真实模型隔离库验收（`ProactiveInvestigationLiveTests`）

执行入口：`deploy/Test-ProactiveReal.ps1`，测试类：`tests/PlantOps.Tests/ProactiveInvestigationLiveTests.cs`。

1. **`RealProactivePublishedProcedureAndAclIsolation`（`-Mode ProcedureAclDemo`，Run `p9_20261127_proc_acl`）**
   - 消耗 **3** 次真实请求，全部 HTTP 200。
   - `gpt-6.2-sol` 自主完成只读工具调用及 `search_documents`，按授权仅检索并引用 `PlantReaders` 已发布规程（`E17`、`E18`）。
   - ACL 隔离与只读边界验证：`canaryInCapturedRequests=false`、`canaryInRun=false`、`alarmAcknowledgedAt=null`；工单建议保守保持 `NeedsInformation`（未擅自创建草稿）。
2. **`RealProactiveNoProcedureCooldownAndDailyBudget`（`-Mode BudgetCooldown`，Run `p9_20261127_budget_cool`）**
   - 无文档状态下首个可信告警完成 2 轮真实调用，输出合规 `v3.20` 建议。
   - 冷却窗口内第二次同源候选抑制为 `Outcome="None"`，**0** 次外部请求。
   - 达到当日配额上限后触发人工退回：`Outcome="DeferredManual"`、`Reason="PlantDailyBudgetExhausted"`，**0** 次外部请求。
3. **`RealProactiveCounterexamplesMakeZeroExternalCalls`（`-Mode ZeroCallCounterexamples`，Run `p9_20261127_counterexamples`）**
   - 覆盖 `Bad`/`Uncertain`/采样缺口仅观测、分派前状态变更为不可信（`DataUntrustedAtDispatch`）、North 未授权设备（`AssetNotAllowed`）、跨厂 South（`PolicyDisabled`）以及 `GlobalKillSwitch=true`（`PolicyDisabled`）。
   - 全程 `sendsDelta=0`、`aiRunsCount=0`。

---

## 4. 浏览器端到端联调与流式问题定位

### 4.1 前两次 SSE 失败根因定位

前两次尝试（`p9_browser_20261127` 与 `p9_browser_20261127_b`）在 Worker 第 1 轮均正常获得 HTTP 200 并执行 5 次工具调用，但在第 2 轮长输出时分别于 **91s（515,539 B，2,517 个事件）** 与 **15.3s（130,275 B，637 个事件）** 报错：`AI stream failed: InvalidResponse; stage=missing-done; finish=False; usage=False`。

核对 [`AiOptions.cs`](../../src/PlantOps.AI/AiOptions.cs)、[`SseCompletionReader.cs`](../../src/PlantOps.AI/SseCompletionReader.cs) 与 [`OpenAiCompatibleGateway.cs`](../../src/PlantOps.AI/OpenAiCompatibleGateway.cs) 确认：
- 生产与本地配置默认值 `AiOptions.StreamResponses` 为 **`false`**（仅前两次临时启动脚本显式覆写了 `AI__StreamResponses=true`）。
- 上游中继在 SSE 模式下于发送 `finish_reason` 与 `data: [DONE]` 前正常关闭连接（EOF）；`SseCompletionReader` 将其按契约识别为 `missing-done -> LlmFailure.InvalidResponse`，网关按设计不对截断响应自动重试。
- 将临时进程切换回默认非流式 JSON 完成（`AI__StreamResponses=false`）后问题消除，**无需修改任何 `src/` 源码**。

### 4.2 第三次端到端通过实录（`AI__StreamResponses=false`）

> 注：因 `deploy/Use-LocalDatabase.ps1` 固定连接本地 `Database=plantops`（无 `-Schema` 参数），第三次浏览器联调实际运行于本地开发库 `plantops`（`public` schema），而非 `plantops_tests` 子 schema。

1. **配置与主动触发（`/settings`）**
   - 管理员 `admin` 登录后在 `/settings` 开启 North 厂 `P-101 · Cooling Pump P-101` 主动调查，每日预算设为 `2`（冷却 `300` s、并发上限 `1`、候选 TTL `900` s、语言 `zh-CN`），状态由 `未启用` 切换为 `已启用 · 今日已用 0/2 次`。
   - 实时仿真触发可信告警 `a83c4383-0b43-4bba-a763-9cd1bbf118e6`（`VIBRATION_RMS`，`12.6 mm/s`）后，Worker 主动角色 `worker:proactive-investigator` 分派 `AiRun` `c9621a7b-8456-404b-a021-16bbb81f032e`，设置页更新为 `今日已用 1/2 次`，候选行状态为 `已发起调查`（`DispatchedToReadOnlyInvestigation`）。
2. **调查结果与人机边界（`/alarms`）**
   - 告警详情显示 `系统主动调查` 标签、`模型 gpt-6.2-sol`、`调查完成`、只读边界与人工审批提示、结构化 `v3` 发现（`F1`–`F9`）、信息缺口（`G1`–`G4`）、建议（`R1`–`R4`）及 `28` 项证据；告警状态保持 `未确认`。
3. **人工审批建单闭环**
   - 页面出现 `可形成工单草稿` 与 `准备调查工单草稿` 按钮；工程师保存提案 `e75879d9-88a0-4de3-8d44-bf636dba06e7` 并点击 `确认创建工单` 后生成草稿工单 **`WO-1ec75f93d551421f861e23dceb96ad5e`**（`P-101 振动告警证据核查 · Draft`），且原告警仍保持 `未确认`。
4. **PostgreSQL 交叉核查（`plantops` `public`，记录留存于 `artifacts/investigation-quality/p9_20261127_50/browser_c_run_record.txt`）**
   - `AiRuns`：`Id=c9621a7b-8456-404b-a021-16bbb81f032e`，`TriggerMode=Proactive`，`ProactiveCandidateEventId=4db87247-efd1-457b-8553-db823914adc5`，`Status=Succeeded`，`Model=gpt-6.2-sol`，`PromptVersion=investigation-advice-v3.20`，`ModelRounds=2`，`ToolCalls=6`，`InputTokens=17013`，`OutputTokens=1572`。
   - `ProactiveCandidateEvents`：后续第二次 `P-101` 告警（`f0c49d7d-1403-403b-94d5-d0377d228b4c`）被抑制为 `SuppressedCooldown / CooldownActive`（`AiRunId=null`）；South 厂不确定质量测量仅记录为 `ObservedOnly / MeasurementChainOnlyNoAiRun`。
   - `Alarms`：两条相关告警的 `AcknowledgedAt` 与 `AcknowledgedByUserId` 均为 `NULL`。
   - `AuditLogs`：完整记录 `Create ProactivePolicy` → `Raised Alarm` → `DispatchAiRun ProactiveCandidate (worker:proactive-investigator)` → `Create/Edit/Execute ActionProposal` → `Create WorkOrder`。
