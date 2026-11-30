using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RatopiaCoop.Sync;
using Utility.IO;

namespace RatopiaCoop.Patches
{
    // PlayDataMgr.Save builds a snapshot but is not the sole file-write entry point.
    // Block the actual world save boundary throughout foreign-world cleanup as well.
    [HarmonyPatch]
    public static class ClientWorldSavePatches
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var method in typeof(SaveLoadMgr).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
                if (method.Name == "SaveAsync_Zip" || method.Name == "ShowSaveUI") yield return method;
        }

        [HarmonyPrefix]
        private static bool Prefix() => !SaveTransferManager.IsClientWorld;
    }
}
