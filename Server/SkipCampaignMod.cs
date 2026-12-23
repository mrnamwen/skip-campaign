using System.Globalization;
using GameServer.Core;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;
using GameServer.Modding;

namespace LocalExile.Mods.SkipCampaign;

/// <summary>
/// LocalExile Gateway <see cref="IMod"/> entry point for <c>skip-campaign</c>:
/// <list type="bullet">
/// <item>Subscribes to <see cref="GameEvents.CharacterCreated"/> so characters created with the LECE
/// <c>Skip Campaign</c> option (<c>|nm:skip_campaign=1</c>) spawn directly in the configured town at endgame level
/// with <c>SuppressStartKit = true</c> and zero Twilight Strand flash.</item>
/// <item>Applies staged, idempotent one-time campaign progression on first <see cref="GameEvents.PlayerEntered"/>
/// (Kitava resistance penalties, Pantheon gods, Lilly Roth unlock, campaign passive/refund books, waypoints,
/// refund points, ascendancy trials &amp; quest tracker flags, and atomic receipt-guarded starting gold).</item>
/// <item>Coordinates <c>HostRuleset 0xA0</c> with <c>GatewayBridgeBus</c>, pushes configured destination metadata,
/// queues arrival notices by character GUID across area transitions, and provides <c>/skipcampaign [status|apply]</c>
/// as a graceful vanilla-client fallback.</item>
/// </list>
/// </summary>
public sealed class SkipCampaignMod : IMod, IDisposable
{
    sealed record RawSettings(
        bool Enabled = true,
        bool RequireLeagueCompletion = false,
        string StartingAreaId = SkipCampaignProtocol.DefaultStartingAreaId,
        int StartingLevel = SkipCampaignProtocol.DefaultStartingLevel,
        bool GrantCampaignPassiveBooks = true,
        bool GrantAscendancyTrials = true,
        long StartingGold = SkipCampaignProtocol.DefaultStartingGold,
        ushort RefundPoints = SkipCampaignProtocol.DefaultRefundPoints,
        string Language = "en");

    readonly NativeBridgeProtocol _bridge;
    SkipCampaignHandler? _handler;
    bool _disposed;
    CancellationToken _stopping;

    public SkipCampaignMod()
    {
        _bridge = new NativeBridgeProtocol(BuildConfigSync);
    }

    public void Load(IModContext mod)
    {
        _stopping = mod.Lifetime.Stopping;
        SkipCampaignSettings settings = LoadSettings(mod);
        _handler = new SkipCampaignHandler(
            settings,
            new LocalExileEligibilitySource(),
            mod.Log,
            persistPending: PersistPendingRecord,
            resolveAreaDisplayName: ResolveAreaDisplayName);

        string id = mod.Manifest.Id;

        GameEvents.CharacterCreated.Add(id, OnCharacterCreated);
        GameEvents.PlayerEntered.Add(id, OnPlayerEntered);
        GameEvents.PlayerLeaving.Add(id, OnPlayerLeaving);
        GameEvents.Packet(InstanceRulesets.ActionId).Add(id, HandleRulesetAction);
        GameEvents.Command(id, "skipcampaign",
            "/skipcampaign [status | apply] (Skip Campaign status and vanilla-client fallback)",
            HandleCommand);

        mod.Log($"Loaded Skip Campaign (enabled={settings.Enabled}, requireLeagueCompletion={settings.RequireLeagueCompletion}, start={settings.StartingAreaId} Lv.{settings.StartingLevel}, passiveBooks={settings.GrantCampaignPassiveBooks}, ascendancyTrials={settings.GrantAscendancyTrials}).");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bridge.Clear();
        _handler = null;
    }

    SkipCampaignConfigSync? BuildConfigSync()
    {
        if (_handler is not { } handler) return null;
        SkipCampaignSettings cfg = handler.Settings;
        return new SkipCampaignConfigSync(
            Enabled: cfg.Enabled,
            StartingAreaId: cfg.StartingAreaId,
            StartingAreaName: ResolveAreaDisplayName(cfg.StartingAreaId),
            StartingLevel: cfg.StartingLevel,
            RequireLeagueCompletion: cfg.RequireLeagueCompletion);
    }

