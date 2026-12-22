using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using GameServer.Core.Protocol.Instance;

namespace LocalExile.Mods.SkipCampaign;

/// <summary>
/// Zero-dependency, collectible-ALC-safe LECE <c>HostRuleset</c> (<c>0xA0</c>) <c>NMOD</c>/<c>NMCK</c> envelope transport
/// over <c>S→C 0x02C9</c> / <c>C→S 0x02CA</c>. Uses <see cref="Utf8JsonWriter"/> and <see cref="JsonDocument"/>
/// directly so <c>System.Text.Json</c> never caches mod types in a collectible <c>AssemblyLoadContext</c>, and
/// coordinates handshakes with co-loaded mods and <c>GatewayBridgeBus</c> through the shared AppDomain bus slot.
/// </summary>
internal sealed class NativeBridgeProtocol
{
    public const byte HostRulesetId = 0xA0;
    public const uint EnvelopeMagic = 0x4E4D4F44u; // "NMOD"
    public const uint ChunkMagic = 0x4E4D434Bu;    // "NMCK"
    public const ushort ProtocolVersion = 1;
    public const ushort ChunkVersion = 1;
    public const int ChunkHeaderBytes = 22;
    public const int MaxRulesetPayloadBytes = 0xFFFF;
    public const int DefaultHostRulesetChunkPayloadBytes = 60_000;
    public const int DefaultMaxReassembledBytes = 256 * 1024;
    public const string SystemChannel = "__host";
    public const string ModChannel = SkipCampaignProtocol.ChannelName;
    public const string ClientHandshakeType = "ClientHandshake";
    public const string ServerHandshakeType = "ServerHandshake";

    private const string GatewayBusDomainKey = "LocalExile.NativeMods.GatewayBus.v1";
    private const string BusParticipantsKey = "participants";
    private const string BusHandshakesKey = "handshakes";
    private const string BusLiteRepliesKey = "lite_handshake_replies";
    private const int MaxBusEntries = 4096;
    private const int MaxPendingNotices = 256;
    private static readonly TimeSpan PendingNoticeTtl = TimeSpan.FromMinutes(10);

    public sealed class ClientStatus
    {
        public bool HasNativeHost;
        public bool HasSkipCampaignPlugin;
        public bool ConfigSynced;
        internal ChunkReassembler Reassembler { get; } = new(DefaultMaxReassembledBytes);
    }

    private sealed class PendingArrivalEntry(
        SkipCampaignAppliedNotice notice,
        bool sendChatSummary,
        bool requireDestinationMatch,
        DateTimeOffset queuedUtc)
    {
        public SkipCampaignAppliedNotice Notice { get; } = notice;
        public bool SendChatSummary { get; set; } = sendChatSummary;
        public bool SendToast { get; set; } = true;
        public bool RequireDestinationMatch { get; } = requireDestinationMatch;
        public DateTimeOffset QueuedUtc { get; } = queuedUtc;
    }

    internal sealed class ChunkReassembler(int maxReassembledBytes)
    {
        private sealed class Transfer(ushort totalChunks, int totalBytes, long nowTicks)
        {
            public ushort TotalChunks { get; } = totalChunks;
            public int TotalBytes { get; } = totalBytes;
            public byte[]?[] Chunks { get; } = new byte[]?[totalChunks];
            public int ReceivedCount;
            public long ReceivedBytes;
            public long LastTicks = nowTicks;
        }

        private const int MaxPendingTransfers = 4;
        private static readonly long TimeoutTicks = TimeSpan.FromSeconds(30).Ticks;
        private readonly Dictionary<uint, Transfer> _transfers = [];
        private readonly Lock _gate = new();

