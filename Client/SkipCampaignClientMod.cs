using System.Globalization;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Mods.SkipCampaign.Client;

/// <summary>
/// Client half of <c>skip-campaign</c> targeting <c>LocalExile.Client.Sdk</c> (<c>&gt;=1.6.11 &lt;2.0.0</c>).
/// Injects an opt-in <c>Skip Campaign</c> mode checkbox into every <c>0xdc35</c> league card via
/// <see cref="ScreenSlot.LeagueCardModes"/> with warm-gold typography and scope/destination tooltips, keeps a
/// centered <c>760×76 VU</c> mirror bar docked above the Create Character name frame via
/// <see cref="ScreenSlot.CreateCharacterBar"/> displaying the configured destination and no-equipment warning,
/// tags (or removes) <c>skip_campaign</c> on outgoing <c>C-&gt;S 0x12</c> (<c>CreateCharacter.S78</c>), resets cleanly
/// on abandonment/disconnect/success while preserving state across failed name submission, and displays a HUD toast
/// via <see cref="IToastService"/> on first arrival.
/// </summary>
public sealed class SkipCampaignClientMod : IClientMod
{
    private const float CreateCharacterBarWidth = 760f;
    private const float CreateCharacterBarHeight = 76f;
    private const float CreateCharacterBarGapAboveParent = 22f;
    private const float PositionToleranceVu = 1.0f;
    private const float ArrivalToastDurationSeconds = 7.0f;

    private const uint WarmGoldRgba = 0xE3C292FFu;
    private const uint WarningAmberRgba = 0xF0B866FFu;
    private const uint CreamBodyRgba = 0xE8E0D0FFu;

    private const string WarmGoldColorExpr = "rgb(227, 194, 146)";
    private const string MutedLabelColorExpr = "rgb(183, 171, 152)";
    private const string WarningAmberColorExpr = "rgb(240, 184, 102)";

    private const string EmbeddedCreateCharacterBarUi = """
        // Skip Campaign — CreateCharacterBar mirror toggle fallback.

        <DEFINITIONS>

        begin Frame
            id = skip_campaign_bar;
            size = 760, 76;
            visible = true;
            mouse_enabled = true;
            propagate_properties = false;
            border = normal,
                "Art/2DArt/UIImages/Common/OrnateTopLeft", "Art/2DArt/UIImages/Common/OrnateTop", "Art/2DArt/UIImages/Common/OrnateTopRight",
                "Art/2DArt/UIImages/Common/OrnateLeft", "Art/2DArt/UIImages/Common/OrnateRight",
                "Art/2DArt/UIImages/Common/OrnateBottomLeft", "Art/2DArt/UIImages/Common/OrnateBottom", "Art/2DArt/UIImages/Common/OrnateBottomRight";
            border_position = outside;
            background = "Art/2DArt/UIImages/Common/Background1", tile;

            begin CheckBox
                id = skip_campaign_checkbox;
                location = 18, 12;
                size = 310, 52;
                font = Fonts.NormalSC;
                foreground_colour = rgb( 227, 194, 146 );
                text_side = right;
                text = "Skip Campaign";
                visible = true;
            end

            begin Label
                id = skip_campaign_status;
                location = 340, 10;
                size = 402, 30;
                auto_size = false;
                font = Fonts.NormalSC;
                foreground_colour = rgb( 183, 171, 152 );
                text = "Normal Start · Act 1";
            end

            begin Label
                id = skip_campaign_warning;
                location = 340, 42;
                size = 402, 26;
                auto_size = false;
                font = Fonts.Normal;
                foreground_colour = rgb( 183, 171, 152 );
                text = "Applies to next character";
            end
        end
        """;

    // League IDs visible on the active LeagueOverlay fill (rebuilt on each overlay fill).
    private readonly HashSet<string> _leagueIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IDisposable> _leagueCardTooltips = [];
    private readonly HashSet<string> _deliveredNoticeKeys = new(StringComparer.OrdinalIgnoreCase);

