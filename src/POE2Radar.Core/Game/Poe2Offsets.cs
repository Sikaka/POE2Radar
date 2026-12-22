namespace POE2Radar.Core.Game;

/// <summary>
/// PoE2 memory offsets — the going-forward source of truth, sourced from the GameHelper2
/// <c>GameOffsets/</c> dump and validated against the live client where marked ✓.
///
/// <para>This is separate from the legacy PoE1-shaped <see cref="KnownOffsets"/> (which the
/// overlay still references and which is being migrated). As each PoE2 structure is validated
/// here, the corresponding overlay reader is rechained to use it.</para>
///
/// Markers: ✓ = confirmed against live PoE2; (GH2) = from GameHelper2, not yet live-checked;
/// ✗ = transcribed from a third-party IDA dump (a private fork), NOT yet validated against our
/// live client and NOT yet wired into any read path. Validate via the Research probes before using
/// any ✗ offset — patch drift means these may be wrong for the current build.
/// </summary>
public static class Poe2
{
    /// <summary>Tile→world = 250, tile→grid = 23 ⇒ world/grid ratio ≈ 10.8696. ✓</summary>
    public const float WorldToGridRatio = 250f / 23f;

    /// <summary>Conservative network-bubble radius in grid units (GH2 uses 150). </summary>
    public const int NetworkBubbleGrid = 150;

    /// <summary>
    /// GameState root — found via the "Game States" AOB pattern (<see cref="AobPatterns"/>).
    /// Holds the array of game-state slots; one of them is InGameState.
    /// </summary>
    public static class GameState
    {
        public const int CurrentStatePtr = 0x10;  // 1.0 Steam: active-state vector, observed at login
        public const int States          = 0x50;  // 1.0 Steam: state interface pointers (first qword of each pair)
        public const int StateSlotStride = 0x10;   // each slot is StdTuple2D<IntPtr> (ptr + extra)
        public const int StateSlotCount  = 13;
    }

    /// <summary>
    /// InGameState interface. The active-state vector and the state array both store the
    /// interface pointer as the first qword of each entry.
    /// </summary>
    public static class InGameState
    {
        public const int AreaInstanceData = 0x290; // 1.0 Steam: area pointer on the state interface (+0x2A0 on its owner)
        public const int UiRoot           = 0x308; // Steam 27464856: World, map and currency panels
        public const int Camera           = 0x328; // 1.0 Steam candidate: camera controller; validate projection separately
        public const int WorldData        = Camera;
        public const int UiRootStructPtr  = UiRoot;
    }

    public static class UiRootStruct
    {
        public const int UiRootPtr = 0xB8; // parent of GameUi
    }

    /// <summary>AreaInstance owns a row reference and its WorldAreas.dat file holder.</summary>
    public static class AreaInstance
    {
        public const int AreaGraphs = 0x4D8; // ✓ Steam 27491293: validated Shoreline Hideout room graph (PR #15)
        public const int WorldAreasFile   = 0x0B0;
        public const int AreaInfoPtr      = 0x0A8;  // 1.0 Steam: row pointer consumed by the area transition logger
        public const int LocalPlayers     = 0x5D0;  // 1.0 Steam: vector of local-player entities; first inline entry at +0x5E8
        public const int ServerDataPtr    = 0x5C8;  // 1.0 Steam: server-data accessors read this field
        public const int AwakeEntities    = 0x750;  // Steam 27464856: awake entities, including the local player
        public const int SleepingEntities = 0x760;  // ✓ Steam 27491293: 2445 nodes, 256/256 sampled keys match entity IDs
        public const int TerrainMetadata  = 0x940;  // 1.0 Steam: inline terrain constructor; grid vectors retain 0xD0..0x118
        public const int CurrentAreaLevel = 0x0CC;  // 1.0 Steam: byte read by the "Generating level" log
        public const int InstanceSequence = 0x8E0;  // 1.0 Steam: incrementing client counter copied by the area constructor
    }

    /// <summary>
    /// A WorldAreas.dat row, reached via <see cref="AreaInstance.AreaInfoPtr"/>. Both fields are raw
    /// (unaligned) pointers to NUL-terminated UTF-16 — they are NOT std::wstring. ✓ live 2026-09-05.
    /// <para>Before the 2026-09-05 league patch the reader assumed Name sat immediately after Code's
    /// terminator; the row now pads between them, so read Name through its own pointer.</para>
    /// </summary>
    public static class AreaInfo
    {
        public const int WorldAreaStride = 0x2E0;
        public const int FileName = 0x08;
        public const int Table = 0x28;
        public const int Code = 0x00; // ✓ → UTF-16 area code (e.g. "P3_3")
        public const int Name = 0x08; // ✓ → UTF-16 display name (e.g. "Glacial Tarn")
    }

    /// <summary>Entity StdMap conventions for the awake and sleeping maps.</summary>
    public static class EntityList
    {
        public const int StdMapSize = 0x10; // each StdMap is {Head ptr, int Size, pad} = 16 bytes
        /// <summary>Entity ids below this are real entities; above are visuals/decorations (GH2 filter). ✓ confirmed live.</summary>
        public const uint VisualIdThreshold = 0x40000000;
    }

    /// <summary>std::map node: Left/Parent/Right ptrs, Color, IsNil byte, then Data{Key,Value} @ +0x20.</summary>
    public static class StdMapNode
    {
        public const int Left   = 0x00;
        public const int Parent = 0x08;
        public const int Right  = 0x10;
        public const int IsNil  = 0x19; // bool
        public const int Data   = 0x20; // Key (EntityNodeKey: uint id + pad = 8 bytes), then Value (IntPtr EntityPtr)
        public const int KeyId  = 0x20; // uint entity id
        public const int ValueEntityPtr = 0x28; // IntPtr
    }

    /// <summary>An Entity object.</summary>
    public static class Entity
    {
        public const int EntityDetailsPtr = 0x08; // ✓ → EntityDetails
        public const int ComponentList    = 0x10; // ✓ StdVector of component pointers (8-byte elems)
        public const int Id               = 0x88; // ✓ uint. 2026-09-05: was 0x80 (which read 0 for the local player — that was the drift, not a quirk).
        public const int IsValid          = 0x8C; // ✓ byte. 2026-09-05: was 0x84.
    }