    Task OnCharacterCreated(CharacterCreatedContext ctx)
    {
        if (_stopping.IsCancellationRequested || _handler is not { } handler) return Task.CompletedTask;

        SkipCampaignCharacterCreatedEffect effect = handler.OnCharacterCreated(
            new SkipCampaignCharacterCreatedInput(
                Account: ctx.Account,
                CharacterId: ctx.CharacterId,
                CharacterName: ctx.Name,
                League: ctx.League,
                Hardcore: ctx.Hardcore,
                Ssf: ctx.Ssf,
                CreationOptions: ctx.CreationOptions));

        if (effect.Applied)
        {
            ctx.StartingAreaId = effect.StartingAreaId;
            ctx.StartingLevel = effect.StartingLevel;
            ctx.SuppressStartKit = effect.SuppressStartKit;
        }

        return Task.CompletedTask;
    }

    async Task OnPlayerEntered(Player player)
    {
        if (_stopping.IsCancellationRequested || _handler is not { } handler) return;

        if (player.Character.Id is { } id && handler.TakeDenial(id) is { } denial)
        {
            await Client.For(player).SendChat(SkipCampaignLang.T($"[Skip Campaign] Not applied: {denial}", $"[跳过剧情] 未应用：{denial}")).ConfigureAwait(false);
            await _bridge.EnsureConfigSyncedAsync(player).ConfigureAwait(false);
            return;
        }

        var adapter = new LocalExilePlayerWorldAdapter(player, Program.WorldOf(player));
        SkipCampaignFirstEnterResult result = await handler.OnFirstEnterAsync(adapter, _stopping).ConfigureAwait(false);
        if (_stopping.IsCancellationRequested) return;
        if (result.Applied && result.Notice is { } notice)
        {
            if (result.TravelFailure is { } retry)
            {
                _bridge.QueueNotice(player.Character.Id, player.Character.Name, notice, deferChatSummary: true);
                await Client.For(player).SendChat(SkipCampaignLang.T($"[Skip Campaign] {retry}", $"[跳过剧情] {retry}")).ConfigureAwait(false);
                await _bridge.EnsureConfigSyncedAsync(player).ConfigureAwait(false);
                return;
            }

            if (_bridge.IsPluginReady(player) && !player.LeavingArea)
            {
                await _bridge.SendAppliedNoticeAsync(player, notice).ConfigureAwait(false);
            }
            else
            {
                _bridge.QueueNotice(player.Character.Id, player.Character.Name, notice, deferChatSummary: false);
            }

            await Client.For(player).SendChat(FormatChatSummary(notice)).ConfigureAwait(false);
        }
        else
        {
            if (result.DenialReason is { } reason)
                await Client.For(player).SendChat(SkipCampaignLang.T($"[Skip Campaign] {reason}", $"[跳过剧情] {reason}")).ConfigureAwait(false);
            if (_bridge.TakeDeferredChatSummary(player) is { } deferredNotice)
            {
                await Client.For(player).SendChat(FormatChatSummary(deferredNotice)).ConfigureAwait(false);
            }

            await _bridge.TryDeliverQueuedNoticeAsync(player).ConfigureAwait(false);
        }

        await _bridge.EnsureConfigSyncedAsync(player).ConfigureAwait(false);
    }

    Task OnPlayerLeaving(Player player, string _)
    {
        _bridge.Remove(player);
        return Task.CompletedTask;
    }

    Task<bool> HandleRulesetAction(Player player, byte[] message) =>
        _stopping.IsCancellationRequested ? Task.FromResult(false) : _bridge.TryHandleRulesetActionAsync(player, message);

