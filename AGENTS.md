# AGENTS.md

Octopus is an open-source Agentic Development Environment: a cross-platform desktop workbench (terminals, 62 built-in coding agents, files, Git worktrees, sandboxes, SSH, remote devices) plus a phone companion, a headless CLI/daemon and a cloud host. C# on .NET 11 and AwAUI (`.awaui` components + CSS), NativeAOT in release builds, UI built on `AwAUI.Arc`.

This file is for coding agents working in this repo. User-facing docs are in `README.md` / `README.zh-CN.md`. The release history in `CHANGELOG.md` is the best record of what changed recently.

## Sibling repositories

This repo lives in `~/code/Octopus/`, next to repos that share its protocols and design docs. Each has its own `AGENTS.md`.

| Path | What it is |
|---|---|
| `../Octopus-Server` | API, relay and website behind `octoterm.si` (has production deploy notes) |
| `../Octopus-Relay` | Self-hostable relay |
| `../Octopus-Plugins` | Official and ecosystem plugins (`.octoplugin` packages) |
| `../design` | Shared design docs for server, cloud, CLI and mobile |

Wire protocols (relay, remote, update manifest) are shared with these repos. Do not change them in this repo alone.

## Build, test, format

```bash
dotnet build Octopus.slnx                      # desktop + core + tests; the Android/iOS/Ohos heads are NOT in it
dotnet test tests/Octopus.Agents.Tests         # one project (preferred while iterating)
dotnet run --project src/Octopus.App           # the desktop app
dotnet run --project src/Octopus.Mobile.Desktop   # phone UI preview on the desktop
dotnet format whitespace Octopus.slnx --verify-no-changes   # what CI lint checks; drop the flag to fix
tools/run-app-tests.sh -c Release              # Octopus.App.Tests (see below)
```

- SDK is pinned in `global.json` (`11.0.100`, `rollForward: latestFeature`).
- `Octopus.Mobile.slnx` holds the phone app: the Android, iOS and Ohos heads need workloads the desktop build must not depend on. Build it only when touching `src/Octopus.Mobile*`.
- CI (`ci.yml`) runs on Linux, macOS and Windows: restore, `lint`, `build -c Release`, every test project except `Octopus.App.Tests` one process each, then `Octopus.App.Tests` chunked. `mobile.yml`, `cloud-host.yml` and `sandbox-image.yml` are path-filtered.
- **Run `Octopus.App.Tests` with `tools/run-app-tests.sh`, not a bare `dotnet test`.** One process leaks windows across cases and slows to a crawl; the script splits test classes round-robin over 8 processes. To run a single class, use the built test host: `tests/Octopus.App.Tests/bin/Release/net11.0/Octopus.App.Tests -class Octopus.App.Tests.<Class>`.
- `Octopus.App.Tests` and `Octopus.Mobile.Tests` run headless AwAUI (software rendering, isolated temp folder, never `~/.octopus`). Use `xunit.v3` 3.2.x as pinned.

## Strict build: warnings are errors

`Directory.Build.props` turns on `TreatWarningsAsErrors`, `EnforceCodeStyleInBuild` and `AnalysisLevel=latest-recommended`, and `.editorconfig` is the single source of style rules. A style violation fails the build, not just lint. Notable rules: file-scoped namespaces, `using` outside the namespace, `var` everywhere, no unused `using`, LF line endings, 4-space indent (2 for JSON, YAML, JS/TS, shell and Markdown; XML, `.csproj`, `.awaui` and `.xlf` use 4), UTF-8. Only `NU1901`–`NU1904` (vulnerability advisories) and `IL2026` are exempt. Do not add more suppressions without a reason in a comment.

## Coding requirements

`.editorconfig` is the single source for C# style (its header comments are in Chinese). Run `dotnet format Octopus.slnx` before finishing. The rules below are the ones that most often decide whether a change builds or reads like the rest of the repo. Match the surrounding code first; where it disagrees with this list, the `.editorconfig` wins.

**Formatting**
- Allman braces, 4 spaces, max line length 150, file-scoped `namespace`, `using` outside it with `System.*` first.
- `var` for every local, including built-in types. Target-typed `new()` is fine.
- No `this.`. Use `string`, not `String`. Explicit access modifiers on every non-interface member. Modifier order is `public private protected internal file static extern new virtual abstract sealed override readonly unsafe required volatile async`.
- A one-line guard such as `if (x) return;` may omit braces. Any body that spans lines needs braces.
- Prefer pattern matching (`is`, `switch` expressions) over `as` plus a null check or `is` plus a cast. Prefer `?.`, `??` and `is null`. Inline `out var`.

