using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using BepInEx.Logging;
using Fika.Core.Main.Utils;
using Fika.Core.Networking;
using Fika.Core.Networking.LiteNetLib;
using Fika.Core.Networking.LiteNetLib.Utils;
using Mono.Cecil;

/// <summary>
/// Mixed Fika sessions: a peer without a compatible Rupture is never disconnected, and a client whose host has none
/// keeps running Rupture locally.
/// </summary>
internal static class MixedSessionTests
{
    private const BindingFlags Flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static void Check(bool value, string message)
    { if (!value) throw new Exception("FAIL: " + message); Console.WriteLine("PASS: " + message); }

    private sealed class Restore : IDisposable
    {
        private Action _action;
        internal Restore(Action action) { _action = action; }
        public void Dispose() { _action?.Invoke(); _action = null; }
    }

    private sealed class RawLog
    {
        internal readonly List<(NetPeer Peer, byte[] Bytes)> Sent = new();
        public void Record(NetPeer peer, NetDataWriter writer) => Sent.Add((peer, writer.CopyData()));
    }

    /// <summary>Routes Rupture's logger to <paramref name="messages"/> so handshake paths that warn can run outside the game.</summary>
    internal static IDisposable CaptureLog(Assembly core, List<string> messages)
    {
        Type plugin = core.GetType("Rupture.RupturePlugin", true);
        Type logType = core.GetType("Rupture.RuptureLog", true);
        PropertyInfo property = plugin.GetProperty("Log", Flags);
        object previous = property.GetValue(null);
        var source = new ManualLogSource("RuptureRegression");
        source.LogEvent += (_, args) => messages.Add(args.Data?.ToString());
        property.SetValue(null, Activator.CreateInstance(logType, Flags, null, new object[] { source }, null));
        return new Restore(() => property.SetValue(null, previous));
    }