    public static class EntityDetails
    {
        public const int Name              = 0x08; // ✓ StdWString — metadata path (e.g. Metadata/Characters/<Class>/<Variant>)
        public const int ComponentLookUpPtr = 0x28; // ✓ → ComponentLookUp
    }

    /// <summary>ComponentLookUp: a StdBucket of (NamePtr, Index) at +0x28; index → ComponentList[index].</summary>
    public static class ComponentLookUp
    {
        public const int NameAndIndexBucket = 0x28; // ✓ StdBucket; its Data StdVector starts here
        public const int EntryStride        = 0x10; // ✓ {IntPtr NamePtr; int Index; int pad}
    }

    // ── Components (offsets from the component object base) ───────────────────

    /// <summary>Life — ✓ re-validated live 2026-06-04 after the patch (980/980 HP, 427 mana, 274 ES).
    /// The vital blocks slid (each grew ~8 bytes): Health 0x1A8→0x1B0, Mana 0x1F8→0x208, ES 0x230→0x248.
    /// The VitalStruct's internal layout (Max@+0x2C, Current@+0x30) was UNCHANGED — only these
    /// per-vital offsets moved. (Prior build: 442/442 HP, 271 mana, 186/186 ES at 0x1A8/0x1F8/0x230.)</summary>
    public static class Life
    {
        public const int Owner        = 0x008; // ComponentHeader.EntityPtr (back-pointer to entity)
        public const int Health       = 0x1B0; // ✓ VitalStruct (was 0x1A8 pre-patch)
        public const int Mana         = 0x208; // ✓ VitalStruct (was 0x1F8 pre-patch)
        public const int EnergyShield = 0x248; // ✓ VitalStruct (was 0x230 pre-patch)
    }

    /// <summary>VitalStruct — ✓ (Max/Current confirmed). Reuse <see cref="VitalStruct"/> for reads.</summary>
    public static class Vital
    {
        public const int ReservedFlat = 0x10;
        public const int Regen        = 0x28;
        public const int Max          = 0x2C; // ✓
        public const int Current      = 0x30; // ✓
    }

    /// <summary>Render component.</summary>
    public static class Render
    {
        public const int CurrentWorldPosition = 0x138; // ✓ Vector3 (X,Y,Z); grid = XY / WorldToGridRatio
        public const int ModelBounds          = 0x144; // candidate (3 floats right after world pos)
    }

    /// <summary>Player component — character name + level. ✓ validated (name StdWString, level byte 27).</summary>
    public static class PlayerComponent
    {
        public const int Name  = 0x1B0; // ✓ StdWString
        public const int Level = 0x204; // ✓ byte (low byte of a u32 slot)
    }

    /// <summary>Camera controller offsets for Steam 1.0. The duplicate matrix was observed at login.</summary>
    public static class Camera
    {
        // The matrix is stored duplicated (two identical 0x40-byte copies back-to-back); the first
        // copy is at +0x1A0. Row-major Matrix4x4; screen = project(world * M). Validated visually.
        public const int WorldToScreenMatrix = 0x190;
        public const int Zoom = 0x510; // initialized to 1.0 and observed at login; check live zoom
    }

    /// <summary>MinimapIcon component — present on entities the game marks as map POIs (waypoints,
    /// checkpoints, league encounters…). <see cref="CompletedState"/> is an int the game flips when a
    /// repeatable encounter is finished: it then FADES the icon rather than removing it. ✓ validated
    /// live on an Expedition2Encounter — 0 while not-started/ready/active/looting, 1 after the reward
    /// was claimed. Read it live (don't cache the value): the component stays put; only the flag flips.</summary>
    public static class MinimapIcon
    {
        public const int CompletedState = 0x10; // ✓ int — 0 = active/shown, non-zero = completed/faded
    }

    /// <summary>StateMachine component — drives stateful devices. Its listener vector at
    /// <see cref="ListenerVec"/> registers the device's RuneStation (see <see cref="RuneStation"/>).</summary>
    public static class StateMachine
    {
        public const int ListenerVec = 0x20; // ✓ StdVector {first,last} of listener-node ptrs
    }

    /// <summary>RuneStation — the heap object behind a runeshape-monolith device (the persistent
    /// <c>Metadata/MiscellaneousObjects/Expedition2/Expedition2Encounter</c> entity, the one carrying the
    /// MinimapIcon POI). NOT an entity/component: it's reached from the device via
    /// device→StateMachine→listener-vec → <c>station = *(node) − <see cref="ListenerSub"/></c>, verified by
    /// <c>*(station + <see cref="Owner"/>) == device</c>. Exposes the monolith's hole count + anchor rune
    /// WITHOUT opening the panel (and persists out of the network bubble → readable area-wide).
    /// ✓ validated live 2026-06-20 (Research <c>--monolith</c>): N=3, anchor rune index 12 ("Cyclonic").</summary>
    public static class RuneStation
    {
        public const int Owner       = 0x10; // ✓ → device entity (verification)
        public const int AnchorRef   = 0x28; // ✓ → Expedition2Runes row ptr (0 = no anchor → "unique" monolith)
        public const int AnchorHolder= 0x30; // ✓ → holder; (+0x28 → rune-table ptr; *ptr = per-area table base)
        public const int HoleCount   = 0x38; // ✓ int N — the authoritative recipe hole count ("slots")
        public const int AnchorPos   = 0x3c; // ✓ int — anchor hole index (0-based)
        public const int ListenerSub = 0xA0; // ✓ listener node ptr = station + 0xA0 (2026-06-25 patch shifted +0x08, was 0x98; re-validated live: N=4 Tidal @ hole 3)
        public const int RuneStride  = 0x7C; // 1.0 Steam 27464856: 34 rows × 124 bytes (PR #24)
        public const int RowNamePtr = 0x00; // Expedition2Runes row → UTF-16 rune name (PR #19)
        public const int TableVectorPtr = 0x28; // AnchorHolder → StdVector of rune rows
        public const int RuneCount   = 34;   // ✓ Expedition2Runes rows 0..33
    }

