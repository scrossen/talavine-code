# Talavine Code

[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Release](https://img.shields.io/github/v/release/scrossen/talavine-code?include_prereleases)](https://github.com/scrossen/talavine-code/releases)
[![Stars](https://img.shields.io/github/stars/scrossen/talavine-code?style=social)](https://github.com/scrossen/talavine-code/stargazers)

**Run one prompt on two LLMs side by side in sync—watch both models read your repo, call tools, and stream answers at the same time.** Have models peer-review each other with a judge, automate repetitive repo steps at **0 tokens** with plain-English Actions, and if a model refuses, continue the remaining work on another model you configured.

Talavine Code is a desktop and terminal coding harness. It edits files, runs commands, tracks live file changes, and keeps the conversation. You bring the models: a signed-in coding CLI, your own API key, or a local Ollama model. The MIT-licensed source in this repository is the harness, not a hosted model.

![Talavine Code running one prompt on two LLMs side by side in sync](docs/demo.gif)

**[Windows 1.0.3](#windows)** · **[macOS](#macos)** · **[Linux](#linux)** · [Why Talavine Code](#why-talavine-code) · [Side-by-side](#side-by-side-comparison) · [Actions](#actions-0-token-automation) · [Source build](#build-from-source) · [Security](SECURITY.md) · [Contributing](CONTRIBUTING.md)

## Why Talavine Code

| Capability | Typical single-vendor agent | Talavine Code |
| --- | --- | --- |
| **Models & CLIs** | Locked to one vendor or API | Mix **Claude Code, Codex, Gemini / Antigravity CLI, Grok Build**, API keys, and local **Ollama** in one session |
| **Compare models live** | Copy-paste between separate tabs or terminals | **Side-by-side split** runs one prompt on 2 models in sync—or A/B tests Context Engine ON vs. OFF—with timing, tool, and token deltas |
| **Audit diffs with another model** | Same model grades its own work | Built-in **Changes** panel lets you pick a *different* model to review local diffs, plus `/compare --judge` peer critique |
| **Repeatable repo tasks** | Pay tokens every turn to re-run build, test, or merge steps | **Actions** turn plain-English requests into pinned shell/C# workflows that run at **0 tokens** |
| **Secrets & credentials** | Env vars or pasted tokens exposed in prompts and logs | **Secret-blind vault (`{{secret:name}}`)**: raw values never enter the model context and are scrubbed from tool output |
| **When a model refuses** | Turn stalls or aborts | **Automatic hand-off** continues on your next configured lane (and steps `auto` permissions up to `ask-risky` on reduced-refusal fallbacks) |

## Install

You need a model before the app can do anything. An installer does not include an API key. Project build tools (Git, a language SDK, and so on) are still whatever the repository you open requires.

### Windows

The current desktop preview is **1.0.3**, Windows x64. The installer includes its .NET runtime.

1. Download [TalavineCode-Setup-x64-1.0.3.exe](https://github.com/scrossen/talavine-code/releases/download/v1.0.3/TalavineCode-Setup-x64-1.0.3.exe) from the [v1.0.3 release](https://github.com/scrossen/talavine-code/releases/tag/v1.0.3).
2. Check `SHA256SUMS.txt` on that release against the file you downloaded.
3. Run the installer. It is signed by SwarmMarshal LLC.

There is no Windows ARM64 installer in the public releases.

### macOS

Apple Silicon, macOS 14 or later. There is no Intel build.

The current disk image is **1.0.1**. Windows is already on 1.0.3. They are built separately, and a Mac build at 1.0.3 has not been published. The file on the site still uses the old product name. The packager in this repository now writes `TalavineCode-macos-arm64-<version>.dmg` for the next publish. See [Release names](#release-names).

1. Download [SwarmCode-macos-arm64-1.0.1.dmg](https://talavine.com/downloads/SwarmCode-macos-arm64-1.0.1.dmg).
2. The [Mac release feed](https://talavine.com/downloads/SwarmCode-latest.json) lists the SHA-256 for that image. Check it before you open the image.
3. Open the disk image and drag **Talavine Code** into Applications.
4. Open **Talavine Code** from Applications. The first launch is notarized; if macOS still asks, choose Open.
5. Updates are checked at startup. You can also use **Check for Updates** in the app menu.

### Linux

There is no Linux desktop installer. Build the terminal harness:

```sh
git clone https://github.com/scrossen/talavine-code
cd talavine-code
# SDK pinned in global.json. This tree uses the .NET 11 SDK pinned in global.json.
dotnet run --project SwarmCode -- --help
```

The same commands are the source build on Windows and macOS. See [Build from source](#build-from-source).

## Quickstart

Open a repository you trust. In the desktop app, pick a configured model. In the terminal:

```sh
dotnet run --project SwarmCode -- --repo /path/to/your/repository
```

Inside the terminal, `/help` lists commands. `/install` and `/login` help install or sign in to subscription CLIs. `/key openai` stores an API key without putting it in shell history. `/lanes` lists routes after a restart, because API lanes are discovered at startup. `/lane <name>` selects one.

Try a reading task before you let it edit anything:

```text
Read the README and tell me how this project says to run its tests. Point to the files behind your answer. If the README does not explain the test setup, say so. Do not change files, run tests, or install anything.
```

Check the files it names. A test command in an answer is not a test result.

## Side-by-side comparison

The desktop app runs one prompt across **two live split panes at the same time** so you can compare models—or test your context settings—without switching tabs or guessing.

- **Model vs. Model:** Sends the same prompt with identical settings to two configured routes concurrently. Both panes can inspect your workspace and stream answers, tool-call activity, elapsed timers, reported tokens, and context source counts in sync.
- **Context Engine test (ON vs. OFF):** Runs the same model in both panes—Left with the Context Engine **ON**, Right with it **OFF**—so you can see whether workspace context saved tool calls, tokens, or time on your actual repo.
- **Saved results & Markdown export:** Finished comparisons save an inline card in your session transcript. Click it to open the full **Side-by-side results & statistics** table (elapsed time, tools, reported tokens, context sources, word counts, and deltas) or copy a clean Markdown report.
- **Continue with Left, Right, or Combine best of both:** Once both panes finish—or from any saved comparison card—click **Continue with Left**, **Continue with Right**, or **Combine best of both** to carry the winning analysis (or a synthesis of both) straight into your active coding session.

Start one in three ways in the desktop app:

1. Click **Side by side** in the session composer toolbar.
2. Run a slash command:
   ```text
   /versus claude vs codex: Trace why retrying a failed webhook can double-charge an invoice, and propose the minimal fix.
   /context-engine-test Explain how repository permissions are bound to a turn.
   ```
3. Ask in plain English directly in chat (for example, `side by side comparison between gemini-cli and codex on this prompt: ...` or `compare with and without the context engine: ...`).

### Peer review with a judge

To have multiple models answer a question, critique each other's proposals, and let a separate judge settle disagreements (available in desktop and terminal):

```text
/compare --models openai,anthropic,gemini --judge openai Propose three ways to add offline sync. Compare failure recovery and implementation effort.
```

`/review` is an alias. Neither side-by-side nor `/compare` applies competing file patches automatically. You still review changes and run your tests. Provider calls are billed by those providers.

## Actions (0-token automation)

**Actions** turn repeatable repo tasks—building, testing, launching an app, merging a branch, or running a custom C# script—into deterministic buttons and `/<id>` slash commands that run at **0 tokens** by default.

![Build a Talavine Code Action in plain English and run it at 0 tokens](docs/actions-demo.gif)

- **Build or edit in plain English:** Open **Actions** in the sidebar (or ask in chat) to generate or update an action. Steps can run shell pipelines or compiled C# scripts (`RoslynScriptHost`, with automatic secret redaction) and can optionally call a model via `ctx.AskAiAsync(...)` only when a step needs AI.
- **Global and project scopes:** Global actions live in your profile across every repository. Project actions live in `<repo>/.swarmcode/actions/` so teammates can share them; repository actions require your SHA-256 content approval before running, while your personal UI pin choices stay local and never dirty Git.
- **Pin where you work:** Pin actions to the left sidebar, the workspace rail, or the end-of-results bar (the built-in **Build / Run / Test** action appears automatically after turns with file changes).

## Context, diff review, and secret-blind credentials

- **Unified Context Engine:** Pulls live-refreshed workspace Markdown docs, installed skills, saved chats for the repo, and workspace files concurrently inside a bounded wire-token ceiling (default 2,000 tokens), revalidating file hashes against live disk bytes before sending. Toggle or tune it in **Settings → Memory**, and A/B test it on any prompt in your own repo with `/context-engine-test`.
- **Pre-send Context Inspector:** Inspect, toggle, or omit exact files and context sources in the composer *before* sending a prompt.
- **Cross-model diff review & conflict-aware undo:** Review working-tree changes in the **Changes** panel, ask another model route to audit the diff, or roll back a turn safely with `/undo`.
- **Secret-blind credential vault (`{{secret:name}}`):** Store API keys, tokens, and logins in `<data>/secrets.db` (AES-GCM encrypted and wrapped by Windows DPAPI or macOS Keychain), or import a Chrome, Edge, Firefox, Bitwarden, 1Password, or LastPass CSV with `/import-passwords`. Accidental secrets pasted into chat are moved to the vault before any model sees them. Models only see credential names and write `{{secret:name}}`; raw values are injected at tool execution and scrubbed from stdout/stderr.

### Context Engine: measured ON vs. OFF results

To verify whether automatic context retrieval actually improves accuracy, freshness, and cost in a long session, we ran a live paired stress gauntlet (**Codex CLI `gpt-5.6-luna`**, 3 paired runs = **15 turns OFF vs. 15 turns ON**) on a **4,982-file CPython checkout** seeded with 50 Markdown decoys, a 10-turn (45 KB) resumed conversation, two same-size/same-timestamp file edits, a file deletion/relocation, and a strict `Lib/difflib.py` code trace:

| Metric | Context Engine OFF | Context Engine ON |
| --- | ---: | ---: |
| Fully correct handoffs | 10/12 (83%) | **12/12 (100%)** |
| Fresh revision after edits & relocation | 7/9 (78%) | **9/9 (100%)** |
| Stale prior revision returned | 2/9 | **0/9 (0%)** |
| Individual handoff checks | 55/60 (92%) | **60/60 (100%)** |
| Fully correct `difflib` code traces | 1/3 | **3/3 (100%)** |
| Total oracle checks (all 15 turns) | 69/78 (88%) | **78/78 (100%)** |
| Median handoff wall time | 38.94 s | **27.63 s (−29%)** |
| p95 handoff wall time | 77.91 s | **55.20 s (−29%)** |
| Mean reported tokens / handoff | 217,757 | **117,177 (−46.2%)** |
| Mean reported tokens / code trace | 208,760 | **143,893 (−31.1%)** |
| Mean tool calls / handoff | 6.67 | **5.08 (−24%)** |

**Why adding context up front cuts tokens by 46% instead of increasing them:**

- **Fewer search round-trips:** Without the Context Engine, the model spends extra search and file-read turns rediscovering docs, skills, and prior chat decisions—and every extra round-trip resends the full conversation history as input tokens. Delivering a bounded, hash-revalidated context pack at turn start cut tool calls by 24%, median and p95 latency by 29%, and reported tokens by 46.2% on handoffs (and 31.1% on code traces).
- **Zero stale answers after live edits (`0/9` vs. `2/9`):** Before each turn, the engine revalidates file-backed source hashes against live disk bytes—even when an edit preserves file size and timestamp—and emits turn-boundary update notices so changed or deleted files are never answered from stale chat memory.
- **Cohesive retrieval under decoy pressure:** Relevant skills (with YAML frontmatter preserved) and prior session decisions stay intact even with 50 competing decoy documents in the repo.

*Scope note:* These results come from a controlled CPython stress suite on one model route, not a universal coding benchmark. Run `/context-engine-test <prompt>` in Talavine Code to measure Context Engine ON vs. OFF side by side on your own repository and model.

## Providers and models

Routes are called lanes. A lane is a provider plus a model.

| How you bring it | What works |
| --- | --- |
| Installed coding CLI | **Claude Code**, **Codex**, **Gemini / Antigravity CLI**, and **Grok Build CLI**, when the executable is actually launchable. All four run as native agents with resumable sessions and read-only plan mode, and can also drive Talavine Code's own tools (`*-tools`). Use `/install` or `/login` in the terminal (or desktop Setup) to get started. |
| Your API key | OpenAI, Anthropic, Gemini, OpenRouter, DeepSeek, Grok, and Venice. `/key <provider>` stores the key. Hugging Face is accepted as a key provider. Brave is the web-search key. |
| Local | Ollama. Installed models that support tools join the same hand-off list. Inference stays on your machine. A cloud model or a connected tool can still send data off the machine. |

Subscriptions, API charges, and terms stay with each provider. Talavine Code does not resell model access.

Pin a provider and model if you want it again. Optional automatic selection can pick a configured lane for the first prompt and reconsider after a failure. `/auto` asks for a fresh automatic choice. You can always pick the lane yourself.

## When a model refuses

If hand-off is on (the default), a lane that refuses, stalls, or is unreachable does not end the task. The harness continues the same conversation on another lane. Completed tool calls stay in the transcript. The next model is told to build on them, not to redo them.

After a refusal, the harness tries eligible ordinary alternatives before dedicated decline fallbacks. Those fallbacks include:

- an installed Ollama model whose name, tags, or your own classification say **abliterated** or **uncensored**, when local refusal fallback is enabled
- Venice's configured decline-fallback model (the default id is `venice-uncensored-1-2`) when a Venice key is set

Those labels mean the publisher says the model refuses less often. They are not a review of the weights, and they are not a claim that the file you pulled is the file the publisher described. You choose whether fallback is on, and you can turn a specific installed model off for declines.

Hand-off does not override a deny rule. It does not switch models when you pinned the selection.

### Security note

Abliterated and uncensored checkpoints have been a live security topic: a model that refuses less can still be wrong, hostile, or simply not the artifact you think you downloaded. A weight file is a supply-chain object. Verify the digest of anything you run locally, and do not point one of these models at credentials, production hosts, or a repository you cannot throw away.

The default permission mode is `auto`. In that mode a user-requested turn runs shell commands without asking. **When a turn hands off onto an abliterated or uncensored model, the rest of that turn asks before shell commands and other risky actions** (code execution, external sends, destructive tools, git commit and push, browser and desktop control). File edits still proceed. The mode you saved is restored if the task moves on to an ordinary model. Starting the turn on a reduced-refusal model you chose yourself does not change your mode.

Deny rules still block. An allow rule you already saved can still skip a prompt, the same way it does in `ask-risky`. Native coding CLIs cannot show those prompts, so they are not used as the reduced-refusal fallback. A working directory is not an operating-system sandbox. Details are in [SECURITY.md](SECURITY.md).

Permission modes, for the whole session:

| Mode | Behavior |
| --- | --- |
| `auto` (default) | The request's tools run without a prompt, until a reduced-refusal hand-off raises the floor. |
| `ask-risky` | Reads and local edits run. Shell, code execution, external sends, destructive actions, git commit/push, and browser or desktop control ask first. |
| `ask` | Every side effect asks first. |

Terminal: `--permission-mode ask-risky`, or `/mode ask-risky`. One-shot `-p` and `--yes` answer prompts as yes. Do not combine that with a reduced-refusal fallback on a repository you care about.

## Build from source

Install Git and the .NET SDK selected by this checkout's [`global.json`](global.json).
The CLI solution does not require MAUI workloads. Start from a local clone:

```sh
git clone https://github.com/scrossen/talavine-code.git
cd talavine-code
dotnet --version
dotnet restore TalavineCode.Cli.slnx
dotnet build TalavineCode.Cli.slnx --no-restore
dotnet run --project SwarmCode -- --help
dotnet run --project SwarmCode -- --list-lanes
```

Tests:

```sh
dotnet test SwarmCode.Tests/SwarmCode.Tests.csproj --no-restore
dotnet test SwarmCode.Hosting.Tests/SwarmCode.Hosting.Tests.csproj --no-restore
dotnet test SwarmCode.App.Tests/SwarmCode.App.Tests.csproj --no-restore
dotnet test SwarmCore/SwarmCore.Coding.Tests/SwarmCore.Coding.Tests.csproj --no-restore
```

The desktop solution is `TalavineCode.slnx`. Windows needs Visual Studio, MSBuild, the Windows SDK, and the matching .NET MAUI workload. macOS needs Apple Silicon, the .NET macOS workload, Xcode 27, and your own signing identity. See [docs/building.md](docs/building.md).

### Release names

Mac disk images built by `SwarmCode.App/Installer/macOS/build-release.sh` are named `TalavineCode-macos-arm64-<version>.dmg`. Pass `VERSION=x.y.z`. Use the same number the Windows installer uses: `TalavineCode-Setup-x64-<version>.exe`.

Windows installers are packaged outside this repository and attached to the GitHub releases above. This repository's CI builds and tests the CLI. It does not publish releases.

## What else is in the box

The product page has the longer tour and screenshots: [talavine.com/talavine-code](https://talavine.com/talavine-code). In short, the harness can also track live file activity during turns, keep personal and repository memory, store credentials in the OS keystore, drive a connected Chrome or a native app, fork a conversation, run persistent `/goal` jobs and scheduled work, and (in a Debug source build) queue developer fixes in separate git worktrees. The public Release installer does not turn that repair loop on.

Related products ([SwarmSpan](https://talavine.com/swarmspan?utm_source=github&utm_medium=oss&utm_campaign=talavine_code_readme), [Talavine](https://talavine.com/download?utm_source=github&utm_medium=oss&utm_campaign=talavine_code_readme), [Talavine CRM](https://talavine.com/products/crm?utm_source=github&utm_medium=oss&utm_campaign=talavine_code_readme)) are separate installs and are not in this repository. Talavine Code works 100% standalone without them.

### Optional companion bridges

When you want coding sessions to pull real project context or build across multiple computers without manual copy-paste, open **Settings → Connected Apps** inside Talavine Code:

- **Local inbox, PDF specs & call notes ([Talavine Desktop](https://talavine.com/download?utm_source=github&utm_medium=oss&utm_campaign=talavine_code_readme)):** Connect a running Talavine hub over local MCP in one click (`talavine` read-only scopes by default) so sessions can inspect Matter dossiers (`talavine://matter/...`) and email threads while keeping personal mail walled off.
- **Mac + Windows LAN clipboard, file handoff & `/peers` builds ([SwarmSpan](https://talavine.com/swarmspan?utm_source=github&utm_medium=oss&utm_campaign=talavine_code_readme)):** Pair your own Windows PCs and direct-download Macs ($29 one-time website license, Mac App Store edition separate; or bundled with Talavine Desktop in the $99/yr [Builder Pack](https://talavine.com/pricing?utm_source=github&utm_medium=oss&utm_campaign=talavine_code_readme#builder-pack)) so Talavine Code's `/peers` view can dispatch Mac DMG and Windows x64/ARM64 builds directly over your LAN.
- **Customer tickets & portable CRM add-ons ([Talavine CRM](https://talavine.com/products/crm?utm_source=github&utm_medium=oss&utm_campaign=talavine_code_readme)):** Sign in to your CRM workspace over OAuth 2.1 MCP (`crm`) to inspect permitted support tickets (`crm:ticket:...`) or author portable JSON custom tables and actions with Extension SDK v1. Your CRM stays in its own hosted workspace, separate from your local Talavine Desktop profile.
- **See how all four connect:** [talavine.com/products/together](https://talavine.com/products/together?utm_source=github&utm_medium=oss&utm_campaign=talavine_code_readme)

The executable is still `swarmcode`. Configuration directories, `SWARMCODE_*` variables, and existing local data paths keep the old name so upgrades keep working. The product name is Talavine Code.

## Contributing and license

See [CONTRIBUTING.md](CONTRIBUTING.md). Talavine-owned code is [MIT](LICENSE). Third-party files keep their own licenses: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). The MIT license does not grant the Talavine name or logo.

Created by [Scott Crossen](https://github.com/scrossen). For consulting, [talavine.com/support](https://talavine.com/support).
