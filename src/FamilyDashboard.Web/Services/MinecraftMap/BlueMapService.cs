using System.Net;
using System.Text.Json;

namespace FamilyDashboard.Web.Services.MinecraftMap;

/// <summary>
/// Reads the Overworld map that the BlueMap plugin serves on the Minecraft server. The dashboard is
/// served over HTTPS and BlueMap over plain HTTP, so browsers can't load it directly: the server
/// fetches it and passes it on. Only the fixed paths below are ever requested.
/// </summary>
public class BlueMapService(HttpClient httpClient, IConfiguration configuration) : IMinecraftMapService
{
    // BlueMap names the map after the world folder. Levels 1 to 3 are flat images; 0 is its 3D model.
    private const string MapPath = "maps/world";
    private const int MaxTileBytes = 4 * 1024 * 1024;

    private readonly Uri? _baseUri = Uri.TryCreate(configuration["Minecraft:MapUrl"]?.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? uri : null;

    public bool IsConfigured => _baseUri is not null;

    public async Task<IReadOnlyList<MinecraftPlayerDto>> GetPlayersAsync(CancellationToken cancellationToken = default)
    {
        await using var stream = await httpClient.GetStreamAsync(Address("live/players.json"), cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var players = new List<MinecraftPlayerDto>();
        if (!document.RootElement.TryGetProperty("players", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return players;
        }

        foreach (var item in items.EnumerateArray())
        {
            // "foreign" players are in another dimension, so their position isn't on this map.
            if (item.TryGetProperty("foreign", out var foreign) && foreign.ValueKind == JsonValueKind.True)
            {
                continue;
            }
            if (item.TryGetProperty("uuid", out var id) && item.TryGetProperty("name", out var name)
                && item.TryGetProperty("position", out var position)
                && position.TryGetProperty("x", out var x) && position.TryGetProperty("z", out var z))
            {
                players.Add(new MinecraftPlayerDto(id.GetString() ?? "", name.GetString() ?? "", x.GetDouble(), z.GetDouble()));
            }
        }
        return players;
    }

    public async Task<byte[]?> GetTileAsync(int level, int x, int z, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.GetAsync(Address($"tiles/{level}/x{TilePath(x)}/z{TilePath(z)}.png"), cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxTileBytes)
        {
            throw new HttpRequestException("Map tile is larger than expected");
        }
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return bytes.Length == 0 ? null : bytes;
    }

    private Uri Address(string path) =>
        new(_baseUri ?? throw new InvalidOperationException("Minecraft:MapUrl isn't set"), $"{MapPath}/{path}");

    /// <summary>BlueMap splits tile numbers into one folder per digit: 12 is "1/2" and -12 is "-1/2".</summary>
    private static string TilePath(int value)
    {
        var digits = string.Join('/', Math.Abs(value).ToString(System.Globalization.CultureInfo.InvariantCulture).ToCharArray());
        return value < 0 ? $"-{digits}" : digits;
    }
}
