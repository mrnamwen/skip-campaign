namespace LocalExile.Mods.SkipCampaign;

/// <summary>
/// Shared protocol constants, option keys, UI paths, and verified PoE 3.29 / LocalExile defaults
/// for the <c>skip-campaign</c> dual-side mod.
/// </summary>
public static class SkipCampaignProtocol
{
    /// <summary>Canonical lowercase dual-side mod identifier matching <c>mod.json</c>.</summary>
    public const string ModId = "skip-campaign";

    /// <summary>LECE channel name used for server-to-client arrival notices and configuration sync.</summary>
    public const string ChannelName = "skip-campaign";

    /// <summary>Message type name for <see cref="SkipCampaignAppliedNotice"/>.</summary>
    public const string AppliedNoticeMessageType = nameof(SkipCampaignAppliedNotice);

    /// <summary>Message type name for <see cref="SkipCampaignConfigSync"/>.</summary>
    public const string ConfigSyncMessageType = nameof(SkipCampaignConfigSync);

    /// <summary>Structured <c>CreateCharacter.S78</c> option key (<c>{BaseState}|nm:skip_campaign=1</c>).</summary>
    public const string OptionKey = "skip_campaign";

    /// <summary>Option value indicating the player opted in to skip the campaign.</summary>
    public const string OptionEnabledValue = "1";

    /// <summary>Display caption rendered on both <c>LeagueCardModes</c> and <c>CreateCharacterBar</c> checkboxes.</summary>
    public const string CheckboxCaption = "Skip Campaign";

    /// <summary>Virtual path for the <c>ScreenSlot.CreateCharacterBar</c> mirror checkbox layout.</summary>
    public const string CreateCharacterBarUiPath = "Metadata/UI/Mods/skip-campaign/CreateCharacterSkipBar.ui";

    /// <summary>Slot attachment identifier inside <c>ScreenSlot.CreateCharacterBar</c>.</summary>
    public const string CreateCharacterBarSlotId = "skip_campaign_bar";

    /// <summary>CheckBox control identifier inside <see cref="CreateCharacterBarUiPath"/>.</summary>
    public const string CreateCharacterCheckBoxId = "skip_campaign_checkbox";

    /// <summary>Primary destination summary label control identifier inside <see cref="CreateCharacterBarUiPath"/>.</summary>
    public const string CreateCharacterStatusLabelId = "skip_campaign_status";

    /// <summary>Secondary scope / no-equipment warning label control identifier inside <see cref="CreateCharacterBarUiPath"/>.</summary>
    public const string CreateCharacterWarningLabelId = "skip_campaign_warning";

    /// <summary>Persisted character-data key recording a versioned pending-grant snapshot awaiting first in-game login.</summary>
    public const string PendingCharacterDataKey = "skip-campaign:pending";

    /// <summary>Persisted character-data key recording atomic per-character starting-gold deposit receipt.</summary>
    public const string GoldReceiptCharacterDataKey = "skip-campaign:gold-granted";

    /// <summary>Persisted character-data key recording destination travel pending completion/retry.</summary>
    public const string PendingTravelCharacterDataKey = "skip-campaign:pending-travel";

    /// <summary>Persisted character-data key recording one-time skip-campaign finalization.</summary>
    public const string FinalizedCharacterDataKey = "skip-campaign:applied";

    /// <summary>Current JSON schema version for persisted <see cref="PendingCharacterDataKey"/> records.</summary>
    public const int PendingRecordSchemaVersion = 1;

    /// <summary>Default starting town <c>WorldAreas</c> Id (Karui Shores).</summary>
    public const string DefaultStartingAreaId = "2_11_endgame_town";

    /// <summary>Default starting level for skipped characters.</summary>
    public const int DefaultStartingLevel = 68;

    /// <summary>Default minimum character level counted as league campaign completion.</summary>
    public const int DefaultCompletionMinLevel = 68;

    /// <summary>Default starting gold credited to the league stash on first login.</summary>
    public const long DefaultStartingGold = 50_000;

    /// <summary>Default minimum passive refund points granted on first login.</summary>
    public const ushort DefaultRefundPoints = 20;

    /// <summary>Account-wide league quest flag (<c>Quests.League.LillyHideoutUnlocked</c>) unlocking Lilly Roth in hideouts.</summary>
    public const int LillyHideoutLeagueQuestFlag = 1163;