    /// <summary>ObjectMagicProperties component — monster/chest rarity.</summary>
    public static class ObjectMagicProperties
    {
        // ✓ validated live across 21 monsters (values 0 and 2 seen). Enum: 0=Normal,1=Magic,2=Rare,3=Unique.
        public const int Rarity = 0x144;

        // ⚠ affix-mod vector (the rolled monster modifiers — auras/buffs like MonsterPhysicalDamageAura1).
        // std::vector at +0x168; element stride 0x20, record pointer at element+0x8, mod-id UTF-16 string
        // at record+0x0. Validated live 2026-06-11 across Magic/Rare/Unique (Research --mods); the seed
        // matched what the brute-force discovery found on every monster. NOT yet ✓-tier — one patch's
        // evidence — and patch-volatile, so the overlay reads it but Research --mods re-discovers on drift.
        // (+0x150 is the rarity/tier PLACEHOLDER vector — MonsterRare/Magic/Unique{N} filler — not affixes.)
        public const int Mods = 0x168;
        public const int ModElemStride = 0x20;
        public const int ModRecordPtr = 0x8;   // element + this → mod record pointer
        public const int ModIdString = 0x0;    // record + this → POINTER to the UTF-16 mod id (always deref, even when 0)
    }

    /// <summary>WorldItem component — wraps a dropped item on the ground. ⚠ validated live 2026-06-12
    /// (Research --item) on a dropped unique staff: the container entity is "Metadata/MiscellaneousObjects/
    /// WorldItem"; its WorldItem component +0x28 points to the actual item entity (its own
    /// EntityDetails/ComponentList, metadata "Metadata/Items/...").</summary>
    public static class WorldItemComponent
    {
        public const int ItemEntity = 0x28; // ⚠ → inner item entity
    }

    /// <summary>RenderItem component (on the inner item entity) — the item's 2D art. ⚠ validated live
    /// 2026-06-12: +0x28 is a pointer to the UTF-16 .dds resource path (e.g.
    /// "Art/2DItems/Weapons/.../Uniques/Earthbound.dds"). The basename ("Earthbound") is the price-lookup
    /// key — it matches poe2scout's IconUrl basename. NB: RenderItem also lists socketed-gem art at later
    /// offsets, so take the FIRST entry (the item's own art).</summary>
    public static class RenderItemComponent
    {
        public const int ResourcePath = 0x28; // ⚠ → UTF-16 .dds art path
    }

    /// <summary>Base component (on the inner item entity) — the item's BASE TYPE, including the rendered
    /// display name. ✓ validated live 2026-06-20 (Research --itemdump on a dropped Greater Orb of
    /// Augmentation): <c>Base +0x10</c> → a row whose <c>+0x30</c> is a pointer to the UTF-16 display name
    /// ("Greater Orb of Augmentation"); <c>Base +0x18</c> → the BaseItemTypes row (+0x00 internal id
    /// "CurrencyAddModToMagic2", +0x08 .dds art, +0x10 .ao). The display name is the price-lookup key for
    /// NON-uniques (currency/runes/essences/…), which the shared .dds art can't disambiguate across tiers.</summary>
    public static class BaseComponent
    {
        public const int NameRow        = 0x10; // → row carrying the rendered display name
        public const int RowDisplayName = 0x30; // row + this = StdWString display base-type name (inline when < 8 chars)
    }

    /// <summary>Mods component (on items) — rarity lives at a DIFFERENT offset than ObjectMagicProperties.
    /// ⚠ validated live 2026-06-12 on a dropped unique (read 3 = Unique). Matches GameHelper2's
    /// ModsAndObjectMagicProperties (Rarity at the sub-struct's +0x94; for the item Mods component the
    /// sub-struct is at +0x00, so rarity = +0x94). Enum 0=Normal,1=Magic,2=Rare,3=Unique.</summary>
    public static class ModsComponent
    {
        public const int ItemLevel = 0x240; // ✓ Steam 27491293: body armour 80, Gothic Quarterstaff 25
        public const int Rarity = 0x94;     // ✓ int (0=Normal,1=Magic,2=Rare,3=Unique)
        public const int Identified = 0x90; // ✓ int — 1 = identified, 0 = unidentified. Validated live
                                            // 2026-06-12 by diffing an identified unique (Earthbound=1) vs
                                            // an unidentified one (Keelhaul=0) on the ground.
        // Affix mod vectors — AllModsType (GH2) lives at the sub-struct's +0xA0, each a StdVector of
        // ModArrayStruct (stride 0x40). A record's ModsPtr (+0x28) → Mods.dat row whose first qword →
        // UTF-16 internal mod id ("UniqueGiantsBlood1"). ✓ validated live 2026-06-16 against the
        // identified unique gloves "Treefingers Riveted Mitts" (read UniqueGiantsBlood1 + 5 more) and
        // equipped rares/uniques (explicit + implicit ids matched the worn gear).
        public const int ImplicitMods = 0xA0; // ✓ StdVector<ModArrayStruct>
        public const int ExplicitMods = 0xB8; // ✓ StdVector<ModArrayStruct>
        public const int EnchantMods  = 0xD0; // ✓ StdVector<ModArrayStruct>
        public const int ModArrayStride = 0x40; // ✓ sizeof(ModArrayStruct)
        public const int ModRecordPtr   = 0x28; // ✓ element + this → Mods.dat row
        public const int ModRecordIdPtr = 0x00; // ✓ row's first qword → UTF-16 internal mod id
        public const int ModRowStat1File = 0x26; // ✓ Steam live 2026-12-20: Mods.dat row → Stats.dat file (its first stat's row is at +0x1E)
    }

    /// <summary>Stack component (on stackable items) — current stack count. ✓ validated live 2026-06-16
    /// (currency/gem stacks in the player inventory read their true counts; matches GH2 StackOffsets).</summary>
    public static class StackComponent
    {
        public const int Count = 0x18; // ✓ int — current stack size
    }

