using HarmonyLib;
using RatopiaCoop.Sync;

namespace RatopiaCoop.Patches
{
    [HarmonyPatch]
    public static class CitizenAssignmentPatches
    {
        [HarmonyPatch(typeof(BuildInfoUI), nameof(BuildInfoUI.UnitBatchAtJob))]
        [HarmonyPrefix]
        private static bool AssignFromBuilding(BuildInfoUI __instance, T_Citizen _unit)
        {
            // Vanilla changes m_Master before JobSet: intercept before that optimistic
            // mutation, otherwise client UI and later reconciliation disagree.
            return ColonyReconciliation.RequestAssignment(_unit, __instance.m_Building, 0);
        }
        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.JobSet))]
        [HarmonyPrefix]
        private static bool Job(T_Citizen __instance, Building _building) => ColonyReconciliation.RequestAssignment(__instance, _building, 0);
        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.JobFire))]
        [HarmonyPrefix]
        private static bool Fire(T_Citizen __instance) => ColonyReconciliation.RequestAssignment(__instance, null, 1);
        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.HomeSet))]
        [HarmonyPrefix]
        private static bool Home(T_Citizen __instance, Building _building, int _num) => ColonyReconciliation.RequestAssignment(__instance, _building, 2, _num);
        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.HomeFire))]
        [HarmonyPrefix]
        private static bool Leave(T_Citizen __instance) => ColonyReconciliation.RequestAssignment(__instance, null, 3);

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.JobSet))]
        [HarmonyPostfix]
        private static void AssignmentChanged() => ColonyReconciliation.Invalidate();

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.JobFire))]
        [HarmonyPostfix]
        private static void JobRemoved() => ColonyReconciliation.Invalidate();

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.HomeSet))]
        [HarmonyPostfix]
        private static void HomeChanged() => ColonyReconciliation.Invalidate();

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.HomeFire))]
        [HarmonyPostfix]
        private static void HomeRemoved() => ColonyReconciliation.Invalidate();

        [HarmonyPatch(typeof(AnimalBody), nameof(AnimalBody.SetDeath))]
        [HarmonyPostfix]
        private static void AnimalDeath() => ColonyReconciliation.Invalidate();

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.MakeCtizen_ByCC))]
        [HarmonyPostfix]
        private static void CitizenArrival() => ColonyReconciliation.Invalidate();
    }
}