    private IClientContext? _context;
    private ILeagueModeRegistration? _leagueModeReg;
    private ISlotAttachment? _barAttachment;
    private IUiControl? _boundBarControl;
    private ICheckBox? _mirrorCheckBox;
    private ILabel? _mirrorStatusLabel;
    private ILabel? _mirrorWarningLabel;
    private IDisposable? _barTooltipBinding;
    private ulong? _activeToastId;

    private SkipCampaignConfigSync? _serverConfig;

    private bool _optIn;
    private bool _syncingUi;
    private bool _unloading;
    private int _session;
    private string? _submittedName;
    private string? _submittedLeague;

    public ILeagueModeRegistration? LeagueModeRegistration => _leagueModeReg;
    public ISlotAttachment? CreateCharacterBarAttachment => _barAttachment;

    /// <summary>The choice for the character being created: shared across leagues for the active creation attempt.</summary>
    public bool OptIn => _optIn;
    public SkipCampaignAppliedNotice? LastAppliedNotice { get; private set; }
    public ulong? LastToastId { get; private set; }
    public int PreservedOnFailureCount { get; private set; }

    public void Load(IClientContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _unloading = false;
        _context = context;
        SkipCampaignClientLang.Init(context);
        IGameServices game = context.Game;

        if (!game.Files.Exists(SkipCampaignProtocol.CreateCharacterBarUiPath))
        {
            context.TrackDisposable(game.Files.RegisterVirtualTextFile(
                SkipCampaignProtocol.CreateCharacterBarUiPath,
                EmbeddedCreateCharacterBarUi,
                priority: 50));
        }

        EnsureLeagueModeRegistration();

        _barAttachment = game.Screens.RegisterSlot(
            ScreenSlot.CreateCharacterBar,
            SkipCampaignProtocol.CreateCharacterBarSlotId,
            SkipCampaignProtocol.CreateCharacterBarUiPath,
            new SlotAttachmentOptions(
                Order: 10,
                Width: CreateCharacterBarWidth,
                Height: CreateCharacterBarHeight,
                Spacing: CreateCharacterBarGapAboveParent,
                Tooltip: null));
        context.TrackDisposable(_barAttachment);

        game.Screens.PreGameScreenChanged += OnPreGameScreenChanged;
        game.Screens.LeagueOverlayFilled += OnLeagueOverlayFilled;
        game.PreGame.CharacterCreating += OnCharacterCreating;
        game.PreGame.CharacterCreated += OnCharacterCreated;
        game.Lifecycle.Frame += OnFrame;
        game.Lifecycle.AreaLeft += OnAreaLeft;
        game.Lifecycle.Disconnected += OnDisconnected;

        context.TrackDisposable(context.Net.On<SkipCampaignAppliedNotice>(
            notice => DispatchOnGameThread(() => HandleAppliedNotice(notice))));
        context.TrackDisposable(context.Net.On<SkipCampaignConfigSync>(
            config => DispatchOnGameThread(() => HandleConfigSync(config))));

        if (game.Screens.CurrentPreGameScreen == PreGameScreen.CreateCharacter)
        {
            BindAndSyncMirrorControl();
        }
    }

    public void Unload()
    {
        SkipCampaignClientLang.Reset();
        _unloading = true;
        Interlocked.Increment(ref _session);

        if (_context is not null)
        {
            IGameServices game = _context.Game;
            game.Screens.PreGameScreenChanged -= OnPreGameScreenChanged;
            game.Screens.LeagueOverlayFilled -= OnLeagueOverlayFilled;
            game.PreGame.CharacterCreating -= OnCharacterCreating;
            game.PreGame.CharacterCreated -= OnCharacterCreated;
            game.Lifecycle.Frame -= OnFrame;
            game.Lifecycle.AreaLeft -= OnAreaLeft;
            game.Lifecycle.Disconnected -= OnDisconnected;
        }

        UnbindMirrorControl();
        DisposeLeagueCardTooltips();
        DismissActiveToast();

        if (_leagueModeReg is not null)
        {
            _leagueModeReg.Dispose();
            _leagueModeReg = null;
        }

        if (_barAttachment is not null)
        {
            _barAttachment.Dispose();
            _barAttachment = null;
        }

        _leagueIds.Clear();
        _deliveredNoticeKeys.Clear();
        _serverConfig = null;
        _submittedName = _submittedLeague = null;
        LastAppliedNotice = null;
        LastToastId = null;
        _optIn = false;
        _syncingUi = false;
        _context = null;
    }

