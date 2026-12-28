# CustomKit Backend API Specification

This document defines the HTTP REST API contract expected by the `CustomKit` client mod (`CustomKit/Sync/ModelSyncService.cs`).

- **Default Production Base URL**: `https://goi-library.drpitlazar.us/api/customkit/`
- **Default Dev Base URL**: `http://localhost:5173/api/customkit/`
- Configurable in `BepInEx/config/CustomKit.cfg` (`ApiBaseUrl`, `DevApiBaseUrl`, `IsDevMode`).

---

## Core Concepts

1. **Content-Addressed Storage (SHA-256 Deduplication)**
   - Every uploaded model payload (`.assetbundle`, `.obj`, or `.ckobj` zip package) is hashed with SHA-256 (64-character lowercase hex).
   - Clients check `GET /models/{sha256}/exists` before uploading so re-equipping or sharing an existing model requires zero re-upload bandwidth.
   - `modelId` can equal `sha256` (recommended) or any unique server-assigned string.

2. **Supported Model Formats (`format` field)**
   - `"glb"` — Self-contained glTF 2.0 binary file (`.glb` or GZip-compressed `.glb.gz`; clients automatically GZip-compress GLB uploads and transparently detect GZip magic bytes `1F 8B` on load/cache, saving ~70% storage & bandwidth)
   - `"assetbundle"` — Unity 5.5.4 `StandaloneWindows` AssetBundle file (`.assetbundle`)
   - `"obj"` — Single Wavefront `.obj` file
   - `"obj_zip"` — ZIP archive (`.ckobj`) containing `.obj`, `.mtl`, `.png`/`.jpg` textures, and optional `model.json`

3. **Metadata Object (`metadata` field)**
   Optional transform & rigging configuration (mirrors sidecar `model.json`):
   ```json
   {
     "displayName": "Clockwork Captain",
     "author": "DrPitLazarus",
     "description": "Rigged steampunk automaton",
     "assetName": "ClockworkCaptainPrefab",
     "attachBone": "",
     "rebindSkeleton": true,
     "autoScale": false,
     "targetHeight": 1.75,
     "positionOffset": [0.0, 0.0, 0.0],
     "rotationOffset": [0.0, 0.0, 0.0],
     "scale": [1.0, 1.0, 1.0]
   }
   ```

---

## Endpoints

### 1. Check If Model Exists (Deduplication)
`GET /models/{sha256}/exists`

Called before uploading a local model package.

**Response `200 OK`:**
```json
{
  "exists": true,
  "modelId": "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
  "downloadUrl": "https://cdn.drpitlazar.us/customkit/e3b0c442...assetbundle"
}
```
If not found, return `200 OK` with `{ "exists": false }` (or `404 Not Found`).

---

### 2. Upload Model Package
`POST /models/upload`

**Content-Type**: `multipart/form-data`

**Form Fields:**
| Field | Type | Description |
|-------|------|-------------|
| `userId` | int (string) | Uploader's Guns of Icarus `UserId` (`NetworkedPlayer.Local.UserId`) |
| `sha256` | string | Lowercase 64-char SHA-256 hex digest computed by client |
| `displayName` | string | Human-readable model name |
| `format` | string | `"glb"`, `"assetbundle"`, `"obj"`, or `"obj_zip"` |
| `metadata` | JSON string | Serialized `ModelTransformConfig` JSON |
| `file` | binary file | Raw model payload bytes |

**Server Validation Recommendations:**
- Enforce maximum upload size (e.g., 10 MB, matching client `MaxDownloadSizeMB`).
- Recompute SHA-256 server-side and verify it matches `sha256`.
- For `"glb"`, accept either raw glTF binary magic header (`46 54 6C 67` / `"glTF"`) or GZip magic header (`1F 8B`).
- For `"assetbundle"`, verify UnityFS/UnityRaw magic header.
- For `"obj_zip"`, validate ZIP entries only contain `.obj`, `.mtl`, `.png`, `.jpg`, `.jpeg`, `.json`, `.txt` and no path traversal (`..`).
- Rate-limit uploads per `userId` / IP.

