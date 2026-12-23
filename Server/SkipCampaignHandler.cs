using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LocalExile.Mods.SkipCampaign;

/// <summary>
/// Gateway-independent projection of LocalExile <c>CharacterCreatedContext</c> passed into
/// <see cref="SkipCampaignHandler.OnCharacterCreated"/>.
/// </summary>
public sealed record SkipCampaignCharacterCreatedInput(
    string Account,
    Guid CharacterId,
    string CharacterName,
    string League,
    bool Hardcore,
    bool Ssf,
    IReadOnlyDictionary<string, string> CreationOptions);

/// <summary>
/// Result of evaluating a brand-new character against <see cref="SkipCampaignHandler"/> before
/// Auth sends <c>S-&gt;C 0x15 / 0x13</c> and assigns the first area.
/// </summary>
public sealed record SkipCampaignCharacterCreatedEffect(
    bool Applied,
    string? StartingAreaId = null,
    int? StartingLevel = null,
    bool SuppressStartKit = false,
    string? DenialReason = null);

/// <summary>
/// Gateway-independent projection of LocalExile <c>CharacterSaves.LeagueCharacterInfo</c> used to verify
/// prior league completion while enforcing exact league, SSF, and Hardcore-death isolation.
/// </summary>
public sealed record SkipCampaignLeagueCharacterSnapshot(
    Guid Id,
    string Name,
    int Level,
    string League,
    string AreaId,
    string? LastTown,
    bool HardcoreDead = false,
    bool PermanentlyDead = false);

/// <summary>
/// Abstraction over LocalExile's <c>CharacterSaves.GetLeagueCharacters(account, league, includeDead)</c>.
/// </summary>
public interface ISkipCampaignEligibilitySource
{
    /// <summary>
    /// Lists characters owned by <paramref name="account"/> in exact <paramref name="league"/>,
    /// excluding dead Hardcore characters when <paramref name="includeDead"/> is <c>false</c>.
    /// </summary>
    IReadOnlyList<SkipCampaignLeagueCharacterSnapshot> GetLeagueCharacters(
        string account,
        string league,
        bool includeDead = false);
}

/// <summary>
/// Abstraction over LocalExile's <c>IPlayerWorld</c> progression facades so
/// <see cref="SkipCampaignHandler"/> can be tested deterministically without a live Gateway.
/// </summary>
public interface ISkipCampaignPlayerWorld
{
    Guid CharacterId { get; }
    string CharacterName { get; }
    string Account { get; }
    string League { get; }
    string CurrentAreaId { get; }
    int Level { get; }
    int AscendancyPointsEarned { get; }

    bool IsTown(string areaId);
    bool CanApplyProgression(out string? refusalReason);
    bool CanTravelTo(string areaId, out string? refusalReason);
    Task<bool> SetLevelAsync(int level, string? reason = null, CancellationToken cancellationToken = default);
    Task<int> GrantCampaignFlagsAsync(IEnumerable<string> flags, bool reconcileImportedPoints, CancellationToken cancellationToken = default);
    Task SetLeagueQuestFlagsAsync(IEnumerable<int> flags, CancellationToken cancellationToken = default);
    Task<int> GrantWaypointsAsync(IEnumerable<string> areaIds, string? reason = null, CancellationToken cancellationToken = default);
    Task<int> AwardAscendancyAsync(IEnumerable<string> awardKeys, CancellationToken cancellationToken = default);
    bool TrySavePending(string encoded);
    Task<SkipCampaignCommit?> CommitGrantAsync(string expectedPending, SkipCampaignSettings settings, string? pendingTravel);
    Task<bool> TravelToAsync(string areaId, string reason, CancellationToken cancellationToken = default);
    string? GetCharacterData(string key);
    bool RemoveCharacterData(string key);
}

public sealed record SkipCampaignCommit(long GoldGranted, uint TotalGold, ushort RefundPoints);

/// <summary>
/// Pending one-time post-entry grant queued during <c>GameEvents.CharacterCreated</c> and consumed on first login.
/// </summary>
public sealed record SkipCampaignPendingGrant(
    Guid CharacterId,
    string CharacterName,
    string Account,
    string League,
    string StartingAreaId,
    int StartingLevel,
    SkipCampaignSettings SettingsSnapshot,
    DateTimeOffset CreatedUtc);