**Naming**
- `I` prefix for interfaces, `T` prefix for type parameters, PascalCase for types, members and constants.
- Private instance fields are `_camelCase`. Private static fields are `s_camelCase`, except `static readonly` ones, which are PascalCase. Locals and parameters are camelCase.
- Test methods may use underscores (`Method_Condition_Result`); CA1707 is off.

**Types and nullability**
- `Nullable` and `ImplicitUsings` are on everywhere. Nullable warnings (CS8600, CS8602, CS8603, CS8604, CS8618, CS8625) are build errors: fix them with real null handling, not with `!` or `#nullable disable`.
- Classes are `sealed` unless designed for inheritance (the repo has roughly 2000 sealed against 180 open classes). Make fields `readonly` when possible. Use `record` for immutable data (about 760 in the repo).
- Do not `throw new Exception(...)` or `SystemException` (CA2201). Do not `throw ex;` (CA2200). Get `ArgumentException` parameter names right (CA2208).
- Catch the narrowest exceptions you can, for example `catch (Exception e) when (e is IOException or UnauthorizedAccessException)`. A broad `catch (Exception)` is allowed only for UI and background loops that must survive, and it must not swallow the error silently.
- Do not ignore return values (CA1806), and do not `await` a `ValueTask` twice (CA2012). Cache `JsonSerializerOptions` (CA1869); with source-generated contexts you rarely need one.
- Inject `TimeProvider` where time matters, so tests can fake it.

**Async**
- Async methods end in `Async` and take a `CancellationToken` as the last parameter (CA1068 is only a suggestion today, but new code should follow it). Pass the token through to the calls you make.
- Avoid `async void`; the only legitimate use is an event handler, and it must catch its own exceptions. Never block on async code with `.Result` or `.Wait()` on the UI thread.
- `ConfigureAwait(false)` is used widely in the repo and CA2007 is off. Use it on non-UI paths in library code, but not where the continuation touches UI state. UI work goes through `Dispatcher.UIThread`.

**UI and view models (`Octopus.App`)**
- UI is AwAUI: `.awaui` components (Razor-like markup + `@code`) or C# `Component` classes with CSS registered through `AppStyleSheets`. State classes use CommunityToolkit.Mvvm (`ObservableObject`, `[ObservableProperty]`, `[RelayCommand]`) or `[State]` fields.
- Keep logic out of components. Put it in a state class, or better in a lower project where it can be tested without UI.
- Visual changes must match the frozen Avalonia reference 1:1 (see "UI reference" below). Use the `awaui-debug` skill (`awaui dev --agent`, `awaui debug snapshot/verify --screenshot`) to check them live.
- All user-visible text goes through the localization resources (see Localization).

**Comments**
- Comments are in English and explain why, not what. Do not add XML doc comments just to satisfy an analyzer: `CS1591` is off.
- A suppression (`[SuppressMessage]`, `#pragma warning disable`) must be as narrow as possible and carry a reason. A useless suppression is itself an error (IDE0079).

**Tests**
- xUnit v3, `[Fact]` and `[Theory]`. Pass `TestContext.Current.CancellationToken` into async calls (xUnit1051 is an error).
- Tests never touch the real `~/.octopus`. Use the temp folder and in-memory stores from `TestApp.Fresh()`, or a temporary directory you clean up.
- Test names state the behaviour. A bug fix comes with a test that fails without it.

## Solution layout

Dependencies point down. `Octopus.Core` has no project references and sits at the bottom.

| Layer | Projects |
|---|---|
| Domain | `Core` (models, `ISettingsStore`, endpoints), `Storage` (JSON/SQLite persistence, config backup), `Platform` (+ `.MacOS`/`.Linux`/`.Windows`: paths, shells, keychain, env) |
| Features | `Agents` (catalog, scanner, accounts, sessions, signals, MCP, providers), `Acp` (ACP JSON-RPC runtime, dialects), `Terminal` (+ `.MiniPty` backend, `.AwAUI` control), `FileSystem`, `Git`, `Ssh`, `Sandbox`, `Plugins` (+ `.Jaunt` JS runtime), `Updates` |
| Remote | `Remote` (identity, E2E channel, protocol; no project refs), `Remote.Host`, `Remote.Client` |
| Headless | `Runtime` (UI-free core shared by desktop, CLI and cloud host: projects, workspaces, tunnels, remote), `Host` (`octopus-host`, cloud container), `Cli` (`octopus`, includes the daemon commands) |
| Apps | `App` (desktop, assembly `Octopus`), `Mobile` (shared phone UI) with heads `Mobile.Android`, `Mobile.iOS`, `Mobile.Ohos`, `Mobile.Desktop` (`octopus-mobile-preview`) |
| Tools | `SignalForwarder` (`octopus-signal`, tiny AOT exe that agent hooks call over local IPC) |

