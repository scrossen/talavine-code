# Talavine Code

[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Release](https://img.shields.io/github/v/release/scrossen/talavine-code?include_prereleases)](https://github.com/scrossen/talavine-code/releases)
[![Stars](https://img.shields.io/github/stars/scrossen/talavine-code?style=social)](https://github.com/scrossen/talavine-code/stargazers)

Talavine Code runs several LLMs on the same coding task, has them compete and review each other, and if one refuses, continues the remaining work on another model you configured.

It is a desktop and terminal harness. It edits files, runs commands, and keeps the conversation. You bring the models: a signed-in coding CLI, your own API key, or a local model. The MIT-licensed source in this repository is the harness, not a hosted model.

<!-- TODO(show-hn): add a short demo GIF at docs/demo.gif before the Show HN.
     Show two models answering one prompt, a review, and a refusal handing the rest of the task to another model.
     Then replace this comment with:
     ![Talavine Code: models compare a design, then a refusal hands the rest of the task off](docs/demo.gif)
-->

**[Windows 1.0.3](#windows)** · **[macOS](#macos)** · **[Linux](#linux)** · [Source build](#build-from-source) · [Security](SECURITY.md) · [Contributing](CONTRIBUTING.md)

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

Inside the terminal, `/help` lists commands. `/key openai` asks for a key without putting it in shell history. `/lanes` lists routes after a restart, because API lanes are discovered at startup. `/lane <name>` selects one.

Try a reading task before you let it edit anything:

```text
Read the README and tell me how this project says to run its tests. Point to the files behind your answer. If the README does not explain the test setup, say so. Do not change files, run tests, or install anything.
```

Check the files it names. A test command in an answer is not a test result.

To make several API models answer the same question and review each other:

```text
/compare --models openai,anthropic,gemini --judge openai Propose three ways to add offline sync. Compare failure recovery and implementation effort.
```

`/review` is an alias. `--judge` makes the models review one another's proposals. A separate judge settles a remaining disagreement. Comparison does not apply several competing patches. You still run your tests. Provider calls are billed by those providers.

## Providers and models

Routes are called lanes. A lane is a provider plus a model.

| How you bring it | What works |
| --- | --- |
| Installed coding CLI | Claude Code, Codex, and Gemini CLI, when the executable is actually launchable. Each can run as a native agent with its own tools. Claude Code and Codex can also run through Talavine Code's tools. |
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

Windows installers are packaged outside this repository and attached to the GitHub releases above. This repository's CI builds and tests the CLI. It does not publish releases. The Mac feed currently live at `talavine.com` still expects the old `SwarmCode-macos-arm64-` filename, so the next Mac publish has to update that check together with the new name.

## What else is in the box

The product page has the longer tour and screenshots: [talavine.com/talavine-code](https://talavine.com/talavine-code). In short, the harness can also keep personal and repository memory, store credentials in the OS keystore, drive a connected Chrome or a native app, fork a conversation, run scheduled work, and (in a Debug source build) queue developer fixes in separate git worktrees. The public Release installer does not turn that repair loop on.

Related products ([SwarmSpan](https://talavine.com/swarmspan), [Talavine](https://talavine.com), [Talavine CRM](https://talavine.com/products/crm)) are separate installs. They are not in this repository. The optional peer bridge needs a paired SwarmSpan host. Talavine Code works without it.

The executable is still `swarmcode`. Configuration directories, `SWARMCODE_*` variables, and existing local data paths keep the old name so upgrades keep working. The product name is Talavine Code.

## Contributing and license

See [CONTRIBUTING.md](CONTRIBUTING.md). Talavine-owned code is [MIT](LICENSE). Third-party files keep their own licenses: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). The MIT license does not grant the Talavine name or logo.

Created by [Scott Crossen](https://github.com/scrossen). For consulting, [talavine.com/support](https://talavine.com/support).
