using UnityEngine;

namespace RatopiaUnitBrain.Data
{
    public struct UnitBrainSnapshot
    {
        public NetworkUnitId UnitId;
        public Vector2 Position;
        public float Speed;
        public bool IsMoving;
        public bool FacingRight;
        public float CurHP;
        public float MaxHP;
        public CharState CharState;
        public AniState AniState;
        public string CurrentAnimName;
        public TileType CarriedItem;
        public int CarriedCount;
        public bool IsWorking;
        public float WorkProgress;
        public bool IsTileTarget;
        public Vector2 WorkTargetPos;
        public bool IsInBuilding;
        public byte DiseaseLevel;
        public byte Cleanliness;
        public byte StateFlags;
        public float Gold;
        public byte Grade;
        public float PendingTax;

        public const byte StateFlagDead = 1 << 0;
        public const byte StateFlagRebellion = 1 << 1;
        public const byte StateFlagRebellionSign = 1 << 2;
        public const byte StateFlagCriminal = 1 << 3;
        public const byte StateFlagInjury = 1 << 4;

        public static byte GetStateFlags(GameUnit unit)
        {
            if (unit == null) return 0;
            byte flags = 0;
            if (unit.m_CharState == CharState.Death) flags |= StateFlagDead;
            if (unit.m_CharState == CharState.Rebellion || (unit.m_Buff != null && unit.m_Buff.IsExist(C_Buff.Rebellion))) flags |= StateFlagRebellion;
            if (unit.m_CharState == CharState.RebellionSign || (unit.m_Buff != null && unit.m_Buff.IsExist(C_Buff.RebellionSign))) flags |= StateFlagRebellionSign;
            if (unit is T_Citizen cit && cit.m_Buff != null && cit.m_Buff.IsCriminal()) flags |= StateFlagCriminal;
            if (unit.m_CharState == CharState.Injury) flags |= StateFlagInjury;
            return flags;
        }

        public static byte GetDiseaseLevel(GameUnit unit)
        {
            if (unit == null || unit.m_Buff == null) return 0;
            if (unit.m_Buff.IsExist(C_Buff.Disease_Lv3)) return 3;
            if (unit.m_Buff.IsExist(C_Buff.Disease_Lv2)) return 2;
            if (unit.m_Buff.IsExist(C_Buff.Disease_Lv1)) return 1;
            return 0;
        }

        public static UnitBrainSnapshot FromUnit(GameUnit unit)
        {
            if (unit == null) return default;

            var snapshot = new UnitBrainSnapshot
            {
                UnitId = NetworkUnitId.FromUnit(unit),
                Position = unit.Tf != null ? (Vector2)unit.Tf.position : (Vector2)unit.transform.position,
                Speed = unit.m_Speed > 0.1f ? unit.m_Speed : 3.5f,
                IsMoving = unit.IsMoveState(),
                CurHP = unit.m_CurHP,
                MaxHP = unit.m_MaxHP,
                CharState = unit.m_CharState,
                AniState = unit.m_AniState,
                CurrentAnimName = string.Empty,
                CarriedItem = TileType.None,
                CarriedCount = 0,
                IsWorking = false,
                WorkProgress = 0f,
                IsTileTarget = false,
                WorkTargetPos = Vector2.zero,
                IsInBuilding = false,
                DiseaseLevel = GetDiseaseLevel(unit),
                Cleanliness = unit is T_Citizen cit ? (byte)Mathf.Clamp(Mathf.RoundToInt(cit.m_Cleanliness), 0, 100) : (byte)100,
                StateFlags = GetStateFlags(unit),
                Gold = unit is T_Citizen citGold ? citGold.m_Gold : 0f,
                Grade = unit is T_Citizen citGrade ? (byte)Mathf.Clamp((int)citGrade.m_Grade, 0, 255) : (byte)0,
                PendingTax = unit is T_Citizen citTax ? citTax.GetAllTaxValue() : 0f
            };

            if (unit.m_Spine != null && unit.m_Spine.skeleton != null)
            {
                snapshot.FacingRight = unit.m_Spine.skeleton.ScaleX > 0;
                if (unit.m_Spine.AnimationState != null)
                {
                    var track = unit.m_Spine.AnimationState.GetCurrent(0);
                    if (track != null && track.Animation != null)
                    {
                        snapshot.CurrentAnimName = track.Animation.Name ?? string.Empty;
                    }
                }
            }

            if (unit.List_Gathering != null && unit.List_Gathering.Count > 0)
            {
                snapshot.CarriedItem = unit.List_Gathering[0].m_Type;
                snapshot.CarriedCount = unit.List_Gathering.Count;
            }

            if (unit.m_WorkTimeGauge != null && unit.m_WorkTimeGauge.IsGaugeAcitve())
            {
                snapshot.IsWorking = true;
                if (unit.m_WorkTimeGauge.m_Gauge != null)
                {
                    snapshot.WorkProgress = unit.m_WorkTimeGauge.m_Gauge.size.x;
                }
                var gaugeParent = unit.m_WorkTimeGauge.transform.parent;
                if (gaugeParent != null && gaugeParent != unit.Tf)
                {
                    var tile = gaugeParent.GetComponent<C_Tile>();
                    if (tile != null)
                    {
                        snapshot.IsTileTarget = true;
                        snapshot.WorkTargetPos = tile.GetPos();
                    }
                }
            }

            if (unit.Tf != null && unit.Tf.position.z >= 0.35f)
            {
                snapshot.IsInBuilding = true;
            }

            return snapshot;
        }
    }
}
