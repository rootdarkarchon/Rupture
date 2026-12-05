using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Interactive;
using Fika.Core.Main.Players;
using Fika.Core.Main.GameMode;
using Fika.Core.Main.Utils;
using Fika.Core.Modding;
using Fika.Core.Modding.Events;
using Fika.Core.Networking;
using Fika.Core.Networking.LiteNetLib;
using Fika.Core.Networking.LiteNetLib.Utils;
using Fika.Core.Networking.Packets.Player.Common;
using Fika.Core.Networking.Packets.Player.Common.SubPackets;
using Fika.Core.Networking.Packets.Backend;
using Rupture.Ragdolls.Classes;
using UnityEngine;

namespace Rupture.Impacts;

internal static class FikaImpactNetwork
{
    internal const int Protocol = 17;
    internal const string Version = "1.5.4";
    /// <summary>
    /// Message type byte of the raw Rupture handshake. Stock Fika's <c>NetworkUtils.EPacketType</c> uses 0..6 and both of its
    /// receive switches have no default branch, so a peer without Rupture ignores a message carrying this value.
    /// </summary>
    internal const byte HandshakeMarker = 0xF7;
    /// <summary>
    /// Protocol value of the terminal handshake: the sender has latched this peer as having no compatible Rupture,
    /// so the peer must stop treating the sender as compatible too.
    /// </summary>
    internal const int RejectProtocol = 0;
    /// <summary>Counted frame time a connected peer has to complete the handshake before it is treated as having no compatible Rupture.</summary>
    internal const float HandshakeSeconds = 10f;
    /// <summary>
    /// The most one frame adds to a pending handshake. Raid loading can stall the main thread for longer than the whole
    /// handshake window while the peer's hello waits in Fika's queue, so a stall must not expire it.
    /// </summary>
    internal const float MaxCountedFrame = 1f;
    /// <summary>Whether a peer runs a Rupture this release can synchronize with. Latched per connection.</summary>
    internal enum PeerStatus : byte { Pending, Compatible, Incompatible }
    internal enum HandshakeOutcome : byte { None, Valid, Invalid }
    internal enum DamageRoute : byte { None, Envelope, Stock }
    private sealed class PeerState { internal NetPeer Peer; internal string Session; internal float Waited; internal uint ConfigurationRevision; internal PeerStatus Status; }
    internal enum Reconciliation { Applied, Stale, WaitingIdentity, WaitingDeathData, Rejected }
    private sealed class PendingState
    {
        internal RuptureImpactStatePacket Packet;
        internal float Deadline;
        internal Corpse Source;
        internal bool Outgoing;
        internal bool BoundToCorpse;
        internal object Lifetime;
        internal Reconciliation LastResult;
    }
    private delegate void RawSender(NetPeer peer, NetDataWriter writer);
    private static readonly Dictionary<int, PeerState> Peers = new Dictionary<int, PeerState>();
    private static readonly Dictionary<string, uint> Received = new Dictionary<string, uint>();
    private static readonly List<PendingState> Pending = new List<PendingState>();
    private static readonly List<int> Disconnected = new List<int>();
    private static readonly NetDataWriter RawWriter = new NetDataWriter();
    private static readonly NetDataWriter StockWriter = new NetDataWriter();
    private static readonly NetDataWriter EnvelopeWriter = new NetDataWriter();
    private static RawSender _rawSender = SendRaw;
    private static IFikaNetworkManager _manager;
    private static NetPeer _serverPeer;
    private static string _session;
    private static uint _sequence;
    private static int _warnings;
    private static bool _configurationDirty = true, _configurationBroadcastPending;
    private static uint _configurationRevision;
    private static string[] _visualConfiguration;
    private static string _requesterSession;
    private static NetPeer _pendingRaidStartPeer;
    private static bool _forceHeadlessConfiguration;
    private static bool _localOnly;

    /// <summary>
    /// This process is a Fika client whose host has no compatible Rupture. Latched for the network session and
    /// cleared with the manager; Rupture then presents locally like solo and exchanges nothing with the host.
    /// </summary>
    internal static bool IsLocalOnlyClient => _localOnly;

    /// <summary>The host this client is connected to has completed a compatible handshake.</summary>
    internal static bool ServerCompatible => _serverPeer != null && Peers.TryGetValue(_serverPeer.Id, out PeerState state) &&
        state.Status == PeerStatus.Compatible && ReferenceEquals(state.Peer, _serverPeer);

    private static void SelectConfigurationSource(bool headless) =>
        _forceHeadlessConfiguration = headless && RuptureConfiguration.ForceHeadlessConfiguration?.Value == true;

    internal static void ConfigurationChanged() => _configurationDirty = true;
    private static RuptureHandshake CreateHello()
    {
        bool authority = RagdollCoordinator.IsNetworkAuthority;
        bool requester = !authority && FikaBackendUtils.IsHeadlessGame &&
            FikaBackendUtils.IsHeadlessRequester && !FikaBackendUtils.IsReconnect;
        if (authority && _configurationDirty)
        {
            _visualConfiguration = RuptureConfiguration.CaptureVisuals();
            _configurationRevision++;
            _configurationDirty = false; _configurationBroadcastPending = true;
        }
        return new RuptureHandshake { Protocol = Protocol, Version = Version, Session = _session,
            IsHeadlessRequester = requester,
            ConfigurationRevision = authority ? _configurationRevision : 0,
            // Connected runs before incoming authority settings can replace local preferences.
            VisualConfiguration = authority ? _visualConfiguration : requester ? RuptureConfiguration.CaptureVisuals() : null };
    }

