using EFT;
using UnityEngine;

namespace Rupture.Impacts;

/// <summary>
/// What a local-only client may reconstruct about the death of a player it does not own. The authority runs no Rupture there, so
/// nothing carries the lethal hit; the only evidence is the last shot this client saw land on the victim and the blast registry.
/// </summary>
internal static class ObservedDeathPolicy
{
    /// <summary>A hit older than this cannot be the cause of a death: the death notification trails its shot by the network latency only.</summary>
    internal const float FreshnessSeconds = 3f;

    /// <summary>The gore a reconstructed death may run.</summary>
    internal enum Kind : byte
    {
        /// <summary>Lifecycle only: a ragdoll registers, no gore.</summary>
        LifecycleOnly,
        /// <summary>The recorded bullet hit stands in for the lethal damage (dismemberment, head wound, blood).</summary>
        Projectile,
        /// <summary>A registered blast near the victim stands in for the lethal radial damage.</summary>
        Explosion
    }

    /// <summary>Whether something recorded <paramref name="age"/> seconds ago is still a plausible cause of a death happening now.</summary>
    internal static bool IsFresh(float age) => age >= 0f && age <= FreshnessSeconds;

    /// <summary>
    /// Whether a recorded hit carries what the lethal policies need: a valid ballistic sample, positive damage, a finite hit point
    /// and a direction. Anything less would make the policies invent momentum or geometry.
    /// </summary>
    internal static bool IsUsableHit(bool sampleValid, float damage, Vector3 hitPoint, Vector3 direction) =>
        sampleValid && LimbImpactPolicy.Positive(damage) && ExplosionSeverPolicy.Finite(hitPoint) &&
        ExplosionSeverPolicy.Finite(direction) && direction.sqrMagnitude > 0.0001f;

    /// <summary>Whether a registered blast reached the victim: recent, a known positive radius, and the victim inside it.</summary>
    internal static bool BlastCovers(float blastAge, float distance, float radius) =>
        IsFresh(blastAge) && LimbImpactPolicy.Positive(radius) && distance >= 0f && distance <= radius;

    /// <summary>
    /// Picks the gore for a death with the reported <paramref name="cause"/>. Only a bullet death with a fresh usable hit, or an
    /// explosive death with a covering blast, is reconstructed; every other death, and any missing evidence, degrades to lifecycle only.
    /// </summary>
    internal static Kind Classify(EDamageType cause, bool hasHit, float hitAge, bool hitUsable, bool hasBlast)
    {
        if (DeathImpactPolicy.IsExplosion(cause)) return hasBlast ? Kind.Explosion : Kind.LifecycleOnly;
        return cause == EDamageType.Bullet && hasHit && hitUsable && IsFresh(hitAge) ? Kind.Projectile : Kind.LifecycleOnly;
    }
}
