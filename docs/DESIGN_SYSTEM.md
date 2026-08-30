# Design System

NEXUS uses a dark aerospace-intelligence visual language while staying productivity-focused and readable.

Principles:

- speed before ornament
- dense result rows, not oversized cards
- status information should be subtle and truthful
- cyan/teal accents communicate focus, connection, and activity
- amber and red are reserved for warning and failure states

Implementation:

- Design tokens live in `src/Nexus.App/Themes/Tokens.xaml`.
- Shared icons live in `src/Nexus.App/Themes/Icons.xaml`.
- Reusable control styles live in `src/Nexus.App/Themes/Controls.xaml`.

Token categories include backgrounds, surfaces, borders, text, accent colors, status colors, focus, selection, spacing, radii, typography, motion, shadows, and glow.

UI rules:

- Result rows remain compact and keyboard-navigable.
- Buttons use established commands and actions.
- Empty states explain what is actually missing.
- Loading indicators correspond to real work.
- Provider statuses report configured, ready, offline, unauthorized, rate-limited, or error states honestly.

Anti-patterns:

- fake telemetry
- decorative graphs with invented numbers
- oversized marketing hero screens
- generic giant cards
- hidden inert buttons
- chatbot or assistant framing
