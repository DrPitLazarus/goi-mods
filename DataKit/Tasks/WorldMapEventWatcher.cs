using HarmonyLib;
using Muse.Goi2.Entity.Vo;
using Muse.Icarus.Coop.WorldMap;
using System.Collections.Generic;
using UnityEngine;

namespace DataKit.Tasks;

/// <summary>
/// Listens to in-game World Map events, notifications, and Harmony hooks to trigger
/// debounced quick updates on DataKit's World Map upload tasks.
/// </summary>
[HarmonyPatch]
public class WorldMapEventWatcher : MonoBehaviour
{
    private static WorldMapEventWatcher _instance;

    private TerritoryConflictsTask _conflictsTask;
    private TerritoryStatesTask _statesTask;
    private WorldMapDataTask _worldMapDataTask;
    private FactionLeadersTask _factionLeadersTask;
    private bool _subscribed = false;

    public void Configure(
        TerritoryConflictsTask conflictsTask,
        TerritoryStatesTask statesTask,
        WorldMapDataTask worldMapDataTask,
        FactionLeadersTask factionLeadersTask)
    {
        _conflictsTask = conflictsTask;
        _statesTask = statesTask;
        _worldMapDataTask = worldMapDataTask;
        _factionLeadersTask = factionLeadersTask;
    }

    private void Awake()
    {
        _instance = this;
    }

    private void OnEnable()
    {
        if (_subscribed) return;
        _subscribed = true;

        NotificationDispatch.NotificationRaised += OnNotificationRaised;
        WorldMapManager.OnWorldMapActivatedEvent += OnWorldMapActivated;
        WorldMapManager.OnWorldMapRefreshEvent += OnWorldMapRefresh;
        WorldMapManager.OnConflictDataReceivedEvent += OnConflictDataReceived;
        WorldMapManager.OnWorldMapFactionDataReceivedEvent += OnFactionDataReceived;
        WorldMapManager.OnWorldMapEventDataReceivedEvent += OnEventDataReceived;
        WorldMapManager.OnSetWorldPhaseEvent += OnWorldPhaseChanged;
    }

    private void OnDisable()
    {
        if (!_subscribed) return;
        _subscribed = false;

        NotificationDispatch.NotificationRaised -= OnNotificationRaised;
        WorldMapManager.OnWorldMapActivatedEvent -= OnWorldMapActivated;
        WorldMapManager.OnWorldMapRefreshEvent -= OnWorldMapRefresh;
        WorldMapManager.OnConflictDataReceivedEvent -= OnConflictDataReceived;
        WorldMapManager.OnWorldMapFactionDataReceivedEvent -= OnFactionDataReceived;
        WorldMapManager.OnWorldMapEventDataReceivedEvent -= OnEventDataReceived;
        WorldMapManager.OnSetWorldPhaseEvent -= OnWorldPhaseChanged;
    }

    private void OnDestroy()
    {
        if (_instance == this)
        {
            _instance = null;
        }
    }

    private void TriggerConflicts(string reason, float delaySeconds)
    {
        _conflictsTask?.RequestQuickUpdate(reason, delaySeconds);
    }

    private void TriggerStates(string reason, float delaySeconds)
    {
        _statesTask?.RequestQuickUpdate(reason, delaySeconds);
    }

    private void TriggerWorldMapData(string reason, float delaySeconds)
    {
        _worldMapDataTask?.RequestQuickUpdate(reason, delaySeconds);
    }

    private void TriggerFactionLeaders(string reason, float delaySeconds)
    {
        _factionLeadersTask?.RequestQuickUpdate(reason, delaySeconds);
    }

    private void TriggerMapTasks(string reason, float delaySeconds)
    {
        TriggerConflicts(reason, delaySeconds);
        TriggerStates(reason, delaySeconds);
        TriggerWorldMapData(reason, delaySeconds);
    }

    private void TriggerAll(string reason, float delaySeconds)
    {
        TriggerMapTasks(reason, delaySeconds);
        TriggerFactionLeaders(reason, delaySeconds);
    }

    private void OnNotificationRaised(Notification notification)
    {
        if (notification == null) return;

        switch (notification.Type)
        {
            case NotificationType.MatchEnd:
                TriggerMapTasks("notification:MatchEnd", 3f);
                break;
            case NotificationType.WorldLocationEvent:
                TriggerMapTasks("notification:WorldLocationEvent", 2f);
                break;
            case NotificationType.WorldEventEnd:
                TriggerMapTasks("notification:WorldEventEnd", 2f);
                break;
            case NotificationType.WarStarted:
            case NotificationType.WarFinished:
            case NotificationType.PrewarFinished:
                TriggerAll($"notification:{notification.Type}", 3f);
                break;
            case NotificationType.FactionLeader:
                TriggerFactionLeaders("notification:FactionLeader", 3f);
                TriggerWorldMapData("notification:FactionLeader", 3f);
                break;
        }
    }

    private void OnWorldMapActivated()
    {
        TriggerMapTasks("worldmap:activated", 2f);
    }

    private void OnWorldMapRefresh()
    {
        TriggerMapTasks("worldmap:refresh", 1.5f);
    }

    private void OnConflictDataReceived()
    {
        TriggerConflicts("worldmap:conflicts-received", 1.5f);
    }

    private void OnFactionDataReceived(IList<FactionInfoVO> _)
    {
        TriggerWorldMapData("worldmap:factions-received", 1.5f);
    }

    private void OnEventDataReceived(IList<WorldEventVO> _)
    {
        TriggerWorldMapData("worldmap:events-received", 1.5f);
    }

    private void OnWorldPhaseChanged(WorldPhase _)
    {
        TriggerAll("worldmap:phase-changed", 2f);
    }

    [HarmonyPatch(typeof(WorldMapManager), nameof(WorldMapManager.ApplyChangedTerritoryData))]
    [HarmonyPostfix]
    private static void WorldMapManager_ApplyChangedTerritoryData_Postfix()
    {
        _instance?.TriggerMapTasks("worldmap:territory-delta", 1.5f);
    }

    [HarmonyPatch(typeof(UIManager.UICoopMatchCompleteState), nameof(UIManager.UICoopMatchCompleteState.Enter))]
    [HarmonyPostfix]
    private static void UICoopMatchCompleteState_Enter_Postfix()
    {
        _instance?.TriggerMapTasks("ui:coop-match-complete", 3f);
    }
}
