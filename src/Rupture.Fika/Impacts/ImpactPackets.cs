using EFT;
using System;
using Fika.Core.Networking.LiteNetLib.Utils;
using UnityEngine;

namespace Rupture.Impacts;

/// <summary>
/// Handshake of Rupture 1.5.3 and older, which sent it as a registered Fika packet. The type name keeps its wire
/// identity (Fika hashes it) so a 1.5.x peer's hello is consumed here instead of raising a parse failure that would
/// drop the rest of the receive chain. Whatever layout the old release used is skipped; the handler only records the peer as incompatible.
/// </summary>
internal struct RuptureHelloPacket : INetSerializable
{
    public void Serialize(NetDataWriter writer) { }
    public void Deserialize(NetDataReader reader) => reader.SkipBytes(reader.AvailableBytes);
}

// The victim network ID, unmodified stock DamagePacket bytes and momentum travel as one message.
// Stock damage is deserialized and executed once, never reconstructed or reapplied.
internal struct RuptureDamageEnvelope : INetSerializable
{
    public string Session;
    public uint Sequence;
    public ImpactSample Sample;
    public byte[] Damage;
    public void Serialize(NetDataWriter writer)
    {
        writer.Put(Session); writer.Put(Sequence); Sample.Serialize(writer); writer.PutBytesWithLength(Damage);
    }
    public void Deserialize(NetDataReader reader)
    {
        Session = reader.GetString(32); Sequence = reader.GetUInt(); Sample.Deserialize(reader); Damage = reader.GetBytesWithLength();
    }
}

internal enum ImpactStateOperation : byte { Death = 1, Corpse = 2 }
internal struct RuptureImpactStatePacket : INetSerializable
{
    public string Session;
    public uint Sequence;
    public ImpactStateOperation Operation;
    public string ProfileId;
    public int PlayerId;
    public uint DeathSequence;
    public EBodyPart Part;
    public EBodyPartColliderType ColliderType;
    public EDamageType DamageType;
    public float Damage;
    public float Penetration;
    public Vector3 Point;
    public Vector3 Direction;
    public Vector3 MasterOrigin;
    public ImpactSample Sample;
    public float LeftArm, RightArm, LeftLeg, RightLeg;
    public void Serialize(NetDataWriter writer)
    {
        writer.Put(Session); writer.Put(Sequence); writer.Put((byte)Operation); writer.Put(ProfileId); writer.Put(PlayerId);
        writer.Put(DeathSequence); writer.Put((byte)Part); writer.Put((int)ColliderType); writer.Put((int)DamageType);
        writer.Put(Damage); writer.Put(Penetration); writer.PutUnmanaged(Point); writer.PutUnmanaged(Direction); Sample.Serialize(writer);
        writer.Put(LeftArm); writer.Put(RightArm); writer.Put(LeftLeg); writer.Put(RightLeg);
        writer.PutUnmanaged(MasterOrigin);
    }
    public void Deserialize(NetDataReader reader)
    {
        Session = reader.GetString(32); Sequence = reader.GetUInt(); Operation = (ImpactStateOperation)reader.GetByte();
        ProfileId = reader.GetString(128); PlayerId = reader.GetInt(); DeathSequence = reader.GetUInt();
        Part = (EBodyPart)reader.GetByte(); ColliderType = (EBodyPartColliderType)reader.GetInt(); DamageType = (EDamageType)reader.GetInt();
        Damage = reader.GetFloat(); Penetration = reader.GetFloat(); Point = reader.GetUnmanaged<Vector3>(); Direction = reader.GetUnmanaged<Vector3>();
        Sample.Deserialize(reader); LeftArm = reader.GetFloat(); RightArm = reader.GetFloat(); LeftLeg = reader.GetFloat(); RightLeg = reader.GetFloat();
        MasterOrigin = reader.GetUnmanaged<Vector3>();
    }
}