Rules that hold the structure together:

- **Only `Octopus.App`, `Octopus.Mobile*` and `Octopus.Terminal.AwAUI` may reference AwAUI / AwAUI.Arc.** `Runtime`, `Host`, `Cli` and everything below them must stay UI-free: that is what keeps the cloud image and the CLI small. Do not pull `Octopus.App` into them, and do not make `Octopus.Mobile` depend on SQLite (`Storage`).
- **OS checks live in the platform projects.** The one place that picks an implementation is `src/Octopus.App/Composition/PlatformRegistration.cs`. Do not sprinkle `OperatingSystem.IsXxx()` through feature code; add or extend an `Octopus.Platform` interface instead.
- Composition root and DI container: `src/Octopus.App/Composition/` (`AppHost`, `AppRegistration`). Tests swap it via `AppHost.Reset()`.
- `Octopus.Mobile.csproj` compiles some `src/Octopus.App/Common/Mentions/*.cs` files by link. Editing them affects the phone app and triggers `mobile.yml`.
- `Mobile.Ohos` runs on `AwAUI.HarmonyOS`; `packaging/awaui/pack-ohos.sh` builds the HAP (it reuses `packaging/ohos/Hap-template` and `packaging/ohos/ghostty`).
- `Octopus.App` is organized by feature folder (`AgentGui`, `Bots`, `Collab`, `Explorer`, `Files`, `Launcher`, `Plugins`, `Remote`, `Settings`, `Sidebar`, `Terminals`, `Workspace`, …), each with its `.awaui` / component `.cs`, state classes and `*Styles.cs` stylesheet side by side.

## NativeAOT rules

Release desktop, CLI, signal forwarder and mobile builds are NativeAOT (`PublishAot` turns on only with a `RuntimeIdentifier` and Release). A normal `dotnet build` will not show trimming or AOT errors, but CI release publishes will.

- No reflection-based JSON. Add types to the source-generated contexts (`OctopusJsonContext` in `Storage`, `AgentJsonContext` in `Agents`, `SandboxJsonContext`, `CliJson`, and the small contexts next to their types).
- Avoid reflection by name, `Type.GetType`, `Activator`, and collection expressions that target `JsonArray`/`JsonObject` (this caused `IL3050` in 1.0.3040; use explicit `Add` calls). Do not add new `IL2026` suppressions.
- macOS binaries are stamped `minos 13.0` and linked with custom shims (`Directory.Build.targets`, `packaging/macos/swift_compat_macos13.c`). Do not raise `AppleMinOSVersion` or reorder MiniPty linker args casually.
- Linux binaries must stay on glibc 2.28 (`tools/check-linux-glibc.sh`). That is why `SQLitePCLRaw.bundle_e_sqlite3` is pinned to 2.1.14 and `Microsoft.Data.Sqlite` stays on 10.x; the comment in `Directory.Packages.props` explains.

## Dependencies

- All versions are in `Directory.Packages.props` (central package management). Never put a `Version=` on a `PackageReference`.
- All `AwAUI.*` packages share `AwAUIVersion`; all `AwAUI.Arc.*` share `AwAUIArcVersion`. Bump each set together.
- `Jaunt` (JS engine) is referenced only by `Octopus.Plugins.Jaunt`; `MiniPty` only by `Octopus.Terminal.MiniPty`.

## Localization

UI text is in two XLIFF files, `src/Octopus.App/Localization/en-US.xlf` (source) and `zh-CN.xlf`, keyed by the `AppLangResourceKind` enum. To add a string: add an enum member, then a `<unit id="…">` with the same id to **both** `.xlf` files (a missing one is build error ARCF021). Use it as `{l:AppLangResource Key}` in XAML or `AppLangResources.Get(AppLangResourceKind.Key)` in C#. Do not hardcode user-visible strings in views. The default language is Simplified Chinese.

## Adding a built-in agent

Agents are data: `src/Octopus.Agents/Catalog/<id>.json` (embedded resource). A new agent typically touches:

