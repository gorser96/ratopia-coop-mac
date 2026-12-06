using System;
using System.Collections.Generic;
using System.Reflection;
using CasselGames.Audio;
using CasselGames.Data;
using CasselGames.UI;
using HarmonyLib;
using I2.Loc;
using RatopiaCoop.Network;
using RatopiaCoop.Sync;
using UnityEngine;

namespace RatopiaCoop.Patches
{
    /// <summary>
    /// Synchronizes unique building interactions across the colony:
    /// - Client world-space actions & UI delegation (DressingTable, Prison, House/Canopy/RatronStation, Crematory, BellTower, Pulpit, Chapel, Tunnel, Firecracker, WeddingStatue, SkillTotem)
    /// - Building links & copied settings (UI_StorageSelect, Helpers.CopyBuildSetting, Building_Door)
    /// - Authoritative [Host Only] protection for colony-wide economy, policy, trade, ritual, craft, and dungeon UIs.
    /// </summary>
    [HarmonyPatch]
    public static class UniqueBuildingPatches
    {
        private static bool IsConnectedCoop =>
            CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && !SaveTransferManager.IsWorldLoading;

        internal static void DenyClientAction(string message)
        {
            try
            {
                AudioController.PlayUIOneShot("SFX_UI_Cancel");
                GameMgr.Instance?._CenterAlarmUI?.CenterAlarmCustomSet(message, Color.red);
            }
            catch { }
        }

        internal static bool IsHostOnlySpecialBuilding(Building? b)
        {
            if (b == null || b.m_Info == null) return false;
            var nm = b.m_Info.Name;
            var ab = b.m_Info.Ability;

            if (Helpers.IsDungeonAbility(ab) || ab == BuildAbility.Portal) return true;
            if (ab == BuildAbility.TradingCenter || ab == BuildAbility.Substation ||
                ab == BuildAbility.DiplomaticOffice || ab == BuildAbility.Deco_Monument) return true;

            switch (nm)
            {
                case BuildingName.CodeStone:
                case BuildingName.Bank:
                case BuildingName.TradingPost:
                case BuildingName.BlackTradingPost:
                case BuildingName.ExpeditionCenter:
                case BuildingName.Alter:
                case BuildingName.Ziggurat:
                case BuildingName.AnimalDimensionGate:
                case BuildingName.SpiritRestingplace:
                case BuildingName.PictureAch:
                case BuildingName.StampRewardBox:
                case BuildingName.WeaselKingGrave2:
                case BuildingName.SoulMirror:
                case BuildingName.SoulReformer:
                case BuildingName.Maypole:
                case BuildingName.RatronFactory:
                case BuildingName.RoyalKitchen:
                case BuildingName.QueenBlacksmith:
                case BuildingName.HellAnvil:
                case BuildingName.ElecStorage:
                    return true;
                default:
                    return false;
            }
        }

        // =========================================================================
        // 1. DRESSING TABLE SKIN SYNC (Host & Client)
        // =========================================================================

        [HarmonyPatch(typeof(DressingTableUI), "OnConfirmEvent", new Type[] { typeof(StartSettingsData) })]
        [HarmonyPrefix]
        public static void DressingTableUI_OnConfirmEvent_Prefix(out T_Queen? __state)
        {
            __state = null;
            if (!IsConnectedCoop) return;

            var qm = QueenSyncManager.Instance;
            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            if (CoopNetManager.Instance.IsClient && qm != null && unitMgr != null && qm.LocalCharacter != null)
            {
                // Redirect vanilla's m_Queen.SetSkin(data.PlayableData) onto LocalCharacter instead of Host puppet
                __state = unitMgr.m_Queen;
                unitMgr.m_Queen = qm.LocalCharacter;
            }
        }

        [HarmonyPatch(typeof(DressingTableUI), "OnConfirmEvent", new Type[] { typeof(StartSettingsData) })]
        [HarmonyPostfix]
        public static void DressingTableUI_OnConfirmEvent_Postfix(StartSettingsData data, T_Queen? __state)
        {
            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            if (__state != null && unitMgr != null)
            {
                unitMgr.m_Queen = __state;
            }

            if (!IsConnectedCoop) return;
            try
            {
                string skinJson = data.PlayableData.ToJson();
                if (!string.IsNullOrEmpty(skinJson))
                {
                    QueenSyncManager.Instance?.SetLocalSkinJson(skinJson);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[UniqueBuildingPatches] DressingTableUI skin sync error: {ex.Message}");
            }
        }

        [HarmonyPatch(typeof(DressingTableUI), "OnConfirmEvent", new Type[] { typeof(StartSettingsData) })]
        [HarmonyFinalizer]
        public static void DressingTableUI_OnConfirmEvent_Finalizer(T_Queen? __state)
        {
            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            if (__state != null && unitMgr != null)
            {
                unitMgr.m_Queen = __state;
            }
        }

        // =========================================================================
        // 2. PRISON / CREMATORY / TUNNEL / BELLTOWER / PULPIT / CHAPEL WORLD SYNC
        // =========================================================================

        [HarmonyPatch(typeof(Building_Prison), nameof(Building_Prison.Add_Citizen), new Type[] { typeof(int) })]
        [HarmonyPrefix]
        public static bool Building_Prison_Add_Citizen_Prefix(Building_Prison __instance, int _index, ref bool __result)
        {
            if (__instance == null || !IsConnectedCoop || CitizenSyncManager.IsApplyingRemoteCarry) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                CitizenSyncManager.Instance?.SendRequestCitizenCarry(3, _index, __instance.Pos_Tile);
                __result = true;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Building_Prison), nameof(Building_Prison.Add_Citizen), new Type[] { typeof(int) })]
        [HarmonyPostfix]
        public static void Building_Prison_Add_Citizen_Postfix(Building_Prison __instance, int _index, bool __result)
        {
            if (__instance == null || !__result || !IsConnectedCoop || CitizenSyncManager.IsApplyingRemoteCarry) return;
            if (CoopNetManager.Instance.IsHost)
            {
                CitizenSyncManager.Instance?.SendCitizenCarrySync(3, 777, _index, __instance.Pos_Tile);
            }
        }

