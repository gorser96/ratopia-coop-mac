using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using RatopiaCoop.Sync;
using Utility.Savable;

// Exercise the real game's save DTO without starting Unity or touching game saves.
static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
static void Reject(Action action, string message)
{
    try { action(); }
    catch { return; }
    throw new Exception(message);
}
var queen = (QueenData)FormatterServices.GetUninitializedObject(typeof(QueenData));
queen.m_Power = 8;
queen.m_Dex = 5;
queen.m_Int = 4;
queen.m_PowerExp = 17.5f;
queen.m_CurHP = 73;
queen.m_MaxHP = 100;
queen.List_MyWeapon = new List<int> { 1, 12 };
queen.List_MyClothes = new List<int> { 3 };
queen.List_MyAccessory = new List<int>();
queen.List_MyFood = new List<int> { 4, 4 };
queen.List_QueenAbility = new List<int> { 2 };
queen.List_Gathering = new List<TileSt_Info> { new TileSt_Info((TileType)10, TObjState.Basic, 2) };
queen.List_BuffInfo = new List<BuffInfo> { new BuffInfo { Value = 3, ReferenceName = "food", Hour = 4 } };
queen.Dic_ItemPlusEffect = new Dictionary<int, List<ItemPlusInfo>>
{
    [12] = new List<ItemPlusInfo> { new ItemPlusInfo { Level = 2, m_AbilityValue = 7.5f } }
};
var original = new CompanionProfile { Queen = queen, Appearance = "{\"name\":\"Крыса\"}" };
string snapshotA = original.Encode();
var worldA = new D_Data { ModsData = SavableData.Create() };
worldA.ModsData.AddData("Mods", new[] { "existing-mod" });
worldA.ModsData.AddData("companion", snapshotA);
var worldB = new D_Data { ModsData = SavableData.Create() };
queen.m_Power = 12;
worldB.ModsData.AddData("companion", original.Encode());
Check(CompanionProfile.Decode(worldA.ModsData.GetValue<string>("companion")).Queen.m_Power == 8 &&
    CompanionProfile.Decode(worldB.ModsData.GetValue<string>("companion")).Queen.m_Power == 12,
    "World snapshot slots contaminated one another.");
Check(worldA.ModsData.GetValue<string[]>("Mods")[0] == "existing-mod", "Existing mod metadata overwritten.");
var copy = CompanionProfile.Decode(snapshotA);
Check(copy.Queen.m_Power == 8 && copy.Queen.m_PowerExp == 17.5f, "Progress did not round-trip.");
Check(copy.Queen.List_Gathering[0].List_Reservation.Count == 2, "Inventory count lost.");
Check(copy.Queen.Dic_ItemPlusEffect[12][0].Level == 2, "Enhancement lost.");
queen.Dic_ItemPlusEffect[12][0].Level = 99;
queen.List_Gathering.Clear();
Check(copy.Queen.Dic_ItemPlusEffect[12][0].Level == 2 && copy.Queen.List_Gathering.Count == 1,
    "Snapshot shares mutable data with live profile.");
Check(CompanionProfile.Decode(snapshotA).Queen.List_Gathering.Count == 1, "Old snapshot changed.");
var malicious = CompanionProfile.Decode(snapshotA);
malicious.Queen.m_CurHP = 1000;
malicious.Queen.List_Gathering.Clear();
malicious.Downed = true;
malicious.PreserveWorldState(copy);
Check(malicious.Queen.m_CurHP == 73 && malicious.Queen.List_Gathering.Count == 1 && !malicious.Downed,
    "Client progression replaced authoritative world state.");
Reject(() => CompanionProfile.Decode("{}"), "Missing QueenData accepted.");
Reject(() => CompanionProfile.Decode(snapshotA.Replace("\"Version\":1", "\"Version\":99")), "Unknown version accepted.");
Reject(() => CompanionProfile.Decode(new string('x', 262145)), "Oversized profile accepted.");
copy.Queen.m_PowerExp = float.NaN;
Reject(() => CompanionProfile.Decode(copy.Encode()), "Non-finite attribute accepted.");
var citizen = (Citizen_Data)FormatterServices.GetUninitializedObject(typeof(Citizen_Data));
citizen.m_ID = 1234;
citizen.m_UnitName = "Host citizen";
citizen.m_Power = 11;
citizen.m_Gold = 412.5f;
citizen.List_CharInfo = new List<int> { 113, 127 };
citizen._skinDic = new Dictionary<string, string> { ["Hair"] = "host-hair" };
citizen._overrideSkinDic = new Dictionary<string, string>();
citizen.m_WorkTable = new[] { 1, 2, 0 };
var citizenCopy = CompanionProfile.DecodeData<Citizen_Data>(CompanionProfile.EncodeData(citizen));
Check(citizenCopy.m_ID == 1234 && citizenCopy.m_UnitName == "Host citizen" &&
    citizenCopy.m_Power == 11 && citizenCopy.m_Gold == 412.5f &&
    citizenCopy.List_CharInfo[1] == 127 && citizenCopy._skinDic["Hair"] == "host-hair" &&
    citizenCopy.m_WorkTable[1] == 2, "Citizen identity/stats/traits/appearance/schedule did not round-trip.");
Console.WriteLine("PASS: real QueenData round-trip, deep snapshots, rollback, host inventory/HP ownership, malformed/version/size/numeric rejection.");
Console.WriteLine("PASS: real Citizen_Data identity, attributes, money, traits, appearance and schedule round-trip without live Unity constructors.");
var transfer = new SessionTransferState();
transfer.Begin("first", TransferPhase.Receiving, 100, 30);
int generation = transfer.Generation;
Check(!transfer.Expired(129) && transfer.Expired(130), "Transfer timeout boundary is wrong.");
transfer.Move(TransferPhase.Loading, 120, 180);
Check(!transfer.Matches("first", TransferPhase.Receiving) && !transfer.Expired(200), "Loading phase gate failed.");
transfer.Begin("second", TransferPhase.AwaitingReady, 150, 180);
Check(transfer.Generation != generation && !transfer.Matches("first", TransferPhase.AwaitingReady), "Old Ready accepted for new transfer.");
Check(transfer.Matches("second", TransferPhase.AwaitingReady), "Current Ready rejected.");
transfer.Move(TransferPhase.Playing, 160, 0);
Check(!transfer.Expired(10000), "Active game timed out as a loading operation.");
transfer.End();
Check(!transfer.Matches("second", TransferPhase.AwaitingReady) && !transfer.Expired(10000), "Cancelled transfer remains active.");
transfer.End(true);
Check(transfer.Phase == TransferPhase.Failed && !transfer.Expired(10000), "Failed state loops timeouts.");
Console.WriteLine("PASS: real-time timeout boundaries, phase gates, stale Ready/generation cancellation, terminal states.");
Check(!SessionTransferState.ResumePaused(true, false), "Pre-join menu pause would freeze the co-op world.");
Check(SessionTransferState.ResumePaused(true, true), "Defeat pause was lost.");
Check(SessionTransferState.ResumeSpeed(2f) == 2f, "Host speed changed on join.");
Check(SessionTransferState.ResumeSpeed(0f) == 1f && SessionTransferState.ResumeSpeed(float.NaN) == 1f,
    "Invalid speed leaves world frozen.");
Console.WriteLine("PASS: join from paused menu resumes simulation, preserves speed and defeat pause.");
