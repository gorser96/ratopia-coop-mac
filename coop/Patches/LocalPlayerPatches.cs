using System;
using CasselGames.Audio;
using CasselGames.Data;
using CasselGames.UI;
using HarmonyLib;
using RatopiaCoop.Network;
using RatopiaCoop.Sync;

namespace RatopiaCoop.Patches
{
    [HarmonyPatch]
    public static class LocalPlayerPatches
    {
        [HarmonyPatch(typeof(GameUnit), "OnStartEvent")]
        [HarmonyPrefix]
        private static void AnimationStartPrefix(GameUnit __instance)
        {
            if (CoopNetManager.Instance?.IsConnected != true) return;
            // Network corrections can replace a looping track before its sound finishes.
            // Only the latest actor is stored by vanilla; stop it before overwriting it.
            var actor = Traverse.Create(__instance).Field<AudioActor?>("_nowAudioActor");
            if (actor.Value != null)
            {
                AudioController.StopSFX(actor.Value, TypeAudioCurve.None);
                actor.Value = null;
            }
        }

        [ThreadStatic]
        private static T_Queen? _skinOwner;

        [HarmonyPatch(typeof(T_Queen), nameof(T_Queen.SetSkin))]
        [HarmonyPrefix]
        private static void SetSkinPrefix(T_Queen __instance, out T_Queen? __state)
        {
            __state = _skinOwner;
            _skinOwner = __instance;
        }

        [HarmonyPatch(typeof(T_Queen), nameof(T_Queen.SetSkin))]
        [HarmonyFinalizer]
        private static void SetSkinFinalizer(T_Queen? __state)
        {
            _skinOwner = __state;
        }

        // The vanilla helper binds to m_Queen, even when SetSkin is called on another unit.
        [HarmonyPatch(typeof(Helpers), nameof(Helpers.SetQueenSkin), typeof(StartSettingsPlayableData))]
        [HarmonyPrefix]
        private static bool SetQueenSkinPrefix(StartSettingsPlayableData data, ref Sp_SkinInfo __result)
        {
            if (_skinOwner?.m_Spine == null) return true;
            var skin = new Sp_SkinInfo();
            skin.Init(_skinOwner.m_Spine);
            skin.m_Gender = data.Gender;
            skin.m_UnitKind = UnitKind.Queen;
            __result = Helpers.SetQueenSkin(data, skin);
            return false;
        }

        [HarmonyPatch(typeof(PlayableInfoUI), nameof(PlayableInfoUI.SetData))]
        [HarmonyPrefix]
        private static void PlayableInfoSetDataPrefix(ref T_Queen princess)
        {
            if (CoopNetManager.Instance?.IsConnected == true && QueenSyncManager.Instance?.LocalCharacter != null)
                princess = QueenSyncManager.Instance.LocalCharacter;
        }

        [HarmonyPatch(typeof(BatchUI), nameof(BatchUI.BatchUI_Off))]
        [HarmonyPrefix]
        private static void BatchUIOffPrefix(BatchUI __instance)
        {
            if (CoopNetManager.Instance?.IsConnected != true) return;
            var fields = Traverse.Create(__instance);
            // Nested building dialogs logically inherit their parent's pause. The co-op world
            // keeps running, but the close callback must still take the nested-dialog branch.
            if (fields.Field<BuildMidUI>("m_BuildMidUI").Value != null)
                fields.Field<bool>("IsPause").Value = true;
        }
    }
}
