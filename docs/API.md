# API

NEXUS internal APIs are ordinary .NET contracts. There is no HTTP server in V1.

Search providers implement `ISearchProvider`:

- `Descriptor` declares id, display name, remote/local status, credential requirement, and result kinds.
- `Status` reports health for the Sources workspace and Diagnostics.
- `CanHandle(SearchRequest)` rejects unsupported mode, source, type, or credential states before work starts.
- `SearchAsync(SearchRequest, CancellationToken)` returns a `ProviderResponse` and must not throw for ordinary provider failures.
- `RefreshStatusAsync(CancellationToken)` re-checks configuration and connectivity.

Queries use `SearchQuery`:

- Free text is stored as `SearchToken` values.
- Operators become typed fields such as `Sources`, `Kinds`, `Extensions`, `Modified`, `Sizes`, `Languages`, `Durations`, `FrameRates`, and `Codecs`.
- Storage and providers consume the parsed model and do not re-parse raw strings.

The local index uses `IIndexStore`:

- `IndexedFileWrite` writes file rows, FTS content, and structured `IndexMetadataWrite` values in one transaction.
- `SearchAsync` returns `IndexMatch` rows with text scores, snippets, and archive member matches.
- `ReplaceArchiveEntriesAsync` updates archive member names after file ids are assigned.

Result actions consume `SearchResult`:

- Providers declare `ResultCapabilities`; the UI and action service use those flags rather than provider-specific type checks.
- URLs are opened only for `http` and `https`.
- Local paths are opened only when they are fully qualified and currently exist.
