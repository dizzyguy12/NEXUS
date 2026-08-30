# Privacy

NEXUS is a local search engine. This document says exactly what stays on your computer and
exactly what does not, because "private" is a claim that only means something when it is
specific.

## The short version

Everything NEXUS does with **your files** happens on your computer. Nothing about their
contents is uploaded anywhere.

NEXUS also has **online providers** — Web search, GitHub and YouTube. Those are internet
services. When you use one, your search text goes to it. They are off or unconfigured
until you turn them on, and the interface labels them as online sources.

We will not tell you "nothing ever leaves your PC", because that would be false the moment
you use web search.

## What never leaves your computer

| | |
| --- | --- |
| Your file names, paths and contents | Indexed into a SQLite database under `%LOCALAPPDATA%\NEXUS` |
| Extracted document text | Stored in that same local index |
| OCR results | Produced locally by Tesseract |
| Browser history, bookmarks and downloads | Read from read-only copies of your local browser files |
| Semantic embeddings, transcripts, image vectors | Produced locally and stored locally |
| Search history and saved collections | Local only |
| Your API keys and tokens | Encrypted with Windows DPAPI, scoped to your user account |

NEXUS sends **no telemetry, no analytics, no crash reports and no usage statistics**. There
is no account, no sign-in and no server that belongs to NEXUS.

## What goes online, and when

| Provider | Default | What is sent | To whom |
| --- | --- | --- | --- |
| **Web search** | Not configured | Your search text | The SearXNG instance you run, which forwards it to public search engines |
| **GitHub** | Enabled, no credentials | Your search text | api.github.com |
| **YouTube** | Disabled | Your search text | YouTube Data API |
| **Update check** | See below | Your NEXUS version | Whatever update URL you configure |
| **Component downloads** | On request only | Nothing about you | GitHub releases, Hugging Face |

Only the query text is sent. NEXUS never sends file names, file contents, your index, or
anything derived from your files to an online provider.

Turning a source off in Settings stops it from being contacted at all. Offline mode
excludes every online provider from every search.

### Web search specifically

NEXUS's zero-cost web search runs **SearXNG on your own machine**. Your query goes from
NEXUS to `127.0.0.1:8888`, and SearXNG forwards it to public search engines on your behalf.
There is no NEXUS server in that path and no account anywhere.

That still means your query reaches public search engines. SearXNG does not send them your
identity, cookies or IP-linked profile in the way a normal browser search would, but the
words you typed do leave your machine.

## Local AI

Optional local intelligence (NEXUS 2.0) is **off by default**.

When you turn it on, it runs entirely on your computer:

- **Ollama** on `127.0.0.1:11434` for text embeddings and query interpretation
- **ONNX Runtime**, in-process, for image and video understanding
- **Whisper.net**, in-process, for speech transcription

There is no cloud inference path in the codebase. No OpenAI, Anthropic, Google or other
hosted model API is called, and none can be enabled. Your documents, images and audio are
never uploaded for processing.

Model files are downloaded once from Hugging Face and from Ollama's library. Those
downloads fetch the model; they send nothing about you or your files.

## Where your data lives

```text
%LOCALAPPDATA%\NEXUS\
  data\nexus.db      the search index
  settings.json      your configuration
  logs\              diagnostic logs
  cache\             thumbnails and cached provider responses
  models\            AI models you installed
  components\        optional tools such as FFmpeg
  intelligence\      embeddings and transcripts
  credentials.dat    API keys, encrypted with Windows DPAPI
```

Uninstalling NEXUS deliberately leaves this folder alone, so reinstalling does not throw
away your index. Delete the folder yourself to remove everything.

## Logs

NEXUS writes diagnostic logs locally. They record what it did — which locations were
scanned, which providers answered, what failed — and may contain file paths. They are never
transmitted anywhere. API keys and passwords are never written to them.

## What you can turn off

- Any online provider, individually
- Search history (Privacy settings)
- Cached provider responses (Privacy settings)
- Local intelligence, entirely (it is off by default)
- Automatic update checks

Turning off local intelligence does not reduce what NEXUS can do with your files locally;
it removes the semantic, visual and speech features.

## Questions this document should answer

**Does NEXUS upload my files?** No. Not their contents, not their names, not a summary.

**Does NEXUS see my searches?** There is no "NEXUS" to see them. There is no server.

**Do the AI features send my data anywhere?** No. They run locally against models on your
own disk.

**Does web search send my query to the internet?** Yes. That is what a web search is. It
goes through SearXNG running on your machine to public search engines.

**Is there telemetry?** No.
