using System;
using System.Collections.Generic;
using CasselGames.Data;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using RatopiaCoop.Network;
using UnityEngine;
using Utility.Savable;

namespace RatopiaCoop.Sync
{
    /// <summary>One companion slot per D_Data snapshot; no external latest-profile file.</summary>
    public static class CompanionPersistence
    {
        public const string SaveKey = "com.ratopia.coop.companion.v1";
        private static D_Data? _world;
        private static T_Queen? _initialized;
        private static bool _hostSlot;
        private static float _nextCheckpoint;
        private static string? _lastSent;
        private static string? _appearance;
        public static bool IsApplying { get; private set; }
        public static bool IsWardrobe { get; set; }

        public static bool IsInitialized(T_Queen? queen) => queen != null && queen == _initialized;

        private static D_Data World
        {
            get
            {
                var world = PlayDataMgr.Instance.m_GameData;
                if (!ReferenceEquals(world, _world))
                {
                    _world = world;
                    _initialized = null;
                    _lastSent = null;
                    _appearance = null;
                }
                return world;
            }
        }

        public static CompanionProfile Capture(T_Queen queen, bool downed)
        {
            var data = new QueenData(queen);
            // Pets are world singletons in vanilla, not a second independently saved pet.
            data.m_MyPetIndex = 0;
            data.List_PetGathering = new List<TileSt_Info>();
            var appearance = PlayDataMgr.Instance.StartSettingsData.PlayableData.Clone();
            _ = World;
            if (_appearance != null && IsInitialized(queen)) appearance.FromJson(_appearance);
            return CompanionProfile.Decode(new CompanionProfile
            {
                Appearance = appearance.ToJson(), Queen = data, Downed = downed
            }.Encode()); // Deep copy mutable enhancements, reservations and buffs.
        }

        public static CompanionProfile? Read(D_Data world)
        {
            if (world.ModsData == null || !world.ModsData.HasKey(SaveKey)) return null;
            // A malformed existing profile must not silently become a new clone.
            return CompanionProfile.Decode(world.ModsData.GetValue<string>(SaveKey));
        }

        private static void Store(CompanionProfile profile)
        {
            var world = World;
            if (world.ModsData == null) world.ModsData = SavableData.Create();
            world.ModsData.AddData(SaveKey, profile.Encode());
        }

        public static void Initialize(T_Queen queen, T_Queen host)
        {
            var world = World;
            if (IsInitialized(queen)) return;
            var net = CoopNetManager.Instance;
            var profile = Read(world);
            if (profile == null)
            {
                if (!net.IsHost) throw new InvalidOperationException("Host did not supply a companion profile.");
                profile = Capture(host, false);
                // Cloning resources still in the host's hands would duplicate world items.
                profile.Queen.List_Gathering.Clear();
                profile.Queen.m_GatherUnitIndex = 0;
                profile.Queen.m_CurNode = new S_Vector(queen.transform.position);
                profile.Queen.m_CharState = CharState.None;
                Store(profile);
            }
            Apply(queen, profile, true);
            _initialized = queen;
            _appearance = profile.Appearance;
            _hostSlot = net.IsHost;
            _lastSent = null;
            QueenSyncManager.Instance.RestoreCompanionDowned(profile.Downed);
        }

        public static StartSettingsPlayableData AppearanceFor(T_Queen queen, StartSettingsPlayableData fallback)
        {
            if (queen.m_ID != 778 || PlayDataMgr.Instance?.m_GameData == null) return fallback;
            _ = World;
            var json = _appearance;
            if (json == null) json = Read(World)?.Appearance;
            if (json == null) return fallback;
            var data = fallback.Clone();
            data.FromJson(json);
            return data;
        }

        public static void SetAppearance(StartSettingsPlayableData data)
        {
            _appearance = data.ToJson();
        }

        public static void Checkpoint()
        {
            if (!_hostSlot || _initialized == null || PlayDataMgr.Instance?.m_GameData == null ||
                !ReferenceEquals(_world, PlayDataMgr.Instance.m_GameData)) return;
            Store(Capture(_initialized, QueenSyncManager.Instance.IsRemoteDowned));
        }

        public static void Tick()
        {
            try { TickCore(); }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[Companion] Checkpoint failed: {ex}");
                CoopNetManager.Instance.Stop();
            }
        }

