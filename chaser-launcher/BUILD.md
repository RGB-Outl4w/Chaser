# Chaser 1.0.4.1 · Windows x64 build

These instructions cover the 1.0.4.1 source tree. It includes the modified Rust workspace, native support code, the launcher, artwork, default controls, locked dependencies and build scripts. Keep the player ZIP and source archive available together. Neither needs a game installation to compile.

## Build from the source archive

Use an x64 Windows development machine with MSVC C++ build tools, Windows SDK 10.0.26100.0, Rust from `rust-toolchain.toml`, an installed .NET SDK with Roslyn, .NET Framework 4.8 and PowerShell 7. The reference build used .NET SDK 10. Start in the directory containing Cargo.toml. Choose an unused output path outside the source tree.

```powershell
cargo fetch --locked --target x86_64-pc-windows-msvc
.\scripts\get-runtimes.ps1 -Destination "$PWD\target\chaser" -Components D3D12,DLSS,SDL3
.\scripts\build-chaser-launcher.ps1 -BuildEngine -Package -Output 'D:\Builds\Chaser-x64'
```

The first two commands obtain dependencies. To build offline use a prepared Cargo registry and the same pinned runtime files in `target\chaser`. The release step checks the engine's dependencies against `get-runtimes.ps1`. Its source ZIP contains the same inventory of approved external filenames and SHA-256 digests. Machine, toolchain and timestamp differences can change executable hashes.

The release kit intentionally omits the private development script and uses the equivalent portable Cargo settings in `build-chaser-launcher.ps1`. It includes the four optional binding contracts needed to compile the runtime. These are VODKA v0.7.4 source declarations. They do not enable direct promotion in the launcher.

## Optional graphics components

The command above builds a core player with manual component import. For the full Windows package, add `-ComponentDirectory 'D:\Builds\Components'` to the packaging command and supply the verified `Components` folder from the matching Windows ZIP. Alternatively, prepare a directory outside the checkout with `get-runtimes.ps1 -Destination 'D:\Builds\Components' -Components Streamline,FSR,XeSS`. Add the unmodified `OptiScaler.dll` from [v0.9.5](https://github.com/optiscaler/OptiScaler/releases/tag/v0.9.5), the [GPL license](https://raw.githubusercontent.com/optiscaler/OptiScaler/90d9568d576d93ebb2d6c1c207596d21e9900651/LICENSE) as `LICENSE` and the [FreeType license](https://raw.githubusercontent.com/freetype/freetype/VER-2-13-3/docs/FTL.TXT) as `FTL.TXT` under `Components\OptiScaler`. Keep the original file bytes. The packaging script checks SHA-256 hashes, copies only listed files and adds source directions beside the plugin.

## Test

```powershell
.\scripts\build-chaser-launcher.ps1 -Tests -Output 'D:\Builds\Chaser-check'
& 'D:\Builds\Chaser-check\Checks.exe' unit 'D:\Builds\Chaser-tests'
cargo test --locked --lib -p larp-core --features chaser-portable
```

The optional command **Checks.exe components** takes an external test directory and an external input directory. Supply the official files described in the launcher guide under separate Streamline, FSR, XeSS and OptiScaler subdirectories of the input directory. It verifies import, hash checks, profile isolation and launch plans without changing either archive. An optional final argument points to an external folder containing `Latewarp\nvngx_latewarp.dll` and `RayReconstruction\nvngx_dlssd.dll` for the two NVIDIA file checks. Keep these outside the repository and package.

The Windows test `cargo test --locked -p larp --bin vodka --features chaser-portable mods::tests` compiles a harmless native plugin in a temporary directory. It tests the real loader in separate processes with mods both enabled and disabled. The test requires rustc on PATH and uses no game data.

The unit harness uses synthetic data. The separate `check`, `ui` and `route` modes need a compatible local development environment. The route harness requires an explicit isolated fixture. Never point it at real saves.

## External inputs

The optional **Prepare automatically** action fetches the pinned source ZIP after consent. If the installed DXC hashes differ, it requests the x64 redistributable compiler from [Microsoft.Windows.SDK.CPP 10.0.26100.7705](https://www.nuget.org/packages/Microsoft.Windows.SDK.CPP/10.0.26100.7705) after license confirmation. The byte range, full package and three Microsoft tools are pinned in `OnlineSetup.cs`. Change pins together only after checking signatures, reproducing the entire inventory and testing the no-SDK path. No network request is made by the build for shader setup.

The explicit `Checks.exe online <external-test-directory>` test exercises real downloads with the SDK bypassed. Add `installed` to test the matching local compiler. These modes require network access and agreement to the Microsoft SDK terms. Normal unit tests run offline.

There are no replacement programs in the player binary or this source kit. The launcher checks an existing compatible external folder or processes the separately supplied [VODKA source ZIP](https://github.com/skuza-oss/vodka/archive/d29b40a85bc365f48fc734868b724cc357fd8242.zip). The unchanged [replacement sources](https://github.com/skuza-oss/vodka/tree/d29b40a85bc365f48fc734868b724cc357fd8242/shaders/replace) have Git tree `ff309c4195ab0125cd884ad650eb8d0dfd11c126`. See `chaser-launcher/ShaderSetup.cs` for the verified local compilation path, including the conservative optimization flag on one compute program. Only those separate inputs require DXC. The engine's Windows icon build uses the SDK resource compiler.

For control details and storage requirements see [English](chaser-launcher/README.en.md) or [Русский](chaser-launcher/README.ru.md).
