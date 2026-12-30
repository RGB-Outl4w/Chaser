# Chaser 1.0.6.1

Windows x64 launcher and engine update for players with the original 1.0.5 or 1.0.4.1 distribution, including installations already on launcher 1.0.6. Chaser 1.1.0 remains in development.

[English guide](chaser-launcher/README.en.md) · [Инструкция](chaser-launcher/README.ru.md) · [Credits and notices](chaser-launcher/NOTICES.txt) · [GPL-3.0-or-later](LICENSE)

The update includes a matching Chaser.exe and Engine/ChaserHost.exe. Close the game and Chaser. Back up files first. Drag the contents of the extracted Chaser-win-x64 folder into the existing directory, merge folders and replace matching files. Retain the original third-party runtimes, licenses, user files and local shaders. Use this manual upgrade from 1.0.6. Its built-in updater expects a different package layout.

The optional Chaser dashboard separates native FPS from estimated presentation rate under frame generation. Press F9 to cycle statistics or F10 for settings. The engine includes changes to pacing, descriptor and upload lifetimes, memory pressure during pipeline preparation and texture filtering. The launcher retains manual PortWatch setup and validates the existing 177-file local shader inventory. No independent shader substitution, Native preview or gameplay recorder is activated. Game files and replacement shaders are not included.

## Offline build

Use Windows x64, Visual Studio C++ build tools, Windows SDK, installed Rust 1.98.1 with the x86_64-pc-windows-msvc target, a populated Cargo cache for the locked dependencies, .NET Framework 4.8 and .NET SDK with Roslyn. Both scripts assume a trusted local source tree. No game data is needed. From the project root in PowerShell, choose a new output directory outside this tree.

    .\scripts\build-engine.ps1
    .\scripts\build-chaser-launcher.ps1 -Output "D:\Build\Chaser-win-x64"

The second script copies the local engine, computes its SHA-256 and embeds that identity in its paired launcher alongside the fixed library and shader inventory. Do not mix engines from different builds. The host can also be built with -Target pointing to a dedicated Cargo target directory. In that case pass the resulting x86_64-pc-windows-msvc\release\vodka.exe to the second script with -Engine. The shipped executable does not download the build tools.

For a separate test build, add -Tests to the second command with another output directory and run Checks.exe unit followed by an external scratch directory. The supplied source tree covers this update. Third-party support libraries from the original release keep their original license terms. The binding descriptions are source-level interface metadata, not shader payloads.
