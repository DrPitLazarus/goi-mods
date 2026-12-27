# CustomKit

Custom player models for **Guns of Icarus Online/Alliance**, with automatic multiplayer sync so other CustomKit users can see your custom avatar in matches, lobbies, and character inspection.

## Features

- **Three Model Formats Supported**:
  - **glTF 2.0 Binary (`.glb` / `.glb.gz`)** *(Easiest for rigged/animated models!)* — Export directly from Blender with skeleton, skin weights, and embedded PNG/JPEG textures in a single file (GZip-compressed `.glb.gz` is supported directly and cuts disk/network size by ~70%). Automatically retargets common humanoid rigs (GoI, Mixamo, Blender/Rigify, Unreal, VRoid/VRM, Biped, Japanese RPG/MMD) onto GoI's live `PlayerRig` animations — including automatic height normalization, facing detection, and A-pose ↔ T-pose limb alignment.
  - **Unity 5.5.4 AssetBundles** (`.assetbundle`, `.unity3d`, `.bundle`) — Supports rigged `SkinnedMeshRenderer` characters, custom shaders/materials, or custom `Animator`s.
  - **Wavefront OBJ Models** (`.obj` + `.mtl` + `.png`/`.jpg` textures + optional `model.json`, either standalone or inside a subfolder / `.ckobj` zip package) — Static meshes without Unity Editor.
- **Native Avatar Customization UI**:
  - Adds a **CUSTOM MODEL** tab directly inside Guns of Icarus's Avatar Customization screen (alongside Costume, Appearance, Voice, and Victory Pose).
  - Live 3D turntable preview with full rotation/zoom.
  - Renders other CustomKit users' models when inspecting their profile/character too.
- **Multiplayer Sync & Local Caching**:
  - Automatically deduplicates (SHA-256) and uploads equipped local models to the CustomKit backend API.
  - Automatically polls, downloads, verifies (SHA-256), and caches models worn by other CustomKit players in your match.
  - See [API_SPEC.md](API_SPEC.md) for the backend REST API specification.
- **First-Person & Gameplay Safe**:
  - Hides your own custom model in first-person view (configurable) so it never blocks your camera.
  - Strips colliders, rigidbodies, cameras, lights, and audio listeners from loaded models.

## Adding Custom Models

Open your local models folder via the **[Open Models Folder]** button in Avatar Customization (or `/customkit folder`):
```
Guns of Icarus Online\BepInEx\plugins\CustomKit\Models\
```

### Option 1: Rigged `.glb` Model from Blender (Easiest Animated Workflow!)
1. In **Blender**, import your `.fbx` (**File → Import → FBX**) and verify the textures appear in Material Preview mode.
2. Export via **File → Export → glTF 2.0 (.glb/.gltf)**:
   - Format: **glTF Binary (.glb)**
   - Under *Include*: check **Selected Objects** (if needed)
   - Under *Transform*: keep **+Y Up** checked
   - Under *Data → Mesh*: keep **Normals** and **UVs** checked
   - Under *Data → Armature*: keep **Export Deformation Bones Only** (optional) and **Skinning** checked
