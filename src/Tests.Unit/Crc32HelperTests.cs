using Core.Client.Helpers;

namespace Tests.Unit;

public sealed class Crc32HelperTests : IDisposable
{
    private readonly string _tempFile;

    public Crc32HelperTests()
    {
        _tempFile = Path.GetTempFileName();
    }

    public void Dispose()
    {
        try { File.Delete(_tempFile); } catch { }
    }

    [Fact]
    public void GetCrc32_ReturnsNonNegativeLong()
    {
        File.WriteAllText(_tempFile, "test data for crc32");
        var crc = Crc32Helper.GetCrc32(_tempFile);
        Assert.True(crc >= 0);
    }

    [Fact]
    public void GetCrc32_SameContent_ReturnsSameHash()
    {
        File.WriteAllText(_tempFile, "hello world");
        var crc1 = Crc32Helper.GetCrc32(_tempFile);
        var crc2 = Crc32Helper.GetCrc32(_tempFile);
        Assert.Equal(crc1, crc2);
    }

    [Fact]
    public void GetCrc32_DifferentContent_ReturnsDifferentHash()
    {
        var file2 = Path.GetTempFileName();
        try
        {
            File.WriteAllText(_tempFile, "hello world");
            File.WriteAllText(file2, "different data");

            var crc1 = Crc32Helper.GetCrc32(_tempFile);
            var crc2 = Crc32Helper.GetCrc32(file2);
            Assert.NotEqual(crc1, crc2);
        }
        finally
        {
            try { File.Delete(file2); } catch { }
        }
    }

    [Fact]
    public void GetCrc32Hex_StartsWith0x()
    {
        File.WriteAllText(_tempFile, "test");
        var hex = Crc32Helper.GetCrc32Hex(_tempFile);
        Assert.StartsWith("0x", hex, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(10, hex.Length); // 0x + 8 hex chars
    }

    /// <summary>Verifies the numeric and hexadecimal results against standard CRC-32 values.</summary>
    /// <param name="contents">Text to hash without a byte-order mark.</param>
    /// <param name="expected">Known CRC-32 value.</param>
    /// <param name="expectedHex">Known CRC-32 value formatted for manifests.</param>
    [Theory]
    [InlineData("", 0L, "0x00000000")]
    [InlineData("123456789", 0xCBF43926L, "0xCBF43926")]
    public void GetCrc32_KnownVectors_ReturnsExpectedHash(string contents, long expected, string expectedHex)
    {
        File.WriteAllText(_tempFile, contents);
        Assert.Equal(expected, Crc32Helper.GetCrc32(_tempFile));
        Assert.Equal(expectedHex, Crc32Helper.GetCrc32Hex(_tempFile));
    }
}
