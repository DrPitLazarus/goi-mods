using LitJson;
using Muse.Icarus.Coop.WorldMap;
using Muse.Networking;
using System;

namespace DataKit.Tasks;

/// <summary>
/// Uploads battle progress on territories.
/// </summary>
public class TerritoryConflictsTask : ScheduledUploadTask
{
    protected override string ApiEndpoint => "territory-conflicts";
    protected override TimeSpan InitialDelay => TimeSpan.FromSeconds(10);
    protected override TimeSpan BackupInterval => TimeSpan.FromMinutes(2);

    protected override void FetchPayload(Action<FetchPayloadResult> onComplete)
    {
        int submitterId = NetworkedPlayer.Local.UserId;

        WorldMapEntity.RequestAllConflictsData((ExtensionResponse resp) =>
        {
            if (resp == null || resp.JsonData == null)
            {
                onComplete(new FetchPayloadResult { Success = false });
                return;
            }

            var payload = new JsonData
            {
                ["submitterId"] = submitterId,
                ["data"] = resp.JsonData
            };

            onComplete(new FetchPayloadResult
            {
                Success = true,
                PayloadJson = payload.ToJson(),
                FingerprintSource = resp.JsonData.ToJson()
            });
        });
    }
}