        private static bool HandleClientCrematoryCarry(Building building, ref bool result)
        {
            var localQueen = QueenSyncManager.Instance?.LocalCharacter;
            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            if (localQueen == null || unitMgr == null)
            {
                result = false;
                return false;
            }

            if (building.m_ControlNum != 0)
            {
                try { GameMgr.Instance?._CenterAlarmUI?.CenterAlarmCustomSet(LocalizationManager.GetTranslation("Alarm/Already running"), Color.red); } catch { }
                result = false;
                return false;
            }

            if (localQueen.List_Gathering == null || localQueen.List_Gathering.Count == 0)
            {
                try { GameMgr.Instance?._CenterAlarmUI?.CenterAlarmCustomSet(LocalizationManager.GetTranslation("Alarm/Nothing in hand"), Color.red); } catch { }
                result = false;
                return false;
            }

            var heldType = localQueen.List_Gathering[0].m_Type;
            int unitId = localQueen.m_GatherUnitIndex;
            if (heldType == TileType.A_Citizen)
            {
                if (unitMgr.FindCitizen(unitId) != null)
                {
                    try { GameMgr.Instance?._CenterAlarmUI?.CenterAlarmCustomSet(LocalizationManager.GetTranslation("Alarm/Only deathbody"), Color.red); } catch { }
                    result = false;
                    return false;
                }
                if (unitMgr.FindDeathCitizen(unitId) == null)
                {
                    result = false;
                    return false;
                }
            }
            else if (heldType == TileType.GBot && unitMgr.FindGBot(unitId) == null)
            {
                result = false;
                return false;
            }

            if (heldType != TileType.A_Citizen && heldType != TileType.GBot)
            {
                result = false;
                return false;
            }

            CitizenSyncManager.Instance?.SendRequestCitizenCarry(6, unitId, building.Pos_Tile);
            localQueen.List_Gathering.Clear();
            localQueen.Drop_GatheringList();
            localQueen.m_GatherUnitIndex = 0;
            localQueen.SetCharState(CharState.None);
            localQueen.SetAniState(AniState.Idle, _loop: true, _now: false);

            result = true;
            return false;
        }

        [HarmonyPatch(typeof(Building_Cemetery), nameof(Building_Cemetery.IsFunction2OK))]
        [HarmonyPrefix]
        public static bool Building_Cemetery_IsFunction2OK_Prefix(Building_Cemetery __instance, ref bool __result)
        {
            if (__instance == null || !IsConnectedCoop || !CoopNetManager.Instance.IsClient || CitizenSyncManager.IsApplyingRemoteCarry)
                return true;

            return HandleClientCrematoryCarry(__instance, ref __result);
        }

        [HarmonyPatch(typeof(Building_ElectricCrematory), nameof(Building_ElectricCrematory.IsFunction2OK))]
        [HarmonyPrefix]
        public static bool Building_ElectricCrematory_IsFunction2OK_Prefix(Building_ElectricCrematory __instance, ref bool __result)
        {
            if (__instance == null || !IsConnectedCoop || !CoopNetManager.Instance.IsClient || CitizenSyncManager.IsApplyingRemoteCarry)
                return true;

            return HandleClientCrematoryCarry(__instance, ref __result);
        }

        [HarmonyPatch(typeof(Building_Chapel), nameof(Building_Chapel.Building_Update3))]
        [HarmonyPostfix]
        public static void Building_Chapel_Building_Update3_Postfix(Building_Chapel __instance)
        {
            if (__instance == null || !IsConnectedCoop) return;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingRemoteBuildingWork) return;

