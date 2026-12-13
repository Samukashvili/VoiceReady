# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

VoiceReady is a Windows-only, local voice-command assistant for the game Ready or Not. It captures microphone audio, recognizes phrases with a bundled Vosk model, reads the game's command-menu state from process memory (read-only), and sends the matching keyboard/mouse inputs. It must never write game memory, inject or hook. Reading memory and emulating input are the only ways it interacts with the game.

## Commands

Requires the .NET 10 SDK. Solution file: `VoiceReady.slnx`.

```powershell
dotnet build VoiceReady.slnx
dotnet run --project src\VoiceReady.App                  # WinForms UI (same as run-ui.bat)
dotnet run --project src\VoiceReady.App -- --voice-test  # UI in voice-test mode: transcribe + parse only, no game attach, no input sent
dotnet run --project src\VoiceReady.Cli -- --voice       # console runner (same as run-voice.bat)
dotnet run --project src\VoiceReady.Cli                  # console state monitor only (no mic); prints menu/team state changes
```

The CLI accepts an optional first argument ending in `.json` as an alternate `memory_map.json` path; `command_menus.json` and `voice_ready.json` are then read from the same folder.

There is no test project and no linter configured. Verifying behavior needs the game running. Without it, only the `--voice-test` / Audio-menu microphone test paths work.

## Projects

- `src/VoiceReady.Core`: all logic (net10.0). References the vendored `tools/vendor/vosk/lib/netstandard2.0/Vosk.dll` and copies the native `tools/vendor/vosk/native/win-x64/*.dll` to output. No NuGet packages.
- `src/VoiceReady.App`: WinForms UI (net10.0-windows). Almost everything lives in `MainForm.cs` (~2300 lines): pages (status/audio/keybinds/debug), runtime start/stop, voice loop, keybind capture, settings persistence, diagnostics log.
- `src/VoiceReady.Cli`: `Program.cs` top-level statements. A polling state monitor plus an optional voice loop. Also has a temporary `;` hotkey (`TemporaryDoorCommandExecutor`) that runs Door → Breach → C2 → Clear.

The App and CLI each wire up the same Core pipeline independently. A change to the startup wiring usually has to be made in both.

## Pipeline (voice → game input)

1. **Audio**: `WaveInAudioSource` (winmm waveIn P/Invoke) → `SpeechSegmenter` (dB thresholds from `audio.*` settings) → `SpeechSegment`. The segmenter keeps `audio.preRollMilliseconds` of audio from before the start threshold and puts it in front of each segment. Without it, quiet word onsets were cut off and the first word was misheard. `MainForm` rebuilds `AudioSettings` when saving, so a new audio setting has to be copied there too.
2. **Transcription**: `VoskTranscriber` runs Vosk with a **restricted grammar** built by `VoiceCommandGrammar.Build`. Command phrases are expanded with team prefixes ("red team …" and bare "red …") and with "queue …" and "other door …" / "… on the other door" forms (and both combined), then `vosk.additionalGrammarPhrases` is added (about 57k phrases; the recognizer still starts in well under a second). A new spoken command has to be added to the grammar as well as the parser, or Vosk will never output it. A word missing from the model's vocabulary is silently dropped, because `Vosk.SetLogLevel(-2)` hides the warning; check new words with `Model.FindWord` (it returns -1 when the word is unknown). Model path must be ASCII-only (the native lib fails otherwise), and this is validated up front.
3. **Parsing**: `VoiceCommandParser.Parse` normalizes text, strips filler words, and uses keyword/homophone matching (e.g. "reach"/"bridge" → breach) to produce a `CommandPlan`: a required initial menu state, a list of `CommandStep`s (key `"1".."0"` plus the expected state after it), optional alternative initial states/`StateVariants`, and an optional team selection.
4. **Execution**: `CommandPlanExecutor.TryExecute` reads the current menu state, opens the command menu if it is closed (`CanOpenMenuFromClosed`), selects the team via mouse-wheel scrolls checked against the team-selection reader, then presses each step's key. After each step it waits up to `stateTransitionTimeoutMilliseconds` for the expected state. Door-related state handling (trapped/locked/destroyed doors, the two-door chooser, queued orders) is described in the sections below. Input goes through `KeyboardInput` (`SendInput` with scan codes, remappable via `input.commandMenuOpen`, `input.commandKeys`, `input.queueModifier` and `input.executeQueued`).

## Game state detection (the fragile part)

`MenuStateReader` returns a `MenuStateSnapshot` (an int "state value") from one of two sources:

- **Primary, Unreal reflection** (`Detection/CommandMenuReflectionReader`, `Memory/Unreal/UnrealReflection`). It finds FNamePool and GWorld via byte signatures in `memory_map.json` → `reflection`, then resolves dotted field paths by name (e.g. `...AcknowledgedPawn.SwatCommandWidget.ActiveCommandPage`). The open menu is identified by its **list of command types**. Each state's `commandPages` in `memory_map.json` is a list of per-slot tokens. Tokens support `A|B` alternatives and `*` wildcards, and must match the slot count exactly. An optional `submenu` flag disambiguates. When the page matches nothing, the detail reads `unmapped page <commands>`. The fix for a new or reordered menu is a config edit to `commandPages`, not a code change.
- **Fallback, Cheat Engine pointer paths** (`Memory/ProcessMemoryReader`, `menuState`/`teamSelection` in `memory_map.json`). Several pointer chains are read and the result is decided by majority vote. Module roots are re-located with `rootSignatures` when the game updates. This path is used only when reflection returns `Unavailable`. `FallbackReason` explains why.

