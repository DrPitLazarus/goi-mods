using LitJson;
using Muse.Icarus.Coop.WorldMap;
using Muse.Networking;
using System;
using System.Collections.Generic;

namespace DataKit.Tasks;

/// <summary>
/// Uploads faction/alliance ownership of territories.
/// </summary>
public class TerritoryStatesTask : ScheduledUploadTask
{
    protected override string ApiEndpoint => "territory-states";
    protected override TimeSpan InitialDelay => TimeSpan.FromSeconds(10);
    protected override TimeSpan BackupInterval => TimeSpan.FromMinutes(2);

    protected override void FetchPayload(Action<FetchPayloadResult> onComplete)
    {
        int submitterId = NetworkedPlayer.Local.UserId;
        var dictionary = new Dictionary<string, string>
        {
            { "refreshIndex", "0" }
        };

        WorldMapEntity.requestAllTerritoryDataCall.Invoke(dictionary, (ExtensionResponse resp) =>
        {
            if (resp == null || string.IsNullOrEmpty(resp.Data))
            {
                onComplete(new FetchPayloadResult { Success = false });
                return;
            }

            var payload = new JsonData
            {
                ["submitterId"] = submitterId,
                ["dataString"] = resp.Data
            };

            onComplete(new FetchPayloadResult
            {
                Success = true,
                PayloadJson = payload.ToJson(),
                FingerprintSource = resp.Data
            });
        });
    }
}
