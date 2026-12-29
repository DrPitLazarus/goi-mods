using CustomKit.Models;
using LitJson;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;

namespace CustomKit.Sync;

/// <summary>
/// Manages multiplayer custom model synchronization against the CustomKit backend API:
/// - Uploads local custom model packages (with SHA-256 deduplication check)
/// - Equips / clears the local player's active model on the backend
/// - Periodically polls and batch-fetches equipped models for all NetworkedPlayers in the lobby/match
/// - Downloads, SHA-256 verifies, and caches remote model files to disk on demand
/// - Fetches the optional server community catalog of shared custom models
/// </summary>
public class ModelSyncService : MonoBehaviour
{
    private readonly Dictionary<int, PlayerModelAssignment> _assignmentsByUser = new Dictionary<int, PlayerModelAssignment>();
    private readonly HashSet<string> _downloadsInFlight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _pendingBatchUserIds = new HashSet<int>();

    private bool _isBatchSyncRunning;
    private bool _isCatalogFetchRunning;
    private bool _isEquipRunning;
    private int _restoredForUserId = -1;
    private float _nextPollTime;
    private string _lastSyncedLocalModelId;
    private string _lastSyncedServerModelId;
    private string _lastSyncedServerSha;

    public string LastSyncStatus { get; private set; } = "Ready";
    public string LocalEquippedModelId { get; private set; }

    public CustomModelDescriptor GetLocalEquippedDescriptor()
    {
        var library = CustomKitManager.ModelLibrary;
        if (!CustomKit.IsNullOrWhiteSpace(LocalEquippedModelId) && library != null)
        {
            var found = library.GetDescriptor(LocalEquippedModelId) ??
                        library.FindByNameOrId(LocalEquippedModelId);
            if (found != null) return found;
        }

        // Fallback: if local player's active model was restored from server sync (e.g. remote/catalog model)
        var localUserId = GetLocalUserId();
        PlayerModelAssignment assignment;
        if (localUserId > 0 && _assignmentsByUser.TryGetValue(localUserId, out assignment) && assignment != null && assignment.HasModel)
        {
            if (library != null)
            {
                var found = library.GetDescriptor(assignment.ModelId);
                if (found != null) return found;

                var cachedPath = library.FindCachedFileForModel(assignment.Sha256 ?? assignment.ModelId, assignment.Format);
                if (cachedPath != null)
                {
                    var desc = assignment.ToDescriptor(cachedPath);
                    library.RegisterOrUpdateDescriptor(desc);
                    return desc;
                }
            }
            return assignment.ToDescriptor(null);
        }

        return null;
    }

    public event Action OnSyncStateChanged;

    private void Start()
    {
        _nextPollTime = Time.unscaledTime + 3f;
        StartCoroutine(FetchCatalogCoroutine());
    }

    private void Update()
    {
        var localUid = GetLocalUserId();
        if (localUid > 0 && _restoredForUserId != localUid)
        {
            _restoredForUserId = localUid;
            RestoreLastEquippedModelForUser(localUid);
        }

        if (Time.unscaledTime >= _nextPollTime)
        {
            var interval = CustomKit.SyncIntervalSeconds != null ? Mathf.Max(5f, CustomKit.SyncIntervalSeconds.Value) : 15f;
            _nextPollTime = Time.unscaledTime + interval;
            PollOnlinePlayers();
        }
    }

    public int GetLocalUserId()
    {
        if (NetworkedPlayer.Local != null && NetworkedPlayer.Local.UserId > 0)
        {
            return NetworkedPlayer.Local.UserId;
        }
        try
        {
            var id = MuseBase.Multiplayer.Events.MuseEventClient.LocalUserId;
            if (id > 0) return id;
        }
        catch
        {
            // Not logged in yet
        }
        return -1;
    }

    public PlayerModelAssignment GetAssignment(int userId)
    {
        PlayerModelAssignment assignment;
        return _assignmentsByUser.TryGetValue(userId, out assignment) ? assignment : null;
    }

    public void OnPlayerDiscovered(int userId, bool isLocal)
    {
        if (userId <= 0) return;

        if (isLocal && _restoredForUserId != userId)
        {
            _restoredForUserId = userId;
            RestoreLastEquippedModelForUser(userId);
        }

        _pendingBatchUserIds.Add(userId);
        if (!_isBatchSyncRunning)
        {
            StartCoroutine(FlushPendingUserBatchSoon());
        }
    }

    public void ApplyCachedOrFetchForUser(int userId, CustomModelController controller)
    {
        if (userId <= 0 || controller == null) return;

        PlayerModelAssignment assignment;
        if (_assignmentsByUser.TryGetValue(userId, out assignment) && assignment != null && assignment.HasModel)
        {
            EnsureModelReadyAndApply(assignment, controller);
        }
        else
        {
            _pendingBatchUserIds.Add(userId);
            if (!_isBatchSyncRunning)
            {
                StartCoroutine(FlushPendingUserBatchSoon());
            }
        }
    }

    public void RequestUserModelSync(int userId)
    {
        if (userId <= 0) return;
        _pendingBatchUserIds.Add(userId);
        if (!_isBatchSyncRunning)
        {
            StartCoroutine(FlushPendingUserBatchSoon());
        }
    }

