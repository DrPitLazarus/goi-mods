using HarmonyLib;
using Ionic.Zlib;
using LitJson;
using MuseBase.Multiplayer.Unity;
using System;
using System.Collections;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;

namespace DataKit.Tasks;

[HarmonyPatch]
public class CachedRepositoryTask : MonoBehaviour
{
    public bool IsRunning { get; private set; } = false;
    public DateTime? LastRun { get; private set; } = null;
    public int TaskStartCount { get; private set; } = 0;
    public int TaskCompleteCount { get; private set; } = 0;

    private static readonly float _initialDelaySeconds = 10f;
    private static readonly string _buffKitCacheDir = Path.Combine(Directory.GetCurrentDirectory(), @"BepInEx\plugins\BuffKit\cache");
    private static readonly string _buffKitConfigPath = Path.Combine(_buffKitCacheDir, "dataset_cache.gz");
    private static readonly string _buffKitMetaPath = Path.Combine(_buffKitCacheDir, "startup_cache_meta.json");

    private static readonly object _stateLock = new();
    private static byte[] _pendingGzipBytes;
    private static string _pendingRawHash;
    private static string _pendingDataSetId;
    private static bool _hasPendingData = false;
    private static string _lastCheckedHash;
    private static bool _initialDelayElapsed = false;

    private sealed class ParseCacheState
    {
        public byte[] Bytes;
        public string DataSetId;
    }

    private void Start()
    {
        StartCoroutine(InitialDelayCoroutine());
    }

    private IEnumerator InitialDelayCoroutine()
    {
        yield return new WaitForSeconds(_initialDelaySeconds);
        _initialDelayElapsed = true;

        bool needsBuffKitFallback;
        lock (_stateLock)
        {
            needsBuffKitFallback = !_hasPendingData && string.IsNullOrEmpty(_lastCheckedHash);
        }

        if (needsBuffKitFallback)
        {
            TryLoadBuffKitCacheAsync();
        }
    }

    private void Update()
    {
        if (!_initialDelayElapsed || IsRunning || NetworkedPlayer.Local is null) return;

        bool hasPending;
        lock (_stateLock)
        {
            hasPending = _hasPendingData;
        }

        if (hasPending)
        {
            BeginTask();
        }
    }

    public void BeginTask()
    {
        if (IsRunning) return;
        if (NetworkedPlayer.Local is null) return;
        StartCoroutine(MainTask());
    }

