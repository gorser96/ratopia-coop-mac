using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using RatopiaCoop.Network;
using RatopiaUnitBrain.Data;
using RatopiaUnitBrain.Puppeteer;
using RatopiaUnitBrain.Registry;
using UnityEngine;

namespace RatopiaCoop.Sync
{
    /// <summary>Bounded, automatic repairs; no save transfer, pause or scene reload.</summary>
    public static class ColonyReconciliation
    {
        public sealed class Details
        {
            public Citizen_Data Data = null!;
            public int Job;
            public int Home;
            public int HomeSlot;
            public S_Vector JobPosition;
            public S_Vector HomePosition;
            public int JobKind = -1;
            public int HomeKind = -1;
        }

        private static float _next;
        private static int _terrainCursor;
        private static D_Data? _world;
        private static readonly int MapWidth = (int)AccessTools.Field(AccessTools.TypeByName("Defines"), "Map_MaxSize_X").GetValue(null);
        private static readonly Dictionary<int, string> Styles = new Dictionary<int, string>();
        private static readonly Dictionary<int, Details> Pending = new Dictionary<int, Details>();
        public static bool IsApplying { get; private set; }
        public static void Invalidate() => _next = 0;
        public static void Reset()
        {
            _world = null; Styles.Clear(); Pending.Clear(); _terrainCursor = 0; _next = 0;
        }
        private static readonly string[] ScalarFields = {
            "m_UnitName", "m_Gender", "m_Grade", "m_Religion", "m_MaxHP", "m_CurHP",
            "m_Power", "m_Dex", "m_Int", "m_PowerExp", "m_DexExp", "m_IntExp",
            "m_Happy", "m_Happy_Char", "m_Fatigue", "m_Gold", "m_Hunger", "m_Fun",
            "m_Cleanliness", "m_LifePlus", "m_IncomeAverage", "m_TaxAverage", "m_MoneyAverage",
            "m_StartJobDay", "m_MateID", "m_ChildID", "m_WorkState"
        };

        public static void Tick()
        {
            var world = PlayDataMgr.Instance?.m_GameData;
            if (!ReferenceEquals(world, _world))
            {
                _world = world; Styles.Clear(); Pending.Clear(); _terrainCursor = 0; _next = 0;
            }
            if (CoopNetManager.Instance.IsClient)
            {
                foreach (var value in Pending.Values.ToArray()) ApplyAssignments(value);
                return;
            }
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 2f;
            var units = GameMgr.Instance._T_UnitMgr.List_Citizen;
            foreach (var citizen in units.ToArray())
            {
                if (citizen == null || citizen.m_CharState == CharState.Death) continue;
                try
                {
                    var details = new Details { Data = new Citizen_Data(citizen),
                        Job = citizen.m_Job != null ? citizen.m_Job.m_ID : 0,
                        Home = citizen.m_Home != null ? citizen.m_Home.m_ID : 0,
                        HomeSlot = citizen.m_Home != null ? citizen.m_Home.GetMySeatNum(citizen) : 0,
                        JobPosition = new S_Vector(citizen.m_Job != null ? citizen.m_Job.Pos_Tile : Vector2.zero),
                        HomePosition = new S_Vector(citizen.m_Home != null ? citizen.m_Home.Pos_Tile : Vector2.zero),
                        JobKind = citizen.m_Job != null ? (int)citizen.m_Job.m_Info.Name : -1,
                        HomeKind = citizen.m_Home != null ? (int)citizen.m_Home.m_Info.Name : -1 };
                    var writer = new NetDataWriter();
                    writer.Put(CompanionProfile.EncodeData(details));
                    CoopNetManager.Instance.SendPacket(PacketType.CitizenDetails, writer);
                }
                catch (Exception ex) { Plugin.Log.LogError($"[Reconcile] Citizen {citizen.m_ID}: {ex}"); }
            }
            SendRoster(PacketType.CitizenRoster, units.Where(c => c != null && c.m_CharState != CharState.Death).Select(c => c.m_ID));
            var animals = GameMgr.Instance._AnimalMgr.List_Animal;
            SendRoster(PacketType.AnimalRoster, animals.Where(a => a != null &&
                a.m_CurHP > 0f && a.m_State != AnimalState.Death).Select(a => a.m_ID));
            SendRoster(PacketType.EnemyRoster, GameMgr.Instance._T_UnitMgr.List_AllEnemy
                .Where(e => e != null && e.m_CurHP > 0f && e.m_CharState != CharState.Death).Select(e => e.m_ID));
            SendTerrain();
        }

