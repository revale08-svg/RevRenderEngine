# Changelog — Rev RenderEngine

- **Type:** Pulsar Client Plugin
- **Target:** Space Engineers 1.211 (Warfare 3)
- **Current Version:** `v0.9.5`
- **Slot / Bus Contract:** `Rev.RenderBus/1`; scoped `PS b7/t99/s8`, starfield `VS/PS b7`, `VS t103/t105`, `PS t104`; shared `PS t102/t103`, depth pyramid `t101`, native temporal `CS t107/t108`. Publishes depth and lit-scene mips, room-mask demand, night-sky and eclipse state, velocity and reactive mask.

---

## [0.9.5] — 2026-12-24 (Viktor Ferenczi PluginHub PR #529 fixes)

### Added / Fixed
- All file paths to `MyFileSystem.UserDataPath/RevRenderEngine` (log, config, dds-canon-v1.cache, ShaderCache); zero SpecialFolder references.
- DependencyIds for revale08-svg/RevRenderBus in manifest; deleted all embedded RenderBus HOST files from src/RenderBus/ (RenderBusHost.cs, ShaderPatcher.cs, etc.); thin client facade in RenderBus.cs with AppDomain attach + reflection for init race prevention; updated tests.
- DXBC on-disk shader cache + per-device failure latch in SharedRenderResources.EnsureDevice; SkyboxBakeCS.hlsl optimized (compile time 6.5s → 0.42s).
- TAAU vs SE-DLSS detection by assembly types and 3-frame resolution conflict watchdog in TaauHooks.
- Voxel canonicalizer size-bucketing (skip unique sizes) + archive cache extension in DdsContentCanonicalizer & ActiveHorizonVramHooks.
- Exact first-word `/rre` chat matching.
- README updated with local files, SE-DLSS coexistence, Dispose() patch behavior.
- Version 0.9.5, manifest hygiene (no Lib.Harmony NuGet, CLR runtime, Windows;Proton platforms).
- New unit tests for cache, DLSS/watchdog, bucketing/archive, chat exact match.

### Verification Evidence
- `dotnet build -c Release`: 0w/0e in both trees.
- All unit tests: 85 passed (new ones cover (a)(b)(c)(d)).
- D3D11 WARP tests: 28 passed; SkyboxBakeCS compile 420 ms (measured via SharpDX in test).
- No unresolved TODOs; all callers migrated; clean cutover.

## [0.9.4] — 2026-12-18

### Core Systems

- **Lighting** — XeGTAO with bent normals and specular occlusion, half-resolution emissive indirect lighting and Hi-Z reflections, GGX environment probes, adaptive cascaded shadows, and tiled unshadowed spotlights with a vanilla path for shadowed or sparse groups.
- **Rooms and planets** — Sealed-room point/spotlight isolation for grid fixtures and world-space script lights when Rev Weather supplies room data. Analytical eclipses, planetary night lighting, live-toggle orbital atmosphere polish, and outdoor daytime Rayleigh sky bounce.
- **Anti-aliasing and exposure** — CMAA2 or temporal upscaling with RCAS sharpening and native-resolution HUD. Native velocity and reactive-mask inputs yield to compatible Anomaly inputs. Context-aware exposure and bloom preserve readable indoor and outdoor lighting.
- **Terrain and memory** — Triplanar anti-tiling, analytical rock and scree micro-normals, crevice AO and gloss variation, smooth LOD transitions and paced voxel uploads. Active-Horizon keeps full-resolution textures on active planets while bounding high-resolution pools, sharing duplicate textures and deferring distant work.
- **Sky and scheduling** — HDR Milky Way, Planck-color starfield, shooting stars and Leonid storms; visibility-prioritized offscreen LCDs.
- **Standalone compatibility** — Bundled bus and readable HLSL, PluginHub asset loading, optional companion plugins, MSAA/feature guards, and vanilla fallback.

### Commands & Configuration

- `/rre status`, `/rre vram`, `/rre on|off`, `/rre reset`, `/rre quality`, and per-feature `/rre toggle`; dedicated controls include `taau`, `skybox`, `planetlight`, and `leonids`.
- Settings persist in `RevRenderEngine.cfg`. Admin Leonid commands use in-game multiplayer messages; there is no external HTTP or telemetry upload.

### Engine / Vanilla Bug Fixes

- Corrects Keen's DXGI budget overcommit and governs streaming pressure with idle staging-buffer shrinkage.
- Expands the triplanar voxel material limit to 255 and corrects sRGB normal/gloss array formats, compatible slice copying, and alpha-masked shadow material lookup.

---

## Version History

All notable changes are recorded here in reverse-chronological order.

## [0.9.4] — 2026-12-18

### Added

- Analytical voxel rock-ledge and scree relief, crevice AO and mineral gloss variation without extra texture fetches; near and orbital Far3 rendering preserve vanilla parity.
- Cool daytime sky-hemisphere fill on shadowed slopes, with no contribution at night, inside rooms, in space, or when disabled.

### Fixed

- Restored the v0.9.3 world-space script-light room tagging and spotlight sampling policy to the standalone build.
- Embedded RenderBus removal now unregisters its own Harmony hooks and clears only the wire it published. The frame counter advances without allocating; publication stamps are boxed only on demand for legacy compatibility.
- Startup logs report the assembly version rather than a hardcoded release string.

### Verification

- The v0.9.4 fidelity release recorded 73 passing unit tests and 25 passing D3D11 WARP gates, including live shader compilation, vanilla terrain parity, and daylight sky-bounce checks.

## [0.9.3] — 2026-12-17

### Added

- Dev introduced world-space script and mod light isolation across overlapping grids, including small-grid lights inside sealed large-grid hangars, with a surface-offset spotlight sample backoff. Included in standalone as of v0.9.4.

### Verification

- Dev Release build: 0 warnings, 0 errors; 73 unit tests passed, including spotlight sampling and live game light-pool API probes.

## [0.9.2] — 2026-12-14

### Added

- Standalone Pulsar build with an embedded RenderBus, portable build properties, and PluginHub `LoadAssets` support. Includes temporal AA, GTAO, Hi-Z reflections, orbital atmosphere polish, and dynamic exposure and bloom.

### Changed

- The per-frame Leonid poll avoids taking a lock when no trigger is pending.

### Fixed

- Room-light scans reuse weak handles instead of allocating one per tagged light on every scan.

### Verification

- Dev Release build: 0 warnings, 0 errors; 73 unit tests passed, including the allocation regressions.