    // Trust the requester declaration, but adopt only one complete snapshot per raid.
    // Later declarations/reconnects cannot replace it or restore the headless defaults.
    internal static bool ApplyRequesterConfiguration(RuptureHandshake packet, bool headless, bool raidStarted)
    {
        if (!headless) return false;
        if (_forceHeadlessConfiguration) return true; // Ignore the payload without overriding or rejecting the requester.
        if (!packet.IsHeadlessRequester || packet.ConfigurationRevision != 0 ||
            packet.VisualConfiguration == null || packet.Session?.Length != 32) return false;
        if (_requesterSession != null) return true;
        if (raidStarted || !RuptureConfiguration.ApplyHostVisuals(packet.VisualConfiguration)) return false;
        _requesterSession = packet.Session;
        _configurationDirty = true;
        return true;
    }

    internal static bool ConfigurationReadyForStart =>
        (_forceHeadlessConfiguration || _requesterSession != null) && !_configurationDirty && !_configurationBroadcastPending;

    /// <summary>
    /// Whether a raid start must stop waiting for a Rupture requester snapshot and use the headless host's own settings.
    /// An incompatible start requester can never deliver one; a compatible one that did not (for example another
    /// client starting the raid) cannot either once no other peer can still declare itself requester.
    /// </summary>
    internal static bool UsesHeadlessFallback(PeerStatus startPeer, bool anyPending, bool forced, bool adopted) =>
        !forced && !adopted && (startPeer == PeerStatus.Incompatible || (startPeer == PeerStatus.Compatible && !anyPending));

    private static bool AnyPending()
    {
        foreach (PeerState state in Peers.Values)
            if (state.Status == PeerStatus.Pending && state.Peer.ConnectionState == ConnectionState.Connected) return true;
        return false;
    }

    private static bool StartReady(NetPeer peer)
    {
        if (peer == null || !Peers.TryGetValue(peer.Id, out PeerState state) || state.Status == PeerStatus.Pending) return false;
        if (UsesHeadlessFallback(state.Status, AnyPending(), _forceHeadlessConfiguration, _requesterSession != null))
        {
            _forceHeadlessConfiguration = true;
            RupturePlugin.Log.LogWarning("RPT the raid requester has no compatible Rupture " + Version +
                "; the headless host uses its own synchronized settings for this raid.");
        }
        return ConfigurationReadyForStart;
    }

    internal static bool FilterRaidStart(bool requested, NetPeer peer)
    {
        if (!requested) return false;
        if (StartReady(peer)) return true;
        _pendingRaidStartPeer = peer;
        return false;
    }

    private static bool TakePendingRaidStart()
    {
        if (_pendingRaidStartPeer == null) return false;
        if (_pendingRaidStartPeer.ConnectionState != ConnectionState.Connected)
        { _pendingRaidStartPeer = null; return false; }
        if (!StartReady(_pendingRaidStartPeer)) return false;
        _pendingRaidStartPeer = null;
        return true;
    }

    internal static void BeforeInformation(FikaServer server, ref InformationPacket packet, NetPeer peer)
    {
        if (FikaBackendUtils.IsHeadless && ReferenceEquals(server, _manager))
            packet.RequestStart = FilterRaidStart(packet.RequestStart, peer);
    }

    private static void BroadcastConfiguration()
    {
        if (_manager == null || !RagdollCoordinator.IsNetworkAuthority || (!_configurationDirty && !_configurationBroadcastPending)) return;
        RuptureHandshake hello = CreateHello();
        bool framed = false;
        foreach (PeerState peer in Peers.Values)
        {
            if (peer.Status != PeerStatus.Compatible || peer.Peer.ConnectionState != ConnectionState.Connected) continue;
            if (!framed) { FrameHandshake(RawWriter, in hello); framed = true; }
            _rawSender(peer.Peer, RawWriter);
        }
        _configurationBroadcastPending = false;
    }

    /// <summary>Lays out a handshake as stock Fika's receive paths expect to skip it; see <see cref="HandshakeMarker"/>.</summary>
    private static void FrameHandshake(NetDataWriter writer, in RuptureHandshake hello)
    {
        FrameMarker(writer);
        hello.Write(writer);
    }

    private static void FrameMarker(NetDataWriter writer)
    {
        writer.Reset();
        // Fika clients prefix every message with the relay flag; the server's messages have none.
        if (!RagdollCoordinator.IsNetworkAuthority) writer.Put(false);
        writer.Put(HandshakeMarker);
    }

    /// <summary>Tells a peer this side no longer treats it as compatible; see <see cref="RejectProtocol"/>.</summary>
    private static void SendTerminal(NetPeer peer)
    {
        if (peer.ConnectionState != ConnectionState.Connected) return;
        FrameMarker(RawWriter);
        RawWriter.Put(RejectProtocol);
        _rawSender(peer, RawWriter);
    }

    private static void SendRaw(NetPeer peer, NetDataWriter writer) => peer.Send(writer.AsReadOnlySpan(), DeliveryMethod.ReliableOrdered);