        public bool TryFeedChunk(ReadOnlyMemory<byte> chunkFrame, out byte[]? reassembled)
        {
            reassembled = null;
            if (!TryDecodeChunkFrame(
                    chunkFrame,
                    maxReassembledBytes,
                    out uint transferId,
                    out ushort chunkIndex,
                    out ushort totalChunks,
                    out uint totalBytes,
                    out ReadOnlyMemory<byte> data))
            {
                return false;
            }

            long now = DateTime.UtcNow.Ticks;
            lock (_gate)
            {
                long cutoff = now - TimeoutTicks;
                foreach (uint expiredId in _transfers.Where(kv => kv.Value.LastTicks < cutoff).Select(kv => kv.Key).ToArray())
                {
                    _transfers.Remove(expiredId);
                }

                if (!_transfers.TryGetValue(transferId, out Transfer? transfer))
                {
                    if (_transfers.Count >= MaxPendingTransfers)
                    {
                        return false;
                    }

                    transfer = new Transfer(totalChunks, (int)totalBytes, now);
                    _transfers[transferId] = transfer;
                }
                else if (transfer.TotalChunks != totalChunks || transfer.TotalBytes != (int)totalBytes)
                {
                    _transfers.Remove(transferId);
                    return false;
                }

                transfer.LastTicks = now;
                if (transfer.Chunks[chunkIndex] is { } dup)
                {
                    if (data.Span.SequenceEqual(dup)) return true;
                    _transfers.Remove(transferId);
                    return false;
                }

                if (transfer.ReceivedBytes + data.Length > transfer.TotalBytes)
                {
                    _transfers.Remove(transferId);
                    return false;
                }

                transfer.Chunks[chunkIndex] = data.ToArray();
                transfer.ReceivedCount++;
                transfer.ReceivedBytes += data.Length;

                if (transfer.ReceivedCount < transfer.TotalChunks)
                {
                    return true;
                }

                _transfers.Remove(transferId);
                if (transfer.ReceivedBytes != transfer.TotalBytes)
                {
                    return false;
                }

                byte[] merged = new byte[transfer.TotalBytes];
                int offset = 0;
                for (int i = 0; i < transfer.TotalChunks; i++)
                {
                    byte[] part = transfer.Chunks[i]!;
                    Buffer.BlockCopy(part, 0, merged, offset, part.Length);
                    offset += part.Length;
                }

                reassembled = merged;
                return true;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _transfers.Clear();
            }
        }
    }

    private readonly Func<SkipCampaignConfigSync?>? _getConfigSync;
    private readonly ConditionalWeakTable<Player, ClientStatus> _clients = new();
    private readonly ConcurrentDictionary<string, PendingArrivalEntry> _pendingNotices = new(StringComparer.OrdinalIgnoreCase);
    private long _sequence;
    private uint _transferId;

    public NativeBridgeProtocol(Func<SkipCampaignConfigSync?>? getConfigSync = null)
    {
        _getConfigSync = getConfigSync;
    }

    public ClientStatus? StatusOf(Player player) => TryGetOrHydrateStatus(player);

    public bool IsPluginReady(Player player) =>
        TryGetOrHydrateStatus(player) is { HasSkipCampaignPlugin: true };

    public void QueueNotice(
        Guid? characterId,
        string? characterName,
        SkipCampaignAppliedNotice notice,
        bool deferChatSummary = false,
        bool requireDestinationMatch = true)
    {
        string? key = BuildCharacterKey(characterId, characterName);
        if (key is null)
        {
            return;
        }

        PruneExpiredNoticesIfNeeded();
        if (_pendingNotices.Count >= MaxPendingNotices && !_pendingNotices.ContainsKey(key)) return;
        _pendingNotices[key] = new PendingArrivalEntry(notice, deferChatSummary, requireDestinationMatch, DateTimeOffset.UtcNow);
    }

