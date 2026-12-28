using System;
using System.Collections;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace DataKit.Tasks;

/// <summary>
/// Base class for World Map data upload tasks combining event-driven quick updates
/// (with debouncing, cooldown, and client-side payload deduplication) with a
/// timer-based backup submission loop.
/// </summary>
public abstract class ScheduledUploadTask : MonoBehaviour
{
    protected sealed class FetchPayloadResult
    {
        public string PayloadJson { get; set; }
        public string FingerprintSource { get; set; }
        public bool Success { get; set; }
    }

    public bool IsRunning { get; private set; }
    public DateTime? LastRun { get; private set; }
    public DateTime? LastUpload { get; private set; }
    public int TaskStartCount { get; private set; }
    public int TaskCompleteCount { get; private set; }
    public int SkippedUnchangedCount { get; private set; }

    protected abstract string ApiEndpoint { get; }
    protected abstract TimeSpan InitialDelay { get; }
    protected abstract TimeSpan BackupInterval { get; }
    protected virtual TimeSpan MinEventCooldown => TimeSpan.FromSeconds(15);
    protected virtual TimeSpan RequestTimeout => TimeSpan.FromSeconds(30);

    protected abstract void FetchPayload(Action<FetchPayloadResult> onComplete);

    private string _lastUploadedFingerprint;
    private Coroutine _backupLoopCoroutine;
    private Coroutine _pendingTriggerCoroutine;
    private bool _rerunAfterCurrent;
    private string _pendingReason;

    private void Start()
    {
        _backupLoopCoroutine = StartCoroutine(BackupTimerLoop());
    }

    private void OnDestroy()
    {
        if (_backupLoopCoroutine != null)
        {
            StopCoroutine(_backupLoopCoroutine);
            _backupLoopCoroutine = null;
        }
        if (_pendingTriggerCoroutine != null)
        {
            StopCoroutine(_pendingTriggerCoroutine);
            _pendingTriggerCoroutine = null;
        }
    }

    private IEnumerator BackupTimerLoop()
    {
        yield return new WaitForSeconds((float)InitialDelay.TotalSeconds);

        if (!IsRunning && NetworkedPlayer.Local is not null)
        {
            StartMainTask("startup");
        }

        while (enabled)
        {
            float waitSeconds = (float)BackupInterval.TotalSeconds;
            if (LastRun.HasValue)
            {
                double elapsed = (DateTime.UtcNow - LastRun.Value).TotalSeconds;
                double remaining = BackupInterval.TotalSeconds - elapsed;
                waitSeconds = remaining > 1.0 ? (float)remaining : 1f;
            }

            yield return new WaitForSeconds(waitSeconds);

            if (IsRunning || NetworkedPlayer.Local is null) continue;
            if (LastRun.HasValue && DateTime.UtcNow - LastRun.Value < BackupInterval) continue;

            StartMainTask("backup-timer");
        }
    }

    public void RequestQuickUpdate(string reason, float delaySeconds = 2f)
    {
        if (NetworkedPlayer.Local is null || !isActiveAndEnabled) return;

        if (IsRunning)
        {
            _rerunAfterCurrent = true;
            _pendingReason = reason;
            return;
        }

        float waitSeconds = Math.Max(0.25f, delaySeconds);
        if (LastRun.HasValue)
        {
            double cooldownRemaining = MinEventCooldown.TotalSeconds - (DateTime.UtcNow - LastRun.Value).TotalSeconds;
            if (cooldownRemaining > waitSeconds)
            {
                waitSeconds = (float)cooldownRemaining;
            }
        }

        if (_pendingTriggerCoroutine != null)
        {
            _pendingReason = reason;
            return;
        }

        _pendingReason = reason;
        _pendingTriggerCoroutine = StartCoroutine(DelayedTriggerCoroutine(waitSeconds));
    }