    internal static void Subscribe()
    {
        FikaEventDispatcher.SubscribeEvent<PeerConnectedEvent>(Connected);
        FikaEventDispatcher.SubscribeEvent<FikaNetworkManagerDestroyedEvent>(Destroyed);
    }
    internal static void Shutdown()
    {
        FikaEventDispatcher.UnsubscribeEvent<PeerConnectedEvent>(Connected);
        FikaEventDispatcher.UnsubscribeEvent<FikaNetworkManagerDestroyedEvent>(Destroyed);
        Reset();
    }
    private static void Destroyed(FikaNetworkManagerDestroyedEvent evt)
    {
        // A replaced manager can be reported destroyed after its successor registered; that must not wipe the new session.
        if (_manager == null || ReferenceEquals(evt.Manager, _manager)) Reset();
    }
    internal static void Register(IFikaNetworkManager manager)
    {
        Reset();
        _manager = manager;
        SelectConfigurationSource(FikaBackendUtils.IsHeadless);
        if (_forceHeadlessConfiguration) RupturePlugin.Log.Initialization("RPT headless uses its own synchronized settings; requester settings are ignored.");
        _session = Guid.NewGuid().ToString("N");
        // The legacy packet type is registered only so an older Rupture's hello is consumed instead of failing the parse.
        if (RagdollCoordinator.IsNetworkAuthority)
        {
            manager.RegisterPacket<RuptureHelloPacket, NetPeer>((_, peer) => LegacyHello(peer));
            manager.RegisterPacket<RuptureDamageEnvelope, NetPeer>(ReceiveDamage);
            manager.RegisterPacket<RuptureImpactStatePacket, NetPeer>(ReceiveState);
        }
        else
        {
            manager.RegisterPacket<RuptureHelloPacket>(_ => LegacyHello(_serverPeer));
            manager.RegisterPacket<RuptureDamageEnvelope>(packet => ReceiveDamage(packet, null));
            manager.RegisterPacket<BotSeverPacket>(ReceiveBotSever);
        }
    }
    private static void Connected(PeerConnectedEvent evt)
    {
        if (!ReferenceEquals(evt.NetworkManager, _manager)) return;
        Peers[evt.Peer.Id] = new PeerState { Peer = evt.Peer };
        if (!RagdollCoordinator.IsNetworkAuthority)
        {
            // A new server connection is a new network session: nothing resolved about the previous host applies to it.
            _serverPeer = evt.Peer; _localOnly = false; Received.Clear();
        }
        RuptureHandshake hello = CreateHello();
        FrameHandshake(RawWriter, in hello);
        _rawSender(evt.Peer, RawWriter);
    }
    internal static bool IsRemoteVictim(string profileId)
    {
        foreach (PeerState peer in Peers.Values)
            if (peer.Status == PeerStatus.Compatible && peer.Peer.Player?.ProfileId == profileId) return true;
        return false;
    }
    internal static bool Compatible(int protocol, string version) => protocol == Protocol && version == Version;

    private static PeerStatus StatusOf(NetPeer peer) =>
        peer != null && Peers.TryGetValue(peer.Id, out PeerState state) && ReferenceEquals(state.Peer, peer) ? state.Status : PeerStatus.Pending;

    /// <summary>Whether the peer, or the server when null, completed a compatible handshake.</summary>
    internal static bool IsCompatible(NetPeer peer) => peer == null ? ServerCompatible : StatusOf(peer) == PeerStatus.Compatible;

    /// <summary>
    /// Next status after a handshake result and/or the deadline. Incompatible is final, so a late valid hello cannot
    /// revive a peer already treated as having no Rupture; a compatible peer only falls back on an invalid hello.
    /// </summary>
    internal static PeerStatus ResolvePeerStatus(PeerStatus current, HandshakeOutcome outcome, bool deadlinePassed)
    {
        if (current == PeerStatus.Incompatible) return current;
        if (outcome == HandshakeOutcome.Invalid) return PeerStatus.Incompatible;
        if (current == PeerStatus.Compatible) return current;
        if (outcome == HandshakeOutcome.Valid) return PeerStatus.Compatible;
        return deadlinePassed ? PeerStatus.Incompatible : PeerStatus.Pending;
    }

    /// <summary>
    /// How one connected peer receives a damage event. Only a compatible peer gets the Rupture envelope (and only when
    /// its sample is trusted); every other peer gets the stock packet so nobody loses damage.
    /// </summary>
    internal static DamageRoute RouteDamage(PeerStatus status, bool connected, bool ignored, bool envelopeTrusted)
    {
        if (!connected || ignored) return DamageRoute.None;
        return status == PeerStatus.Compatible && envelopeTrusted ? DamageRoute.Envelope : DamageRoute.Stock;
    }

    /// <summary>Whether a pending handshake that has been waiting <paramref name="waited"/> counted seconds is out of time.</summary>
    internal static bool HandshakeExpired(float waited) => waited > HandshakeSeconds;

    /// <summary>Adds one frame to a pending handshake's wait, counting at most <see cref="MaxCountedFrame"/> of it.</summary>
    internal static float AdvanceHandshakeWait(float waited, float deltaTime) => waited + Math.Min(Math.Max(deltaTime, 0f), MaxCountedFrame);

    private static void ApplyStatus(PeerState state, HandshakeOutcome outcome, bool deadlinePassed, string reason, bool notify = true)
    {
        PeerStatus next = ResolvePeerStatus(state.Status, outcome, deadlinePassed);
        if (next == state.Status) return;
        state.Status = next;
        if (next != PeerStatus.Incompatible) return;
        if (!RagdollCoordinator.IsNetworkAuthority && ReferenceEquals(state.Peer, _serverPeer))
        {
            _localOnly = true;
            RuptureConfiguration.RestoreLocal();
            RupturePlugin.Log.LogWarning("RPT host has no compatible Rupture " + Version + " (" + reason +
                "); running locally, visuals are not synchronized.");
        }
        else RupturePlugin.Log.LogWarning("RPT peer has no compatible Rupture " + Version + " (" + reason +
            "); Rupture visuals are not synchronized with it.");
        // The other side may already consider this side compatible and would keep waiting for traffic that never comes.
        if (notify) SendTerminal(state.Peer);
    }

    private static void LegacyHello(NetPeer peer)
    {
        if (peer != null && Peers.TryGetValue(peer.Id, out PeerState state))
            ApplyStatus(state, HandshakeOutcome.Invalid, false, "it uses the pre-1.5.4 handshake");
    }

