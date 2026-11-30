using HarmonyLib;
using RatopiaCoop.Network;
using RatopiaCoop.Sync;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RatopiaCoop.Patches
{
    [HarmonyPatch]
    public static class TilePatches
    {
        public static bool IsClientManualMining { get; set; }

        public static bool IsSafeToSyncTiles()
        {
            if (WorldSyncManager.Instance == null || WorldSyncManager.Instance.IsApplyingRemoteTile)
                return false;

            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected)
                return false;

            // Never sync tiles during world save transfer, map generation, or save loading
            if (SaveTransferManager.IsWorldLoading)
                return false;

            // Must be in active game scene
            if (SceneManager.GetActiveScene().name != "GameScene")
                return false;

            var tileMgr = GameMgr.Instance?._TileMgr;
            if (tileMgr == null)
                return false;

            return true;
        }

        // Hook C_Tile.DestroyTile which is called directly when a citizen/queen mines a block or when terrain changes
        [HarmonyPatch(typeof(C_Tile), "DestroyTile")]
        [HarmonyPrefix]
        public static void C_Tile_DestroyTile_Prefix(C_Tile __instance, out Vector3Int __state)
        {
            __state = new Vector3Int(__instance.m_X, __instance.m_Y, __instance.IsWater ? 1 : 0);
        }

        [HarmonyPatch(typeof(C_Tile), "DestroyTile")]
        [HarmonyPostfix]
        public static void C_Tile_DestroyTile_Postfix(C_Tile __instance, Vector3Int __state)
        {
            if (__instance == null) return;

            // Never sync UI preview dummy tiles
            if (__instance.m_TileType == TileType.DummyGreen || __instance.m_TileType == TileType.DummyRed)
                return;

            if (!IsSafeToSyncTiles()) return;

            int x = __state.x;
            int y = __state.y;
            bool isWater = __state.z == 1;

            if (CoopNetManager.Instance.IsHost)
            {
                WorldSyncManager.Instance?.SendTileDestroyed(x, y, isWater);
            }
            else if (CoopNetManager.Instance.IsClient && IsClientManualMining)
            {
                // Client player manually mined a block with their character -> request Host to destroy it
                WorldSyncManager.Instance?.SendRequestMineTile(x, y, isWater);
            }
        }

        [HarmonyPatch(typeof(C_Tile), "DestroyTile")]
        [HarmonyFinalizer]
        private static void DestroyTileFinalizer(C_Tile __instance, Vector3Int __state, System.Exception __exception)
        {
            // DestroyTile can throw after clearing Arr_MainTile, skipping the normal postfix.
            // Send only if the authoritative array confirms that removal really happened.
            if (__exception == null || !IsSafeToSyncTiles() || !CoopNetManager.Instance.IsHost) return;
            var mgr = GameMgr.Instance._TileMgr;
            if (!mgr.IsInsideMap(__state.x, __state.y)) return;
            var tile = __state.z == 1 ? mgr.GetWaterTile(__state.x, __state.y) : mgr.GetTile(__state.x, __state.y);
            if (tile == null || tile.IsDestroy)
                WorldSyncManager.Instance.SendTileDestroyed(__state.x, __state.y, __state.z == 1);
        }

        [HarmonyPatch(typeof(TileMgr), "MakeTile", typeof(TileType), typeof(Vector2), typeof(int))]
        [HarmonyPostfix]
        public static void MakeTile_Postfix(TileType _type, Vector2 pos, int _att_num)
        {
            if (_type == TileType.None || _type == TileType.DummyGreen || _type == TileType.DummyRed)
                return;

            if (!IsSafeToSyncTiles()) return;
            if (!CoopNetManager.Instance.IsHost) return;

            int x = Mathf.RoundToInt(pos.x);
            int y = Mathf.RoundToInt(pos.y);
            WorldSyncManager.Instance?.SendTileCreated((int)_type, x, y, _att_num);
        }

        [HarmonyPatch(typeof(C_Tile), nameof(C_Tile.HP_Update), new System.Type[] { typeof(float) })]
        [HarmonyPostfix]
        public static void C_Tile_HP_Update_Postfix(C_Tile __instance)
        {
            if (__instance == null || __instance.IsDestroy) return;
            if (__instance.m_HP <= 0f) return; // DestroyTile handles full destruction immediately
            if (!IsSafeToSyncTiles()) return;
            if (!CoopNetManager.Instance.IsHost) return;

            WorldSyncManager.Instance?.SendTileHpUpdate(__instance.m_X, __instance.m_Y, __instance.IsWater, __instance.m_HP, __instance.m_MaxHP);
        }
    }
}
