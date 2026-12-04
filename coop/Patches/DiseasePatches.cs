using HarmonyLib;
using RatopiaCoop.Network;
using RatopiaCoop.Sync;
using RatopiaUnitBrain.Puppeteer;
using UnityEngine;

namespace RatopiaCoop.Patches
{
    /// <summary>
    /// Enforces Host-authoritative citizen diseases and floor contaminants (MakeContaminants / OnTriggerEnter2D / DestroyObj).
    /// </summary>
    [HarmonyPatch]
    public static class DiseasePatches
    {
        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.SetDiseaseLv1), typeof(int))]
        [HarmonyPrefix]
        public static bool T_Citizen_SetDiseaseLv1_Prefix()
        {
            if (SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsClient)
            {
                return BrainPuppeteer.IsApplyingRemoteDisease;
            }
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.KillDisease))]
        [HarmonyPrefix]
        public static bool T_Citizen_KillDisease_Prefix()
        {
            if (SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsClient)
            {
                return BrainPuppeteer.IsApplyingRemoteDisease;
            }
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.ReverseDisease))]
        [HarmonyPrefix]
        public static bool T_Citizen_ReverseDisease_Prefix()
        {
            if (SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsClient)
            {
                return BrainPuppeteer.IsApplyingRemoteDisease;
            }
            return true;
        }

        [HarmonyPatch(typeof(PoolMgr), nameof(PoolMgr.MakeContaminants), typeof(Vector2), typeof(int), typeof(int))]
        [HarmonyPrefix]
        public static bool PoolMgr_MakeContaminants_Prefix()
        {
            if (SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsClient)
            {
                return WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemoteContaminants;
            }
            return true;
        }

        [HarmonyPatch(typeof(PoolMgr), nameof(PoolMgr.MakeContaminants), typeof(Vector2), typeof(int), typeof(int))]
        [HarmonyPostfix]
        public static void PoolMgr_MakeContaminants_Postfix()
        {
            if (SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsHost)
            {
                WorldSyncManager.Instance?.MarkContaminantsDirty();
            }
        }

        [HarmonyPatch(typeof(Contaminants), nameof(Contaminants.DestroyObj))]
        [HarmonyPostfix]
        public static void Contaminants_DestroyObj_Postfix()
        {
            if (SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsHost)
            {
                WorldSyncManager.Instance?.MarkContaminantsDirty();
            }
        }

        [HarmonyPatch(typeof(Contaminants), "OnTriggerEnter2D", typeof(Collider2D))]
        [HarmonyPrefix]
        public static bool Contaminants_OnTriggerEnter2D_Prefix(Contaminants __instance, Collider2D collision)
        {
            if (__instance == null || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (!CoopNetManager.Instance.IsClient) return true;

            if (__instance.m_Num > 0)
            {
                var unit = Helpers.GetGameUnitByCollision(collision);
                var localQueen = QueenSyncManager.Instance?.LocalCharacter;
                if (unit != null && localQueen != null && unit == localQueen && __instance.Tf != null)
                {
                    WorldSyncManager.Instance?.SendRequestCleanContaminant(__instance.Tf.position);
                }
            }

            // Host controls all contaminant consumption and citizen disease infection rolls
            return false;
        }
    }
}
