using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.Serialization.Formatters.Binary;
using LiteNetLib;
using LiteNetLib.Utils;
using RatopiaCoop.Network;
using UnityEngine;
using UnityEngine.SceneManagement;
using Utility;
using Utility.Data;
using Utility.IO;
using Utility.UI;
using HarmonyLib;
using RatopiaCoop.Patches;

namespace RatopiaCoop.Sync
{
    public class SaveTransferManager : MonoBehaviour
    {
        public static SaveTransferManager Instance { get; private set; } = null!;
        public bool HasLoadedHostWorld { get; private set; }
        public static bool IsClientWorld { get; private set; }
        public TransferPhase Phase => _transfer.Phase;
        private readonly SessionTransferState _transfer = new SessionTransferState();
        private bool _savedPause;
        private float _savedSpeed;
        private bool _hasHostPause;
        private bool _savedAutosave;
        private bool _hasAutosave;
        private bool[]? _receivedChunks;
        private string? _temporaryPath;

        public const int CHUNK_SIZE = 16384; // 16 KB chunks

        public bool IsTransferring { get; private set; }
        public bool IsSuppressingPauseSync { get; private set; }
        public float TransferProgress { get; private set; } // 0.0 - 1.0
        public string StatusMessage { get; private set; } = string.Empty;

        private byte[]? _clientReceiveBuffer;
        private int _totalBytesExpected;
        private int _totalChunksExpected;
        private int _chunksReceived;

        /// <summary>
        /// Pinned host world data on the Client until LoadingSceneMgr and LoadMgr.LoadSettingC finish.
        /// Prevents concurrent main-menu Resume/Load callbacks from overwriting SaveLoadAsyncData.
        /// </summary>
        public static D_Data? PendingClientWorldData { get; private set; }
        public static string? PendingClientWorldPath { get; private set; }
        public static bool IsApplyingCoopSceneTransition { get; private set; }

        public static bool HasPendingClientLoad =>
            PendingClientWorldData != null &&
            CoopNetManager.Instance != null &&
            CoopNetManager.Instance.IsClientActive;

        public static void ClearPendingClientWorld()
        {
            PendingClientWorldData = null;
            PendingClientWorldPath = null;
            IsApplyingCoopSceneTransition = false;
        }

        /// <summary>
        /// Ensures SaveLoadAsyncData, PlayDataMgr, and LoadingSceneMgr stay pinned to the downloaded host world.
        /// </summary>
        public static bool EnforcePendingClientWorldData(string source)
        {
            if (!HasPendingClientLoad || PendingClientWorldData == null) return false;
            bool fixedMismatch = false;

            if (!ReferenceEquals(SaveLoadAsyncData.Data, PendingClientWorldData) || SaveLoadAsyncData.IsFileLoading)
            {
                Plugin.Log.LogWarning($"[SaveTransferManager] Re-enforcing host world in SaveLoadAsyncData at {source} (IsFileLoading={SaveLoadAsyncData.IsFileLoading}, sameRef={ReferenceEquals(SaveLoadAsyncData.Data, PendingClientWorldData)}).");
                SaveLoadAsyncData.Data = PendingClientWorldData;
                SaveLoadAsyncData.FilePath = PendingClientWorldPath ?? string.Empty;
                SaveLoadAsyncData.Message = SaveLoadConfigure.TypeSaveLoadResult.Success;
                SaveLoadAsyncData.IsFileLoading = false;
                fixedMismatch = true;
            }

            if (PlayDataMgr.Instance != null &&
                (!ReferenceEquals(PlayDataMgr.Instance.m_GameData, PendingClientWorldData) ||
                 !PlayDataMgr.Instance.IsLoadGame ||
                 PlayDataMgr.Instance.IsSpaceOut))
            {
                Plugin.Log.LogWarning($"[SaveTransferManager] Re-enforcing host world in PlayDataMgr at {source} (IsLoadGame={PlayDataMgr.Instance.IsLoadGame}, IsSpaceOut={PlayDataMgr.Instance.IsSpaceOut}, sameRef={ReferenceEquals(PlayDataMgr.Instance.m_GameData, PendingClientWorldData)}).");
                PlayDataMgr.Instance.LoadData(PendingClientWorldData);
                PlayDataMgr.Instance.m_SO_Data = null;
                PlayDataMgr.Instance.IsSpaceOut = false;
                PlayDataMgr.Instance.IsLoadGame = true;
                fixedMismatch = true;
            }

            if (LoadingSceneMgr.IsNewGame || LoadingSceneMgr.Str_NextScene != SceneConfigure.SCENE_GAME)
            {
                LoadingSceneMgr.Str_NextScene = SceneConfigure.SCENE_GAME;
                LoadingSceneMgr.IsNewGame = false;
                fixedMismatch = true;
            }

            return fixedMismatch;
        }

