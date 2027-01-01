using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Data.Queries;
using Jellyfin.Plugin.LocalMovieSets.Parsers;
using Jellyfin.Plugin.LocalMovieSets.Services;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Activity;
using Jellyfin.Data.Events;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.LocalMovieSets.Tests;

public class TestActivityManager : IActivityManager
{
    public List<ActivityLog> CreatedEntries { get; } = new();

    public event EventHandler<GenericEventArgs<ActivityLogEntry>>? EntryCreated
    {
        add { }
        remove { }
    }

    public Task CreateAsync(ActivityLog entry)
    {
        CreatedEntries.Add(entry);
        return Task.CompletedTask;
    }

    public Task<QueryResult<ActivityLogEntry>> GetPagedResultAsync(ActivityLogQuery query)
    {
        return Task.FromResult(new QueryResult<ActivityLogEntry>());
    }

    public Task CleanAsync(DateTime startDate)
    {
        return Task.CompletedTask;
    }
}

[Collection(PluginStateCollection.Name)]
public class ActivityLogTests
{
    [Fact]
    public async Task LogServerActivityAsync_OnSuccess_CreatesInformationLog()
    {
        // Arrange
        using var harness = new SyncTestHarness();
        var testActivityMgr = harness.Activity;
        var manager = harness.Manager;

        var snapshot = new SyncStatusInfo
        {
            LastRunOutcome = SyncOutcomes.Success,
            LastRunStartedUtc = DateTime.UtcNow.AddSeconds(-15),
            LastRunCompletedUtc = DateTime.UtcNow,
            SetsFound = 42,
            CollectionsCreated = 2,
            CollectionsUpdated = 5,
            CollectionsDeleted = 1,
            MoviesScanned = 150
        };

        // Act
        await manager.LogServerActivityAsync(snapshot);

        // Assert
        Assert.Single(testActivityMgr.CreatedEntries);
        var entry = testActivityMgr.CreatedEntries[0];
        Assert.Equal("Local Movie Sets Sync: 2 created, 5 updated, 1 deleted", entry.Name);
        Assert.Equal("LocalMovieSets", entry.Type);
        Assert.Equal(LogLevel.Information, entry.LogSeverity);
        Assert.Contains("Synced 42 collections (+2 / ~5 / -1) from 150 movies", entry.Overview);
    }

    [Fact]
    public async Task LogServerActivityAsync_OnMountGuardAborted_CreatesWarningLog()
    {
        // Arrange
        using var harness = new SyncTestHarness();
        var testActivityMgr = harness.Activity;
        var manager = harness.Manager;

        var snapshot = new SyncStatusInfo
        {
            LastRunOutcome = SyncOutcomes.MountGuardAborted,
            LastRunStartedUtc = DateTime.UtcNow.AddSeconds(-1),
            LastRunCompletedUtc = DateTime.UtcNow
        };

        // Act
        await manager.LogServerActivityAsync(snapshot);

        // Assert
        Assert.Single(testActivityMgr.CreatedEntries);
        var entry = testActivityMgr.CreatedEntries[0];
        Assert.Equal("Local Movie Sets Sync Aborted", entry.Name);
        Assert.Equal(LogLevel.Warning, entry.LogSeverity);
        Assert.Contains("Mount Guard active", entry.Overview);
    }

    [Fact]
    public async Task LogServerActivityAsync_OnFailure_CreatesErrorLog()
    {
        // Arrange
        using var harness = new SyncTestHarness();
        var testActivityMgr = harness.Activity;
        var manager = harness.Manager;

        var snapshot = new SyncStatusInfo
        {
            LastRunOutcome = SyncOutcomes.Failed,
            LastErrorMessage = "Database connection timed out",
            LastRunStartedUtc = DateTime.UtcNow.AddSeconds(-2),
            LastRunCompletedUtc = DateTime.UtcNow
        };

        // Act
        await manager.LogServerActivityAsync(snapshot);

        // Assert
        Assert.Single(testActivityMgr.CreatedEntries);
        var entry = testActivityMgr.CreatedEntries[0];
        Assert.Equal("Local Movie Sets Sync Failed", entry.Name);
        Assert.Equal(LogLevel.Error, entry.LogSeverity);
        Assert.Contains("Database connection timed out", entry.Overview);
    }

