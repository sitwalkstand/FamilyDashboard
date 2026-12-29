namespace FamilyDashboard.Web.Services.MinecraftMap;

public interface IMinecraftMapService
{
    /// <summary>False when no BlueMap address is configured.</summary>
    bool IsConfigured { get; }

    Task<IReadOnlyList<MinecraftPlayerDto>> GetPlayersAsync(CancellationToken cancellationToken = default);

    /// <summary>A flat map tile covering 500 x 500 blocks, or null where nothing has been explored.</summary>
    Task<byte[]?> GetTileAsync(int x, int z, CancellationToken cancellationToken = default);
}
