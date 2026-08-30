# Third-Party Notices

This file records third-party components bundled with or used by NEXUS.

NEXUS does not bundle AI model weights. Optional local intelligence uses user-installed local models and local runtimes.

| Component | Purpose | License | Source |
| --- | --- | --- | --- |
| TesseractOCR 5.5.2 | .NET OCR wrapper and native Tesseract runtime binding | Apache-2.0 | https://github.com/Sicos1977/TesseractOCR |
| Tesseract OCR / tessdata_fast `eng.traineddata` | Local English OCR language data | Apache-2.0 | https://github.com/tesseract-ocr/tessdata_fast |
| PDFtoImage 5.4.0 | Local scanned-PDF page rendering for OCR | MIT | https://github.com/sungaila/PDFtoImage |
| bblanchon.PDFium.Win32 152.0.7961 | Native PDFium binaries used by PDFtoImage | Apache-2.0 | https://github.com/bblanchon/pdfium-binaries |
| SkiaSharp 4.150.1 | Image surface dependency used by PDFtoImage | MIT | https://github.com/mono/SkiaSharp |
| PdfPig 0.1.15 | Normal PDF text extraction | Apache-2.0 | https://github.com/UglyToad/PdfPig |
| SharpCompress 0.50.4 | Archive inspection | MIT | https://github.com/adamhathcock/sharpcompress |
| Microsoft.Data.Sqlite 10.0.11 | Local SQLite index storage | MIT | https://learn.microsoft.com/dotnet/standard/data/sqlite/ |
| Microsoft.ML.OnnxRuntime 1.29.0 | Local SigLIP ONNX inference | MIT | https://github.com/microsoft/onnxruntime |
| Whisper.net 1.9.1 | .NET binding for local whisper.cpp speech transcription | MIT | https://github.com/sandrohanea/whisper.net |
| Whisper.net.Runtime 1.9.1 | Native CPU whisper.cpp runtime packaged for Whisper.net | MIT | https://github.com/sandrohanea/whisper.net |
| Ollama | Local model host for Qwen embedding and query models | MIT | https://github.com/ollama/ollama |
| Qwen3 Embedding 0.6B | Optional local semantic embeddings via Ollama | Apache-2.0 | https://huggingface.co/Qwen/Qwen3-Embedding-0.6B |
| Qwen3 4B | Optional local query interpretation via Ollama | Apache-2.0 | https://huggingface.co/Qwen/Qwen3-4B |
| SigLIP 2 Base Patch16 224 | Optional local image/text embeddings | Apache-2.0 | https://huggingface.co/google/siglip2-base-patch16-224 |
| Whisper Small GGML | Optional local speech-to-text model file | MIT | https://huggingface.co/ggerganov/whisper.cpp |
| FFmpeg | Media metadata, audio decoding for transcription, and video-frame extraction | GPL-3.0-or-later (gyan.dev essentials build) | https://ffmpeg.org/ |
| SearXNG | Optional local metasearch engine behind the Web provider | AGPL-3.0 | https://github.com/searxng/searxng |
| Inno Setup 6 | Builds the Windows installer | Inno Setup License (BSD-style) | https://jrsoftware.org/isinfo.php |

## How each component reaches the user

"Bundled" means it is inside the installer or portable archive. "Downloaded" means NEXUS
fetches it only when the user asks, over HTTPS, verified against a pinned SHA-256.
"External" means NEXUS talks to something the user already had or installed themselves and
redistributes nothing.

