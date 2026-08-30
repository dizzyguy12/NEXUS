# Search

NEXUS parses raw text into a typed `SearchQuery`. Downstream components consume the model, not the raw string.

Supported operators include:

- `source:github`
- `type:video`
- `ext:cpp`
- `path:downloads`
- `project:unreal`
- `modified:today`
- `created:this-week`
- `size:>1gb`
- `lang:csharp`
- `duration:>10m`
- `fps:60`
- `codec:h264`
- `artist:"Daft Punk"`
- `sort:size`
- quoted phrases such as `"wall running"`
- negated terms such as `-tutorial`
- extension wildcards such as `*.blend`

Search modes are first-class:

- All
- Local
- Web
- Code
- Media
- Documents
- Projects

Modes affect provider selection, result-kind affinity, and ranking. They are not visual-only tabs.

Ranking is deterministic. The current model combines textual relevance, source weight, recency, kind affinity, and personal signals such as pinned results. Missing/offline local resources receive a penalty, but remain visible so disconnected-drive results are understandable rather than silently lost.

Duplicate detection normalizes URLs by stripping tracking parameters and normalizes Windows paths by removing extended prefixes, case-folding, and trimming redundant separators. The strongest result survives and records alternate sources.

Sources include `source:local`, `source:browser`, `source:github`, `source:youtube`, and `source:web`. Browser aliases such as `source:history`, `source:bookmarks`, and `source:downloads` normalize to `source:browser`.

Browser result kinds can be filtered with `type:history`, `type:bookmark`, and `type:download`. `type:web` also admits browser history and bookmark results because they represent web pages captured locally.