    /// <summary>Player inventory chain. ✓ validated live 2026-06-16 (--inventory): every inventory
    /// (equipment + backpack + flasks + stash-style) resolved with correct box dimensions and items.
    /// Chain: AreaInstance +0x580 → ServerData; ServerData +0x48 → StdVector PlayerServerData, [0] →
    /// ServerDataStructure; ServerDataStructure +0x320 → StdVector PlayerInventories (InventoryArrayStruct,
    /// stride 0x18). Each InventoryArrayStruct: +0x00 int InventoryId (Inventories.dat index: 1=Main,
    /// 2=BodyArmour, 3=Weapon1, 5=Helm, 6=Amulet, 7/8=Rings, 9=Gloves, 10=Boots, 11=Belt, 12=Flask…),
    /// +0x08 ptr InventoryStruct, +0x10 ptr (= +0x08 − 0x10, the fingerprint invariant).</summary>
    public static class ServerData
    {
        public const int League = 0x22E0;  // ✓ Steam 1.0: std::wstring current league ("Early Access" checked live)
        public const int PlayerServerDataVec = 0x48;  // ✓ StdVector<IntPtr>; [0] → ServerDataStructure
        public const int PlayerInventoriesVec = 0x320; // ✓ (on ServerDataStructure) StdVector<InventoryArrayStruct>
        public const int InvArrayStride = 0x18;        // ✓ sizeof(InventoryArrayStruct)
        public const int InvArrayId     = 0x00;        // ✓ int InventoryName index
        public const int InvArrayPtr    = 0x08;        // ✓ → InventoryStruct
    }

    /// <summary>InventoryStruct — one grid inventory. ✓ validated live 2026-06-16. TotalBoxes (X,Y) at
    /// +0x150; ItemList (StdVector of InventoryItemStruct pointers, length = X·Y) at +0x170.</summary>
    public static class Inventory
    {
        public const int TotalBoxesX = 0x150; // ✓ int columns
        public const int TotalBoxesY = 0x154; // ✓ int rows
        public const int ItemListVec = 0x170; // ✓ StdVector<IntPtr→InventoryItemStruct>
        public const int ServerRequestCounter = 0x1E8; // (GH2) int
    }

    /// <summary>InventoryItemStruct — links a grid slot to an item entity. ✓ validated live 2026-06-16.
    /// Duplicate Item pointers across cells = a multi-cell item (de-dup by item address).</summary>
    public static class InventoryItem
    {
        public const int Item      = 0x00; // ✓ → item Entity (ItemBase/ComponentList; meta "Metadata/Items/…")
        public const int SlotStartX = 0x08; // ✓ int
        public const int SlotStartY = 0x0C; // ✓ int
        public const int SlotEndX   = 0x10; // ✓ int
        public const int SlotEndY   = 0x14; // ✓ int
    }

    /// <summary>Sockets component (on socketable items) — socketed runes/soul-cores/gems as item-entity
    /// pointers. ⚠ one observation 2026-06-16 (--itemdump on a rare body armour with 2 Lesser Life Runes):
    /// owner back-ptr at +0x08 (ComponentHeader.EntityPtr); the two socketed RuneLifeLesser entities read
    /// as consecutive inline pointers at +0x30 / +0x38. Whether that's a fixed inline array or a small-buffer
    /// StdVector — and the empty-socket representation — needs cross-validation on items with other socket
    /// counts (the lone +0x98 hit was likely an unrelated neighbour pointer).</summary>
    public static class SocketsComponent
    {
        public const int Owner          = 0x08; // ComponentHeader.EntityPtr
        public const int SocketTypes    = 0x18; // ✓ Steam 27491293: inline int[6]; one-socket armour and staff
        public const int MaxSocketSlots = 6;
        public const int SocketedItems  = 0x30; // ⚠ first socketed item entity ptr (then +0x38, …)
    }

    /// <summary>Stats / LocalStats component — aggregated stat (key,value) pairs. ⚠ observed 2026-06-16.
    /// A StatArrayStruct is {int statIndex; int value}; the vector of them was found at +0x20 on an item's
    /// LocalStats component (read [131 = 18] = +18 local Energy Shield on the body armour). statIndex maps
    /// 1:1 to GameHelper2's GameStats enum (value = Stats.dat row index + 1, e.g. 131 = local_energy_shield),
    /// and that enum's ordering MATCHES our live build — so statIndex → stat-id string is solved via a ported
    /// GameStats table. NB: only LOCAL stats live on an item; global mods (life/resist) only aggregate onto
    /// the character's Stats component once equipped. GH2 chain for the character Stats component:
    /// +0x160 → StatsStructInternal, Stats StdVector @ +0xF8 (StatArrayStruct stride 0x08).</summary>
    public static class StatsComponent
    {
        public const int StatArrayStride = 0x08; // ✓ {int statIndex; int value}
        // ⚠ item LocalStats: a {key,value} StdVector observed at component +0x20 (one entry). Character
        // Stats: StatsChangedByItemsPtr @ +0x160 → StatsStructInternal; its Stats vec @ +0xF8 (GH2).
        public const int ItemLocalStatsVec = 0x20;  // ⚠ (one observation)
        public const int StatsChangedByItemsPtr = 0x160; // (GH2) → StatsStructInternal
        public const int StatsStructStatsVec     = 0xF8;  // (GH2) StdVector<StatArrayStruct>
        // ✓ Steam live 2026-12-20: the character's totals (level, life, item rarity 29% = the worn 12% + 17%).
        public const int CharacterTotalsPtr = 0x1C8; // → StatsStructInternal
        public const int StatRowStride      = 0x6A;  // ✓ Stats.dat row; first qword → UTF-16 stat id; key = row index + 1
    }

    /// <summary>Chest component. ✓ OpenState @ +0x168 — the offset is stable, but the 2026-06-06 patch
    /// INVERTED its polarity: now 0 = closed/openable, non-zero = opened/used (was 1=closed/0=opened,
    /// per the 2026-06-03 read). Re-validated live by diffing a rare chest closed-vs-opened (+0x168
    /// flipped 0→1). The fork's extra sub-offsets did NOT survive validation on our build.</summary>
    public static class ChestComponent
    {
        public const int OpenState       = 0x168; // ✓ 0 = closed/openable, non-zero = opened/used (polarity flipped 2026-06-06)
        // ⚠ INVALID on our build (live 2026-06-03, G3_3): 0x20/0x21/0x25 read 184/7/127 — identical
        // across a magic AND a normal chest, sitting inside pointer bytes (component header). The
        // fork's IDA offsets drifted; the real Locked/Large flags need rediscovery (--validate).
        public const int OpeningDestroys = 0x20;  // ⚠ INVALID — pointer-field garbage; do not use
        public const int Large           = 0x21;  // ⚠ INVALID — pointer-field garbage; do not use
        public const int Locked          = 0x25;  // ⚠ INVALID — pointer-field garbage; do not use
    }

