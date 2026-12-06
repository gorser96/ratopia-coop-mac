using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using CasselGames.Audio;
using HarmonyLib;
using I2.Loc;
using LiteNetLib;
using LiteNetLib.Utils;
using RatopiaCoop.Network;
using RatopiaCoop.Patches;
using UnityEngine;

namespace RatopiaCoop.Sync
{
    public class EconomySyncManager : MonoBehaviour
    {
        public static EconomySyncManager Instance { get; private set; } = null!;

        private float _syncInterval = 1.0f; // 1 Hz
        private float _lastSyncTime;
        private float _lastMetaSyncCheckTime;
        private int _lastResearchQueueSig = int.MinValue;
        private int _lastProsRewardSig = int.MinValue;
        private int _lastPolicyHash = int.MinValue;
        private MEC.CoroutineHandle _clientProsCelebrationCor;

        public static bool IsApplyingRemotePolicy { get; private set; }

        private void Awake()
        {
            if (Instance == null)
            {
                Instance = this;
                DontDestroyOnLoad(gameObject);
            }
            else if (Instance != this)
            {
                Destroy(this);
            }
        }

        private void Start()
        {
            if (CoopNetManager.Instance != null)
            {
                CoopNetManager.Instance.OnPacketReceivedEvent += HandlePacket;
            }
        }

        private void Update()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected)
            {
                _lastResearchQueueSig = int.MinValue;
                _lastProsRewardSig = int.MinValue;
                _lastPolicyHash = int.MinValue;
                return;
            }