        /// <summary>
        /// Universal guard for all world/tile/blueprint/research hooks:
        /// returns true whenever save transfer, map generation, or save loading is in progress.
        /// </summary>
        public static bool IsWorldLoading
        {
            get
            {
                if (Instance != null && Instance.IsTransferring)
                    return true;
                if (HasPendingClientLoad)
                    return true;
                if (PlayDataMgr.Instance != null && PlayDataMgr.Instance.IsLoadGame)
                    return true;
                var tileMgr = GameMgr.Instance?._TileMgr;
                if (tileMgr != null && (tileMgr.m_MapLoading || tileMgr.m_GameLoading || tileMgr.m_MapInit))
                    return true;
                return false;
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
                CoopNetManager.Instance.OnConnectedEvent += HandleConnected;
                CoopNetManager.Instance.OnDisconnectedEvent += HandleDisconnected;
            }
        }

        private void HandleConnected()
        {
            StopAllCoroutines();
            HasLoadedHostWorld = false;
            if (!_hasAutosave)
            {
                _savedAutosave = SaveLoadConfigure.USE_AUTOSAVE;
                _hasAutosave = true;
            }
            if (CoopNetManager.Instance.IsClient)
            {
                SaveLoadConfigure.USE_AUTOSAVE = false;
                _transfer.Begin(string.Empty, TransferPhase.AwaitingSnapshot, Time.realtimeSinceStartup, 60);
            }
            if (CoopNetManager.Instance.IsHost)
            {
                // Capture/restore the companion before serializing the live world.
                QueenSyncManager.Instance?.SetupQueens();
                if (!CoopNetManager.Instance.IsConnected) return;
                Plugin.Log.LogInfo("[SaveTransferManager] Client connected. Pausing world and preparing in-memory save transfer...");
                StartHostSaveTransfer();
            }
        }

        private void HandleDisconnected()
        {
            StopAllCoroutines();
            _transfer.End();
            HasLoadedHostWorld = false;
            IsTransferring = false;
            IsSuppressingPauseSync = false;
            _clientReceiveBuffer = null;
            _receivedChunks = null;
            ClearPendingClientWorld();
            CleanupTemporaryFile();
            RestoreHostClock();
            if (IsClientWorld)
            {
                // Keep save protection until the foreign scene has actually gone away.
                SaveLoadConfigure.USE_AUTOSAVE = false;
                StartCoroutine(ReturnClientToTitle());
            }
            else RestoreAutosave();
        }

        private void Update()
        {
            if (_transfer.Expired(Time.realtimeSinceStartup)) Fail($"Timeout during {_transfer.Phase}.");
        }

        private void Fail(string reason)
        {
            Plugin.Log.LogError($"[SaveTransferManager] {reason}");
            StatusMessage = reason;
            CoopNetManager.Instance.Stop();
            _transfer.End(true);
            CoopNetManager.Instance.StatusMessage = reason;
        }

        private void RestoreAutosave()
        {
            if (!_hasAutosave) return;
            SaveLoadConfigure.USE_AUTOSAVE = _savedAutosave;
            _hasAutosave = false;
        }