    /// <summary>
    /// Core PoE 3.29 / LocalExile campaign completion quest flags applied on first login:
    /// Act 1–10 boss/town gate completions, Act 5 &amp; Act 10 Kitava resistance penalties (<c>-60%</c> total),
    /// <c>EndGameAvailable</c>, all 4 major + 8 minor Pantheon god unlocks, Lilly Roth's Act 6 gem shop/hideout unlocks,
    /// and tutorial suppression. Transient session flags such as <c>CanChangePantheon</c> are intentionally omitted,
    /// and Bandit choice flags (<c>a2q1/a2q2/a2q3/a2q7</c>) remain unset so the player can still choose.
    /// </summary>
    public static IReadOnlyList<string> DefaultKitavaPenaltyQuestFlags { get; } =
    [
        // Act boss / town progression gates & Kitava resistance penalties
        "a1q1-KilledHillock",
        "a1q3-KilledSeaWitch",
        "FinishedVaalOversoulQuest",
        "a3q10-KilledDominus",
        "a5q1-KilledBoss",
        "a5q4-KilledBoss",
        "a5q6-CompletedBoss",
        "SinOnKitavaDefeat",
        "a9q1-KilledBoss",
        "EndGameAvailable",
        "CompletedAllTutorials",

        // Major Pantheon gods (Brine King, Arakaali, Solaris & Lunaris)
        "a6q1-KilledBoss",
        "a7q4-KilledBoss",
        "a8q23-KilledBosses",

        // Minor Pantheon gods (Tukohama, Ryslatha, Abberath, Ralakesh, Gruthkul, Yugul, Garukhan, Shakari)
        "a6q3-KilledBoss",
        "a6q6-KilledBoss",
        "a6q7-KilledBoss",
        "a7q1-KilledBoss",
        "a7q9-KilledBoss",
        "a8q4-KilledBoss",
        "a9q2-KilledBoss",
        "a9q5-KilledBoss",

        // Lilly Roth Act 6 Fallen from Grace completion & gem shop / hideout unlock
        "a6q4-AreaCleared",
        "a6q4-Congratulated",
        "UnlockedLillyGemShop",
    ];

    /// <summary>
    /// Verified Acts 1–10 campaign Book of Skill quest flags from <c>QuestStaticRewards</c> (+23 passive points total).
    /// Bandit choice flags (<c>a2q1/a2q2/a2q3/a2q7</c>) are intentionally left unset so the player can still choose.
    /// </summary>
    public static IReadOnlyList<string> DefaultCampaignPassiveBookQuestFlags { get; } =
    [
        "a1q6-UsedRewardBook",
        "a1q7-UsedRewardBook",
        "a1q9-UsedRewardBook",
        "a2q5-UsedRewardBook",
        "a3q9-UsedRewardBook",
        "a3q11-UsedRewardBook",
        "a4q6-UsedRewardBook",
        "a5q3-UsedRewardBook",
        "a5q7-UsedRewardBook",
        "a6q3-UsedRewardBook",
        "a6q6-UsedRewardBook",
        "a6q7-UsedRewardBook",
        "a7q1-UsedRewardBook",
        "a7q6-UsedRewardBook",
        "a7q9-UsedRewardBook",
        "a8q4-UsedRewardBook",
        "a8q6-UsedRewardBook",
        "a8q7-UsedRewardBook",
        "a9q2-UsedRewardBook",
        "a9q5-UsedRewardBook",
        "a10q6-UsedRewardBook",
        "a10q3-UsedRewardBook",
    ];

    /// <summary>
    /// Verified Acts 1–10 refund-only Book of Regrets quest flags (<c>QuestStaticRewards</c>: +2 refund points each,
    /// 0 passive points). Combined with the 6 hybrid passive/refund books in
    /// <see cref="DefaultCampaignPassiveBookQuestFlags"/>, all 10 campaign refund books are resolved cleanly.
    /// </summary>
    public static IReadOnlyList<string> DefaultCampaignRefundBookQuestFlags { get; } =
    [
        "a1q8-UsedRewardBook",
        "a6q4-UsedRewardBook",
        "a9q4-UsedRewardBook",
        "a10q4-UsedRewardBook",
    ];