    [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.ParseCacheData))]
    [HarmonyPrefix]
    private static void MuseWorldClient_ParseCacheData_Prefix(MuseWorldClient __instance, object state, out ParseCacheState __state)
    {
        if (__instance == null)
        {
            __state = null;
            return;
        }

        __state = new ParseCacheState
        {
            Bytes = state as byte[],
            DataSetId = __instance.Settings?.DataSetId
        };
    }

    [HarmonyPatch(typeof(MuseWorldClient), nameof(MuseWorldClient.ParseCacheData))]
    [HarmonyPostfix]
    private static void MuseWorldClient_ParseCacheData_Postfix(MuseWorldClient __instance, ParseCacheState __state)
    {
        if (__instance == null || __state == null) return;
        if (__state.Bytes == null || __state.Bytes.Length == 0 || string.IsNullOrEmpty(__state.DataSetId)) return;
        if (__instance.currentDataSetId != __state.DataSetId) return;

        var bytesCopy = new byte[__state.Bytes.Length];
        Buffer.BlockCopy(__state.Bytes, 0, bytesCopy, 0, __state.Bytes.Length);
        OnConfigBytesReceived(bytesCopy, __state.DataSetId);
    }

    private static void OnConfigBytesReceived(byte[] gzipBytes, string dataSetId)
    {
        ThreadPool.QueueUserWorkItem(_ => ComputeHashAndQueue(gzipBytes, dataSetId));
    }

    private static void TryLoadBuffKitCacheAsync()
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (!File.Exists(_buffKitConfigPath)) return;

                string dataSetId = null;
                if (File.Exists(_buffKitMetaPath))
                {
                    try
                    {
                        var metaText = File.ReadAllText(_buffKitMetaPath, Encoding.UTF8);
                        var metaJson = JsonMapper.ToObject(metaText);
                        if (metaJson != null && metaJson.IsObject && ((IDictionary)metaJson).Contains("LastDataSetId") && metaJson["LastDataSetId"] != null)
                        {
                            dataSetId = metaJson["LastDataSetId"].ToString();
                        }
                    }
                    catch
                    {
                        // Ignore meta read errors and fall back to MuseWorldClient.
                    }
                }

                if (string.IsNullOrEmpty(dataSetId))
                {
                    dataSetId = MuseWorldClient.Instance?.currentDataSetId ?? MuseWorldClient.Instance?.Settings?.DataSetId;
                }

                var gzipBytes = File.ReadAllBytes(_buffKitConfigPath);
                if (gzipBytes.Length == 0) return;

                ComputeHashAndQueue(gzipBytes, dataSetId);
            }
            catch (Exception ex)
            {
                DataKit.Log($"Failed to read BuffKit cache fallback: {ex.Message}");
            }
        });
    }

    private static void ComputeHashAndQueue(byte[] gzipBytes, string dataSetId)
    {
        try
        {
            string rawHash;
            using (var ms = new MemoryStream(gzipBytes))
            using (var gz = new GZipStream(ms, CompressionMode.Decompress))
            using (var sha = new SHA256Managed())
            {
                var hashBytes = sha.ComputeHash(gz);
                var sb = new StringBuilder(hashBytes.Length * 2);
                for (int i = 0; i < hashBytes.Length; i++)
                {
                    sb.Append(hashBytes[i].ToString("x2"));
                }
                rawHash = sb.ToString();
            }

            lock (_stateLock)
            {
                if (rawHash == _lastCheckedHash) return;
                _pendingGzipBytes = gzipBytes;
                _pendingRawHash = rawHash;
                _pendingDataSetId = dataSetId;
                _hasPendingData = true;
            }
        }
        catch (Exception ex)
        {
            DataKit.Log($"Failed to hash server config payload: {ex.Message}");
        }
    }

    private IEnumerator MainTask()
    {
        if (NetworkedPlayer.Local is null) yield break;

        string rawHash;
        byte[] gzipBytes;
        string dataSetId;
        lock (_stateLock)
        {
            rawHash = _pendingRawHash;
            gzipBytes = _pendingGzipBytes;
            dataSetId = _pendingDataSetId;
            _hasPendingData = false;
        }

        if (string.IsNullOrEmpty(rawHash) || gzipBytes == null || rawHash == _lastCheckedHash)
        {
            ReleasePendingBytesIfMatching(rawHash);
            yield break;
        }

        IsRunning = true;
        DataKit.Log($"Start! StartCount: {TaskStartCount} CompleteCount: {TaskCompleteCount}.");
        TaskStartCount++;
        LastRun = DateTime.UtcNow;

        var submitterId = NetworkedPlayer.Local.UserId;

        // Step 1: Check whether this rawHash is already the latest version on the server.
        var checkPayload = new JsonData
        {
            ["rawHash"] = rawHash,
            ["dataSetId"] = dataSetId ?? string.Empty,
            ["submitterId"] = submitterId
        };
        var checkBytes = Encoding.UTF8.GetBytes(checkPayload.ToJson());

        bool uploadNeeded = false;
        using (var checkRequest = new UnityWebRequest(DataKit.GetApiUrl("server-config/check"), "POST"))
        {
            checkRequest.uploadHandler = new UploadHandlerRaw(checkBytes);
            checkRequest.downloadHandler = new DownloadHandlerBuffer();
            checkRequest.SetRequestHeader("Content-Type", "application/json");
            yield return checkRequest.Send();

            if (checkRequest.isError || checkRequest.responseCode < 200 || checkRequest.responseCode >= 300)
            {
                DataKit.Log($"Check failed! status={checkRequest.responseCode} error={checkRequest.error}");
                ReleasePendingBytesIfMatching(rawHash);
                IsRunning = false;
                yield break;
            }

            try
            {
                var checkResp = JsonMapper.ToObject(checkRequest.downloadHandler.text);
                if (checkResp != null && checkResp.IsObject && ((IDictionary)checkResp).Contains("uploadNeeded"))
                {
                    uploadNeeded = (bool)checkResp["uploadNeeded"];
                }
            }
            catch (Exception ex)
            {
                DataKit.Log($"Failed to parse check response: {ex.Message}");
                ReleasePendingBytesIfMatching(rawHash);
                IsRunning = false;
                yield break;
            }
        }

        if (!uploadNeeded)
        {
            lock (_stateLock)
            {
                _lastCheckedHash = rawHash;
            }
            ReleasePendingBytesIfMatching(rawHash);
            TaskCompleteCount++;
            DataKit.Log($"Server config up to date (hash={rawHash.Substring(0, 12)}...).");
            IsRunning = false;
            yield break;
        }

        // Step 2: Upload the already-gzipped payload directly.
        using (var uploadRequest = new UnityWebRequest(DataKit.GetApiUrl("server-config"), "POST"))
        {
            uploadRequest.uploadHandler = new UploadHandlerRaw(gzipBytes);
            uploadRequest.downloadHandler = new DownloadHandlerBuffer();
            uploadRequest.SetRequestHeader("Content-Type", "application/json");
            uploadRequest.SetRequestHeader("Content-Encoding", "gzip");
            uploadRequest.SetRequestHeader("X-Submitter-Id", submitterId.ToString());
            uploadRequest.SetRequestHeader("X-Raw-Hash", rawHash);
            if (!string.IsNullOrEmpty(dataSetId))
            {
                uploadRequest.SetRequestHeader("X-Dataset-Id", dataSetId);
            }

            yield return uploadRequest.Send();

            if (uploadRequest.isError || uploadRequest.responseCode < 200 || uploadRequest.responseCode >= 300)
            {
                DataKit.Log($"Upload failed! status={uploadRequest.responseCode} error={uploadRequest.error}");
                ReleasePendingBytesIfMatching(rawHash);
                IsRunning = false;
                yield break;
            }

            lock (_stateLock)
            {
                _lastCheckedHash = rawHash;
            }
            ReleasePendingBytesIfMatching(rawHash);
            TaskCompleteCount++;
            DataKit.Log($"Upload OK! bytes={gzipBytes.Length} response={uploadRequest.downloadHandler.text}");
        }

        IsRunning = false;
    }

    private static void ReleasePendingBytesIfMatching(string rawHash)
    {
        lock (_stateLock)
        {
            if (_pendingRawHash == rawHash)
            {
                _pendingGzipBytes = null;
            }
        }
    }
}
