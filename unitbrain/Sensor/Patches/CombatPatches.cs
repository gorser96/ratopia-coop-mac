using System;
using HarmonyLib;
using RatopiaUnitBrain.Data;
using RatopiaUnitBrain.Registry;
using UnityEngine;

namespace RatopiaUnitBrain.Sensor.Patches
{
    [HarmonyPatch]
    public static class CombatPatches
    {
        [HarmonyPatch(typeof(GameUnit), nameof(GameUnit.SwdAtk_Call))]
        [HarmonyPostfix]
        public static void GameUnit_SwdAtk_Call_Postfix(GameUnit __instance)
        {
            if (__instance == null) return;
            if (UnitRegistry.Instance.GetControlMode(__instance) != BrainControlMode.Autonomous)
                return;

            BrainSensor.Instance.RaiseAttackAction(__instance, isBow: false);
        }

        [HarmonyPatch(typeof(GameEnemy), nameof(GameEnemy.SwdAtk_Call))]
        [HarmonyPostfix]
        public static void GameEnemy_SwdAtk_Call_Postfix(GameEnemy __instance)
        {
            if (__instance == null) return;
            if (UnitRegistry.Instance.GetControlMode(__instance) != BrainControlMode.Autonomous)
                return;

            BrainSensor.Instance.RaiseAttackAction(__instance, isBow: false);
        }

        [HarmonyPatch(typeof(GameUnit), nameof(GameUnit.BowAtk_Call))]
        [HarmonyPostfix]
        public static void GameUnit_BowAtk_Call_Postfix(GameUnit __instance)
        {
            if (__instance == null) return;
            if (UnitRegistry.Instance.GetControlMode(__instance) != BrainControlMode.Autonomous)
                return;

            BrainSensor.Instance.RaiseAttackAction(__instance, isBow: true);
        }

        [HarmonyPatch(typeof(GameUnit), nameof(GameUnit.SetAniState), new Type[] { typeof(AniState), typeof(bool), typeof(bool) })]
        [HarmonyPostfix]
        public static void GameUnit_SetAniState_Postfix(GameUnit __instance, AniState _state)
        {
            if (__instance == null || !(__instance is T_Citizen)) return;
            if (_state != AniState.Atk_Hunt && _state != AniState.Atk_BowMid && _state != AniState.Atk_BowUp && _state != AniState.Atk_BowBottom)
                return;
            if (UnitRegistry.Instance.GetControlMode(__instance) != BrainControlMode.Autonomous)
                return;

            BrainSensor.Instance.RaiseHunterAttack(__instance, _state);
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.Call_SpecialAni), new Type[] { typeof(AniState), typeof(float), typeof(bool), typeof(bool), typeof(bool) })]
        [HarmonyPostfix]
        public static void T_Citizen_CallSpecialAni_Postfix(T_Citizen __instance, AniState _ani_state)
        {
            if (__instance == null) return;
            if (_ani_state != AniState.Atk_Hunt && _ani_state != AniState.Atk_BowMid && _ani_state != AniState.Atk_BowUp && _ani_state != AniState.Atk_BowBottom)
                return;
            if (UnitRegistry.Instance.GetControlMode(__instance) != BrainControlMode.Autonomous)
                return;

            BrainSensor.Instance.RaiseHunterAttack(__instance, _ani_state);
        }

        [HarmonyPatch(typeof(AnimalBody), nameof(AnimalBody.BeAttacked), new Type[] { typeof(float), typeof(Unit_Attacekd_Tag) })]
        [HarmonyPostfix]
        public static void AnimalBody_BeAttacked_Postfix(AnimalBody __instance)
        {
            if (__instance == null) return;
            bool facingRight = __instance.m_Spine != null && __instance.m_Spine.skeleton != null && __instance.m_Spine.skeleton.ScaleX > 0;
            string anim = __instance.m_State.ToString();
            BrainSensor.Instance.RaiseAnimalStateChanged(__instance, __instance.Tf != null ? (Vector2)__instance.Tf.position : Vector2.zero, facingRight, anim, __instance.m_CurHP);
        }

        [HarmonyPatch(typeof(AnimalBody), nameof(AnimalBody.SetDeath), new Type[] { typeof(bool), typeof(Unit_Attacekd_Tag) })]
        [HarmonyPostfix]
        public static void AnimalBody_SetDeath_Postfix(AnimalBody __instance)
        {
            if (__instance == null) return;
            bool facingRight = __instance.m_Spine != null && __instance.m_Spine.skeleton != null && __instance.m_Spine.skeleton.ScaleX > 0;
            BrainSensor.Instance.RaiseAnimalStateChanged(__instance, __instance.Tf != null ? (Vector2)__instance.Tf.position : Vector2.zero, facingRight, "Death", 0f);
        }
    }

    [HarmonyPatch]
    public static class GameUnitAndEnemy_BeAttacked_AllSubclasses_Patch
    {
        [HarmonyTargetMethods]
        public static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            var sig = new Type[] { typeof(float), typeof(Unit_Attacekd_Tag), typeof(int) };
            foreach (var type in typeof(GameUnit).Assembly.GetTypes())
            {
                if (typeof(GameUnit).IsAssignableFrom(type))
                {
                    var m = type.GetMethod(nameof(GameUnit.BeAttacked),
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly,
                        null, sig, null);
                    if (m != null) yield return m;
                }
            }
        }

        [HarmonyPostfix]
        public static void Postfix(GameUnit __instance)
        {
            if (__instance == null) return;
            if (UnitRegistry.Instance.GetControlMode(__instance) != BrainControlMode.Autonomous)
                return;

            bool isDead = __instance.m_CharState == CharState.Death || __instance.m_CurHP <= 0;
            BrainSensor.Instance.RaiseUnitDamagedOrDied(__instance, __instance.m_CurHP, __instance.m_MaxHP, isDead, Vector2.zero);
        }
    }

    [HarmonyPatch]
    public static class GameUnitAndEnemy_DeathCheck_AllSubclasses_Patch
    {
        [HarmonyTargetMethods]
        public static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            var sig = new Type[] { typeof(int) };
            foreach (var type in typeof(GameUnit).Assembly.GetTypes())
            {
                if (typeof(GameUnit).IsAssignableFrom(type))
                {
                    var m = type.GetMethod(nameof(GameUnit.DeathCheck),
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly,
                        null, sig, null);
                    if (m != null) yield return m;
                }
            }
        }

        [HarmonyPostfix]
        public static void Postfix(GameUnit __instance)
        {
            if (__instance == null) return;
            if (UnitRegistry.Instance.GetControlMode(__instance) != BrainControlMode.Autonomous)
                return;

            if (__instance.m_CharState == CharState.Death || __instance.m_CurHP <= 0)
            {
                BrainSensor.Instance.RaiseUnitDamagedOrDied(__instance, 0f, __instance.m_MaxHP, true, Vector2.zero);
            }
        }
    }
}
