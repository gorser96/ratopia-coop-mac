namespace RatopiaCoop.Network
{
    public enum PacketType : byte
    {
        // Connection & Handshake (0x01 - 0x0F)
        HandshakeRequest = 0x01,
        HandshakeResponse = 0x02,
        Disconnect = 0x03,
        Ping = 0x04,
        Pong = 0x05,

        // World Transfer & Join (0x10 - 0x1F)
        SaveTransferStart = 0x10,
        SaveTransferChunk = 0x11,
        SaveTransferComplete = 0x12,
        ClientReady = 0x13,

        // Player Queen Sync (0x20 - 0x2F)
        PlayerPosition = 0x20,
        PlayerAction = 0x21,
        PlayerWeaponChange = 0x22,
        PlayerDamage = 0x23,
        PlayerRevived = 0x24,
        PlayerHealthUpdate = 0x25,  // BUG FIX #4: Immediate HP sync
        SceneTransition = 0x26,      // BUG FIX #3: Position preservation during scene changes
        PlayerProfileSync = 0x27,    // Player custom nickname, world-tag color & skin sync
        PlayerProgressSync = 0x28,   // Player 2 stats, XP, Queen abilities, perk points & skills per-world sync
        RequestCitizenCarry = 0x29,  // Client picks up/drops/buries citizen or GBot -> Host validates & applies
        CitizenCarrySync = 0x2A,     // Host authoritative citizen/GBot carry & burial sync -> Client
        RequestTaxCollect = 0x2B,    // Client collects citizen taxes via PolicyUI -> Host validates & executes
        CitizenAssignment = 0x2C,    // Worker job/home assignment request & authoritative sync
        SessionDefeat = 0x2F,        // Shared game-over / defeat notification from Host

        // Orders & Blueprints (0x30 - 0x3F)
        OrderDigArea = 0x30,
        OrderCancelArea = 0x31,
        OrderPlaceBlueprint = 0x32,
        OrderCancelBlueprint = 0x33,
        RequestMineTile = 0x34,      // Client manual mining completion request -> Host validates & destroys
        RequestDamageEntity = 0x35,  // Client combat hit -> Host validates & applies authoritative damage
        RequestBuildingWork = 0x36,  // Client manual building repair/demolish work -> Host validates & executes
        RequestTileRepair = 0x37,    // Client manual tile repair work -> Host validates & updates tile HP
        RequestCleanContaminant = 0x38, // Client Queen steps on contaminant -> Host cleans & syncs
        RequestBuildingAction = 0x39,// Client toggles building activation or selects recipe -> Host validates & applies
        RequestTileDemolition = 0x3A,// Client manual tile demolition work -> Host validates & updates/destroys tile
        RequestBuildingLink = 0x3B,  // Client building link / copy-setting change -> Host validates & replicates

        // World & Tiles (0x40 - 0x4F)
        TileDestroyed = 0x40,
        TileCreated = 0x41,
        BuildingCompleted = 0x42,
        BuildingDemolished = 0x43,
        UnitPathCommit = 0x44,
        UnitAction = 0x45,
        UnitSpeechBubble = 0x46,
        AnimalSync = 0x47,
        WorldObjectUpdate = 0x48,     // Single plant/tree level or destroyed state sync
        WorldObjectBatchSync = 0x49,  // Full periodic snapshot of all world objects
        RequestHarvestWorldObj = 0x4A,// Client Queen interaction -> Host authoritatively harvests
        RequestBlueprintDeposit = 0x4B,// Client Queen material delivery to blueprint -> Host applies
        TileHpUpdate = 0x4C,          // Host tile HP / crack progress -> Client visuals & sync
        RequestBlueprintWork = 0x4D,  // Client manual construction work -> Host advances/completes blueprint
        BlueprintProgressSync = 0x4E, // Host blueprint material slots / state / progress -> Client
        PlantBlueprintSync = 0x4F,    // Plant blueprint (BP_Plant) placement, deposit, work & completion sync

        // Simulation & Economy Sync (0x50 - 0x5F)
        TimeSync = 0x50,
        CitizenSync = 0x51,
        EconomySync = 0x52,
        ResearchUnlock = 0x53,
        GamePause = 0x54,
        PauseAck = 0x56,             // BUG FIX #8: Pause acknowledgment from client
        InvasionAlert = 0x57,        // Synchronized invasion banner/audio
        BuildingHealthSync = 0x58,   // Host authoritative Building HP / NeedRepair fire state -> Client
        ContaminantsSync = 0x59,     // Host authoritative floor contaminants list -> Client
        BuildingBatchSync = 0x5A,    // Host hybrid delta (4s) + full batch (18s) building reconciliation -> Client
        UnitIdentitySync = 0x5B,     // Host citizen identity (name, gender, grade, skin) -> Client
        UnitDeathEvent = 0x5C,       // Host authoritative citizen death/grave notification -> Client
        AnimalDeath = 0x5D,          // Host authoritative animal death/despawn -> Client
        BuildingLinkSync = 0x5E,     // Host authoritative building link / copy-setting sync -> Client
        ResearchQueueSync = 0x5F,    // Host active research queues & times -> Client
        ProsRewardSync = 0x62,       // Host prosperity special unlocks & chosen rewards -> Client

        // Social / Chat (0x60 - 0x6F)
        ChatMessage = 0x60,
        PolicySync = 0x61,           // Host Policy_Data (laws & tax presets) -> Client

        // Floor Items & Storage Synchronization (0x70 - 0x7F)
        TileObjectSpawn = 0x70,
        TileObjectDestroy = 0x71,
        TileObjectBatchSync = 0x72,
        RequestPickupTileObject = 0x73,
        RequestDropTileObject = 0x74,
        RequestStorageDeposit = 0x75,
        RequestStorageWithdraw = 0x76,
        BuildingInventorySync = 0x77,
        TileObjectCountUpdate = 0x78,
        RequestStorageEject = 0x79,
        ClientHandSync = 0x7A
    }

    public enum PlayerActionType : byte
    {
        Jump = 0,
        SwordAttack = 1,
        BowAttack = 2,
        Skill = 3,
        Interact = 4,
        Revive = 5
    }

    public enum DamageTargetKind : byte
    {
        Unit = 0,      // GameUnit (GameEnemy, T_Citizen, GBot, etc.)
        Animal = 1,    // AnimalBody
        Building = 2,  // Building (EnemyNexus, HellAnvil, etc.)
        MapObj = 3     // MapObj (destructible map objects)
    }
}