    private IEnumerator DelayedTriggerCoroutine(float waitSeconds)
    {
        yield return new WaitForSeconds(waitSeconds);
        _pendingTriggerCoroutine = null;

        string reason = _pendingReason ?? "event";
        _pendingReason = null;

        if (IsRunning || NetworkedPlayer.Local is null) yield break;
        StartMainTask(reason);
    }

    public void BeginTask()
    {
        if (IsRunning || NetworkedPlayer.Local is null) return;

        if (_pendingTriggerCoroutine != null)
        {
            StopCoroutine(_pendingTriggerCoroutine);
            _pendingTriggerCoroutine = null;
        }
        _pendingReason = null;

        StartMainTask("manual");
    }

    private void StartMainTask(string triggerReason)
    {
        if (IsRunning || NetworkedPlayer.Local is null) return;
        StartCoroutine(MainTask(triggerReason));
    }

    private IEnumerator MainTask(string triggerReason)
    {
        if (NetworkedPlayer.Local is null) yield break;

        IsRunning = true;
        TaskStartCount++;
        LastRun = DateTime.UtcNow;

        bool fetchDone = false;
        FetchPayloadResult fetchResult = null;
        try
        {
            FetchPayload(result =>
            {
                fetchResult = result;
                fetchDone = true;
            });
        }
        catch (Exception ex)
        {
            DataKit.Log($"[{GetType().Name}] FetchPayload threw ({triggerReason}): {ex.Message}");
            FinishRun();
            yield break;
        }

        float deadline = Time.realtimeSinceStartup + (float)RequestTimeout.TotalSeconds;
        while (!fetchDone)
        {
            if (Time.realtimeSinceStartup >= deadline)
            {
                DataKit.Log($"[{GetType().Name}] Fetch timed out ({triggerReason}).");
                FinishRun();
                yield break;
            }
            yield return new WaitForSeconds(0.05f);
        }

        if (fetchResult == null || !fetchResult.Success || string.IsNullOrEmpty(fetchResult.PayloadJson))
        {
            DataKit.Log($"[{GetType().Name}] Fetch returned no data ({triggerReason}).");
            FinishRun();
            yield break;
        }

        string fingerprint = ComputeSha256Hex(fetchResult.FingerprintSource ?? fetchResult.PayloadJson);
        if (fingerprint == _lastUploadedFingerprint)
        {
            SkippedUnchangedCount++;
            DataKit.Log($"[{GetType().Name}] Unchanged ({triggerReason}), skipped upload.");
            FinishRun();
            yield break;
        }

        byte[] bodyBytes = Encoding.UTF8.GetBytes(fetchResult.PayloadJson);
        using (var request = new UnityWebRequest(DataKit.GetApiUrl(ApiEndpoint), "POST"))
        {
            request.uploadHandler = new UploadHandlerRaw(bodyBytes);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            yield return request.Send();

            if (request.isError || request.responseCode < 200 || request.responseCode >= 300)
            {
                DataKit.Log($"[{GetType().Name}] Upload failed ({triggerReason}): status={request.responseCode} error={request.error}");
            }
            else
            {
                _lastUploadedFingerprint = fingerprint;
                LastUpload = DateTime.UtcNow;
                TaskCompleteCount++;
                DataKit.Log($"[{GetType().Name}] Uploaded ({triggerReason}). Start={TaskStartCount} Complete={TaskCompleteCount} Skipped={SkippedUnchangedCount}");
            }
        }

        FinishRun();
    }

    private void FinishRun()
    {
        IsRunning = false;
        if (_rerunAfterCurrent)
        {
            _rerunAfterCurrent = false;
            string reason = _pendingReason ?? "queued";
            _pendingReason = null;
            RequestQuickUpdate(reason, 2f);
        }
    }

    private static string ComputeSha256Hex(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input ?? string.Empty);
        using var sha = new SHA256Managed();
        byte[] hash = sha.ComputeHash(bytes);
        var sb = new StringBuilder(hash.Length * 2);
        for (int i = 0; i < hash.Length; i++)
        {
            sb.Append(hash[i].ToString("x2"));
        }
        return sb.ToString();
    }
}
