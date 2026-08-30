# Indexing

NEXUS builds a persistent local index instead of scanning the disk for every query.

The user selects allowed locations during onboarding or from the Index workspace. The crawler stores metadata and searchable extracted text in SQLite. SQLite FTS backs filename and content search.

Indexed metadata includes:

- path, filename, parent directory, extension, and kind
- size, created and modified timestamps
- last indexed timestamp and fingerprint
- extracted text when supported and below configured limits
- project association
- archive member names
- structured metadata for language, duration, frame rate, codec, artist, image/video dimensions, and subtitles when locally available
- Windows volume serial and file identity when the filesystem exposes them
- index state

Supported high-value text formats include source code, JSON/XML/YAML, Markdown, text, SQL, logs, CSV, HTML, CSS, and related plain-text files. PDF extraction is available through PdfPig. Failures degrade to metadata-only indexing.

Archive discovery indexes archive filenames and member names for ZIP, RAR, 7Z, TAR, TAR.GZ/GZ, BZ2, XZ, ZST, CAB, ISO, JAR/APK/VSIX/NUPKG, Office Open XML, and EPUB containers when the local parser can read their directory. Nothing is extracted to disk. Suspicious member paths such as absolute paths, drive-qualified paths, or `..` traversal entries are ignored.

Media metadata is read locally. Image dimensions come from file headers. Video/audio duration, frame rate, codec, and artist metadata are read with `ffprobe` when it is already installed on the machine; NEXUS does not download it or require it.

Exclusions skip dependency caches, generated folders, build outputs, temporary browser data, and engine caches by default. Users can edit exclusions in Settings.

Live monitoring uses `FileSystemWatcher` with debounced batches. Because file events can be missed, NEXUS also runs reconciliation sweeps and performs a catch-up scan on startup.

When Windows file identity is available, NEXUS stores `(volume_serial, file_identity)` and moves an existing index row to a new path before upsert. This reduces duplicate rows after renames or moves. Unsupported filesystems return no identity and continue to use path plus fingerprint reconciliation.

Full NTFS USN Change Journal replay is not implemented yet.