    public void PollOnlinePlayers()
    {
        if (CustomKit.ShowOtherPlayersCustomModels != null && !CustomKit.ShowOtherPlayersCustomModels.Value)
        {
            return;
        }

        var userIds = new HashSet<int>();
        var localId = GetLocalUserId();
        if (localId > 0) userIds.Add(localId);

        if (NetworkedPlayer.ByUserId != null)
        {
            foreach (var kv in NetworkedPlayer.ByUserId)
            {
                if (kv.Key > 0 && !CustomModelController.IsAiPlayer(kv.Value)) userIds.Add(kv.Key);
            }
        }

        foreach (var ctrl in CustomModelController.All)
        {
            if (ctrl != null && ctrl.BoundUserId > 0 && !ctrl.IsAiPreviewController)
            {
                userIds.Add(ctrl.BoundUserId);
            }
        }

        foreach (var id in userIds)
        {
            _pendingBatchUserIds.Add(id);
        }

        if (_pendingBatchUserIds.Count > 0 && !_isBatchSyncRunning)
        {
            StartCoroutine(BatchFetchPlayerModelsCoroutine());
        }
    }

    public void RefreshCatalog()
    {
        if (!_isCatalogFetchRunning)
        {
            StartCoroutine(FetchCatalogCoroutine());
        }
    }

    /// <summary>
    /// Equips a model for the local player: applies immediately locally, saves to config,
    /// uploads to the backend if local (and not already on server), and registers the assignment.
    /// </summary>
    public void EquipLocalModel(CustomModelDescriptor descriptor, bool uploadToServer = true, Action<bool, string> onComplete = null)
    {
        if (descriptor == null)
        {
            ClearLocalModel(onComplete);
            return;
        }

        LocalEquippedModelId = descriptor.ModelId;
        var localUserId = GetLocalUserId();
        if (localUserId > 0)
        {
            CustomKit.SetSavedUserModelId(localUserId, descriptor.ModelId);
            CustomKit.SaveCurrentFaceSettingsForUser(localUserId);
        }

        var localAssignment = new PlayerModelAssignment
        {
            UserId = localUserId,
            ModelId = descriptor.ModelId,
            DisplayName = descriptor.DisplayName,
            Format = descriptor.Format,
            Sha256 = descriptor.Sha256 ?? descriptor.ModelId,
            DownloadUrl = descriptor.DownloadUrl,
            FileSizeBytes = descriptor.FileSizeBytes,
            TransformConfig = descriptor.TransformConfig ?? ModelTransformConfig.Default()
        };

        if (localUserId > 0)
        {
            _assignmentsByUser[localUserId] = localAssignment;
            EnsureModelReadyAndApply(localAssignment, null);
        }

        if (CustomKit.ApplyLocalModelToAi != null && CustomKit.ApplyLocalModelToAi.Value)
        {
            CustomModelController.RefreshAllAiPlayers();
        }

        if (uploadToServer && localUserId > 0)
        {
            StartCoroutine(EquipAndSyncCoroutine(localUserId, descriptor, onComplete));
        }
        else
        {
            SetStatus($"Equipped locally: {descriptor.DisplayName}");
            onComplete?.Invoke(true, LastSyncStatus);
        }
    }

    private static JsonData BuildLoadoutMetadataJson(CustomModelDescriptor descriptor)
    {
        var meta = (descriptor?.TransformConfig ?? ModelTransformConfig.Default()).ToJsonData();
        meta["faceEnabled"] = CustomKit.EnableFacialExpressions == null || CustomKit.EnableFacialExpressions.Value;
        meta["faceBlink"] = CustomKit.EnableAutoBlink == null || CustomKit.EnableAutoBlink.Value;
        var expr = (CustomKit.DefaultExpression != null && !CustomKit.IsNullOrWhiteSpace(CustomKit.DefaultExpression.Value))
            ? CustomKit.DefaultExpression.Value.Trim().ToLowerInvariant()
            : "neutral";
        meta["faceExpression"] = expr;
        return meta;
    }

    /// <summary>
    /// Syncs the local player's saved facial expression/blink/enabled settings to the backend
    /// without re-uploading the model file.
    /// </summary>
    public void SyncLocalFaceSettings(Action<bool, string> onComplete = null)
    {
        var desc = GetLocalEquippedDescriptor();
        var localUserId = GetLocalUserId();
        if (localUserId > 0)
        {
            CustomKit.SaveCurrentFaceSettingsForUser(localUserId);
        }
        if (desc == null || localUserId <= 0)
        {
            onComplete?.Invoke(true, LastSyncStatus);
            return;
        }

        // Keep local assignment cache in sync immediately
        PlayerModelAssignment existing;
        if (_assignmentsByUser.TryGetValue(localUserId, out existing) && existing != null)
        {
            existing.FaceEnabled = CustomKit.EnableFacialExpressions == null || CustomKit.EnableFacialExpressions.Value;
            existing.FaceBlink = CustomKit.EnableAutoBlink == null || CustomKit.EnableAutoBlink.Value;
            existing.FaceExpression = CustomKit.DefaultExpression != null ? CustomKit.DefaultExpression.Value : "neutral";
        }

        if (CustomKit.AutoUploadOnEquip != null && !CustomKit.AutoUploadOnEquip.Value)
        {
            onComplete?.Invoke(true, LastSyncStatus);
            return;
        }

        if (!CustomKit.IsNullOrWhiteSpace(_lastSyncedServerModelId) &&
            string.Equals(_lastSyncedLocalModelId, desc.ModelId, StringComparison.OrdinalIgnoreCase))
        {
            StartCoroutine(UpdateLoadoutMetadataCoroutine(localUserId, desc, _lastSyncedServerModelId, _lastSyncedServerSha ?? _lastSyncedServerModelId, onComplete));
        }
        else
        {
            StartCoroutine(EquipAndSyncCoroutine(localUserId, desc, onComplete));
        }
    }