| Component | Version | Delivery | License | Official source | Notice required |
| --- | --- | --- | --- | --- | --- |
| Microsoft.Data.Sqlite | 10.0.11 | Bundled | MIT | https://learn.microsoft.com/dotnet/standard/data/sqlite/ | Yes |
| SQLite (inside the above) | as packaged | Bundled | Public domain | https://sqlite.org/ | No |
| PdfPig | 0.1.15 | Bundled | Apache-2.0 | https://github.com/UglyToad/PdfPig | Yes |
| PDFtoImage | 5.4.0 | Bundled | MIT | https://github.com/sungaila/PDFtoImage | Yes |
| bblanchon.PDFium.Win32 | 152.0.7961 | Bundled | Apache-2.0 | https://github.com/bblanchon/pdfium-binaries | Yes |
| SkiaSharp | 4.150.1 | Bundled | MIT | https://github.com/mono/SkiaSharp | Yes |
| SharpCompress | 0.50.4 | Bundled | MIT | https://github.com/adamhathcock/sharpcompress | Yes |
| TesseractOCR (.NET wrapper) | 5.5.2 | Bundled | Apache-2.0 | https://github.com/Sicos1977/TesseractOCR | Yes |
| Tesseract `eng.traineddata` | tessdata_fast | Bundled | Apache-2.0 | https://github.com/tesseract-ocr/tessdata_fast | Yes |
| Microsoft.ML.OnnxRuntime | 1.29.0 | Bundled | MIT | https://github.com/microsoft/onnxruntime | Yes |
| Whisper.net | 1.9.1 | Bundled | MIT | https://github.com/sandrohanea/whisper.net | Yes |
| Whisper.net.Runtime | 1.9.1 | Bundled | MIT | https://github.com/sandrohanea/whisper.net | Yes |
| System.Drawing.Common | 10.0.11 | Bundled | MIT | https://github.com/dotnet/runtime | Yes |
| Microsoft.Extensions.* | 10.0.11 | Bundled | MIT | https://github.com/dotnet/runtime | Yes |
| .NET 8 Desktop Runtime | 8.x | Downloaded by the installer when absent | MIT | https://dotnet.microsoft.com/download/dotnet/8.0 | Yes |
| FFmpeg (gyan.dev essentials) | 9.0.1 | Downloaded on request | GPL-3.0-or-later | https://github.com/GyanD/codexffmpeg | **Yes - see below** |
| Whisper Small GGML | `ggml-small.bin` | Downloaded on request | MIT | https://huggingface.co/ggerganov/whisper.cpp | Yes |
| SigLIP 2 Base Patch16 224 (ONNX) | rev `ba1f3b08` | Downloaded on request | Apache-2.0 | https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX | Yes |
| Qwen3 Embedding 0.6B | `qwen3-embedding:0.6b` | Pulled by Ollama on request | Apache-2.0 | https://huggingface.co/Qwen/Qwen3-Embedding-0.6B | Yes |
| Qwen3 4B | `qwen3:4b` | Pulled by Ollama on request | Apache-2.0 | https://huggingface.co/Qwen/Qwen3-4B | Yes |
| Ollama | user-installed | External | MIT | https://github.com/ollama/ollama | No |
| SearXNG (container image) | `searxng/searxng:latest` | Pulled by the user's container engine | AGPL-3.0 | https://github.com/searxng/searxng | **Yes - see below** |
| Podman / Docker | user-installed | External | Apache-2.0 | https://podman.io / https://docker.com | No |
| Inno Setup | 6.x | Build tool only, never shipped | Inno Setup License | https://jrsoftware.org/isinfo.php | No |

### Items a human should review before public distribution

These are flagged as needing a decision. They are not legal conclusions, and nobody on the
NEXUS side is offering legal advice.

- **FFmpeg (GPL-3.0-or-later).** NEXUS does not bundle it and does not link against it. It
  downloads the publisher's own build when the user asks and runs it as a separate
  process. Whether fetching a GPL binary on a user's behalf creates a distribution
  obligation for this project is a question for a lawyer. Corresponding source is published
  at <https://github.com/GyanD/codexffmpeg> and <https://git.ffmpeg.org/ffmpeg.git>. A
  reviewer who would rather avoid the question can point the catalog at an LGPL-only
  FFmpeg build; that is one entry in `src/Nexus.App/Assets/components.json`.
- **SearXNG (AGPL-3.0).** NEXUS ships no SearXNG code. It asks the user's own container
  engine to pull the official image and then talks to it over local HTTP. The AGPL network
  clause binds whoever operates the service, which here is the user, on their own machine,
  for themselves. Confirm that reading matches your risk tolerance.
- **Model weights.** Qwen3 (Apache-2.0), SigLIP 2 (Apache-2.0) and Whisper (MIT) are
  permissively licensed, but model releases often carry use restrictions in an
  acceptable-use policy rather than in the licence text. Read the model cards before
  publishing.
