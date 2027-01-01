namespace FamilyDashboard.Web.Services.MinecraftMap;

public interface IMinecraftMapService
{
    /// <summary>False when no BlueMap address is configured.</summary>
    bool IsConfigured { get; }

    Task<IReadOnlyList<MinecraftPlayerDto>> GetPlayersAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// A flat 500 x 500 pixel map tile, or null where nothing has been explored. A pixel covers 1, 5 or 25
    /// blocks at detail level 1, 2 or 3.
    /// </summary>
    Task<byte[]?> GetTileAsync(int level, int x, int z, CancellationToken cancellationToken = default);
}
