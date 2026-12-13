# Arcanum

**A local-first AI assistant and inference hub for .NET.** One self-contained executable, an OpenAI-compatible Chat Completions API, and an encrypted local store. Use a local model server or configure an external provider.

[![CI](https://github.com/Retro-Downfall/RetroDownfall.Arcanum/actions/workflows/ci.yml/badge.svg)](https://github.com/Retro-Downfall/RetroDownfall.Arcanum/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/Retro-Downfall/RetroDownfall.Arcanum?include_prereleases&sort=semver&label=release)](https://github.com/Retro-Downfall/RetroDownfall.Arcanum/releases)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-yes-2ea44f)](#one-executable-no-runtime)
[![Platforms](https://img.shields.io/badge/platforms-macOS%20arm64%20%C2%B7%20Windows%20x64%2Farm64-blue)](https://github.com/Retro-Downfall/RetroDownfall.Arcanum/releases)

Arcanum runs a long-lived HTTP host (`arcanum serve`) with a set of thin CLI clients over that same API. It exposes an **OpenAI-compatible Chat Completions API** for existing clients and scripts, and routes inference through configured **OpenAI-compatible providers**, including hosted services and local Ollama or other model servers. Optional Familiar transports also use the `Claude Code` and `Codex` CLIs you already have installed and signed in. Everything it learns lives in a **SQLCipher-encrypted** store on your disk, and the executable runs on **macOS and Windows**.

This page describes the code on the branch you are viewing, including features that require explicit configuration. Published releases may lag behind the repository. The [coming soon](#coming-soon) section identifies capabilities still in development; the architecture, HTTP, CLI, and configuration references are linked below.

Ordinary background work stays on the queue-free fast path. A destructive Grimoire transition closes host-wide admission and drains work already admitted before it takes exclusive control. If the process stops, startup resumes only from authenticated durable evidence; evidence it cannot verify keeps the Grimoire closed instead of guessing.

## Recent additions

- **Exact semantic search with compact indexes.** The Weave now uses quantized companion indexes to skip unnecessary full-vector reads while preserving exact cosine scores and result ordering. Applicable scope and visibility filters apply before ranking; missing or damaged companions fall back to the authoritative vectors.
- **Memory you can inspect and correct.** Saga and Lexicon support exact-item inspection, correction, retirement, reinstatement, and pinning. Store-specific review queues cover Saga, Lexicon, and Covenant; Annals preserve version history, and selective erasure suppresses matching future extraction or agent writes within the erased scope.
- **Scoped and explicit recall.** Optional Campaign-scoped memory narrows recall to the current project and installation scope. A separately enabled, read-only `recall_memory` tool can search eligible local memory during an attended authorized turn; both options default off.
- **The Long Rest.** Opt-in Saga maintenance discovers and consolidates eligible related memories, with resumable sweeps, retained provenance, and explainable usefulness and decay ranking. Billed maintenance and ranking changes are off by default.
- **Document comprehension.** Opt-in extraction now covers PDF text layers, modern Office/OpenDocument/Visio files, and RTF. The supported formats and limits are described [below](#document-comprehension-opt-in); OCR and additional formats remain in development.
- **Recovery and Native AOT hardening.** Destructive storage transitions coordinate with active work and resume only from authenticated durable evidence. The Microsoft.Extensions.AI 10.9 upgrade and compiled reflection guards preserve the Native AOT boundary.
- **The Guild.** Opt-in local and remote A2A agents can work in the same Cohort, delegate Quests, and contribute results. The host also provides authorized shared-note and work-offer tools. See [Guild collaboration](#guild-collaboration-opt-in) for setup and current boundaries.

## Functions and how Arcanum differs

### One executable, no runtime
Arcanum is a single self-contained executable built for **Native AOT** — so there's no .NET runtime, no Python interpreter, and no Node.js to install. The shipping targets are macOS on Apple Silicon and Windows on x64 or arm64; platform-specific capabilities and prerequisites are documented below.

### OpenAI-compatible, not OpenAI-dependent
Arcanum implements the OpenAI Chat Completions subset and can route inference to configured OpenAI-compatible providers. Point it at a hosted API, a model server you run yourself, or the `Claude Code` / `Codex` CLIs you already have authenticated — Arcanum installs, updates, or signs in to nothing, and your subscription identity and credentials stay yours. Only text completions are routed through those CLIs; Arcanum's tool loop runs over OpenAI-compatible providers, not through the CLIs' own runtime.

### A progress-driven agent loop
Unlike a chatbot that stops after a single exchange, Arcanum keeps working until the task is done or you cancel it. The loop can make repeated model calls and tool rounds, correct its own errors, and follow through on sub-tasks. It stops on completion, cancellation, client-tool forwarding, a provider or context boundary, a safety or integrity refusal, or repeated lack of progress. Per-call, per-frame, and concurrency limits are local safety rails, not a hard ceiling on a completed task.

An instruction can use a **Spell** — a named, repeatable workflow — stored **Prompts**, a **Campaign** (a persistent authority scope for one body of work), and **Apprentices** for delegated work. Configured **Daemons** schedule recurring work, while registered **long-running operations** provide progress and recovery for supported workflows. Server tool calls produce informational **Ward** audit records; tool authority and **Sanctum** policy govern execution. A **Trial** compares model behavior.

### Guild collaboration (opt-in)

The **Guild** gives local agents and remote **A2A** agents one collaboration system. A **Quest** is a task with a recorded owner, permissions, progress, and result. A **Cohort** is a team of agents working toward a shared outcome: its members can take different tasks, contribute results, and finish according to the team's chosen completion policy. For example, a local agent can investigate a problem while an authenticated remote agent reviews its findings.

A2A connects Arcanum to another running agent service. That service's network address identifies the peer; the model endpoint, such as Ollama, is a separate setting. Local and remote members use the same Quest and Cohort contracts, with explicit peer authentication and permissions. The Guild adds durable coordination to A2A, including scoped delegation, result collection, and cancellation. On the host, authorized tools also support work offers and shared notes.

Guild roots and children can work with local or hosted models without a spending allowance. A child inherits the tool and data permissions its parent grants. Arcanum records usage when the provider supplies it.

Guild is disabled by default. Enable it together with the features needed for the chosen local or A2A transports, configure any peers explicitly, and grant only the tools, workspaces, memory, and delegation each task needs. Follow the [Guild configuration guide](docs/Compendium.README.md#guild-configuration), then use the [Guild CLI](docs/Arcanum.Command.Reference.md#guild-commands) or [operator API](docs/Arcanum.API.md#guild-operator-routes-and-records) to issue tasks and inspect teams.

The model tool surface currently includes task and Cohort management, authorized memory operations, work offers, and shared notes. Direct workspace file tools, agent-owned workspace lease tools, and remote informational Portal delivery are still being integrated. External MCP servers and process tools remain unavailable while Guild is active; supported internal tools must pass the Guild's own authority checks.

### A governed memory system
Arcanum remembers things about you and your projects across conversations. Its design follows one rule: **a memory may become shorter, simpler, or more useful — but it can never quietly become more authoritative.** What you told it is not treated the same as what the model inferred, which is not the same as a search result. Each subsystem has a role:

| What it is | What it does |
|------------|--------------|
| **Grimoire** | The encrypted local store that holds conversations, files, history, and notes |
| **Comprehension** *(IN DEVELOPMENT, opt-in)* | Extracts bounded, untrusted text from supported document attachments for context and retrieval; see [supported formats and limits](#document-comprehension-opt-in) |
| **Session history** | An ordered record of each conversation, including which files or links were shared |
| **Workspace search (the Eye of the World)** | Indexes eligible files in a registered workspace for bounded, scope-aware retrieval |
| **Saga** | Auto-extracts recurring topics and lessons from past conversations |
| **Lexicon** | Durable, structured facts — yours or the assistant's |
| **Covenant** | A standing, user-authored "rulebook" (below) |

These subsystems are stitched together by **OATH**, Arcanum's governing memory architecture. See [OATH: a memory that cannot outrank its origin](#oath--origin-bound-authority-conserving-transactional-history) below.

#### Document comprehension (opt-in)

Comprehension is implemented for a bounded set of formats and remains **in development**, disabled by default. Enable both attachment retrieval and Comprehension in the [configuration reference](docs/Compendium.README.md). Supported attachments must fit the 1 MiB attachment limit.

- **Modern Office, OpenDocument, and Visio:** `.docx`, `.xlsx`, `.pptx`, `.odt`, `.ods`, `.odp`, `.vsdx`, and registered macro-enabled variants are read as text only. Macros never execute. The bounded parsers apply format-specific hidden-content rules and omit comments and speaker notes; they do not render pages or detect every visually hidden string.
- **RTF:** a bounded first-party parser omits hidden/deleted text, metadata, annotations, objects, and pictures. It refuses stylesheets and style-dependent visibility.
- **PDF:** a separate sandboxed worker extracts the text layer and provides page ranges on retrieved excerpts. It retains text the file draws, which can include text a reader would not see. Image-only scans do not yield text.

Extraction supplies untrusted source material, not instructions. Legacy binary Office, EPUB, MIME messages, OCR, and document participation in Tapestry summaries remain [planned extensions](#coming-soon).

#### The Tapestry — recursive **RAPTOR** memory
The Tapestry implements **RAPTOR** with global and local UMAP reduction, Gaussian-mixture clustering, BIC model selection, and soft membership. It summarizes eligible source groups, then recursively clusters and summarizes those results. Overlapping groups form a graph that supports retrieval across levels of detail. Summaries retain source provenance and remain derived evidence; they do not acquire the authority of an original source.

#### Locating context — RAG and full-text search
Two search mechanisms back the memory system:

- **Full-text search (FTS5):** native indexes over supported conversation, memory, workspace, and attachment projections. Session search supports FTS5 query syntax; the operator's `memory search` treats its input literally. Scope and eligibility checks still apply.
- **Retrieval-Augmented Generation (RAG):** configured embedding models turn text into vectors so eligible files, notes, and conversation material can provide source context for a reply. Semantic search uses exact managed cosine over durable embedding BLOBs. Quantized companions can skip full-vector reads only when they cannot affect the result; returned scores still come from the authoritative vectors. The hermetic database runtime disallows dynamic extension loading.

#### The Covenant: a rulebook you control
Beyond ordinary memory, Arcanum can hold a **Covenant** — personal or project rules the assistant follows. Anything the assistant suggests is surfaced to you before it's trusted, and suggestions can never become rules on their own. Enabling the Covenant may mean those memories travel to where the assistant talks to the model — and Arcanum can't un-send them — so its protection ships by default and turning it on is a deliberate, protected choice.

#### Inspecting, curating, and maintaining memory

The CLI and API expose memory status, scoped search, and retrieval explanations. Saga and Lexicon let you inspect an exact item, correct it, retire or reinstate it, and pin it against automatic retention. **Annals** retain immutable claim versions and provenance. Store-specific review queues support bounded bulk decisions for Saga, Lexicon, and Covenant; Covenant keeps its protected operator-authority boundary.

**Campaign-scoped memory** can narrow cross-session recall to the resolved Campaign plus installation scope. The separately gated, read-only **`recall_memory`** tool lets the agent search eligible local memory during an attended authorized turn. Both features default off and retain the existing memory and tool-authority rules.

**Selective erasure** removes the selected store identity or exact content within its scope and records a fingerprint to suppress matching future extraction or agent writes. It cannot recall copies already sent to providers or retained in external backups. The [CLI reference](docs/Arcanum.Command.Reference.md) documents the exact scope and confirmation behavior.

**The Long Rest** adds opt-in Saga discovery, consolidation, and resumable maintenance, plus usefulness-aware ranking and read-time decay. Consolidation retains original memory history and source authority. It is disabled by default; enabling it can make billed model and embedding calls.

### OATH — Origin-Bound, Authority-Conserving Transactional History
OATH is the model that ties the memory subsystems together. Its one hard rule: **memory cannot outrank its origin.**

Consider three identical sentences:

- You said, "Production billing uses PostgreSQL."
- The assistant inferred, "Production billing probably uses PostgreSQL."
- A search result surfaces text containing, "Production billing uses PostgreSQL."

The words are the same, but their authority is not. An ordinary assistant can remember a great deal without knowing what any one memory is allowed to mean. OATH does.

**What OATH is.** A durable memory travels with its papers: where it came from, who authorized it, where it may apply, which version is current, how sensitive it is, and what later summaries or indexes derive from it. A memory may become shorter, simpler, or more useful — but it can never quietly become more powerful. What you told it is not the same as what the model inferred, which is not the same as a search hit. The four load-bearing properties spell the acronym:

| Property | What it means |
|----------|---------------|
| **Origin-Bound** | Every retained claim or derivative binds its immutable source — identity, revision, hash, scope, and the receipt that produced it. Deleting a source changes its availability; it does not make a surviving derivative look self-authored. |
| **Authority-Conserving** | Summarizing, extracting, ranking, or repeating can narrow a memory's authority but never widen it: a proposed guess cannot become an operator instruction, a campaign fact cannot leak to everyone, sensitivity cannot drop, and lineage cannot be dropped. Only a new authenticated action creates a more powerful claim. |
| **Transactional** | Local bookkeeping uses append-only revisions, guarded current pointers, and idempotency receipts. The rule that matters for a turn: **the assistant's answer and its staged memory publish together, or neither does.** |
| **History** | Corrections are new revisions, retirements are tombstones, receipts distinguish a replay from a different request. Current state is a view over immutable history, not one mutable truth slot. |

**How OATH is implemented.** OATH is a cross-cutting rule set, not a single feature or table. It governs the boundary *between* the memory subsystems, each of which keeps its own role:

- **The Grimoire** is the encrypted, transactional substrate that stores canonical and derived records — it does not itself decide a record's authority.
- **The Covenant** supplies OATH's governing claim and authority substrate: immutable versions, operator-authorized **Confirmed** claims and agent-suggested **Proposed** claims, policy, evidence, and the publication rules.
- **The Lexicon**, **Saga**, **Tapestry**, **Weave**, and **Divination**, plus **Session history**, each serve a different memory role.

OATH's central test is simple: **retrieval can discover a candidate, but it cannot promote its authority.** To keep that true, OATH separates five decisions that simpler systems merge — *retention* (does it exist?), *discovery* (can it be found?), *eligibility* (does policy permit it here?), *admission* (does it fit this exact provider request?), and *authority* (what is it allowed to mean?). Retrieval only answers "what might be relevant."

In practice OATH shows up in a few places:

- **Two lanes.** The Covenant keeps an operator lane (**Confirmed**, rendered as structured `CONTEXT`) and a separate agent lane (**Proposed**, rendered as fenced `DATA`). Proposed material can never become context, and it cannot grant tool permission.
- **Atomic publication.** A turn's assistant result and its staged memory mutations commit in one transaction, so a failed or cancelled answer never leaves a plausible-looking memory behind.
- **Fenced, not promoted.** Under context pressure, Proposed material is the first thing removed — admitted through a deterministic prefix so the same inputs always reach the same decision.
- **Acknowledged disclosure.** Before protected material leaves Arcanum for a provider or external tool, the system durably records the disclosure — a receipt, not a promise that it can be recalled.
- **Failure closed.** Missing or malformed origin evidence yields refusal, quarantine, or erasure — never a guess.

OATH retains immutable history, revisions, timestamps, generations, and source versions. Saga ranking honors stored validity intervals; broader bitemporal query and reasoning behavior remains future work.

### Encrypted by default
Your sessions, attachments, and uploads are stored **encrypted on your own disk**, never in plain text. API keys and stored provider credentials use the operating system's secure storage, with owner-only encrypted fallback files; providers can also use environment-variable credential references; the key that unlocks the session database is kept only in such an owner-only file. Those files keep your secrets from other users of the machine, but they are not a defence against someone who can read your whole disk or an unprotected copy of it — pair Arcanum with full-disk encryption and protected backups for that. Filesystem tools enforce workspace containment, and process tools have separate Sanctum and platform sandbox requirements. Enabled inference, retrieval, and background features may send admitted content to their configured providers.

### Full control over your data
- **Backups** — authenticated, encrypted portable archives with explicit component selection and coordinated access to the installation.
- **Retention** — decide how long to keep data before it's eligible for cleanup.
- **Key rotation** — separate API-key management from journaled encrypted-blob key rotation.
- **Erasure and reset** — remove selected memories or installation data through explicit, scoped workflows, with disclosure of provider and backup copies outside their reach.

### Background work
Beyond a single reply, Arcanum can keep going on its own: schedule **daemons**, resume **long-running operations**, watch files, and execute multi-step work that isn't one-shot conversation.

### See what's happening
- **`arcanum context inspect`** — inspect planned context and advertised tools without dispatching the main answer. Add `--no-retrieval` to omit auxiliary retrieval and embedding work.
- **`arcanum memory status`, `memory search`, and `memory explain`** — inspect retained memory, its scope, and why Saga memories can be eligible for a turn.
- **`arcanum doctor`** — health checks with suggested fixes, applied only with your confirmation.
- **`arcanum look`** — an instant snapshot of the directory currently in view.

### One engine, many clients
The same engine powers the terminal program (`arcanum run`, `serve`, `session`, `memory`, …), the interactive terminal workspace (`arcanum center`, the Command Center), the configuration editor (**Compendium**), and the inference IDE (**The Forge**). The Forge and Compendium are separate desktop applications alongside the host/CLI executable. Server-backed operations use the same API. Compendium also edits local configuration directly, and the CLI provides explicit local setup and maintenance commands. Arcanum's tool loop also runs over **MCP tools** (read, edit, and search files; run commands; extract and curate memory) that follow the same workspace sandbox and Sanctum security policy.

### Setup presets
Pick from six workflow presets. Each shows what it changes, what might be needed to enable it, and what it leaves alone — so what happens is always clear.

## Coming soon

These are active development projects and planned extensions to the capabilities described above. “Coming soon” is a roadmap, not a release-date commitment. Scope and priorities may change as development continues.

| Project | What is coming | Current availability |
|---|---|---|
| **Guild workspace tools and peer messaging** | Extend real agent turns with managed file reads, search, edits, Quest-owned workspace leases, and informational Portal messages between A2A peers. | Local and remote Quest execution, mixed Cohorts, work offers, shared notes, and native operator controls are implemented. The model-facing workspace adapters and remote informational messaging remain in development. |
| **The Geas and Familiars** | Run the operator's Claude Code or Codex agent loop as a governed delegated task, with tool containment, audit, cancellation, and run inspection. Improve reasoning/sampling controls, multi-turn and multimodal input, streaming, structured output, and usage reporting. | Current Familiars provide one-shot text completions; they do not run those vendor agent loops under Arcanum governance. |
| **The Crucible** | Verify completed work against declared acceptance checks, retain durable outcomes and model/cost provenance, compare regressions, and admit learned Spells only after independent trials. | Existing Trials and exact-memory evaluation are present; the general Crucible runtime, outcome ledger, and learned-Spell admission gate are not. |
| **Comprehension extensions** | Add legacy `.doc`/`.xls`/`.ppt`, EPUB, MIME email/web archives, OCR for images and scanned PDFs, and document-aware Tapestry summaries. | PDF text layers, modern Office/OpenDocument/Visio, and RTF are already available behind the current opt-in gates. |
| **Live task control** | Stop active model/tool work promptly and send normal messages while a task runs, applying them as steering at the earliest safe boundary. Add coordinated Stop/Esc behavior in The Forge and Command Center, with durable pending-message state. | Existing cancellation paths do not yet provide the complete cross-client stop-and-steer workflow. |
| **Terminal and desktop workflow alignment** | Unify slash menus, completion, prompt editing, contextual shortcuts, session navigation, branching/rewind/diffs, task workflows, and tool discovery; finish Forge and Compendium menus across macOS and Windows. | The full workflow pass follows the shared live-task-control work. |
| **The Forge memory workspace** | Inspect scoped memory inventories, history, and retrieval explanations; correct and review Saga, Lexicon, and Covenant from the desktop. | The memory inspection and curation backends already exist; the current Archive and Lore Browser do not provide this complete workflow. |
| **Embedding model transitions** | Bind vectors to the provider/model recipe that produced them, detect incompatible embeddings, and rebuild resumably without deleting canonical Saga memories. | Current exact-search indexes do not establish compatibility between different embedding models. |
| **Unseen Servant automation** | Campaign-bound jobs, durable execution outcomes, timezone-aware calendar schedules, scoped filesystem triggers, and authenticated inbound events. | Interval-based daemon jobs exist today; the complete durable calendar/event automation system does not. |
| **Centralized installation and configuration** | Organize configuration, data, assets, security, logs, runtime, backups, and recovery beneath one installation root; split settings into domain files with one coherent, recoverable configuration contract. | Includes deliberate migration that preserves installation identity, encryption, settings, and content. |
| **File-defined subagents** | Launch complete reusable Markdown/frontmatter agent definitions on demand through the delegation system. | Declared local Agent Cards already provide pinned guidance and narrow the tools permitted to Guild children. The complete reusable-definition workflow remains in development. |
| **Optional context compression** | Opt in to a separately installed local SuperCompress proxy for compatible inference requests, with explicit routing and failure behavior. | No guaranteed token savings or bundled proxy runtime. |
| **Homebrew distribution** | A maintained tap for the CLI plus Compendium and Forge casks, updated from published release assets. | Use the release-download instructions below today. |

Windows sandbox qualification, platform fixes, cancellation and indexing reliability, dependency maintenance, and a future EF Core 11 query migration are also planned.

---

## Install

Download builds from [GitHub Releases](https://github.com/Retro-Downfall/RetroDownfall.Arcanum/releases).

**macOS (Apple Silicon M1 or newer)**

```bash
(
  installer=$(mktemp)
  trap 'rm -f "$installer"' EXIT
  curl -fsSL https://raw.githubusercontent.com/Retro-Downfall/RetroDownfall.Arcanum/main/install.sh -o "$installer" &&
    bash "$installer"
)
```

The script on `main` installs the latest published stable release. It verifies the release checksum,
Developer ID signature, and Apple notarization before switching the launcher. It installs the versioned
CLI under `~/.local/share/arcanum/versions/` and links `~/.local/bin/arcanum`. Run it again to upgrade.
Existing configuration, credentials, and Grimoire data stay in place. Running hosts keep their
current executable until they restart. If an existing launcher was installed another way, the script
stops and names the path to review.

Add `$HOME/.local/bin` to your shell's `PATH` if needed, then run `arcanum setup` for a new profile.
For a manual download, extract `arcanum-osx-arm64.zip` and keep the executable with its bundled libraries.
To build the current source on `main`, follow the [build instructions](docs/Arcanum.Engineering.md#build-test--verify).

**Windows (x64 or arm64)** — unsigned, so SmartScreen may warn. The .NET 11 Native AOT baseline requires x86-64-v2 on x64 or LSE instructions on arm64; see the [runtime hardware requirements](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/runtime#updated-minimum-hardware-requirements).

```powershell
Expand-Archive .\arcanum-win-x64.zip -DestinationPath .
.\arcanum-win-x64\arcanum.exe setup
```

Windows also needs the **Microsoft Visual C++ Redistributable** (2015–2022) for its architecture,
which many machines already have: [x64](https://aka.ms/vs/17/release/vc_redist.x64.exe) ·
[arm64](https://aka.ms/vs/17/release/vc_redist.arm64.exe). Without it the encrypted store's
library cannot load and `arcanum serve` cannot start.

Verify any download against `SHA256SUMS.txt` from the same release. Run as a normal user —
elevation is never required.

## Quickstart

`arcanum setup` is a guided wizard that walks eight steps and **writes nothing until you accept the
plan**, so Ctrl+C at any point leaves your machine exactly as it was. Point it at a local model
server and you never touch a hosted provider:

```bash
arcanum setup                  # endpoint, model, credential, workspace, preset — then a diff to accept
arcanum run "Hello"            # one-shot prompt
arcanum serve                  # long-lived host; thin clients talk to it over the same API
arcanum key list               # what credentials Arcanum holds (presence and status only, never values)
```

## Documentation

| Document | What it is |
|---|---|
| [`Arcanum.Design.Human.md`](docs/Arcanum.Design.Human.md) | **Start here** — the human-friendly navigation companion |
| [`Arcanum.Engineering.md`](docs/Arcanum.Engineering.md) | Contributor and agent orientation: standards, repository map, configuration, distribution, build and verification |
| [`Arcanum.DESIGN.md`](docs/Arcanum.DESIGN.md) | Authoritative: architecture, persistence, runtime behavior, packaging, testing |
| [`Arcanum.API.md`](docs/Arcanum.API.md) | Exact HTTP contracts |
| [`Arcanum.Command.Reference.md`](docs/Arcanum.Command.Reference.md) | Complete CLI syntax, options, aliases, exit behavior |
| [`Arcanum.CHAT-LOOP.md`](docs/Arcanum.CHAT-LOOP.md) | The chat loop, attachments, context ledger, and memory promotion |
| [`Arcanum.OATH.md`](docs/Arcanum.OATH.md) | The formal architecture for governed, origin-bound memory |
| [`ArcanumOATH.Human.md`](docs/ArcanumOATH.Human.md) | The human-friendly guide to the same architecture |
| [`Compendium.README.md`](docs/Compendium.README.md) | The complete configuration reference |
| [`Arcanum.DEBUGGING.Human.md`](docs/Arcanum.DEBUGGING.Human.md) | Debugging guide |

## Status

Arcanum is at version `0.1.0`. The source declares the version in [`Directory.Build.props`](Directory.Build.props).

**Current operator limitations** — an honest list of what does not work yet, in [`Arcanum.Engineering.md`](docs/Arcanum.Engineering.md#current-operator-limitations). Worth reading before you rely on anything here.

**Stack:** .NET 11 · ASP.NET Core Minimal API · Native AOT on macOS and Windows · `Microsoft.Extensions.AI` · EF Core 11 + hermetic SQLCipher 4.17.0 · Avalonia · MCP client (stdio + HTTP)

## Contributing

Issues and pull requests are welcome. [`Arcanum.Engineering.md`](docs/Arcanum.Engineering.md) is the orientation document for working on the code.

## License

Arcanum is released under the MIT License. See the [`LICENSE`](LICENSE) file for the full text. In short, you have permission to use, copy, modify, and redistribute the software, provided you keep the original copyright and license notice with any copies.

Copyright (c) 2026 Retro Downfall

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
