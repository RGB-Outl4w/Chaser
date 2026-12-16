# Chaser direct binding test inputs

The repository keeps only 16 binding declarations. The four optional external compute programs and the declarations come from the [VODKA v0.7.4 source tree](https://github.com/skuza-oss/vodka/tree/18b1fcf3b8c035ccab46975557cbe4fde0d71f6b/shaders/replace) under GPL-3.0-or-later. They are inputs for [the Phase 10C.4 tests](../../crates/larp-gpu/src/shader_replace/bindings.rs). They do not belong in the VSH1 runtime pack. Some introductory HLSL comments still describe the original table buffers. Use the actual declarations and compiled PSV records for register coverage.

Each `<hash>.compute.hlsl` needs four matching files. The suffixes `.cbvs` and `.srvs` map root descriptors to guest table entries. The latter also names word 7 for byte offsets. The suffixes `.tsrvs` and `.tuavs` describe one-view descriptor tables. Set `CHASER_SHADER_ROOT` to an external directory containing `replace` for the ordinary sources and `chaser-bindings` for the four alternative HLSL programs. Keep the 16 declarations here.

From the workspace root on Windows, run the CPU checks with

```powershell
cargo test -p larp-gpu --features chaser --lib --locked --offline -- shader_replace
```

With a hardware D3D12 device, a local Windows SDK compiler and an existing isolated 063 cache, include the two opt-in checks. Set `DXC` to the installed compiler if it is absent from PATH.

```powershell
$env:DXC = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\dxc.exe'
cargo test -p larp-gpu --features chaser --lib --locked --offline -- shader_replace --include-ignored --nocapture
```

The hardware test uses a new temporary directory, creates pipelines and removes the scratch directory on success. It never submits a dispatch. The cache check reads one VSH1 compute record, creates an unpromoted VSH5 fixture in memory and checks the original file again. These checks cover bindings and pipeline creation. Gameplay equivalence requires a separate rendering comparison.

## Temporal GI trial on test 063

The Chaser feature has a separate, default-off test for `34fb51b8a0312e82`. It keeps the ordinary bind, including its uploads, transitions and list lifetimes. One alternative compute pipeline borrows those bindings. Its addresses and table handles are checked again on every direct dispatch. Neither VSH1 nor the ordinary pipeline cache stores promoted data.

Use the diagnostic build and a fresh PowerShell session. [The staging script](../../scripts/chaser-temporal-pack.ps1) compiles only the temporal shader with the installed DXC and copies its four declarations into a unique directory outside the checkout.

```powershell
.\scripts\chaser.ps1 Build
.\scripts\chaser.ps1 Check -TestProfile -TestVariant 063
$env:CHASER_TEMPORAL_PACK = .\scripts\chaser-temporal-pack.ps1
$env:CHASER_TEMPORAL_GI = 'probe'
$env:LARP_HEAP_DIRECT = '0'
$env:LARP_SEND_AS_PREPARED_MIN_WEIGHT = '256'
.\scripts\chaser.ps1 Play -TestProfile -TestVariant 063 -StabilitySeconds 100 -FidelityCheck -FidelityFrames 1050,1350,1650,1800,1950,2100
```

In the Play log, `Chaser temporal GI ready` indicates PSO creation. Check `Chaser temporal GI binds` for actual coverage. `ready` counts complete bindings, `applied` counts switches and `fallback` counts rejected sets by reason. Probe mode leaves ordinary rendering active. For the single-shader experiment, set `CHASER_TEMPORAL_GI` to `on` and repeat the same guarded command. Close the shell to discard the overrides. An absent switch, unexpected ordinary replacement, incompatible DXIL, rejected layout or missing sidecar keeps the normal path. Never install this pack into `shader-replace`.
