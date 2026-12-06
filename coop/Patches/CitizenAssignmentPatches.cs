using HarmonyLib;
using RatopiaCoop.Network;
using RatopiaCoop.Sync;

namespace RatopiaCoop.Patches
{
    /// <summary>
    /// Host-authoritative citizen work/housing assignments: intercepts Client assignments before
    /// local UI mutation (including BuildInfoUI.UnitBatchAtJob), forwards to Host matching buildings
    /// by (BuildingName, Pos_Tile), and broadcasts Host changes to Client.
    /// </summary>
    [HarmonyPatch]
    public static class CitizenAssignmentPatches
    {
        private static bool IsConnectedCoop =>
            CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && !SaveTransferManager.IsWorldLoading;

        [HarmonyPatch(typeof(BuildInfoUI), nameof(BuildInfoUI.UnitBatchAtJob), new System.Type[] { typeof(T_Citizen) })]
        [HarmonyPrefix]
        public static bool BuildInfoUI_UnitBatchAtJob_Prefix(BuildInfoUI __instance, T_Citizen _unit)
        {
            if (!IsConnectedCoop) return true;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingCitizenAssignment) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                if (_unit != null && __instance != null && __instance.m_Building != null)
                {
                    WorldSyncManager.Instance?.SendCitizenAssignment(_unit.m_ID, op: 0, __instance.m_Building, 0);
                }
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.JobSet), new System.Type[] { typeof(Building) })]
        [HarmonyPrefix]
        public static bool T_Citizen_JobSet_Prefix(T_Citizen __instance, Building _building)
        {
            if (!IsConnectedCoop || __instance == null) return true;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingCitizenAssignment) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                if (_building != null)
                {
                    WorldSyncManager.Instance?.SendCitizenAssignment(__instance.m_ID, op: 0, _building, 0);
                }
                else
                {
                    WorldSyncManager.Instance?.SendCitizenAssignment(__instance.m_ID, op: 1, null, 0);
                }
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.JobSet), new System.Type[] { typeof(Building) })]
        [HarmonyPostfix]
        public static void T_Citizen_JobSet_Postfix(T_Citizen __instance, Building _building)
        {
            if (!IsConnectedCoop || !CoopNetManager.Instance.IsHost || __instance == null || _building == null) return;
            WorldSyncManager.Instance?.SendCitizenAssignment(__instance.m_ID, op: 0, _building, 0);
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.JobFire), new System.Type[] { typeof(bool) })]
        [HarmonyPrefix]
        public static bool T_Citizen_JobFire_Prefix(T_Citizen __instance, bool _buffcheck, out bool __state)
        {
            __state = __instance != null && __instance.m_Job != null;
            if (!IsConnectedCoop || __instance == null) return true;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingCitizenAssignment) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                WorldSyncManager.Instance?.SendCitizenAssignment(__instance.m_ID, op: 1, null, _buffcheck ? 1 : 0);
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.JobFire), new System.Type[] { typeof(bool) })]
        [HarmonyPostfix]
        public static void T_Citizen_JobFire_Postfix(T_Citizen __instance, bool _buffcheck, bool __state)
        {
            if (!__state || !IsConnectedCoop || !CoopNetManager.Instance.IsHost || __instance == null) return;
            WorldSyncManager.Instance?.SendCitizenAssignment(__instance.m_ID, op: 1, null, _buffcheck ? 1 : 0);
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.HomeSet), new System.Type[] { typeof(Building), typeof(int) })]
        [HarmonyPrefix]
        public static bool T_Citizen_HomeSet_Prefix(T_Citizen __instance, Building _building, int _num)
        {
            if (!IsConnectedCoop || __instance == null) return true;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingCitizenAssignment) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                if (_building != null)
                {
                    WorldSyncManager.Instance?.SendCitizenAssignment(__instance.m_ID, op: 2, _building, _num);
                }
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.HomeSet), new System.Type[] { typeof(Building), typeof(int) })]
        [HarmonyPostfix]
        public static void T_Citizen_HomeSet_Postfix(T_Citizen __instance, Building _building, int _num)
        {
            if (!IsConnectedCoop || !CoopNetManager.Instance.IsHost || __instance == null || _building == null) return;
            WorldSyncManager.Instance?.SendCitizenAssignment(__instance.m_ID, op: 2, _building, _num);
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.HomeFire))]
        [HarmonyPrefix]
        public static bool T_Citizen_HomeFire_Prefix(T_Citizen __instance, out bool __state)
        {
            __state = __instance != null && __instance.m_Home != null;
            if (!IsConnectedCoop || __instance == null) return true;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingCitizenAssignment) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                WorldSyncManager.Instance?.SendCitizenAssignment(__instance.m_ID, op: 3, null, 0);
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.HomeFire))]
        [HarmonyPostfix]
        public static void T_Citizen_HomeFire_Postfix(T_Citizen __instance, bool __state)
        {
            if (!__state || !IsConnectedCoop || !CoopNetManager.Instance.IsHost || __instance == null) return;
            WorldSyncManager.Instance?.SendCitizenAssignment(__instance.m_ID, op: 3, null, 0);
        }

        [HarmonyPatch(typeof(BuildInfoUI), nameof(BuildInfoUI.UnitUnBatch))]
        [HarmonyPostfix]
        public static void BuildInfoUI_UnitUnBatch_Postfix(BuildInfoUI __instance)
        {
            if (!IsConnectedCoop || !CoopNetManager.Instance.IsHost || __instance == null || __instance.m_Building == null) return;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingCitizenAssignment) return;
            WorldSyncManager.Instance?.SendCitizenAssignment(0, op: 1, __instance.m_Building, 0);
        }
    }
}
