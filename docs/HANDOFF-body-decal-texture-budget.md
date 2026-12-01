# Handoff: bounded body-decal texture budget

Status: proposed, not implemented. Target: SPT 4.1 / EFT 0.16.9.40743 (Assembly-CSharp MVID `cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7`).
Read `skill://tarkov-modding`, `skill://tarkov-investigate`, `skill://decompiler-mcp` and `skill://csharp-consistency` before you start. Re-verify every member ID below against the decompiler before you patch it.

## Problem

EFT's `TextureDecalsPainter` (`02000879:T`) gives every painted body or clothing renderer its own 1024x1024 R8G8B8A8 RenderTexture (4 MiB). Within one game world it never releases any of them.

- `Awake` (`060046B0:M`): `new ObjectPool<RenderTexture>(128, CreateDecalTexture, null, DestroyDecalTexture)`. `ObjectPool<T>` (`02000699:T`) builds all 128 textures in its constructor. That is 512 MiB before the first hit.
- `DrawDecal(Renderer)` (`060046B4:M`): on the first paint of a renderer it calls `_texturesPool.Withdraw()`. Once the pool is empty that builds a new texture, with no upper bound. The result goes into `_renderers` (`Dictionary<Renderer,RenderTexture>`, `04003B35:F`) and is bound on the renderer's material instance (`_DecalsTex`, `_DecalPower`).
- `DestroyDecalTexture` (`060046B2:M`) is called only from `OnDestroy` (`060046BA:M`). Nothing in the assembly calls `ObjectPool.Return`. `_maxTexturePoolSize` (`04003B39:F`) is never used.
- Renderers that are destroyed stay in `_renderers` as fake-null keys and keep their 4 MiB. This is a leak inside the raid. Everything is freed when `GameWorld.CG_InitializeEffects` (`060120AE:M`) destroys the previous `Effects` object at the next world load.
- One hit (`Player.ApplyShot` → `ShotReactions` → `EffectsCommutator.PlayerMeshesHit` → `Effects.PlayerMeshesHit` → `DrawDecal(List<BodyRenderer>, …)` `060046B7:M`) registers every decal-capable renderer of the victim that passes `IsCorrectRenderer` (`060046B9:M`).
- `_textureIdCounter` (`04003B38:F`) is static. The index in `rendererDecalTex N` keeps counting across painter instances.

Observed: a user dump (custom map, bots, Rupture) had 353 live `rendererDecalTex` targets on one painter, 1,412 MiB. That is 128 pre-allocated plus 225 created past the pool. A no-combat Streets dump had exactly the 128 pre-allocated ones.

Rupture adds to the growth but does not cause it:

- `src/Rupture/Dismemberment/Patches/BodyDecalLodPatch.cs` `AdmitHiddenSkin`: for any non-visible `SkinnedMeshRenderer` it returns `BodyDecalRendering.CanPaint` and skips EFT's `isVisible` check. This applies to every hit, including plain bot shots, so culled LOD skins each take a texture for the rest of the raid.
- `src/Rupture/Dismemberment/Classes/Limbs/LimbDecalTextureTransfer.cs`:
  - `CopyExisting` creates `RPT inherited limb decals <id>` with `new RenderTexture(descriptor)`.
  - `EnsureRegisteredTexture` (`:161`) calls `TexDecals.CreateDecalTexture()` directly, for clothing soak.
  - Both register in `_renderers` and skip the pool.
- `DecalCapacityPatch` / `Maximum Ground Decals` controls `DeferredDecalRenderer` (ground and impact decals). It has nothing to do with this.

## Change 1: limit hidden-skin admission to Rupture-initiated paints

`AdmitHiddenSkin` should relax the `isVisible` check only while Rupture itself is painting.

- Add a re-entrancy-safe scope counter (for example `BodyDecalRendering.RupturePaintScope`, an `IDisposable` struct that increments and decrements a static int; main thread only).
- Wrap Rupture's own `Effects.PlayerMeshesHit` submissions in it: `LimbDismembermentSystem.Decals.cs` (`PaintNativeBloodDeferred`, around `:144` and `:175`) and `HeadWoundLifetime.PaintBloodDecals` (`:44`, `:46`).
- In `AdmitHiddenSkin`, return `true` (run the original) when the scope is not active.
- Verify first that `DrawDecal(List<BodyRenderer>, …)` calls `IsCorrectRenderer` synchronously, before queueing into `_decalDescriptions`. If it does the check later, in `Update`, the scope must be carried per queued description instead.
- Config (`Blood | Performance`): `Paint Hidden LOD Skins`, enum `Off` / `RuptureOnly` / `All`, default `RuptureOnly`. `All` is today's behaviour; `Off` is vanilla.

## Change 2: configurable bounded ring for body-decal textures

Own the painter's texture lifecycle. All allocation goes through one budget, whether it comes from vanilla `DrawDecal`, `CopyExisting` or `EnsureRegisteredTexture`.

### Behaviour