    /// <summary>Monster component (name confirmed live: "Monster"). ⚠ The fork's IsBoss did NOT
    /// validate: a Unique boss ("Mighty Silverfist", QuadrillaBoss) still read 0 at +0x27 because the
    /// byte is the high byte of a pointer at +0x20 (2026-06-03). Use Rarity == Unique (✓ validated) to
    /// flag bosses/uniques instead — IsBoss here is both wrong and redundant.</summary>
    public static class MonsterComponent
    {
        public const int IsBoss = 0x27; // ⚠ INVALID — pointer high-byte, 0 even for a Unique boss; use Rarity
    }

    /// <summary>Shrine component (name confirmed live: "Shrine"). Diffed live on
    /// <c>Metadata/Shrines/Shrine</c> before vs. after clicking: <c>+0x24</c> flipped <c>0→1</c>
    /// (and <c>+0x20</c> populated with the claimant ID).</summary>
    public static class ShrineComponent
    {
        public const int IsUsed = 0x24; // ✓ byte — 0 = available, 1 = consumed (live diffed 2026-12-18)
    }

    /// <summary>Targetable component (name confirmed live: "Targetable"). Diffed live on
    /// <c>Metadata/Shrines/Shrine</c> before vs. after clicking: only <c>+0x69</c> flipped (<c>1→0</c>).</summary>
    public static class Targetable
    {
        public const int Attackable   = 0x17; // ⚠ unconfirmed (read 0); likely wrong
        public const int IsTargetable = 0x69; // ✓ byte — 1 = targetable, 0 = untargetable (live diffed 2026-12-18)
    }

    /// <summary>Pathfinding component (name confirmed live: "Pathfinding"). BaseSpeed PLAUSIBLE —
    /// read varying values ~1183–1338 across monsters (2026-06-03), looks like a real per-monster int,
    /// but the "speed / 0 ⇒ immobile" semantics are unconfirmed. Flying suspect (read 4/5, not a bool).</summary>
    public static class PathfindingComponent
    {
        public const int BaseSpeed = 0xEC; // ✗ int — plausible (varies per monster); semantics unconfirmed
        public const int Flying    = 0xE5; // ⚠ suspect — read 4/5, not a clean bool
    }

    /// <summary>AreaTransition component. ✗ IDA-sourced, NOT yet validated (no transitions in the
    /// validation sample). Validate via <c>--validate</c> near a zone exit before use.</summary>
    public static class AreaTransitionComponent
    {
        public const int GracePeriod   = 0x18; // ✗ float — unvalidated
        public const int TeleportDelay = 0x1C; // ✗ float — unvalidated
    }

    /// <summary>Positioned component.</summary>
    public static class Positioned
    {
        // ✓ validated live: player (friendly) = 0x01, hostile MastodonBoss = 0x00.
        // GameHelper2 rule: IsFriendly = (Reaction & 0x7F) == 1.
        public const int Reaction = 0x1E0;

        // ✓ validated live (presence buff on/off sweep, Research --presence): the presence
        // area-of-effect scalar. Float, defaults to 1.0; a "+20% Presence AoE" buff drove it to
        // 1.0 from a ~0.92 base (≈ √1.2 radius scaling), and it tracked the buff on→off→on with
        // nothing else moving. Effective presence radius = base radius × this scalar.
        public const int PresenceAoeScale = 0x2A0;
    }

    /// <summary>
    /// TerrainStruct. Prior live sample: TotalTiles (54,48) → 2592 tiles
    /// (matches TileDetails count); walkable grid 685584 bytes; BytesPerRow 621 → cellsPerRow 1242;
    /// grid 1242×1104 = (54×23)×(48×23). PoE2 has FOUR grid layers (0xD0/0xE8/0x100/0x118), so
    /// BytesPerRow sits at 0x130 — not GH2's 0x100.
    /// </summary>
    public static class Terrain
    {
        public const int TotalTiles        = 0x18;  // ✓ StdTuple2D<long> (tilesX, tilesY)
        public const int TileDetailsPtr    = 0x28;  // ✓ StdVector of TileStructure (0x38 bytes)
        public const int GridWalkableData  = 0xD0;  // ✓ StdVector — packed walkable grid bytes
        public const int GridLandscapeData = 0xE8;  // ✓ StdVector
        public const int GridLayer3        = 0x100; // ✓ StdVector (extra PoE2 layer)
        public const int GridLayer4        = 0x118; // ✓ StdVector (extra PoE2 layer)
        public const int BytesPerRow       = 0x130; // ✓ int (621 live) — cellsPerRow = ×2
        public const int TileGridCells     = 23;    // tile = 23×23 grid cells
    }

    /// <summary>One entry in Terrain.TileDetailsPtr (0x38 bytes). ✓ validated (TgtPath gives tile names).</summary>
    public const int TileStructureSize = 0x38;
    public static class TileStructure
    {
        public const int SubTileDetailsPtr = 0x00; // pointer
        public const int TgtFilePtr        = 0x08; // ✓ → TgtFileStruct
        public const int TileHeight        = 0x30; // short
        public const int RotationSelector  = 0x36; // byte
    }

    public static class TgtFileStruct
    {
        public const int TgtPath = 0x08; // ✓ StdWString — full tile .tdt path (e.g. .../Feature/arena_01.tdt)
        public const int TgtDetailPtr = 0x28; // ✓ Steam 27491293: Shoreline_Hideout.tdt short name "Hideout"
    }

    public static class TgtDetailStruct
    {
        public const int Name = 0x00; // ✓ StdWString short tile detail name
    }

    // ✓ Steam 27491293: Shoreline Hideout graph and room descriptor resolve at these offsets.
    public static class AreaGraph
    {
        public const int Stride = 0x98;
        public const int Rooms = 0x58;
    }