3. Drop the `.glb` file directly into `Models\` (or into a subfolder with an optional `model.json`).
4. CustomKit automatically maps the skeleton onto GoI's animations! If any bone on an unusual rig didn't match, run `/customkit dumpbones` while wearing the model to see all bone names and mappings in the log, and optionally add a `"boneMap"` override in `<name>.json`:
   ```json
   {
     "displayName": "My Rigged Avatar",
     "autoScale": true,
     "targetHeight": 1.75,
     "boneMap": {
       "Hips": "pelvis_bone_name",
       "leftArm": "l_upperarm_bone_name"
     }
   }
   ```

### Option 2: Wavefront `.obj` Model (Static Mesh)
Drop either:
- A single `MyAvatar.obj` file (plus optional `MyAvatar.mtl`, `MyAvatar.png`, `MyAvatar.json`), **or**
- A subfolder `Models\MyAvatar\` containing:
  - `model.obj`
  - `model.mtl` (optional)
  - `texture.png` / `.jpg` (optional)
  - `model.json` (optional transform hints)

Example `model.json`:
```json
{
  "displayName": "Steam Automaton",
  "author": "YourName",
  "autoScale": true,
  "targetHeight": 1.75,
  "attachBone": "",
  "positionOffset": [0.0, 0.0, 0.0],
  "rotationOffset": [0.0, 0.0, 0.0],
  "scale": [1.0, 1.0, 1.0]
}
```
Tip: Set `"autoScale": true` to automatically scale any OBJ model to human height (~1.75 m) and ground its feet at `y = 0`. Set `"attachBone": "Head"` or `"Hips"` if you want a mesh to follow a specific animated bone.

### Option 3: Unity 5.5.4 AssetBundle (Advanced Custom Shaders / Prefabs)
1. Build an AssetBundle in **Unity 5.5.4** targeting `BuildTarget.StandaloneWindows` containing your character prefab.
2. To animate natively with GoI's character animations, name your armature bones to match GoI's `PlayerRig` skeleton (run `/customkit dumpbones` in-game to print the complete bone hierarchy to your BepInEx log).
3. Drop the `.assetbundle` file (and optional `<name>.json` sidecar) into `Models\`.

## Chat Commands

- `/customkit help` — Show command list
- `/customkit list` — List all local and server catalog models
- `/customkit set <name>` — Equip and sync a custom model
- `/customkit clear` — Reset back to vanilla avatar
- `/customkit reload` — Rescan `Models/` folder & refresh server catalog
- `/customkit sync` — Force immediate multiplayer model sync
- `/customkit toggle [self|others]` — Toggle all, your own (`self`), or other players' (`others`) custom models
- `/customkit brightness <0.2-1.5>` — Adjust custom model brightness
- `/customkit shading <diffuse|unlit|auto|default>` — Set per-model GLB shading for the currently equipped model (or `/customkit shading global <unlit|diffuse|auto>`)
- `/customkit stool` — Toggle wooden step-stool for short characters (off = spin wheel from bottom)
- `/customkit helm <stool|bottom|top>` — Set short-character helm mode
- `/customkit physics [0.0-2.0]` — Toggle hair/skirt spring physics or set intensity
- `/customkit face <mood|blink|on|off>` — Set facial expression (`neutral`, `smile`, `happy`, `sad`, `angry`, `surprised`, `smug`, `sleepy`) or toggle auto-blink
- `/customkit ai [on|off]` — Test mode: apply your currently equipped custom model to AI players
- `/customkit compress` — Losslessly GZip-compress local `.glb` files in `Models/` to `.glb.gz` (~70% smaller on disk)
- `/customkit debug [on|off|tool]` — Toggle verbose debug or tool alignment logging
- `/customkit folder` — Open the local `Models/` folder
- `/customkit dumpbones` — Dump GoI's `PlayerRig` skeleton bone names to the log
- `/customkit status` — Show version, equipped model, and sync status
- `/customkit github` — Open GitHub page
- `/customkit update` — Open latest release page

## Configuration

Settings are generated in `BepInEx/config/CustomKit.cfg` on first run:
- `ApiBaseUrl` / `DevApiBaseUrl` / `IsDevMode` — Backend API URLs
- `SyncIntervalSeconds` — Multiplayer poll interval (default `15`)
- `MaxDownloadSizeMB` — Maximum allowed model size for upload/download (default `10` MB)
- `AutoUploadOnEquip` — Upload local models automatically when equipped (default `true`)
- `EnableCustomModels` — Master rendering toggle (default `true`)
- `ShowLocalPlayerCustomModel` — Render your own custom model (default `true`)
- `ShowOtherPlayersCustomModels` — Render other CustomKit users' models (default `true`)
- `HideLocalModelInFirstPerson` — Hide your own model in first-person view (default `true`)
- `ModelBrightness` / `ModelShading` / `PerModelShading` — GLB/OBJ brightness, default shading (`Unlit` by default), and per-model shading overrides (also supports `"shading": "diffuse"` in `<model>.json`)
- `HelmStepStool` / `HelmBottomWheel` — Step-stool or bottom-of-wheel steering for shorter characters
- `EnableSpringPhysics` / `PhysicsIntensity` — Spring-bone physics for hair, skirts, dresses, ribbons, tails, and ears
- `EnableFacialExpressions` / `EnableAutoBlink` / `DefaultExpression` — Facial expressions and organic blinking (also selectable in the Custom Model tab UI)
- `ApplyLocalModelToAi` — Test mode: apply your currently equipped custom model to AI players in matches/practice (default `false`)
- `EnableDebugLogging` — Enable verbose debug logging for GLB/material/bone/spring/face/UI/sync diagnostics (default `false`)

## Install Instructions

1. Install [BepInEx v5 (x86)](https://github.com/BepInEx/BepInEx/releases) into your `Guns of Icarus Online` folder.
2. Drop `CustomKit.dll` into `Guns of Icarus Online\BepInEx\plugins\CustomKit\`.
3. Launch the game and open **Character Customization -> Appearance -> CUSTOM MODEL**.

## Uninstall Instructions

1. Delete folder: `Guns of Icarus Online\BepInEx\plugins\CustomKit\`
