"""Export google/siglip2-base-patch16-224 to ONNX for the NEXUS visual search runtime.

NEXUS can install a pre-converted ONNX build from Hugging Face, and that is the path a
normal user takes. This script exists for the other case: reproducing the conversion
yourself, from local model files, so nothing about the visual search runtime depends on a
third party's artifact you cannot rebuild.

It writes two graphs and a manifest that records exactly what was produced, including a
cosine check between the PyTorch and ONNX outputs. That check is the point: an export
that "succeeds" but silently changes the embedding space would break retrieval quality
without breaking anything visible.

Usage
-----
    python tools/model-conversion/export_siglip2.py
    python tools/model-conversion/export_siglip2.py --source <dir> --output <dir>

Requirements
------------
    pip install torch transformers onnx onnxruntime pillow numpy

Input  : %LOCALAPPDATA%/NEXUS/Models/siglip2-base-patch16-224
Output : %LOCALAPPDATA%/NEXUS/Models/siglip2-base-patch16-224/onnx
"""

from __future__ import annotations

import argparse
import json
import os
import sys
from pathlib import Path

MODEL_ID = "google/siglip2-base-patch16-224"
IMAGE_SIZE = 224
SEQUENCE_LENGTH = 64
EXPECTED_DIMENSION = 768
OPSET = 17

# The exported graphs use these names because SigLipVisualEmbeddingService looks for them
# first. It falls back to reading the graph metadata, but matching here keeps the manifest
# and the runtime describing the same thing.
TEXT_INPUT = "input_ids"
TEXT_OUTPUT = "text_embeds"
IMAGE_INPUT = "pixel_values"
IMAGE_OUTPUT = "image_embeds"


def default_model_directory() -> Path:
    local_app_data = os.environ.get("LOCALAPPDATA")
    if not local_app_data:
        raise SystemExit("LOCALAPPDATA is not set; pass --source explicitly.")
    return Path(local_app_data) / "NEXUS" / "Models" / "siglip2-base-patch16-224"


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--source",
        type=Path,
        default=None,
        help="Directory holding the Hugging Face model files. Defaults to the NEXUS model folder.",
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=None,
        help="Directory to write the ONNX export into. Defaults to <source>/onnx.",
    )
    parser.add_argument(
        "--skip-validation",
        action="store_true",
        help="Skip the PyTorch-versus-ONNX comparison. Not recommended.",
    )
    return parser.parse_args()


def require_dependencies():
    missing = []
    try:
        import torch  # noqa: F401
    except ImportError:
        missing.append("torch")
    try:
        import transformers  # noqa: F401
    except ImportError:
        missing.append("transformers")
    try:
        import onnxruntime  # noqa: F401
    except ImportError:
        missing.append("onnxruntime")
    try:
        import numpy  # noqa: F401
    except ImportError:
        missing.append("numpy")

    if missing:
        raise SystemExit(
            "Missing packages: "
            + ", ".join(missing)
            + "\nInstall them with: pip install torch transformers onnx onnxruntime pillow numpy"
        )


