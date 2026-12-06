using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using RatopiaCoop.Network;
using RatopiaCoop.Sync;
using UnityEngine;

namespace RatopiaCoop.Patches
{
    [HarmonyPatch]
    public static class SystemPatches
    {
        private static bool _isApplyingNetworkPause;
        private static bool _isApplyingNetworkInvasion;
        private static bool _hasSentPauseState;
        private static bool _lastSentPause;
        private static float _lastSentTimeScale = -1f;

        public static void ResetPauseSyncCache()
        {
            _hasSentPauseState = false;
            _lastSentPause = false;
            _lastSentTimeScale = -1f;
        }

        #region Game Pause & Speed Synchronization
        private static bool ShouldSuppressGameplayPause()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected)
                return false;
            if (SaveTransferManager.IsWorldLoading)
                return false;
            if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "GameScene")
                return false;

            var tileMgr = GameMgr.Instance?._TileMgr;
            if (tileMgr == null || tileMgr.m_MapLoading || tileMgr.m_GameLoading)
                return false;

            if (QueenSyncManager.Instance != null && (QueenSyncManager.Instance.IsBothDown() || QueenSyncManager.Instance.IsDefeated))
                return false;

            return true;
        }

        [HarmonyPatch(typeof(SystemMgr), "SystemPause")]
        [HarmonyPrefix]
        public static bool SystemPause_Prefix(bool pause)
        {
            // Keep Co-op world simulation unpaused when either player opens Build, MiningBox, Research, or Command menus
            if (pause && !_isApplyingNetworkPause && ShouldSuppressGameplayPause())
            {
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(SystemMgr), "SystemPause")]
        [HarmonyPostfix]
        public static void SystemPause_Postfix(bool pause)
        {
            if (_isApplyingNetworkPause) return;
            if (pause && ShouldSuppressGameplayPause()) return;
            if (SaveTransferManager.Instance != null && (SaveTransferManager.Instance.IsSuppressingPauseSync || SaveTransferManager.IsWorldLoading))
                return;

            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsHost)
            {
                float curScale = Time.timeScale;
                if (_hasSentPauseState && _lastSentPause == pause && Mathf.Abs(_lastSentTimeScale - curScale) < 0.01f)
                    return;

                _hasSentPauseState = true;
                _lastSentPause = pause;
                _lastSentTimeScale = curScale;

                NetDataWriter writer = new NetDataWriter();
                writer.Put(pause);
                writer.Put(curScale);
                CoopNetManager.Instance.SendPacket(PacketType.GamePause, writer, DeliveryMethod.ReliableOrdered);
            }
        }

        [HarmonyPatch(typeof(SystemMgr), nameof(SystemMgr.SetTimeScale), new System.Type[] { typeof(float) })]
        [HarmonyPrefix]
        public static bool SetTimeScale_Prefix()
        {
            // Only Host (or network pause replication) controls world time scale in Co-op
            return _isApplyingNetworkPause ||
                   CoopNetManager.Instance == null ||
                   !CoopNetManager.Instance.IsConnected ||
                   !CoopNetManager.Instance.IsClient;
        }

        [HarmonyPatch(typeof(SystemMgr), nameof(SystemMgr.SetTimeScale), new System.Type[] { typeof(float) })]
        [HarmonyPostfix]
        public static void SetTimeScale_Postfix(SystemMgr __instance, float value)
        {
            if (_isApplyingNetworkPause || __instance == null) return;
            if (SaveTransferManager.Instance != null && (SaveTransferManager.Instance.IsSuppressingPauseSync || SaveTransferManager.IsWorldLoading))
                return;

            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsHost)
            {
                bool paused = __instance.IsGamePause();
                float sentScale = paused ? 0f : value;
                if (_hasSentPauseState && _lastSentPause == paused && Mathf.Abs(_lastSentTimeScale - sentScale) < 0.01f)
                    return;

                _hasSentPauseState = true;
                _lastSentPause = paused;
                _lastSentTimeScale = sentScale;

                NetDataWriter writer = new NetDataWriter();
                writer.Put(paused);
                writer.Put(sentScale);
                CoopNetManager.Instance.SendPacket(PacketType.GamePause, writer, DeliveryMethod.ReliableOrdered);
            }
        }

        public static void ApplyNetworkPause(bool pause, float timeScale)
        {
            if (GameMgr.Instance == null || GameMgr.Instance._SysMgr == null) return;
            var sys = GameMgr.Instance._SysMgr;

            if (pause && ShouldSuppressGameplayPause())
            {
                pause = false;
            }

            try
            {
                _isApplyingNetworkPause = true;
                float curScale = Traverse.Create(sys).Field<float>("m_TimeScale").Value;
                if (!pause && timeScale > 0.01f && Mathf.Abs(curScale - timeScale) > 0.01f)
                {
                    sys.SetTimeScale(timeScale);
                }
                if (sys.IsGamePause() != pause)
                {
                    sys.SystemPause(pause);
                }
                if (!pause && timeScale > 0.01f && Mathf.Abs(Time.timeScale - timeScale) > 0.01f)
                {
                    Time.timeScale = timeScale;
                }
                if (!pause && (SaveTransferManager.Instance == null || !SaveTransferManager.Instance.IsTransferring) && !SaveTransferManager.IsWorldLoading)
                {
                    if (Time.timeScale <= 0.01f)
                    {
                        Time.timeScale = curScale > 0.01f ? curScale : 1f;
                    }
                    if (Utility.UI.FadeMgr.IsActivate)
                    {
                        Utility.UI.FadeMgr.Hide();
                    }
                    if (sys.m_WaitFadeUI != null && sys.m_WaitFadeUI.gameObject.activeSelf && !sys.IsExpeditionWait())
                    {
                        sys.m_WaitFadeUI.SetActive(false);
                    }
                    if (sys.m_LoadFade != null && sys.m_LoadFade.gameObject.activeSelf)
                    {
                        sys.m_LoadFade.SetActivate(false);
                    }
                }
            }
            finally
            {
                _isApplyingNetworkPause = false;
            }
        }
        #endregion

        #region Save Protection
        // BUG FIX #2: Block both manual and automatic saves on client
        [HarmonyPatch(typeof(PlayDataMgr), "Save")]
        [HarmonyPrefix]
        public static bool PlayDataMgr_Save_Prefix()
        {
            // Protect client player from overwriting their local campaign saves with host world data
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsClient)
            {
                Plugin.Log.LogWarning("[SystemPatches] Client save attempt blocked. Only Host can save the world.");
                ChatManager.Instance?.AddMessage("SYSTEM", "Saving is disabled while connected. The Host manages world saves.");
                return false; // Block execution
            }
            return true; // Allow host and singleplayer to save
        }
        #endregion

        #region Colony Random Events (Host-Authoritative)
        [HarmonyPatch(typeof(RandomEventMgr), "RandomEventChecker")]
        [HarmonyPrefix]
        public static bool RandomEventChecker_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(RandomEventMgr), "TwentyMinuteCheck")]
        [HarmonyPrefix]
        public static bool TwentyMinuteCheck_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(RandomEventMgr), "CountryRandomEventChecker")]
        [HarmonyPrefix]
        public static bool CountryRandomEventChecker_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }
        #endregion

        #region Invasions (Host-Authoritative & Synchronized Alert)
        [HarmonyPatch(typeof(SystemMgr), "InvasionDayReset")]
        [HarmonyPrefix]
        public static bool InvasionDayReset_Prefix()
        {
            // Only host determines invasion days
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(UI_Invasion), "InvasionActionSet")]
        [HarmonyPrefix]
        public static bool InvasionActionSet_Prefix(int _num, bool _delay, string _str)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;

            // Client: block locally-initiated invasion animations if not triggered from network
            if (CoopNetManager.Instance.IsClient && !_isApplyingNetworkInvasion)
                return false;

            // Host: broadcast invasion alert banner to client
            if (CoopNetManager.Instance.IsHost)
            {
                NetDataWriter writer = new NetDataWriter();
                writer.Put(_num);
                writer.Put(_delay);
                writer.Put(_str ?? string.Empty);
                CoopNetManager.Instance.SendPacket(PacketType.InvasionAlert, writer, DeliveryMethod.ReliableOrdered);
            }

            return true;
        }

        public static void ApplyNetworkInvasion(int num, bool delay, string str)
        {
            if (GameMgr.Instance == null || GameMgr.Instance._InvasionUI == null) return;
            try
            {
                _isApplyingNetworkInvasion = true;
                GameMgr.Instance._InvasionUI.InvasionActionSet(num, delay, str);
            }
            finally
            {
                _isApplyingNetworkInvasion = false;
            }
        }
        #endregion

        #region Prosperity Simulation (Host-Authoritative)
        [HarmonyPatch(typeof(ProsperityUI), "ProsperityUpdate")]
        [HarmonyPrefix]
        public static bool ProsperityUI_ProsperityUpdate_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(ProsperityUI), "ValueUpdate")]
        [HarmonyPrefix]
        public static bool ProsperityUI_ValueUpdate_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(ProsperityUI), "RecordedLedgerSheetData")]
        [HarmonyPrefix]
        public static bool ProsperityUI_RecordedLedgerSheetData_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }
        #endregion

        #region Weather Simulation (Host-Authoritative)
        public static bool IsApplyingRemoteWeather { get; set; }

        [HarmonyPatch(typeof(WeatherMgr), "SeasonState_Update")]
        [HarmonyPrefix]
        public static bool WeatherMgr_SeasonState_Update_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return IsApplyingRemoteWeather || SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(WeatherMgr), "ChangeWeatherState")]
        [HarmonyPrefix]
        public static bool WeatherMgr_ChangeWeatherState_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return IsApplyingRemoteWeather || SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(WeatherMgr), "ChangeWeatherState")]
        [HarmonyPostfix]
        public static void WeatherMgr_ChangeWeatherState_Postfix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;
            if (CoopNetManager.Instance.IsHost && !SaveTransferManager.IsWorldLoading)
            {
                WorldSyncManager.Instance?.NotifyWeatherChanged();
            }
        }

        [HarmonyPatch(typeof(DarkCloud), "DarkCloudOn")]
        [HarmonyPostfix]
        public static void DarkCloud_DarkCloudOn_Postfix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;
            if (CoopNetManager.Instance.IsHost && !SaveTransferManager.IsWorldLoading)
            {
                WorldSyncManager.Instance?.NotifyWeatherChanged();
            }
        }
        #endregion

        #region Citizen & Enemy AI Simulation (Puppet Mode on Client)
        [HarmonyPatch(typeof(T_Citizen), "UpdateFunction")]
        [HarmonyPrefix]
        public static bool T_Citizen_UpdateFunction_Prefix()
        {
            // On client, suppress autonomous citizen AI. Citizens are interpolated via CitizenSyncManager.
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), "Check_AllDesire")]
        [HarmonyPrefix]
        public static bool T_Citizen_Check_AllDesire_Prefix()
        {
            // On client, suppress autonomous citizen desires (eating, fun, sleep, prayer).
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(GameEnemy), "UpdateFunction")]
        [HarmonyPrefix]
        public static bool GameEnemy_UpdateFunction_Prefix()
        {
            // On client, suppress autonomous enemy AI. Enemies are replicated via CitizenSyncManager.
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }
        #endregion

        #region Citizen Needs Decay (Host-Authoritative)
        [HarmonyPatch(typeof(T_Citizen), "HungerUpdate")]
        [HarmonyPrefix]
        public static bool T_Citizen_HungerUpdate_Prefix(float value)
        {
            // On client, prevent local hunger starvation decay; host dictates health and statuses.
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient && value < 0f) return false;
            return true;
        }

        [HarmonyPatch(typeof(GameUnit), "FatigueUpate")]
        [HarmonyPrefix]
        public static bool GameUnit_FatigueUpate_Prefix(GameUnit __instance, float value)
        {
            // On client, prevent local fatigue exhaustion decay on citizens.
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient && __instance is T_Citizen && value < 0f) return false;
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.HappyCheck))]
        [HarmonyPrefix]
        public static bool T_Citizen_HappyCheck_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.DevilTemptationSetting))]
        [HarmonyPrefix]
        public static bool T_Citizen_DevilTemptationSetting_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.RebellionSignSetting))]
        [HarmonyPrefix]
        public static bool T_Citizen_RebellionSignSetting_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance.IsClient)
            {
                return RatopiaUnitBrain.Puppeteer.BrainPuppeteer.IsApplyingRemoteRebellion;
            }
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.RebellionSetting), new System.Type[] { typeof(bool) })]
        [HarmonyPrefix]
        public static bool T_Citizen_RebellionSetting_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance.IsClient)
            {
                return RatopiaUnitBrain.Puppeteer.BrainPuppeteer.IsApplyingRemoteRebellion;
            }
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.DeathCheck), new System.Type[] { typeof(int) })]
        [HarmonyPrefix]
        public static bool T_Citizen_DeathCheck_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || SaveTransferManager.IsWorldLoading) return true;
            if (CoopNetManager.Instance.IsClient)
            {
                return RatopiaUnitBrain.Puppeteer.BrainPuppeteer.IsApplyingRemoteDeath;
            }
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.DeathCheck), new System.Type[] { typeof(int) })]
        [HarmonyPostfix]
        public static void T_Citizen_DeathCheck_Postfix(T_Citizen __instance, int _key)
        {
            if (__instance == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (__instance.m_ID == 777 || __instance.m_ID == 778) return;

            CitizenSyncManager.Instance?.SendUnitDeathEvent(__instance, _key);
        }

        [HarmonyPatch(typeof(T_UnitMgr), nameof(T_UnitMgr.MakeCitizen), new System.Type[] { typeof(Vector2) })]
        [HarmonyPostfix]
        public static void T_UnitMgr_MakeCitizen_Postfix(T_Citizen __result)
        {
            if (__result == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            CitizenSyncManager.Instance?.SendCitizenIdentity(__result);
        }

        [HarmonyPatch(typeof(T_UnitMgr), nameof(T_UnitMgr.MakeCitizenByChild), new System.Type[] { typeof(Vector2), typeof(CCMake_Info), typeof(int) })]
        [HarmonyPostfix]
        public static void T_UnitMgr_MakeCitizenByChild_Postfix(T_Citizen __result)
        {
            if (__result == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            CitizenSyncManager.Instance?.SendCitizenIdentity(__result);
        }
        #endregion

        #region Immigration, Citizen Caves & Host-Authoritative Spawners
        private static bool IsCitizenEntranceBuilding(Building? building)
        {
            return building != null && building.m_Info != null &&
                   (building.m_Info.Name == BuildingName.CitizenCave ||
                    building.m_Info.Ability == BuildAbility.CitizenCave ||
                    building.m_Info.Name == BuildingName.Almshouse ||
                    building.m_Info.Ability == BuildAbility.Almshouse);
        }

        [HarmonyPatch(typeof(Building_CitizenCave), "MakeCitzenDirect")]
        [HarmonyPrefix]
        public static bool Building_CitizenCave_MakeCitzenDirect_Prefix()
        {
            // Immigration animations/generation run authoritatively on the host
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(BuildMid_QueenSlot), nameof(BuildMid_QueenSlot.InfoUpdate))]
        [HarmonyPostfix]
        public static void BuildMid_QueenSlot_InfoUpdate_Postfix(BuildMid_QueenSlot __instance)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (__instance == null) return;

            try
            {
                var trav = Traverse.Create(__instance);
                var building = trav.Field<Building>("m_Building").Value;
                if (!IsCitizenEntranceBuilding(building)) return;

                var txt = trav.Field<TMPro.TextMeshProUGUI>("Txt_Script").Value;
                if (txt != null && !txt.text.Contains("[Host Only]"))
                {
                    txt.text = $"{txt.text} [Host Only]";
                }
            }
            catch { }
        }

        [HarmonyPatch(typeof(BuildMid_QueenSlot), nameof(BuildMid_QueenSlot.SlotAction), new System.Type[] { typeof(Building), typeof(BuildMidUI) })]
        [HarmonyPrefix]
        public static bool BuildMid_QueenSlot_SlotAction_Prefix(Building _building, ref int __result)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return true;
            if (!IsCitizenEntranceBuilding(_building)) return true;

            try
            {
                CasselGames.Audio.AudioController.PlayUIOneShot("SFX_UI_Cancel");
                GameMgr.Instance?._CenterAlarmUI?.CenterAlarmCustomSet("Only Host can use the City Entrance.", Color.red);
            }
            catch { }

            __result = 2; // Keep BuildMidUI open without disabling it
            return false;
        }

        [HarmonyPatch(typeof(CitizenCaveUI), nameof(CitizenCaveUI.OpenCCUI), new System.Type[] { typeof(bool) })]
        [HarmonyPrefix]
        public static bool CitizenCaveUI_OpenCCUI_Prefix(bool _isquest)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return true;

            // Allow Diplomatic Mail (_isquest) and Dungeon Reward (IsSpaceOut), block City Entrance / Almshouse recruitment
            if (!_isquest && (PlayDataMgr.Instance == null || !PlayDataMgr.Instance.IsSpaceOut))
            {
                try
                {
                    CasselGames.Audio.AudioController.PlayUIOneShot("SFX_UI_Cancel");
                    GameMgr.Instance?._CenterAlarmUI?.CenterAlarmCustomSet("Only Host can use the City Entrance.", Color.red);
                }
                catch { }
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(CitizenCaveUI), nameof(CitizenCaveUI.MakeCitizenList))]
        [HarmonyPrefix]
        public static bool CitizenCaveUI_MakeCitizenList_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(CitizenCaveUI), nameof(CitizenCaveUI.RecruitBtn))]
        [HarmonyPrefix]
        public static bool CitizenCaveUI_RecruitBtn_Prefix(CitizenCaveUI __instance)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return true;
            if (PlayDataMgr.Instance != null && PlayDataMgr.Instance.IsSpaceOut) return true;

            if (__instance != null && __instance.Obj_Main != null && __instance.Obj_Main.activeSelf)
            {
                __instance.Off_CCUI();
            }
            return false;
        }

        [HarmonyPatch(typeof(CitizenCaveUI), "Refuse_Citizen")]
        [HarmonyPrefix]
        public static bool CitizenCaveUI_Refuse_Citizen_Prefix(CitizenCaveUI __instance)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return true;

            if (__instance != null && __instance.Obj_Main != null && __instance.Obj_Main.activeSelf)
            {
                __instance.Off_CCUI();
            }
            return false;
        }

        [HarmonyPatch(typeof(T_UnitMgr), nameof(T_UnitMgr.MakeCtiizen_ByCC), new System.Type[] { typeof(Vector2), typeof(float), typeof(CC_Group) })]
        [HarmonyPrefix]
        public static bool TUnitMgr_MakeCtiizen_ByCC_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return CitizenSyncManager.IsApplyingRemoteSpawn || SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(T_Citizen), nameof(T_Citizen.MakeCtizen_ByCC), new System.Type[] { typeof(Vector2), typeof(CCMake_Info) })]
        [HarmonyPrefix]
        public static bool TCitizen_MakeCtizen_ByCC_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return CitizenSyncManager.IsApplyingRemoteSpawn || SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(AnimalMgr), nameof(AnimalMgr.MakeAnimal))]
        [HarmonyPrefix]
        public static bool AnimalMgr_MakeAnimal_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return CitizenSyncManager.IsApplyingRemoteSpawn || SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(T_UnitMgr), nameof(T_UnitMgr.MakeEnemy))]
        [HarmonyPrefix]
        public static bool TUnitMgr_MakeEnemy_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return CitizenSyncManager.IsApplyingRemoteSpawn || SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(T_UnitMgr), nameof(T_UnitMgr.MakeInvasionEnemy))]
        [HarmonyPrefix]
        public static bool TUnitMgr_MakeInvasionEnemy_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return CitizenSyncManager.IsApplyingRemoteSpawn || SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(T_UnitMgr), nameof(T_UnitMgr.MakeEliteEnemy))]
        [HarmonyPrefix]
        public static bool TUnitMgr_MakeEliteEnemy_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return CitizenSyncManager.IsApplyingRemoteSpawn || SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(T_UnitMgr), nameof(T_UnitMgr.MakeCitizen))]
        [HarmonyPrefix]
        public static bool TUnitMgr_MakeCitizen_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return CitizenSyncManager.IsApplyingRemoteSpawn || SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(T_UnitMgr), nameof(T_UnitMgr.MakeSkullRat))]
        [HarmonyPrefix]
        public static bool TUnitMgr_MakeSkullRat_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return CitizenSyncManager.IsApplyingRemoteSpawn || SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(EnvironmentMgr), nameof(EnvironmentMgr.MakeEnemyBirthSpot))]
        [HarmonyPrefix]
        public static bool EnvironmentMgr_MakeEnemyBirthSpot_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(EnvironmentMgr), nameof(EnvironmentMgr.PurifyingPlantCheck))]
        [HarmonyPrefix]
        public static bool EnvironmentMgr_PurifyingPlantCheck_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return SaveTransferManager.IsWorldLoading;
            return true;
        }

        [HarmonyPatch(typeof(WorldObject), nameof(WorldObject.DayUpdate))]
        [HarmonyPrefix]
        public static bool WorldObject_DayUpdate_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }

        [HarmonyPatch(typeof(JewelTreePlant), nameof(JewelTreePlant.DayUpdate))]
        [HarmonyPrefix]
        public static bool JewelTreePlant_DayUpdate_Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return true;
            if (CoopNetManager.Instance.IsClient) return false;
            return true;
        }
        #endregion

        #region Nested Sub-UI Pause Fix (Prevents Gray Screen Freeze on Close)
        private static readonly FieldInfo? _batchUiIsPauseField = AccessTools.Field(typeof(BatchUI), "IsPause");
        private static readonly FieldInfo? _milBatchUiIsPauseField = AccessTools.Field(typeof(MilitaryBatchUI), "IsPause");
        private static readonly FieldInfo? _milBatchUiMidField = AccessTools.Field(typeof(MilitaryBatchUI), "m_BuildMidUI");
        private static readonly FieldInfo? _invRewardUiIsPauseField = AccessTools.Field(typeof(InvasionRewardUI), "IsPause");
        private static readonly FieldInfo? _invRewardUiMidField = AccessTools.Field(typeof(InvasionRewardUI), "m_BuildMidUI");

        private static void EnsureNestedUiPauseFlag(object? uiInstance, FieldInfo? isPauseField, BuildMidUI? midUi)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;
            if (uiInstance == null || isPauseField == null) return;
            if (midUi != null && midUi.Obj_Main != null && midUi.Obj_Main.activeInHierarchy)
            {
                isPauseField.SetValue(uiInstance, true);
            }
        }

        [HarmonyPatch(typeof(BatchUI), nameof(BatchUI.SetGroupConditionUI))]
        [HarmonyPostfix]
        public static void BatchUI_SetGroupConditionUI_Postfix(BatchUI __instance)
        {
            EnsureNestedUiPauseFlag(__instance, _batchUiIsPauseField, __instance?.m_BuildMidUI);
        }

        [HarmonyPatch(typeof(BatchUI), nameof(BatchUI.SetGardenChoiceUI))]
        [HarmonyPostfix]
        public static void BatchUI_SetGardenChoiceUI_Postfix(BatchUI __instance)
        {
            EnsureNestedUiPauseFlag(__instance, _batchUiIsPauseField, __instance?.m_BuildMidUI);
        }

        [HarmonyPatch(typeof(BatchUI), nameof(BatchUI.SetResChoiceUI))]
        [HarmonyPostfix]
        public static void BatchUI_SetResChoiceUI_Postfix(BatchUI __instance)
        {
            EnsureNestedUiPauseFlag(__instance, _batchUiIsPauseField, __instance?.m_BuildMidUI);
        }

        [HarmonyPatch(typeof(BatchUI), nameof(BatchUI.SetBatchUI))]
        [HarmonyPostfix]
        public static void BatchUI_SetBatchUI_Postfix(BatchUI __instance)
        {
            EnsureNestedUiPauseFlag(__instance, _batchUiIsPauseField, __instance?.m_BuildMidUI);
        }

        [HarmonyPatch(typeof(BatchUI), nameof(BatchUI.BatchUI_Off))]
        [HarmonyPrefix]
        public static bool BatchUI_BatchUI_Off_Prefix(BatchUI __instance)
        {
            if (__instance == null || CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected)
                return true;

            bool isNested = __instance.m_BuildMidUI != null &&
                            __instance.m_BuildMidUI.Obj_Main != null &&
                            __instance.m_BuildMidUI.Obj_Main.activeInHierarchy;

            if (isNested)
            {
                // Vanilla BatchUI_Off crashes with NRE on m_BuildInfoUI.Interaction(false) when IsPause == false
                // because it nulls m_BuildInfoUI just before the !IsPause branch. Force nested IsPause = true.
                _batchUiIsPauseField?.SetValue(__instance, true);
                return true;
            }

            if (__instance.m_BuildMidUI == null)
            {
                __instance.m_StoreAddressTip?.gameObject.SetActive(false);
                __instance.m_NeedMatToolTip?.gameObject.SetActive(false);
                __instance.m_SellToolTip?.gameObject.SetActive(false);
                __instance.m_ResToolTip?.gameObject.SetActive(false);
                __instance.m_RightPage_Char?.gameObject.SetActive(false);
                __instance.m_BuildInfoUI?.Interaction(false);
                __instance.m_BuildInfoUI = null;
                __instance.enabled = false;
                __instance.Obj?.SetActive(false);
                GameMgr.Instance?._SysMgr?.Obj_UI_BottomRight?.SetActive(true);
                GameMgr.Instance?._NpcAlarmUI?.gameObject.SetActive(true);
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(MilitaryBatchUI), nameof(MilitaryBatchUI.SetMilChoiceUI))]
        [HarmonyPostfix]
        public static void MilitaryBatchUI_SetMilChoiceUI_Postfix(MilitaryBatchUI __instance)
        {
            var midUi = _milBatchUiMidField?.GetValue(__instance) as BuildMidUI;
            EnsureNestedUiPauseFlag(__instance, _milBatchUiIsPauseField, midUi);
        }

        [HarmonyPatch(typeof(InvasionRewardUI), nameof(InvasionRewardUI.SetInvasionRewardUI))]
        [HarmonyPostfix]
        public static void InvasionRewardUI_SetInvasionRewardUI_Postfix(InvasionRewardUI __instance)
        {
            var midUi = _invRewardUiMidField?.GetValue(__instance) as BuildMidUI;
            EnsureNestedUiPauseFlag(__instance, _invRewardUiIsPauseField, midUi);
        }
        #endregion
    }

    [HarmonyPatch]
    public static class SystemMgr_DayChange_Safety_Patch
    {
        [HarmonyTargetMethods]
        public static System.Collections.Generic.IEnumerable<MethodBase> TargetMethods()
        {
            var m = AccessTools.Method(typeof(SystemMgr), "ProcessDayChange")
                 ?? AccessTools.Method(typeof(SystemMgr), "Update");
            if (m != null) yield return m;
        }

        [HarmonyPrefix]
        public static void Prefix()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;
            var list = GameMgr.Instance?._AnimalMgr?.List_Animal;
            if (list == null) return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var a = list[i];
                if (a == null || a.m_Info == null)
                {
                    list.RemoveAt(i);
                }
            }
        }

        [HarmonyFinalizer]
        public static System.Exception? Finalizer(System.Exception? __exception, MethodBase __originalMethod)
        {
            if (__exception != null && __originalMethod != null && __originalMethod.Name == "ProcessDayChange" &&
                CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected)
            {
                Plugin.Log.LogWarning($"[SystemPatches] Suppressed ProcessDayChange exception in Co-op: {__exception.Message}");
                return null;
            }
            return __exception;
        }
    }
}