    private void OnLeagueCardModeChanged(string leagueId, bool isChecked)
    {
        if (_unloading || _syncingUi || string.IsNullOrWhiteSpace(leagueId)
            || _context?.Game.Screens.CurrentPreGameScreen != PreGameScreen.LeagueOverlay)
        {
            return;
        }

        _leagueIds.Add(leagueId);
        SetOptIn(isChecked);
    }

    private void OnLeagueOverlayFilled(LeagueOverlayFilledEventArgs args)
    {
        if (_unloading)
        {
            return;
        }

        DisposeLeagueCardTooltips();
        _leagueIds.Clear();

        if (args is null || args.Cards.Count == 0)
        {
            return;
        }

        _context?.Logger.Info($"LeagueOverlayFilled: cards={args.Cards.Count} [{string.Join(", ", args.Cards.Select(c => $"{c.LeagueId}(stack=0x{c.ModeStackHandle:X},stock={c.StockCheckboxCount})"))}]");

        foreach (LeagueCardInfo card in args.Cards)
        {
            _leagueIds.Add(card.LeagueId);
            EnhanceLeagueCardCheckbox(card);
        }

        SetOptIn(_optIn);
    }

    private void EnhanceLeagueCardCheckbox(LeagueCardInfo card)
    {
        if (_context is null || card.ModeStackHandle == nint.Zero)
        {
            return;
        }

        try
        {
            IUiControl? modeStack = _context.Game.Ui.WrapControl(card.ModeStackHandle);
            if (modeStack is null)
            {
                return;
            }

            IReadOnlyList<IUiControl> children = modeStack.GetChildren();
            if (children.Count == 0)
            {
                return;
            }

            IUiControl? target = null;
            int searchStart = Math.Clamp(card.StockCheckboxCount, 0, children.Count);
            for (int i = searchStart; i < children.Count; i++)
            {
                if (IsSkipCampaignCheckBox(children[i]))
                {
                    target = children[i];
                    break;
                }
            }

            if (target is null)
            {
                for (int i = 0; i < children.Count; i++)
                {
                    if (IsSkipCampaignCheckBox(children[i]))
                    {
                        target = children[i];
                        break;
                    }
                }
            }

            if (target is null)
            {
                return;
            }

            ApplyWarmGoldCheckBoxColor(target);
            _leagueCardTooltips.Add(_context.Game.Tooltips.AttachTooltip(target, BuildCreationTooltip));
        }
        catch (Exception ex)
        {
            _context.Logger.Debug($"LeagueCard checkbox polish skipped for '{card.LeagueId}': {ex.Message}");
        }
    }

    private void OnPreGameScreenChanged(PreGameScreenChangedEventArgs args)
    {
        if (_unloading || args is null)
        {
            return;
        }

        if (args.Current != PreGameScreen.LeagueOverlay)
        {
            DisposeLeagueCardTooltips();
            // The overlay owns these controls and can destroy them before the next screen event.
            _leagueIds.Clear();
        }

        if (args.Current == PreGameScreen.CreateCharacter)
        {
            BindAndSyncMirrorControl();
            return;
        }

        UnbindMirrorControl();

        // Preserve _optIn ONLY while moving between LeagueOverlay and CreateCharacter within
        // the active character creation flow. Leaving creation (Back to SelectCharacter, Login,
        // entering game, or Unknown) resets _optIn so an abandoned attempt never strips the next character's kit.
        if (args.Current != PreGameScreen.LeagueOverlay)
        {
            ResetCreationSelection();
        }
    }