    private IEnumerator UpdateLoadoutMetadataCoroutine(int userId, CustomModelDescriptor descriptor, string syncModelId, string syncSha, Action<bool, string> onComplete)
    {
        while (_isEquipRunning)
        {
            yield return new WaitForSeconds(0.1f);
        }
        _isEquipRunning = true;

        try
        {
            var body = new JsonData();
            body["userId"] = userId;
            body["modelId"] = syncModelId;
            body["sha256"] = syncSha;
            body["displayName"] = descriptor.DisplayName ?? syncModelId;
            body["format"] = descriptor.GetFormatWireName();
            body["metadata"] = BuildLoadoutMetadataJson(descriptor);

            var bodyBytes = Encoding.UTF8.GetBytes(body.ToJson());
            using (var putReq = new UnityWebRequest(CustomKit.GetApiUrl($"players/{userId}/model"), "PUT"))
            {
                putReq.uploadHandler = new UploadHandlerRaw(bodyBytes);
                putReq.downloadHandler = new DownloadHandlerBuffer();
                putReq.SetRequestHeader("Content-Type", "application/json");
                AttachClientAuthHeaders(putReq, userId);
                yield return putReq.Send();

                if (putReq.isError || putReq.responseCode < 200 || putReq.responseCode >= 300)
                {
                    var detail = FormatHttpError(putReq);
                    var err = $"Face sync failed ({detail}).";
                    CustomKit.LogDebug(err);
                    SetStatus(err);
                    onComplete?.Invoke(false, err);
                    yield break;
                }
            }

            SetStatus($"Synced: {descriptor.DisplayName}");
            CustomKit.LogDebug($"Synced facial settings for '{descriptor.DisplayName}' (user {userId}).");
            onComplete?.Invoke(true, LastSyncStatus);
        }
        finally
        {
            _isEquipRunning = false;
        }
    }

    public void ClearLocalModel(Action<bool, string> onComplete = null)
    {
        LocalEquippedModelId = null;
        _lastSyncedLocalModelId = null;
        _lastSyncedServerModelId = null;
        _lastSyncedServerSha = null;

        var localUserId = GetLocalUserId();
        if (localUserId > 0)
        {
            CustomKit.SetSavedUserModelId(localUserId, string.Empty);
            _assignmentsByUser.Remove(localUserId);
            CustomModelController.RefreshAllForUser(localUserId, null);
            if (CustomKit.ApplyLocalModelToAi != null && CustomKit.ApplyLocalModelToAi.Value)
            {
                CustomModelController.RefreshAllAiPlayers();
            }
            StartCoroutine(DeletePlayerAssignmentCoroutine(localUserId, onComplete));
        }
        else
        {
            if (CustomKit.ApplyLocalModelToAi != null && CustomKit.ApplyLocalModelToAi.Value)
            {
                CustomModelController.RefreshAllAiPlayers();
            }
            SetStatus("Reset to vanilla avatar.");
            onComplete?.Invoke(true, LastSyncStatus);
        }
    }

    private void RestoreLastEquippedModelForUser(int userId)
    {
        if (userId <= 0) return;

        LocalEquippedModelId = null;
        _lastSyncedLocalModelId = null;
        _lastSyncedServerModelId = null;
        _lastSyncedServerSha = null;

        // Restore this account's saved facial settings (or clean defaults if this account hasn't saved on this PC yet)
        CustomKit.LoadSavedFaceSettingsForUser(userId, resetToDefaultsIfMissing: true);

        string savedId;
        if (!CustomKit.TryGetSavedUserModelId(userId, out savedId))
        {
            // Account has never saved a loadout on this PC -> do NOT overwrite with another account's local config;
            // fetch this account's own synced loadout from the server instead!
            RequestUserModelSync(userId);
            return;
        }

        if (CustomKit.IsNullOrWhiteSpace(savedId))
        {
            // Account explicitly chose Vanilla on this PC
            return;
        }

        var desc = CustomKitManager.ModelLibrary?.FindByNameOrId(savedId.Trim());
        if (desc != null)
        {
            CustomKit.LogDebug($"Restoring previously equipped custom model for user {userId}: {desc.DisplayName}");
            EquipLocalModel(desc, uploadToServer: CustomKit.AutoUploadOnEquip == null || CustomKit.AutoUploadOnEquip.Value);
        }
        else
        {
            // Saved model isn't in local Models/ folder (e.g. a server catalog model) -> fetch from server
            RequestUserModelSync(userId);
        }
    }

    private IEnumerator FlushPendingUserBatchSoon()
    {
        yield return new WaitForSeconds(0.4f);
        if (!_isBatchSyncRunning && _pendingBatchUserIds.Count > 0)
        {
            yield return StartCoroutine(BatchFetchPlayerModelsCoroutine());
        }
    }

