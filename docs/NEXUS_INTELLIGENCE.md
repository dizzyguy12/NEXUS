# NEXUS Intelligence

NEXUS intelligence is optional, local-only infrastructure for semantic search, visual search, speech transcription, and natural-language query interpretation.

It is disabled by default. When enabled, inference runs on this PC only:

- text embeddings: Ollama `qwen3-embedding:0.6b`
- query interpretation: Ollama `qwen3:4b`
- visual text/image embeddings: ONNX Runtime export of `google/siglip2-base-patch16-224`
- speech transcription: Whisper.net plus whisper.cpp GGML `ggml-small.bin`

NEXUS does not send files, images, audio, prompts, embeddings, transcripts, or queries to hosted AI APIs. Ollama is contacted only at `http://127.0.0.1:11434`.

## Features

- Semantic results from extracted local text, code, documents, OCR text, and indexed media text.
- Query interpretation banner for natural-language searches, with explicit Apply/Edit/Ignore actions.
- Visual search results from indexed images and representative video frames.
- Transcript results from Whisper-transcribed audio/video files, including timestamps.
- One additive SQLite intelligence schema for vectors, transcripts, FTS transcript search, and job state.
- Manual bounded indexing buttons in the Intelligence workspace:
  - `Index Semantic Batch`
  - `Index Visual Images`
  - `Index Video Frames`
  - `Index Speech Batch`
- Model/runtime status rows for Semantic, Query, Visual, and Speech modules.

## Required Local Models

| Module | Runtime | Required model | Expected local location |
| --- | --- | --- | --- |
| Semantic | Ollama `/api/embed` | `qwen3-embedding:0.6b` | Ollama model store |
| Query | Ollama `/api/generate` JSON mode | `qwen3:4b` | Ollama model store |
| Visual | ONNX Runtime CPU | `google/siglip2-base-patch16-224` | `%LOCALAPPDATA%\NEXUS\Models\siglip2-base-patch16-224` |
| Speech | Whisper.net CPU runtime | Whisper Small GGML | `%LOCALAPPDATA%\NEXUS\Models\whisper-small\ggml-small.bin` |

The Whisper Small file is validated as the official `ggml-small.bin` from `ggerganov/whisper.cpp`; expected SHA-1:

```text
55356645c2b361a969dfd0ef2c5a50d530afd8d5
```

## Storage

Model files:

```text
%LOCALAPPDATA%\NEXUS\models
```

Derived data:

```text
%LOCALAPPDATA%\NEXUS\intelligence
```

Persisted vectors and transcripts live in the NEXUS SQLite database. Clearing derived data removes intelligence vectors and generated files, but does not delete model weights.

## Runtime Notes

Semantic search stores normalized float32 vectors in SQLite and performs exact cosine scoring over matching rows. This is real vector retrieval, but it is not yet an ANN/HNSW index.

Visual video search currently stores one representative frame per indexed video. It proves the video-frame pipeline and gives useful media recall, but it is not dense scene sampling yet.

Speech indexing normalizes audio/video through local `ffmpeg.exe` before Whisper.net transcription. If ffmpeg is not on `PATH`, speech and video-frame indexing report a runtime blocker.

## Verification

Run the real local intelligence tests:

```powershell
dotnet test tests\Nexus.Tests.Integration\Nexus.Tests.Integration.csproj --filter SemanticIntelligenceTests
dotnet test tests\Nexus.Tests.Integration\Nexus.Tests.Integration.csproj --filter VisualIntelligenceTests
dotnet test tests\Nexus.Tests.Integration\Nexus.Tests.Integration.csproj --filter SpeechIntelligenceTests
```

These tests require Ollama, the exact Ollama models, the SigLIP ONNX export, ffmpeg, and the exact Whisper Small GGML file.
