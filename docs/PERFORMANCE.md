# Performance

Every number here was measured on the machine described below. Nothing is estimated.

Reproduce the deterministic numbers with:

```powershell
dotnet run -c Release --project build\Nexus.Benchmarks -- --records 250000 --query-runs 25 --crawl-files 5000
```

Add the optional local AI measurements with `--include-ai`. Measure the Quick Search
overlay with:

```powershell
NEXUS.exe --data-root C:\Temp\NEXUS-Bench --benchmark-quick-search-output .\artifacts\quick-search.json
```

The benchmark builds its own SQLite index in a temporary directory and deletes it
afterwards. It never touches your own index.

## Measurement machine

| | |
| --- | --- |
| CPU cores | 16 |
| RAM | 32 GB |
| OS | Windows 11 Pro 10.0.26200 |
| Runtime | .NET 8, `win-x64`, framework-dependent |
| Storage | NVMe SSD |
| Build | Release, NEXUS 2.0.0 |
| Background load | WSL2 + Podman + SearXNG running; Ollama running for the AI section |

The background load is deliberate. It is what a machine with web search and local AI
enabled actually looks like, so these numbers are what a user in that configuration gets
rather than a best case on an idle machine.

## Quick Search overlay

The global overlay, measured through the real UI over 8 runs.

| | Result |
| --- | --- |
| Cold open (first ever open) | **225.30 ms** |
| Warm open, median | **5.90 ms** |
| Warm open, p95 | **8.60 ms** |
| Input usable, median | **6.34 ms** |
| Input usable, p95 | 225.30 ms (the cold open) |
| First result on screen, median | **16.71 ms** |
| First result on screen, p95 | **71.53 ms** |

Opening the overlay and typing is effectively instant after the first use; the cold open
pays once for constructing the window.

## Query latency

250,000 indexed records, 25 runs per query, measured at the storage layer.

| Query | Median | p95 |
| --- | --- | --- |
| Filename prefix | **3.51 ms** | 4.14 ms |
| Two tokens | **3.67 ms** | 4.35 ms |
| Single token | **13.02 ms** | 14.15 ms |
| Extension filter (`ext:cs shader`) | **13.74 ms** | 14.91 ms |
| Kind filter (`type:image texture`) | **14.01 ms** | 15.29 ms |
| Full filename | 93.41 ms | 139.31 ms |
| No match at all | 88.59 ms | 122.94 ms |
| Worst case: a term in every single row | 97.74 ms | 108.22 ms |
| Typo tolerance | 105.63 ms | 122.63 ms |
| Extracted document content | 127.33 ms | 139.71 ms |

The queries people type most — a fragment of a name, one or two words, a filter — answer
in single-digit to low-tens of milliseconds.

The slower rows are the widening passes, and they are slower for a reason worth stating:
they only run when the fast passes did not already produce a good answer. A full filename
like `shader-texture-125000` matches one row, so NEXUS goes on to search substrings across
a quarter of a million records rather than stopping at one hit. Typo recovery runs only
when a search found nothing at all.

## Hybrid search (NEXUS 2.0)

The whole pipeline — lexical retrieval, semantic retrieval, and blended ranking — measured
end to end through the orchestrator.

| | Result |
| --- | --- |
| Hybrid search, median | **368.63 ms** |
| Hybrid search, p95 | **404.89 ms** |
| Vectors searched | 64 |
| Exact filename still ranked first | Verified by the benchmark, which fails otherwise |

The benchmark asserts that an exact filename match stays at the top even when a
semantically related document is present. If semantics ever overturned an exact hit, this
measurement would not be produced at all.

## Local AI

Measured against the real local runtimes, 5 runs each.

| Model | Measurement | Result |
| --- | --- | --- |
| Qwen3 Embedding 0.6B | Single query latency, median | **209.56 ms** |
| | p95 | 235.28 ms |
| | Batch throughput | **39.55 texts/s** |
| Qwen3 4B | Query interpretation, median | **675.73 ms** |
| | p95 | 760.51 ms |
| SigLIP 2 | Single image, median | **556.61 ms** |
| | p95 | 630.85 ms |
| | Batch throughput | **1.80 images/s** |
| | Sampled video frame | 706.20 ms per frame |
| Whisper Small | 4 s of audio | **3,197.66 ms** |
| | Real-time factor | **0.80** |

A real-time factor below 1.0 means transcription runs faster than the audio plays, on CPU
alone.

## Indexing

| | Result |
| --- | --- |
| Index write throughput | **6,964 records/s** |
| Database size at 250,000 records | 298.9 MB |
| Database open and migrate | **42 ms** |
| First crawl of real files | **2,135 files/s** |
| Re-scan of an unchanged tree | **5,207 files/s** |
| Files rewritten on re-scan | **0 of 5,275** |

Nothing is rewritten when nothing changed, so NEXUS does not re-index at every launch.

## Startup

The release pipeline runs the application's own startup self-check, which loads settings,
opens and migrates the database, resolves all ten providers, refreshes their status and
runs a real local search before exiting.

| | Result |
| --- | --- |
| Cold startup self-check | **~885 ms** |
| Warm startup self-check | **~829 ms** |

## Memory

| | Result |
| --- | --- |
| Peak working set during the 250,000-record benchmark | **580 MB** |

That figure includes the benchmark's own seeding buffers, which the application does not
carry.

## What is still slow, stated plainly

- Full-text search over **extracted document content** costs about 127 ms at 250,000
  records. Name and filter search is unaffected.
- **Typo recovery** costs about 106 ms, and only runs when a search found nothing.
- A **full filename** query costs about 93 ms because it matches too few rows to stop at
  the fast pass and goes on to substring matching.
- The **first crawl** of a large tree is bounded by reading and extracting file content.
  Search works on whatever is already indexed while it runs.
