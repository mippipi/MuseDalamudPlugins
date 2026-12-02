using System.Collections.Generic;
using Dalamud.Configuration;

namespace MuseStatusExporter;

/// <summary>
/// On/off switches for every plugin feature, shown as checkboxes in the
/// configuration window. Everything defaults to on, which preserves the
/// behaviour of the versions that had no settings UI.
/// </summary>
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>Settings window language: 0 = Japanese, 1 = English (v1.21.5). Not a feature toggle.</summary>
    public int UiLanguage { get; set; } = 0;

    /// <summary>Master switch: write the per-character status JSON at all.</summary>
    public bool ExportStatus { get; set; } = true;

    /// <summary>Include the currency list in the snapshot.</summary>
    public bool ExportCurrencies { get; set; } = true;

    /// <summary>Include the inventory containers in the snapshot.</summary>
    public bool ExportInventory { get; set; } = true;

    /// <summary>Include retainer state in the snapshot.</summary>
    public bool ExportRetainers { get; set; } = true;

    /// <summary>Capture the Grand Company supply list from its windows.</summary>
    public bool CaptureGcSupply { get; set; } = true;

    /// <summary>Record visits to the player's own houses.</summary>
    public bool RecordHousingVisits { get; set; } = true;

    /// <summary>Record /tell messages (incoming and outgoing) to the chat file.</summary>
    public bool RecordTells { get; set; } = true;

    /// <summary>Record party and cross-world party chat to the chat file.</summary>
    public bool RecordPartyChat { get; set; } = true;

    /// <summary>Apply plugin configuration files sent by Muse (config-inbox).</summary>
    public bool ConfigDownlink { get; set; } = true;

    /// <summary>While FFXIVMinion is attached to this client and the player is inside an instanced duty (e.g. a Kitanoi Dungeon Framework run), hold Wrath Combo's auto-rotation off through Wrath's IPC lease — the mechanism Questionable uses (v1.31.0). The user's own Wrath settings are never modified; releasing the lease when the duty ends restores them.</summary>
    public bool StopWrathAutoRotationDuringMinionDuty { get; set; } = true;

    /// <summary>Keep the Halone Earring equipped while leveling a battle job.</summary>
    public bool AutoEquipHaloneEarring { get; set; } = true;

    /// <summary>Use a Thavnairian Onion from the bags when the buddy's EXP bar is full and its rank cap can be raised (rank 10-19, buddy summoned in the field).</summary>
    public bool AutoUseThavnairianOnion { get; set; } = false;

    /// <summary>Include main scenario quest progress in the snapshot.</summary>
    public bool ExportMainScenario { get; set; } = true;

    /// <summary>Include shared FATE progress (per-zone rank and completed-FATE counts) in the snapshot.</summary>
    public bool ExportFateProgress { get; set; } = true;

    /// <summary>Include class, job and role quest completion (and crafter/gatherer deliveries) in the snapshot.</summary>
    public bool ExportQuestProgress { get; set; } = true;

    /// <summary>Include the adventurer squadron's mission and training state (active expedition/training and their completion times) in the snapshot.</summary>
    public bool ExportSquadron { get; set; } = true;

    /// <summary>Include chocobo companion (buddy) rank and EXP in the snapshot.</summary>
    public bool ExportBuddy { get; set; } = true;

    /// <summary>Include the weekly limited-tomestone progress in the snapshot.</summary>
    public bool ExportWeeklyTomestone { get; set; } = true;

    /// <summary>Include the daily duty-roulette completion state in the snapshot.</summary>
    public bool ExportRouletteCompletion { get; set; } = true;

    /// <summary>Record per-character play sessions and daily play time.</summary>
    public bool RecordPlayTime { get; set; } = true;

    /// <summary>Record the Grand Company supply agent's state in the snapshot (experimental).</summary>
    public bool ProbeGcAgent { get; set; } = true;

    /// <summary>Capture a summoned retainer's market-board listings into the snapshot.</summary>
    public bool ExportRetainerMarket { get; set; } = true;

    /// <summary>Print in-game chat notifications (venture completion, buddy level-up ready, new GC list).</summary>
    public bool InGameAlerts { get; set; } = true;

    /// <summary>Print a one-time summary (GC supply shortage, next venture completion, weekly tomestone) to the chat log on login.</summary>
    public bool LoginSummary { get; set; } = true;

    /// <summary>Show each known house's days since last entry and demolition date on login, with a warning when demolition is near.</summary>
    public bool HousingDeadlineNotice { get; set; } = true;

    /// <summary>Learn each known house's ownership (owner / FC) when its placard is viewed, so only the owner's or an FC member's entry advances the last entry (v1.16.0).</summary>
    public bool LearnHousingOwnership { get; set; } = true;

    /// <summary>Record the logged-in character's Free Company (id, name, tag) in the snapshot (v1.16.0).</summary>
    public bool ExportFreeCompany { get; set; } = true;

    /// <summary>Print a chat notice when a qualified entry updates a known house's last entry and demolition date (v1.17.0).</summary>
    public bool HousingEntryNotice { get; set; } = true;

    /// <summary>Warn in chat and in the login summary when an equipped item's durability is low (v1.18.0).</summary>
    public bool DurabilityWarning { get; set; } = true;

    /// <summary>Include other characters' completed retainer ventures in the login summary (v1.18.0).</summary>
    public bool CrossCharacterSummary { get; set; } = true;

    /// <summary>Include Occult Crescent progress (knowledge level, phantom job levels/EXP, crescent currencies) in the snapshot (v1.20.0).</summary>
    public bool ExportOccultCrescent { get; set; } = true;

    /// <summary>Include folklore tome unlock state (every book across Miner, Botanist and Fisher, with its unlocked flag) in the snapshot (v1.26.0).</summary>
    public bool ExportFolklore { get; set; } = true;

    /// <summary>Include crafter/gatherer scrip balances (white, purple and orange scrips, plus Skybuilders' scrips) in the snapshot (v1.27.0). Scrips are not part of the Currencies list: they are not stored as currency-container pseudo items, so they are read individually.</summary>
    public bool ExportScrips { get; set; } = true;

    /// <summary>Include the current location (area name, and the content name while inside a duty) in the snapshot (v1.27.0).</summary>
    public bool ExportLocation { get; set; } = true;

    /// <summary>Include master recipe book (secret recipe book) unlock state for every book in the snapshot (v1.27.0).</summary>
    public bool ExportMasterBooks { get; set; } = true;

    /// <summary>Include Trust member levels and EXP in the snapshot (v1.27.0). Read from the Trust window's agent data, so it is only available after that data has been loaded (e.g. after opening the Trust window once).</summary>
    public bool ExportTrust { get; set; } = true;

    /// <summary>Include Beastmaster progress (which beasts/pets have been unlocked) in the snapshot (v1.27.0).</summary>
    public bool ExportBeastmaster { get; set; } = true;

    /// <summary>Record the lottery state of unowned plots (purchase type, entry/results phase, phase end, entry count) whenever their placard is viewed, and include the observations in the snapshot (v1.28.0, PaissaHouse-style placard sale-info hook).</summary>
    public bool ExportHousingLottery { get; set; } = true;

    /// <summary>Latest placard sale-info observation per plot, captured by the housing lottery hook (v1.28.0). Persisted here so an entry seen during the entry period survives restarts until a newer view of the same placard replaces it.</summary>
    public List<HousingLotteryObservation> HousingLotteryObservations { get; set; } = [];

    /// <summary>Diagnostic: whenever the Contents Info detail window (ContentsInfoDetail) is shown, record its AtkValues and visible texts (v1.29.0). The goal is to locate the player's own housing lottery entry (plot, entry number, purpose) in that window's values, the same way the Grand Company supply list is read from it. The latest dump per character is kept in <see cref="ContentsInfoDetailDumps"/> and included in the snapshot.</summary>
    public bool DumpContentsInfoDetail { get; set; } = true;

    /// <summary>Latest Contents Info detail dump per character (v1.29.0, diagnostic). Persisted so a dump captured while the detail window was open survives restarts until a different detail replaces it.</summary>
    public List<ContentsInfoDetailDump> ContentsInfoDetailDumps { get; set; } = [];

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}

