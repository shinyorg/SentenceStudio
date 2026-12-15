# Sentence Studio (Shiny edition)

This is a port of David Ortinau's [Sentence Studio](https://github.com/davidortinau/SentenceStudio), a Korean
language-learning app, to Shiny libraries. All credit for the app (its design, features, content and learning approach)
goes to David and the original repository; this port swaps its stack for Shiny libraries end to end and runs on every
platform through Platform.Maui.Skia.

It has no backend: everything lives on the device, and the app calls the AI and speech providers you choose directly.

| Concern | Library |
|---|---|
| UI | .NET MAUI XAML + Shiny.Maui.Controls (drawn renderers via Platform.Maui.Drawn.Skia + Shiny.Maui.Controls.Drawn) |
| Navigation / dialogs | Shiny.Maui.Shell (+ ShinyDialogs) |
| Storage | Shiny.DocumentDb: SQLite on devices, IndexedDB in the browser |
| AI chat, coach, role-play, memory | Shiny.AiConversation (+ .Maui AiChatView, .Voice, SQLite store) over Microsoft.Extensions.AI |
| Speech to text / text to speech | Shiny.Speech: native, Azure, ElevenLabs, OpenAI, Typecast; Whisper on Linux |
| Rendering / platforms | Platform.Maui.Skia: iOS, Android, macOS (AppKit), Windows, Linux, Web (WASM) |

## Layout

```
src/SentenceStudio.Core   net11.0, no MAUI: models, repositories (DocumentDb), services, AI, speech routing, localization
src/SentenceStudio.App    net11.0 MAUI library: Shell, pages (Features/*), controls, styles, fonts
heads/SentenceStudio.*    one thin head per platform: storage provider + platform speech/audio
SentenceStudio.slnx       the solution (SLNX format)
```

Build configuration:

- `Directory.Build.props`: what every project shares: target frameworks, `MauiPlatformsRoot`, language settings.
- `heads/Directory.Build.props`: what the six heads share: app id and title, version, `OutputType` and the reference to
  `SentenceStudio.App`. A head's own project holds only its target framework, the host's props/targets and the packages
  that differ per platform.
- `Directory.Packages.props`: Central Package Management. Every NuGet version is set here, and a `PackageReference`
  carries no `Version`. Families that release together (Shiny Controls, Speech, AiConversation, DocumentDb, Shell, MAUI)
  share a property, so bumping one line moves the whole family.

## Requirements

- The .NET 11 SDK with the `macos`, `ios`, `android`, `maui` and `wasm-tools` workloads.
  - On this Mac that's `/usr/local/share/dotnet`; the Homebrew SDK lacks the macos workload:
    `export PATH=/usr/local/share/dotnet:$PATH DOTNET_ROOT=/usr/local/share/dotnet`
- A clone of the mauiplatforms repository (Platform.Maui.Skia).
  - By default it's expected at `../../shinyorg/mauiplatforms` relative to this folder.
  - Otherwise pass `-p:MauiPlatformsRoot=/path/to/mauiplatforms/`.

## Build and run

```bash
cd heads/SentenceStudio.MacOS && dotnet build
"bin/Debug/net11.0-macos/osx-arm64/Sentence Studio.app/Contents/MacOS/SentenceStudio.MacOS"
```

The other heads build the same way: `heads/SentenceStudio.{iOS,Android,Web,Linux,Windows}`. Or build everything with
`dotnet build SentenceStudio.slnx -p:EnableWindowsTargeting=true`.

- **Windows:** building it from a Mac needs `-p:EnableWindowsTargeting=true`.
- **Web:** `dotnet run` serves it.

## First run

Open **Settings**:

- **AI**: an OpenAI API key, or any OpenAI-compatible endpoint, plus a fast and a reasoning model.
  - This is needed for grading, generation, the coach and conversation.
- **Speech to text / text to speech**: pick an engine and enter its key if it needs one.
  - The platform's native engines need no key.
  - Linux has no native voices. It falls back to the first cloud engine configured; on-device Whisper handles speech to text.

Keys are stored on the device in the app's local database. They are not encrypted.

## Developer hooks

These environment variables let a head check a page without anyone touching the screen:

| Variable | Effect |
|---|---|
| `SS_SEED=1` | Adds sample data on first start: a café vocabulary resource, a skill, onboarding done |
| `SS_ROUTE=Route?Param=x` | Opens a route once startup finishes |
| `SS_SNAPSHOT=/path.png` | Writes the window, as Skia drew it, to a PNG (`SS_SNAPSHOT_DELAY` sets the seconds to wait) |
| `SS_SELFTEST=1` | Runs the store, speech, AI, conversation and service checks, and prints the results |
| `SS_QUIT_AFTER=seconds` | Quits |

See [PORTING.md](PORTING.md) for the conventions this port follows.
