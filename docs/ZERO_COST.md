# Zero-Cost Sources

NEXUS has no mandatory paid service, trial API, or AI dependency.

Always local:

- Local file, folder, code, document, archive, media, and project indexing.
- Browser history, bookmarks, and downloads from local Chrome, Edge, and Firefox profiles.
- Search history, saved results, activity log, source status, and provider cache.

Optional local web search:

- SearXNG can run locally with Docker from `tools/searxng`.
- The default endpoint is `http://localhost:8888`.
- Start, check, and stop scripts are included in packaged releases.

Optional API-backed providers:

- GitHub can run unauthenticated for public search, with an optional token for higher limits.
- YouTube, Brave, and Google Programmable Search remain optional and disabled until configured.
- Remote responses are cached locally for the configured cache window and can be cleared from Settings.

What NEXUS does not do:

- It does not scrape search-engine HTML.
- It does not call cloud drive APIs directly.
- It does not transmit telemetry.
- It does not upload local files, browser databases, extracted text, or credentials.
- It does not store provider credentials in settings, logs, or cache rows.
