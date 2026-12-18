using System.Collections.Generic;
using PerfectRandom.Sulfur.Core.Units;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// Compares units by reference. A table that must still recognise a unit after it is destroyed (a dead enemy, a
    /// summon that already exploded) cannot use the default <c>UnityEngine.Object</c> equality: a destroyed object's
    /// instance id reads 0, so its hash moves and it compares equal to null.
    /// </summary>
    internal sealed class UnitByReferenceComparer : IEqualityComparer<Unit>
    {
        public static readonly UnitByReferenceComparer Instance = new UnitByReferenceComparer();

        public bool Equals(Unit? x, Unit? y) => ReferenceEquals(x, y);

        public int GetHashCode(Unit obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