    internal static void Run(Assembly core, Assembly bridge)
    {
        var messages = new List<string>();
        using var log = CaptureLog(core, messages);
        Type configuration = core.GetType("Rupture.RuptureConfiguration", true);
        Type network = bridge.GetType("Rupture.Impacts.FikaImpactNetwork", true);
        Type hello = bridge.GetType("Rupture.Impacts.RuptureHandshake", true);
        Type legacy = bridge.GetType("Rupture.Impacts.RuptureHelloPacket", true);
        Type hooks = bridge.GetType("Rupture.Impacts.FikaImpactHooks", true);
        Type runtimeType = bridge.GetType("Rupture.Fika.FikaRuntime", true);
        Type statusType = network.GetNestedType("PeerStatus", Flags);
        Type outcomeType = network.GetNestedType("HandshakeOutcome", Flags);
        Type routeType = network.GetNestedType("DamageRoute", Flags);
        Type stateType = network.GetNestedType("PeerState", Flags);
        int protocol = (int)network.GetField("Protocol", Flags).GetRawConstantValue();
        string version = (string)network.GetField("Version", Flags).GetRawConstantValue();
        byte marker = (byte)network.GetField("HandshakeMarker", Flags).GetRawConstantValue();
        object Status(string name) => Enum.Parse(statusType, name);
        object Call(string method, params object[] args) => network.GetMethod(method, Flags).Invoke(null, args);

        // Pure decisions.
        string Resolve(string current, string outcome, bool deadline) =>
            Call("ResolvePeerStatus", Status(current), Enum.Parse(outcomeType, outcome), deadline).ToString();
        Check(Resolve("Pending", "Valid", false) == "Compatible" && Resolve("Pending", "None", false) == "Pending" &&
            Resolve("Pending", "None", true) == "Incompatible" && Resolve("Pending", "Invalid", false) == "Incompatible",
            "a peer is compatible after a valid hello and incompatible after an invalid hello or the deadline");
        Check(Resolve("Compatible", "None", true) == "Compatible" && Resolve("Compatible", "Valid", true) == "Compatible" &&
            Resolve("Compatible", "Invalid", false) == "Incompatible",
            "a compatible peer only falls back on an invalid hello, never on the deadline");
        Check(new[] { "None", "Valid", "Invalid" }.All(o => Resolve("Incompatible", o, true) == "Incompatible" && Resolve("Incompatible", o, false) == "Incompatible"),
            "an incompatible peer stays incompatible even if it later sends a valid hello");

        string Route(string status, bool connected, bool ignored, bool trusted) =>
            Call("RouteDamage", Status(status), connected, ignored, trusted).ToString();
        Check(Route("Compatible", true, false, true) == "Envelope" && Route("Compatible", true, false, false) == "Stock" &&
            Route("Pending", true, false, true) == "Stock" && Route("Incompatible", true, false, true) == "Stock",
            "only compatible peers receive the Rupture damage envelope; every other peer receives stock damage");
        Check(Route("Compatible", true, true, true) == "None" && Route("Incompatible", true, true, false) == "None" &&
            Route("Compatible", false, false, true) == "None" && Route("Pending", false, false, false) == "None",
            "the ignored or disconnected peer receives no damage");

        bool Fallback(string start, bool anyPending, bool forced, bool adopted) =>
            (bool)Call("UsesHeadlessFallback", Status(start), anyPending, forced, adopted);
        Check(Fallback("Incompatible", true, false, false) && Fallback("Incompatible", false, false, false) &&
            Fallback("Compatible", false, false, false) && !Fallback("Compatible", true, false, false) && !Fallback("Pending", false, false, false) &&
            !Fallback("Incompatible", false, true, false) && !Fallback("Incompatible", false, false, true),
            "the headless host stops waiting for a requester snapshot only when none can still arrive");

        // A stalled main thread cannot expire a handshake that is already queued in Fika.
        float Advance(float waited, float delta) => (float)Call("AdvanceHandshakeWait", waited, delta);
        bool Expired(float waited) => (bool)Call("HandshakeExpired", waited);
        float counted = 0f;
        for (int i = 0; i < 9; i++) counted = Advance(counted, 1f / 60f);
        Check(Advance(0f, 30f) == 1f && Advance(0f, -5f) == 0f && !Expired(Advance(8.5f, 30f)) && Expired(Advance(10f, 0.1f)) && !Expired(counted),
            "a main-thread stall counts for at most one second of the handshake window");
        float stalled = 0f;
        for (int i = 0; i < 10; i++) stalled = Advance(stalled, 20f);
        Check(!Expired(stalled) && Expired(Advance(stalled, 20f)), "even repeated long stalls need more than ten counted frames to expire a pending peer");

        // Wire shape.
        var writer = new NetDataWriter();
        writer.Put(protocol - 1); writer.Put("1.5.3"); writer.Put(new string('a', 32)); writer.Put(true); writer.Put(7u); writer.Put((byte)19);
        var reader = new NetDataReader(writer.CopyData());
        object older = hello.GetMethod("Read").Invoke(null, new object[] { reader });
        Check((int)hello.GetField("Protocol").GetValue(older) == protocol - 1 && !(bool)Call("Compatible", protocol - 1, "1.5.3") &&
            !(bool)Call("Compatible", protocol, "1.5.3"),
            "a handshake from another release is readable far enough to be rejected without parsing its unknown payload");
        writer.Reset();
        writer.Put(protocol); writer.Put(version); writer.Put(new string('a', 32)); writer.Put(false); writer.Put(1u); writer.Put((byte)255);
        try { hello.GetMethod("Read").Invoke(null, new object[] { new NetDataReader(writer.CopyData()) }); Check(false, "an oversized settings count is rejected"); }
        catch (TargetInvocationException exception) { Check(exception.InnerException is FormatException, "an oversized settings count is rejected"); }
        Check(!typeof(INetSerializable).IsAssignableFrom(hello) && typeof(INetSerializable).IsAssignableFrom(legacy),
            "the handshake is raw bytes while the pre-1.5.4 hello stays registered so it can be consumed");
        var legacyReader = new NetDataReader(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 });
        ((INetSerializable)Activator.CreateInstance(legacy)).Deserialize(legacyReader);
        Check(legacyReader.AvailableBytes == 0, "a pre-1.5.4 hello of any layout is consumed whole so the Fika event chain survives");