    /// <summary>
    /// Post-campaign Acts 1–10 town and field waypoints, Karui Shores (<c>2_11_endgame_town</c>), and Aspirants' Plaza
    /// (<c>Labyrinth_Airlock</c>) granted on first login. Pre-destruction Act 5 areas (<c>1_5_3</c>, <c>1_5_4</c>) are excluded.
    /// </summary>
    public static IReadOnlyList<string> DefaultCampaignWaypoints { get; } =
    [
        // Act 1
        "1_1_town",
        "1_1_2",
        "1_1_4_1",
        "1_1_5",
        "1_1_6",
        "1_1_7_1",
        "1_1_8",
        "1_1_9",
        "1_1_11_1",

        // Act 2
        "1_2_town",
        "1_2_1",
        "1_2_3",
        "1_2_4",
        "1_2_5_1",
        "1_2_6_1",
        "1_2_7",
        "1_2_8",
        "1_2_9",
        "1_2_12",
        "1_2_14_2",

        // Act 3 + Aspirants' Plaza
        "1_3_town",
        "1_3_1",
        "1_3_3_1",
        "1_3_5",
        "1_3_7",
        "1_3_8_1",
        "1_3_8_2",
        "1_3_9",
        "1_3_10_1",
        "1_3_13",
        "1_3_14_1",
        "1_3_15",
        "1_3_17_1",
        "1_3_18_1",
        "Labyrinth_Airlock",

        // Act 4
        "1_4_town",
        "1_4_1",
        "1_4_3_3",
        "1_4_4_3",
        "1_4_5_2",
        "1_4_6_3",

        // Act 5 (post-Innocence layout: excludes pre-destruction 1_5_3 / 1_5_4)
        "1_5_town",
        "1_5_1",
        "1_5_3b",
        "1_5_5",
        "1_5_7",
        "1_5_8",

        // Act 6
        "2_6_town",
        "2_6_2",
        "2_6_6",
        "2_6_7_1",
        "2_6_8",
        "2_6_9",
        "2_6_10",
        "2_6_12",
        "2_6_14",
        "2_6_15",

        // Act 7
        "2_7_town",
        "2_7_2",
        "2_7_4",
        "2_7_5_1",
        "2_7_6",
        "2_7_7",
        "2_7_8",
        "2_7_10",
        "2_7_11",

        // Act 8
        "2_8_town",
        "2_8_1",
        "2_8_2_2",
        "2_8_5",
        "2_8_6",
        "2_8_7_1_",
        "2_8_9",
        "2_8_10",
        "2_8_11",
        "2_8_12_1",

        // Act 9
        "2_9_town",
        "2_9_1",
        "2_9_3",
        "2_9_5",
        "2_9_7",
        "2_9_8",

        // Act 10
        "2_10_town",
        "2_10_2",
        "2_10_4",
        "2_10_7",
        "2_10_8",

        // Epilogue
        "2_11_endgame_town",
    ];

    /// <summary>
    /// Default campaign Labyrinth ascendancy tiers (<c>AscendancyRules.AwardKeys</c>) awarded when
    /// <see cref="SkipCampaignSettings.GrantAscendancyTrials"/> is enabled.
    /// </summary>
    public static IReadOnlyList<string> DefaultAscendancyAwardKeys { get; } =
    [
        "normal",
        "cruel",
        "merciless",
    ];

    /// <summary>
    /// The Trials of Ascendancy the Normal, Cruel and Merciless Labyrinths require (<c>LabyrinthTrials.dat</c> quest flags;
    /// LocalExile's <c>LabyrinthTrials.Trials</c> of tiers 1 to 3), set when
    /// <see cref="SkipCampaignSettings.GrantAscendancyTrials"/> is enabled.
    /// </summary>
    public static IReadOnlyList<string> DefaultLabyrinthTrialQuestFlags { get; } =
    [
        "NormalLabyrinthCompletedPrison",
        "NormalLabyrinthCompletedSins",
        "NormalLabyrinthCompletedCrypt",
        "NormalLabyrinthCompletedCrematorium",
        "NormalLabyrinthCompletedHedgeMaze",
        "NormalLabyrinthCompletedCatacombs",
        "CruelLabyrinthCompletedPrison",
        "CruelLabyrinthCompletedSins",
        "CruelLabyrinthCompletedCrypt",
        "MercilessLabyrinthCompletedBathHouse",
        "MercilessLabyrinthCompletedTunnel",
        "MercilessLabyrinthCompletedOssuary",
    ];

