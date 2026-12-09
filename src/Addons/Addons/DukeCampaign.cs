using System.Collections.Immutable;

namespace Addons.Addons;

/// <summary>
///     Duke Nukem 3D campaign
/// </summary>
public sealed class DukeCampaign : BaseAddon
{
    /// <summary>
    ///     Path to the GRPINFO file used to discover this loose GRP campaign, if applicable.
    /// </summary>
    internal string? GrpInfoPath { get; init; }

    /// <summary>
    ///     Main .con file
    /// </summary>
    public required string? MainCon { get; init; }

    /// <summary>
    ///     Additional .con files
    /// </summary>
    public required ImmutableArray<string>? AdditionalCons { get; init; }

    /// <summary>
    ///     Main .rts file
    /// </summary>
    public required string? RTS { get; init; }
}
