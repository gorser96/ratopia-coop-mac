using HarmonyLib;
using RatopiaCoop.Network;
using UnityEngine;

namespace RatopiaCoop.Patches
{
    [HarmonyPatch(typeof(CitizenCaveUI), nameof(CitizenCaveUI.ExitBtn))]
    public static class RecruitmentExitPatches
    {
        [HarmonyPrefix]
        private static bool Prefix(CitizenCaveUI __instance, bool _value)
        {
            if (CoopNetManager.Instance?.IsConnected != true) return true;
            if (!__instance.Obj_Main.activeSelf) return false;
            // Vanilla checks SystemPause here. Co-op intentionally leaves the world running.
            bool quest = Traverse.Create(__instance).Field<bool>("IsQuest").Value;
            if (!PlayDataMgr.Instance.IsSpaceOut && !quest && CoopNetManager.Instance.IsHost)
            {
                __instance.m_ExitPopup.OpenPopUp();
                CasselGames.Audio.AudioController.PlayUIOneShot("SFX_UI_Cancel");
            }
            else __instance.Off_CCUI(_value);
            return false;
        }
    }
}