    /// <summary>
    /// Base Labyrinth quest-tracker flags set alongside the per-tier <c>LabyrinthComplete*</c> flags so
    /// the quest tracker and Aspirants' Plaza admission checks match the granted ascendancy points.
    /// </summary>
    public static IReadOnlyList<string> DefaultLabyrinthTrackerQuestFlags { get; } =
    [
        "LabyrinthAccess",
        "LabyrinthKilledIzaro",
    ];

    /// <summary>
    /// Account-wide league quest flags (<c>LabyrinthTrials.__col1</c> for Normal, Cruel, and Merciless trials)
    /// synchronized when <see cref="SkipCampaignSettings.GrantAscendancyTrials"/> is enabled.
    /// </summary>
    public static IReadOnlyList<int> DefaultLabyrinthTrialLeagueQuestFlags { get; } =
    [
        263, 264, 265, 266, 267, 268,
        269, 270, 271,
        272, 273, 274,
    ];

    /// <summary>Maps an <c>AscendancyRules.AwardKeys</c> entry to its corresponding <c>Labyrinths</c> completion quest flag.</summary>
    public static string? LabyrinthCompletionFlagForAwardKey(string? awardKey)
    {
        if (string.IsNullOrWhiteSpace(awardKey))
        {
            return null;
        }

        return awardKey.Trim().ToLowerInvariant() switch
        {
            "normal" => "LabyrinthComplete1",
            "cruel" => "LabyrinthComplete2",
            "merciless" => "LabyrinthComplete3",
            "eternal" => "LabyrinthCompleteMaps",
            _ => null,
        };
    }