        private static void SendRoster(PacketType type, IEnumerable<int> ids)
        {
            var all = ids.ToArray();
            var writer = new NetDataWriter(); writer.Put(all.Length);
            foreach (int id in all) writer.Put(id);
            CoopNetManager.Instance.SendPacket(type, writer);
        }

        public static bool Handle(PacketType type, NetDataReader reader)
        {
            if (type == PacketType.CitizenAssignment)
            {
                if (CoopNetManager.Instance.IsHost) ReceiveAssignment(reader);
                return true;
            }
            if (!CoopNetManager.Instance.IsClient) return false;
            switch (type)
            {
                case PacketType.CitizenDetails:
                    var details = CompanionProfile.DecodeData<Details>(reader.GetString(512 * 1024));
                    ApplyDetails(details);
                    return true;
                case PacketType.CitizenRoster:
                    var citizens = ReadIds(reader);
                    foreach (var c in GameMgr.Instance._T_UnitMgr.List_Citizen.ToArray())
                    {
                        if (c == null || citizens.Contains(c.m_ID)) continue;
                        BrainPuppeteer.Instance.ShutdownAutonomousCoroutines(c);
                        UnitRegistry.Instance.Unregister(c);
                        c.gameObject.SetActive(false);
                        GameMgr.Instance._T_UnitMgr.List_Citizen.Remove(c);
                        GameMgr.Instance._T_UnitMgr.List_AllTeam.Remove(c);
                        Pending.Remove(c.m_ID); Styles.Remove(c.m_ID);
                    }
                    return true;
                case PacketType.AnimalRoster:
                    var animals = ReadIds(reader);
                    foreach (var a in GameMgr.Instance._AnimalMgr.List_Animal.ToArray())
                    {
                        if (a == null || animals.Contains(a.m_ID)) continue;
                        // Do not execute SetDeath on the client: it produces resources/global events.
                        BrainPuppeteer.Instance.ShutdownAnimalCoroutines(a);
                        a.m_State = AnimalState.Death; a.m_CurHP = 0;
                        UnitRegistry.Instance.UnregisterAnimal(a);
                        a.gameObject.SetActive(false);
                        GameMgr.Instance._AnimalMgr.List_Animal.Remove(a);
                    }
                    return true;
                case PacketType.EnemyRoster:
                    var enemies = ReadIds(reader);
                    foreach (var enemy in GameMgr.Instance._T_UnitMgr.List_AllEnemy.ToArray())
                    {
                        if (enemy == null || enemies.Contains(enemy.m_ID)) continue;
                        BrainPuppeteer.Instance.ShutdownAutonomousCoroutines(enemy);
                        enemy.m_CharState = CharState.Death;
                        UnitRegistry.Instance.Unregister(enemy);
                        enemy.gameObject.SetActive(false);
                        GameMgr.Instance._T_UnitMgr.List_AllEnemy.Remove(enemy);
                    }
                    return true;
                case PacketType.TerrainReconcile:
                    ReceiveTerrain(reader);
                    return true;
            }
            return false;
        }

        private static HashSet<int> ReadIds(NetDataReader reader)
        {
            int count = reader.GetInt();
            if (count < 0 || count > 100000 || reader.AvailableBytes != count * 4)
                throw new InvalidOperationException("Invalid reconciliation roster.");
            var ids = new HashSet<int>();
            for (int i = 0; i < count; i++) ids.Add(reader.GetInt());
            return ids;
        }

