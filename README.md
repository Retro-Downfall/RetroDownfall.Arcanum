# Arcanum

Arcanum is a local-first AI assistant for your terminal. Use Command Center, its terminal user interface (TUI), to explore a codebase, edit files, and pick up a conversation where you left off. Run a model locally with Ollama or connect to a hosted provider. The same host serves the command line and OpenAI-compatible API clients.

[Install Arcanum](#install) · [Explore features](#about-arcanum) · [Read the docs](#documentation)

## Coming feature · Metamagic

**Which tests should run if the build passes?** The model can decide that when it plans the build. Asking it again after a successful build can mean sending thousands of tokens of conversation history just to get back a command it already chose.

Metamagic adapts [**HarnessMinusMinus (HarnessMM)**](https://github.com/microsoft/HarnessMinusMinus), developed by Yuhua Jiang and Feifei Gao of Tsinghua University and Chang Xu and Li Zhao of Microsoft Research Asia. Their [technical report](https://arxiv.org/html/2610.32813v3) describes how an agent can skip a model call when a tool result settles the next step.

**Metamagic runs in isolated experiments.** The stable release uses Arcanum’s ordinary agent loop.

### How Qwen4 planned a build and two tests

We ran `qwen4:35b` locally with Ollama on Apple Silicon. In one call, Qwen4 chose a .NET Release build, a required Release test, and a second test in Debug. Arcanum stored the exact tool calls and their dependencies in an **Executable Decision Graph** for that attempt.

With **guarded decision reuse**, Arcanum checks the process result, project snapshot, SDK, and permissions before each dependent step. A log line saying “build succeeded” can’t trigger the tests. Changed inputs invalidate the decision, and you can still stop the run.

Both [build verification cases](docs/Arcanum.METAMAGIC.md#installed-coding-evidence) took **two model calls** each, one to plan the work and one to report the outcome. The macOS rerun confirmed both behaviors.

| Required Release test | What happened next | Qwen4 verdict | Rerun tokens |
| --- | --- | --- | ---: |
| Failed | Arcanum skipped the Debug test | `FAIL` | 8,201 |
| Passed | Arcanum ran the Debug test and it passed | `PASS` | 8,953 |

HarnessMM’s **Certified Callback Substitution** links each skipped model request to the tool records that justified it. An independent check verified which tests actually ran and whether the final answer matched the results.

### When does a plan save tokens?

**Dependent reads.** In [two trials with three files](docs/Arcanum.METAMAGIC.md#installed-fixture-observations), each read required the previous one to succeed. Qwen4 returned the correct value from the final file in four calls with serial execution and two with a persistent plan. Token use fell from 13,675 to 7,905 in one trial and from 13,679 to 7,909 in the other. A follow-up run repeated the second result. Each planned run saved **5,770 tokens (42.2%)** and took 417 to 490 milliseconds longer than its serial counterpart.

**Independent reads.** In a separate [code inspection](docs/Arcanum.METAMAGIC.md#installed-coding-evidence), Qwen4 read a .NET project file, a test, and the implementation. All four strategies identified the faulty expression `left - right`.

| Inspection strategy | Model calls | Reported tokens | Turn time (ms) |
| --- | ---: | ---: | ---: |
| Serial | 4 | 13,419 | 5,046 |
| Independent batch | 2 | 6,682 | 5,611 |
| Single-use plan | 3 | 11,924 | 6,055 |
| Persistent plan | 2 | 7,952 | 5,344 |

A single-use plan skipped one return to the model. A persistent plan skipped two and used **40.7% fewer tokens** than serial inspection. Batching used the fewest tokens because all three files could be requested up front. The build and test sequence needed a fresh result at each step.

These trials specified the strategy in the prompt. Earlier, less specific prompts produced extra calls or text. The results demonstrate execution under explicit instructions. They don’t establish that Qwen4 will choose the best strategy on its own or that fewer calls will make a task faster.

<details>
<summary>Earlier Gemma experiment · Two dependent reads</summary>

In a [live Ollama experiment](https://github.com/Retro-Downfall/RetroDownfall.Arcanum/commit/e8f45ed60728b201fd850072f6bebaea55dd805e) with `gemma4:e4b`, the second file read depended on the first succeeding. All three runs read both files in order and returned the same independently verified answer.

| Two-file task | Model requests | Reported tokens |
| --- | ---: | ---: |
| Ask the model after the first read | 3 | 7,715 |
| Plan both reads, then ask again | 3 | 8,843 |
| Check the first result and reuse the decision | 2 | 5,915 |

Planning both reads and asking again cost an extra 1,128 tokens. Reusing the decision saved **1,800 tokens (23.3%)** against the ordinary loop on this task, including the cost of planning ahead. When every result calls for a new decision, planning ahead can cost more than it saves.

</details>

### Improving the agent loop

The *harness* is the software that selects context, calls the model, and runs tools. Following HarnessMM’s approach, Arcanum’s experimental offline optimizer can test changes to context selection and tool order together. Each round uses the previous results to refine the next revision while the model’s weights stay fixed.

Before activation, a revision must pass a separate evaluation on unseen tasks. Arcanum will check individual outcomes, count requests and tokens across retries, and measure latency. A permission or recovery failure rules out the revision.

[Read the Metamagic design and evaluation plan](docs/Arcanum.METAMAGIC.md)

<details>
<summary>HarnessMinusMinus research benchmarks and further reading</summary>

The [HarnessMinusMinus team](https://arxiv.org/html/2610.32813v3) evaluated two agent harnesses on the same 98 held-out HumanEval coding tasks. These figures describe the researchers’ configurations. Arcanum’s Qwen4 and Gemma trials above used different tasks.

| Research harness | Reduction in tokens per task | Original success rate | Success rate with HarnessMM |
| --- | ---: | ---: | ---: |
| Codex | 29.54% | 90.82% | 90.82% |
| DeepSeek | 87.93% | 71.43% | 85.71% |

The results reflect several changes, including context selection and decision reuse. The unchanged Codex average hides five newly passing tasks and five regressions. That’s why Arcanum’s evaluation compares individual outcomes.

For two perspectives on the work, read [Gao Dalie on optimizing the execution graph](https://levelup.gitconnected.com/harnessmm-i-cut-ai-agent-costs-by-87-on-token-usage-8afc6c909a29) and [Roan Brasil Monteiro on measuring the tradeoffs](https://medium.com/@roanmonteiro/harnessmm-skips-the-model-call-after-the-tool-call-b4d2295e7082). Both articles require a Medium membership.

</details>

## Install

Use a normal user account. Download packages and `SHA256SUMS.txt` from [GitHub Releases](https://github.com/Retro-Downfall/RetroDownfall.Arcanum/releases).

### macOS (Apple Silicon)

```bash
(
  installer=$(mktemp)
  trap 'rm -f "$installer"' EXIT
  curl -fsSL https://raw.githubusercontent.com/Retro-Downfall/RetroDownfall.Arcanum/main/install.sh -o "$installer" &&
    bash "$installer"
)
```

The installer verifies the stable release checksum, signature, and notarization. Run it again to upgrade. Add `$HOME/.local/bin` to your `PATH` if needed, then run `arcanum setup`. For manual installation, verify and extract `arcanum-osx-arm64.zip` and keep the executable with its bundled libraries.

### Windows (x64 or ARM64)

Install the **Microsoft Visual C++ Redistributable** for your architecture. [x64](https://aka.ms/vs/17/release/vc_redist.x64.exe) · [ARM64](https://aka.ms/vs/17/release/vc_redist.arm64.exe)

Verify the release ZIP against `SHA256SUMS.txt` and extract it. The Windows binaries are unsigned, so SmartScreen may prompt. In PowerShell, open the extracted folder and run the setup command.

```powershell
.\arcanum.exe setup
```

### Start a conversation

Choose a provider and model during setup. Run `arcanum` on macOS or `.\arcanum.exe` on Windows to open Command Center and start a Session. Use `arcanum run "Hello"` for a single prompt or `arcanum serve` to run the HTTP host. Compendium is an optional local configuration utility for editing `arcanum.json`.

On this branch, you can also send a correction during an active turn or stop it from Command Center. Published releases may differ from this branch.

## About Arcanum

### Work in the terminal or through the API

- **Command Center.** Attach files, follow tool calls as the reply streams, and resume a Session later. Use `arcanum session fork` to explore another solution from a specific entry while keeping the original conversation intact.
- **Models and providers.** List configured models with `arcanum model list` and try a different one with `--model` for a single run. Choose a model with function calling for agent tasks. For text generation, Arcanum can also use your authenticated Claude Code or Codex CLI.
- **HTTP API.** Start the host with `arcanum serve`. OpenAI-compatible clients can list models at `/v1/models`, stream replies from `/v1/chat/completions`, and request vectors from `/v1/embeddings`.

### Give an agent a task

- **Workspace tools.** Eye of the World maps folders, filenames, and recent changes. An agent can locate a sign-in handler, inspect its callers, and edit files within your project’s permissions. Arcanum feeds each tool result back to the model and can stop repetitive searches.
- **Model Context Protocol (MCP).** Connect external tool servers and inspect what each exposes with `arcanum mcp tools`. Review a workspace’s server configuration before trusting it.
- **Apprentices.** Delegate a longer job and follow its plan in the Chronicle. Pause between steps, revise the remaining work, or resume from a checkpoint.
- **The Guild.** Enable The Guild to group local agents and remote Agent2Agent (A2A) peers into a Cohort. One agent can investigate a bug while another reviews the findings. Each Quest has its own permissions, progress, and result. Guild mode excludes external MCP and command execution tools.

### Automate and evaluate recurring work

- **Campaigns and Spells.** Group related Sessions in a Campaign. Save a release review as a versioned Spell, validate its dependencies, and preview the assembled prompt with `arcanum spell cast`.
- **Daemons.** Schedule recurring background work, tune the polling interval for each job, and follow live events with `arcanum watch daemons`.
- **Trials.** Evaluate a prompt, Spell, or Apprentice goal with checks called Inquisitors. Combine a JSON Schema check for the response format with a semantic check for the meaning of the answer.

### Find evidence and inspect context

- **Exact search.** SQLite full-text search finds phrases and identifiers in indexed records. Enable attachment search and experimental document extraction to search text in supported PDF, Office, OpenDocument, Visio, and RTF attachments. Scanned PDFs need a text layer.
- **Semantic search.** With an embedding provider configured, The Weave indexes passages as embedding vectors. Divination ranks them by cosine similarity, so “sign-in failures” can find notes about rejected credentials. The Tapestry adds layers of summaries for questions that span a whole collection.
- **[Web research with citations](docs/Arcanum.Command.Reference.md#arcanum-research).** With a Perplexity API key configured, `arcanum research` searches in successive passes and cites pages it could read. Set a source target with `--sources`. Provider charges may apply.
- **[Context inspection](docs/Arcanum.Command.Reference.md#arcanum-context).** Preview a prompt’s sources and tools with `arcanum context inspect` and estimate token use with `arcanum context cost` before generating an answer. Add `--no-retrieval` to skip embedding and retrieval work.

### OATH keeps memory tied to its source

[**OATH**](docs/ArcanumOATH.Human.md) stands for **Origin-Bound, Authority-Conserving Transactional History**. Its central rule is that memory cannot outrank its origin. Suppose the model suggests PostgreSQL and you confirm that the project uses SQLite. Even after several summaries, Arcanum can distinguish the suggestion from your decision and show which project it applies to. The reply and its associated memory changes commit together or roll back together.

- **Covenant and Lexicon.** Confirm a preference for one Campaign or across your work. Store named facts, such as who owns a service, and correct them when ownership changes. The Annals record both when a fact applied and when Arcanum learned it.
- **Saga and Long Rest.** Enable Saga to extract lessons from past conversations and trace them to the original discussion. Long Rest can consolidate observations and rank them by usefulness and recency. It can incur provider charges. You can pin a decision, correct a fact, or retire an outdated lesson.
- **Campaign Rollups.** Bring a summary of earlier Sessions into a new conversation in the same Campaign. Each summary preserves its sources and their disclosure limits.
- **Proving Grounds.** Compare the same task with and without selected memories. See whether a remembered workaround helped, hurt, or made no clear difference to a fresh diagnosis.

Covenant, Saga learning and recall, and several search features are off by default. Optional agent recall lets an agent search eligible memories during a conversation. For delegated tasks, you can choose which memories to share.

### Control access and recover your work

- **Permissions and activity.** Sanctum policies restrict access to files, tools, and services per project. Ward records show which tools ran. The HTTP host listens on loopback by default and requires authentication to run tasks.
- **Data and costs.** The Grimoire stores conversations and attachment metadata in a SQLCipher-encrypted database. Arcanum encrypts attachments separately. Hosted providers receive the text they process, including passages sent for embedding. Use `/context` to inspect the current turn and `/cost` to review reported Session usage and spending.
- **[Backup and restore](docs/Arcanum.Command.Reference.md#arcanum-backup).** Create an encrypted archive of conversations, memories, attachments, settings, and workflows while the host runs. Verify it with `arcanum backup verify`. Stop the host and use `arcanum backup restore` with `--dry-run` to preview a restore on this computer or another one. Back up project folders separately.

[Explore Arcanum at Retro Downfall](https://retrodownfall.com/arcanum)

## Documentation

- [Metamagic design and experiments](docs/Arcanum.METAMAGIC.md)
- [OATH and memory](docs/ArcanumOATH.Human.md)
- [Quick orientation](docs/Arcanum.Design.Human.md)
- [Commands and troubleshooting](docs/Arcanum.Command.Reference.md)
- [Configuration](docs/Compendium.README.md)
- [HTTP API](docs/Arcanum.API.md)
- [Architecture](docs/Arcanum.DESIGN.md)
- [Build from source and contribute](docs/Arcanum.Engineering.md)

## License

[MIT](LICENSE)

Copyright (c) 2026 Retro Downfall

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
