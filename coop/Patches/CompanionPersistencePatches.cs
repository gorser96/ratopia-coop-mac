using CasselGames.Data;
using CasselGames.UI;
using HarmonyLib;
using RatopiaCoop.Network;
using RatopiaCoop.Sync;

namespace RatopiaCoop.Patches
{
    [HarmonyPatch]
    public static class CompanionPersistencePatches
    {
        [HarmonyPatch(typeof(PlayDataMgr), nameof(PlayDataMgr.Save))]
        [HarmonyPostfix]
        private static void SavePostfix() => CompanionPersistence.Checkpoint();

        [HarmonyPatch(typeof(T_Queen), nameof(T_Queen.SetSkin))]
        [HarmonyPrefix]
        private static void SkinPrefix(T_Queen __instance, ref StartSettingsPlayableData data)
        {
            if (!CompanionPersistence.IsApplying && !CompanionPersistence.IsWardrobe)
            {
                data = CompanionPersistence.AppearanceFor(__instance, data);
            }
        }

        // Keep the client's wardrobe from overwriting the host's campaign settings.
        [HarmonyPatch(typeof(DressingTableUI), "OnConfirmEvent")]
        [HarmonyPrefix]
        private static bool WardrobeConfirm(StartSettingsData data)
        {
            if (CoopNetManager.Instance?.IsClient != true ||
                !CompanionPersistence.IsInitialized(QueenSyncManager.Instance?.LocalCharacter)) return true;
            var queen = QueenSyncManager.Instance!.LocalCharacter!;
            CompanionPersistence.SetAppearance(data.PlayableData);
            try
            {
                CompanionPersistence.IsWardrobe = true;
                queen.SetSkin(data.PlayableData);
            }
            finally { CompanionPersistence.IsWardrobe = false; }
            return false;
        }

        [HarmonyPatch(typeof(DressingTableUI), nameof(DressingTableUI.Show))]
        [HarmonyPrefix]
        private static void WardrobeShow(out StartSettingsData? __state)
        {
            __state = null;
            if (CoopNetManager.Instance?.IsClient != true ||
                !CompanionPersistence.IsInitialized(QueenSyncManager.Instance?.LocalCharacter)) return;
            var original = PlayDataMgr.Instance.StartSettingsData;
            __state = original;
            var temporary = original;
            temporary.SetPlayableData(CompanionPersistence.AppearanceFor(
                QueenSyncManager.Instance!.LocalCharacter!, original.PlayableData).Clone());
            PlayDataMgr.Instance.SetStartSettingsData(temporary);
        }

        [HarmonyPatch(typeof(DressingTableUI), nameof(DressingTableUI.Show))]
        [HarmonyFinalizer]
        private static void WardrobeShowDone(StartSettingsData? __state)
        {
            if (__state.HasValue) PlayDataMgr.Instance.SetStartSettingsData(__state.Value);
        }
    }
}