    /// <summary>
    /// Entry for a raw handshake the Fika receive prefix has already framed off. Never throws: an exception escaping
    /// the prefix would abandon the rest of the pending Fika event chain.
    /// </summary>
    internal static void ReceiveRaw(NetPeer peer, NetDataReader reader)
    {
        try { ReceiveHandshake(peer, RuptureHandshake.Read(reader)); }
        catch (Exception exception)
        {
            Warn("Malformed Rupture handshake: " + exception.Message);
            if (peer != null && Peers.TryGetValue(peer.Id, out PeerState state))
                ApplyStatus(state, HandshakeOutcome.Invalid, false, "malformed handshake");
        }
    }

    private static void ReceiveHandshake(NetPeer peer, RuptureHandshake packet)
    {
        if (peer == null || !Peers.TryGetValue(peer.Id, out PeerState state) || !ReferenceEquals(state.Peer, peer) ||
            state.Status == PeerStatus.Incompatible) return;
        bool authority = RagdollCoordinator.IsNetworkAuthority;
        if (!authority && !ReferenceEquals(peer, _serverPeer)) return;
        string failure = ValidateHandshake(state, packet, authority);
        if (failure != null) { ApplyStatus(state, HandshakeOutcome.Invalid, false, failure, packet.Protocol != RejectProtocol); return; }
        if (!authority)
        {
            if (packet.ConfigurationRevision <= state.ConfigurationRevision) return;
            state.ConfigurationRevision = packet.ConfigurationRevision;
        }
        state.Session = packet.Session;
        ApplyStatus(state, HandshakeOutcome.Valid, false, null);
    }

    /// <summary>Checks the hello and applies its configuration effect; returns the incompatibility reason or null.</summary>
    private static string ValidateHandshake(PeerState state, RuptureHandshake packet, bool authority)
    {
        if (packet.Protocol == RejectProtocol) return "the peer reports no compatible Rupture";
        if (!Compatible(packet.Protocol, packet.Version))
            return "peer runs Rupture " + (packet.Version ?? "?") + " (protocol " + packet.Protocol + ")";
        if (packet.Session?.Length != 32) return "invalid session";
        if (state.Session != null && state.Session != packet.Session) return "session changed without reconnecting";
        if (authority)
        {
            if (!packet.IsHeadlessRequester && packet.ConfigurationRevision == 0 && packet.VisualConfiguration == null) return null;
            bool first = _requesterSession == null && !_forceHeadlessConfiguration;
            bool started = Singleton<IFikaGame>.Instantiated && Singleton<IFikaGame>.Instance.GameController?.RaidStarted == true;
            if (!ApplyRequesterConfiguration(packet, FikaBackendUtils.IsHeadless, started)) return "invalid headless requester configuration";
            if (first) RupturePlugin.Log.Initialization("RPT headless adopted the raid requester's synchronized settings; overrides are temporary.");
            return null;
        }
        if (packet.IsHeadlessRequester || packet.ConfigurationRevision == 0 || packet.VisualConfiguration == null)
            return "authority did not provide visual configuration";
        if (packet.ConfigurationRevision <= state.ConfigurationRevision) return null;
        return RuptureConfiguration.ApplyHostVisuals(packet.VisualConfiguration) ? null : "invalid authority visual configuration";
    }

    internal static bool AcceptSequence(Dictionary<string, uint> received, string session, uint sequence)
    {
        if (string.IsNullOrEmpty(session) || session.Length != 32 || sequence == 0) return false;
        if (received.TryGetValue(session, out uint previous) && sequence <= previous) return false;
        received[session] = sequence;
        return true;
    }

    /// <summary>
    /// Whether the sender (the server when null) completed the handshake for exactly this session. For packets the
    /// server itself originates; a client receiving a forwarded client packet checks <see cref="ServerCompatible"/> instead.
    /// </summary>
    private static bool SenderCompatible(NetPeer peer, string session)
    {
        if (peer == null) return ServerCompatible && Peers[_serverPeer.Id].Session == session;
        return Peers.TryGetValue(peer.Id, out PeerState state) && ReferenceEquals(state.Peer, peer) &&
            state.Status == PeerStatus.Compatible && state.Session == session;
    }

    /// <summary>
    /// Whether a damage envelope's Rupture context may be used. On a client (<paramref name="peer"/> null) the host
    /// forwards only envelopes it trusted, and they carry the originating client's session, so the host's own
    /// compatibility is what counts there; the host checks the sending client's exact session.
    /// </summary>
    private static bool EnvelopeTrusted(NetPeer peer, string session) => peer == null ? ServerCompatible : SenderCompatible(peer, session);

    private static bool Accept(string session, uint sequence, NetPeer peer) =>
        _manager != null && SenderCompatible(peer, session) && AcceptSequence(Received, session, sequence);

    /// <summary>
    /// Sends one Rupture packet to every compatible peer except <paramref name="peerToIgnore"/>. A peer without a
    /// compatible Rupture would fail to parse the packet, so it never receives one. Allocation-free.
    /// </summary>
    internal static void Broadcast<T>(ref T packet, DeliveryMethod deliveryMethod, NetPeer peerToIgnore = null) where T : INetSerializable
    {
        IFikaNetworkManager manager = _manager;
        if (manager == null) return;
        foreach (PeerState state in Peers.Values)
        {
            if (state.Status != PeerStatus.Compatible || ReferenceEquals(state.Peer, peerToIgnore) ||
                state.Peer.ConnectionState != ConnectionState.Connected) continue;
            manager.SendDataToPeer(ref packet, deliveryMethod, state.Peer);
        }
    }

