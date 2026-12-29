using LitJson;
using Muse.Icarus.Coop.WorldMap;
using Muse.Networking;
using System;

namespace DataKit.Tasks;

/// <summary>
/// Uploads current world map data for all territories. Currently used to get 5 recent battle logs for each faction, mission data, and war goals.
/// </summary>
public class WorldMapDataTask : ScheduledUploadTask
{
    protected override string ApiEndpoint => "world-map-data";
    protected override TimeSpan InitialDelay => TimeSpan.FromSeconds(12);
    protected override TimeSpan BackupInterval => TimeSpan.FromMinutes(5);

    protected override void FetchPayload(Action<FetchPayloadResult> onComplete)
    {
        int submitterId = NetworkedPlayer.Local.UserId;

        WorldMapEntity.dataQueryDataCall.Invoke(null, (ExtensionResponse resp) =>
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
