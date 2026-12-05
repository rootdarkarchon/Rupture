using System;
using System.Reflection;
using EFT;
using UnityEngine;

internal static class ObservedDeathPolicyTests
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL: " + name); Console.WriteLine("PASS: " + name); }

    internal static void Run(Assembly assembly)
    {
        Type policy = assembly.GetType("Rupture.Impacts.ObservedDeathPolicy", true);
        Type kind = policy.GetNestedType("Kind", Flags);
        object lifecycle = Enum.Parse(kind, "LifecycleOnly"), projectile = Enum.Parse(kind, "Projectile"), explosion = Enum.Parse(kind, "Explosion");
        object Classify(EDamageType cause, bool hasHit, float age, bool usable, bool blast) =>
            policy.GetMethod("Classify", Flags).Invoke(null, new object[] { cause, hasHit, age, usable, blast });
        bool Usable(bool sample, float damage, Vector3 point, Vector3 direction) =>
            (bool)policy.GetMethod("IsUsableHit", Flags).Invoke(null, new object[] { sample, damage, point, direction });
        bool Covers(float age, float distance, float radius) =>
            (bool)policy.GetMethod("BlastCovers", Flags).Invoke(null, new object[] { age, distance, radius });

        Check(Equals(Classify(EDamageType.Bullet, true, 0.2f, true, false), projectile), "a fresh usable hit supplies the lethal bullet");
        Check(Equals(Classify(EDamageType.Bullet, true, 3f, true, false), projectile), "the freshness window includes its limit");
        foreach (float age in new[] { 3.01f, 60f, -0.1f, float.NaN })
            Check(Equals(Classify(EDamageType.Bullet, true, age, true, false), lifecycle), "an out-of-window hit never supplies a lethal bullet: " + age);
        Check(Equals(Classify(EDamageType.Bullet, false, 0f, false, false), lifecycle) && Equals(Classify(EDamageType.Bullet, true, 0.2f, false, false), lifecycle),
            "a missing or unusable hit degrades to lifecycle only");
        foreach (EDamageType cause in new[] { EDamageType.HeavyBleeding, EDamageType.LightBleeding, EDamageType.Melee, EDamageType.Poison })
            Check(Equals(Classify(cause, true, 0.2f, true, true), lifecycle), "a death by another cause never borrows a bullet or blast: " + cause);
        foreach (EDamageType cause in new[] { EDamageType.Explosion, EDamageType.Landmine, EDamageType.GrenadeFragment })
        {
            Check(Equals(Classify(cause, true, 0.2f, true, true), explosion), "an explosive death with a covering blast is spatial: " + cause);
            Check(Equals(Classify(cause, true, 0.2f, true, false), lifecycle), "an explosive death without a blast stays lifecycle only, whatever bullet was seen: " + cause);
        }

        Vector3 point = new Vector3(1, 2, 3), direction = new Vector3(0, 0, 1);
        Check(Usable(true, 40f, point, direction), "a valid sample with damage and geometry is usable");
        Check(!Usable(false, 40f, point, direction) && !Usable(true, 0f, point, direction) && !Usable(true, float.NaN, point, direction),
            "an invalid sample or non-positive damage is unusable");
        Check(!Usable(true, 40f, new Vector3(float.NaN, 0, 0), direction) && !Usable(true, 40f, point, Vector3.zero) &&
            !Usable(true, 40f, point, new Vector3(0, float.PositiveInfinity, 0)), "unusable geometry is rejected rather than invented");

        Check(Covers(1f, 4f, 6f) && Covers(0f, 6f, 6f), "a recent blast covers a victim inside its radius");
        Check(!Covers(1f, 6.1f, 6f) && !Covers(4f, 1f, 6f) && !Covers(1f, 1f, 0f) && !Covers(1f, float.NaN, 6f) && !Covers(1f, 1f, float.NaN),
            "an old blast, a distant victim or unknown metadata is not a cause");
    }
}
