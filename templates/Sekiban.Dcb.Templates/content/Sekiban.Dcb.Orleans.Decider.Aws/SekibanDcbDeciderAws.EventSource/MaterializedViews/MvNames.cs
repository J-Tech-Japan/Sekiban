using System.Security.Cryptography;
using System.Text;

namespace Dcb.EventSource.MaterializedViews;

internal static class MvNames
{
    // PostgreSQL identifiers have at most 63 bytes. The library shortens table names to fit, but the prefix and
    // the suffix of an index name can still exceed the limit. A longer name keeps its head and gets a stable hash.
    internal static string Index(string physicalTable, string suffix)
    {
        const int maxLength = 63;
        const int hashLength = 9;
        var available = maxLength - "idx__".Length - suffix.Length;
        if (physicalTable.Length <= available)
        {
            return $"idx_{physicalTable}_{suffix}";
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(physicalTable)))[..(hashLength - 1)]
            .ToLowerInvariant();
        return $"idx_{physicalTable[..(available - hashLength)]}_{hash}_{suffix}";
    }
}
