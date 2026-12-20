<div align="center">

# N E X U S

### Everything you need to find. One place to search.

An open-source, privacy-first universal search engine for Windows.<br>
Find files, code, documents, media, browser data and more — without leaving your desktop.

[![Download NEXUS](https://img.shields.io/badge/Download-NEXUS-2563EB?style=for-the-badge&logo=windows&logoColor=white)](https://github.com/dizzyguy12/NEXUS/releases/latest)
[![View source](https://img.shields.io/badge/View-Source-24292F?style=for-the-badge&logo=github)](https://github.com/dizzyguy12/NEXUS)

[![Release](https://img.shields.io/github/v/release/dizzyguy12/NEXUS?style=flat-square)](https://github.com/dizzyguy12/NEXUS/releases)
[![Downloads](https://img.shields.io/github/downloads/dizzyguy12/NEXUS/total?style=flat-square)](https://github.com/dizzyguy12/NEXUS/releases)
[![Stars](https://img.shields.io/github/stars/dizzyguy12/NEXUS?style=flat-square)](https://github.com/dizzyguy12/NEXUS/stargazers)
[![License](https://img.shields.io/badge/License-MIT-green?style=flat-square)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D4?style=flat-square)](#getting-started)

[Features](#features) · [Local Intelligence](#local-intelligence) · [Download](#getting-started) · [Privacy](#privacy-by-design) · [Contribute](#contributing)

</div>

---

## Meet NEXUS

Your information is scattered across folders, documents, source code, archives, browser history and media libraries. Finding it shouldn't require switching between applications or remembering exactly where you saved something.

NEXUS brings these sources together in one Windows desktop search engine. Search filenames, look inside documents, locate code with line numbers, discover duplicate files, and optionally search by meaning instead of exact keywords.

**Not a chatbot. Not a cloud-dependent search service.** Core NEXUS works offline, without an account and without AI.

<!-- Maintainer: add a real application screenshot or demo GIF here once available. -->

## Features

| Capability | What you can do |
| :--- | :--- |
| **Universal local search** | Find files, folders and indexed content with fuzzy matching and NTFS change-journal indexing. |
| **Document search** | Search inside PDFs, Office documents, text files, structured data and logs. |
| **Developer search** | Find source code with line numbers and project awareness. |
| **Archive search** | Index ZIP, RAR, 7Z, TAR and GZ archives. |
| **Media discovery** | Search media metadata and subtitles, detect similar images and extract text with OCR. |
| **Browser search** | Find browser history, bookmarks and downloads. |
| **Duplicate detection** | Discover duplicate files and visually similar images. |
| **Desktop integration** | Access Quick Search and Windows Explorer integration. |
| **Organization** | Use collections, timelines and previews to explore saved resources. |
| **Online discovery** | Optionally search the web through locally managed SearXNG, GitHub and YouTube. |
| **Maintenance** | Built-in diagnostics, backup and restore, and updater support. |

### Supported content

| Category | Examples |
| :--- | :--- |
| Documents | PDF, DOCX, PPTX, XLSX |
| Text and data | TXT, Markdown, CSV, JSON, logs |
| Archives | ZIP, RAR, 7Z, TAR, GZ |
| Development | Source code and projects |
| Media | Images, audio, video, metadata and subtitles |
| Browser data | History, bookmarks and downloads |

## Local Intelligence

NEXUS 2.0 introduces optional local intelligence for searching beyond exact filenames and keywords.

| Feature | Purpose | Illustrative search |
| :--- | :--- | :--- |
| **Semantic Search** | Find files by meaning | `notes about game development` |
| **Natural Language Search** | Express search intent in ordinary language | `show Python files modified yesterday` |
| **Image & Video Search** | Find visual content using descriptions | `a sunset over mountains` |
| **Speech Search** | Find spoken words inside audio and video | `project deadline` |

These examples illustrate the intended capabilities; results depend on indexed content and configuration. Local Intelligence is optional. Disable it at any time and continue using core search.

## Getting started

### Download for Windows

1. Open the [latest release](https://github.com/dizzyguy12/NEXUS/releases/latest).
2. Download `NEXUS-Setup.exe` from **Assets**.
3. Run the installer and follow the setup instructions.
4. Launch NEXUS and start exploring your indexed content.

[![Get NEXUS](https://img.shields.io/badge/Get%20NEXUS-Latest%20Release-2563EB?style=for-the-badge&logo=github)](https://github.com/dizzyguy12/NEXUS/releases/latest)

> [!NOTE]
> The published 2.0.0 installer is currently unsigned, so Windows SmartScreen may display a warning. Download only from the official repository, verify the published SHA-256 checksum, and follow your device's security policies. Trusted code signing is supported by the release pipeline.

## Privacy by design

- No NEXUS account required.
- No telemetry.
- Core search works without an internet connection.
- Local file contents stay on your computer.
- AI features and online providers are optional.

When using online providers such as Web Search, GitHub or YouTube, the query required by that provider is sent to its service. Credential-based integrations use credentials configured by the user; NEXUS does not ship with the developer's private API keys or tokens.

Read the [privacy policy](PRIVACY.md) and [security documentation](SECURITY.md) for details.

## Release history

| Version | Highlights |
| :--- | :--- |
| **[2.0](https://github.com/dizzyguy12/NEXUS/releases/tag/v2.0.0)** | Optional semantic search, natural-language search, visual search and speech transcription. |
| **1.5** | NTFS change-journal indexing, fuzzy search, Quick Search, OCR, duplicate detection, image similarity, Explorer integration, diagnostics, backup/restore and updater. |
| **1.0** | Local files, documents, code, projects, archives, media, subtitles, browser data, collections, timeline, previews and online search providers. |

Each version builds on the capabilities of the previous release.

## Build from source

### Development requirements

- Windows 10 or 11
- .NET 8 SDK
- Inno Setup 6 (for installer builds)

```powershell
git clone https://github.com/dizzyguy12/NEXUS.git
cd NEXUS
dotnet restore Nexus.sln
dotnet build Nexus.sln
dotnet test Nexus.sln
```

### Build release artifacts

```powershell
.\BUILD-NEXUS.ps1 -Version 2.0.0
```

<details>
<summary>Other release build commands</summary>

```powershell
.\BUILD-NEXUS.ps1 -Version 1.0.0
.\BUILD-NEXUS.ps1 -Version 1.5.0
.\BUILD-NEXUS.ps1 -All
```

</details>

Release artifacts are written to `artifacts\`.

## Contributing

NEXUS is open source. Bug reports, feature suggestions, documentation improvements and code contributions are welcome.

- **Found a bug?** [Open an issue](https://github.com/dizzyguy12/NEXUS/issues/new) with reproduction steps, your Windows version and relevant diagnostics. Remove private information before sharing logs.
- **Have an idea?** Describe the problem and proposed improvement in an issue.
- **Want to contribute code?** Fork the repository, create a feature branch, make focused changes, run the tests and submit a pull request.

Please never commit private keys, PFX files, certificate passwords, access tokens, API keys, OAuth secrets, or personal NEXUS settings and databases.

## Documentation

| Resource | Description |
| :--- | :--- |
| [Privacy](PRIVACY.md) | Local data and online provider behavior |
| [Security](SECURITY.md) | Security and signing information |
| [Third-party notices](THIRD_PARTY_NOTICES.md) | Dependency licensing |
| [Technical documentation](docs/) | Additional project documentation |
| [Releases](https://github.com/dizzyguy12/NEXUS/releases) | Downloads and release notes |

## License

NEXUS is released under the [MIT License](LICENSE). Third-party components remain subject to their respective licenses; see [third-party notices](THIRD_PARTY_NOTICES.md).

---

<div align="center">

**Your PC. Your data. Your search.**

If NEXUS helps you, consider giving the project a star on GitHub.<br>
Feedback and contributions help make NEXUS better.

[Download](https://github.com/dizzyguy12/NEXUS/releases/latest) · [Report an issue](https://github.com/dizzyguy12/NEXUS/issues) · [Star on GitHub](https://github.com/dizzyguy12/NEXUS)

</div>
