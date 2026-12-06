using System;
using System.Reflection;
using CasselGames.Audio;
using CasselGames.Input;
using HarmonyLib;
using RatopiaCoop.Network;
using RatopiaCoop.Sync;
using UnityEngine;

namespace RatopiaCoop.Patches
{
    [HarmonyPatch]
    public static class BuildingPatches
    {
        private static readonly FieldInfo? _wtgMasterField = AccessTools.Field(typeof(WorkTimeGauge), "m_Master");
        private static readonly FieldInfo? _wtgTileField = AccessTools.Field(typeof(WorkTimeGauge), "m_Tile");
        private static readonly FieldInfo? _miningFixValueField = AccessTools.Field(AccessTools.TypeByName("Defines"), "Mining_FixValue");
        private static bool _isSyncingBlueprint;
        private static bool _isSyncingDemolition;
        private static bool _isSyncingBuildSet;
        private static bool _isSyncingPlantBlueprint;

        [ThreadStatic]
        private static int _activeBpFuncNum;

        [ThreadStatic]
        private static bool _hasActiveBpFuncNum;

        // Send blueprint placement before BluePrintSet's internal skip-cheat instant build runs
        [HarmonyPatch(typeof(BP_Building), "BluePrintSet")]
        [HarmonyPrefix]
        public static void BluePrintSet_Prefix(BuildInfo info, Vector2 pos, int _att_num, int _func_num)
        {
            if (_isSyncingBlueprint || SaveTransferManager.IsWorldLoading || info == null) return;

            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected)
            {
                try
                {
                    _isSyncingBlueprint = true;
                    WorldSyncManager.Instance?.SendPlaceBlueprint(info.Name.ToString(), pos, _att_num, _func_num);
                }
                finally
                {
                    _isSyncingBlueprint = false;
                }
            }
        }