- **Trademark.** "NEXUS" is a common word already used by other products. A trademark
  search is worth doing before publishing under that name.

## Components downloaded on request

NEXUS ships neither FFmpeg binaries nor AI model weights. Both are downloaded only when a
user asks for them, from the publisher's own release, and verified against a SHA-256 pinned
in `src\Nexus.App\Assets\components.json` and `src\Nexus.App\Assets\models.json` before
anything is unpacked.

FFmpeg is distributed by NEXUS only in the sense that NEXUS fetches it on request. The
build it installs is the gyan.dev "essentials" build, which is GPL-3.0-or-later. Its build
scripts are published at <https://github.com/GyanD/codexffmpeg> and the corresponding
FFmpeg source at <https://git.ffmpeg.org/ffmpeg.git>. NEXUS invokes it as a separate
process and does not link against it.

SearXNG runs as a container the user chooses to start. NEXUS talks to it over HTTP on
localhost and does not redistribute it.

## NuGet dependency inventory

Generated from `dotnet list Nexus.sln package --include-transitive` and the local NuGet
package metadata on 2026-08-28. "Runtime" means the package can appear in the built app or
is a runtime dependency of a package that can appear in the built app. "Test-only" means it
is referenced only by test projects and is not distributed with NEXUS release artifacts.
NEXUS does not modify any of these packages.

