using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using RatopiaCoop.Network;
using RatopiaUnitBrain.Data;
using RatopiaUnitBrain.Puppeteer;
using RatopiaUnitBrain.Registry;
using RatopiaUnitBrain.Sensor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RatopiaCoop.Sync
{
    public class CitizenSyncManager : MonoBehaviour
    {
        public static CitizenSyncManager Instance { get; private set; } = null!;

        public const byte DELTA_FORMAT_VERSION = 2;

        public static bool IsApplyingRemoteSpawn { get; private set; }
        public static bool IsApplyingRemoteCarry { get; private set; }
        public static int LastDroppedCarryUnitId { get; private set; }
        public static float LastDroppedCarryTime { get; private set; }

        public static void RecordLocalCarryDrop(int unitId)
        {
            if (unitId == 0) return;
            LastDroppedCarryUnitId = unitId;
            LastDroppedCarryTime = Time.unscaledTime;
        }

        public static void ClearLocalCarryDrop()
        {
            LastDroppedCarryUnitId = 0;
            LastDroppedCarryTime = 0f;
        }

        private readonly float _syncInterval = 0.08f; // ~12.5 Hz high-frequency snapshot stream
        private float _lastSyncTime;

        private readonly List<GameUnit> _validUnits = new List<GameUnit>(256);
        private readonly List<AnimalBody> _validAnimals = new List<AnimalBody>(64);
        private readonly List<T_Citizen> _pendingIdentityBatch = new List<T_Citizen>(32);
        private readonly Dictionary<long, float> _unitLastSeen = new Dictionary<long, float>();
        private readonly Dictionary<int, float> _animalLastSeen = new Dictionary<int, float>();
        private float _lastAnimalSweepTime;
        private readonly Dictionary<int, string> _sentCitizenIdentities = new Dictionary<int, string>();
        private readonly HashSet<int> _receivedAnimalIds = new HashSet<int>();
        private bool _loggedFormatMismatch;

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
                CoopNetManager.Instance.OnConnectedEvent += OnNetworkConnected;
                CoopNetManager.Instance.OnDisconnectedEvent += OnNetworkDisconnected;
            }

            SceneManager.sceneLoaded += OnSceneLoaded;

            // Automatically puppet any non-player unit registered while client is connected
            UnitRegistry.Instance.OnUnitRegistered += OnUnitRegistered;
            UnitRegistry.Instance.OnAnimalUnregistered += OnHostAnimalUnregistered;

            // Register Host Sensor event listeners
            BrainSensor.Instance.OnPathCommitted += OnHostPathCommitted;
            BrainSensor.Instance.OnTaskStarted += OnHostTaskStarted;
            BrainSensor.Instance.OnWorkGaugeUpdated += OnHostWorkGaugeUpdated;
            BrainSensor.Instance.OnBackpackChanged += OnHostBackpackChanged;
            BrainSensor.Instance.OnSpeechBubble += OnHostSpeechBubble;
            BrainSensor.Instance.OnAttackAction += OnHostAttackAction;
            BrainSensor.Instance.OnHunterAttackAction += OnHostHunterAttackAction;
            BrainSensor.Instance.OnUnitDamagedOrDied += OnHostUnitDamagedOrDied;
        }

        private void OnDestroy()
        {
            if (CoopNetManager.Instance != null)
            {
                CoopNetManager.Instance.OnPacketReceivedEvent -= HandlePacket;
                CoopNetManager.Instance.OnConnectedEvent -= OnNetworkConnected;
                CoopNetManager.Instance.OnDisconnectedEvent -= OnNetworkDisconnected;
            }

            SceneManager.sceneLoaded -= OnSceneLoaded;
            UnitRegistry.Instance.OnUnitRegistered -= OnUnitRegistered;
            UnitRegistry.Instance.OnAnimalUnregistered -= OnHostAnimalUnregistered;

            BrainSensor.Instance.OnPathCommitted -= OnHostPathCommitted;
            BrainSensor.Instance.OnTaskStarted -= OnHostTaskStarted;
            BrainSensor.Instance.OnWorkGaugeUpdated -= OnHostWorkGaugeUpdated;
            BrainSensor.Instance.OnBackpackChanged -= OnHostBackpackChanged;
            BrainSensor.Instance.OnSpeechBubble -= OnHostSpeechBubble;
            BrainSensor.Instance.OnAttackAction -= OnHostAttackAction;
            BrainSensor.Instance.OnHunterAttackAction -= OnHostHunterAttackAction;
            BrainSensor.Instance.OnUnitDamagedOrDied -= OnHostUnitDamagedOrDied;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (scene.name == SceneConfigure.SCENE_GAME && CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsClient)
            {
                MarkExistingUnitsAsPuppets();
            }
        }

        private void OnUnitRegistered(GameUnit unit, NetworkUnitId id)
        {
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsClient)
            {
                if (id.Id != 777 && id.Id != 778)
                {
                    UnitRegistry.Instance.SetControlMode(unit, BrainControlMode.RemotePuppet);
                }
            }
        }

        private void OnNetworkConnected()
        {
            _sentCitizenIdentities.Clear();
            _loggedFormatMismatch = false;
            if (CoopNetManager.Instance.IsClient)
            {
                MarkExistingUnitsAsPuppets();
            }
        }

        private void OnNetworkDisconnected()
        {
            _unitLastSeen.Clear();
            _animalLastSeen.Clear();
            _sentCitizenIdentities.Clear();
            _loggedFormatMismatch = false;
            UnitRegistry.Instance.ResetToAutonomous();
        }

        public void MarkExistingUnitsAsPuppets()
        {
            UnitRegistry.Instance.MarkAllAsPuppetsExcept(777, 778);

            if (GameMgr.Instance == null || GameMgr.Instance._T_UnitMgr == null) return;
            var unitMgr = GameMgr.Instance._T_UnitMgr;

            RegisterAndMarkList(unitMgr.List_Citizen);
            RegisterAndMarkList(unitMgr.List_DeathCitizen);
            RegisterAndMarkList(unitMgr.List_AllEnemy);
            RegisterAndMarkList(unitMgr.List_GBot);
            RegisterAndMarkList(unitMgr.List_Alliance);
            RegisterAndMarkList(unitMgr.List_SkullRat);
            RegisterAndMarkList(unitMgr.List_Ant);
            RegisterAndMarkList(unitMgr.List_MDrone);
        }

        private void RegisterAndMarkList<T>(List<T>? list) where T : GameUnit
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                var u = list[i];
                if (u != null && u.m_ID != 777 && u.m_ID != 778)
                {
                    UnitRegistry.Instance.Register(u);
                    UnitRegistry.Instance.SetControlMode(u, BrainControlMode.RemotePuppet);
                }
            }
        }

        private void Update()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;
            if (SaveTransferManager.IsWorldLoading) return;

            // Host broadcasts periodic delta heartbeat
            if (CoopNetManager.Instance.IsHost)
            {
                if (Time.time - _lastSyncTime >= _syncInterval)
                {
                    _lastSyncTime = Time.time;
                    BroadcastDeltaHeartbeat();
                    BroadcastAnimals();
                }
            }
            else if (Time.timeScale > 0f && Time.unscaledTime - _lastAnimalSweepTime >= 1.0f)
            {
                _lastAnimalSweepTime = Time.unscaledTime;
                SweepStaleClientAnimals();
            }
        }

        public void TriggerImmediateHeartbeat()
        {
            _lastSyncTime = 0f;
        }

        // =========================================================================
        // HOST SENSOR EVENT BROADCASTS (Immediate, Reliable)
        // =========================================================================

        private void OnHostPathCommitted(GameUnit unit, List<Vector2> path, float speed)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (unit == null || unit is T_Queen || path == null || path.Count == 0) return;

            NetworkUnitId unitId = NetworkUnitId.FromUnit(unit);
            NetDataWriter writer = new NetDataWriter();
            writer.Put((byte)unitId.Kind);
            writer.Put(unitId.Id);
            writer.Put(speed);

            Vector3 pos = unit.Tf != null ? unit.Tf.position : unit.transform.position;
            writer.Put(pos.x);
            writer.Put(pos.y);

            short count = (short)Mathf.Min(path.Count, 256);
            writer.Put(count);
            for (int i = 0; i < count; i++)
            {
                writer.Put(path[i].x);
                writer.Put(path[i].y);
            }

            short enemyType = (short)(unit is GameEnemy e ? e.m_E_Name : 0);
            writer.Put(enemyType);

            CoopNetManager.Instance.SendPacket(PacketType.UnitPathCommit, writer, DeliveryMethod.ReliableOrdered);
        }

        private void SendUnitAction(
            GameUnit unit,
            UnitTaskType taskType,
            AniState aniState,
            string animName,
            float duration,
            TileType carriedItem,
            bool showWorkGauge,
            bool isTileTarget = false,
            Vector2 workTargetPos = default,
            float workProgress = 0f,
            bool inBuilding = false)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (unit == null || unit is T_Queen) return;

            NetworkUnitId unitId = NetworkUnitId.FromUnit(unit);
            NetDataWriter writer = new NetDataWriter();
            writer.Put((byte)unitId.Kind);
            writer.Put(unitId.Id);
            writer.Put((byte)taskType);
            writer.Put((short)aniState);
            writer.Put(animName ?? string.Empty);

            Vector3 pos = unit.Tf != null ? unit.Tf.position : unit.transform.position;
            writer.Put(pos.x);
            writer.Put(pos.y);
            writer.Put(duration);
            writer.Put((short)carriedItem);

            bool facingRight = unit.m_Spine != null && unit.m_Spine.skeleton != null && unit.m_Spine.skeleton.ScaleX > 0;
            writer.Put(facingRight);
            writer.Put(inBuilding);

            short enemyType = (short)(unit is GameEnemy e ? e.m_E_Name : 0);
            writer.Put(enemyType);

            writer.Put(showWorkGauge);
            writer.Put(isTileTarget);
            writer.Put(workTargetPos.x);
            writer.Put(workTargetPos.y);
            writer.Put(workProgress);

            CoopNetManager.Instance.SendPacket(PacketType.UnitAction, writer, DeliveryMethod.ReliableOrdered);
        }

        private static string GetCurrentSpineAnimName(GameUnit unit)
        {
            if (unit?.m_Spine?.AnimationState != null)
            {
                var track = unit.m_Spine.AnimationState.GetCurrent(0);
                if (track?.Animation != null)
                {
                    return track.Animation.Name ?? string.Empty;
                }
            }
            return string.Empty;
        }

        private void OnHostTaskStarted(GameUnit unit, TaskDescriptor task)
        {
            if (unit == null || task == null) return;
            bool inBuilding = unit.Tf != null && unit.Tf.position.z >= 0.35f;
            bool showGauge = task.IsTileTarget || task.TaskType == UnitTaskType.Crafting || task.Duration > 0f || task.InitialProgress > 0f;
            SendUnitAction(
                unit,
                task.TaskType,
                unit.m_AniState,
                GetCurrentSpineAnimName(unit),
                task.Duration,
                task.ItemType,
                showWorkGauge: showGauge,
                isTileTarget: task.IsTileTarget,
                workTargetPos: task.TargetPos,
                workProgress: task.InitialProgress,
                inBuilding: inBuilding);
        }

        private void OnHostWorkGaugeUpdated(GameUnit unit, bool active, float progress, float duration)
        {
            if (unit == null) return;
            bool inBuilding = unit.Tf != null && unit.Tf.position.z >= 0.35f;

            bool isTileTarget = false;
            Vector2 workTargetPos = Vector2.zero;
            if (active && unit.m_WorkTimeGauge != null && unit.m_WorkTimeGauge.transform != null)
            {
                var p = unit.m_WorkTimeGauge.transform.parent;
                if (p != null && p != unit.Tf)
                {
                    var tile = p.GetComponent<C_Tile>();
                    if (tile != null)
                    {
                        isTileTarget = true;
                        workTargetPos = tile.GetPos();
                    }
                }
                if (progress <= 0f && unit.m_WorkTimeGauge.m_Gauge != null)
                {
                    progress = unit.m_WorkTimeGauge.m_Gauge.size.x;
                }
            }

            SendUnitAction(
                unit,
                active ? (isTileTarget ? UnitTaskType.Mining : UnitTaskType.Crafting) : UnitTaskType.Idle,
                unit.m_AniState,
                GetCurrentSpineAnimName(unit),
                duration,
                TileType.None,
                showWorkGauge: active,
                isTileTarget: isTileTarget,
                workTargetPos: workTargetPos,
                workProgress: progress,
                inBuilding: inBuilding);
        }

        private void OnHostBackpackChanged(GameUnit unit, TileType carriedItem, int count)
        {
            if (unit == null) return;
            bool inBuilding = unit.Tf != null && unit.Tf.position.z >= 0.35f;
            bool isWorking = unit.m_WorkTimeGauge != null && unit.m_WorkTimeGauge.IsGaugeAcitve();
            SendUnitAction(
                unit,
                UnitTaskType.Gathering,
                unit.m_AniState,
                GetCurrentSpineAnimName(unit),
                0f,
                carriedItem,
                showWorkGauge: isWorking,
                inBuilding: inBuilding);
        }

        private void OnHostSpeechBubble(GameUnit unit, SpBubbleState bubble, int level)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (unit == null || unit is T_Queen) return;

            NetworkUnitId unitId = NetworkUnitId.FromUnit(unit);
            NetDataWriter writer = new NetDataWriter();
            writer.Put((byte)unitId.Kind);
            writer.Put(unitId.Id);
            writer.Put((short)bubble);
            writer.Put(level);

            CoopNetManager.Instance.SendPacket(PacketType.UnitSpeechBubble, writer, DeliveryMethod.ReliableOrdered);
        }

        private void OnHostAttackAction(GameUnit unit, bool isBow)
        {
            if (unit == null) return;
            SendUnitAction(
                unit,
                UnitTaskType.Attacking,
                isBow ? AniState.Atk_BowMid : AniState.Attack_Sword_1,
                isBow ? "Attack_Bow" : "AttackCombo_Sword1",
                0f,
                TileType.None,
                showWorkGauge: false);
        }

        private void OnHostHunterAttackAction(GameUnit unit, AniState aniState)
        {
            if (unit == null) return;
            SendUnitAction(
                unit,
                UnitTaskType.Attacking,
                aniState,
                string.Empty,
                0f,
                TileType.None,
                showWorkGauge: false);
        }

        private void OnHostUnitDamagedOrDied(GameUnit unit, float curHp, float maxHp, bool isDead, Vector2 knockback)
        {
            if (!isDead || unit == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (unit.m_ID == 777 || unit.m_ID == 778) return;

            if (unit is GameEnemy enemy)
            {
                SendUnitDeathEvent(enemy, 0);
            }
        }

        // =========================================================================
        // PERIODIC DELTA HEARTBEAT & RECONCILIATION (Sequenced, 4 Hz)
        // =========================================================================

        private void BroadcastDeltaHeartbeat()
        {
            _validUnits.Clear();
            _pendingIdentityBatch.Clear();
            var allUnits = UnitRegistry.Instance.GetAllUnits();
            for (int i = 0; i < allUnits.Count; i++)
            {
                var u = allUnits[i];
                if (u != null && u.gameObject != null && u.gameObject.activeInHierarchy && u.m_ID != 777 && u.m_ID != 778)
                {
                    _validUnits.Add(u);
                    if (u is T_Citizen cit)
                    {
                        string keyName = cit.m_UnitName ?? string.Empty;
                        if (!_sentCitizenIdentities.TryGetValue(cit.m_ID, out string sentName) || sentName != keyName)
                        {
                            _sentCitizenIdentities[cit.m_ID] = keyName;
                            _pendingIdentityBatch.Add(cit);
                        }
                    }
                }
            }

            if (_pendingIdentityBatch.Count > 0)
            {
                SendCitizenIdentityBatch(_pendingIdentityBatch);
                _pendingIdentityBatch.Clear();
            }

            int total = _validUnits.Count;
            if (total == 0) return;

            // Chunk units into batches of 15 to stay well under LiteNetLib MTU (< 1000 bytes) and avoid TooBigPacketException
            const int batchSize = 15;
            for (int offset = 0; offset < total; offset += batchSize)
            {
                int chunkCount = Mathf.Min(batchSize, total - offset);
                NetDataWriter writer = new NetDataWriter();
                writer.Put(DELTA_FORMAT_VERSION);
                writer.Put((short)chunkCount);

                for (int i = 0; i < chunkCount; i++)
                {
                    var u = _validUnits[offset + i];
                    var id = NetworkUnitId.FromUnit(u);
                    writer.Put((byte)id.Kind);
                    writer.Put(id.Id);

                    Vector3 pos = u.Tf != null ? u.Tf.position : u.transform.position;
                    writer.Put(pos.x);
                    writer.Put(pos.y);
                    writer.Put(u.m_Speed > 0.1f ? u.m_Speed : 3.5f);
                    writer.Put(u.IsMoveState());

                    bool facingRight = u.m_Spine != null && u.m_Spine.skeleton != null && u.m_Spine.skeleton.ScaleX > 0;
                    writer.Put(facingRight);
                    writer.Put(u.m_CurHP);

                    string animName = string.Empty;
                    if (u.m_Spine != null && u.m_Spine.AnimationState != null)
                    {
                        var track = u.m_Spine.AnimationState.GetCurrent(0);
                        if (track != null && track.Animation != null)
                            animName = track.Animation.Name ?? string.Empty;
                    }
                    writer.Put(animName);

                    short carriedItem = (short)((u.List_Gathering != null && u.List_Gathering.Count > 0) ? u.List_Gathering[0].m_Type : TileType.None);
                    writer.Put(carriedItem);

                    bool isWorking = u.m_WorkTimeGauge != null && u.m_WorkTimeGauge.IsGaugeAcitve();
                    writer.Put(isWorking);
                    float workProgress = (isWorking && u.m_WorkTimeGauge != null && u.m_WorkTimeGauge.m_Gauge != null) ? u.m_WorkTimeGauge.m_Gauge.size.x : 0f;
                    writer.Put(workProgress);

                    C_Tile? workingTile = null;
                    if (isWorking && u.m_WorkTimeGauge != null && u.m_WorkTimeGauge.transform != null)
                    {
                        var gaugeParent = u.m_WorkTimeGauge.transform.parent;
                        if (gaugeParent != null && gaugeParent != u.Tf)
                        {
                            workingTile = gaugeParent.GetComponent<C_Tile>();
                        }
                    }
                    bool isTileWork = workingTile != null;
                    writer.Put(isTileWork);
                    if (isTileWork && workingTile != null)
                    {
                        writer.Put((float)workingTile.m_X);
                        writer.Put((float)workingTile.m_Y);
                    }

                    bool inBuilding = u.Tf != null && u.Tf.position.z >= 0.35f;
                    writer.Put(inBuilding);

                    // For enemies, transmit enemy type so client can instantiate correct prefab if missing
                    if (u is GameEnemy enemy)
                    {
                        writer.Put((short)enemy.m_E_Name);
                    }
                    else
                    {
                        writer.Put((short)0);
                    }

                    writer.Put(UnitBrainSnapshot.GetStateFlags(u));
                    writer.Put(UnitBrainSnapshot.GetDiseaseLevel(u));
                    writer.Put(u is T_Citizen cit ? (byte)Mathf.Clamp(Mathf.RoundToInt(cit.m_Cleanliness), 0, 100) : (byte)100);
                    writer.Put(u is T_Citizen citG ? citG.m_Gold : 0f);
                    writer.Put(u is T_Citizen citGr ? (byte)Mathf.Clamp((int)citGr.m_Grade, 0, 255) : (byte)0);
                    writer.Put(u is T_Citizen citTax ? citTax.GetAllTaxValue() : 0f);
                }

                CoopNetManager.Instance.SendPacket(PacketType.CitizenSync, writer, DeliveryMethod.ReliableOrdered);
            }
        }

        private void BroadcastAnimals()
        {
            if (GameMgr.Instance == null || GameMgr.Instance._AnimalMgr == null) return;
            var animalList = GameMgr.Instance._AnimalMgr.List_Animal;
            if (animalList == null) return;

            _validAnimals.Clear();
            for (int i = 0; i < animalList.Count; i++)
            {
                var a = animalList[i];
                if (a != null && a.gameObject != null && a.gameObject.activeInHierarchy && a.m_State != AnimalState.Death && a.m_CurHP > 0f)
                {
                    _validAnimals.Add(a);
                }
            }

            int total = _validAnimals.Count;
            if (total == 0) return;

            const int batchSize = 15;
            for (int offset = 0; offset < total; offset += batchSize)
            {
                int chunkCount = Mathf.Min(batchSize, total - offset);
                NetDataWriter writer = new NetDataWriter();
                writer.Put((short)chunkCount);

                for (int i = 0; i < chunkCount; i++)
                {
                    var a = _validAnimals[offset + i];
                    writer.Put(a.m_ID);
                    short typeName = (short)(a.m_Info != null ? (short)a.m_Info.m_Name : 0);
                    writer.Put(typeName);

                    Vector3 pos = a.Tf != null ? a.Tf.position : a.transform.position;
                    writer.Put(pos.x);
                    writer.Put(pos.y);

                    bool facingRight = a.m_Spine != null && a.m_Spine.skeleton != null && a.m_Spine.skeleton.ScaleX > 0;
                    writer.Put(facingRight);
                    writer.Put(a.m_CurHP);

                    string animName = string.Empty;
                    if (a.m_Spine != null && a.m_Spine.AnimationState != null)
                    {
                        var track = a.m_Spine.AnimationState.GetCurrent(0);
                        if (track != null && track.Animation != null)
                            animName = track.Animation.Name ?? string.Empty;
                    }
                    writer.Put(animName);
                }

                CoopNetManager.Instance.SendPacket(PacketType.AnimalSync, writer, DeliveryMethod.ReliableOrdered);
            }
        }

        // =========================================================================
        // CLIENT PACKET PROCESSING
        // =========================================================================

        private void HandlePacket(PacketType type, NetDataReader reader)
        {
            if (SaveTransferManager.IsWorldLoading) return;
            if (GameMgr.Instance == null || GameMgr.Instance._T_UnitMgr == null) return;

            switch (type)
            {
                case PacketType.UnitPathCommit:
                    HandleClientUnitPathCommit(reader);
                    break;

                case PacketType.UnitAction:
                    HandleClientUnitAction(reader);
                    break;

                case PacketType.UnitSpeechBubble:
                    HandleClientUnitSpeechBubble(reader);
                    break;

                case PacketType.CitizenSync:
                    HandleClientDeltaHeartbeat(reader);
                    break;

                case PacketType.AnimalSync:
                    HandleClientAnimalSync(reader);
                    break;

                case PacketType.UnitIdentitySync:
                    HandleClientUnitIdentitySync(reader);
                    break;

                case PacketType.UnitDeathEvent:
                    HandleClientUnitDeathEvent(reader);
                    break;
                case PacketType.AnimalDeath:
                    HandleClientAnimalDeath(reader);
                    break;

                case PacketType.RequestCitizenCarry:
                    if (CoopNetManager.Instance.IsHost)
                        HandleHostRequestCitizenCarry(reader);
                    break;

                case PacketType.CitizenCarrySync:
                    if (CoopNetManager.Instance.IsClient)
                        HandleClientCitizenCarrySync(reader);
                    break;
            }
        }

        private void HandleClientUnitPathCommit(NetDataReader reader)
        {
            NetworkUnitKind kind = (NetworkUnitKind)reader.GetByte();
            int id = reader.GetInt();
            float speed = reader.GetFloat();
            Vector2 currentPos = new Vector2(reader.GetFloat(), reader.GetFloat());
            short count = reader.GetShort();

            List<Vector2> path = new List<Vector2>(count);
            for (int i = 0; i < count; i++)
            {
                path.Add(new Vector2(reader.GetFloat(), reader.GetFloat()));
            }

            EnemyType enemyType = reader.AvailableBytes >= 2 ? (EnemyType)reader.GetShort() : (EnemyType)0;
            NetworkUnitId unitId = new NetworkUnitId(kind, id);
            GameUnit unit = GetOrSpawnPuppetUnit(unitId, currentPos, enemyType);
            if (unit != null)
            {
                BrainPuppeteer.Instance.ExecuteMovePath(unit, path, currentPos, speed);
            }
        }

        private void HandleClientUnitAction(NetDataReader reader)
        {
            NetworkUnitKind kind = (NetworkUnitKind)reader.GetByte();
            int id = reader.GetInt();
            UnitTaskType taskType = (UnitTaskType)reader.GetByte();
            AniState aniState = (AniState)reader.GetShort();
            string animName = reader.GetString();
            Vector2 targetPos = new Vector2(reader.GetFloat(), reader.GetFloat());
            float duration = reader.GetFloat();
            TileType carriedItem = (TileType)reader.GetShort();
            bool facingRight = reader.GetBool();
            bool inBuilding = reader.GetBool();
            EnemyType enemyType = reader.AvailableBytes >= 2 ? (EnemyType)reader.GetShort() : (EnemyType)0;
            bool showWorkGauge = reader.AvailableBytes >= 1 ? reader.GetBool() : (taskType == UnitTaskType.Crafting || duration > 0);
            bool isTileTarget = reader.AvailableBytes >= 1 && reader.GetBool();
            Vector2 workTargetPos = reader.AvailableBytes >= 8 ? new Vector2(reader.GetFloat(), reader.GetFloat()) : Vector2.zero;
            float workProgress = reader.AvailableBytes >= 4 ? reader.GetFloat() : 0f;

            NetworkUnitId unitId = new NetworkUnitId(kind, id);
            GameUnit unit = GetOrSpawnPuppetUnit(unitId, targetPos, enemyType);
            if (unit != null)
            {
                UnitActionCommand cmd = new UnitActionCommand
                {
                    ActionType = taskType,
                    AniState = aniState,
                    AnimationName = animName,
                    Loop = taskType != UnitTaskType.Attacking,
                    TargetPos = targetPos,
                    ShowWorkGauge = showWorkGauge,
                    WorkGaugeDuration = duration,
                    CarriedItem = carriedItem,
                    CarriedCount = carriedItem != TileType.None ? 1 : 0,
                    InBuilding = inBuilding,
                    FacingRight = facingRight,
                    IsTileTarget = isTileTarget,
                    WorkTargetPos = workTargetPos,
                    WorkProgress = workProgress
                };
                BrainPuppeteer.Instance.ExecuteAction(unit, cmd);
            }
        }

        private void HandleClientUnitSpeechBubble(NetDataReader reader)
        {
            NetworkUnitKind kind = (NetworkUnitKind)reader.GetByte();
            int id = reader.GetInt();
            SpBubbleState bubble = (SpBubbleState)reader.GetShort();
            int level = reader.GetInt();

            NetworkUnitId unitId = new NetworkUnitId(kind, id);
            if (UnitRegistry.Instance.TryGetUnit(unitId, out var unit) && unit != null)
            {
                if (unit.m_SpeechBubble != null)
                {
                    if (bubble == SpBubbleState.None)
                    {
                        unit.m_SpeechBubble.SpeechBubbleOff();
                    }
                    else if (level == 0)
                    {
                        unit.m_SpeechBubble.SetSpeechBubble(bubble);
                    }
                    else
                    {
                        unit.m_SpeechBubble.SetSpeechBubble(bubble, level);
                    }
                }
            }
        }

        private void HandleClientDeltaHeartbeat(NetDataReader reader)
        {
            if (reader.AvailableBytes < 3) return;
            byte formatVer = reader.GetByte();
            if (formatVer != DELTA_FORMAT_VERSION)
            {
                if (!_loggedFormatMismatch)
                {
                    _loggedFormatMismatch = true;
                    Plugin.Log.LogWarning($"[CitizenSyncManager] Ignored CitizenSync packet with unsupported format version {formatVer} (expected {DELTA_FORMAT_VERSION}). Check mod versions on Host and Client.");
                }
                return;
            }

            short count = reader.GetShort();
            float now = Time.time;

            for (int i = 0; i < count; i++)
            {
                NetworkUnitKind kind = (NetworkUnitKind)reader.GetByte();
                int id = reader.GetInt();
                float x = reader.GetFloat();
                float y = reader.GetFloat();
                float speed = reader.GetFloat();
                bool isMoving = reader.GetBool();
                bool facingRight = reader.GetBool();
                float curHp = reader.GetFloat();
                string animName = reader.GetString();
                TileType carriedItem = (TileType)reader.GetShort();
                bool isWorking = reader.GetBool();
                float workProgress = reader.GetFloat();
                bool isTileTarget = reader.AvailableBytes >= 1 && reader.GetBool();
                Vector2 workTargetPos = (isTileTarget && reader.AvailableBytes >= 8)
                    ? new Vector2(reader.GetFloat(), reader.GetFloat())
                    : Vector2.zero;
                bool inBuilding = reader.GetBool();
                EnemyType enemyType = (EnemyType)reader.GetShort();
                byte stateFlags = reader.GetByte();
                byte diseaseLevel = reader.GetByte();
                byte cleanliness = reader.GetByte();
                float gold = reader.AvailableBytes >= 9 ? reader.GetFloat() : 0f;
                byte grade = reader.AvailableBytes >= 5 ? reader.GetByte() : (byte)0;
                float pendingTax = reader.AvailableBytes >= 4 ? reader.GetFloat() : 0f;

                NetworkUnitId unitId = new NetworkUnitId(kind, id);
                _unitLastSeen[unitId.Packed] = now;

                GameUnit unit = GetOrSpawnPuppetUnit(unitId, new Vector2(x, y), enemyType);
                if (unit != null)
                {
                    CharState prevState = unit.m_CharState;
                    CharState fallbackState = (prevState == CharState.Death || prevState == CharState.Rebellion || prevState == CharState.RebellionSign || prevState == CharState.Injury)
                        ? CharState.None
                        : prevState;
                    CharState resolvedCharState = (curHp <= 0 || (stateFlags & UnitBrainSnapshot.StateFlagDead) != 0)
                        ? CharState.Death
                        : ((stateFlags & UnitBrainSnapshot.StateFlagRebellion) != 0
                            ? CharState.Rebellion
                            : ((stateFlags & UnitBrainSnapshot.StateFlagRebellionSign) != 0
                                ? CharState.RebellionSign
                                : ((stateFlags & UnitBrainSnapshot.StateFlagInjury) != 0 ? CharState.Injury : fallbackState)));

                    UnitBrainSnapshot snapshot = new UnitBrainSnapshot
                    {
                        UnitId = unitId,
                        Position = new Vector2(x, y),
                        Speed = speed,
                        IsMoving = isMoving,
                        FacingRight = facingRight,
                        CurHP = curHp,
                        MaxHP = unit.m_MaxHP,
                        CharState = resolvedCharState,
                        AniState = unit.m_AniState,
                        CurrentAnimName = animName,
                        CarriedItem = carriedItem,
                        CarriedCount = carriedItem != TileType.None ? 1 : 0,
                        IsWorking = isWorking,
                        WorkProgress = workProgress,
                        IsTileTarget = isTileTarget,
                        WorkTargetPos = workTargetPos,
                        IsInBuilding = inBuilding,
                        DiseaseLevel = diseaseLevel,
                        Cleanliness = cleanliness,
                        StateFlags = stateFlags,
                        Gold = gold,
                        Grade = grade,
                        PendingTax = pendingTax
                    };
                    BrainPuppeteer.Instance.ApplyStateSnapshot(unit, snapshot);
                }
            }

            // Despawn ghost enemies on Client that host truly removed (missing from stream for > 6 seconds).
            // Never auto-kill non-enemy citizens/bots/drones as they may temporarily become inactive inside buildings on Host.
            var allUnits = UnitRegistry.Instance.GetAllUnits();
            for (int j = allUnits.Count - 1; j >= 0; j--)
            {
                var u = allUnits[j];
                if (u != null && u.m_ID != 777 && u.m_ID != 778)
                {
                    var uId = NetworkUnitId.FromUnit(u);
                    if (_unitLastSeen.TryGetValue(uId.Packed, out float lastSeen))
                    {
                        if (now - lastSeen > 6.0f && u is GameEnemy)
                        {
                            _unitLastSeen.Remove(uId.Packed);
                            if (u.m_CharState != CharState.Death)
                            {
                                u.DeathCheck(-999);
                            }
                        }
                    }
                    else
                    {
                        _unitLastSeen[uId.Packed] = now;
                    }
                }
            }
        }

        private void HandleClientAnimalSync(NetDataReader reader)
        {
            if (GameMgr.Instance == null || GameMgr.Instance._AnimalMgr == null) return;
            var animalMgr = GameMgr.Instance._AnimalMgr;

            short count = reader.GetShort();
            _receivedAnimalIds.Clear();

            for (int i = 0; i < count; i++)
            {
                int id = reader.GetInt();
                AnimalName name = (AnimalName)reader.GetShort();
                float x = reader.GetFloat();
                float y = reader.GetFloat();
                bool facingRight = reader.GetBool();
                float curHp = reader.GetFloat();
                string animName = reader.GetString();

                _receivedAnimalIds.Add(id);

                if (!UnitRegistry.Instance.TryGetAnimal(id, out var animal) || animal == null)
                {
                    try
                    {
                        IsApplyingRemoteSpawn = true;
                        animal = animalMgr.MakeAnimal(name, new Vector2(x, y));
                    }
                    finally
                    {
                        IsApplyingRemoteSpawn = false;
                    }
                    if (animal != null)
                    {
                        animal.m_ID = id;
                        UnitRegistry.Instance.RegisterAnimal(animal);
                    }
                }

                if (animal != null)
                {
                    if (curHp <= 0f)
                    {
                        _animalLastSeen.Remove(id);
                        KillAndCleanupPuppetAnimal(animal);
                    }
                    else
                    {
                        _animalLastSeen[id] = Time.unscaledTime;
                        BrainPuppeteer.Instance.ExecuteAnimalPuppet(animal, new Vector2(x, y), facingRight, animName, curHp);
                    }
                }
            }
        }

        private GameUnit GetOrSpawnPuppetUnit(NetworkUnitId id, Vector2 pos, EnemyType enemyType)
        {
            if (UnitRegistry.Instance.TryGetUnit(id, out var unit) && unit != null)
            {
                UnitRegistry.Instance.SetControlMode(unit, BrainControlMode.RemotePuppet);
                return unit;
            }

            var unitMgr = GameMgr.Instance._T_UnitMgr;
            if (unitMgr == null) return null!;

            try
            {
                IsApplyingRemoteSpawn = true;
                switch (id.Kind)
                {
                    case NetworkUnitKind.Enemy:
                    {
                        var enemy = unitMgr.MakeEnemy(enemyType, pos, AI_Mode.Default);
                        if (enemy != null)
                        {
                            enemy.m_ID = id.Id;
                            UnitRegistry.Instance.Register(enemy);
                            UnitRegistry.Instance.SetControlMode(enemy, BrainControlMode.RemotePuppet);
                            return enemy;
                        }
                        break;
                    }
                    case NetworkUnitKind.Drone:
                    {
                        unitMgr.LoadDrone(pos, id.Id, 0);
                        if (UnitRegistry.Instance.TryGetUnit(id, out var drone) && drone != null)
                        {
                            UnitRegistry.Instance.SetControlMode(drone, BrainControlMode.RemotePuppet);
                            return drone;
                        }
                        break;
                    }
                    case NetworkUnitKind.GBot:
                    {
                        unitMgr.MakeGBot(pos, id.Id);
                        if (UnitRegistry.Instance.TryGetUnit(id, out var gbot) && gbot != null)
                        {
                            UnitRegistry.Instance.SetControlMode(gbot, BrainControlMode.RemotePuppet);
                            return gbot;
                        }
                        break;
                    }
                    case NetworkUnitKind.SkullRat:
                    {
                        unitMgr.LoadSkullRat(pos, id.Id, Gender.Male);
                        if (UnitRegistry.Instance.TryGetUnit(id, out var skullRat) && skullRat != null)
                        {
                            UnitRegistry.Instance.SetControlMode(skullRat, BrainControlMode.RemotePuppet);
                            return skullRat;
                        }
                        break;
                    }
                    case NetworkUnitKind.Alliance:
                    {
                        unitMgr.LoadAlliance(pos, id.Id, Gender.Male, 1, "Alliance");
                        if (UnitRegistry.Instance.TryGetUnit(id, out var alliance) && alliance != null)
                        {
                            UnitRegistry.Instance.SetControlMode(alliance, BrainControlMode.RemotePuppet);
                            return alliance;
                        }
                        break;
                    }
                    case NetworkUnitKind.Ant:
                    {
                        unitMgr.LoadAnt(pos, id.Id, Gender.Male, "Ant");
                        if (UnitRegistry.Instance.TryGetUnit(id, out var ant) && ant != null)
                        {
                            UnitRegistry.Instance.SetControlMode(ant, BrainControlMode.RemotePuppet);
                            return ant;
                        }
                        break;
                    }
                    case NetworkUnitKind.Citizen:
                    default:
                    {
                        var citizen = unitMgr.MakeCitizen(pos);
                        if (citizen != null)
                        {
                            citizen.m_ID = id.Id;
                            UnitRegistry.Instance.Register(citizen);
                            UnitRegistry.Instance.SetControlMode(citizen, BrainControlMode.RemotePuppet);
                            return citizen;
                        }
                        break;
                    }
                }
            }
            finally
            {
                IsApplyingRemoteSpawn = false;
            }

            return null!;
        }

        // =========================================================================
        // CITIZEN IDENTITY, DEATH EVENTS & CORPSE CARRY / BURIAL SYNC
        // =========================================================================

        public void SendCitizenIdentity(T_Citizen citizen)
        {
            if (citizen == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (citizen.m_ID == 777 || citizen.m_ID == 778) return;

            _sentCitizenIdentities[citizen.m_ID] = citizen.m_UnitName ?? string.Empty;
            _pendingIdentityBatch.Clear();
            _pendingIdentityBatch.Add(citizen);
            SendCitizenIdentityBatch(_pendingIdentityBatch);
            _pendingIdentityBatch.Clear();
        }

        private void SendCitizenIdentityBatch(List<T_Citizen> citizens)
        {
            if (citizens == null || citizens.Count == 0) return;

            const int batchSize = 12;
            for (int offset = 0; offset < citizens.Count; offset += batchSize)
            {
                int count = Mathf.Min(batchSize, citizens.Count - offset);
                NetDataWriter writer = new NetDataWriter();
                writer.Put((short)count);

                for (int i = 0; i < count; i++)
                {
                    var c = citizens[offset + i];
                    writer.Put(c.m_ID);
                    writer.Put((byte)c.m_Gender);
                    writer.Put((byte)c.m_Grade);
                    writer.Put(c.m_UnitName ?? string.Empty);

                    var skinDic = c.m_SkinInfo?.SkinDic;
                    int skinCount = skinDic != null ? Mathf.Min(skinDic.Count, 32) : 0;
                    writer.Put((byte)skinCount);
                    if (skinDic != null && skinCount > 0)
                    {
                        int written = 0;
                        foreach (var kv in skinDic)
                        {
                            if (written >= skinCount) break;
                            writer.Put(kv.Key ?? string.Empty);
                            writer.Put(kv.Value ?? string.Empty);
                            written++;
                        }
                    }
                }

                CoopNetManager.Instance.SendPacket(PacketType.UnitIdentitySync, writer, DeliveryMethod.ReliableOrdered);
            }
        }

        private void HandleClientUnitIdentitySync(NetDataReader reader)
        {
            if (CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) return;
            if (reader.AvailableBytes < 2) return;

            short count = reader.GetShort();
            var unitMgr = GameMgr.Instance?._T_UnitMgr;

            for (int i = 0; i < count; i++)
            {
                if (reader.AvailableBytes < 8) break;
                int id = reader.GetInt();
                Gender gender = (Gender)reader.GetByte();
                CitizenGrade grade = (CitizenGrade)reader.GetByte();
                string unitName = reader.GetString();
                byte skinCount = reader.AvailableBytes >= 1 ? reader.GetByte() : (byte)0;

                var skinEntries = skinCount > 0 ? new List<KeyValuePair<string, string>>(skinCount) : null;
                for (int s = 0; s < skinCount; s++)
                {
                    if (reader.AvailableBytes < 2) break;
                    string k = reader.GetString();
                    string v = reader.GetString();
                    skinEntries?.Add(new KeyValuePair<string, string>(k, v));
                }

                T_Citizen? citizen = null;
                if (UnitRegistry.Instance.TryGetUnit(new NetworkUnitId(NetworkUnitKind.Citizen, id), out var regUnit) && regUnit is T_Citizen regCit)
                {
                    citizen = regCit;
                }
                else if (unitMgr != null)
                {
                    citizen = unitMgr.FindCitizen(id) ?? unitMgr.FindDeathCitizen(id);
                }

                if (citizen == null) continue;

                try
                {
                    bool appearanceChanged = citizen.m_Gender != gender || citizen.m_Grade != grade;
                    citizen.m_Gender = gender;
                    citizen.m_Grade = grade;
                    citizen.m_UnitName = unitName;

                    if (skinEntries != null && skinEntries.Count > 0 && citizen.m_SkinInfo != null && citizen.m_SkinInfo.SkinDic != null)
                    {
                        bool skinDiff = citizen.m_SkinInfo.SkinDic.Count != skinEntries.Count;
                        if (!skinDiff)
                        {
                            for (int s = 0; s < skinEntries.Count; s++)
                            {
                                var kv = skinEntries[s];
                                if (!citizen.m_SkinInfo.SkinDic.TryGetValue(kv.Key, out var curVal) || curVal != kv.Value)
                                {
                                    skinDiff = true;
                                    break;
                                }
                            }
                        }

                        if (skinDiff || appearanceChanged)
                        {
                            citizen.m_SkinInfo.m_Gender = gender;
                            citizen.m_SkinInfo.SkinDic.Clear();
                            for (int s = 0; s < skinEntries.Count; s++)
                            {
                                var kv = skinEntries[s];
                                citizen.m_SkinInfo.SkinDic[kv.Key] = kv.Value;
                            }
                            if (citizen.m_SkinInfo.m_Skin != null && citizen.m_SkinInfo.m_SkeletonData != null)
                            {
                                citizen.m_SkinInfo.SkinSet(citizen.m_SkinInfo.m_Skin, citizen.m_SkinInfo.m_SkeletonData);
                                citizen.m_SkinInfo.UpdateCombinedSkin();
                            }
                        }
                    }

                    citizen.NameUpdate();
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"[CitizenSyncManager] HandleClientUnitIdentitySync warning for id={id}: {ex.Message}");
                }
            }
        }

        public void SendUnitDeathEvent(GameUnit unit, int deathKey)
        {
            if (unit == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (unit.m_ID == 777 || unit.m_ID == 778) return;

            Vector3 pos = unit.Tf != null ? unit.Tf.position : unit.transform.position;
            NetDataWriter writer = new NetDataWriter();
            writer.Put(unit.m_ID);
            writer.Put(deathKey);
            writer.Put(pos.x);
            writer.Put(pos.y);
            writer.Put((byte)NetworkUnitId.FromUnit(unit).Kind);
            CoopNetManager.Instance.SendPacket(PacketType.UnitDeathEvent, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandleClientUnitDeathEvent(NetDataReader reader)
        {
            if (CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) return;
            if (reader.AvailableBytes < 16) return;

            int id = reader.GetInt();
            int deathKey = reader.GetInt();
            float x = reader.GetFloat();
            float y = reader.GetFloat();
            NetworkUnitKind kind = reader.AvailableBytes >= 1 ? (NetworkUnitKind)reader.GetByte() : NetworkUnitKind.Citizen;

            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            if (kind == NetworkUnitKind.Enemy)
            {
                GameEnemy? enemy = null;
                if (UnitRegistry.Instance.TryGetUnit(new NetworkUnitId(NetworkUnitKind.Enemy, id), out var eu) && eu is GameEnemy regEnemy)
                {
                    enemy = regEnemy;
                }
                else if (unitMgr?.List_AllEnemy != null)
                {
                    enemy = unitMgr.List_AllEnemy.Find(e => e != null && e.m_ID == id);
                    if (enemy == null)
                    {
                        float bestDist = 2.5f;
                        Vector2 deathPos = new Vector2(x, y);
                        for (int i = 0; i < unitMgr.List_AllEnemy.Count; i++)
                        {
                            var e = unitMgr.List_AllEnemy[i];
                            if (e == null || e.m_CharState == CharState.Death || e.Tf == null) continue;
                            float d = Vector2.Distance(e.Tf.position, deathPos);
                            if (d < bestDist)
                            {
                                bestDist = d;
                                enemy = e;
                            }
                        }
                    }
                }
                if (enemy != null)
                {
                    BrainPuppeteer.Instance.ApplyEnemyDeath(enemy);
                }
                return;
            }

            T_Citizen? citizen = null;
            if (UnitRegistry.Instance.TryGetUnit(new NetworkUnitId(NetworkUnitKind.Citizen, id), out var u) && u is T_Citizen cit)
            {
                citizen = cit;
            }
            else if (unitMgr != null)
            {
                citizen = unitMgr.FindCitizen(id) ?? unitMgr.FindDeathCitizen(id);
            }

            if (citizen == null) return;

            try
            {
                BrainPuppeteer.Instance.ShutdownAutonomousCoroutines(citizen);
                BrainPuppeteer.Instance.StopPuppetWorkGauge(citizen);
                if (citizen.Tf != null)
                {
                    citizen.Tf.position = new Vector3(x, y, citizen.Tf.position.z);
                    citizen.NodeUpdate();
                }

                if (citizen.m_CharState != CharState.Death)
                {
                    BrainPuppeteer.IsApplyingRemoteDeath = true;
                    try
                    {
                        citizen.DeathCheck(deathKey);
                    }
                    finally
                    {
                        BrainPuppeteer.IsApplyingRemoteDeath = false;
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[CitizenSyncManager] HandleClientUnitDeathEvent error for id={id}: {ex.Message}");
            }
        }

        public void SendRequestCitizenCarry(byte op, int unitId, Vector2 pos)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading || unitId == 0) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(op);
            writer.Put(unitId);
            writer.Put(pos.x);
            writer.Put(pos.y);
            CoopNetManager.Instance.SendPacket(PacketType.RequestCitizenCarry, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendCitizenCarrySync(byte op, int queenId, int unitId, Vector2 pos)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading || unitId == 0) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(op);
            writer.Put(queenId);
            writer.Put(unitId);
            writer.Put(pos.x);
            writer.Put(pos.y);
            CoopNetManager.Instance.SendPacket(PacketType.CitizenCarrySync, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandleHostRequestCitizenCarry(NetDataReader reader)
        {
            if (!CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) return;
            if (reader.AvailableBytes < 13) return;

            byte op = reader.GetByte();
            int unitId = reader.GetInt();
            Vector2 pos = new Vector2(reader.GetFloat(), reader.GetFloat());

            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            var worker = QueenSyncManager.Instance?.Player2Worker;
            if (unitMgr == null || worker == null) return;

            try
            {
                IsApplyingRemoteCarry = true;
                if (op == 0) // Pickup
                {
                    GameUnit? target = (GameUnit?)unitMgr.FindDeathCitizen(unitId) ?? unitMgr.FindCitizen(unitId) ?? unitMgr.FindGBot(unitId);
                    if (target == null || target.gameObject == null || !target.gameObject.activeInHierarchy) return;

                    TileType type = target is GBot ? TileType.GBot : TileType.A_Citizen;
                    var toObj = GameMgr.Instance?._PoolMgr?.Pool_TileObject?.GetNextObj(_act: false);
                    var to = toObj != null ? toObj.GetComponent<TileObject>() : null;
                    if (to != null)
                    {
                        to.ObjectInit(type, TObjState.Basic, new Vector3(0f, 0f, unitId));
                        to.ObjectGathered(worker, pick_ani: true);
                    }
                    worker.m_GatherUnitIndex = unitId;
                    worker.SetCharState(CharState.Carrying);
                    target.m_Unit = worker;
                    target.gameObject.SetActive(false);
                    if (target is T_Citizen tCit)
                    {
                        TileObject.SetSticker(worker, tCit);
                    }
                    SendCitizenCarrySync(0, 778, unitId, pos);
                }
                else if (op == 1) // Drop to ground
                {
                    if (worker.Tf != null)
                    {
                        worker.Tf.position = new Vector3(pos.x, pos.y, worker.Tf.position.z);
                    }
                    if (worker.List_Gathering != null && worker.List_Gathering.Count > 0)
                    {
                        worker.DropAction();
                    }
                    else
                    {
                        T_Citizen? dropped = unitMgr.FindDeathCitizen(unitId) ?? unitMgr.FindCitizen(unitId);
                        if (dropped != null)
                        {
                            if (dropped.Tf != null) dropped.Tf.position = new Vector3(pos.x, pos.y, dropped.Tf.position.z);
                            dropped.NodeUpdate();
                            dropped.m_Unit = null;
                            dropped.gameObject.SetActive(true);
                        }
                        worker.m_GatherUnitIndex = 0;
                        if (worker.m_CharState == CharState.Carrying) worker.SetCharState(CharState.None);
                    }
                    SendCitizenCarrySync(1, 778, unitId, pos);
                }
                else if (op == 2) // Bury in GraveStone
                {
                    var bMgr = GameMgr.Instance?._BuildingMgr;
                    if (bMgr?.List_Building == null) return;
                    Building_GraveStone? grave = null;
                    float bestDist = 1.5f;
                    for (int i = 0; i < bMgr.List_Building.Count; i++)
                    {
                        if (bMgr.List_Building[i] is Building_GraveStone gs)
                        {
                            float d = Vector2.Distance(gs.Pos_Tile, pos);
                            if (d < bestDist)
                            {
                                bestDist = d;
                                grave = gs;
                            }
                        }
                    }

                    if (grave != null && grave.IsFunctionOK() && unitMgr.FindDeathCitizen(unitId) != null)
                    {
                        if (worker.List_Gathering != null && worker.List_Gathering.Count > 0)
                        {
                            worker.DropAction();
                        }
                        grave.Add_DeathCitizen(unitId);
                        grave.Building_Update3();
                        SendCitizenCarrySync(2, 778, unitId, grave.Pos_Tile);
                    }
                }
                else if (op == 3) // Imprison in Building_Prison
                {
                    var prison = FindNearestBuildingOfType<Building_Prison>(pos, 2.5f);
                    T_Citizen? citizen = unitMgr.FindCitizen(unitId);
                    if (prison != null && citizen != null && prison.CanI_Imprison(citizen))
                    {
                        if (worker.List_Gathering != null && worker.List_Gathering.Count > 0)
                        {
                            worker.Drop_GatheringList();
                            worker.SetCharState(CharState.None);
                        }
                        if (prison.Add_Citizen(unitId))
                        {
                            SendCitizenCarrySync(3, 778, unitId, prison.Pos_Tile);
                        }
                    }
                }
                else if (op == 4) // Lie injured citizen down in House / Canopy
                {
                    var house = FindNearestBuildingOfType<Building_House>(pos, 2.5f);
                    T_Citizen? citizen = unitMgr.FindCitizen(unitId);
                    bool houseReady = house != null && (house is Building_Canopy
                        ? house.IsFunctionOK()
                        : (house.m_BuildInfoUI != null && house.m_BuildInfoUI.IsGuestReady()));
                    if (house != null && citizen != null && houseReady)
                    {
                        if (worker.List_Gathering != null && worker.List_Gathering.Count > 0)
                        {
                            worker.List_Gathering.Clear();
                            worker.m_GatherUnitIndex = 0;
                            worker.Drop_GatheringList();
                            worker.SetCharState(CharState.None);
                        }
                        citizen.gameObject.SetActive(true);
                        if (house.GuestSet(citizen))
                        {
                            if (house is Building_Canopy) house.Building_Update2(2f);
                            SendCitizenCarrySync(4, 778, unitId, house.Pos_Tile);
                        }
                    }
                }
                else if (op == 5) // Charge injured GBot in RatronStation
                {
                    var station = FindNearestBuildingOfType<Building_RatronStation>(pos, 2.5f);
                    GBot? gBot = unitMgr.FindGBot(unitId);
                    if (station != null && gBot != null && station.m_BuildInfoUI != null && station.m_BuildInfoUI.IsGuestReady())
                    {
                        if (worker.List_Gathering != null && worker.List_Gathering.Count > 0)
                        {
                            worker.DropAction();
                        }
                        if (station.GuestSet(gBot))
                        {
                            SendCitizenCarrySync(5, 778, unitId, station.Pos_Tile);
                        }
                    }
                }
                else if (op == 6) // Cremate corpse or GBot in Crematory / ElectricCrematory
                {
                    var crem = FindNearestCrematory(pos, 2.5f);
                    T_Citizen? target = (T_Citizen?)unitMgr.FindDeathCitizen(unitId) ?? unitMgr.FindGBot(unitId);
                    if (crem != null && crem.m_ControlNum == 0 && target != null)
                    {
                        if (worker.List_Gathering != null && worker.List_Gathering.Count > 0)
                        {
                            worker.List_Gathering.Clear();
                            worker.Drop_GatheringList();
                            worker.SetCharState(CharState.None);
                        }
                        crem.m_ControlNum = 1;
                        crem.m_Body?.m_Animator?.Play("Action");
                        crem.m_ProductIndex = (int)(target is GBot ? TileType.GBot : TileType.A_Citizen);
                        target.BodyToDirt(_make_res: false);
                        SendCitizenCarrySync(6, 778, unitId, crem.Pos_Tile);
                        WorldSyncManager.Instance?.SendSingleBuildingState(crem);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[CitizenSyncManager] HandleHostRequestCitizenCarry error (op={op}, unitId={unitId}): {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteCarry = false;
            }
        }

        private void HandleClientCitizenCarrySync(NetDataReader reader)
        {
            if (CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) return;
            if (reader.AvailableBytes < 17) return;

            byte op = reader.GetByte();
            int queenId = reader.GetInt();
            int unitId = reader.GetInt();
            Vector2 pos = new Vector2(reader.GetFloat(), reader.GetFloat());

            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            if (unitMgr == null) return;

            T_Queen? carrier = queenId == 778
                ? QueenSyncManager.Instance?.LocalCharacter
                : QueenSyncManager.Instance?.RemoteCharacter;

            try
            {
                IsApplyingRemoteCarry = true;
                if (op == 0)
                {
                    GameUnit? target = (GameUnit?)unitMgr.FindDeathCitizen(unitId) ?? unitMgr.FindCitizen(unitId) ?? unitMgr.FindGBot(unitId);
                    if (target != null && target.gameObject != null && target.gameObject.activeSelf)
                    {
                        target.m_Unit = carrier;
                        target.gameObject.SetActive(false);
                    }
                    if (carrier != null && target is T_Citizen tCit)
                    {
                        TileObject.SetSticker(carrier, tCit);
                    }
                }
                else if (op == 1)
                {
                    GameUnit? target = (GameUnit?)unitMgr.FindDeathCitizen(unitId) ?? unitMgr.FindCitizen(unitId) ?? unitMgr.FindGBot(unitId);
                    if (target != null && !IsUnitSeatedInBuilding(unitId))
                    {
                        if (target.Tf != null) target.Tf.position = new Vector3(pos.x, pos.y, target.Tf.position.z);
                        target.NodeUpdate();
                        target.m_Unit = null;
                        if (target.gameObject != null && !target.gameObject.activeSelf)
                        {
                            target.gameObject.SetActive(true);
                        }
                    }
                }
                else if (op == 2)
                {
                    var bMgr = GameMgr.Instance?._BuildingMgr;
                    if (bMgr?.List_Building != null)
                    {
                        for (int i = 0; i < bMgr.List_Building.Count; i++)
                        {
                            if (bMgr.List_Building[i] is Building_GraveStone gs &&
                                Vector2.Distance(gs.Pos_Tile, pos) < 1.5f)
                            {
                                if (!gs.List_DeathCitizen.Contains(unitId))
                                {
                                    gs.Add_DeathCitizen(unitId);
                                    gs.Building_Update3();
                                }
                                break;
                            }
                        }
                    }
                    var corpse = unitMgr.FindDeathCitizen(unitId) ?? unitMgr.FindCitizen(unitId);
                    if (corpse != null)
                    {
                        if (corpse.gameObject != null) corpse.gameObject.SetActive(false);
                    }
                }
                else if (op == 3)
                {
                    var prison = FindNearestBuildingOfType<Building_Prison>(pos, 2.5f);
                    var cit = unitMgr.FindCitizen(unitId);
                    if (cit != null)
                    {
                        if (cit.m_CharState == CharState.Injury)
                        {
                            cit.SetCharState(CharState.None);
                        }
                        if (cit.m_Buff != null && !cit.m_Buff.IsCriminal())
                        {
                            cit.m_Buff.BuffRefSet(C_Buff.Criminal, string.Empty, C_Buff_Category.None, 1f, 24);
                        }
                    }
                    if (prison != null && !prison.List_PrisonCitizen.Contains(unitId))
                    {
                        prison.Add_Citizen(unitId);
                    }
                }
                else if (op == 4)
                {
                    var house = FindNearestBuildingOfType<Building_House>(pos, 2.5f);
                    T_Citizen? citizen = unitMgr.FindCitizen(unitId);
                    if (house != null && citizen != null)
                    {
                        if (citizen.gameObject != null && !citizen.gameObject.activeSelf)
                        {
                            citizen.gameObject.SetActive(true);
                        }
                        if (house.IsGuestUse && house.m_GuestID != unitId)
                        {
                            house.IsGuestUse = false;
                            house.m_GuestID = 0;
                        }
                        house.GuestSet(citizen);
                        if (house is Building_Canopy) house.Building_Update2(2f);
                    }
                }
                else if (op == 5)
                {
                    var station = FindNearestBuildingOfType<Building_RatronStation>(pos, 2.5f);
                    GBot? gBot = unitMgr.FindGBot(unitId);
                    if (station != null && gBot != null)
                    {
                        station.GuestSet(gBot);
                    }
                }
                else if (op == 7) // Prison release by citizen ID
                {
                    var prison = FindNearestBuildingOfType<Building_Prison>(pos, 2.5f);
                    if (prison != null)
                    {
                        prison.Building_Update2(unitId);
                    }
                    var cit = unitMgr.FindCitizen(unitId);
                    if (cit != null)
                    {
                        if (cit.m_Buff != null)
                        {
                            cit.m_Buff.BuffKill(C_Buff.Criminal);
                            cit.m_Buff.BuffKill(C_Buff.Criminal_Lv2);
                            cit.m_Buff.BuffKill(C_Buff.Imprison);
                        }
                        cit.m_ImprisonCheck = false;
                        if (cit.m_CriminalEffect != null)
                        {
                            cit.m_CriminalEffect.DestroyEffect();
                            cit.m_CriminalEffect = null;
                        }
                        cit.SetZ_Order(back: false);
                        cit.NameUpdate();
                    }
                }
                else if (op == 8) // Prison BuildingWorkingStop
                {
                    var prison = FindNearestBuildingOfType<Building_Prison>(pos, 2.5f);
                    if (prison != null)
                    {
                        for (int i = 0; i < prison.List_PrisonCitizen.Count; i++)
                        {
                            var cit = unitMgr.FindCitizen(prison.List_PrisonCitizen[i]);
                            if (cit != null && cit.m_CriminalEffect != null)
                            {
                                cit.m_CriminalEffect.DestroyEffect();
                                cit.m_CriminalEffect = null;
                            }
                        }
                        prison.BuildingWorkingStop(false);
                    }
                }
                else if (op == 6)
                {
                    var crem = FindNearestCrematory(pos, 2.5f);
                    T_Citizen? target = (T_Citizen?)unitMgr.FindDeathCitizen(unitId) ?? unitMgr.FindGBot(unitId);
                    if (crem != null)
                    {
                        crem.m_ControlNum = 1;
                        crem.m_Body?.m_Animator?.Play("Action");
                        crem.m_ProductIndex = (int)(target is GBot ? TileType.GBot : TileType.A_Citizen);
                    }
                    if (target != null)
                    {
                        target.BodyToDirt(_make_res: false);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[CitizenSyncManager] HandleClientCitizenCarrySync error (op={op}, unitId={unitId}): {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteCarry = false;
            }
        }

        private static bool IsUnitSeatedInBuilding(int unitId)
        {
            var buildings = GameMgr.Instance?._BuildingMgr?.List_Building;
            if (buildings == null) return false;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b is Building_GraveStone gs && gs.List_DeathCitizen != null && gs.List_DeathCitizen.Contains(unitId))
                    return true;
                if (b is Building_Prison pr && pr.List_PrisonCitizen != null && pr.List_PrisonCitizen.Contains(unitId))
                    return true;
                if (b is Building_House hs && hs.IsGuestUse && hs.m_GuestID == unitId)
                    return true;
                if (b is Building_RatronStation rs && rs.IsGuestUse && rs.m_GuestID == unitId)
                    return true;
            }
            return false;
        }

        private static T? FindNearestBuildingOfType<T>(Vector2 pos, float maxDist) where T : Building
        {
            var buildings = GameMgr.Instance?._BuildingMgr?.List_Building;
            if (buildings == null) return null;

            T? best = null;
            float bestDist = maxDist;
            for (int i = 0; i < buildings.Count; i++)
            {
                if (buildings[i] is T b && b != null)
                {
                    float d = Vector2.Distance(b.Pos_Tile, pos);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = b;
                    }
                }
            }
            return best;
        }

        private static Building? FindNearestCrematory(Vector2 pos, float maxDist)
        {
            var buildings = GameMgr.Instance?._BuildingMgr?.List_Building;
            if (buildings == null) return null;

            Building? best = null;
            float bestDist = maxDist;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b != null && (b is Building_Cemetery || b is Building_ElectricCrematory) &&
                    b.m_Info != null &&
                    (b.m_Info.Name == BuildingName.Crematory || b.m_Info.Name == BuildingName.ElectricCrematory))
                {
                    float d = Vector2.Distance(b.Pos_Tile, pos);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = b;
                    }
                }
            }
            return best;
        }

        private void OnHostAnimalUnregistered(AnimalBody animal, int animalId)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading || animalId == 0) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(animalId);
            CoopNetManager.Instance.SendPacket(PacketType.AnimalDeath, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandleClientAnimalDeath(NetDataReader reader)
        {
            if (CoopNetManager.Instance == null || CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) return;
            if (reader.AvailableBytes < 4) return;

            int animalId = reader.GetInt();
            _animalLastSeen.Remove(animalId);

            if (!UnitRegistry.Instance.TryGetAnimal(animalId, out AnimalBody animal) || animal == null)
            {
                var animalList = GameMgr.Instance?._AnimalMgr?.List_Animal;
                if (animalList != null)
                {
                    for (int i = 0; i < animalList.Count; i++)
                    {
                        if (animalList[i] != null && animalList[i].m_ID == animalId)
                        {
                            animal = animalList[i];
                            break;
                        }
                    }
                }
            }

            if (animal != null)
            {
                KillAndCleanupPuppetAnimal(animal);
            }
        }

        private void SweepStaleClientAnimals()
        {
            if (_animalLastSeen.Count == 0) return;

            float now = Time.unscaledTime;
            List<int>? staleIds = null;
            foreach (var kv in _animalLastSeen)
            {
                if (now - kv.Value > 3.0f)
                {
                    staleIds ??= new List<int>();
                    staleIds.Add(kv.Key);
                }
            }

            if (staleIds == null) return;

            for (int i = 0; i < staleIds.Count; i++)
            {
                int id = staleIds[i];
                _animalLastSeen.Remove(id);

                if (UnitRegistry.Instance.TryGetAnimal(id, out AnimalBody animal) &&
                    animal != null &&
                    animal.gameObject != null &&
                    animal.gameObject.activeInHierarchy)
                {
                    KillAndCleanupPuppetAnimal(animal);
                }
            }
        }

        private static void KillAndCleanupPuppetAnimal(AnimalBody animal)
        {
            if (animal == null || animal.gameObject == null) return;

            BrainPuppeteer.Instance.ShutdownAnimalCoroutines(animal);
            MEC.Timing.KillCoroutines(animal._corDeath);

            animal.m_CurHP = 0f;
            animal.m_State = AnimalState.Death;

            if (animal.m_Box != null)
            {
                animal.m_Box.enabled = false;
            }
            if (animal.m_UnitHP.Obj != null)
            {
                animal.m_UnitHP.Obj.SetActive(false);
            }

            try
            {
                animal.SetAniState(AnimalState.Death, false);
            }
            catch { }

            GameMgr.Instance?._AnimalMgr?.List_Animal?.Remove(animal);
            UnitRegistry.Instance.UnregisterAnimal(animal);

            if (animal.gameObject.activeInHierarchy)
            {
                animal._corDeath = MEC.Timing.RunCoroutine(AnimalFadeAndDeactivateC(animal));
            }
        }

        private static System.Collections.Generic.IEnumerator<float> AnimalFadeAndDeactivateC(AnimalBody animal)
        {
            yield return MEC.Timing.WaitForSeconds(0.85f);
            if (animal != null && animal.gameObject != null && animal.m_State == AnimalState.Death &&
                (animal.m_Box == null || !animal.m_Box.enabled))
            {
                animal.gameObject.SetActive(false);
            }
        }
    }
}
