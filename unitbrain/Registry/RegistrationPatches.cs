using System;
using HarmonyLib;
using UnityEngine;

namespace RatopiaUnitBrain.Registry
{
    [HarmonyPatch]
    public static class RegistrationPatches
    {
        [HarmonyPatch(typeof(GameUnit), nameof(GameUnit.Init))]
        [HarmonyPostfix]
        public static void GameUnit_Init_Postfix(GameUnit __instance)
        {
            if (__instance == null) return;
            UnitRegistry.Instance.Register(__instance);
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.LoadCitizen), new Type[] { typeof(Vector2), typeof(int), typeof(Gender), typeof(bool), typeof(int) })]
        [HarmonyPostfix]
        public static void TCitizen_LoadCitizen_Postfix(T_Citizen __instance)
        {
            if (__instance == null) return;
            // Re-register with the loaded save index m_ID
            UnitRegistry.Instance.Register(__instance);
        }

        [HarmonyPatch(typeof(GBot), nameof(GBot.LoadCitizen), new Type[] { typeof(Vector2), typeof(int), typeof(Gender), typeof(bool), typeof(int) })]
        [HarmonyPostfix]
        public static void GBot_LoadCitizen_Postfix(GBot __instance)
        {
            if (__instance == null) return;
            UnitRegistry.Instance.Register(__instance);
        }

        [HarmonyPatch(typeof(Alliance_Tier), nameof(Alliance_Tier.LoadCitizen), new Type[] { typeof(Vector2), typeof(int), typeof(Gender), typeof(bool), typeof(int) })]
        [HarmonyPostfix]
        public static void Alliance_LoadCitizen_Postfix(Alliance_Tier __instance)
        {
            if (__instance == null) return;
            UnitRegistry.Instance.Register(__instance);
        }

        [HarmonyPatch(typeof(SkullRat), nameof(SkullRat.LoadCitizen), new Type[] { typeof(Vector2), typeof(int), typeof(Gender), typeof(bool), typeof(int) })]
        [HarmonyPostfix]
        public static void SkullRat_LoadCitizen_Postfix(SkullRat __instance)
        {
            if (__instance == null) return;
            UnitRegistry.Instance.Register(__instance);
        }

        [HarmonyPatch(typeof(MiningDrone), nameof(MiningDrone.LoadDrone), new Type[] { typeof(Vector2), typeof(int), typeof(int) })]
        [HarmonyPostfix]
        public static void MiningDrone_LoadDrone_Postfix(MiningDrone __instance)
        {
            if (__instance == null) return;
            UnitRegistry.Instance.Register(__instance);
        }

        [HarmonyPatch(typeof(T_UnitMgr), nameof(T_UnitMgr.MakeCitizenByChild), new Type[] { typeof(Vector2), typeof(CCMake_Info), typeof(int) })]
        [HarmonyPostfix]
        public static void TUnitMgr_MakeCitizenByChild_Postfix(T_Citizen __result)
        {
            if (__result == null) return;
            UnitRegistry.Instance.Register(__result);
        }

        [HarmonyPatch(typeof(GameEnemy), nameof(GameEnemy.LoadSetting), new Type[] { typeof(Enemy_Data) })]
        [HarmonyPostfix]
        public static void GameEnemy_LoadSetting_Postfix(GameEnemy __instance, Enemy_Data _data)
        {
            if (__instance == null || _data == null) return;
            // Restore persistent network ID from save data
            __instance.m_ID = _data.m_ID;
            UnitRegistry.Instance.Register(__instance);
        }

        [HarmonyPatch(typeof(AnimalBody), nameof(AnimalBody.MakeAnimal), new Type[] { typeof(AnimalName), typeof(Vector2) })]
        [HarmonyPostfix]
        public static void AnimalBody_MakeAnimal_Postfix(AnimalBody __instance)
        {
            if (__instance == null) return;
            UnitRegistry.Instance.RegisterAnimal(__instance);
        }

        [HarmonyPatch(typeof(AnimalBody), nameof(AnimalBody.LoadSetting), new Type[] { typeof(AnimalData) })]
        [HarmonyPostfix]
        public static void AnimalBody_LoadSetting_Postfix(AnimalBody __instance)
        {
            if (__instance == null) return;
            UnitRegistry.Instance.RegisterAnimal(__instance);
        }
    }

    [HarmonyPatch]
    public static class GameEnemy_DeathCheck_AllSubclasses_Patch
    {
        [HarmonyTargetMethods]
        public static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            var sig = new Type[] { typeof(int) };
            foreach (var type in typeof(GameUnit).Assembly.GetTypes())
            {
                if (typeof(GameEnemy).IsAssignableFrom(type))
                {
                    var m = type.GetMethod(nameof(GameEnemy.DeathCheck),
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly,
                        null, sig, null);
                    if (m != null) yield return m;
                }
            }
        }

        [HarmonyPostfix]
        public static void Postfix(GameEnemy __instance)
        {
            if (__instance == null) return;
            if (__instance.m_CharState == CharState.Death)
            {
                UnitRegistry.Instance.Unregister(__instance);
            }
        }
    }

    [HarmonyPatch]
    public static class AnimalSetDeathPatches
    {
        [HarmonyTargetMethods]
        public static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            var list = new System.Collections.Generic.List<System.Reflection.MethodBase>();
            var baseType = typeof(AnimalBody);
            var sig = new[] { typeof(bool), typeof(Unit_Attacekd_Tag) };
            var baseMethod = AccessTools.Method(baseType, nameof(AnimalBody.SetDeath), sig);
            if (baseMethod != null) list.Add(baseMethod);

            foreach (var type in baseType.Assembly.GetTypes())
            {
                if (baseType.IsAssignableFrom(type) && type != baseType)
                {
                    var m = type.GetMethod(nameof(AnimalBody.SetDeath),
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly,
                        null, sig, null);
                    if (m != null) list.Add(m);
                }
            }
            return list;
        }

        [HarmonyPostfix]
        public static void Postfix(AnimalBody __instance)
        {
            if (__instance == null) return;
            UnitRegistry.Instance.UnregisterAnimal(__instance);
        }
    }

    [HarmonyPatch]
    public static class AnimalBeResourcePatches
    {
        [HarmonyTargetMethods]
        public static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            var list = new System.Collections.Generic.List<System.Reflection.MethodBase>();
            var baseType = typeof(AnimalBody);
            var baseMethod = AccessTools.Method(baseType, nameof(AnimalBody.BeResource), Type.EmptyTypes);
            if (baseMethod != null) list.Add(baseMethod);

            foreach (var type in baseType.Assembly.GetTypes())
            {
                if (baseType.IsAssignableFrom(type) && type != baseType)
                {
                    var m = type.GetMethod(nameof(AnimalBody.BeResource),
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly,
                        null, Type.EmptyTypes, null);
                    if (m != null) list.Add(m);
                }
            }
            return list;
        }

        [HarmonyPostfix]
        public static void Postfix(AnimalBody __instance)
        {
            if (__instance == null) return;
            UnitRegistry.Instance.UnregisterAnimal(__instance);
        }
    }
}
