# Package E13: Compressed Object-Store Streaming (`gzip` & `zstd`)

Status: active specification on `feat/integrations-e13-compressed-object-import`.

## User-visible outcome

- `S3SourceOptions`, `GcsSourceOptions`, and `HttpSourceOptions` accept optional `Compression` (`"none"` default, `"gzip"`, or `"zstd"`).
- Compressed objects (`.ndjson.gz`, `.ndjson.zst`, `.csv.gz`, `.csv.zst`) stream through bounded 64 KiB `System.IO.Pipelines` backpressure directly into `NdjsonImporter` or `CsvImporter` without materializing uncompressed objects in memory.
- Declared byte and ratio limits (`ImportMaxCompressedBytes`, `ImportMaxDecompressedBytes`, `ImportMaxDecompressionRatio`) enforce zip-bomb / zstd-bomb circuit breakers (`422 decompression_limit_exceeded`, `422 invalid_compressed_stream`, `413 compressed_object_too_large`), while invalid `Format: "parquet"` + compressed outer wrapper is rejected at config validation time.

## Exclusions & compatibility

- When `Compression` is `"none"`, configuration and snapshot identity digests remain byte-identical.
- Compressed objects require single-job offset `0` (`offset != 0` returns `400 invalid_object_request`); `:compression=<mode>` folds into the durable job contract so changing compression mid-retry fails closed (`409 contract_changed`), while replaying identical compressed `SHA-256` chunks returns idempotent `202 Accepted`.
