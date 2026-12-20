# Chaser 1.0.4.1 · Windows x64

[Русская инструкция](README.ru.md) · [License](LICENSE.txt) · [Component notices](NOTICES.txt)

## First launch

1. **Extract the whole ZIP** into an empty, writable folder on a local SSD, for example `D:\Games\Chaser`. Leave **16 GiB free** for a new instance after extraction. Avoid Program Files, synced folders, the game directory and source checkouts. Keep the files together. Make a shortcut to `Chaser.exe` if you like.
2. Run **Chaser.exe** as a normal user. Change language at the bottom left. The launcher checks the engine, graphics adapters, primary display, memory, storage, game build and required imports. For setup, open **Settings**.
3. In **Find game**, select `game_scarlett_master.exe` in your own complete external Series X 1.0.2.1 installation. Keep its manifest, libraries and archives together. The game stays outside Chaser.
4. If shaders are missing, click **Prepare automatically** and review the download prompt. No SDK installation is required. Chaser verifies the result and checks readiness again. See [shader setup](#external-shader-files) for manual options. Existing Story users should read [Existing progress](#existing-progress) **before pressing Play**.
5. Start with **Balanced** and **Play**. On a new save the game asks for initial preferences, including navigation. Confirm your choice with **Enter** or **A**. A short hold may help. On the notices screen, use the arrows to select Next. Wait for the first loading sequence. Chaser can still compile pipelines while you play. Keep compatible caches for faster subsequent launches.

### Requirements

Use Windows 10/11 x64 with an AVX2 CPU, current D3D12 drivers, Shader Model 6.6, [.NET Framework 4.8 or later](https://dotnet.microsoft.com/en-us/download/dotnet-framework/net48) and the [Visual C++ v14 x64 runtime](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist). Automatic setup requires internet access only while downloading files.

The tested PC has a Ryzen 7 7800X3D and an RTX 5060 with 8 GiB. The measurements below use GeForce RTX, DLSS and hardware ray tracing. Pick the discrete adapter in **Advanced** if necessary. Settings lists the rendering device and the GPU driving the primary display separately. For other hardware review the compatibility messages before launching. The game upscaler, Reflex off and RT off are available as custom options where supported. Other GPUs have not been qualified for these presets.

Check **Settings → Hardware → Rendering device** for mesh shader support. Some objects may be missing on a GPU without this feature, even if it supports Shader Model 6.6. You can still try that GPU or choose another one.

### External shader files

Chaser includes no game files or replacement shader payloads. If a valid pack is already selected, keep it in place. You can play offline after setup.

**First installation** — Choose **Settings → Prepare automatically** after selecting the game. With your permission Chaser downloads the pinned VODKA source ZIP from GitHub. It uses a verified local DXC if available. Otherwise, review the [Microsoft SDK terms](https://aka.ms/WinSDKLicenseURL) and click **Accept and download** for a temporary compiler from [Microsoft’s NuGet package](https://www.nuget.org/packages/Microsoft.Windows.SDK.CPP/10.0.26100.7705). No installer, admin access or game upload is needed.

Leave 512 MiB free on the Local AppData drive. Downloads normally total about 24 MiB (12 MiB with a matching SDK). If the server requires the full package, allow about 165 MiB of network traffic. Wait while Chaser checks 183 inputs, compiles 108 shaders and verifies 177 output files. It selects the verified folder automatically. About 7 MiB stays in `%LOCALAPPDATA%\Chaser\ShaderPacks`. Temporary downloads are removed on completion, failure or cancellation.

**If setup stops** — Retry after checking disk space and connectivity to GitHub and NuGet. You can cancel and use either manual option below. A previously selected folder stays intact. The game may still compile its own pipelines on first use.

- **Existing installation** — Chaser looks for a compatible external Story build automatically. Otherwise use **Settings → Browse** and select its `shader-replace` directory. For Story it is usually `%LOCALAPPDATA%\Chaser\Story\<build>\target\chaser\shader-replace`. Use the complete matching set of 108 compiled replacements, 64 `.views` and 5 `.interface` files. A newer unrelated pack may have a different layout.
- **Manual ZIP setup** — Use the [matching VODKA source ZIP](https://github.com/skuza-oss/vodka/archive/d29b40a85bc365f48fc734868b724cc357fd8242.zip) and the [Windows SDK](https://learn.microsoft.com/en-us/windows/apps/windows-sdk/downloads) with x64 DirectX tools in `Windows Kits\10\bin\10.0.26100.0\x64`. The tested DXC file version is `1.8.2502.11`. Choose **Settings → Build from ZIP** and select the source ZIP directly. Chaser checks the expected input hashes, builds locally with the installed compiler and verifies every result before switching. It never runs programs from the ZIP. Leave 512 MiB free on the Local AppData drive for this step. The SDK and source download use additional space. The resulting external pack is about 7 MiB under `%LOCALAPPDATA%\Chaser\ShaderPacks`. Normal play is offline.

### Existing progress

A new instance starts with separate saves. **Settings → Use Story data** connects the old `%LOCALAPPDATA%\Chaser\Story\data` and `cache` in place after confirmation. Play will then write to the same saves. Close the other launcher first and back up your data. Choosing a different storage location switches folders without moving, copying or erasing the original. Select an empty folder for a new start or the parent of an existing Chaser `data` and `cache` pair. Keep one storage location per instance.

## Disk space

GiB and MiB use powers of 1024. The extracted Windows package takes about 235 MiB including the optional graphics libraries. The game, driver caches and optional SDK are separate. The first successful file check created about **117 MiB** of cache before Play. Starting the game and stopping in the initial setup menus left about **482 MiB** of cache in total. A real Story installation used **3.25 GiB** including its older launcher build. The figures below describe one established instance and can grow as new areas load.

| Location beside Chaser.exe | Contents | Measured size or allowance |
|---|---|---|
| `Engine\` and `Languages\` | Replaceable runtime, licenses and English/Russian strings | About 91 MiB together, included in the download |
| `User\` | Paths, launcher preferences, profiles, key bindings, last working settings and optional session counters | A few KiB for one profile and three sessions. Allow 128 MiB of free space |
| `Storage\<id>\data\` | Saves, game settings, temporary state and a short fault category if needed | About 2.3 MiB in Story. Back this up |
| `Storage\<id>\cache\dstorage\` | Decoded streaming data and its index | 1.67 GiB measured. Default data cap 8 GiB, up to 512 MiB of additions per run |
| `Storage\<id>\cache\shaders\` | Local shader translations | 0.59 GiB measured |
| `Storage\<id>\cache\pipelines\` | Compiled pipelines and warmup history | 0.78 GiB measured |
| `Storage\<id>\cache\images\` | Prepared runtime images | 0.11 GiB measured |

`Storage\<id>` is the default location. With external storage these two subfolders live there instead. Each additional instance can grow independently. The launcher only shows the estimated size of active caches. Backups such as `cache-kept-*` still occupy disk space.

**Space protection** checks the actual storage and settings volumes. A new default instance warns below **16 GiB** and blocks below **4.5 GiB** of available storage. Existing cache data reduces the growth estimate, down to a 4 GiB recommendation and a 2 GiB floor. The settings drive warns below 512 MiB and blocks below 128 MiB. Chaser checks again before starting and warns during play if storage drops below 2 GiB. Save and exit normally if that happens. Chaser never deletes files to make room. These figures are planning margins. Windows, the driver and other applications can also consume space.

For a smaller allowance use **Advanced → Decoded disk cache**. A lower cap leaves existing data intact. Check **Performance** for free space and the current estimate. Close memory-intensive programs if RAM or Windows commit is low. The tested starting point is 18,500 MiB available RAM and 29 GiB free commit.

## Playing and configuring

- **Presets** on the RTX reference PC target 30 rendered FPS with 1080p output, RT and DLSS model M. The measured input sizes were 1120×624 for Performance, 1280×720 for Balanced and 1472×832 for Quality. Clearer detail can cost time and VRAM. A demanding road test averaged about 25 rendered FPS. No generated frames are enabled.
- **Advanced** shows changes, dependencies, VRAM estimates and reversible reductions. Save before closing or confirm on Play. Changes take effect at the next launch. Observer, query reuse and the Chaser F10 theme are optional experiments. In **Settings** you can duplicate, compare, rename, export and import profiles. Exported profiles omit personal paths, names and saves.
- **Controls** offers Auto, keyboard and mouse, Xbox or PlayStation prompts. Use Classic in the game for Hybrid or RDR2-inspired and Default for Standard. Choose a context to remap shared actions. With keyboard driving enabled, W/S accelerate and brake. Auto switches icons with input.
- At player selection, press Enter or A, or click the **PLAYER** prompt. If the screen has just appeared, give it a moment to finish loading. F10 opens and closes the in-game settings panel. The panel uses English in both launcher languages. Change entries marked “launcher” in Chaser before the next start.
- In the launcher use Tab, arrows, Enter, Esc, Ctrl+1 through Ctrl+5, Ctrl+S, Ctrl+Z and Ctrl+Enter. With an XInput controller use the D-pad, A/B, LB/RB for pages and Start to launch. To bypass **Launch directly**, hold Shift while starting Chaser or run `Chaser.exe --setup`.
- **Performance** shows local native intervals, p99, long frames, compile waits and sampled memory. Sessions include menus and loading. Display cadence is unmeasured. CSV export contains numeric metrics only. Turn off local history in Settings to stop saving future summaries. No account or automatic uploads.

**More presets** previews additional 1080p profiles, single-setting comparisons and experiments for your adapter. The list skips settings already in use. Duplicate your profile in Settings to keep a reference. When you select Frame Generation or FSR, choose **Check or set up** on Presets to verify the included components.

**Choosing a preset** shows exactly what will change. On supported non-RTX adapters choose Balanced for the game upscaler. Performance and Quality use experimental FSR on those adapters. Preset buttons turn off unsupported hardware ray tracing. Imported and saved settings stay unchanged until you accept and save.

**Split lighting passes** distributes lighting across CPU threads. Check mirrors and shadows in motion. **Frame pacing catch-up** lets a short wait use the latest missed tick. **Warm start** under pipeline workers can add workers during full precompilation when cache hits and memory allow. These experiments are off by default. Try one at a time and switch back if motion or image quality worsens.

**Adaptive** under **Keep fewer pipelines in RAM** is experimental. It extends **Last session** with previously drawn pipelines that caused waits of 50 ms or more. The launcher ranks up to 192 slow keys from your cache. It requires full precompilation and works independently of Pipeline assist. With no valid recent session it uses **On**. New areas may still stutter.

**Predictive** is experimental. It prioritizes slow draws and the last session, then fills spare slots with previously drawn variants of common mesh states. Without a recent session it uses capped draw history. The 1,600-key budget estimates 400 MiB for graphics preload. Actual driver and total game memory vary. Requires full precompilation.

**Last session** under **Keep fewer pipelines in RAM** is experimental. Enable full precompilation and exit normally after playing. The next launch favors graphics pipelines from that session. The first run uses **On** behavior. Loading a different area can introduce stalls. Switch back to **On** to use the full draw history. The cache stays intact.

**Lower RAM** caches repeated zlib reads up to 128 MiB. This may require extra decoding. Pipeline preparation stays unchanged. With full precompilation enabled, **Keep fewer pipelines in RAM** skips retaining unused shadow variants. This can add first-use stalls. **Lower VRAM** reduces texture detail by one step. Try these separately on the same route with a warm cache. Compare peak working set, available RAM, GPU memory and frame times in Performance. Private memory includes allocations that may be outside physical RAM.

## Exit, recovery and updates

Exit the game with **Alt+F4** and wait for Chaser to return. Avoid closing processes through Task Manager. An interrupted launch opens recovery. Review **Settings → Last working profile** before applying it. A session closed before renderer verification leaves the previous working profile intact.

If the selected profile is missing or damaged, Chaser offers to create a copy of the last working profile, or Balanced if you have no working backup. Confirm to review the copy in Settings. Chaser leaves the old file and saves in place and skips direct launch during recovery.

For an upgrade, close both programs and copy the **contents** of the new player folder over the old one. Keep `User`, `Storage` and any external folders. If Chaser reports unexpected engine files, rename only `Engine` to a backup and extract the complete player ZIP again. For a genuinely incompatible cache, **Start a new cache** keeps the old folder on disk and starts a separate cache. Leave room for both. Never ship a used installation, personal logs, game content or saves. The separate source ZIP is for developers.

Keep your cache when upgrading from 1.0.3. Shader translation changes can trigger a one-time shader and pipeline rebuild. Compatible driver entries remain available.

## NVIDIA stability and optional experiments

On NVIDIA, the launcher checks the driver profile for `ChaserHost.exe`. If the larger shader heap is missing, the launcher offers **Apply stability fix**. You can decline and return to **Settings → NVIDIA stability**. Windows may ask for administrator approval for the profile command. Chaser reads the result back. A missing or unverifiable setting does not block Play.

This workaround helped on one RTX 5060 after repeated DXGI device losses. It cannot prevent every crash. It persists outside the portable folder. To undo, restore your previous application profile or remove only the ChaserHost.exe association from the newly created `Chaser (ChaserHost.exe)` profile (`larp` in earlier versions) using a driver profile editor. For an existing custom profile, restore the original value of setting `0x001ABC0F` (the workaround adds bit `0x40000000`). Leave global settings and other applications intact. For a repeat crash, note the exit code and any GetDeviceRemovedReason code in Performance.

The options below are off by default in **Advanced → Experimental**. If an experiment needs different settings, review the proposed changes before accepting. **Undo** restores your previous selection before you save. After saving, switching the experiment off leaves the other settings in place. Changes apply on the next launch. Test one change at a time in the same scene with a warm cache.

- **Chaser Adaptive** offers timing observation or **Pipeline assist**. Assist looks for graphics pipelines that blocked for 10–49 ms in two clean sessions with matching settings. It may queue one of them during an idle period on the next run. Busy queues, low memory or missing inputs cancel the attempt. The private cache keeps up to 64 identifiers and wait times. Assist requires selective startup, a cap of 30 FPS, Frame Generation off and the GPU experiment off.
  **Performance** shows how long the worker took and whether the pipeline was ready at the first draw request. The game may never request a prepared pipeline. Worker time alone cannot tell you how much waiting the game avoided.
- Under **GPU experiment**, **Early NVIDIA cache trim** adds three early passes over this process’s mapped NVIDIA shader cache. It may free RAM during loading. It preserves all cache files. Reloading pages can cost time. The reported duration is background work and may overlap rendering. This option also works with Frame Generation.
- The other GPU experiments require a 30 FPS cap with Frame Generation off. The **Compact heaps** option uses smaller memory blocks on discrete cards under 10 GiB. **Reuse draw buffers** can reduce allocations but retain more memory. With **RT lifetime checks**, Chaser keeps resources alive until readers finish and rejects stale updates. This requires hardware ray tracing.
- **Reuse occlusion queries** lets Chaser reuse query blocks after the GPU finishes with them. It can reduce allocations. Frame times varied in testing. **Performance** shows whether the pool supplied a block.
- **Audio reverb (AVX2)** uses AVX2 and FMA for reverb. CPUs without both features keep the standard processing mode. Rounding can differ. Switch this off if the sound changes. After a normal exit, **Performance** shows whether any audio block used AVX2.
- **Performance** reports observed activity and assist decisions separately from requested settings. Compare p95, p99, intervals of at least 100 and 250 ms, the longest run at or above 40 ms, VRAM and compile waits. These are native intervals and include loading. Keep a working native profile for recovery.

- **Precompile all available pipelines** moves more compilation into loading. It can take several minutes and use several GiB of cache. The available set depends on your previous sessions. Some new variants can still stall. Switch off to resume selective startup without deleting the cache.

### Experimental Frame Generation

Use **Advanced → Jump to section → Experimental**. Select one method. DLSS offers 2× on RTX 40/50 and up to 4× on supported RTX 50 GPUs. XeSS offers up to 4× on supported Intel Arc GPUs. Available multipliers depend on the driver and runtime. Keep the 30 FPS cap, HDR off and VSync off. **Review changes** previews compatible settings before you save them. At a 30 FPS input, motion artifacts, lag, uneven pacing and crashes are possible. Start with generation off.

| Method | Input and requirements | Version and manual import folder |
|---|---|---|
| NVIDIA DLSS | GeForce RTX 40/50, DLSS and Reflex On or Boost | [Streamline 2.14.16](https://github.com/NVIDIA-RTX/Streamline/releases/tag/v2.14.16) · bin/x64 |
| AMD FSR | DLSS or FSR upscaling | [FidelityFX SDK 2.4.0](https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/tree/7539ae8b6568ad29ed78a753404351daf3b5cca7/Kits/FidelityFX/signedbin) · Kits/FidelityFX/signedbin |
| Intel XeSS | DLSS or FSR upscaling. XeLL takes over from Reflex for this run | [XeSS SDK 3.0.2](https://github.com/intel/xess/releases/tag/v3.0.2) · bin |
| OptiScaler + FSR | DLSS input. An external plugin manages presentation and HUD handling | FidelityFX above, then the extracted [OptiScaler 0.9.5](https://github.com/optiscaler/OptiScaler/releases/tag/v0.9.5) folder |

If the chosen adapter cannot use the preset, **Advanced → Review changes** offers a compatible draft without enabling extra components. On RTX 20/30 start with DLSS model K and try AMD or Intel generation. For other vendors choose **AMD FSR** under Upscaler, disable Reflex and use the FidelityFX setup button. Turn off hardware RT if unsupported. FSR upscaling can also run without generation. DLAA requires DLSS. These combinations need testing on each GPU.

Choose **Check or set up → Use included files**. The Windows ZIP includes all four options in `Components`. Review the license in the indicated subfolder. Chaser verifies the selected DLLs and copies them into `User`. OptiScaler needs two confirmations, one for FidelityFX and one for the plugin. If you built a core-only package, extract the matching official release and select the folder listed above. Existing valid Streamline installs still work. For a failed verification move the indicated component folder aside and retry. Never place optional DLLs in Engine or the game directory. Do not run OptiScaler's game installer for Chaser. Chaser supplies a restricted configuration for its plugin, keeps ordinary mods off and never combines generators.

At launch, unavailable generation can be skipped explicitly. If FSR upscaling itself is missing, install FidelityFX or change Upscaler. **Performance** reports SDK signals separately from native intervals. A loaded plugin or a submitted frame cannot establish displayed cadence or latency. To return to the reference profile, disable generation and use DLSS. Hold Shift when opening Chaser to bypass direct launch.

### Frame Warp and Ray Reconstruction

Under **Advanced → Experimental**, turn on one option and choose **Check or set up**. These two NVIDIA libraries are separate downloads. Review the source and license before using them. Download the file, then select its containing folder in Chaser. The launcher checks the exact file hash before import and launch.

- [Reflex 2 Frame Warp 310.7](https://github.com/skuza-oss/vodka-runtimes/releases/tag/latewarp-310.7) uses `nvngx_latewarp.dll`. Try RTX with DLSS or FSR upscaling, first-person view and generation off. Start at 1.9°. The effect adjusts for recent camera movement. Larger angles can smear edges. Only DLSS generation can be combined with this option.
- [DLSS Ray Reconstruction 310.9.16](https://github.com/NVIDIA/DLSS/blob/9981c6350dc58c0ce21f024fd65e31e851c31689/lib/Windows_x86_64/rel/nvngx_dlssd.dll) uses `nvngx_dlssd.dll`. Choose DLSS and hardware ray tracing. Check reflections and shadows in motion.

Turn off OptiScaler for either option. **Performance** reports whether the host observed activity on at least one frame. A verified file alone cannot confirm support.

**Advanced → World and camera** includes experimental draw distance, pedestrian and vehicle density, first person, edge shading, dynamic weather and free-roam rain. Changes to density and distance can affect the scene. **Preparation and memory** includes texture bias, retained texture memory, async compute and recording threads. Keep defaults for comparisons. DRED is a separate diagnostic for graphics device loss.

### Mods

1. Back up your saves. Use **Mods → Install mod** or drop one extracted Windows x64 `.dll` or `.asi` onto the tab. Check the source and hash. Plugins can run arbitrary code with your permissions. File checks cannot establish trust or compatibility.
2. **Open folder** opens `User\Mods`. Add configuration files there if the plugin requires them, then **Refresh**. The library is shared by all profiles. All top-level DLL and ASI files are enabled. **Disable** moves a file under `Disabled`. Do not put plugins in `Engine`.
3. **Update** takes a new local file with the same name and preserves enabled state. **Remove** and **Update** keep old files under `Previous`. Use **Restore plugin** for the latest backup or manually import an older copy.
4. Turn off OptiScaler and choose **Play with mods**. Review the list every time. A plugin host such as ViceHook may load ASI files itself. Other mod formats, archives, automatic downloads and PC mod compatibility are outside this manager’s scope.

Regular **Play** and direct launch skip managed plugins. If startup fails, hold Shift while opening Chaser and try regular Play. Modded runs cannot replace your last working profile. This does not isolate saves from plugin changes.

### Troubleshooting a crash

If the GPU disconnects during shutdown, **Exit** can be zero. **Present** shows the error from displaying the frame. **GetDeviceRemovedReason** shows the driver’s reason when available.

Open **Details** at recovery or **Performance → Troubleshoot** on a failed session. Check the last stage, process exit, DirectX removal reason if reported, and memory samples. **Copy diagnostic report** copies fixed labels and numeric fields including adapter type and driver information where available. Review it before sharing. Nothing is uploaded. You can preview a retry without generation or restore a working profile. Sessions using Frame Generation, FSR upscaling, Pipeline assist, a GPU experiment, occlusion query reuse or AVX2 reverb leave that backup intact.