    private bool IsReadyForDelivery(Player player, PendingArrivalEntry entry)
    {
        if (player.Closed || player.LeavingArea || !player.Connection.PlayerSent)
            return false;
        if (DateTimeOffset.UtcNow - entry.QueuedUtc > PendingNoticeTtl)
            return false;
        if (entry.RequireDestinationMatch
            && !string.IsNullOrWhiteSpace(entry.Notice.StartingAreaId)
            && !string.Equals(player.Layout.Id, entry.Notice.StartingAreaId, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    /// <summary>
    /// Returns and clears the deferred chat summary notice for <paramref name="player"/> only after completed
    /// arrival at the target destination, while retaining the binary toast notice independently.
    /// </summary>
    public SkipCampaignAppliedNotice? TakeDeferredChatSummary(Player player)
    {
        string? key = BuildCharacterKey(player.Character.Id, player.Character.Name);
        if (key is null || !_pendingNotices.TryGetValue(key, out PendingArrivalEntry? entry))
        {
            return null;
        }

        if (DateTimeOffset.UtcNow - entry.QueuedUtc > PendingNoticeTtl)
        {
            _pendingNotices.TryRemove(new KeyValuePair<string, PendingArrivalEntry>(key, entry));
            return null;
        }

        if (!entry.SendChatSummary || !IsReadyForDelivery(player, entry))
        {
            return null;
        }

        lock (entry)
        {
            if (!entry.SendChatSummary)
                return null;
            entry.SendChatSummary = false;
            if (!entry.SendToast)
                _pendingNotices.TryRemove(new KeyValuePair<string, PendingArrivalEntry>(key, entry));
            return entry.Notice;
        }
    }

    /// <summary>
    /// Delivers any queued arrival toast for <paramref name="player"/> only after completed arrival at the
    /// target destination and verified plugin readiness, without discarding an undelivered chat summary.
    /// </summary>
    public async Task<bool> TryDeliverQueuedNoticeAsync(Player player)
    {
        if (!IsPluginReady(player))
        {
            return false;
        }

        string? key = BuildCharacterKey(player.Character.Id, player.Character.Name);
        if (key is null || !_pendingNotices.TryGetValue(key, out PendingArrivalEntry? queued))
        {
            return false;
        }

        if (DateTimeOffset.UtcNow - queued.QueuedUtc > PendingNoticeTtl)
        {
            _pendingNotices.TryRemove(new KeyValuePair<string, PendingArrivalEntry>(key, queued));
            return false;
        }

        if (!IsReadyForDelivery(player, queued))
        {
            return false;
        }

        lock (queued)
        {
            if (!queued.SendToast)
                return false;
            queued.SendToast = false;
            if (!queued.SendChatSummary)
                _pendingNotices.TryRemove(new KeyValuePair<string, PendingArrivalEntry>(key, queued));
        }

        await SendAppliedNoticeAsync(player, queued.Notice).ConfigureAwait(false);
        return true;
    }

    public async Task EnsureConfigSyncedAsync(Player player)
    {
        if (player.Closed || player.LeavingArea || _getConfigSync is null)
        {
            return;
        }

        ClientStatus? status = TryGetOrHydrateStatus(player);
        if (status is not { HasSkipCampaignPlugin: true } || status.ConfigSynced)
        {
            return;
        }

        if (_getConfigSync() is { } cfg)
        {
            status.ConfigSynced = true;
            await SendConfigSyncAsync(player, cfg).ConfigureAwait(false);
        }
    }

    public void Remove(Player player)
    {
        if (_clients.TryGetValue(player, out ClientStatus? status))
        {
            status.Reassembler.Clear();
            _clients.Remove(player);
        }

        if (status is { HasNativeHost: true })
        {
            ClearClientFromBus(ResolveConnectionKey(player));
        }
    }

    public void Clear()
    {
        foreach (KeyValuePair<Player, ClientStatus> kv in _clients)
        {
            kv.Value.Reassembler.Clear();
            if (kv.Value.HasNativeHost) ClearClientFromBus(ResolveConnectionKey(kv.Key));
        }

        _clients.Clear();
        _pendingNotices.Clear();
    }

    /// <summary>
    /// Observes incoming <c>C→S 0x02CA</c> packets for ruleset <c>0xA0</c>. Always returns <c>false</c> for
    /// <c>__host</c> <c>ClientHandshake</c> frames and incomplete <c>NMCK</c> chunks so co-loaded mods and any
    /// external <c>GatewayBridgeBus</c> receive them as well.
    /// </summary>
    public async Task<bool> TryHandleRulesetActionAsync(Player player, byte[] message)
    {
        if (player.Closed || player.LeavingArea || InstanceRulesets.ActionLength(message) != message.Length)
            return false;
        byte row;
        byte[] payload;
        try { (row, payload) = InstanceRulesets.ReadAction(message); }
        catch (InvalidDataException) { return false; }

        if (row != HostRulesetId) return false;

        ReadOnlyMemory<byte> frameMemory = payload;
        ClientStatus status = _clients.GetOrCreateValue(player);
        if (IsChunkFrame(frameMemory.Span))
        {
            if (!status.Reassembler.TryFeedChunk(frameMemory, out byte[]? reassembled) || reassembled is null)
            {
                return false;
            }

            frameMemory = reassembled;
        }

        if (!TryDecodeEnvelope(frameMemory.Span, out string channel, out string messageType, out string payloadJson, out long clientSeq))
        {
            return false;
        }

        if (!string.Equals(channel, SystemChannel, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(messageType, ClientHandshakeType, StringComparison.Ordinal))
        {
            return false;
        }

        if (!TryParseHandshake(payloadJson, out bool hasPlugin)) return false;
        status.HasNativeHost = true;
        status.HasSkipCampaignPlugin = hasPlugin;
        status.ConfigSynced = false;

        string connKey = ResolveConnectionKey(player);
        CacheHandshakeOnBus(connKey, frameMemory.ToArray(), isChatFallback: false);

        if (ShouldSendServerHandshakeReply(connKey, clientSeq))
        {
            string handshakeJson = SerializeServerHandshakeJson();
            await SendEnvelopeAsync(player, SystemChannel, ServerHandshakeType, handshakeJson,
                "0x02c9 LECE ServerHandshake (0xA0)").ConfigureAwait(false);
        }

        if (hasPlugin)
        {
            await EnsureConfigSyncedAsync(player).ConfigureAwait(false);
            await TryDeliverQueuedNoticeAsync(player).ConfigureAwait(false);
        }

        return false;
    }

    public Task SendAppliedNoticeAsync(Player player, SkipCampaignAppliedNotice notice)
    {
        if (player.Closed || player.LeavingArea) return Task.CompletedTask;
        string json = SerializeAppliedNoticeJson(notice);
        return SendEnvelopeAsync(player, ModChannel, SkipCampaignProtocol.AppliedNoticeMessageType, json,
            $"0x02c9 skip-campaign notice ({notice.CharacterName} Lv.{notice.StartingLevel} {notice.StartingAreaId})");
    }

    public Task SendConfigSyncAsync(Player player, SkipCampaignConfigSync config)
    {
        if (player.Closed || player.LeavingArea) return Task.CompletedTask;
        string json = SerializeConfigSyncJson(config);
        return SendEnvelopeAsync(player, ModChannel, SkipCampaignProtocol.ConfigSyncMessageType, json,
            $"0x02c9 skip-campaign config ({config.StartingAreaId} Lv.{config.StartingLevel})");
    }

    private async Task SendEnvelopeAsync(Player player, string channel, string messageType, string payloadJson, string log)
    {
        if (player.Closed || player.LeavingArea) return;
        long seq = Interlocked.Increment(ref _sequence);
        byte[] frame = EncodeEnvelope(channel, messageType, payloadJson, seq);

        try
        {
            if (frame.Length <= MaxRulesetPayloadBytes)
            {
                byte[] packet = InstanceRulesets.Data(HostRulesetId, frame);
                await Program.Send(player, packet, log).ConfigureAwait(false);
                return;
            }

            byte[][] chunks = SplitEnvelopeBytes(frame, NextTransferId(), DefaultHostRulesetChunkPayloadBytes);
            for (int i = 0; i < chunks.Length; i++)
            {
                if (player.Closed || player.LeavingArea) return;
                byte[] packet = InstanceRulesets.Data(HostRulesetId, chunks[i]);
                await Program.Send(player, packet, $"{log} chunk {i + 1}/{chunks.Length}").ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore transient send errors during disconnect or unload.
        }
    }

    private ClientStatus? TryGetOrHydrateStatus(Player player)
    {
        if (_clients.TryGetValue(player, out ClientStatus? existing) && existing.HasNativeHost)
        {
            return existing;
        }

        string connKey = ResolveConnectionKey(player);
        if (TryGetCachedHandshakeFromBus(connKey, out byte[] rawBytes) &&
            TryDecodeEnvelope(rawBytes, out string channel, out string messageType, out string payloadJson, out _) &&
            string.Equals(channel, SystemChannel, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(messageType, ClientHandshakeType, StringComparison.Ordinal) &&
            TryParseHandshake(payloadJson, out bool hasPlugin))
        {
            ClientStatus hydrated = _clients.GetOrCreateValue(player);
            hydrated.HasNativeHost = true;
            hydrated.HasSkipCampaignPlugin = hasPlugin;
            return hydrated;
        }

        return existing;
    }

    private static string ResolveConnectionKey(Player player)
    {
        string connId = Client.For(player).ConnectionId;
        if (!string.IsNullOrWhiteSpace(connId))
        {
            return connId;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{player.Connection.Remote}#{player.Id}");
    }

    private static string? BuildCharacterKey(Guid? characterId, string? characterName)
    {
        if (characterId is { } id && id != Guid.Empty)
        {
            return id.ToString("N");
        }

        if (!string.IsNullOrWhiteSpace(characterName))
        {
            return $"name:{characterName.Trim().ToLowerInvariant()}";
        }

        return null;
    }

    private void PruneExpiredNoticesIfNeeded()
    {
        if (_pendingNotices.Count < MaxPendingNotices)
        {
            return;
        }

        DateTimeOffset cutoff = DateTimeOffset.UtcNow - PendingNoticeTtl;
        foreach (KeyValuePair<string, PendingArrivalEntry> kv in _pendingNotices)
        {
            if (kv.Value.QueuedUtc < cutoff)
            {
                _pendingNotices.TryRemove(kv.Key, out _);
            }
        }
    }

    private static ConcurrentDictionary<string, object> GetOrCreateBusState()
    {
        if (AppDomain.CurrentDomain.GetData(GatewayBusDomainKey) is ConcurrentDictionary<string, object> existing)
        {
            return existing;
        }

        lock (AppDomain.CurrentDomain)
        {
            if (AppDomain.CurrentDomain.GetData(GatewayBusDomainKey) is ConcurrentDictionary<string, object> lockedExisting)
            {
                return lockedExisting;
            }

            var created = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
            created[BusParticipantsKey] = new ConcurrentDictionary<string, object[]>(StringComparer.Ordinal);
            created["counter"] = new long[1];
            created[BusHandshakesKey] = new ConcurrentDictionary<string, object[]>(StringComparer.Ordinal);
            created[BusLiteRepliesKey] = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            AppDomain.CurrentDomain.SetData(GatewayBusDomainKey, created);
            return created;
        }
    }

    private static bool ShouldSendServerHandshakeReply(string connectionKey, long clientHandshakeSeq)
    {
        ConcurrentDictionary<string, object> state = GetOrCreateBusState();
        if (state.TryGetValue(BusParticipantsKey, out object? rawParticipants) &&
            rawParticipants is ConcurrentDictionary<string, object[]> participants &&
            !participants.IsEmpty)
        {
            return false;
        }

        var replies = (ConcurrentDictionary<string, long>)state.GetOrAdd(
            BusLiteRepliesKey,
            static _ => new ConcurrentDictionary<string, long>(StringComparer.Ordinal));

        if (replies.Count >= MaxBusEntries)
        {
            long cutoff = DateTime.UtcNow.AddMinutes(-5).Ticks;
            foreach (KeyValuePair<string, long> kv in replies)
            {
                if (kv.Value < cutoff)
                {
                    replies.TryRemove(kv.Key, out _);
                }
            }
        }

        string dedupeKey = string.Create(CultureInfo.InvariantCulture, $"{connectionKey}|{HostRulesetId}|{clientHandshakeSeq}");
        long nowTicks = DateTime.UtcNow.Ticks;
        long dedupeWindowTicks = TimeSpan.FromMilliseconds(500).Ticks;

        while (true)
        {
            if (replies.TryGetValue(dedupeKey, out long previousTicks))
            {
                if (nowTicks - previousTicks < dedupeWindowTicks)
                {
                    return false;
                }

                if (replies.TryUpdate(dedupeKey, nowTicks, previousTicks))
                {
                    return true;
                }
            }
            else if (replies.Count >= MaxBusEntries) return false;
            else if (replies.TryAdd(dedupeKey, nowTicks))
            {
                return true;
            }
        }
    }

    private static void CacheHandshakeOnBus(string connectionKey, byte[] rawEnvelopeBytes, bool isChatFallback)
    {
        if (string.IsNullOrWhiteSpace(connectionKey) || rawEnvelopeBytes.Length == 0)
        {
            return;
        }

        ConcurrentDictionary<string, object> state = GetOrCreateBusState();
        var handshakes = (ConcurrentDictionary<string, object[]>)state.GetOrAdd(
            BusHandshakesKey,
            static _ => new ConcurrentDictionary<string, object[]>(StringComparer.Ordinal));

        if (handshakes.Count >= MaxBusEntries)
        {
            long cutoff = DateTime.UtcNow.AddHours(-24).Ticks;
            foreach (KeyValuePair<string, object[]> kv in handshakes)
            {
                if (kv.Value.Length >= 4 && kv.Value[3] is long ts && ts < cutoff)
                {
                    handshakes.TryRemove(kv.Key, out _);
                }
            }
        }

        if (handshakes.Count >= MaxBusEntries && !handshakes.ContainsKey(connectionKey)) return;

        // Exact 4-slot BCL layout shared with GatewayBridgeBus and ServerBridgeLite:
        // [rulesetId, envelopeBytes, isChatFallback, utcTicks]
        handshakes[connectionKey] = [HostRulesetId, rawEnvelopeBytes, isChatFallback, DateTime.UtcNow.Ticks];
    }

    private static bool TryGetCachedHandshakeFromBus(string connectionKey, out byte[] rawEnvelopeBytes)
    {
        rawEnvelopeBytes = [];
        if (string.IsNullOrWhiteSpace(connectionKey) ||
            AppDomain.CurrentDomain.GetData(GatewayBusDomainKey) is not ConcurrentDictionary<string, object> state ||
            !state.TryGetValue(BusHandshakesKey, out object? rawMap) ||
            rawMap is not ConcurrentDictionary<string, object[]> handshakes ||
            !handshakes.TryGetValue(connectionKey, out object[]? entry) ||
            entry.Length < 4)
        {
            return false;
        }

        if (entry[0] is not byte cachedRuleset || entry[2] is not bool cachedChat
            || (!cachedChat && cachedRuleset != HostRulesetId))
        {
            return false;
        }

        if (entry[1] is not byte[] bytes || bytes.Length == 0)
        {
            return false;
        }

        rawEnvelopeBytes = bytes;
        return true;
    }

    private static void ClearClientFromBus(string connectionKey)
    {
        if (string.IsNullOrWhiteSpace(connectionKey) ||
            AppDomain.CurrentDomain.GetData(GatewayBusDomainKey) is not ConcurrentDictionary<string, object> state)
        {
            return;
        }

        // A full bridge owns the shared handshake while it is registered.
        if (state.TryGetValue(BusParticipantsKey, out object? participants)
            && participants is ConcurrentDictionary<string, object[]> { IsEmpty: false }) return;

        if (state.TryGetValue(BusHandshakesKey, out object? rawHandshakes) &&
            rawHandshakes is ConcurrentDictionary<string, object[]> handshakes)
        {
            handshakes.TryRemove(connectionKey, out _);
        }

        if (state.TryGetValue(BusLiteRepliesKey, out object? rawReplies) &&
            rawReplies is ConcurrentDictionary<string, long> replies)
        {
            string prefix = $"{connectionKey}|";
            foreach (string replyKey in replies.Keys)
            {
                if (replyKey.StartsWith(prefix, StringComparison.Ordinal))
                {
                    replies.TryRemove(replyKey, out _);
                }
            }
        }
    }

    // A handshake advertises presentation capabilities only. It never authorizes a grant.
    internal static bool TryParseHandshake(string json, out bool hasPlugin)
    {
        hasPlugin = false;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("protocolVersion", out var version)
                || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int protocol)
                || protocol != ProtocolVersion
                || !root.TryGetProperty("installedMods", out var mods) || mods.ValueKind != JsonValueKind.Array)
                return false;

            bool found = false;
            foreach (JsonElement entry in mods.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("id", out var id)
                    || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())) return false;
                found |= string.Equals(id.GetString(), SkipCampaignProtocol.ModId, StringComparison.OrdinalIgnoreCase);
            }
            hasPlugin = found;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string SerializeServerHandshakeJson()
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("serverVersion", "LocalExile-3.29.3d");
            w.WriteString("bridgeVersion", "1.6.11");
            w.WriteNumber("protocolVersion", ProtocolVersion);
            w.WriteNumber("hostRulesetId", HostRulesetId);
            w.WriteNumber("preferredTransport", 1); // NetTransportKind.HostRuleset
            w.WriteStartArray("requiredMods");
            w.WriteEndArray();
            w.WriteStartArray("serverCapabilities");
            w.WriteStringValue("ruleset.0x2c9");
            w.WriteStringValue("transport.chunking");
            w.WriteStringValue(ModChannel);
            w.WriteEndArray();
            w.WriteNull("expectedContentRowMapDigest");
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string SerializeAppliedNoticeJson(SkipCampaignAppliedNotice notice)
    {
        var buffer = new ArrayBufferWriter<byte>(320);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("characterName", notice.CharacterName);
            w.WriteString("league", notice.League);
            w.WriteString("startingAreaId", notice.StartingAreaId);
            w.WriteNumber("startingLevel", notice.StartingLevel);
            w.WriteNumber("waypointsGranted", notice.WaypointsGranted);
            w.WriteNumber("questFlagsApplied", notice.QuestFlagsApplied);
            w.WriteNumber("refundPoints", notice.RefundPoints);
            w.WriteNumber("ascendancyPointsEarned", notice.AscendancyPointsEarned);
            w.WriteNumber("goldGranted", notice.GoldGranted);
            w.WriteNumber("totalGold", notice.TotalGold);
            if (!string.IsNullOrWhiteSpace(notice.StartingAreaName))
            {
                w.WriteString("startingAreaName", notice.StartingAreaName);
            }
            if (!string.IsNullOrWhiteSpace(notice.CharacterId))
            {
                w.WriteString("characterId", notice.CharacterId);
            }
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string SerializeConfigSyncJson(SkipCampaignConfigSync config)
    {
        var buffer = new ArrayBufferWriter<byte>(192);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteBoolean("enabled", config.Enabled);
            w.WriteString("startingAreaId", config.StartingAreaId);
            w.WriteString("startingAreaName", config.StartingAreaName);
            w.WriteNumber("startingLevel", config.StartingLevel);
            w.WriteBoolean("requireLeagueCompletion", config.RequireLeagueCompletion);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static bool IsChunkFrame(ReadOnlySpan<byte> frame) =>
        frame.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(frame[..4]) == ChunkMagic;

    public static byte[] EncodeEnvelope(string channel, string messageType, string payloadJson, long sequence)
    {
        byte[] channelBytes = Encoding.UTF8.GetBytes(channel);
        byte[] typeBytes = Encoding.UTF8.GetBytes(messageType);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadJson);

        int totalLength = 4 + 2 + 2 + channelBytes.Length + 2 + typeBytes.Length + 4 + payloadBytes.Length + 8;
        byte[] buffer = new byte[totalLength];
        Span<byte> span = buffer;
        int offset = 0;

        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), EnvelopeMagic);
        offset += 4;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), ProtocolVersion);
        offset += 2;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), checked((ushort)channelBytes.Length));
        offset += 2;
        channelBytes.CopyTo(span.Slice(offset, channelBytes.Length));
        offset += channelBytes.Length;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), checked((ushort)typeBytes.Length));
        offset += 2;
        typeBytes.CopyTo(span.Slice(offset, typeBytes.Length));
        offset += typeBytes.Length;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), (uint)payloadBytes.Length);
        offset += 4;
        payloadBytes.CopyTo(span.Slice(offset, payloadBytes.Length));
        offset += payloadBytes.Length;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(offset, 8), sequence);

        return buffer;
    }

    public static bool TryDecodeEnvelope(
        ReadOnlySpan<byte> frame,
        out string channel,
        out string messageType,
        out string payloadJson,
        out long sequence)
    {
        channel = string.Empty;
        messageType = string.Empty;
        payloadJson = string.Empty;
        sequence = 0;

        if (frame.Length is < 22 or > DefaultMaxReassembledBytes) return false;
        int offset = 0;
        if (BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(offset, 4)) != EnvelopeMagic)
            return false;
        offset += 4;

        ushort version = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
        if (version != ProtocolVersion) return false;
        offset += 2;

        ushort channelLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
        offset += 2;
        if (offset + channelLen + 2 > frame.Length) return false;
        if (!System.Text.Unicode.Utf8.IsValid(frame.Slice(offset, channelLen))) return false;
        channel = Encoding.UTF8.GetString(frame.Slice(offset, channelLen));
        offset += channelLen;

        ushort typeLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
        offset += 2;
        if (offset + typeLen + 4 > frame.Length) return false;
        if (!System.Text.Unicode.Utf8.IsValid(frame.Slice(offset, typeLen))) return false;
        messageType = Encoding.UTF8.GetString(frame.Slice(offset, typeLen));
        offset += typeLen;

        uint payloadLen = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(offset, 4));
        offset += 4;
        // Compared as long: offset + payloadLen + 8 overflows an int for a huge length.
        if (payloadLen > int.MaxValue || offset + (long)payloadLen + 8 != frame.Length) return false;
        if (!System.Text.Unicode.Utf8.IsValid(frame.Slice(offset, (int)payloadLen))) return false;
        payloadJson = Encoding.UTF8.GetString(frame.Slice(offset, (int)payloadLen));
        offset += (int)payloadLen;

        sequence = BinaryPrimitives.ReadInt64BigEndian(frame.Slice(offset, 8));
        return true;
    }

    private static byte[][] SplitEnvelopeBytes(ReadOnlySpan<byte> encodedEnvelope, uint transferId, int maxChunkPayloadBytes)
    {
        int totalChunks = checked((int)(((long)encodedEnvelope.Length + maxChunkPayloadBytes - 1) / maxChunkPayloadBytes));
        var frames = new byte[totalChunks][];
        int offset = 0;
        for (int i = 0; i < totalChunks; i++)
        {
            int sliceLen = Math.Min(maxChunkPayloadBytes, encodedEnvelope.Length - offset);
            byte[] frame = new byte[ChunkHeaderBytes + sliceLen];
            Span<byte> span = frame;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(0, 4), ChunkMagic);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), ChunkVersion);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(6, 4), transferId);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(10, 2), (ushort)i);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(12, 2), (ushort)totalChunks);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(14, 4), (uint)encodedEnvelope.Length);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(18, 4), (uint)sliceLen);
            encodedEnvelope.Slice(offset, sliceLen).CopyTo(span.Slice(ChunkHeaderBytes));
            frames[i] = frame;
            offset += sliceLen;
        }

        return frames;
    }

    private static bool TryDecodeChunkFrame(
        ReadOnlyMemory<byte> frame,
        int maxReassembledBytes,
        out uint transferId,
        out ushort chunkIndex,
        out ushort totalChunks,
        out uint totalBytes,
        out ReadOnlyMemory<byte> data)
    {
        transferId = 0;
        chunkIndex = 0;
        totalChunks = 0;
        totalBytes = 0;
        data = ReadOnlyMemory<byte>.Empty;

        if (frame.Length < ChunkHeaderBytes) return false;
        ReadOnlySpan<byte> span = frame.Span;
        if (BinaryPrimitives.ReadUInt32BigEndian(span.Slice(0, 4)) != ChunkMagic ||
            BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2)) != ChunkVersion)
        {
            return false;
        }

        transferId = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(6, 4));
        chunkIndex = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(10, 2));
        totalChunks = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(12, 2));
        totalBytes = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(14, 4));
        uint chunkLen = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(18, 4));

        if (transferId == 0 ||
            totalChunks is 0 or > 256 || totalChunks > totalBytes ||
            chunkIndex >= totalChunks ||
            totalBytes == 0 ||
            totalBytes > (uint)maxReassembledBytes ||
            chunkLen == 0 ||
            chunkLen > totalBytes ||
            ChunkHeaderBytes + (long)chunkLen != frame.Length)
        {
            return false;
        }

        data = frame.Slice(ChunkHeaderBytes, (int)chunkLen);
        return true;
    }

    private uint NextTransferId()
    {
        uint id = Interlocked.Increment(ref _transferId);
        return id == 0 ? Interlocked.Increment(ref _transferId) : id;
    }
}
