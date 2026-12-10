using Core.Client.Helpers;

namespace Tests.Unit;

/// <summary>Verifies SHA-256 digest matching and cancellation.</summary>
public sealed class Sha256HelperTests
{
    /// <summary>Verifies digest matching against a standard SHA-256 vector.</summary>
    /// <param name="digest">The supplied digest.</param>
    /// <param name="matches">Whether the digest describes the file.</param>
    [Theory]
    [InlineData("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", true)]
    [InlineData("SHA256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", true)]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ae", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public async Task MatchesAsync_KnownVector_ValidatesPublishedDigest(string? digest, bool matches)
    {
        var file = Path.GetTempFileName();
        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            await File.WriteAllTextAsync(file, "abc", cancellationToken);
            Assert.Equal(matches, await Sha256Helper.MatchesAsync(file, digest, cancellationToken));
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Verifies cancellation is observed before opening the file.</summary>
    [Fact]
    public async Task MatchesAsync_Cancelled_StopsBeforeOpeningFile()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        var missingFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Sha256Helper.MatchesAsync(missingFile, "digest", cancellation.Token));
    }
}
