using System.Text;
﻿using Core.All.Enums;
using Ports.Releases;

namespace Tests.Unit;

public sealed class PortsRepositoriesProviderTests
{
    private readonly PortsRepositoriesProvider _provider = new();

    [Fact]
    public void GetRepo_BuildGDX_ReturnsCorrectRepo()
    {
        var repo = _provider.GetRepo(PortEnum.BuildGDX);
        Assert.NotNull(repo.RepoUrl);
        Assert.Contains("fgsfds/BuildGDX-Releases", repo.RepoUrl!.ToString());
        Assert.NotNull(repo.WindowsReleasePredicate);
        Assert.Null(repo.LinuxReleasePredicate);
    }

    [Fact]
    public void GetRepo_Raze_ReturnsWithBothPredicates()
    {
        var repo = _provider.GetRepo(PortEnum.Raze);
        Assert.NotNull(repo.WindowsReleasePredicate);
        Assert.NotNull(repo.LinuxReleasePredicate);
        Assert.Contains("ZDoom/Raze", repo.RepoUrl!.ToString());
    }

    [Fact]
    public void GetRepo_EDuke32_HasCustomParserAndNoPredicates()
    {
        var repo = _provider.GetRepo(PortEnum.EDuke32);
        Assert.NotNull(repo.RepoUrl);
        Assert.Null(repo.WindowsReleasePredicate);
        Assert.Null(repo.LinuxReleasePredicate);
        Assert.NotNull(repo.CustomReleaseParser);
    }

    /// <summary>
    ///     Verifies that the EDuke32 release parser selects a Windows x64 asset and extracts its version.
    /// </summary>
    [Fact]
    public void ParseEDuke32Release_SelectsWindowsX64Asset()
    {
        var parser = _provider.GetRepo(PortEnum.EDuke32).CustomReleaseParser;
        Assert.NotNull(parser);
        const string asset = "https://dukeworld.com/eduke32/synthesis/eduke32_win64_20261208-12345-abcdef.zip";
        var html = $"""
            <a href="https://dukeworld.com/eduke32/synthesis/eduke32_win32_20261208-12345-abcdef.zip">Windows x86</a>
            <a href="{asset}">Windows x64</a>
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(html));

        var release = parser(stream);

        Assert.NotNull(release);
        Assert.Equal(OSEnum.Windows, release.SupportedOS);
        Assert.Equal("r12345", release.Version);
        Assert.Equal(new Uri(asset), release.DownloadUrl);
    }

    [Fact]
    public void GetRepo_VoidSW_ReturnsNullRepoUrl()
    {
        var repo = _provider.GetRepo(PortEnum.VoidSW);
        Assert.Null(repo.RepoUrl);
        Assert.Null(repo.WindowsReleasePredicate);
        Assert.Null(repo.LinuxReleasePredicate);
    }

    [Fact]
    public void GetRepo_NBlood_HasSharedCacheKey()
    {
        var repo = _provider.GetRepo(PortEnum.NBlood);
        Assert.Equal("nukeykt/NBlood", repo.SharedCacheKey);
        Assert.Contains("nukeykt/NBlood", repo.RepoUrl!.ToString());
    }

    [Fact]
    public void GetRepo_PCExhumed_SharesCacheWithNBlood()
    {
        var repo = _provider.GetRepo(PortEnum.PCExhumed);
        Assert.Equal("nukeykt/NBlood", repo.SharedCacheKey);
    }

    [Fact]
    public void GetRepo_Rednukem_SharesCacheWithNBlood()
    {
        var repo = _provider.GetRepo(PortEnum.Rednukem);
        Assert.Equal("nukeykt/NBlood", repo.SharedCacheKey);
    }

    [Fact]
    public void GetRepo_NotBlood_HasVersionSelector()
    {
        var repo = _provider.GetRepo(PortEnum.NotBlood);
        Assert.NotNull(repo.VersionSelector);
        Assert.Contains("clipmove/NotBlood", repo.RepoUrl!.ToString());
    }

    [Fact]
    public void GetRepo_Fury_ReturnsNullRepoUrl()
    {
        var repo = _provider.GetRepo(PortEnum.Fury);
        Assert.Null(repo.RepoUrl);
    }

    [Fact]
    public void GetRepo_DosBox_HasCompoundPredicate()
    {
        var repo = _provider.GetRepo(PortEnum.DosBox);
        Assert.NotNull(repo.WindowsReleasePredicate);
        Assert.Null(repo.LinuxReleasePredicate);
        Assert.Contains("dosbox-staging/dosbox-staging", repo.RepoUrl!.ToString());
    }

    [Fact]
    public void GetRepo_ZeroRecomp_HasCustomParser()
    {
        var repo = _provider.GetRepo(PortEnum.ZeroRecomp);
        Assert.NotNull(repo.RepoUrl);
        Assert.NotNull(repo.CustomReleaseParser);
        Assert.Null(repo.WindowsReleasePredicate);
    }

    [Fact]
    public void GetRepo_StubNotSupported_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>((Action)(() => _provider.GetRepo(PortEnum.Stub)));
    }

    [Fact]
    public void GetRepo_AllPortEnums_ReturnNonNullExceptExcluded()
    {
        var allEnums = Enum.GetValues<PortEnum>();
        foreach (var portEnum in allEnums)
        {
            if (portEnum is PortEnum.Stub)
            {
                Assert.Throws<ArgumentOutOfRangeException>((Action)(() => _provider.GetRepo(portEnum)));
            }
            else
            {
                var repo = _provider.GetRepo(portEnum);
                Assert.NotNull(repo);
            }
        }
    }
}
