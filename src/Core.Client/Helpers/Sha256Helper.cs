using System.Security.Cryptography;

namespace Core.Client.Helpers;

/// <summary>Verifies downloaded files against SHA-256 digests.</summary>
public static class Sha256Helper
{
    /// <summary>Checks a file against a required hexadecimal digest with an optional SHA-256 prefix.</summary>
    /// <param name="path">Path to the downloaded file.</param>
    /// <param name="expectedHash">The published digest. A missing digest cannot match.</param>
    /// <param name="cancellationToken">Cancels file hashing.</param>
    /// <returns>Whether the file's digest matches the published digest.</returns>
    public static async Task<bool> MatchesAsync(string path, string? expectedHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(expectedHash))
        {
            return false;
        }

        const string Prefix = "sha256:";
        if (expectedHash.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            expectedHash = expectedHash[Prefix.Length..];
        }

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var streamScope = stream.ConfigureAwait(false);
        var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return expectedHash.Equals(Convert.ToHexString(digest), StringComparison.OrdinalIgnoreCase);
    }
}
