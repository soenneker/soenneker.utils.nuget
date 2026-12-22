using NuGet.Versioning;
using System.Collections.Generic;

namespace Soenneker.Utils.NuGet;

internal readonly struct VersionIndexComparer((NuGetVersion Version, string Text)[] keys) : IComparer<int>
{
    public int Compare(int left, int right)
    {
        int order = keys[right].Version.CompareTo(keys[left].Version);
        return order != 0 ? order : left.CompareTo(right);
    }
}