    public static class AreaGraphRoom
    {
        public const int Stride = 0x38;
        public const int Descriptor = 0x00;
        public const int MinTile = 0x08;
        public const int MaxTile = 0x10;
        public const int DescriptorName = 0x08;
    }

    // Steam 27464856: distinct parents, confirmed by walking up from both (0,-20) elements.
    // Runtime discovery still uses DefaultShift to avoid hardcoding this UI hierarchy.
    public static class ImportantUi
    {
        public const int LargeMapParent = 0x9C8;
        public const int MiniMapParent = 0x808;
    }

    public static class MapParent
    {
        public const int LargeMapPtr = 0x300;
        public const int MiniMapPtr  = 0x28;
    }

    /// <summary>
    /// Large and corner map elements carry the same DefaultShift signature (0,-20).
    /// </summary>
    public static class MapUiElement
    {
        public const int Pins         = 0x308; // Steam 1.0: vector of 28-byte native map markers.
        public const int Shift        = 0x350; // ✓ StdTuple2D<float>. 2026-09-05 league patch shifted -0x18 (was 0x368).
        public const int DefaultShift = 0x358; // ✓ StdTuple2D<float> (0,-20). 2026-09-05 league patch shifted -0x18 (was 0x370).
        public const int Zoom         = 0x394; // Steam 1.0: tracks the Map Zoom slider (0.5 to 1.5).
    }

    /// <summary>UiElement base — ✓ validated live (GH2's offsets drifted: Self 0x30→0x8, Flags 0x1B8→0x180).
    /// Parent/Position/Size from the 2026-06-07 community offset dump (resources/additional offsets.txt);
    /// Position + Size confirmed live on the atlas-node class (size = 40×40 icons, positions vary per node).</summary>
    public static class UiElement
    {
        public const int Self           = 0x08;  // ✓ self pointer
        public const int Children       = 0x10;  // ✓ StdVector begin (child UiElement ptrs); End @ +0x18
        public const int ChildrenEnd    = 0x18;  // ✓ StdVector end
        public const int PositionModifier = 0x108; // StdTuple2D<float>; added to parent pos when Flags bit 0x0A set. 2026-09-05: was 0xF0 (moved +0x18, NOT the -0x18 the neighbouring fields took — do not infer it).
        public const int Parent         = 0xB8;  // ✓ (community) parent UiElement; true UI root = *(UiRoot+0xB8). UNCHANGED by the 2026-09-05 league patch — verified 270/270 by --ui-parentscan (child round-trips through the candidate's Children vector). The class did NOT shift uniformly: Self/Children/Parent held still while Flags moved -0x18 and Text -0x30, so verify each field, never apply one blanket shift.
        public const int RelativePos    = 0x100; // ✓ StdTuple2D<float> position relative to parent (varies per atlas node). 2026-09-05 league patch: -0x18 (was 0x118).
        public const int LocalScaleMul  = 0x118; // float local scale multiplier (also the atlas zoom on node elements). 2026-09-05 league patch: -0x18 (was 0x130).
        public const int Flags          = 0x168; // ✓ uint; IsVisibleLocal = bit 0x0B. 2026-09-05 league patch: -0x18 (was 0x180); re-confirmed live by map-toggle diff 0x00502EF1↔0x005026F1 (--map-watch).
        public const int FlagVisibleBit = 0x0B;  // ✓ visible bit (set when shown)
        public const int FlagModifyPosBit = 0x0A; // when set, PositionModifier (+0x108) is added to the parent pos
        public const int ScaleIndex     = 0x172; // byte; selects which axis scale(s) apply (1=v1,2=v2,3=v1×v2). root=3. 2026-09-05 league patch: -0x18 (was 0x18A).
        public const int Text           = 0x358; // ✓ Steam 1.0: std::wstring verified on quest, HUD and ground-loot elements
        public const int SizeW          = 0x270; // ✓ float unscaled width  (atlas node = 40). 2026-09-05 league patch: -0x18 (was 0x288).
        public const int SizeH          = 0x274; // ✓ float unscaled height (atlas node = 40). 2026-09-05 league patch: -0x18 (was 0x28C).
        // Full visibility is hierarchical: an element is shown iff its own bit 0x0B AND every
        // ancestor's bit are set. Walk Parent (+0xB8) up to the root.
        // Screen geometry (GH2 UiElementBaseFuncs): v1 = winW/2560, v2 = winH/1600 (BaseResolution
        // 2560×1600). ScaleValue(ScaleIndex, LocalScaleMul): idx1→(v1,v1) idx2→(v2,v2) idx3→(v1,v2),
        // else (mul,mul). screenPos = unscaledParentChainPos × ScaleValue; screenSize = UnscaledSize × ScaleValue.
        public const double BaseResW = 2560.0;
        public const double BaseResH = 1600.0;
    }

    /// <summary>"Runeshape Combinations" reward panel (rune-crafting league mechanic). The panel is found
    /// by a UI-FLAGS-FINGERPRINT walk with backtracking from GameUi (= <see cref="InGameState.UiRoot"/>,
    /// the UiRootStruct the game treats as a UiElement) — child indices drift per patch/restart, the Flags
    /// "role" bits don't. Each fingerprint is matched with the visible bit (0x800) masked out; step 0
    /// (window-container) must be VISIBLE = panel open. Validated live 2026-06-14 (Research --runeforge);
    /// re-validate per patch (the probe prints GameUi child flags on resolve-fail for re-fingerprinting).</summary>
    public static class Runeforge
    {
        // window-container (gate) → … → recipes-container. (visible bit masked out before compare.)
        public static readonly uint[] PanelFlagFingerprints =
            { 0x00462EF1, 0x00502EF3, 0x00502EF7, 0x00542EF1, 0x00502EF1 };
        public const int GateStep = 0;       // the window-container; its visible bit gates panel-open
        public const int ViewportStep = 2;   // this hop's element holds the scroll offset (+0x120)
        public const int ScrollOffset = 0x108; // StdTuple2D<float> viewport scroll offset. 2026-09-05 league patch: -0x18 (was 0x120).
        public const int NameWString = UiElement.Text;  // visible row's kid[0]: inline std::wstring "<count>x <name>" — always the generic Text field; keep it derived so it can't drift apart from it.
    }