1. **Dead-key purge (always on, no visible change).** Before any allocation, and at most once per second otherwise, remove `_renderers` entries whose key is destroyed (`key == null` under Unity's operator) and recycle their textures. Use a reusable key list; no per-call allocation.
2. **Budget.** `Maximum Body Decal Textures` (int). It caps live decal textures: registered textures plus idle textures in the pool. `0` means unlimited (vanilla).
3. **Recycle instead of destroy.** When a new renderer needs a texture and live textures are at the budget:
   - Evict the least-recently-painted entry.
   - Unbind it from its old renderer's material: set `_DecalsTex` to a shared transparent texture (or the material's original value) and `_DecalPower` to `0`, so that renderer never samples a texture that is in use elsewhere.
   - Clear the texture (`CommandBuffer.SetRenderTarget` + `ClearRenderTarget(false, true, Color.clear)`, or match what `CreateDecalTexture` leaves behind; check the decompile).
   - Hand it to the new renderer.
   - This is the ring: no allocation churn once the budget is reached.
4. **Group eviction by body.** Evict all of one body's renderers together (key: the owning `Player`/corpse root, or `renderer.transform.root`), ordered by that body's last paint time. Partly cleared bodies, with blood on the legs but not the torso, look worse than a whole body losing its decals.
5. **Pin the local player** (main player's body and FP arms). Never evict those.
6. **Pre-allocation.** If the budget is below 128, destroy surplus idle pool textures right after `Awake`, so lowering the budget actually lowers the 512 MiB baseline.

### Hook points (verify against the decompile)

- Postfix `TextureDecalsPainter.Awake`: capture the painter, trim the pool, reset ring state.
- `DrawDecal(Renderer)`: touch LRU on every paint. On a miss (renderer not in `_renderers`), make sure a texture is available under the budget before the original runs `Withdraw()`. The simplest way is to enqueue a recycled texture into the pool's queue (`ObjectPool<T>._pool`, public), so the original's `Withdraw` takes it instead of building a new one.
  - Rupture already has a prefix (`AdmitDraw`) and a transpiler (`Rewrite`) on this method. Add the ring logic there, or in a separate prefix with explicit ordering after `AdmitDraw`. Do not run it when `AdmitDraw` returned `false`: honour `__runOriginal`.
- `LimbDecalTextureTransfer.CopyExisting` / `EnsureRegisteredTexture`: get textures from the ring (recycled when at budget) instead of `new RenderTexture` or `CreateDecalTexture()`, and register them with the ring's LRU.
  - `CopyExisting` needs the source descriptor. Ring textures all share the painter's descriptor, so assert that they match and fall back to skipping the copy (not allocating) if they don't.
- `ReleasePreparedTexture`: return the texture to the ring instead of destroying it.
- `OnDestroy`: leave vanilla teardown alone. Make sure the ring holds no textures outside `_renderers` or the pool at that point, or destroy them itself.

### Config (`Blood | Performance`, advanced)

| Key | Type | Default | Notes |
|---|---|---|---|
| `Maximum Body Decal Textures` | int, 0–1024 | 128 | 0 = unlimited (vanilla). 128 keeps the vanilla baseline (512 MiB at 1024²). Applies live. Lowering it evicts down to the new value at the next allocation or purge tick. |
| `Paint Hidden LOD Skins` | enum | `RuptureOnly` | Change 1. |
| `Body Decal Texture Resolution` (optional) | enum 256/512/1024 | 1024 | Set the painter's `_renderTexDimension` (`04003B27:F`) in an `Awake` prefix. 512 quarters the cost per renderer. Applies when the next world loads. Check the blit shader and UVs are resolution-independent first. |

Descriptions must state the cost: about 4 MiB per texture at 1024², 1 MiB at 512². Eviction removes blood and bullet decals from the least-recently-hit bodies.

### Fika

Body decals are visual and local per client. Nothing to synchronise; each client applies its own budget. Do not mark these settings as host synchronised.

## Acceptance

- Debug logging, rate-limited at 1 per second, reports: `_renderers.Count`, dead keys purged, idle pool count, ring evictions, and textures created past the budget (must stay 0 when the budget is non-zero).
- A long bot-heavy raid with budget 128 stays at no more than 128 live `TextureDecalsPainter rendererDecalTex*` plus `RPT inherited limb decals*` targets. Check with an FTLS texture dump (`Debug / Dump Loaded Textures`).
- Budget 0 and `Paint Hidden LOD Skins = All` reproduce today's behaviour.
- An evicted body shows no decals, with no artefacts from sampling another body's texture. A newly hit body paints correctly on a recycled texture (no leftover marks from the previous owner).
- Severed limbs and head-wound skins still inherit decals while below the budget.
- No allocations per paint once the ring is warm (check with the profiler's GC alloc column).

## Runtime check before building (optional, cheap)

To size the problem first, log `_renderers.Count`, the count of fake-null keys in `_renderers`, `_texturesPool._pool.Count` and `_textureIdCounter`. Also log callers of `CreateDecalTexture`: `ObjectPool.Withdraw` vs `LimbDecalTextureTransfer.cs:161`. This splits the 353 into vanilla vs Rupture, and live vs dead.