    private IEnumerator EquipAndSyncCoroutine(int userId, CustomModelDescriptor descriptor, Action<bool, string> onComplete)
    {
        while (_isEquipRunning)
        {
            yield return new WaitForSeconds(0.1f);
        }
        _isEquipRunning = true;

        try
        {
            string syncModelId = descriptor.ModelId;
            string syncSha = descriptor.Sha256 ?? descriptor.ModelId;

            // If it's a local model, ensure it is uploaded (deduplicated by SHA-256)
            if (descriptor.Source == CustomModelSource.Local &&
                (CustomKit.AutoUploadOnEquip == null || CustomKit.AutoUploadOnEquip.Value))
            {
                // Skip stale equip requests if the user already clicked another model while browsing
                if (!string.Equals(LocalEquippedModelId, descriptor.ModelId, StringComparison.OrdinalIgnoreCase))
                {
                    yield break;
                }

                string sha = descriptor.Sha256;
                string fileName = Path.GetFileName(descriptor.LocalPath);
                CustomModelFormat uploadFormat = descriptor.Format;
                byte[] payload = null;

                // GLB files are always GZip-compressed before upload so server storage and downloads stay ~70% smaller.
                // If local file is already .glb.gz, its precomputed file SHA already matches the upload SHA;
                // otherwise compress + hash on ThreadPool before checking /exists so SHA-256 matches server & clients!
                bool needsUpfrontPackage = CustomKit.IsNullOrWhiteSpace(sha) ||
                                           descriptor.Format == CustomModelFormat.ObjPackage ||
                                           (descriptor.Format == CustomModelFormat.Glb && !ModelPackageUtil.IsFileGzipped(descriptor.LocalPath));
                if (needsUpfrontPackage)
                {
                    Exception pkgErr = null;
                    bool pkgDone = false;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            payload = ModelPackageUtil.BuildUploadPayload(descriptor, out fileName, out uploadFormat);
                            sha = ModelPackageUtil.ComputeSha256Hex(payload);
                        }
                        catch (Exception ex) { pkgErr = ex; }
                        finally { pkgDone = true; }
                    });
                    while (!pkgDone) yield return null;

                    if (pkgErr != null)
                    {
                        var err = $"Failed packaging model: {pkgErr.Message}";
                        CustomKit.LogError(err);
                        SetStatus(err);
                        onComplete?.Invoke(false, err);
                        yield break;
                    }

                    syncSha = sha;
                    syncModelId = sha;
                }

                var maxBytes = (long)(CustomKit.MaxDownloadSizeMB != null ? CustomKit.MaxDownloadSizeMB.Value : 10) * 1024L * 1024L;
                long knownSize = payload != null ? payload.Length : descriptor.FileSizeBytes;
                if (knownSize > maxBytes)
                {
                    var err = $"Model exceeds max size ({knownSize / (1024 * 1024)} MB > {maxBytes / (1024 * 1024)} MB). Equipped locally only.";
                    CustomKit.LogWarning(err);
                    SetStatus(err);
                    onComplete?.Invoke(false, err);
                    yield break;
                }

                // Step 1: Check if model hash already exists on server BEFORE reading file bytes off disk!
                bool existsOnServer = false;
                SetStatus($"Checking server for '{descriptor.DisplayName}'...");
                using (var headReq = UnityWebRequest.Get(CustomKit.GetApiUrl($"models/{sha}/exists")))
                {
                    yield return headReq.Send();
                    if (!headReq.isError && headReq.responseCode == 200)
                    {
                        try
                        {
                            var resp = JsonMapper.ToObject(headReq.downloadHandler.text);
                            existsOnServer = ModelTransformConfig.ReadBool(resp, "exists", false);
                            var dlUrl = ModelTransformConfig.ReadString(resp, "downloadUrl", null);
                            if (!CustomKit.IsNullOrWhiteSpace(dlUrl)) descriptor.DownloadUrl = dlUrl;
                        }
                        catch
                        {
                            existsOnServer = false;
                        }
                    }
                }

                if (!string.Equals(LocalEquippedModelId, descriptor.ModelId, StringComparison.OrdinalIgnoreCase))
                {
                    yield break;
                }

                // Step 2: Upload if not yet on server (read file bytes on ThreadPool so UI never hitches!)
                if (!existsOnServer)
                {
                    if (payload == null)
                    {
                        Exception readErr = null;
                        bool readDone = false;
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            try { payload = ModelPackageUtil.BuildUploadPayload(descriptor, out fileName, out uploadFormat); }
                            catch (Exception ex) { readErr = ex; }
                            finally { readDone = true; }
                        });
                        while (!readDone) yield return null;