    /// <summary>
    /// Client to server, and only when the server is compatible. Impact state packets flow in this direction only:
    /// clients register no handler for them, and Fika fails to parse a packet type its receiver never registered.
    /// </summary>
    private static void SendToServer<T>(ref T packet, DeliveryMethod deliveryMethod) where T : INetSerializable
    {
        if (_manager != null && !RagdollCoordinator.IsNetworkAuthority && ServerCompatible) _manager.SendData(ref packet, deliveryMethod);
    }

    // Exact signature of the IFikaNetworkManager call being replaced, including its receiver.
    internal static void SendDamage(IFikaNetworkManager manager, in DamagePacket damage, int netId,
        DeliveryMethod deliveryMethod, bool broadcast, NetPeer peerToIgnore)
    {
        if (!UsesDamageEnvelope(damage.DamageType) || _manager == null)
        {
            manager.SendPlayerPacket(in damage, netId, deliveryMethod, broadcast, peerToIgnore);
            return;
        }
        if (manager is FikaServer server)
        {
            SendServerDamage(server, in damage, netId, deliveryMethod, peerToIgnore);
            return;
        }
        if (!ServerCompatible)
        {
            manager.SendPlayerPacket(in damage, netId, deliveryMethod, broadcast, peerToIgnore);
            return;
        }
        RuptureDamageEnvelope envelope = MakeEnvelope(in damage, netId);
        manager.SendData(ref envelope, DeliveryMethod.ReliableOrdered, broadcast: false);
    }

    private static RuptureDamageEnvelope MakeEnvelope(in DamagePacket damage, int netId)
    {
        EnvelopeWriter.Reset();
        EnvelopeWriter.Put(netId);
        damage.Serialize(EnvelopeWriter);
        return new RuptureDamageEnvelope { Session = _session, Sequence = ++_sequence,
            Sample = ImpactStateService.Current, Damage = EnvelopeWriter.CopyData() };
    }

    /// <summary>
    /// The stock player message exactly as <c>FikaServer.SendPlayerPacket</c> frames it. With <paramref name="embedded"/>
    /// (an envelope's victim ID followed by <c>DamagePacket.Serialize</c> output) the body is appended here;
    /// otherwise the caller serializes the packet itself.
    /// </summary>
    private static void FrameStockDamage(int netId, EPlayerPacketType type, byte[] embedded)
    {
        StockWriter.Reset();
        StockWriter.PutEnum(NetworkUtils.EPacketType.Player);
        StockWriter.Put(netId);
        StockWriter.PutEnum(type);
        if (embedded != null) StockWriter.Put(new ReadOnlySpan<byte>(embedded, sizeof(int), embedded.Length - sizeof(int)));
    }

    /// <summary>Host-originated damage: envelope for compatible peers, the unmodified stock packet for everyone else.</summary>
    private static void SendServerDamage(FikaServer server, in DamagePacket damage, int netId, DeliveryMethod deliveryMethod, NetPeer peerToIgnore)
    {
        NetManager transport = server.NetServer;
        if (transport == null) return;
        RuptureDamageEnvelope envelope = default;
        bool envelopeReady = false, stockReady = false;
        foreach (NetPeer peer in transport)
        {
            DamageRoute route = RouteDamage(StatusOf(peer), peer.ConnectionState == ConnectionState.Connected,
                ReferenceEquals(peer, peerToIgnore), true);
            if (route == DamageRoute.Envelope)
            {
                if (!envelopeReady) { envelope = MakeEnvelope(in damage, netId); envelopeReady = true; }
                server.SendDataToPeer(ref envelope, DeliveryMethod.ReliableOrdered, peer);
            }
            else if (route == DamageRoute.Stock)
            {
                if (!stockReady) { FrameStockDamage(netId, damage.Type, null); damage.Serialize(StockWriter); stockReady = true; }
                peer.Send(StockWriter.AsReadOnlySpan(), deliveryMethod);
            }
        }
    }

    /// <summary>
    /// Relays a client's damage to the other peers. The envelope goes to compatible peers only when its sender was
    /// trusted; the others get the stock packet rebuilt around the embedded stock bytes.
    /// </summary>
    private static void ForwardDamage(FikaServer server, NetPeer sender, bool trusted, in RuptureDamageEnvelope envelope, int netId, EPlayerPacketType type)
    {
        NetManager transport = server.NetServer;
        if (transport == null) return;
        RuptureDamageEnvelope forward = envelope;
        bool stockReady = false;
        foreach (NetPeer peer in transport)
        {
            DamageRoute route = RouteDamage(StatusOf(peer), peer.ConnectionState == ConnectionState.Connected,
                ReferenceEquals(peer, sender), trusted);
            if (route == DamageRoute.Envelope) server.SendDataToPeer(ref forward, DeliveryMethod.ReliableOrdered, peer);
            else if (route == DamageRoute.Stock)
            {
                if (!stockReady) { FrameStockDamage(netId, type, forward.Damage); stockReady = true; }
                peer.Send(StockWriter.AsReadOnlySpan(), DeliveryMethod.ReliableOrdered);
            }
        }
    }

