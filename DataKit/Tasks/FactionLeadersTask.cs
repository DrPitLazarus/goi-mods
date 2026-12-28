using LitJson;
using Muse.Icarus.Coop.WorldMap;
using Muse.Networking;
using System;
using System.Collections;

namespace DataKit.Tasks;

/// <summary>
/// Uploads current faction leaders for all factions.
/// </summary>
public class FactionLeadersTask : ScheduledUploadTask
{
    protected override string ApiEndpoint => "faction-leaders";
    protected override TimeSpan InitialDelay => TimeSpan.FromSeconds(15);
    protected override TimeSpan BackupInterval => TimeSpan.FromMinutes(30);
    protected override TimeSpan MinEventCooldown => TimeSpan.FromSeconds(30);

    protected override void FetchPayload(Action<FetchPayloadResult> onComplete)
    {
        int submitterId = NetworkedPlayer.Local.UserId;

        WorldMapEntity.dataQueryDataCall.Invoke(null, (ExtensionResponse resp) =>
        {
            if (resp == null || resp.JsonData == null || !resp.JsonData.IsObject)
            {
                onComplete(new FetchPayloadResult { Success = false });
                return;
            }

            if (!((IDictionary)resp.JsonData).Contains("factions") || resp.JsonData["factions"] == null)
            {
                onComplete(new FetchPayloadResult { Success = false });
                return;
            }

            var factions = resp.JsonData["factions"];
            var payload = new JsonData
            {
                ["submitterId"] = submitterId,
                ["factions"] = factions
            };

            onComplete(new FetchPayloadResult
            {
                Success = true,
                PayloadJson = payload.ToJson(),
                FingerprintSource = factions.ToJson()
            });
        });
    }
}
