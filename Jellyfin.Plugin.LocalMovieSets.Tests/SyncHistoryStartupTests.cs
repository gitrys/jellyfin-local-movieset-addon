using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LocalMovieSets.Services;
using Xunit;

namespace Jellyfin.Plugin.LocalMovieSets.Tests;

/// <summary>
/// The sync history is read once, when the manager starts, from the plugin's configuration folder.
/// </summary>
[Collection(PluginStateCollection.Name)]
public sealed class SyncHistoryStartupTests : IDisposable
{
    private readonly SyncTestHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task StartAsync_RestoresHistoryFromPluginConfigurationFolder()
    {
        var configDir = Path.GetDirectoryName(_h.Plugin.ConfigurationFilePath)!;
        var saved = new List<SyncStatusInfo>
        {
            new() { LastRunOutcome = SyncOutcomes.Success, SetsFound = 42, MoviesScanned = 1476 },
            new() { LastRunOutcome = SyncOutcomes.MountGuardAborted }
        };
        File.WriteAllText(
            Path.Combine(configDir, "Jellyfin.Plugin.LocalMovieSets.history.json"),
            JsonSerializer.Serialize(saved));

        await _h.Manager.StartAsync(CancellationToken.None);
        var status = _h.Manager.GetStatusSnapshot();
        await _h.Manager.StopAsync(CancellationToken.None);

        Assert.Equal(SyncOutcomes.Success, status.LastRunOutcome);
        Assert.Equal(42, status.SetsFound);
        Assert.Equal(1476, status.MoviesScanned);
        Assert.Equal(2, status.History.Count);
    }

    [Fact]
    public async Task StartAsync_WithoutHistoryFile_StartsEmpty()
    {
        await _h.Manager.StartAsync(CancellationToken.None);
        var status = _h.Manager.GetStatusSnapshot();
        await _h.Manager.StopAsync(CancellationToken.None);

        Assert.Empty(status.History);
        Assert.Equal(0, status.SetsFound);
    }
}