    private static void ReceiveDamage(RuptureDamageEnvelope envelope, NetPeer peer)
    {
        if (_manager == null) return;
        // Damage is stock game state and must never be lost: a sender this side has not resolved as compatible
        // (asymmetric handshake, local-only mode) is still executed, just without Rupture context.
        // A host forwards only envelopes it trusted, and they carry the originating client's session rather than the host's.
        bool trusted = EnvelopeTrusted(peer, envelope.Session);
        if (trusted && !AcceptSequence(Received, envelope.Session, envelope.Sequence)) return;
        if (envelope.Damage == null || envelope.Damage.Length > 2048) { Warn("Rejected invalid Rupture damage payload length."); return; }
        ImpactSample previous = ImpactStateService.Current;
        try
        {
            NetDataReader reader = new NetDataReader(envelope.Damage);
            int netId = reader.GetInt();
            DamagePacket damage = new DamagePacket(reader);
            if (reader.AvailableBytes != 0 || !UsesDamageEnvelope(damage.DamageType)) return;
            if (peer != null && (peer.Player == null || !damage.ProfileId.HasValue || damage.ProfileId.Value.ToString() != peer.Player.ProfileId)) return;
            if (peer != null && _manager is FikaServer server)
                ForwardDamage(server, peer, trusted, in envelope, netId, damage.Type);
            if (trusted && Finite(envelope.Sample.MasterOrigin)) ImpactStateService.Current = envelope.Sample;
            // This is the same lookup/Execute path as Fika's HandlePlayerPacket callback.
            // Observed instances do not apply the damage; its owner does.
            if (_manager.CoopHandler?.Players.TryGetValue(netId, out FikaPlayer player) == true) damage.Execute(player);
        }
        catch (Exception exception) { Warn("Rejected malformed Rupture damage envelope: " + exception.Message); }
        finally { ImpactStateService.Current = previous; }
    }

    internal static bool UsesDamageEnvelope(EDamageType damageType) =>
        damageType == EDamageType.Bullet || damageType == EDamageType.GrenadeFragment;

    internal static Vector3 DeathMasterOrigin(EFT.Ballistics.DamageInfo damage, ImpactSample sample) =>
        // Stock Fika DamagePacket omits MasterOrigin; the enclosing fragment sample
        // preserves it across owner-side damage reconstruction.
        damage.DamageType == EDamageType.GrenadeFragment && sample.HasMasterOrigin ? sample.MasterOrigin : damage.MasterOrigin;

