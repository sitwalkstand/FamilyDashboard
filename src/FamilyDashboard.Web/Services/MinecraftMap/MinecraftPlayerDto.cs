namespace FamilyDashboard.Web.Services.MinecraftMap;

/// <summary>A player currently in the Overworld, at block coordinates.</summary>
public record MinecraftPlayerDto(string Id, string Name, double X, double Z);

/// <summary>Outcome of the last poll. <paramref name="Message"/> explains a failure.</summary>
public record MinecraftMapStatus(DateTime CheckedAtUtc, bool Succeeded, string? Message);