        // Marker framing against Fika's receive layouts.
        var markerTypes = Enum.GetValues(typeof(NetworkUtils.EPacketType)).Cast<byte>();
        Check(markerTypes.All(t => t != marker), "the handshake marker never collides with a stock Fika packet type");
        foreach (Type manager in new[] { typeof(FikaServer), typeof(FikaClient) })
        {
            MethodInfo receive = manager.GetMethod("OnNetworkReceive", BindingFlags.Instance | BindingFlags.Public, null,
                new[] { typeof(NetPeer), typeof(NetPacketReader), typeof(byte), typeof(DeliveryMethod) }, null);
            var names = receive?.GetParameters().Select(p => p.Name).Take(2).ToArray();
            string prefixName = manager == typeof(FikaServer) ? "BeforeServerReceive" : "BeforeClientReceive";
            var prefix = hooks.GetMethod(prefixName, Flags);
            Check(receive != null && names.SequenceEqual(new[] { "peer", "reader" }) &&
                prefix.GetParameters().Select(p => p.Name).SequenceEqual(new[] { "peer", "reader", "__runOriginal" }),
                "pinned Fika receive callback of " + manager.Name + " matches the Harmony prefix ABI");
        }
        NetPacketReader Packet(params byte[] bytes)
        {
            // Start past a header, as LiteNetLib does, so the prefix must honor the reader position.
            var padded = new byte[bytes.Length + 3]; Array.Copy(bytes, 0, padded, 3, bytes.Length);
            var packet = (NetPacketReader)RuntimeHelpers.GetUninitializedObject(typeof(NetPacketReader));
            packet.SetSource(padded, 3, padded.Length);
            return packet;
        }
        bool Prefix(string name, NetPacketReader packet, bool runOriginal = true) =>
            (bool)hooks.GetMethod(name, Flags).Invoke(null, new object[] { null, packet, runOriginal });
        NetPacketReader fromClient = Packet(0, marker, 9, 9);
        NetPacketReader fromServer = Packet(marker, 9, 9);
        NetPacketReader stockClient = Packet(0, (byte)NetworkUtils.EPacketType.Player, 9);
        NetPacketReader stockServer = Packet((byte)NetworkUtils.EPacketType.Player, 9);
        Check(!Prefix("BeforeServerReceive", fromClient) && fromClient.AvailableBytes == 2 &&
            !Prefix("BeforeClientReceive", fromServer) && fromServer.AvailableBytes == 2,
            "the receive prefixes consume the relay flag and marker of a Rupture handshake and skip Fika's switch");
        Check(Prefix("BeforeServerReceive", stockClient) && stockClient.AvailableBytes == 3 &&
            Prefix("BeforeClientReceive", stockServer) && stockServer.AvailableBytes == 2,
            "the receive prefixes leave stock Fika messages untouched");
        NetPacketReader shortServer = Packet(marker), emptyClient = Packet(), skipped = Packet(0, marker, 9);
        Check(Prefix("BeforeServerReceive", shortServer) && Prefix("BeforeClientReceive", emptyClient) &&
            Prefix("BeforeServerReceive", skipped, runOriginal: false) && skipped.AvailableBytes == 3,
            "the receive prefixes ignore truncated messages and messages another prefix already skipped");

