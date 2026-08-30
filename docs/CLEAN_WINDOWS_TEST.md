# The clean Windows test

Every automated test in this repository runs on a machine that has the .NET SDK, the source
tree, Ollama, a populated model cache and a working SearXNG container. A random person
downloading NEXUS has none of those. This test is the only thing that answers the question
that actually matters: **does NEXUS work for someone who has never heard of it?**

It cannot be run on a development machine. `build\TEST-CLEAN-WINDOWS.ps1` refuses to report
a result on one, and reports `INVALID` instead.

## What counts as a clean machine

A Windows 11 installation (build 22000 or later) that has never had NEXUS built or run on
it, with at least 25 GB free. The precheck fails the run if it finds any of:

- NEXUS installed, or `%LOCALAPPDATA%\NEXUS` present from an earlier run
- A NEXUS model or component cache
- The NEXUS source repository
- The .NET SDK or Visual Studio
- Ollama, FFmpeg or Tesseract
- Anything already listening on port 8888

WSL, the .NET Desktop Runtime, Docker and Podman are recorded but do not disqualify the run.
A stock Windows 11 machine may legitimately have WSL, and the installer is allowed to
provide the .NET runtime. The point is that the test must not quietly lean on the
developer's environment — not that the machine must be stripped of everything.

## Getting a clean machine

In rough order of how well they serve the test:

**A spare physical PC, reset via Settings → System → Recovery → Reset this PC → Remove
everything.** The most faithful option. It is the only one that tests real hardware, a real
reboot and a real network.

**A Hyper-V virtual machine.** Enable Hyper-V (requires administrator), create a Generation 2
VM with 8 GB RAM and a 60 GB disk, and install Windows 11 from the official ISO. Give it
internet access and a checkpoint taken immediately after Windows setup, so each release can
start from the same clean state.

**A cloud Windows 11 VM.** Azure, AWS or any provider that offers a Windows 11 desktop image.
Convenient, and nested virtualisation is often available, which matters because the web
search setup needs a container engine.

**Windows Sandbox** covers part of the test and not the rest. It gives a genuinely pristine
Windows every launch, which is ideal for install, launch, search and uninstall. But it
cannot reboot, so restart persistence goes untested; nested virtualisation is normally
unavailable, so the WSL and container path for web search will not work; and everything is
discarded on close, so the 5 GB of 2.0 models must be downloaded again each session. Use it
for a fast first pass, not for the final gate.

Whichever you choose, the machine must reach the internet: NEXUS 2.0 downloads its models,
and the web search setup pulls a container image.

## Running the test

Copy `artifacts\` and `build\TEST-CLEAN-WINDOWS.ps1` to the clean machine — not the source
tree, which would disqualify it. Then:

```powershell
powershell -ExecutionPolicy Bypass -File .\TEST-CLEAN-WINDOWS.ps1
```

It records the machine's Windows edition, version, build, architecture and free disk space,
checks for every contaminant above, then for each of 1.0, 1.5 and 2.0 installs silently,
verifies the installed version, launches the application, confirms it creates its database
and settings, indexes a folder, runs a real search, uninstalls, and confirms user data
survives the uninstall. Results are written to `artifacts\clean-windows-report.json`.

Exit code 0 means the machine was clean and every automated check passed.

## The manual part

Roughly twenty checks cannot be automated because they are about what a person sees. The
script lists them per release; they are the whole reason the test exists. In particular:

- **The installer wizard.** Run it without `/VERYSILENT`. Every page must read clearly to
  someone who has never heard of NEXUS.
- **SmartScreen.** Note exactly what warning appears and how many clicks it takes to get
  past it. Until a certificate exists this is the single biggest obstacle a real user faces.
  See [Code signing](CODE_SIGNING.md).
- **Web search setup.** Open Settings, choose Set Up Free Web Search, approve any Windows
  prompt, and confirm it reaches Connected. This is the step most likely to behave
  differently on a machine that has never run a container.
- **Restart persistence.** Restart Windows, open NEXUS, and confirm the index and web search
  are still there.
- **Model provisioning (2.0).** Install each model from scratch on the Intelligence screen.
  Do not copy models from another machine. Confirm each reaches Ready only after its check
  actually runs.
- **Real inference (2.0).** Run a semantic search, an image search and a speech search, and
  confirm each returns real results.
- **AI disabled (2.0).** Turn Local Intelligence off and confirm the whole product still
  works. NEXUS must be fully useful with every AI feature off.

## The upgrade test

`build\TEST-UPGRADE.ps1` installs 1.0, builds an index, upgrades in place to 1.5, then to
2.0, and confirms the index, settings and history survive each step. Run it on a clean
machine as well — an upgrade path that only works where the developer's data already exists
is not an upgrade path.

## Recording the result

The gate is met when, on a machine that the precheck accepted:

- the script exits 0,
- every manual check above has been performed and passed by a person, and
- the exact Windows edition, version and build are recorded alongside the result.

Anything less is an untested release, however many automated checks passed elsewhere.
