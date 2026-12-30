> [!IMPORTANT]
> **[v1.0.6.1](https://github.com/RGB-Outl4w/Chaser/releases/tag/v1.0.6.1) is the current Windows launcher and engine update.** Install it manually over an original 1.0.5 or 1.0.4.1 installation, including one already updated to launcher 1.0.6.
>
> Automatic shader preparation in 1.0.4.1 depended on a discontinued service. A fresh setup still needs a compatible local shader folder, personal backup or exact local sources and compiler.
>
> Chaser v1.1.0 is in active development. Restoring reliable, independent shader preparation remains a priority.

<p align="center">
  <img src="scripts/chaser-juice.svg" alt="Chaser juice carton" width="116" height="116">
</p>

<h1 align="center">Chaser</h1>

<p align="center"><strong>An Xbox Series compatibility layer for Windows x64</strong></p>

<p align="center">
  <a href="https://github.com/RGB-Outl4w/Chaser/releases/tag/v1.0.6.1"><img alt="Release v1.0.6.1" src="docs/badges/release.svg"></a>
  <img alt="Windows 10 and 11 x64" src="docs/badges/windows.svg">
  <img alt="Launcher languages English and Russian" src="docs/badges/languages.svg">
  <a href="LICENSE"><img alt="GPL-3.0-or-later" src="docs/badges/license.svg"></a>
</p>

<p align="center">
  <strong><a href="https://github.com/RGB-Outl4w/Chaser/releases/download/v1.0.6.1/Chaser-1.0.6.1-win-x64.zip">Download the Windows update</a></strong>
  &nbsp; · &nbsp; <a href="https://github.com/RGB-Outl4w/Chaser/blob/v1.0.6.1/chaser-launcher/README.en.md">English guide</a>
  &nbsp; · &nbsp; <a href="https://github.com/RGB-Outl4w/Chaser/blob/v1.0.6.1/chaser-launcher/README.ru.md">Руководство на русском</a>
  &nbsp; · &nbsp; <a href="https://github.com/RGB-Outl4w/Chaser/tree/v1.0.6.1#offline-build">Build from source</a>
  &nbsp; · &nbsp; <a href="#license-and-credits">Credits</a>
</p>

Chaser brings the interfaces that Xbox Series software expects to a Windows PC. It loads a supported executable, provides console services, translates graphics work to Direct3D 12 and connects the application to Windows audio, storage and input devices. The portable launcher handles setup, hardware checks, controls and performance profiles.

Chaser builds on [VODKA](https://github.com/skuza-oss/vodka). Our focus is consistent frame delivery on consumer hardware, especially where limited VRAM and first-time shader compilation interrupt play.

## What changed

**1.0.6.1** pairs the redesigned launcher with an updated engine. **F9** cycles performance views and **F10** opens settings. The Chaser panel separates native FPS from estimated presentation rate under frame generation. This update also changes frame pacing, pipeline preparation under memory pressure and GPU resource lifetimes. [Release notes](https://github.com/RGB-Outl4w/Chaser/releases/tag/v1.0.6.1)

**1.0.6** introduced the six-page launcher, capability-aware presets and manual PortWatch setup.

**1.0.5 · Shader Recovery Update** added offline discovery, personal ZIP backups and verified restore. Keep your existing shader folder, `User`, `Storage`, mods and caches in place. [Release notes](https://github.com/RGB-Outl4w/Chaser/releases/tag/v1.0.5)

**1.0.4.1** added a [Mods tab](https://github.com/RGB-Outl4w/Chaser/blob/v1.0.5/chaser-launcher/README.en.md#mods), NVIDIA Reflex 2 Frame Warp, DLSS Ray Reconstruction and additional generation multipliers on supported hardware. **Advanced → World and camera** includes draw distance, pedestrians, traffic, first person and optional weather and rain fixes. The default remains 30 rendered FPS with generation off. These experiments still need gameplay comparisons.

**1.0.4** added comparison profiles for DLAA, DLSS, memory use and Frame Generation, plus clearer crash reports. Full precompilation can retain fewer pipelines using recent sessions, adaptive selection or a prediction budget. The engine includes selected VODKA 0.8.0 and 0.8.1 changes. Keep your existing caches when upgrading.

## Compatibility today

The architecture can be extended to a variety of games. **Version 1.0.x supports one tested Xbox Series build.** The loader, import mappings, shader replacements and input profiles still depend on that build. A different executable, region or update can require new engineering and testing. Chaser checks the selected installation before launch.

Supply your own complete, lawfully obtained installation and compatible external shader files. Keep them outside this repository. The update includes the launcher and engine and relies on your existing runtime libraries. It contains no game, system image, saves, screenshots or compiled replacement pack.

## Start playing

1. If you need the original runtime libraries, start with the [1.0.5 base package](https://github.com/RGB-Outl4w/Chaser/releases/tag/v1.0.5). Close Chaser and the game. Back up `User`, `Storage`, the launcher and `Engine/ChaserHost.exe`. Extract the 1.0.6.1 ZIP, then drag the **contents** of Chaser-win-x64 into the folder containing your existing Chaser.exe. Merge folders and replace matching files. Keep the remaining Engine files, Components, license notices and local shaders. The 1.0.6 updater expects a different package layout.
2. Run **Chaser.exe** as a normal user. Hold Shift to bypass direct launch. Confirm that the launcher shows **1.0.6.1**.
3. Open **Settings**. Select the external executable with **Find game**. Leave its libraries, manifest and archives together.
4. If shaders are missing, choose **Find Shaders** or browse to your compatible `shader-replace` folder. Choose **Settings → Import ZIP** to restore a personal backup. See [offline shader recovery](https://github.com/RGB-Outl4w/Chaser/blob/v1.0.6.1/chaser-launcher/README.en.md#local-shader-recovery).
5. Press **Check again**, resolve any blocking messages, keep your existing profile or start with **Balanced** and press **Play**. The first launch can take longer while caches populate. Use **Alt+F4** for a normal exit and allow the launcher to finish recording the session.

**NVIDIA stability** — If the launcher offers **Apply stability fix**, you can enable a larger shader heap for ChaserHost.exe. This change persists in the NVIDIA application profile. It may require administrator approval. See [setup and rollback](https://github.com/RGB-Outl4w/Chaser/blob/v1.0.5/chaser-launcher/README.en.md#nvidia-stability-and-optional-experiments).

**Existing players** should back up saves before first launch. A new instance starts with independent data. **Settings → Use Story data** connects an existing Story profile in place. Both launchers will then write to the same saves. Run only one at a time. If you have already copied your saves into the new instance, leave its storage location unchanged.

### Hardware and software

| Component | What to check |
| --- | --- |
| Windows | Windows 10 or 11 x64, .NET Framework 4.8 or newer and the Visual C++ v14 x64 runtime |
| CPU | AVX2 support. The reference machine uses an eight-core Ryzen 7 7800X3D |
| Graphics | Current Direct3D 12 drivers, enhanced barriers and Shader Model 6.6. Check mesh shader support under **Settings → Hardware**. Some objects may be missing without it. The tested presets use GeForce RTX hardware ray tracing and DLSS |
| Memory | Reference system with 32 GiB RAM and an 8 GiB RTX 5060. Leave room for Windows commit and other applications |
| Storage | About 235 MiB extracted with the bundled graphics components. Keep 16 GiB free for a new instance, excluding the game and any developer tools |

These are the tested conditions and prerequisites. Hardware detection alone cannot predict performance. On systems with multiple GPUs, check the rendering adapter in **Advanced**. The adapter driving the display can be different.

### Choose a profile

**Balanced** is the starting choice for new users. Performance, Balanced and Quality adapt to the selected adapter. Review the effective settings on Home. Hardware-specific and custom profiles remain separate. The table shows earlier measurements on the RTX reference system. Your actual resolution can vary.

| Profile | Measured internal resolution at 1080p | Use it when… |
| --- | --- | --- |
| Performance | 1120 × 624 | GPU load or VRAM pressure is high |
| Balanced | 1280 × 720 | Starting on the reference configuration |
| Quality | 1472 × 832 | You prefer more fine detail and have GPU headroom |
| Custom | User selection | You want to tune individual settings or compare configurations |

The presets target **30 rendered FPS**. Each frame has about 33.3 ms at that rate. Scene complexity, cold caches and driver behavior can push frame times higher. Frame Generation and Frame Warp are disabled in the tested configuration. A generated frame does not advance simulation or input.

- **Advanced → Experimental** offers full pipeline precompilation and 2× Frame Generation through NVIDIA DLSS, AMD FSR, Intel XeSS or OptiScaler + FSR. Supported RTX 50 and Intel Arc GPUs can also try 3× or 4× with DLSS and XeSS respectively. Both features default to Off. The Windows ZIP includes the four generation backends. Frame Warp and Ray Reconstruction use [separate optional downloads](https://github.com/RGB-Outl4w/Chaser/blob/v1.0.5/chaser-launcher/README.en.md#frame-warp-and-ray-reconstruction). Select one method and choose **Check or set up** to verify and install its files locally. See [setup and GPU requirements](https://github.com/RGB-Outl4w/Chaser/blob/v1.0.5/chaser-launcher/README.en.md#experimental-frame-generation).
- **Advanced → Upscaler** also offers experimental AMD FSR upscaling. It can run independently of Frame Generation.
- **Advanced** lets you preview changes, check dependencies, select an adapter and manage profiles. Keep a working profile while experimenting.
- **Controls** supports keyboard and mouse, controller input, contextual remapping, prompt overrides and conflict warnings. The in-game control scheme must match the selected layout.
- **Performance** shows local session results, including frame-time tails, startup, memory peaks and pipeline waits. Compare the same route with the same cache state. The first visit and a warm repeat answer different questions.
- **F10** opens the in-game panel. The optional Chaser theme is experimental. Panel labels are currently English.

### Using mods

1. Back up your saves. Open **Mods** and drop one extracted Windows x64 DLL or ASI onto the tab. Choose **Install mod** to browse instead.
2. Enable or disable individual plugins. Choose **Update** and pick a newer file with the same name. **Restore plugin** brings back the latest backup.
3. Select **Play with mods** and review the files for this run. Regular **Play** skips plugins. Disable OptiScaler before a modded launch.

Only install trusted plugins. They run with your Windows permissions and may change saves or load other files. Compatibility with PC mods varies. The launcher manages local files and has no online mod catalog.

## Files, space and upgrades

| Location | Contents | Retention |
| --- | --- | --- |
| `Chaser.exe`, `Engine\`, `Languages\` | Replaceable program files | Update as a set |
| `User\` | Launcher preferences, instances, profiles, bindings, session summaries and optional mods | Back up before an upgrade |
| `Storage\<id>\data\` | Local progress and per-instance settings | Keep and back up |
| `Storage\<id>\cache\` | Decoded streaming data, shader translations, pipelines and prepared images | Reusable across compatible runs. Rebuilding can cause stutter |

One measured Story profile used **3.25 GiB**. A first file check prepared about 117 MiB and initial setup reached about 482 MiB. The decoded cache can grow to 8 GiB by default. These figures describe different stages of use and should not be added together. The [player guide](https://github.com/RGB-Outl4w/Chaser/blob/v1.0.5/chaser-launcher/README.en.md#disk-space) breaks down individual folders.

The launcher checks the actual storage and settings drives. At default settings it warns below 16 GiB and blocks a fresh launch below 4.5 GiB. It accounts for existing caches, checks space during play and leaves user data intact. Changing the storage path selects a different folder without moving your existing files.

If you selected external storage, back up that location separately. For rollback, close the game and Chaser and restore your backed-up launcher and engine together. Keep any more recent saves.

## How Chaser works

| Area | Source | Responsibility |
| --- | --- | --- |
| Boot and execution | [Host](apps/larp), [loader](crates/larp-loader), [PE](crates/larp-pe) | Inspect the executable, map it into the process and resolve imports |
| Console services | [HLE](crates/larp-hle), [title integrations](crates/larp-game) | Provide Windows implementations of console-facing services and isolate build-specific behavior |
| Graphics | [GPU](crates/larp-gpu), [shaders](crates/larp-shader), [pipelines](crates/larp-pipeline) | Translate shaders, track resources, record D3D12 commands and reuse compiled pipelines |
| Codecs and storage | [Formats](crates/larp-formats), [Opus](crates/larp-opus), [DEFLATE](crates/larp-deflate) | Decode data and audio used by the runtime |
| User experience | [Chaser launcher](chaser-launcher), [scripts](scripts) | Validate setup, manage settings, start the host and report session results |

Chaser Adaptive can record timing or prepare one graphics pipeline that caused a repeat wait in two clean sessions. A first encounter can still require compilation. The optional GPU trials cover early NVIDIA cache trimming, smaller heaps, draw buffer reuse and ray tracing resource lifetime. See the [player guide](https://github.com/RGB-Outl4w/Chaser/blob/v1.0.5/chaser-launcher/README.en.md) for requirements, measurements and rollback.

## Build and test

For version 1.0.6.1, start with [the tagged source](https://github.com/RGB-Outl4w/Chaser/tree/v1.0.6.1) or the [matching source archive](https://github.com/RGB-Outl4w/Chaser/releases/download/v1.0.6.1/Chaser-1.0.6.1-win-x64-source.zip). Follow the [offline build instructions](https://github.com/RGB-Outl4w/Chaser/tree/v1.0.6.1#offline-build) to prepare your Windows toolchain and locked dependencies.

```powershell
.\scripts\build-engine.ps1
.\scripts\build-chaser-launcher.ps1 -Output 'D:\Builds\Chaser-win-x64'
```

Use the resulting launcher and engine together with the original support libraries. The [shader inventory](https://github.com/RGB-Outl4w/Chaser/blob/v1.0.6.1/chaser-launcher/external.inventory) lists verified filenames and hashes.

### Development checks on main

The following checks use the development checkout and its separate fixtures.

```powershell
cargo test --locked -p larp-gpu --features chaser --lib -- shader_replace
cargo test --locked -p larp-shader --test shadow_atlas
.\scripts\test-chaser-settings.ps1
```

For local development with external fixtures, set `CHASER_SHADER_ROOT` to an absolute directory outside the checkout containing `replace\` and, for the optional hardware tests, `chaser-bindings\`. The external atlas test is opt-in. Set `CHASER_TITLE` or pass `-Title` to the development script. Use an isolated test profile for gameplay tests. Keep these paths out of commits.

For isolated development runs, leave experimental variables unset for the standard configuration. Examples include the following options.

- `CHASER_COMPACT_HEAPS=1` uses smaller card heaps and separate geometry heaps on cards with less than 10 GiB of dedicated memory. It also limits idle scratch memory per size and separates fixed prebuilt ray tracing slabs on tight budgets. Compare memory pressure and allocation stalls on the same route.
- `LARP_DSP_SIMD=1` enables the AVX2 and FMA audio convolution path on supported x64 processors. Fused operations can change rounding.

## Reporting problems

Open **Performance → Troubleshoot** on a failed session and choose **Copy diagnostic report**. The report stays local until you share it.

Include the Chaser version, Windows version, GPU and driver, preset, output resolution, a short reproduction and whether the cache was cold or warm. For a performance report include observed frame times or the launcher's numeric export. Review diagnostics for personal information. Never attach game files, screenshots, saves, caches, captures, dumps, keys or proprietary shader payloads.

## License and credits

**[VODKA](https://github.com/skuza-oss/vodka)** is the foundation of Chaser. Thank you to **skuza and the VODKA contributors** for the codebase Chaser was built from, the Windows runtime, rendering work, tooling and the public record of fixes and experiments. Chaser is an independent fork. The [VODKA v0.7.6 README and original credits](https://github.com/skuza-oss/vodka/blob/0f331e0875b1fec4acfb663a098a4d4bd7bc0fdc/README.md#license-and-credits) document the lineage behind this work.

Selected changes from [VODKA v0.7.7 and its contributors](https://github.com/skuza-oss/vodka/releases/tag/v0.7.7) cover frame pacing, resource lifetimes, memory use, audio and shader discovery. The [v0.8.0 engine changes](https://github.com/skuza-oss/vodka/tree/7fc1ea06e380a0159d895c24743615d24f23bcdc) and [v0.8.1 launcher fixes](https://github.com/skuza-oss/vodka/tree/da4549a766325faecbd58d7c0b830b1614d2b44b) also informed Chaser's streaming, GPU scheduling, rendering and Windows DLL search changes.

The optional rain fix adapts [VODKA’s implementation](https://github.com/skuza-oss/vodka/blob/da4549a766325faecbd58d7c0b830b1614d2b44b/apps/larp/src/rain.rs) by kGierek and the VODKA contributors, based on work by Enlil and KetcappDev. Chaser selects it at launch and shares the dynamic weather hook when available.

Thanks to skuzadev, v8816, CHampppppppp, akaydesu, QuantumOracle, liandraraiane, Finesse9x, Htaie, PengVIn, EmanuelErnesto, faisalkindi, slashkeyvalue, silverspell03, hodenbaer, hombx, HombaGay420, iGlideForever, Vukolak, CoverRat, mirjomi, VGLALALA, andrewpozdnakov7-jpg, Kal0s-design and the contributors to Tequila, larp-more-better and LarpCity for the original fixes and investigations.

Keep your cache folder when updating. The cache format and external shader inventory are unchanged. Shader translation changes can rebuild shaders and pipelines on first use. Compatible driver entries remain available.

### Foundations and community projects

- **[VIctory](https://github.com/Marvisak/VIctory)** by **Marvisak and contributors** established the Xbox Series compatibility layer. **[XCL](https://github.com/ivall/xcl)** by **ivall and contributors** helped establish how software should behave.
- **[CNF larp](https://github.com/roystonfernz21/CNF-larp-GTA-6)** by **roystonfernz21 and contributors** supplied the base inherited by VODKA. **[Community Enhanced larp](https://github.com/gamingwithhomie/larp)** by **gamingwithhomie and contributors** advanced save recovery, synchronization, decoding and graphics correctness.
- **[LarpCity](https://github.com/larpcity/larp)** and the [community maintainers](https://github.com/gamingwithhomie69/larpcity) contributed extensive work on scheduling, graphics, ray tracing and shader correctness.
- **[Darner](https://git.gtahub.st/TrustNo1/Darner)** by **TrustNo1 and contributors** advanced mouse input, bindings, menus and benchmarking. **VIda** and **ZiZc3’s VI-Patch** contributed to the post-processing work carried through Darner.
- **[VI-Ultrawide](https://github.com/outcome/VI-Ultrawide)** by **outcome** enabled wider aspect ratios and HUD scaling. **[OceanDrive](https://oceanport.site/SpaYco/OceanDrive)** by **SpaYco and contributors** developed asynchronous compilation paths, diagnostics and upscaling fallbacks.
- **GIMZZY** contributed audio scheduling and buffering, memory management, GPU overlap and shader improvements. **[DropItLikeItsHot](https://github.com/RicerBoy/DropItLikeItsHot)** by **RicerBoy**, **[MiniXS](https://github.com/Androtim/MiniXS)** by **Androtim**, and **[Boxon](https://github.com/CaullenOmdahl/Boxon)** contributed resource tracking, descriptor and pacing fixes.
- **[Universal MFG-Unlocker](https://github.com/dashdogy/MFG-Unlocker)** by **dashdogy** informed upstream frame-generation support. The portable Chaser player does not bundle it.

### Individual upstream contributions

VODKA also acknowledges the following people. Their work ranges from direct code to designs, reports and hardware-specific investigations. Some changes remain upstream or experimental.

- **[frizzynero](https://github.com/nerofrizzy)** worked on cache reliability and shadow packing. **[oVolkra](https://github.com/skuza-oss/vodka/pull/991)** corrected 3D mip layouts. **[wh0am-i](https://github.com/skuza-oss/vodka/pull/1314)** designed pipeline history reuse across configurations.
- **[borxR](https://github.com/skuza-oss/vodka/pull/1324)** improved save validation. **[YCX81](https://github.com/skuza-oss/vodka/pull/1327)** improved import diagnostics. **[CreativeNa](https://github.com/skuza-oss/vodka/issues/1323)** identified a shader compiler issue.
- **[VGLALALA](https://github.com/VGLALALA/vodka-rdna/pull/63)** investigated Radeon shader behavior. **[geektechniquestudios](https://github.com/larpcity/larp/pull/2998)** developed a fog bounds correction that **[rinsrevenge](https://github.com/skuza-oss/vodka/pull/404)** brought to VODKA.

### Distribution

Chaser is licensed under **GPL-3.0-or-later**. See [LICENSE](LICENSE). Keep the matching source archive, build scripts and applicable notices available with each binary release. Preserve upstream copyright and license statements. See [GPLv3 section 6](https://www.gnu.org/licenses/gpl-3.0.html#section6).

Thanks to the maintainers of Rust and its crates, Xiph.Org and the Opus contributors, Eric Biggers and the libdeflate contributors, AMD GPUOpen, SDL, Microsoft and NVIDIA. Third-party components retain their own licenses. The portable build identifies its dependencies in [NOTICES.txt](https://github.com/RGB-Outl4w/Chaser/blob/v1.0.5/chaser-launcher/NOTICES.txt).
