# 文档导航

[项目首页](../README.md) · [开发计划与验收状态](../ROADMAP.md)

先定位任务涉及的源码和测试，再按下表查所需说明。部署命令、设计契约和已验证范围各有对应入口。

| 任务 | 查阅 |
| --- | --- |
| 面试演示、判断已验证到哪一步 | [无需账号的三个案例](../README.md#面试时可以核查什么) · [作品集完成条件](../PROJECT_SPEC.md#作品集的完成条件) · [当前投入顺序](../ROADMAP.md#1-定位边界与阶段顺序) |
| 本地开发、代码检查 | [开发指南](DEVELOPMENT.md) · [代码风格](CODE_STYLE.md) |
| 启动或维护容器 | [源码 Docker](DOCKER.md) · [Docker Hub](../deploy/dockerhub/README.md) · [Northflank](../deploy/northflank/README.md) · [GCP Always Free VM](../deploy/gcp/README.md) |
| 接入 IndustrialSim 或复验采集 | [工作台接入](INDUSTRIALSIM_WORKBENCH.md) · [OPC UA 集成](OPCUA_INTEGRATION.md) · [隔离三点复验](reports/INDUSTRIALSIM_RUNTIME_VALIDATION.md) |
| 核对业务边界、数据关系或服务分层 | [项目规格](../PROJECT_SPEC.md) · [领域模型](DOMAIN_MODEL.md) · [系统架构](../ARCHITECTURE.md) |
| 配置 AI 模型与工作台模式 | [模型接入与密钥](AI_PROVIDER_SETUP.md) · [工作台 AI 模式](AI_SETTINGS.md) |
| 修改调查行为或工单建议 | [AI 工程约束](AI_ENGINEERING_GUARDRAILS.md) · [调查 v3 契约](INVESTIGATION_RESPONSE_V3.md) · [证据质量与语义评估](AI_INVESTIGATION_QUALITY.md) |
| 核对调查编排、排查单次运行 | [AI 链路](AI_DESIGN.md) · [诊断、用量与留存](INVESTIGATION_DIAGNOSTICS.md) |
| 导出已知调查案例、准备人工对照 | [可见仿真记录](INVESTIGATION_VISIBLE_FIXTURES.md) · [独立首答与复答](PORTFOLIO_PAIRED_REVIEW.md) · [储罐液位仪表实测对照](reports/TANK_INSTRUMENT_REVIEW.md) |

IndustrialSim 的 [P-101 演示规程](INDUSTRIALSIM_P101_DEMO_MANUAL.md) 是随演示发布的资料。需要调整演示知识证据时按原路径查阅。

阶段验收以 [开发计划](../ROADMAP.md) 的对应章节为入口。阶段实测与验收记录集中在 `docs/reports/`（如 [同案审批记录](reports/PORTFOLIO_WORK_ORDER_CASE.md)、[真实模型闭环](reports/PORTFOLIO_REAL_MODEL_CASE.md)、[分模型验收与诊断](reports/PORTFOLIO_FOLLOWUP_READS.md)），旧设计、已结束计划与早期报告在 [历史索引](archive/README.md)；两者均由 `.ignore` 从常规检索中排除，仅在核对对应链接或验收明细时直接打开。本机证据按报告中的运行路径定位。
