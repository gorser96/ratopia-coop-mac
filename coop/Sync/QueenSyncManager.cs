using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using CasselGames;
using CasselGames.Data;
using LiteNetLib;
using LiteNetLib.Utils;
using MEC;
using RatopiaCoop.Network;
using Spine;
using Spine.Unity;
using UnityEngine;
using Utility.IO;

namespace RatopiaCoop.Sync
{
    public class QueenSyncManager : MonoBehaviour
    {
        public static QueenSyncManager Instance { get; private set; } = null!;

        // Dedicated references for both characters
        public T_Queen? HostQueen { get; private set; }
        public T_Queen? Player2Worker { get; private set; }
        public T_Queen? Player2Knight => Player2Worker;

        public T_Queen? LocalCharacter { get; private set; }
        public T_Queen? RemoteCharacter { get; private set; }

        // Backwards compatibility properties
        public T_Queen? LocalQueen => LocalCharacter;
        public T_Queen? RemoteQueen => RemoteCharacter;

        public RemoteQueenController? RemoteController { get; private set; }

        public bool IsLocalDowned { get; private set; }
        public bool IsRemoteDowned { get; private set; }
        public bool IsLocalQueenDowned => IsLocalDowned;
        public bool IsRemoteQueenDowned => IsRemoteDowned;
        public bool IsDefeated { get; private set; }
        public bool IsApplyingDefeat { get; private set; }

        private T_Queen? _originalHostQueen;
        private float _syncInterval = 1f / 30f; // 30 Hz
        private float _lastSyncTime;
        private float _reviveProgress;
        private const float REVIVE_DURATION = 2.5f;

        // BUG FIX #3: Position preservation during scene changes
        private Vector3 _lastLocalPosition = Vector3.zero;
        private Vector3 _lastRemotePosition = Vector3.zero;
        private bool _pendingSceneLoad = false;

        // Player nickname & world-tag color customization
        private const string PrefNicknameKey = "RatopiaCoop_Nickname";
        private const string PrefColorHasKey = "RatopiaCoop_HasCustomColor";
        private const string PrefColorHexKey = "RatopiaCoop_TagColorHex";
        private const string PrefSkinJsonKey = "RatopiaCoop_CustomSkinJson";

        public string LocalNickname { get; private set; } = string.Empty;
        public Color LocalTagColor { get; private set; } = new Color(1.0f, 0.85f, 0.2f);
        public bool HasCustomTagColor { get; private set; }
        public string LocalSkinJson { get; private set; } = string.Empty;
        public string RemoteNickname { get; private set; } = string.Empty;
        public Color RemoteTagColor { get; private set; } = new Color(0.2f, 0.95f, 0.5f);
        public bool RemoteHasCustomColor { get; private set; }
        public string RemoteSkinJson { get; private set; } = string.Empty;
        private bool _remoteSkinApplied = false;

        // Player 2 per-world progression & skills persistence / sync
        public static bool IsSpawningPlayer2 { get; private set; }
        public bool IsApplyingPlayer2Progress { get; private set; }
        private Player2ProgressData? _hostCachedPlayer2Progress;
        private bool _clientProgressReady;
        private bool _localProgressDirty;
        private bool _localProgressUrgent;
        private int _clientGrantedProsperityLevel = 1;
        private float _lastProgressSendTime;
        private float _lastHostDiskSaveTime;

        private void Awake()
        {
            if (Instance == null)
            {
                Instance = this;
                DontDestroyOnLoad(gameObject);
                LoadLocalProfile();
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
                CoopNetManager.Instance.OnConnectedEvent += HandleConnected;
                CoopNetManager.Instance.OnDisconnectedEvent += HandleDisconnected;
            }

            // BUG FIX #3: Subscribe to scene changes to preserve positions
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
            UnityEngine.SceneManagement.SceneManager.sceneUnloaded += OnSceneUnloaded;
        }

        private void Update()
        {
            // Auto-setup characters when game world is ready AND only when in Co-op mode
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected)
            {
                if (CoopNetManager.Instance.IsHost && !SaveTransferManager.IsWorldLoading &&
                    IsBothDown() && !IsDefeated)
                {
                    EndSessionDefeat(0);
                }

                var tileMgr = GameMgr.Instance?._TileMgr;
                bool isWorldReady = tileMgr != null && !tileMgr.m_MapLoading && !tileMgr.m_GameLoading && !SaveTransferManager.IsWorldLoading;

                if (LocalCharacter == null && isWorldReady && GameMgr.Instance?._T_UnitMgr != null && GameMgr.Instance._T_UnitMgr.m_Queen != null)
                {
                    if (GameMgr.Instance._T_UnitMgr.m_Queen.gameObject.activeSelf || (tileMgr != null && !tileMgr.m_MapLoading))
                    {
                        SetupQueens();
                    }
                }

                // Sync local character state across network
                if (LocalCharacter != null)
                {
                    if (Time.time - _lastSyncTime >= _syncInterval)
                    {
                        _lastSyncTime = Time.time;
                        SendLocalCharacterState();
                    }

                    // Fog of War update for local character
                    LocalCharacter.m_FogCircle?.UpdateCall();

                    // Revive proximity logic
                    UpdateReviveLogic();

                    // Flush Player 2 XP / perk / skill progression updates
                    FlushLocalProgressIfNeeded();
                }
            }
        }