    async Task HandleCommand(Player player, string[] args)
    {
        if (_stopping.IsCancellationRequested || _handler is not { } handler) return;

        string sub = args.Length > 0 ? args[0].Trim() : string.Empty;
        if (string.Equals(sub, "apply", StringComparison.OrdinalIgnoreCase))
        {
            var adapter = new LocalExilePlayerWorldAdapter(player, Program.WorldOf(player));
            SkipCampaignFirstEnterResult result = await handler.ApplyDirectAsync(adapter, _stopping).ConfigureAwait(false);

            if (_stopping.IsCancellationRequested) return;
            if (result.TravelRetried)
            {
                string destName = ResolveAreaDisplayName(result.TravelTargetAreaId ?? handler.Settings.StartingAreaId);
                await Client.For(player).SendChat(SkipCampaignLang.T($"[Skip Campaign] Retrying travel to {destName}...", $"[跳过剧情] 正在重试传送到 {destName}…")).ConfigureAwait(false);
                return;
            }

            if (!result.Applied)
            {
                string reason = result.TravelFailure ?? result.DenialReason ?? (result.AlreadyFinalized
                    ? SkipCampaignLang.T("Campaign skip has already been applied to this character.", "此角色已应用过跳过剧情。")
                    : SkipCampaignLang.T("Campaign skip was not applied.", "跳过剧情未应用。"));
                await Client.For(player).SendChat(SkipCampaignLang.T($"[Skip Campaign] {reason}", $"[跳过剧情] {reason}")).ConfigureAwait(false);
                return;
            }

            if (result.Notice is { } notice)
            {
                if (result.TravelTargetAreaId is not null || player.LeavingArea)
                {
                    // Travel may still need a retry. Queue both the LECE
                    // toast and chat summary keyed by character GUID so they deliver cleanly after arrival.
                    _bridge.QueueNotice(player.Character.Id, player.Character.Name, notice, deferChatSummary: true);
                }
                else
                {
                    if (_bridge.IsPluginReady(player))
                    {
                        await _bridge.SendAppliedNoticeAsync(player, notice).ConfigureAwait(false);
                    }
                    else
                    {
                        _bridge.QueueNotice(player.Character.Id, player.Character.Name, notice, deferChatSummary: false, requireDestinationMatch: false);
                    }

                    await Client.For(player).SendChat(FormatChatSummary(notice)).ConfigureAwait(false);
                }
            }

            if (result.TravelFailure is { } travelFailure)
            {
                await Client.For(player).SendChat(SkipCampaignLang.T($"[Skip Campaign] {travelFailure}", $"[跳过剧情] {travelFailure}")).ConfigureAwait(false);
            }

            return;
        }

        SkipCampaignSettings cfg = handler.Settings;
        var status = _bridge.StatusOf(player);
        string clientState = status is { HasSkipCampaignPlugin: true }
            ? SkipCampaignLang.T("LECE plugin connected", "LECE 插件已连接")
            : status is { HasNativeHost: true }
                ? SkipCampaignLang.T("LECE host connected (skip-campaign client plugin not loaded)", "LECE 宿主已连接（未加载 skip-campaign 客户端插件）")
                : SkipCampaignLang.T("vanilla client (use /skipcampaign apply)", "原版客户端（请使用 /skipcampaign apply）");
        var world = new LocalExilePlayerWorldAdapter(player, Program.WorldOf(player));
        string? pendingTravel = SkipCampaignHandler.GetPendingTravelArea(world);
        string charState = SkipCampaignHandler.IsPersistedFinalized(world)
            ? (pendingTravel is not null ? SkipCampaignLang.T($"applied (travel pending to {ResolveAreaDisplayName(pendingTravel)})", $"已应用（等待传送到 {ResolveAreaDisplayName(pendingTravel)}）") : SkipCampaignLang.T("applied", "已应用"))
            : world.GetCharacterData(SkipCampaignProtocol.PendingCharacterDataKey) is not null ? SkipCampaignLang.T("pending", "待应用") : SkipCampaignLang.T("not applied", "未应用");

        await Client.For(player).SendChat(SkipCampaignLang.T(
            string.Create(CultureInfo.InvariantCulture, $"[Skip Campaign] enabled={cfg.Enabled}, requireLeagueCompletion={cfg.RequireLeagueCompletion}, start={ResolveAreaDisplayName(cfg.StartingAreaId)} ({cfg.StartingAreaId}) Lv.{cfg.StartingLevel}, passiveBooks={cfg.GrantCampaignPassiveBooks}, ascendancyTrials={cfg.GrantAscendancyTrials}, gold={cfg.StartingGold:N0}, refunds={cfg.RefundPoints} | character: {charState} | client: {clientState}."),
            string.Create(CultureInfo.InvariantCulture, $"[跳过剧情] 已启用={cfg.Enabled}，需完成联盟={cfg.RequireLeagueCompletion}，起点={ResolveAreaDisplayName(cfg.StartingAreaId)}（{cfg.StartingAreaId}）等级 {cfg.StartingLevel}，被动技能点={cfg.GrantCampaignPassiveBooks}，升华试炼={cfg.GrantAscendancyTrials}，金币={cfg.StartingGold:N0}，天赋重置点={cfg.RefundPoints} | 角色：{charState} | 客户端：{clientState}。")))
            .ConfigureAwait(false);
    }

