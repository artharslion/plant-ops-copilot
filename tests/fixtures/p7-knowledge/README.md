# P7 Knowledge & Industrial Benchmark PDF Corpus

These five multi-page text PDFs are reproducible, inspectable test fixtures for P7.1–P7.3 and the five industrial investigation scenarios.

- **Public-domain / open safety provenance**:
  - `doe-hdbk-1018-pump-cavitation-and-shutoff.pdf` and `doe-hdbk-1018-valves-heat-transfer-and-drift.pdf` summarize public-domain U.S. Department of Energy Fundamentals Handbook (*Mechanical Science*, DOE-HDBK-1018) principles for cavitation, shutoff head heating, vapor binding, heat transfer starvation, valve stem binding, and single-point drift.
  - `csb-capeco-tank-level-instrumentation-sop.pdf` and `csb-work-order-backlog-and-procedure-governance.pdf` adapt public U.S. Chemical Safety Board (CSB) CAPECO (2015, Section 6.5.1) and refinery work-order/alarm rationalization lessons for fictional Plant Ops Copilot assets.
  - `p101-bearing-seal-sop-and-rework-escalation.pdf` is a fictional Plant Ops Copilot SOP for cooling pump `P-101`.
- **No proprietary OEM files**: Vendor OEM PDFs must stay local only and must never be committed to Git.
- **Verification**: All files are checked for exact SHA-256, physical page ranges, section headers, ACL isolation, and Top-3 retrieval hits in `tests/PlantOps.Tests/PdfRetrievalBenchmarkTests.cs` and `tests/PlantOps.Tests/IndustrialScenarioSuiteTests.cs`.
