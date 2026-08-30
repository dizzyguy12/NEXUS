# Security

## Reporting a vulnerability

Report security issues privately by opening a **draft security advisory** on the project's
GitHub repository, or by email to the maintainer address listed there. Please do not open a
public issue for an unfixed vulnerability.

Include what you did, what happened, and what you expected. A proof of concept helps. You
will get an acknowledgement, and a fix or an explanation of why something is not a
vulnerability.

## Supported versions

| Version | Supported |
| --- | --- |
| 2.0.x | Yes |
| 1.5.x | Yes |
| 1.0.x | Yes |
| Older | No |

## What NEXUS does to stay safe

### Everything from outside is untrusted

File names, archive contents, browser databases, provider responses and AI model output are
all treated as hostile input.

- **Web, GitHub and YouTube results** are parsed as data. Only `http` and `https` links are
  ever handed to the shell, so a provider cannot return a `file:` or `javascript:` URL and
  have NEXUS open it.
- **AI model output is never executed.** The natural-language query interpreter returns
  JSON that is schema-validated and mapped onto an allow-list of NEXUS search operators and
  sources. There is no code path from model output to a shell, a process, or the
  filesystem. A model that returns something unexpected produces a failed interpretation
  and NEXUS falls back to ordinary search.
- **Archives** are inspected, not trusted. Entries are matched by file name only, so a
  crafted `..\..\..\evil.exe` entry cannot escape the destination directory. Total expanded
  size and entry counts are capped against decompression bombs.
- **Browser databases** are copied to a read-only snapshot before being queried, so a
  locked or in-use profile is never written to.

### External processes

Every external program — FFmpeg, ffprobe, the container engine, `wsl.exe`, `signtool` — is
started with an **argument list**, never a command string. No shell is involved, so a path
containing spaces, quotes, `&` or `|` cannot be reinterpreted as extra arguments. NEXUS
never invokes `cmd.exe` or `powershell.exe` to run a constructed command line.

The one place `UseShellExecute` is used is opening a file or folder the user selected, so
that Windows picks the right default application. The path is validated first and passed as
an argument, not concatenated.

### Downloads

NEXUS downloads three kinds of thing: AI models, FFmpeg, and update packages.

- Remote downloads must be **HTTPS**. Plain HTTP is accepted only for loopback addresses,
  because that is how local services such as Ollama and SearXNG are reached and no network
  is crossed.
- Every downloaded file is written to a **temporary name** (`.download`) and is only moved
  into place after its **SHA-256** matches the value pinned in the shipped manifest. A
  cancelled, failed or tampered download therefore cannot leave behind a file that later
  looks valid.
- **Free disk space is checked** before a multi-gigabyte download starts, with a cushion,
  so a full disk produces a clear message rather than a corrupt install.
- Archives are unpacked only after verification, and only the specific executables the
  manifest names are extracted.

### Updates

The updater will not replace a working installation with something it has not verified.

- The update manifest must be served over **HTTPS**.
- The package's **SHA-256 must match** the manifest.
- The package's **architecture must match** the running build.
- The package must contain a recognisable `NEXUS.exe` in a layout the updater understands.
- The hash is checked **again** immediately before staging, so a file swapped between
  verification and use is rejected.
- The apply step writes a crash-recoverable plan and keeps a backup, so an interrupted
  update rolls back rather than leaving a half-replaced installation.

### Secrets

API keys and tokens are stored with **Windows DPAPI**, encrypted to the current user
account. They are never written into `settings.json`, never written to logs, and never sent
anywhere except the provider they belong to.

The build's code-signing support redacts the certificate password from all logged output.
Where possible, prefer `NEXUS_SIGN_CERT_THUMBPRINT` with a certificate already in the
Windows certificate store over `NEXUS_SIGN_CERT_PATH` with a password, because the
thumbprint form never puts a password on a process command line.

### Local services

NEXUS talks to two local services, both bound to loopback:

- **Ollama** on `127.0.0.1:11434`
- **SearXNG** on `127.0.0.1:8888`

When NEXUS sets SearXNG up itself, the container's port is published to `127.0.0.1` only,
never to every interface, and the configuration is generated with a **freshly random secret
key** per installation. No secret is shipped in the product.

NEXUS never disables Windows Defender, SmartScreen, the firewall, or any other Windows
security feature, and never bypasses a UAC prompt. Where a component genuinely needs
administrator rights to install, Windows shows its own consent dialog and the user decides.
Declining leaves the rest of NEXUS working.

### Privilege

NEXUS runs as a normal user. It does not install a service, a driver, or a scheduled task.

Reading the NTFS change journal requires administrator rights on Windows; when NEXUS is not
elevated it says so plainly and uses folder watching with periodic reconciliation instead.
It does not ask for elevation to index.

## Known limitations

- **Released binaries are currently unsigned.** Windows SmartScreen will warn on first run
  until a trusted Authenticode certificate is used to sign them. The build pipeline fully
  supports signing; no certificate is configured.
- Reading the NTFS change journal needs elevation, so the accelerated indexing path is
  unavailable to a normal user. This is a Windows constraint, not a NEXUS one.
