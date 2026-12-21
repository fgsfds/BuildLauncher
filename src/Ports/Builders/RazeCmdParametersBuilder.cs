using Addons.Addons;
using Core.All.Enums;
using Core.All.Enums.Addons;
using Core.All.Enums.Versions;
using Games.Games;
using Ports.Ports;

namespace Ports.Builders;

/// <summary>
///     Command parameters builder for the Raze port.
/// </summary>
public sealed class RazeCmdParametersBuilder : CmdParametersBuilder
{
    /// <summary>
    ///     Initializes a new instance of the <see cref="RazeCmdParametersBuilder" /> class.
    /// </summary>
    public RazeCmdParametersBuilder(BaseGame game, BaseAddon addon, BasePort port)
        : base(game, addon, port)
    {
    }

    /// <summary>
    ///     Raze locates game files via its config file, so the game install folder is not added to the command line.
    /// </summary>
    protected override CmdParametersBuilder AppendGameDir(BaseGame game)
    {
        return this;
    }

    /// <inheritdoc />
    protected override void AppendBloodIniOption(string ini) => _ = AppendStart($@" -ini ""{ini}""");

    /// <inheritdoc />
    public override void AppendTcOrMapArgs(BaseAddon addon)
    {
        if (addon.Type is AddonTypeEnum.TC)
        {
            if (addon.Executables is not null)
            {
                //don't add addon dir if the port is overridden
            }
            else if (addon.FileInfo is null)
            {
                throw new InvalidOperationException("Campaign file info is required.");
            }
            else if (addon.FileInfo.Value.IsFolder)
            {
                _ = Append($@" {Port.CmdArguments.AddFile}""{addon.FileInfo.Value.PathToFolder}""");
            }
            else
            {
                _ = Append($@" {Port.CmdArguments.AddFile}""{Path.GetFullPath(addon.FileInfo.Value.PathToFile)}""");
            }
        }
        else if (addon.Type is AddonTypeEnum.Map)
        {
            AppendMapArgs(addon);
        }
        else
        {
            throw new NotSupportedException($"Mod type {addon.Type} is not supported");
        }
    }

    /// <inheritdoc />
    protected override CmdParametersBuilder AppendDukeArgs(DukeGame game, BaseAddon addon)
    {
        if (addon is LooseMap)
        {
            AppendLooseMapArgs();
            return this;
        }

        if (addon is not DukeCampaign dCamp)
        {
            throw new ArgumentException($"Expected {nameof(DukeCampaign)} but received {addon.GetType().Name}.", nameof(addon));
        }

        if (dCamp.SupportedGame.GameVersion is not null &&
            dCamp.SupportedGame.GameVersion.Equals(nameof(DukeVersionEnum.Duke3D_WT), StringComparison.OrdinalIgnoreCase))
        {
            ArgumentNullException.ThrowIfNull(game.DukeWTInstallPath);
            Raze.AddGamePathsToConfig(game, addon, game.DukeWTInstallPath, Port.PortConfigFilePath);

            _ = Append($" -addon {(byte)DukeAddonEnum.Base}");
        }
        else
        {
            var dukeAddon = (byte)DukeAddonEnum.Base;

            if (dCamp.DependentAddons is null)
            {
                dukeAddon = (byte)DukeAddonEnum.Base;
            }
            else if (dCamp.DependentAddons.ContainsKey(nameof(DukeAddonEnum.DukeDC)))
            {
                dukeAddon = (byte)DukeAddonEnum.DukeDC;
            }
            else if (dCamp.DependentAddons.ContainsKey(nameof(DukeAddonEnum.DukeNW)))
            {
                dukeAddon = (byte)DukeAddonEnum.DukeNW;
            }
            else if (dCamp.DependentAddons.ContainsKey(nameof(DukeAddonEnum.DukeVaca)))
            {
                dukeAddon = (byte)DukeAddonEnum.DukeVaca;
            }

            _ = Append($" -addon {dukeAddon}");
        }

        if (dCamp.FileInfo is null)
        {
            return this;
        }

        AppendConsArgs(dCamp);

                AppendTcOrMapArgs(addon);

        return this;
    }

