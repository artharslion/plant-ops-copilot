# Plant Ops Copilot 开发计划

源码与验收状态核对至 2026-12-02，当前 Prompt 为 `investigation-advice-v3.21`。P5–P9 沿用既有编号，近期交付与长期目标见第 1 节。

## 1. 定位、边界与阶段顺序

### Portfolio MVP（近期面试作品）

作品集聚焦同一台设备的一次维护决策：由工程师从可信告警发起调查，Agent 按需只读取证，工程师核对证据、审批建单并记录处理结果。[项目目标与完成条件](PROJECT_SPEC.md#作品集的完成条件)

| 顺序 | 投入项与当前状态 | 完成核查标准与说明 |
| --- | --- | --- |
| 1 | **已完成 Fake（v3.14）与真实模型（v3.14 / v3.16）同案闭环。** P-101 告警均经浏览器审批、建单并关闭，维修历史与审计可回查。[真实模型关闭回执](docs/reports/PORTFOLIO_FOLLOWUP_READS.md) · [Fake 同案记录](docs/reports/PORTFOLIO_WORK_ORDER_CASE.md) | 从同一告警查到 AiRun、证据、确认回执与工单 ID（确认前 0 工单、确认后唯一 Draft、关闭后 v5 维修历史）。当前 `v3.19`（含 `IndustrialSim` 死锁修复 `61a2c10`）已部署并验收于 GCP Always Free `e2-micro`（`https://35-212-143-24.sslip.io`，`AI__Provider=Fake`，[GCP 部署与验证](deploy/gcp/README.md#2026-11-24-至-2026-11-26-部署与验证记录)）；原 Northflank 演示仍固定于 `2026-10-29` 镜像。 |
| 2 | **对比传统排查与 AI 辅助排查（P8 支撑 P6）：拆分为作品集基线与独立盲测增强。** | **作品集基线（Portfolio Ready）**：使用公开外部事故改编的可复现案例（如 CSB CAPECO 储罐三变体 [储罐仪表对照](docs/reports/TANK_INSTRUMENT_REVIEW.md)）展示“人工查表 vs AI 取证”的差异，同时如实注明独立盲测样本为 0。<br>**独立盲测增强（不阻塞 MVP 封版与 P7/P9）**：后续有独立评审者提供未调优案例时，按 [同案评审表](docs/PORTFOLIO_PAIRED_REVIEW.md) 与 [语义评审矩阵](docs/AI_INVESTIGATION_QUALITY.md#p6-semantic-review-matrix) 补齐工程师首答与盲评计数。 |
| 3 | **真实模型可用性与结构拒单前置问题已定位并完成 `gpt-6.2-sol` 复验；可继续按需补充同案浏览器闭环或推进 P9。** | `v3.20` 已修复三大阻断：(1) 显式 429/5xx 拒绝释放未用 token 预留，使 `MaxRetries = 1/2` 指数退避重试在满输出预算下真实生效；(2) 修复 `InvestigationAdviceContract` 在 `$ref` 节点附加同级 `description` 导致的 HTTP 400 / 流式 HTTP 502；(3) `findings` 与引用列表上限放宽至 12 项并默认切换 `gpt-6.2-sol`。2026-11-27 修复后 6 次真实调查（储罐三变体 + 有规程/空检索/恢复 Agent）13/13 请求全部 HTTP 200，0 拒单；`EmptyProcedure` 因模型保守给出 `NeedsInformation` 未产生草稿而未满足原测试草稿断言。 |

以上三项构成面试作品交付范围，沿用模块化单体、两项服务与 PostgreSQL。对照结果按实际案例报告，现场准确率与节省工时尚无实测依据。

### Long-term Vision（长期产品愿景）

- **主动式 Agent（P9）是平台核心目标**：确定性异常触发候选事件，经去重与预算闸门后在授权范围内自动发起只读调查，向工程师提交可追溯建议；关键业务操作保留人工审批。作品集基线收口后即可从 P9.1 候选事件推进。
- **工业 PDF 手册与规程（P7）**：解析文本 PDF 并索引物理页码与章节，供调查按版本和页码引用；当前 PDF 保留原文件并标记 `NeedsText`。
- **真实设备验证**：取得授权脱敏的历史故障与维修记录后，按故障当时可见数据重建案例，交由独立评审者核对假设依据与检查区分作用。

### Optional Enhancements（按实测收益选择）

向量数据库、embedding 与混合检索属 P7.4 可选项：先以关键词检索为基线，在同一手册语料与标注查询上比较召回、页码引用准确性与成本后再决定。

## 2. 代码核对与已有能力

| 范围 | 源码与证据边界 | 可核查入口 |
| --- | --- | --- |
| P1–P4 业务与审批 | 资产、规则、ACL、工单与审批幂等/撤权/回滚已实现并有集成验证；工单独立验证到填写结果和关闭，备注有 API 验证（完整浏览器确认仍开放）。 | [审批验证](docs/archive/P4_WORK_ORDER_VALIDATION.md#verification) · [备注验证](docs/archive/P4_NOTE_VALIDATION.md#verification) · [工单测试](tests/PlantOps.Tests/WorkOrderTests.cs) |
| P5 最小链路 | 受控多点 OPC UA、普通 Worker 入库、P-101 三点及储罐 `m` / `m3/h` 映射、有限停服与数据库暂停恢复；含 `deploy/Test-TankInvestigation.ps1` 复验入口。 | [集成边界](docs/OPCUA_INTEGRATION.md) · [三点协议验证](docs/reports/INDUSTRIALSIM_RUNTIME_VALIDATION.md) · [储罐映射测试](tests/PlantOps.Tests/OpcUaMetadataTests.cs) |
| P6 证据与 v3.20 输出 | 逐点可信度、当前/事件/恢复窗口、原始升温与**末段连续相等样本区间**派生事实、按需只读工具、聚焦引用约束（`findings` 与引用列表 ≤ 12 项）、Draft-07 `$ref` 无同级关键字校验、受控重试、冻结证据与引用核查；Host 注册 `InvestigationEngine`。 | [v3 契约](docs/INVESTIGATION_RESPONSE_V3.md) · [证据质量](docs/AI_INVESTIGATION_QUALITY.md) · [引擎实现](src/PlantOps.AI/InvestigationEngine.cs) · [引擎测试](tests/PlantOps.Tests/InvestigationAdviceTests.cs) |
| P7.1 文本 PDF 索引与定位 | 基于 `PdfPig 0.1.16` 的 `pdf-v1` 文本 PDF 提取、物理页码范围（`StartPage` / `EndPage`）、书签/标题章节切分、可配置上限（100 页 / 30 s / 1 MiB 文本 / 512 片段）与片段 SHA-256；Worker 异步租约/重试索引（`DocumentIndexingService` / `DocumentIndexingWorker`），扫描/加密/损坏/超限显式标为 `NeedsText` / `Failed` / `TooLarge` 且保留原文件下载；与 `text-v1` 共存并记录 `document-search` 策略快照。已完成离线单测（16/16）与 `plantops_tests` 隔离库定向集成验证（合计 44/44 通过，0 次外部模型调用）。 | [PDF 解析契约](src/PlantOps.Application/Knowledge/PdfDocumentParsingContracts.cs) · [PdfPig 解析器](src/PlantOps.Infrastructure/Knowledge/PdfPigDocumentParser.cs) · [后台索引服务](src/PlantOps.Infrastructure/Knowledge/DocumentIndexingService.cs) · [解析测试](tests/PlantOps.Tests/PdfDocumentParserTests.cs) · [索引集成测试](tests/PlantOps.Tests/PdfDocumentIndexingTests.cs) |
| P7.2–P7.3 PDF 相关性排序与调查引用闭环 | 实现 `asset-weighted-synonym-v2` 检索排序（同设备资料优先、`IsAssetSpecific` 加权、标题/章节加权、19 组受控中英文工业同义词、同文档 SHA-256 去重与多文档混排上限）；`v3.21` 调查证据与前端引用展开完整保留物理页码（`StartPage`/`EndPage` / `PrintedPageLabel`）、章节、`DownloadPath` 与完整规程段落（仅极端紧预算时二分保底截断 ≥ 120 字符，并先降载次要关联趋势）；`get_maintenance_history` 显式输出在途工单编号/状态/起止时间/结果摘录，配合 `NotRecommended` 与 `append-note` 防止重复建单。离线/脚本与 `plantops_tests` 隔离库回归验证 521/521 通过（13 项实模型测试跳过，含 12 条多页文本 PDF 基准与 5 类真实工业事故改编场景，0 次付费外部模型调用）。 | [排序与同义词](src/PlantOps.Application/Knowledge/DocumentSearchScoring.cs) · [检索服务](src/PlantOps.Infrastructure/Knowledge/DocumentEvidenceService.cs) · [预算投影](src/PlantOps.AI/InvestigationEvidenceProjection.cs) · [检索基准测试](tests/PlantOps.Tests/PdfRetrievalBenchmarkTests.cs) · [五类场景验证](tests/PlantOps.Tests/IndustrialScenarioSuiteTests.cs) · [公开语料清单](tests/fixtures/p7-knowledge/manifest.json) |
| P8 已有增量 | 运行版本/hash、用量来源、外部请求额度账本、逐轮工具供应与模型选择元数据（缺失保持未知）、离线汇总与可见仿真夹具回放。 | [调查诊断](docs/INVESTIGATION_DIAGNOSTICS.md) · [可见仿真记录](docs/INVESTIGATION_VISIBLE_FIXTURES.md) |
| P9.1 / P9.2 主动式调查基线 | 无模型候选事件持久化（可信告警与坏值/断流观测分离、去重键/冷却/TTL 持久化）与受控自动只读调查（默认关闭、策略白名单、只读系统身份 `worker:proactive-investigator`、并发与每日预算闸门、退回人工与工程师接手建单）；已完成全量离线/Fake 回归、3 项 `gpt-6.2-sol` 实时 API 验收与全栈浏览器 E2E 审批建单闭环。 | [候选与策略契约](src/PlantOps.Application/Proactive/ProactiveContracts.cs) · [候选与分派实现](src/PlantOps.Infrastructure/Proactive/ProactiveInvestigationService.cs) · [P9 验证报告](docs/reports/P9_PROACTIVE_VALIDATION.md) |

`LegacyInvestigationEngine` 仅保留历史结果展示与回放兼容，不注册为生产调查服务。

## 3. P5：OPC UA 持续采集与实时数据底座

最小三点协议链路及储罐液位/流量映射已交付。未覆盖协议与容量矩阵保留为专项任务，优先级取决于能否改变告警、证据可信度或维护决策。

- **P5.1**：最小证据契约（当前/事件/恢复窗口、逐点可信度、采样/通知/时间来源/连接健康区分及末段连续相等样本）已有调查侧实现；完整版补复杂配置版本历史、投影元数据与完整窗口特征。
- **P5.2 / P5.3**：Bad/Uncertain/陈旧、恒值静默、KeepAlive、健康过期、断开/重连、订阅停发但 Session 保活、Worker 强停重启、PostgreSQL 暂停 12.2 秒恢复均已有离线或真实回环验证；缺失时间戳、未来时间与服务端溢出已有离线检查，仍需补真实协议矩阵与复杂配置反例。[故障反例与数据库恢复](docs/reports/INDUSTRIALSIM_RUNTIME_VALIDATION.md#独立采集故障反例2026-11-18)
- **P5.4**：三点 1 秒采样/发布、30 分钟联合运行（仿真 5,379 次、入库 5,346 条，三次停服与 Namespace 重排、LastGood 保留及浏览器核查）已通过。[运行记录](docs/reports/INDUSTRIALSIM_RUNTIME_VALIDATION.md#p54-三点长时联合运行2026-11-18)
- **P5.5 可选**：核心闭环与本机可靠性通过后，再做外部受信加密 Server 的有限集成验证。

详细验收标准与资源停止条件见 [P5 基线](docs/archive/ROADMAP_20261029.md#3-p5opc-ua-持续采集与实时数据底座)。7 天/90 天满量、完整工业网络与生产证书运维继续延期。

## 4. P6：AI 多源联合调查增强

联合验收使用本机仿真与隔离测试库，详细标准与历史版本记录见 [P6 基线](docs/archive/ROADMAP_20261029.md#4-p6ai-多源联合调查增强) 与 [v3 迭代历史](docs/archive/P6_V3_FOLLOW_UP_20261119.md)。

| 阶段 | 当前基线状态（截至 v3.20） | 关键实测依据与开放问题 |
| --- | --- | --- |
| P6.1 最小联合调查 | 升温、记录恢复、短暂低值、混合质量（Bad 温度 + 可信高振动）及断流重连均有真实协议与模型运行记录；默认模型已切换为 `gpt-6.2-sol`，并修复显式 429/5xx 退避重试与 `$ref` 协议拒单。 | `v3.20` 在 `gpt-6.2-sol` 完成跨恢复区间（`RecordedRecovery`）与储罐复验，修复后 13/13 请求均为 HTTP 200。[v3.14 复验](docs/reports/PORTFOLIO_REAL_MODEL_CASE.md) · [v3.16 复验](docs/reports/PORTFOLIO_FOLLOWUP_READS.md) |
| P6.2 按需只读取证 | v3.16 与 v3.20 在 `gpt-6.2-sol` 均主动调用 `search_documents` 完成有规程与空检索取证；v3.17 收窄轻量决策重复无参读取并增补逐轮工具名诊断。 | `v3.20` `PublishedProcedure` 成功引用规程并生成草稿；`EmptyProcedure` 诚实报告空检索未编造步骤，但模型保守给出 `NeedsInformation`（`draft=null`）导致测试草稿断言失败。[分模型与诊断记录](docs/reports/PORTFOLIO_FOLLOWUP_READS.md) |
| P6.3 可核查联合分析 | v3.18–v3.20 增加末段连续相等样本区间、聚焦引用及 12 项数组上限，完成 CSB CAPECO 储罐三变体全链路复验。 | **2026-11-27 v3.20 复验（`gpt-6.2-sol`，`-MaxRetries 1`）**：进料（9 项发现）、断更、停料三变体 **3/3 全部 Succeeded**，0 次 502、0 次结构拒单；停料案对未设阈值的零流量偏保守（`NeedsInformation`）。[储罐三变体评审](docs/reports/TANK_INSTRUMENT_REVIEW.md#v320-复验与根因收口2026-11-26-至-2026-11-27) |
| P6.4 页面与工单 | Fake（v3.14）与真实模型（v3.14/v3.16 `gpt-6.2-sol`）均已从告警经浏览器确认贯通至工单 Closed，维修历史与审计可回查。 | Pending 提案（如规程未闭合案）保持 0 工单符合契约；`v3.20` 尚未单独补跑一次浏览器闭环。 |

**真实请求账本口径**：历史批次消耗与余量记录已归档至 [历史真实请求账本](docs/reports/REQUEST_LEDGER_HISTORY.md)；历史余量不构成当前会话授权，外部模型调用仍须当次明确授权与预算配置。

## 5. P7：设备知识与 RAG 增强

工业手册与规程多为 PDF。**P7.1–P7.3 已完成离线及 `plantops_tests` 隔离库验证（0 次外部模型调用；实模型端到端语义评估仍单独门禁）**，支持 `pdf-v1` 与 `text-v1` 共存、物理页码与章节提取、`asset-weighted-synonym-v2` 检索排序、调查引用展开及原文件下载，并在搜索/展开/确认环节保持 ACL 与已发布版本实时重查。

| 任务 | 剩余交付与依赖 |
| --- | --- |
| P7.1 | **已完成并核验**：文本 PDF 解析（`PdfPig 0.1.16` / `pdf-v1`）、物理页码/章节、`parserVersion`/hash、Worker 异步租约索引任务；保留 `text-v1` TXT/MD 与旧引用，扫描/加密/损坏/超限文档明确标为 `NeedsText`/`Failed`/`TooLarge`。离线单测 16/16（`DocumentParserTests|PdfDocumentParserTests`）、`plantops_tests` 定向隔离库集成测试 28/28（含 `DocumentTests`、`DocumentEvidenceTests`、`PdfDocumentIndexingTests`、`InvestigationHeatingServiceTests`、`InvestigationOnDemandTests`、`ProactiveInvestigationTests`，合计 44/44 通过，0 次外部模型调用），前端检查与格式/编译均通过。 |
| P7.2 | **已完成确定性/隔离库核验**：`DocumentSearchScoring`（`asset-weighted-synonym-v2`）实现同设备优先（`+10` / 查询置前）、标题/章节高权重（精确/同义词分别加权）、19 组受控中英文工业同义词（ASCII 短词严格边界匹配）、同文档 SHA-256 去重与混排前每文档最多 2 条上限；内置 `DOE-HDBK-1018` 公有领域与 CSB 公开事故改编 5 份多页文本 PDF（`tests/fixtures/p7-knowledge/`，禁止提交厂商 OEM PDF）及 12 条中英文标注基准（`PdfRetrievalBenchmarkTests` 4/4 通过，Top-3 命中与跨设备/角色/撤回/扫描件负例均达标）。实模型语义召回评估仍待授权单独核验。 |
| P7.3 | **已完成确定性/隔离库核验**：`v3.21` 调查证据及模型上下文保留 `DocumentLocation`（版本号、章节、行号、`StartPage`/`EndPage`/`PrintedPageLabel`、`IsAssetSpecific`、`DownloadPath`）与完整规程段落（紧预算下优先降载冗余关联趋势并用二分截断保底 ≥120 字符 + 展开提示）；`get_maintenance_history` 补充在途工单摘要与完成/关闭/告警关联字段；前端 `InvestigationPanel.vue` 新增页码/作用域徽章与版本原文件下载；`IndustrialScenarioSuiteTests` 验证全部 5 类工业场景（在途工单防重追加备注、短期返修升级、真异常 vs 单点漂移竞争假设、抖动冷却去重与复发、清晰/受限/扫描规程校准 `DraftReady`/`NeedsInformation` 与 P9 只读边界），全套确定性回归在 `plantops_tests` 通过 521/521（13 项实模型测试跳过，0 次付费外部模型调用）。 |
| P7.4 可选 | 同语料比较关键词、向量与混合检索，有可测收益再决定 pgvector/embedding，不阻塞文本 PDF |

完整验收基线见 [P7 基线](docs/archive/ROADMAP_20261029.md#5-p7设备知识与-rag-增强)。

## 6. P8：AI 调查评估与可观测性

- **当前测试基线**：`v3.19`（2026-11-24）已完成 3 项安全/账本防护脚本与含隔离测试库 `plantops_tests`（schema `v319_full_20261124`）的全量 .NET 回归：**894 通过、0 失败、14 跳过，共 908 项**（耗时 14 m 2 s，0 次外部模型调用；跳过项为 11 项未启用的真实模型入口、2 项需独立环境变量的回放夹具及 1 项备份恢复专项；原始结果保留于 `artifacts/investigation-quality/v319_full_20261124/v319_full_20261124.trx`）。此前还覆盖 OPC UA 单位映射（39 通过）与证据调整定向回归（54–100 通过）；部署与浏览器全链路另计。[v3.17 历史全量记录](docs/reports/PORTFOLIO_FOLLOWUP_READS.md#最终构建的数据库全量回归与审查) · [v3.19 储罐验证范围](docs/reports/TANK_INSTRUMENT_REVIEW.md#验证范围)
- **P8.1（诊断与汇总）**：已记录逐轮实际提供的工具名、模型选择、HTTP 状态、耗时、用量与检索/解析策略快照；旧记录缺失或截断时保持未知。[诊断字段与离线汇总](docs/INVESTIGATION_DIAGNOSTICS.md)
- **P8.2（可见仿真夹具）**：已有 5 类已知场景及全坏值、撤回规程对照导出，8 项 Fake 隔离库测试通过；独立留出盲测案例仍为 0。[可见仿真记录](docs/INVESTIGATION_VISIBLE_FIXTURES.md)
- **P8.3（语义质量矩阵）**：分开评价事实/引用、关键事实召回、建议语义与模型可用性，禁止仅靠关键词或模型自评通过。
- **P8.4（离线回放）**：已用当前测点策略与 v3 契约回放 8 份已知仿真记录全部通过，修改副本已检出证据摘要变化与无效引用反例。[回放命令与范围](docs/INVESTIGATION_VISIBLE_FIXTURES.md#用当前版本复核已保存的-v3-记录)

完整评分、回放与保留标准见 [P8 基线](docs/archive/ROADMAP_20261029.md#6-p8ai-调查评估与可观测性)。

## 7. P9：主动式工业智能（Proactive Industrial Intelligence）

P9.1 与 P9.2 已完成源码、数据库迁移、全量离线/Fake 回归、`gpt-6.2-sol` 真实模型 API 验收（3/3 通过）与全栈浏览器 E2E 审批建单闭环，详情见 [P9 真实模型与浏览器验证报告](docs/reports/P9_PROACTIVE_VALIDATION.md)：

- **P9.1 主动事件识别（无模型候选事件，已实现并完成离线/隔离库验证）**：持久化 `ProactiveCandidateEvent`（来源、设备/点位/告警/规则版本、时间窗口、去重键、冷却截止与 TTL 过期），对可信新告警记录 `Pending` 候选并执行重启可恢复的去重与冷却抑制；坏值、不确定质量、时间异常、服务端溢出、陈旧样本及采样缺口/断流仅记录 `ObservedOnly` 测量链状态与候选事件，不创建 `AiRun`。
- **P9.2 受控自动调查（最小主动式 Demo，已实现并完成隔离库 Fake 验证）**：默认关闭（逐厂 `ProactivePlantPolicy` + 全局 `Proactive:GlobalKillSwitch`），限定工厂、设备白名单与 `TrustedAlarmRaised` 事件类型；使用只读系统身份 `worker:proactive-investigator`（仅限授权设备与 `PlantReaders` 文档，拒绝目录列表与所有业务写操作）自动发起 `TriggerMode = "Proactive"` 调查；实现基于 PostgreSQL 事务锁的持久化去重、单厂/全局并发上限与每日预算，并在开关关闭、跨厂/未授权设备、分派时数据不可信、模型不可用或预算耗尽时退回 `DeferredManual`，保留人工手动调查、取消及维护工程师接手生成/确认 `ActionProposal` 建单链路；设备写入、告警确认与工单修改永不交给模型。
- **P9.3 趋势与跨事件风险发现（P9.2 后增量）**：有足够独立样本后再评估趋势预警、重复告警或跨测点关联，保持既有阈值告警语义独立。
- **P9.4 人工反馈与持续改进**：复用现有工单处理结果，后续再将采纳、误报或证据不足反馈关联到候选事件与建议版本；当前不另建反馈平台、训练管线、事件总线或 Multi-Agent。

## 8. 验证执行与阶段交付规则

按改动风险选择检查，命令见 [代码检查](docs/CODE_STYLE.md)，测试库配置见 [开发指南](docs/DEVELOPMENT.md)。纯文档改动只检查链接、引用与差异，不启动服务、迁移或真实模型。

- 测试使用独立 `plantops_tests` 数据库及隔离 schema；业务库、上传目录与部署状态不用于推定测试结果。
- 已实现、离线测试、真实协议、浏览器、有限真实模型语义与部署更新分别报告；跳过、失败与未知明确保留。
- 真实模型请求须有当前会话明确授权与配置预算，不自动续用历史额度或因失败增加轮次；网关瞬态重试受预算约束并记录实际发送次数与未获响应请求。[模型接入与重试](docs/AI_PROVIDER_SETUP.md)
- 有限协议实验保留资源与停止条件（每盘 ≥ 2 GiB 余量，单轮每盘新增 ≤ 256 MiB），不删旧证据换空间。

## 历史资料

阶段实测与验收明细在 `docs/reports/`，旧设计、已结束计划与早先基线在 [历史索引](docs/archive/README.md)，均由 `.ignore` 跳过常规检索，仅在执行对应任务或追溯历史数据时按链接查阅。