/// <summary>
/// One placard sale-info observation for an unowned plot (v1.28.0).
/// Ward and Plot are stored 0-based, exactly as the game reports them.
/// RawHex keeps the whole 48-byte sale-info block: the block has
/// unmapped fields that may hold the player's own entry number and
/// the winning number, to be identified against real-machine captures.
/// </summary>
public sealed class HousingLotteryObservation
{
    public string Character { get; set; } = string.Empty;
    public string World { get; set; } = string.Empty;
    public uint WorldId { get; set; }
    public int TerritoryTypeId { get; set; }
    public int Ward { get; set; }
    public int Plot { get; set; }
    public int PurchaseType { get; set; }
    public int TenantType { get; set; }
    public int Availability { get; set; }
    public uint PhaseEndsAtUnix { get; set; }
    public uint EntryCount { get; set; }
    public string RawHex { get; set; } = string.Empty;
    public string ObservedAt { get; set; } = string.Empty;
}

/// <summary>
/// One diagnostic dump of the Contents Info detail window
/// (ContentsInfoDetail) for a character (v1.29.0). Values uses the
/// same "index:Type:value" format as the Grand Company capture debug
/// data (zero / empty values skipped); Texts holds the window's
/// visible text-node strings. Signature dedupes unchanged details.
/// </summary>
public sealed class ContentsInfoDetailDump
{
    public string Addon { get; set; } = string.Empty;
    public string ScanNote { get; set; } = string.Empty;
    public List<ContentsInfoAddonProbe> Probes { get; set; } = [];
    public string Character { get; set; } = string.Empty;
    public string World { get; set; } = string.Empty;
    public string CapturedAt { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public int ValueCount { get; set; }
    public List<string> Values { get; set; } = [];
    public List<string> Texts { get; set; } = [];
}

/// <summary>
/// Raw probe of one addon (v1.29.4): its non-default AtkValues read
/// directly from the addon's value array ("index:Type:value", Type is
/// the AtkValueType name), its total value count, and the texts found
/// by the node-tree walk.
/// </summary>
public sealed class ContentsInfoAddonProbe
{
    public string Name { get; set; } = string.Empty;
    public int ValueCount { get; set; }
    public List<string> Values { get; set; } = [];
    public List<string> Texts { get; set; } = [];
}