1. `Catalog/<id>.json`, and its id in the fixed order list in `AgentCatalog.cs`.
2. `src/Octopus.App/Assets/AgentLogos/<id>.json`, plus a row in `AgentLogos/README.md` (source and license).
3. `Common/AgentIcon.cs` (fallback color and letter) and the alias table in `Collab/CollabCoordinator.cs`.
4. `tests/Octopus.Agents.Tests/CatalogTests.cs` (`ExpectedIds`) and `tests/Octopus.App.Tests/AgentIconTests.cs`.
5. Agent counts and tables in `README.md` and `README.zh-CN.md` (the "62" figure and the Native ACP / Adapter / Terminal groups).

If the agent speaks ACP through a quirky dialect, see `src/Octopus.Acp/Dialects/`. Use commit `feat(agents): add native Doubao CLI and ACP support` as the template.

## Plugins

Desktop plugins are directory packages run by `Octopus.Plugins` on the Jaunt JS engine with declarative manifests and explicit permission grants. Built-in plugins are in `src/Octopus.App/BuiltinPlugins/` (`agent-usage`, `session-telemetry`, and the `channel-*` Bot IM bridges). Official marketplace plugins live in `../Octopus-Plugins`. The plugin API typings are `src/Octopus.App/BuiltinSkills/octopus-plugin/references/octopus.d.ts`; keep them in step with `PluginApi.cs` and the host bridge.

## UI reference (Avalonia, removed)

The Avalonia desktop/mobile UI was removed in favour of AwAUI. Its look and motion are the spec the AwAUI UI must match 1:1:

- Git tag `avalonia-ui-reference` holds the last Avalonia tree. Check it out outside the repo to read or run it: `git worktree add --detach ../Octopus-avalonia-ref avalonia-ui-reference`.
- `design/ui-reference/` (local only) holds the captured screenshots, per-screen layout dumps, `SPEC.md` (tokens, layout, every animation with its parameters) and a copy of the original `.axaml`.

## Data and security notes

- Desktop data is under `~/.octopus/` (logs in `~/.octopus/logs/`), cache in the OS cache dir. Tests must use the temp data folder from `TestApp`, never the real one.
- Remote access is end-to-end encrypted (ECDSA P-256 identity, ECDH P-256 + HKDF-SHA256, AES-256-GCM); the relay only sees ciphertext. Never log keys, access passwords or tokens, and never send them to the relay. Provider and account secrets go through `ISecretStore` (OS keychain), not JSON settings.
- Update manifests are verified against pinned public keys in `src/Octopus.Updates/UpdateEndpoints.cs`; CI runs `tools/verify-install-keys.py`. Do not edit those keys without the release owner.
- Release signing is fail-closed: `tools/check-release-signing-policy.py` and `tools/test-release-signing-policy.py` guard the workflow. Never print or read secret values.
- `OctopusServiceUrl` (default `https://octoterm.si`) is compiled into the apps; override with `-p:OctopusServiceUrl=…` for a dev server.

## Docs

- `design/` is **gitignored (local only)** in this repo. The numbered docs (`01`–`30`, Chinese) are design records, and some are stale: for example `design/README.md` and `02-架构设计.md` still say Avalonia 12.1.5 and Arc 1.1.0-preview.4. Trust `Directory.Packages.props`, the csproj files and the code over the docs. Read a doc for intent (for example `12` remote, `18` collab, `21` GUI rendering, `22` sandbox, `plugins/`), and do not copy version numbers from it.
- `CHANGELOG.md` is in Chinese, newest first, with `### 新功能与改进` and `### 修复` sections. It is added to at release time.

## Releasing

Do not tag or publish on your own. Pushing a `vX.Y.Z` or `vX.Y.Z-preview.N` tag publishes to every installed app via auto-update and cannot be recalled. Follow `.agents/skills/publish-release/SKILL.md` (version rules, preflight checks, confirmation with the user first). Version numbers are `major.minor.MMDD`-style build numbers and are never reused.

## Conventions for changes

- Commit messages: Conventional Commits with scopes, e.g. `feat(agents): …`, `fix(app,acp): …`, `chore(deps,runtime): …`, `docs(changelog): …`. PR numbers go in parentheses at the end.
- Comments and identifiers are in English. Chinese appears in docs, the changelog and `Directory.Build.props` notes.
- Keep new core logic testable without UI: put it in the lower projects and add tests in the matching `tests/Octopus.<Project>.Tests`. Most `src` projects have a matching test project (not `Runtime`, `Host`, `Core` or the phone platform heads); mirror the namespace.
- The worktree is often dirty with other people's in-progress work. Stage only the files you changed.