/// <summary>
/// Result of running <see cref="SkipCampaignHandler.OnFirstEnterAsync"/> or <see cref="SkipCampaignHandler.ApplyDirectAsync"/>.
/// </summary>
public sealed record SkipCampaignFirstEnterResult(
    bool Applied,
    bool AlreadyFinalized,
    SkipCampaignAppliedNotice? Notice = null,
    string? DenialReason = null,
    string? TravelFailure = null,
    bool TravelInitiated = false,
    bool TravelRetried = false,
    string? TravelTargetAreaId = null);

/// <summary>
/// Core domain handler implementing opt-in Skip Campaign eligibility checks, <c>CharacterCreated</c>
/// starting-state overrides, versioned durable pending-grant snapshots, and staged idempotent
/// progression / atomic gold / retryable travel execution.
/// </summary>
public sealed class SkipCampaignHandler
{
    private sealed record DeniedEntry(string Reason, DateTimeOffset CreatedUtc);

    private const int CachePruneThreshold = 256;
    private static readonly TimeSpan CacheEntryTtl = TimeSpan.FromHours(24);

    private readonly ISkipCampaignEligibilitySource _eligibilitySource;
    private readonly Func<SkipCampaignPendingGrant, bool>? _persistPending;
    private readonly Func<string, string>? _resolveAreaDisplayName;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<Guid, DeniedEntry> _deniedById = new();
    private readonly ConcurrentDictionary<Guid, byte> _inProgress = new();

    public SkipCampaignSettings Settings { get; }

    public SkipCampaignHandler(
        SkipCampaignSettings settings,
        ISkipCampaignEligibilitySource eligibilitySource,
        Action<string>? log = null,
        Func<SkipCampaignPendingGrant, bool>? persistPending = null,
        Func<string, string>? resolveAreaDisplayName = null)
    {
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _eligibilitySource = eligibilitySource ?? throw new ArgumentNullException(nameof(eligibilitySource));
        _log = log;
        _persistPending = persistPending;
        _resolveAreaDisplayName = resolveAreaDisplayName;
    }

    /// <summary>Why a character that opted in was denied, once: for its first in-game arrival.</summary>
    public string? TakeDenial(Guid characterId) =>
        _deniedById.TryRemove(characterId, out DeniedEntry? entry) ? entry.Reason : null;

    /// <summary>
    /// Evaluates <c>GameEvents.CharacterCreated</c> options and league eligibility. When approved,
    /// records a versioned pending one-time post-entry grant snapshot via <c>persistPending</c>
    /// and returns <c>StartingAreaId</c>, <c>StartingLevel</c>, and <c>SuppressStartKit = true</c>.
    /// </summary>
    public SkipCampaignCharacterCreatedEffect OnCharacterCreated(SkipCampaignCharacterCreatedInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!SkipCampaignProtocol.IsOptInEnabled(input.CreationOptions))
        {
            return new SkipCampaignCharacterCreatedEffect(Applied: false);
        }

        if (!ValidIdentity(input.CharacterId, input.CharacterName, input.Account, input.League))
            return Deny(input, SkipCampaignLang.T("Character identity is unavailable.", "角色身份不可用。"));

        if (!Settings.Enabled)
        {
            return Deny(input, SkipCampaignLang.T("Skip Campaign is disabled.", "跳过剧情已禁用。"));
        }

        if (Settings.RequireLeagueCompletion && !HasCompletedCampaignInLeague(input.Account, input.CharacterId, input.CharacterName, input.League))
        {
            return Deny(input, SkipCampaignLang.T($"Requires a living campaign-completed character (level {Settings.CompletionMinLevel}+, in Karui Shores, or in endgame maps) in league '{input.League}'.", $"需要在联盟 '{input.League}' 中有一个存活且已通关剧情的角色（等级 {Settings.CompletionMinLevel}+，位于卡鲁海岸或终局地图）。"));
        }

        string startingArea = ResolveStartingArea(Settings);
        int startingLevel = Math.Clamp(Settings.StartingLevel, 1, 100);
        SkipCampaignSettings immutableSnapshot = Settings with
        {
            StartingAreaId = startingArea,
            StartingLevel = startingLevel,
            StartingGold = Math.Clamp(Settings.StartingGold, 0, 10_000_000),
            RefundPoints = (ushort)Math.Clamp(Settings.RefundPoints, (ushort)0, (ushort)255),
        };

        var grant = new SkipCampaignPendingGrant(
            CharacterId: input.CharacterId,
            CharacterName: input.CharacterName,
            Account: input.Account,
            League: input.League,
            StartingAreaId: startingArea,
            StartingLevel: startingLevel,
            SettingsSnapshot: immutableSnapshot,
            CreatedUtc: DateTimeOffset.UtcNow);