        private static void ApplyDetails(Details details)
        {
            var data = details.Data ?? throw new InvalidOperationException("Missing citizen details.");
            var mgr = GameMgr.Instance._T_UnitMgr;
            var citizen = mgr.List_Citizen.Find(c => c != null && c.m_ID == data.m_ID);
            if (citizen == null)
            {
                try
                {
                    CitizenSyncManager.IsApplyingRemoteSpawn = true;
                    mgr.LoadCitizen(data.m_Pos.Get_V2(), data.m_ID, data.m_Gender, false);
                }
                finally { CitizenSyncManager.IsApplyingRemoteSpawn = false; }
                citizen = mgr.List_Citizen.Find(c => c != null && c.m_ID == data.m_ID);
                if (citizen == null) throw new InvalidOperationException($"Could not load citizen {data.m_ID}.");
            }
            IsApplying = true;
            try
            {
                foreach (string name in ScalarFields)
                {
                    var source = typeof(Citizen_Data).GetField(name);
                    var target = AccessTools.Field(citizen.GetType(), name);
                    if (source != null && target != null && target.FieldType == source.FieldType)
                        target.SetValue(citizen, source.GetValue(data));
                }
                citizen.List_CharInfo = new List<int>(data.List_CharInfo);
                citizen.List_CharInfoValue.Clear();
                foreach (int id in data.List_CharInfo)
                {
                    var info = GameMgr.Instance._DB_Mgr.GetCharacterInfo(id);
                    if (info != null) citizen.List_CharInfoValue.Add(info);
                }
                if (data.List_BuffInfo != null)
                {
                    citizen.m_Buff.Clear();
                    foreach (var buff in data.List_BuffInfo) citizen.m_Buff.BuffSet(buff, false);
                    citizen.m_Buff.Dic_Buff_Refresh();
                }
                if (data.m_WorkTable != null)
                    for (int i = 0; i < Math.Min(citizen.m_WorkTable.Length, data.m_WorkTable.Length); i++)
                        citizen.m_WorkTable[i] = (WorkTable)data.m_WorkTable[i];
                var style = CompanionProfile.EncodeData(new { data._skinDic, data._overrideSkinDic, data.m_Gender });
                if (!Styles.TryGetValue(data.m_ID, out var oldStyle) || oldStyle != style)
                {
                    citizen.m_SkinInfo.m_Gender = data.m_Gender;
                    foreach (var item in data._skinDic) citizen.m_SkinInfo.SetStyle(item.Key, item.Value);
                    if (data._overrideSkinDic != null)
                        foreach (var item in data._overrideSkinDic) citizen.m_SkinInfo.SetStyleOverride(item.Key, item.Value);
                    citizen.m_SkinInfo.SkinSet(citizen.m_SkinInfo.m_Skin, citizen.m_SkinInfo.m_SkeletonData);
                    citizen.m_SkinInfo.UpdateCombinedSkin();
                    Styles[data.m_ID] = style;
                }
                citizen.PDI_Calculate(); citizen.NameUpdate();
                citizen.m_UnitHP?.UpdateHp(citizen.m_CurHP / Mathf.Max(1f, citizen.GetMaxHP()));
                UnitRegistry.Instance.Register(citizen);
                UnitRegistry.Instance.SetControlMode(citizen, BrainControlMode.RemotePuppet);
                citizen.gameObject.SetActive(data.Obj_Activeself);
                Pending[data.m_ID] = details;
                ApplyAssignments(details);
            }
            finally { IsApplying = false; }
        }

        private static void ApplyAssignments(Details details)
        {
            var c = GameMgr.Instance._T_UnitMgr.List_Citizen.Find(x => x != null && x.m_ID == details.Data.m_ID);
            if (c == null) return;
            var buildings = GameMgr.Instance._BuildingMgr;
            var job = FindBuilding(details.JobKind, details.JobPosition);
            var home = FindBuilding(details.HomeKind, details.HomePosition) as Building_House;
            // Job/home resolve independently: a missing bed must not block a valid job.
            if ((details.JobKind < 0 || job != null) && (c.m_Job != job || (job != null && job.m_Master != c)))
            {
                var previous = c.m_Job;
                if (c.m_Job != null && c.m_Job.m_Master == c) c.m_Job.m_Master = null;
                c.m_Job = job;
                if (job != null) job.m_Master = c;
                previous?.m_BuildInfoUI?.InfoUpdate();
                job?.m_BuildInfoUI?.InfoUpdate();
                if (GameMgr.Instance._OverView?.m_Building == job || GameMgr.Instance._OverView?.m_Building == previous)
                    GameMgr.Instance._OverView?.Set_Update();
            }
            if ((details.HomeKind < 0 || home != null) && c.m_Home != home)
            {
                if (c.m_Home != null)
                    for (int i = 0; i < c.m_Home.Arr_Master.Length; i++)
                        if (c.m_Home.Arr_Master[i] == c) c.m_Home.Arr_Master[i] = null;
                c.m_Home = home;
                home?.m_BuildInfoUI?.InfoUpdate();
            }
            if (home != null && details.HomeSlot >= 0 && details.HomeSlot < home.Arr_Master.Length)
            {
                for (int i = 0; i < home.Arr_Master.Length; i++)
                    if (i != details.HomeSlot && home.Arr_Master[i] == c) home.Arr_Master[i] = null;
                home.Arr_Master[details.HomeSlot] = c;
                home.m_BuildInfoUI?.InfoUpdate();
            }
        }

        private static Building? FindBuilding(int kind, S_Vector position)
        {
            if (kind < 0) return null;
            // Runtime IDs diverge when each peer completes/creates buildings locally.
            // Position + building kind is the identity already used by world replication.
            return GameMgr.Instance._BuildingMgr.List_Building.Find(b => b != null && b.m_Info != null &&
                (int)b.m_Info.Name == kind && Vector2.SqrMagnitude(b.Pos_Tile - position.Get_V2()) < 0.001f);
        }