            // Host broadcasts kingdom economy, active research queues, prosperity rewards & policies to client
            if (CoopNetManager.Instance.IsHost)
            {
                if (Time.time - _lastSyncTime >= _syncInterval)
                {
                    _lastSyncTime = Time.time;
                    SendEconomySync();
                }

                if (Time.time - _lastMetaSyncCheckTime >= 0.4f)
                {
                    _lastMetaSyncCheckTime = Time.time;
                    CheckAndSendResearchQueueSync();
                    CheckAndSendProsRewardSync();
                    CheckAndSendPolicySync();
                }
            }
        }

        private void SendEconomySync()
        {
            if (GameMgr.Instance == null || GameMgr.Instance._EcoMgr == null) return;

            var eco = GameMgr.Instance._EcoMgr;
            NetDataWriter writer = new NetDataWriter();
            writer.Put(eco.m_Gold);
            writer.Put(eco.m_BoneMedal);

            int prosLevel = 1;
            float prosValue = 0f;
            if (GameMgr.Instance._ProsperityUI != null)
            {
                prosLevel = GameMgr.Instance._ProsperityUI.m_Level;
                prosValue = GameMgr.Instance._ProsperityUI.m_Value;
            }
            writer.Put(prosLevel);
            writer.Put(prosValue);

            int rp = 0;
            if (GameMgr.Instance._ResearchUI != null)
            {
                rp = GameMgr.Instance._ResearchUI.m_Point;
            }
            writer.Put(rp);

            CoopNetManager.Instance.SendPacket(PacketType.EconomySync, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandlePacket(PacketType type, NetDataReader reader)
        {
            if (type == PacketType.EconomySync && CoopNetManager.Instance.IsClient)
            {
                if (GameMgr.Instance == null || GameMgr.Instance._EcoMgr == null) return;

                try
                {
                    float gold = reader.GetFloat();
                    int boneMedal = reader.GetInt();
                    int prosLevel = reader.GetInt();
                    float prosValue = reader.GetFloat();
                    int rp = reader.GetInt();

                    var eco = GameMgr.Instance._EcoMgr;
                    eco.Country_SetGold(gold);
                    int prevBoneMedal = eco.m_BoneMedal;
                    eco.m_BoneMedal = boneMedal;
                    if (eco.m_BoneMedalUI != null)
                    {
                        if (boneMedal > prevBoneMedal)
                        {
                            eco.m_BoneMedalUI.TxtUpdate();
                        }
                        else if (boneMedal < prevBoneMedal && eco.m_BoneMedalUI.Txt_Num != null)
                        {
                            eco.m_BoneMedalUI.Txt_Num.text = Utility.Data.DigitsCalculator.GetDigitsCalculate(boneMedal, 6);
                        }
                    }

                    var prosUI = GameMgr.Instance._ProsperityUI;
                    if (prosUI != null && GameMgr.Instance._DB_Mgr != null)
                    {
                        if (prosUI.m_Level != prosLevel)
                        {
                            int prevLevel = prosUI.m_Level;
                            prosUI.m_Level = prosLevel;
                            prosUI.m_CurPros = GameMgr.Instance._DB_Mgr.List_ProsperityDB?.Find(x => x.Level == prosLevel);
                            Traverse.Create(prosUI).Method("TxtUpdate").GetValue();
                            GameMgr.Instance._EcoMgr?.m_CitizenUI?.CitizenTxtUpdate();
                            if (prosLevel > prevLevel)
                            {
                                UnlockProsperityBuildingsUpTo(prosLevel);
                                QueenSyncManager.Instance?.GrantPlayer2ProsperityPoints(prosLevel);
                                if (!SaveTransferManager.IsWorldLoading && prevLevel >= 1)
                                {
                                    TriggerClientProsperityCelebration(prosLevel);
                                }
                            }
                        }
                        prosUI.m_Value = prosValue;
                        Traverse.Create(prosUI).Method("GaugeUpdate").GetValue();
                        GameMgr.Instance.DiplomaticMgr?.SetHometownProsperityValue((int)prosValue);
                    }

                    if (GameMgr.Instance._ResearchUI != null)
                    {
                        GameMgr.Instance._ResearchUI.m_Point = rp;
                        GameMgr.Instance._ResearchUI.IconTxtUpdate();
                    }
                }
                catch (System.Exception ex)
                {
                    Plugin.Log.LogError($"[EconomySyncManager] Error handling EconomySync: {ex}");
                }
            }
            else if (type == PacketType.ResearchUnlock)
            {
                if (reader.AvailableBytes >= 4)
                {
                    int techIndex = reader.GetInt();
                    int category = reader.AvailableBytes >= 4 ? reader.GetInt() : -1;
                    int techName1 = reader.AvailableBytes >= 4 ? reader.GetInt() : -1;
                    ResearchPatches.ApplyRemoteResearch(techIndex, category, techName1);
                }
            }
            else if (type == PacketType.ResearchQueueSync && CoopNetManager.Instance.IsClient)
            {
                HandleResearchQueueSync(reader);
            }
            else if (type == PacketType.ProsRewardSync && CoopNetManager.Instance.IsClient)
            {
                HandleProsRewardSync(reader);
            }
            else if (type == PacketType.PolicySync && CoopNetManager.Instance.IsClient)
            {
                HandlePolicySync(reader);
            }
            else if (type == PacketType.RequestTaxCollect && CoopNetManager.Instance.IsHost)
            {
                HandleTaxCollectRequest(reader);
            }
        }

        public void ForceSyncPolicies()
        {
            _lastPolicyHash = int.MinValue;
            CheckAndSendPolicySync();
        }

        public void SendRequestTaxCollect(int citizenId, bool effect)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            NetDataWriter writer = new NetDataWriter();
            writer.Put(citizenId);
            writer.Put(effect);
            CoopNetManager.Instance.SendPacket(PacketType.RequestTaxCollect, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandleTaxCollectRequest(NetDataReader reader)
        {
            if (SaveTransferManager.IsWorldLoading || reader.AvailableBytes < 5) return;
            int citizenId = reader.GetInt();
            bool effect = reader.GetBool();

            var citizen = GameMgr.Instance?._T_UnitMgr?.FindCitizen(citizenId);
            var policy = GameMgr.Instance?._PolicyUI;
            if (citizen != null && policy != null && citizen.List_Tax != null && citizen.List_Tax.Count > 0)
            {
                policy.TaxExecution(citizen, effect);
            }
        }

        private void CheckAndSendPolicySync()
        {
            if (SaveTransferManager.IsWorldLoading) return;
            var p = GameMgr.Instance?._PolicyUI;
            if (p == null) return;

            int hash = ComputePolicyHash(p);
            if (hash == _lastPolicyHash) return;
            _lastPolicyHash = hash;

            try
            {
                var data = new Policy_Data(p);
                byte[] payload;
                using (var ms = new MemoryStream())
                {
                    new BinaryFormatter().Serialize(ms, data);
                    payload = ms.ToArray();
                }

                NetDataWriter writer = new NetDataWriter();
                writer.PutBytesWithLength(payload);
                CoopNetManager.Instance.SendPacket(PacketType.PolicySync, writer, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[EconomySyncManager] Failed to serialize Policy_Data: {ex.Message}");
            }
        }

        private static int ComputePolicyHash(PolicyUI p)
        {
            unchecked
            {
                int h = 19 + p.m_TaxMakeNum * 7;
                if (p.List_TaxPresetDB != null)
                {
                    h = h * 31 + p.List_TaxPresetDB.Count;
                    for (int i = 0; i < p.List_TaxPresetDB.Count; i++)
                    {
                        var t = p.List_TaxPresetDB[i];
                        if (t == null) continue;
                        h = h * 31 + (t.Id?.GetHashCode() ?? 0);
                        h = h * 31 + (t.Name?.GetHashCode() ?? 0);
                        h = h * 31 + (int)t.TC_State;
                        h = h * 31 + t.Charge_FixValue + t.Charge_PropertyPer * 13 + t.Charge_IncomePer * 29;
                    }
                }
                if (p.m_ComPannel?.List_PresetDB != null)
                {
                    var list = p.m_ComPannel.List_PresetDB;
                    h = h * 31 + list.Count;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var c = list[i];
                        if (c == null) continue;
                        h = h * 31 + (c.ID?.GetHashCode() ?? 0) + (int)c.TC_State * 7 + (c.Name?.GetHashCode() ?? 0);
                    }
                }
                if (p.m_WelPannel?.List_PresetDB != null)
                {
                    var list = p.m_WelPannel.List_PresetDB;
                    h = h * 31 + list.Count;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var w = list[i];
                        if (w == null) continue;
                        h = h * 31 + (w.ID?.GetHashCode() ?? 0) + (int)w.TC_State * 11 + (w.Name?.GetHashCode() ?? 0);
                    }
                }
                if (p.m_LaborPannel?.List_PresetDB != null)
                {
                    var list = p.m_LaborPannel.List_PresetDB;
                    h = h * 31 + list.Count;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var l = list[i];
                        if (l == null) continue;
                        h = h * 31 + (l.ID?.GetHashCode() ?? 0) + (int)l.TC_State * 13 + (l.Name?.GetHashCode() ?? 0);
                    }
                }
                return h;
            }
        }

        private void HandlePolicySync(NetDataReader reader)
        {
            var p = GameMgr.Instance?._PolicyUI;
            if (p == null || reader.AvailableBytes < 4) return;

            try
            {
                byte[] payload = reader.GetBytesWithLength();
                if (payload == null || payload.Length == 0) return;

                Policy_Data? data;
                using (var ms = new MemoryStream(payload))
                {
                    data = new BinaryFormatter().Deserialize(ms) as Policy_Data;
                }
                if (data == null) return;

                IsApplyingRemotePolicy = true;
                for (int i = p.List_TaxPresetDB.Count - 1; i >= 0; i--)
                    p.TaxRaw_RemoveBtn(p.List_TaxPresetDB[i]);
                if (p.m_ComPannel != null)
                {
                    for (int i = p.m_ComPannel.List_PresetDB.Count - 1; i >= 0; i--)
                        p.m_ComPannel.ComLaw_RemoveBtn(p.m_ComPannel.List_PresetDB[i]);
                }
                if (p.m_WelPannel != null)
                {
                    for (int i = p.m_WelPannel.List_PresetDB.Count - 1; i >= 0; i--)
                        p.m_WelPannel.WelLaw_RemoveBtn(p.m_WelPannel.List_PresetDB[i]);
                }
                if (p.m_LaborPannel != null)
                {
                    for (int i = p.m_LaborPannel.List_PresetDB.Count - 1; i >= 0; i--)
                        p.m_LaborPannel.LaborLaw_RemoveBtn(p.m_LaborPannel.List_PresetDB[i]);
                }

                p.LoadSetting(data);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[EconomySyncManager] Failed to apply PolicySync: {ex.Message}");
            }
            finally
            {
                IsApplyingRemotePolicy = false;
            }
        }

        public void ForceSyncResearchQueues()
        {
            _lastResearchQueueSig = int.MinValue;
            CheckAndSendResearchQueueSync();
        }

        public void ForceSyncProsRewards()
        {
            _lastProsRewardSig = int.MinValue;
            CheckAndSendProsRewardSync();
        }

        private void CheckAndSendResearchQueueSync()
        {
            if (SaveTransferManager.IsWorldLoading || GameMgr.Instance?._ResearchUI == null) return;
            var res = GameMgr.Instance._ResearchUI;
            int sig = ComputeQueueSignature(res.List_UpgradeNode) * 397 ^
                      ComputeQueueSignature(res.List_UpgradeNodeByScience) * 17 ^
                      ComputeQueueSignature(res.List_UpgradeNodeByMagician);
            if (sig == _lastResearchQueueSig) return;
            _lastResearchQueueSig = sig;

            NetDataWriter writer = new NetDataWriter();
            WriteUpgradeQueue(writer, res.List_UpgradeNode);
            WriteUpgradeQueue(writer, res.List_UpgradeNodeByScience);
            WriteUpgradeQueue(writer, res.List_UpgradeNodeByMagician);
            CoopNetManager.Instance.SendPacket(PacketType.ResearchQueueSync, writer, DeliveryMethod.ReliableOrdered);
        }

        private static int ComputeQueueSignature(List<UpgradeNode>? list)
        {
            if (list == null) return 0;
            unchecked
            {
                int hash = list.Count + 1;
                for (int i = 0; i < list.Count; i++)
                {
                    var n = list[i];
                    if (n == null) continue;
                    hash = hash * 31 + n.m_Category;
                    hash = hash * 31 + n.m_Index;
                    hash = hash * 31 + n.Tech_Value1;
                    hash = hash * 31 + n.m_StartTime;
                    hash = hash * 31 + n.m_FixMinute;
                    hash = hash * 31 + n.m_FixMinute2;
                }
                return hash;
            }
        }

        private static void WriteUpgradeQueue(NetDataWriter writer, List<UpgradeNode>? list)
        {
            int count = list != null ? Mathf.Min(list.Count, 255) : 0;
            writer.Put((byte)count);
            for (int i = 0; i < count; i++)
            {
                var n = list![i];
                writer.Put(n.m_Category);
                writer.Put(n.m_Index);
                writer.Put(n.Tech_Value1);
                writer.Put(n.m_FixMinute);
                writer.Put(n.m_FixMinute2);
                writer.Put(n.m_StartTime);
                writer.Put(n.T_Name ?? string.Empty);
            }
        }

        private void HandleResearchQueueSync(NetDataReader reader)
        {
            if (GameMgr.Instance?._ResearchUI == null) return;
            try
            {
                var res = GameMgr.Instance._ResearchUI;
                ReadUpgradeQueue(reader, res.List_UpgradeNode);
                ReadUpgradeQueue(reader, res.List_UpgradeNodeByScience);
                ReadUpgradeQueue(reader, res.List_UpgradeNodeByMagician);

                res.m_ResearchingGroup?.ResearchingGroupSet();
                res.LineUpdate();
                res.NodeUpdate();

                var fix = GameMgr.Instance._FixAlarmUI;
                if (fix != null)
                {
                    fix.SlotUpdate(F_AlarmState.Research_Running);
                    fix.SlotUpdate(F_AlarmState.Research_Running2);
                    fix.SlotUpdate(F_AlarmState.Research_Running3);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[EconomySyncManager] Error handling ResearchQueueSync: {ex}");
            }
        }

        private static void ReadUpgradeQueue(NetDataReader reader, List<UpgradeNode>? target)
        {
            if (target == null || reader.AvailableBytes < 1) return;
            int count = reader.GetByte();
            target.Clear();
            for (int i = 0; i < count; i++)
            {
                if (reader.AvailableBytes < 24) break;
                int cat = reader.GetInt();
                int idx = reader.GetInt();
                int val1 = reader.GetInt();
                int fix1 = reader.GetInt();
                int fix2 = reader.GetInt();
                int start = reader.GetInt();
                string tName = reader.GetString();

                var node = (UpgradeNode)FormatterServices.GetUninitializedObject(typeof(UpgradeNode));
                node.m_Category = cat;
                node.m_Index = idx;
                node.Tech_Value1 = val1;
                node.m_FixMinute = fix1;
                node.m_FixMinute2 = fix2;
                node.m_StartTime = start;
                node.T_Name = tName;
                target.Add(node);
            }
        }

        private void CheckAndSendProsRewardSync()
        {
            if (SaveTransferManager.IsWorldLoading) return;
            var res = GameMgr.Instance?._ResearchUI;
            var sys = GameMgr.Instance?._SysMgr;
            if (res == null || sys == null) return;

            int sig = 17;
            var specials = res.List_SpecialUnlockIndex;
            if (specials != null)
            {
                sig = sig * 31 + specials.Count;
                for (int i = 0; i < specials.Count; i++) sig = sig * 31 + specials[i];
            }
            var rewards = sys.List_ProsReward;
            if (rewards != null)
            {
                sig = sig * 31 + rewards.Count;
                for (int i = 0; i < rewards.Count; i++) sig = sig * 31 + rewards[i].RewardIndex;
            }
            if (sig == _lastProsRewardSig) return;
            _lastProsRewardSig = sig;

            NetDataWriter writer = new NetDataWriter();
            int specialCount = specials != null ? specials.Count : 0;
            writer.Put(specialCount);
            for (int i = 0; i < specialCount; i++) writer.Put(specials![i]);

            int rewardCount = rewards != null ? rewards.Count : 0;
            writer.Put(rewardCount);
            for (int i = 0; i < rewardCount; i++)
            {
                writer.Put(rewards![i].RewardIndex);
                writer.Put(rewards[i].RefIndex);
            }
            CoopNetManager.Instance.SendPacket(PacketType.ProsRewardSync, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandleProsRewardSync(NetDataReader reader)
        {
            try
            {
                var db = GameMgr.Instance?._DB_Mgr;
                var sys = GameMgr.Instance?._SysMgr;
                var res = GameMgr.Instance?._ResearchUI;
                if (db == null || sys == null || res == null || reader.AvailableBytes < 4) return;

                bool changedUnlock = false;
                int specialCount = reader.GetInt();
                for (int i = 0; i < specialCount; i++)
                {
                    if (reader.AvailableBytes < 4) break;
                    int bldIdx = reader.GetInt();
                    if (!res.List_SpecialUnlockIndex.Contains(bldIdx))
                    {
                        db.UnlockSpecialBuilding(bldIdx);
                        changedUnlock = true;
                    }
                }

                if (reader.AvailableBytes >= 4)
                {
                    int rewardCount = reader.GetInt();
                    var rewardUI = GameMgr.Instance?._ProsUI?.m_RewardUI;
                    for (int i = 0; i < rewardCount; i++)
                    {
                        if (reader.AvailableBytes < 8) break;
                        int rIdx = reader.GetInt();
                        int rRef = reader.GetInt();
                        bool already = sys.List_ProsReward.Exists(x => x.RewardIndex == rIdx && x.RefIndex == rRef);
                        if (!already)
                        {
                            sys.List_ProsReward.Add(new ProsRewardRef(rIdx, 0, rRef));
                            var info = db.m_ProsRewardDB?._list?.Find(x => x.Index == rIdx);
                            if (info != null)
                            {
                                if (info.List_Blueprint != null)
                                {
                                    for (int j = 0; j < info.List_Blueprint.Count; j++)
                                    {
                                        var bInfo = db.FindBuilding(info.List_Blueprint[j]);
                                        if (bInfo != null && !db.HaveBlueprint(bInfo.Index))
                                        {
                                            if (bInfo.Enable == 3)
                                                db.UnlockSpecialBuilding(bInfo.Index);
                                            else if (!db.Unlock_Building(bInfo.Index))
                                                db.UnlockSpecialBuilding(bInfo.Index);
                                            changedUnlock = true;
                                        }
                                    }
                                }
                                if (rewardUI != null)
                                {
                                    rewardUI.ApplyRewardInfo(info, _loading: true);
                                    if (info.List_CitizenBuff != null && info.List_CitizenBuff.Count != 0 && GameMgr.Instance?._T_UnitMgr?.List_Citizen != null)
                                    {
                                        foreach (var cit in GameMgr.Instance._T_UnitMgr.List_Citizen)
                                        {
                                            if (cit != null)
                                            {
                                                rewardUI.CitizenBuffApply(cit, info.List_CitizenBuff, info.List_CitizenValue);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                if (changedUnlock)
                {
                    GameMgr.Instance?._ConstructUI?.m_BuildUI?.ResearchInit();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[EconomySyncManager] Error handling ProsRewardSync: {ex}");
            }
        }

        private static void UnlockProsperityBuildingsUpTo(int prosLevel)
        {
            var db = GameMgr.Instance?._DB_Mgr;
            if (db == null || db.List_ProsperityDB == null) return;

            bool any = false;
            for (int i = 0; i < db.List_ProsperityDB.Count; i++)
            {
                var pros = db.List_ProsperityDB[i];
                if (pros == null || pros.Level > prosLevel || pros.List_BuildingNum == null) continue;
                for (int j = 0; j < pros.List_BuildingNum.Count; j++)
                {
                    int bIdx = pros.List_BuildingNum[j];
                    if (bIdx == -1) continue;
                    var bInfo = db.FindBuilding(bIdx);
                    if (bInfo == null) continue;
                    if (!db.HaveBlueprint(bInfo.Index))
                    {
                        if (bInfo.Enable == 3)
                            db.UnlockSpecialBuilding(bInfo.Index);
                        else
                            db.Unlock_Building(bInfo.Index);
                        any = true;
                    }
                }
            }
            if (any)
            {
                GameMgr.Instance?._ConstructUI?.m_BuildUI?.ResearchInit();
            }
        }

        private void TriggerClientProsperityCelebration(int prosLevel)
        {
            try
            {
                var prosUI = GameMgr.Instance?._ProsperityUI;
                var sys = GameMgr.Instance?._SysMgr;
                var weather = GameMgr.Instance?._WeatherMgr;
                if (prosUI != null && prosUI.m_CurPros != null && sys != null && weather != null)
                {
                    AudioController.PlayDominateProsperityOneShot(sys.m_Day, prosUI.m_CurPros.Bgm, weather.m_SeasonState, sys.m_WorldWatch != null && sys.m_WorldWatch.m_MoonCheck);
                }

                string sfx = prosLevel <= 3
                    ? "SFX_UI_Prosperity_1_F_Full"
                    : (prosLevel <= 6 ? "SFX_UI_Prosperity_2_F_Full" : "SFX_UI_Prosperity_3_F_Full");
                AudioController.PlayDominateUIOneShot(sfx);

                if (_clientProsCelebrationCor.IsRunning)
                {
                    MEC.Timing.KillCoroutines(_clientProsCelebrationCor);
                }
                _clientProsCelebrationCor = MEC.Timing.RunCoroutine(ClientProsperityCelebrationC(prosLevel));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[EconomySyncManager] Client prosperity celebration fallback: {ex.Message}");
            }
        }

        private static IEnumerator<float> ClientProsperityCelebrationC(int prosLevel)
        {
            var prosUI = GameMgr.Instance?._ProsperityUI;
            string levelWord = LocalizationManager.GetTranslation("Word/Dip prosperity") ?? "Prosperity";
            string accomplished = LocalizationManager.GetTranslation("Word/Accomplished") ?? "Reached";
            string subTitle = prosUI?.m_CurPros?.T_Name ?? $"Lv.{prosLevel}";

            GameMgr.Instance?._CenterAlarmUI?.CenterAlarmCustomSet($"<sprite name=FS_Prosperity> {levelWord} Lv.{prosLevel} {accomplished} ({subTitle})", new Color(1f, 0.85f, 0.25f));

            var localQueen = QueenSyncManager.Instance?.LocalCharacter;
            if (localQueen != null && localQueen.IsQueenSafeState() && !localQueen.IsMoveState() && !QueenSyncManager.Instance!.IsLocalDowned)
            {
                localQueen.PlayAniOneShot_EndIdle(AniState.Idle, "Prosper_Action");
            }

            var camMask = GameMgr.Instance?._GameEventMgr?.m_CamActionMask;
            if (camMask != null)
            {
                var t = Traverse.Create(camMask);
                var canvasObj = t.Field<GameObject>("Obj_ProsActionCanvnas").Value;
                var prosSpine = t.Field<Spine.Unity.SkeletonGraphic>("m_ProsSpine").Value;
                var txtArr = t.Field<TMPro.TextMeshProUGUI[]>("Txt").Value;
                var txtAnim = t.Field<Animator>("m_TxtProsAnimator").Value;
                var txtPros2 = t.Field<TMPro.TextMeshProUGUI>("Txt_Pros2").Value;
                var objTxtPros2 = t.Field<GameObject>("Obj_TxtPros2").Value;

                if (canvasObj != null && prosSpine != null)
                {
                    canvasObj.SetActive(true);
                    prosSpine.gameObject.SetActive(true);
                    prosSpine.Clear();
                    prosSpine.initialSkinName = prosLevel <= 3 ? "prosperity1" : (prosLevel <= 6 ? "prosperity2" : "prosperity3");
                    prosSpine.Initialize(false);
                    prosSpine.Skeleton?.SetSlotsToSetupPose();
                    prosSpine.AnimationState?.SetAnimation(0, "animation2", false);

                    if (txtArr != null && txtArr.Length > 0 && txtArr[0] != null)
                    {
                        txtArr[0].text = $"<wave><sprite name=FS_Prosperity> {levelWord} Lv.{prosLevel} {accomplished}</wave>";
                        txtArr[0].color = Color.white;
                    }
                    txtAnim?.Play("Pros_Action");
                    if (txtPros2 != null) txtPros2.text = subTitle;
                    if (objTxtPros2 != null) objTxtPros2.SetActive(true);

                    float elapsed = 0f;
                    while (elapsed < 3.5f)
                    {
                        elapsed += Time.unscaledDeltaTime;
                        yield return 0f;
                    }

                    if (objTxtPros2 != null) objTxtPros2.SetActive(false);
                    prosSpine.gameObject.SetActive(false);
                    canvasObj.SetActive(false);
                    yield break;
                }
            }

            yield break;
        }

        private void OnDestroy()
        {
            if (CoopNetManager.Instance != null)
            {
                CoopNetManager.Instance.OnPacketReceivedEvent -= HandlePacket;
            }
        }
    }
}