        if (_persistPending?.Invoke(grant) != true)
            return Deny(input, SkipCampaignLang.T("Could not save campaign skip approval.", "无法保存跳过剧情批准。"));

        _log?.Invoke($"[skip-campaign] Approved for '{input.CharacterName}' ({input.Account}/{input.League}) -> {startingArea} Lv.{startingLevel} (SuppressStartKit=true).");
        return new SkipCampaignCharacterCreatedEffect(
            Applied: true,
            StartingAreaId: startingArea,
            StartingLevel: startingLevel,
            SuppressStartKit: true);
    }

    private SkipCampaignCharacterCreatedEffect Deny(SkipCampaignCharacterCreatedInput input, string reason)
    {
        _log?.Invoke($"[skip-campaign] Denied for '{input.CharacterName}' ({input.Account}/{input.League}): {reason}");
        if (input.CharacterId != Guid.Empty)
        {
            PruneStaleCachesIfNeeded();
            if (_deniedById.Count < CachePruneThreshold)
                _deniedById[input.CharacterId] = new DeniedEntry(reason, DateTimeOffset.UtcNow);
        }

        return new SkipCampaignCharacterCreatedEffect(Applied: false, DenialReason: reason);
    }

    /// <summary>
    /// Clears any persisted pending-travel marker once the character enters the approved destination area.
    /// </summary>
    public static bool ClearPendingTravelIfArrived(ISkipCampaignPlayerWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);
        string? pendingArea = GetPendingTravelArea(world);
        if (pendingArea is null)
        {
            return false;
        }

        if (string.Equals(world.CurrentAreaId, pendingArea, StringComparison.OrdinalIgnoreCase))
        {
            return world.RemoveCharacterData(SkipCampaignProtocol.PendingTravelCharacterDataKey);
        }

        return false;
    }

    /// <summary>
    /// Applies one-time campaign progression on the character's first in-game arrival.
    /// Checks persisted versioned JSON <see cref="SkipCampaignProtocol.PendingCharacterDataKey"/>
    /// so grants survive a Gateway restart or mod reload using the immutable approved snapshot.
    /// </summary>
    public async Task<SkipCampaignFirstEnterResult> OnFirstEnterAsync(
        ISkipCampaignPlayerWorld world,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(world);
        ClearPendingTravelIfArrived(world);

        string? raw = world.GetCharacterData(SkipCampaignProtocol.PendingCharacterDataKey);
        bool finalized = IsPersistedFinalized(world);
        if (raw is null || finalized) return new(false, finalized);

        if (!TryDecodePendingRecord(raw, world, out var pending))
            return InvalidSnapshot();

        return await ApplyGrantAsync(world, pending, raw, travelNow: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Vanilla-client fallback (<c>/skipcampaign apply</c>): validates travel eligibility before any mutation,
    /// applies the exact same staged idempotent progression and atomic gold credit, raises character level if below
    /// <c>StartingLevel</c>, and travels the player to <c>StartingAreaId</c>. If progression already finalized but
    /// travel previously failed or was interrupted, retries travel ONLY without re-granting progression or gold.
    /// </summary>
    public async Task<SkipCampaignFirstEnterResult> ApplyDirectAsync(
        ISkipCampaignPlayerWorld world,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(world);
        ClearPendingTravelIfArrived(world);

        if (IsPersistedFinalized(world))
        {
            string? pendingTravelArea = GetPendingTravelArea(world);
            if (pendingTravelArea is null)
            {
                return new SkipCampaignFirstEnterResult(
                    Applied: false,
                    AlreadyFinalized: true,
                    DenialReason: SkipCampaignLang.T("Campaign skip has already been applied to this character.", "此角色已应用过跳过剧情。"));
            }

            return await RetryPendingTravelAsync(world, pendingTravelArea, cancellationToken).ConfigureAwait(false);
        }

        if (!Settings.Enabled)
        {
            return new SkipCampaignFirstEnterResult(
                Applied: false,
                AlreadyFinalized: false,
                DenialReason: SkipCampaignLang.T("Skip Campaign is disabled in settings.", "设置中已禁用跳过剧情。"));
        }

        if (Settings.RequireLeagueCompletion &&
            !HasCompletedCampaignInLeague(world.Account, world.CharacterId, world.CharacterName, world.League))
        {
            string reason = SkipCampaignLang.T($"Requires a living campaign-completed character (level {Settings.CompletionMinLevel}+, in Karui Shores, or in endgame maps) in league '{world.League}'.", $"需要在联盟 '{world.League}' 中有一个存活且已通关剧情的角色（等级 {Settings.CompletionMinLevel}+，位于卡鲁海岸或终局地图）。");
            return new SkipCampaignFirstEnterResult(Applied: false, AlreadyFinalized: false, DenialReason: reason);
        }

        if (!ValidIdentity(world.CharacterId, world.CharacterName, world.Account, world.League))
            return new(false, false, DenialReason: SkipCampaignLang.T("Character identity is unavailable.", "角色身份不可用。"));

        string? raw = world.GetCharacterData(SkipCampaignProtocol.PendingCharacterDataKey);
        SkipCampaignPendingGrant? existingPending = null;
        if (raw is not null && !TryDecodePendingRecord(raw, world, out existingPending))
            return InvalidSnapshot();
        string startingArea = existingPending is not null
            ? existingPending.StartingAreaId
            : ResolveStartingArea(Settings);
        int startingLevel = existingPending is not null
            ? Math.Clamp(existingPending.StartingLevel, 1, 100)
            : Math.Clamp(Settings.StartingLevel, 1, 100);

        SkipCampaignPendingGrant grant = existingPending ?? new SkipCampaignPendingGrant(
            CharacterId: world.CharacterId,
            CharacterName: world.CharacterName,
            Account: world.Account,
            League: world.League,
            StartingAreaId: startingArea,
            StartingLevel: startingLevel,
            SettingsSnapshot: Settings with
            {
                StartingAreaId = startingArea,
                StartingLevel = startingLevel,
                StartingGold = Math.Clamp(Settings.StartingGold, 0, 10_000_000),
                RefundPoints = (ushort)Math.Clamp(Settings.RefundPoints, (ushort)0, (ushort)255),
            },
            CreatedUtc: DateTimeOffset.UtcNow);

        return await ApplyGrantAsync(world, grant, raw, travelNow: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SkipCampaignFirstEnterResult> RetryPendingTravelAsync(
        ISkipCampaignPlayerWorld world,
        string targetAreaId,
        CancellationToken cancellationToken)
    {
        Guid lockKey = world.CharacterId;
        if (!_inProgress.TryAdd(lockKey, 1))
        {
            return new SkipCampaignFirstEnterResult(
                Applied: false,
                AlreadyFinalized: true,
                DenialReason: SkipCampaignLang.T("Campaign skip travel is already in progress for this character.", "此角色的跳过剧情传送正在进行中。"));
        }

        try
        {
            if (string.Equals(world.CurrentAreaId, targetAreaId, StringComparison.OrdinalIgnoreCase))
            {
                world.RemoveCharacterData(SkipCampaignProtocol.PendingTravelCharacterDataKey);
                return new SkipCampaignFirstEnterResult(
                    Applied: false,
                    AlreadyFinalized: true,
                    DenialReason: SkipCampaignLang.T("Campaign skip has already been applied to this character.", "此角色已应用过跳过剧情。"));
            }

            if (!world.CanTravelTo(targetAreaId, out string? refusal))
            {
                string detail = string.IsNullOrWhiteSpace(refusal) ? SkipCampaignLang.T("cannot travel right now", "当前无法传送") : refusal;
                return new SkipCampaignFirstEnterResult(
                    Applied: false,
                    AlreadyFinalized: true,
                    TravelFailure: SkipCampaignLang.T($"Cannot travel to '{FormatAreaName(targetAreaId)}' yet: {detail}. Run /skipcampaign apply again once ready.", $"目前无法传送到 '{FormatAreaName(targetAreaId)}'：{detail}。准备好后请再次运行 /skipcampaign apply。"),
                    TravelTargetAreaId: targetAreaId);
            }

            cancellationToken.ThrowIfCancellationRequested();
            bool travelled = await world.TravelToAsync(targetAreaId, "skip-campaign", cancellationToken).ConfigureAwait(false);
            if (!travelled)
            {
                return new SkipCampaignFirstEnterResult(
                    Applied: false,
                    AlreadyFinalized: true,
                    TravelFailure: SkipCampaignLang.T($"Could not travel to '{FormatAreaName(targetAreaId)}'. Run /skipcampaign apply again once ready.", $"无法传送到 '{FormatAreaName(targetAreaId)}'。准备好后请再次运行 /skipcampaign apply。"),
                    TravelTargetAreaId: targetAreaId);
            }

            return new SkipCampaignFirstEnterResult(
                Applied: false,
                AlreadyFinalized: true,
                TravelInitiated: true,
                TravelRetried: true,
                TravelTargetAreaId: targetAreaId);
        }
        finally
        {
            _inProgress.TryRemove(lockKey, out _);
        }
    }

    /// <summary>
    /// Encodes a versioned JSON pending-grant snapshot using <see cref="Utf8JsonWriter"/> (zero STJ type cache).
    /// </summary>
    public static string EncodePendingRecord(SkipCampaignPendingGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        SkipCampaignSettings cfg = grant.SettingsSnapshot;
        var buffer = new ArrayBufferWriter<byte>(384);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", SkipCampaignProtocol.PendingRecordSchemaVersion);
            w.WriteString("characterId", grant.CharacterId == Guid.Empty ? string.Empty : grant.CharacterId.ToString("D"));
            w.WriteString("characterName", grant.CharacterName ?? string.Empty);
            w.WriteString("account", grant.Account ?? string.Empty);
            w.WriteString("league", grant.League ?? string.Empty);
            w.WriteString("startingAreaId", grant.StartingAreaId);
            w.WriteNumber("startingLevel", Math.Clamp(grant.StartingLevel, 1, 100));
            w.WriteBoolean("grantCampaignPassiveBooks", cfg.GrantCampaignPassiveBooks);
            w.WriteBoolean("grantAscendancyTrials", cfg.GrantAscendancyTrials);
            w.WriteNumber("startingGold", Math.Clamp(cfg.StartingGold, 0, 10_000_000));
            w.WriteNumber("refundPoints", Math.Clamp(cfg.RefundPoints, (ushort)0, (ushort)255));
            w.WriteString("createdUtc", grant.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Encodes a durable per-character starting-gold deposit receipt written atomically alongside gold credit.
    /// </summary>
    public static string EncodeGoldReceipt(Guid characterId, long amountGranted, DateTimeOffset grantedUtc)
    {
        var buffer = new ArrayBufferWriter<byte>(160);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", 1);
            w.WriteString("characterId", characterId == Guid.Empty ? string.Empty : characterId.ToString("D"));
            w.WriteNumber("amount", amountGranted);
            w.WriteString("utc", grantedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static bool ValidIdentity(Guid id, string name, string account, string league) =>
        id != Guid.Empty && !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(account)
        && !string.IsNullOrWhiteSpace(league);

    private static SkipCampaignFirstEnterResult InvalidSnapshot() =>
        new(false, false, DenialReason: SkipCampaignLang.T("Pending skip data is invalid or belongs to another character or league.", "待处理的跳过数据无效，或属于其他角色/联盟。"));

    private bool TryDecodePendingRecord(string raw, ISkipCampaignPlayerWorld world, out SkipCampaignPendingGrant grant)
    {
        grant = null!;
        if (!ValidIdentity(world.CharacterId, world.CharacterName, world.Account, world.League)
            || string.IsNullOrWhiteSpace(raw) || raw.Length > 8192) return false;

        // Versions before 1.2 stored only "area|level". Never interpret arbitrary text as approval.
        if (!raw.TrimStart().StartsWith('{'))
        {
            string[] parts = raw.Split('|');
            if (parts.Length != 2 || !world.IsTown(parts[0])
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int legacyLevel)
                || legacyLevel is < 1 or > 100) return false;
            grant = new(world.CharacterId, world.CharacterName, world.Account, world.League, parts[0], legacyLevel,
                Settings with { StartingAreaId = parts[0], StartingLevel = legacyLevel }, DateTimeOffset.UtcNow);
            return true;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw, new JsonDocumentOptions { AllowDuplicateProperties = false });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || root.GetProperty("schemaVersion").GetInt32() != SkipCampaignProtocol.PendingRecordSchemaVersion
                || root.GetProperty("characterId").GetGuid() != world.CharacterId
                || !string.Equals(root.GetProperty("characterName").GetString(), world.CharacterName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(root.GetProperty("account").GetString(), world.Account, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(root.GetProperty("league").GetString(), world.League, StringComparison.OrdinalIgnoreCase)
                || root.GetProperty("startingAreaId").GetString() is not { Length: > 0 } area || !world.IsTown(area))
                return false;

            var cfg = Settings with
            {
                StartingAreaId = area,
                StartingLevel = root.GetProperty("startingLevel").GetInt32(),
                GrantCampaignPassiveBooks = root.GetProperty("grantCampaignPassiveBooks").GetBoolean(),
                GrantAscendancyTrials = root.GetProperty("grantAscendancyTrials").GetBoolean(),
                StartingGold = root.GetProperty("startingGold").GetInt64(),
                RefundPoints = root.GetProperty("refundPoints").GetUInt16(),
            };
            if (cfg.StartingLevel is < 1 or > 100 || cfg.StartingGold is < 0 or > 10_000_000 || cfg.RefundPoints > 255)
                return false;

            grant = new(world.CharacterId, world.CharacterName, world.Account, world.League, area, cfg.StartingLevel,
                cfg, root.GetProperty("createdUtc").GetDateTimeOffset());
            return true;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<SkipCampaignFirstEnterResult> ApplyGrantAsync(
        ISkipCampaignPlayerWorld world,
        SkipCampaignPendingGrant pending,
        string? expectedPending,
        bool travelNow,
        CancellationToken cancellationToken)
    {
        Guid lockKey = world.CharacterId;
        if (!_inProgress.TryAdd(lockKey, 1))
        {
            return new SkipCampaignFirstEnterResult(
                Applied: false,
                AlreadyFinalized: IsPersistedFinalized(world),
                DenialReason: SkipCampaignLang.T("Campaign skip is already in progress for this character.", "此角色的跳过剧情正在进行中。"));
        }

        try
        {
            if (IsPersistedFinalized(world))
            {
                return new SkipCampaignFirstEnterResult(Applied: false, AlreadyFinalized: true);
            }

            SkipCampaignSettings cfg = pending.SettingsSnapshot;
            bool needsTravel =
                !string.Equals(world.CurrentAreaId, pending.StartingAreaId, StringComparison.OrdinalIgnoreCase);

            cancellationToken.ThrowIfCancellationRequested();
            // The same preflight applies to fresh requests and interrupted approvals.
            if (!world.CanApplyProgression(out string? eligibilityError))
            {
                return new SkipCampaignFirstEnterResult(
                    Applied: false,
                    AlreadyFinalized: false,
                    DenialReason: SkipCampaignLang.T($"Campaign skip paused ({eligibilityError ?? "character unavailable"}).", $"跳过剧情已暂停（{eligibilityError ?? "角色不可用"}）。"));
            }

            if (needsTravel && !world.CanTravelTo(pending.StartingAreaId, out string? refusal))
                return new(false, false, DenialReason: SkipCampaignLang.T($"Cannot apply campaign skip right now: {refusal ?? "travel refused"}.", $"当前无法应用跳过剧情：{refusal ?? "传送被拒绝"}。"));

            if (expectedPending is null)
            {
                expectedPending = EncodePendingRecord(pending);
                if (!world.TrySavePending(expectedPending))
                    return new(false, false, DenialReason: SkipCampaignLang.T("Could not save campaign skip approval.", "无法保存跳过剧情批准。"));
            }
            else if (world.GetCharacterData(SkipCampaignProtocol.PendingCharacterDataKey) != expectedPending)
                return InvalidSnapshot();

            if (world.Level < pending.StartingLevel)
            {
                bool leveled = await world.SetLevelAsync(pending.StartingLevel, "skip-campaign", cancellationToken).ConfigureAwait(false);
                if (!leveled || world.Level < pending.StartingLevel)
                {
                    _log?.Invoke($"[skip-campaign] SetLevelAsync({pending.StartingLevel}) failed for '{world.CharacterName}' (actual level={world.Level}); retaining pending recovery.");
                    return new SkipCampaignFirstEnterResult(
                        Applied: false,
                        AlreadyFinalized: false,
                        DenialReason: SkipCampaignLang.T($"Could not set character level to {pending.StartingLevel}; pending skip retained for retry.", $"无法将角色等级设为 {pending.StartingLevel}；待处理的跳过已保留以便重试。"));
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            List<string> questFlags = BuildQuestFlagList(cfg);
            int flagsApplied = 0;
            if (questFlags.Count > 0)
            {
                // Waypoint's passive budget is consumed at login. Its source marker survives normalization.
                bool imported = world.GetCharacterData("pob.source") is not null;
                flagsApplied = await world.GrantCampaignFlagsAsync(questFlags, imported, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            List<int> leagueFlags = BuildLeagueQuestFlagList(cfg);
            if (leagueFlags.Count > 0)
            {
                await world.SetLeagueQuestFlagsAsync(leagueFlags, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<string> waypoints = cfg.CampaignWaypoints ?? SkipCampaignProtocol.DefaultCampaignWaypoints;
            int waypointsGranted = waypoints.Count > 0
                ? await world.GrantWaypointsAsync(waypoints, "skip-campaign", cancellationToken).ConfigureAwait(false)
                : 0;

            cancellationToken.ThrowIfCancellationRequested();
            int ascendancyBefore = world.AscendancyPointsEarned;
            int ascendancyDelta = 0;
            IReadOnlyList<string> awardKeys = cfg.AscendancyAwardKeys ?? SkipCampaignProtocol.DefaultAscendancyAwardKeys;
            if (cfg.GrantAscendancyTrials && awardKeys.Count > 0)
            {
                int ascendancyAfter = await world.AwardAscendancyAsync(awardKeys, cancellationToken).ConfigureAwait(false);
                ascendancyDelta = Math.Max(0, ascendancyAfter - ascendancyBefore);
            }

            // The refund minimum can be spent. Commit it with gold and completion so a retry
            // can never refill an already spent balance, even across a module reload.
            cancellationToken.ThrowIfCancellationRequested();
            SkipCampaignCommit? commit = await world.CommitGrantAsync(expectedPending, cfg,
                needsTravel ? pending.StartingAreaId : null).ConfigureAwait(false);
            if (commit is null)
                return new(false, IsPersistedFinalized(world), DenialReason: "Campaign skip could not be committed. Check status and retry.");
            var (goldGranted, totalGold, refundPoints) = commit;

            string areaName = FormatAreaName(pending.StartingAreaId);
            var notice = new SkipCampaignAppliedNotice(
                CharacterName: world.CharacterName,
                League: string.IsNullOrWhiteSpace(world.League) ? pending.League : world.League,
                StartingAreaId: pending.StartingAreaId,
                StartingLevel: world.Level,
                WaypointsGranted: waypointsGranted,
                QuestFlagsApplied: flagsApplied,
                RefundPoints: refundPoints,
                AscendancyPointsEarned: ascendancyDelta,
                GoldGranted: goldGranted,
                TotalGold: totalGold,
                StartingAreaName: areaName,
                CharacterId: world.CharacterId == Guid.Empty ? null : world.CharacterId.ToString("D"));

            _log?.Invoke($"[skip-campaign] Applied progression for '{world.CharacterName}' (Lv.{world.Level}): {flagsApplied} quest flags, {waypointsGranted} waypoints, {refundPoints} refund pts, +{ascendancyDelta} ascendancy pts, +{goldGranted} gold (total {totalGold}).");

            // Travel (separately tracked; failed travel keeps PendingTravelCharacterDataKey for safe retry)
            bool travelInitiated = false;
            string? travelFailure = null;
            if (needsTravel && !travelNow)
                travelFailure = $"Run /skipcampaign apply to finish travel to {areaName}.";
            else if (needsTravel)
            {
                cancellationToken.ThrowIfCancellationRequested();
                travelInitiated = await world.TravelToAsync(pending.StartingAreaId, "skip-campaign", cancellationToken).ConfigureAwait(false);
                if (!travelInitiated)
                {
                    travelFailure = $"Could not travel to '{areaName}'. Run /skipcampaign apply again once ready to retry travel (progression and gold will not be granted again).";
                }
            }

            return new SkipCampaignFirstEnterResult(
                Applied: true,
                AlreadyFinalized: false,
                Notice: notice,
                TravelFailure: travelFailure,
                TravelInitiated: travelInitiated,
                TravelTargetAreaId: needsTravel ? pending.StartingAreaId : null);
        }
        finally
        {
            _inProgress.TryRemove(lockKey, out _);
        }
    }

    private static List<string> BuildQuestFlagList(SkipCampaignSettings cfg)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var flags = new List<string>();

        void Add(string? flag)
        {
            if (!string.IsNullOrWhiteSpace(flag))
            {
                string trimmed = flag.Trim();
                if (seen.Add(trimmed))
                {
                    flags.Add(trimmed);
                }
            }
        }

        void AddRange(IEnumerable<string>? source)
        {
            if (source is null) return;
            foreach (string flag in source)
            {
                Add(flag);
            }
        }

        AddRange(cfg.KitavaPenaltyQuestFlags ?? SkipCampaignProtocol.DefaultKitavaPenaltyQuestFlags);
        if (cfg.GrantCampaignPassiveBooks)
        {
            AddRange(cfg.CampaignPassiveBookQuestFlags ?? SkipCampaignProtocol.DefaultCampaignPassiveBookQuestFlags);
            AddRange(cfg.CampaignRefundBookQuestFlags ?? SkipCampaignProtocol.DefaultCampaignRefundBookQuestFlags);
        }

        if (cfg.GrantAscendancyTrials)
        {
            AddRange(cfg.LabyrinthTrialQuestFlags ?? SkipCampaignProtocol.DefaultLabyrinthTrialQuestFlags);
            AddRange(SkipCampaignProtocol.DefaultLabyrinthTrackerQuestFlags);
            IReadOnlyList<string> awardKeys = cfg.AscendancyAwardKeys ?? SkipCampaignProtocol.DefaultAscendancyAwardKeys;
            foreach (string awardKey in awardKeys)
            {
                Add(SkipCampaignProtocol.LabyrinthCompletionFlagForAwardKey(awardKey));
            }
        }

        return flags;
    }

    private static List<int> BuildLeagueQuestFlagList(SkipCampaignSettings cfg)
    {
        var seen = new HashSet<int>();
        var flags = new List<int>();

        void Add(int flag)
        {
            if (flag > 0 && seen.Add(flag))
            {
                flags.Add(flag);
            }
        }

        Add(SkipCampaignProtocol.LillyHideoutLeagueQuestFlag);
        if (cfg.GrantAscendancyTrials)
        {
            foreach (int trialFlag in SkipCampaignProtocol.DefaultLabyrinthTrialLeagueQuestFlags)
            {
                Add(trialFlag);
            }
        }

        return flags;
    }

    private bool HasCompletedCampaignInLeague(string account, Guid characterId, string characterName, string league)
    {
        if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(league))
        {
            return false;
        }

        IReadOnlyList<SkipCampaignLeagueCharacterSnapshot> chars =
            _eligibilitySource.GetLeagueCharacters(account, league, includeDead: false);

        foreach (SkipCampaignLeagueCharacterSnapshot candidate in chars)
        {
            if ((characterId != Guid.Empty && candidate.Id == characterId) ||
                string.Equals(candidate.Name, characterName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.Equals(candidate.League, league, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (candidate.HardcoreDead || candidate.PermanentlyDead)
            {
                continue;
            }

            if (IsCampaignCompleted(candidate))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsCampaignCompleted(SkipCampaignLeagueCharacterSnapshot character)
    {
        int minLevel = Math.Max(1, Settings.CompletionMinLevel);
        if (character.Level >= minLevel)
        {
            return true;
        }

        return IsEndgameAreaId(character.LastTown) || IsEndgameAreaId(character.AreaId);
    }

    private static bool IsEndgameAreaId(string? areaId)
    {
        if (string.IsNullOrWhiteSpace(areaId))
        {
            return false;
        }

        string trimmed = areaId.Trim();
        return string.Equals(trimmed, SkipCampaignProtocol.DefaultStartingAreaId, StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("MapWorlds", StringComparison.OrdinalIgnoreCase);
    }

    private void PruneStaleCachesIfNeeded()
    {
        if (_deniedById.Count >= CachePruneThreshold)
        {
            DateTimeOffset cutoff = DateTimeOffset.UtcNow - CacheEntryTtl;
            foreach (KeyValuePair<Guid, DeniedEntry> kv in _deniedById)
            {
                if (kv.Value.CreatedUtc < cutoff)
                {
                    _deniedById.TryRemove(kv.Key, out _);
                }
            }
        }
    }

    private string FormatAreaName(string areaId)
    {
        if (_resolveAreaDisplayName is not null)
        {
            string resolved = _resolveAreaDisplayName(areaId);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }

        return SkipCampaignProtocol.FormatAreaDisplayName(areaId);
    }

    private static string ResolveStartingArea(SkipCampaignSettings settings) =>
        string.IsNullOrWhiteSpace(settings.StartingAreaId)
            ? SkipCampaignProtocol.DefaultStartingAreaId
            : settings.StartingAreaId.Trim();

    public static bool IsPersistedFinalized(ISkipCampaignPlayerWorld world) =>
        string.Equals(world.GetCharacterData(SkipCampaignProtocol.FinalizedCharacterDataKey), "1", StringComparison.Ordinal);

    public static string? GetPendingTravelArea(ISkipCampaignPlayerWorld world)
    {
        string? raw = world.GetCharacterData(SkipCampaignProtocol.PendingTravelCharacterDataKey);
        return string.IsNullOrWhiteSpace(raw) || !world.IsTown(raw.Trim()) ? null : raw.Trim();
    }
}