    internal static void SendDeath(Player player, ImpactStateService.VictimState state, EFT.Ballistics.DamageInfo damage, EBodyPart part, ImpactSample sample)
    {
        if (_manager == null || RagdollCoordinator.IsNetworkAuthority || !ServerCompatible) return;
        // Core has already stripped non-projectile momentum while retaining a
        // validated blast origin, including an explicitly known world zero.
        RuptureImpactStatePacket packet = MakeState(player, part, sample, damage.HitPoint, damage.Direction);
        packet.Operation = ImpactStateOperation.Death;
        packet.DamageType = damage.Blunt && damage.DamageType == EDamageType.Bullet ? EDamageType.Blunt : damage.DamageType; packet.Damage = damage.Damage; packet.Penetration = damage.PenetrationPower;
        packet.ColliderType = damage.BodyPartColliderType;
        packet.MasterOrigin = DeathMasterOrigin(damage, sample);
        packet.LeftArm = state.Limbs[0].Total; packet.RightArm = state.Limbs[1].Total;
        packet.LeftLeg = state.Limbs[2].Total; packet.RightLeg = state.Limbs[3].Total;
        SendToServer(ref packet, DeliveryMethod.ReliableOrdered);
    }
    private static RuptureImpactStatePacket MakeState(Player player, EBodyPart part, ImpactSample sample, Vector3 point, Vector3 direction) =>
        new RuptureImpactStatePacket { Session = _session, Sequence = ++_sequence, ProfileId = player.ProfileId,
            PlayerId = player is FikaPlayer fika ? fika.NetId : -1, Part = part, Sample = sample, Point = point, Direction = direction };
    private static RuptureImpactStatePacket MakeCorpseState(CorpseInteractionTarget target, EBodyPart part, ImpactSample sample, Vector3 point, Vector3 direction) =>
        new RuptureImpactStatePacket { ProfileId = target.ProfileId,
            PlayerId = target.PlayerId, Part = part, Sample = sample, Point = point, Direction = direction };
    internal static void SendCorpse(CorpseInteractionTarget target, EBodyPart part, ImpactSample sample, Vector3 point, Vector3 direction, float penetration = 0f)
    {
        // Only a client with a compatible host has somebody to tell; do not queue state that can never be sent.
        if (_manager == null || RagdollCoordinator.IsNetworkAuthority || !ServerCompatible) return;
        RuptureImpactStatePacket packet = MakeCorpseState(target, part, sample, point, direction);
        packet.Operation = ImpactStateOperation.Corpse; packet.DeathSequence = target.DeathSequence; packet.Penetration = penetration;
        // Allocate the wire sequence only when the identity is ready to send.
        // Later death/damage packets may legitimately overtake this local wait.
        if (target.PlayerId < 0 || target.DeathSequence == 0) Enqueue(packet, target.Corpse, outgoing: true);
        else SendCorpsePacket(packet);
    }
    internal static void SendBotSever(Health.BotSeverData data, bool unreliable)
    {
        if (!RagdollCoordinator.IsNetworkAuthority || _manager == null || !Health.BotSeverStateService.Valid(data)) return;
        var packet = new BotSeverPacket { Session = _session, Data = data };
        // A falling snapshot carries up to 32 bone hierarchy paths and routinely exceeds LiteNetLib's
        // 1023-byte unfragmented limit, so DeliveryMethod.Unreliable throws TooBigPacketException.
        // ReliableUnordered fragments without head-of-line blocking; receivers drop stale PoseSequence values.
        Broadcast(ref packet, unreliable ? DeliveryMethod.ReliableUnordered : DeliveryMethod.ReliableOrdered);
    }
    private static void ReceiveBotSever(BotSeverPacket packet)
    {
        if (RagdollCoordinator.IsNetworkAuthority || !SenderCompatible(null, packet.Session)) return;
        Health.BotSeverStateService.Receive(packet.Data);
    }
    private static void SendCorpsePacket(RuptureImpactStatePacket packet)
    {
        packet.Session = _session; packet.Sequence = ++_sequence;
        SendToServer(ref packet, DeliveryMethod.ReliableOrdered);
    }
    internal static void DeferCorpse(CorpseInteractionTarget target, EBodyPart part, ImpactSample sample, Vector3 point, Vector3 direction, float penetration = 0f)
    {
        
        RuptureImpactStatePacket packet = MakeCorpseState(target, part, sample, point, direction);
        packet.Operation = ImpactStateOperation.Corpse; packet.DeathSequence = target.DeathSequence; packet.Penetration = penetration;
        Enqueue(packet, target.Corpse);
    }
    private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    private static bool Finite(Vector3 value) => Finite(value.x) && Finite(value.y) && Finite(value.z);
    // A death snapshot can be in flight when the authority lowers the setting.
    // Accept bounded historical totals, then clamp to the current setting on import.
    private static bool TotalValid(float value) => Finite(value) && value >= 0 && value <= LimbImpactPolicy.MaximumThreshold;
    private static void ReceiveState(RuptureImpactStatePacket packet, NetPeer peer)
    {
        if (!RagdollCoordinator.IsNetworkAuthority || peer?.Player == null || !Accept(packet.Session, packet.Sequence, peer)) return;
        if (!Finite(packet.Point) || !Finite(packet.Direction) || !Finite(packet.MasterOrigin) || !Finite(packet.Damage) || !Finite(packet.Penetration) ||
            !Enum.IsDefined(typeof(EBodyPart), packet.Part)) { Warn("Rejected invalid Rupture impact state metadata."); return; }
        if (packet.Operation == ImpactStateOperation.Death)
        {
            if (packet.ProfileId != peer.Player.ProfileId || packet.PlayerId != peer.Player.NetId || !TotalValid(packet.LeftArm) || !TotalValid(packet.RightArm) ||
                !TotalValid(packet.LeftLeg) || !TotalValid(packet.RightLeg)) { Warn("Rejected Rupture death state ownership or totals."); return; }
        }
        else if (packet.Operation != ImpactStateOperation.Corpse || packet.PlayerId < 0 || packet.DeathSequence == 0 || !packet.Sample.Valid || !ImpactStateService.CorpsePart(packet.Part) ||
            (packet.Part == EBodyPart.Head && (packet.Point.sqrMagnitude > 4f || packet.Direction.sqrMagnitude < 0.0001f)))
        { Warn("Rejected invalid Rupture corpse impact sample or body part."); return; }
        Enqueue(packet);
    }
    private static void Enqueue(RuptureImpactStatePacket packet, Corpse source = null, bool outgoing = false)
    {
        if (Pending.Count >= 128) { Warn("Rupture impact reconciliation queue is full: " + Describe(packet, Reconciliation.Rejected)); return; }
        Pending.Add(new PendingState { Packet = packet, Source = source, Outgoing = outgoing, BoundToCorpse = !ReferenceEquals(source, null) || outgoing,
            Lifetime = RagdollCoordinator.CaptureCorpseImpactLifetime(source),
            LastResult = Reconciliation.WaitingIdentity, Deadline = Time.realtimeSinceStartup + 10f });
    }
    internal static void Update()
    {
        float now = Time.realtimeSinceStartup, frame = Time.unscaledDeltaTime;
        Disconnected.Clear();
        foreach (var pair in Peers)
        {
            PeerState state = pair.Value;
            if (state.Peer.ConnectionState != ConnectionState.Connected) { Disconnected.Add(pair.Key); continue; }
            if (state.Status != PeerStatus.Pending) continue;
            state.Waited = AdvanceHandshakeWait(state.Waited, frame);
            if (HandshakeExpired(state.Waited))
                ApplyStatus(state, HandshakeOutcome.None, true, "no Rupture handshake within " + HandshakeSeconds + " s");
        }
        foreach (int id in Disconnected) Peers.Remove(id);
        if (_serverPeer != null && _serverPeer.ConnectionState != ConnectionState.Connected)
        {
            RuptureConfiguration.RestoreLocal();
            _serverPeer = null; _localOnly = false;
        }
        BroadcastConfiguration();
        // Queue the authority snapshot before releasing a start request, including
        // requests from another client when Fika's AnyoneCanStartRaid is enabled.
        NetPeer startPeer = _pendingRaidStartPeer;
        if (_manager is FikaServer server && startPeer != null && Singleton<IFikaGame>.Instantiated && TakePendingRaidStart())
            FikaImpactHooks.ReleaseRaidStart(server, startPeer);
        for (int index = 0; index < Pending.Count;)
        {
            PendingState pending = Pending[index];
            if (now > pending.Deadline) { Warn("Rupture impact reconciliation expired: " + Describe(pending.Packet, pending.LastResult)); Pending.RemoveAt(index); continue; }
            pending.LastResult = pending.BoundToCorpse ? TryApplyBound(pending) : TryApply(pending.Packet);
            if (pending.LastResult == Reconciliation.WaitingIdentity || pending.LastResult == Reconciliation.WaitingDeathData) index++;
            else
            {
                if (pending.LastResult != Reconciliation.Applied) RupturePlugin.Log.LogDebug("Rupture impact reconciliation: " + Describe(pending.Packet, pending.LastResult));
                Pending.RemoveAt(index);
            }
        }
    }
    private static string Describe(RuptureImpactStatePacket packet, Reconciliation result) =>
        $"operation={packet.Operation}, profile={packet.ProfileId}, playerId={packet.PlayerId}, deathSequence={packet.DeathSequence}, packetSequence={packet.Sequence}, reason={result}";