    static bool PersistPendingRecord(SkipCampaignPendingGrant grant) =>
        Saves.IsOpen && SavePending(grant.CharacterName, grant.Account, grant.League,
            grant.CharacterId, SkipCampaignHandler.EncodePendingRecord(grant));

    internal static bool SavePending(string name, string account, string league, Guid id, string encoded) =>
        Saves.Atomically(() =>
        {
            // Save keys are names. Revalidate the authoritative identity before a name can be reused.
            if (!CharacterSaves.GetLeagueCharacters(account, league).Any(c => c.Id == id && c.Name == name)
                || CharacterSaves.ModuleData(name, Game.HardcoreDeathMark) is { Length: > 0 }
                || CharacterSaves.ModuleData(name, SkipCampaignProtocol.FinalizedCharacterDataKey) is not null
                || !CharacterSaves.ChangeModuleData(name, SkipCampaignProtocol.PendingCharacterDataKey,
                    current => current is null ? encoded : null)) return false;
            Saves.FlushSession(name, account, league);
            return true;
        });

    static SkipCampaignSettings LoadSettings(IModContext mod)
    {
        try
        {
            RawSettings raw = mod.Settings<RawSettings>();
            SkipCampaignLang.Zh = (string.Equals(raw.Language, "zh-Hans", StringComparison.OrdinalIgnoreCase) || string.Equals(raw.Language, "zh-CN", StringComparison.OrdinalIgnoreCase));
            return new SkipCampaignSettings
            {
                Enabled = raw.Enabled,
                RequireLeagueCompletion = raw.RequireLeagueCompletion,
                StartingAreaId = KnownTown(mod, raw.StartingAreaId),
                StartingLevel = Math.Clamp(raw.StartingLevel, 1, 100),
                GrantCampaignPassiveBooks = raw.GrantCampaignPassiveBooks,
                GrantAscendancyTrials = raw.GrantAscendancyTrials,
                StartingGold = Math.Clamp(raw.StartingGold, 0, 10_000_000),
                RefundPoints = (ushort)Math.Clamp(raw.RefundPoints, (ushort)0, (ushort)255),
            };
        }
        catch (Exception ex)
        {
            mod.Log($"Skip Campaign disabled because settings could not be loaded ({ex.Message}).");
            return SkipCampaignSettings.Default with { Enabled = false };
        }
    }

    // Auth ignores a starting area that is not one of its towns, by the Id's exact case.
    static string KnownTown(IModContext mod, string? areaId)
    {
        if (string.IsNullOrWhiteSpace(areaId)) return SkipCampaignProtocol.DefaultStartingAreaId;
        string trimmed = areaId.Trim();
        if (trimmed == SkipCampaignProtocol.DefaultStartingAreaId) return trimmed;
        var town = WorldAreaTowns.Load(ClientTables.TableOrNull("WorldAreas"))
            .FirstOrDefault(t => string.Equals(t.Id, trimmed, StringComparison.OrdinalIgnoreCase));
        if (town.Id is { } id) return id;
        mod.Log($"startingAreaId '{trimmed}' is not a known town; using {SkipCampaignProtocol.DefaultStartingAreaId}.");
        return SkipCampaignProtocol.DefaultStartingAreaId;
    }

