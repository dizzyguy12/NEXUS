# Architecture

NEXUS is a .NET 8 Windows desktop application split into clear product boundaries:

- `Nexus.App`: WPF application shell, views, view models, command routing, dialogs, tray and quick-search UI.
- `Nexus.Core`: domain models, settings, result models, provider contracts, text utilities, paths, and security contracts.
- `Nexus.Search`: query parsing, deterministic ranking, duplicate detection, and provider orchestration.
- `Nexus.Indexing`: crawling, exclusions, text extraction, archive discovery, project detection, filesystem watching, and reconciliation.
- `Nexus.Storage`: SQLite database, migrations, FTS queries, library/history/saved storage, activity log, and provider cache.
- `Nexus.Providers`: local/project providers plus remote GitHub, YouTube, and configurable web providers.
- `Nexus.Platform.Windows`: shell integration, DPAPI secret storage, startup registration, network state, and file logging.

The UI never talks SQL. Providers never touch WPF controls. Storage depends on domain models, not view models. Search receives normalized provider results and produces ranked normalized results.

Application data is stored under `%LOCALAPPDATA%\NEXUS`; binaries are expected under `%LOCALAPPDATA%\Programs\NEXUS` when installed by the packaged script.

Startup flow:

1. Single-instance guard.
2. Load and validate settings.
3. Initialize database and migrations.
4. Initialize shell view models.
5. Run onboarding if needed.
6. Start indexing and provider status refresh after the UI can show progress.

Shutdown gives the indexer a bounded stop window. Missed work is repaired by reconciliation on the next launch.
