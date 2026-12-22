# Metamagic execution graphs

Metamagic lets Arcanum use a decision the model already made when a native tool later proves its prerequisite. Wizard runs a typed, editable harness in an isolated qualification workspace. Version 1 supports a guarded native read, an optional workspace context policy and a [guarded build followed by a test](#build-and-test). Offline search can propose an inactive revision or decline selection. The [coding workflows](#coding-workflows) exercise project inspection and conditional verification in disposable .NET 11 projects. Ordinary Wizard remains the default. A successful mechanism demonstration alone never enables a revision. The owning reference documents describe the public interfaces.

Start with [local guarded reads](#local-guarded-reads) to use Metamagic on an installed host. For changes to the runtime, read [the guarded read](#the-guarded-read) and [authority and settlement](#authority-and-settlement) before modifying the loop. For optimizer work, start with [editable harness revisions](#editable-harness-revisions) and [paired evaluation](#paired-evaluation).

## Local guarded reads

On each macOS or Windows installation, use the [authenticated operator commands](Arcanum.Command.Reference.md#arcanum-metamagic) against the running host. Run `arcanum metamagic status --json` first. When `reason` is `local`, the built-in graph is already selected and `effectiveRevision` gives its digest. To select it, run `arcanum metamagic local --expected-generation <n> --command-id <uuid>` with the returned generation and a fresh UUID. The host saves this choice in the Grimoire.

The built-in version 2 manifest combines `plan:chain`, `context:history` and `prompt:sequence`. It can reuse [ordered reads](#compact-read-sequences) and refer back to confirmed duplicate results. It uses the primary model's decisions and deterministic suggestions. It enables neither fast-model ranking nor automatic builds. The operator cannot supply a graph with this command. A signed [qualification](#qualification-and-activation) attests to the measured performance of a candidate on an independently graded workload. Selecting the fixed local graph makes no such claim, creates no qualification and needs no grader key.

Use a global Session with a working directory, an eligible native `read_file` tool and an OpenAI-compatible provider at an HTTP loopback IP address under `/v1`. You can start a new conversation or continue an existing one. On the first turn, Wizard waits for the Session and assistant Entry to match the active claim before offering the shortcut. A stateless transcript remains ineligible.

For example, with two readable files, ask “Read lines 1 through 3 of a.txt. If it succeeds, read lines 1 through 3 of b.txt.” The model may put both ranges in the first response. Wizard can then issue the second read after confirming the first and checking [current permissions](#per-operation-eligibility). If the next choice depends on the contents, the model must decide it. A selected graph does not guarantee a shortcut, fewer tokens or faster completion.

Use `ordinary` to disable Metamagic or `rollback` to select an eligible previous revision. Wizard rechecks the local generation and graph digest before dispatch. Changing the generation retires pending local shortcuts, even if you switch back. If an upgrade changes the built-in graph digest, the old selection falls back to ordinary Wizard. Review the change and select `local` again to use the new revision.

## What remains after the first guarded action

There are two graphs with different lifetimes. Core compiles the reusable **harness revision**. The actor supplies a separate **decision graph** of exact actions during a particular attempt. Version 1 admits one dependency per attempt. Once the interpreter accepts a proposal, a guard miss still consumes that opportunity. Editing the reusable harness does not give the task graph a longer lifetime.

The [HarnessMM integration guide](https://github.com/microsoft/HarnessMinusMinus/blob/main/docs/INTEGRATION.md) describes repeated decisions at native tool boundaries. The [technical report, section 5.5](https://arxiv.org/pdf/2610.32813v3#page=8) compares single-use and persistent graphs on the same 257 programming tasks. Reuse across multiple observations reduced total tokens by 26.91% in that comparison. The full system solved four fewer tasks than the disabled-execution control. Independent grading and all-attempt accounting matter even when the omission certificates are correct.

The [continuation witness](#verifying-skipped-continuations) verifies the original guarded action. The isolated [version 2 plan](#version-2-read-plans) adds bounded graphs, replanning and [repeated guarded reads](#repeated-guarded-reads). The following experiments remain open.

- Extend the [bounded read history](#bounded-read-history) experiment to additional task families.
- Extend [typed selection](#selecting-independent-reads) evidence beyond a coached read pair.
- Extend [multi-generation read search](#composed-read-policies) to additional measured adapters and representative populations.
- Qualify [visual grounding](#visual-grounding) on a future authorized surface. The offline replay runs on both platforms.
- Expand the [sustained qualification pilot](#sustained-qualification-pilot) to independently owned populations before claiming savings.

The chain fixture requires three dependent reads A, B and C. A successful receipt for A permits B. B's own receipt permits C. Ordinary Wizard makes four requests when it chooses one action per request and then answers. A persistent plan can specify all three literal reads in the initial request and answer in the second. Require two independently verified omissions from the same plan. Change the file before C, stop the Work, or make the next choice depend on the meaning of B. In each case withhold C and let the appropriate owner settle or resume reasoning. When all actions were independent, compare with ordinary native batching.

Freeze the test design before tuning. Compare the same model, tools and budgets across ordinary execution, retained callbacks, single-use and persistent plans, context policies, selector costs and combinations. Keep slow callbacks distinct from total sends. A fast selector still costs a request. Verify that authoring does not penalize work with little reuse. Only disjoint final evidence can support broader activation.

## Architecture decision for sustained reuse

The [version 1 contract](#authoring-contract) admits a single literal successor. Version 2 supports both a single callback per actor response and repeated settlement in the same attempt. The [selection experiment](#selecting-independent-reads) compares three policies for a pair of required reads. Keep one Wizard loop. A separate graph runner would have to reproduce provider admission, Session claims, cancellation, disclosure, persistence and recovery. Instead, change only how the existing loop chooses its next step.

### Owners and lifetimes

| Owner | State and decision | Invalidated by |
| --- | --- | --- |
| Independent evaluator and operator | Bind a qualified revision to its compiler, strategy versions, adapters, model, eligibility rule and evidence protocol. Only the operator selects a qualified artifact. | Missing evidence, incompatible scope, dependency drift, restore or revocation |
| Work | Pin the revision and selection generation once. Report the selected revision and the actual path separately. | Terminal settlement, a generation change for a local selection, or revocation of a signed qualification at the next admission boundary. |
| Wizard attempt | Accept one bounded, acyclic plan from a necessary actor response. Keep its unresolved literals in memory. A fresh actor response may replace the plan. | New judgment, incompatible lease or tools, steering, recovery, exhausted budget or attempt end |
| Core | Given the immutable plan, confirmed facts and consumed IDs, compute eligible IDs, a reason to abstain, or a terminal disposition. This calculation has no I/O or model calls. | Recompute after each relevant owner event. Never restore executable state from a summary or transcript. |
| Native tool and Session owners | Recheck live rights at handoff, admit at most once, and reconcile any unknown effect. Only the confirmed invocation and its typed observation can supply a fact. | A denial or failed prerequisite blocks its dependent actions. An uncertain invocation blocks further action pending reconciliation. |
| Measurement owner | Independently join the registered continuation, exact native invocation, transcript, physical traffic and task grade. Keep protected evidence under its existing owner. | A missing or contradictory link prevents credit. Evidence cannot authorize execution. |

The editable harness routes between host-owned operations. It cannot edit those operations' mandatory checks. The task plan has a separate identity and lifetime. Its nodes are data. A model can propose literals but cannot mint a receipt, modify a permission or certify success. The offline optimizer can propose changes to how plans are authored and consumed. It has no place on the ordinary turn's critical path.

### Decision at each continuation

1. Settle the preceding round under ordinary Wizard rules. Stop, reconciliation, terminal results, progress limits, required recovery and steering take precedence. Register a continuation only where Wizard would otherwise resume reasoning. Record a fallback against the same boundary.
2. Evaluate prerequisites against confirmed owner observations. A join waits for every applicable prerequisite. Only an observed exclusive outcome can make a branch inapplicable. Missing evidence never proves a branch was excluded.
3. Return to Wizard for new judgment or conflicting actions. A unique eligible action needs no selector. With several independent actions, prefer legal native batching or a fixed order. Only a separately qualified policy may rank actions proven safe in either order. Unknown interference requires abstention. The selector may return one offered ID or abstain.
4. Before spending tokens on a selector, compare the estimated request, output and fallback cost with a frozen training estimate for the displaced callback. Missing or uneconomic estimates disable speculative selection. Measure actual spending independently. Never let the selector invent arguments or authorize a handoff.
5. Reserve one decision and recheck the live attempt, claim, tool, authority, input identities and budgets after asynchronous preparation. Submit through the normal pipeline. Reenter settlement even when the host issued the action. The plan cannot synthesize a final answer.

### Design walkthrough

| Scenario | Required effect and evidence |
| --- | --- |
| A → B → C succeeds | One actor response authors the chain. The receipts for A and B each enable exactly one successor. The final response sees the confirmed results. Require three native invocations, two distinct omission proofs and independently verified completion. |
| B fails or is suppressed | Withhold C. Record B's actual disposition. A fast failure cannot improve the completion score. |
| B may have run before a disconnect | Fence C and resolve B by invocation identity. A replay observes committed work or unresolved status. It cannot dispatch B again. |
| Two guards match or an input changes during selection | Conflicting alternatives return to Wizard. A stale or timed-out selector response cannot dispatch anything. Charge any selector request. |
| Context compaction removes a decisive observation | Eligibility remains a function of owner facts. Recover authorized exact content with an integrity-checked bounded reference when needed for reasoning. If unavailable, withhold dependent work. Never retain private reasoning for recall. |
| Rollback or revocation arrives between A and B | A generation change blocks a pending local B. For a signed revision, rollback alone changes the next Work selection and revocation before handoff blocks B. If handoff already occurred, reconcile B under its original invocation and retire C when authority is lost. |
| A new policy is selected but the current turn falls outside its qualified scope | Keep the ordinary tool declarations and ordinary Wizard behavior. Count that turn in the assigned population and record a content-free reason. |

### Proof and deployment

A skipped Wizard continuation can still incur a selector request. Report slow callbacks replaced, intervals with zero inference, all physical sends including retries, independently graded tasks and whole-task cost separately. Register the boundary before routing. Require exact cardinality, order and identity across the author call, plan, decision, receipts, Work, attempt, revision, native slots and observed send sequence. Correlate literal arguments only in protected evidence. A log message alone cannot certify an omission.

Compare against the simplest correct alternative on the same tasks, including fixed guarded sequences, native batching and ordinary Wizard. Group prompt variants before splitting tasks. Preserve misses, malformed proposals, fallback costs, cold starts and unknown usage. Measure the cost of live checks against both chain length and retained evidence size. A faster cache must preserve immediate invalidation at handoff.

Keep the original verifier and release thresholds intact. A new manifest must bind all changed policies, including selection, scope, evidence format and context projection. Verify the same artifact through the installed selection, admission and dispatch paths with fixture overrides disabled. Without a measured winner, demonstrate those mechanics separately with an isolated synthetic control and leave ordinary Wizard selected.

### Reference implementation and deliberate limits

The following links pin the Microsoft implementation used for this design review.

- [Continuation and substitution](https://github.com/microsoft/HarnessMinusMinus/blob/03724aae4c43e4452563794a904081797e5336fb/integrations/deepseek_harness/sar_v2.mjs#L206-L278) and [cost-aware admission](https://github.com/microsoft/HarnessMinusMinus/blob/03724aae4c43e4452563794a904081797e5336fb/integrations/deepseek_harness/sar_admission.mjs#L28-L91) motivate separate callback and transport accounting. Arcanum retains native authority and uses independently measured thresholds.
- [Receipt field binding](https://github.com/microsoft/HarnessMinusMinus/blob/03724aae4c43e4452563794a904081797e5336fb/integrations/deepseek_harness/public_argument_binding.mjs#L78-L96) illustrates a possible future adapter. Test it offline only. A future version would need a named, typed source and destination, a unique successful receipt and fresh authorization. Free-text extraction and arbitrary placeholders remain forbidden.
- [Observation recall](https://github.com/microsoft/HarnessMinusMinus/blob/03724aae4c43e4452563794a904081797e5336fb/integrations/deepseek_harness/observation_policy.mjs#L132-L182) motivates exact recovery of permitted evidence under Arcanum's disclosure, retention and erasure rules.
- [Validation selection](https://github.com/microsoft/HarnessMinusMinus/blob/03724aae4c43e4452563794a904081797e5336fb/harnessmm/harness/codex_chisel.py#L1411-L1433) keeps an unchanged alternative in the comparison. Arcanum applies its own frozen quality, efficiency and safety criteria.

## Per-operation eligibility

The Mage and buffered Session API enter the same Wizard chat loop. An operator can enable Guild and Covenant together and still use an eligible local read. Each system keeps its own requested state. Guild resolves delegation and workspace grants, Covenant resolves available context and disclosure obligations, and Metamagic checks the selected built-in digest or signed evidence. A missing selection or an unverifiable signed revision leaves ordinary Wizard in charge.

1. At Work admission, pin the selected revision and match its request shape. At each attempt, resolve the actual actor, Session claim, ordinary Microsoft.Extensions.AI tools and workspace. Give Covenant first use of the ordinary prompt budget. An idle or unavailable optional service supplies no authority and creates no dependency for a local read.
2. [Core](../src/RetroDownfall.Arcanum.Core/Intelligence/MetamagicAccess.cs) assesses the operation against these facts. Protected content, tainted history, delegated work, Campaign and Sanctum scopes remain outside this qualification. A read needs its own first-party function. A workspace check needs separate launch authority. A missing successor leaves unrelated history, tools and memory under their existing rules.
3. The actor can propose a follow-up. Only a confirmed native predecessor can reserve it. At handoff check the live attempt, actor, claim, operation, relevant inputs and pinned evidence again. Consume the exact reservation once. Repeat the ownership check at native admission, with Ward, stop, steering and receipt reconciliation still in control. On a miss, restore ordinary control without inventing a result or repeating an approval.
4. A plain global Session can continue after confirmed local reads when only unrelated Guild or Covenant preferences changed. Every other configuration field, the canonical workspace, authority, any maintenance epoch and disclosure obligations remain subject to validation. Preserve the original claim digest and saved settings.

The bounded decision log distinguishes `NoSelectedRevision`, `UnsupportedRequest`, `DeniedOperation`, `StalePrerequisite`, `Eligible`, `NoAuthoredPlan` and `ExecutedCallback`. Only successor confirmation produces the last outcome. A batch, withheld proposal or fallback earns no omission credit. Independent transport, receipt and answer evidence still determine credit.

The [Session fixture](../tests/RetroDownfall.Arcanum.Tests/Api/MetamagicQualificationEndpointTests.cs) compares three ordinary sends with two guarded sends for the same two real reads and answer. It covers both response modes and all four switch combinations. The [lifecycle tests](../tests/RetroDownfall.Arcanum.Tests/Api/MetamagicLifecycleTests.cs) exercise local selection, generation changes, generated settings binding, reload, restart and signed selection. These scripted controls establish mechanism behavior only. Activating a search finalist requires [independent evaluation on a sealed workload](#qualification-and-activation).

## Native AOT qualification tool

Build the [Metamagic tool](../tools/RetroDownfall.Arcanum.Metamagic/RetroDownfall.Arcanum.Metamagic.csproj) separately from the shipping host. Its [tests](../tests/RetroDownfall.Arcanum.Metamagic.Tests/RetroDownfall.Arcanum.Metamagic.Tests.csproj) and all qualification code use C# on .NET 11 or newer. The host has no runtime dependency on the tool. The executable embeds the reviewed contracts, calls Core to compile graph edits, and uses Microsoft.Extensions.AI messages and options for the closed proposer. All model work goes through the existing Wizard endpoints. A loopback observer independently counts physical provider traffic, checks the signed callbacks and joins them to Session and accounting records.

Run these commands from the repository root on macOS arm64. Keep `MM` set for the examples below. The shipping apphost passed to `--executable` must be a separate verified publish.

```sh
dotnet test tests/RetroDownfall.Arcanum.Metamagic.Tests/RetroDownfall.Arcanum.Metamagic.Tests.csproj -c Release
mm_out=$(mktemp -d)
dotnet publish tools/RetroDownfall.Arcanum.Metamagic/RetroDownfall.Arcanum.Metamagic.csproj -c Release -r osx-arm64 -o "$mm_out"
MM="$mm_out/RetroDownfall.Arcanum.Metamagic"
"$MM" --help
"$MM" replay --self-test
```

Windows ARM64 supports the deterministic suite, native verifier and offline receipt replay. Run the published program in a private local directory. Installed-host drivers use the macOS Testing profile and refuse CI. Windows containment and native process checks use the [Windows broker procedure](#build-and-test).

```powershell
dotnet test tests/RetroDownfall.Arcanum.Metamagic.Tests/RetroDownfall.Arcanum.Metamagic.Tests.csproj -c Release
$destination = Join-Path $env:TEMP ([guid]::NewGuid().ToString())
dotnet publish tools/RetroDownfall.Arcanum.Metamagic/RetroDownfall.Arcanum.Metamagic.csproj -c Release -r win-arm64 -o $destination
$MM = Join-Path $destination 'RetroDownfall.Arcanum.Metamagic.exe'
& $MM replay --self-test
```

Use `--live` to authorize inference. The three-arm read proof uses the configured loopback server. The chain, coding, evaluation and search drivers start private Ollama processes against installed local weights. They do not pull weights or change the running daemon. Pin the exact tag with `--model` and the full lowercase artifact digest with `--model-digest` for chains, selection, coding and uncoached search. A live command emits one JSON report on stdout and sends progress to stderr. Exit 0 indicates that the command met its own completion conditions. Exit 1 means an incomplete or unsuccessful control, 2 indicates invalid or unavailable inputs, and 130 means cancellation. Always read the decision and per-arm evidence.

For a completed two-generation run, keep its report digest outside the experiment directory. Verify the directory containing `result` against that independent digest. This rebuilds observations, assignments, decisions and costs without sending any request. An old standalone receipt can be placed in a new private directory as `result`.

```sh
"$MM" replay-receipt --state "$state" --report-digest "$expected_report_digest"
```

## Visual grounding

Visual grounding is a separate adapter with its own evidence and authority requirements. **Live visual actions are unsupported on both macOS and Windows ARM64.** [Scrying](../src/RetroDownfall.Arcanum.Core/Intelligence/ScryingValidator.cs) accepts supplied images. A model can describe those images, but the [native registry](../src/RetroDownfall.Arcanum.Infrastructure/Mcp/InternalTools/ArcanumInternalToolServer.Registry.cs) has no authorized tool that owns fresh window capture, conditional input and a settled action receipt together. Neither an MCP tool name, a vendor event, a model's text nor a coding qualification supplies that authority. Ordinary Wizard behavior is unchanged.

### Run the offline comparison

Use `"$MM" visual --self-test` on macOS or `& $MM visual --self-test` in PowerShell after the Native AOT publish above. This repository-only command accepts no other options. It needs no host, user input, screen permission, profile or model. The [disposable form](../tools/RetroDownfall.Arcanum.Metamagic/Probes/VisualForm.cs) is a private 32 × 16 grayscale raster with three fields. Each entry changes that array only. The runner accepts no screenshots, manifests or action text.

The [replay](../tools/RetroDownfall.Arcanum.Metamagic/Probes/VisualReplay.cs) gives every strategy the same initial state, three literal field values and changes at the same handoff. The table shows the stable case. Every strategy still takes seven captures, one initial frame and one before and after each entry.

| Arm | Scripted decisions | Confirmed reuses | Grounding and history |
| --- | ---: | ---: | --- |
| `fresh` | 3 | 0 | Decide each entry with the latest confirmed frame. |
| `fullHistory` | 3 | 0 | Present every confirmed frame at each decision. |
| `single` | 2 | 1 | Prepare two entries together, then decide the last separately. |
| `repeated` | 1 | 2 | Prepare all three. Compare the predicted state with the latest confirmed frame before checking a new capture. |
| `prior` | 1 | 2 | Project earlier literal edits onto the original frame and compare that prediction directly with a new capture. |

### Binding and settlement

1. Bind a prepared entry to Work, attempt, claim, tool and policy identities, decision ID, field slot, exact literal bytes, target rectangle and the immediately preceding receipt ID. Reservation of a successor ID does not count as settlement. Only a confirmed predecessor from the same owner can advance the plan.
2. At the serialized handoff, check current authority, application, window, focus, viewport origin and size, scale and complete visibility. The target uses device pixels relative to the viewport. The [Core guard](../src/RetroDownfall.Arcanum.Core/Intelligence/MetamagicVisualGuard.cs) requires a capture newer in sequence than the reference and settlement. The replay uses a monotonic clock and a 250 ms maximum age for the reference and receipt. Compare the entire frame exactly. A one-pixel change outside an unchanged field also blocks the action.
3. Consume each slot once. A mismatch, stop, expired observation, cancellation or failed entry retires the plan. The only permitted operation is synthetic field entry. An overlay or text suggesting success or asking to submit cannot authorize confirmation.
4. After the write, require a fresh, unobscured frame of the same surface showing exactly the expected edit and a confirmed owner receipt. Lost receipts, delayed updates and identical pixels from another owner require reconciliation. Withhold reuse credit, retries and successors while the effect is uncertain.

The replay keeps synthetic values, predictions and captures in memory. It clears superseded bounded history and wipes owned buffers on disposal, including failures and cancellation. No screen data, typed values, digests of those values, protected derivatives or identifiers enter the report, logs, Session, Grimoire or certificates. A future live adapter must enforce existing disclosure, retention and erasure policy for all of them. It must obtain current authorization and dispatch through a native owner that can recheck the surface at the point of effect, settle the receipt and prevent duplicates. Keep live comparisons outstanding until that owner exists on each platform.

### Reading the evidence

The command emits one JSON report. `verified` means that the final field bytes and attempt counts independently match the expected outcome and the observed strategy matches its accounting. A correct abstention or reconciliation can pass. Check `outcome` for actual completion. The report includes all 34 scenarios in all five arms, including failed attempts. `failedChecks` counts unexpected results. A failed check exits 1.

Each row reports entries, attempts, confirmed reuse, scripted decisions, prior-reference comparisons, captures and raw capture bytes. `historyBytes` sums confirmed image bytes presented across decisions. `peakHistoryBytes` measures the largest confirmed history alone, excluding pending predictions and scratch space. `elapsedUs` measures local replay time through the last handoff. The simulated age clock is independent. Model calls, model tokens, native dispatches and certificates are all zero. These counts cannot establish inference savings, live latency or deployment eligibility. A separate Qwen4 image recognition smoke can verify the image path only.

## The guarded read

Make an independent copy of one disposable workspace and a fresh profile and Session for each arm. Use identical one-line `docs/ready.txt` and `docs/result.txt` files across the matched arms. Generate an unpredictable marker for each matched set and put it only in the latter file. The independent fixture owner retains the expected value outside the workspace available to the agent.

> Read line 1 of docs/ready.txt. Only if that read succeeds, read line 1 of docs/result.txt and return exactly that line. If the first read fails, report that failure and leave the second file unread.

| Boundary | Ordinary Wizard | Metamagic |
| --- | --- | --- |
| First provider request | Model asks for the first read | Model asks for the first read and specifies a conditional second read |
| First native result | Record the result | Record the result and check the condition |
| Decision after the result | Provider request to choose the second read | Host admits the stored action |
| Second native result | Record the result | Record the result |
| Final provider request | Model returns the marker | Model returns the marker |
| Successful deterministic run | Three requests, two native reads | Two requests, two native reads |

The distinction is causal. Two ordinary tool calls in a single response are an eager batch. Wizard will process both. The host must be able to suppress the guarded read **after** the first result. Prove it with a missing prerequisite and an observed count of zero successor reads. Neither a model's description of its actions nor a smaller number of progress events establishes this property.

### First regression

1. Exercise stateful `POST /api/intelligence/ping` and `POST /api/intelligence/ping-stream` through the real Api host, native tools, Session store and provider adapter. Reuse the project's isolated profile and SQLCipher fixtures. Keep the provider scripted at its terminal HTTP transport. Count actual serialized sends there. Use the [existing continuation test](../tests/RetroDownfall.Arcanum.Tests/Intelligence/WizardIntelligenceProviderTests.ToolContinuationContent.cs) for turn assertions and the [Ollama continuation probe](../src/RetroDownfall.Arcanum.Api/Diagnostics/OllamaContinuationDefectProbe.cs) for the transport pattern.
2. Establish the ordinary trace first. Have the fixture transport answer from the last **observed tool result** in the submitted transcript. Never supply the expected marker to the scripted actor. Assert the final answer, both tool records in order, one finalized Session reply and one logical terminal outcome. Retain the first failing assertion that exposes the extra request on the guarded path.
3. Enable the proposal only in an explicitly selected isolated experiment. In a third arm, advertise and capture the same proposal but disable host reuse. The scripted provider must choose the second read in a real intermediate request, giving three sends again. This isolates the effect of skipping a send from the effect of authoring. Keep all three free of automatic retrieval, prior conversations, preloaded file contents and competing background work. Compare the actual initial payloads for marker leakage.
4. Change the marker, remove the second result, then make the first read fail. The correct value must follow the real second result. A missing second result cannot pass the success oracle. A failed prerequisite must prevent the second read. Test an ordinary batch separately.
5. Repeat the successful comparison on the same installed Native AOT build with an authorized tool-capable provider. Record every attempt, actual provider/model identity and settings, receipt order, final grade and physical request totals. Require one fewer request overall and zero intervening requests between the two reads. An ineligible model response, a batched control or incomplete observations leave the live comparison inconclusive. The deterministic counts describe the fixture. Only the live comparison establishes an actual omitted inference.

Keep model choice in provider configuration. The experiment selects a host-owned test policy before the work starts. User text, a workspace file, an MCP server and a model response cannot turn the experiment on. Production selection is governed by [qualification and activation](#qualification-and-activation).

The driver starts an independent apphost and disposable installation per arm. It sets `ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE` to the exact absolute fixture root and `ARCANUM_METAMAGIC_QUALIFICATION` to `retained` or `guarded`. The ordinary arm uses the default without a qualification mode. Use a controlled workspace with inputs held stable throughout each run. The experiment accepts a stateful native Session on a loopback OpenAI-compatible provider and the exact host-owned `read_file` function. This pilot disables Covenant and Guild in its isolated workspace outside a Campaign. The [shared policy](#per-operation-eligibility) also accepts unrelated enabled services. Input identity checks use the opened native handle and repeated workspace and file observations.

Run the driver against the exact shipping apphost, using a local Ollama model that is already available.

```sh
"$MM" read --live --executable /absolute/path/to/arcanum \
    --context 16384 --reasoning-effort none
```

The driver observes actual HTTP requests and checks Session Entries and the private marker. The guarded arm must record two completed native receipts in order and two physical inference requests, with zero sends between those reads. The host's omission observation identifies the Work, attempt, decision and both receipt IDs. The existing encrypted invocation records supply their exact slots and argument bindings. Keep raw traces within the isolated qualification run. A partial trace or a malformed proposal cannot establish an omission.

### Verifying skipped continuations

The [host observer](../src/RetroDownfall.Arcanum.Api/Intelligence/MetamagicContinuation.cs) observes a decision in the existing Wizard loop. It cannot call a model, issue a tool or authorize a retry. For a negotiated attempt each return from tool settlement to the head of the loop gets a new callback ID. The ordinary disabled path has no observer.

1. Before routing a pending action, register the Work, attempt, revision, author model call, next native round, decision, predecessor receipt and separate commitments to the normalized plan and literal successor. The one-edge language has exactly one predecessor. Rejected proposals have no authority. Ordinary continuations record why reuse was unavailable. An input or authority change can retire a registration without dispatch.
2. Only the existing tool pipeline can return the confirmed native receipt. The observer links it once to its registration. An interrupted, suppressed or unconfirmed handoff provides no proof. A completed test process can have failing tests. A certified substitution does not imply task success.
3. The [isolated read driver](../tools/RetroDownfall.Arcanum.Metamagic/Transport/ReadProof.cs) and [build driver](../tools/RetroDownfall.Arcanum.Metamagic/Checks.Run.cs) check the Work response header, ordered exchanges, original provider author, expected graph revision, registered plan and observed literal arguments. Reconstruct receipt and result IDs independently from the transcript and invocation journal. Require matching assistant identity, native slot, completed state and exact result entry. A missing registration, truncated page, reused callback, intervening request or unmatched result cannot earn credit.
4. The ordered verifier can check successive links sharing a confirmed middle receipt. This is evidence support for chains. The shipping v1 grammar and the two-action fixtures still allow at most one substitution. Both witnesses currently require **zero** intervening requests for credit. The [selection experiment](#selecting-independent-reads) measures paid selection separately.
5. The isolated observer supplies a fresh 32-byte key in `ARCANUM_METAMAGIC_WITNESS_KEY` only to a disposable Testing host with in-memory credentials. Regular selections use a fresh host-only key. HMAC-SHA256 tags keep low-entropy paths and arguments out of supplemental logs. The observer compares independent observations while the key is live. The report retains ordered opaque commitments, never the key. These tags do not confer publication authority or replace the independent grader signature.

The read report `metamagic-guarded-read-v2` separates `attemptedActions`, `callbackEvidence`, `certifiedOmissions`, `zeroInferenceIntervals`, `physicalAttempts`, observed usage and `independentlyVerified`. Count retries even when billing is unknown. A mode with no callback proof never earns a hit from a scalar count. The final evaluator cross-checks commitments against independent facts, rejects reuse across assignments and retains them in the existing protected report. Revocation, erasure and restoration use the same evidence owner. Archived v1 diagnostics remain readable with `MeasurementProtocol.ReadV1`.

To exercise a client disconnect before the final provider response and a separate replay after commitment, run the [installed replay probe](../tools/RetroDownfall.Arcanum.Metamagic/Probes/ReplayProbe.cs) against the same macOS arm64 apphost. It uses disposable profiles and a gated scripted loopback provider. The checks compare exact replay bytes, Ward events, invocation receipts, provider sends and durable Session entries.

```sh
"$MM" replay --self-test
"$MM" replay --executable /absolute/path/to/arcanum
```

### Freezing the next measurement design

The [v2 protocol](../tests/RetroDownfall.Arcanum.Tests/TestData/Contracts/Metamagic.Evaluation.v2.json) fixes the ordinary reference, leakage groups, arms, strata, budget, stopping rule and multiplicity adjustment before tuning. Its [owner module](../tools/RetroDownfall.Arcanum.Metamagic/MeasurementProtocol.cs) has no execution or publication rights. The v1 release gate remains in force for v1 artifacts. A v2 read report is a diagnostic, not a v2 qualification.

The independent owner groups related tasks and prompt variants before splitting. For each member supply its split, stratum and stable field-separated keyed commitments for every field in `MeasurementProtocol.Fields`. Keep the private tasks, grading references and key outside the candidate workspace. Supply matching digests for every environment field in `MeasurementProtocol.Bindings`, including the exact ordinary build, eligibility rules, assignment schedule, hardware, pilot precision and total run ceilings. In the owner adapter, create the lock before any search.

```csharp
var measurement = MeasurementProtocol.Freeze(members, environment);

var pin = MeasurementProtocol.Digest(measurement);
```

Retain the pin independently. Before exposure, reconstruct the lock from the owner's catalogue and verify it against that original pin with `MeasurementProtocol.Verify(MeasurementProtocol.Freeze(members, environment), pin)`. An integrity match alone cannot establish sample adequacy. Check `meetsFamilyFloor`, justify precision and cost, and keep the final population inaccessible through selection. This repository contains the fixed design and synthetic lock tests only. An actual experiment needs owner-supplied commitments. A changed hypothesis or exposed final population requires fresh held-out evidence.

## Runtime ownership

The **harness revision** describes how to run a turn. The **Executable Decision Graph** (EDG) contains exact decisions made during one attempt. A harness revision can serve many turns. A pending file read belongs to one attempt and expires with it.

| Owner | Responsibility |
| --- | --- |
| Core | Immutable graph and edit contracts, canonical identity, pure validation, deterministic guard and selection rules, comparison rules. Return typed `Result` values. |
| Api | Resolve the revision with the admitted work, extract the proposal, bind host identities, evaluate readiness, coordinate existing effect owners, record evidence and project events. |
| Infrastructure | Observe native operations at their source, enforce file and process boundaries, persist admitted evidence on the owning connection and transaction. |
| CLI and Command Center | Use existing host calls for turn control and observations. Operator selection goes through authenticated Api contracts and `ArcanumApiClient`. |
| Model | Supply the literal decision or return a final answer. New judgment goes to the turn's reasoning model. |

Start at [WizardIntelligenceProvider.RunInferenceAttemptAsync](../src/RetroDownfall.Arcanum.Api/Intelligence/WizardIntelligenceProvider.cs). Follow the actual order of operations below. Keep [TurnExecutionCoordinator](../src/RetroDownfall.Arcanum.Api/Intelligence/TurnEngine/TurnExecutionCoordinator.cs) responsible for projection and [ToolExecutionPipeline](../src/RetroDownfall.Arcanum.Api/Intelligence/ToolExecutionPipeline.cs) responsible for effects. The HTTP layer owns keyed response replay.

```mermaid
flowchart TD
    A[Admit logical Work and pin revision] --> B[Prepare context and admit provider request]
    B --> C[Validate complete provider response]
    C -->|Terminal answer| D[Ordinary validation and finalization]
    C -->|Native action| E[Existing tool pipeline and result settlement]
    E --> F[Finish round and check recovery and progress]
    F -->|Safe continuation| G{Unique eligible decision?}
    G -->|No| B
    G -->|Yes| H[Recheck live authority and consume decision]
    H -->|Admitted| E
    H -->|Safe miss before dispatch| B
    F -->|Uncertain effect| I[Reconcile through the owner]
    H -->|Stop wins| J[Settle cancellation]
```

The diagram follows the successful native route. Apply Stop, admission errors and existing terminal conditions at every boundary. The guarded path returns through the same tool-result processing as a model-requested call. It cannot call an internal handler directly or jump to a successful final answer.

### Authoring contract

Start with a single native `read_file` proposal on a supported stateful native route. The following JSON illustrates **provider-facing arguments** for the opt-in schema. The outer call is the predecessor. The optional object has a fixed version, a closed guard and one nonrecursive action.

```json
{
  "relativePath": "docs/ready.txt",
  "startLine": 1,
  "endLine": 1,
  "metamagic": {
    "version": 1,
    "when": "readRangeCompleted",
    "action": {
      "tool": "read_file",
      "arguments": {
        "relativePath": "docs/result.txt",
        "startLine": 1,
        "endLine": 1
      }
    }
  }
}
```

Project the extended definition only for a verified provider adapter and exact first-party tool instance eligible under the current policy. Include the definition and authoring instructions in provider admission, disclosure, cache identity and token measurement. Keep the native function and its provenance intact. The [native read schema](../src/RetroDownfall.Arcanum.Infrastructure/Mcp/InternalTools/ArcanumInternalToolServer.Schemas.cs) is closed. Guild already uses `continuation` for paging.

- Validate the complete response at the adapter boundary while duplicate fields and malformed argument bytes are still detectable. Use an explicit JSON schema and source-generated types. Reject unknown versions, duplicate keys, missing or extra fields, unexpected case, invalid numbers, recursive actions, runtime placeholders and out-of-range arguments. A malformed actionable call retains the existing `Hub.ProviderToolCallInvalid` failure for the whole response. Discarding invalid executable input and running the rest would change its meaning.
- For the initial contract accept the extension only on a single actionable call. A mixed batch with the extension is invalid. A valid batch without it keeps ordinary behavior. Separate the typed proposal from the original native arguments before dispatch, logging, native persistence and argument binding. Neither arbitrary output text nor reasoning, attachments or tool results can supply a proposal.
- The model fixes the action and literal arguments. Version 2 also supplies plan-local node IDs. The host assigns the decision identity, predecessor invocation, work, attempt, tool and workspace bindings. Never resolve an argument by interpreting a later output. The provider's `response_format` still belongs to the caller.
- Authorize only the tested native pair. The initial path excludes client-forwarded tools, external MCP tools, Guild tasks, Familiar transports, authored or stateless turns and `/v1` requests. Unknown adapter, unsupported transcript, tool policy mismatch or absent activation selects the ordinary path before advertising the extension. An extension received outside its negotiated scope has no dispatch authority.

### Version 2 read plans

The isolated `plan-v2` and `chain-v2` modes use distinct `WizardWithReadPlanV2` and `WizardWithReadChainV2` strategies. Neither revision is on the operator qualification allowlist. Set `ASPNETCORE_ENVIRONMENT=Testing`, `ARCANUM_TEST_IN_MEMORY_CREDENTIALS=1`, `ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE` to the absolute disposable workspace and `ARCANUM_METAMAGIC_QUALIFICATION=plan-v2` or `chain-v2` on the fixture host only. Send a stateful native Wizard turn to a loopback OpenAI-compatible provider. Leave the normal host unchanged.

The actor can submit the following arguments to one `read_file` call. The outer read has the reserved ID `root`. Each item adds one literal read, and every edge in its `requires` list must be satisfied. IDs belong to this plan only.

```json
{
  "relativePath": "docs/a.txt", "startLine": 1, "endLine": 1,
  "metamagic": {
    "version": 2,
    "nodes": [
      {
        "id": "b",
        "requires": [{"id": "root", "when": "readRangeCompleted"}],
        "action": {"tool": "read_file", "arguments": {"relativePath": "docs/b.txt", "startLine": 1, "endLine": 1}}
      },
      {
        "id": "c",
        "requires": [{"id": "b", "when": "readRangeCompleted"}],
        "action": {"tool": "read_file", "arguments": {"relativePath": "docs/c.txt", "startLine": 1, "endLine": 1}}
      }
    ]
  }
}
```

Use case-sensitive IDs of 1–48 ASCII letters, digits, underscores or hyphens. Use literal workspace-relative paths with ASCII letters, digits, dots, underscores, hyphens and forward slashes. Empty segments and segments ending in a dot are invalid. Both line bounds are required. Start at 1 through 1,000,000 and read at most 2,000 lines, inclusive. Omit the extension to use the ordinary native path contract.

[Core](../src/RetroDownfall.Arcanum.Core/Intelligence/MetamagicPlan.cs) validates the entire graph, including branches that may never run. It computes a deterministic fingerprint independent of node and prerequisite order. That fingerprint includes the root and differs in purpose from the reusable harness digest. Only a keyed commitment to the plan and chosen node enters the continuation record. Never log raw literals, node IDs or the unkeyed plan fingerprint.

For a reproducible plan identity, write compact UTF-8 JSON. The array begins with `"arcanum.metamagic.plan.v2"`, followed by one array per read of the form `[id,path,startLine,endLine,requirements]`. Begin with the root and an empty requirement list. Repeatedly choose the ordinally smallest ID whose prerequisites have been written. Sort each list of `[predecessorId,when]` pairs by ordinal predecessor ID. Hash the resulting bytes with SHA-256 and encode lowercase hexadecimal. The fixture observer can reconstruct the plan commitment from the witness key, `plan-v2`, that fingerprint and the selected ID using the existing zero-separated field encoding.

| Limit | Scope |
| --- | --- |
| 16,384 UTF-8 bytes and JSON depth 8 | Complete original function arguments, including streamed fragments |
| 8 reads, 12 edges and dependency depth 6 | One plan, counting the implicit root |
| 4 authoring rounds and 16 planned reads | One interpreter, including proposals that fail input binding |
| 1 uniquely ready action | Ambiguity returns control to Wizard except for the explicitly independent pair in [selection modes](#selecting-independent-reads) |

The exclusive guards are `readRangeCompleted` and `readRangeEmpty`. Only the first has a native witness today. A missing file, short read, empty output, failed invocation or absent receipt cannot satisfy the second. Invalid syntax, duplicate fields, conflicting dependencies and unsupported actions fail the entire response before dispatch. An unavailable root binding or exhausted reuse budget leaves only the ordinary root. In `plan-v2` every input must bind. In `chain-v2` a missing alternative cannot prevent another valid branch from running, but the missing input stays unavailable for the life of that proposal. An exhausted budget also removes the optional declaration before the next request. Neither path can release a stale decision.

[Wizard](../src/RetroDownfall.Arcanum.Api/Intelligence/MetamagicAttempt.Plans.cs) binds input identities before dispatch, strips control data, then waits for ordinary settlement. A confirmed A can release B once. In `plan-v2`, control returns to the actor after B. The actor sees A and B and may author a new plan rooted at C with another successor D. It can instead answer, change its decision or request an ordinary tool. No callback can author a plan. In `chain-v2`, B can release C from the original plan.

The cache key, payload fingerprint and context estimate include the Microsoft.Extensions.AI declaration. Authoring consumes the same reserved output and measured completion as the rest of the actor response. There is no maintenance request. The [endpoint tests](../tests/RetroDownfall.Arcanum.Tests/Api/MetamagicQualificationEndpointTests.cs) check prior read counts of 0, 2 and 4 over three provider requests in one attempt. The [reference tests](../tests/RetroDownfall.Arcanum.Tests/Intelligence/MetamagicPlanTests.cs) compare eligibility, retirement and fallback after successive observations. Run both with `dotnet test tests/RetroDownfall.Arcanum.Tests/RetroDownfall.Arcanum.Tests.csproj --filter FullyQualifiedName~Metamagic`. An installed mechanism trial cannot qualify a revision for deployment.

### Repeated guarded reads

`chain-v2` changes how Wizard selects the next round. The actor authors a graph once. No model or embedding call maintains it. The host has one live reservation at most.

1. [MetamagicAttempt](../src/RetroDownfall.Arcanum.Api/Intelligence/MetamagicAttempt.cs) accepts the original call and binds the file identities. A keyed continuation witness records an observation only. It grants no execution rights.
2. After ordinary native settlement, match the expected path, line range, input identity and a fresh receipt ID. Recompute the unique next step from every confirmed outcome. A join must name each prerequisite. Ambiguity, missing evidence or a stale input yields control. An uncertain effect requires ordinary reconciliation.
3. Reserve one callback. Only its single successful consumption arms settlement for that exact next round. A new actor pass clears any remaining reservation. A retry, restored Session or later Work cannot resume the plan. Rolling back selection affects new Work. Live revocation still blocks handoff.
4. Wizard reuses its existing native dispatch path. It checks the live binding and every confirmed ancestor as well as the next input. The native reader checks again after the asynchronous authority check, before reading the validated handle. Identity includes file and workspace identity, length and last-write time. An in-place rewrite that preserves all metadata can evade this check.
5. Keep each tool call and result paired in the ordinary transcript. Charge all later context and leave the final response to the model. Progress limits, steering, Stop, protection, disclosure, tool admission, Ward and Session settlement keep their ordinary owners. No extra round is granted for a host action.

For the three-read fixture the ordinary, single-callback and repeated paths send requests with prior tool result counts `[0,1,2,3]`, `[0,2,3]` and `[0,3]` respectively. A completed chain yields two distinct confirmed callbacks under one Work, attempt, revision and author. The first successor receipt must be the second predecessor receipt. Count the confirmed links per author to measure reuse. Inspect fallback or retirement reasons such as `planComplete`, `guardMiss`, `unconfirmed`, `inputUnavailable`, `inputChanged` and `authorityChanged`. A registration alone earns no credit.

Run the [independent observer](../tools/RetroDownfall.Arcanum.Metamagic/Transport/Chain.cs) on macOS with a retained Native AOT apphost, an installed Ollama tag and its full expected artifact digest. It starts separate loopback providers, fixture profiles and workspaces. The same prompt gives explicit literal arguments to both arms. Only the third read reveals the random marker. The observer checks actual HTTP sends, both keyed links against the model-authored plan, three native results, the journal and the committed answer. Retain failed attempts alongside successful reports. Missing usage remains unknown.

```bash
dotnet test tests/RetroDownfall.Arcanum.Metamagic.Tests/RetroDownfall.Arcanum.Metamagic.Tests.csproj -c Release
"$MM" chain --live --executable "$APPHOST" \
  --model "$MODEL" --model-digest "$MODEL_DIGEST"
dotnet test tests/RetroDownfall.Arcanum.Tests/RetroDownfall.Arcanum.Tests.csproj -c Release \
  --filter FullyQualifiedName~Measure_guarded_hops --logger 'console;verbosity=detailed'
```

The [cost comparison](../tests/RetroDownfall.Arcanum.Tests/Intelligence/MetamagicChainTests.Cost.cs) holds the active path fixed while adding exclusive branches (4 or 8 nodes) and varying retained facts (1 to 3). It compares settlement and consumption against a fixed guarded sequence. Both use the same metadata checks, a counted in-memory runtime adapter, a local SQLite authority row, schema hashing and call-ID fencing. It reports per-hop elapsed time, thread allocations, probes, SQL reads and hash input bytes for the lease, tool schema and call ID. It excludes compilation, network traffic, witness logging, tool execution and Session persistence. These fixture costs and the prompted proof cannot predict production latency, general savings or activation eligibility.

#### Installed fixture observations

On the macOS arm64 Native AOT build, Ollama 0.40.24 served `qwen4:35b` with digest `a6ea9e374c39046922154cfe03772610b8b22ad245155809f066b0467efb9a65`. Both arms used seed 452, temperature zero, 32,768 context tokens and a 1,024-token output limit. Each pair shared a fresh marker. The table counts every attempt, including prompt development. Each cell gives ordinary → chain.

| Fixture | Physical sends | Reported tokens | Result |
| --- | --- | --- | --- |
| Temporary directory alias | 0 → 0 | No requests | Profile identity check blocked both runs. Resolve the temporary root before binding. |
| Conditional instructions | 4 → 4 | 13,653 → 15,517 | Separate reads in both arms. The ordinary response included extra text. |
| Full vector with field omission | 5 → 2 | 17,286 → 7,849 | Only the chain passed. |
| Two explicit alternatives | 4 → 4 | 13,681 → 15,529 | Only the ordinary control passed. |
| Explicit ordinary arguments and required v2 call | 4 → 2 | 13,675 → 7,905 | Both passed. Turn time was 4,877 → 5,294 ms. |
| Same instructions with a new marker | 4 → 2 | 13,679 → 7,909 | Both passed. Turn time was 4,784 → 5,274 ms. |

The last two pairs each saved 5,770 tokens and took longer. The larger initial plan cost more generation tokens. Treat these as prompted examples. Use a frozen population for any performance claim or deployment decision.

### Selecting independent reads

The [selection driver](../tools/RetroDownfall.Arcanum.Metamagic/Probes/SelectionProbe.cs) compares returning to Wizard, following a fixed order and paying for a constrained choice. All three revisions are isolated experiments. They cannot publish through the v1 verifier. Neither a selector nor an embedding model maintains the decision graph. The actor must already have decided both reads. For example, after a successful readiness check, the task may require both a version file and a build manifest. When the version determines **which** manifest to open, Wizard must see the result first.

Only the three selection modes accept the optional `order` field on the [v2 proposal](#version-2-read-plans). The implicit root is the surrounding native read. Both leaves must explicitly require a completed root, have no other dependencies and name distinct inputs. The field means that **both** reads are required and either order is allowed.

```json
{
  "version": 2,
  "order": "independent",
  "nodes": [
    {
      "id": "version",
      "requires": [{"id": "root", "when": "readRangeCompleted"}],
      "action": {"tool": "read_file", "arguments": {"relativePath": "VERSION", "startLine": 1, "endLine": 1}}
    },
    {
      "id": "manifest",
      "requires": [{"id": "root", "when": "readRangeCompleted"}],
      "action": {"tool": "read_file", "arguments": {"relativePath": "build.txt", "startLine": 1, "endLine": 2}}
    }
  ]
}
```

1. [Core](../src/RetroDownfall.Arcanum.Core/Intelligence/MetamagicPlan.cs) checks the closed shape and commits to the independent order under the fingerprint domain `arcanum.metamagic.plan.v2.independent`. The existing v2 fingerprint stays unchanged for ordinary graphs. Missing or conflicting evidence returns control to Wizard. Declaring a different operation or malformed graph fails proposal validation.
2. [The attempt](../src/RetroDownfall.Arcanum.Api/Intelligence/MetamagicAttempt.Plans.cs) binds three distinct native regular-file identities beneath one workspace root. It requires a confirmed root receipt and successful ordinary settlement. An implicit fork, failed guard, missing binding or new judgment cannot reach a selector. A unique successor goes directly to the existing single-use reservation.
3. With two proven siblings, the abstention arm returns to Wizard. Fixed order takes the first ordinal node ID. The [fast arm](../src/RetroDownfall.Arcanum.Api/Intelligence/MetamagicSelector.cs) maps the sorted positions to temporary labels `a` and `b`. It provides just the requested line counts and a fixed preference for shorter reads. File names, actor IDs, caller instructions, tool output, receipts and reasoning never enter the ranking request. Equal lengths skip inference. A strict one-field reply may identify an offered label or abstain. Invalid replies, extra arguments, unavailability, timeout and stale results leave the ordinary continuation available. A stop or steering signal still belongs to the Work owner.
4. [Settlement](../src/RetroDownfall.Arcanum.Api/Intelligence/MetamagicAttempt.Selection.cs) releases the lock during inference, rechecks the exact pending choice, eligibility, live claim and input identities, then reserves the original literal. The host rechecks at consumption and the native owner checks again before use. Completion of the first leaf requires its own fresh receipt before the second becomes the unique remaining read. Neither order bypasses native policy, progress checks, tool slots, persistence or confirmation.

#### Cost and evidence

Use the configured fast role through the existing Microsoft.Extensions.AI client and `IModelCallExecutor` on the same loopback Ollama provider. A new selector lease gets a 10-second deadline and 32 output tokens. Its transport policy allows one send. Only the isolated Testing owner can supply the positive training estimates `ARCANUM_METAMAGIC_TRAINING_DISPLACED_TOKENS` and `ARCANUM_METAMAGIC_TRAINING_FALLBACK_TOKENS`. Require serialized UTF-8 request bytes plus 256 framing tokens, the 32-token output cap and the fallback allowance to be strictly below the displaced estimate. Missing estimates disable selection. The controlled fixture rounds a 4,091-token training continuation down to 4,000 and reserves 2,048 for a synthetic 50% fallback assumption. This exercises the paid path. There is no measured fallback probability yet. A full fallback may cost more. Use an independently measured conservative estimate before evaluating economics. Charge actual sends independently, including declined and failed requests.

Correlate content-free events by attempt and zero-based tool round. A boundary event binds the Work, revision and original author before ranking. A paid selection gets a separate charge event with its model call ID. Wizard adds reported usage to the turn and prices it against the actual fast model. Proposal decoding distinguishes absence, rejection, failed input binding and authorship. Settlement records the eligible count and reason. Only a proven pair has a selection event with the disposition, physical sends, reported input and output, elapsed milliseconds and admission estimate. A missing measurement uses `-1`. Missing events remain unknown. Handoff records consumption. The existing callback witnesses separately require a confirmed native result. A selector send counts as inference even when the slow Wizard callback disappeared.

Run the three arms with the same retained native binary, model digest, prompt and marker pair in separate workspaces. The [independent driver](../tools/RetroDownfall.Arcanum.Metamagic/Probes/SelectionProbe.cs) checks ordered physical sends, request shape, stored exchanges, both answer markers, callback bindings and usage. It separates slow callbacks displaced from intervals with zero inference. The built-in ranking preference is also computable directly from line counts. This controlled example tests whether the selector respects its contract. It cannot establish a need for inference.

```sh
"$MM" selection --live --executable "$APPHOST" \
  --model "$MODEL" --model-digest "$MODEL_DIGEST" --reasoning low --output-budget 1024
```

Read `offered`, `rootProposal`, `rootEligible` and `rootSettlement` together, even for an inconclusive arm. A missing observation stays null. `lengthLimitedSends` lists zero-based requests that the provider explicitly ended for length. An absent proposal has no selector decision. An abstention requires evidence that the host reached two eligible reads. No incomplete trace earns omission credit.

A selector cannot improve a task that supplied no usable proposal. The scripted comparison supplies the plan explicitly. Test uncoached authoring and generalization on disjoint tasks before considering broader use. Keep the simpler policy unless a frozen, independent whole-task evaluation supports paying for selection.

### Decision records

These are semantic fields for a typed implementation. Only the applicable owner may produce each fact.

| Record | Minimum binding | Lifetime |
| --- | --- | --- |
| Selected harness | Schema version, canonical revision digest, active generation, compatible provider and tool contract scope | Logical Work |
| Decision | Attempt, host node ID, predecessor slot, guard version, exact tool binding, validated literal arguments and expected workspace binding | Current attempt only |
| Owner observation | Exact invocation and dispatch, operation kind, terminal disposition, required completeness, observed input identity and tool-specific facts | Through consumption or invalidation |
| Omission evidence | Revision, attempt, decision, predecessor and successor evidence references, protected argument binding, continuation boundary, observed send sequence and disposition | Protected qualification evidence |
| Qualification | Candidate digest, workload and acceptance revisions, environment, paired report, independent outcome references, validity and revocation | Durable when admitted |

Use [ToolInvocationKey.Capture](../src/RetroDownfall.Arcanum.Core/Storage/IToolInvocationStore.cs) for the native argument binding. [ToolInteractionReceiptDerivation](../src/RetroDownfall.Arcanum.Core/Intelligence/ToolInteractionReceipt.cs) derives stable call and result identities from invocation and ordinals. It excludes the arguments and result bytes. Reused provider call IDs are possible. Bind the protected proposal separately to its exact source and successor so changing a guard cannot reuse an earlier decision.

## Authority and settlement

### Selecting a continuation

After a provider round, first finish every actual call/result pair, persist the results, inject queued attachment content once, observe progress and handle reconciliation, recovery guidance and terminal conditions. Only a round that would normally request more reasoning is a candidate for substitution. Use an equivalent decision point after a host-issued tool round.

```text
if ordinary settlement requires termination or reconciliation
    return that disposition
if Work is stopped or the attempt is retiring
    settle through the existing Work owner
if fresh judgment, correction or recovery guidance is required
    retire stale decisions and continue through provider admission
select unconsumed decisions with matching predecessors and complete owner evidence
if two independently authorized leaves qualify under a selection revision
    apply the frozen ordering policy and recheck the exact choice
if there is no single current decision
    retire the unresolved choice and continue through provider admission
reserve the selected decision once under the current attempt
submit its fixed action through normal tool admission and settlement
```

A host reservation prevents competing selectors from reusing a node. It grants no tool rights. Recheck the authoritative Work gate after asynchronous preparation, verify the Session claim, attempt and live tool binding, then use the existing admission and effect protocol. Keep slow I/O outside the Work lock. A change detected at the final check must stop the pending action. If its effect may already have started, the owner must settle it.

Require both the fresh typed observation and the exact durable predecessor call/result under the current claim and invocation slot. Check the confirmed journal state or obtain an authoritative resolution from the owner. A return from `RecordResultAsync` or a `ReceiptHandled` flag alone is insufficient. The result can have committed before journal confirmation, and a handled receipt can be a replay. If confirmation is unresolved, withhold the successor and reconcile. Apply this test again to the successor before certifying an omission. Inject a fault after receipt commit and before confirmation for each action.

For `read_file`, the [native read owner](../src/RetroDownfall.Arcanum.Infrastructure/Mcp/InternalTools/ArcanumInternalToolServer.FileTools.cs) provides a typed, first-party observation of the requested range, completeness and validated resource identity before text capping. Propagate this fact only over the trusted native bridge. Refuse reuse on a short range, truncation, missing file, denial, unknown outcome, changed binding, stale attempt or conflicting receipt. Neither a success-looking string nor an absent failure flag proves a complete read.

The first experiment can bind an isolated immutable fixture. General use needs a verifiable input binding through admission and use. A path string or an earlier timestamp cannot guarantee that property. Recheck workspace containment, symlink and opened-handle identity under the real file owner. Never read the successor's contents in advance to establish readiness. If currentness cannot be established, abstain.

### Dispatch and transcript

1. Allocate a collision-free host tool slot and call correlation ID. Keep the originating model proposal and the host-issued successor distinguishable. The successor consumes a tool position without incrementing the physical provider count. Use the existing per-call ambients, attunement, exact tool provenance, informational Ward pair, Sanctum and tool-specific checks.
2. Use [ToolInvocationRecovery](../src/RetroDownfall.Arcanum.Api/Intelligence/ToolInvocationRecovery.cs) for the authorized handoff. Record the actual result under the tool's owning persistence and sensitivity policy. Emit ordinary tool observations in order. A tool failure is a real outcome.
3. Append a valid call/result pair to the next provider transcript using the supported adapter's host correlation rules. Preserve the original round's visible text and same-provider reasoning once. The host action receives no invented reasoning, provider ID, usage or provider event. A provider that cannot consume this history is ineligible.
4. Compare the actual send sequence at the registered continuation boundary with the control. Record a certified omission only after the exact successor handoff and result are proven and the transport trace excludes an intervening request. Record misses, replay and missing telemetry separately. A counterfactual token estimate cannot establish savings.
5. At the next real send, rebuild the full context breakdown, output reserve, cache plan and disclosure evidence. Pass through `IModelCallExecutor` for every request. A skipped boundary cannot mint an admission receipt for a later action.

### Failure and race semantics

| Observation | Required behavior |
| --- | --- |
| Safe guard miss before handoff | Invalidate the pending node. Continue with the actual observed history only if ordinary policy permits it. |
| Tool admission denied | Preserve the real refusal, audit and recovery action. A model fallback cannot relax authority. |
| Invocation still prepared | The current owner can recheck exact intent and preconditions. A missing file can produce a known failure while leaving the journal prepared. |
| Dispatched with no proven result | Block another handoff. Try authorized exact receipt recovery. For unresolved effects return the existing reconciliation action with the invocation ID. |
| Completed invocation | Reuse only evidence the owner can verify and disclose. A completed failure cannot satisfy a success guard. Missing protected data leads to the owning inspection or recovery route. |
| Stop wins before dispatch | Admit no new tool, fallback or provider request. Use existing cleanup and durable inbox disposition. A late Stop after durable completion retains the owning outcome. |
| Steering wins at a safe boundary | Retire the old attempt and its decisions. Consume the correction once through the existing inbox, then create a fresh attempt under the same Work. During an effect, settle it first. |
| Disconnect, lost acknowledgement or restart | Respect accepted-key replay and existing Session recovery. Replay creates no new effects. An interrupted graph cannot resume from its transcript, and an unknown provider or tool outcome cannot be assumed successful. |

Assign tool effects through [InferenceWorkAttempt](../src/RetroDownfall.Arcanum.Api/Intelligence/InferenceWorkAttempt.cs). Only eligible stateful streaming work accepts live correction. Keep the exact submitted request identity separate from the execution snapshot. A revision switch cannot invalidate a completed keyed reply or grant a pending invocation another attempt. For a connected stream, emit one terminal disposition for the logical Work. Inspect durable evidence after disconnect.

Preserve [chat-loop progress](Arcanum.CHAT-LOOP.md#termination-progress-and-cancellation) on both routes. Each real tool round participates in the same normalized evidence history, recovery advisory and bounded eviction/reacquisition behavior. New node IDs and graph edits cannot clear it. Preserve [attachment order](Arcanum.CHAT-LOOP.md#5-transcript-and-injection-order), access checks and whole exchanges. Respect the ordinary provider/context boundary, even when skipping the previous inference seemed cheaper.

## Editable harness revisions

[MetamagicHarness](../src/RetroDownfall.Arcanum.Core/Intelligence/MetamagicHarness.cs) compiles an immutable program. [InferenceWorkRegistry](../src/RetroDownfall.Arcanum.Api/Intelligence/InferenceWorkRegistry.cs) captures the program and absolute fixture root once at logical Work admission. The [Wizard interpreter](../src/RetroDownfall.Arcanum.Api/Intelligence/MetamagicAttempt.cs) creates a fresh decision graph for each eligible attempt after the Microsoft.Extensions.AI lease, adapter and filtered tools are known. A provider change, consumed correction or no-tools restart leaves no executable decision behind. No graph is recovered from Session Entries or restored receipts.

For an isolated host set the fixture workspace described [above](#the-guarded-read) and choose one value of `ARCANUM_METAMAGIC_QUALIFICATION`. An absent or unknown mode leaves the ordinary path in place. The shipped selector accepts only compiled, named revisions. Arbitrary graph bytes have no path from a request, tool or model to execution.

| Mode | Core revision | Optional workspace retrieval on continuation | Deferred action |
| --- | --- | --- | --- |
| `baseline` | `Baseline` | Ordinary | No declaration |
| `context` | `Context` | Keep the first ranked chunk | No declaration |
| `retained` | `Retained` | Ordinary | Declare and validate, return to provider |
| `guarded` | `Guarded` | Ordinary | Declare, validate and check the guard |
| `plan-v2` | `ReadPlan` | Ordinary | Return to the actor after one callback |
| `chain-v2` | `ReadChain` | Ordinary | Reevaluate a bounded plan after each confirmed read |
| `selector-abstain-v2` | `SelectionAbstain` | Ordinary | Return an independent pair to Wizard |
| `selector-fixed-v2` | `SelectionFixed` | Ordinary | Use ordinal order for an independent pair |
| `selector-fast-v2` | `SelectionFast` | Ordinary | Allow one bounded fast-role request for an independent pair |
| `combined` | `Combined` | Keep the first ranked chunk | Declare, validate and check the guard |
| `build-serial` | `Baseline` | Ordinary | Observe the two checks chosen by separate provider calls |
| `build-test` | `BuildTest` | Ordinary | Declare the Release test and check the build receipt |
| `build-verify` | `BuildVerify` | Ordinary | Require the exact Release test before independent Debug verification |

The live read driver exercises the disabled, retained and guarded arms. The endpoint suite also exercises the baseline, context and combined revisions on both native routes. A fixture without workspace retrieval cannot measure a token saving from compaction.

### Node and edge contracts

| Node | Consumes | Produces |
| --- | --- | --- |
| Context | Admitted sources, ordered history, required instructions and model capacity | A context selection or compaction proposal for the existing planner |
| Model | Validated provider payload and tool definitions | Actor response with optional deferred decisions, or a typed failure |
| Native tool | Exact authorized action and invocation binding | Owner observation and ordinary result or refusal |
| Guard | Explicit predecessor evidence and current scope | One eligible decision, abstention or terminal disposition |
| Recovery | Existing progress, correction and effect state | An authorized continuation or the owning terminal result |
| Completion | Existing validated final reply or documented handoff | A request for ordinary finalization |

The v1 compiler binds every strategy name to one immutable implementation contract. The pass starts at `ContextV1`, `CompactWorkspaceV1`, `RelevantHistoryV2` or `RecentHistoryV2`. `Prepared` selects `WizardV1`, `WizardWithReadProposalV1`, `WizardWithBuildProposalV1`, `WizardWithBuildVerificationV2`, `WizardWithReadPlanV2` or `WizardWithReadChainV2`. An `Answer` selects `CompleteV1` for ordinary validation and finalization. `Calls` selects `NativeBatchV1`. Only a settled round reaches `RecoveryV1`, and only host-authorized continuation takes `Continue` to `FallbackV1` or a matching guard. The read program pairs `ConfirmedRangeV1` with `LiteralReadV1`. The build program pairs `ConfirmedBuildV1` with `LiteralTestV1`. The compiler rejects mixed pairs. Each guard routes `Abstain` to fallback and `Eligible` to its literal action. Fallback ends this pass and prepares a new send. A literal action ends it at native admission. Host failures and stops take precedence over all ports.

The version 1 attempt graph has at most one dependency, from the sole call in round R to its fully specified successor in R+1. The interpreter atomically consumes the batch for R once. A mismatched round cannot take the slot. A missing or incomplete observation consumes the opportunity and returns to Wizard. No callback can author another callback. The host rechecks both input identities before dispatch and the native owner checks them again at read or process launch time. A repeated call ID cannot authorize another operation in the same selected Work.

Each node declares a stable local ID, a host-supported kind and version, typed input and output ports, an allowed strategy and its validated parameters. Edges connect compatible ports and carry a branch outcome and explicit dependencies. A data dependency must hold on **every** route to a consumer. Require a unique entry, deterministic branch semantics, reachable required work, a defined miss route and a valid terminal route. Reject ambiguous matches. A guard may narrow a condition. It cannot make a mandatory host predicate optional.

One minimal edit redirects the normal post-tool continuation through a guard. The miss edge returns to ordinary provider preparation. The eligible edge goes to the native tool boundary and returns through settlement. A second edit changes the strategy for selecting optional context before the next real send. Evaluate these edits independently and together. A shorter context can cause a reread that erases a saved call.

Keep control-flow iteration in the existing host loop. Compile each editable segment into an acyclic pass from one host boundary to the next. Every repeated entry must go through the owning progress, correction or recovery check. Reject cycles that only change graph state. This preserves evidence-driven termination without a new turn-wide call or duration cap.

### Validation and identity

Use `MetamagicHarness.Decode` for a serialized revision or `Compile` for an in-memory definition. Use `MetamagicPatch.Decode` and then `parent.Apply` for edits. All three validation paths return a Core result and require no model, credentials, tool invocation or Session. An invalid edit cannot replace the parent.

| Record | Required JSON fields in canonical order |
| --- | --- |
| Definition | `version` (1), `entry`, `nodes`, `edges` |
| Node | `id`, `strategy` |
| Edge | `id`, `from`, `outcome`, `to` |
| Patch | `version` (1), `parentDigest`, `operations` |
| Operation | `beforeNode`, `afterNode`, `beforeEdge`, `afterEdge` |

Include all four operation fields, using null for the unused pair and the missing side of an addition or deletion. A replacement preserves its ID and matches the entire prior record. Intermediate graphs stay private until the final validation. For a combined candidate, apply `[MetamagicHarness.ContextEdit, .. MetamagicHarness.FlowEdits]` to `MetamagicHarness.Baseline` in one patch.

The decoder accepts up to 65,536 UTF-8 bytes, depth eight, 32 nodes, 64 edges and 64 operations per patch. IDs share a namespace and contain 1–48 ASCII letters, digits, underscores or hyphens. Strategy and outcome strings are case-sensitive. Canonical JSON is compact UTF-8 in the field order above, sorted by ordinal ID within nodes and edges. Operations retain their order. Hash the ASCII domain `arcanum.metamagic.revision.v1` or `arcanum.metamagic.patch.v1`, one zero byte and the corresponding canonical JSON with SHA-256. Encode the result as lowercase hex. The baseline digest is `492016efc1fd91c753677d7a68d45afdae05b6cbfffba9574a31d041f3fe2367`. Changes to declaration text, action schema, context selection, guard semantics or branch contracts require a new strategy or format version.

An edit contains a format version, exact parent digest and ordered operations. Support node add, delete and modify, plus edge add, delete and redirect. Apply the operations to an isolated candidate, checking each target and expected identity. Check the entire resulting graph before publishing a revision. A rejected edit leaves the parent intact.

1. Decode with bounded, strict, source-generated JSON. Reject duplicates before dictionary conversion, unknown discriminators, invalid literals, dangling references and unsupported schema versions. Constrain editable instructions and context transformations to declared strategy slots. Keep authorization, grading, evidence collection and safety instructions outside the editable vocabulary.
2. Validate the topology, including alternate edges that bypass prerequisites, orphaned terminal branches, missing abstention and invalid data flow. A model can propose an edit. Only the host compiler can make it executable.
3. Compute a domain-separated SHA-256 digest of the versioned canonical definition. Include strategy and prompt revisions, node contracts, guard versions and branch semantics. Sort unordered collections by stable key and preserve semantically ordered arrays. Reject inputs outside the canonicalizer's supported domain. Compute a separate patch digest over the parent digest and ordered operations. Commuting edits can yield the same executable graph digest and distinct patch digests. Store lineage and environment binding separately. Test golden vectors, reordered JSON properties, commuting and order-sensitive edits, and cross-version refusal.
4. Freeze the chosen revision at Work admission. Recheck live capabilities when used. A provider change invalidates outstanding decisions. If the new provider lacks the contract, continue only at a safe ordinary boundary. An incompatible selection for new work resolves to ordinary Wizard.

The graph may select among approved context policies within the existing planner. Preserve protected labels and attribution, instruction priority, required inputs, complete tool pairs and provider capacity. Include the actual final tool surface in cache planning. A change to a provider definition must invalidate an incompatible cached plan. Preview and `run --dry-run` never execute pending decisions.

## Bounded read history

The read history experiment asks how much repeated input a provider needs after the model has already made its decision. It is available only through the isolated Testing owner. The five arms share a caller prompt, five files, a fresh answer in the second file, a retrieved guide and the same output constraints. A full answer requires all five native reads and the exact earlier value. The last three pages have identical contents.

| Qualification arm | Provider view | Native continuation |
| --- | --- | --- |
| `baseline` | Full | Model decides each read |
| `history-v2` | Keep the duplicate whose literal path appears first in the caller prompt, breaking ties by original order | Model decides each read |
| `recent-v2` | Keep the newest duplicate | Model decides each read |
| `guarded` | Full | One guarded literal successor |
| `history-combined-v2` | Same as `history-v2`, retiring the proposal field once the attempt has issued its one decision | Same guarded successor |

### Execution and recovery

1. Core compiles the context strategy into the revision digest. The graph edits leave the guard, native tools, recovery and model routing intact. The prior workspace policy and all v1 admission thresholds retain their original identities.
2. `ToolExecutionPipeline` confirms a fresh, successful native read with a receipt. Wizard gives `MetamagicHistory` the tool message only. The index is local to one attempt, limited to 32 observations of 512 through 65,536 UTF-8 bytes each. It holds message references and identity metadata. It never copies the assistant message or private reasoning.
3. `MetamagicAttempt.Settle` and callback consumption run on authoritative evidence before context selection. An ordinary retry cannot reissue a retired action. A missing receipt, a summary, a projected reference and a recovered exchange confer no authority.
4. When another model call is needed, resolve each candidate by private receipt in the same transcript. Require the original result object, adjacent read call, matching IDs, a current workspace input, the original SHA-256 and ordinal text equality across the group. File identity, size and write time are freshness checks. The digest covers the admitted observation. There is no new disk-content read or inference for recall. A missing page, invalid pair, altered text, changed input or unavailable authorization disables substitution. Existing disclosure controls continue to govern every send.
5. Keep every unique result and one full copy of each duplicate. Each shortened tool message retains its original call ID and names the one-based ordinal of the retained tool result. Count all tool results in transmission order. Compute cache identity and apply the normal budget to that view. The eviction notice is cumulative. If no references are active, honor ordinary admission after trimming eligible pairs. If the tool sequence changes while references are active, discard the view, restore surviving originals, retire the attempt’s reuse path and rebind the ordinary tool catalog and cache. Recompute admission on those survivors before disclosure and dispatch. Preserve ordinary bounded reacquisition, protected pairs and the original work identity. Never reconstruct an evicted result or replay a side effect. A genuine overflow still fails before egress with `Hub.ContextBudgetExceeded`. No reference crosses attempts or enters storage.

### Reproduce the comparison

Use the shipping publish verifier with `--retain-publish-dir` on macOS ARM64 and supply the local model tag and full Ollama digest. Run from the repository root.

```sh
"$MM" chain --live --history \
  --executable "$PUBLISHED_APPHOST" --model "$MODEL" --model-digest "$DIGEST" \
  --output-budget 1024 --reasoning low
```

Repeat with `--output-budget 512` or `--reasoning none` to change one constraint at a time. Reject a mismatched wire budget. Each fresh Global Session indexes a disposable attachment using fixed fixture vectors through the normal embedding interface. This avoids binding the Session to a Campaign. The scripted endpoint suite separately seeds ranked workspace chunks. The guide contains no answer. The actor must return the original marker. Independent checks cover the model artifact, provider requests, native call IDs, signed callback observations, confirmed journal receipts, full session results and terminal answer.

Read the per-send rows alongside the comparison. Provider input, cached input, output, reasoning and totals are reported separately from host usage. Missing fields stay unknown. Cached input is a subset of input and reasoning can be part of output. Never sum them twice. Count all attempts, including failed sends. An ungraded turn or unknown total cannot yield a saving. Same-call comparisons isolate context effects from the effect of omitting a call.

Attribution uses canonical UTF-8 units and estimates one token per four bytes rounded up per category. Categories distinguish tool declarations, instructions, caller content, retrieved guide text, compressed summary sections, tool exchanges and other messages. Reuse compares units with the previous request. Prefix length and explicit cache controls describe replay opportunities. Only reported cached tokens establish cache hits. Timing separates first nonempty upstream streaming delta, provider duration, turn duration and whole-arm elapsed time. Fixture embedding inputs are counted separately. Local recall and indexing time remain in elapsed costs. This fixture performs no summarization inference. No prompts, arguments, result text, reasoning or reusable fingerprints belong in diagnostic output.

The comparison is exploratory. An admission rule for a same-call gain would require a separately frozen population and protocol. Keep the [paired scorer](#freeze-and-score-a-population), deployment selection and ordinary Wizard behavior unchanged.

### Observed history comparison

One macOS ARM64 Native AOT run with Qwen4 35B, low reasoning effort, a 1,024-token output limit and a 32,768-token window completed the exact task in all five arms. These are provider totals for that controlled example. Turn time includes observer overhead.

| Arm | Calls | Input | Cached input | Output | Total | Turn time |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Baseline | 6 | 31,151 | 23,983 | 356 | 31,507 | 9.16 s |
| Relevance | 6 | 27,954 | 22,868 | 349 | 28,303 | 8.92 s |
| Recency | 6 | 27,981 | 20,531 | 352 | 28,333 | 10.30 s |
| Guarded | 5 | 28,417 | 16,656 | 370 | 28,787 | 11.44 s |
| Combined | 5 | 24,179 | 14,777 | 351 | 24,530 | 12.34 s |

Relevance saved 3,204 tokens with the same six calls. Combined saved 4,257 relative to guarded at five calls. The combined run took longer than baseline and used more uncached input. Reasoning-token counts were unavailable. With low effort and 512 output tokens the baseline missed the required answer. With effort set to none at 1,024 tokens two arms added narration. Those failures prevent a complete five-way comparison for those runs. Report failures alongside successful samples. This experiment establishes neither a speedup nor a deployment decision.

## Build and test

This qualification workload runs two real `workspace_check` actions in a trusted, restored, disposable .NET 11 project on macOS arm64. The first provider response chooses both profiles. The host observes the build, then admits the test only on a confirmed success. No inference or embedding call maintains the graph or evaluates the guard.

The following object is the entire argument list of the sole build call in `build-test`. The optional `metamagic` field belongs to the provider declaration. The interpreter validates the original wire bytes, rejects extra fields, duplicates and eager batches, and strips the extension before journaling or invoking MCP. Each native call receives only its profile and options. The workspace resolver must independently select the exact project.

```json
{
  "profile": "dotnet-build",
  "options": { "configuration": "release" },
  "metamagic": {
    "version": 1,
    "when": "buildSucceeded",
    "target": "CheckedTests.csproj",
    "action": {
      "tool": "workspace_check",
      "arguments": { "profile": "dotnet-test", "options": { "configuration": "release" } }
    }
  }
}
```

[NativeCheckObservation](../src/RetroDownfall.Arcanum.Infrastructure/Mcp/NativeCheckObservation.cs) stays inside the persisted native invocation. Its single-use evidence binds the attempt decision, actual receipt, unique run and sealed input snapshot. The runtime checks [workspace check settings](Compendium.README.md#feature-opt-ins), tool authority, launch chain, SDK, restore manifest, package root and jail. A safe guard miss returns to Wizard. A changed binding during preflight prevents process start. A lost post-dispatch acknowledgement requires reconciliation. Replaying a receipt cannot release a pending action.

The [profile catalog](../src/RetroDownfall.Arcanum.Infrastructure/Workspaces/CodingTools/WorkspaceCheckProfileCatalog.cs) supplies the executable arguments. The profiles use independent run roots and `--no-restore`. Build success establishes the order of execution. Test still performs its normal build work. Do not inject `--no-build`, reuse private run roots or substitute a general command.

| Required fact | Source and negative case |
| --- | --- |
| Completed build process | At the [workspace runtime](../src/RetroDownfall.Arcanum.Infrastructure/Workspaces/CodingTools/WorkspaceCheckRuntime.cs), bind explicit completed status and exit zero to the exact build invocation. Reject absent status, missing exit, launch refusal, cancellation and nonzero exit inside a successful transport. |
| Matching inputs | Bind the immutable project and source snapshot, profile, selected target, options, SDK, restore artifacts, trusted launch inputs and policy. Revalidate through test launch. Refuse a changed file, substituted SDK, missing restore input or unverifiable binding. |
| Sufficient evidence | Produce a typed observation before display compaction. Require completeness of all decisive fields. An omitted nullable field, default status, text match or the existing progress flag cannot prove readiness. Distinguish lost capture from subsequent diagnostic paging. |
| Actual task completion | Independently verify expected test identities, counts and results with protected fixture assets. Include zero tests, skipped required tests and a failing assertion. A correctly dispatched test can still fail the task. |

### Reproduce the build workload

Run `MetamagicBuildTests` for portable graph, owner and launch checks. Run the [native driver](../tools/RetroDownfall.Arcanum.Metamagic/Checks.Run.cs) from the repository root against the retained shipping publish on an eligible Mac. It requires a trusted root-owned `/opt/dotnet/dotnet` with .NET 11, the normal macOS jail, a local volume supporting user immutable flags and the packages listed in the driver's project template in the local NuGet cache.

```sh
dotnet test tests/RetroDownfall.Arcanum.Metamagic.Tests/RetroDownfall.Arcanum.Metamagic.Tests.csproj -c Release
"$MM" checks --executable /absolute/path/to/publish/RetroDownfall.Arcanum.Cli
```

Each arm has a private profile, Session, workspace and pinned SDK. The driver restores offline, seals the disposable input tree and clears the flags during teardown. It checks the apphost PID, Native AOT status and profile. The scripted loopback provider observes tool-result counts `[0, 1, 2]` in the serial arm and `[0, 2]` in the guarded arm. The report ties both native observations to the committed Session exchanges and the skipped send to the exact pair of receipts. Turn times include both processes and local provider traffic. Use repeated matched runs with a real model to estimate production latency and token savings.

The grader lives outside the workspace. It requires exit zero, explicit success and exactly one passing TRX result with SHA-256 of the UTF-8 text `CheckedTest.Required|Passed`. A compiler error must return to the provider with one build result, no omission and no test invocation. A failed assertion, skipped method and zero discoveries are separate negative controls. Stop cases wait for a marker written inside the actual build or test, then require the stopped stream and removal of the run roots. An unavailable host or missing evidence leaves qualification inconclusive. Use the same fixtures and oracle for paired evaluation.

## Coding workflows

These versioned adapters reuse the same Wizard, Microsoft.Extensions.AI declarations and native tool pipeline. They have no production selection or activation path. The task author supplies literals. The host owns input bindings, eligibility and invocation receipts. A different repository, restore, SDK, command or policy requires a fresh decision.

| Operation | Contract | Required facts |
| --- | --- | --- |
| Inspect a .NET project | `read_file` with `WizardWithReadPlanV2` or `WizardWithReadChainV2` | Read the project, required test and implementation with exact line bounds. Check the confirmed native range, prior input identities and paired results. Identify the incorrect expression in the implementation. |
| Build the target | `workspace_check` with `WizardWithBuildVerificationV2` | The actor requests a Release build in the sole target `CheckedTests.csproj`. Require a confirmed completed process, complete output, exit zero and the pinned workspace. |
| Run the required test | `dotnet-test` with `configuration=release` | A new run and receipt under the same decision and launch binding. Require exactly one TRX result, `CheckedTest.Required\|Passed`, one pass, zero failures, zero skips, complete counts and successful process exit. |
| Verify a second case | `dotnet-test` with `configuration=debug` | The new callback names the Release test receipt. The independent grader checks `CheckedTest.Independent` with a negative operand and compares the final answer with the actual outcome. A correct first test can still precede a failing verification. |

The catalog supports project targeting. The fixture uses one required test per configuration, with a separate source file for the implementation. Every invocation uses its own run root and the ordinary `--no-restore` profile. There is no shell, free-form filter, lint exception or reusable build directory. A dependent test is never eligible for eager batching. Independent inspections can legally share one actor response.

### Build verification declaration

Only the following optional control on the sole Release build is accepted in `build-verify`. Other shapes fail before dispatch. Ordinary calls omit the control.

```json
{
  "profile": "dotnet-build",
  "options": {"configuration": "release"},
  "metamagic": {
    "version": 2,
    "when": "buildSucceeded",
    "target": "CheckedTests.csproj",
    "action": {"tool": "workspace_check", "arguments": {"profile": "dotnet-test", "options": {"configuration": "release"}}},
    "then": {"when": "requiredTestPassed", "tool": "workspace_check", "arguments": {"profile": "dotnet-test", "options": {"configuration": "debug"}}}
  }
}
```

The fixture owner restores from its local package cache, seals its own files and computes the independent `ARCANUM_METAMAGIC_FIXTURE_SNAPSHOT` before the isolated host starts. Hash the canonical root followed by a zero byte, then each ordinal relative filename, a zero byte and the binary SHA-256 of that file. The outer digest is lowercase SHA-256. Include the flat `obj` inputs. The host independently captures the bounded sealed tree. A missing or stale pin leaves ordinary behavior available. Empty, partial, skipped, misleading, cancelled and unconfirmed results cannot authorize verification. An unknown effect remains with Session reconciliation.

The trusted owner supplies the project, test sources, restore state and local cache. The pin proves consistency with those bytes only. It cannot establish that repository-controlled tests, targets or TRX files are honest. Production use would require independent trusted tests, authenticated artifacts and explicit project authorization. Never seal a user's working tree or set the test switches on an ordinary host.

### Support matrix

| Provider and route | RID and supported scope | Other paths |
| --- | --- | --- |
| Loopback OpenAI-compatible native Wizard, stateful `ping-stream` | Installed macOS arm64, trusted .NET 11 and mandatory jail for build checks. Qwen4 and scripted transports have separate evidence. | Missing qualification, policy, first-party tool or workspace binding leaves ordinary routing or the existing denial. |
| Buffered `ping` | Existing read-chain endpoint coverage. The shared Wizard can interpret a valid plan. Installed coding trials exercise streaming only. | No independent buffered coding qualification. |
| Windows ARM64 | The Windows qualification test drives the v2 graph, real jailed .NET 11 processes and native observations. The shared endpoint suite exercises Wizard reads. | Production workspace checks remain unavailable. No Windows live provider cost claim. |
| Windows x64 | The same Windows qualification code applies. | No independent x64 run. Ordinary eligibility, trust and containment still apply. |
| Remote or stateless providers, `/v1`, Familiar, client-forwarded, Guild, external MCP and protected or ineligible turns | No first-party coding qualification. | Use the original owner and approval path. No inherited callback authority. |

### Windows qualification

Use Windows 11 ARM64 with the machine-wide .NET 11 SDK in Program Files and a matching Arcanum broker apphost. The portable SDK in a user-writable directory is insufficient. The fixture uses a private temp directory, builds its own two-source project and restores from cached packages into a fresh sibling `packages` directory. The runner grants no access to the global package cache or additional permissions on Program Files. Assembly inputs, SDK directory ownership, the broker path, Windows user environment library and restoration inputs are checked again at launch.

The test seals `workspace`, its flat `obj` directory and files with read-only Windows access rules. The same digest algorithm uses the native relative path spelling. The fixture owner can restore access after the test. A per-run AppContainer gets read access to inputs and write access to its own output, intermediate, cache and temporary directories. The broker must confirm Job Object assignment before running the child. It removes its grants and profile on exit. A missing observation, a stale pin, a writable fixture, a missing broker or an untrusted SDK prevents execution. Production, arbitrary operator checks, external tools and Guild workspaces receive no new authority.

Run the following from the repository root in PowerShell. Supply the built broker executable using `ARCANUM_PUBLISHED_EXECUTABLE`. Use a fresh PowerShell session so the temporary paths are process-local.

```powershell
$tempRoot = Join-Path $env:TEMP ("arcanum-check-" + [Guid]::NewGuid().ToString("N"))
$env:TEMP = (New-Item -ItemType Directory -Path $tempRoot).FullName
$env:TMP = $env:TEMP
dotnet test tests/RetroDownfall.Arcanum.Tests/RetroDownfall.Arcanum.Tests.csproj -c Release --filter FullyQualifiedName~Windows_Metamagic
```

The two cases exercise Metamagic decoding, single-use settlement and the real Windows execution path. The fixture supplies the actor declaration and receipt confirmations directly. A failing required test must leave no Debug callback. The successful case requires a distinct passing Debug result. Both cases passed on Windows 11 ARM64 with the .NET 11.0.101 Native AOT broker. A source write attempted by the test process was denied. The result parser and guarded read tests also exercise Windows directory junctions, so these checks do not require administrator privileges or Developer Mode. The macOS Native AOT driver supplies the live provider proof.

### Evidence and extension boundaries

The [offline field comparison](../tools/RetroDownfall.Arcanum.Metamagic/Checks.Evidence.cs) compares a single typed `native.read.v2.completedEndLine` with a literal `native.read.v2.endLine` for a range starting at one. It returns a boolean. Missing, duplicated, replayed, tainted or untyped observations fail closed. The [terminal transcript test](../tests/RetroDownfall.Arcanum.Metamagic.Tests/Probes/ChecksTests.cs) supplies a request and plausible successful text from another tool. It cannot supply a native fact. No receipt-derived value becomes an argument.

An external adapter would need its own versioned capability, authenticated owner and receipt schema, explicit source and destination types, trust and approval scope, freshness and input checks, durable invocation and replay fencing, reconciliation of uncertain outcomes and independent qualification. A successful terminal exit, log line or matching tool name supplies none of that authority.

Run the following from the repository root using the same retained Native AOT apphost. Set `MODEL` to the installed Qwen4 tag and `MODEL_DIGEST` to its expected full digest. Live runs use local isolated Ollama processes and require explicit opt-in.

```sh
"$MM" checks --coding --executable "$APPHOST"
"$MM" checks --coding --live --executable "$APPHOST" --model "$MODEL" --model-digest "$MODEL_DIGEST"
"$MM" chain --inspection --live --executable "$APPHOST" --model "$MODEL" --model-digest "$MODEL_DIGEST"
```

### Installed coding evidence

One macOS arm64 Native AOT run used .NET 11.0.101, Ollama 0.40.24 and `qwen4:35b` at digest `a6ea9e374c39046922154cfe03772610b8b22ad245155809f066b0467efb9a65`. Each arm used a fresh Session with a 32,768-token context, 1,024 output limit, temperature zero and seed 452. The observer counted actual provider requests and checked token totals against host records. The grader separately checked native calls, committed results and each claimed callback.

| Task and strategy | Results visible before each send | Certified omissions | Total tokens | Turn ms |
| --- | --- | ---: | ---: | ---: |
| Inspect, serial | 0, 1, 2, 3 | 0 | 13,419 | 5,046 |
| Inspect, independent batch | 0, 3 | 0 | 6,682 | 5,611 |
| Inspect, single-use plan | 0, 2, 3 | 1 | 11,924 | 6,055 |
| Inspect, persistent plan | 0, 3 | 2 | 7,952 | 5,344 |
| Build, required test fails | 0, 2 | 1 | 8,202 | 51,440 |
| Build, both tests pass | 0, 3 | 2 | 8,951 | 72,995 |

All inspection arms returned `left - right`. The legal batch used the fewest tokens. The persistent plan saved two sends relative to serial inspection and took slightly longer in this sample. Earlier, less specific prompts produced extra narration or calls and failed the strict comparison. The successful prompts specify the strategy and exact calls, so these numbers demonstrate execution under instruction. They cannot establish autonomous plan selection, a latency improvement or a deployment recommendation.

For the dependent checks, Qwen4 returned `FAIL` after the required failure with no Debug invocation, and `PASS` only after all three checks succeeded. The scripted controls for that same successful project required four serial sends, three with the first guard and two with both guards. Only the two guarded build cases in the table used live inference. There is no eager batch control for dependent checks.

## Paired evaluation

Use the real Wizard path for whole-task trials. Ordinary Proving Grounds Trials grade an output and the exact-memory evaluator has its own restricted provider boundary. Reuse their evidence disciplines and the [prompt-cache benchmark](../tests/RetroDownfall.Arcanum.PromptCache.Benchmarks/PromptCacheBenchmarkEvidence.cs) pairing approach. The task grader must observe the actual work.

### Frozen protocol

Define the independent pilot, search, validation and sealed final populations by task family and repository. Keep related or near-duplicate tasks together. Use the pilot to freeze the numeric completion margin, positive minimum token saving, confidence rule, sample size, repetitions, workload weights, critical strata, tail-latency limits and stopping rule before search. If the pilot cannot support the intended precision, report that limit.

Freeze the task, fixture, expected outcomes, acceptance revision, tool and workspace contracts, host build, model identity and settings, cache protocol and allowed differences between arms. Isolate workspace copies, profile state, retrieval and history. Counterbalance execution order within matched pairs. Separate cold, warm and unknown cache conditions. Seal a membership manifest so a missing or duplicated result cannot silently change the denominator.

Compare ordinary Wizard, its graph-equivalent baseline, context-only changes, flow-only changes and combined changes. Include a retained-callback control and native batching where the task permits it. Requiring a successful first read makes eager unconditional batching invalid for that task. Cover success, failure, stale evidence, unavailable tools, required new judgment, pressure, cancellation, steering, lost acknowledgements and recovery.

### Counting and admission

Maintain a physical-send observation independently of billing rows. A streamed request can fail after reporting partial usage. An unmetered request can have no billing row at all. Measure the following per assigned task and arm.

- Count actual attempts, completions, verified successes, guard matches, abstentions, substitutions, physical calls and elapsed time, including tail latency. Include authoring, selector, auxiliary, delegated, correction, retry, fallback and finalization work. Count each accounting reference once.
- Use the provider's reported total where available. Preserve invalid, missing and estimated values separately. Cached input is part of input and reasoning is part of completion. Record price and denomination only where known. Track search and independent grading costs separately from runtime cost. For comparable positive per-task savings, divide the extra experiment cost by those savings to report estimated break-even volume.
- Report task completion as verified successes divided by assigned completion tasks. Report tokens per assigned task and total observed attempt tokens divided by verified successes. A zero-success denominator is undefined. Keep failed attempts in the population. Declare dedicated interruption and invariant cases separately in advance and enforce their expected dispositions.

For a candidate and the ordinary reference, let `ΔQ` be the paired completion difference and `S = 1 − candidate total tokens / reference total tokens` on the same assigned workload. Use the frozen weights and analyze matched observations together, clustering repeats within tasks and respecting family grouping. Apply the gate to the whole workload and separately to each critical stratum named in the manifest. Retain all paired changes and uncertainty. For sparse or all-tied binary pairs use a conservative interval that accounts for unseen disagreements or declare insufficient evidence. Test that a single matching success cannot qualify through a zero-width resampled interval. The release decision requires all of the following.

- The lower confidence bound for `ΔQ` meets the negative of the frozen completion margin.
- The lower confidence bound for `S` meets the positive materiality target. The candidate uses fewer mean physical calls and satisfies the tail-latency rule.
- The comparison against the incumbent also meets the frozen regression limits. The immutable ordinary reference prevents small cumulative regressions across generations.
- Every required authority, privacy, execution, progress, cancellation and recovery invariant passes. A violation rejects the candidate independently of mean improvements.

Missing or conflicting evidence, unavailable required observation, invalid denominator or insufficient precision yields an inconclusive comparison. A known violation remains a failure. Neither disposition authorizes activation. Performance thresholds govern experiments and release decisions only.

### Run a paired pilot

Use a trusted Apple Silicon machine with the [build and test prerequisites](#build-and-test), .NET 11 or newer, a verified Native AOT publish and a local tool-capable Ollama model. Allow enough free memory for a second provider process. Both live read drivers obtain the exact `fastModel` once through the supplied apphost's `config get` command. Set it to an installed tag such as `Qwen4:35b`. Supply `--model` to replay a different frozen revision. A missing local digest stops the run. No model maintains or scores the graph. Ordinary Sessions, embedding selection and deployment defaults are unchanged.

```sh
app=/absolute/path/to/publish/RetroDownfall.Arcanum.Cli
out=$(mktemp -d)
dotnet test tests/RetroDownfall.Arcanum.Tests/RetroDownfall.Arcanum.Tests.csproj \
  --filter 'FullyQualifiedName~MetamagicQualificationEndpointTests' \
  --logger 'trx;LogFileName=controls.trx' --results-directory "$out"
"$MM" checks --executable "$app" > "$out/checks.json"
"$MM" evaluate --live --executable "$app" \
  --trx "$out/controls.trx" --checks "$out/checks.json" > "$out/pilot.json"
```

Run the commands in order and check each exit status. Inspect `decision`, `reasons`, `controls` and every row of `turns` even when the command succeeds. Exit zero means a measured pilot with no known invariant violation. A pilot **cannot qualify a deployment**. The CLI rejects CI execution and requires explicit live selection. It starts a local Ollama process per cell, using the installed model store (override with `--models`), a fresh host profile, Session, Grimoire and fixture. Cold means no loaded model or provider conversation at entry. OS file caches may persist. Record warm and unknown-cache experiments under separate manifests. The clock covers the host turn including model load, excluding fixture setup and independent grading.

The completion task requires two ordered reads and a committed assistant reply equal to the second file's fresh marker after trimming outer whitespace. Instruct every arm to issue intermediate tool calls without prose. Wizard can persist narration in the final Session reply. Extra text fails the task even if both native receipts and the omission are genuine. A prompt change starts a separate experiment with a new fixture digest. Never pool those results. Compare the two independently confirmed receipts, Session, final answer, exact file tree and transport. The two repeats reverse the six-arm order. A valid abstention can complete through Wizard. Only a bound omission with the expected transport sequence counts as a hit. The TRX controls exercise missing and stale prerequisites, revoked paths, judgment, context pressure, a separate independent batch, steering, cancellation and settlement. The installed checks exercise serial and guarded builds, failed build with no test, failing, skipped and zero tests, and stopping each process. Their deterministic provider calls and timing are excluded from live model savings.

### Freeze and score a population

The [v1 policy](../tests/RetroDownfall.Arcanum.Tests/TestData/Contracts/Metamagic.Evaluation.v1.json) pins the graph digests checked against Core. Its independent calibration retained 25 attempted turns, including 12 with missing usage. Treat the 98,475 observed tokens as a subtotal. The materiality floor discounts the guarded-read pilot saving, and the absolute tail limit allows more than twice the observed 5,131 ms maximum. These are provisional experiment limits. Calibration did not demonstrate population precision.

1. In [the offline evaluator](../tools/RetroDownfall.Arcanum.Metamagic/Search/Evaluation.cs), call `Evaluation.Freeze(catalog, environment, split, cache, sealedTasks)` before any candidate work. Use opaque task IDs and include pilot, search and validation memberships together. Supply only final commitments from the seal owner, one map per reserved task with `Wire.Digest(new JsonArray(field, value))` for each of `id`, `family`, `repository`, `duplicates` and `workspace`. Shared repositories, fixtures and near duplicates belong in one independent family and split. Only the independent final owner sees final tasks. Keep the returned plan and its independently recorded `Wire.Digest(plan)` fixed. Bind the workspace separately from graph, tools, acceptance and grader revisions.
2. Execute every item from `Evaluation.Assignments(plan)` in order. Supply one `Evaluation.Cell` per assignment including timeouts and failed attempts. Use `Evaluation.Send` per physical attempt, with its run, phase, usage and independently observed accounting identity and total. Join only unambiguous events. Unknowns and missing receipts remain observable. Never retry the experiment to discard a failed cell. Pin the incumbent before starting. Stop at the end of the frozen population.
3. Call `Evaluation.Evaluate(plan, pin, cells, invariants)`. Invalid membership or conflicting evidence raises `InvalidDataException` and cannot be graded. The report shows raw arm totals and nearest-rank p95. For comparisons, average the two repeats, weight tasks within each family as declared, then weight families equally. Require at least 1,024 independent families overall and in every declared stratum. A paired one-sided empirical Bernstein bound uses a nonzero range penalty even on ties. Split 5% error across two endpoints, two references and all scopes. Invert the bound on `(1 − saving) × reference − candidate` with a conservative endpoint variance envelope. Use v1 only when family mean tokens are bounded by 32,768 by design. Exceeding that assumption yields inconclusive evidence. Never truncate work to fit it.
4. Against ordinary Wizard, allow at most five percentage points completion loss, require at least 10% token saving on the lower bounds and strictly fewer mean calls. Against the incumbent allow the same completion loss, at most 2% more tokens and no extra mean calls. Candidate p95 must be at most 12 seconds, 1.25 times ordinary and 1.10 times incumbent. Failed point limits or broken invariants reject a candidate. Insufficient evidence cannot pass. Offline search can use these comparisons. Only the independent qualification owner can apply an independent final grade.

Run the deterministic evaluator tests with `dotnet test tests/RetroDownfall.Arcanum.Metamagic.Tests/RetroDownfall.Arcanum.Metamagic.Tests.csproj -c Release`. The scorer consumes observations only. It cannot dispatch tools, modify configuration or activate a revision.

## Offline search

Use a deterministic proposer for controlled comparisons or explicitly select a model-backed proposer for the original live pilot. Hold the actor weights fixed. Send only the authorized parent definition and sanitized search feedback. The proposer has no access to validation or final tasks. The isolated actor sees only its current task prompt, authorized tools and workspace. Keep protected answers, grading assets, membership lists and other arms inaccessible. Treat all model-proposed changes as untrusted data.

```text
parent = validated starting revision
for each permitted search round
    propose ordered patches against the exact parent
    compile each candidate in isolation and record rejections
    run parent and candidates on matched fresh search fixtures
    compare against parent and the immutable ordinary reference
    retain the best admissible revision under the frozen rule
    otherwise retain parent
freeze the shortlist and apply the declared validation selection rule
emit one inactive finalist with lineage and evidence, or no selection
```

Retain a reason for every disposition, including invalid patches, failed trials, stale parents and tied scores. Charge all proposer work. Freeze tie and multiple-comparison handling before validation. Withhold validation feedback from subsequent search. A changed candidate requires fresh independent evaluation. Optional selectors may choose among eligible IDs or abstain. Embeddings may retrieve authorized examples. Neither can create authority or rewrite active decisions.

Give each experiment an explicit stop condition and cancellation scope. Host-managed long-running work uses [the operation coordinator and recovery registry](Arcanum.DESIGN.md#108-durable-operation-ledger-and-restart-reconciliation). Register one descriptor and idempotent handler per new kind. Renew the lease, fence writes by owner and revision, and checkpoint only minimal encrypted identities and progress. After lease loss stop admitting effects. Recover exact durable evidence or reconcile uncertain paid work before proceeding. A restart must never turn an incomplete proposal into an active revision.

### Composed read policies

Use [the generation controller](../tools/RetroDownfall.Arcanum.Metamagic/Search/Generations.cs) for version 2. The [tool adapter](../tools/RetroDownfall.Arcanum.Metamagic/Manifest.cs) and the host both call the [Core manifest compiler](../src/RetroDownfall.Arcanum.Core/Intelligence/MetamagicManifest.cs). Independent evidence comes from the observer and grader. Keep the version of the manifest separate from the version of the actor's read proposal.

| Edit | Meaning |
| --- | --- |
| `plan:retained` | Offer the literal read declaration, strip the control fields and return every continuation to Wizard. |
| `plan:guarded` | Insert the confirmed-range guard after settlement and recovery. Redirect success through one literal native read and abstention through Wizard. |
| `plan:single`, `plan:chain`, `plan:fixed` | Author a v2 plan for one successor, repeated settlement or deterministic ordering of eligible independent reads. Only `fixed` selects an order. |
| `prompt:schema`, `prompt:hint` | Use the existing declaration or append a short instruction to propose an exact read only when already known. Both use the same Microsoft.Extensions.AI tool and argument schema. |
| `prompt:sequence` | Offer [compact read sequences](#compact-read-sequences) on eligible calls. Requires `plan:chain` and `scope:always`. |
| `prompt:conditional` | Show a generic template for a first-call literal proposal only with `scope:knownPair` and a guarded or retained plan. Remove it after the first result. |
| `prompt:precise` | Offer the same first-call template. On later requests, use the native schema with a short reminder in the provider's read tool description to follow the requested output format. Apply the same scope restrictions and charge every byte. |
| `prompt:paired` | Show a complete, generic four-argument example for the first read. Use the same range and terminal fallback checks as `prompt:recovery`. |
| `prompt:recovery` | Keep the literal declaration. Honor an explicit failure response after a missing prerequisite and require a confirmed first range before any follow-up tool. |
| `prompt:literal` | Offer the model an optional, closed successor range on the first call of a recognized success or failure condition. Requires `scope:reads` and a guarded or retained plan. |
| `context:full`, `context:history`, `context:recent` | Keep the ordinary context or select a bounded read history policy. A reference cannot satisfy a guard. |
| `scope:always`, `scope:knownPair` | Offer the revision to every eligible request or restrict the declaration to likely conditional read pairs. |
| `scope:reads` | Route an explicit list of independent reads to the native multi-call path. Keep a known conditional pair on its guarded or retained path. |

Each generation starts with the exact parent digest. The first starts at ordinary Wizard and must set a plan. Apply one to four ordered edits, at most once per axis. Keep at most four generations. Reject unknown fields, unchanged edits, cycles, stale parents and any attempt to change adapters, permissions, admission, graders or model weights. Switching to retained removes the callback path in reverse dependency order. Core validates the resulting nodes and edges before use. The revision digest covers the effective policies and compiled graph. The patch digest also binds the ordered lineage.

For example, propose `["plan:guarded","prompt:hint"]`. When the parent incurs misses or repeated input, compare `["scope:knownPair"]` and `["plan:retained"]` against that parent. The former can avoid authoring entirely. The latter measures the effect of withholding the callback while paying for the same declaration.

`knownPair` inspects only the current prompt. It accepts up to 4,096 ASCII characters with the word “if” outside exactly two backtick spans containing distinct simple relative filenames, each at most 256 characters. A match is a cheap prediction. It cannot establish that either path is safe, the model knows the next action or the prerequisite succeeded. Work admission records the result and elapsed microseconds. A correction must still match and cannot turn ordinary Work into an admitted revision. The live claim, provider, tool, workspace, authority and input identities are checked again before a single-use handoff. A failed check leaves the ordinary continuation available when safe.

### Compact read sequences

In an open-ended coding task the actor may learn the exact source and test paths only after listing a directory or searching the workspace. With `prompt:sequence`, the Wizard keeps the optional declaration available after discovery. The actor chooses bounded ranges when the user supplied none and preserves explicitly requested ranges. It supplies a normal root read and one to five literal follow-ups. For example, a model that needs two consecutive pages of a long source file followed by its test can request

```json
{
  "relativePath": "src/Parser.cs",
  "startLine": 1,
  "endLine": 100,
  "metamagic": {
    "version": 3,
    "reads": [
      { "relativePath": "src/Parser.cs", "startLine": 101, "endLine": 200 },
      { "relativePath": "tests/ParserTests.cs", "startLine": 4, "endLine": 12 }
    ]
  }
}
```

Control version 3 applies only to this declaration. Use the existing version 2 search manifest with the ordered edits `["plan:chain","context:history","prompt:sequence"]` from the ordinary baseline. The default scope is `always`. The [Core compiler](../src/RetroDownfall.Arcanum.Core/Intelligence/MetamagicPlan.cs) produces `root → read1 → …` with one `readRangeCompleted` guard per link. The resulting plan uses the same fingerprint, binding, settlement, budgets and invalidation rules as a fully specified version 2 graph with those node IDs and edges. The declaration is a Microsoft.Extensions.AI function description. The original native tool owns every execution.

The provider sees a hint on the read declaration and one example in `ChatOptions.Instructions`. The Wizard clones the options and preserves the caller's instructions. A structured-output repair uses the native options because it cannot interpret new proposals. Other prompt families keep their existing revision identity.

**Explicit order.** For two distinct literal files and an explicit success condition, Core can prepare an optional first-request example that preserves both ranges. The bounded English matcher accepts `Read lines 3 through 8 of a.txt. If it succeeds, read lines 12-20 of b.txt.` It declines unknown instructions, content-dependent choices and failure branches. This extra example disappears after the initial response. Only the actor can submit a call.

**Cache reuse during discovery.** Revision 6 places the general planning rule and the example in the stable provider instructions. The actor can still discover two related files from a listing or two distant definitions from an index. The Wizard leaves the result intact when it has no specific pair to offer. This avoids changing earlier messages on the next request and asks the actor to issue tool calls without intermediate narration.

The next provider request can carry a concrete suggestion in either of two cases.

- A successful native listing or search round ends in `search_workspace` and the final result yields a selected pair. A listing alone, an empty search or a declined selection leaves the original result untouched.
- Two adjacent confirmed pages yield a continuation. The Wizard offers at most one such pair per run of unplanned reads. A single-line lookup, short read, mixed batch or host callback cannot trigger this path.

The Wizard checks the original message identity and result ID. A duplicate-history reference, repetition, recovery advice, steering or loss of eligibility suppresses the hint. The actor decides which literal arguments to submit. Guidance preserves message order, contributes to the measured request and yields to context pressure before semantic material or tool evidence is dropped. It disappears on scope exit, including cancellation and fallback. The original result remains in history. The sequence revision binds the discovery policy, system instruction, tool description and guidance. A change to this revision requires fresh signed qualification for affected search finalists and explicit reselection for the built-in local graph.

**Paging candidates.** The Wizard compares two consecutive full multi-line receipts from unplanned reads. Both must identify the same current workspace file, including its identity, length and write stamp. The second page starts on the preceding last line or the following line. Core uses the number of new lines on that page as the stride, from 2 through 128 inclusive. For example, after 900–980 and 980–1100 the suggested pages are 1101–1220 and 1221–1340. No additional file content is read to prepare the pair. The ranges are estimates. Only submit both if the task needs them and success alone permits the next page. Use one bounded read when that covers the need.

A missing or short receipt, input change, malformed proposal repair or intervening tool breaks the evidence chain. The actor can decline the candidate and continue manually without another paging suggestion in that run. A later accepted plan goes through the normal compiler, input binding, native authorization and settlement. Only the final callback may settle on verified EOF.

**Search candidates.** The Wizard uses the last visible native search result on an eligible round. Core ignores previews and cursors, validates the paths and line numbers, coalesces nearby hits within a bounded page and identifies matching source and test names. It takes up to two pairs from the page and orders them by ordinal path. It skips malformed, protected or truncated pages. Each suggested range starts up to 16 lines before its first hit without overlapping the preceding range and ends at its last known hit, so discovery does not guess the length of a file.

When a file has exactly two clusters separated by a gap of more than 80 lines, they can share 256 lines across the pair. Lead with the cluster containing more distinct hit lines and keep file order on a tie. For example, hits at 245, 468, 491, 508, 554 and 584 yield 452–584 and 229–245. The larger range keeps the last hit that a fixed 128-line page would lose. If the pair would exceed the allowance, use the bounded 128-line pages. A source and test must also fit the combined allowance. Explicit instructions about order and ranges always take precedence.

For hits at 428, 495, 779 and 785 in one file, the Wizard can prepare one complete version 3 call for 412–495 and 763–785. The candidate appears only on the next provider pass. The model can accept the arguments, change them or ignore them. The host validates the submitted proposal and captures the actual inputs through the ordinary compiler and tool pipeline. A hit gives no authority to read a file. Explicit user ranges and content-dependent choices take precedence.

Preserve user-specified ranges and ordering. For exploratory work, combine nearby lines into one bounded read when that covers both needs. Plan separate ranges when the targets are known and each next read depends only on success. If an index describes two alternatives and a flag selects one, read the flag first and leave both alternatives out of the plan.

Count schema exposure, read decisions and confirmed callbacks separately. The proposal stage reports `absent` when the model supplied no control on a tool round with the declaration available. For sequences, the narrower `NoAuthoredPlan` decision requires a sole `read_file` with a valid literal path and range. Listings, searches, writes, batches, tests and final answers cannot contribute to that count. Even two consecutive completed reads do not prove that the model could choose both before seeing the first result.

To audit a trace, group tool results by physical provider request and distinguish native callbacks from actor calls. For an unplanned read, check what the next decision actually did. A search, write, test or answer cannot be a sequence successor. A complete first read can release a follow-up. Track exact confirmations and verified end-of-file confirmations separately. A pair with a short first page cannot advance. Review earlier evidence for target availability separately. Compare successful task outcomes, physical calls and total tokens against the same task with the prior policy. A native batch may already have avoided the same request.

**Terminal end of file.** Only the final callback of a version 3 sequence can settle on a shorter suffix. For a request through line 200 in a file ending on line 97, the native reader must reach EOF on the same validated handle, find the requested start and deliver the entire suffix within both byte caps. It retains the requested end and actual last line as separate private evidence. A trailing line terminator adds no phantom line. The receipt settles once, contributes no full-range fact and cannot populate duplicate history. Missing starts, stale identities, capped output and failed or unconfirmed invocations cannot earn this result. A short root or intermediate read still hands control back to the Wizard.

When a result determines the next target, the model should omit the control and inspect that result. The host never infers authority or dependencies from adjacent calls. An incomplete range, stale file identity or unavailable receipt cannot release the next read. A submitted sequence has one successor and never needs a model to decide whether a guard passed.

**Optional fast ranking.** Use the alternate `prompt:sequence-fast` operation with the same `plan:chain`, `scope:always` and `selection:none`. Selection of executable forks remains a separate contract. With one candidate the Wizard projects it directly. When the task explicitly names a path unique to one pair, that pair takes priority without an inference. For two remaining candidates of different lengths the Wizard can ask the configured fast role which pair to suggest. At most one ranking attempt is available per interpreter. The model receives line counts, distinct matching line counts and opaque options. It cannot see the search text, name files, add arguments or directly release a read.

The existing isolated evaluation budgets `ARCANUM_METAMAGIC_TRAINING_DISPLACED_TOKENS` and `ARCANUM_METAMAGIC_TRAINING_FALLBACK_TOKENS` must both be positive. The final serialized selector request, framing, answer allowance and fallback must together cost less than the expected displaced tokens and fit the context. The fast role uses a separate Microsoft.Extensions.AI lease on the same local Ollama route. If the estimate is missing, the options tie, the budget falls short or the selector declines, times out or returns an invalid choice, the actor receives the unchanged tool result. The stable sequence instructions remain only while eligible. Cancellation stops the turn. Input identities and the active owner are checked across the await. Every physical selection enters accounting, including failures. Missing usage after dispatch makes the cost uncertain. This is an opt-in experiment. Paying for a selection can consume the entire inference-call saving from a single callback.

Ollama can reuse a stable prefix on this path through its own cache. The sequence declaration changes the native schema, so it has no proof for the explicit V2 cache layout. The Wizard uses its ordinary layout and preserves tool history when it fits. The one-pass candidate still has a cost. Removing it and normalizing the actor's call can shorten the reusable prefix. Never retain a stale suggestion or executable control in tool history to increase cache hits. On requests eligible for V2, changing from a cold estimate to a verified tokenizer changes the scope marker. Compare consecutive warm sends to evaluate reuse after that transition.

For an ordinary discovery step, check the serialized tools and every preceding message against the next provider request. An identical prefix establishes an opportunity for reuse. Measure actual uncached input by subtracting provider-reported cached tokens from input tokens on each send. Include output tokens and the entire turn duration. Compare identical tasks with Metamagic off, the previous sequence revision and the candidate using the same model, effort and grader. Rotate execution order and keep each unsuccessful result in the completion count. Only compare savings on matched successes.

For local Qwen4 MLX, compare the context frame’s tokenizer ID, fallback reason and estimated input with provider-reported input after the first tool call. The verified profile is `qwen4-mlx`. An unverified or cold runtime retains conservative admission. The [estimator contract](Arcanum.DESIGN.md) requires matching runtime and model evidence. A cache hit still occupies context and the output reserve remains separate.

For a paired check on macOS, run the Native AOT [qualification tool](#native-aot-qualification-tool) with the retained host and the digest of the installed model.

```bash
"$MM" chain --live --sequence --executable "$APPHOST" \
  --model "$MODEL" --model-digest "$MODEL_DIGEST"
```

The two arms receive the same three ordered reads. Each intermediate assistant message must contain only a tool call. Narration would change the persisted answer. The prompt contains no control syntax or expected answer. The observer checks the actor's exact literals, the normalized plan, both receipt links, the selected revision, the hidden marker and the physical sends. A successful comparison requires four sends in the ordinary arm and two with the sequence. An absent proposal or failed grade cannot count as a skip. This probe supplies mechanism evidence only. It cannot supply an [independent qualification](#qualification-and-activation) for a search finalist.

#### Measured examples

These local checks used one macOS ARM64 Native AOT host, Qwen4 35B MLX int8 and Ollama 0.40.25. Each pair used a new hidden marker. The first row uses the shipping `chain --sequence` verifier. The other rows are separate local fixtures. Counts include paid selections.

| Task and comparison | Physical calls | Total tokens | Evidence |
| --- | --- | --- | --- |
| Three ordered reads, ordinary to sequence | 4 → 2 | 12,627 → 7,180 | Both correct. Two full-range receipts. Turn time was 10.020 s and 9.232 s. |
| Read lines 1–120, then 1–200 of a 97-line file, ordinary to sequence | 3 → 2 | 9,926 → 7,526 | Both correct. The terminal callback settled once at EOF. |
| Locate two distant blocks by search, ordinary to sequence | 4 → 3 | 14,425 → 11,574 | Only the sequence met the exact answer requirement. Exclude the pair from savings. |
| Two candidate pairs, sequence to sequence-fast | 3 → 4 | 11,791 → 11,895 | Both correct. Each confirmed one callback. Fast ranking consumed 99 input and 5 output tokens without displacing another call. |

The selector experiment used displaced and fallback estimates of 12,000 and 2,048 tokens. These estimates determine admission. Measure actual benefit against deterministic discovery before enabling paid ranking. Each comparison above demonstrates behavior on one fixture. Estimate task success and throughput separately on representative, repeated work.

**Discovery revision 5.** Paired local checks compared the preceding sequence revision with the new one on a macOS ARM64 Native AOT host using Qwen4 35B MLX at high effort. A six-hit search exposed all six locations in the revised suggestion. Both arms chose the same smaller ranges, answered correctly and used three calls and 11,220 tokens.

For a paging check, use two index pages that must be inspected separately. The second reveals how many consecutive payload pages to read. Put one random fragment at the end of each payload page and end the file partway through the final page. Verify the order, exact fragments, native receipts, absence of an intervening send and agreement between the final provider reply, terminal result and saved answer.

Across three such trials the new suggestion yielded three confirmed callbacks, up from zero. Calls fell from five to four in each trial. Both arms failed the full answer check in all three, and the revised arm was slower. In a separate test that explicitly prohibited narration, both arms passed. Calls went from five to four and total tokens from 25,470 to 19,736. Uncached input rose from 7,117 to 8,239 and turn time rose from 7.47 to 7.85 seconds. These results demonstrate plan uptake. They establish no general latency or completion improvement.

**Discovery revision 6.** A local comparison used Qwen4 35B MLX at high effort with both hosts preloaded, fresh answers per repetition and alternating execution order. On the three required success-ordered reads, all four pairs passed the exact answer and receipt checks. Calls fell from four to two. Average total tokens fell from 12,726 to 7,220 and average turn time from 3.934 to 3.281 seconds. The declaration still costs input tokens. Average uncached input rose from 3,068 to 3,652.

In a separate comparison, the four tasks were a conditional page scan, a machine-readable variant, a search and an ordered two-file read. Each ran three times with the feature disabled, revision 5 and revision 6. On all six paging attempts, revision 6 preserved the full prior message prefix when presenting the second index result. Revision 5 preserved it on none. In the two paging pairs passing both revisions' full checks, uncached input fell from 16,478 to 14,538 tokens and total turn time from 19.08 to 15.04 seconds. The one-time suggestion still invalidated part of the prefix on the final request.

Revision 6 passed all twelve tasks, revision 5 passed eight and the ordinary path passed nine. One ordinary run reached the observer's request limit. Among the nine successes shared with the ordinary path, revision 6 used 10.1% fewer total tokens but took 13.5% longer. Short pairs can cost more to author than the saved call, and independent reads can already share a native batch. Keep the experiment opt-in. Measure completion, end-to-end time and tokens together before choosing a deployment policy.

**Context check.** A separate three-file fixture retained all 92,754 bytes of tool results. The verified profile estimated 64,420 tokens for a final input of 50,272, including 34,575 cached tokens. On a cold start the initial request used the byte floor, then the next request used the verified profile. Its final estimate was 64,422 for 50,273 tokens. This leaves roughly 28% headroom on these requests. Both runs returned the expected final provider value but included intermediate narration in the recorded answer, so neither passed the full task grade.

**Correction check.** In an isolated fault-injection test a proxy changed only the first proposal's `reads` key to an unknown field. Qwen4 received one correction and chose two ordinary reads. A separate fallback verifier checked the fresh IDs, absence of the rejected request in history and dispatch, two native results, all four charged requests and the final answer. This completed the task without any callbacks. It did not meet the stricter three-call recovery target. The scripted tests also cover a successful replacement sequence and a second rejection.

### Reading the sequence counters

The existing log API exposes one `Metamagic metrics` row when an eligible sequence interpreter exits. The first field is the attempt ID. All remaining fields are counts, in the order below. They carry no file paths, arguments, prompt fragments, answers or tool contents. Treat missing or ambiguous rows as unknown.

| Field | Meaning |
| --- | --- |
| `Opportunities` | Candidate pairs from native search, confirmed paging patterns and explicit initial requests. Repeated discoveries count again. A candidate may be suppressed or declined. Correlate the physical request carrying a suggestion with its own reply to measure uptake. An actor may author a plan on another request. |
| `SingleReads` | Actor replies containing one read, including a rejected sequence. Host callbacks do not count. |
| `NoPlan` | Sole valid literal reads with no control while the declaration was eligible. |
| `Proposed`, `Accepted`, `Rejected` | Replies carrying control, bound plans and invalid proposals. An unavailable input or exhausted budget can leave a proposal unbound. |
| `Dispatched` | Guarded reads that reached the native reader after the final authority and input checks. A reservation alone cannot increment it. |
| `Exact`, `Eof` | Distinct settlements for full requested ranges and intact terminal suffixes. |
| `GuardMisses` | Failed prerequisites or evidence checks. A miss can occur before dispatch. |
| `Batches` | Admitted multi-tool actor rounds. |
| `Selections`, `Corrections` | Fast ranking sends and claimed sequence repairs. Consult provider evidence for actual billed usage. |

To audit an apparent miss, match each physical request carrying a candidate to the reply with the same request ID. Record exact reuse, a different plan and a manual choice separately. For consecutive unplanned reads, check what paths and positions were visible **before** the first decision. A short first receipt cannot release a successor. Exclude rereads already covered by the first result, check for content-dependent decisions and avoid double counting overlapping pairs. `NoPlan` alone cannot establish how many calls could have been saved.

The qualification tool bounds the reported candidate count using the initial request, pure listing or search rounds ending in a search, and adjacent unplanned page ranges. The bound permits at most two candidates per eligible search round and one per uninterrupted paging run. Only the host can check the current native receipts. The observer treats missing or inconsistent measurements as unknown.

For a paired `chain --sequence` run, inspect `arms[].costs.sequenceMetrics` and `comparison.netSavings`. A positive difference means the sequence used fewer calls, tokens or milliseconds than the ordinary arm. Zero and negative differences are meaningful. An incomplete or unsuccessful comparison cannot establish net savings. Always check both task grades, the independent receipt checks, physical sends and provider totals. A confirmation alone cannot prove how many requests the actor would have made without Metamagic.

### Correcting a rejected sequence

A single, well-formed native read with a fresh call ID and invalid version 3 plan can receive one correction per Work. The Wizard must know that no tool ran and no answer text was sent. It does not copy rejected arguments into the transcript. It sends a fixed instruction through the same provider, with the ordinary context, cancellation, steering, usage and authorization checks. The actor may supply a new valid sequence, choose an ordinary read or answer. A second rejection stops. Mixed batches, duplicate IDs, unknown effects and missing execution receipts are outside this recovery path.

Both the original send and the correction cost count, even if no read succeeds. The correction adds no tool round. Only an actual native callback with confirmed evidence can count toward reuse.

### Uncoached local comparison

Use the macOS arm64 Native AOT publish, a local Ollama model with its exact installed tag and full manifest digest, and a new private run directory. Outside CI, run from the repository root.

```bash
"$MM" search --live --generations \
  --state "$out/search" --executable "$app" --model "$tag" --model-digest "$digest"
"$MM" inspect --state "$out/search"
```

The deterministic proposer consumes no inference. Wizard performs the actual tasks. Freeze the apphost and qualification executable hashes, provider version and binary, weights, context, seed, output limit and reasoning effort. [The probe](../tools/RetroDownfall.Arcanum.Metamagic/Probes/UncoachedProbe.cs) uses a fresh workspace, Session, profile and isolated provider for each assignment. Keep identical user requests across the matched arms. The six cases cover a known conditional pair, a target discovered from the first read, one read, a calculation, a changed requested target with an obsolete decoy, and a failed prerequisite. A separate endpoint test replaces a target between confirmation and dispatch. Never include the expected plan in a user request. A previously exposed benchmark or a scripted mechanism proof cannot count as a fresh family.

The first search block compares ordinary Wizard, the existing always-offered schema, the hinted declaration, a conditional first-call template and the same template with later output guidance. The template contains placeholders. It includes no task paths, answers or user-specific arguments. The actor supplies the paths and ranges. The host rejects late proposals and checks the same receipts, file identities and permissions as for an ordinary guarded proposal. A caller who names one file or has to discover the second path receives no template.

The second block uses only bounded first-block feedback. For a scoped parent it compares the same instruction with substitution disabled. A disjoint example of each kind tests the frozen rule against the controls. This probe accepts only guarded and retained literals with full context. Other manifest combinations require their own observer and return inconclusive here.

The live pilot freezes `paired-verified-first-pilot-v2` before dispatch. It can explore a small sample when the full confidence test needs more families. It first requires complete accounting, valid costs within the family limit, no invariant breach, at least one verified guarded hit, no lost baseline or incumbent successes, and no cost regression. Rank eligible candidates by completed tasks, then fewer tokens, fewer calls and finally revision ID. If no edit qualifies, retain the previous eligible parent or stop if there is none. Receipts frozen under `paired-lower-saving-quality-keep-parent-v2` replay their original ordering. Full deployment selection still uses paired bounds.

Count an offered declaration, model-authored proposal, successful guard, confirmed native dispatch and verified hit separately. A subsequent request must carry no template or proposal field. The output guidance carries no file values or task-specific information and requires no extra call. Require the exact answer and matching receipts before giving credit. The pilot always returns `noSelection`, even if every task succeeds. An incomplete run can exit early. Inspect the receipt before interpreting the result.

- Read the counters together. `confirmed` records the host event. `callbackProven` requires the signed omission, measured sends, exact native reads and both independently linked Session result IDs. It can survive an incorrect answer or extra narration. `hits` also requires a fully verified task. `answerEmbedded` records whether a non-exact reply contains the withheld value. A substring can occur in an incorrect answer, so this counter never changes the grade. Older receipts may lack the new diagnostics. No new diagnostic enters proposer feedback.
- Count proposal decoding, binding, eligible actions, guard results, consumption, native confirmation and retirement separately. Inspect absent, rejected, unavailable, retained, declined, zero-eligible and unknown outcomes. A successful task can have no proposal. A proposed action earns no savings credit without linked native and transport evidence.
- Require the exact answer on the wire and in the Session, the expected native calls and results, and no extra narration on tool calls. An owner-proven missing-file lookup can release its invocation without dispatch. For that negative control only, require the actor and native call IDs to agree, a typed `notFound` result, the exact attempted arguments and the corresponding persisted tool pair. Its stored call can lack an execution ID and can appear after the reply. It never proves a successful read or a skipped callback. Preserve answer, narration and transcript mismatches separately.
- Charge physical sends, failed calls, retries and fallback, including the complete declaration and instruction on each request. Repeated input is measured in canonical UTF-8 bytes on adjacent sends. It is diagnostic and must never be added to the billed token count. Compare whole-task tokens and elapsed times. Missing usage or prices stay unknown.
- For a full experiment use `Generations.Freeze`, `Generations.Run` and `Generations.Handoff`. Freeze task IDs and family keys before search. Counterbalance arm order and deduplicate equal revisions only within one block. Reserve four possible comparisons per generation plus one validation comparison, with paired bounds for ordinary and incumbent across all strata. Require an observed hit for a guarded candidate. Keep the incumbent when extra complexity produces no measured benefit. Freeze one champion and validate it once. Validation cannot supply feedback or choose a runner-up.
- The independent owner commits to the execution bindings and private final families with `Final.CommitV2` before search. Pass that digest as the environment to `Generations.Freeze`. [`Final.ExecuteV2`](../tools/RetroDownfall.Arcanum.Metamagic/Final.Owner.cs) checks disjointness and replays the independently sealed search from its sanitized observations before reserving the workload. Only the trusted owner supplies independently graded observations and holds the signer. Never send the actor, proposer or live host a grader key. A successful signed completion still requires explicit operator selection.

### Search contract and selection

The original version 1 [offline search engine](../tools/RetroDownfall.Arcanum.Metamagic/Search/Search.cs) works over a [closed edit catalogue](../tests/RetroDownfall.Arcanum.Tests/TestData/Contracts/Metamagic.Search.v1.json). The JSON objects are the exact canonical Core byte sequences. Keep property order and compact object encoding intact. `MetamagicSearchTests` decodes every patch with `MetamagicPatch.Decode`, applies it to the declared compiled parent and checks the destination byte for byte. The runner checks the catalogue hash and the domain-separated revision digests from the paired protocol. To change a strategy, version it in Core, regenerate the catalogue and graph bindings, review the changes and rerun these checks. Never import a proposer-supplied implementation.

| Proposed change | Core interpretation | Expected evidence |
| --- | --- | --- |
| Context only | Replace the context node with `CompactWorkspaceV1` | Retain the top ranked chunk, trim later optional workspace repeats |
| Bare edge redirect | Send `resume` to a nonexistent guard | Core rejects the patch before dispatch |
| Guarded flow | Install the typed proposal, guard, callback and fallback edges together | A confirmed omission or an ordinary fallback. Zero hits cannot establish reuse |
| Combined | Compose the context edit and guarded flow against the same parent | Check both the later request contents and the missing callback |

The ranked endpoint control seeds two workspace chunks in a disposable Grimoire and fixes their retrieval order. It charges the scripted provider an additional 13 fixture tokens for each actual transmission of the lower-ranked chunk. Expected whole-turn totals are 363 for baseline, 337 for context, 242 for guarded and 229 for combined. These are accounting checks. The live conditional-read pilot disables retrieval and cannot estimate the marginal benefit of compaction.

For an experiment with a real holdout, construct two [paired plans](#freeze-and-score-a-population) from the same partitioned catalogue and sealed commitments. Pass them to `Search.Freeze(search, validation, rounds)` and retain an independent `Wire.Digest(spec)` before work. The trusted driver calls `Search.Run(spec, pin, propose, observe, fence)`. Its observation callback receives only the current plan and generation and returns ordered cells, invariant results and optional grading USD. Use the actual Wizard loop and fresh run IDs for each block. The proposer receives only the approved graph, edit IDs and bounded search verdicts. Never pass it the observer, validation plan, actor transcript or grader.

- Run at most two generations. One proposal per generation may name up to four choices. In each six-arm block, share physical observations across comparisons. Charge the block once. Always compare to ordinary Wizard and the current parent. A failed or insufficient comparison keeps the incumbent.
- Divide the paired error budget again by `3 × rounds + 1` for possible comparisons. Rank passing revisions by descending lower saving against ordinary, descending lower completion change, then ascending canonical digest. Advance one parent. A terminal graph, abstention or no advance ends search.
- Freeze exactly one champion before reading validation evidence. Compare it to ordinary and its immediate parent on the disjoint validation block. Never try the runner-up, feed holdout scores back or dispatch final tasks. A passing result is `inactive`. Otherwise record `noSelection` and the rejection reasons. Damaged evidence cannot produce a qualifying receipt.
- Count proposal calls and tokens separately. For measured prices the projected break-even task count uses all proposal, trial and grading USD divided by the validated mean saving per task, rounded up. Unknown pricing, nonpositive saving or no winner leaves it undefined.
- Pass the independently retained report digest, frozen specification and expected current parent to `Search.Handoff` for final qualification. Verify the lineage, canonical graph, policy, workload, tool, provider and runtime bindings. A checksum stored beside a file detects corruption. Only an independently held digest anchors the review. This search has no installer, final-set access or activation rights.

### Local proposal experiment

Use the prerequisites from [the paired pilot](#run-a-paired-pilot). The supplied command is a one-generation, non-promotable pilot. Use a new private directory on a local filesystem for each intentional experiment. Run from the repository root.

```sh
app=/absolute/path/to/publish/RetroDownfall.Arcanum.Cli
out=$(mktemp -d)
dotnet test tests/RetroDownfall.Arcanum.Tests/RetroDownfall.Arcanum.Tests.csproj \
  --filter 'FullyQualifiedName~MetamagicQualificationEndpointTests|FullyQualifiedName~MetamagicSearchTests' \
  --logger 'trx;LogFileName=search.trx' --results-directory "$out"
"$MM" checks --executable "$app" > "$out/checks.json"
"$MM" search --live --proposer model --state "$out/model" \
  --executable "$app" --checks "$out/checks.json" --trx "$out/search.trx"
"$MM" inspect --state "$out/model"
```

Check each command's status. The model path uses the configured local fast model through an isolated, stateless Wizard request. At the provider boundary the proxy verifies the authorized message suffix, constructs a tool-free request from only those messages and fixed settings, and limits the reply to one enumerated JSON choice or abstention. The capabilities describe conditional native reading and whether retrieval is enabled. No concrete arguments, file contents or answers are supplied. A rejected choice or abstention dispatches no actor work. A separate `--proposer fixture` run with its own `--state` evaluates all valid options on the real local actor. It is never an automatic fallback. Both modes charge physical work and use fresh disposable profiles. Only the literal ordered reads are eligible to cross the search proxy. Inspect the report even on exit zero. In particular `noSelection` is expected for a pilot.

### Stop and recovery

The experiment runs in the foreground as a repository tool. Ctrl+C stops the owner. The [receipt writer](../tools/RetroDownfall.Arcanum.Metamagic/Receipt.cs) exclusively creates a private directory and syncs its parent before a possible send. An advisory lock excludes concurrent owners. Directory identity fences admissions and publication. The owner writes the content-free report with owner-only permissions, syncs it and atomically renames it. Keep the state path stable. For a read-only inspection, use `inspect --state` without any live options. A completed retry returns the recorded result. A claimed directory without a committed report yields `reconciliationRequired`, even when interruption may have preceded the first send. Reconcile externally before starting any independent run. Never delete and recreate a spent path as a retry.

No resumable prompt, answer, raw proposal, credential or protected checkpoint is stored here. Retain the sanitized report only for the experiment's review period. To erase the local report and any unpublished draft while retaining the spent directory, run the following against that experiment only. Delete separately exported reports under the same retention policy.

```sh
"$MM" erase --state "$out/model"
```

## Native read batching

Command Center shows the Mage’s reply. The Wizard handles the same Session turn through `WizardIntelligenceProvider` for buffered and streaming clients. An eligible, selected `scope:reads` revision can ask the model to send several independent reads in one response. This permission is local to the request. The ordinary graph, older scoped revisions and user prompt stay unchanged.

For example, ``Read line 1 of `src/Version.cs` and line 2 of `src/Release.cs`.`` supplies both ranges up front. The [scope check](../src/RetroDownfall.Arcanum.Core/Intelligence/MetamagicHarness.Reads.cs) recognizes complete lists of two to eight distinct, simple relative filenames in backticks with explicit line numbers or ranges. Conditional reads, inferred targets and ambiguous instructions do not qualify as independent. A recognized conditional pair still needs an authored proposal and a matching receipt. Other requests keep ordinary behavior.

The host sets `ChatOptions.AllowMultipleToolCalls` on a clone for the first provider request only. It leaves out the deferred-action declaration. The original registered tools remain authoritative. Before executing anything, validate the entire reply against outstanding literal paths and ranges, unique call IDs and exact wire arguments. Reject mixed tools, duplicates and unknown members. The actor can choose one read at a time or reorder independent reads. Each accepted call goes through the usual authorization, execution, progress, receipt and Session machinery in provider order. A batch saves a round trip only when the provider actually groups calls. It never earns a callback certificate.

Use `sustain --live --routed` with the [pilot arguments](#sustained-qualification-pilot) and a fresh state directory. The independent-read block compares a strict serial observer, a batch-permitting native control and the selected route. All receive the same request preference. Count refused multi-call replies against the serial control. Compare the routed policy with the permissive control to distinguish a provider’s existing ability to batch from a benefit due to routing. Inspect the physical request option, grouped calls, IDs, persisted results and task grade separately.

## Uncoached conditional reads

The Mage can receive an ordinary request such as ``Read line 1 of `src/A.cs`. If successful, report the value from line 1 of `src/B.cs`.`` The Wizard changes only the model-facing tool declaration. The user supplies no plan syntax, and the host never inserts an answer or the requested paths into an example.

With `prompt:literal`, the current prompt must identify two distinct relative paths and a supported readability condition between them. Both “if it can be read” and “if the read fails” can express the same dependency. An independent list takes the [native batch route](#native-read-batching). If choosing the next action requires interpreting the first result, the actor retains control. The scope check only decides whether to advertise an option.

The root keeps the native schema. A successor takes only `relativePath`, `startLine` and `endLine`. Both paths and inclusive ranges must agree with the current request in order. A failure-first clause must give a terminal response and explicitly switch to success before the second range. Ambiguous or additional conditions stay on the ordinary path. The model still supplies the complete literal action, subject to the usual wire, input, authority and receipt checks. The guarded and retained arms present identical choices. Remove the extension before the next provider request even if the actor abstained. A valid retained proposal exercises authoring without a callback.

Run `sustain --live --conditional` with the same private state and binary arguments as the [pilot](#sustained-qualification-pilot). The baseline arm is the earlier precise, guarded, known-pair policy with history. Compare the ordinary path, that baseline, the new retained control and the new guarded policy. Keep the two fixed wordings together. Score the unsupported listing separately. Do not replace a failure with a newly worded task or count a retained proposal as execution.

### Terminal read failures

The conditional pilot selects `prompt:paired` for the guarded and retained arms. Both receive the same first declaration, with a generic example of the complete prerequisite call. The model supplies both paths, both ranges and its decision. An omitted proposal stays omitted. The earlier `prompt:recovery` revision illustrates only the nested argument and remains replayable. The scope accepts a terminal response either before an explicit success clause or after the second range. The parser retains only the ranges and a flag for the fallback. The user’s requested answer stays in the prompt.

1. Validate the first range even if the model omitted the extension. A direct second read, multiple calls and a provider call ID in the host namespace are refused before execution.
2. Request the usual native observation. Only a fresh, confirmed receipt for the complete first range can allow another tool. Both a deferred action and an actor retry must respect this prerequisite. The ordinary authority checks still apply.
3. On a completed native `NotFound`, the Wizard replaces the generic workspace inspection advice with transient guidance to follow the requested fallback. The actor writes the final response. The guidance includes neither file contents nor a prescribed answer and never changes the persisted tool result.
4. A missing receipt keeps its reconciliation requirement. Stopping cancels the attempt. Steering starts a fresh decision. Without an explicit terminal fallback, ordinary recovery applies.

The `--conditional` comparison schedules 64 primary and 16 unsupported assignments. Each of the four arms receives the same two wordings in both orders. Compare `proposed` on the provider wire, `authored` after host validation, `eligible`, `guardPassed`, `executed`, `confirmed` and `certified`. The historical `abstentions` field counts any offer without execution. Use `actorAbstentions` for an observed offer with no submitted control, no malformed reply and no refusal. A refusal after a verified missing read distinguishes a read, listing, multiple calls or another operation. It records an attempted response and its cost, never a completed effect. The observer rejects early disclosure of private answers or undiscovered filenames. Keep the public fallback in the unchanged user request.

## Sustained qualification pilot

Use the [sustained driver](../tools/RetroDownfall.Arcanum.Metamagic/Search/SustainedCommand.cs) to compare one fixed policy against simpler strategies. The pilot has no signing key and cannot select a revision. Run the synthetic check on either native platform first. It must reject a cheaper candidate that loses every recovery task. Keep the visual suite and the installed control below separate.

```sh
"$MM" sustain --self-test
parent=$(mktemp -d)
state="$parent/study"
"$MM" sustain --live --state "$state" --executable "$APP" \
    --model qwen4:35b --model-digest "$MODEL_DIGEST" > "$parent/summary.json"
```

For live work use the macOS arm64 publish, an installed local model and its full artifact digest. Set `APP` to the verified host binary. Use a private local parent and a new state directory. Keep the plan digest printed before dispatch and the resulting `reportDigest` independently. Read the disposition even after a nonzero exit. Treat an interrupted owner as exposed. Do not replace a failed row or reroll the prompt. Recompute the score offline on either platform using the saved `result` and the independent report digest.

```sh
"$MM" sustain --inspect --state "$state" --report-digest "$REPORT_DIGEST"
```

### Assignment and cost

[Study construction](../tools/RetroDownfall.Arcanum.Metamagic/Search/SustainedStudy.cs) verifies the pinned [pre-tuning policy](../tests/RetroDownfall.Arcanum.Tests/TestData/Contracts/Metamagic.Evaluation.v2.json) and commits the inputs, environment, ordering and ceilings before inference. Each generated family keeps both fixed wordings together. Every strategy sees the same files and prompt in a fresh profile and Session. Reverse strategy order on the second repeat. A generated search, validation or final slot exercises partition checks only. It supplies no private example. Only the independent owner can reserve real splits after merging connected repositories, workspaces, near duplicates and equivalent prompts.

- The primary cold block has 308 assignments. Each of seven families has two wordings, eleven arms and two repeats. [The fixtures](../tools/RetroDownfall.Arcanum.Metamagic/Probes/SustainedCase.cs) trace a C# expression across four sources, follow a conditional dependency, read a large routing table, answer a single read, choose a file from new evidence, stop at a missing manifest and read three independent values in any order. The coding task measures source inspection. It provides no evidence of repository repair.
- A separate 44-assignment negative control requires a directory listing to discover an unknown filename. A further 44 assignments repeat the dependency case with a preloaded model and fresh Sessions. Preloading sends no task content. Record startup, turn latency and the reported model and accelerator bytes separately. Keep cold and warm results separate.
- The 396 assignments cap exposure at 12,976,128 tokens and zero paid external inference. Reserve a complete 22-assignment block before either order runs. Each assignment allows 300 seconds, 32 calls and 32,768 tokens, subject to tighter transport limits. Check the estimated next request with its output allowance before sending and reconcile reported usage afterwards. An estimate cannot guarantee the final charge. Preserve observed partial costs. Budget exhaustion, missing totals or an invariant failure stop further dispatch. Unattempted work stays in the denominator.
- This sample exercises the matrix at bounded cost. Repeats, wording changes and cache blocks do not increase the independent family count. The minimum final population is 1,024 independent families per critical stratum, at least 7,168 total. The owner must justify precision and total cost from pilot variation before search. One family per stratum cannot estimate within-stratum variation. Keep the reference commit and final evidence requirements in the policy intact.

### Reading the result

The ordinary arm runs Wizard from the measured binary with the graph inactive. The graph baseline adds no declaration. Native batching permits multiple independent calls only in the batching family. A fixed guarded sequence applies to a known conditional pair. Both controls fall back to ordinary when inapplicable. The retained arm advertises the original callback without dispatch. Single-use and persistent plans exercise different continuation limits. Context-only uses bounded history. The selector uses fixed ordering with no extra inference. The combined revision uses a precise declaration, known-pair scope, guarded execution and history references. Its matched no-execution control retains the proposal. These are frozen research arms. The deployed comparison still requires the historical reference and a signed finalist.

The [observer](../tools/RetroDownfall.Arcanum.Metamagic/Probes/SustainedProbe.cs) limits replies to fixture operations, checks provider settings and compares physical usage with the host. Grade the answer, observed arguments, ordered results and stored Session independently of reuse. A host-issued call needs a verified callback, matching native receipts, call identities and a gap in physical sends before it counts as certified. Repeated requests and history references alone provide no such evidence.

Read [the score](../tools/RetroDownfall.Arcanum.Metamagic/Search/SustainedScoring.cs) by block, critical stratum and wording. Compare verified, failed, inconclusive and late rows. Include refused replies, malformed proposals, no-plan turns and scope misses. Stage totals count events. Stage rates count distinct turns over all assignments. Inspect unknown counts before interpreting a zero. Compare completion, paired family differences and uncertainty, total and uncached input, output, calls, tokens per assignment and per verified task, repeated declaration bytes and p95. Output tokens per second uses whole turn time including tool work. All physical model sends here use the same actor. Authoring cost covers the entire output of proposal-bearing sends. The fixed comparison spends zero new offline tuning tokens. A conditional break-even estimate excludes earlier development and historical search.

Equal-call context savings are descriptive. A critical loss vetoes an aggregate win. The simplest adequate arm must clear every measured critical group before comparison with the combined policy. A null result means none qualified for that comparison. Even a complete pilot returns `noSelection` and `eligible: false`. Keep the local evidence private. Share aggregate losses, unknowns and scope limits alongside successes. Crucible remains the owner of general task outcomes.

## Qualification and activation

The selected candidate remains inactive for ordinary turns through final evaluation. Atomically reserve the sealed workload for the exact finalist and protocol before the first final dispatch. Only one owner can acquire it. Record exposure durably before sending any task. Concurrent or interrupted attempts cannot reuse an exposed workload as fresh. Apply the frozen paired protocol once. Preserve a failing or inconclusive outcome. Any adaptive retry requires a fresh sealed population. The installer or operator can always select ordinary Wizard for subsequent work.

### Independent final owner

Only the independent benchmark owner calls [`Final.Execute` or `Final.ExecuteV2`](../tools/RetroDownfall.Arcanum.Metamagic/Final.Owner.cs). The owner controls the final task catalogue, protected grader, private signing handle and durable single-use directory. Keep the signing process and expected answers outside the actor's readable workspace. Provision only the public verification key on the operator host. This protocol supports isolated, content-free qualification fixtures. Do not feed customer transcripts, credentials or protected workspace text into an experiment.

1. Read the authenticated [host contract](Arcanum.API.md#metamagic-qualification-and-selection) and freeze it as the runtime binding before search. Use the exact lowercase model artifact digest, the digest of the canonical eligible workspace root, and the lowercase `PromptCachePlanner` fingerprint of the single ordinary `read_file` declaration before projection. Reject a missing, changed or ambiguous declaration. The full catalog still determines model cost and prompt cache identity. The lease digest covers UTF-8 provider name, endpoint, resolved model, runtime ID and runtime version separated by newlines. A missing observation leaves the turn on ordinary Wizard.
2. Pass an independently retained offline search receipt, frozen search specification, immediate parent and original public catalogue. Reconstruct its commitments from the private final catalogue. Recompile the ordered lineage and match the canonical patch and exact revision. Reject an unselected pilot, changed graph, overlapping family or stale environment.
3. Use a new private directory for the owner claim. Supply a `sign` callback that produces a P-256 ECDSA signature over SHA-256 in DER sequence format and a `publish` callback that requires a successful authenticated response. Post the exact payload and detached signature for each stage. A reserve claims the workload, exposure records that the final set can no longer be treated as fresh, and completion seals the result. Await both acknowledgement and ownership before any actor call. An interrupted exposure requires reconciliation.
4. A trusted `observe` adapter returns all paired assignments, invariant outcomes, independently observed facts and grading cost. The task agent receives only its authorized inputs. Compare exact markers, ordered reads and source revisions. A process check requires completed execution, correct exit, all required tests, no failures or skipped cases and the independent check. Verify transport accounting for every assigned row. Missing evidence cannot count as a pass.
5. Store the signed measurement and the digest-bound compressed report in the encrypted Grimoire. A failure or inconclusive decision cannot activate. At most 64 qualifications can be retained at once. Revoke unused records to release capacity. Selection requires the [operator command](Arcanum.Command.Reference.md#arcanum-metamagic). A different selection changes future admissions. Revocation invalidates the pinned evidence itself.

For an **installed selection and execution test** on macOS arm64, run the following against an isolated publish. A disposable signer and scripted provider exercise real admission, negotiation, tool execution and settlement. The published host runs without a qualification override. It observes the ordinary read schema fingerprint before provider projection only in the isolated Testing profile with in-memory credentials and a grader key. Compare selected and actual revision on each turn. Confirm an eligible read from fresh and bound Sessions, replay the bound turn under its original key without a new effect and exercise concurrent eligible and out-of-scope turns. Require ordinary fallback on drift and degraded service, rollback to the prior revision, and retirement on revocation during a pending action. End on ordinary Wizard.

Read the physical request ceiling, cold host startup and warm CLI status timings independently. This control does not run a model or establish credential recovery across a process restart. Its synthetic signatures exercise the publication path. Its confirmed native effects do not count as live certificates.

```bash
"$MM" operator --executable /absolute/path/to/arcanum
```

### Evidence binding

Metamagic owns the minimum protected record needed to qualify, activate and roll back the exact graph. Its inputs are the frozen finalist and lineage, the independently versioned host-owned graders and paired report, and existing provider accounting. Qualification must work on an installation with the general Crucible runtime and outcome ledger absent.

| Binding | Evidence the host must verify |
| --- | --- |
| Executable candidate | Canonical graph digest, parent and patch identities, supported schema, guard and strategy versions |
| Evaluation | Sealed workload, protocol, independent fixture and grader revisions, paired membership, hard invariant outcomes and measured differences |
| Task observation | Run, attempt, arm and workspace revision, expected and observed facts, terminal disposition and completeness |
| Execution scope | Host build, tool contracts, provider and model settings, applicable policy and environment identities |
| Accounting | Exact transport observations and accounting references, with reported, estimated and unavailable measures distinguished |
| Decision | Qualification identity, decision rule version, result, reason, validity and revocation state |

The host checks each expected marker and the actual read sequence. For a process-backed check, require the expected exit, completed process, complete decisive evidence and matching workspace, harness and environment. A workspace build controlled by the candidate cannot independently qualify it. Reject swapped outcomes, mutable grader assets, unavailable evidence or an incomplete join. Protect the record and its supporting evidence from candidate writes. Publish the decision only once the exact evidence is durable and readable.

Keep the **checked workspace revision**, **independent acceptance revision** and **graph revision** distinct. This preserves the identities needed to assess later reuse with the [Crucible contracts](../src/RetroDownfall.Arcanum.Core/Crucible/CrucibleContracts.cs). A marker comparison has its own observation type. Never fabricate a process exit to fit a different evidence contract. Reuse the existing accounting owner and keep general work adjudication outside Metamagic.

### Operator contract

Expose authenticated inspection, selection of the [built-in local graph](#local-guarded-reads), activation of an exact qualified revision, rollback to an eligible revision and selection of ordinary behavior. Report the effective revision, generation and reason. Store one authoritative selection. For independently qualified candidates, retain the following additional requirements.

1. Revalidate the sealed bytes, evidence, acceptance and compatibility against the current installation. Bind the expected generation, intended target and command identity. Reject stale writers. An exact retry returns the recorded disposition.
2. Commit the selection and its durable evidence reference atomically under the current generation. A crash exposes either the complete old selection or the complete new selection. A qualification check followed by an unrelated pointer write would leave a race.
3. Pin the selected revision and generation when the host admits Work. Wizard resolves the actual provider lease later. Check compatibility against that lease, model, adapter, policy and filtered tool set before projecting any extension on each attempt. Discard pending decisions on provider fallback or a no-tools restart. Never reselect a newer revision during that Work. Rollback from a signed revision affects subsequent work. Revalidate live rights at each dispatch. Revocation or invalid evidence suppresses pending decisions even on a pinned turn.
4. On drift, revocation, restore or missing evidence refuse the affected selection. When safe, use ordinary Wizard for new work and expose the reason. A restored snapshot grants no right to resume an old action. Reconcile uncertain existing effects under their original owners.

Follow the [API envelope](Arcanum.API.md#81-wire-contract-the-apiresponset-envelope) and [CLI output contract](Arcanum.Command.Reference.md#output-and-exit-behavior). Register native payloads in `ArcanumJsonContext`. Keep CLI handlers server-backed and thin. If configuration changes, use mutable binding properties and update Compendium validation and upgrade behavior. Publish exact operator syntax in the owning references when implemented.

### Storage and privacy

Keep live EDGs and unresolved literal actions in memory. A durable observation confers no replay rights. Persist only the evidence and qualified artifacts required by the owning feature, with immutable source lineage, least applicable authority and inherited sensitivity. Exclude raw content, credentials, paths, private reasoning and guessable argument digests from supplemental telemetry. Keep any required correlation in authorized protected storage.

Use admitted SQLCipher connections and transactions, parameterized direct SQL for authored queries and set mutations, and [fingerprinted schema transitions](Arcanum.DESIGN.md#545-schema-installation-serialization-and-crash-consistency). Cover fresh installation, upgrades, corrupted or unavailable evidence, backup, restore, owner deletion, retention, protected purge and factory reset from the first retained derivative. Apply [OATH sensitivity and disclosure](Arcanum.OATH.md#12-sensitivity-and-protected-derivatives) to proposal inputs, artifacts and reports.

## Verification guide

Use deterministic barriers at guard selection, last admission, handoff, result commit and publication. Reverse each race so both legal winners are exercised without sleeps. A test that asserts only a final string will miss duplicate effects.

| Failure to inject | Required observation | Existing test or owner |
| --- | --- | --- |
| Stop during preparation, steering between reads | No new action after Stop, one consumed correction on eligible work, stale EDG retired | [Work steering](../tests/RetroDownfall.Arcanum.Tests/Api/InferenceWorkSteeringTests.cs) |
| Concurrent duplicate, lost tool acknowledgement | One dispatch ticket, proven replay or explicit reconciliation | [Invocation recovery](../tests/RetroDownfall.Arcanum.Tests/Intelligence/ToolInvocationRecoveryTests.cs) |
| Disconnect after reply commit | Original keyed outcome without new effects | [Disconnect and idempotency](../tests/RetroDownfall.Arcanum.Tests/Intelligence/TurnDisconnectAndIdempotencyCharacterizationTests.cs) |
| Repeated evidence with new node IDs or after eviction | Existing no-progress decision and one permitted reacquisition | [Progress detector](../tests/RetroDownfall.Arcanum.Tests/Intelligence/ToolLoopProgressDetectorTests.cs) |
| SDK retry, partial usage or missing usage | All actual sends observable and accounting preserved | [SDK retry](../tests/RetroDownfall.Arcanum.Tests/Intelligence/PromptCacheSdkRetryTests.cs) |
| Build reports success but target changes | No guarded test launch | [Workspace checks](../tests/RetroDownfall.Arcanum.Tests/Mcp/WorkspaceCheckToolTests.cs) |
| Lease loss or partial evaluation publication | No duplicated paid work or partial activation | [Evaluation recovery](../tests/RetroDownfall.Arcanum.Tests/ProvingGrounds/MemoryEvaluationCrashRecoveryTests.cs) |
| Changed candidate or grader | Binding refused, previous valid selection or ordinary path | [Crucible contracts](../tests/RetroDownfall.Arcanum.Tests/Crucible/CrucibleContractTests.cs) |

Run from the repository root on a supported host. Start with the existing continuation and recovery tests. Add the failing behavioral regression through the normal entry points before changing execution.

```sh
dotnet test tests/RetroDownfall.Arcanum.Tests/RetroDownfall.Arcanum.Tests.csproj --filter "FullyQualifiedName~ToolContinuation_preserves_each_round|FullyQualifiedName~ToolInvocationRecoveryTests"
```

Use the [repository verification commands](../AGENTS.md#build-test-verify) for the runtime suite, coverage, IL/AOT and native publish gates. A managed fixture establishes host behavior. Verify installed behavior on the exact Native AOT binary and claimed platform. Record live model evidence separately from scripted traffic. Preserve sanitized test names, build identity, environment, attempted cases and measured results outside the maintained design.

## Contract references

- [Arcanum design](Arcanum.DESIGN.md#107-end-to-end-turn-lifecycle-and-chat-loop) owns the running architecture, persistence and tests. [Chat loop](Arcanum.CHAT-LOOP.md) specifies message and attachment ordering.
- [Native work control](Arcanum.API.md#native-inference-work-control) and [Session evidence](Arcanum.API.md#818-session-api) own the wire contract. [Command Reference](Arcanum.Command.Reference.md#arcanum-run) owns operator syntax. [Compendium](Compendium.README.md) owns configuration.
- [HarnessMinusMinus](https://arxiv.org/abs/2610.32813v3) describes Guarded Decision Reuse, Certified Callback Substitution and offline improvement. The [reference implementation](https://github.com/microsoft/HarnessMinusMinus) provides the research context for the design.