def main() -> int:
    args = parse_args()
    require_dependencies()

    import numpy as np
    import torch
    from transformers import AutoModel, AutoTokenizer

    source = args.source or default_model_directory()
    if not source.is_dir():
        raise SystemExit(
            f"Model directory not found: {source}\n"
            f"Download {MODEL_ID} into that folder first, or pass --source."
        )

    output = args.output or (source / "onnx")
    output.mkdir(parents=True, exist_ok=True)

    print(f"Loading {source}")
    model = AutoModel.from_pretrained(str(source), local_files_only=True)
    model.eval()
    tokenizer = AutoTokenizer.from_pretrained(str(source), local_files_only=True)

    text_path = output / "siglip2-text.onnx"
    image_path = output / "siglip2-image.onnx"

    # Each tower is exported on its own. NEXUS embeds a query once and many images
    # separately, so a combined graph would force pointless work on every call.
    class TextTower(torch.nn.Module):
        def __init__(self, inner):
            super().__init__()
            self.inner = inner

        def forward(self, input_ids):
            return self.inner.get_text_features(input_ids=input_ids)

    class ImageTower(torch.nn.Module):
        def __init__(self, inner):
            super().__init__()
            self.inner = inner

        def forward(self, pixel_values):
            return self.inner.get_image_features(pixel_values=pixel_values)

    sample_ids = torch.zeros((1, SEQUENCE_LENGTH), dtype=torch.int64)
    sample_pixels = torch.zeros((1, 3, IMAGE_SIZE, IMAGE_SIZE), dtype=torch.float32)

    print(f"Exporting text tower to {text_path}")
    torch.onnx.export(
        TextTower(model),
        (sample_ids,),
        str(text_path),
        input_names=[TEXT_INPUT],
        output_names=[TEXT_OUTPUT],
        dynamic_axes={TEXT_INPUT: {0: "batch"}, TEXT_OUTPUT: {0: "batch"}},
        opset_version=OPSET,
    )

    print(f"Exporting image tower to {image_path}")
    torch.onnx.export(
        ImageTower(model),
        (sample_pixels,),
        str(image_path),
        input_names=[IMAGE_INPUT],
        output_names=[IMAGE_OUTPUT],
        dynamic_axes={IMAGE_INPUT: {0: "batch"}, IMAGE_OUTPUT: {0: "batch"}},
        opset_version=OPSET,
    )

    validation = {"textCosineTorchVsOnnx": None, "imageCosineTorchVsOnnx": None}
    dimension = EXPECTED_DIMENSION

    if not args.skip_validation:
        import onnxruntime as ort

        def cosine(a, b) -> float:
            a = a.reshape(-1).astype("float64")
            b = b.reshape(-1).astype("float64")
            denominator = (np.linalg.norm(a) * np.linalg.norm(b)) or 1.0
            return float(np.dot(a, b) / denominator)

        encoded = tokenizer(
            ["red sports car"],
            padding="max_length",
            max_length=SEQUENCE_LENGTH,
            truncation=True,
            return_tensors="pt",
        )
        probe_ids = encoded["input_ids"].to(torch.int64)
        probe_pixels = torch.rand((1, 3, IMAGE_SIZE, IMAGE_SIZE), dtype=torch.float32) * 2 - 1

        with torch.no_grad():
            torch_text = model.get_text_features(input_ids=probe_ids).numpy()
            torch_image = model.get_image_features(pixel_values=probe_pixels).numpy()

        text_session = ort.InferenceSession(str(text_path), providers=["CPUExecutionProvider"])
        image_session = ort.InferenceSession(str(image_path), providers=["CPUExecutionProvider"])

        onnx_text = text_session.run([TEXT_OUTPUT], {TEXT_INPUT: probe_ids.numpy()})[0]
        onnx_image = image_session.run([IMAGE_OUTPUT], {IMAGE_INPUT: probe_pixels.numpy()})[0]

        validation["textCosineTorchVsOnnx"] = round(cosine(torch_text, onnx_text), 6)
        validation["imageCosineTorchVsOnnx"] = round(cosine(torch_image, onnx_image), 6)
        dimension = int(onnx_text.shape[-1])

        print(
            "Validation: text cosine {:.6f}, image cosine {:.6f}, dimension {}".format(
                validation["textCosineTorchVsOnnx"],
                validation["imageCosineTorchVsOnnx"],
                dimension,
            )
        )

        # A converted model that no longer agrees with the original is worse than no
        # model at all: retrieval would keep working while quietly returning nonsense.
        for name, value in validation.items():
            if value is None or value < 0.999:
                raise SystemExit(
                    f"Export rejected: {name} was {value}, which means the ONNX graph does "
                    "not reproduce the PyTorch output."
                )

        if dimension != EXPECTED_DIMENSION:
            raise SystemExit(
                f"Export rejected: output dimension was {dimension}, expected {EXPECTED_DIMENSION}."
            )

    manifest = {
        "schemaVersion": 1,
        "sourceModel": MODEL_ID,
        "sourceDirectory": str(source),
        "runtime": "Microsoft.ML.OnnxRuntime",
        "opset": OPSET,
        "textModel": text_path.name,
        "imageModel": image_path.name,
        "tokenizer": {"tokenizerJson": "tokenizer.json"},
        "imageSize": IMAGE_SIZE,
        "imageMean": [0.5, 0.5, 0.5],
        "imageStd": [0.5, 0.5, 0.5],
        "sequenceLength": SEQUENCE_LENGTH,
        "outputDimension": dimension,
        "validation": validation,
        "inputs": {
            "text": [f"{TEXT_INPUT}:int64[batch,{SEQUENCE_LENGTH}]"],
            "image": [f"{IMAGE_INPUT}:float32[batch,3,{IMAGE_SIZE},{IMAGE_SIZE}]"],
        },
        "outputs": {
            "text": [f"{TEXT_OUTPUT}:float32[batch,dim]"],
            "image": [f"{IMAGE_OUTPUT}:float32[batch,dim]"],
        },
    }

    manifest_path = output / "manifest.json"
    manifest_path.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    print(f"Wrote {manifest_path}")

    if not (source / "tokenizer.json").is_file():
        print(
            "WARNING: tokenizer.json is not present beside the model. "
            "NEXUS needs it to encode search text.",
            file=sys.stderr,
        )

    print("Export complete.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
