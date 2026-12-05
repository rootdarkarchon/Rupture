using System;
using Fika.Core.Networking.LiteNetLib.Utils;

namespace Rupture.Impacts;

/// <summary>
/// The Rupture hello, carried as a raw message that stock Fika ignores instead of as a registered packet.
/// Client messages are <c>[0x00 relay flag][HandshakeMarker][payload]</c>; server messages are
/// <c>[HandshakeMarker][payload]</c>. Not an <see cref="INetSerializable"/>: it must never enter a Fika packet processor.
/// </summary>
internal struct RuptureHandshake
{
    public int Protocol;
    public string Version;
    public string Session;
    public bool IsHeadlessRequester;
    public uint ConfigurationRevision;
    public string[] VisualConfiguration;

    /// <summary>Writes the payload that follows <see cref="FikaImpactNetwork.HandshakeMarker"/>.</summary>
    public void Write(NetDataWriter writer)
    {
        writer.Put(Protocol); writer.Put(Version); writer.Put(Session); writer.Put(IsHeadlessRequester); writer.Put(ConfigurationRevision);
        writer.Put((byte)(VisualConfiguration?.Length ?? 0));
        if (VisualConfiguration != null) foreach (string value in VisualConfiguration) writer.Put(value);
    }

    /// <summary>
    /// Reads a payload. A different protocol or version is returned with only the fields read so far, because
    /// the remainder of another release's layout is never interpreted. Malformed counts throw <see cref="FormatException"/>.
    /// </summary>
    public static RuptureHandshake Read(NetDataReader reader)
    {
        RuptureHandshake packet = new RuptureHandshake { Protocol = reader.GetInt() };
        if (packet.Protocol != FikaImpactNetwork.Protocol) return packet;
        packet.Version = reader.GetString(32);
        if (packet.Version != FikaImpactNetwork.Version) return packet;
        packet.Session = reader.GetString(32); packet.IsHeadlessRequester = reader.GetBool();
        packet.ConfigurationRevision = reader.GetUInt();
        int count = reader.GetByte();
        if (count != 0 && count != RuptureConfiguration.SynchronizedCount) throw new FormatException("Invalid visual configuration count.");
        packet.VisualConfiguration = count == 0 ? null : new string[count];
        for (int i = 0; i < count; i++) packet.VisualConfiguration[i] = reader.GetString(64);
        return packet;
    }
}
