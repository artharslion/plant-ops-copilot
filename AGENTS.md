# Repository Context

- After completing and verifying each implementation stage, create a local Git commit for that stage. Stage only related changes and keep unfinished work separate.
- Before GitHub mutations, verify the authenticated account, target repository and required repository permissions. Use the account authorized by the current user for the task; do not assume Git SSH and API/connector sessions share an identity. Do not prescribe a contributor account or local SSH alias.
- Start with the affected source and tests. Open [the documentation index](docs/README.md) when a runbook or contract is needed, and [the roadmap](ROADMAP.md) when priorities or acceptance status matter. Read only the relevant sections.
- For new investigation behavior, use `docs/INVESTIGATION_RESPONSE_V3.md` and the active `InvestigationEngine`. Read legacy contracts and engines only for compatibility or replay work.
- Keep `docs/archive/` and `docs/reports/` out of routine context and searches. Open a linked section only for historical verification, replay, or a detailed acceptance baseline referenced by the roadmap. Historical status, deployment notes, and request allowances do not grant current authorization.
- Scope searches to the affected directories. Respect ignore files; avoid recursive inventories of `artifacts/`, `work/`, `.vs/`, dependencies and build outputs. Read a specific report or bounded excerpt when diagnosing a run.
- Preserve verification evidence, licenses and runtime artifacts. For documentation-only edits, check local links and the diff; do not start services or run model/database tests.

## AI Behavior Changes (Codex / Agent Rules)

- Read [AI Engineering Guardrails](docs/AI_ENGINEERING_GUARDRAILS.md) before changing AI behavior, prompts, evidence, tools, contracts, or semantic tests; skip it for unrelated edits.
- Non-negotiables: keep deterministic checks (safety, ACL, schema, references, approval, read-only tool boundaries) separate from LLM reasoning; do not add symptom/wording heuristics or scenario-specific exceptions; report deterministic vs semantic checks separately; never initiate paid external model calls or raise request budgets without current explicit authorization.