**Response `200 OK` or `201 Created`:**
```json
{
  "modelId": "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
  "sha256": "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
  "displayName": "Clockwork Captain",
  "format": "assetbundle",
  "fileSize": 1843200,
  "downloadUrl": "https://goi-library.drpitlazar.us/api/customkit/models/e3b0c442.../download"
}
```

---

### 3. Download Model Package
`GET /models/{modelId}/download` (or any CDN/R2/S3 `downloadUrl` returned by the API)

**Response `200 OK`:**
- `Content-Type: application/octet-stream`
- `Cache-Control: public, max-age=31536000, immutable` (safe when keyed by SHA-256)
- Body: Raw bytes of the `.assetbundle`, `.obj`, or `.ckobj` zip package.

---

### 4. List Community / Server Catalog Models
`GET /models`

Returns curated or public models players can browse and equip directly inside the Avatar Customization screen without installing local files.

**Response `200 OK`:**
```json
{
  "models": [
    {
      "modelId": "a1b2c3...",
      "sha256": "a1b2c3...",
      "displayName": "Clockwork Captain",
      "format": "assetbundle",
      "fileSize": 1843200,
      "downloadUrl": "https://goi-library.drpitlazar.us/api/customkit/models/a1b2c3.../download",
      "metadata": {
        "author": "DrPitLazarus",
        "rebindSkeleton": true,
        "scale": [1.0, 1.0, 1.0]
      }
    }
  ]
}
```

---

### 5. Equip Model for Player
`PUT /players/{userId}/model`

**Content-Type**: `application/json`

**Request Body:**
```json
{
  "userId": 123456,
  "modelId": "a1b2c3...",
  "sha256": "a1b2c3...",
  "displayName": "Clockwork Captain",
  "format": "assetbundle",
  "metadata": {
    "rebindSkeleton": true,
    "autoScale": false,
    "targetHeight": 1.75,
    "positionOffset": [0.0, 0.0, 0.0],
    "rotationOffset": [0.0, 0.0, 0.0],
    "scale": [1.0, 1.0, 1.0]
  }
}
```

**Response `200 OK`:**
```json
{
  "ok": true,
  "userId": 123456,
  "modelId": "a1b2c3...",
  "updatedAt": "2026-12-23T04:15:00Z"
}
```

---

### 6. Unequip / Reset Player to Vanilla
`DELETE /players/{userId}/model`

**Response `200 OK` or `204 No Content`** (client also accepts `404`).

---

### 7. Batch Fetch Equipped Models for Players
`POST /players/models/batch`

Called whenever players join the scene, when opening Character Inspection on another player, and periodically (default every 15 seconds) for all `NetworkedPlayer`s in `NetworkedPlayer.ByUserId`.

**Content-Type**: `application/json`

**Request Body:**
```json
{
  "userIds": [123456, 789012, 345678]
}
```

**Response `200 OK`:**
Map of `userId` (as string key) to their active model assignment. Players without a custom model should be omitted (or `null`).
```json
{
  "players": {
    "123456": {
      "userId": 123456,
      "modelId": "a1b2c3...",
      "sha256": "a1b2c3...",
      "displayName": "Clockwork Captain",
      "format": "assetbundle",
      "fileSize": 1843200,
      "downloadUrl": "https://goi-library.drpitlazar.us/api/customkit/models/a1b2c3.../download",
      "updatedAt": "2026-12-23T04:15:00Z",
      "metadata": {
        "rebindSkeleton": true,
        "scale": [1.0, 1.0, 1.0]
      }
    }
  }
}
```

---

## Suggested Database Schema

