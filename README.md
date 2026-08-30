# NEXUS

**Search everything on your Windows PC from one place.**

NEXUS is a Windows desktop search engine for files, folders, documents, code, projects, media, archives, browser data, saved resources, and optional online sources.

NEXUS is **not a chatbot**. Core search works without AI, without an account, and without an internet connection.

## Releases

| Version | Includes |
| --- | --- |
| **1.0** | Local files, documents, code, projects, archives, media, subtitles, browser data, collections, timeline, previews, GitHub, YouTube and Web Search support |
| **1.5** | Everything in 1.0 plus NTFS change-journal indexing, fuzzy search, Quick Search, OCR, duplicate detection, image similarity, Explorer integration, diagnostics, backup/restore and updater |
| **2.0** | Everything in 1.5 plus optional local intelligence: semantic search, natural-language search, image/video search and speech transcription |

## Highlights

- Fast local file and content search
- Code search with line numbers and project awareness
- PDF, DOCX, PPTX, XLSX, TXT, Markdown, CSV, JSON and log search
- ZIP, RAR, 7Z, TAR and GZ archive indexing
- Browser history, bookmarks and downloads
- Media metadata and subtitle search
- OCR for images and scanned documents
- Duplicate detection
- Perceptual image similarity
- Windows Explorer integration
- Quick Search overlay
- Optional Web Search through locally managed SearXNG
- Optional local AI features
- No NEXUS account required
- No telemetry

## Local Intelligence

NEXUS 2.0 can optionally enable:

- **Semantic Search** — find files by meaning, not only exact words
- **Natural Language Search** — queries such as `show Python files modified yesterday`
- **Image & Video Search** — search visual content using descriptions
- **Speech Search** — search words spoken inside audio and video

These features are optional. Core NEXUS continues working when Local Intelligence is disabled.

## Privacy

Your local file contents stay on your computer.

NEXUS has optional online providers such as Web Search, GitHub and YouTube. When you use an online provider, the query needed for that provider is sent to that service.

NEXUS does not ship with the developer's personal GitHub token, YouTube API key, or other private credentials. Credential-based integrations are configured by each user.

See [PRIVACY.md](PRIVACY.md) and [SECURITY.md](SECURITY.md) for details.

## Building NEXUS

Requirements for development:

- Windows 10/11
- .NET 8 SDK
- Inno Setup 6 for installer builds

```powershell
dotnet restore Nexus.sln
dotnet build Nexus.sln
dotnet test Nexus.sln
```

Build release artifacts with:

```powershell
.\BUILD-NEXUS.ps1 -Version 1.0.0
.\BUILD-NEXUS.ps1 -Version 1.5.0
.\BUILD-NEXUS.ps1 -Version 2.0.0
.\BUILD-NEXUS.ps1 -All
```

Release artifacts are written to `artifacts\`.

## Security and signing

The release pipeline supports Authenticode signing for `NEXUS.exe` and the installer. Public releases should be signed with a trusted code-signing certificate.

Never commit:

- PFX/private-key files
- certificate passwords
- GitHub access tokens
- YouTube/Google API keys
- OAuth secrets
- personal NEXUS settings or databases

## Documentation

- [Privacy](PRIVACY.md)
- [Security](SECURITY.md)
- [Third-party notices](THIRD_PARTY_NOTICES.md)

Additional technical documentation is available in the `docs/` directory.

## License

NEXUS source code is available under the [MIT License](LICENSE).

Third-party components remain subject to their own licenses. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