                        if (readErr != null || payload == null)
                        {
                            var err = $"Failed reading model for upload: {readErr?.Message}";
                            CustomKit.LogError(err);
                            SetStatus(err);
                            onComplete?.Invoke(false, err);
                            yield break;
                        }
                    }

                    SetStatus($"Uploading '{descriptor.DisplayName}' ({FormatBytes(payload.Length)})...");
                    var form = new WWWForm();
                    form.AddField("userId", userId);
                    form.AddField("sha256", sha);
                    form.AddField("displayName", descriptor.DisplayName ?? fileName);
                    form.AddField("format", uploadFormat == CustomModelFormat.AssetBundle ? "assetbundle" : (uploadFormat == CustomModelFormat.Glb ? "glb" : (uploadFormat == CustomModelFormat.ObjPackage ? "obj_zip" : "obj")));
                    form.AddField("metadata", (descriptor.TransformConfig ?? ModelTransformConfig.Default()).ToJsonData().ToJson());
                    form.AddBinaryData("file", payload, fileName, "application/octet-stream");

                    using (var uploadReq = UnityWebRequest.Post(CustomKit.GetApiUrl("models/upload"), form))
                    {
                        AttachClientAuthHeaders(uploadReq, userId);
                        yield return uploadReq.Send();
                        if (uploadReq.isError || uploadReq.responseCode < 200 || uploadReq.responseCode >= 300)
                        {
                            var detail = FormatHttpError(uploadReq);
                            var err = $"Upload failed ({detail}). Model active locally.";
                            CustomKit.LogDebug(err);
                            SetStatus(err);
                            onComplete?.Invoke(false, err);
                            yield break;
                        }

                        try
                        {
                            var resp = JsonMapper.ToObject(uploadReq.downloadHandler.text);
                            var serverModelId = ModelTransformConfig.ReadString(resp, "modelId", sha);
                            var dlUrl = ModelTransformConfig.ReadString(resp, "downloadUrl", null);
                            if (!CustomKit.IsNullOrWhiteSpace(serverModelId)) syncModelId = serverModelId;
                            if (!CustomKit.IsNullOrWhiteSpace(dlUrl)) descriptor.DownloadUrl = dlUrl;
                        }
                        catch (Exception ex)
                        {
                            CustomKit.LogWarning($"Could not parse upload response JSON: {ex.Message}");
                        }
                    }
                }
            }

            // Step 3: Assign model to local player's UserId on the backend
            SetStatus($"Syncing equipped model '{descriptor.DisplayName}'...");
            var body = new JsonData();
            body["userId"] = userId;
            body["modelId"] = syncModelId;
            body["sha256"] = syncSha;
            body["displayName"] = descriptor.DisplayName ?? syncModelId;
            body["format"] = descriptor.GetFormatWireName();
            body["metadata"] = BuildLoadoutMetadataJson(descriptor);

            var bodyBytes = Encoding.UTF8.GetBytes(body.ToJson());
            using (var putReq = new UnityWebRequest(CustomKit.GetApiUrl($"players/{userId}/model"), "PUT"))
            {
                putReq.uploadHandler = new UploadHandlerRaw(bodyBytes);
                putReq.downloadHandler = new DownloadHandlerBuffer();
                putReq.SetRequestHeader("Content-Type", "application/json");
                AttachClientAuthHeaders(putReq, userId);
                yield return putReq.Send();

                if (putReq.isError || putReq.responseCode < 200 || putReq.responseCode >= 300)
                {
                    var detail = FormatHttpError(putReq);
                    var err = $"Sync failed ({detail}). Active locally.";
                    CustomKit.LogDebug(err);
                    SetStatus(err);
                    onComplete?.Invoke(false, err);
                    yield break;
                }
            }

            _lastSyncedLocalModelId = descriptor.ModelId;
            _lastSyncedServerModelId = syncModelId;
            _lastSyncedServerSha = syncSha;

            SetStatus($"Synced: {descriptor.DisplayName}");
            CustomKit.LogDebug($"Synced custom model '{descriptor.DisplayName}' (id={descriptor.ModelId}) for user {userId}.");
            onComplete?.Invoke(true, LastSyncStatus);
        }
        finally
        {
            _isEquipRunning = false;
        }
    }

    private IEnumerator DeletePlayerAssignmentCoroutine(int userId, Action<bool, string> onComplete)
    {
        SetStatus("Clearing synced model...");
        using (var delReq = UnityWebRequest.Delete(CustomKit.GetApiUrl($"players/{userId}/model")))
        {
            delReq.downloadHandler = new DownloadHandlerBuffer();
            AttachClientAuthHeaders(delReq, userId);
            yield return delReq.Send();
            if (delReq.isError && delReq.responseCode != 404)
            {
                var err = $"Cleared locally (server sync failed: {delReq.error}).";
                CustomKit.LogDebug(err);
                SetStatus(err);
                onComplete?.Invoke(false, err);
                yield break;
            }
        }

        SetStatus("Reset to vanilla avatar.");
        onComplete?.Invoke(true, LastSyncStatus);
    }

    private IEnumerator BatchFetchPlayerModelsCoroutine()
    {
        if (_isBatchSyncRunning || _pendingBatchUserIds.Count == 0) yield break;
        _isBatchSyncRunning = true;

        try
        {
            var batchIds = new List<int>(_pendingBatchUserIds);
            _pendingBatchUserIds.Clear();

            var payload = new JsonData();
            var idsArray = new JsonData();
            for (int i = 0; i < batchIds.Count; i++)
            {
                idsArray.Add(batchIds[i]);
            }
            payload["userIds"] = idsArray;

            var bodyBytes = Encoding.UTF8.GetBytes(payload.ToJson());
            using (var req = new UnityWebRequest(CustomKit.GetApiUrl("players/models/batch"), "POST"))
            {
                req.uploadHandler = new UploadHandlerRaw(bodyBytes);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                yield return req.Send();

                if (req.isError || req.responseCode != 200)
                {
                    CustomKit.LogDebug($"Batch model sync failed (HTTP {req.responseCode}): {req.error}");
                    yield break;
                }

                try
                {
                    var root = JsonMapper.ToObject(req.downloadHandler.text);
                    JsonData playersObj = ModelTransformConfig.HasKey(root, "players")
                        ? root["players"]
                        : root;

                    if (playersObj != null && playersObj.IsObject)
                    {
                        var localId = GetLocalUserId();
                        foreach (var uid in batchIds)
                        {
                            var key = uid.ToString();
                            if (ModelTransformConfig.HasKey(playersObj, key) && playersObj[key] != null && playersObj[key].IsObject)
                            {
                                var assignment = PlayerModelAssignment.FromJson(uid, playersObj[key]);
                                if (assignment != null && assignment.HasModel)
                                {
                                    // If this is the local player and LocalEquippedModelId isn't set yet (either a fresh PC
                                    // OR a saved remote/catalog model not present in local Models/), adopt the server-synced
                                    // model ID so the UI highlights it and /customkit ai recognizes it — unless the user
                                    // explicitly saved Vanilla on this PC.
                                    if (uid == localId && CustomKit.IsNullOrWhiteSpace(LocalEquippedModelId))
                                    {
                                        string savedLocalModelId;
                                        bool hasSavedEntry = CustomKit.TryGetSavedUserModelId(localId, out savedLocalModelId);
                                        bool explicitlySavedVanilla = hasSavedEntry && CustomKit.IsNullOrWhiteSpace(savedLocalModelId);
                                        if (!explicitlySavedVanilla)
                                        {
                                            LocalEquippedModelId = assignment.ModelId;
                                            _lastSyncedLocalModelId = assignment.ModelId;
                                            _lastSyncedServerModelId = assignment.ModelId;
                                            _lastSyncedServerSha = assignment.Sha256 ?? assignment.ModelId;

                                            if (!hasSavedEntry && assignment.HasFaceMetadata)
                                            {
                                                if (assignment.FaceEnabled.HasValue && CustomKit.EnableFacialExpressions != null)
                                                    CustomKit.EnableFacialExpressions.Value = assignment.FaceEnabled.Value;
                                                if (assignment.FaceBlink.HasValue && CustomKit.EnableAutoBlink != null)
                                                    CustomKit.EnableAutoBlink.Value = assignment.FaceBlink.Value;
                                                if (!CustomKit.IsNullOrWhiteSpace(assignment.FaceExpression) && CustomKit.DefaultExpression != null)
                                                    CustomKit.DefaultExpression.Value = assignment.FaceExpression.Trim().ToLowerInvariant();
                                                FacialExpressionController.NotifySettingsChanged();
                                            }

                                            OnSyncStateChanged?.Invoke();
                                        }
                                    }

                                    PlayerModelAssignment prev;
                                    bool modelChanged = !_assignmentsByUser.TryGetValue(uid, out prev) ||
                                                        prev == null ||
                                                        !string.Equals(prev.ModelId, assignment.ModelId, StringComparison.OrdinalIgnoreCase);
                                    bool faceChanged = !modelChanged && !assignment.HasSameFaceSettings(prev);

                                    _assignmentsByUser[uid] = assignment;
                                    if (modelChanged)
                                    {
                                        EnsureModelReadyAndApply(assignment, null);
                                        if (uid == localId && CustomKit.ApplyLocalModelToAi != null && CustomKit.ApplyLocalModelToAi.Value)
                                        {
                                            CustomModelController.RefreshAllAiPlayers();
                                        }
                                    }
                                    else if (faceChanged)
                                    {
                                        CustomModelController.RefreshFaceForUser(uid, assignment);
                                    }
                                }
                            }
                            else if (uid != localId)
                            {
                                // Remote player cleared their custom model
                                if (_assignmentsByUser.Remove(uid))
                                {
                                    CustomModelController.RefreshAllForUser(uid, null);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    CustomKit.LogWarning($"Error parsing batch player models response: {ex.Message}");
                }
            }
        }
        finally
        {
            _isBatchSyncRunning = false;
        }
    }

    private IEnumerator FetchCatalogCoroutine()
    {
        if (_isCatalogFetchRunning) yield break;
        _isCatalogFetchRunning = true;

        try
        {
            using (var req = UnityWebRequest.Get(CustomKit.GetApiUrl("models")))
            {
                yield return req.Send();
                if (req.isError || req.responseCode != 200)
                {
                    CustomKit.LogDebug($"Catalog fetch skipped/unavailable (HTTP {req.responseCode}): {req.error}");
                    yield break;
                }

                try
                {
                    var root = JsonMapper.ToObject(req.downloadHandler.text);
                    JsonData list = ModelTransformConfig.HasKey(root, "models")
                        ? root["models"]
                        : root;

                    var catalog = new List<CustomModelDescriptor>();
                    if (list != null && list.IsArray)
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            var item = list[i];
                            if (item == null || !item.IsObject) continue;

                            var modelId = ModelTransformConfig.ReadString(item, "modelId", null);
                            if (CustomKit.IsNullOrWhiteSpace(modelId)) continue;

                            var desc = new CustomModelDescriptor
                            {
                                ModelId = modelId,
                                Sha256 = ModelTransformConfig.ReadString(item, "sha256", modelId),
                                DisplayName = ModelTransformConfig.ReadString(item, "displayName", modelId),
                                Format = CustomModelDescriptor.ParseFormatWireName(ModelTransformConfig.ReadString(item, "format", null)),
                                Source = CustomModelSource.ServerCatalog,
                                DownloadUrl = ModelTransformConfig.ReadString(item, "downloadUrl", null),
                                FileSizeBytes = ModelTransformConfig.ReadLong(item, "fileSize", 0)
                            };

                            if (ModelTransformConfig.HasKey(item, "metadata") && item["metadata"] != null && item["metadata"].IsObject)
                            {
                                desc.TransformConfig = ModelTransformConfig.FromJson(item["metadata"]);
                            }

                            catalog.Add(desc);
                        }
                    }

                    CustomKitManager.ModelLibrary?.SetCatalogModels(catalog);
                    CustomKit.LogDebug($"Fetched {catalog.Count} catalog model(s) from CustomKit backend.");
                }
                catch (Exception ex)
                {
                    CustomKit.LogWarning($"Failed parsing catalog response: {ex.Message}");
                }
            }
        }
        finally
        {
            _isCatalogFetchRunning = false;
        }
    }

    private void EnsureModelReadyAndApply(PlayerModelAssignment assignment, CustomModelController specificController)
    {
        if (assignment == null || !assignment.HasModel) return;
        var library = CustomKitManager.ModelLibrary;
        if (library == null) return;

        // 1. Check if already in ModelLibrary with a local path (local model or previously cached)
        var existing = library.GetDescriptor(assignment.ModelId);
        if (existing != null && !CustomKit.IsNullOrWhiteSpace(existing.LocalPath))
        {
            ApplyDescriptorToTargets(assignment.UserId, existing, specificController);
            return;
        }

        // 2. Check disk cache
        var shaKey = !CustomKit.IsNullOrWhiteSpace(assignment.Sha256) ? assignment.Sha256 : assignment.ModelId;
        var cachedPath = library.FindCachedFileForModel(shaKey, assignment.Format);
        if (cachedPath != null)
        {
            var desc = assignment.ToDescriptor(cachedPath);
            library.RegisterOrUpdateDescriptor(desc);
            ApplyDescriptorToTargets(assignment.UserId, desc, specificController);
            return;
        }

        // 3. Download asynchronously from server
        var downloadUrl = !CustomKit.IsNullOrWhiteSpace(assignment.DownloadUrl)
            ? assignment.DownloadUrl
            : CustomKit.GetApiUrl($"models/{assignment.ModelId}/download");

        if (!_downloadsInFlight.Contains(assignment.ModelId))
        {
            StartCoroutine(DownloadAndApplyCoroutine(assignment, downloadUrl));
        }
    }

    private IEnumerator DownloadAndApplyCoroutine(PlayerModelAssignment assignment, string downloadUrl)
    {
        _downloadsInFlight.Add(assignment.ModelId);

        try
        {
            var maxBytes = (long)(CustomKit.MaxDownloadSizeMB != null ? CustomKit.MaxDownloadSizeMB.Value : 10) * 1024L * 1024L;
            if (assignment.FileSizeBytes > maxBytes)
            {
                CustomKit.LogWarning($"Skipping download of '{assignment.DisplayName}': file size {assignment.FileSizeBytes} exceeds {maxBytes} byte limit.");
                yield break;
            }

            CustomKit.LogDebug($"Downloading custom model '{assignment.DisplayName}' (id={assignment.ModelId}) from {downloadUrl}...");
            using (var req = UnityWebRequest.Get(downloadUrl))
            {
                yield return req.Send();
                if (req.isError || req.responseCode != 200)
                {
                    CustomKit.LogWarning($"Failed to download model '{assignment.DisplayName}' (HTTP {req.responseCode}): {req.error}");
                    yield break;
                }

                var data = req.downloadHandler.data;
                if (data == null || data.Length == 0)
                {
                    CustomKit.LogWarning($"Downloaded model '{assignment.DisplayName}' was empty.");
                    yield break;
                }

                if (data.Length > maxBytes)
                {
                    CustomKit.LogWarning($"Downloaded model '{assignment.DisplayName}' exceeded max size limit ({data.Length} bytes). Discarding.");
                    yield break;
                }

                // Verify SHA-256 integrity if server provided a 64-char hex hash
                var computedSha = ModelPackageUtil.ComputeSha256Hex(data);
                if (!CustomKit.IsNullOrWhiteSpace(assignment.Sha256) &&
                    assignment.Sha256.Length == 64 &&
                    !string.Equals(computedSha, assignment.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    CustomKit.LogWarning($"SHA-256 mismatch for '{assignment.DisplayName}' (expected {assignment.Sha256}, got {computedSha}). Discarding.");
                    yield break;
                }

                var library = CustomKitManager.ModelLibrary;
                var cachePath = library.GetCacheFilePath(computedSha, assignment.Format, isGzipped: ModelPackageUtil.IsGzipBytes(data));
                File.WriteAllBytes(cachePath, data);

                var desc = assignment.ToDescriptor(cachePath);
                desc.Sha256 = computedSha;
                desc.FileSizeBytes = data.Length;
                library.RegisterOrUpdateDescriptor(desc);

                CustomKit.LogDebug($"Cached remote model '{desc.DisplayName}' ({FormatBytes(data.Length)}) to {cachePath}.");

                // Apply to all players currently assigned this model
                foreach (var kv in _assignmentsByUser)
                {
                    if (kv.Value != null && string.Equals(kv.Value.ModelId, assignment.ModelId, StringComparison.OrdinalIgnoreCase))
                    {
                        CustomModelController.RefreshAllForUser(kv.Key, desc);
                    }
                }

                if (string.Equals(LocalEquippedModelId, assignment.ModelId, StringComparison.OrdinalIgnoreCase))
                {
                    OnSyncStateChanged?.Invoke();
                    if (CustomKit.ApplyLocalModelToAi != null && CustomKit.ApplyLocalModelToAi.Value)
                    {
                        CustomModelController.RefreshAllAiPlayers();
                    }
                }
            }
        }
        finally
        {
            _downloadsInFlight.Remove(assignment.ModelId);
        }
    }

    /// <summary>
    /// Downloads an uncached server-catalog model into the local disk cache for turntable preview
    /// without equipping or syncing it to the backend.
    /// </summary>
    public void DownloadForPreview(CustomModelDescriptor descriptor, Action<CustomModelDescriptor> onReady)
    {
        if (descriptor == null)
        {
            onReady?.Invoke(null);
            return;
        }
        if (!CustomKit.IsNullOrWhiteSpace(descriptor.LocalPath) && File.Exists(descriptor.LocalPath))
        {
            onReady?.Invoke(descriptor);
            return;
        }
        var library = CustomKitManager.ModelLibrary;
        if (library != null)
        {
            var cached = library.FindCachedFileForModel(descriptor.Sha256 ?? descriptor.ModelId, descriptor.Format);
            if (cached != null)
            {
                descriptor.LocalPath = cached;
                onReady?.Invoke(descriptor);
                return;
            }
        }
        StartCoroutine(DownloadForPreviewCoroutine(descriptor, onReady));
    }

    private IEnumerator DownloadForPreviewCoroutine(CustomModelDescriptor descriptor, Action<CustomModelDescriptor> onReady)
    {
        var downloadUrl = !CustomKit.IsNullOrWhiteSpace(descriptor.DownloadUrl)
            ? descriptor.DownloadUrl
            : CustomKit.GetApiUrl($"models/{descriptor.ModelId}/download");

        var maxBytes = (long)(CustomKit.MaxDownloadSizeMB != null ? CustomKit.MaxDownloadSizeMB.Value : 10) * 1024L * 1024L;
        if (descriptor.FileSizeBytes > maxBytes)
        {
            CustomKit.LogWarning($"Skipping preview download of '{descriptor.DisplayName}': file size {descriptor.FileSizeBytes} exceeds {maxBytes} byte limit.");
            onReady?.Invoke(null);
            yield break;
        }

        using (var req = UnityWebRequest.Get(downloadUrl))
        {
            yield return req.Send();
            if (req.isError || req.responseCode != 200 || req.downloadHandler.data == null || req.downloadHandler.data.Length == 0)
            {
                CustomKit.LogDebug($"Preview download failed for '{descriptor.DisplayName}' (HTTP {req.responseCode}).");
                onReady?.Invoke(null);
                yield break;
            }

            var data = req.downloadHandler.data;
            if (data.Length > maxBytes)
            {
                CustomKit.LogWarning($"Preview download '{descriptor.DisplayName}' exceeded max size limit ({data.Length} bytes).");
                onReady?.Invoke(null);
                yield break;
            }

            var computedSha = ModelPackageUtil.ComputeSha256Hex(data);
            if (!CustomKit.IsNullOrWhiteSpace(descriptor.Sha256) &&
                descriptor.Sha256.Length == 64 &&
                !string.Equals(computedSha, descriptor.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                CustomKit.LogWarning($"SHA-256 mismatch on preview download for '{descriptor.DisplayName}'.");
                onReady?.Invoke(null);
                yield break;
            }

            var library = CustomKitManager.ModelLibrary;
            var cachePath = library.GetCacheFilePath(computedSha, descriptor.Format, isGzipped: ModelPackageUtil.IsGzipBytes(data));
            File.WriteAllBytes(cachePath, data);
            descriptor.LocalPath = cachePath;
            descriptor.Sha256 = computedSha;
            descriptor.FileSizeBytes = data.Length;
            library.RegisterOrUpdateDescriptor(descriptor);
            onReady?.Invoke(descriptor);
        }
    }

    private static void AttachClientAuthHeaders(UnityWebRequest req, int userId)
    {
        if (req == null) return;
        if (userId > 0)
        {
            req.SetRequestHeader("X-Goi-User-Id", userId.ToString());
        }

        if (CustomKit.ClientAuthToken != null && !CustomKit.IsNullOrWhiteSpace(CustomKit.ClientAuthToken.Value))
        {
            req.SetRequestHeader("X-CustomKit-Token", CustomKit.ClientAuthToken.Value.Trim());
        }

        try
        {
            ulong steamId = 0;
            if (NetworkedPlayer.Local != null && NetworkedPlayer.Local.SteamIdRaw > 0)
            {
                steamId = NetworkedPlayer.Local.SteamIdRaw;
            }
            else if (SteamUserBehaviour.Instance != null)
            {
                steamId = SteamUserBehaviour.Instance.GetUserId();
            }
            if (steamId > 0)
            {
                req.SetRequestHeader("X-Steam-Id", steamId.ToString());
            }
        }
        catch
        {
            // Ignore if Steam is not initialized
        }
    }

    private static string FormatHttpError(UnityWebRequest req)
    {
        if (req == null) return "Unknown error";
        string bodyErr = null;
        try
        {
            var text = req.downloadHandler != null ? req.downloadHandler.text : null;
            if (!CustomKit.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith("{"))
            {
                var parsed = JsonMapper.ToObject(text);
                bodyErr = ModelTransformConfig.ReadString(parsed, "error", null)
                    ?? ModelTransformConfig.ReadString(parsed, "message", null);
            }
        }
        catch
        {
            // Ignore non-JSON error body
        }

        if (!CustomKit.IsNullOrWhiteSpace(bodyErr))
        {
            return $"HTTP {req.responseCode}: {bodyErr}";
        }
        return CustomKit.IsNullOrWhiteSpace(req.error)
            ? $"HTTP {req.responseCode}"
            : $"HTTP {req.responseCode}: {req.error}";
    }

    private static void ApplyDescriptorToTargets(int userId, CustomModelDescriptor descriptor, CustomModelController specificController)
    {
        if (specificController != null)
        {
            specificController.ApplyModel(descriptor);
        }
        CustomModelController.RefreshAllForUser(userId, descriptor);
    }

    private void SetStatus(string status)
    {
        LastSyncStatus = status;
        OnSyncStateChanged?.Invoke();
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024f:0.0} KB";
        return $"{bytes / (1024f * 1024f):0.00} MB";
    }
}