    /// <summary>Formats a <c>WorldAreas.Id</c> into a player-facing area name for known towns and hubs.</summary>
    public static string FormatAreaDisplayName(string? areaId)
    {
        if (string.IsNullOrWhiteSpace(areaId))
        {
            return "Karui Shores";
        }

        string trimmed = areaId.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "2_11_endgame_town" => "Karui Shores",
            "2_11_town" => "Oriath",
            "1_1_town" => "Lioneye's Watch (Act 1)",
            "1_2_town" => "The Forest Encampment",
            "1_3_town" => "The Sarn Encampment (Act 3)",
            "1_4_town" => "Highgate (Act 4)",
            "1_5_town" => "Overseer's Tower",
            "2_6_town" => "Lioneye's Watch (Act 6)",
            "2_7_town" => "The Bridge Encampment",
            "2_8_town" => "The Sarn Encampment (Act 8)",
            "2_9_town" => "Highgate (Act 9)",
            "2_10_town" => "Oriath Docks",
            "labyrinth_airlock" => "Aspirants' Plaza",
            _ => trimmed,
        };
    }

    /// <summary>Returns <c>true</c> when <paramref name="options"/> enables <see cref="OptionKey"/>.</summary>
    public static bool IsOptInEnabled(IReadOnlyDictionary<string, string>? options)
    {
        if (options is null)
        {
            return false;
        }

        if (!options.TryGetValue(OptionKey, out string? raw) || string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        return string.Equals(trimmed, OptionEnabledValue, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Configurable server settings governing opt-in campaign skipping, league completion eligibility,
/// starting town/level, quest flags, campaign passive/refund books, waypoints, refund points, ascendancy trials, and starting gold.
/// </summary>
public sealed record SkipCampaignSettings
{
    /// <summary>Master switch enabling or disabling campaign skip on character creation and <c>/skipcampaign apply</c>.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// When <c>true</c>, requires at least one living character on the same account in the exact same league
    /// (respecting SSF and Hardcore death isolation) at or above <see cref="CompletionMinLevel"/> or in endgame
    /// (Karui Shores or <c>MapWorlds*</c> endgame maps).
    /// </summary>
    public bool RequireLeagueCompletion { get; init; } = false;

    /// <summary>Target <c>WorldAreas</c> town Id assigned before first area entry (default <c>2_11_endgame_town</c>).</summary>
    public string StartingAreaId { get; init; } = SkipCampaignProtocol.DefaultStartingAreaId;

    /// <summary>Starting character level (<c>1..100</c>) assigned before <c>S-&gt;C 0x15 / 0x13</c> (default <c>68</c>).</summary>
    public int StartingLevel { get; init; } = SkipCampaignProtocol.DefaultStartingLevel;

    /// <summary>Whether to grant Acts 1–10 campaign Book of Skill and Book of Regrets quest flags (+23 passive points; default <c>true</c>).</summary>
    public bool GrantCampaignPassiveBooks { get; init; } = true;

    /// <summary>Whether to award the Normal/Cruel/Merciless Labyrinth ascendancy points, trials, and quest tracker flags on first arrival (default <c>true</c>).</summary>
    public bool GrantAscendancyTrials { get; init; } = true;

    /// <summary>Starting gold credited to the player's league stash on first arrival (default <c>50000</c>).</summary>
    public long StartingGold { get; init; } = SkipCampaignProtocol.DefaultStartingGold;

    /// <summary>Minimum passive refund points ensured on first arrival (default <c>20</c>).</summary>
    public ushort RefundPoints { get; init; } = SkipCampaignProtocol.DefaultRefundPoints;

    /// <summary>Minimum level of an existing living league character that satisfies <see cref="RequireLeagueCompletion"/>.</summary>
    public int CompletionMinLevel { get; init; } = SkipCampaignProtocol.DefaultCompletionMinLevel;

    /// <summary>Core campaign, Kitava penalty, Pantheon god, and Lilly Roth quest flags applied on first arrival.</summary>
    public IReadOnlyList<string> KitavaPenaltyQuestFlags { get; init; } = SkipCampaignProtocol.DefaultKitavaPenaltyQuestFlags;

    /// <summary>Acts 1–10 Book of Skill quest flags applied when <see cref="GrantCampaignPassiveBooks"/> is <c>true</c>.</summary>
    public IReadOnlyList<string> CampaignPassiveBookQuestFlags { get; init; } = SkipCampaignProtocol.DefaultCampaignPassiveBookQuestFlags;

    /// <summary>Acts 1–10 refund-only Book of Regrets quest flags applied when <see cref="GrantCampaignPassiveBooks"/> is <c>true</c>.</summary>
    public IReadOnlyList<string> CampaignRefundBookQuestFlags { get; init; } = SkipCampaignProtocol.DefaultCampaignRefundBookQuestFlags;

    /// <summary>Acts 1–10 town &amp; field waypoints, Karui Shores, and Aspirants' Plaza waypoints granted on first arrival.</summary>
    public IReadOnlyList<string> CampaignWaypoints { get; init; } = SkipCampaignProtocol.DefaultCampaignWaypoints;

    /// <summary>Labyrinth ascendancy award keys granted when <see cref="GrantAscendancyTrials"/> is <c>true</c>.</summary>
    public IReadOnlyList<string> AscendancyAwardKeys { get; init; } = SkipCampaignProtocol.DefaultAscendancyAwardKeys;

    /// <summary>Trials of Ascendancy quest flags applied when <see cref="GrantAscendancyTrials"/> is <c>true</c>.</summary>
    public IReadOnlyList<string> LabyrinthTrialQuestFlags { get; init; } = SkipCampaignProtocol.DefaultLabyrinthTrialQuestFlags;

    /// <summary>Default out-of-the-box configuration.</summary>
    public static SkipCampaignSettings Default { get; } = new();
}

/// <summary>
/// Server-to-client configuration snapshot sent via LECE <c>HostRuleset 0xA0</c> after handshake so
/// the character creation bar and league-card tooltip display the server's actual configured destination and level.
/// </summary>
public sealed record SkipCampaignConfigSync(
    bool Enabled,
    string StartingAreaId,
    string StartingAreaName,
    int StartingLevel,
    bool RequireLeagueCompletion);

/// <summary>
/// Server-to-client notification sent via LECE <c>HostRuleset 0xA0</c> on first in-game arrival after
/// campaign skip progression has been applied, triggering a HUD toast via <c>IToastService</c>.
/// </summary>
public sealed record SkipCampaignAppliedNotice(
    string CharacterName,
    string League,
    string StartingAreaId,
    int StartingLevel,
    int WaypointsGranted,
    int QuestFlagsApplied,
    ushort RefundPoints,
    int AscendancyPointsEarned,
    long GoldGranted,
    uint TotalGold,
    string? StartingAreaName = null,
    string? CharacterId = null);