    /// <inheritdoc />
    protected override CmdParametersBuilder AppendWangArgs(WangGame game, BaseAddon addon)
    {
        if (addon is LooseMap)
        {
            AppendLooseMapArgs();
            return this;
        }

        if (addon is not GenericCampaign wCamp)
        {
            throw new ArgumentException($"Expected {nameof(GenericCampaign)} but received {addon.GetType().Name}.", nameof(addon));
        }

        //TODO downloaded addons support
        if (wCamp.DependentAddons is not null &&
            wCamp.DependentAddons.ContainsKey(nameof(WangAddonEnum.Wanton)))
        {
            AppendWangExpansion(game, WangAddonEnum.Wanton, "WT.GRP");
        }
        else if (wCamp.DependentAddons is not null &&
                 wCamp.DependentAddons.ContainsKey(nameof(WangAddonEnum.TwinDragon)))
        {
            AppendWangExpansion(game, WangAddonEnum.TwinDragon, "TD.GRP");
        }

        if (wCamp.FileInfo is null)
        {
            return this;
        }

        if (wCamp.FileInfo.Value.IsFolder)
        {
            _ = Append($@" {Port.CmdArguments.AddFile}""{wCamp.FileInfo.Value.PathToFolder}""");
        }
        else
        {
            _ = Append($@" {Port.CmdArguments.AddFile}""{Path.GetFullPath(wCamp.FileInfo.Value.PathToFile)}""");
        }

        return this;
    }

    /// <summary>
    ///     Mounts the installed Shadow Warrior expansion by path.
    /// </summary>
    /// <param name="game">The Shadow Warrior installation.</param>
    /// <param name="expansion">The required expansion.</param>
    /// <param name="fileName">The expansion archive name.</param>
    private void AppendWangExpansion(WangGame game, WangAddonEnum expansion, string fileName)
    {
        var folder = game.AddonsFolders.GetValueOrDefault(expansion) ?? game.GameInstallFolder!;
        _ = Append($@" {Port.CmdArguments.AddFile}""{Path.GetFullPath(Path.Combine(folder, fileName))}""");
    }

    /// <inheritdoc />
    protected override CmdParametersBuilder AppendRedneckArgs(RedneckGame game, BaseAddon addon)
    {
        if (addon is LooseMap)
        {
            AppendLooseMapArgs();
            return this;
        }

        if (addon is not DukeCampaign rCamp)
        {
            throw new ArgumentException($"Expected {nameof(DukeCampaign)} but received {addon.GetType().Name}.", nameof(addon));
        }

        if (rCamp.AddonId.Id.Equals(nameof(RedneckAddonEnum.Route66), StringComparison.OrdinalIgnoreCase) ||
            rCamp.DependentAddons?.ContainsKey(nameof(RedneckAddonEnum.Route66)) is true)
        {
            if (!HasMainConOption && rCamp.MainCon is null)
            {
                _ = Append(" -route66");
            }
            else
            {
                // Raze assigns GAME66.CON before reading -con when -route66 is used.
                _ = Append(" -gamegrp REDNECK.GRP -art TILESA66.ART TILESB66.ART");
            }
        }
        else if (rCamp.SupportedGame.GameEnum is GameEnum.RidesAgain)
        {
            ArgumentNullException.ThrowIfNull(game.AgainInstallPath);
            Raze.AddGamePathsToConfig(game, addon, game.AgainInstallPath, Port.PortConfigFilePath);
        }

        if (rCamp.FileInfo is null)
        {
            return this;
        }

        AppendConsArgs(rCamp);

        AppendTcOrMapArgs(addon);

        return this;
    }
}
