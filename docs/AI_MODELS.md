# AI Models

NEXUS bundles no model weights. Local intelligence is an optional NEXUS 2.0 layer that
runs entirely on the machine, using models the Intelligence screen installs on request.

| Model | Module | Runtime | License | Delivered by |
| --- | --- | --- | --- | --- |
| Qwen3 Embedding 0.6B | Semantic search and hybrid ranking | Ollama `qwen3-embedding:0.6b` | Apache-2.0 | `ollama pull`, driven by NEXUS |
| Qwen3 4B | Natural-language query interpretation | Ollama `qwen3:4b` | Apache-2.0 | `ollama pull`, driven by NEXUS |
| SigLIP 2 Base Patch16 224 | Visual and video-frame search | ONNX Runtime | Apache-2.0 | Verified download from Hugging Face |
| Whisper Small (GGML) | Speech transcription | Whisper.net / whisper.cpp | MIT | Verified download from Hugging Face |

## Installed is not Ready

These are two different states and NEXUS never conflates them.

- **Installed** means the files are on disk, or the local runtime lists the model.
- **Ready** means NEXUS has actually run the model and got a usable result back.

The readiness probe for each module performs real inference:

| Module | What the probe runs |
| --- | --- |
| Semantic | Embeds `"red sports car"` and requires a non-empty vector, reporting its dimension |
| Query interpreter | Interprets `"show pdf files from last week"` and requires schema-valid structured output |
| Visual | Embeds `"red sports car"` through the SigLIP text tower and requires a 768-dimension vector |
| Speech | Transcribes a generated one-second tone and requires the encode/decode pass to complete |

A model whose files exist but which fails its probe is shown as **Error** with the reason,
never as Ready. Probe results are cached for two minutes so refreshing the screen does not
reload multi-gigabyte models.

## Where models live

Never inside the application directory, so upgrading or repairing NEXUS never re-downloads
them:

```text
%LOCALAPPDATA%\NEXUS\Models\siglip2-base-patch16-224\
%LOCALAPPDATA%\NEXUS\Models\whisper-small\ggml-small.bin
```

Ollama owns its own model store; NEXUS asks it to pull by name rather than copying
gigabytes of weights of its own:

```text
qwen3-embedding:0.6b
qwen3:4b
```

## Verified downloads

`src\Nexus.App\Assets\models.json` pins an exact revision, byte size and SHA-256 for every
downloadable file. A file whose hash does not match is discarded and the model is marked
corrupted; nothing partially downloaded is ever moved into place. The manifest is also
checked by the test suite, so a catalog entry that lists no installable files fails the
build rather than shipping as a screen that cannot do anything.

Current entries:

| File | Bytes |
| --- | --- |
| `onnx/text_model.onnx` | 1,129,469,657 |
| `onnx/vision_model.onnx` | 371,807,752 |
| `tokenizer.json` | 34,363,039 |
| `config.json` | 435 |
| `preprocessor_config.json` | 394 |
| `ggml-small.bin` | 487,601,967 |

## SigLIP: two supported layouts

`SigLipVisualEmbeddingService` reads either layout and validates both the same way, by
running a real forward pass at load time and checking the output dimension is 768:

1. **The published ONNX conversion**, which the model manager installs:
   `onnx\text_model.onnx` and `onnx\vision_model.onnx` beside `tokenizer.json`.
2. **A local conversion** you produced yourself: `onnx\manifest.json` beside
   `siglip2-text.onnx` and `siglip2-image.onnx`.

Graph input and output names are read from the model rather than assumed, so both layouts
work without a per-layout code path.

### Reproducing the conversion yourself

```powershell
# Source repository only; this developer exporter is not installed by the public setup.
pip install torch transformers onnx onnxruntime pillow numpy
python tools\model-conversion\export_siglip2.py
```

The exporter refuses to write a manifest unless the ONNX output matches the PyTorch output
with cosine similarity of at least 0.999 and the output dimension is exactly 768. An export
that silently changed the embedding space would break retrieval quality without breaking
anything visible, so it is treated as a failure rather than a warning.

## Whisper validation

Before loading, the runtime checks the file exists at the configured path, that the GGML
header really declares the Small architecture, and that Whisper.net can build a processor
from it. A GGML file of the wrong size is reported as the wrong model rather than failing
later during transcription.

WAV input is decoded in process, so transcribing an uncompressed recording needs no
external tools at all. Every other container is handed to FFmpeg, and when FFmpeg is not
installed the batch stops and says exactly that instead of counting the files as failed.

## Privacy

No file content ever leaves the machine. Ollama is addressed at `127.0.0.1:11434`, ONNX
Runtime and Whisper.net run in process. There is no cloud inference path in the codebase
to enable by accident.

## Sources

- Ollama generate API — https://docs.ollama.com/api/generate
- Ollama embeddings API — https://docs.ollama.com/api/embed
- Ollama pull API — https://docs.ollama.com/api/pull
- Qwen3 Embedding 0.6B — https://huggingface.co/Qwen/Qwen3-Embedding-0.6B
- Qwen3 4B — https://huggingface.co/Qwen/Qwen3-4B
- SigLIP 2 Base — https://huggingface.co/google/siglip2-base-patch16-224
- SigLIP 2 ONNX conversion — https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX
- whisper.cpp GGML models — https://huggingface.co/ggerganov/whisper.cpp
- Whisper.net — https://github.com/sandrohanea/whisper.net
