# Testing

```powershell
dotnet test Nexus.sln
```

The release pipeline runs the same tests and refuses to produce an artifact if any fail:

```powershell
.\BUILD-NEXUS.ps1 -Version 2.0.0
```

## What is covered

**Search and ranking** — query parsing, operators, phrases and exclusions, browser source
aliases, wildcard extension queries, fuzzy matching, relevance ranking, duplicate collapse
and URL normalisation, resource classification, source and resource filters, settings
validation.

**Hybrid ranking (2.0)** — that an exact filename match still wins when the semantic ranker
gives a different file the maximum possible boost, that the semantic contribution is
recorded separately from the final score, that ranking is unavailable while intelligence is
off, that only genuinely embedded results are scored, and that a failing embedding runtime
leaves the deterministic order untouched and then backs off instead of retrying on every
keystroke.

**Storage** — schema migrations to the current version, idempotency across reopen, FTS
search by name token and by extracted content, substring fallback for compound names, typo
tolerance, exact-before-fuzzy ordering, stable file identity across moves, deletion, stale
sweeps, archive member search, related files, change-journal state round-trip, OCR
summaries, and quarantine and rebuild of a corrupt database.

**Release surface** — that a 1.0 build matches exactly and does not guess at typos, while a
1.5 build does; that a 1.0 build turns off settings for modules it does not ship and a 2.0
build leaves them alone.

**Indexing** — real files on disk: name and content search, OCR on and off, corrupt and
unsupported images, text and scanned PDFs, USN journal replay where available, exclusions,
delete, rename and modify, no rewrite when nothing changed, project detection, archive and
tar member indexing including unsafe entries, advanced operators, language filters, date
and size filters, Unicode and emoji names, zero-byte files, unreadable files, empty queries
and very long queries.

**NTFS master file table** — the `USN_RECORD_V2` decoder against handcrafted buffers:
directories kept and files skipped, a record claiming to run past the buffer, a name
extending beyond its record, full path reconstruction from parent references, a parent
cycle, Unicode and spaces in directory names, and a short reply ending the enumeration.

**Providers and failure modes** — YouTube without a key never reaching the network,
YouTube quota exhaustion, GitHub rate limiting, offline mode keeping every remote provider
out of a search, a provider that throws not failing the search, a provider that hangs being
cut off at its timeout, and progressive results arriving before the slowest provider
finishes.

**Web search health** — that only valid SearXNG JSON reports Connected; that HTML from a
captive portal or proxy, JSON without a results array, an unreachable endpoint, a 429, and
a non-HTTP address all do not; and that a disabled provider never reaches the network.

**Settings migration** — a real v1 document upgrading with every user choice intact, the
migration being safe to repeat, an unversioned document being adopted, a document from a
newer release being left untouched, an explicitly chosen backend not being overwritten, a
damaged document being preserved rather than destroyed, and the upgraded document round
tripping.

**Components** — a verified FFmpeg-style archive installing and being found by the
toolchain, a tampered archive rejected with nothing installed, an archive missing the
promised executable rejected, an archive entry with a traversal path written inside the
install folder rather than outside it, a manifest install directory outside the component
folder refused, and the shipped catalog carrying a real checksum.

**Models** — a runtime-hosted model being Installed but not Ready until a probe succeeds,
installing asking the runtime and confirming the result, a runtime reporting success
without the model treated as a failure, install/verify/enable/uninstall round trip for a
file-backed model, checksum change marking a model corrupted, manifest paths that escape
the model directory refused, and the shipped catalog listing installable entries for every
module.

**Audio and video** — WAV decoding at 16 kHz mono, stereo 44.1 kHz downmixed and resampled,
8/24/32-bit PCM, a compressed WAV refused so the caller falls back to FFmpeg, a non-WAV
file refused plainly, and video frame sampling staying bounded, ordered, skipping the very
start and end, and handling short clips and unknown durations.

**Application** — the startup path disposing its service provider asynchronously, preview
text staying display-only, and Explorer command-line parsing.

## Tests that need a local runtime

The AI integration tests run for real when the runtime and model are present, and skip with
an actionable reason when they are genuinely not installed. They are never skipped for
being slow or awkward.

| Attribute | Skips only when |
| --- | --- |
| `[OllamaFact(model)]` | The local Ollama service is unreachable, or that exact model is not pulled |
| `[SigLipFact]` | `%LOCALAPPDATA%\NEXUS\Models\siglip2-base-patch16-224\onnx` is absent |
| `[WhisperFact]` | `%LOCALAPPDATA%\NEXUS\Models\whisper-small\ggml-small.bin` is absent |
| `[SigLipVideoFact]` | Either the SigLIP model or FFmpeg is absent |

To run them, start the runtimes first:

```powershell
ollama serve
ollama pull qwen3-embedding:0.6b
ollama pull qwen3:4b
```

Then install SigLIP and Whisper from the Intelligence screen, and FFmpeg from Diagnostics.

```powershell
dotnet test tests\Nexus.Tests.Integration --filter SemanticIntelligenceTests
dotnet test tests\Nexus.Tests.Integration --filter VisualIntelligenceTests
dotnet test tests\Nexus.Tests.Integration --filter SpeechIntelligenceTests
```

## Startup self-check

The release pipeline does not simply launch the executable and see whether it survives a
few seconds. It runs the application's own self-check, which loads settings, opens and
migrates the database, resolves every provider, refreshes their status, runs a real local
search, and exits non-zero if any provider fails:

```powershell
NEXUS.exe --data-root C:\Temp\NEXUS-Smoke --exit-after-startup
```

## Installer smoke test

Also part of the pipeline, not a manual step: silently install to a temporary directory,
confirm `NEXUS.exe` exists and reports the release version, confirm every required
assembly and asset landed, then silently uninstall and confirm the installation is gone.

## The clean Windows test

Everything above runs on a machine with the SDK, the source tree and a warm model cache. The
release gate that matters is the one that runs where none of that exists. See
[the clean Windows test](CLEAN_WINDOWS_TEST.md); `build\TEST-CLEAN-WINDOWS.ps1` refuses to
report a result on a development machine.

## Manual checklist

Worth walking once before publishing:

1. Complete onboarding with a small test folder.
2. Search for a file by name, then by text inside it.
3. Use an operator such as `*.md`, `ext:cs` or `size:>1mb`.
4. Open, reveal and copy a local result.
5. Rename and delete a test file, and confirm the index catches up.
6. Restart and confirm settings and index persist.
7. Confirm remote providers show their not-configured or offline state without affecting
   local search.
8. Set up web search from Settings and confirm it only reads Connected once a real query
   returns results.
9. Install FFmpeg from Diagnostics and confirm video details appear.
10. (2.0) Install the models, confirm each reports Ready only after its probe succeeds,
    run one batch of each kind, and confirm results can show `SEMANTIC MATCH`,
    `VISUAL MATCH` and `TRANSCRIPT MATCH`.
11. (2.0) Turn Local Intelligence off and confirm the whole product still works.
