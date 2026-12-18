using System;
using UnityEngine;
using Unity.Mathematics;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Weapons;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// GU111-11: which muzzle each projectile of the local player's trigger pull left from, as the game dispatched it.
    ///
    /// <para>Since game 1.1 a gun with per-round barrels (<c>Weapon.barrelTransformsPerAmmo</c>: the Arbiter 2 and the
    /// Dakota) fires each round of a pull from its own barrel: <c>Weapon.Shoot</c> switches the barrel before the round's
    /// pellets are dispatched. Each <c>DispatchProjectile</c> writes the muzzle it used into
    /// <c>EquipmentManager.lastFiredProjectile</c>, so read after the whole pull that holds the last barrel only.</para>
    ///
    /// <para>The <c>Shoot</c> prefix opens a window for the local player's gun; a postfix on <c>DispatchProjectile</c>
    /// counts every dispatch and starts a new run whenever the barrel object the game used changed (an attachment's
    /// override, a per-round barrel or the gun's own barrel; no vanilla selection rule is repeated here). The position
    /// is the one the dispatch wrote. The <c>Shoot</c> postfix closes the window and hands the runs to the capture.</para>
    ///
    /// <para>GU111-12: a pull can go on after <c>Shoot</c> returned (a charged Wyatt dispatches its extra rounds
    /// right after <c>base.Shoot()</c>, inside <c>FireWyatt</c>). The caller then marks the end of <c>Shoot</c> with
    /// <see cref="MarkShootEnd"/> and closes the window later; the dispatches after the mark are the pull's
    /// <see cref="ShotBarrels.Trailing"/> rounds and keep extending its runs.</para>
    ///
    /// <para>Windows never nest (no <c>Shoot</c> starts another); a throwing <c>Shoot</c> skips its postfix and the
    /// next <see cref="Begin"/> resets. Dispatches outside a window (enemy guns, a spray's later frames, a beam's visual
    /// shots) cost one reference compare.</para>
    /// </summary>
    // Executes on: All (the firing end)
    internal static class ShotBarrelRecorder
    {
        /// <summary>Most runs one pull records (run 0 included): the message's bound plus its Origin. Later muzzles
        /// fold into the last run.</summary>
        internal const int MaxRuns = NetPlayerWeaponFire.MaxBarrelRuns + 1;

        private static bool _supported;
        private static Weapon? _weapon;
        private static Transform? _lastBarrel;
        private static int _dispatched;
        private static int _runs;
        private static int _shootEnd = -1;
        private static readonly Vector3[] _origin = new Vector3[MaxRuns];
        private static readonly int[] _first = new int[MaxRuns];

        /// <summary>The <c>DispatchProjectile</c> postfix is in: the recorder knows every dispatch of a pull.</summary>
        internal static bool Supported => _supported;

        internal static void MarkSupported() => _supported = true;

        /// <summary><c>Weapon.Shoot</c> prefix. Another gun's Shoot leaves an open window alone.</summary>
        internal static void Begin(Weapon weapon)
        {
            if (!_supported || !PlayerWeaponFireManager.IsLocalPlayerGun(weapon)) return;
            _weapon = weapon;
            _lastBarrel = null;
            _dispatched = 0;
            _runs = 0;
            _shootEnd = -1;
        }

        /// <summary>GU111-12: <c>Shoot</c> returned but the pull goes on; later dispatches are trailing rounds.</summary>
        internal static void MarkShootEnd(Weapon weapon)
        {
            if (_weapon != null && ReferenceEquals(weapon, _weapon)) _shootEnd = _dispatched;
        }

        /// <summary><c>Weapon.DispatchProjectile</c> postfix.</summary>
        internal static void OnDispatched(Weapon weapon)
        {
            if (!ReferenceEquals(weapon, _weapon)) return;
            _dispatched++;
            Transform barrel = weapon.BarrelTransform;
            if (_runs > 0 && ReferenceEquals(barrel, _lastBarrel)) return;
            if (_runs == MaxRuns) return; // folds into the last run
            EquipmentManager em = weapon.equipmentManager;
            if (em == null) return;
            float3 b = em.lastFiredProjectile.ray.barrelPosition; // the muzzle this dispatch used
            _lastBarrel = barrel;
            _origin[_runs] = new Vector3(b.x, b.y, b.z);
            _first[_runs] = _dispatched - 1;
            _runs++;
        }

        /// <summary><c>Weapon.Shoot</c> postfix: closes the window. Allocates only for a pull that used two muzzles or
        /// more. A pull whose dispatches left no muzzle to read is reported as not recorded (the capture then falls back
        /// to the last dispatch).</summary>
        internal static ShotBarrels End(Weapon weapon)
        {
            if (_weapon == null || !ReferenceEquals(weapon, _weapon)) return default;
            var r = new ShotBarrels { Recorded = _dispatched == 0 || _runs > 0 };
            if (r.Recorded)
            {
                r.Dispatched = _dispatched;
                if (_shootEnd >= 0) r.Trailing = _dispatched - _shootEnd;
                if (_runs > 0) r.First = _origin[0];
                if (_runs > 1)
                {
                    var extra = new NetBarrelRun[_runs - 1];
                    for (int i = 1; i < _runs; i++)
                        extra[i - 1] = new NetBarrelRun { FirstProjectile = (ushort)Math.Min(_first[i], ushort.MaxValue), Origin = _origin[i] };
                    r.Extra = extra;
                }
            }
            _weapon = null;
            _lastBarrel = null;
            _shootEnd = -1;
            return r;
        }
    }

    /// <summary>What <see cref="ShotBarrelRecorder"/> saw during one pull of the local player's gun.</summary>
    internal struct ShotBarrels
    {
        /// <summary>The recorder watched this pull; otherwise the other fields are empty and the capture falls back to
        /// the last dispatch.</summary>
        public bool Recorded;
        /// <summary>Projectiles dispatched during the pull (a spray's later frames are not in it).</summary>
        public int Dispatched;
        /// <summary>GU111-12: of those, the ones dispatched after <c>Shoot</c> returned (a charged Wyatt's extra
        /// rounds), one projectile each.</summary>
        public int Trailing;
        /// <summary>The muzzle of the pull's first projectile.</summary>
        public Vector3 First;
        /// <summary>The runs after the first, or null.</summary>
        public NetBarrelRun[]? Extra;
    }
}
