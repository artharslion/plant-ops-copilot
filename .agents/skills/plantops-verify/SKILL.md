---
name: plantops-verify
description: Build, format, lint, or run .NET, PostgreSQL (plantops_tests), or Vue checks in Plant Ops Copilot.
---

# Plant Ops Verification & Build Gotchas

Run commands from the repo root (or `web/` for frontend) per [Code Style & Checks](../../../docs/CODE_STYLE.md) and [Local Development Guide](../../../docs/DEVELOPMENT.md).

## Repo Gotchas

- **Documentation-only edits**: check local links and `git diff` only; do not start services or run `.NET`, `npm`, database, or model tests.
- **Windows file locks**: stop running local `PlantOps.Api`, `PlantOps.Worker`, and Vite dev processes before `dotnet restore` / `dotnet build` / `npm ci`.
- **Formatter scope**: exclude `src/PlantOps.Infrastructure/Persistence/Migrations` when running `dotnet format`; `TreatWarningsAsErrors` is enabled.
- **Node version**: `web/` linting (ESLint 10) requires Node 22.13+ (22.x).
- **Isolated DB tests**: database integration tests require `PLANTOPS_TEST_CONNECTION` pointing strictly to `plantops_tests` (never the business database).
- **Reporting**: list executed vs skipped checks separately, retaining failures and unknowns.
