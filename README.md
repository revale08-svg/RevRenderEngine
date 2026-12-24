# Rev RenderEngine

**Author:** Revale  
**Version:** 0.9.5  
**Target:** Space Engineers 1 (1.211+) — Pulsar Client Plugin

> [!WARNING]
> **First Draft / Early Public Release:** This is an initial public draft release. Expect rough edges, untested hardware or mod-list combinations, occasional bugs, and breaking config/API changes as the suite matures. Always back up your saves before testing, and please report issues with your `SpaceEngineers_*.log` and Pulsar `info.log`.

---

## Purpose

**Rev RenderEngine** is a Direct3D 11 (`VRage.Render11`) graphics & GPU memory modernization plugin for Space Engineers 1. It brings modern terrain fidelity, lighting, anti-aliasing, and VRAM management to SE1 while respecting Keen's native deferred pipeline and MSAA safety rules:

- **Terrain Fidelity & Daylight Atmosphere (`v0.9.4`):** Zero-fetch analytical 3D voxel rock-ledge & scree micro-normals, crevice AO, and mineral gloss breakup post-`SampleTriplanarBranched` (fighting terrain mip-blur over `22–2000 m` while preserving bit-exact vanilla parity near `< 22 m` and orbital Far3) plus cool daytime Rayleigh sky-hemisphere ambient bounce on shadowed outdoor mountain slopes (strictly zero at night, indoors, and in space).
- **Modern DX11 Lighting & Post-Processing:** Compute XeGTAO + bent normals + specular occlusion, half-res emissive SSILVB + opaque Hi-Z SSR, GGX environment probes, adaptive cascaded shadows + IGN-PCF/SSCS, tiled unshadowed spotlights, sealed-room interior light isolation (including world-space script/mod lights when paired with Rev Weather), analytical planetary eclipses, CMAA2 or native-HUD TAAU + RCAS (with native velocity/reactive inputs), live-toggle orbital atmosphere polish, HDR Milky Way + Planck starfield (with shooting stars & Leonids), and visibility-prioritized offscreen LCDs.
- **Active-Horizon Multi-Planet VRAM Virtualization & Engine Fixes:** Keeps full-2048² textures on active planets while bounding high-resolution texture pools and correcting Keen's SE 1.211 DXGI VRAM budget overcommit with a 1 Hz closed-loop pressure governor (`/rre vram`). Expands the triplanar voxel material cap to `255` and fixes `NORMALMAP_GLOSS` sRGB and alpha-masked shadow material lookup bugs.

---

## Standalone or Paired?

**Requires RevRenderBus companion plugin.** The thin client facade attaches to it; the host (Harmony, pass scheduler, shader patching) is provided by the separate revale08-svg/RevRenderBus plugin. Sealed-room light isolation uses room data supplied by Rev Weather when available. TAAU coexists with SE-DLSS (detects known types across assemblies and yields resolution ownership on 3+ frame conflicts via watchdog in ReconcileResolutionBeforeSprites).
---

## Architecture & Reviewer Guide (Pulsar PluginHub)

- **Source layout:**
  - `src/` — Pulsar `IPlugin` entry point, DX11 render passes, Active-Horizon & DXGI VRAM governor, DXBC shader cache in SharedRenderResources, TAAU conflict watchdog in TaauHooks, voxel canonicalizer in DdsContentCanonicalizer and ActiveHorizonVramHooks, `/rre` chat commands.
  - `src/RenderBus/` — Thin client-attach facade only (RenderBus.cs, RenderBusTypes.cs, Render11Handles.cs). No Harmony, no file writes, no host code.
  - `shaders/` — Clean, readable HLSL/HLSLI (SkyboxBakeCS.hlsl optimized for FXC compile time).
- **Local files (all under `Path.Combine(MyFileSystem.UserDataPath, "RevRenderEngine")`):**
  - `RevRenderEngine.log`
  - `RevRenderEngine.cfg` (XML-like key=value)
  - `dds-canon-v1.cache` (size-bucketed SHA-256 for textures and mod archives)
  - `ShaderCache\` (DXBC bytecode cache with magic/header, atomic writes, stale prune)
- **Safety & Privacy Guarantees:**
  - **Zero `unsafe` blocks, zero HTTP/sockets, zero `Process.Start`, zero obfuscation.** The only network traffic is a 13-byte admin-gated ModAPI message on channel `49231` for visual Leonid meteor synchronization.
  - **Clean teardown:** Unregisters passes, releases resources, removes Harmony hooks. The `RenderMainSprites` Harmony patch intentionally remains active after `Dispose()` to safely restore native resolution. No owned host to dispose.
---

## Installation & Commands

- **Pulsar:** Install from PluginHub or extract `RevRenderEngine-Pulsar-v0.9.5.zip` into `%AppData%\Pulsar\Legacy\Local\RevRenderEngine\` and enable **Rev RenderEngine** in Pulsar.
- **In-game chat:**
  - `/rre status` — shows active rendering passes, timings, and pipeline state.
  - `/rre vram` — displays live DXGI VRAM budget and pool telemetry.
  - `/rre on|off|reset|quality|toggle <feature>` — runtime feature and preset controls.

## Building From Source

```powershell
dotnet build RevRenderEngine.csproj -c Release
.\scripts\package-release.ps1
```
