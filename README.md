# Chaser 1.0.6

Windows x64 launcher update for an existing original 1.0.5 or 1.0.4.1 installation. [English guide](chaser-launcher/README.en.md) · [Инструкция](chaser-launcher/README.ru.md)

This release contains the launcher source and resources only. Chaser 1.1.0 remains in development. See [credits and component notices](chaser-launcher/NOTICES.txt) and [GPL-3.0-or-later](LICENSE).

## Offline build

Use Windows x64, Windows PowerShell or PowerShell 7, .NET Framework 4.8 and an installed .NET SDK with Roslyn. Run from this directory, choosing a new destination outside the checkout.

    .\scripts\build-chaser-launcher.ps1 -Output "D:\Build\Chaser106" -Tests
    & "D:\Build\Chaser106\Checks.exe" unit "D:\Build\Tests106"

Omit -Tests for the public binary. The launcher references the installed engine and verifies its hashes before Play. The update contains Chaser.exe, Languages, LICENSE.txt, Launcher-NOTICES.txt and both user guides. Preserve existing engine licenses. The build downloads nothing.
