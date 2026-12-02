# Repository Context

- When delivering a completed, verified implementation stage, create a local Git commit for that stage; stage only related changes and keep unfinished work separate.
- Before GitHub mutations, verify the authenticated account, target repository and required repository permissions. Use the account authorized by the current user for the task; do not assume Git SSH and API/connector sessions share an identity. Do not prescribe a contributor account or local SSH alias.
- Start with the affected source and tests; open [the documentation index](docs/README.md) or [the roadmap](ROADMAP.md) only for needed sections. Use `docs/INVESTIGATION_RESPONSE_V3.md` and the active `InvestigationEngine` for new investigation behavior (legacy contracts/engines only for compatibility or replay).
- Keep `docs/archive/` and `docs/reports/` out of routine searches (open a linked section only for historical verification/replay; historical status, deployment notes, and request allowances never grant current authorization). Respect `.ignore`/`.gitignore` and avoid recursive scans of `artifacts/`, `work/`, `.vs/`, dependencies, and build outputs.
- Preserve verification evidence, licenses and runtime artifacts. Run database tests only against isolated `plantops_tests`, never the business database. For documentation-only edits, check local links and the diff; do not start services or run model/database tests.

## AI Behavior Changes

- Read [AI Engineering Guardrails](docs/AI_ENGINEERING_GUARDRAILS.md) (and `.agents/skills/plantops-ai-review/SKILL.md` when available) before changing or reviewing AI behavior, prompts, evidence, tools, contracts, or semantic tests; skip for unrelated edits.
- Non-negotiables: keep deterministic checks (safety, ACL, schema, references, approval, read-only tool boundaries) separate from LLM reasoning; report deterministic vs semantic checks separately; never initiate paid external model calls or raise request budgets without current explicit authorization.