    internal static Reconciliation MatchIdentity(string profile, int playerId, uint deathSequence, string currentProfile, int currentPlayerId, uint currentDeathSequence)
    {
        if (profile != currentProfile || (playerId >= 0 && currentPlayerId >= 0 && playerId != currentPlayerId)) return Reconciliation.Stale;
        if (deathSequence != 0 && currentDeathSequence != 0 && deathSequence != currentDeathSequence) return Reconciliation.Stale;
        return currentPlayerId < 0 || currentDeathSequence == 0 ? Reconciliation.WaitingIdentity : Reconciliation.Applied;
    }

    private static Reconciliation TryApplyBound(PendingState pending)
    {
        if (_manager == null || !RagdollCoordinator.TryGetBoundInteractionTarget(pending.Source, pending.Lifetime, out CorpseInteractionTarget target)) return Reconciliation.Stale;
        if (target.Corpse == null || target.VisualRoot == null || target.PlayerBody == null) return Reconciliation.WaitingIdentity;
        RuptureImpactStatePacket packet = pending.Packet;
        Reconciliation result = MatchIdentity(packet.ProfileId, packet.PlayerId, packet.DeathSequence, target.ProfileId, target.PlayerId, target.DeathSequence);
        if (result != Reconciliation.Applied) return result;
        packet.PlayerId = target.PlayerId; packet.DeathSequence = target.DeathSequence;
        pending.Packet = packet;
        if (!pending.Outgoing) return TryApply(packet);
        SendCorpsePacket(packet);
        return Reconciliation.Applied;
    }

    private static Reconciliation TryApply(RuptureImpactStatePacket packet)
    {
        if (packet.Operation == ImpactStateOperation.Corpse)
        {
            // Retained corpses outlive the Fika live-player dictionary and Unity Player.
            if (!RagdollCoordinator.TryGetInteractionTarget(packet.ProfileId, packet.PlayerId, out CorpseInteractionTarget corpse)) return Reconciliation.WaitingIdentity;
            if (packet.DeathSequence > corpse.DeathSequence) return Reconciliation.WaitingIdentity;
            if (packet.DeathSequence != corpse.DeathSequence) return Reconciliation.Stale;
            return ImpactStateService.ApplyCorpse(corpse, packet.Part, packet.Sample, packet.Point, packet.Direction, packet.Penetration)
                ? Reconciliation.Applied : Reconciliation.WaitingDeathData;
        }
        // Completed death snapshots remain recognizable after Fika removes Player.
        if (RagdollCoordinator.TryGetInteractionTarget(packet.ProfileId, packet.PlayerId, out CorpseInteractionTarget retained) &&
            ImpactStateService.Get(retained).DeathApplied) return Reconciliation.Stale;
        if (_manager?.CoopHandler?.Players.TryGetValue(packet.PlayerId, out FikaPlayer player) != true) return Reconciliation.WaitingIdentity;
        if (player.ProfileId != packet.ProfileId) return Reconciliation.Rejected;
        if (player.HealthController == null || player.HealthController.IsAlive) return Reconciliation.WaitingDeathData;
        if (!RagdollCoordinator.TryGetInteractionTarget(player, out CorpseInteractionTarget target)) return Reconciliation.WaitingIdentity;
        ImpactStateService.VictimState state = ImpactStateService.Get(player);
        if (state.DeathApplied) return Reconciliation.Stale;
        float threshold = RuptureConfiguration.DismembermentMomentumThreshold.Value;
        state.Limbs[0].Import(packet.LeftArm, threshold); state.Limbs[1].Import(packet.RightArm, threshold);
        state.Limbs[2].Import(packet.LeftLeg, threshold); state.Limbs[3].Import(packet.RightLeg, threshold);
        // The snapshot already includes the lethal projectile. Remember its identity without adding momentum.
        int limb = ImpactStateService.Index(packet.Part);
        if (limb >= 0 && packet.Sample.Valid) state.Limbs[limb].Remember(packet.Sample.Projectile);
        EFT.Ballistics.DamageInfo damage = new EFT.Ballistics.DamageInfo { DamageType = packet.DamageType, Damage = packet.Damage,
            PenetrationPower = packet.Penetration, HitPoint = packet.Point, Direction = packet.Direction, MasterOrigin = packet.MasterOrigin,
            BodyPartColliderType = packet.ColliderType, FireIndex = packet.Sample.FireIndex };
        ImpactStateService.ApplyDeath(player, state, damage, packet.Part, packet.Sample);
        return Reconciliation.Applied;
    }
    private static void Warn(string message) { if (_warnings++ < 10) RupturePlugin.Log.LogWarning(message); }
    internal static void ResetRaid() { Pending.Clear(); Health.BotSeverStateService.Reset(); ImpactStateService.Reset(); }
    internal static void Reset()
    {
        Peers.Clear(); Received.Clear(); Pending.Clear(); Disconnected.Clear();
        RawWriter.Reset(); StockWriter.Reset(); EnvelopeWriter.Reset();
        _manager = null; _serverPeer = null; _session = null; _sequence = 0; _warnings = 0;
        _configurationRevision = 0; _visualConfiguration = null;
        _requesterSession = null; _pendingRaidStartPeer = null;
        _forceHeadlessConfiguration = false; _localOnly = false;
        _configurationDirty = true; _configurationBroadcastPending = false;
        RuptureConfiguration.RestoreLocal();
        Health.BotSeverStateService.Reset();
        ImpactStateService.Reset();
    }
}