        // Both Host and Client can cancel blueprints (match exact Pos_Tile floats to avoid half-tile collisions)
        [HarmonyPatch(typeof(BP_Building), "CancelBP")]
        [HarmonyPrefix]
        public static void CancelBP_Prefix(BP_Building __instance)
        {
            if (__instance == null || _isSyncingBlueprint || SaveTransferManager.IsWorldLoading) return;

            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected)
            {
                try
                {
                    _isSyncingBlueprint = true;
                    WorldSyncManager.Instance?.SendCancelBlueprint(__instance.Pos_Tile.x, __instance.Pos_Tile.y);
                }
                finally
                {
                    _isSyncingBlueprint = false;
                }
            }
        }

        // Demolitions are executed by Host, so ONLY HOST broadcasts finished demolition!
        [HarmonyPatch(typeof(Building), "BuildingDemolition")]
        [HarmonyPostfix]
        public static void BuildingDemolition_Postfix(Building __instance, bool _return_mat)
        {
            if (__instance == null || _isSyncingDemolition || SaveTransferManager.IsWorldLoading) return;

            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsHost)
            {
                try
                {
                    _isSyncingDemolition = true;
                    WorldSyncManager.Instance?.SendBuildingDemolished(__instance.Pos_Tile.x, __instance.Pos_Tile.y);
                }
                finally
                {
                    _isSyncingDemolition = false;
                }
            }
        }

        // Building_Wallpaper overrides BuildingDemolition without calling base.BuildingDemolition,
        // without calling IfRepariOrDemolitionMarkKill, and drops loot ignoring _return_mat.
        [HarmonyPatch(typeof(Building_Wallpaper), "BuildingDemolition")]
        [HarmonyPrefix]
        public static bool BuildingWallpaper_Demolition_Prefix(Building_Wallpaper __instance, bool _return_mat)
        {
            if (__instance == null) return true;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || SaveTransferManager.IsWorldLoading)
                return true;

            WorldSyncManager.ClearBuildingWorkMarks(__instance);

            if (_isSyncingDemolition && !_return_mat)
            {
                try
                {
                    var bMgr = GameMgr.Instance?._BuildingMgr;
                    if (__instance.m_Gauge != null)
                    {
                        bMgr?.Pool_BuildGauge?.AddObjTf(__instance.m_Gauge.gameObject);
                        __instance.m_Gauge = null;
                    }
                    if (bMgr != null)
                    {
                        bMgr.List_Wallpaper?.Remove(__instance);
                        if (__instance.gameObject != null)
                        {
                            bMgr.Pool_Wallpaper?.AddObj(__instance.gameObject);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"[BuildingPatches] BuildingWallpaper_Demolition_Prefix error: {ex.Message}");
                }
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(Building_Wallpaper), "BuildingDemolition")]
        [HarmonyPostfix]
        public static void BuildingWallpaper_Demolition_Postfix(Building_Wallpaper __instance)
        {
            if (__instance == null || _isSyncingDemolition || SaveTransferManager.IsWorldLoading) return;

            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsHost)
            {
                try
                {
                    _isSyncingDemolition = true;
                    WorldSyncManager.Instance?.SendBuildingDemolished(__instance.Pos_Tile.x, __instance.Pos_Tile.y);
                }
                finally
                {
                    _isSyncingDemolition = false;
                }
            }
        }

        // Host broadcasts material / Construct readiness updates to keep Client blueprints synced
        [HarmonyPatch(typeof(BP_Building), nameof(BP_Building.AddMatValue), typeof(TileType), typeof(int))]
        [HarmonyPostfix]
        public static void BP_Building_AddMatValue_Postfix(BP_Building __instance, bool __result)
        {
            if (__instance == null || !__result || SaveTransferManager.IsWorldLoading) return;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemoteBuildingWork) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;

            WorldSyncManager.Instance?.SendBlueprintProgress(__instance);
        }

        // Override ConstructingValue temporarily while Host replays Client's exact construction work amount
        [HarmonyPatch(typeof(GameUnit), nameof(GameUnit.GetConstructingValue))]
        [HarmonyPrefix]
        public static bool GameUnit_GetConstructingValue_Prefix(GameUnit __instance, ref float __result)
        {
            var worldSync = WorldSyncManager.Instance;
            if (worldSync != null &&
                worldSync.OverrideConstructingWorkValue > 0f &&
                __instance != null &&
                __instance == worldSync.OverrideConstructingWorkUnit)
            {
                __result = worldSync.OverrideConstructingWorkValue;
                return false;
            }
            return true;
        }

        // Host-authoritative manual construction work: forward Client Queen hammer strikes to Host
        [HarmonyPatch(typeof(BP_Building), nameof(BP_Building.BuildingUpdate_Call), typeof(GameUnit))]
        [HarmonyPrefix]
        public static bool BP_Building_BuildingUpdate_Call_Prefix(BP_Building __instance, GameUnit _unit, out bool __state)
        {
            __state = false;
            if (__instance == null || SaveTransferManager.IsWorldLoading) return true;

            _activeBpFuncNum = __instance.m_FuncNum;
            _hasActiveBpFuncNum = true;
            __state = true;

            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemoteBuildingWork) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                var localQueen = QueenSyncManager.Instance?.LocalCharacter;
                if (localQueen == null || _unit != localQueen)
                {
                    // Puppet citizens/drones on Client never advance or complete blueprints locally
                    return false;
                }

                float workAmount = Mathf.Max(0.001f, _unit.GetConstructingValue());
                bool wouldFinish = __instance.m_CurTime + workAmount >= __instance.m_MaxTime;
                WorldSyncManager.Instance?.SendRequestBlueprintWork(__instance.Pos_Tile.x, __instance.Pos_Tile.y, workAmount, wouldFinish);

                if (wouldFinish)
                {
                    // Hold Client blueprint just short of completion so Host authoritatively executes BuildSet + overlap drops
                    try
                    {
                        AudioController.PlaySFXOneShot("SFX_QueenWork_Hammer_Build", GameMgr.Instance._CamMgr.m_MainCam.transform.position, __instance.Tf.position);
                        InputMgr.SetRumble(TypeSimpleRumble.Strong);
                        _unit.UpdatePDI(PDI.Dex, 1f);
                        __instance.m_CurTime = Mathf.Max(__instance.m_CurTime, Mathf.Max(0f, __instance.m_MaxTime - 0.001f));
                        __instance.m_Scaffolding?.RemoteUpdate(__instance.m_MaxTime > 0f ? __instance.m_CurTime / __instance.m_MaxTime : 0.999f);
                        if (__instance.m_Spr_Gauge != null && __instance.m_Info != null)
                        {
                            float ratio = __instance.m_MaxTime > 0f ? Mathf.Clamp01(__instance.m_CurTime / __instance.m_MaxTime) : 0.999f;
                            __instance.m_Spr_Gauge.size = new Vector2(ratio * __instance.m_Info.Width, __instance.m_Spr_Gauge.size.y);
                        }
                        if (GameMgr.Instance?._OverView != null && GameMgr.Instance._OverView.m_BP_Building == __instance)
                        {
                            GameMgr.Instance._OverView.BP_GaugeUpdate();
                        }
                    }
                    catch { }
                    return false;
                }
            }

            return true;
        }

        [HarmonyPatch(typeof(BP_Building), nameof(BP_Building.BuildingUpdate_Call), typeof(GameUnit))]
        [HarmonyPostfix]
        public static void BP_Building_BuildingUpdate_Call_Postfix(BP_Building __instance, bool __state)
        {
            if (__state)
            {
                _hasActiveBpFuncNum = false;
                _activeBpFuncNum = 0;
            }

            if (__instance == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;

            if (__instance.m_BuildState == BP_State.Construct && __instance.m_CurTime < __instance.m_MaxTime)
            {
                WorldSyncManager.Instance?.SendBlueprintProgress(__instance);
            }
        }

        [HarmonyPatch(typeof(BP_Building), nameof(BP_Building.BuildingUpdate_Call), typeof(GameUnit))]
        [HarmonyFinalizer]
        public static void BP_Building_BuildingUpdate_Call_Finalizer(bool __state)
        {
            if (__state)
            {
                _hasActiveBpFuncNum = false;
                _activeBpFuncNum = 0;
            }
        }

        // Construction completion is Host-authoritative and replicates BuildSet + funcNum to Client
        [HarmonyPatch(typeof(BuildingMgr), "BuildSet", typeof(BuildingName), typeof(Vector2), typeof(int))]
        [HarmonyPostfix]
        public static void BuildSet_Postfix(BuildingName name, Vector2 pos, int _att_num)
        {
            if (_isSyncingBuildSet || SaveTransferManager.IsWorldLoading) return;

            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsHost)
            {
                try
                {
                    _isSyncingBuildSet = true;
                    int funcNum = _hasActiveBpFuncNum ? _activeBpFuncNum : 0;
                    WorldSyncManager.Instance?.SendBuildingCompleted(name.ToString(), pos, _att_num, funcNum);
                }
                finally
                {
                    _isSyncingBuildSet = false;
                }
            }
        }

        // Plant blueprints (BP_Plant - Minigarden, Gravegarden, etc.)
        [HarmonyPatch(typeof(BP_Plant), nameof(BP_Plant.PlantPrintSet), typeof(TileType), typeof(Vector2), typeof(int))]
        [HarmonyPostfix]
        public static void BP_Plant_PlantPrintSet_Postfix(BP_Plant __instance, TileType _type, Vector2 pos, int _MasterID)
        {
            if (__instance == null || _isSyncingPlantBlueprint || SaveTransferManager.IsWorldLoading) return;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemotePlantBP) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;

            try
            {
                _isSyncingPlantBlueprint = true;
                WorldSyncManager.Instance?.SendPlantBlueprintPlace((short)_type, pos, _MasterID);
            }
            finally
            {
                _isSyncingPlantBlueprint = false;
            }
        }

        [HarmonyPatch(typeof(BP_Plant), nameof(BP_Plant.CancelBP))]
        [HarmonyPrefix]
        public static void BP_Plant_CancelBP_Prefix(BP_Plant __instance)
        {
            if (__instance == null || _isSyncingPlantBlueprint || SaveTransferManager.IsWorldLoading) return;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemotePlantBP) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;

            try
            {
                _isSyncingPlantBlueprint = true;
                WorldSyncManager.Instance?.SendPlantBlueprintCancel(__instance.Pos_Tile);
            }
            finally
            {
                _isSyncingPlantBlueprint = false;
            }
        }

        [HarmonyPatch(typeof(BP_Plant), nameof(BP_Plant.AddMatValue), typeof(TileType), typeof(int))]
        [HarmonyPostfix]
        public static void BP_Plant_AddMatValue_Postfix(BP_Plant __instance, bool __result)
        {
            if (__instance == null || !__result || SaveTransferManager.IsWorldLoading) return;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemotePlantBP) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;

            WorldSyncManager.Instance?.SendPlantBlueprintProgress(__instance);
        }

        [HarmonyPatch(typeof(BP_Plant), nameof(BP_Plant.PlantUpdate_Call), typeof(GameUnit))]
        [HarmonyPrefix]
        public static bool BP_Plant_PlantUpdate_Call_Prefix(BP_Plant __instance, GameUnit _unit)
        {
            if (__instance == null || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemotePlantBP) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                var localQueen = QueenSyncManager.Instance?.LocalCharacter;
                if (localQueen == null || _unit != localQueen)
                {
                    return false;
                }

                float workAmount = WorldSyncManager.GetPlantWorkStep(_unit);
                bool wouldFinish = __instance.m_CurTime + workAmount >= __instance.m_MaxTime;
                WorldSyncManager.Instance?.SendPlantBlueprintWork(__instance.Pos_Tile, workAmount, wouldFinish);

                if (wouldFinish)
                {
                    try
                    {
                        AudioController.PlaySFXOneShot("SFX_QueenWork_Sickle", GameMgr.Instance._CamMgr.m_MainCam.transform.position, __instance.Tf.position);
                        InputMgr.SetRumble(TypeSimpleRumble.Strong);
                        _unit.UpdatePDI(PDI.Dex, 1f);
                        __instance.m_CurTime = Mathf.Max(__instance.m_CurTime, Mathf.Max(0f, __instance.m_MaxTime - 0.001f));
                        if (__instance.m_Spr_Gauge != null && __instance.m_Info != null)
                        {
                            float ratio = __instance.m_MaxTime > 0f ? Mathf.Clamp01(__instance.m_CurTime / __instance.m_MaxTime) : 0.999f;
                            __instance.m_Spr_Gauge.size = new Vector2(ratio * __instance.m_Info.Width, __instance.m_Spr_Gauge.size.y);
                        }
                        if (GameMgr.Instance?._OverView != null && GameMgr.Instance._OverView.m_BP_Plant == __instance)
                        {
                            GameMgr.Instance._OverView.BP_Plant_GaugeUpdate();
                        }
                    }
                    catch { }
                    return false;
                }
            }

            return true;
        }

        [HarmonyPatch(typeof(BP_Plant), nameof(BP_Plant.PlantUpdate_Call), typeof(GameUnit))]
        [HarmonyPostfix]
        public static void BP_Plant_PlantUpdate_Call_Postfix(BP_Plant __instance)
        {
            if (__instance == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;

            if (__instance.m_BuildState == BP_State.Finish)
            {
                WorldSyncManager.Instance?.SendPlantBlueprintCompleted(__instance.Pos_Tile);
            }
            else if (__instance.m_BuildState == BP_State.Construct)
            {
                WorldSyncManager.Instance?.SendPlantBlueprintProgress(__instance);
            }
        }

        // --- Building Durability, NeedRepair (Fire), Repair & Demolish Synchronization ---

        [HarmonyPatch(typeof(Building), nameof(Building.DurabilityUpdate))]
        [HarmonyPrefix]
        public static bool Building_DurabilityUpdate_Prefix()
        {
            if (SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsClient)
            {
                // Durability decay is Host-authoritative so Client buildings never catch fire out of sync
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Building), nameof(Building.SetNeedRepair), typeof(bool))]
        [HarmonyPrefix]
        public static bool Building_SetNeedRepair_Prefix()
        {
            if (SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsClient)
            {
                return WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemoteBuildingWork;
            }
            return true;
        }

        [HarmonyPatch(typeof(Building), nameof(Building.SetNeedRepair), typeof(bool))]
        [HarmonyPostfix]
        public static void Building_SetNeedRepair_Postfix(Building __instance)
        {
            if (__instance == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;

            WorldSyncManager.Instance?.SendBuildingHealthSync(__instance);
        }

        [HarmonyPatch(typeof(BuildGauge), nameof(BuildGauge.UpdateGauge_Repair_Call), typeof(GameUnit))]
        [HarmonyPrefix]
        public static bool BuildGauge_UpdateGauge_Repair_Call_Prefix(BuildGauge __instance, GameUnit _unit)
        {
            if (__instance == null || __instance.m_Building == null || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemoteBuildingWork) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                var localQueen = QueenSyncManager.Instance?.LocalCharacter;
                if (localQueen == null || _unit != localQueen)
                {
                    // Puppet citizens/drones on Client never advance building repair locally
                    return false;
                }

                Building bld = __instance.m_Building;
                if (bld.m_CurHP >= bld.m_MaxHP) return false;

                float workAmount = Mathf.Max(0.001f, _unit.GetConstructingValue());
                WorldSyncManager.Instance?.SendRequestBuildingWork(bld.Pos_Tile.x, bld.Pos_Tile.y, isDemolish: false, workAmount);

                // Smooth local hammer feedback while holding completion for Host's authoritative BuildingHealthSync
                try
                {
                    AudioController.PlaySFXOneShot("SFX_Work_Hammer_Repair", GameMgr.Instance._CamMgr.m_MainCam.transform.position, __instance.Tf.position);
                    InputMgr.SetRumble(TypeSimpleRumble.Strong);
                    _unit.UpdatePDI(PDI.Dex, 1f);
                    float maxHold = Mathf.Max(0f, bld.m_MaxHP - 0.001f);
                    bld.m_CurHP = Mathf.Min(maxHold, bld.m_CurHP + workAmount);
                    if (__instance.m_Gauge != null && bld.m_Info != null && bld.m_MaxHP > 0f)
                    {
                        float ratio = Mathf.Clamp01(bld.m_CurHP / bld.m_MaxHP);
                        __instance.m_Gauge.size = new Vector2(ratio * bld.m_Info.Width, __instance.m_Gauge.size.y);
                    }
                    if (bld.m_BuildInfoUI != null) bld.m_BuildInfoUI.InfoUpdate();
                }
                catch { }
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(BuildGauge), nameof(BuildGauge.UpdateGauge_Repair_Call), typeof(GameUnit))]
        [HarmonyPostfix]
        public static void BuildGauge_UpdateGauge_Repair_Call_Postfix(BuildGauge __instance)
        {
            if (__instance == null || __instance.m_Building == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;

            WorldSyncManager.Instance?.SendBuildingHealthSync(__instance.m_Building);
        }

        [HarmonyPatch(typeof(BuildGauge), nameof(BuildGauge.UpdateGauge_Dm_Call), typeof(GameUnit))]
        [HarmonyPrefix]
        public static bool BuildGauge_UpdateGauge_Dm_Call_Prefix(BuildGauge __instance, GameUnit _unit)
        {
            if (__instance == null || __instance.m_Building == null || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemoteBuildingWork) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                var localQueen = QueenSyncManager.Instance?.LocalCharacter;
                if (localQueen == null || _unit != localQueen)
                {
                    return false;
                }

                Building bld = __instance.m_Building;
                if (bld.m_CurHP <= 0f) return false;

                float workAmount = Mathf.Max(0.001f, _unit.GetConstructingValue());
                WorldSyncManager.Instance?.SendRequestBuildingWork(bld.Pos_Tile.x, bld.Pos_Tile.y, isDemolish: true, workAmount);

                try
                {
                    AudioController.PlaySFXOneShot("SFX_QueenWork_Hammer_Demolish", GameMgr.Instance._CamMgr.m_MainCam.transform.position, __instance.Tf.position);
                    InputMgr.SetRumble(TypeSimpleRumble.Strong);
                    _unit.UpdatePDI(PDI.Dex, 1f);
                    bld.m_CurHP = Mathf.Max(0.001f, bld.m_CurHP - workAmount);
                    if (__instance.m_Gauge != null && bld.m_Info != null && bld.m_MaxHP > 0f)
                    {
                        float ratio = Mathf.Clamp01(1f - bld.m_CurHP / bld.m_MaxHP);
                        __instance.m_Gauge.size = new Vector2(ratio * bld.m_Info.Width, __instance.m_Gauge.size.y);
                    }
                    if (bld.m_BuildInfoUI != null) bld.m_BuildInfoUI.InfoUpdate();
                }
                catch { }
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(BuildGauge), nameof(BuildGauge.UpdateGauge_Dm_Call), typeof(GameUnit))]
        [HarmonyPostfix]
        public static void BuildGauge_UpdateGauge_Dm_Call_Postfix(BuildGauge __instance)
        {
            if (__instance == null || __instance.m_Building == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;

            if (!__instance.m_Building.m_Demolition && __instance.m_Building.m_CurHP > 0f)
            {
                WorldSyncManager.Instance?.SendBuildingHealthSync(__instance.m_Building);
            }
        }

        [HarmonyPatch(typeof(WorkTimeGauge), nameof(WorkTimeGauge.TileRepair_Call))]
        [HarmonyPrefix]
        public static bool WorkTimeGauge_TileRepair_Call_Prefix(WorkTimeGauge __instance)
        {
            if (__instance == null || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (!CoopNetManager.Instance.IsClient) return true;

            var master = _wtgMasterField?.GetValue(__instance) as GameUnit;
            var tile = _wtgTileField?.GetValue(__instance) as C_Tile;
            var localQueen = QueenSyncManager.Instance?.LocalCharacter;
            if (tile == null || localQueen == null || master != localQueen)
            {
                return false;
            }

            if (tile.m_HP >= tile.m_MaxHP) return false;

            float baseFix = _miningFixValueField != null && _miningFixValueField.GetValue(null) is float f ? f : 10f;
            float fixAmount = Mathf.Max(0.001f, baseFix * (1f + master.GetPDI(PDI.Dex) * 0.01f));
            WorldSyncManager.Instance?.SendRequestTileRepair(tile.m_X, tile.m_Y, tile.IsWater, fixAmount);

            try
            {
                AudioController.PlaySFXOneShot("SFX_QueenWork_Hammer_Repair", GameMgr.Instance._CamMgr.m_MainCam.transform.position, __instance.transform.position);
                InputMgr.SetRumble(TypeSimpleRumble.Strong);
                master.UpdatePDI(PDI.Dex, 1f);
                float maxHold = Mathf.Max(0f, tile.m_MaxHP - 0.001f);
                tile.m_HP = Mathf.Min(maxHold, tile.m_HP + fixAmount);
                if (__instance.m_Gauge != null && tile.m_MaxHP > 0f)
                {
                    float ratio = Mathf.Clamp01(tile.m_HP / tile.m_MaxHP);
                    __instance.m_Gauge.size = new Vector2(ratio, __instance.m_Gauge.size.y);
                }
                if (GameMgr.Instance?._OverView != null && GameMgr.Instance._OverView.m_Tile == tile)
                {
                    GameMgr.Instance._OverView.TileHpTxt_Update();
                }
            }
            catch { }
            return false;
        }

        [HarmonyPatch(typeof(WorkTimeGauge), nameof(WorkTimeGauge.TileDemolition_Call))]
        [HarmonyPrefix]
        public static bool WorkTimeGauge_TileDemolition_Call_Prefix(WorkTimeGauge __instance)
        {
            if (__instance == null || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (!CoopNetManager.Instance.IsClient) return true;

            var master = _wtgMasterField?.GetValue(__instance) as GameUnit;
            var tile = _wtgTileField?.GetValue(__instance) as C_Tile;
            var localQueen = QueenSyncManager.Instance?.LocalCharacter;
            if (tile == null || localQueen == null || master != localQueen)
            {
                return false;
            }

            if (tile.m_HP <= 0f || tile.IsDestroy) return false;

            float baseFix = _miningFixValueField != null && _miningFixValueField.GetValue(null) is float f ? f : 10f;
            float dmgAmount = Mathf.Max(0.001f, baseFix * (1f + 0.1f * master.GetPDI(PDI.Dex)));
            WorldSyncManager.Instance?.SendRequestTileDemolition(tile.m_X, tile.m_Y, tile.IsWater, dmgAmount);

            try
            {
                AudioController.PlaySFXOneShot("SFX_QueenWork_Hammer_Demolish", GameMgr.Instance._CamMgr.m_MainCam.transform.position, __instance.transform.position);
                InputMgr.SetRumble(TypeSimpleRumble.Strong);
                master.UpdatePDI(PDI.Dex, 1f);
                tile.m_HP = Mathf.Max(0.001f, tile.m_HP - dmgAmount);
                if (!tile.IsWater && tile.m_HP < tile.m_MaxHP)
                {
                    tile.TC_Effect_Check();
                }
                if (__instance.m_Gauge != null && tile.m_MaxHP > 0f)
                {
                    float ratio = Mathf.Clamp01(tile.m_HP / tile.m_MaxHP);
                    __instance.m_Gauge.size = new Vector2(ratio, __instance.m_Gauge.size.y);
                }
                if (GameMgr.Instance?._OverView != null && GameMgr.Instance._OverView.m_Tile == tile)
                {
                    GameMgr.Instance._OverView.TileHpTxt_Update();
                }
            }
            catch { }
            return false;
        }

        [HarmonyPatch(typeof(BuildingControlUI), "OnActivationEvent", typeof(Slot_BC_UI))]
        [HarmonyPrefix]
        public static bool BuildingControlUI_OnActivationEvent_Prefix(BuildingControlUI __instance)
        {
            if (__instance == null || __instance.m_Building == null || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemoteBuildingWork) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                Building bld = __instance.m_Building;
                int desiredActivation = bld.m_Activation ? 0 : 1;
                WorldSyncManager.Instance?.SendRequestBuildingAction(0, bld.Pos_Tile.x, bld.Pos_Tile.y, desiredActivation, 0);
            }

            return true;
        }

        [HarmonyPatch(typeof(BuildingControlUI), "OnActivationEvent", typeof(Slot_BC_UI))]
        [HarmonyPostfix]
        public static void BuildingControlUI_OnActivationEvent_Postfix(BuildingControlUI __instance)
        {
            if (__instance == null || __instance.m_Building == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;

            WorldSyncManager.Instance?.SendSingleBuildingState(__instance.m_Building);
        }

        [HarmonyPatch(typeof(MasonryInfo), nameof(MasonryInfo.InfoUpdate))]
        [HarmonyPrefix]
        public static void MasonryInfo_InfoUpdate_Prefix(MasonryInfo __instance)
        {
            SanitizeMasonryState(__instance);
        }

        internal static void SanitizeMasonryState(MasonryInfo? masonry)
        {
            if (masonry == null || masonry.m_Building == null || masonry.m_Building.m_Info == null) return;
            if (masonry.m_Building.m_Info.Ability != BuildAbility.Masonry) return;

            var bld = masonry.m_Building;
            var info = bld.m_Info;
            var db = GameMgr.Instance?._DB_Mgr?.Dic_TileDB;
            if (db == null || info.List_Effect3 == null || info.List_Effect3.Count == 0) return;

            if (bld.m_ProductIndex < 0 || bld.m_ProductIndex >= info.List_Effect3.Count)
            {
                bld.m_ProductIndex = 0;
            }

            TileType expectedType = info.List_Effect3[bld.m_ProductIndex];
            if (masonry.m_ProductSlot == null)
            {
                masonry.m_ProductSlot = new MatSlot_OC();
            }

            if (masonry.m_ProductSlot.m_TileType != expectedType || !db.ContainsKey(masonry.m_ProductSlot.m_TileType))
            {
                if (db.TryGetValue(expectedType, out var tileInfoForProduct) && tileInfoForProduct != null)
                {
                    int prodCount = (tileInfoForProduct.Arr_Product_Num != null && tileInfoForProduct.Arr_Product_Num.Length > 0)
                        ? tileInfoForProduct.Arr_Product_Num[0]
                        : 1;
                    masonry.m_ProductSlot.InfoSet(expectedType, prodCount);
                }
            }

            bld.m_ProductType = masonry.m_ProductSlot.m_TileType;

            int maxRecipe = int.MaxValue;
            if (db.TryGetValue(masonry.m_ProductSlot.m_TileType, out var matTileInfo) && matTileInfo?.List_Material != null)
            {
                maxRecipe = Mathf.Min(maxRecipe, matTileInfo.List_Material.Length - 1);
            }
            if (db.TryGetValue(expectedType, out var bpTileInfo) && bpTileInfo?.Arr_BP != null)
            {
                maxRecipe = Mathf.Min(maxRecipe, bpTileInfo.Arr_BP.Length - 1);
            }

            if (maxRecipe >= 0 && maxRecipe < int.MaxValue)
            {
                int clampedRecipe = Mathf.Clamp(bld.m_RecipeNum, 0, maxRecipe);
                bld.m_RecipeNum = clampedRecipe;
                masonry.m_RecipeNum = Mathf.Clamp(masonry.m_RecipeNum, 0, maxRecipe);
                if (masonry.m_RecipeNum != clampedRecipe)
                {
                    masonry.m_RecipeNum = clampedRecipe;
                }
            }
            else
            {
                bld.m_RecipeNum = 0;
                masonry.m_RecipeNum = 0;
            }
        }

        [HarmonyPatch(typeof(MasonryInfo), nameof(MasonryInfo.ProductSelect), typeof(int), typeof(int))]
        [HarmonyPrefix]
        public static bool MasonryInfo_ProductSelect_Prefix(MasonryInfo __instance, int index, int _abcNum)
        {
            if (__instance == null || __instance.m_Building == null || SaveTransferManager.IsWorldLoading || PlayDataMgr.Instance?.IsLoadGame == true) return true;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemoteBuildingWork) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                Building bld = __instance.m_Building;
                WorldSyncManager.Instance?.SendRequestBuildingAction(1, bld.Pos_Tile.x, bld.Pos_Tile.y, index, _abcNum);
                // Allow local UI state update so BatchUI -> BI_MasonryUI.ProductSelect never sees m_ProductIndex == -1
                return true;
            }

            return true;
        }

        [HarmonyPatch(typeof(MasonryInfo), nameof(MasonryInfo.ProductSelect), typeof(int), typeof(int))]
        [HarmonyPostfix]
        public static void MasonryInfo_ProductSelect_Postfix(MasonryInfo __instance)
        {
            if (__instance == null || __instance.m_Building == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;

            WorldSyncManager.Instance?.SendSingleBuildingState(__instance.m_Building);
        }

        [HarmonyPatch(typeof(Building_GraveStone), nameof(Building_GraveStone.Add_DeathCitizen), new Type[] { typeof(int) })]
        [HarmonyPrefix]
        public static bool Building_GraveStone_Add_DeathCitizen_Prefix(Building_GraveStone __instance, int _index)
        {
            if (__instance == null || SaveTransferManager.IsWorldLoading || CitizenSyncManager.IsApplyingRemoteCarry) return true;
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsClient)
            {
                CitizenSyncManager.Instance?.SendRequestCitizenCarry(2, _index, __instance.Pos_Tile);
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Building_Prison), nameof(Building_Prison.Building_Update2), new Type[] { typeof(float) })]
        [HarmonyPostfix]
        public static void Building_Prison_Building_Update2_Postfix(Building_Prison __instance, float _dir)
        {
            if (__instance == null || SaveTransferManager.IsWorldLoading || CitizenSyncManager.IsApplyingRemoteCarry) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (_dir != 0f)
            {
                CitizenSyncManager.Instance?.SendCitizenCarrySync(7, 777, Mathf.RoundToInt(_dir), __instance.Pos_Tile);
            }
        }

        [HarmonyPatch(typeof(Building_Prison), nameof(Building_Prison.BuildingWorkingStop), new Type[] { typeof(bool) })]
        [HarmonyPostfix]
        public static void Building_Prison_BuildingWorkingStop_Postfix(Building_Prison __instance)
        {
            if (__instance == null || SaveTransferManager.IsWorldLoading || CitizenSyncManager.IsApplyingRemoteCarry) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            CitizenSyncManager.Instance?.SendCitizenCarrySync(8, 777, 0, __instance.Pos_Tile);
        }

        [HarmonyPatch(typeof(Building_GraveStone), nameof(Building_GraveStone.Add_DeathCitizen), new Type[] { typeof(int) })]
        [HarmonyPostfix]
        public static void Building_GraveStone_Add_DeathCitizen_Postfix(Building_GraveStone __instance, int _index)
        {
            if (__instance == null || SaveTransferManager.IsWorldLoading || CitizenSyncManager.IsApplyingRemoteCarry) return;
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsHost)
            {
                CitizenSyncManager.Instance?.SendCitizenCarrySync(2, 777, _index, __instance.Pos_Tile);
            }
        }

        public static void SetSyncingBuildSet(bool value)
        {
            _isSyncingBuildSet = value;
        }

        public static void SetSyncingDemolition(bool value)
        {
            _isSyncingDemolition = value;
        }

        public static void SetSyncingBlueprint(bool value)
        {
            _isSyncingBlueprint = value;
        }

        public static void SetSyncingPlantBlueprint(bool value)
        {
            _isSyncingPlantBlueprint = value;
        }
    }

    [HarmonyPatch]
    public static class BI_MasonryUI_ProductSelect_Guard
    {
        static System.Collections.Generic.IEnumerable<MethodBase> TargetMethods()
        {
            var t = AccessTools.TypeByName("BI_MasonryUI");
            if (t == null) yield break;
            var m = AccessTools.Method(t, "ProductSelect", new[] { typeof(int), typeof(int) });
            if (m != null) yield return m;
        }

        [HarmonyPrefix]
        public static void Prefix(BuildInfoUI __instance, int index)
        {
            if (__instance == null || __instance.m_Building == null || __instance.m_Building.m_Info == null) return;
            var info = __instance.m_Building.m_Info;
            if (info.Ability == BuildAbility.Atelier ||
                info.Ability == BuildAbility.Barrack ||
                info.Ability == BuildAbility.LumberCamp ||
                info.Ability == BuildAbility.HunterHut ||
                info.Ability == BuildAbility.TaxOffice)
            {
                return;
            }
            var list = info.List_Effect3;
            if (list != null && list.Count > 0 && (__instance.m_Building.m_ProductIndex < 0 || __instance.m_Building.m_ProductIndex >= list.Count))
            {
                __instance.m_Building.m_ProductIndex = Mathf.Clamp(index, 0, list.Count - 1);
            }
        }
    }
}
