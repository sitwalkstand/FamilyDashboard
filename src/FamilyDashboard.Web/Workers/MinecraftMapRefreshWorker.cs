using FamilyDashboard.Web.Data;
using FamilyDashboard.Web.Services;
using FamilyDashboard.Web.Services.MinecraftMap;
using Microsoft.EntityFrameworkCore;

namespace FamilyDashboard.Web.Workers;

/// <summary>
/// Polls the Minecraft map for player positions while at least one Minecraft Map widget is enabled.
/// A failed poll clears the players, since old positions would be wrong, and records the failure.
/// </summary>
public class MinecraftMapRefreshWorker(
    IServiceScopeFactory scopeFactory,
    DashboardStateService state,
    ILogger<MinecraftMapRefreshWorker> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);
    // Backs off while the server is down, and while no widget needs the data.
    private static readonly TimeSpan IdleInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FailedInterval = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _wake = new(0);
    private bool _failing;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Adding or enabling the widget in admin wakes the worker so it doesn't wait out the idle delay.
        state.ScreensChanged += Wake;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await _wake.WaitAsync(await RefreshAsync(stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            state.ScreensChanged -= Wake;
        }
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0)
        {
            _wake.Release();
        }
    }

    /// <summary>Returns how long to wait before the next poll.</summary>
    private async Task<TimeSpan> RefreshAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync(stoppingToken);
            var needed = await db.Widgets.AnyAsync(
                widget => widget.WidgetType == "MinecraftMap" && widget.Enabled && widget.Screen!.Enabled,
                stoppingToken);
            if (!needed)
            {
                return IdleInterval;
            }

            var map = scope.ServiceProvider.GetRequiredService<IMinecraftMapService>();
            if (!map.IsConfigured)
            {
                state.UpdateMinecraftMap([], new MinecraftMapStatus(DateTime.UtcNow, false, "The Minecraft map address isn't set"));
                return IdleInterval;
            }

            var players = await map.GetPlayersAsync(stoppingToken);
            state.UpdateMinecraftMap(players, new MinecraftMapStatus(DateTime.UtcNow, true, null));
            _failing = false;
            return RefreshInterval;
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // The Minecraft server being off or restarting is routine; log it once per outage.
            if (!_failing)
            {
                logger.LogWarning("Minecraft map refresh failed: {Message}", ex.Message);
                _failing = true;
            }
            state.UpdateMinecraftMap([], new MinecraftMapStatus(DateTime.UtcNow, false, ex.Message));
            return FailedInterval;
        }
    }
}