The integer state values (e.g. `DoorCommandMenu = 26673452`) originate from the legacy pointer reads. Reflection maps pages back onto the same values, so everything downstream keys on state **names** resolved to those values. State names are hardcoded as constants in Core (`CommandPlanExecutor`, `CommandMenuReflectionReader`), so renaming them in config breaks things. These include `GameplayNoMenu`, `EscapeMenu`, `InteractionPrompt`, the `DoorCommandMenu` family, `DoorwayCommandMenu`, `DestroyedDoorCommandMenu`, `ThroughOpeningCommandMenu`, the alias `ThroughOpeningDoorwaySubmenu`, and `QueuedOrderMenu`.

Some states exist only through reflection (locked doors, destroyed door, queued-order menu). They use made-up negative values that the pointer fallback never produces. Every state value must be unique, because the App and CLI build dictionaries keyed by value and would crash at startup on a duplicate.

## Config files (`config/`)

- `memory_map.json`: process names, reflection signatures/paths, known menu states (`name`, `value`, `aliases`, `commandPages`, `submenu`), team selections, and fallback pointer paths. Drives detection.
- `command_menus.json`: human-curated description of each menu's options (key → command, `opensState`, variant notes). Code uses it only for diagnostics output (state/command counts). Plans in `VoiceCommandParser` hardcode their key sequences, so keep both in sync by hand.
- `voice_ready.json`: user settings (audio, vosk, input bindings/timings, `game.executablePath`). The UI writes this file (keybinds, mic, thresholds).

Config resolution differs by entry point. The **App** finds the repo root (walking up to `VoiceReady.slnx` or `.git`) and reads/writes `<repo>/config/` directly. The **CLI** reads the copies placed in `bin/.../config/` at build time (`CopyToOutputDirectory=PreserveNewest`). Vosk `modelPath` resolves relative to the repo root in both. The App writes `config/voice_ready_diagnostics.log` (gitignored) with the last startup step before native audio/Vosk code. Use it to diagnose native crashes (`0xC0000005`).

## Doors, doorways and the two-door chooser

- `StateVariants` and allowed states written for `DoorCommandMenu` also apply to the trapped/locked door states. `ResolveSteps` maps those states back to the plain door menu when it looks up a variant.
- `ThroughOpeningCommandMenu` (page `None,None`) is the two-door chooser: 1 = nearer doorway, 2 = other doorway. For queued plans the Hold command key goes down before the chooser key: pressing it inside the doorway submenu sends the game back to the chooser, and the next key then queues on the nearer door. In that doorway submenu the game queues Stack Up straight away with the default formation. Any queued step that jumps to `QueuedOrderMenu` therefore counts as queued, and the remaining steps are skipped. Any plan that accepts a door or doorway menu also accepts the chooser. `TryChooseDoor` presses 1, or 2 when `CommandPlan.OtherDoor` is set ("other door" in speech), then waits for the plan's states. A doorway reached through the chooser opens as a submenu whose value is `SharedBreachLikeSubmenu` (alias `ThroughOpeningDoorwaySubmenu`), so in that context it is treated as `DoorwayCommandMenu`.
- `DestroyedDoorCommandMenu` (synthetic value) is the doorway layout plus a grayed Open Door slot (6 entries). Plans that allow `DoorwayCommandMenu` also allow it, and `ResolveSteps` uses their doorway variants for it.
- On doorways and doors, key 2 ("Move…" when open, "Open…" when closed) opens the same clear submenu (`DoorOpenSubmenu`). Plain move plans carry Doorway and Door variants (2 → 1), and cover carries Doorway (5) and Door (7, trap-aware 8) variants. Lock checks apply to any plan whose resolved state is a door menu, not only door-first plans. The parser folds "other door(way)" into a single `other` token, so the door word never reaches the command rules.

## Locked doors and queued commands

- `LockedDoorCommandMenu` / `LockedTrappedDoorCommandMenu` exist only through reflection. Slot 2 of their page holds the pick-lock command instead of `None`. Their values are synthetic (negated door values), so the pointer fallback never produces them. The executor treats them as variants of `DoorCommandMenu`. When the state came from reflection, it refuses `OpenOrMove` steps on locked doors and `PickLock` on unlocked ones.
- A `queue` word sets `CommandPlan.Queued`. The executor holds `input.queueModifier` (the game's Hold command key) across all command-key presses. `TryExecute` still releases a Shift the player is physically holding, so queueing has to go through the voice prefix.
- While the selected team has queued orders, opening the command menu shows `QueuedOrderMenu` (1 = Execute, 2 = Cancel) instead of the context menu. Queued orders are per team. `TryExecuteCore` therefore accepts that menu when opening, selects the plan's team, re-reads the menu, and if it is still `QueuedOrderMenu`, presses Cancel (`TryCancelQueuedOrders`) and then continues with the requested plan. The game may close the menu after Cancel, in which case it is reopened. This applies to queued plans too: the game cannot add to a team's queued orders (it shows Execute/Cancel even with the Hold command key down while opening), so a new queued command replaces them.
- `execute` (`ExecutesQueued`) taps `input.executeQueued` (Z) when no team switch is needed. Otherwise it opens the menu, switches team, and picks Execute there. `cancel` (`CancelsQueued`) always goes through the menu. Both treat `InteractionPrompt` (looking at a door) as a closed menu: `CloseIfOpen` would press the menu key there and open the menu. Without reflection the queued-order menu cannot be detected, so execute falls back to Z.

## Known gaps

- The destroyed-door page was inferred from a screenshot. If it shows up as `unmapped page …`, change it to the reported names.
- A queued Stack Up on the other doorway goes to the first door. This is a game bug, reproduced by hand: VoiceReady opens the right doorway menu. Unqueued it works.
- With two doors in the crosshair, the nearer door is always chosen unless "other door" is said. The choice does not depend on which door supports the command.
- Keybinds cannot be modifier chords.