    static string ResolveAreaDisplayName(string areaId)
    {
        if (string.IsNullOrWhiteSpace(areaId)) return SkipCampaignProtocol.FormatAreaDisplayName(null);
        string trimmed = areaId.Trim();
        if (ClientTables.TableOrNull("WorldAreas") is { } areas)
        {
            foreach (var row in areas)
            {
                if (string.Equals(row.Text("Id"), trimmed, StringComparison.OrdinalIgnoreCase) &&
                    row.Text("Name") is { Length: > 0 } name)
                {
                    return name;
                }
            }
        }

        return SkipCampaignProtocol.FormatAreaDisplayName(trimmed);
    }

    static string FormatChatSummary(SkipCampaignAppliedNotice notice)
    {
        string townName = !string.IsNullOrWhiteSpace(notice.StartingAreaName)
            ? notice.StartingAreaName
            : ResolveAreaDisplayName(notice.StartingAreaId);
        if (SkipCampaignLang.Zh)
            return string.Create(CultureInfo.InvariantCulture, $"跳过剧情：在 {townName}，等级 {notice.StartingLevel}：{notice.QuestFlagsApplied} 个任务旗标、{notice.WaypointsGranted} 个传送点、{notice.RefundPoints} 点天赋重置、+{notice.AscendancyPointsEarned} 点升华点、+{notice.GoldGranted:N0} 金币。");
        return string.Create(
            CultureInfo.InvariantCulture,
            $"[Skip Campaign] Lv.{notice.StartingLevel} in {townName}: {notice.QuestFlagsApplied} quest flags, {notice.WaypointsGranted} waypoints, {notice.RefundPoints} refund pts, +{notice.AscendancyPointsEarned} ascendancy pts, +{notice.GoldGranted:N0} gold.");
    }

    sealed class LocalExileEligibilitySource : ISkipCampaignEligibilitySource
    {
        public IReadOnlyList<SkipCampaignLeagueCharacterSnapshot> GetLeagueCharacters(
            string account,
            string league,
            bool includeDead = false)
        {
            return [.. CharacterSaves.GetLeagueCharacters(account, league, includeDead).Select(c =>
                new SkipCampaignLeagueCharacterSnapshot(
                    Id: c.Id,
                    Name: c.Name,
                    Level: c.Level,
                    League: c.League,
                    AreaId: c.AreaId,
                    LastTown: c.LastTown,
                    HardcoreDead: c.HardcoreDead || CharacterSaves.ModuleData(c.Name, Game.HardcoreDeathMark) is { Length: > 0 },
                    PermanentlyDead: c.PermanentlyDead))];
        }
    }

    internal static SkipCampaignCommit? CommitRewards(string name, string account, string league, Guid id,
        string expectedPending, SkipCampaignSettings settings, string? pendingTravel, Func<AccountStash> getStash) =>
        Saves.Atomically<SkipCampaignCommit?>(() =>
        {
            const string pendingKey = SkipCampaignProtocol.PendingCharacterDataKey;
            const string appliedKey = SkipCampaignProtocol.FinalizedCharacterDataKey;
            const string receiptKey = SkipCampaignProtocol.GoldReceiptCharacterDataKey;
            if (CharacterSaves.ModuleData(name, pendingKey) != expectedPending
                || CharacterSaves.ModuleData(name, appliedKey) is not null
                || CharacterSaves.ModuleData(name, Game.HardcoreDeathMark) is { Length: > 0 }) return null;

            var stash = getStash();
            uint total = stash.Gold;
            long added = 0;
            if (settings.StartingGold > 0)
            {
                // A character-only restore must not replay a deposit that the league stash retained.
                string stashKey = $"{receiptKey}:{id:N}";
                string? receipt = stash.ModuleData(stashKey) ?? CharacterSaves.ModuleData(name, receiptKey);
                if (receipt is null)
                {
                    uint before = total;
                    total = stash.AddGold(settings.StartingGold);
                    added = Math.Max(0L, (long)total - before);
                    receipt = SkipCampaignHandler.EncodeGoldReceipt(id, added, DateTimeOffset.UtcNow);
                }
                stash.ChangeModuleData(stashKey, _ => receipt);
                CharacterSaves.ChangeModuleData(name, receiptKey, _ => receipt);
            }

            ushort refunds = CharacterSaves.Load(name)?.RefundPoints ?? 0;
            if (refunds < settings.RefundPoints)
            {
                refunds = settings.RefundPoints;
                CharacterSaves.SetRefundPoints(name, refunds);
            }
            if (pendingTravel is not null)
                CharacterSaves.ChangeModuleData(name, SkipCampaignProtocol.PendingTravelCharacterDataKey, _ => pendingTravel);
            CharacterSaves.ChangeModuleData(name, appliedKey, _ => "1");
            CharacterSaves.RemoveModuleData(name, pendingKey);
            Saves.FlushSession(name, account, league);
            return new(added, total, refunds);
        });