        // Every packet type is sent in exactly the direction its receiver registers it: Fika fails to parse unregistered types
        // and drops the rest of the receiver's event chain.
        using (var module = AssemblyDefinition.ReadAssembly(bridge.Location))
        {
            var generic = module.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand).OfType<GenericInstanceMethod>().ToArray();
            HashSet<string> Arguments(string method, int arity) => generic.Where(g => g.Name == method && g.GenericArguments.Count == arity)
                .Select(g => g.GenericArguments[0].Name).ToHashSet();
            HashSet<string> toClients = Arguments("Broadcast", 1), toServer = Arguments("SendToServer", 1);
            HashSet<string> clientRegistered = Arguments("RegisterPacket", 1), serverRegistered = Arguments("RegisterPacket", 2);
            Check(toClients.Count >= 11 && toClients.IsSubsetOf(clientRegistered),
                "every packet type the authority broadcasts is registered by clients: " + string.Join(", ", toClients.Except(clientRegistered)));
            Check(toServer.Contains("RuptureImpactStatePacket") && toServer.IsSubsetOf(serverRegistered) && !toClients.Contains("RuptureImpactStatePacket"),
                "impact state packets travel from client to host only, where the host registers them");
        }

        // Per-peer lifecycle.
        string path = Path.Combine(Path.GetTempPath(), "rupture-mixed-" + Guid.NewGuid().ToString("N") + ".cfg");
        var config = new ConfigFile(path, false) { SaveOnConfigSet = false };
        var runtimeProperty = core.GetType("Rupture.MultiplayerRuntime", true).GetProperty("Current", Flags);
        object previousRuntime = runtimeProperty.GetValue(null);
        var clientTypeProperty = typeof(FikaBackendUtils).GetProperty(nameof(FikaBackendUtils.ClientType));
        object previousClientType = clientTypeProperty.GetValue(null);
        bool previousHeadless = FikaBackendUtils.IsHeadless;
        var peers = (IDictionary)network.GetField("Peers", Flags).GetValue(null);
        var rawLog = new RawLog();
        var senderField = network.GetField("_rawSender", Flags);
        object previousSender = senderField.GetValue(null);
        senderField.SetValue(null, Delegate.CreateDelegate(network.GetNestedType("RawSender", Flags), rawLog,
            typeof(RawLog).GetMethod(nameof(RawLog.Record))));
        try
        {
            configuration.GetMethod("Initialize", Flags).Invoke(null, new object[] { config });
            var runtime = Activator.CreateInstance(runtimeType, true);
            runtimeProperty.SetValue(null, runtime);
            bool Flag(string name) => (bool)runtimeType.GetProperty(name).GetValue(runtime);
            string[] visuals = (string[])configuration.GetMethod("CaptureVisuals", Flags).Invoke(null, null);
            NetPeer Peer(int id)
            {
                var peer = (NetPeer)RuntimeHelpers.GetUninitializedObject(typeof(NetPeer));
                typeof(NetPeer).GetField("Id", Flags).SetValue(peer, id);
                typeof(NetPeer).BaseType.GetField("_connectionState", Flags).SetValue(peer, ConnectionState.Connected);
                object state = Activator.CreateInstance(stateType, true);
                stateType.GetField("Peer", Flags).SetValue(state, peer);
                peers.Add(id, state);
                return peer;
            }
            string StatusOf(int id) => stateType.GetField("Status", Flags).GetValue(peers[id]).ToString();
            void Begin(string clientType)
            {
                Call("Reset");
                messages.Clear(); rawLog.Sent.Clear();
                clientTypeProperty.SetValue(null, Enum.Parse(clientTypeProperty.PropertyType, clientType));
                FikaBackendUtils.IsHeadless = false;
                network.GetField("_session", Flags).SetValue(null, new string('h', 32));
            }
            void Receive(NetPeer peer, string peerVersion, int peerProtocol, string session, bool requester, uint revision, string[] values)
            {
                var wire = new NetDataWriter();
                wire.Put(peerProtocol); wire.Put(peerVersion); wire.Put(session); wire.Put(requester); wire.Put(revision);
                wire.Put(values == null ? (byte)0 : (byte)values.Length);
                if (values != null) foreach (string value in values) wire.Put(value);
                Call("ReceiveRaw", peer, new NetDataReader(wire.CopyData()));
            }
            string peerSession = new string('p', 32);
            bool Trusted(NetPeer peer, string session) => (bool)network.GetMethod("EnvelopeTrusted", Flags).Invoke(null, new object[] { peer, session });
            bool Strict(NetPeer peer, string session) => (bool)network.GetMethod("SenderCompatible", Flags).Invoke(null, new object[] { peer, session });
            bool IsTerminal(int index, NetPeer to, bool client)
            {
                if (rawLog.Sent.Count <= index || !ReferenceEquals(rawLog.Sent[index].Peer, to)) return false;
                byte[] expected = client ? new byte[] { 0, marker, 0, 0, 0, 0 } : new byte[] { marker, 0, 0, 0, 0 };
                return rawLog.Sent[index].Bytes.SequenceEqual(expected);
            }
            void Server(NetPeer peer) => network.GetField("_serverPeer", Flags).SetValue(null, peer);

            // Client side.
            Begin("Client");
            NetPeer host = Peer(1); Server(host);
            Check(Flag("IsRemoteClient") && !Flag("IsLocalOnlyClient") && !Flag("IsNetworkAuthority") &&
                !(bool)network.GetProperty("ServerCompatible", Flags).GetValue(null),
                "a client waiting for its host's handshake keeps remote-client semantics");
            Receive(host, version, protocol, peerSession, false, 1, visuals);
            Check(StatusOf(1) == "Compatible" && (bool)network.GetProperty("ServerCompatible", Flags).GetValue(null) &&
                Flag("IsRemoteClient") && !Flag("IsLocalOnlyClient") && messages.Count == 0 && rawLog.Sent.Count == 0,
                "a valid host handshake keeps the client in synchronized mode");
            string originClient = new string('c', 32);
            Check(Trusted(null, originClient) && Trusted(null, peerSession) && !Strict(null, originClient) && Strict(null, peerSession),
                "a forwarded client envelope is trusted through the compatible host while host-originated packets still need the host's own session");
            Receive(host, "0.0.1", protocol, peerSession, false, 2, null);
            Check(StatusOf(1) == "Incompatible" && Flag("IsLocalOnlyClient") && !Flag("IsRemoteClient") && !Flag("IsNetworkAuthority") &&
                !(bool)network.GetProperty("ServerCompatible", Flags).GetValue(null) && messages.Count == 1 && messages[0].Contains("0.0.1"),
                "an invalid hello from the host switches the client to local-only play with one warning naming the host's release");
            Check(rawLog.Sent.Count == 1 && IsTerminal(0, host, client: true),
                "a client that latches its host as incompatible tells the host with a terminal handshake");
            Check(!Trusted(null, peerSession) && !Trusted(null, new string('o', 32)), "a local-only client trusts no damage envelope's Rupture context");
            Receive(host, version, protocol, peerSession, false, 3, visuals);
            Check(StatusOf(1) == "Incompatible" && Flag("IsLocalOnlyClient") && messages.Count == 1 && rawLog.Sent.Count == 1,
                "a host that was resolved as incompatible cannot be revived by a later valid hello");
            Call("Reset");
            Check(!Flag("IsLocalOnlyClient") && Flag("IsRemoteClient") && peers.Count == 0 && network.GetField("_session", Flags).GetValue(null) == null,
                "manager destruction resets the client to the default state");
            // A late destruction report of a replaced manager must not wipe the session that replaced it.
            var oldManager = HeadlessRecordingManager.Create(); var newManager = HeadlessRecordingManager.Create();
            Type destroyed = typeof(Fika.Core.Modding.Events.FikaNetworkManagerDestroyedEvent);
            network.GetField("_manager", Flags).SetValue(null, newManager); network.GetField("_localOnly", Flags).SetValue(null, true);
            Call("Destroyed", Activator.CreateInstance(destroyed, oldManager));
            Check(Flag("IsLocalOnlyClient") && network.GetField("_manager", Flags).GetValue(null) == newManager, "a stale manager's destruction does not reset the current session");
            Call("Destroyed", Activator.CreateInstance(destroyed, newManager));
            Check(!Flag("IsLocalOnlyClient") && network.GetField("_manager", Flags).GetValue(null) == null, "the current manager's destruction resets the session");

            // The host latched this client as incompatible while the client already trusts the host: the terminal handshake moves it to local play.
            Begin("Client");
            host = Peer(1); Server(host);
            Receive(host, version, protocol, peerSession, false, 1, visuals);
            Receive(host, version, 0, null, false, 0, null);
            Check(StatusOf(1) == "Incompatible" && Flag("IsLocalOnlyClient") && !Flag("IsRemoteClient") && rawLog.Sent.Count == 0 &&
                messages.Count == 1 && messages[0].Contains("no compatible Rupture"),
                "a terminal handshake from a compatible host switches the client to local play without echoing it back");
            Begin("Client");
            host = Peer(1); Server(host);
            Call("ApplyStatus", peers[1], Enum.Parse(outcomeType, "None"), true, "handshake timed out", true);
            Check(StatusOf(1) == "Incompatible" && Flag("IsLocalOnlyClient") && !Flag("IsRemoteClient") && messages.Count == 1,
                "a host that never answers is treated as having no Rupture when the handshake deadline passes");

            Begin("Client");
            host = Peer(1); Server(host);
            Call("LegacyHello", host);
            Check(StatusOf(1) == "Incompatible" && Flag("IsLocalOnlyClient"), "a pre-1.5.4 host hello marks the host incompatible instead of failing");

            Begin("Client");
            host = Peer(1); Server(host);
            Receive(host, version, protocol, peerSession, false, 1, new string[255]);
            Check(StatusOf(1) == "Incompatible" && Flag("IsLocalOnlyClient"), "a malformed host handshake is contained and marks the host incompatible");

            Begin("Client");
            host = Peer(1); Server(host);
            Receive(host, version, protocol, peerSession, false, 1, new string[3].Select(_ => "x").ToArray());
            Check(StatusOf(1) == "Incompatible" && Flag("IsLocalOnlyClient"), "a host snapshot of the wrong size is not adopted");

            Begin("Client");
            host = Peer(1); Server(host);
            NetPeer stranger = Peer(2);
            Receive(stranger, "0.0.1", protocol, peerSession, false, 1, null);
            Check(StatusOf(1) == "Pending" && !Flag("IsLocalOnlyClient"), "only the client's server peer can switch it to local-only play");

            // Host side: a peer without Rupture never changes the host's own role.
            Begin("Host");
            NetPeer guest = Peer(5), vanilla = Peer(6);
            Check(Flag("IsNetworkAuthority") && !Flag("IsRemoteClient") && !(bool)network.GetMethod("IsCompatible", Flags).Invoke(null, new object[] { guest }),
                "a peer is not compatible until it completes the handshake");
            Receive(guest, version, protocol, peerSession, false, 0, null);
            Check(StatusOf(5) == "Compatible" && (bool)network.GetMethod("IsCompatible", Flags).Invoke(null, new object[] { guest }),
                "a client's valid handshake makes it a compatible peer");
            Call("ApplyStatus", peers[6], Enum.Parse(outcomeType, "None"), true, "handshake timed out", true);
            Receive(vanilla, version, protocol, peerSession, false, 0, null);
            Check(StatusOf(6) == "Incompatible" && !(bool)network.GetMethod("IsCompatible", Flags).Invoke(null, new object[] { vanilla }) &&
                !Flag("IsLocalOnlyClient") && Flag("IsNetworkAuthority") && messages.Count == 1 && rawLog.Sent.Count == 1 && IsTerminal(0, vanilla, client: false),
                "a client without Rupture is dropped from Rupture traffic with one warning and a terminal handshake, and its late hello does not revive it");
            Check(Trusted(guest, peerSession) && !Trusted(guest, new string('x', 32)) && !Trusted(vanilla, peerSession),
                "the host trusts an envelope only from a compatible client with exactly the client's session");
            Receive(guest, "0.0.1", protocol, peerSession, false, 0, null);
            Check(StatusOf(5) == "Incompatible" && !Flag("IsLocalOnlyClient") && rawLog.Sent.Count == 2 && IsTerminal(1, guest, client: false),
                "a compatible client that sends an invalid hello is dropped from Rupture traffic and told so");
            Receive(guest, version, 0, null, false, 0, null);
            Check(rawLog.Sent.Count == 2, "a peer that is already incompatible is not notified again");
            Begin("Host");
            guest = Peer(5);
            Receive(guest, version, protocol, peerSession, false, 0, null);
            Receive(guest, version, 0, null, false, 0, null);
            Check(StatusOf(5) == "Incompatible" && rawLog.Sent.Count == 0, "a client's terminal handshake drops it from the host's Rupture traffic without an echo");
        }
        finally
        {
            Call("Reset");
            senderField.SetValue(null, previousSender);
            runtimeProperty.SetValue(null, previousRuntime);
            clientTypeProperty.SetValue(null, previousClientType);
            FikaBackendUtils.IsHeadless = previousHeadless;
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