    /// <summary>Steam 27464856. Resolved the hovered Ange NPC and cleared on moving to UI.</summary>
    public static class MouseOver
    {
        public const int HostFromInGameState = 0x2F0;
        public const int SubFromHost         = 0x3F0; // ✓ → sub object
        public const int EntityFromSub       = 0xA8;  // ✓ → hovered Entity (0 when nothing/UI hovered)
    }

    /// <summary>Steam 27464856. The market can have available orders with an empty reverse vector.</summary>
    public static class CurrencyExchange
    {
        public const int WantedStockVec  = 0x478; // reverse orders, optional
        public const int OfferedStockVec = 0x490; // live tooltip: want amount, have amount, stock in want units
        public const int RatioLabel      = 0x4A8;
        public const int RatioLabelChild = 14;
        // StockEntry (stride 0x10): the ratio is Get/Give (derived, not stored). Last entry {0,0,n} = "< rest".
        public const int EntryStride      = 0x10;
        public const int EntryGet         = 0x0; // u16 — amount received
        public const int EntryGive        = 0x2; // u16 — amount given
        public const int EntryListedCount = 0x8; // i32 — listed stock at this order/bucket
        // The "I Have" quantity the user is selling = the Text of the panel's Nth direct child (the count
        // input). ✓ live 2026-06-29 (Research --exchange-qty --have 1689 → panel.Children[8].Text="1689").
        public const int HaveQtyChildIndex = 8;
        // Pair names + the game's market ratio. ✓ live 2026-12-14 (Research --exchange-texts, zh-TW client):
        // child 7 → child 0 = WANT item name ("高階崇高石"), child 10 → child 0 = HAVE item name ("崇高石").
        // The market ratio is the direct child whose text holds the "<<market_ratio>>" tag, formatted
        // "... {want}：... {have}" — found by that tag, not by index.
        public const int WantNameChildIndex = 7;
        public const int HaveNameChildIndex = 10;
        public const string MarketRatioTag = "<<market_ratio>>";
    }

    /// <summary>The world-anchored "items on the ground" label layer (the <c>ItemsOnGroundLabelElement</c>
    /// in ExileApi terms). Its CHILDREN are the per-item loot tags (one text element per on-ground item);
    /// a tag's first line of <see cref="UiElement.Text"/> IS the item name (the PriceBook key). Located by
    /// the same FLAGS-FINGERPRINT walk-with-backtracking as <see cref="Runeforge"/> (child indices drift
    /// per patch, the Flags "role" bits don't): from GameUi (<c>InGameState+0x300</c>) descend
    /// child{<see cref="ContainerFlagFingerprints"/>[0]} → child[0]{[1]} → child[0]{[2]} = the container.
    /// The visible bit (0x800) is masked on both sides of every compare. Confining the loot-tag scan to
    /// THIS subtree (instead of the whole UI tree) is what stops value chips landing on unrelated UI panels
    /// whose text happens to match a priced item name. Validated live 2026-06-29 (Research <c>--lootstruct</c>
    /// / <c>--lootmap</c>); re-fingerprint per patch if it stops resolving.</summary>
    public static class GroundLabels
    {
        // GameUi → [overlay layer] → [sub-layer] → [labels container]. (visible bit masked before compare.)
        public static readonly uint[] ContainerFlagFingerprints =
            { 0x00542EF3, 0x00402EF3, 0x00502EF1 };
    }

    /// <summary>Ritual tribute-shop reward grid. The reward TILES are item-slot UiElements (same "ItemFrame"
    /// element type as the flask bar): each holds its reward item Entity at <see cref="TileSlotItem"/>. The
    /// grid is found by walking up from a shop-signature text element to the ancestor whose child is a
    /// container of these tiles (see <c>Poe2Live.ReadRitualRewards</c>). Validated live 2026-06-20 (Research
    /// <c>--tooltip-capture</c>): all 5 offered rewards read as full item entities with no hover needed.</summary>
    public static class Ritual
    {
        public const int TileSlotItem = 0x4E0; // ✓ Steam 27491293: visible inventory slots resolve actual hovered items
        public const int AlternateTileSlotItem = 0x4F8; // previous layout; validate RenderItem before use
    }

    /// <summary>Conquerors troop portraits and packed troop table (Steam 27464856, davidgao93 fork).</summary>
    public static class Battlefield
    {
        public const int TroopRow = 0x2D8;
        public const int TroopHolder = 0x2E0;
        public const int TroopStride = 0x136;
        public const int TroopId = 0x000;
        public const int TroopName = 0x01D;
        public const int TroopProperties = 0x02D;
        public const int TroopDescription = 0x0B5;
        public const int TroopTags = 0x0DD;
        public const int TroopResistances = 0x101;
    }

    /// <summary>Atlas map-node UiElement (a subclass with its own vtable; ~1200+ instances live in the
    /// open Atlas). Fields from the 2026-06-07 community dump; structurally confirmed live: biome
    /// (+0x32E) spread 0..12, per-node positions (UiElement.RelativePos), 40×40 size, scale (+0x130) =
    /// the atlas zoom. (+0x300 is a map-TYPE id shared by same-type nodes — NOT unique per node.)
    ///
    /// <para><b>PROJECTION (✓ live, pan + zoom):</b> a node's on-screen position is
    /// <c>screen = (UIscale × zoom) × relPos + offset</c>, where relPos = +0x118 (read live; the game
    /// rewrites it on PAN so pan is free), zoom = +0x130 (read live; ~0.85 max zoom-out → larger zoomed
    /// in), UIscale = winH/1600, offset ≈ factor×½icon ≈ (15,13) @ 1080p/zoom-0.85. NOT a perspective
    /// homography. The overlay derives the WHOLE projection live from the window height + live zoom
    /// (RadarApp.AtlasProjection) — resolution-correct with no calibration. <b>Recovery after a patch:</b> run
    /// <c>POE2Radar.Research --atlas-probe</c> (Atlas map open) — it re-locates the class + canvas,
    /// validates every offset, and prints the derived projection. Only the node-class vtable drifts.
    /// See resources/atlas-research-notes.md "FULLY SOLVED".</para></summary>
    /// <summary>Fields on the WorldAreas row referenced directly by a live Atlas node.</summary>
    public static class AtlasMapRow
    {
        public const int WorldAreaId = 0x00;
        public const int WorldAreaName = 0x08;
    }