| Package | Version | License | Source/project URL | Distribution |
| --- | --- | --- | --- | --- |
| bblanchon.PDFium.Linux | 152.0.7961 | Apache-2.0 | https://github.com/bblanchon/pdfium-binaries | Runtime transitive |
| bblanchon.PDFium.macOS | 152.0.7961 | Apache-2.0 | https://github.com/bblanchon/pdfium-binaries | Runtime transitive |
| bblanchon.PDFium.Win32 | 152.0.7961 | Apache-2.0 | https://github.com/bblanchon/pdfium-binaries | Runtime transitive |
| Microsoft.Data.Sqlite | 10.0.11 | MIT | https://docs.microsoft.com/dotnet/standard/data/sqlite/ | Runtime |
| Microsoft.Data.Sqlite.Core | 10.0.11 | MIT | https://docs.microsoft.com/dotnet/standard/data/sqlite/ | Runtime transitive |
| Microsoft.Extensions.AI.Abstractions | 10.2.0 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Configuration | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Configuration.Abstractions | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Configuration.Binder | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Configuration.CommandLine | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Configuration.EnvironmentVariables | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Configuration.FileExtensions | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Configuration.Json | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Configuration.UserSecrets | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.DependencyInjection | 10.0.11 | MIT | https://dot.net/ | Runtime |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Diagnostics | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Diagnostics.Abstractions | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.FileProviders.Abstractions | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.FileProviders.Physical | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.FileSystemGlobbing | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Hosting | 10.0.11 | MIT | https://dot.net/ | Runtime |
| Microsoft.Extensions.Hosting.Abstractions | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Http | 10.0.11 | MIT | https://dot.net/ | Runtime |
| Microsoft.Extensions.Logging | 10.0.11 | MIT | https://dot.net/ | Runtime |
| Microsoft.Extensions.Logging.Abstractions | 10.0.11 | MIT | https://dot.net/ | Runtime |
| Microsoft.Extensions.Logging.Configuration | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Logging.Console | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Logging.Debug | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Logging.EventLog | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Logging.EventSource | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Options | 10.0.11 | MIT | https://dot.net/ | Runtime |
| Microsoft.Extensions.Options.ConfigurationExtensions | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.Extensions.Primitives | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| Microsoft.ML.OnnxRuntime | 1.29.0 | MIT-style package license file | https://github.com/Microsoft/onnxruntime | Runtime |
| Microsoft.ML.OnnxRuntime.Managed | 1.29.0 | MIT-style package license file | https://github.com/Microsoft/onnxruntime | Runtime transitive |
| Microsoft.Win32.SystemEvents | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| PdfPig | 0.1.15 | Apache-2.0 | https://github.com/UglyToad/PdfPig | Runtime |
| PDFtoImage | 5.4.0 | MIT | https://github.com/sungaila/PDFtoImage | Runtime |
| SharpCompress | 0.50.4 | MIT | https://github.com/adamhathcock/sharpcompress | Runtime |
| SkiaSharp | 4.150.1 | MIT | https://go.microsoft.com/fwlink/?linkid=868515 | Runtime transitive |
| SkiaSharp.NativeAssets.Linux.NoDependencies | 4.150.1 | MIT | https://go.microsoft.com/fwlink/?linkid=868515 | Runtime transitive |
| SkiaSharp.NativeAssets.macOS | 4.150.1 | MIT | https://go.microsoft.com/fwlink/?linkid=868515 | Runtime transitive |
| SkiaSharp.NativeAssets.Win32 | 4.150.1 | MIT | https://go.microsoft.com/fwlink/?linkid=868515 | Runtime transitive |
| SQLitePCLRaw.bundle_e_sqlite3 | 2.1.12 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw | Runtime transitive |
| SQLitePCLRaw.core | 2.1.12 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw | Runtime transitive |
| SQLitePCLRaw.lib.e_sqlite3 | 2.1.12 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw | Runtime transitive |
| SQLitePCLRaw.provider.e_sqlite3 | 2.1.12 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw | Runtime transitive |
| System.Diagnostics.DiagnosticSource | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| System.Diagnostics.EventLog | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| System.Drawing.Common | 10.0.11 | MIT | https://github.com/dotnet/winforms | Runtime |
| System.IO.Pipelines | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| System.Memory | 4.5.5 | MIT-style package license URL | https://dot.net/ | Runtime transitive |
| System.Numerics.Tensors | 9.0.0 | MIT | https://dot.net/ | Runtime transitive |
| System.Reflection.Emit | 4.7.0 | MIT | https://github.com/dotnet/corefx | Runtime transitive |
| System.Security.Cryptography.ProtectedData | 10.0.11 | MIT | https://dot.net/ | Runtime |
| System.Text.Encodings.Web | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| System.Text.Json | 10.0.11 | MIT | https://dot.net/ | Runtime transitive |
| TesseractOCR | 5.5.2 | Apache-2.0 | https://github.com/Sicos1977/TesseractOCR | Runtime |
| Whisper.net | 1.9.1 | MIT-style package license file | https://github.com/sandrohanea/whisper.net | Runtime |
| Whisper.net.Runtime | 1.9.1 | MIT | https://github.com/sandrohanea/whisper.net | Runtime |
| Whisper.net.Runtime.Metal | 1.9.1 | MIT | https://github.com/sandrohanea/whisper.net | Runtime transitive |
| Microsoft.CodeCoverage | 18.9.0 | MIT | https://github.com/microsoft/vstest | Test-only |
| Microsoft.NET.Test.Sdk | 18.9.0 | MIT | https://github.com/microsoft/vstest | Test-only |
| Microsoft.TestPlatform.ObjectModel | 18.9.0 | MIT | https://github.com/microsoft/vstest | Test-only |
| Microsoft.TestPlatform.TestHost | 18.9.0 | MIT | https://github.com/microsoft/vstest | Test-only |
| xunit | 2.9.3 | Apache-2.0 | https://github.com/xunit/xunit | Test-only |
| xunit.abstractions | 2.0.3 | Apache-2.0 license URL | https://github.com/xunit/xunit | Test-only |
| xunit.analyzers | 1.18.0 | Apache-2.0 | https://github.com/xunit/xunit.analyzers | Test-only |
| xunit.assert | 2.9.3 | Apache-2.0 | https://github.com/xunit/xunit | Test-only |
| xunit.core | 2.9.3 | Apache-2.0 | https://github.com/xunit/xunit | Test-only |
| xunit.extensibility.core | 2.9.3 | Apache-2.0 | https://github.com/xunit/xunit | Test-only |
| xunit.extensibility.execution | 2.9.3 | Apache-2.0 | https://github.com/xunit/xunit | Test-only |
| xunit.runner.visualstudio | 3.1.5 | Apache-2.0 | https://github.com/xunit/visualstudio.xunit | Test-only |