        private static void TickCore()
        {
            var net = CoopNetManager.Instance;
            if (!net.IsConnected || SaveTransferManager.IsWorldLoading || _initialized == null ||
                Time.unscaledTime < _nextCheckpoint) return;
            _nextCheckpoint = Time.unscaledTime + 0.5f;
            if (net.IsHost) Checkpoint();
            else
            {
                var progress = Capture(_initialized, QueenSyncManager.Instance.IsLocalDowned);
                // Do not resend progression merely because the hero moved or picked up an item.
                progress.Queen.List_Gathering.Clear();
                progress.Queen.m_GatherUnitIndex = 0;
                progress.Queen.m_CurHP = 0;
                progress.Queen.m_CurNode = default;
                progress.Queen.m_CharState = CharState.None;
                progress.Queen.IsFlipX = false;
                progress.Queen.m_WeaponOn = false;
                progress.Downed = false;
                var json = progress.Encode();
                if (json == _lastSent) return;
                var writer = new NetDataWriter();
                writer.Put(json);
                net.SendPacket(PacketType.CompanionProgress, writer, DeliveryMethod.ReliableOrdered);
                _lastSent = json;
            }
        }

        public static void Receive(NetDataReader reader)
        {
            if (!CoopNetManager.Instance.IsHost || SaveTransferManager.IsWorldLoading || _initialized == null) return;
            try
            {
                var incoming = CompanionProfile.Decode(reader.GetString(256 * 1024));
                var current = Capture(_initialized, QueenSyncManager.Instance.IsRemoteDowned);
                // Style changes can originate in the wardrobe; personality requires the future lobby.
                var oldAppearance = PlayDataMgr.Instance.StartSettingsData.PlayableData.Clone();
                oldAppearance.FromJson(current.Appearance);
                var newAppearance = oldAppearance.Clone();
                newAppearance.FromJson(incoming.Appearance);
                // A wardrobe can change style, not the campaign's personality trait.
                newAppearance.SetCharacter(oldAppearance.Character);
                incoming.Appearance = newAppearance.ToJson();
                incoming.PreserveWorldState(current);
                incoming.Queen.m_WeaponOn = _initialized.m_WeaponOn;
                float oldMaxHp = _initialized.GetMaxHP();
                Apply(_initialized, incoming, false);
                _appearance = incoming.Appearance;
                Store(incoming);
                // Equipment changes can change the maximum HP on the host's copy.
                if (!Mathf.Approximately(oldMaxHp, _initialized.GetMaxHP()))
                    QueenSyncManager.Instance.SendPlayerHealthUpdate(_initialized.m_ID,
                        _initialized.m_CurHP, _initialized.GetMaxHP());
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[Companion] Progress rejected: {ex}");
                CoopNetManager.Instance.Stop();
            }
        }

        public static void Disconnect()
        {
            try { Checkpoint(); }
            catch (Exception ex) { Plugin.Log.LogError($"[Companion] Final checkpoint failed: {ex}"); }
            _initialized = null;
            _hostSlot = false;
            _lastSent = null;
            _appearance = null;
            IsWardrobe = false;
        }