    sealed class LocalExilePlayerWorldAdapter(Player player, IPlayerWorld world) : ISkipCampaignPlayerWorld
    {
        public Guid CharacterId => player.Character.Id ?? Guid.Empty;
        public string CharacterName => player.Character.Name ?? string.Empty;
        public string Account => player.Character.Account ?? string.Empty;
        public string League => player.Character.League ?? string.Empty;
        public string CurrentAreaId => player.Layout.Id ?? string.Empty;
        public int Level => player.Pools.Level;
        public int AscendancyPointsEarned => player.Character.MainAscendancy.EarnedPoints;

        public bool IsTown(string areaId) =>
            areaId == SkipCampaignProtocol.DefaultStartingAreaId || WorldAreaTowns.Load(ClientTables.TableOrNull("WorldAreas")).Any(t => t.Id == areaId);

        public bool CanApplyProgression(out string? refusalReason)
        {
            if (player.Closed)
            {
                refusalReason = SkipCampaignLang.T("connection is closed", "连接已关闭");
                return false;
            }

            if (Game.HardcoreProgressBlocked(player))
            {
                refusalReason = SkipCampaignLang.T("character has a recorded Hardcore death", "角色有专家模式死亡记录");
                return false;
            }

            if (player.PlayerLife == 0)
            {
                refusalReason = SkipCampaignLang.T("character must be alive", "角色必须存活");
                return false;
            }

            if (player.LeavingArea || player.PendingTransfer is not null)
            {
                refusalReason = SkipCampaignLang.T("area change is already in progress", "区域切换正在进行中");
                return false;
            }

            if (!Saves.IsOpen || string.IsNullOrWhiteSpace(CharacterName))
            {
                refusalReason = SkipCampaignLang.T("character save database is unavailable", "角色存档数据库不可用");
                return false;
            }

            refusalReason = null;
            return true;
        }

        public bool CanTravelTo(string areaId, out string? refusalReason)
        {
            if (!CanApplyProgression(out refusalReason)) return false;

            if (AreaTransitionCatalog.HashOf(areaId) is not { } hash)
            {
                refusalReason = SkipCampaignLang.T($"unknown destination area '{areaId}'", $"未知目的地区域 '{areaId}'");
                return false;
            }

            var probe = new PendingTransfer(hash, 0, false, AtSpawn: true);
            foreach (var check in GameEvents.TravelRefusal.For(player))
            {
                if (check(player, probe) is { } refusal)
                {
                    refusalReason = refusal;
                    return false;
                }
            }

            refusalReason = null;
            return true;
        }

        public Task<bool> SetLevelAsync(int level, string? reason = null, CancellationToken cancellationToken = default) =>
            world.SetLevelAsync(level, reason);

