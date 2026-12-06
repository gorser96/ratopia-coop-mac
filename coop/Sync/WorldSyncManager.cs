using System;
using System.Collections.Generic;
using System.Reflection;
using LiteNetLib;
using LiteNetLib.Utils;
using RatopiaCoop.Network;
using RatopiaCoop.Patches;
using RatopiaUnitBrain.Puppeteer;
using RatopiaUnitBrain.Registry;
using UnityEngine;

namespace RatopiaCoop.Sync
{
    public class WorldSyncManager : MonoBehaviour
    {
        public static WorldSyncManager Instance { get; private set; } = null!;

        public bool IsApplyingRemoteTile { get; private set; }
        public bool IsApplyingRemoteWorldObject { get; private set; }
        public bool IsApplyingRemoteBuildingWork { get; private set; }
        public bool IsApplyingRemotePlantBP { get; private set; }
        public bool IsApplyingCitizenAssignment { get; private set; }
        public bool IsApplyingRemoteContaminants { get; private set; }
        public GameUnit? OverrideConstructingWorkUnit { get; private set; }
        public float OverrideConstructingWorkValue { get; private set; }

        // BUG FIX #8: Increase time sync frequency for better synchronization
        private float _timeSyncInterval = 0.5f; // Every 0.5 seconds (was 1.5s)
        private float _lastTimeSync;

        private float _worldObjectScanInterval = 1.0f;
        private float _lastWorldObjectScan;
        private float _worldObjectBatchInterval = 5.0f;
        private float _lastWorldObjectBatch;
        private readonly Dictionary<Vector2Int, byte> _cachedPlantLevels = new Dictionary<Vector2Int, byte>();
        private ushort _worldObjBatchSeq;
        private ushort _activeClientWorldObjBatchSeq;
        private readonly HashSet<Vector2Int> _pendingWorldObjPositions = new HashSet<Vector2Int>();

        // Floor contaminants (disease vectors)
        private const float ContaminantsBatchInterval = 4.0f;
        private const float ContaminantsDirtyThrottle = 0.4f;
        private float _lastContaminantsSync;
        private bool _contaminantsDirty;

        // Hybrid building sync: delta every 4s (0 bytes when idle) + full batch every 18s
        private const float BuildingDeltaInterval = 4.0f;
        private const float BuildingFullBatchInterval = 18.0f;
        private float _lastBuildingDelta;
        private float _lastBuildingFullBatch;
        private ushort _buildingBatchSeq;
        private ushort _activeClientBuildingBatchSeq;
        private readonly Dictionary<int, BuildingStateSignature> _cachedBuildingStates = new Dictionary<int, BuildingStateSignature>();
        private readonly List<Building> _buildingScanBuffer = new List<Building>(256);
        private readonly List<Building> _buildingChangedBuffer = new List<Building>(32);
        private readonly HashSet<Building> _seenClientBuildingsInBatch = new HashSet<Building>();

        private struct BuildingStateSignature : IEquatable<BuildingStateSignature>
        {
            public BuildingName Name;
            public float PosX;
            public float PosY;
            public float CurHP;
            public float MaxHP;
            public byte BuildState;
            public bool Activation;
            public bool CustomActivation;
            public short ProductIndex;
            public short RecipeNum;
            public short MilitaryIndex;
            public short ProductType;
            public byte Variation;
            public int MasterId;

            public static BuildingStateSignature FromBuilding(Building b)
            {
                return new BuildingStateSignature
                {
                    Name = b.m_Info != null ? b.m_Info.Name : default,
                    PosX = b.Pos_Tile.x,
                    PosY = b.Pos_Tile.y,
                    CurHP = Mathf.Round(b.m_CurHP * 100f) * 0.01f,
                    MaxHP = b.m_MaxHP,
                    BuildState = (byte)b.m_BuildState,
                    Activation = b.m_Activation,
                    CustomActivation = b.m_CustomActivation,
                    ProductIndex = (short)b.m_ProductIndex,
                    RecipeNum = (short)b.m_RecipeNum,
                    MilitaryIndex = (short)b.m_MilitaryIndex,
                    ProductType = (short)b.m_ProductType,
                    Variation = (byte)Mathf.Clamp(b.m_VariationNum, 0, 255),
                    MasterId = b.m_Master != null ? b.m_Master.m_ID : 0
                };
            }

