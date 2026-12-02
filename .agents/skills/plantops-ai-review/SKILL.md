---
name: plantops-ai-review
description: Review or edit PlantOps.AI investigation prompts, tools, evidence adapters, v3 contract, or semantic evaluations.
---

# Plant Ops AI Change Review

Read [AI Engineering Guardrails](../../../docs/AI_ENGINEERING_GUARDRAILS.md) and [Investigation Response v3](../../../docs/INVESTIGATION_RESPONSE_V3.md) before changing AI behavior, prompts, tools, validators, or semantic tests.

## Required Workflow

1. **Classify the root cause first**: determine whether the defect is evidence/data-quality, tool/orchestration, contract/validation, or model semantic quality.
2. **Preserve responsibility boundaries**: keep deterministic checks (authorization, ACL, schema, reference integrity, approval, read-only tools) separate from LLM reasoning. Do not add wording/symptom heuristics or scenario-specific exceptions.
3. **Separate verification tracks**: report deterministic tests (unit/integration/Fake/replay) separately from semantic evaluations (paraphrased, negative, unseen holdout cases). Never start paid external model calls or raise budgets without current explicit authorization.
4. **Include the 6-item review summary**: failure class & invariant, generalization rationale, counterexamples (regression + contrasting/paraphrased case + false-accept/reject risks), v1/v2/v3 compatibility & safety, verification actually run vs skipped, and token/round/tool cost impact.
