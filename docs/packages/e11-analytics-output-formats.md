# Package E11 — Streaming Multi-Format Analytics Output

Branch: `feat/integrations-e11-analytics-output-formats` (from `feat/integrations` at `487daae9`).

## Goal

Add declarative multi-format tabular output (`?format=json|ndjson|csv|parquet` and HTTP `Accept`
negotiation) across the core analytics read endpoints without adding reflection, external CLI
tools, or native Parquet/Zstd binaries:

1. Shared zero-reflection Apache Parquet v1 + Snappy/Zstd/Gzip codec (`Infrastructure/Serialization/Parquet/`).
2. RFC 4180 CSV (`text/csv; charset=utf-8`), NDJSON (`application/x-ndjson; charset=utf-8`), Parquet
   (`application/vnd.apache.parquet`), and backward-compatible JSON (`application/json`).
3. Output-format isolation in `AnalyticsResultCache` (`?format=` and normalized `Accept` folded into
   the 256-bit SHA-256 key) and `"format"` recognition in `SavedReportRequestFactory.UnsupportedParameter`.
4. Real ClickHouse `25.3` end-to-end binary verification including loading Nealytics-emitted
   `?format=parquet` output directly via `INSERT INTO ... FORMAT Parquet`.