    private void EnsureLeagueModeRegistration()
    {
        if (_leagueModeReg is not null || _unloading || _context is not { } ctx || !SkipCampaignClientLang.Decided) return;
        _leagueModeReg = ctx.Game.Screens.RegisterLeagueCardMode(
            new LeagueModeCheckboxOptions(
                Id: SkipCampaignProtocol.OptionKey,
                Caption: SkipCampaignClientLang.T(SkipCampaignProtocol.CheckboxCaption, "跳过剧情"),
                DefaultChecked: false,
                Order: 10,
                Tooltip: FormatStaticTooltipSummary(),
                NaturalWidth: 230f),
            OnLeagueCardModeChanged);
    }

    private void OnFrame(float dt)
    {
        if (_unloading || _context is null)
        {
            return;
        }

        EnsureLeagueModeRegistration();

        if (_context.Game.Screens.CurrentPreGameScreen != PreGameScreen.CreateCharacter)
        {
            if (_boundBarControl is not null)
            {
                UnbindMirrorControl();
            }

            return;
        }

        IUiControl? currentControl = _barAttachment is { IsAttached: true } ? _barAttachment.Control : null;
        if (!ReferenceEquals(currentControl, _boundBarControl))
        {
            BindAndSyncMirrorControl();
        }
        else if (_boundBarControl is not null)
        {
            EnsureMirrorControlPositioned(_boundBarControl);
        }
    }

    private void OnCharacterCreating(CharacterCreateContext ctx)
    {
        if (_unloading || ctx is null)
        {
            return;
        }

        // A stale option must never survive cancellation, a delayed callback or a full option list.
        ctx.RemoveOption(SkipCampaignProtocol.OptionKey);
        if (_context?.Game.Screens.CurrentPreGameScreen != PreGameScreen.CreateCharacter) return;
        _submittedName = ctx.Name;
        _submittedLeague = ctx.League;
        if (!_optIn) return;

        try
        {
            ctx.SetOption(SkipCampaignProtocol.OptionKey, SkipCampaignProtocol.OptionEnabledValue);
        }
        catch (InvalidOperationException ex)
        {
            _context.Logger.Warn($"Cannot add Skip Campaign to this creation request: {ex.Message}");
            SetOptIn(false);
        }
    }

