# Providers

Every provider implements `ISearchProvider` and returns normalized `SearchResult` objects. Provider-native API responses do not reach the UI.

Provider responsibilities:

- expose descriptor, status, supported kinds, enabled/auth state, and health
- reject unsupported requests with `CanHandle`
- respect cancellation and timeout
- translate failures into plain user-facing messages
- avoid throwing provider failures into the whole search

Implemented providers:

- Local Index: mandatory offline provider for indexed files, folders, code, media, documents, archives, and projects.
- Browser: optional offline provider for local Chrome, Edge, and Firefox history, bookmarks, and downloads. Browser SQLite files are copied to temporary read-only snapshots before being queried.
- Projects: detected project roots from the local index.
- GitHub: repository/code-style search through supported GitHub APIs, with unauthenticated mode and optional token.
- YouTube: video search through YouTube Data API when configured.
- Web: configurable adapter for supported legitimate web search APIs, including local SearXNG with no API key.

Remote providers share caching, credential checks, rate-limit handling, and failure translation through `RemoteSearchProvider`.

Credentials are stored through `ISecretStore`; the Windows implementation uses DPAPI and never logs credential values.

SearXNG configuration:

- Set Settings -> Providers -> Web backend to `SearXng`.
- Keep the default endpoint `http://localhost:8888` when using the bundled Docker helper.
- Settings > Sources has **Set up free web search**, which finds Docker or Podman, downloads the SearXNG image,
  writes a configuration with the JSON API enabled and a freshly generated secret, starts it on
  `http://localhost:8888`, and waits until a real query returns SearXNG JSON. Test, Repair and Stop sit beside it.
- `tools/searxng/docker-compose.yml` is the same service for people who would rather run it themselves.
- Web is reported **Connected** only after NEXUS has performed `/search?q=nexus&format=json` and parsed a
  results array from the response. Having Internet access, or a container that claims to be running, is never enough.
- The web provider checks the endpoint during provider refresh and reports unavailable endpoints as source health, not startup failures.