    [Fact]
    public async Task LogServerActivityAsync_NullActivityManager_DoesNotThrow()
    {
        // Arrange
        using var harness = new SyncTestHarness(withActivityManager: false);
        var manager = harness.Manager;

        var snapshot = new SyncStatusInfo
        {
            LastRunOutcome = SyncOutcomes.Success
        };

        // Act & Assert
        var ex = await Record.ExceptionAsync(() => manager.LogServerActivityAsync(snapshot));
        Assert.Null(ex);
    }

    [Fact]
    public async Task UnchangedSync_CreatesNoEntry()
    {
        using var harness = new SyncTestHarness();
        var a = harness.AddMovie("Alien", "Alien Collection");
        var b = harness.AddMovie("Aliens", "Alien Collection");
        harness.AddBoxSet("Alien Collection", owned: true, a, b);

        var status = await harness.Manager.ScanAndSyncAsync(CancellationToken.None);

        Assert.Equal(SyncOutcomes.Success, status!.LastRunOutcome);
        Assert.Empty(harness.Activity.CreatedEntries);
    }

    [Fact]
    public async Task RereadNfosWithoutChanges_CreateNoEntry_WithChangesDo()
    {
        using var harness = new SyncTestHarness();

        await harness.Manager.LogServerActivityAsync(
            new SyncStatusInfo { LastRunOutcome = SyncOutcomes.Success, MoviesRefreshedFromNfo = 1 });
        Assert.Empty(harness.Activity.CreatedEntries);

        await harness.Manager.LogServerActivityAsync(
            new SyncStatusInfo { LastRunOutcome = SyncOutcomes.Success, MoviesRefreshedFromNfo = 1, MoviesUpdatedFromNfo = 1 });
        Assert.Equal("Local Movie Sets Sync: 1 movie changed", Assert.Single(harness.Activity.CreatedEntries).Name);
    }

    [Fact]
    public async Task UnchangedForceRebuild_StillCreatesEntry()
    {
        using var harness = new SyncTestHarness();

        await harness.Manager.LogServerActivityAsync(
            new SyncStatusInfo { LastRunOutcome = SyncOutcomes.Success, RunKind = SyncRunKinds.ForceRebuild });

        Assert.Equal("Local Movie Sets Force Rebuild Succeeded", Assert.Single(harness.Activity.CreatedEntries).Name);
    }

    public static TheoryData<SyncStatusInfo, string> Problems => new()
    {
        { new SyncStatusInfo { NfoParseErrors = 1 }, "1 movie NFO(s) could not be read" },
        { new SyncStatusInfo { MissingMovieFiles = 2 }, "2 movie file(s) were not found" },
        { new SyncStatusInfo { CollectionFailures = 3 }, "3 collection(s) could not be created, updated or deleted" },
        { new SyncStatusInfo { SetDataFolderUnavailable = true }, "was not reachable" },
        { new SyncStatusInfo { OrphanDeletionBlocked = true }, "Orphan cleanup was skipped" }
    };

    [Theory]
    [MemberData(nameof(Problems))]
    public async Task ProblemWithoutChanges_CreatesWarning(SyncStatusInfo status, string expected)
    {
        using var harness = new SyncTestHarness();
        status.LastRunOutcome = SyncOutcomes.Success;

        await harness.Manager.LogServerActivityAsync(status);

        var entry = Assert.Single(harness.Activity.CreatedEntries);
        Assert.Equal("Local Movie Sets Sync Completed with Warnings", entry.Name);
        Assert.Equal(LogLevel.Warning, entry.LogSeverity);
        Assert.Contains(expected, entry.Overview);
    }
}