    private void OnCharacterCreated(CharacterCreatedEventArgs args)
    {
        if (_unloading || args is null || _submittedName is null
            || (!string.IsNullOrEmpty(args.Name) && !string.Equals(args.Name, _submittedName, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(args.League) && !string.Equals(args.League, _submittedLeague, StringComparison.OrdinalIgnoreCase)))
            return;

        _submittedName = _submittedLeague = null;
        if (!args.Succeeded)
        {
            PreservedOnFailureCount++;
            return;
        }

        SetOptIn(false);
    }

    private void OnAreaLeft(string _)
    {
        if (_unloading)
        {
            return;
        }

        DismissActiveToast();
    }

    private void OnDisconnected(string? _)
    {
        Interlocked.Increment(ref _session);
        DispatchOnGameThread(() =>
        {
            _serverConfig = null;
            _deliveredNoticeKeys.Clear();
            LastAppliedNotice = null;
            LastToastId = null;
            UnbindMirrorControl();
            DisposeLeagueCardTooltips();
            DismissActiveToast();
            _leagueIds.Clear();
            ResetCreationSelection();
        });
    }

    private static bool ValidText(string? value) =>
        value is { Length: > 0 and <= 128 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private void HandleConfigSync(SkipCampaignConfigSync config)
    {
        if (_unloading || config is null || config.StartingLevel is < 1 or > 100
            || !ValidText(config.StartingAreaId) || !ValidText(config.StartingAreaName))
        {
            return;
        }

        _serverConfig = config;
        SetOptIn(_optIn);
    }

    private void HandleAppliedNotice(SkipCampaignAppliedNotice notice)
    {
        if (_unloading || _context is null || notice is null || notice.StartingLevel is < 1 or > 100
            || !ValidText(notice.CharacterName) || !ValidText(notice.League) || !ValidText(notice.StartingAreaId)
            || (notice.StartingAreaName is not null && !ValidText(notice.StartingAreaName))
            || (notice.CharacterId is not null && (!Guid.TryParseExact(notice.CharacterId, "D", out var id) || id == Guid.Empty)))
        {
            return;
        }

        string dedupeKey = !string.IsNullOrWhiteSpace(notice.CharacterId)
            ? notice.CharacterId.Trim()
            : $"{notice.League}:{notice.CharacterName}";
        if (!_deliveredNoticeKeys.Add(dedupeKey))
        {
            return;
        }

        LastAppliedNotice = notice;
        string townName = !string.IsNullOrWhiteSpace(notice.StartingAreaName)
            ? notice.StartingAreaName.Trim()
            : SkipCampaignProtocol.FormatAreaDisplayName(notice.StartingAreaId);
        string toastBody = SkipCampaignClientLang.T(
            string.Create(CultureInfo.InvariantCulture, $"Level {notice.StartingLevel} · {townName}\nDetails posted to chat."),
            string.Create(CultureInfo.InvariantCulture, $"等级 {notice.StartingLevel} · {townName}\n详情已发送到聊天框。"));

        DismissActiveToast();
        try
        {
            ulong toastId = _context.Game.Toasts.Show(
                SkipCampaignClientLang.T("Campaign Skipped", "已跳过剧情"),
                toastBody,
                ToastSeverity.Success,
                TimeSpan.FromSeconds(ArrivalToastDurationSeconds));
            _activeToastId = toastId;
            LastToastId = toastId;
        }
        catch (Exception ex)
        {
            _context.Logger.Warn($"Could not display arrival toast ({ex.Message}); summary remains in chat.");
        }
    }

    private void DismissActiveToast()
    {
        ulong? toastId = _activeToastId;
        _activeToastId = null;
        if (toastId.HasValue && _context is not null)
        {
            try
            {
                _context.Game.Toasts.Dismiss(toastId.Value);
            }
            catch
            {
            }
        }
    }

    private void ResetCreationSelection()
    {
        _submittedName = _submittedLeague = null;
        SetOptIn(false);
        _leagueIds.Clear();
    }

    private void BindAndSyncMirrorControl()
    {
        if (_context is null || _context.Game.Screens.CurrentPreGameScreen != PreGameScreen.CreateCharacter)
        {
            UnbindMirrorControl();
            return;
        }

        IUiControl? control = _barAttachment is { IsAttached: true } ? _barAttachment.Control : null;
        if (ReferenceEquals(control, _boundBarControl))
        {
            if (control is not null)
            {
                EnsureMirrorControlPositioned(control);
            }

            SyncMirrorControlState();
            return;
        }

        UnbindMirrorControl();
        if (control is null)
        {
            return;
        }

        _boundBarControl = control;
        EnsureMirrorControlPositioned(control);

        _mirrorCheckBox = control.Find<ICheckBox>(SkipCampaignProtocol.CreateCharacterCheckBoxId);
        _mirrorStatusLabel = control.Find<ILabel>(SkipCampaignProtocol.CreateCharacterStatusLabelId);
        _mirrorWarningLabel = control.Find<ILabel>(SkipCampaignProtocol.CreateCharacterWarningLabelId);

        if (_mirrorCheckBox is not null)
        {
            _mirrorCheckBox.Text = SkipCampaignClientLang.T("Skip Campaign", "跳过剧情");
            _mirrorCheckBox.CheckedChanged += OnMirrorCheckBoxChanged;
            ApplyWarmGoldCheckBoxColor(_mirrorCheckBox);
        }

        try
        {
            _barTooltipBinding = _context.Game.Tooltips.AttachTooltip(control, BuildCreationTooltip);
        }
        catch
        {
        }

        SyncMirrorControlState();
    }

    private void EnsureMirrorControlPositioned(IUiControl control)
    {
        // Always size BEFORE positioning so centered offset measurement uses the final 760x76 VU footprint.
        UiRect rect = control.Rect;
        if (Math.Abs(rect.Width - CreateCharacterBarWidth) > 0.5f ||
            Math.Abs(rect.Height - CreateCharacterBarHeight) > 0.5f)
        {
            control.SetSize(CreateCharacterBarWidth, CreateCharacterBarHeight);
            control.UpdateLayout();
            rect = control.Rect;
        }

        UiRect parentRect = control.Parent?.Rect ?? default;
        if (parentRect.Width <= 0f || parentRect.Height <= 0f)
        {
            return;
        }

        float targetX = MathF.Round(parentRect.X + ((parentRect.Width - CreateCharacterBarWidth) / 2f));
        float targetY = MathF.Round(parentRect.Height < 600f && parentRect.Y >= CreateCharacterBarHeight + CreateCharacterBarGapAboveParent
            ? parentRect.Y - CreateCharacterBarHeight - CreateCharacterBarGapAboveParent
            : Math.Max(0f, parentRect.Y + parentRect.Height - 218f - CreateCharacterBarHeight - CreateCharacterBarGapAboveParent));

        if (Math.Abs(rect.X - targetX) > PositionToleranceVu ||
            Math.Abs(rect.Y - targetY) > PositionToleranceVu)
        {
            // SetPosition is relative to the native anchor. Measure it after sizing.
            control.SetPosition(0, 0);
            control.UpdateLayout();
            UiRect origin = control.Rect;
            control.SetPosition(MathF.Round(targetX - origin.X), MathF.Round(targetY - origin.Y));
            control.UpdateLayout();
        }
    }

    private void UnbindMirrorControl()
    {
        if (_mirrorCheckBox is not null)
        {
            _mirrorCheckBox.CheckedChanged -= OnMirrorCheckBoxChanged;
            _mirrorCheckBox = null;
        }

        if (_barTooltipBinding is not null)
        {
            try
            {
                _barTooltipBinding.Dispose();
            }
            catch
            {
            }

            _barTooltipBinding = null;
        }

        _mirrorStatusLabel = null;
        _mirrorWarningLabel = null;
        _boundBarControl = null;
    }

    private void DisposeLeagueCardTooltips()
    {
        foreach (IDisposable binding in _leagueCardTooltips)
        {
            try
            {
                binding.Dispose();
            }
            catch
            {
            }
        }

        _leagueCardTooltips.Clear();
    }

    private void OnMirrorCheckBoxChanged(bool isChecked)
    {
        if (_unloading || _syncingUi || _context?.Game.Screens.CurrentPreGameScreen != PreGameScreen.CreateCharacter)
        {
            return;
        }

        SetOptIn(isChecked);
    }

    private void SetOptIn(bool isChecked)
    {
        isChecked &= _serverConfig is not { Enabled: false };
        _optIn = isChecked;
        _syncingUi = true;
        try
        {
            foreach (string leagueId in _leagueIds)
            {
                _leagueModeReg?.SetChecked(leagueId, isChecked);
            }
        }
        finally
        {
            _syncingUi = false;
        }

        SyncMirrorControlState();
    }

    private void SyncMirrorControlState()
    {
        if (_mirrorCheckBox is not null)
        {
            _syncingUi = true;
            try
            {
                if (_mirrorCheckBox.IsChecked != _optIn)
                {
                    _mirrorCheckBox.IsChecked = _optIn;
                }
            }
            finally
            {
                _syncingUi = false;
            }
        }

        if (_mirrorStatusLabel is not null)
        {
            if (_optIn)
            {
                _mirrorStatusLabel.Text = SkipCampaignClientLang.T(
                    string.Create(CultureInfo.InvariantCulture, $"{GetEffectiveAreaName()} · Lv {GetEffectiveLevel()}"),
                    string.Create(CultureInfo.InvariantCulture, $"{GetEffectiveAreaName()} · 等级 {GetEffectiveLevel()}"));
                _mirrorStatusLabel.ForegroundColor = WarmGoldColorExpr;
            }
            else
            {
                _mirrorStatusLabel.Text = _serverConfig is { Enabled: false } ? SkipCampaignClientLang.T("Skip disabled by server", "服务器已禁用跳过功能") : SkipCampaignClientLang.T("Normal Start · Act 1", "正常开始 · 第一章");
                _mirrorStatusLabel.ForegroundColor = MutedLabelColorExpr;
            }
        }

        if (_mirrorWarningLabel is not null)
        {
            if (_optIn)
            {
                _mirrorWarningLabel.Text = SkipCampaignClientLang.T("Starts without equipment", "无装备开局");
                _mirrorWarningLabel.ForegroundColor = WarningAmberColorExpr;
            }
            else
            {
                _mirrorWarningLabel.Text = SkipCampaignClientLang.T("Applies to next character", "对下一个角色生效");
                _mirrorWarningLabel.ForegroundColor = MutedLabelColorExpr;
            }
        }
    }

    private TooltipContent BuildCreationTooltip()
    {
        string dest = _serverConfig switch
        {
            { Enabled: false } => SkipCampaignClientLang.T("Skip disabled by server.", "服务器已禁用跳过功能。"),
            null => SkipCampaignClientLang.T("Default: Karui Shores · Level 68. Server settings may differ.", "默认：卡鲁海岸 · 68 级。服务器设置可能不同。"),
            _ => SkipCampaignClientLang.T($"Destination: {GetEffectiveAreaName()} · Level {GetEffectiveLevel()}", $"目的地：{GetEffectiveAreaName()} · 等级 {GetEffectiveLevel()}"),
        };
        return TooltipContent.FromLines(
            SkipCampaignClientLang.T("Skip Campaign", "跳过剧情"),
            [
                new TooltipLine(_serverConfig is { RequireLeagueCompletion: true }
                    ? SkipCampaignClientLang.T("Requires a completed character in this league.", "需要在本联盟中有一个已通关剧情的角色。")
                    : SkipCampaignClientLang.T("Applies to your next created character across all leagues.", "对你接下来创建的下一个角色生效（跨所有联盟）。"), RgbaColor: CreamBodyRgba),
                new TooltipLine(dest, Color: WarmGoldColorExpr, RgbaColor: WarmGoldRgba),
                new TooltipLine(SkipCampaignClientLang.T("Starts without equipment (no weapon, gem, flasks, or scrolls).", "无装备开局（没有武器、宝石、药剂或卷轴）。"), Color: WarningAmberColorExpr, RgbaColor: WarningAmberRgba),
            ],
            titleColor: WarmGoldColorExpr);
    }

    private static string FormatStaticTooltipSummary() =>
        SkipCampaignClientLang.T("Applies to your next character. Destination and eligibility depend on server settings. Starts without equipment.", "对你下一个角色生效。目的地与资格取决于服务器设置。无装备开局。");

    private string GetEffectiveAreaName() => _serverConfig?.StartingAreaName ?? SkipCampaignClientLang.T("Default: Karui Shores", "默认：卡鲁海岸");

    private int GetEffectiveLevel() => _serverConfig?.StartingLevel ?? SkipCampaignProtocol.DefaultStartingLevel;

    private static bool IsSkipCampaignCheckBox(IUiControl control)
    {
        if (string.Equals(control.Text?.Trim(), SkipCampaignProtocol.CheckboxCaption, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (IUiControl child in control.GetChildren())
        {
            if (child is ILabel label &&
                string.Equals(label.Text?.Trim(), SkipCampaignProtocol.CheckboxCaption, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void ApplyWarmGoldCheckBoxColor(IUiControl checkBox)
    {
        foreach (IUiControl child in checkBox.GetChildren())
        {
            if (child is ILabel label)
            {
                label.ForegroundColor = WarmGoldColorExpr;
            }
        }
    }

    private void DispatchOnGameThread(Action action)
    {
        int session = Volatile.Read(ref _session);
        IClientContext? context = _context;
        if (_unloading || context is null)
        {
            return;
        }

        if (context.Scheduler.IsOnGameThread)
        {
            action();
            return;
        }

        context.Scheduler.RunOnGameThread(() =>
        {
            if (_unloading || !ReferenceEquals(_context, context) || session != Volatile.Read(ref _session)) return;
            action();
        });
    }
}