        public static bool RequestAssignment(T_Citizen citizen, Building? building, byte action, int slot = 0)
        {
            if (IsApplying || SaveTransferManager.IsWorldLoading || CoopNetManager.Instance?.IsConnected != true || !CoopNetManager.Instance.IsClient) return true;
            var writer = new NetDataWriter(); writer.Put(citizen.m_ID); writer.Put(building != null ? building.m_ID : 0);
            writer.Put(action); writer.Put(slot);
            writer.Put(building != null ? (int)building.m_Info.Name : -1);
            writer.Put(building != null ? building.Pos_Tile.x : 0f);
            writer.Put(building != null ? building.Pos_Tile.y : 0f);
            CoopNetManager.Instance.SendPacket(PacketType.CitizenAssignment, writer);
            return false;
        }

        private static void ReceiveAssignment(NetDataReader reader)
        {
            int id = reader.GetInt(), buildingId = reader.GetInt(); byte action = reader.GetByte(); int slot = reader.GetInt();
            int kind = reader.GetInt(); var position = new S_Vector(reader.GetFloat(), reader.GetFloat(), 0f);
            var citizen = GameMgr.Instance._T_UnitMgr.List_Citizen.Find(c => c != null && c.m_ID == id);
            var building = FindBuilding(kind, position);
            if (citizen == null || citizen.m_CharState == CharState.Death) return;
            if (action == 0 && building != null && !(building is Building_House) && building.m_Info.Master == 1)
            {
                if (building.m_Master != null && building.m_Master != citizen) building.m_Master.JobFire();
                if (citizen.m_Job != null && citizen.m_Job != building) citizen.JobFire();
                building.m_Master = citizen;
                citizen.JobSet(building);
                building.m_BuildInfoUI?.InfoUpdate();
            }
            else if (action == 1 && citizen.m_Job != null) citizen.JobFire();
            else if (action == 2 && building is Building_House house && slot >= 0 && slot < house.Arr_Master.Length && house.Arr_Master[slot] == null) citizen.HomeSet(building, slot);
            else if (action == 3 && citizen.m_Home != null) citizen.HomeFire();
            _next = 0;
        }

        private static void SendTerrain()
        {
            var mgr = GameMgr.Instance._TileMgr;
            var tiles = mgr.Arr_MainTile;
            if (tiles == null || tiles.Length == 0) return;
            var writer = new NetDataWriter();
            // Sweep globally and also repair the client's visible surroundings every cycle.
            var indices = new HashSet<int>();
            int sweep = Math.Min(2048, tiles.Length);
            for (int i = 0; i < sweep; i++) indices.Add((_terrainCursor + i) % tiles.Length);
            _terrainCursor = (_terrainCursor + sweep) % tiles.Length;
            var queen = QueenSyncManager.Instance?.Player2Worker;
            if (queen != null)
            {
                int cx = Mathf.RoundToInt(queen.transform.position.x), cy = Mathf.RoundToInt(queen.transform.position.y);
                for (int y = cy - 16; y <= cy + 16; y++)
                    for (int x = cx - 24; x <= cx + 24; x++)
                        if (mgr.IsInsideMap(x, y)) indices.Add(y * MapWidth + x);
            }
            writer.Put(indices.Count);
            foreach (int index in indices)
            {
                var t = tiles[index]; writer.Put(index);
                writer.Put(t != null && !t.IsDestroy ? (int)t.m_TileType : (int)TileType.None);
                writer.Put(t != null ? t.m_AttNum : 0);
            }
            CoopNetManager.Instance.SendPacket(PacketType.TerrainReconcile, writer);
        }

        private static void ReceiveTerrain(NetDataReader reader)
        {
            int count = reader.GetInt();
            if (count < 0 || count > 4096 || reader.AvailableBytes != count * 12) throw new InvalidOperationException("Invalid terrain snapshot.");
            var mgr = GameMgr.Instance._TileMgr;
            for (int i = 0; i < count; i++)
            {
                int index = reader.GetInt(); var type = (TileType)reader.GetInt(); int att = reader.GetInt();
                if (index < 0 || index >= mgr.Arr_MainTile.Length) continue;
                int x = index % MapWidth, y = index / MapWidth;
                var tile = mgr.Arr_MainTile[index];
                if (type == TileType.DummyGreen || type == TileType.DummyRed) continue;
                if ((tile == null || tile.IsDestroy) && type == TileType.None) continue;
                if (tile != null && !tile.IsDestroy && tile.m_TileType == type) continue;
                try { WorldSyncManager.Instance.ReconcileTerrain(x, y, type, att); }
                catch (Exception ex) { Plugin.Log.LogError($"[Reconcile] Terrain ({x},{y}): {ex}"); }
            }
        }
    }
}