```sql
CREATE TABLE customkit_models (
  model_id         TEXT PRIMARY KEY,          -- SHA-256 hex
  sha256           TEXT NOT NULL UNIQUE,
  display_name     TEXT NOT NULL,
  format           TEXT NOT NULL,             -- 'glb' | 'assetbundle' | 'obj' | 'obj_zip'
  file_size        INTEGER NOT NULL,
  storage_key      TEXT NOT NULL,             -- Persistent volume path, e.g. /data/customkit/models/<sha256>.glb.gz
  uploader_id      INTEGER NOT NULL,
  uploader_steamid TEXT,
  metadata_json    TEXT NOT NULL DEFAULT '{}',
  is_public        BOOLEAN NOT NULL DEFAULT FALSE,
  is_banned        BOOLEAN NOT NULL DEFAULT FALSE,
  last_accessed_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  created_at       TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE customkit_player_loadouts (
  user_id       INTEGER PRIMARY KEY,
  steam_id      TEXT,                         -- Bound from verified Steam ticket on first authenticated request
  model_id      TEXT NOT NULL REFERENCES customkit_models(model_id),
  metadata_json TEXT NOT NULL DEFAULT '{}',
  updated_at    TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP
);
```

---

## Security, Steam Auth, & Coolify Deployment Notes

- **Seamless Client Ownership Auth (`X-CustomKit-Token` + `X-Steam-Id`)**:
  - Valve's `ISteamUserAuth/AuthenticateUserTicket` requires a Steamworks **Publisher** Web API key (owned by the game developer), so CustomKit uses a zero-config Trust-On-First-Use (TOFU) client secret instead:
    - On first launch, CustomKit auto-generates a 32-byte random `ClientAuthToken` in `CustomKit.cfg` and attaches `X-CustomKit-Token`, `X-Goi-User-Id`, and `X-Steam-Id` on all mutating requests (`POST /models/upload`, `PUT /players/{userId}/model`, `DELETE /players/{userId}/model`).
    - On first authenticated write for a `userId`, the server stores `SHA-256(X-CustomKit-Token)` in `customkit_player_loadout.auth_token_hash` and rejects any subsequent writes from other clients with `403`.
    - When a standard `STEAM_API_KEY` is configured, the server also validates `X-Steam-Id` via `ISteamUser/GetPlayerSummaries/v2/` (cached 24h) and checks `customkit_banned_steam`.
    - Admin endpoint supports `{ "action": "resetUserToken", "userId": ... }` if a player reinstalls/wipes `CustomKit.cfg`.
- **Upload Validation & Abuse Protection**:
  - Enforce `10 MB` max upload size (matching client `MaxDownloadSizeMB`; `BODY_SIZE_LIMIT=50M` in Coolify gives ample headroom).
  - Restrict public uploads to `"glb"` (and optionally `"obj"` / `"obj_zip"`); keep `"assetbundle"` admin-only.
  - For `"glb"`, check GZip magic (`1F 8B`) -> gunzip (cap decompressed size at e.g. 50 MB) -> verify glTF 2.0 header (`46 54 6C 67` / `"glTF"`, version 2) and valid JSON chunk before saving.
  - Rate-limit `POST /models/upload` per SteamID / IP (e.g., 5 uploads/hour) and enforce a total storage ceiling (e.g., 2 GB) with periodic cleanup of unequipped, non-public models older than 14–30 days (`last_accessed_at`).
  - Reject banned hashes (`is_banned = true`) or banned SteamIDs on upload, equip, download, and batch fetch.
- **Coolify Persistent Storage (Option A)**:
  - Mount a Persistent Storage volume (e.g., `/data/customkit`) in Coolify so `/data/customkit/models/<sha256>.glb.gz` survives container rebuilds.
  - Stream downloads with `fs.createReadStream` and `Cache-Control: public, max-age=31536000, immutable`.
- **Client Safety**: `CustomModelController` strips `Collider`, `Rigidbody`, `Camera`, `AudioListener`, and `Light` components from all instantiated models so custom models cannot interfere with ship physics, hitboxes, or cameras.
- **Client Opt-Out**: Users can disable remote models anytime via `ShowOtherPlayersCustomModels = false` in `BepInEx/config/CustomKit.cfg`, or toggle all custom models via `/customkit toggle`.