            if (CoopNetManager.Instance.IsClient)
            {
                WorldSyncManager.Instance?.SendRequestBuildingAction(2, __instance.Pos_Tile.x, __instance.Pos_Tile.y, __instance.m_RecipeNum, 0);
            }
            else if (CoopNetManager.Instance.IsHost)
            {
                WorldSyncManager.Instance?.SendSingleBuildingState(__instance);
            }
        }

        [HarmonyPatch(typeof(T_Queen), nameof(T_Queen.BellInteraction), new Type[] { typeof(Building) })]
        [HarmonyPostfix]
        public static void TQueen_BellInteraction_Postfix(T_Queen __instance, Building _building)
        {
            if (__instance == null || _building == null || !IsConnectedCoop) return;
            if (CoopNetManager.Instance.IsClient && __instance == QueenSyncManager.Instance?.LocalCharacter)
            {
                WorldSyncManager.Instance?.SendRequestBuildingAction(6, _building.Pos_Tile.x, _building.Pos_Tile.y, 0, 0);
            }
        }

        [HarmonyPatch(typeof(T_Queen), nameof(T_Queen.PulpitInteraction), new Type[] { typeof(Building) })]
        [HarmonyPostfix]
        public static void TQueen_PulpitInteraction_Postfix(T_Queen __instance, Building _building, bool __result)
        {
            if (!__result || __instance == null || _building == null || !IsConnectedCoop) return;
            if (CoopNetManager.Instance.IsClient && __instance == QueenSyncManager.Instance?.LocalCharacter)
            {
                WorldSyncManager.Instance?.SendRequestBuildingAction(7, _building.Pos_Tile.x, _building.Pos_Tile.y, 0, 0);
            }
        }

        [HarmonyPatch(typeof(T_Queen), nameof(T_Queen.TunnelAction), new Type[] { typeof(Building), typeof(float) })]
        [HarmonyPrefix]
        public static bool TQueen_TunnelAction_Prefix(T_Queen __instance, Building _building, float _beforesize)
        {
            if (_building == null || !IsConnectedCoop || !CoopNetManager.Instance.IsClient) return true;

            var localQueen = QueenSyncManager.Instance?.LocalCharacter;
            if (localQueen == null) return true;

            if (_building != _building.m_Start_Building && _building.m_Start_Building != null)
            {
                int cost = Helpers.Distance_Int(_building.Tf.position, _building.m_Start_Building.Tf.position) *
                           GameMgr.Instance._BuildingMgr.GetTuunelCost();

                if (GameMgr.Instance?._EcoMgr != null && GameMgr.Instance._EcoMgr.m_Gold < cost)
                {
                    DenyClientAction(LocalizationManager.GetTranslation("Alarm/No money") ?? "Not enough gold.");
                    return false;
                }

                try
                {
                    if (localQueen.Tf != null)
                    {
                        GameMgr.Instance?._CamMgr?.Tf_Update(localQueen.Tf.position);
                        localQueen.Tf.position = new Vector3((float)_building.List_BuildPos[1].x - 0.6f, (float)_building.List_BuildPos[1].y + 0.2f, localQueen.Tf.position.z);
                    }
                    GameMgr.Instance?._CamMgr?.ZoomSizeUpdate(_beforesize);
                    _building.m_Body?.m_Animator?.Play("Action");
                    localQueen.NodeUpdate();
                    WorldSyncManager.Instance?.SendRequestBuildingAction(8, _building.Pos_Tile.x, _building.Pos_Tile.y, cost, 0);
                    localQueen.TunnelActionCheck(_building.m_Start_Building);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"[UniqueBuildingPatches] TunnelAction error: {ex.Message}");
                }
            }

            return false;
        }

        // =========================================================================
        // 3. BUILDING LINKS, DOOR OPTIONS & COPY SETTINGS
        // =========================================================================

        private static readonly FieldInfo? _ssTypeField = AccessTools.Field(typeof(UI_StorageSelect), "m_Type");
        private static readonly FieldInfo? _ssProdBldField = AccessTools.Field(typeof(UI_StorageSelect), "m_ProductBuilding");
        private static readonly FieldInfo? _ssTargetBldField = AccessTools.Field(typeof(UI_StorageSelect), "m_Building");

        [HarmonyPatch(typeof(UI_StorageSelect), "Interaction")]
        [HarmonyPrefix]
        public static bool UIStorageSelect_Interaction_Prefix(UI_StorageSelect __instance,
            out (Building? prod, Building? prevStart, Building? prevEnd, Building? prevBattery, int selType) __state)
        {
            __state = default;
            if (__instance == null || !IsConnectedCoop) return true;

            var prod = _ssProdBldField?.GetValue(__instance) as Building;
            var selTypeObj = _ssTypeField?.GetValue(__instance);
            int selType = selTypeObj != null ? Convert.ToInt32(selTypeObj) : -1;

            if (CoopNetManager.Instance.IsClient && selTypeObj is UI_StorageSelect.StorageSelect ssType && ssType == UI_StorageSelect.StorageSelect.ElecStorageLink)
            {
                DenyClientAction("Only Host can link Electric Storages.");
                return false;
            }

            Building? prevBat = prod is Building_ElecBase eb ? eb.m_BatteryBuilding : null;
            __state = (prod, prod?.m_Start_Building, prod?.m_End_Building, prevBat, selType);
            return true;
        }

        [HarmonyPatch(typeof(UI_StorageSelect), "Interaction")]
        [HarmonyPostfix]
        public static void UIStorageSelect_Interaction_Postfix(UI_StorageSelect __instance,
            (Building? prod, Building? prevStart, Building? prevEnd, Building? prevBattery, int selType) __state)
        {
            if (!IsConnectedCoop || __state.prod == null) return;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingBuildingLink) return;

            var prod = __state.prod;
            var dst = _ssTargetBldField?.GetValue(__instance) as Building;
            if (dst == null) return;

            bool toHost = CoopNetManager.Instance.IsClient;
            if (prod.m_End_Building != __state.prevEnd && prod.m_End_Building == dst)
            {
                WorldSyncManager.Instance?.SendBuildingLink(0, prod, dst, toHost);
            }
            else if (prod.m_Start_Building != __state.prevStart && prod.m_Start_Building == dst &&
                     __state.selType != (int)UI_StorageSelect.StorageSelect.Tunnel)
            {
                WorldSyncManager.Instance?.SendBuildingLink(1, prod, dst, toHost);
            }
            else if (prod is Building_ElecBase eb && eb.m_BatteryBuilding != __state.prevBattery && eb.m_BatteryBuilding == dst)
            {
                WorldSyncManager.Instance?.SendBuildingLink(2, prod, dst, toHost);
            }
        }

        [HarmonyPatch(typeof(Helpers), nameof(Helpers.CopyBuildSetting), new Type[] { typeof(Building), typeof(Building) })]
        [HarmonyPostfix]
        public static void Helpers_CopyBuildSetting_Postfix(Building m_ProductBuilding, Building m_Building)
        {
            if (m_ProductBuilding == null || m_Building == null || !IsConnectedCoop) return;
            if (WorldSyncManager.Instance != null && WorldSyncManager.Instance.IsApplyingBuildingLink) return;

            WorldSyncManager.Instance?.SendBuildingLink(3, m_ProductBuilding, m_Building, toHost: CoopNetManager.Instance.IsClient);
        }

        [HarmonyPatch(typeof(Building_Door), nameof(Building_Door.DoorOrderUpdate))]
        [HarmonyPostfix]
        public static void Building_Door_DoorOrderUpdate_Postfix(Building_Door __instance)
        {
            if (__instance == null || !IsConnectedCoop) return;
            if (WorldSyncManager.Instance != null && (WorldSyncManager.Instance.IsApplyingBuildingLink || WorldSyncManager.Instance.IsApplyingRemoteBuildingWork))
                return;

            WorldSyncManager.Instance?.SendDoorOptionSync(__instance, toHost: CoopNetManager.Instance.IsClient);
        }

        // =========================================================================
        // 4. BUILDMID QUEEN SLOT: REDIRECT LOCAL QUEEN, PROXY WORLD ACTIONS, & [HOST ONLY] GUARDS
        // =========================================================================

        private static readonly FieldInfo? _queenSlotBuildingField = AccessTools.Field(typeof(BuildMid_QueenSlot), "m_Building");
        private static readonly FieldInfo? _queenSlotTxtField = AccessTools.Field(typeof(BuildMid_QueenSlot), "Txt_Script");

        [HarmonyPatch(typeof(BuildMid_QueenSlot), nameof(BuildMid_QueenSlot.InfoUpdate))]
        [HarmonyPostfix]
        public static void BuildMid_QueenSlot_InfoUpdate_Postfix(BuildMid_QueenSlot __instance)
        {
            if (__instance == null || !IsConnectedCoop || !CoopNetManager.Instance.IsClient) return;

            try
            {
                var bld = _queenSlotBuildingField?.GetValue(__instance) as Building;
                if (!IsHostOnlySpecialBuilding(bld)) return;

                var txt = _queenSlotTxtField?.GetValue(__instance) as TMPro.TextMeshProUGUI;
                if (txt != null && !txt.text.Contains("[Host Only]"))
                {
                    txt.text = $"{txt.text} [Host Only]";
                }
            }
            catch { }
        }

        [HarmonyPatch(typeof(BuildMid_QueenSlot), nameof(BuildMid_QueenSlot.SlotAction), new Type[] { typeof(Building), typeof(BuildMidUI) })]
        [HarmonyPrefix]
        public static bool BuildMid_QueenSlot_SlotAction_Prefix(BuildMid_QueenSlot __instance, Building _building, BuildMidUI _midUI, ref int __result, out T_Queen? __state)
        {
            __state = null;
            if (_building == null || _building.m_Info == null || !IsConnectedCoop || !CoopNetManager.Instance.IsClient)
                return true;

            var nm = _building.m_Info.Name;
            var ab = _building.m_Info.Ability;

            // CitizenCave & Almshouse are handled in SystemPatches
            if (nm == BuildingName.CitizenCave || ab == BuildAbility.CitizenCave ||
                nm == BuildingName.Almshouse || ab == BuildAbility.Almshouse)
            {
                return true;
            }

            if (IsHostOnlySpecialBuilding(_building))
            {
                DenyClientAction("Only Host can use this building action.");
                __result = 2;
                return false;
            }

            var localQueen = QueenSyncManager.Instance?.LocalCharacter;
            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            if (localQueen == null || unitMgr == null) return true;

            // FirecrackerSet: confirm UI -> ask Host to spend material and fire
            if (nm == BuildingName.FirecrackerSet)
            {
                if (_building.m_MilitaryIndex != 0)
                {
                    DenyClientAction(LocalizationManager.GetTranslation("Alarm/Building cooltime") ?? "Cooldown active.");
                    __result = 2;
                    return false;
                }
                var gm = GameMgr.Instance;
                if (gm == null || gm._DB_Mgr == null || gm._BuildMidUI == null || gm._AskUI == null || gm._BuildingMgr == null)
                    return true;
                var tileInfo = gm._DB_Mgr.GetTileInfo(_building.m_Info.List_Effect3[0]);
                gm._BuildMidUI.enabled = false;
                gm._AskUI.m_UnionPopBox.Txt_Title.text = LocalizationManager.GetTranslation("Word/Shooting firecrackers");
                gm._AskUI.m_UnionPopBox.Txt_Script.text = string.Format(
                    "{0}\n({1}:{2}{3}({4}/{5})",
                    LocalizationManager.GetTranslation("Description/Ask before firecracker"),
                    LocalizationManager.GetTranslation("Word/NoMaterial"),
                    Helpers.GetTileObjIcon(tileInfo.m_TileType),
                    tileInfo.T_Name,
                    gm._BuildingMgr.GetStorageMatNum(tileInfo.m_TileType),
                    _building.m_Info.List_Effect3_Num[0]);

                EffectActive onConfirm = () =>
                {
                    if (gm._BuildingMgr.IsMatEnough(_building.m_Info.List_Effect3[0], _building.m_Info.List_Effect3_Num[0]))
                    {
                        AudioController.PlayUIOneShot("SFX_UI_FirecrackerSet_F_Full");
                        WorldSyncManager.Instance?.SendRequestBuildingAction(3, _building.Pos_Tile.x, _building.Pos_Tile.y, 0, 0);
                        gm._AskUI.m_UnionPopBox.Obj.SetActive(false);
                        _midUI.OldExitBtn();
                    }
                    else
                    {
                        DenyClientAction(LocalizationManager.GetTranslation("Alarm/NeedResource") ?? "Need resources.");
                        gm._AskUI.m_UnionPopBox.Obj.SetActive(false);
                        gm._BuildMidUI.EnableBy_Key(HotKeyName.Interaction, true);
                    }
                };
                EffectActive onCancel = () =>
                {
                    gm._AskUI.m_UnionPopBox.Obj.SetActive(false);
                    gm._BuildMidUI.EnableBy_Key(HotKeyName.Interaction, true);
                };
                EffectActive onExit = () =>
                {
                    gm._AskUI.m_UnionPopBox.Obj.SetActive(false);
                    gm._BuildMidUI.enabled = true;
                    gm._AskUI.m_UnionPopBox.m_Btns[0].Txt.text = LocalizationManager.GetTranslation("Word/Confirm") ?? "";
                };
                gm._AskUI.m_UnionPopBox.m_ExitFunc = onExit;
                gm._AskUI.m_UnionPopBox.EventMapping(onConfirm, onCancel);
                gm._AskUI.m_UnionPopBox.OpenPopUp();
                __result = 1;
                return false;
            }

            // WeddingStatue: forward child creation request to Host
            if (ab == BuildAbility.WeddingStatue)
            {
                if (!_building.m_Activation)
                {
                    DenyClientAction(LocalizationManager.GetTranslation("Alarm/Building is inactive") ?? "Building inactive.");
                    __result = 2;
                    return false;
                }
                if (_building.List_Guest == null || _building.List_Guest.Count < 2)
                {
                    DenyClientAction(LocalizationManager.GetTranslation("Alarm/No family") ?? "No couple assigned.");
                    __result = 3;
                    return false;
                }
                if (_building.m_MilitaryIndex != -1)
                {
                    DenyClientAction(LocalizationManager.GetTranslation("Alarm/Already new family") ?? "Already has child.");
                    __result = -1;
                    return false;
                }
                var prosUi = GameMgr.Instance?._ProsperityUI;
                if (prosUi != null && unitMgr.List_Citizen.Count + 1 > prosUi.GetMaxCitizenCount())
                {
                    DenyClientAction(LocalizationManager.GetTranslation("Alarm/Citizen maximum") ?? "Max population reached.");
                    __result = -1;
                    return false;
                }
                if (_building.List_Guest[0].m_Gender == _building.List_Guest[1].m_Gender)
                {
                    DenyClientAction(LocalizationManager.GetTranslation("Alarm/Cant make children") ?? "Cannot have child.");
                    __result = 0;
                    return false;
                }

                WorldSyncManager.Instance?.SendRequestBuildingAction(4, _building.Pos_Tile.x, _building.Pos_Tile.y, 0, 0);
                GameMgr.Instance?._CenterAlarmUI?.CenterAlarmCustomSet(LocalizationManager.GetTranslation("Alarm/Welcome new family"), Color.green);
                __result = 0;
                return false;
            }

            // SkillTotem: confirm popup -> Host spends gold, Client equips passive on LocalCharacter
            if (ab == BuildAbility.SkillTotem)
            {
                var gm = GameMgr.Instance;
                if (gm == null || gm._BuildMidUI == null || gm._SysMgr == null || gm._EcoMgr == null || gm._AskUI == null || gm._BuildingMgr == null)
                    return true;
                if (!gm._BuildMidUI.Obj_Main.activeSelf)
                {
                    __result = 1;
                    return false;
                }
                int cost = gm._SysMgr.GetTotemActiveValue(_building.m_Info.EffectValue3_Num);
                if (gm._EcoMgr.m_Gold < cost)
                {
                    DenyClientAction(LocalizationManager.GetTranslation("Alarm/No money") ?? "Not enough gold.");
                    __result = 2;
                    return false;
                }

                gm._BuildMidUI.enabled = false;
                gm._AskUI.m_UnionPopBox.IsDownKey = true;
                gm._AskUI.m_UnionPopBox.Txt_Title.text = LocalizationManager.GetTranslation("Word/Skill activation");
                gm._AskUI.m_UnionPopBox.Txt_Script.text = _building.m_Info.T_Name + " : " +
                    LocalizationManager.GetTranslation("Description/Skill activation Scr") + "\n(" +
                    LocalizationManager.GetTranslation("Word/Government savings") + ": " +
                    Helpers.GetMoneyString(gm._EcoMgr.m_Gold) + ")";

                EffectActive onConfirm = () =>
                {
                    if (localQueen.m_PassiveSkill != null && (float)localQueen.m_PassiveSkill.Index == _building.m_Info.EffectValue1_Num)
                    {
                        gm._CenterAlarmUI?.CenterAlarmCustomSet(LocalizationManager.GetTranslation("Alarm/Already activated"), Color.red);
                    }
                    else if (localQueen.SkillEquip((int)_building.m_Info.EffectValue1_Num, _building.m_Info.EffectValue2_Num, _init: true))
                    {
                        for (int i = 0; i < gm._BuildingMgr.List_Building.Count; i++)
                        {
                            if (gm._BuildingMgr.List_Building[i].m_Info.Ability == BuildAbility.SkillTotem)
                            {
                                gm._BuildingMgr.List_Building[i].Building_Update();
                            }
                        }
                        WorldSyncManager.Instance?.SendRequestBuildingAction(8, _building.Pos_Tile.x, _building.Pos_Tile.y, cost, 1);
                        QueenSyncManager.Instance?.MarkLocalProgressDirty(urgent: true);
                    }
                    _midUI.ExitBtn();
                    gm._CenterAlarmUI?.CenterAlarmCustomSet(LocalizationManager.GetTranslation("Alarm/Totem acitvated"), Color.white);
                    gm._AskUI.m_UnionPopBox.SimpleObjOff();
                    gm._BuildMidUI.EnableBy_Key(HotKeyName.Interaction, true);
                    gm._AskUI.m_UnionPopBox.m_Btns[0].Txt.text = LocalizationManager.GetTranslation("Word/Confirm") ?? "";
                };
                EffectActive onCancel = () =>
                {
                    gm._AskUI.m_UnionPopBox.SimpleObjOff();
                    gm._AskUI.m_UnionPopBox.IsDownKey = false;
                    gm._BuildMidUI.enabled = true;
                    gm._AskUI.m_UnionPopBox.m_Btns[0].Txt.text = LocalizationManager.GetTranslation("Word/Confirm") ?? "";
                };
                EffectActive onExit = () =>
                {
                    gm._AskUI.m_UnionPopBox.SimpleObjOff();
                    gm._AskUI.m_UnionPopBox.IsDownKey = false;
                    gm._BuildMidUI.enabled = true;
                    gm._AskUI.m_UnionPopBox.m_Btns[0].Txt.text = LocalizationManager.GetTranslation("Word/Confirm") ?? "";
                };
                string goldIcon = Traverse.Create(AccessTools.TypeByName("Defines")).Field<string>("Icon_Gold").Value ?? "";
                gm._AskUI.m_UnionPopBox.m_ExitFunc = onExit;
                gm._AskUI.m_UnionPopBox.EventMapping(onConfirm, onCancel);
                gm._AskUI.m_UnionPopBox.OpenPopUp();
                gm._AskUI.m_UnionPopBox.m_Btns[0].Txt.text = string.Format(
                    "{0}({1}{2})", LocalizationManager.GetTranslation("Word/Confirm"), goldIcon, cost);
                __result = 1;
                return false;
            }

            // Prison: confirm UI using LocalCharacter.m_GatherUnitIndex -> send carry op=3 to Host
            if (nm == BuildingName.Prison && _building is Building_Prison prison)
            {
                T_Citizen citizen = unitMgr.FindCitizen(localQueen.m_GatherUnitIndex);
                if (!prison.CanI_Imprison(citizen))
                {
                    __result = 2;
                    return false;
                }

                var gm = GameMgr.Instance;
                if (gm == null || gm._BuildMidUI == null || gm._AskUI == null) return true;
                gm._BuildMidUI.enabled = false;
                gm._AskUI.m_UnionPopBox.Txt_Title.text = LocalizationManager.GetTranslation("Word/Imprison");
                gm._AskUI.m_UnionPopBox.Txt_Script.text = LocalizationManager.GetTranslation("Description/Imprison Scr");
                EffectActive onConfirm = () =>
                {
                    int gatherUnitIndex = localQueen.m_GatherUnitIndex;
                    localQueen.Drop_GatheringList();
                    localQueen.m_GatherUnitIndex = 0;
                    localQueen.SetCharState(CharState.None);
                    localQueen.SetAniState(AniState.Idle, _loop: true, _now: false);
                    CitizenSyncManager.Instance?.SendRequestCitizenCarry(3, gatherUnitIndex, prison.Pos_Tile);
                    gm._AskUI.m_UnionPopBox.Obj.SetActive(false);
                    gm._BuildMidUI.EnableBy_Key(HotKeyName.Interaction, true);
                };
                EffectActive onCancel = () =>
                {
                    gm._AskUI.m_UnionPopBox.Obj.SetActive(false);
                    gm._BuildMidUI.EnableBy_Key(HotKeyName.Escape, true);
                };
                EffectActive onExit = () =>
                {
                    gm._AskUI.m_UnionPopBox.Obj.SetActive(false);
                    gm._BuildMidUI.enabled = true;
                    gm._AskUI.m_UnionPopBox.m_Btns[0].Txt.text = LocalizationManager.GetTranslation("Word/Confirm") ?? "";
                };
                gm._AskUI.m_UnionPopBox.m_ExitFunc = onExit;
                gm._AskUI.m_UnionPopBox.EventMapping(onConfirm, onCancel);
                gm._AskUI.m_UnionPopBox.OpenPopUp();
                __result = 1;
                return false;
            }

            // All remaining Queen interactions in SlotAction (QueenChair, QueenBed, BellTower, Pulpit,
            // Crematory, Tunnel, Telescope, Rader): temporarily point m_Queen at LocalCharacter synchronously
            __state = unitMgr.m_Queen;
            unitMgr.m_Queen = localQueen;
            return true;
        }

        [HarmonyPatch(typeof(BuildMid_QueenSlot), nameof(BuildMid_QueenSlot.SlotAction), new Type[] { typeof(Building), typeof(BuildMidUI) })]
        [HarmonyPostfix]
        public static void BuildMid_QueenSlot_SlotAction_Postfix(T_Queen? __state)
        {
            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            if (__state != null && unitMgr != null)
            {
                unitMgr.m_Queen = __state;
            }
        }

        [HarmonyPatch(typeof(BuildMid_QueenSlot), nameof(BuildMid_QueenSlot.SlotAction), new Type[] { typeof(Building), typeof(BuildMidUI) })]
        [HarmonyFinalizer]
        public static void BuildMid_QueenSlot_SlotAction_Finalizer(T_Queen? __state)
        {
            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            if (__state != null && unitMgr != null)
            {
                unitMgr.m_Queen = __state;
            }
        }

        // =========================================================================
        // 5. DIRECT UI OPEN GUARDS FOR [HOST ONLY] PANELS
        // =========================================================================

        [HarmonyPatch(typeof(PolicyUI), nameof(PolicyUI.OpenPolicyUI))]
        [HarmonyPrefix]
        public static void PolicyUI_OpenPolicyUI_Prefix(out bool __state)
        {
            var mid = GameMgr.Instance?._BuildMidUI;
            __state = mid != null && mid.Obj_Main != null && mid.Obj_Main.activeSelf;
        }

        [HarmonyPatch(typeof(PolicyUI), nameof(PolicyUI.OpenPolicyUI))]
        [HarmonyPostfix]
        public static void PolicyUI_OpenPolicyUI_Postfix(PolicyUI __instance, bool __state)
        {
            if (__instance != null && IsConnectedCoop && __state)
            {
                // SystemPause_Prefix keeps IsGamePause()==false while BuildMidUI is open,
                // so preserve m_IsPause=true so PolicyUI.ExitBtn cleanly returns to BuildMidUI
                // (whose m_OffMgr owns TopLeft/TopRight/BottomRight/BottomLeft/NpcAlarm/CheckBox).
                Traverse.Create(__instance).Field("m_IsPause").SetValue(true);
            }
        }

        [HarmonyPatch(typeof(PolicyUI), nameof(PolicyUI.ExitBtn))]
        [HarmonyPostfix]
        public static void PolicyUI_ExitBtn_Postfix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsHost)
            {
                EconomySyncManager.Instance?.ForceSyncPolicies();
            }
        }

        [HarmonyPatch(typeof(PolicyUI), "OnClosedEvent")]
        [HarmonyPostfix]
        public static void PolicyUI_OnClosedEvent_Postfix()
        {
            if (!IsConnectedCoop) return;
            EnsureGameplayHudVisibleIfNoModal();
        }

        private static void EnsureGameplayHudVisibleIfNoModal()
        {
            var gm = GameMgr.Instance;
            if (gm == null || gm._SysMgr == null) return;
            var mid = gm._BuildMidUI;
            var policy = gm._PolicyUI;
            bool midOpen = mid != null && mid.Obj_Main != null && mid.Obj_Main.activeSelf;
            bool policyOpen = policy != null && policy.Obj_Main != null && policy.Obj_Main.activeSelf;
            if (midOpen || policyOpen) return;

            var sys = gm._SysMgr;
            if (sys.Obj_UICanvas != null) sys.Obj_UICanvas.SetActive(true);
            if (sys.Obj_UI_TopLeft != null) sys.Obj_UI_TopLeft.SetActive(true);
            if (sys.Obj_UI_TopRight != null) sys.Obj_UI_TopRight.SetActive(true);
            if (sys.Obj_UI_BottomRight != null) sys.Obj_UI_BottomRight.SetActive(true);
            if (sys.Obj_UI_BottomLeft != null) sys.Obj_UI_BottomLeft.SetActive(true);
            if (gm._NpcAlarmUI != null) gm._NpcAlarmUI.gameObject.SetActive(true);
            var localQueen = QueenSyncManager.Instance?.LocalCharacter ?? gm._T_UnitMgr?.m_Queen;
            if (localQueen?.m_CheckBox != null) localQueen.m_CheckBox.gameObject.SetActive(true);
            CasselGames.Input.InputMgr.Instance?.SetDefaultActionMap();
        }

        [HarmonyPatch(typeof(PolicyUI), nameof(PolicyUI.TaxExecution), new Type[] { typeof(T_Citizen), typeof(bool) })]
        [HarmonyPrefix]
        public static bool PolicyUI_TaxExecution_Prefix(PolicyUI __instance, T_Citizen _unit, bool _effect, ref float __result)
        {
            if (!IsConnectedCoop || !CoopNetManager.Instance.IsClient) return true;
            if (_unit == null || _unit.List_Tax == null || _unit.List_Tax.Count == 0)
            {
                __result = 0f;
                return false;
            }

            float sum = _unit.GetAllTaxValue();
            EconomySyncManager.Instance?.SendRequestTaxCollect(_unit.m_ID, _effect);
            if (_effect && GameMgr.Instance?._CamMgr != null && GameMgr.Instance._CamMgr.IsInCamera(_unit.Tf.position))
            {
                GameMgr.Instance._PoolMgr?.Pool_GetEffect?.GetNextObj()?.GetComponent<GetEffect>()?.GetKindEffect(GetKind.Gold, _unit, -sum, new Vector3(0f, 0.5f, 0f));
            }
            _unit.List_Tax.Clear();
            _unit.NameUpdate();
            __result = sum;
            return false;
        }

        [HarmonyPatch(typeof(PolicyUI), nameof(PolicyUI.TaxRaw_AddBtn), new Type[] { typeof(TaxPreset2DB), typeof(bool) })]
        [HarmonyPrefix]
        public static bool PolicyUI_TaxRaw_AddBtn_Prefix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient && !EconomySyncManager.IsApplyingRemotePolicy)
            {
                DenyClientAction("Only Host can manage Laws & Policies.");
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(PolicyUI), nameof(PolicyUI.TaxRaw_RemoveBtn), new Type[] { typeof(TaxPreset2DB) })]
        [HarmonyPrefix]
        public static bool PolicyUI_TaxRaw_RemoveBtn_Prefix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient && !EconomySyncManager.IsApplyingRemotePolicy)
            {
                DenyClientAction("Only Host can manage Laws & Policies.");
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Commercial_SubPannel), nameof(Commercial_SubPannel.ComLaw_AddBtn), new Type[] { typeof(CommercialLaw.CommercialPresetDB), typeof(bool) })]
        [HarmonyPrefix]
        public static bool ComLaw_AddBtn_Prefix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient && !EconomySyncManager.IsApplyingRemotePolicy)
            {
                DenyClientAction("Only Host can manage Laws & Policies.");
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Commercial_SubPannel), nameof(Commercial_SubPannel.ComLaw_RemoveBtn), new Type[] { typeof(CommercialLaw.CommercialPresetDB) })]
        [HarmonyPrefix]
        public static bool ComLaw_RemoveBtn_Prefix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient && !EconomySyncManager.IsApplyingRemotePolicy)
            {
                DenyClientAction("Only Host can manage Laws & Policies.");
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Welfare_SubPannel), nameof(Welfare_SubPannel.WelLaw_AddBtn), new Type[] { typeof(WelfareLaw.WelfarePresetDB), typeof(bool) })]
        [HarmonyPrefix]
        public static bool WelLaw_AddBtn_Prefix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient && !EconomySyncManager.IsApplyingRemotePolicy)
            {
                DenyClientAction("Only Host can manage Laws & Policies.");
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Welfare_SubPannel), nameof(Welfare_SubPannel.WelLaw_RemoveBtn), new Type[] { typeof(WelfareLaw.WelfarePresetDB) })]
        [HarmonyPrefix]
        public static bool WelLaw_RemoveBtn_Prefix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient && !EconomySyncManager.IsApplyingRemotePolicy)
            {
                DenyClientAction("Only Host can manage Laws & Policies.");
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Labor_SubPannel), nameof(Labor_SubPannel.LaborLaw_AddBtn), new Type[] { typeof(LaborLaw.LaborPresetDB), typeof(bool) })]
        [HarmonyPrefix]
        public static bool LaborLaw_AddBtn_Prefix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient && !EconomySyncManager.IsApplyingRemotePolicy)
            {
                DenyClientAction("Only Host can manage Laws & Policies.");
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(Labor_SubPannel), nameof(Labor_SubPannel.LaborLaw_RemoveBtn), new Type[] { typeof(LaborLaw.LaborPresetDB) })]
        [HarmonyPrefix]
        public static bool LaborLaw_RemoveBtn_Prefix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient && !EconomySyncManager.IsApplyingRemotePolicy)
            {
                DenyClientAction("Only Host can manage Laws & Policies.");
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(BankLoanUI), nameof(BankLoanUI.BankLoanUI_Open), new Type[] { typeof(Building) })]
        [HarmonyPrefix]
        public static bool BankLoanUI_Open_Prefix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient)
            {
                DenyClientAction("Only Host can manage the Bank.");
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(TradeUI), nameof(TradeUI.TradeTableSet), new Type[] { typeof(BuildMidUI), typeof(Building), typeof(TradeUI.TradeType), typeof(int) })]
        [HarmonyPrefix]
        public static bool TradeUI_TradeTableSet_Prefix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient)
            {
                DenyClientAction("Only Host can use the Trading Post.");
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(GraveUI), nameof(GraveUI.GraveUI_Open), new Type[] { typeof(Building), typeof(BuildMidUI) })]
        [HarmonyPrefix]
        public static bool GraveUI_Open_Prefix()
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient)
            {
                DenyClientAction("Only Host can use this building UI.");
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(InvasionRewardUI), nameof(InvasionRewardUI.SetInvasionRewardUI), new Type[] { typeof(BuildInfoUI), typeof(BuildMidUI), typeof(InvasionRewardUI.RewardType) })]
        [HarmonyPrefix]
        public static bool InvasionRewardUI_Set_Prefix(InvasionRewardUI.RewardType _type)
        {
            if (IsConnectedCoop && CoopNetManager.Instance.IsClient && _type == InvasionRewardUI.RewardType.StampReward)
            {
                DenyClientAction("Only Host can claim Stamp Rewards.");
                return false;
            }
            return true;
        }
    }

    // =========================================================================
    // 6. SUBCLASS GuestSet PATCHES (House / Canopy / RatronStation)
    // =========================================================================

    [HarmonyPatch]
    public static class BuildingGuestSetPatches
    {
        [HarmonyTargetMethods]
        public static IEnumerable<MethodBase> TargetMethods()
        {
            var list = new List<MethodBase>();
            var sig = new[] { typeof(T_Citizen) };
            foreach (var type in typeof(Building).Assembly.GetTypes())
            {
                if (typeof(Building).IsAssignableFrom(type))
                {
                    var m = type.GetMethod("GuestSet",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                        null, sig, null);
                    if (m != null) list.Add(m);
                }
            }
            return list;
        }

        [HarmonyPrefix]
        public static bool Prefix(Building __instance, T_Citizen _guest, ref bool __result)
        {
            if (__instance == null || _guest == null) return true;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || SaveTransferManager.IsWorldLoading)
                return true;
            if (CitizenSyncManager.IsApplyingRemoteCarry) return true;

            if (CoopNetManager.Instance.IsClient)
            {
                // Forward manual bed/canopy/station placement performed by LocalCharacter right after Drop_GatheringList
                if (_guest.m_ID == CitizenSyncManager.LastDroppedCarryUnitId &&
                    Time.unscaledTime - CitizenSyncManager.LastDroppedCarryTime <= 0.35f)
                {
                    CitizenSyncManager.ClearLocalCarryDrop();
                    byte op = __instance is Building_RatronStation ? (byte)5 : (byte)4;
                    CitizenSyncManager.Instance?.SendRequestCitizenCarry(op, _guest.m_ID, __instance.Pos_Tile);
                }

                __result = false;
                return false;
            }

            return true;
        }

        [HarmonyPostfix]
        public static void Postfix(Building __instance, T_Citizen _guest, bool __result)
        {
            if (!__result || __instance == null || _guest == null) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || SaveTransferManager.IsWorldLoading)
                return;
            if (CitizenSyncManager.IsApplyingRemoteCarry) return;

            if (CoopNetManager.Instance.IsHost)
            {
                byte op = __instance is Building_RatronStation ? (byte)5 : (byte)4;
                CitizenSyncManager.Instance?.SendCitizenCarrySync(op, 777, _guest.m_ID, __instance.Pos_Tile);
            }
        }
    }

    // =========================================================================
    // 7. DIPLOMATIC MGR PANEL GUARDS (Trade / Diplomacy / Activity / Substation)
    // =========================================================================

    [HarmonyPatch]
    public static class DiplomaticPanelGuardPatches
    {
        [HarmonyTargetMethods]
        public static IEnumerable<MethodBase> TargetMethods()
        {
            var list = new List<MethodBase>();
            var t = AccessTools.TypeByName("DiplomaticMgr");
            if (t == null) return list;

            var names = new HashSet<string> { "ShowTrade", "ShowDiplomacy", "ShowActivity", "ShowElectric" };
            foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (names.Contains(m.Name))
                {
                    list.Add(m);
                }
            }
            return list;
        }

        [HarmonyPrefix]
        public static bool Prefix()
        {
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected &&
                CoopNetManager.Instance.IsClient && !SaveTransferManager.IsWorldLoading)
            {
                UniqueBuildingPatches.DenyClientAction("Only Host can manage Diplomacy & Trade.");
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch]
    public static class ClientSkillTotemAndActiveSkillPatches
    {
        private static void SwapToLocalQueen(out T_Queen? __state)
        {
            __state = null;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            var um = GameMgr.Instance?._T_UnitMgr;
            var local = QueenSyncManager.Instance?.LocalCharacter;
            if (um == null || local == null || um.m_Queen == local) return;
            __state = um.m_Queen;
            um.m_Queen = local;
        }

        private static void RestoreQueen(T_Queen? __state)
        {
            if (__state == null) return;
            var um = GameMgr.Instance?._T_UnitMgr;
            if (um != null)
            {
                um.m_Queen = __state;
            }
        }

        static System.Collections.Generic.IEnumerable<MethodBase> TargetMethods()
        {
            MethodBase? m;
            if ((m = AccessTools.Method(typeof(Building_SkillTotem), nameof(Building_SkillTotem.BuildingSet))) != null) yield return m;
            if ((m = AccessTools.Method(typeof(Building_SkillTotem), nameof(Building_SkillTotem.Building_Update))) != null) yield return m;
            if ((m = AccessTools.Method(typeof(Building_SkillTotem), nameof(Building_SkillTotem.BuildingWorkingStop), new[] { typeof(bool) })) != null) yield return m;
            if ((m = AccessTools.Method(typeof(Building_SkillTotem), nameof(Building_SkillTotem.BuildingDemolition), new[] { typeof(bool) })) != null) yield return m;

            if ((m = AccessTools.Method(typeof(UI_SkillKey), "SkillActivate")) != null) yield return m;
            if ((m = AccessTools.Method(typeof(UI_SkillKey), nameof(UI_SkillKey.SkillUse), new[] { typeof(bool) })) != null) yield return m;
            if ((m = AccessTools.Method(typeof(UI_SkillKey), "SkillEnd")) != null) yield return m;
            if ((m = AccessTools.Method(typeof(UI_SkillKey), nameof(UI_SkillKey.CoolTimeUpdate))) != null) yield return m;
            if ((m = AccessTools.Method(typeof(UI_SkillKey), "Update")) != null) yield return m;

            foreach (var nested in typeof(UI_SkillKey).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (nested.Name.Contains("SkillUseC"))
                {
                    var moveNext = AccessTools.Method(nested, "MoveNext");
                    if (moveNext != null) yield return moveNext;
                }
            }
        }

        [HarmonyPrefix]
        public static void Prefix(out T_Queen? __state)
        {
            SwapToLocalQueen(out __state);
        }

        [HarmonyFinalizer]
        public static void Finalizer(T_Queen? __state)
        {
            RestoreQueen(__state);
        }
    }
}