            public bool Equals(BuildingStateSignature other)
            {
                return Name == other.Name &&
                       Mathf.Abs(PosX - other.PosX) < 0.01f &&
                       Mathf.Abs(PosY - other.PosY) < 0.01f &&
                       Mathf.Abs(CurHP - other.CurHP) < 0.05f &&
                       Mathf.Abs(MaxHP - other.MaxHP) < 0.05f &&
                       BuildState == other.BuildState &&
                       Activation == other.Activation &&
                       CustomActivation == other.CustomActivation &&
                       ProductIndex == other.ProductIndex &&
                       RecipeNum == other.RecipeNum &&
                       MilitaryIndex == other.MilitaryIndex &&
                       ProductType == other.ProductType &&
                       Variation == other.Variation &&
                       MasterId == other.MasterId;
            }
        }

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
                CoopNetManager.Instance.OnDisconnectedEvent += HandleDisconnected;
            }
        }

        private void HandleDisconnected()
        {
            _cachedBuildingStates.Clear();
            _seenClientBuildingsInBatch.Clear();
            _cachedPlantLevels.Clear();
            _pendingWorldObjPositions.Clear();
            _contaminantsDirty = false;
            _activeClientBuildingBatchSeq = 0;
        }

        private void Update()
        {
            // Host sends periodic time & pause sync to keep both games synchronized
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsHost && CoopNetManager.Instance.IsConnected)
            {
                if (Time.time - _lastTimeSync >= _timeSyncInterval)
                {
                    _lastTimeSync = Time.time;
                    SendTimeSync();
                }

                UpdateWorldObjects();
                UpdateContaminants();
                UpdateBuildingsSync();
            }
        }

        public void SendTileDestroyed(int x, int y, bool isWater = false)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(x);
            writer.Put(y);
            writer.Put(isWater);
            CoopNetManager.Instance.SendPacket(PacketType.TileDestroyed, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendRequestMineTile(int x, int y, bool isWater)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(x);
            writer.Put(y);
            writer.Put(isWater);
            CoopNetManager.Instance.SendPacket(PacketType.RequestMineTile, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendTileCreated(int tileType, int x, int y, int attNum)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(tileType);
            writer.Put(x);
            writer.Put(y);
            writer.Put(attNum);
            CoopNetManager.Instance.SendPacket(PacketType.TileCreated, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendTileHpUpdate(int x, int y, bool isWater, float hp, float maxHp)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(x);
            writer.Put(y);
            writer.Put(isWater);
            writer.Put(hp);
            writer.Put(maxHp);
            CoopNetManager.Instance.SendPacket(PacketType.TileHpUpdate, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendPlaceBlueprint(string buildInfoName, Vector2 pos, int attNum, int funcNum)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(buildInfoName);
            writer.Put(pos.x);
            writer.Put(pos.y);
            writer.Put(attNum);
            writer.Put(funcNum);
            CoopNetManager.Instance.SendPacket(PacketType.OrderPlaceBlueprint, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendCancelBlueprint(float x, float y)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(x);
            writer.Put(y);
            CoopNetManager.Instance.SendPacket(PacketType.OrderCancelBlueprint, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendBuildingCompleted(string buildName, Vector2 pos, int attNum, int funcNum = 0)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(buildName);
            writer.Put(pos.x);
            writer.Put(pos.y);
            writer.Put(attNum);
            writer.Put(funcNum);
            CoopNetManager.Instance.SendPacket(PacketType.BuildingCompleted, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendBuildingDemolished(float x, float y)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(x);
            writer.Put(y);
            CoopNetManager.Instance.SendPacket(PacketType.BuildingDemolished, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendRequestBlueprintWork(float posX, float posY, float workAmount, bool requestComplete)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(posX);
            writer.Put(posY);
            writer.Put(workAmount);
            writer.Put(requestComplete);
            CoopNetManager.Instance.SendPacket(PacketType.RequestBlueprintWork, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendBlueprintProgress(BP_Building bp)
        {
            if (bp == null || bp.m_MatBox == null || bp.m_MatBox.m_Slot == null) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(bp.Pos_Tile.x);
            writer.Put(bp.Pos_Tile.y);
            writer.Put((byte)bp.m_BuildState);
            writer.Put(bp.m_CurTime);
            byte slotCount = (byte)Mathf.Min(bp.m_MatBox.m_Slot.Length, 16);
            writer.Put(slotCount);
            for (int i = 0; i < slotCount; i++)
            {
                writer.Put(bp.m_MatBox.m_Slot[i] != null ? bp.m_MatBox.m_Slot[i].m_CurNum : 0);
            }
            CoopNetManager.Instance.SendPacket(PacketType.BlueprintProgressSync, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendRequestBuildingWork(float posX, float posY, bool isDemolish, float workAmount)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(posX);
            writer.Put(posY);
            writer.Put(isDemolish);
            writer.Put(workAmount);
            CoopNetManager.Instance.SendPacket(PacketType.RequestBuildingWork, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendRequestTileRepair(int x, int y, bool isWater, float fixAmount)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(x);
            writer.Put(y);
            writer.Put(isWater);
            writer.Put(fixAmount);
            CoopNetManager.Instance.SendPacket(PacketType.RequestTileRepair, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendRequestTileDemolition(int x, int y, bool isWater, float dmgAmount)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(x);
            writer.Put(y);
            writer.Put(isWater);
            writer.Put(dmgAmount);
            CoopNetManager.Instance.SendPacket(PacketType.RequestTileDemolition, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendBuildingHealthSync(Building bld)
        {
            if (bld == null || CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(bld.Pos_Tile.x);
            writer.Put(bld.Pos_Tile.y);
            writer.Put(bld.m_CurHP);
            writer.Put(bld.m_MaxHP);
            writer.Put((byte)bld.m_BuildState);
            CoopNetManager.Instance.SendPacket(PacketType.BuildingHealthSync, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendCitizenAssignment(int citizenId, byte op, Building? building, int extra)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || SaveTransferManager.IsWorldLoading)
                return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(citizenId);
            writer.Put(op);
            writer.Put(extra);
            bool hasBuilding = building != null && building.m_Info != null;
            writer.Put(hasBuilding);
            if (building != null && building.m_Info != null)
            {
                writer.Put(building.m_Info.Name.ToString());
                writer.Put(building.Pos_Tile.x);
                writer.Put(building.Pos_Tile.y);
            }
            CoopNetManager.Instance.SendPacket(PacketType.CitizenAssignment, writer, DeliveryMethod.ReliableOrdered);
        }

        public void NotifyWeatherChanged()
        {
            if (CoopNetManager.Instance != null && CoopNetManager.Instance.IsConnected && CoopNetManager.Instance.IsHost && !SaveTransferManager.IsWorldLoading)
            {
                SendTimeSync();
            }
        }

        private void SendTimeSync()
        {
            if (GameMgr.Instance == null || GameMgr.Instance._SysMgr == null) return;
            var sys = GameMgr.Instance._SysMgr;
            var weather = GameMgr.Instance._WeatherMgr;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(sys.m_Day);
            writer.Put(sys.m_Hour);
            writer.Put(sys.m_Minute);
            writer.Put(weather != null ? (int)weather.m_SeasonState : 0);
            writer.Put(sys.IsGamePause());
            writer.Put(Time.timeScale);
            writer.Put((byte)(weather != null ? weather.m_WeatherState : WeatherState.Sunny));

            CoopNetManager.Instance.SendPacket(PacketType.TimeSync, writer, DeliveryMethod.ReliableOrdered);
        }

        // BUG FIX #8: Send pause acknowledgment from client to host
        private void SendPauseAck(bool isPaused)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(isPaused);
            CoopNetManager.Instance.SendPacket(PacketType.PauseAck, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandlePacket(PacketType type, NetDataReader reader)
        {
            switch (type)
            {
                case PacketType.TileDestroyed:
                {
                    // Host is the authority - Host must NEVER accept TileDestroyed from a client!
                    if (CoopNetManager.Instance.IsHost)
                    {
                        Plugin.Log.LogWarning("[WorldSyncManager] Ignored TileDestroyed packet received on Host. Only Host can destroy tiles.");
                        break;
                    }

                    int x = reader.GetInt();
                    int y = reader.GetInt();
                    bool isWater = reader.AvailableBytes >= 1 && reader.GetBool();
                    ApplyRemoteTileDestroyed(x, y, isWater);
                    break;
                }
                case PacketType.RequestMineTile:
                {
                    // Only Host processes manual mining requests from Client
                    if (!CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading)
                        break;

                    int x = reader.GetInt();
                    int y = reader.GetInt();
                    bool isWater = reader.AvailableBytes >= 1 && reader.GetBool();
                    HandleClientMineTileRequest(x, y, isWater);
                    break;
                }
                case PacketType.TileCreated:
                {
                    // Host is the authority - Host must NEVER accept TileCreated from a client!
                    if (CoopNetManager.Instance.IsHost)
                    {
                        Plugin.Log.LogWarning("[WorldSyncManager] Ignored TileCreated packet received on Host. Only Host can create tiles.");
                        break;
                    }

                    int tType = reader.GetInt();
                    int x = reader.GetInt();
                    int y = reader.GetInt();
                    int attNum = reader.GetInt();
                    ApplyRemoteTileCreated(tType, x, y, attNum);
                    break;
                }
                case PacketType.TileHpUpdate:
                {
                    if (CoopNetManager.Instance.IsHost) break;
                    if (reader.AvailableBytes < 17) break;

                    int x = reader.GetInt();
                    int y = reader.GetInt();
                    bool isWater = reader.GetBool();
                    float hp = reader.GetFloat();
                    float maxHp = reader.GetFloat();
                    ApplyRemoteTileHpUpdate(x, y, isWater, hp, maxHp);
                    break;
                }
                case PacketType.OrderPlaceBlueprint:
                {
                    string buildName = reader.GetString();
                    float posX = reader.GetFloat();
                    float posY = reader.GetFloat();
                    int att = reader.GetInt();
                    int func = reader.GetInt();
                    ApplyRemoteBlueprint(buildName, new Vector2(posX, posY), att, func);
                    break;
                }
                case PacketType.OrderCancelBlueprint:
                {
                    float x = reader.GetFloat();
                    float y = reader.GetFloat();
                    ApplyRemoteCancelBlueprint(x, y);
                    break;
                }
                case PacketType.BuildingCompleted:
                {
                    // Host is the authority - Host must NEVER accept BuildingCompleted from a client!
                    if (CoopNetManager.Instance.IsHost)
                    {
                        Plugin.Log.LogWarning("[WorldSyncManager] Ignored BuildingCompleted packet received on Host. Only Host completes buildings.");
                        break;
                    }

                    string bName = reader.GetString();
                    float posX = reader.GetFloat();
                    float posY = reader.GetFloat();
                    int att = reader.GetInt();
                    int funcNum = reader.AvailableBytes >= 4 ? reader.GetInt() : 0;
                    ApplyRemoteBuildingCompleted(bName, new Vector2(posX, posY), att, funcNum);
                    break;
                }
                case PacketType.BuildingDemolished:
                {
                    // Host is the authority - Host must NEVER accept BuildingDemolished from a client!
                    if (CoopNetManager.Instance.IsHost)
                    {
                        Plugin.Log.LogWarning("[WorldSyncManager] Ignored BuildingDemolished packet received on Host. Only Host demolishes buildings.");
                        break;
                    }

                    float x = reader.GetFloat();
                    float y = reader.GetFloat();
                    ApplyRemoteBuildingDemolished(x, y);
                    break;
                }
                case PacketType.TimeSync:
                {
                    if (CoopNetManager.Instance.IsHost) break;
                    // BUG FIX #8: More robust time synchronization
                    if (reader.AvailableBytes >= 20)
                    {
                        int day = reader.GetInt();
                        int hour = reader.GetInt();
                        int min = reader.GetInt();
                        int season = reader.GetInt();
                        bool isPaused = reader.GetBool();
                        float timeScale = reader.GetFloat();
                        byte weatherStateByte = reader.AvailableBytes >= 1 ? reader.GetByte() : (byte)WeatherState.Sunny;

                        ApplyRemoteTime(day, hour, min, season, weatherStateByte);
                        SystemPatches.ApplyNetworkPause(isPaused, timeScale);
                    }
                    break;
                }
                case PacketType.GamePause:
                {
                    if (CoopNetManager.Instance.IsHost) break;
                    // BUG FIX #8: Immediate pause synchronization
                    if (reader.AvailableBytes >= 5)
                    {
                        bool isPaused = reader.GetBool();
                        float timeScale = reader.GetFloat();
                        SystemPatches.ApplyNetworkPause(isPaused, timeScale);

                        Plugin.Log.LogInfo($"[WorldSyncManager] Received GamePause: paused={isPaused}, timeScale={timeScale}");

                        // Send acknowledgment back to host
                        if (!CoopNetManager.Instance.IsHost)
                        {
                            SendPauseAck(isPaused);
                        }
                    }
                    break;
                }
                case PacketType.PauseAck:
                {
                    // BUG FIX #8: Client confirmed pause state
                    if (reader.AvailableBytes >= 1)
                    {
                        bool clientPaused = reader.GetBool();
                        Plugin.Log.LogInfo($"[WorldSyncManager] Client acknowledged pause state: {clientPaused}");
                    }
                    break;
                }
                case PacketType.InvasionAlert:
                {
                    if (reader.AvailableBytes >= 5)
                    {
                        int num = reader.GetInt();
                        bool delay = reader.GetBool();
                        string str = reader.GetString();
                        SystemPatches.ApplyNetworkInvasion(num, delay, str);
                    }
                    break;
                }
                case PacketType.WorldObjectUpdate:
                {
                    if (CoopNetManager.Instance.IsHost) break;
                    if (reader.AvailableBytes >= 10)
                    {
                        int x = reader.GetInt();
                        int y = reader.GetInt();
                        byte level = reader.GetByte();
                        bool isDestroyed = reader.GetBool();
                        short tileType = reader.AvailableBytes >= 2 ? reader.GetShort() : (short)0;
                        ApplyRemoteWorldObject(x, y, level, isDestroyed, (TileType)tileType);
                    }
                    break;
                }
                case PacketType.WorldObjectBatchSync:
                {
                    if (CoopNetManager.Instance.IsHost) break;
                    if (reader.AvailableBytes >= 6)
                    {
                        ushort batchSeq = reader.GetUShort();
                        bool isFirst = reader.GetBool();
                        bool isLast = reader.GetBool();
                        short count = reader.GetShort();

                        if (isFirst || batchSeq != _activeClientWorldObjBatchSeq)
                        {
                            _activeClientWorldObjBatchSeq = batchSeq;
                            _pendingWorldObjPositions.Clear();
                        }

                        for (int i = 0; i < count; i++)
                        {
                            if (reader.AvailableBytes < 7) break;
                            short x = reader.GetShort();
                            short y = reader.GetShort();
                            byte level = reader.GetByte();
                            short tileType = reader.GetShort();
                            _pendingWorldObjPositions.Add(new Vector2Int(x, y));
                            ApplyRemoteWorldObject(x, y, level, false, (TileType)tileType);
                        }

                        if (isLast && !SaveTransferManager.IsWorldLoading && GameMgr.Instance?._EnvMgr?.List_WorldObj != null)
                        {
                            try
                            {
                                IsApplyingRemoteWorldObject = true;
                                var localList = GameMgr.Instance._EnvMgr.List_WorldObj;
                                for (int i = localList.Count - 1; i >= 0; i--)
                                {
                                    var wo = localList[i];
                                    if (wo == null) continue;
                                    var posKey = new Vector2Int(Mathf.RoundToInt(wo.m_Pos.x), Mathf.RoundToInt(wo.m_Pos.y));
                                    if (!_pendingWorldObjPositions.Contains(posKey))
                                    {
                                        wo.DestroyObj(false, false, null);
                                    }
                                }
                            }
                            finally
                            {
                                IsApplyingRemoteWorldObject = false;
                            }
                        }
                    }
                    break;
                }
                case PacketType.RequestHarvestWorldObj:
                {
                    if (!CoopNetManager.Instance.IsHost) break;
                    if (reader.AvailableBytes >= 8)
                    {
                        int x = reader.GetInt();
                        int y = reader.GetInt();
                        bool isDestroy = reader.AvailableBytes >= 1 && reader.GetBool();
                        HandleClientHarvestRequest(x, y, isDestroy);
                    }
                    break;
                }
                case PacketType.RequestBlueprintDeposit:
                {
                    if (!CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 14)
                    {
                        float x = reader.GetFloat();
                        float y = reader.GetFloat();
                        TileType tileType = (TileType)reader.GetShort();
                        int count = reader.GetInt();
                        HandleClientBlueprintDeposit(x, y, tileType, count);
                    }
                    break;
                }
                case PacketType.RequestBlueprintWork:
                {
                    if (!CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 13)
                    {
                        float x = reader.GetFloat();
                        float y = reader.GetFloat();
                        float workAmount = reader.GetFloat();
                        bool requestComplete = reader.GetBool();
                        HandleClientBlueprintWork(x, y, workAmount, requestComplete);
                    }
                    break;
                }
                case PacketType.BlueprintProgressSync:
                {
                    if (!CoopNetManager.Instance.IsClient || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 14)
                    {
                        float x = reader.GetFloat();
                        float y = reader.GetFloat();
                        BP_State state = (BP_State)reader.GetByte();
                        float curTime = reader.GetFloat();
                        byte slotCount = reader.GetByte();
                        int[] slotCurNums = new int[slotCount];
                        for (int i = 0; i < slotCount && reader.AvailableBytes >= 4; i++)
                        {
                            slotCurNums[i] = reader.GetInt();
                        }
                        ApplyRemoteBlueprintProgress(x, y, state, curTime, slotCurNums);
                    }
                    break;
                }
                case PacketType.PlantBlueprintSync:
                {
                    if (SaveTransferManager.IsWorldLoading || reader.AvailableBytes < 9) break;
                    byte op = reader.GetByte();
                    HandlePlantBlueprintPacket(op, reader);
                    break;
                }
                case PacketType.RequestBuildingWork:
                {
                    if (!CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 13)
                    {
                        float x = reader.GetFloat();
                        float y = reader.GetFloat();
                        bool isDemolish = reader.GetBool();
                        float workAmount = reader.GetFloat();
                        HandleClientBuildingWork(x, y, isDemolish, workAmount);
                    }
                    break;
                }
                case PacketType.RequestTileRepair:
                {
                    if (!CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 13)
                    {
                        int x = reader.GetInt();
                        int y = reader.GetInt();
                        bool isWater = reader.GetBool();
                        float fixAmount = reader.GetFloat();
                        HandleClientTileRepair(x, y, isWater, fixAmount);
                    }
                    break;
                }
                case PacketType.RequestTileDemolition:
                {
                    if (!CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 13)
                    {
                        int x = reader.GetInt();
                        int y = reader.GetInt();
                        bool isWater = reader.GetBool();
                        float dmgAmount = reader.GetFloat();
                        HandleClientTileDemolition(x, y, isWater, dmgAmount);
                    }
                    break;
                }
                case PacketType.BuildingHealthSync:
                {
                    if (!CoopNetManager.Instance.IsClient || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 17)
                    {
                        float x = reader.GetFloat();
                        float y = reader.GetFloat();
                        float curHp = reader.GetFloat();
                        float maxHp = reader.GetFloat();
                        BuildState state = (BuildState)reader.GetByte();
                        ApplyRemoteBuildingHealth(x, y, curHp, maxHp, state);
                    }
                    break;
                }
                case PacketType.CitizenAssignment:
                {
                    if (SaveTransferManager.IsWorldLoading || reader.AvailableBytes < 10) break;
                    HandleCitizenAssignmentPacket(reader);
                    break;
                }
                case PacketType.RequestCleanContaminant:
                {
                    if (!CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 8)
                    {
                        HandleClientCleanContaminant(reader.GetFloat(), reader.GetFloat());
                    }
                    break;
                }
                case PacketType.ContaminantsSync:
                {
                    if (!CoopNetManager.Instance.IsClient || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 2)
                    {
                        HandleContaminantsSync(reader);
                    }
                    break;
                }
                case PacketType.RequestBuildingAction:
                {
                    if (!CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 17)
                    {
                        byte op = reader.GetByte();
                        float x = reader.GetFloat();
                        float y = reader.GetFloat();
                        int arg1 = reader.GetInt();
                        int arg2 = reader.GetInt();
                        HandleClientBuildingAction(op, x, y, arg1, arg2);
                    }
                    break;
                }
                case PacketType.BuildingBatchSync:
                {
                    if (!CoopNetManager.Instance.IsClient || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 7)
                    {
                        HandleBuildingBatchSync(reader);
                    }
                    break;
                }
                case PacketType.RequestBuildingLink:
                {
                    if (!CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 17)
                    {
                        HandleBuildingLinkPacket(reader, broadcast: true);
                    }
                    break;
                }
                case PacketType.BuildingLinkSync:
                {
                    if (!CoopNetManager.Instance.IsClient || SaveTransferManager.IsWorldLoading) break;
                    if (reader.AvailableBytes >= 17)
                    {
                        HandleBuildingLinkPacket(reader, broadcast: false);
                    }
                    break;
                }
            }
        }

        private static MethodInfo? _destroyTileMethod;
        private static ParameterInfo[]? _destroyTileParams;
        private static bool _destroyTileResolved;

        private static void InvokeDestroyTile(C_Tile tile, bool dirCheck, bool wCheck = true)
        {
            if (tile == null) return;

            if (!_destroyTileResolved)
            {
                _destroyTileResolved = true;
                MethodInfo? best = null;
                ParameterInfo[]? bestParams = null;
                foreach (var m in typeof(C_Tile).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "DestroyTile") continue;
                    var ps = m.GetParameters();
                    if (best == null || ps.Length > bestParams!.Length)
                    {
                        best = m;
                        bestParams = ps;
                    }
                }
                _destroyTileMethod = best;
                _destroyTileParams = bestParams;
            }

            if (_destroyTileMethod == null || _destroyTileParams == null)
            {
                Plugin.Log.LogError("[WorldSyncManager] Could not resolve C_Tile.DestroyTile via reflection.");
                return;
            }

            var args = new object?[_destroyTileParams.Length];
            for (int i = 0; i < _destroyTileParams.Length; i++)
            {
                if (i == 0 && _destroyTileParams[i].ParameterType == typeof(bool))
                {
                    args[i] = dirCheck;
                }
                else if (i == 1 && _destroyTileParams[i].ParameterType == typeof(bool))
                {
                    args[i] = wCheck;
                }
                else if (_destroyTileParams[i].HasDefaultValue)
                {
                    args[i] = _destroyTileParams[i].DefaultValue;
                }
                else if (_destroyTileParams[i].ParameterType.IsValueType)
                {
                    args[i] = Activator.CreateInstance(_destroyTileParams[i].ParameterType);
                }
                else
                {
                    args[i] = null;
                }
            }

            _destroyTileMethod.Invoke(tile, args);
        }

        private void HandleClientMineTileRequest(int x, int y, bool isWater)
        {
            var tileMgr = GameMgr.Instance?._TileMgr;
            if (tileMgr == null || !tileMgr.IsInsideMap(x, y)) return;

            C_Tile? tile = isWater ? tileMgr.GetWaterTile(x, y) : tileMgr.GetTile(x, y);
            if (tile != null && !tile.IsDestroy)
            {
                // Host destroys the tile normally; TilePatches will broadcast TileDestroyed to Client
                InvokeDestroyTile(tile, !isWater);
            }
        }

        private void ApplyRemoteTileDestroyed(int x, int y, bool isWater)
        {
            var tileMgr = GameMgr.Instance?._TileMgr;
            if (tileMgr == null || !tileMgr.IsInsideMap(x, y)) return;

            try
            {
                IsApplyingRemoteTile = true;
                if (isWater)
                {
                    C_Tile? waterTile = tileMgr.GetWaterTile(x, y);
                    if (waterTile != null && !waterTile.IsDestroy)
                    {
                        DetachPuppetWorkGauges(waterTile);
                        InvokeDestroyTile(waterTile, false);
                    }
                    ClearWorkMarksAtPosition(x, y, waterTile);
                }
                else
                {
                    C_Tile? mainTile = tileMgr.GetTile(x, y);
                    if (mainTile != null && !mainTile.IsDestroy)
                    {
                        DetachPuppetWorkGauges(mainTile);
                        InvokeDestroyTile(mainTile, true);
                    }
                    ClearWorkMarksAtPosition(x, y, mainTile);
                }
            }
            finally
            {
                IsApplyingRemoteTile = false;
            }
        }

        private void ApplyRemoteTileHpUpdate(int x, int y, bool isWater, float hp, float maxHp)
        {
            var tileMgr = GameMgr.Instance?._TileMgr;
            if (tileMgr == null || !tileMgr.IsInsideMap(x, y)) return;

            C_Tile? tile = isWater ? tileMgr.GetWaterTile(x, y) : tileMgr.GetTile(x, y);
            if (tile == null || tile.IsDestroy) return;

            try
            {
                IsApplyingRemoteTile = true;
                if (maxHp > 0f) tile.m_MaxHP = maxHp;
                float clampMax = tile.m_MaxHP > 0f ? tile.m_MaxHP : hp;
                tile.m_HP = Mathf.Clamp(hp, 0f, clampMax);

                if (!tile.IsWater)
                {
                    if (tile.m_HP < tile.m_MaxHP)
                    {
                        tile.TC_Effect_Check();
                    }
                    else
                    {
                        tile.Remove_TC_Effect();
                    }
                }

                if (tile.m_HP >= tile.m_MaxHP)
                {
                    var sysMgr = GameMgr.Instance?._SysMgr;
                    if (sysMgr?.List_RepairMark != null)
                    {
                        for (int i = sysMgr.List_RepairMark.Count - 1; i >= 0; i--)
                        {
                            var wm = sysMgr.List_RepairMark[i];
                            if (wm != null && wm.m_Tile == tile)
                            {
                                wm.WorkMarkDestroy(_IsFinish: true);
                            }
                        }
                    }

                    var localQueen = QueenSyncManager.Instance?.LocalCharacter;
                    if (localQueen != null && localQueen.m_CharState == CharState.Building &&
                        localQueen.m_WorkTimeGauge != null && localQueen.m_WorkTimeGauge.IsGaugeAcitve() &&
                        localQueen.m_CheckBox?.m_Tile == tile)
                    {
                        localQueen.SetCharState(CharState.None);
                        localQueen.m_WorkTimeGauge.StopGauge(TypeOrder.Repairing);
                        localQueen.SetAniState(AniState.Idle, _loop: true, _now: true);
                    }
                }

                if (GameMgr.Instance?._OverView != null && GameMgr.Instance._OverView.m_Tile == tile)
                {
                    GameMgr.Instance._OverView.TileHpTxt_Update();
                }
            }
            finally
            {
                IsApplyingRemoteTile = false;
            }
        }

        private void ApplyRemoteTileCreated(int tileType, int x, int y, int attNum)
        {
            if (GameMgr.Instance == null || GameMgr.Instance._TileMgr == null) return;

            try
            {
                IsApplyingRemoteTile = true;
                GameMgr.Instance._TileMgr.MakeTile((TileType)tileType, new Vector2(x, y), attNum);
            }
            finally
            {
                IsApplyingRemoteTile = false;
            }
        }

        private static void DetachPuppetWorkGauges(C_Tile tile)
        {
            if (tile == null || tile.Tf == null) return;
            var gauges = tile.GetComponentsInChildren<WorkTimeGauge>(true);
            if (gauges == null || gauges.Length == 0) return;

            var allUnits = UnitRegistry.Instance.GetAllUnits();
            for (int i = 0; i < gauges.Length; i++)
            {
                var g = gauges[i];
                if (g == null) continue;
                GameUnit? owner = null;
                for (int j = 0; j < allUnits.Count; j++)
                {
                    if (allUnits[j] != null && allUnits[j].m_WorkTimeGauge == g)
                    {
                        owner = allUnits[j];
                        break;
                    }
                }
                if (owner != null)
                {
                    BrainPuppeteer.Instance.StopPuppetWorkGauge(owner);
                }
                else
                {
                    g.transform.SetParent(null);
                    g.gameObject.SetActive(false);
                }
            }
        }

        private static BP_Building? FindBlueprintAt(float posX, float posY, BuildingName? expectedName = null)
        {
            var bpList = GameMgr.Instance?._BuildingMgr?.List_BP_BlueBuilding;
            if (bpList == null) return null;

            Vector2 target = new Vector2(posX, posY);
            BP_Building? best = null;
            float bestDistSq = 0.09f; // < 0.3 tiles prevents adjacent 0.5f / 1.0f collisions

            for (int i = 0; i < bpList.Count; i++)
            {
                var bp = bpList[i];
                if (bp == null || bp.m_BuildState == BP_State.Finish) continue;
                if (expectedName.HasValue && bp.m_Info != null && bp.m_Info.Name != expectedName.Value) continue;

                float distSq = (bp.Pos_Tile - target).sqrMagnitude;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    best = bp;
                }
            }
            return best;
        }

        private static BP_Plant? FindPlantBlueprintAt(float posX, float posY)
        {
            var list = GameMgr.Instance?._PoolMgr?.List_BP_Plant;
            if (list == null) return null;

            Vector2 target = new Vector2(posX, posY);
            BP_Plant? best = null;
            float bestDistSq = 0.09f;

            for (int i = 0; i < list.Count; i++)
            {
                var bp = list[i];
                if (bp == null || bp.m_BuildState == BP_State.Finish) continue;

                float distSq = (bp.Pos_Tile - target).sqrMagnitude;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    best = bp;
                }
            }
            return best;
        }

        private static Building? FindBuildingAt(float posX, float posY)
        {
            var bMgr = GameMgr.Instance?._BuildingMgr;
            if (bMgr == null) return null;

            Vector2 target = new Vector2(posX, posY);
            Building? best = null;
            float bestDistSq = 0.09f;

            void Scan(System.Collections.IList? list)
            {
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is Building b && b != null)
                    {
                        float d = (b.Pos_Tile - target).sqrMagnitude;
                        if (d < bestDistSq)
                        {
                            bestDistSq = d;
                            best = b;
                        }
                    }
                }
            }

            Scan(bMgr.List_Building);
            if (best == null) Scan(bMgr.List_HeavyWire);
            if (best == null) Scan(bMgr.List_Wallpaper);
            return best;
        }

        private static Building? FindBuildingByNameAndPos(string buildingNameStr, float posX, float posY)
        {
            var bMgr = GameMgr.Instance?._BuildingMgr;
            if (bMgr == null) return null;

            bool hasName = Enum.TryParse<BuildingName>(buildingNameStr, out var targetName);
            Vector2 target = new Vector2(posX, posY);
            Building? best = null;
            float bestDistSq = 0.25f;

            void Scan(System.Collections.IList? list)
            {
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is Building b && b != null)
                    {
                        if (hasName && (b.m_Info == null || b.m_Info.Name != targetName)) continue;
                        float d = (b.Pos_Tile - target).sqrMagnitude;
                        if (d < bestDistSq)
                        {
                            bestDistSq = d;
                            best = b;
                        }
                    }
                }
            }

            Scan(bMgr.List_Building);
            if (best == null) Scan(bMgr.List_HeavyWire);
            if (best == null) Scan(bMgr.List_Wallpaper);
            return best ?? FindBuildingAt(posX, posY);
        }

        private void HandleCitizenAssignmentPacket(NetDataReader reader)
        {
            int citizenId = reader.GetInt();
            byte op = reader.GetByte();
            int extra = reader.GetInt();
            bool hasBuilding = reader.GetBool();
            string bName = string.Empty;
            float bx = 0f;
            float by = 0f;
            if (hasBuilding && reader.AvailableBytes >= 9)
            {
                bName = reader.GetString();
                bx = reader.GetFloat();
                by = reader.GetFloat();
            }

            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            var citizen = unitMgr?.List_Citizen?.Find(c => c != null && c.m_ID == citizenId);
            if (citizen == null) return;

            Building? targetBld = hasBuilding ? FindBuildingByNameAndPos(bName, bx, by) : null;

            if (CoopNetManager.Instance.IsHost)
            {
                // Execute Client assignment request authoritatively on Host (Host Postfixes broadcast authoritative result)
                switch (op)
                {
                    case 0 when targetBld != null:
                        if (citizen.m_Job != targetBld)
                        {
                            if (citizen.m_Job != null) citizen.JobFire(_buffcheck: false);
                            if (targetBld.m_BuildInfoUI != null)
                            {
                                targetBld.m_BuildInfoUI.UnitBatchAtJob(citizen);
                            }
                            else
                            {
                                if (targetBld.m_Master != null) targetBld.m_Master.JobFire(_buffcheck: false);
                                targetBld.m_Master = citizen;
                                citizen.JobSet(targetBld);
                            }
                        }
                        else
                        {
                            SendCitizenAssignment(citizen.m_ID, 0, targetBld, 0);
                        }
                        break;
                    case 1:
                        if (citizen.m_Job != null) citizen.JobFire(extra != 0);
                        else SendCitizenAssignment(citizen.m_ID, 1, null, 0);
                        break;
                    case 2 when targetBld is Building_House:
                        if (citizen.m_Home != targetBld)
                        {
                            if (citizen.m_Home != null) citizen.HomeFire();
                            citizen.HomeSet(targetBld, extra);
                        }
                        else
                        {
                            SendCitizenAssignment(citizen.m_ID, 2, targetBld, extra);
                        }
                        break;
                    case 3:
                        if (citizen.m_Home != null) citizen.HomeFire();
                        else SendCitizenAssignment(citizen.m_ID, 3, null, 0);
                        break;
                }
                return;
            }

            // Client applies authoritative Host assignment
            try
            {
                IsApplyingCitizenAssignment = true;
                switch (op)
                {
                    case 0 when targetBld != null:
                        if (citizen.m_Job != targetBld)
                        {
                            if (citizen.m_Job != null) citizen.JobFire(_buffcheck: false);
                            if (targetBld.m_BuildInfoUI != null)
                            {
                                targetBld.m_BuildInfoUI.UnitBatchAtJob(citizen);
                            }
                            else
                            {
                                if (targetBld.m_Master != null) targetBld.m_Master.JobFire(_buffcheck: false);
                                targetBld.m_Master = citizen;
                                citizen.JobSet(targetBld);
                            }
                        }
                        break;
                    case 1:
                        if (citizen.m_Job != null) citizen.JobFire(extra != 0);
                        break;
                    case 2 when targetBld is Building_House house:
                        if (house.Arr_Master != null && extra >= 0 && extra < house.Arr_Master.Length &&
                            house.Arr_Master[extra] != null && house.Arr_Master[extra] != citizen)
                        {
                            house.Arr_Master[extra].HomeFire();
                        }
                        if (citizen.m_Home != null && (citizen.m_Home != targetBld || house.GetMySeatNum(citizen) != extra))
                        {
                            citizen.HomeFire();
                        }
                        if (citizen.m_Home != targetBld)
                        {
                            citizen.HomeSet(targetBld, extra);
                        }
                        break;
                    case 3:
                        if (citizen.m_Home != null) citizen.HomeFire();
                        break;
                }

                if (GameMgr.Instance?._OverView != null &&
                    (GameMgr.Instance._OverView.m_Unit == citizen ||
                     (targetBld != null && GameMgr.Instance._OverView.m_Building == targetBld)))
                {
                    GameMgr.Instance._OverView.Set_Update();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[WorldSyncManager] Failed applying citizen assignment (op={op}, id={citizenId}): {ex.Message}");
            }
            finally
            {
                IsApplyingCitizenAssignment = false;
            }
        }

        private void ApplyRemoteBlueprint(string buildNameStr, Vector2 pos, int att, int func)
        {
            if (SaveTransferManager.IsWorldLoading) return;
            if (GameMgr.Instance == null || GameMgr.Instance._BuildingMgr == null || GameMgr.Instance._DB_Mgr == null) return;

            if (!Enum.TryParse<BuildingName>(buildNameStr, out var bName))
            {
                Plugin.Log.LogWarning($"[WorldSyncManager] ApplyRemoteBlueprint: Unknown BuildingName '{buildNameStr}'");
                return;
            }

            if (FindBlueprintAt(pos.x, pos.y) != null)
            {
                // Prevent duplicate blueprint stacking at the exact coordinates
                return;
            }

            BuildInfo? info = GameMgr.Instance._DB_Mgr.Dic_BuildDB.ContainsKey(bName)
                ? GameMgr.Instance._DB_Mgr.Dic_BuildDB[bName]
                : (GameMgr.Instance._DB_Mgr.Dic_BlockBuildDB.ContainsKey(bName) ? GameMgr.Instance._DB_Mgr.Dic_BlockBuildDB[bName] : null);

            if (info == null)
            {
                Plugin.Log.LogWarning($"[WorldSyncManager] ApplyRemoteBlueprint: No BuildInfo for '{bName}'");
                return;
            }

            if (GameMgr.Instance._PoolMgr != null && GameMgr.Instance._PoolMgr.Pool_BP_Building != null)
            {
                var sys = GameMgr.Instance._SysMgr;
                int savedMoveId = sys != null ? sys.m_TargetMovementID : 99999;
                int savedCopyId = sys != null ? sys.m_TaregCopyID : 99999;
                try
                {
                    BuildingPatches.SetSyncingBlueprint(true);
                    if (sys != null)
                    {
                        sys.m_TargetMovementID = 99999;
                        sys.m_TaregCopyID = 99999;
                    }
                    var bp = GameMgr.Instance._PoolMgr.Pool_BP_Building.GetNextObj()?.GetComponent<BP_Building>();
                    bp?.BluePrintSet(info, pos, att, func);
                }
                finally
                {
                    if (sys != null)
                    {
                        sys.m_TargetMovementID = savedMoveId;
                        sys.m_TaregCopyID = savedCopyId;
                    }
                    BuildingPatches.SetSyncingBlueprint(false);
                }
            }
        }

        private void ApplyRemoteCancelBlueprint(float x, float y)
        {
            if (GameMgr.Instance == null || GameMgr.Instance._BuildingMgr == null) return;

            var bp = FindBlueprintAt(x, y);
            if (bp != null)
            {
                try
                {
                    BuildingPatches.SetSyncingBlueprint(true);
                    bp.CancelBP();
                }
                finally
                {
                    BuildingPatches.SetSyncingBlueprint(false);
                }
            }
        }

        private void ApplyRemoteBuildingCompleted(string buildNameStr, Vector2 pos, int attNum, int funcNum)
        {
            if (GameMgr.Instance == null || GameMgr.Instance._BuildingMgr == null) return;

            bool parsed = Enum.TryParse<BuildingName>(buildNameStr, out var bName);
            BP_Building? matchingBp = parsed
                ? (FindBlueprintAt(pos.x, pos.y, bName) ?? FindBlueprintAt(pos.x, pos.y))
                : FindBlueprintAt(pos.x, pos.y);
            int effectiveFuncNum = funcNum != 0 ? funcNum : (matchingBp != null ? matchingBp.m_FuncNum : 0);

            // Silently clear matching blueprint WITHOUT calling CancelBP(), which would dump duplicate mats onto the floor
            SilentlyFinishBlueprint(pos.x, pos.y, matchingBp);

            if (parsed)
            {
                try
                {
                    BuildingPatches.SetSyncingBuildSet(true);
                    Building? building = GameMgr.Instance._BuildingMgr.BuildSet(bName, pos, attNum);
                    if (building != null)
                    {
                        if (effectiveFuncNum != 0)
                        {
                            if (building.m_Info.Ability == BuildAbility.Gravegarden || building.m_Info.Ability == BuildAbility.Minigarden)
                            {
                                building.m_ProductIndex = effectiveFuncNum - 1;
                                building.m_BuildInfoUI?.InfoUpdate();
                            }
                            if (!building.m_Info.List_Condition.Contains(BuildCondition.FixRange) && building.m_Info.Range > 0)
                            {
                                building.m_Range = effectiveFuncNum;
                            }
                            building.ApplyFuncNum(effectiveFuncNum);
                        }

                        try
                        {
                            if (GameMgr.Instance._PoolMgr?.Pool_BuildSmokeEffect != null && building.m_Info != null)
                            {
                                GameMgr.Instance._PoolMgr.Pool_BuildSmokeEffect.GetNextObj()?.GetComponent<BuildSmokeEffect>()?.BSE_EffectSet(pos, building.m_Info.Width);
                            }
                            if (GameMgr.Instance._CamMgr?.m_MainCam != null)
                            {
                                CasselGames.Audio.AudioController.PlaySFXOneShot("SFX_Build_Wood_Complete", GameMgr.Instance._CamMgr.m_MainCam.transform.position, building.Tf.position);
                            }
                        }
                        catch { }
                    }
                }
                finally
                {
                    BuildingPatches.SetSyncingBuildSet(false);
                }
            }
        }

        private void SilentlyFinishBlueprint(float x, float y, BP_Building? knownBp = null)
        {
            if (GameMgr.Instance?._BuildingMgr?.List_BP_BlueBuilding == null) return;
            var bpList = GameMgr.Instance._BuildingMgr.List_BP_BlueBuilding;
            var bp = knownBp ?? FindBlueprintAt(x, y);
            if (bp == null) return;

            try
            {
                bp.IsAct = false;
                bp.m_BuildState = BP_State.Finish;
                if (bp.m_Unit != null)
                {
                    if (bp.m_Unit.m_WorkTimeGauge != null && bp.m_Unit.m_WorkTimeGauge.IsGaugeAcitve() && bp.m_Unit.m_BP_Builidng == bp)
                    {
                        bp.m_Unit.m_WorkTimeGauge.StopGauge(TypeOrder.Constructing);
                        bp.m_Unit.BehaviorStop();
                    }
                    else if (bp.m_Unit.m_UnitKind == UnitKind.Queen && bp.m_Unit.m_CharState == CharState.Building)
                    {
                        bp.m_Unit.BehaviorStop();
                    }
                    bp.m_Unit = null;
                }

                var localQueen = QueenSyncManager.Instance?.LocalCharacter;
                if (localQueen != null && localQueen.m_CheckBox != null && localQueen.m_CheckBox.m_BP_Building == bp)
                {
                    if (localQueen.m_CharState == CharState.Building)
                    {
                        localQueen.BehaviorStop();
                    }
                    localQueen.m_CheckBox.m_BP_Building = null;
                }

                if (bp.m_Scaffolding != null && bp.m_Scaffolding.gameObject != null)
                {
                    bp.m_Scaffolding.gameObject.SetActive(false);
                }
                bpList.Remove(bp);
                if (GameMgr.Instance._PoolMgr?.Pool_BP_Building != null && bp.gameObject != null)
                {
                    GameMgr.Instance._PoolMgr.Pool_BP_Building.AddObj(bp.gameObject);
                }
                GameMgr.Instance._UnionUI?.m_BluePrintNumUI?.NumUpdate();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[WorldSyncManager] SilentlyFinishBlueprint warning: {ex.Message}");
            }
        }

        private void ApplyRemoteBuildingDemolished(float x, float y)
        {
            if (GameMgr.Instance == null || GameMgr.Instance._BuildingMgr == null) return;

            var target = FindBuildingAt(x, y);
            if (target != null)
            {
                try
                {
                    BuildingPatches.SetSyncingDemolition(true);
                    target.BuildingDemolition(false);
                }
                finally
                {
                    BuildingPatches.SetSyncingDemolition(false);
                }

                ClearBuildingWorkMarks(target);

                var localQueen = QueenSyncManager.Instance?.LocalCharacter;
                if (localQueen != null &&
                    localQueen.m_CharState == CharState.Building &&
                    localQueen.m_CheckBox != null &&
                    localQueen.m_CheckBox.m_Building == target)
                {
                    localQueen.m_WorkTimeGauge?.StopGauge();
                    localQueen.m_CheckBox.m_Building = null;
                    localQueen.SetCharState(CharState.None);
                }
            }
            else
            {
                ClearOrphanBuildingWorkMarksAt(Mathf.RoundToInt(x), Mathf.RoundToInt(y));
            }
        }

        public static void ClearWorkMarksAtPosition(int x, int y, C_Tile? tile = null)
        {
            var sysMgr = GameMgr.Instance?._SysMgr;
            if (sysMgr == null) return;

            void ClearList(List<WorkMark>? list)
            {
                if (list == null) return;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var mark = list[i];
                    if (mark == null) continue;
                    bool match = (tile != null && mark.m_Tile == tile) ||
                                 (mark.m_X == x && mark.m_Y == y && mark.m_Building == null && mark.m_WorldObj == null);
                    if (match)
                    {
                        mark.WorkMarkDestroy(true);
                    }
                }
            }

            ClearList(sysMgr.List_WorkMark);
            ClearList(sysMgr.List_DemolitionMark);
            ClearList(sysMgr.List_RepairMark);
        }

        public static void ClearBuildingWorkMarks(Building target)
        {
            if (target == null) return;
            var sysMgr = GameMgr.Instance?._SysMgr;
            if (sysMgr == null) return;

            try
            {
                sysMgr.IfRepariOrDemolitionMarkKill(target);
            }
            catch { }

            void ClearList(List<WorkMark>? list)
            {
                if (list == null) return;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var mark = list[i];
                    if (mark == null) continue;
                    bool match = mark.m_Building == target ||
                                 (mark.m_Tile == null && mark.m_WorldObj == null && mark.m_Building == null &&
                                  target.List_BuildPos != null && target.List_BuildPos.Contains(new Vector2Int(mark.m_X, mark.m_Y)));
                    if (match)
                    {
                        mark.WorkMarkDestroy(true);
                    }
                }
            }

            ClearList(sysMgr.List_DemolitionMark);
            ClearList(sysMgr.List_RepairMark);
        }

        private static void ClearOrphanBuildingWorkMarksAt(int x, int y)
        {
            var sysMgr = GameMgr.Instance?._SysMgr;
            if (sysMgr == null) return;

            void ClearList(List<WorkMark>? list)
            {
                if (list == null) return;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var mark = list[i];
                    if (mark == null) continue;
                    bool isDeadBuilding = mark.m_Building != null && (mark.m_Building.gameObject == null || !mark.m_Building.gameObject.activeInHierarchy);
                    if (isDeadBuilding || (mark.m_Tile == null && mark.m_WorldObj == null && mark.m_X == x && mark.m_Y == y))
                    {
                        mark.WorkMarkDestroy(true);
                    }
                }
            }

            ClearList(sysMgr.List_DemolitionMark);
            ClearList(sysMgr.List_RepairMark);
        }

        // BUG FIX #8: Improved time synchronization with drift correction
        private void ApplyRemoteTime(int day, int hour, int min, int season, byte weatherStateByte)
        {
            if (GameMgr.Instance == null || GameMgr.Instance._SysMgr == null) return;

            var sys = GameMgr.Instance._SysMgr;

            // Calculate time difference to detect desync
            int currentTotalMinutes = sys.m_Day * 1440 + sys.m_Hour * 60 + sys.m_Minute;
            int remoteTotalMinutes = day * 1440 + hour * 60 + min;
            int diff = Mathf.Abs(currentTotalMinutes - remoteTotalMinutes);

            // Sync if difference is detected (>1 minute)
            if (diff > 1)
            {
                if (diff > 5)
                {
                    Plugin.Log.LogInfo($"[WorldSyncManager] Time drift detected ({diff} minutes), syncing to host time");
                }

                sys.m_Day = day;
                sys.m_Hour = hour;
                sys.m_Minute = min;
                sys.m_Second = (float)hour * 12f + ((float)min / 60f) * 12f;

                if (sys.m_WorldWatch != null)
                {
                    sys.m_WorldWatch.TimeSet(sys.m_Second);
                    sys.m_WorldWatch.HourUpdate();
                }
            }

            // Synchronize season and weather from host
            var weather = GameMgr.Instance._WeatherMgr;
            if (weather != null)
            {
                try
                {
                    SystemPatches.IsApplyingRemoteWeather = true;
                    if (season > 0 && (int)weather.m_SeasonState != season)
                    {
                        if (season - 1 >= 0 && weather.Arr_YearOfWeather != null)
                        {
                            int dayIdx = day % Mathf.Max(1, weather.Arr_YearOfWeather.Length);
                            weather.Arr_YearOfWeather[dayIdx] = (SeasonState)season;
                        }
                        weather.SeasonState_Update(_skip: false, _check: true);
                        weather.m_SeasonState = (SeasonState)season;
                        sys.m_WorldWatch?.SeasonUpdate();
                    }

                    WeatherState targetWeather = System.Enum.IsDefined(typeof(WeatherState), (int)weatherStateByte)
                        ? (WeatherState)weatherStateByte
                        : WeatherState.Sunny;
                    if (weather.m_WeatherState != targetWeather)
                    {
                        ApplyRemoteWeatherState(weather, targetWeather);
                    }
                }
                finally
                {
                    SystemPatches.IsApplyingRemoteWeather = false;
                }
            }
        }

        private static void ApplyRemoteWeatherState(WeatherMgr weather, WeatherState targetWeather)
        {
            WeatherState prev = weather.m_WeatherState;
            weather.ChangeWeatherState(targetWeather);
            UpdateClientDarkCloudVisuals(weather, targetWeather);

            if (!SaveTransferManager.IsWorldLoading && prev != targetWeather)
            {
                ShowWeatherChangeNotification(targetWeather);
            }
        }

        private static void UpdateClientDarkCloudVisuals(WeatherMgr weather, WeatherState targetWeather)
        {
            var dc = weather.m_DarkCloud;
            if (dc == null) return;

            var t = HarmonyLib.Traverse.Create(dc);
            var objClouds = t.Field<GameObject>("Obj_Clouds").Value;
            var objRain = t.Field<GameObject>("Obj_Rain").Value;
            var objStormRain = t.Field<GameObject>("Obj_StormRain").Value;
            var objSnowing = t.Field<GameObject>("Obj_Snowing").Value;
            var objSwarm = t.Field<GameObject>("Obj_Swarm").Value;

            if (dc._corhandle.IsRunning)
            {
                MEC.Timing.KillCoroutines(dc._corhandle);
            }

            if (targetWeather == WeatherState.Sunny)
            {
                CasselGames.Audio.AudioController.StopENVEffectSequenceAfterDefault();
                if (objRain != null) objRain.SetActive(false);
                if (objSnowing != null) objSnowing.SetActive(false);
                if (objClouds != null) objClouds.SetActive(false);
                if (objStormRain != null) objStormRain.SetActive(false);
                if (objSwarm != null) objSwarm.SetActive(false);
                if (dc.Obj_StormEffect != null) dc.Obj_StormEffect.SetActive(false);
                if (dc.Obj_DroughtEffect != null) dc.Obj_DroughtEffect.SetActive(false);
                if (dc.Obj_Blizzard != null) dc.Obj_Blizzard.SetActive(false);
                dc.gameObject.SetActive(false);
                return;
            }

            dc.gameObject.SetActive(true);
            if (objRain != null) objRain.SetActive(false);
            if (objSnowing != null) objSnowing.SetActive(false);
            if (objClouds != null) objClouds.SetActive(false);
            if (objStormRain != null) objStormRain.SetActive(false);
            if (objSwarm != null) objSwarm.SetActive(false);
            if (dc.Obj_StormEffect != null) dc.Obj_StormEffect.SetActive(false);
            if (dc.Obj_DroughtEffect != null) dc.Obj_DroughtEffect.SetActive(false);
            if (dc.Obj_Blizzard != null) dc.Obj_Blizzard.SetActive(false);

            var qPos = QueenSyncManager.Instance?.LocalCharacter != null
                ? QueenSyncManager.Instance.LocalCharacter.Tf.position
                : (GameMgr.Instance?._T_UnitMgr?.m_Queen != null ? GameMgr.Instance._T_UnitMgr.m_Queen.Tf.position : Vector3.zero);
            dc.transform.position = new Vector3(qPos.x, 250f, 0f);

            switch (targetWeather)
            {
                case WeatherState.Rainy:
                    if (objClouds != null) objClouds.SetActive(true);
                    if (objRain != null) objRain.SetActive(true);
                    break;
                case WeatherState.Snowing:
                    if (objClouds != null) objClouds.SetActive(true);
                    if (objSnowing != null) objSnowing.SetActive(true);
                    break;
                case WeatherState.Storm:
                    weather.m_CamEffect?.WeatherEffectSet(targetWeather);
                    if (objClouds != null) objClouds.SetActive(true);
                    if (objStormRain != null) objStormRain.SetActive(true);
                    if (dc.Obj_StormEffect != null) dc.Obj_StormEffect.SetActive(true);
                    CasselGames.Audio.AudioController.PlayENVEffectSequence("ENV_HeavyRain", CasselGames.Audio.TypeAudioCurve.Linear, 1f, 2f);
                    break;
                case WeatherState.Blizzard:
                    weather.m_CamEffect?.WeatherEffectSet(targetWeather);
                    if (dc.Obj_Blizzard != null) dc.Obj_Blizzard.SetActive(true);
                    CasselGames.Audio.AudioController.PlayENVEffectSequence("ENV_Blizard", CasselGames.Audio.TypeAudioCurve.Linear, 1f, 2f);
                    break;
                case WeatherState.Drought:
                    weather.m_CamEffect?.WeatherEffectSet(targetWeather);
                    if (dc.Obj_DroughtEffect != null) dc.Obj_DroughtEffect.SetActive(true);
                    CasselGames.Audio.AudioController.PlayENVEffectSequence("ENV_Drought", CasselGames.Audio.TypeAudioCurve.Linear, 1f, 2f);
                    break;
                case WeatherState.Swarm:
                    weather.m_CamEffect?.WeatherEffectSet(targetWeather);
                    if (objSwarm != null)
                    {
                        objSwarm.SetActive(true);
                        objSwarm.transform.position = new Vector3(qPos.x - 18f, qPos.y, 0f);
                    }
                    CasselGames.Audio.AudioController.PlayENVEffectSequence("ENV_Drought", CasselGames.Audio.TypeAudioCurve.Linear, 1f, 2f);
                    break;
            }
        }

        private static void ShowWeatherChangeNotification(WeatherState weatherState)
        {
            var alarm = GameMgr.Instance?._CenterAlarmUI;
            if (alarm == null) return;

            string loc = I2.Loc.LocalizationManager.GetTranslation($"Word/{weatherState}");
            if (string.IsNullOrEmpty(loc))
                loc = I2.Loc.LocalizationManager.GetTranslation($"Weather/{weatherState}");
            if (string.IsNullOrEmpty(loc))
                loc = weatherState.ToString();

            Color col = (weatherState == WeatherState.Storm || weatherState == WeatherState.Blizzard || weatherState == WeatherState.Drought || weatherState == WeatherState.Swarm)
                ? new Color(1f, 0.55f, 0.25f)
                : (weatherState == WeatherState.Sunny ? Color.white : new Color(0.65f, 0.85f, 1f));
            alarm.CenterAlarmCustomSet($"Weather: {loc}", col);
        }

        public void SendWorldObjectUpdate(int x, int y, byte level, bool isDestroyed, short tileType)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(x);
            writer.Put(y);
            writer.Put(level);
            writer.Put(isDestroyed);
            writer.Put(tileType);
            CoopNetManager.Instance.SendPacket(PacketType.WorldObjectUpdate, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendWorldObjectBatch()
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading) return;
            if (GameMgr.Instance?._EnvMgr?.List_WorldObj == null) return;

            var list = GameMgr.Instance._EnvMgr.List_WorldObj;
            _worldObjBatchSeq++;
            int total = list.Count;
            if (total == 0)
            {
                NetDataWriter emptyWriter = new NetDataWriter();
                emptyWriter.Put(_worldObjBatchSeq);
                emptyWriter.Put(true);
                emptyWriter.Put(true);
                emptyWriter.Put((short)0);
                CoopNetManager.Instance.SendPacket(PacketType.WorldObjectBatchSync, emptyWriter, DeliveryMethod.ReliableOrdered);
                return;
            }

            const int chunkLimit = 50;
            for (int offset = 0; offset < total; offset += chunkLimit)
            {
                int chunkCount = Mathf.Min(chunkLimit, total - offset);
                bool isFirst = offset == 0;
                bool isLast = offset + chunkCount >= total;

                NetDataWriter writer = new NetDataWriter();
                writer.Put(_worldObjBatchSeq);
                writer.Put(isFirst);
                writer.Put(isLast);
                writer.Put((short)chunkCount);

                for (int i = 0; i < chunkCount; i++)
                {
                    var obj = list[offset + i];
                    if (obj == null)
                    {
                        writer.Put((short)0);
                        writer.Put((short)0);
                        writer.Put((byte)0);
                        writer.Put((short)0);
                        continue;
                    }

                    short x = (short)Mathf.RoundToInt(obj.m_Pos.x);
                    short y = (short)Mathf.RoundToInt(obj.m_Pos.y);
                    byte level = (byte)Mathf.Clamp(obj.m_Level, 0, 2);
                    short tileType = (short)obj.m_TileType;

                    writer.Put(x);
                    writer.Put(y);
                    writer.Put(level);
                    writer.Put(tileType);
                }

                CoopNetManager.Instance.SendPacket(PacketType.WorldObjectBatchSync, writer, DeliveryMethod.ReliableOrdered);
            }
        }

        public void SendRequestBlueprintDeposit(float x, float y, TileType tileType, int count)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading || count <= 0) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(x);
            writer.Put(y);
            writer.Put((short)tileType);
            writer.Put(count);
            CoopNetManager.Instance.SendPacket(PacketType.RequestBlueprintDeposit, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandleClientBlueprintDeposit(float x, float y, TileType tileType, int count)
        {
            var bp = FindBlueprintAt(x, y);
            if (bp == null) return;

            var clientWorker = QueenSyncManager.Instance?.Player2Worker;
            bool added = bp.AddMatValue(tileType, count);
            if (added && clientWorker != null)
            {
                for (int i = 0; i < count; i++)
                {
                    clientWorker.Remove_GatheringObj(tileType);
                }
            }
            else if (!added)
            {
                SendBlueprintProgress(bp);
            }
        }

        private void HandleClientBlueprintWork(float posX, float posY, float workAmount, bool requestComplete)
        {
            var bp = FindBlueprintAt(posX, posY);
            if (bp == null || bp.m_BuildState == BP_State.Finish) return;

            if (bp.m_BuildState != BP_State.Construct)
            {
                if (bp.IsReadyToBuild())
                {
                    bp.SetReadyToBuild();
                }
                else
                {
                    SendBlueprintProgress(bp);
                    return;
                }
            }

            GameUnit? worker = (GameUnit?)QueenSyncManager.Instance?.Player2Worker ?? QueenSyncManager.Instance?.LocalCharacter;
            if (worker == null) return;

            float effectiveWork = Mathf.Clamp(workAmount, 0.001f, Mathf.Max(5f, bp.m_MaxTime + 1f));
            if (requestComplete && (bp.m_CurTime + effectiveWork) >= bp.m_MaxTime - 0.05f)
            {
                effectiveWork = Mathf.Max(effectiveWork, bp.m_MaxTime - bp.m_CurTime + 0.01f);
            }

            try
            {
                IsApplyingRemoteBuildingWork = true;
                OverrideConstructingWorkUnit = worker;
                OverrideConstructingWorkValue = effectiveWork;
                bp.BuildingUpdate_Call(worker);
            }
            finally
            {
                OverrideConstructingWorkUnit = null;
                OverrideConstructingWorkValue = 0f;
                IsApplyingRemoteBuildingWork = false;
            }
        }

        private void HandleClientBuildingWork(float posX, float posY, bool isDemolish, float workAmount)
        {
            var bld = FindBuildingAt(posX, posY);
            if (bld == null || bld.m_Demolition) return;

            GameUnit? worker = (GameUnit?)QueenSyncManager.Instance?.Player2Worker ?? QueenSyncManager.Instance?.LocalCharacter;
            if (worker == null || bld.m_Gauge == null) return;

            if (!isDemolish && bld.m_CurHP >= bld.m_MaxHP)
            {
                SendBuildingHealthSync(bld);
                return;
            }
            if (isDemolish && bld.m_CurHP <= 0f)
            {
                return;
            }

            float effectiveWork = Mathf.Clamp(workAmount, 0.001f, Mathf.Max(10f, bld.m_MaxHP + 10f));
            try
            {
                IsApplyingRemoteBuildingWork = true;
                OverrideConstructingWorkUnit = worker;
                OverrideConstructingWorkValue = effectiveWork;

                if (isDemolish)
                {
                    bld.m_Gauge.UpdateGauge_Dm_Call(worker);
                    if (bld != null && !bld.m_Demolition && bld.m_CurHP > 0f)
                    {
                        SendBuildingHealthSync(bld);
                    }
                }
                else
                {
                    bld.m_Gauge.UpdateGauge_Repair_Call(worker);
                    SendBuildingHealthSync(bld);
                }
            }
            finally
            {
                OverrideConstructingWorkUnit = null;
                OverrideConstructingWorkValue = 0f;
                IsApplyingRemoteBuildingWork = false;
            }
        }

        private void HandleClientTileRepair(int x, int y, bool isWater, float fixAmount)
        {
            var tileMgr = GameMgr.Instance?._TileMgr;
            if (tileMgr == null || !tileMgr.IsInsideMap(x, y)) return;

            C_Tile? tile = isWater ? tileMgr.GetWaterTile(x, y) : tileMgr.GetTile(x, y);
            if (tile == null || tile.IsDestroy) return;

            if (tile.m_HP >= tile.m_MaxHP)
            {
                SendTileHpUpdate(x, y, isWater, tile.m_HP, tile.m_MaxHP);
                return;
            }

            float clampedFix = Mathf.Clamp(fixAmount, 0.001f, Mathf.Max(10f, tile.m_MaxHP + 10f));
            tile.HP_Update(clampedFix);

            if (tile.m_HP >= tile.m_MaxHP)
            {
                var sysMgr = GameMgr.Instance?._SysMgr;
                if (sysMgr?.List_RepairMark != null)
                {
                    for (int i = sysMgr.List_RepairMark.Count - 1; i >= 0; i--)
                    {
                        var wm = sysMgr.List_RepairMark[i];
                        if (wm != null && wm.m_Tile == tile)
                        {
                            wm.WorkMarkDestroy(_IsFinish: true);
                        }
                    }
                }
            }
        }

        private void HandleClientTileDemolition(int x, int y, bool isWater, float dmgAmount)
        {
            var tileMgr = GameMgr.Instance?._TileMgr;
            if (tileMgr == null || !tileMgr.IsInsideMap(x, y)) return;

            C_Tile? tile = isWater ? tileMgr.GetWaterTile(x, y) : tileMgr.GetTile(x, y);
            if (tile == null) return;

            if (tile.IsDestroy || tile.m_HP <= 0f)
            {
                ClearWorkMarksAtPosition(x, y, tile);
                SendTileDestroyed(x, y, isWater);
                return;
            }

            float clampedDmg = Mathf.Clamp(dmgAmount, 0.001f, Mathf.Max(20f, tile.m_MaxHP + 20f));
            tile.HP_Update(0f - clampedDmg);

            if (tile.IsDestroy || tile.m_HP <= 0f)
            {
                ClearWorkMarksAtPosition(x, y, tile);
            }
        }

        private void ApplyRemoteBuildingHealth(float posX, float posY, float curHp, float maxHp, BuildState hostState)
        {
            var bld = FindBuildingAt(posX, posY);
            if (bld == null || bld.m_Demolition) return;

            try
            {
                IsApplyingRemoteBuildingWork = true;
                ApplyBuildingHealthCore(bld, curHp, maxHp, hostState, showGaugeOnDamage: true);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[WorldSyncManager] Error applying remote building health at ({posX:F1}, {posY:F1}): {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteBuildingWork = false;
            }
        }

        private void ApplyBuildingHealthCore(Building bld, float curHp, float maxHp, BuildState hostState, bool showGaugeOnDamage)
        {
            float prevHp = bld.m_CurHP;
            if (maxHp > 0f) bld.m_MaxHP = maxHp;
            float effectiveMax = bld.m_MaxHP > 0f ? bld.m_MaxHP : maxHp;
            float clampedHp = Mathf.Clamp(curHp, 0f, effectiveMax);

            if (hostState == BuildState.NeedRepair || clampedHp <= 0f)
            {
                if (bld.m_BuildState != BuildState.NeedRepair)
                {
                    bld.SetNeedRepair(_mark_check: true);
                }
                else
                {
                    bld.m_CurHP = 0f;
                }
                if (bld.m_DemolitionFire != null)
                {
                    bld.m_DemolitionFire.DemolitionFireSet(_act: true);
                }
                return;
            }

            if (clampedHp >= effectiveMax)
            {
                bool wasBrokenOrDamaged = bld.m_BuildState == BuildState.NeedRepair || bld.m_CurHP < effectiveMax;
                bld.m_CurHP = effectiveMax;
                bld.Hp_Update();

                if (wasBrokenOrDamaged)
                {
                    if (bld.m_BuildState == BuildState.NeedRepair)
                    {
                        bld.m_BuildState = BuildState.NeedGround;
                    }
                    bld.AlarmOff();
                    if (bld.m_Gauge != null)
                    {
                        bld.m_Gauge.gameObject.SetActive(false);
                    }
                    if (bld.m_DemolitionFire != null)
                    {
                        bld.m_DemolitionFire.DemolitionFireSet(_act: false);
                    }
                    bld.ActivateCheck(_check: true);
                }

                var sysMgr = GameMgr.Instance?._SysMgr;
                if (sysMgr?.List_RepairMark != null)
                {
                    for (int i = sysMgr.List_RepairMark.Count - 1; i >= 0; i--)
                    {
                        var wm = sysMgr.List_RepairMark[i];
                        if (wm != null && wm.m_Building == bld)
                        {
                            wm.WorkMarkDestroy(_IsFinish: true);
                        }
                    }
                }

                if (bld.m_BuildInfoUI != null)
                {
                    bld.m_BuildInfoUI.InfoUpdate();
                }

                var localQueen = QueenSyncManager.Instance?.LocalCharacter;
                if (localQueen != null && localQueen.m_CharState == CharState.Building &&
                    localQueen.m_CheckBox != null && localQueen.m_CheckBox.m_Building == bld)
                {
                    localQueen.SetCharState(CharState.None);
                    localQueen.SetAniState(AniState.Idle, _loop: true, _now: true);
                    localQueen.m_CheckBox.HotKeyUpdate();
                }
            }
            else
            {
                bool wasBroken = bld.m_BuildState == BuildState.NeedRepair;
                bld.m_CurHP = clampedHp;
                bld.Hp_Update();

                if (bld.m_Gauge != null && bld.m_Info != null && bld.m_Gauge.m_Gauge != null)
                {
                    bld.m_Gauge.m_Gauge.size = new Vector2(clampedHp / effectiveMax * bld.m_Info.Width, bld.m_Gauge.m_Gauge.size.y);
                    if (showGaugeOnDamage && !wasBroken && clampedHp < effectiveMax && Mathf.Abs(prevHp - clampedHp) > 0.05f)
                    {
                        bld.m_Gauge.GaugeActvie();
                    }
                }

                if (bld.m_BuildInfoUI != null)
                {
                    bld.m_BuildInfoUI.InfoUpdate();
                }
            }
        }

        public void MarkContaminantsDirty()
        {
            _contaminantsDirty = true;
        }

        public void SendRequestCleanContaminant(Vector2 pos)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(pos.x);
            writer.Put(pos.y);
            CoopNetManager.Instance.SendPacket(PacketType.RequestCleanContaminant, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandleClientCleanContaminant(float x, float y)
        {
            var list = GameMgr.Instance?._PoolMgr?.List_Contaminants;
            if (list == null) return;

            for (int i = list.Count - 1; i >= 0; i--)
            {
                var c = list[i];
                if (c == null || c.Tf == null || c.m_Num <= 0) continue;

                float dx = c.Tf.position.x - x;
                float dy = c.Tf.position.y - y;
                if (dx * dx + dy * dy <= 1.2f)
                {
                    c.m_Num -= 2;
                    if (c.m_Num <= 0)
                    {
                        c.DestroyObj();
                    }
                    _contaminantsDirty = true;
                    break;
                }
            }
        }

        private void UpdateContaminants()
        {
            if (SaveTransferManager.IsWorldLoading) return;
            var list = GameMgr.Instance?._PoolMgr?.List_Contaminants;
            if (list == null) return;

            float elapsed = Time.time - _lastContaminantsSync;
            bool shouldSend = elapsed >= ContaminantsBatchInterval || (_contaminantsDirty && elapsed >= ContaminantsDirtyThrottle);
            if (!shouldSend) return;

            _lastContaminantsSync = Time.time;
            _contaminantsDirty = false;

            NetDataWriter writer = new NetDataWriter();
            short count = (short)Mathf.Min(list.Count, 200);
            writer.Put(count);
            for (int i = 0; i < count; i++)
            {
                var c = list[i];
                if (c != null && c.Tf != null)
                {
                    writer.Put(c.Tf.position.x);
                    writer.Put(c.Tf.position.y);
                    writer.Put((short)Mathf.Max(0, c.m_Num));
                }
                else
                {
                    writer.Put(0f);
                    writer.Put(0f);
                    writer.Put((short)0);
                }
            }
            CoopNetManager.Instance.SendPacket(PacketType.ContaminantsSync, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandleContaminantsSync(NetDataReader reader)
        {
            var poolMgr = GameMgr.Instance?._PoolMgr;
            if (poolMgr == null || poolMgr.List_Contaminants == null || poolMgr.Pool_Contaminants == null) return;

            short count = reader.GetShort();
            var hostList = new List<(Vector2 pos, int num)>(count);
            for (int i = 0; i < count && reader.AvailableBytes >= 10; i++)
            {
                float x = reader.GetFloat();
                float y = reader.GetFloat();
                int num = reader.GetShort();
                if (num > 0)
                {
                    hostList.Add((new Vector2(x, y), num));
                }
            }

            try
            {
                IsApplyingRemoteContaminants = true;
                var localList = poolMgr.List_Contaminants;
                var matched = new HashSet<Contaminants>();

                for (int h = 0; h < hostList.Count; h++)
                {
                    var entry = hostList[h];
                    Contaminants? found = null;
                    for (int l = 0; l < localList.Count; l++)
                    {
                        var c = localList[l];
                        if (c == null || c.Tf == null || matched.Contains(c)) continue;
                        if (Vector2.SqrMagnitude((Vector2)c.Tf.position - entry.pos) <= 0.16f)
                        {
                            found = c;
                            break;
                        }
                    }

                    if (found != null)
                    {
                        found.m_Num = entry.num;
                        matched.Add(found);
                    }
                    else
                    {
                        poolMgr.MakeContaminants(entry.pos, entry.num, -1);
                        for (int l = localList.Count - 1; l >= 0; l--)
                        {
                            var spawned = localList[l];
                            if (spawned != null && !matched.Contains(spawned))
                            {
                                matched.Add(spawned);
                                break;
                            }
                        }
                    }
                }

                for (int l = localList.Count - 1; l >= 0; l--)
                {
                    var c = localList[l];
                    if (c == null || !matched.Contains(c))
                    {
                        c?.DestroyObj();
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[WorldSyncManager] HandleContaminantsSync error: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteContaminants = false;
            }
        }

        public void SendRequestBuildingAction(byte op, float posX, float posY, int arg1, int arg2)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(op);
            writer.Put(posX);
            writer.Put(posY);
            writer.Put(arg1);
            writer.Put(arg2);
            CoopNetManager.Instance.SendPacket(PacketType.RequestBuildingAction, writer, DeliveryMethod.ReliableOrdered);
        }

        private static int ClampBuildingProductIndex(Building bld, int idx)
        {
            if (bld?.m_Info?.List_Effect3 == null || bld.m_Info.List_Effect3.Count == 0)
                return Mathf.Max(0, idx);

            if (bld.m_Info.Ability == BuildAbility.Masonry ||
                bld.m_Info.Ability == BuildAbility.LumberCamp ||
                bld.m_Info.Ability == BuildAbility.HunterHut)
            {
                return Mathf.Clamp(idx, 0, bld.m_Info.List_Effect3.Count - 1);
            }
            return idx;
        }

        private void HandleClientBuildingAction(byte op, float posX, float posY, int arg1, int arg2)
        {
            var bld = FindBuildingAt(posX, posY);
            if (bld == null || bld.m_Demolition) return;

            if (op == 0)
            {
                bool desired = arg1 != 0;
                if (bld.m_Activation != desired)
                {
                    bld.m_Activation = desired;
                    if (!desired)
                    {
                        bld.BuildingStopAni();
                        if (bld.m_Master != null && bld.m_Master.List_State.Contains(CitizenState.Working))
                        {
                            bld.m_Master.BehaviorStop();
                            bld.m_Master.SetZ_Order(back: false);
                        }
                    }
                    bld.AlarmInit();
                    if (bld.m_BuildState == BuildState.Basic && bld.m_BuildAlarm != null && bld.m_BuildAlarm.m_State == BuildState.Basic)
                    {
                        bld.m_BuildAlarm.AlarmSet(BuildState.Basic);
                    }
                }
                SendSingleBuildingState(bld);
            }
            else if (op == 1 && bld.m_BuildInfoUI != null)
            {
                int safeArg1 = ClampBuildingProductIndex(bld, arg1);
                int safeArg2 = Mathf.Max(0, arg2);
                bld.m_BuildInfoUI.ProductSelect(safeArg1, safeArg2);
                if (bld.m_BuildInfoUI is MasonryInfo masonryInfo)
                {
                    BuildingPatches.SanitizeMasonryState(masonryInfo);
                }
                SendSingleBuildingState(bld);
            }
            else if (op == 2) // Chapel prayer time (m_RecipeNum)
            {
                bld.m_RecipeNum = Mathf.Max(0, arg1);
                bld.Building_Update3();
                SendSingleBuildingState(bld);
            }
            else if (op == 3) // FirecrackerSet launch
            {
                var bMgr = GameMgr.Instance?._BuildingMgr;
                if (bMgr != null && bld.m_Info?.Name == BuildingName.FirecrackerSet && bld.m_MilitaryIndex == 0 &&
                    bld.m_Info.List_Effect3 != null && bld.m_Info.List_Effect3.Count > 0 &&
                    bld.m_Info.List_Effect3_Num != null && bld.m_Info.List_Effect3_Num.Count > 0)
                {
                    var matType = bld.m_Info.List_Effect3[0];
                    int matNum = bld.m_Info.List_Effect3_Num[0];
                    if (bMgr.IsMatEnough(matType, matNum))
                    {
                        bMgr.UseStorageResource(matType, matNum);
                        bld.Building_Update2();
                        SendSingleBuildingState(bld);
                    }
                }
            }
            else if (op == 4) // WeddingStatue spawn child
            {
                HandleWeddingStatueBabyHost(bld);
            }
            else if (op == 6 || op == 7) // BellTower / Pulpit wake citizens
            {
                HandleBellOrPulpitHost(bld, onlySunReligion: op == 7);
            }
            else if (op == 8) // Authoritative gold spend for Tunnel / SkillTotem
            {
                int cost = Mathf.Max(0, arg1);
                if (cost > 0)
                {
                    GameMgr.Instance?._EcoMgr?.Country_GetGold_Other(arg2 == 1 ? "SkillActive" : "TunnelUsed", -cost);
                }
                if (arg2 == 1 && bld.m_Info?.Ability == BuildAbility.SkillTotem && QueenSyncManager.Instance?.Player2Worker != null)
                {
                    int pIdx = (int)bld.m_Info.EffectValue1_Num;
                    int aIdx = (int)bld.m_Info.EffectValue2_Num;
                    if (pIdx > 0 || aIdx > 0)
                    {
                        QueenSyncManager.Instance.Player2Worker.SkillEquip(pIdx, aIdx, true);
                        bld.Building_Update();
                    }
                }
            }
            else if (op == 9) // Door option update
            {
                if (bld is Building_Door door && door.m_DoorPassInfo != null)
                {
                    try
                    {
                        IsApplyingRemoteBuildingWork = true;
                        door.m_DoorPassInfo.m_DoorOption = (DoorPass_Option)arg1;
                        door.DoorOrderUpdate();
                    }
                    finally
                    {
                        IsApplyingRemoteBuildingWork = false;
                    }
                }
            }
        }

        private void HandleWeddingStatueBabyHost(Building bld)
        {
            var unitMgr = GameMgr.Instance?._T_UnitMgr;
            var prosUi = GameMgr.Instance?._ProsperityUI;
            var dbMgr = GameMgr.Instance?._DB_Mgr;
            if (unitMgr == null || prosUi == null || dbMgr == null) return;
            if (bld.m_Info?.Ability != BuildAbility.WeddingStatue || !bld.m_Activation) return;
            if (bld.List_Guest == null || bld.List_Guest.Count < 2 || bld.m_MilitaryIndex != -1) return;
            if (unitMgr.List_Citizen.Count + 1 > prosUi.GetMaxCitizenCount()) return;
            if (bld.List_Guest[0].m_Gender == bld.List_Guest[1].m_Gender) return;

            T_Citizen male = bld.List_Guest[0].m_Gender == Gender.Male ? bld.List_Guest[0] : bld.List_Guest[1];
            T_Citizen female = bld.List_Guest[0] == male ? bld.List_Guest[1] : bld.List_Guest[0];
            BabyRat babyRat = unitMgr.MakeBabyRat(male.m_SkinInfo, female.m_SkinInfo, bld.List_BuildPos[0]);
            if (babyRat == null) return;

            babyRat.m_Job = bld;
            bld.m_Body?.m_Animator?.Play("Idle_1");
            bld.m_Master = babyRat;
            bld.m_MilitaryIndex = babyRat.m_ID;
            if (UnityEngine.Random.Range(0, 2) == 0)
                babyRat.CharApply(bld.List_Guest[0].List_CharInfo[0], bld.List_Guest[1].List_CharInfo[1]);
            else
                babyRat.CharApply(bld.List_Guest[1].List_CharInfo[0], bld.List_Guest[0].List_CharInfo[1]);

            babyRat.m_UnitName = dbMgr.GetRandomName(babyRat.m_Gender);
            babyRat.NameUpdate();
            int childDuration = HarmonyLib.Traverse.Create(HarmonyLib.AccessTools.TypeByName("Defines")).Field<int>("Time_Children").Value;
            babyRat.m_Buff.BuffRefSet(C_Buff.Children, "", C_Buff_Category.None, 1f, childDuration > 0 ? childDuration : 72, _effect_show: false, _pos_set: false);
            for (int i = 0; i < bld.List_Guest.Count; i++)
            {
                bld.List_Guest[i].m_ChildID = babyRat.m_ID;
            }
            SendSingleBuildingState(bld);
        }

        private static void HandleBellOrPulpitHost(Building bld, bool onlySunReligion)
        {
            var citizens = GameMgr.Instance?._T_UnitMgr?.List_Citizen;
            if (citizens == null || bld.Tf == null) return;

            if (onlySunReligion)
            {
                bld.IsFunctionOK();
            }
            else
            {
                bld.m_Body?.m_Animator?.Play("Action2");
            }

            for (int i = 0; i < citizens.Count; i++)
            {
                var c = citizens[i];
                if (c == null) continue;
                if (onlySunReligion && c.m_Religion != Religion.Sun) continue;
                if (Helpers.IsDistanceSmaller(c.Tf.position, bld.Tf.position, bld.m_Range) &&
                    c.IsCanSendExpedition() &&
                    !c.m_Buff.IsExist(C_Buff.Faint))
                {
                    if (c.m_ImFatigue != 0) c.UnSleep();
                    if (c.m_Buff.IsExist(C_Buff.BellBell)) c.m_Buff.BuffKill(C_Buff.BellBell);
                    c.m_Buff.BuffRefSet(C_Buff.BellBell, "", C_Buff_Category.None, bld.m_ID, 2, onlySunReligion && UnityEngine.Random.Range(0, 4) == 0);
                    c.KillMoving(_fall_check: false);
                    c.BehaviorStop();
                    c.UpdateFunction();
                }
            }
        }

        public bool IsApplyingBuildingLink { get; private set; }

        public void SendBuildingLink(byte linkKind, Building? src, Building? dst, bool toHost)
        {
            if (src == null || dst == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(linkKind);
            writer.Put(src.Pos_Tile.x);
            writer.Put(src.Pos_Tile.y);
            writer.Put(dst.Pos_Tile.x);
            writer.Put(dst.Pos_Tile.y);
            CoopNetManager.Instance.SendPacket(toHost ? PacketType.RequestBuildingLink : PacketType.BuildingLinkSync, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendDoorOptionSync(Building_Door door, bool toHost)
        {
            if (door == null || door.m_DoorPassInfo == null || SaveTransferManager.IsWorldLoading) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put((byte)4);
            writer.Put(door.Pos_Tile.x);
            writer.Put(door.Pos_Tile.y);
            writer.Put((float)(int)door.m_DoorPassInfo.m_DoorOption);
            writer.Put(0f);
            CoopNetManager.Instance.SendPacket(toHost ? PacketType.RequestBuildingLink : PacketType.BuildingLinkSync, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandleBuildingLinkPacket(NetDataReader reader, bool broadcast)
        {
            byte linkKind = reader.GetByte();
            float srcX = reader.GetFloat();
            float srcY = reader.GetFloat();
            float dstX = reader.GetFloat();
            float dstY = reader.GetFloat();

            Building? src = FindBuildingAt(srcX, srcY);
            if (src == null) return;

            if (linkKind == 4)
            {
                if (src is Building_Door door && door.m_DoorPassInfo != null)
                {
                    try
                    {
                        IsApplyingBuildingLink = true;
                        door.m_DoorPassInfo.m_DoorOption = (DoorPass_Option)Mathf.RoundToInt(dstX);
                        door.DoorOrderUpdate();
                    }
                    finally
                    {
                        IsApplyingBuildingLink = false;
                    }
                    if (broadcast && CoopNetManager.Instance.IsHost)
                    {
                        SendDoorOptionSync(door, toHost: false);
                    }
                }
                return;
            }

            Building? dst = FindBuildingAt(dstX, dstY);
            if (dst == null) return;

            try
            {
                IsApplyingBuildingLink = true;
                switch (linkKind)
                {
                    case 0:
                        src.m_End_Building = dst;
                        break;
                    case 1:
                        src.m_Start_Building = dst;
                        break;
                    case 2:
                        if (src is Building_ElecBase elecBase)
                            elecBase.m_BatteryBuilding = dst;
                        else
                            src.m_End_Building = dst;
                        break;
                    case 3:
                        Helpers.CopyBuildSetting(src, dst);
                        break;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[WorldSyncManager] HandleBuildingLinkPacket warning: {ex.Message}");
            }
            finally
            {
                IsApplyingBuildingLink = false;
            }

            if (broadcast && CoopNetManager.Instance.IsHost)
            {
                SendBuildingLink(linkKind, src, dst, toHost: false);
                SendSingleBuildingState(src);
                if (linkKind == 3) SendSingleBuildingState(dst);
            }
        }

        private static bool IsProtectedBuildInfo(BuildInfo info)
        {
            if (info == null) return true;
            var ab = info.Ability;
            if (ab == BuildAbility.Dungeon || ab == BuildAbility.Dungeon2 || ab == BuildAbility.DungeonTotem)
                return true;
            var nm = info.Name;
            return nm == BuildingName.CitizenCave || nm == BuildingName.HomePortal || nm == BuildingName.EnemyNexus || nm == BuildingName.HellAnvil;
        }

        private static bool IsProtectedWorldBuilding(Building b)
        {
            if (b == null || b.m_Info == null) return true;
            if (b.IsEnemyBuilding) return true;
            return IsProtectedBuildInfo(b.m_Info);
        }

        private void CollectAllBuildings(List<Building> dest)
        {
            dest.Clear();
            var bMgr = GameMgr.Instance?._BuildingMgr;
            if (bMgr == null) return;

            void Append(System.Collections.IList? list)
            {
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is Building b && b != null && !b.m_Demolition && b.m_Info != null)
                    {
                        dest.Add(b);
                    }
                }
            }

            Append(bMgr.List_Building);
            Append(bMgr.List_HeavyWire);
            Append(bMgr.List_Wallpaper);
        }

        public void SendSingleBuildingState(Building bld)
        {
            if (bld == null || bld.m_Demolition || bld.m_Info == null) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading) return;

            _cachedBuildingStates[bld.GetInstanceID()] = BuildingStateSignature.FromBuilding(bld);
            _buildingChangedBuffer.Clear();
            _buildingChangedBuffer.Add(bld);
            SendBuildingBatchList(_buildingChangedBuffer, isFullBatch: false);
        }

        private void UpdateBuildingsSync()
        {
            if (SaveTransferManager.IsWorldLoading || GameMgr.Instance?._BuildingMgr == null) return;

            if (Time.time - _lastBuildingFullBatch >= BuildingFullBatchInterval)
            {
                _lastBuildingFullBatch = Time.time;
                _lastBuildingDelta = Time.time;

                CollectAllBuildings(_buildingScanBuffer);
                _cachedBuildingStates.Clear();
                for (int i = 0; i < _buildingScanBuffer.Count; i++)
                {
                    var b = _buildingScanBuffer[i];
                    _cachedBuildingStates[b.GetInstanceID()] = BuildingStateSignature.FromBuilding(b);
                }

                SendBuildingBatchList(_buildingScanBuffer, isFullBatch: true);
                return;
            }

            if (Time.time - _lastBuildingDelta >= BuildingDeltaInterval)
            {
                _lastBuildingDelta = Time.time;
                CollectAllBuildings(_buildingScanBuffer);
                _buildingChangedBuffer.Clear();

                for (int i = 0; i < _buildingScanBuffer.Count; i++)
                {
                    var b = _buildingScanBuffer[i];
                    int key = b.GetInstanceID();
                    var sig = BuildingStateSignature.FromBuilding(b);
                    if (!_cachedBuildingStates.TryGetValue(key, out var prev) || !prev.Equals(sig))
                    {
                        _cachedBuildingStates[key] = sig;
                        _buildingChangedBuffer.Add(b);
                    }
                }

                if (_buildingChangedBuffer.Count > 0)
                {
                    SendBuildingBatchList(_buildingChangedBuffer, isFullBatch: false);
                }
            }
        }

        private void SendBuildingBatchList(List<Building> list, bool isFullBatch)
        {
            _buildingBatchSeq++;
            int total = list.Count;

            if (total == 0)
            {
                NetDataWriter emptyWriter = new NetDataWriter();
                emptyWriter.Put(_buildingBatchSeq);
                emptyWriter.Put(isFullBatch);
                emptyWriter.Put(true);
                emptyWriter.Put(true);
                emptyWriter.Put((short)0);
                CoopNetManager.Instance.SendPacket(PacketType.BuildingBatchSync, emptyWriter, DeliveryMethod.ReliableOrdered);
                return;
            }

            const int chunkLimit = 60;
            for (int offset = 0; offset < total; offset += chunkLimit)
            {
                int chunkCount = Mathf.Min(chunkLimit, total - offset);
                bool isFirst = offset == 0;
                bool isLast = offset + chunkCount >= total;

                NetDataWriter writer = new NetDataWriter();
                writer.Put(_buildingBatchSeq);
                writer.Put(isFullBatch);
                writer.Put(isFirst);
                writer.Put(isLast);
                writer.Put((short)chunkCount);

                for (int i = 0; i < chunkCount; i++)
                {
                    var sig = BuildingStateSignature.FromBuilding(list[offset + i]);
                    writer.Put((short)sig.Name);
                    writer.Put(sig.PosX);
                    writer.Put(sig.PosY);
                    writer.Put(sig.CurHP);
                    writer.Put(sig.MaxHP);
                    writer.Put(sig.BuildState);
                    writer.Put(sig.Activation);
                    writer.Put(sig.CustomActivation);
                    writer.Put(sig.ProductIndex);
                    writer.Put(sig.RecipeNum);
                    writer.Put(sig.MilitaryIndex);
                    writer.Put(sig.ProductType);
                    writer.Put(sig.Variation);
                    writer.Put(sig.MasterId);
                }

                CoopNetManager.Instance.SendPacket(PacketType.BuildingBatchSync, writer, DeliveryMethod.ReliableOrdered);
            }
        }

        private void HandleBuildingBatchSync(NetDataReader reader)
        {
            ushort seq = reader.GetUShort();
            bool isFullBatch = reader.GetBool();
            bool isFirst = reader.GetBool();
            bool isLast = reader.GetBool();
            short count = reader.GetShort();

            if (isFullBatch && isFirst)
            {
                _activeClientBuildingBatchSeq = seq;
                _seenClientBuildingsInBatch.Clear();
            }

            try
            {
                IsApplyingRemoteBuildingWork = true;

                for (int i = 0; i < count && reader.AvailableBytes >= 30; i++)
                {
                    BuildingName name = (BuildingName)reader.GetShort();
                    float posX = reader.GetFloat();
                    float posY = reader.GetFloat();
                    float curHp = reader.GetFloat();
                    float maxHp = reader.GetFloat();
                    BuildState hostState = (BuildState)reader.GetByte();
                    bool activation = reader.GetBool();
                    bool customActivation = reader.GetBool();
                    short productIndex = reader.GetShort();
                    short recipeNum = reader.GetShort();
                    short militaryIndex = reader.GetShort();
                    short productType = reader.GetShort();
                    byte variation = reader.GetByte();
                    int masterId = reader.AvailableBytes >= 4 ? reader.GetInt() : -1;

                    Building? bld = FindBuildingByNameAndPos(name.ToString(), posX, posY);
                    if (bld == null && GameMgr.Instance?._BuildingMgr != null)
                    {
                        var info = GameMgr.Instance._DB_Mgr?.GetBuildInfo(name);
                        if (info != null && !IsProtectedBuildInfo(info))
                        {
                            try
                            {
                                BuildingPatches.SetSyncingBuildSet(true);
                                GameMgr.Instance._BuildingMgr.BuildSet(name, new Vector2(posX, posY), variation);
                            }
                            finally
                            {
                                BuildingPatches.SetSyncingBuildSet(false);
                            }
                            bld = FindBuildingByNameAndPos(name.ToString(), posX, posY);
                        }
                    }

                    if (bld == null || bld.m_Demolition) continue;

                    if (isFullBatch && _activeClientBuildingBatchSeq == seq)
                    {
                        _seenClientBuildingsInBatch.Add(bld);
                    }

                    ApplyBuildingHealthCore(bld, curHp, maxHp, hostState, showGaugeOnDamage: false);

                    if (bld.m_Activation != activation || bld.m_CustomActivation != customActivation)
                    {
                        bld.m_Activation = activation;
                        bld.m_CustomActivation = customActivation;
                        if (!activation)
                        {
                            bld.BuildingStopAni();
                            if (bld.m_Master != null && bld.m_Master.List_State.Contains(CitizenState.Working))
                            {
                                bld.m_Master.BehaviorStop();
                                bld.m_Master.SetZ_Order(back: false);
                            }
                        }
                        bld.AlarmInit();
                        if (bld.m_BuildState == BuildState.Basic && bld.m_BuildAlarm != null && bld.m_BuildAlarm.m_State == BuildState.Basic)
                        {
                            bld.m_BuildAlarm.AlarmSet(BuildState.Basic);
                        }
                    }

                    if (hostState != BuildState.NeedRepair && bld.m_BuildState != hostState)
                    {
                        bld.m_BuildState = hostState;
                        bld.AlarmSet(hostState);
                    }

                    if (bld.m_BuildInfoUI != null)
                    {
                        bool recipeDiffers = bld.m_ProductIndex != productIndex ||
                                             bld.m_RecipeNum != recipeNum ||
                                             bld.m_MilitaryIndex != militaryIndex ||
                                             (short)bld.m_ProductType != productType;

                        if (recipeDiffers)
                        {
                            if (bld.m_Info != null && bld.m_Info.Ability != BuildAbility.Atelier)
                            {
                                int selectIdx = bld.m_Info.Ability == BuildAbility.Barrack
                                    ? militaryIndex
                                    : ClampBuildingProductIndex(bld, productIndex);
                                int safeRecipe = Mathf.Max(0, recipeNum);
                                bld.m_BuildInfoUI.ProductSelect(selectIdx, safeRecipe);
                            }

                            if (bld.m_Info?.Ability == BuildAbility.Masonry)
                            {
                                bld.m_ProductIndex = ClampBuildingProductIndex(bld, productIndex);
                                bld.m_RecipeNum = Mathf.Max(0, recipeNum);
                            }
                            else
                            {
                                bld.m_ProductIndex = productIndex;
                                bld.m_RecipeNum = recipeNum;
                            }
                            bld.m_MilitaryIndex = militaryIndex;
                            bld.m_ProductType = (TileType)productType;
                            if (bld.m_BuildInfoUI is MasonryInfo masonryInfo)
                            {
                                masonryInfo.m_RecipeNum = bld.m_RecipeNum;
                                BuildingPatches.SanitizeMasonryState(masonryInfo);
                            }
                            bld.m_BuildInfoUI.InfoUpdate();
                        }
                    }

                    if (masterId >= 0)
                    {
                        int localMasterId = bld.m_Master != null ? bld.m_Master.m_ID : 0;
                        if (localMasterId != masterId)
                        {
                            try
                            {
                                IsApplyingCitizenAssignment = true;
                                if (masterId == 0)
                                {
                                    if (bld.m_Master != null)
                                    {
                                        bld.m_Master.JobFire();
                                    }
                                    bld.m_BuildInfoUI?.UnitUnBatch();
                                }
                                else
                                {
                                    var cit = GameMgr.Instance?._T_UnitMgr?.FindCitizen(masterId);
                                    if (cit != null)
                                    {
                                        if (bld.m_Master != null && bld.m_Master != cit)
                                        {
                                            bld.m_Master.JobFire();
                                        }
                                        if (cit.m_Job != null && cit.m_Job != bld)
                                        {
                                            cit.JobFire();
                                        }
                                        cit.JobSet(bld);
                                        bld.m_BuildInfoUI?.InfoUpdate();
                                    }
                                }
                            }
                            finally
                            {
                                IsApplyingCitizenAssignment = false;
                            }
                        }
                    }
                }

                if (isFullBatch && isLast && _activeClientBuildingBatchSeq == seq)
                {
                    CollectAllBuildings(_buildingScanBuffer);
                    for (int i = 0; i < _buildingScanBuffer.Count; i++)
                    {
                        var localBld = _buildingScanBuffer[i];
                        if (localBld == null || localBld.m_Demolition || IsProtectedWorldBuilding(localBld)) continue;
                        if (!_seenClientBuildingsInBatch.Contains(localBld))
                        {
                            try
                            {
                                BuildingPatches.SetSyncingDemolition(true);
                                localBld.BuildingDemolition(_return_mat: false);
                            }
                            finally
                            {
                                BuildingPatches.SetSyncingDemolition(false);
                            }
                        }
                    }
                    _seenClientBuildingsInBatch.Clear();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[WorldSyncManager] HandleBuildingBatchSync error: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteBuildingWork = false;
            }
        }

        private void ApplyRemoteBlueprintProgress(float posX, float posY, BP_State state, float curTime, int[] slotCurNums)
        {
            var bp = FindBlueprintAt(posX, posY);
            if (bp == null || bp.m_BuildState == BP_State.Finish) return;

            try
            {
                IsApplyingRemoteBuildingWork = true;
                ApplyRemoteMatBoxSlots(bp.m_MatBox, slotCurNums);

                if (state == BP_State.Construct && bp.m_BuildState != BP_State.Construct)
                {
                    bp.SetReadyToBuild();
                }

                if (bp.m_BuildState == BP_State.Construct)
                {
                    bp.m_CurTime = Mathf.Clamp(curTime, 0f, Mathf.Max(0f, bp.m_MaxTime - 0.001f));
                    float ratio = bp.m_MaxTime > 0f ? Mathf.Clamp01(bp.m_CurTime / bp.m_MaxTime) : 0f;
                    bp.m_Scaffolding?.RemoteUpdate(ratio);
                    UpdateBlueprintGaugeVisual(bp.m_Spr_Gauge, bp.m_Info != null ? bp.m_Info.Width : 1f, ratio);
                }

                if (GameMgr.Instance?._OverView != null && GameMgr.Instance._OverView.m_BP_Building == bp)
                {
                    GameMgr.Instance._OverView.Set_Update();
                    GameMgr.Instance._OverView.BP_GaugeUpdate();
                }
            }
            finally
            {
                IsApplyingRemoteBuildingWork = false;
            }
        }

        private static void ApplyRemoteMatBoxSlots(BP_MatBox? matBox, int[] slotCurNums)
        {
            if (matBox?.m_Slot == null || slotCurNums == null) return;
            int len = Mathf.Min(matBox.m_Slot.Length, slotCurNums.Length);
            for (int i = 0; i < len; i++)
            {
                var slot = matBox.m_Slot[i];
                if (slot == null) continue;
                int delta = slotCurNums[i] - slot.m_CurNum;
                if (delta != 0)
                {
                    slot.AddValue(delta);
                }
            }
        }

        private static float? _cachedMiningFixValue;

        public static float GetPlantWorkStep(GameUnit unit)
        {
            if (!_cachedMiningFixValue.HasValue)
            {
                float val = 10f;
                try
                {
                    var definesType = typeof(BP_Plant).Assembly.GetType("Defines");
                    var field = definesType?.GetField("Mining_FixValue", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    if (field?.GetValue(null) is float f && f > 0f)
                    {
                        val = f;
                    }
                }
                catch { }
                _cachedMiningFixValue = val;
            }
            return _cachedMiningFixValue.Value * (1f + unit.GetPDI(PDI.Dex) * 0.01f);
        }

        private static void UpdateBlueprintGaugeVisual(SpriteRenderer? gauge, float width, float ratio)
        {
            if (gauge == null) return;
            gauge.size = new Vector2(ratio * width, gauge.size.y);
        }

        private const byte PlantOpPlace = 0;
        private const byte PlantOpCancel = 1;
        private const byte PlantOpDeposit = 2;
        private const byte PlantOpWork = 3;
        private const byte PlantOpProgress = 4;
        private const byte PlantOpComplete = 5;

        public void SendPlantBlueprintPlace(short tileType, Vector2 pos, int masterId)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || SaveTransferManager.IsWorldLoading) return;

            Building? master = masterId > 0 ? GameMgr.Instance?._BuildingMgr?.List_Building?.Find(b => b != null && b.m_ID == masterId) : null;
            NetDataWriter writer = new NetDataWriter();
            writer.Put(PlantOpPlace);
            writer.Put(tileType);
            writer.Put(pos.x);
            writer.Put(pos.y);
            writer.Put(master != null);
            if (master != null)
            {
                writer.Put(master.Pos_Tile.x);
                writer.Put(master.Pos_Tile.y);
            }
            CoopNetManager.Instance.SendPacket(PacketType.PlantBlueprintSync, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendPlantBlueprintCancel(Vector2 pos)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(PlantOpCancel);
            writer.Put(pos.x);
            writer.Put(pos.y);
            CoopNetManager.Instance.SendPacket(PacketType.PlantBlueprintSync, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendPlantBlueprintDeposit(Vector2 pos, TileType tileType, int count)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading || count <= 0) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(PlantOpDeposit);
            writer.Put(pos.x);
            writer.Put(pos.y);
            writer.Put((short)tileType);
            writer.Put(count);
            CoopNetManager.Instance.SendPacket(PacketType.PlantBlueprintSync, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendPlantBlueprintWork(Vector2 pos, float workAmount, bool requestComplete)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(PlantOpWork);
            writer.Put(pos.x);
            writer.Put(pos.y);
            writer.Put(workAmount);
            writer.Put(requestComplete);
            CoopNetManager.Instance.SendPacket(PacketType.PlantBlueprintSync, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendPlantBlueprintProgress(BP_Plant bp)
        {
            if (bp == null || bp.m_MatBox == null || bp.m_MatBox.m_Slot == null) return;
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(PlantOpProgress);
            writer.Put(bp.Pos_Tile.x);
            writer.Put(bp.Pos_Tile.y);
            writer.Put((byte)bp.m_BuildState);
            writer.Put(bp.m_CurTime);
            byte slotCount = (byte)Mathf.Min(bp.m_MatBox.m_Slot.Length, 16);
            writer.Put(slotCount);
            for (int i = 0; i < slotCount; i++)
            {
                writer.Put(bp.m_MatBox.m_Slot[i] != null ? bp.m_MatBox.m_Slot[i].m_CurNum : 0);
            }
            CoopNetManager.Instance.SendPacket(PacketType.PlantBlueprintSync, writer, DeliveryMethod.ReliableOrdered);
        }

        public void SendPlantBlueprintCompleted(Vector2 pos)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsHost) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(PlantOpComplete);
            writer.Put(pos.x);
            writer.Put(pos.y);
            CoopNetManager.Instance.SendPacket(PacketType.PlantBlueprintSync, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandlePlantBlueprintPacket(byte op, NetDataReader reader)
        {
            switch (op)
            {
                case PlantOpPlace:
                {
                    if (reader.AvailableBytes < 11) break;
                    TileType tType = (TileType)reader.GetShort();
                    Vector2 pos = new Vector2(reader.GetFloat(), reader.GetFloat());
                    bool hasMaster = reader.GetBool();
                    Building? master = hasMaster && reader.AvailableBytes >= 8
                        ? FindBuildingAt(reader.GetFloat(), reader.GetFloat())
                        : null;

                    if (FindPlantBlueprintAt(pos.x, pos.y) != null || GameMgr.Instance?._PoolMgr?.Pool_BP_Plant == null) break;
                    try
                    {
                        IsApplyingRemotePlantBP = true;
                        BuildingPatches.SetSyncingPlantBlueprint(true);
                        var bp = GameMgr.Instance._PoolMgr.Pool_BP_Plant.GetNextObj()?.GetComponent<BP_Plant>();
                        if (bp != null)
                        {
                            bp.PlantPrintSet(tType, pos, master != null ? master.m_ID : -1);
                            LinkPlantBlueprintToMaster(master, bp, tType);
                        }
                    }
                    finally
                    {
                        BuildingPatches.SetSyncingPlantBlueprint(false);
                        IsApplyingRemotePlantBP = false;
                    }
                    break;
                }
                case PlantOpCancel:
                {
                    if (reader.AvailableBytes < 8) break;
                    var bp = FindPlantBlueprintAt(reader.GetFloat(), reader.GetFloat());
                    if (bp == null) break;
                    try
                    {
                        IsApplyingRemotePlantBP = true;
                        BuildingPatches.SetSyncingPlantBlueprint(true);
                        ClearMasterPlantBlueprintRef(bp);
                        bp.CancelBP();
                    }
                    finally
                    {
                        BuildingPatches.SetSyncingPlantBlueprint(false);
                        IsApplyingRemotePlantBP = false;
                    }
                    break;
                }
                case PlantOpDeposit:
                {
                    if (!CoopNetManager.Instance.IsHost || reader.AvailableBytes < 14) break;
                    var bp = FindPlantBlueprintAt(reader.GetFloat(), reader.GetFloat());
                    if (bp == null) break;
                    TileType tileType = (TileType)reader.GetShort();
                    int count = reader.GetInt();
                    bool added = bp.AddMatValue(tileType, count);
                    var clientWorker = QueenSyncManager.Instance?.Player2Worker;
                    if (added && clientWorker != null)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            clientWorker.Remove_GatheringObj(tileType);
                        }
                    }
                    else if (!added)
                    {
                        SendPlantBlueprintProgress(bp);
                    }
                    break;
                }
                case PlantOpWork:
                {
                    if (!CoopNetManager.Instance.IsHost || reader.AvailableBytes < 13) break;
                    var bp = FindPlantBlueprintAt(reader.GetFloat(), reader.GetFloat());
                    if (bp == null || bp.m_BuildState == BP_State.Finish) break;
                    float workAmount = reader.GetFloat();
                    bool requestComplete = reader.GetBool();

                    if (bp.m_BuildState != BP_State.Construct)
                    {
                        if (bp.IsReadyToBuild()) bp.SetReadyToBuild();
                        else { SendPlantBlueprintProgress(bp); break; }
                    }

                    GameUnit? worker = (GameUnit?)QueenSyncManager.Instance?.Player2Worker ?? QueenSyncManager.Instance?.LocalCharacter;
                    if (worker == null) break;

                    float vanillaStep = GetPlantWorkStep(worker);
                    float targetWork = Mathf.Clamp(workAmount, 0.001f, Mathf.Max(5f, bp.m_MaxTime + 1f));
                    if (requestComplete && bp.m_CurTime + targetWork >= bp.m_MaxTime - 0.05f)
                    {
                        targetWork = Mathf.Max(targetWork, bp.m_MaxTime - bp.m_CurTime + 0.01f);
                    }

                    bp.m_CurTime = Mathf.Max(0f, bp.m_CurTime + (targetWork - vanillaStep));
                    try
                    {
                        IsApplyingRemotePlantBP = true;
                        bp.PlantUpdate_Call(worker);
                    }
                    finally
                    {
                        IsApplyingRemotePlantBP = false;
                    }
                    break;
                }
                case PlantOpProgress:
                {
                    if (!CoopNetManager.Instance.IsClient || reader.AvailableBytes < 14) break;
                    var bp = FindPlantBlueprintAt(reader.GetFloat(), reader.GetFloat());
                    if (bp == null || bp.m_BuildState == BP_State.Finish) break;
                    BP_State state = (BP_State)reader.GetByte();
                    float curTime = reader.GetFloat();
                    byte slotCount = reader.GetByte();
                    int[] slotCurNums = new int[slotCount];
                    for (int i = 0; i < slotCount && reader.AvailableBytes >= 4; i++)
                    {
                        slotCurNums[i] = reader.GetInt();
                    }
                    try
                    {
                        IsApplyingRemotePlantBP = true;
                        ApplyRemoteMatBoxSlots(bp.m_MatBox, slotCurNums);
                        if (state == BP_State.Construct && bp.m_BuildState != BP_State.Construct)
                        {
                            bp.SetReadyToBuild();
                        }
                        if (bp.m_BuildState == BP_State.Construct)
                        {
                            bp.m_CurTime = Mathf.Clamp(curTime, 0f, Mathf.Max(0f, bp.m_MaxTime - 0.001f));
                            float ratio = bp.m_MaxTime > 0f ? Mathf.Clamp01(bp.m_CurTime / bp.m_MaxTime) : 0f;
                            UpdateBlueprintGaugeVisual(bp.m_Spr_Gauge, bp.m_Info != null ? bp.m_Info.Width : 1f, ratio);
                        }
                        if (GameMgr.Instance?._OverView != null && GameMgr.Instance._OverView.m_BP_Plant == bp)
                        {
                            GameMgr.Instance._OverView.BP_Plant_GaugeUpdate();
                        }
                    }
                    finally
                    {
                        IsApplyingRemotePlantBP = false;
                    }
                    break;
                }
                case PlantOpComplete:
                {
                    if (!CoopNetManager.Instance.IsClient || reader.AvailableBytes < 8) break;
                    var bp = FindPlantBlueprintAt(reader.GetFloat(), reader.GetFloat());
                    if (bp == null) break;
                    try
                    {
                        IsApplyingRemotePlantBP = true;
                        bp.m_BuildState = BP_State.Finish;
                        if (bp.m_Unit != null)
                        {
                            if (bp.m_Unit.m_UnitKind == UnitKind.Queen && bp.m_Unit.m_CharState == CharState.Planting)
                            {
                                bp.m_Unit.BehaviorStop();
                            }
                            bp.m_Unit = null;
                        }
                        var localQueen = QueenSyncManager.Instance?.LocalCharacter;
                        if (localQueen != null && localQueen.m_CheckBox != null && localQueen.m_CheckBox.m_BP_Plant == bp)
                        {
                            if (localQueen.m_CharState == CharState.Planting)
                            {
                                localQueen.BehaviorStop();
                            }
                            localQueen.m_CheckBox.m_BP_Plant = null;
                        }
                        ClearMasterPlantBlueprintRef(bp);
                        GameMgr.Instance?._PoolMgr?.List_BP_Plant?.Remove(bp);
                        if (GameMgr.Instance?._PoolMgr?.Pool_BP_Plant != null && bp.gameObject != null)
                        {
                            GameMgr.Instance._PoolMgr.Pool_BP_Plant.AddObj(bp.gameObject);
                        }
                    }
                    finally
                    {
                        IsApplyingRemotePlantBP = false;
                    }
                    break;
                }
            }
        }

        private static void LinkPlantBlueprintToMaster(Building? master, BP_Plant bp, TileType tileType)
        {
            if (master == null) return;
            if (master.m_Info?.List_Effect3 != null)
            {
                int idx = master.m_Info.List_Effect3.IndexOf(tileType);
                if (idx >= 0) master.m_ProductIndex = idx;
            }
            if (master.m_BuildInfoUI is MinigardenInfo mg) mg.m_BP_Plant = bp;
            else if (master.m_BuildInfoUI is GraveInfo gr) gr.m_BP_Plant = bp;
        }

        private static void ClearMasterPlantBlueprintRef(BP_Plant bp)
        {
            if (bp == null || GameMgr.Instance?._BuildingMgr?.List_Building == null) return;
            var list = GameMgr.Instance._BuildingMgr.List_Building;
            bool cleared = false;
            for (int i = 0; i < list.Count; i++)
            {
                var b = list[i];
                if (b == null) continue;
                if (b.m_BuildInfoUI is MinigardenInfo mg && mg.m_BP_Plant == bp)
                {
                    mg.m_BP_Plant = null;
                    cleared = true;
                }
                else if (b.m_BuildInfoUI is GraveInfo gr && gr.m_BP_Plant == bp)
                {
                    gr.m_BP_Plant = null;
                    cleared = true;
                }
            }
            if (cleared || bp.m_MasterID <= 0) return;

            var master = list.Find(b => b != null && b.m_ID == bp.m_MasterID);
            if (master == null) return;
            if (master.m_BuildInfoUI is MinigardenInfo mgFallback && mgFallback.m_BP_Plant == bp) mgFallback.m_BP_Plant = null;
            else if (master.m_BuildInfoUI is GraveInfo grFallback && grFallback.m_BP_Plant == bp) grFallback.m_BP_Plant = null;
        }

        public void SendRequestHarvestWorldObj(int x, int y, bool isDestroy = false)
        {
            if (CoopNetManager.Instance == null || !CoopNetManager.Instance.IsConnected || !CoopNetManager.Instance.IsClient) return;
            if (SaveTransferManager.IsWorldLoading) return;

            NetDataWriter writer = new NetDataWriter();
            writer.Put(x);
            writer.Put(y);
            writer.Put(isDestroy);
            CoopNetManager.Instance.SendPacket(PacketType.RequestHarvestWorldObj, writer, DeliveryMethod.ReliableOrdered);
        }

        private void HandleClientHarvestRequest(int x, int y, bool isDestroy)
        {
            WorldObject? obj = FindWorldObjectAt(x, y);
            if (obj != null && !obj.m_Gatherd && obj.m_Level >= 0)
            {
                GameUnit harvester = QueenSyncManager.Instance?.RemoteQueen ?? (GameUnit)GameMgr.Instance._T_UnitMgr.m_Queen;
                if (isDestroy)
                {
                    obj.DestroyObj(true, true, harvester);
                }
                else
                {
                    obj.Interaction(harvester);
                }
            }
        }

        private void UpdateWorldObjects()
        {
            if (SaveTransferManager.IsWorldLoading) return;
            if (GameMgr.Instance?._EnvMgr?.List_WorldObj == null) return;

            var list = GameMgr.Instance._EnvMgr.List_WorldObj;

            if (Time.time - _lastWorldObjectBatch >= _worldObjectBatchInterval)
            {
                _lastWorldObjectBatch = Time.time;
                SendWorldObjectBatch();
                return;
            }

            if (Time.time - _lastWorldObjectScan >= _worldObjectScanInterval)
            {
                _lastWorldObjectScan = Time.time;
                for (int i = 0; i < list.Count; i++)
                {
                    var obj = list[i];
                    if (obj == null) continue;

                    Vector2Int posKey = new Vector2Int(Mathf.RoundToInt(obj.m_Pos.x), Mathf.RoundToInt(obj.m_Pos.y));
                    byte curLevel = (byte)Mathf.Clamp(obj.m_Level, 0, 2);

                    if (!_cachedPlantLevels.TryGetValue(posKey, out byte lastLevel) || lastLevel != curLevel)
                    {
                        _cachedPlantLevels[posKey] = curLevel;
                        SendWorldObjectUpdate(posKey.x, posKey.y, curLevel, false, (short)obj.m_TileType);
                    }
                }
            }
        }

        private void ApplyRemoteWorldObject(int x, int y, byte level, bool isDestroyed, TileType tileType)
        {
            if (SaveTransferManager.IsWorldLoading) return;

            try
            {
                IsApplyingRemoteWorldObject = true;
                WorldObject? obj = FindWorldObjectAt(x, y, tileType);

                if (isDestroyed)
                {
                    if (obj != null)
                    {
                        obj.DestroyObj(false, false, null);
                    }

                    var sysMgr = GameMgr.Instance?._SysMgr;
                    if (sysMgr?.List_GatherMark != null)
                    {
                        for (int i = sysMgr.List_GatherMark.Count - 1; i >= 0; i--)
                        {
                            var mark = sysMgr.List_GatherMark[i];
                            if (mark == null) continue;
                            bool match = (obj != null && mark.m_WorldObj == obj) ||
                                         mark.m_WorldObj == null ||
                                         mark.m_WorldObj.gameObject == null ||
                                         !mark.m_WorldObj.gameObject.activeInHierarchy ||
                                         (mark.m_X == x && mark.m_Y == y);
                            if (match)
                            {
                                mark.WorkMarkDestroy(true);
                            }
                        }
                    }
                    return;
                }

                if (obj != null)
                {
                    obj.SpawnKill(); // Stop rogue local growth coroutine on client
                    if (obj.m_Level != level)
                    {
                        obj.m_Level = level;

                        // 1. Refresh game logic, colliders, nodes, and buffs
                        try
                        {
                            obj.SpawnRefresh(false, level);
                        }
                        catch (Exception refreshEx)
                        {
                            Plugin.Log.LogWarning($"[WorldSyncManager] SpawnRefresh catch at ({x}, {y}): {refreshEx.Message}");
                        }

                        // 2. Safely apply Spine skins if a matching skin exists
                        try
                        {
                            if (obj.m_Spine != null && obj.m_Spine.skeleton != null && obj.m_Spine.skeleton.Data != null)
                            {
                                string skinName = "Level" + (level + 1);
                                if (obj.m_Spine.skeleton.Data.FindSkin(skinName) != null)
                                {
                                    obj.m_Spine.skeleton.SetSkin(skinName);
                                    obj.m_Spine.skeleton.SetSlotsToSetupPose();
                                }
                                else
                                {
                                    // For plants without "LevelX" skin (like Tree, BerryBush, etc.), use SpineLevelSet
                                    obj.SpineLevelSet(true);
                                }
                            }
                        }
                        catch (Exception spineEx)
                        {
                            Plugin.Log.LogWarning($"[WorldSyncManager] Spine skin update catch at ({x}, {y}): {spineEx.Message}");
                        }

                        // 3. Refresh weather/idle animation and apply to skeleton so visual mesh updates immediately
                        try
                        {
                            obj.Weather_Refresh();
                            if (obj.m_Spine?.AnimationState != null && obj.m_Spine.skeleton != null)
                            {
                                obj.m_Spine.AnimationState.Apply(obj.m_Spine.skeleton);
                                obj.m_Spine.Update(0f);
                            }
                        }
                        catch { }

                        if (level == 0)
                        {
                            try
                            {
                                obj.HitAnimation();
                            }
                            catch { }
                        }
                    }
                }
                else if (tileType != TileType.None && GameMgr.Instance?._EnvMgr != null)
                {
                    GameMgr.Instance._EnvMgr.SpawnPlant(new Vector2(x, y), tileType, _isload: true, _level: level, _natural: false);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[WorldSyncManager] Error applying remote WorldObject at ({x}, {y}): {ex}");
            }
            finally
            {
                IsApplyingRemoteWorldObject = false;
            }
        }

        public static WorldObject? FindWorldObjectAt(int x, int y, TileType expectedType = TileType.None)
        {
            bool MatchesType(WorldObject wo) => expectedType == TileType.None || wo.m_TileType == expectedType;

            var tileMgr = GameMgr.Instance?._TileMgr;
            if (tileMgr != null)
            {
                if (tileMgr.IsInsideMap(x, y))
                {
                    var node = tileMgr.GetNode(x, y);
                    if (node?.m_WorldObj != null && MatchesType(node.m_WorldObj)) return node.m_WorldObj;
                }

                if (tileMgr.IsInsideMap(x, y + 1))
                {
                    var nodeUp = tileMgr.GetNode(x, y + 1);
                    if (nodeUp?.m_WorldObj != null && MatchesType(nodeUp.m_WorldObj)) return nodeUp.m_WorldObj;
                }

                if (tileMgr.IsInsideMap(x, y - 1))
                {
                    var nodeDown = tileMgr.GetNode(x, y - 1);
                    if (nodeDown?.m_WorldObj != null && MatchesType(nodeDown.m_WorldObj)) return nodeDown.m_WorldObj;
                }
            }

            if (GameMgr.Instance?._EnvMgr?.List_WorldObj != null)
            {
                var list = GameMgr.Instance._EnvMgr.List_WorldObj;
                WorldObject? closest = null;
                float closestDistSq = float.MaxValue;

                for (int i = 0; i < list.Count; i++)
                {
                    var wo = list[i];
                    if (wo == null || !MatchesType(wo)) continue;

                    float dx = wo.m_Pos.x - x;
                    float dy = wo.m_Pos.y - y;
                    float distSq = dx * dx + dy * dy;

                    if (distSq < 0.25f)
                    {
                        return wo;
                    }

                    if (expectedType != TileType.None && distSq <= 4.0f && distSq < closestDistSq)
                    {
                        closestDistSq = distSq;
                        closest = wo;
                    }
                }

                if (closest != null)
                {
                    return closest;
                }
            }

            return null;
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
