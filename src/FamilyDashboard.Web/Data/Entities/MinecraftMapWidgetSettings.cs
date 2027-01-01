namespace FamilyDashboard.Web.Data.Entities;

/// <summary>
/// Per-widget options for a Minecraft Map widget, stored as one JSON column on Widgets. EF reads a
/// property missing from the stored JSON as zero/false, not the default below, so a new option
/// either defaults to that or needs an upgrade in Program.cs that writes it into existing rows.
/// </summary>
public class MinecraftMapWidgetSettings
{
    public const int MinBlocksWide = 100;
    public const int MaxBlocksWide = 30000;
    public const int DefaultBlocksWide = 400;

    public string Title { get; set; } = "Minecraft";
    /// <summary>How much of the world fits across the widget. It zooms out further if players are spread apart.</summary>
    public int BlocksWide { get; set; } = DefaultBlocksWide;
    /// <summary>Show players on the map and keep them in view. Off always shows the area around spawn.</summary>
    public bool ShowPlayers { get; set; } = true;
}