        public async Task<int> GrantCampaignFlagsAsync(IEnumerable<string> flags, bool reconcileImportedPoints,
            CancellationToken cancellationToken = default)
        {
            // Use the same gate and commit/publish split as Game.SetQuestFlags. PublishQuestFlags sends
            // 0x0033 for passive rewards, so the save and live budget must agree before publication.
            await player.Character.QuestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                bool shouldReconcile = reconcileImportedPoints && player.Character.ExtraPassivePoints > 0;
                ushort extra = player.Character.ExtraPassivePoints;
                Game.QuestFlagCommit? change = Saves.Atomically(() =>
                {
                    // CommitQuestFlags updates the live player before writing the save. Restore the
                    // reward state on rollback so an immediate retry sees the same passive delta.
                    var character = player.Character;
                    var flagsBefore = character.QuestFlagsSnapshot();
                    HashSet<string> unearned = [.. character.UnearnedQuestFlags];
                    var progress = character.SavedPassiveProgress;
                    var refunds = character.RefundPoints;
                    var pools = player.Pools;
                    Saves.Db.OnRollback(() =>
                    {
                        character.QuestFlags = flagsBefore;
                        character.UnearnedQuestFlags = unearned;
                        character.RefundPoints = refunds;
                        character.SavedPassiveProgress = progress;
                        player.Pools = pools;
                    });

                    int before = shouldReconcile ? Game.QuestPassivePoints(player) : 0;
                    var committed = Game.CommitQuestFlags(player, flags);
                    if (committed is null || !shouldReconcile) return committed;

                    int added = Game.QuestPassivePoints(player) - before;
                    if (added > 0)
                    {
                        extra = (ushort)Math.Max(0, extra - added);
                        CharacterSaves.SetExtraPassivePoints(CharacterName, extra);
                    }
                    return committed;
                });

                if (change is null) return 0;

                if (shouldReconcile)
                {
                    player.Character.ExtraPassivePoints = extra;
                }
                await Game.PublishQuestFlags(player, change).ConfigureAwait(false);
                return change.Changed.Count;
            }
            finally
            {
                player.Character.QuestGate.Release();
            }
        }

        public Task SetLeagueQuestFlagsAsync(IEnumerable<int> flags, CancellationToken cancellationToken = default) =>
            world.SetLeagueQuestFlagsAsync(flags, on: true);

        public Task<int> GrantWaypointsAsync(IEnumerable<string> areaIds, string? reason = null, CancellationToken cancellationToken = default) =>
            world.GrantWaypointsAsync(areaIds, reason);

        public Task<int> AwardAscendancyAsync(IEnumerable<string> awardKeys, CancellationToken cancellationToken = default) =>
            world.AwardAscendancyAsync(awardKeys);

        public bool TrySavePending(string encoded) =>
            SavePending(CharacterName, Account, League, CharacterId, encoded);

        public async Task<SkipCampaignCommit?> CommitGrantAsync(
            string expectedPending, SkipCampaignSettings settings, string? pendingTravel)
        {
            if (!CanApplyProgression(out _)) return null;
            var commit = CommitRewards(CharacterName, Account, League, CharacterId, expectedPending, settings,
                pendingTravel, () => Game.PersonalStashOf(player));
            if (commit is null) return null;

            // Publish only after the transaction succeeds. A disconnect here cannot repeat rewards.
            bool changed = player.Character.RefundPoints != commit.RefundPoints;
            if (changed)
            {
                player.Character.RefundPoints = commit.RefundPoints;
                player.Character.SavedPassiveProgress = new(player.Character.MainAscendancy,
                    player.Character.Passives, player.Character.MasteryEffects, commit.RefundPoints);
            }
            if (!player.Closed && player.Connection.PlayerSent)
            {
                if (changed) await Game.SendPassives(player).ConfigureAwait(false);
                if (commit.GoldGranted > 0)
                    await Program.Send(player, InstanceEntities.Gold(commit.TotalGold), "0x02aa gold (skip-campaign)").ConfigureAwait(false);
            }
            return commit;
        }

        public async Task<bool> TravelToAsync(string areaId, string reason, CancellationToken cancellationToken = default)
        {
            if (AreaTransitionCatalog.HashOf(areaId) is not { } hash)
            {
                return false;
            }

            bool refused = false;
            var transfer = new PendingTransfer(hash, 0, false, AtSpawn: true)
            {
                Done = response =>
                {
                    if (!response.Ok)
                    {
                        refused = true;
                    }
                }
            };

            bool started = await world.TravelToAsync(transfer, reason).ConfigureAwait(false);
            return started && !refused && (player.LeavingArea || ReferenceEquals(player.PendingTransfer, transfer));
        }

        public string? GetCharacterData(string key) =>
            world.CharacterData.Get(key);

        public bool RemoveCharacterData(string key) =>
            world.CharacterData.Remove(key);
    }
}