    public static class AtlasNode
    {
        public const int WorldArea   = 0x320; // WorldAreas row pointer
        public const int Content     = 0x338; // optional EndgameMapAtlas row pointer
        public const int GridPos     = 0x348; // signed (X,Y), verified against all 584 live graph edges
        public const int State       = 0x357; // low nibble, verified against the Atlas map preview
        public const int Biome       = 0x356;
        public const int MapNodeId   = 0x358; // node index, which can repeat across regions
        public const int Current     = 0x35C; // set on the Atlas node showing the player marker
        public const int ContentVec  = 0x388; // Steam 27464856: pairs of 32-bit stat IDs and values

        /// <summary>Alternate node-DATA model (GameHelper2): <c>*(*(node+0x10)+0x20)</c> → a struct with
        /// biome <c>+0x2CE</c> / status byte <c>+0x2CF</c> (bit0 accessible, bit1 completed) / mapId at
        /// <c>+0x2A0</c> (ptr→ptr→ptr→UTF-16 "MapXxx"). Validated live 2026-06-08 (biome matches the
        /// element's own <see cref="Biome"/> 200/200). POE2Radar reads biome/mapId DIRECTLY off the
        /// element (<see cref="Biome"/>, <see cref="MapNodeId"/> + the +0x300 EndgameMaps row), so this
        /// deeper model is an alternate source, not required.</summary>
        public const int DataStorage = 0x10;   // *(node+0x10) → storage
        public const int DataModel   = 0x20;   // *(storage+0x20) → nodeData
        public const int DataBiome   = 0x2CE;  // u8 within nodeData
        public const int DataStatus  = 0x2BC;  // ✓ live 2026-09-05 — u8 within nodeData: bit0 accessible, bit1 completed, bit2 locked.
                                               // 2026-09-05: was 0x2CF, which now reads a CONSTANT — so every node reported
                                               // Completed=true and `atlasHideCompleted` hid the entire atlas. Re-found by
                                               // --atlas-gridscan's status sweep: {1 x177 accessible, 3 x70 completed, 4 x153 locked}.
        public const int DataMapId   = 0x290;  // ✓ live 2026-09-05 — ptr chain → UTF-16 "MapXxx" (the ROLLED map). 2026-09-05: was 0x2A0.  // ptr chain → UTF-16 "MapXxx"
    }

    /// <summary>Steam 27464856. Validated all 1,007 source/target pairs against the live node grids.</summary>
    public static class AtlasGraph
    {
        public const int ConnectionsVec = 0x5F8;
        public const int StandaloneConnectionsVec = 0x5F0;
        public const int EarlierConnectionsVec = 0x5E8;
        public const int EdgeStride     = 20;
        public const int EdgeSourceOff  = 0x04;  // StdTuple2D<int>
        public const int EdgeTargetOff  = 0x0C;  // StdTuple2D<int>

        /// <summary>Current-location ("player icon") marker: the SINGLE non-node UiElement in the atlas
        /// UI subtree whose <c>+0x300</c> field points at a node-class element. That target node is the map
        /// the player is currently in (✓ live 2026-06-08 — held even while standing in a hideout). The
        /// accessor is structural, not vtable-keyed (the marker's class drifts per patch), so it's found by
        /// "the lone non-node element whose +0x300 ∈ node set". <c>currentNode = *(marker + 0x300)</c>, then
        /// read the node's <see cref="AtlasNode.GridPos"/>. Re-discover with <c>--atlas-marker</c>.</summary>
        public const int CurrentMarkerNodePtr = 0x2E8; // ✓ live 2026-09-05. 2026-09-05: was 0x300.
    }

    /// <summary>The World screen, including the Endgame tab, is a persistent UiRoot child.
    /// Its visibility gates Atlas reads. Validate with <c>--atlas-gates</c> while opening and closing the screen.</summary>
    public static class AtlasPanel
    {
        // Starting guess only: the index moves (23 → 22 → 23 seen in Dec 2026), so Poe2Atlas finds the
        // panel by ExpectedChildCount + the Endgame canvas path instead. Re-check with --atlas-gates.
        public const int UiRootChildIndex = 23;
        public const int ExpectedChildCount = 21; // Steam 1.0, World panel open
        public const int MapViewChildIndex = 0;
        public const int EndgameCanvasChildIndex = 6; // World child path 0.6, hidden on campaign tabs
    }

    /// <summary>World hover tracker (community, 2026-06-07): <c>*(UiRoot+0x7D8)+0x630</c>; hovered entity
    /// at +0x18. Singletons share vtable (image+0x2D707D8). The capture anchor for "what am I pointing at".</summary>
    public static class HoverTracker
    {
        public const int FromUiRoot   = 0x7D8; // *(UiRoot + 0x7D8) → tracker container
        public const int WorldTracker = 0x630; // + 0x630 → world hover tracker
        public const int HoveredEntity = 0x18; // + 0x18 → hovered entity/element
    }

    /// <summary>Animated component — holds the spawned animated object entity (e.g. ExpeditionMarker's
    /// elitemarker.ao / ChestCurrency.ao). ✓ validated live 2026-12-18 in Frigid Bluffs Logbook.</summary>
    public static class Animated
    {
        public const int BaseAnimatedEntity = 0x288; // ✓ → Entity whose EntityDetails.Name is the .ao path
    }

    /// <summary>Classic Expedition (Detonator / Remnants / Markers / Logbooks) HUD and base geometry.
    /// ✓ validated live 2026-12-18 in Frigid Bluffs Logbook (19 explosives).</summary>
    public static class Expedition
    {
        public const int MapInfoUiChildIndex = 6;    // ✓ UiRoot[6] — area info & map mods list
        public const int HudUiChildIndex     = 103;  // ✓ UiRoot[102..103] — HUD container (shifts ±1 with active league UI; scanned dynamically)
        public const float BaseRadiusGrid    = 30f;  // base explosive blast radius in grid cells
        public const float BaseRangeGrid     = 87f;  // base explosive placement range in grid cells
    }
}