        public void SetupQueens()
        {
            if (GameMgr.Instance == null || GameMgr.Instance._T_UnitMgr == null) return;
            var unitMgr = GameMgr.Instance._T_UnitMgr;
            if (unitMgr.m_Queen == null && HostQueen == null) return;

            // Never interfere with Queens while the map is generating or loading!
            var tileMgr = GameMgr.Instance._TileMgr;
            if (tileMgr != null && (tileMgr.m_MapLoading || tileMgr.m_GameLoading || SaveTransferManager.IsWorldLoading))
            {
                return;
            }

            // 1. Reliably locate the real Host Queen (ID 777), preventing identity confusion with Player2Worker (ID 778)
            T_Queen? trueHostQueen = null;
            if (HostQueen != null && HostQueen.gameObject != null && HostQueen.m_ID == 777)
            {
                trueHostQueen = HostQueen;
            }
            else
            {
                var allQueens = GameObject.FindObjectsOfType<T_Queen>();
                foreach (var q in allQueens)
                {
                    if (q != null && q.gameObject != null && (q.m_ID == 777 || (q.name == "Queen" && q != Player2Worker)))
                    {
                        trueHostQueen = q;
                        break;
                    }
                }
                if (trueHostQueen == null && unitMgr.m_Queen != null && unitMgr.m_Queen != Player2Worker)
                {
                    trueHostQueen = unitMgr.m_Queen;
                }
            }

            if (trueHostQueen == null) return;

            HostQueen = trueHostQueen;
            _originalHostQueen = HostQueen;
            HostQueen.m_ID = 777;
            HostQueen.name = "Queen";
            HostQueen.Tf = HostQueen.transform;
            HostQueen.Obj = HostQueen.gameObject;
            if (!HostQueen.gameObject.activeSelf && (tileMgr == null || (!tileMgr.m_MapLoading && !tileMgr.m_GameLoading)))
            {
                HostQueen.gameObject.SetActive(true);
            }

            var hostMr = HostQueen.GetComponentInChildren<MeshRenderer>();
            if (hostMr != null) hostMr.enabled = true;

            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected)
            {
                // Ensure Player 2 Worker unit exists
                Player2Worker = SpawnOrGetPlayer2Worker(unitMgr, HostQueen);

                if (CoopNetManager.Instance.IsHost)
                {
                    LocalCharacter = HostQueen;
                    RemoteCharacter = Player2Worker;
                    unitMgr.m_Queen = HostQueen;
                    HostQueen.m_CamChasing = true;
                    if (Player2Worker != null) Player2Worker.m_CamChasing = false;
                }
                else if (CoopNetManager.Instance.IsClient)
                {
                    LocalCharacter = Player2Worker;
                    RemoteCharacter = HostQueen;
                    HostQueen.m_CamChasing = false;

                    if (Player2Worker != null)
                    {
                        unitMgr.m_Queen = Player2Worker;
                        Player2Worker.m_CamChasing = true;

                        // Center camera on Client's character
                        if (GameMgr.Instance._CamMgr != null)
                        {
                            GameMgr.Instance._CamMgr.Tf_Update(Player2Worker.transform.position);
                        }
                    }
                }

                // Only local character shows interaction reticle / hotkey UI
                if (RemoteCharacter?.m_CheckBox != null)
                {
                    RemoteCharacter.m_CheckBox.gameObject.SetActive(false);
                }
                if (LocalCharacter?.m_CheckBox != null)
                {
                    LocalCharacter.m_CheckBox.gameObject.SetActive(true);
                }

                // Attach RemoteController ONLY to the remote unit
                if (RemoteCharacter != null)
                {
                    RemoteController = RemoteCharacter.gameObject.GetComponent<RemoteQueenController>();
                    if (RemoteController == null)
                    {
                        RemoteController = RemoteCharacter.gameObject.AddComponent<RemoteQueenController>();
                    }
                    RemoteController.Initialize(RemoteCharacter);
                }

                // Clean up any stray RemoteController on the local unit
                if (LocalCharacter != null)
                {
                    var stray = LocalCharacter.gameObject.GetComponent<RemoteQueenController>();
                    if (stray != null)
                    {
                        Destroy(stray);
                    }
                }

                // Sanitize all team units to prevent MapObj or MonkfishHole null transform errors
                SanitizeTeamUnits(unitMgr);

                // Apply local & any already-received remote Co-op skins cleanly to both characters
                _remoteSkinApplied = false;
                if (LocalCharacter != null)
                {
                    if (!string.IsNullOrEmpty(LocalSkinJson))
                    {
                        ApplySkinJsonToQueen(LocalCharacter, LocalSkinJson);
                    }
                    else if (CoopNetManager.Instance.IsClient)
                    {
                        string clientSkin = GetEffectiveLocalSkinJson();
                        if (!string.IsNullOrEmpty(clientSkin))
                        {
                            ApplySkinJsonToQueen(LocalCharacter, clientSkin);
                        }
                    }
                }
                if (RemoteCharacter != null && !string.IsNullOrEmpty(RemoteSkinJson))
                {
                    ApplySkinJsonToQueen(RemoteCharacter, RemoteSkinJson);
                    _remoteSkinApplied = true;
                }

                // Share custom nickname, tag color, and skin once characters are linked
                SendLocalProfile();

                // Restore or initialize Player 2 stats, perks & skills for this world
                InitializePlayer2ProgressOnSetup();

                Plugin.Log.LogInfo($"[QueenSyncManager] Characters linked. Local: {LocalCharacter?.name} (ID: {LocalCharacter?.m_ID}), Remote: {RemoteCharacter?.name} (ID: {RemoteCharacter?.m_ID})");
            }
            else
            {
                // Single-player fallback
                unitMgr.m_Queen = HostQueen;
                LocalCharacter = HostQueen;
                RemoteCharacter = null;
                RemoteController = null;
            }
        }

        private static void SanitizeQueenSerializableFields(T_Queen worker, T_Queen? hostQueen)
        {
            if (worker == null) return;

            if (worker.m_AccessoryInfo != null && worker.m_AccessoryInfo.List_Ability == null)
            {
                worker.m_AccessoryInfo = null;
            }

            if (worker.m_WeaponInfo != null && worker.m_WeaponInfo.List_Ability == null)
            {
                worker.m_WeaponInfo = (hostQueen != null && hostQueen.m_WeaponInfo != null && hostQueen.m_WeaponInfo.List_Ability != null)
                    ? hostQueen.m_WeaponInfo
                    : null;
            }

            if (worker.m_ClothesInfo != null && worker.m_ClothesInfo.List_Ability == null)
            {
                worker.m_ClothesInfo = (hostQueen != null && hostQueen.m_ClothesInfo != null && hostQueen.m_ClothesInfo.List_Ability != null)
                    ? hostQueen.m_ClothesInfo
                    : null;
            }

            if (worker.m_QueenCharacterInfo != null && worker.m_QueenCharacterInfo.List_Ability == null)
            {
                worker.m_QueenCharacterInfo = (hostQueen != null && hostQueen.m_QueenCharacterInfo != null && hostQueen.m_QueenCharacterInfo.List_Ability != null)
                    ? hostQueen.m_QueenCharacterInfo
                    : null;
            }
        }

        public static void EnsureQueenAtkBox(T_Queen? queen)
        {
            if (queen == null) return;
            try
            {
                if (queen.m_AtkBox != null)
                {
                    queen.m_AtkBox.Tf = queen.m_AtkBox.transform;
                    if (queen.m_AtkBox.Rect == null || queen.m_AtkBox.Rect.Length < 4)
                        queen.m_AtkBox.Rect = new Vector2[4];
                    queen.m_AtkBox.BoxSet(1);
                }
            }
            catch { }
        }

        private static bool HasVisibleWeaponAttachment(T_Queen? queen)
        {
            if (queen == null || queen.m_Spine == null || queen.m_Spine.skeleton == null) return false;
            try
            {
                var skel = queen.m_Spine.skeleton;
                return (skel.FindSlot("weapon_L")?.Attachment != null) ||
                       (skel.FindSlot("Weapon")?.Attachment != null) ||
                       (skel.FindSlot("weapon")?.Attachment != null);
            }
            catch
            {
                return false;
            }
        }

        public static void RebindQueenSpineEvents(T_Queen? queen)
        {
            if (queen == null || queen.m_Spine == null) return;
            try
            {
                if (queen.m_Spine.Skeleton?.Data != null)
                {
                    queen.SPE_MiningCheck = queen.m_Spine.Skeleton.Data.FindEvent("Mining_Check");
                    queen.SPE_LoggingCheck = queen.m_Spine.Skeleton.Data.FindEvent("Logging_Check");
                    queen.SPE_BuildingCheck = queen.m_Spine.Skeleton.Data.FindEvent("Building_Check");
                    queen.SPE_AtkBowCheck = queen.m_Spine.Skeleton.Data.FindEvent("AttackBow_Check");
                    queen.SPE_AtkSwdCheck = queen.m_Spine.Skeleton.Data.FindEvent("AttackSword_Check");
                    queen.SPE_WaterSplashCheck = queen.m_Spine.Skeleton.Data.FindEvent("WaterSplash_Check");
                    queen.SPE_FoodOnCheck = queen.m_Spine.Skeleton.Data.FindEvent("FoodOn_Check");
                    queen.SPE_FoodOffCheck = queen.m_Spine.Skeleton.Data.FindEvent("FoodOff_Check");
                    queen.SPE_JumpCheck = queen.m_Spine.Skeleton.Data.FindEvent("Jump_Check");
                }

                if (queen.m_Spine.AnimationState != null)
                {
                    queen.m_Spine.AnimationState.Event -= queen.SPE_Func_Event;
                    queen.m_Spine.AnimationState.Event += queen.SPE_Func_Event;

                    try
                    {
                        var onStart = (Spine.AnimationState.TrackEntryDelegate)Delegate.CreateDelegate(typeof(Spine.AnimationState.TrackEntryDelegate), queen, "OnStartEvent", false, false);
                        var onComplete = (Spine.AnimationState.TrackEntryDelegate)Delegate.CreateDelegate(typeof(Spine.AnimationState.TrackEntryDelegate), queen, "OnCompleteEvent", false, false);
                        var onInterrupt = (Spine.AnimationState.TrackEntryDelegate)Delegate.CreateDelegate(typeof(Spine.AnimationState.TrackEntryDelegate), queen, "OnInterruptEvent", false, false);

                        if (onStart != null)
                        {
                            queen.m_Spine.AnimationState.Start -= onStart;
                            queen.m_Spine.AnimationState.Start += onStart;
                        }
                        if (onComplete != null)
                        {
                            queen.m_Spine.AnimationState.Complete -= onComplete;
                            queen.m_Spine.AnimationState.Complete += onComplete;
                        }
                        if (onInterrupt != null)
                        {
                            queen.m_Spine.AnimationState.Interrupt -= onInterrupt;
                            queen.m_Spine.AnimationState.Interrupt += onInterrupt;
                        }
                    }
                    catch { }

                    if (queen.m_Spine.AnimationState.Data != null)
                    {
                        queen.m_Spine.AnimationState.Data.DefaultMix = 0.1f;
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[QueenSyncManager] Error rebinding queen spine events: {ex.Message}");
            }
        }

        private T_Queen SpawnOrGetPlayer2Worker(T_UnitMgr unitMgr, T_Queen hostQueen)
        {
            // BUG FIX #1: Check if Player2Worker already exists and reuse it
            if (Player2Worker != null && Player2Worker.gameObject != null)
            {
                Plugin.Log.LogInfo("[QueenSyncManager] Reusing existing Player2Worker instance.");
                Player2Worker.m_ID = 778;
                Player2Worker.m_UnitName = "Worker Rat";
                Player2Worker.Tf = Player2Worker.transform;
                Player2Worker.Obj = Player2Worker.gameObject;
                SanitizeQueenSerializableFields(Player2Worker, hostQueen);
                EnsureQueenAtkBox(Player2Worker);
                RebindQueenSpineEvents(Player2Worker);
                Player2Worker.gameObject.SetActive(true);
                return Player2Worker;
            }

            // Search for existing Player2_Worker in the scene
            var existing = GameObject.Find("Player2_Worker");
            if (existing != null)
            {
                var existingWorker = existing.GetComponent<T_Queen>();
                if (existingWorker != null)
                {
                    Plugin.Log.LogInfo("[QueenSyncManager] Found existing Player2_Worker GameObject in scene.");
                    existingWorker.m_ID = 778;
                    existingWorker.m_UnitName = "Worker Rat";
                    existingWorker.Tf = existingWorker.transform;
                    existingWorker.Obj = existingWorker.gameObject;
                    SanitizeQueenSerializableFields(existingWorker, hostQueen);
                    EnsureQueenAtkBox(existingWorker);
                    RebindQueenSpineEvents(existingWorker);
                    existingWorker.gameObject.SetActive(true);
                    return existingWorker;
                }
            }

            // Clean up any stray duplicates before creating new one
            var allWorkers = GameObject.FindObjectsOfType<T_Queen>();
            foreach (var existingW in allWorkers)
            {
                if (existingW.m_ID == 778 && existingW != Player2Worker)
                {
                    Plugin.Log.LogWarning($"[QueenSyncManager] Found stray Player2Worker duplicate. Cleaning up: {existingW.name}");
                    SafeDestroyWorker(existingW);
                }
            }

            Plugin.Log.LogInfo("[QueenSyncManager] Creating new Player2_Worker unit.");
            // Clone host Queen safely to create Player 2 worker unit without Awake polluting Host HUD / Research Points
            var hostObj = hostQueen.gameObject;
            GameObject workerObj;
            IsSpawningPlayer2 = true;
            try
            {
                workerObj = Instantiate(hostObj, hostObj.transform.parent);
            }
            finally
            {
                IsSpawningPlayer2 = false;
            }

            // Re-ensure host object remains active
            hostObj.SetActive(true);

            workerObj.name = "Player2_Worker";
            var worker = workerObj.GetComponent<T_Queen>();
            worker.m_ID = 778;
            worker.m_UnitName = "Worker Rat";
            SanitizeQueenSerializableFields(worker, hostQueen);
            worker.transform.position = FindSafeStandPosition(hostQueen.transform.position);
            worker.Tf = worker.transform;
            worker.Obj = worker.gameObject;

            // Pre-initialize UnitHP before activating to avoid null reference in CocosFunc
            if (worker.m_UnitHP != null)
            {
                worker.m_UnitHP.Tf = worker.m_UnitHP.transform;
                worker.m_UnitHP.Obj = worker.m_UnitHP.gameObject;
                if (worker.m_UnitHP.Tf_HP_Effect != null)
                {
                    var objEffectField = typeof(UnitHP).GetField("Obj_Effect", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    objEffectField?.SetValue(worker.m_UnitHP, worker.m_UnitHP.Tf_HP_Effect.gameObject);
                }
            }

            // Activate Worker instance
            workerObj.SetActive(true);

            // Enforce ID 778 and Worker attributes after Awake
            worker.m_ID = 778;
            worker.m_UnitName = "Worker Rat";
            worker.Tf = worker.transform;
            worker.Obj = worker.gameObject;
            SanitizeQueenSerializableFields(worker, hostQueen);

            // Ensure Worker does not inherit active moving or falling coroutines
            worker.KillMoving(false);
            if (Timing.IsRunning(worker._corMoving))
                Timing.KillCoroutines(worker._corMoving);
            if (Timing.IsRunning(worker._corMoveFunc))
                Timing.KillCoroutines(worker._corMoveFunc);
            worker.List_State.Remove(CitizenState.FallDown);
            worker.m_MoveDir = MoveDir.Null;
            worker.NodeUpdate();

            // Properly initialize subsystems safely so mining, building, and interaction work
            try
            {
                worker.m_UnitHP?.InitHP(true);
                if (worker.m_CheckBox != null)
                {
                    worker.m_CheckBox.Tf = worker.m_CheckBox.transform;
                    if (worker.m_CheckBox.Tf_InfoBoxParent != null)
                    {
                        worker.m_CheckBox.Tf_InfoBoxParent.gameObject.SetActive(true);
                    }
                    worker.m_CheckBox.Init(worker);
                }
                if (worker.m_WorkTimeGauge != null)
                {
                    worker.m_WorkTimeGauge.Init(worker);
                }
                worker.m_SkillBox?.BoxSet(4);
                EnsureQueenAtkBox(worker);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[QueenSyncManager] Non-critical warning in worker subsystem init: {ex.Message}");
            }

            // Set initial Spine Idle animation without any character color tinting
            if (worker.m_Spine != null)
            {
                try
                {
                    worker.m_Spine.Initialize(true);
                    worker.m_Spine.Update(0f);
                    worker.m_Spine.AnimationState?.SetAnimation(0, "Idle", true);
                    RebindQueenSpineEvents(worker);
                }
                catch { }
            }

            var mr = worker.GetComponentInChildren<MeshRenderer>();
            if (mr != null) mr.enabled = true;

            // Register in the colony team list
            if (!unitMgr.List_AllTeam.Contains(worker))
            {
                unitMgr.List_AllTeam.Add(worker);
            }

            try
            {
                worker.m_FogCircle?.UpdateCall();
            }
            catch { }

            Plugin.Log.LogInfo("[QueenSyncManager] Player 2 Worker Rat spawned and initialized (ID: 778).");
            return worker;
        }

        private void SanitizeTeamUnits(T_UnitMgr unitMgr)
        {
            if (unitMgr == null || unitMgr.List_AllTeam == null) return;

            unitMgr.List_AllTeam.RemoveAll(u => u == null || u.gameObject == null);
            for (int i = 0; i < unitMgr.List_AllTeam.Count; i++)
            {
                var unit = unitMgr.List_AllTeam[i];
                if (unit != null)
                {
                    if (unit.Tf == null) unit.Tf = unit.transform;
                    if (unit.Obj == null) unit.Obj = unit.gameObject;
                }
            }
        }

        private static void SafeDestroyWorker(T_Queen? worker)
        {
            if (worker == null || worker.gameObject == null) return;

            try
            {
                worker.KillMoving(false);
                if (Timing.IsRunning(worker._corMoving)) Timing.KillCoroutines(worker._corMoving);
                if (Timing.IsRunning(worker._corMoveFunc)) Timing.KillCoroutines(worker._corMoveFunc);
                if (Timing.IsRunning(worker._corWorking)) Timing.KillCoroutines(worker._corWorking);
                var corAttack = HarmonyLib.Traverse.Create(worker).Field<CoroutineHandle>("_corAttack").Value;
                if (Timing.IsRunning(corAttack)) Timing.KillCoroutines(corAttack);
                if (Timing.IsRunning(worker._corUseBuilding)) Timing.KillCoroutines(worker._corUseBuilding);

                if (worker.m_CheckBox != null)
                {
                    var corUpdate = HarmonyLib.Traverse.Create(worker.m_CheckBox).Field<CoroutineHandle>("_corUpdate").Value;
                    if (Timing.IsRunning(corUpdate)) Timing.KillCoroutines(corUpdate);
                    Timing.KillCoroutines(worker.m_CheckBox.gameObject);
                    worker.m_CheckBox.StopAllCoroutines();
                    worker.m_CheckBox.gameObject.SetActive(false);
                }

                Timing.KillCoroutines(worker.gameObject);
                worker.StopAllCoroutines();
            }
            catch { }

            if (GameMgr.Instance?._T_UnitMgr != null)
            {
                if (GameMgr.Instance._T_UnitMgr.m_Queen == worker && Instance?.HostQueen != null)
                {
                    GameMgr.Instance._T_UnitMgr.m_Queen = Instance.HostQueen;
                }
                GameMgr.Instance._T_UnitMgr.List_AllTeam?.RemoveAll(u => u == null || u == worker);
            }

            worker.gameObject.SetActive(false);
            Destroy(worker.gameObject);
        }

        private void SendLocalCharacterState()
        {
            if (LocalCharacter == null || CoopNetManager.Instance == null) return;

            NetDataWriter writer = new NetDataWriter();
            Vector3 pos = LocalCharacter.transform.position;
            writer.Put(pos.x);
            writer.Put(pos.y);
            writer.Put(pos.z);

            // Direction & Weapon state
            bool facingRight = LocalCharacter.m_Spine != null && LocalCharacter.m_Spine.skeleton.ScaleX > 0;
            writer.Put(facingRight);
            writer.Put(LocalCharacter.m_WeaponOn);
            writer.Put(IsLocalDowned);
            writer.Put(LocalCharacter.m_CurHP);

            // Spine animation name
            string animName = "Idle";
            if (LocalCharacter.m_Spine != null && LocalCharacter.m_Spine.AnimationState != null)
            {
                var track = LocalCharacter.m_Spine.AnimationState.GetCurrent(0);
                if (track != null && track.Animation != null && !string.IsNullOrEmpty(track.Animation.Name))
                {
                    animName = track.Animation.Name;
                }
            }
            writer.Put(animName);

            // Equipped weapon name
            writer.Put(LocalCharacter.m_WeaponName.ToString());

            CoopNetManager.Instance.SendPacket(PacketType.PlayerPosition, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendPlayerHealthUpdate(int characterId, float curHp, float maxHp)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;
            NetDataWriter writer = new NetDataWriter();
            writer.Put(characterId);
            writer.Put(curHp);
            writer.Put(maxHp);
            CoopNetManager.Instance.SendPacket(PacketType.PlayerHealthUpdate, writer, DeliveryMethod.ReliableOrdered);
        }

        private static string SanitizeNickname(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string cleaned = raw.Replace("<", string.Empty).Replace(">", string.Empty).Trim();
            if (cleaned.Length > 24) cleaned = cleaned.Substring(0, 24);
            return cleaned;
        }

        private static Color GetDefaultTagColor(bool isHostSide)
        {
            return isHostSide ? new Color(1.0f, 0.85f, 0.2f) : new Color(0.2f, 0.95f, 0.5f);
        }

        public void LoadLocalProfile()
        {
            LocalNickname = SanitizeNickname(PlayerPrefs.GetString(PrefNicknameKey, string.Empty));
            HasCustomTagColor = PlayerPrefs.GetInt(PrefColorHasKey, 0) == 1;
            string savedHex = PlayerPrefs.GetString(PrefColorHexKey, string.Empty);

            if (HasCustomTagColor && !string.IsNullOrEmpty(savedHex) &&
                ColorUtility.TryParseHtmlString("#" + savedHex.TrimStart('#'), out Color parsed))
            {
                LocalTagColor = parsed;
            }
            else
            {
                HasCustomTagColor = false;
                LocalTagColor = Color.white;
            }

            LocalSkinJson = PlayerPrefs.GetString(PrefSkinJsonKey, string.Empty);
        }

        public void SetLocalSkinJson(string skinJson)
        {
            LocalSkinJson = skinJson ?? string.Empty;
            if (!string.IsNullOrEmpty(LocalSkinJson))
            {
                PlayerPrefs.SetString(PrefSkinJsonKey, LocalSkinJson);
            }
            else
            {
                PlayerPrefs.DeleteKey(PrefSkinJsonKey);
            }
            PlayerPrefs.Save();

            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && LocalCharacter != null && !string.IsNullOrEmpty(LocalSkinJson))
            {
                ApplySkinJsonToQueen(LocalCharacter, LocalSkinJson);
            }
            SendLocalProfile();
        }

        public string GetEffectiveLocalSkinJson()
        {
            if (!string.IsNullOrEmpty(LocalSkinJson))
                return LocalSkinJson;

            try
            {
                if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsHost && PlayDataMgr.Instance != null)
                {
                    string hostJson = PlayDataMgr.Instance.StartSettingsData.PlayableData.ToJson();
                    if (!string.IsNullOrEmpty(hostJson)) return hostJson;
                }

                if (StartSettingsManager.Instance != null)
                {
                    return StartSettingsManager.Instance.CreateStartSettingsData().PlayableData.ToJson();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[QueenSyncManager] Could not serialize fallback local skin: {ex.Message}");
            }

            return string.Empty;
        }

        public void ApplySkinJsonToQueen(T_Queen queen, string skinJson)
        {
            if (queen == null || queen.m_Spine == null || queen.m_Spine.Skeleton == null || string.IsNullOrEmpty(skinJson))
                return;
            if (StartSettingsManager.Instance == null || SpineDresserMgr.Instance == null)
                return;

            try
            {
                StartSettingsAsset asset = StartSettingsManager.Instance.GetAsset();
                if (asset == null) return;

                StartSettingsData baseData = StartSettingsManager.Instance.CreateStartSettingsData();
                StartSettingsPlayableData skinData = baseData.PlayableData;
                skinData.FromJson(skinJson);
                skinData.SetAsset(asset);

                Sp_SkinInfo skinInfo = new Sp_SkinInfo();
                skinInfo.Init(queen.m_Spine);
                skinInfo.m_Gender = skinData.Gender;
                skinInfo.m_UnitKind = UnitKind.Queen;
                skinInfo = SpineDresserMgr.Instance.AssembleData(skinData, skinInfo);

                Skin assembledSkin = SpineDresserMgr.Instance.GetAssembleSkin(skinData, queen.m_Spine.Skeleton.Data, false);
                if (assembledSkin != null)
                {
                    skinInfo.m_Skin = assembledSkin;
                }

                queen.m_SkinInfo = skinInfo;
                queen.m_Gender = skinData.Gender;
                var charInfo = skinData.GetCharacterInfo();
                if (charInfo != null)
                {
                    queen.m_QueenCharacterInfo = charInfo;
                }
                queen.PDI_Calculate();

                if ((queen.m_WeaponOn || queen.m_Skin_Weapon) && queen.m_WeaponName != WeaponName.None)
                {
                    queen.SetWeaponSkin();
                }

                queen.m_SkinInfo.UpdateCombinedSkin();
                queen.m_Spine.Update(0f);
                Plugin.Log.LogInfo($"[QueenSyncManager] Applied Co-op skin to {queen.name} (ID={queen.m_ID}, Gender={skinData.Gender}).");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[QueenSyncManager] Failed to apply Co-op skin to {queen.name}: {ex.Message}");
            }
        }

        public void SetLocalProfile(string nickname, Color? customColor)
        {
            LocalNickname = SanitizeNickname(nickname);
            PlayerPrefs.SetString(PrefNicknameKey, LocalNickname);

            if (customColor.HasValue)
            {
                HasCustomTagColor = true;
                LocalTagColor = customColor.Value;
                PlayerPrefs.SetInt(PrefColorHasKey, 1);
                PlayerPrefs.SetString(PrefColorHexKey, ColorUtility.ToHtmlStringRGB(customColor.Value));
            }
            else
            {
                HasCustomTagColor = false;
                LocalTagColor = Color.white;
                PlayerPrefs.SetInt(PrefColorHasKey, 0);
                PlayerPrefs.DeleteKey(PrefColorHexKey);
            }

            PlayerPrefs.Save();
            SendLocalProfile();
        }

        public void ResetLocalProfile()
        {
            LocalNickname = string.Empty;
            HasCustomTagColor = false;
            LocalTagColor = Color.white;
            PlayerPrefs.DeleteKey(PrefNicknameKey);
            PlayerPrefs.DeleteKey(PrefColorHasKey);
            PlayerPrefs.DeleteKey(PrefColorHexKey);
            PlayerPrefs.Save();
            SendLocalProfile();
        }

        public void SendLocalProfile()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;
            NetDataWriter writer = new NetDataWriter();
            writer.Put(LocalNickname ?? string.Empty);
            writer.Put(HasCustomTagColor);
            writer.Put(HasCustomTagColor ? ColorUtility.ToHtmlStringRGB(LocalTagColor) : string.Empty);
            writer.Put(GetEffectiveLocalSkinJson() ?? string.Empty);
            CoopNetManager.Instance.SendPacket(PacketType.PlayerProfileSync, writer, DeliveryMethod.ReliableOrdered);
        }

        public string GetLocalDisplayName(bool includeRoleFallback)
        {
            if (!string.IsNullOrEmpty(LocalNickname)) return LocalNickname;
            if (!includeRoleFallback) return string.Empty;
            bool isHost = CoopNetManager.Instance == null || CoopNetManager.Instance.IsHost || !CoopNetManager.Instance.IsClient;
            return isHost ? "[Host] Queen" : "[Player 2] Worker Rat";
        }

        public string GetRemoteDisplayName(bool includeRoleFallback)
        {
            if (!string.IsNullOrEmpty(RemoteNickname)) return RemoteNickname;
            if (!includeRoleFallback) return string.Empty;
            bool remoteIsHost = CoopNetManager.Instance != null && CoopNetManager.Instance.IsClient;
            return remoteIsHost ? "[Host] Queen" : "[Player 2] Worker Rat";
        }

        public Color GetLocalEffectiveTagColor()
        {
            if (HasCustomTagColor) return LocalTagColor;
            bool isHost = CoopNetManager.Instance == null || CoopNetManager.Instance.IsHost || !CoopNetManager.Instance.IsClient;
            return GetDefaultTagColor(isHost);
        }

        public Color GetRemoteEffectiveTagColor()
        {
            if (RemoteHasCustomColor) return RemoteTagColor;
            bool remoteIsHost = CoopNetManager.Instance != null && CoopNetManager.Instance.IsClient;
            return GetDefaultTagColor(remoteIsHost);
        }

        public Color GetHostTagColor()
        {
            bool localIsHost = CoopNetManager.Instance == null || CoopNetManager.Instance.IsHost;
            return localIsHost ? GetLocalEffectiveTagColor() : GetRemoteEffectiveTagColor();
        }

        public Color GetClientTagColor()
        {
            bool localIsClient = CoopNetManager.Instance != null && CoopNetManager.Instance.IsClient;
            return localIsClient ? GetLocalEffectiveTagColor() : GetRemoteEffectiveTagColor();
        }

        public void SendPlayerAction(PlayerActionType action)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put((byte)action);
            CoopNetManager.Instance.SendPacket(PacketType.PlayerAction, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SetDowned(T_Queen character)
        {
            if (character == null) return;

            if (character == LocalCharacter)
            {
                if (IsLocalDowned) return;
                IsLocalDowned = true;
                LocalCharacter.m_CurHP = 1f; // Keep alive in downed state
                LocalCharacter.SetCharState(CharState.Injury);
                if (LocalCharacter.m_Spine?.Skeleton?.Data?.FindAnimation("Down") != null)
                {
                    LocalCharacter.m_Spine.AnimationState?.SetAnimation(0, "Down", true);
                }
                else
                {
                    LocalCharacter.SetAniState(AniState.Stun, true, false);
                }
                SendPlayerHealthUpdate(LocalCharacter.m_ID, 0f, LocalCharacter.GetMaxHP());
                ChatManager.Instance?.AddMessage("SYSTEM", $"{character.name} is incapacitated! Hold [E] near them to revive!");
            }
            else if (character == RemoteCharacter)
            {
                if (IsRemoteDowned) return;
                IsRemoteDowned = true;
                RemoteCharacter.m_CurHP = 1f;
                RemoteCharacter.SetCharState(CharState.Injury);
                if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsHost)
                {
                    SendPlayerHealthUpdate(RemoteCharacter.m_ID, 0f, RemoteCharacter.GetMaxHP());
                }
                ChatManager.Instance?.AddMessage("SYSTEM", $"{character.name} is incapacitated! Hold [E] near them to revive!");
            }
        }

        public static Vector3 FindSafeStandPosition(Vector3 centerPos)
        {
            var tileMgr = GameMgr.Instance?._TileMgr;
            if (tileMgr == null)
            {
                return centerPos + new Vector3(1.5f, 0f, 0f);
            }

            float[] offsets = { 1.5f, -1.5f, 1.0f, -1.0f, 2.0f, -2.0f, 0f };
            for (int i = 0; i < offsets.Length; i++)
            {
                int cx = Mathf.RoundToInt(centerPos.x + offsets[i]);
                int cy = Mathf.RoundToInt(centerPos.y);
                if (!tileMgr.IsInsideMap(cx, cy)) continue;

                var node = tileMgr.GetNode(cx, cy);
                if (node != null && node.m_NodeType != NodeType.Wall && C_Node.CanIOnBox(node))
                {
                    return new Vector3(cx, cy, centerPos.z);
                }
            }

            return centerPos;
        }

        public bool IsBothDown()
        {
            return IsLocalDowned && IsRemoteDowned;
        }

        public void EndSessionDefeat(int key)
        {
            if (IsDefeated || LocalCharacter == null) return;
            IsDefeated = true;

            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsHost)
            {
                NetDataWriter writer = new NetDataWriter();
                writer.Put(key);
                CoopNetManager.Instance.SendPacket(PacketType.SessionDefeat, writer, DeliveryMethod.ReliableOrdered);
            }

            TriggerLocalDefeat(key);
        }

        private void TriggerLocalDefeat(int key)
        {
            T_Queen? target = HostQueen ?? LocalCharacter;
            if (target == null) return;

            IsApplyingDefeat = true;
            try
            {
                Plugin.Log.LogInfo($"[QueenSyncManager] Executing authoritative defeat sequence (key={key}).");
                target.DeathCheck(key);
            }
            finally
            {
                IsApplyingDefeat = false;
            }
        }

        public void ReviveCharacter(T_Queen character)
        {
            if (character == LocalCharacter)
            {
                IsLocalDowned = false;
                LocalCharacter.m_CurHP = LocalCharacter.GetMaxHP() * 0.45f;
                LocalCharacter.SetCharState(CharState.None);
                LocalCharacter.m_UnitHP?.UpdateHp(LocalCharacter.m_CurHP / LocalCharacter.GetMaxHP());
                ChatManager.Instance?.AddMessage("SYSTEM", $"{character.name} was revived!");
            }
            else if (character == RemoteCharacter)
            {
                IsRemoteDowned = false;
                RemoteCharacter.m_CurHP = RemoteCharacter.GetMaxHP() * 0.45f;
                RemoteCharacter.SetCharState(CharState.None);
            }
        }

        private void UpdateReviveLogic()
        {
            if (LocalCharacter == null || RemoteCharacter == null) return;

            // If remote player is downed and local player is near, allow revive channel
            if (IsRemoteDowned && !IsLocalDowned)
            {
                float dist = Vector3.Distance(LocalCharacter.transform.position, RemoteCharacter.transform.position);
                if (dist <= 2.5f)
                {
                    if (UnityEngine.Input.GetKey(KeyCode.E) || UnityEngine.Input.GetKey(KeyCode.Mouse1))
                    {
                        _reviveProgress += Time.deltaTime;
                        if (_reviveProgress >= REVIVE_DURATION)
                        {
                            _reviveProgress = 0f;
                            ReviveCharacter(RemoteCharacter);

                            // Send revive packet
                            NetDataWriter writer = new NetDataWriter();
                            writer.Put(RemoteCharacter.m_ID);
                            CoopNetManager.Instance.SendPacket(PacketType.PlayerRevived, writer, DeliveryMethod.ReliableOrdered);
                        }
                    }
                    else
                    {
                        _reviveProgress = 0f;
                    }
                }
                else
                {
                    _reviveProgress = 0f;
                }
            }
        }

        private void HandlePacket(PacketType type, NetDataReader reader)
        {
            if (type == PacketType.PlayerPosition)
            {
                float x = reader.GetFloat();
                float y = reader.GetFloat();
                float z = reader.GetFloat();
                bool facingRight = reader.GetBool();
                bool weaponOn = reader.GetBool();
                bool isDowned = reader.GetBool();
                float curHp = reader.GetFloat();
                string animName = reader.GetString();
                string weaponNameStr = reader.GetString();

                IsRemoteDowned = isDowned;
                if (RemoteCharacter != null)
                {
                    RemoteCharacter.m_CurHP = curHp;
                    bool wasWeaponOn = RemoteCharacter.m_WeaponOn;

                    if (weaponOn)
                    {
                        if (Enum.TryParse<WeaponName>(weaponNameStr, out var wName) && (!wasWeaponOn || RemoteCharacter.m_WeaponName != wName))
                        {
                            RemoteCharacter.WeaponUpdate(wName, RemoteCharacter.m_SheidName);
                        }
                    }
                    else
                    {
                        bool nameChanged = Enum.TryParse<WeaponName>(weaponNameStr, out var wName) && RemoteCharacter.m_WeaponName != wName;
                        if (nameChanged)
                        {
                            RemoteCharacter.m_WeaponName = wName;
                        }
                        if (wasWeaponOn || nameChanged || HasVisibleWeaponAttachment(RemoteCharacter))
                        {
                            RemoteCharacter.RemoveWeapon();
                        }
                    }
                }

                RemoteController?.ApplyNetworkState(new Vector3(x, y, z), Vector2.zero, animName, facingRight, weaponOn);

                // Reveal fog of war for remote character position
                RemoteCharacter?.m_FogCircle?.UpdateCall();
            }
            else if (type == PacketType.PlayerAction)
            {
                PlayerActionType action = (PlayerActionType)reader.GetByte();
                RemoteController?.PlayAction(action);
            }
            else if (type == PacketType.PlayerRevived)
            {
                int targetId = reader.GetInt();
                if (LocalCharacter != null && LocalCharacter.m_ID == targetId)
                {
                    ReviveCharacter(LocalCharacter);
                }
                else if (RemoteCharacter != null && RemoteCharacter.m_ID == targetId)
                {
                    ReviveCharacter(RemoteCharacter);
                }
            }
            else if (type == PacketType.SceneTransition)
            {
                // BUG FIX #3: Receive remote character position after scene transition
                float x = reader.GetFloat();
                float y = reader.GetFloat();
                float z = reader.GetFloat();
                _lastRemotePosition = new Vector3(x, y, z);

                if (RemoteCharacter != null)
                {
                    RemoteCharacter.transform.position = _lastRemotePosition;
                    Plugin.Log.LogInfo($"[QueenSyncManager] Restored remote character position after scene transition: {_lastRemotePosition}");
                }
            }
            else if (type == PacketType.PlayerHealthUpdate)
            {
                // Immediate HP synchronization
                int characterId = reader.GetInt();
                float newHp = reader.GetFloat();
                float maxHp = reader.GetFloat();

                if (LocalCharacter != null && LocalCharacter.m_ID == characterId)
                {
                    float prevHp = LocalCharacter.m_CurHP;
                    LocalCharacter.m_CurHP = newHp;
                    LocalCharacter.m_UnitHP?.UpdateHp(maxHp > 0 ? newHp / maxHp : 1f);
                    if (newHp < prevHp)
                    {
                        LocalCharacter.HpShowUp();
                        LocalCharacter.HitBlink(1);
                    }
                    if (newHp <= 0)
                    {
                        SetDowned(LocalCharacter);
                    }
                    Plugin.Log.LogInfo($"[QueenSyncManager] Local character HP updated from network: {newHp}/{maxHp}");
                }
                else if (RemoteCharacter != null && RemoteCharacter.m_ID == characterId)
                {
                    float prevHp = RemoteCharacter.m_CurHP;
                    RemoteCharacter.m_CurHP = newHp;
                    RemoteCharacter.m_UnitHP?.UpdateHp(maxHp > 0 ? newHp / maxHp : 1f);
                    if (newHp < prevHp)
                    {
                        RemoteCharacter.HpShowUp();
                        RemoteCharacter.HitBlink(1);
                    }
                    if (newHp <= 0)
                    {
                        SetDowned(RemoteCharacter);
                    }
                    Plugin.Log.LogInfo($"[QueenSyncManager] Remote character HP updated: {newHp}/{maxHp}");
                }
            }
            else if (type == PacketType.PlayerProfileSync)
            {
                string nick = reader.GetString();
                bool hasCustomColor = reader.GetBool();
                string hex = reader.GetString();
                string remoteSkin = reader.AvailableBytes > 0 ? reader.GetString() : string.Empty;

                RemoteNickname = SanitizeNickname(nick);
                if (hasCustomColor && !string.IsNullOrEmpty(hex) &&
                    ColorUtility.TryParseHtmlString("#" + hex.TrimStart('#'), out Color parsedColor))
                {
                    RemoteHasCustomColor = true;
                    RemoteTagColor = parsedColor;
                }
                else
                {
                    RemoteHasCustomColor = false;
                    RemoteTagColor = Color.white;
                }

                bool skinChanged = !string.Equals(RemoteSkinJson, remoteSkin, StringComparison.Ordinal);
                RemoteSkinJson = remoteSkin;
                if (RemoteCharacter != null && !string.IsNullOrEmpty(RemoteSkinJson) && (skinChanged || !_remoteSkinApplied))
                {
                    ApplySkinJsonToQueen(RemoteCharacter, RemoteSkinJson);
                    _remoteSkinApplied = true;
                }

                Plugin.Log.LogInfo($"[QueenSyncManager] Remote profile updated: nick='{RemoteNickname}', customColor={RemoteHasCustomColor} (#{hex}), hasSkin={!string.IsNullOrEmpty(RemoteSkinJson)}");
            }
            else if (type == PacketType.SessionDefeat)
            {
                int defeatKey = reader.AvailableBytes >= 4 ? reader.GetInt() : 0;
                if (!IsDefeated)
                {
                    IsDefeated = true;
                    TriggerLocalDefeat(defeatKey);
                }
            }
            else if (type == PacketType.PlayerProgressSync)
            {
                HandlePlayerProgressPacket(reader);
            }
        }

        private void HandleConnected()
        {
            SetupQueens();
            SendLocalProfile();
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsClient)
            {
                SaveLoadConfigure.USE_AUTOSAVE = false;
                Plugin.Log.LogInfo("[QueenSyncManager] Client connected: Auto-save disabled to protect local saves.");
            }
        }

        private void HandleDisconnected()
        {
            Plugin.Log.LogInfo("[QueenSyncManager] Disconnected. Cleaning up characters to prevent duplication on reconnect.");

            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsHost)
            {
                SaveHostPlayer2ProgressImmediate();
            }

            // BUG FIX #1: Destroy Player2Worker GameObject cleanly to prevent duplication or dangling MEC coroutines
            if (Player2Worker != null && Player2Worker.gameObject != null)
            {
                Plugin.Log.LogInfo("[QueenSyncManager] Destroying Player2Worker GameObject.");
                SafeDestroyWorker(Player2Worker);
            }

            // Clean up RemoteController component
            if (RemoteController != null)
            {
                Destroy(RemoteController);
            }

            // Clear all references
            LocalCharacter = null;
            RemoteCharacter = null;
            RemoteController = null;
            Player2Worker = null;
            _originalHostQueen = null;
            IsLocalDowned = false;
            IsRemoteDowned = false;
            IsDefeated = false;
            IsApplyingDefeat = false;
            RemoteNickname = string.Empty;
            RemoteHasCustomColor = false;
            RemoteTagColor = Color.white;
            RemoteSkinJson = string.Empty;
            _remoteSkinApplied = false;
            _hostCachedPlayer2Progress = null;
            _clientProgressReady = false;
            _localProgressDirty = false;
            _localProgressUrgent = false;
            _clientGrantedProsperityLevel = 1;
            _lastLocalPosition = Vector3.zero;
            _lastRemotePosition = Vector3.zero;
            _pendingSceneLoad = false;
            SaveLoadConfigure.USE_AUTOSAVE = true;
        }

        private void OnGUI()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;

            Camera cam = Camera.main;
            if (cam == null) return;

            GUIStyle labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };

            // Draw Host Queen Tag
            if (HostQueen != null && HostQueen.gameObject.activeSelf)
            {
                bool isLocal = CoopNetManager.Instance.IsHost;
                string baseName = isLocal ? GetLocalDisplayName(true) : GetRemoteDisplayName(true);
                string text = isLocal ? $"{baseName} (You)" : baseName;
                bool isDowned = RemoteCharacter == HostQueen && IsRemoteDowned;
                Color tagColor = isDowned ? Color.red : GetHostTagColor();
                DrawCharacterWorldTag(cam, HostQueen, isDowned ? $"{text} [DOWNED - HOLD E]" : text, tagColor, labelStyle);
            }

            // Draw Player 2 Worker Rat Tag
            if (Player2Worker != null && Player2Worker.gameObject.activeSelf)
            {
                bool isLocal = CoopNetManager.Instance.IsClient;
                string baseName = isLocal ? GetLocalDisplayName(true) : GetRemoteDisplayName(true);
                string text = isLocal ? $"{baseName} (You)" : baseName;
                bool isDowned = RemoteCharacter == Player2Worker && IsRemoteDowned;
                Color tagColor = isDowned ? Color.red : GetClientTagColor();
                DrawCharacterWorldTag(cam, Player2Worker, isDowned ? $"{text} [DOWNED - HOLD E]" : text, tagColor, labelStyle);

                // Draw Revive Bar if Remote Character is downed and local is channeling
                if (IsRemoteDowned && _reviveProgress > 0f && RemoteCharacter != null)
                {
                    Vector3 screenPos = cam.WorldToScreenPoint(RemoteCharacter.transform.position + new Vector3(0, 1.6f, 0));
                    if (screenPos.z > 0)
                    {
                        float barWidth = 140f;
                        float barHeight = 12f;
                        float x = screenPos.x - (barWidth / 2);
                        float y = Screen.height - screenPos.y;

                        GUI.Box(new Rect(x, y, barWidth, barHeight), GUIContent.none);
                        float progressWidth = (barWidth - 4) * (_reviveProgress / REVIVE_DURATION);
                        Color oldColor = GUI.color;
                        GUI.color = Color.green;
                        GUI.DrawTexture(new Rect(x + 2, y + 2, progressWidth, barHeight - 4), Texture2D.whiteTexture);
                        GUI.color = oldColor;
                    }
                }
            }
        }

        private void DrawCharacterWorldTag(Camera cam, T_Queen character, string text, Color color, GUIStyle style)
        {
            Vector3 screenPos = cam.WorldToScreenPoint(character.transform.position + new Vector3(0, 2.0f, 0));
            if (screenPos.z > 0)
            {
                float x = screenPos.x - 160;
                float y = Screen.height - screenPos.y;
                Color oldColor = GUI.contentColor;
                GUI.contentColor = color;
                GUI.Label(new Rect(x, y, 320, 25), text, style);
                GUI.contentColor = oldColor;
            }
        }

        private void OnDestroy()
        {
            if (CoopNetManager.Instance != null)
            {
                CoopNetManager.Instance.OnPacketReceivedEvent -= HandlePacket;
                CoopNetManager.Instance.OnConnectedEvent -= HandleConnected;
                CoopNetManager.Instance.OnDisconnectedEvent -= HandleDisconnected;
            }

            // BUG FIX #3: Unsubscribe from scene events
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;
            UnityEngine.SceneManagement.SceneManager.sceneUnloaded -= OnSceneUnloaded;
        }

        // BUG FIX #3: Save positions before scene unload
        private void OnSceneUnloaded(UnityEngine.SceneManagement.Scene scene)
        {
            if (scene.name != SceneConfigure.SCENE_GAME) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;

            // Save current positions before scene unload
            if (LocalCharacter != null)
            {
                _lastLocalPosition = LocalCharacter.transform.position;
                Plugin.Log.LogInfo($"[QueenSyncManager] Saved local position before scene unload: {_lastLocalPosition}");
            }
            if (RemoteCharacter != null)
            {
                _lastRemotePosition = RemoteCharacter.transform.position;
            }
            _pendingSceneLoad = true;
        }

        // BUG FIX #3: Restore positions after scene load
        private void OnSceneLoaded(UnityEngine.SceneManagement.Scene scene, UnityEngine.SceneManagement.LoadSceneMode mode)
        {
            if (!_pendingSceneLoad || CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;

            // Ignore intermediate LoadingScene or TitleScene; only restore in GameScene
            if (scene.name != SceneConfigure.SCENE_GAME) return;

            Plugin.Log.LogInfo($"[QueenSyncManager] Scene loaded: {scene.name}. Restoring character positions...");

            // Give the game a frame to initialize before restoring positions
            StartCoroutine(RestorePositionsAfterSceneLoad());
        }

        private System.Collections.IEnumerator RestorePositionsAfterSceneLoad()
        {
            // Wait using unscaled realtime (since Time.timeScale may be 0f during pause)
            yield return new WaitForSecondsRealtime(0.5f);

            while (SaveTransferManager.IsWorldLoading)
            {
                yield return new WaitForSecondsRealtime(0.2f);
            }

            // Re-setup queens after scene load
            SetupQueens();

            // Restore saved positions
            if (LocalCharacter != null && _lastLocalPosition != Vector3.zero)
            {
                LocalCharacter.transform.position = _lastLocalPosition;
                Plugin.Log.LogInfo($"[QueenSyncManager] Restored local character position: {_lastLocalPosition}");

                // Notify camera
                if (GameMgr.Instance?._CamMgr != null)
                {
                    GameMgr.Instance._CamMgr.Tf_Update(_lastLocalPosition);
                }

                // Send position to remote player
                if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected)
                {
                    NetDataWriter writer = new NetDataWriter();
                    writer.Put(_lastLocalPosition.x);
                    writer.Put(_lastLocalPosition.y);
                    writer.Put(_lastLocalPosition.z);
                    CoopNetManager.Instance.SendPacket(PacketType.SceneTransition, writer, DeliveryMethod.ReliableOrdered);
                }
            }

            _pendingSceneLoad = false;
        }

        private void OnApplicationQuit()
        {
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsHost)
            {
                SaveHostPlayer2ProgressImmediate();
            }
        }

        #region Player 2 Progression & Per-World Host Persistence

        private sealed class Player2ProgressData
        {
            public int Power = 3;
            public int Dex = 3;
            public int Int = 3;
            public float PowerExp;
            public float DexExp;
            public float IntExp;
            public int AbilityPoints;
            public int GrantedProsperityLevel = 1;
            public List<int> AbilityIds = new List<int>();
            public bool IsSkillActivate;
            public int PassiveSkillIndex = -1;
            public int ActiveSkillIndex = -1;
            public float SkillVarTime;
            public float SkillFillAmount;
            public int WeaponId = -1;
            public int ClothesId = -1;
            public int AccessoryId = -1;
            public bool WeaponOn;
            public List<int> MyWeapons = new List<int>();
            public List<int> MyClothes = new List<int>();
            public List<int> MyAccessories = new List<int>();
            public float CurHP = -1f;
            public float Fatigue = 70f;

            public static Player2ProgressData CaptureFromQueen(T_Queen queen, int grantedProsperityLevel, bool includeHudSkill)
            {
                var data = new Player2ProgressData
                {
                    Power = Mathf.Max(1, queen.m_Power),
                    Dex = Mathf.Max(1, queen.m_Dex),
                    Int = Mathf.Max(1, queen.m_Int),
                    PowerExp = Mathf.Max(0f, queen.m_PowerExp),
                    DexExp = Mathf.Max(0f, queen.m_DexExp),
                    IntExp = Mathf.Max(0f, queen.m_IntExp),
                    AbilityPoints = Mathf.Max(0, queen.m_QueenAbilityPoint),
                    GrantedProsperityLevel = Mathf.Max(1, grantedProsperityLevel),
                    IsSkillActivate = queen.IsSkillActivate,
                    PassiveSkillIndex = queen.m_PassiveSkill != null ? queen.m_PassiveSkill.Index : -1,
                    ActiveSkillIndex = (includeHudSkill && queen.m_SkillKey != null && queen.m_SkillKey.m_ActiveSkill != null)
                        ? queen.m_SkillKey.m_ActiveSkill.Index
                        : -1,
                    SkillVarTime = (includeHudSkill && queen.m_SkillKey != null) ? queen.m_SkillKey.m_VarTime : 0f,
                    SkillFillAmount = (includeHudSkill && queen.m_SkillKey != null && queen.m_SkillKey.Img_BackGauge != null)
                        ? queen.m_SkillKey.Img_BackGauge.fillAmount
                        : 0f,
                    WeaponId = queen.m_WeaponInfo != null ? queen.m_WeaponInfo.Index : -1,
                    ClothesId = queen.m_ClothesInfo != null ? queen.m_ClothesInfo.Index : -1,
                    AccessoryId = queen.m_AccessoryInfo != null ? queen.m_AccessoryInfo.Index : -1,
                    WeaponOn = queen.m_WeaponOn,
                    CurHP = queen.m_CurHP,
                    Fatigue = Mathf.Clamp(queen.m_Fatigue, 0f, 100f)
                };

                if (queen.List_QueenAbility != null)
                {
                    for (int i = 0; i < queen.List_QueenAbility.Count; i++)
                    {
                        var info = queen.List_QueenAbility[i];
                        if (info != null && !data.AbilityIds.Contains(info.Index))
                        {
                            data.AbilityIds.Add(info.Index);
                        }
                    }
                }
                if (queen.List_MyWeapon != null) data.MyWeapons.AddRange(queen.List_MyWeapon);
                if (queen.List_MyClothes != null) data.MyClothes.AddRange(queen.List_MyClothes);
                if (queen.List_MyAccessory != null) data.MyAccessories.AddRange(queen.List_MyAccessory);

                return data;
            }

            public Player2ProgressData Clone()
            {
                return new Player2ProgressData
                {
                    Power = Power,
                    Dex = Dex,
                    Int = Int,
                    PowerExp = PowerExp,
                    DexExp = DexExp,
                    IntExp = IntExp,
                    AbilityPoints = AbilityPoints,
                    GrantedProsperityLevel = GrantedProsperityLevel,
                    AbilityIds = new List<int>(AbilityIds),
                    IsSkillActivate = IsSkillActivate,
                    PassiveSkillIndex = PassiveSkillIndex,
                    ActiveSkillIndex = ActiveSkillIndex,
                    SkillVarTime = SkillVarTime,
                    SkillFillAmount = SkillFillAmount,
                    WeaponId = WeaponId,
                    ClothesId = ClothesId,
                    AccessoryId = AccessoryId,
                    WeaponOn = WeaponOn,
                    MyWeapons = new List<int>(MyWeapons),
                    MyClothes = new List<int>(MyClothes),
                    MyAccessories = new List<int>(MyAccessories),
                    CurHP = CurHP,
                    Fatigue = Fatigue
                };
            }

            private static void WriteIntList(NetDataWriter writer, List<int> list)
            {
                int count = Mathf.Min(list.Count, 256);
                writer.Put(count);
                for (int i = 0; i < count; i++) writer.Put(list[i]);
            }

            private static void ReadIntList(NetDataReader reader, List<int> dest)
            {
                dest.Clear();
                if (reader.AvailableBytes < 4) return;
                int count = Mathf.Clamp(reader.GetInt(), 0, 256);
                for (int i = 0; i < count && reader.AvailableBytes >= 4; i++)
                {
                    int id = reader.GetInt();
                    if (!dest.Contains(id)) dest.Add(id);
                }
            }

            private static string SerializeIntList(List<int> list) => string.Join(",", list);

            private static void ParseIntList(string val, List<int> dest)
            {
                dest.Clear();
                if (string.IsNullOrEmpty(val)) return;
                string[] parts = val.Split(',');
                for (int i = 0; i < parts.Length; i++)
                {
                    if (int.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) && !dest.Contains(id))
                    {
                        dest.Add(id);
                    }
                }
            }

            public void Serialize(NetDataWriter writer)
            {
                writer.Put(Power);
                writer.Put(Dex);
                writer.Put(Int);
                writer.Put(PowerExp);
                writer.Put(DexExp);
                writer.Put(IntExp);
                writer.Put(AbilityPoints);
                writer.Put(GrantedProsperityLevel);
                WriteIntList(writer, AbilityIds);
                writer.Put(IsSkillActivate);
                writer.Put(PassiveSkillIndex);
                writer.Put(ActiveSkillIndex);
                writer.Put(SkillVarTime);
                writer.Put(SkillFillAmount);
                writer.Put(WeaponId);
                writer.Put(ClothesId);
                writer.Put(AccessoryId);
                writer.Put(WeaponOn);
                WriteIntList(writer, MyWeapons);
                WriteIntList(writer, MyClothes);
                WriteIntList(writer, MyAccessories);
                writer.Put(CurHP);
                writer.Put(Fatigue);
            }

            public static Player2ProgressData Deserialize(NetDataReader reader)
            {
                var data = new Player2ProgressData
                {
                    Power = Mathf.Max(1, reader.GetInt()),
                    Dex = Mathf.Max(1, reader.GetInt()),
                    Int = Mathf.Max(1, reader.GetInt()),
                    PowerExp = Mathf.Max(0f, reader.GetFloat()),
                    DexExp = Mathf.Max(0f, reader.GetFloat()),
                    IntExp = Mathf.Max(0f, reader.GetFloat()),
                    AbilityPoints = Mathf.Max(0, reader.GetInt()),
                    GrantedProsperityLevel = Mathf.Max(1, reader.GetInt())
                };

                ReadIntList(reader, data.AbilityIds);

                if (reader.AvailableBytes >= 17)
                {
                    data.IsSkillActivate = reader.GetBool();
                    data.PassiveSkillIndex = reader.GetInt();
                    data.ActiveSkillIndex = reader.GetInt();
                    data.SkillVarTime = reader.GetFloat();
                    data.SkillFillAmount = reader.GetFloat();
                }

                if (reader.AvailableBytes >= 13)
                {
                    data.WeaponId = reader.GetInt();
                    data.ClothesId = reader.GetInt();
                    data.AccessoryId = reader.GetInt();
                    data.WeaponOn = reader.GetBool();
                    ReadIntList(reader, data.MyWeapons);
                    ReadIntList(reader, data.MyClothes);
                    ReadIntList(reader, data.MyAccessories);
                }

                if (reader.AvailableBytes >= 8)
                {
                    data.CurHP = reader.GetFloat();
                    data.Fatigue = Mathf.Clamp(reader.GetFloat(), 0f, 100f);
                }

                return data;
            }

            public string ToStorageText()
            {
                var sb = new StringBuilder();
                sb.Append("Power=").AppendLine(Power.ToString(CultureInfo.InvariantCulture));
                sb.Append("Dex=").AppendLine(Dex.ToString(CultureInfo.InvariantCulture));
                sb.Append("Int=").AppendLine(Int.ToString(CultureInfo.InvariantCulture));
                sb.Append("PowerExp=").AppendLine(PowerExp.ToString("R", CultureInfo.InvariantCulture));
                sb.Append("DexExp=").AppendLine(DexExp.ToString("R", CultureInfo.InvariantCulture));
                sb.Append("IntExp=").AppendLine(IntExp.ToString("R", CultureInfo.InvariantCulture));
                sb.Append("AbilityPoints=").AppendLine(AbilityPoints.ToString(CultureInfo.InvariantCulture));
                sb.Append("GrantedProsperityLevel=").AppendLine(GrantedProsperityLevel.ToString(CultureInfo.InvariantCulture));
                sb.Append("AbilityIds=").AppendLine(SerializeIntList(AbilityIds));
                sb.Append("IsSkillActivate=").AppendLine(IsSkillActivate ? "1" : "0");
                sb.Append("PassiveSkillIndex=").AppendLine(PassiveSkillIndex.ToString(CultureInfo.InvariantCulture));
                sb.Append("ActiveSkillIndex=").AppendLine(ActiveSkillIndex.ToString(CultureInfo.InvariantCulture));
                sb.Append("SkillVarTime=").AppendLine(SkillVarTime.ToString("R", CultureInfo.InvariantCulture));
                sb.Append("SkillFillAmount=").AppendLine(SkillFillAmount.ToString("R", CultureInfo.InvariantCulture));
                sb.Append("WeaponId=").AppendLine(WeaponId.ToString(CultureInfo.InvariantCulture));
                sb.Append("ClothesId=").AppendLine(ClothesId.ToString(CultureInfo.InvariantCulture));
                sb.Append("AccessoryId=").AppendLine(AccessoryId.ToString(CultureInfo.InvariantCulture));
                sb.Append("WeaponOn=").AppendLine(WeaponOn ? "1" : "0");
                sb.Append("MyWeapons=").AppendLine(SerializeIntList(MyWeapons));
                sb.Append("MyClothes=").AppendLine(SerializeIntList(MyClothes));
                sb.Append("MyAccessories=").AppendLine(SerializeIntList(MyAccessories));
                sb.Append("CurHP=").AppendLine(CurHP.ToString("R", CultureInfo.InvariantCulture));
                sb.Append("Fatigue=").AppendLine(Fatigue.ToString("R", CultureInfo.InvariantCulture));
                return sb.ToString();
            }

            public static Player2ProgressData? TryFromStorageText(string text)
            {
                if (string.IsNullOrWhiteSpace(text)) return null;
                var data = new Player2ProgressData();
                bool hasAnyField = false;

                string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < lines.Length; i++)
                {
                    int eq = lines[i].IndexOf('=');
                    if (eq <= 0) continue;
                    string key = lines[i].Substring(0, eq).Trim();
                    string val = lines[i].Substring(eq + 1).Trim();
                    hasAnyField = true;

                    switch (key)
                    {
                        case "Power": if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p)) data.Power = Mathf.Max(1, p); break;
                        case "Dex": if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int d)) data.Dex = Mathf.Max(1, d); break;
                        case "Int": if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv)) data.Int = Mathf.Max(1, iv); break;
                        case "PowerExp": if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float pe)) data.PowerExp = Mathf.Max(0f, pe); break;
                        case "DexExp": if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float de)) data.DexExp = Mathf.Max(0f, de); break;
                        case "IntExp": if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float ie)) data.IntExp = Mathf.Max(0f, ie); break;
                        case "AbilityPoints": if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ap)) data.AbilityPoints = Mathf.Max(0, ap); break;
                        case "GrantedProsperityLevel": if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gp)) data.GrantedProsperityLevel = Mathf.Max(1, gp); break;
                        case "IsSkillActivate": data.IsSkillActivate = (val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase)); break;
                        case "PassiveSkillIndex": if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ps)) data.PassiveSkillIndex = ps; break;
                        case "ActiveSkillIndex": if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int acs)) data.ActiveSkillIndex = acs; break;
                        case "SkillVarTime": if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float sv)) data.SkillVarTime = sv; break;
                        case "SkillFillAmount": if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float sf)) data.SkillFillAmount = sf; break;
                        case "WeaponId": if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int wi)) data.WeaponId = wi; break;
                        case "ClothesId": if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ci)) data.ClothesId = ci; break;
                        case "AccessoryId": if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ai)) data.AccessoryId = ai; break;
                        case "WeaponOn": data.WeaponOn = (val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase)); break;
                        case "CurHP": if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float hp)) data.CurHP = hp; break;
                        case "Fatigue": if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float ft)) data.Fatigue = Mathf.Clamp(ft, 0f, 100f); break;
                        case "AbilityIds": ParseIntList(val, data.AbilityIds); break;
                        case "MyWeapons": ParseIntList(val, data.MyWeapons); break;
                        case "MyClothes": ParseIntList(val, data.MyClothes); break;
                        case "MyAccessories": ParseIntList(val, data.MyAccessories); break;
                    }
                }

                return hasAnyField ? data : null;
            }
        }

        private static Player2ProgressData CreateFreshPlayer2Progress(int currentProsperityLevel)
        {
            int pros = Mathf.Max(1, currentProsperityLevel);
            var fresh = new Player2ProgressData
            {
                Power = 3,
                Dex = 3,
                Int = 3,
                AbilityPoints = Mathf.Max(0, pros - 1),
                GrantedProsperityLevel = pros
            };

            var db = GameMgr.Instance?._DB_Mgr;
            if (db != null)
            {
                if (db.List_WeaponDB != null && db.List_WeaponDB.Count > 0 && db.List_WeaponDB[0] != null)
                {
                    fresh.WeaponId = db.List_WeaponDB[0].Index;
                    fresh.MyWeapons.Add(fresh.WeaponId);
                }
                if (db.List_ClothesDB != null && db.List_ClothesDB.Count > 0 && db.List_ClothesDB[0] != null)
                {
                    fresh.ClothesId = db.List_ClothesDB[0].Index;
                    fresh.MyClothes.Add(fresh.ClothesId);
                }
                if (db.List_AccessoryDB != null && db.List_AccessoryDB.Count > 0 && db.List_AccessoryDB[0] != null)
                {
                    fresh.AccessoryId = db.List_AccessoryDB[0].Index;
                    fresh.MyAccessories.Add(fresh.AccessoryId);
                }
            }

            return fresh;
        }

        private void InitializePlayer2ProgressOnSetup()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;

            if (CoopNetManager.Instance.IsHost)
            {
                int prosLevel = Mathf.Max(1, GameMgr.Instance?._ProsperityUI?.m_Level ?? 1);
                Player2ProgressData progress = _hostCachedPlayer2Progress ?? LoadPlayer2ProgressFromDisk() ?? CreateFreshPlayer2Progress(prosLevel);

                if (prosLevel > progress.GrantedProsperityLevel)
                {
                    progress.AbilityPoints += (prosLevel - progress.GrantedProsperityLevel);
                    progress.GrantedProsperityLevel = prosLevel;
                }

                if (Player2Worker != null)
                {
                    ApplyProgressToQueen(Player2Worker, progress, isLocalHUD: false);
                }

                _hostCachedPlayer2Progress = progress.Clone();
                SavePlayer2ProgressToDisk(progress);
                SendPlayerProgressPacket(isRequest: false, progress, urgent: true);
            }
            else if (CoopNetManager.Instance.IsClient)
            {
                if (!_clientProgressReady)
                {
                    _localProgressDirty = false;
                    _localProgressUrgent = false;
                    SendPlayerProgressPacket(isRequest: true, null, urgent: false);
                }
            }
        }

        public void MarkLocalProgressDirty(bool urgent)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (!_clientProgressReady || LocalCharacter == null) return;

            _localProgressDirty = true;
            if (urgent) _localProgressUrgent = true;
        }

        public void GrantPlayer2ProsperityPoints(int newProsperityLevel)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (!_clientProgressReady || LocalCharacter == null) return;
            if (newProsperityLevel <= _clientGrantedProsperityLevel) return;

            int delta = newProsperityLevel - _clientGrantedProsperityLevel;
            LocalCharacter.m_QueenAbilityPoint += delta;
            _clientGrantedProsperityLevel = newProsperityLevel;
            MarkLocalProgressDirty(urgent: true);
            Plugin.Log.LogInfo($"[QueenSyncManager] Granted +{delta} perk point(s) to Player 2 at Prosperity Level {newProsperityLevel}.");
        }

        private void FlushLocalProgressIfNeeded()
        {
            if (!_localProgressDirty || !_clientProgressReady) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (LocalCharacter == null) return;

            float interval = _localProgressUrgent ? 0f : 2.0f;
            if (Time.unscaledTime - _lastProgressSendTime < interval) return;

            _lastProgressSendTime = Time.unscaledTime;
            bool urgent = _localProgressUrgent;
            _localProgressDirty = false;
            _localProgressUrgent = false;

            var snapshot = Player2ProgressData.CaptureFromQueen(LocalCharacter, _clientGrantedProsperityLevel, includeHudSkill: true);
            SendPlayerProgressPacket(isRequest: false, snapshot, urgent);
        }

        public void SaveHostPlayer2ProgressImmediate()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading) return;

            int prosLevel = Mathf.Max(1, GameMgr.Instance?._ProsperityUI?.m_Level ?? 1);
            Player2ProgressData? toSave = null;

            if (Player2Worker != null && Player2Worker.gameObject != null)
            {
                int granted = _hostCachedPlayer2Progress != null ? Mathf.Max(_hostCachedPlayer2Progress.GrantedProsperityLevel, prosLevel) : prosLevel;
                toSave = Player2ProgressData.CaptureFromQueen(Player2Worker, granted, includeHudSkill: false);
                if (_hostCachedPlayer2Progress != null)
                {
                    toSave.IsSkillActivate = _hostCachedPlayer2Progress.IsSkillActivate;
                    toSave.PassiveSkillIndex = _hostCachedPlayer2Progress.PassiveSkillIndex;
                    toSave.ActiveSkillIndex = _hostCachedPlayer2Progress.ActiveSkillIndex;
                    toSave.SkillVarTime = _hostCachedPlayer2Progress.SkillVarTime;
                    toSave.SkillFillAmount = _hostCachedPlayer2Progress.SkillFillAmount;
                }
                _hostCachedPlayer2Progress = toSave.Clone();
            }
            else if (_hostCachedPlayer2Progress != null)
            {
                toSave = _hostCachedPlayer2Progress.Clone();
            }

            if (toSave != null)
            {
                SavePlayer2ProgressToDisk(toSave);
                _lastHostDiskSaveTime = Time.unscaledTime;
            }
        }

        private void SendPlayerProgressPacket(bool isRequest, Player2ProgressData? data, bool urgent)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(isRequest);
            if (!isRequest && data != null)
            {
                data.Serialize(writer);
                writer.Put(urgent);
            }
            CoopNetManager.Instance.SendPacket(PacketType.PlayerProgressSync, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandlePlayerProgressPacket(NetDataReader reader)
        {
            if (reader.AvailableBytes < 1 || CoopNetManager.Instance == null) return;
            bool isRequest = reader.GetBool();

            if (CoopNetManager.Instance.IsHost)
            {
                int prosLevel = Mathf.Max(1, GameMgr.Instance?._ProsperityUI?.m_Level ?? 1);
                if (isRequest)
                {
                    Player2ProgressData response = _hostCachedPlayer2Progress ?? LoadPlayer2ProgressFromDisk() ?? CreateFreshPlayer2Progress(prosLevel);
                    if (prosLevel > response.GrantedProsperityLevel)
                    {
                        response.AbilityPoints += (prosLevel - response.GrantedProsperityLevel);
                        response.GrantedProsperityLevel = prosLevel;
                    }
                    if (Player2Worker != null)
                    {
                        ApplyProgressToQueen(Player2Worker, response, isLocalHUD: false);
                    }
                    _hostCachedPlayer2Progress = response.Clone();
                    SendPlayerProgressPacket(isRequest: false, response, urgent: true);
                    return;
                }

                if (reader.AvailableBytes < 32) return;
                Player2ProgressData incoming = Player2ProgressData.Deserialize(reader);
                bool urgent = reader.AvailableBytes >= 1 && reader.GetBool();

                if (Player2Worker != null)
                {
                    ApplyProgressToQueen(Player2Worker, incoming, isLocalHUD: false);
                }
                _hostCachedPlayer2Progress = incoming.Clone();

                if (urgent || Time.unscaledTime - _lastHostDiskSaveTime >= 5f)
                {
                    SavePlayer2ProgressToDisk(incoming);
                    _lastHostDiskSaveTime = Time.unscaledTime;
                }
            }
            else if (CoopNetManager.Instance.IsClient)
            {
                if (isRequest || reader.AvailableBytes < 32) return;
                Player2ProgressData authoritative = Player2ProgressData.Deserialize(reader);

                if (LocalCharacter != null)
                {
                    ApplyProgressToQueen(LocalCharacter, authoritative, isLocalHUD: true);
                }
                _clientGrantedProsperityLevel = Mathf.Max(1, authoritative.GrantedProsperityLevel);
                _clientProgressReady = true;
                _localProgressDirty = false;
                _localProgressUrgent = false;

                Plugin.Log.LogInfo($"[QueenSyncManager] Client applied Player 2 progress: P={authoritative.Power} D={authoritative.Dex} I={authoritative.Int}, Pts={authoritative.AbilityPoints}, Perks={authoritative.AbilityIds.Count}, Skill=({authoritative.PassiveSkillIndex}/{authoritative.ActiveSkillIndex})");
            }
        }

        private void ApplyProgressToQueen(T_Queen queen, Player2ProgressData data, bool isLocalHUD)
        {
            if (queen == null) return;

            bool prevApplying = IsApplyingPlayer2Progress;
            IsApplyingPlayer2Progress = true;
            try
            {
                if (queen.List_QueenAbility != null)
                {
                    while (queen.List_QueenAbility.Count > 0)
                    {
                        var item = queen.List_QueenAbility[0];
                        if (item == null)
                        {
                            queen.List_QueenAbility.RemoveAt(0);
                            continue;
                        }
                        if (!queen.RemoveQueenAbility(item.Index))
                        {
                            queen.List_QueenAbility.RemoveAt(0);
                        }
                    }
                }

                queen.m_Power = data.Power;
                queen.m_Dex = data.Dex;
                queen.m_Int = data.Int;
                queen.m_PowerExp = data.PowerExp;
                queen.m_DexExp = data.DexExp;
                queen.m_IntExp = data.IntExp;

                var db = GameMgr.Instance?._DB_Mgr;
                if (db != null)
                {
                    if (data.MyWeapons.Count > 0 || data.WeaponId >= 0)
                    {
                        queen.List_MyWeapon = new List<int>(data.MyWeapons);
                        queen.m_WeaponInfo = data.WeaponId >= 0 ? db.List_WeaponDB?.Find(x => x != null && x.Index == data.WeaponId) : null;
                        if (queen.m_WeaponInfo != null && !queen.List_MyWeapon.Contains(queen.m_WeaponInfo.Index))
                            queen.List_MyWeapon.Add(queen.m_WeaponInfo.Index);
                    }
                    if (data.MyClothes.Count > 0 || data.ClothesId >= 0)
                    {
                        queen.List_MyClothes = new List<int>(data.MyClothes);
                        queen.m_ClothesInfo = data.ClothesId >= 0 ? db.List_ClothesDB?.Find(x => x != null && x.Index == data.ClothesId) : null;
                        if (queen.m_ClothesInfo != null && !queen.List_MyClothes.Contains(queen.m_ClothesInfo.Index))
                            queen.List_MyClothes.Add(queen.m_ClothesInfo.Index);
                    }
                    if (data.MyAccessories.Count > 0 || data.AccessoryId >= 0)
                    {
                        queen.List_MyAccessory = new List<int>(data.MyAccessories);
                        queen.m_AccessoryInfo = data.AccessoryId >= 0 ? db.List_AccessoryDB?.Find(x => x != null && x.Index == data.AccessoryId) : null;
                        if (queen.m_AccessoryInfo != null && !queen.List_MyAccessory.Contains(queen.m_AccessoryInfo.Index))
                            queen.List_MyAccessory.Add(queen.m_AccessoryInfo.Index);
                    }
                }

                var abilityDb = db?.m_QueenAbilityDB?._list;
                if (abilityDb != null)
                {
                    for (int i = 0; i < data.AbilityIds.Count; i++)
                    {
                        int id = data.AbilityIds[i];
                        var info = abilityDb.Find(x => x != null && x.Index == id);
                        if (info != null)
                        {
                            queen.AddQueenAbility(info, _alarm: false);
                        }
                    }
                }

                queen.m_QueenAbilityPoint = Mathf.Max(0, data.AbilityPoints);
                queen.PDI_Calculate();
                queen.m_Fatigue = Mathf.Clamp(data.Fatigue, 0f, 100f);

                float maxHp = queen.GetMaxHP();
                queen.m_CurHP = data.CurHP > 0f ? Mathf.Clamp(data.CurHP, 1f, maxHp) : maxHp;
                queen.m_UnitHP?.UpdateHp(maxHp > 0f ? queen.m_CurHP / maxHp : 1f);

                if (isLocalHUD)
                {
                    queen.m_WeaponOn = data.WeaponOn;
                    if (queen.m_WeaponInfo != null && queen.m_WeaponOn)
                    {
                        queen.WeaponUpdate(Helpers.StringToEnum<WeaponName>(queen.m_WeaponInfo.Name), ShieldName.None);
                    }
                    queen.m_HotKey_Weapon?.WeaponSet(queen.m_WeaponOn);
                    queen.m_HotKey_Weapon?.Refresh();

                    if (data.IsSkillActivate && data.PassiveSkillIndex >= 0 && data.ActiveSkillIndex >= 0)
                    {
                        queen.SkillEquip(data.PassiveSkillIndex, data.ActiveSkillIndex, _init: false);
                        if (queen.m_SkillKey != null)
                        {
                            queen.m_SkillKey.m_VarTime = data.SkillVarTime;
                            if (queen.m_SkillKey.Img_BackGauge != null)
                            {
                                queen.m_SkillKey.Img_BackGauge.fillAmount = data.SkillFillAmount;
                            }
                        }
                        queen.QueenSkillEnableCheck();
                    }
                    else
                    {
                        queen.SkillEquip(-1, -1, _init: true);
                        if (queen.m_SkillKey != null)
                        {
                            queen.m_SkillKey.SkillLock();
                        }
                    }
                }
                else
                {
                    // Never call SkillEquip or HotKeySlot on Host's Player2Worker because its HUD refs point to Host's HUD
                    if (data.IsSkillActivate && data.PassiveSkillIndex >= 0 && db != null)
                    {
                        queen.m_PassiveSkill = db.FindAbilityInfo(data.PassiveSkillIndex);
                        queen.IsSkillActivate = queen.m_PassiveSkill != null;
                    }
                    else
                    {
                        queen.m_PassiveSkill = null;
                        queen.IsSkillActivate = false;
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[QueenSyncManager] Error applying Player 2 progress: {ex.Message}");
            }
            finally
            {
                IsApplyingPlayer2Progress = prevApplying;
            }
        }

        private static string GetWorldProgressFilePath()
        {
            string seed = string.Empty;
            string kingdom = string.Empty;
            string fileName = string.Empty;

            try
            {
                if (PlayDataMgr.Instance != null)
                {
                    seed = PlayDataMgr.Instance.StartSettingsData.Seed ?? string.Empty;
                    kingdom = PlayDataMgr.Instance.StartSettingsData.KingdomName ?? string.Empty;
                    fileName = PlayDataMgr.Instance.m_GameData?.FileName ?? string.Empty;
                }
            }
            catch { }

            string rawKey = !string.IsNullOrEmpty(seed) ? $"{seed}|{kingdom}" : (!string.IsNullOrEmpty(fileName) ? fileName : "DefaultWorld");
            string hashHex;
            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(rawKey));
                var hexSb = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                {
                    hexSb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
                }
                hashHex = hexSb.ToString();
            }

            string prefixSource = !string.IsNullOrEmpty(kingdom) ? kingdom : fileName;
            var safePrefix = new StringBuilder();
            if (!string.IsNullOrEmpty(prefixSource))
            {
                for (int i = 0; i < prefixSource.Length && safePrefix.Length < 20; i++)
                {
                    char c = prefixSource[i];
                    if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                        safePrefix.Append(c);
                }
            }
            if (safePrefix.Length == 0) safePrefix.Append("World");

            string dir = Path.Combine(Application.persistentDataPath, "CoopPlayer2");
            return Path.Combine(dir, $"p2_{safePrefix}_{hashHex}.txt");
        }

        private static Player2ProgressData? LoadPlayer2ProgressFromDisk()
        {
            try
            {
                string path = GetWorldProgressFilePath();
                if (!File.Exists(path)) return null;

                string text = File.ReadAllText(path, Encoding.UTF8);
                var data = Player2ProgressData.TryFromStorageText(text);
                if (data != null)
                {
                    Plugin.Log.LogInfo($"[QueenSyncManager] Loaded Player 2 per-world progress from '{path}' (P={data.Power}, D={data.Dex}, I={data.Int}, Perks={data.AbilityIds.Count}, Pts={data.AbilityPoints}).");
                }
                return data;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[QueenSyncManager] Failed loading Player 2 progress from disk: {ex.Message}");
                return null;
            }
        }

        private static void SavePlayer2ProgressToDisk(Player2ProgressData data)
        {
            if (data == null) return;
            try
            {
                string path = GetWorldProgressFilePath();
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string tmp = path + ".tmp";
                File.WriteAllText(tmp, data.ToStorageText(), new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[QueenSyncManager] Failed saving Player 2 progress to disk: {ex.Message}");
            }
        }

        #endregion
    }
}
