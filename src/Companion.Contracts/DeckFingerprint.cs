using System.Security.Cryptography;
using System.Text;

namespace Companion.Contracts;

/// <summary>SHA-256 over the sorted "oracle_id:qty" lines of the main deck; name (lowercase), then id, when no oracle id (§4).</summary>
public static class DeckFingerprint
{
    public static string Compute(IEnumerable<CardRef> main)
    {
        var keys = main
            .Select(c => $"{c.OracleId ?? c.Name?.ToLowerInvariant() ?? (c.MtgoId is { } m ? $"mtgo:{m}" : $"arena:{c.ArenaId}")}:{c.Qty}")
            .Order(StringComparer.Ordinal);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", keys)));
        return Convert.ToHexStringLower(bytes);
    }
}
