# Rev RenderEngine

**Author:** Revale  
**Version:** 0.9.4  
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

**Standalone.** Bundles the RenderBus facade and host; no companion plugin is required. Sealed-room light isolation uses room data supplied by Rev Weather when available.

### Recommended Full-Suite Pairings
Designed to compose cleanly with the entire 6-plugin suite:

| Companion Plugin | What Pairing Adds |
|---|---|
| **Rev RenderBus** *(recommended when pairing graphics plugins)* | Hosts the shared `VRage.Render11` Harmony & pass scheduler so `Rev RenderEngine`, `Rev Weather`, and `Tidewright` share one depth/scene-copy pipeline without conflicts. |
| **Tidewright** | Shares `Rev RenderEngine`'s Hi-Z depth pyramid (`t101`) for water screen-space reflections and composes Tidewright's underwater atmosphere/light-dir shaders directly after `Rev RenderEngine`'s orbital atmosphere passes. |
| **Rev Weather** | Composes volumetric clouds, aurora, precipitation, wet/snow PBR surface coatings, and visor raindrops directly onto `Rev RenderEngine`'s lighting/post pipeline, and supplies room-mask data for sealed-room light isolation. |
| **Rev EngineCore** & **Rev Acoustics** | Add RAM/frame-pacing optimizations and XAudio2 acoustic realism for the complete suite experience. |

---

## Architecture & Reviewer Guide (Pulsar PluginHub)

- **Source layout:**
  - `src/` — Pulsar `IPlugin` entry point (implements `LoadAssets(string folder)` for PluginHub from-source builds with local-directory fallback), DX11 render passes (terrain micro-detail, XeGTAO, SSILVB, Hi-Z SSR, GGX probes, adaptive CSM, tiled spotlights, CMAA2/TAAU/RCAS, orbital atmosphere, starfield), Active-Horizon & DXGI VRAM governor, and `/rre` chat commands.
  - `src/RenderBus/` — Bundled RenderBus facade and host. Attaches to a compatible host if one is already running; otherwise starts its own.
  - `shaders/` — Clean, readable HLSL/HLSLI pixel & compute shaders compiled via SharpDX D3DCompiler with zero obfuscation.
- **Local files:**
  - Configuration: `%AppData%\SpaceEngineers\RevRenderEngine\RevRenderEngine.cfg`
  - Plugin log: `%AppData%\SpaceEngineers\RevRenderEngine\RevRenderEngine.log`
  - Embedded bus log (when hosted here): `%AppData%\SpaceEngineers\RevRenderBus\RevRenderBus.log`
- **Safety & Privacy Guarantees:**
  - **Zero `unsafe` blocks.**
  - **In-game multiplayer only:** Lightweight, reliable Space Engineers messages synchronize admin-triggered Leonid meteor storm starts and stops. Clients send to the session host; a participating host broadcasts to peers. Dedicated servers without a relay do not rebroadcast.
  - **No external HTTP, telemetry uploads, or `Process.Start`.** GPU diagnostics are strictly local.
  - **Zero obfuscation.**
  - **Pure client rendering:** Never modifies gameplay simulation, grids, or save files.
  - **Clean teardown:** Unregisters RenderBus passes and shader patches, releases DX11 resources, and removes its own Harmony hooks. If the plugin started the embedded bus, it also removes that host's hooks and wire; an existing standalone bus is left running.

---

## Installation & Commands

- **Pulsar:** Install from PluginHub (when listed) or extract `RevRenderEngine-Pulsar-v0.9.4.zip` into `%AppData%\Pulsar\Legacy\Local\RevRenderEngine\` and enable **Rev RenderEngine** in Pulsar.
- **In-game chat:**
  - `/rre status` — shows active rendering passes, timings, and pipeline state.
  - `/rre vram` — displays live DXGI VRAM budget and pool telemetry.
  - `/rre on|off|reset|quality|toggle <feature>` — runtime feature and preset controls.

## Building From Source

```powershell
dotnet build RevRenderEngine.csproj -c Release
.\scripts\package-release.ps1
```