        private static void Apply(T_Queen queen, CompanionProfile profile, bool restoreWorldState)
        {
            var q = profile.Queen;
            var db = GameMgr.Instance._DB_Mgr;
            // Resolve before modifying the live character, so incompatible content fails explicitly.
            ItemInfo? Resolve(List<ItemInfo> list, int index)
            {
                if (index == -1) return null;
                return list.Find(x => x.Index == index) ?? throw new InvalidOperationException($"Missing item {index}.");
            }
            var weapon = Resolve(db.List_WeaponDB, q.m_WeaponInfo);
            var clothes = Resolve(db.List_ClothesDB, q.m_ClothesInfo);
            var accessory = Resolve(db.List_AccessoryDB, q.m_AccessoryInfo);
            var abilities = new List<QueenAbilityInfo>();
            foreach (int id in q.List_QueenAbility)
                abilities.Add(db.m_QueenAbilityDB._list.Find(x => x.Index == id) ??
                    throw new InvalidOperationException($"Missing queen ability {id}."));
            var appearance = PlayDataMgr.Instance.StartSettingsData.PlayableData.Clone();
            appearance.FromJson(profile.Appearance);
            var trait = appearance.GetCharacterInfo();
            if (trait == null) throw new InvalidOperationException("Missing companion trait.");

            IsApplying = true;
            try
            {
                Traverse.Create(queen).Field<bool>("StartInit").Value = true;
                queen.m_Power = q.m_Power; queen.m_Dex = q.m_Dex; queen.m_Int = q.m_Int;
                queen.m_PowerExp = q.m_PowerExp; queen.m_DexExp = q.m_DexExp; queen.m_IntExp = q.m_IntExp;
                queen.m_QueenAbilityPoint = q.m_QueenAbilityPoint;
                queen.m_MaxHP = q.m_MaxHP;
                queen.List_MyWeapon = new List<int>(q.List_MyWeapon);
                queen.List_MyClothes = new List<int>(q.List_MyClothes);
                queen.List_MyAccessory = new List<int>(q.List_MyAccessory);
                queen.List_MyFood = new List<int>(q.List_MyFood);
                queen.Dic_ItemPlusEffect = q.Dic_ItemPlusEffect;
                queen.m_WeaponInfo = weapon; queen.m_ClothesInfo = clothes; queen.m_AccessoryInfo = accessory;
                queen.m_QueenCharacterInfo = trait;
                queen.m_Gender = appearance.Gender;
                queen.m_UnitName = appearance.PlayableName;

                // Rebuild derived perk values without AddQueenAbility's achievements/pet/global effects.
                queen.List_QueenAbility = abilities;
                float Sum(Res_Ability kind) => queen.GetQueenAbilityValue(kind);
                var fields = Traverse.Create(queen);
                fields.Field<float>("m_NatureTilePlusSpeed").Value = Sum(Res_Ability.OQ_NatureSpeed);
                fields.Field<float>("m_BuildTilePlusSpeed").Value = Sum(Res_Ability.OQ_BuildTileSpeed);
                fields.Field<float>("m_TransportPlusSpeed").Value = Sum(Res_Ability.OQ_TransportSpeed);
                fields.Field<int>("m_PlusSatiety").Value = (int)Sum(Res_Ability.OQ_Satiety);
                float size = 1f + Sum(Res_Ability.OQ_SizeUp);
                queen.m_Spine.transform.localScale = new Vector3(size, size, 1f);
                queen.IsSkillActivate = q.IsSkillActivate;
                queen.m_PassiveSkill = q.IsSkillActivate ? db.FindAbilityInfo(q.m_PassiveSkill) : null;
                queen.m_SkillKey.m_ActiveSkill = q.IsSkillActivate ? db.FindAbilityInfo(q.m_ActiveSkill) : null;
                if (q.IsSkillActivate && (queen.m_PassiveSkill == null || queen.m_SkillKey.m_ActiveSkill == null))
                    throw new InvalidOperationException("Missing companion shrine skill.");
                if (q.IsSkillActivate) queen.m_SkillKey.SkillActivate();
                else queen.m_SkillKey.SkillLock();
                queen.m_SkillKey.m_VarTime = q.m_SkillVarTime;
                queen.m_SkillKey.Img_BackGauge.fillAmount = q.m_SkillFillAmount;
                queen.m_Buff.Clear();
                foreach (var buff in q.List_BuffInfo) queen.m_Buff.BuffSet(buff);
                queen.m_Buff.Dic_Buff_Refresh();
                queen.PDI_Calculate();
                if (restoreWorldState)
                {
                    queen.List_Gathering.Clear();
                    foreach (var item in q.List_Gathering) queen.List_Gathering.Add(item.GetCopy());
                    queen.m_GatherUnitIndex = q.m_GatherUnitIndex;
                    var position = q.m_CurNode.Get();
                    var tiles = GameMgr.Instance._TileMgr;
                    int x = Mathf.RoundToInt(position.x), y = Mathf.RoundToInt(position.y);
                    var node = tiles.IsInsideMap(x, y) ? tiles.GetNode(x, y) : null;
                    queen.transform.position = node != null && node.m_NodeType != NodeType.Wall && C_Node.CanIOnBox(node)
                        ? position : QueenSyncManager.FindSafeStandPosition(QueenSyncManager.Instance.HostQueen!.transform.position);
                    queen.NodeUpdate();
                    queen.m_CurHP = profile.Downed ? 1f : Mathf.Clamp(q.m_CurHP, 1f, queen.GetMaxHP());
                    queen.SetCharState(profile.Downed ? CharState.Injury :
                        queen.List_Gathering.Count > 0 ? CharState.Carrying : CharState.None);
                    queen.FlipX(q.IsFlipX);
                    queen.m_WeaponOn = q.m_WeaponOn;
                    if (queen.List_Gathering.Count > 0)
                        queen.StickImgSet(Func.Instance.LoadSprite($"{queen.List_Gathering[0].m_Type}Object"), true);
                    else queen.StickImgSet(null, false);
                    queen.GatherNumEffect();
                }
                else queen.m_CurHP = Mathf.Clamp(queen.m_CurHP, 0f, queen.GetMaxHP());
                bool weaponOn = queen.m_WeaponOn;
                queen.m_WeaponOn = false; // SetSkin otherwise invokes WeaponAct and may drop held resources.
                queen.SetSkin(appearance, false);
                queen.m_WeaponOn = weaponOn;
                if (weaponOn && weapon != null)
                    queen.WeaponUpdate(Helpers.StringToEnum<WeaponName>(weapon.Name), ShieldName.None);
                else queen.RemoveWeapon();
                queen.m_UnitHP?.UpdateHp(queen.m_CurHP / queen.GetMaxHP());
                QueenSyncManager.EnsureQueenAtkBox(queen);
            }
            finally { IsApplying = false; }
        }
    }
}
