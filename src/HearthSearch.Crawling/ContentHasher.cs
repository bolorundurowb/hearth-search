using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace HearthSearch.Crawling;

public static class ContentHasher
{
    public static string ComputeExactHash(string text)
    {
        string normalized = NormalizeWhitespace(text);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    public static ulong ComputeSimHash(string text)
    {
        var tokens = Tokenize(text);
        if (tokens.Count == 0)
        {
            return 0UL;
        }

        Span<int> weights = stackalloc int[64];
        foreach (string token in tokens)
        {
            AddFeature(ref weights, Hash64(token));
        }

        // Include 3-word shingles so word order contributes to near-duplicate detection.
        for (int i = 0; i + 2 < tokens.Count; i++)
        {
            string shingle = $"{tokens[i]} {tokens[i + 1]} {tokens[i + 2]}";
            AddFeature(ref weights, Hash64(shingle));
        }

        ulong fingerprint = 0UL;
        for (int bit = 0; bit < 64; bit++)
        {
            if (weights[bit] > 0)
            {
                fingerprint |= 1UL << bit;
            }
        }

        return fingerprint;
    }

    public static int HammingDistance(ulong left, ulong right) =>
        BitOperations.PopCount(left ^ right);

    public static bool IsNearDuplicate(ulong left, ulong right, int maximumDistance = 3) =>
        HammingDistance(left, right) <= maximumDistance;

    internal static string NormalizeWhitespace(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        bool previousWhitespace = true;
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!previousWhitespace)
                {
                    builder.Append(' ');
                    previousWhitespace = true;
                }
            }
            else
            {
                builder.Append(c);
                previousWhitespace = false;
            }
        }

        if (builder.Length > 0 && builder[^1] == ' ')
        {
            builder.Length--;
        }

        return builder.ToString();
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();

        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(char.ToLowerInvariant(c));
            }
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static void AddFeature(ref Span<int> weights, ulong hash)
    {
        for (int bit = 0; bit < 64; bit++)
        {
            weights[bit] += ((hash >> bit) & 1UL) == 1UL ? 1 : -1;
        }
    }

    // 64-bit FNV-1a hash.
    private static ulong Hash64(string value)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        ulong hash = offsetBasis;
        foreach (byte b in Encoding.UTF8.GetBytes(value))
        {
            hash ^= b;
            hash *= prime;
        }

        return hash;
    }
}