        private IEnumerator ReturnClientToTitle()
        {
            yield return null; // Allow all disconnect subscribers to clean up the Queens first.
            if (!IsClientWorld) yield break;
            MEC.Timing.KillCoroutines();
            PlayDataMgr.Instance.IsLoadGame = false;
            FadeMgr.Hide();
            SceneManager.LoadScene(SceneConfigure.SCENE_TITLE);
            while (SceneManager.GetActiveScene().name != SceneConfigure.SCENE_TITLE) yield return null;
            IsClientWorld = false;
            FadeMgr.Hide();
            Time.timeScale = 1f;
            RestoreAutosave();
        }

        private void CleanupTemporaryFile()
        {
            if (_temporaryPath == null) return;
            try { if (File.Exists(_temporaryPath)) File.Delete(_temporaryPath); }
            catch (Exception ex) { Plugin.Log.LogWarning($"[SaveTransferManager] Temp cleanup: {ex.Message}"); }
            _temporaryPath = null;
        }

        private void RestoreHostClock()
        {
            if (!_hasHostPause) return;
            _hasHostPause = false;
            SystemPatches.ApplyNetworkPause(_savedPause, _savedSpeed);
        }

        public void StartHostSaveTransfer()
        {
            if (CoopNetManager.Instance?.IsHost != true || !CoopNetManager.Instance.IsConnected || IsTransferring) return;
            if (PlayDataMgr.Instance == null || PlayDataMgr.Instance.m_GameData == null ||
                SceneManager.GetActiveScene().name != SceneConfigure.SCENE_GAME ||
                GameMgr.Instance?._TileMgr == null || GameMgr.Instance._TileMgr.m_MapLoading ||
                GameMgr.Instance._TileMgr.m_GameLoading)
            {
                Fail("Cannot transfer save: world data is missing.");
                return;
            }

            try
            {
                _transfer.Begin(Guid.NewGuid().ToString("N"), TransferPhase.Sending, Time.realtimeSinceStartup, 180);
                var sys = GameMgr.Instance._SysMgr;
                bool previousPause = sys.IsGamePause();
                float previousSpeed = Traverse.Create(sys).Field<float>("m_TimeScale").Value;
                _savedPause = SessionTransferState.ResumePaused(previousPause, QueenSyncManager.Instance?.IsDefeated == true);
                _savedSpeed = SessionTransferState.ResumeSpeed(previousSpeed);
                Plugin.Log.LogInfo($"[SaveTransferManager] Clock before transfer: paused={previousPause}, speed={previousSpeed}; resume: paused={_savedPause}, speed={_savedSpeed}.");
                _hasHostPause = true;
                IsTransferring = true;
                StatusMessage = "Pausing world and generating snapshot...";

                // 1. Immediately pause the game world on Host (suppress SystemPatches duplicate packet)
                IsSuppressingPauseSync = true;
                try
                {
                    if (GameMgr.Instance != null && GameMgr.Instance._SysMgr != null)
                    {
                        GameMgr.Instance._SysMgr.SystemPause(true);
                    }
                    Time.timeScale = 0f;
                }
                finally
                {
                    IsSuppressingPauseSync = false;
                }

                // Send single authoritative Pause packet to Client
                NetDataWriter pauseWriter = new NetDataWriter();
                pauseWriter.Put(true);
                pauseWriter.Put(0f);
                CoopNetManager.Instance.SendPacket(PacketType.GamePause, pauseWriter, DeliveryMethod.ReliableOrdered);

                Plugin.Log.LogInfo("[SaveTransferManager] World paused. Capturing current D_Data state in memory...");
                PlayDataMgr.Instance.Save();

                // 2. Serialize D_Data into an in-memory .zip archive without touching SaveFile/PlayFile or user AutoSaves!
                byte[]? zipBytes = SerializeGameDataToZipBytes(PlayDataMgr.Instance.m_GameData);
                if (zipBytes != null && zipBytes.Length > 0)
                {
                    SendSaveDataChunks(zipBytes);
                }
                else
                {
                    Plugin.Log.LogError("[SaveTransferManager] Failed to serialize D_Data into memory zip.");
                    Fail("Could not serialize host world.");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[SaveTransferManager] Error during save transfer: {ex}");
                Fail($"Could not transfer host world: {ex.Message}");
            }
        }

        private static byte[]? SerializeGameDataToZipBytes(D_Data gameData)
        {
            try
            {
                using (var memoryStream = new MemoryStream())
                {
                    using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        string cityName = string.IsNullOrEmpty(gameData.FileName) ? "CoopKingdom" : gameData.FileName;
                        var entry = archive.CreateEntry($"{cityName}_0_CoopSync.dat", System.IO.Compression.CompressionLevel.Optimal);
                        using (var entryStream = entry.Open())
                        {
                            var formatter = new BinaryFormatter();
                            formatter.Serialize(entryStream, gameData);
                        }
                    }
                    return memoryStream.ToArray();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[SaveTransferManager] Exception in SerializeGameDataToZipBytes: {ex}");
                return null;
            }
        }

        private void SendSaveDataChunks(byte[] data)
        {
            int totalBytes = data.Length;
            int totalChunks = Mathf.CeilToInt((float)totalBytes / CHUNK_SIZE);

            Plugin.Log.LogInfo($"[SaveTransferManager] Sending world snapshot ({totalBytes} bytes in {totalChunks} chunks)...");

            // 1. Send Start packet
            NetDataWriter startWriter = new NetDataWriter();
            startWriter.Put(_transfer.Id);
            startWriter.Put(totalBytes);
            startWriter.Put(totalChunks);
            CoopNetManager.Instance.SendPacket(PacketType.SaveTransferStart, startWriter, DeliveryMethod.ReliableOrdered);

            // 2. Send Chunks
            for (int i = 0; i < totalChunks; i++)
            {
                int offset = i * CHUNK_SIZE;
                int count = Mathf.Min(CHUNK_SIZE, totalBytes - offset);

                NetDataWriter chunkWriter = new NetDataWriter();
                chunkWriter.Put(_transfer.Id);
                chunkWriter.Put(i);
                chunkWriter.Put(count);
                chunkWriter.Put(data, offset, count);

                CoopNetManager.Instance.SendPacket(PacketType.SaveTransferChunk, chunkWriter, DeliveryMethod.ReliableOrdered);
            }

            // 3. Send Complete packet
            NetDataWriter completeWriter = new NetDataWriter();
            completeWriter.Put(_transfer.Id);
            CoopNetManager.Instance.SendPacket(PacketType.SaveTransferComplete, completeWriter, DeliveryMethod.ReliableOrdered);

            StatusMessage = "World snapshot sent. Waiting for Client to load...";
            _transfer.Move(TransferPhase.AwaitingReady, Time.realtimeSinceStartup, 180);
            Plugin.Log.LogInfo("[SaveTransferManager] World snapshot transfer completed. Waiting for ClientReady.");
        }

        private void HandlePacket(PacketType type, NetDataReader reader)
        {
            if (type != PacketType.SaveTransferStart && type != PacketType.SaveTransferChunk &&
                type != PacketType.SaveTransferComplete && type != PacketType.ClientReady) return;
            try { HandleTransferPacket(type, reader); }
            catch (Exception ex) { Fail($"Invalid world transfer: {ex.Message}"); }
        }

        private void HandleTransferPacket(PacketType type, NetDataReader reader)
        {
            switch (type)
            {
                case PacketType.SaveTransferStart:
                {
                    if (!CoopNetManager.Instance.IsClient) return;
                    string id = reader.GetString(64);
                    if (string.IsNullOrEmpty(id)) throw new InvalidDataException("Missing transfer ID.");
                    StopAllCoroutines();
                    CleanupTemporaryFile();
                    _transfer.Begin(id, TransferPhase.Receiving, Time.realtimeSinceStartup, 180);
                    HasLoadedHostWorld = false;
                    ClearPendingClientWorld();
                    _totalBytesExpected = reader.GetInt();
                    _totalChunksExpected = reader.GetInt();
                    if (_totalBytesExpected <= 0 || _totalBytesExpected > 128 * 1024 * 1024 ||
                        _totalChunksExpected != (_totalBytesExpected + CHUNK_SIZE - 1) / CHUNK_SIZE)
                        throw new InvalidDataException("Invalid world snapshot dimensions.");
                    _clientReceiveBuffer = new byte[_totalBytesExpected];
                    _receivedChunks = new bool[_totalChunksExpected];
                    _chunksReceived = 0;
                    IsTransferring = true;
                    TransferProgress = 0f;
                    StatusMessage = $"Downloading world snapshot ({_totalBytesExpected / 1024} KB)...";
                    Plugin.Log.LogInfo($"[SaveTransferManager] Receiving save: {_totalBytesExpected} bytes in {_totalChunksExpected} chunks.");
                    break;
                }
                case PacketType.SaveTransferChunk:
                {
                    if (!CoopNetManager.Instance.IsClient || !_transfer.Matches(reader.GetString(64), TransferPhase.Receiving)) return;
                    if (_clientReceiveBuffer == null) return;

                    int chunkIndex = reader.GetInt();
                    int count = reader.GetInt();
                    if (chunkIndex < 0 || chunkIndex >= _totalChunksExpected || count != Math.Min(CHUNK_SIZE,
                        _totalBytesExpected - chunkIndex * CHUNK_SIZE) || reader.AvailableBytes != count)
                        throw new InvalidDataException("Invalid snapshot chunk.");
                    byte[] chunkBytes = new byte[count];
                    reader.GetBytes(chunkBytes, count);

                    int offset = chunkIndex * CHUNK_SIZE;
                    if (offset + count <= _clientReceiveBuffer.Length)
                    {
                        Buffer.BlockCopy(chunkBytes, 0, _clientReceiveBuffer, offset, count);
                        if (!_receivedChunks![chunkIndex]) { _receivedChunks[chunkIndex] = true; _chunksReceived++; }
                        TransferProgress = (float)_chunksReceived / _totalChunksExpected;
                        StatusMessage = $"Downloading world: {(int)(TransferProgress * 100)}%";
                    }
                    break;
                }
                case PacketType.SaveTransferComplete:
                {
                    if (!CoopNetManager.Instance.IsClient || !_transfer.Matches(reader.GetString(64), TransferPhase.Receiving)) return;
                    if (_chunksReceived != _totalChunksExpected) throw new InvalidDataException("Incomplete world snapshot.");
                    _transfer.Move(TransferPhase.Loading, Time.realtimeSinceStartup, 180);
                    if (_clientReceiveBuffer == null) return;

                    Plugin.Log.LogInfo("[SaveTransferManager] World snapshot received in full! Unpacking and loading...");
                    StatusMessage = "Loading world into game scene...";
                    ApplyDownloadedSave(_clientReceiveBuffer);
                    _clientReceiveBuffer = null;
                    // IsTransferring remains true until GameScene is loaded and WaitForSceneLoadedAndNotify finishes
                    break;
                }
                case PacketType.ClientReady:
                {
                    if (!CoopNetManager.Instance.IsHost || !_transfer.Matches(reader.GetString(64), TransferPhase.AwaitingReady)) return;
                    Plugin.Log.LogInfo("[SaveTransferManager] Client is fully loaded in game! Resuming co-op gameplay!");
                    IsTransferring = false;
                    _transfer.Move(TransferPhase.Playing, Time.realtimeSinceStartup, 0);
                    // Unpause Host (suppress duplicate SystemPatches broadcast)
                    IsSuppressingPauseSync = true;
                    try
                    {
                        if (GameMgr.Instance != null && GameMgr.Instance._SysMgr != null)
                        {
                            SystemPatches.ApplyNetworkPause(_savedPause, _savedSpeed);
                        }
                        _hasHostPause = false;
                    }
                    finally
                    {
                        IsSuppressingPauseSync = false;
                    }

                    // Send single authoritative unpause packet to Client
                    NetDataWriter unpauseWriter = new NetDataWriter();
                    unpauseWriter.Put(_savedPause);
                    unpauseWriter.Put(_savedSpeed);
                    CoopNetManager.Instance.SendPacket(PacketType.GamePause, unpauseWriter, DeliveryMethod.ReliableOrdered);
                    Plugin.Log.LogInfo($"[SaveTransferManager] Ready applied: paused={GameMgr.Instance?._SysMgr?.IsGamePause()}, actualTimeScale={Time.timeScale}.");

                    // Optional reconciliation must never prevent restoring the clock.
                    QueenSyncManager.Instance?.SetupQueens();
                    WorldSyncManager.Instance?.SendWorldObjectBatch();
                    ItemSyncManager.Instance?.SendFullReconciliation();

                    ChatManager.Instance?.AddMessage("SYSTEM", "Player 2 joined! World resumed.");
                    break;
                }
            }
        }

        private void ApplyDownloadedSave(byte[] saveBytes)
        {
            string tempZipPath = Path.Combine(Path.GetTempPath(), $"Ratopia_Coop_Sync_{Process.GetCurrentProcess().Id}_{_transfer.Id}.zip");
            _temporaryPath = tempZipPath;
            try
            {
                D_Data? loadedData = ExtractDataFromZipBytes(saveBytes);
                if (loadedData != null)
                {
                    File.WriteAllBytes(tempZipPath, saveBytes);
                    PendingClientWorldData = loadedData;
                    PendingClientWorldPath = tempZipPath;

                    Plugin.Log.LogInfo($"[SaveTransferManager] D_Data deserialized from memory (File='{loadedData.FileName}', Dir='{loadedData.DirectoryName}', Day={loadedData.SystemData?.m_Day ?? -1})! Loading host world into PlayDataMgr...");

                    // Cancel any in-flight TitleUI/LoadMenuUI fades or background map coroutines before preparing host world state
                    MEC.Timing.KillCoroutines();
                    FadeMgr.Hide();

                    PlayDataMgr.Instance.BeforeLoad();
                    IsClientWorld = true;
                    SaveLoadAsyncData.Dispose();
                    LedgerSheetManager.Dispose();
                    ActionLogManager.Dispose();
                    IndividualStatisticsManager.Dispose();
                    PlayTimeCounter.Deactivate();

                    SaveLoadAsyncData.Data = loadedData;
                    SaveLoadAsyncData.FilePath = tempZipPath;
                    SaveLoadAsyncData.Message = SaveLoadConfigure.TypeSaveLoadResult.Success;
                    SaveLoadAsyncData.IsFileLoading = false;

                    PlayDataMgr.Instance.LoadData(loadedData);
                    PlayDataMgr.Instance.LastDataFilePath = tempZipPath;
                    PlayDataMgr.Instance.m_SO_Data = null;
                    PlayDataMgr.Instance.IsSpaceOut = false;
                    PlayDataMgr.Instance.IsLoadGame = true;

                    int hostGameTime = loadedData.SystemData != null ? loadedData.SystemData.m_Day : 0;
                    Plugin.Log.LogInfo($"[SaveTransferManager] Transitioning to LoadingScene -> GameScene for Host world (Seed='{PlayDataMgr.Instance.StartSettingsData.Seed}', IsLoadGame={PlayDataMgr.Instance.IsLoadGame}, GameTime={hostGameTime}).");

                    // Trigger loading screen into GameScene under transition lock
                    IsApplyingCoopSceneTransition = true;
                    try
                    {
                        LoadingSceneMgr.LoadScene(SceneConfigure.SCENE_GAME, hostGameTime, false);
                    }
                    finally
                    {
                        IsApplyingCoopSceneTransition = false;
                    }

                    // Wait until scene is loaded and GameMgr + LoadMgr.LoadSettingC are completely ready, then notify host
                    StartCoroutine(WaitForSceneLoadedAndNotify(tempZipPath, _transfer.Generation, _transfer.Id));
                }
                else
                {
                    Plugin.Log.LogError("[SaveTransferManager] Failed to deserialize .dat from downloaded save bytes.");
                    Fail("Could not deserialize host world.");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[SaveTransferManager] Error applying downloaded save: {ex}");
                Fail($"Could not load host world: {ex.Message}");
            }
        }

        private static D_Data? ExtractDataFromZipBytes(byte[] zipBytes)
        {
            try
            {
                using (var memoryStream = new MemoryStream(zipBytes))
                using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Read))
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.FullName.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
                        {
                            Plugin.Log.LogInfo($"[SaveTransferManager] Found save entry: '{entry.FullName}' ({entry.Length} bytes). Deserializing...");
                            using (var stream = entry.Open())
                            {
                                var formatter = new BinaryFormatter();
                                return (D_Data)formatter.Deserialize(stream);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[SaveTransferManager] Exception in ExtractDataFromZipBytes: {ex}");
            }
            return null;
        }

        private IEnumerator WaitForSceneLoadedAndNotify(string tempZipPath, int generation, string id)
        {
            // Wait using unscaled realtime (since Time.timeScale may be 0f during pause)
            // until GameScene is active AND MakeMapC + LoadMgr.LoadSettingC (PlayDataMgr.Instance.IsLoadGame) have 100% finished
            while (SceneManager.GetActiveScene().name != SceneConfigure.SCENE_GAME ||
                   GameMgr.Instance == null ||
                   GameMgr.Instance._T_UnitMgr == null ||
                   GameMgr.Instance._T_UnitMgr.m_Queen == null ||
                   GameMgr.Instance._TileMgr == null ||
                   GameMgr.Instance._TileMgr.m_MapLoading ||
                   GameMgr.Instance._TileMgr.m_GameLoading ||
                   (PlayDataMgr.Instance != null && PlayDataMgr.Instance.IsLoadGame))
            {
                if (_transfer.Generation != generation || !CoopNetManager.Instance.IsConnected) yield break;
                yield return new WaitForSecondsRealtime(0.2f);
            }

            // Extra 0.3s realtime settle buffer after LoadSettingC finishes
            yield return new WaitForSecondsRealtime(0.3f);
            if (_transfer.Generation != generation || !CoopNetManager.Instance.IsConnected) yield break;

            try
            {
                if (File.Exists(tempZipPath))
                {
                    File.Delete(tempZipPath);
                }
            }
            catch
            {
                // Ignore temp file cleanup errors
            }

            Plugin.Log.LogInfo("[SaveTransferManager] Game scene & LoadSettingC 100% finished! Setting up co-op characters and notifying host...");
            ClearPendingClientWorld();
            IsTransferring = false; // Loading fully complete on client
            HasLoadedHostWorld = true;
            QueenSyncManager.Instance?.SetupQueens();
            if (!CoopNetManager.Instance.IsConnected ||
                !CompanionPersistence.IsInitialized(QueenSyncManager.Instance?.Player2Worker))
            {
                if (CoopNetManager.Instance.IsConnected) Fail("Companion initialization did not finish.");
                yield break;
            }
            CitizenSyncManager.Instance?.MarkExistingUnitsAsPuppets();
            _transfer.Move(TransferPhase.Playing, Time.realtimeSinceStartup, 0);
            NetDataWriter readyWriter = new NetDataWriter();
            readyWriter.Put(id);
            CoopNetManager.Instance.SendPacket(PacketType.ClientReady, readyWriter, DeliveryMethod.ReliableOrdered);
        }

        private void OnDestroy()
        {
            if (CoopNetManager.Instance != null)
            {
                CoopNetManager.Instance.OnPacketReceivedEvent -= HandlePacket;
                CoopNetManager.Instance.OnConnectedEvent -= HandleConnected;
                CoopNetManager.Instance.OnDisconnectedEvent -= HandleDisconnected;
            }
        }
    }
}
