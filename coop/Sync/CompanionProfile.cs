using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace RatopiaCoop.Sync
{
    // Stored as JSON, not a plugin-defined object in BinaryFormatter's object graph.
    // Thus vanilla saves do not acquire a dependency on loading this plugin assembly.
    public sealed class CompanionProfile
    {
        public const int CurrentVersion = 1;
        public int Version = CurrentVersion;
        public string Appearance = string.Empty;
        public QueenData Queen = null!;
        public bool Downed;

        private sealed class ProfileResolver : DefaultContractResolver
        {
            protected override JsonObjectContract CreateObjectContract(Type objectType)
            {
                var contract = base.CreateObjectContract(objectType);
                // QueenData's sole constructor captures a live Unity character.
                if (objectType == typeof(QueenData) || objectType == typeof(Citizen_Data))
                {
                    contract.DefaultCreator = () => FormatterServices.GetUninitializedObject(objectType);
                    contract.DefaultCreatorNonPublic = false;
                }
                return contract;
            }
        }

        private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            ContractResolver = new ProfileResolver(),
            TypeNameHandling = TypeNameHandling.None,
            MaxDepth = 32,
            FloatParseHandling = FloatParseHandling.Double
        };

        public string Encode() => JsonConvert.SerializeObject(this, Settings);
        internal static string EncodeData(object data) => JsonConvert.SerializeObject(data, Settings);
        internal static T DecodeData<T>(string json) => JsonConvert.DeserializeObject<T>(json, Settings)!;

        public static CompanionProfile Decode(string json)
        {
            if (string.IsNullOrEmpty(json) || json.Length > 256 * 1024)
                throw new InvalidOperationException("Invalid companion profile size.");
            var profile = JsonConvert.DeserializeObject<CompanionProfile>(json, Settings);
            if (profile == null || profile.Version != CurrentVersion || profile.Queen == null)
                throw new InvalidOperationException("Unsupported companion profile version.");
            var q = profile.Queen;
            ValidateNumber(q.m_CurHP); ValidateNumber(q.m_MaxHP);
            ValidateNumber(q.m_PowerExp); ValidateNumber(q.m_DexExp); ValidateNumber(q.m_IntExp);
            ValidateNumber(q.m_CurNode.x); ValidateNumber(q.m_CurNode.y); ValidateNumber(q.m_CurNode.z);
            if (q.m_Power < 0 || q.m_Dex < 0 || q.m_Int < 0 || q.m_QueenAbilityPoint < 0 ||
                q.List_MyWeapon == null || q.List_MyClothes == null || q.List_MyAccessory == null ||
                q.List_MyFood == null || q.List_QueenAbility == null || q.List_Gathering == null ||
                q.Dic_ItemPlusEffect == null || q.List_BuffInfo == null ||
                q.List_Gathering.Count > 255 || q.List_QueenAbility.Count > 1024 ||
                q.List_MyWeapon.Count > 4096 || q.List_MyClothes.Count > 4096 ||
                q.List_MyAccessory.Count > 4096 || q.List_MyFood.Count > 4096 ||
                q.Dic_ItemPlusEffect.Count > 4096 || q.List_BuffInfo.Count > 1024)
                throw new InvalidOperationException("Invalid companion profile fields.");
            foreach (var item in q.List_Gathering)
                if (item == null || item.List_Reservation == null || item.List_Reservation.Count > 4096)
                    throw new InvalidOperationException("Invalid companion inventory.");
            foreach (var effects in q.Dic_ItemPlusEffect.Values)
            {
                if (effects == null || effects.Count > 1024) throw new InvalidOperationException("Invalid item effects.");
                foreach (var effect in effects)
                {
                    if (effect == null) throw new InvalidOperationException("Invalid item effect.");
                    ValidateNumber(effect.m_AbilityValue);
                }
            }
            foreach (var buff in q.List_BuffInfo)
            {
                if (buff == null) throw new InvalidOperationException("Invalid buff.");
                ValidateNumber(buff.Value); ValidateNumber(buff.SpTime);
            }
            ValidateNumber(q.m_SkillVarTime); ValidateNumber(q.m_SkillFillAmount);
            return profile;
        }

        private static void ValidateNumber(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                throw new InvalidOperationException("Non-finite companion attribute.");
        }

        // The host owns resources/health/position. Never trust a periodic client profile
        // with those fields: storage and pickup packets can be in flight concurrently.
        public void PreserveWorldState(CompanionProfile authoritative)
        {
            Queen.List_Gathering = authoritative.Queen.List_Gathering;
            Queen.m_GatherUnitIndex = authoritative.Queen.m_GatherUnitIndex;
            Queen.m_CurHP = authoritative.Queen.m_CurHP;
            Queen.m_CurNode = authoritative.Queen.m_CurNode;
            Queen.m_CharState = authoritative.Queen.m_CharState;
            Downed = authoritative.Downed;
        }
    }
}
