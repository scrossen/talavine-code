# Contributing

Bug reports, documentation improvements, tests, and focused fixes are welcome.
For a substantial change, open an issue and describe the problem and the approach
before writing the code. Maintainers decide which changes to accept.

## What to include in a report

Use the bug or feature template. Include the operating system, the Talavine Code
version or commit, and the .NET SDK version for a source build. Give reproduction
steps, expected behavior, and actual behavior. Use a synthetic repository and
redact logs. Never attach API keys, password exports, personal messages, private
repositories, or live profiles.

Security issues go through private vulnerability reporting, not a public issue.
See [SECURITY.md](SECURITY.md).

## Build and test

Install the SDK in `global.json` (currently a .NET 11 release candidate) and Git.
The CLI solution does not need a MAUI workload.

```sh
dotnet restore TalavineCode.Cli.slnx
dotnet build TalavineCode.Cli.slnx --no-restore
dotnet test SwarmCode.Tests/SwarmCode.Tests.csproj --no-restore
dotnet test SwarmCode.Hosting.Tests/SwarmCode.Hosting.Tests.csproj --no-restore
dotnet test SwarmCode.App.Tests/SwarmCode.App.Tests.csproj --no-restore
dotnet test SwarmCore/SwarmCore.Coding.Tests/SwarmCore.Coding.Tests.csproj --no-restore
```

Run the test projects your change can affect. The CI workflow in
`.github/workflows/ci.yml` lists the suites that run on every pull request.
Tests that need a live provider, a personal browser, or a native Mac facility
are opt-in. A green CLI build is not proof that the desktop installer works.

Desktop builds are described in [docs/building.md](docs/building.md). Windows
needs Visual Studio and the MAUI Windows workload. macOS needs Apple Silicon,
Xcode, and your own signing identity. Do not commit profiles, certificates, or
local settings.

## Where code goes

Keep reusable behavior in the SwarmCore library that owns it. Hosts
(`SwarmCode`, `SwarmCode.Hosting`, `SwarmCode.App`) own persistence, credentials,
policy adapters, and UI. Do not add a dependency on a private product. Keep
provider support structural. Do not add a branch that exists for one customer.

Permission changes belong in `CodingPermissionPolicy`. A hand-off onto an
abliterated or uncensored model must keep the shell-approval floor. Do not
weaken that path to make a test or a demo quieter.

## Pull requests

Keep a pull request to one problem. Describe what changed and how you tested it.
New behavior needs a test next to the existing suite for that area. Do not
reformat unrelated files.

Contributions must be yours to submit. Unless explicitly agreed otherwise,
contributions to Talavine-owned code are under this repository's MIT license.
Retain upstream attribution and license notices for third-party material.

## How this repository is published

Maintainers publish committed-source updates through an explicit file allowlist,
secret scanning, builds, and tests. Shared SwarmCore source is included here so
building Talavine Code does not require access to another repository. Public
contributions are integrated upstream before export. Synchronization stops when
the public branch has changes that need reconciliation.

Public discussions are for reproducible bugs and development. Do not assume a
response deadline or an ongoing support obligation. Private integrations and
support arrangements can be discussed through the Talavine website.
