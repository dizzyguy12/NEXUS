# SigLIP Runtime

NEXUS visual search uses `google/siglip2-base-patch16-224` locally through ONNX Runtime.

## Export

Run:

```powershell
# Source repository only; this developer exporter is not installed by the public setup.
python tools\model-conversion\export_siglip2.py
```

Input:

```text
%LOCALAPPDATA%\NEXUS\Models\siglip2-base-patch16-224
```

Output:

```text
%LOCALAPPDATA%\NEXUS\Models\siglip2-base-patch16-224\onnx
```

The exporter uses only local files and writes a manifest containing source model id, output dimension, image normalization, ONNX file names, tokenizer files, and Torch-vs-ONNX cosine validation.

## .NET Runtime

`SigLipVisualEmbeddingService` loads:

- `onnx\siglip2-text.onnx`
- `onnx\siglip2-image.onnx`
- external `.onnx.data` weight files
- `tokenizer.json`

The tokenizer is implemented specifically for this SigLIP BPE tokenizer because its merge table contains whitespace tokens that cannot be represented safely in a plain `merges.txt` loader. Startup validation checks known token IDs for `red sports car` and `hello  world`.

Graph input and output names are read from the loaded model rather than assumed, then
proven by a real forward pass at load time. Both the published ONNX conversion (which uses
`pooler_output`) and a locally produced export (which names its outputs `text_embeds` and
`image_embeds`) therefore work without separate code paths.

Images are resized to 224 x 224 RGB and normalized with mean/std `0.5`.

## Video frames

Embedding every frame is pointless: a minute of video is well over a thousand frames and
neighbours are near-identical. NEXUS samples across the running time instead.

- `ffprobe` reads the duration.
- Roughly one frame per 30 seconds, at least 2 and at most 12 for any single video.
- The first and last 5% are skipped, where fades and title cards make poor thumbnails.
- A clip under four seconds gets a single frame from the middle.
- When the duration cannot be read, one frame is taken just past the start.

Each sampled frame is embedded separately and stored with its timestamp, so a visual match
returns the video and the moment inside it. Frames already embedded at the current model
version and file fingerprint are skipped, so re-running costs nothing for unchanged media.

Video frame indexing needs FFmpeg. Without it the batch reports that plainly and image
indexing continues unaffected.
