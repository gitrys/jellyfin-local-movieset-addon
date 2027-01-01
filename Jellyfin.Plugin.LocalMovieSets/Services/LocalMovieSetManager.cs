using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.LocalMovieSets.Parsers;
using Jellyfin.Plugin.LocalMovieSets.Providers;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Activity;
using Jellyfin.Database.Implementations.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LocalMovieSets.Services;

/// <summary>
/// Core plugin service that:
/// <list type="bullet">
///   <item>Subscribes to Jellyfin library events (via <see cref="IHostedService"/>)</item>
///   <item>Scans movie NFO files for <c>&lt;set&gt;</c> tags</item>
///   <item>Creates or updates Jellyfin BoxSet collections via <see cref="ICollectionManager"/></item>
///   <item>Queues metadata refreshes so the plugin's providers apply set metadata and artwork
///   inside Jellyfin's refresh pipeline (no direct item saves)</item>
/// </list>
/// </summary>
public class LocalMovieSetManager : IHostedService, IDisposable
{
    private readonly ILibraryManager _libraryManager;
    private readonly ICollectionManager _collectionManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly MovieNfoParser _movieNfoParser;
    private readonly ILogger<LocalMovieSetManager> _logger;
    private readonly IActivityManager? _activityManager;

    // Debounce timer: fires 30 seconds after the last library change event
    private readonly Timer _debounceTimer;

    // Prevents concurrent syncs (debounce timer vs scheduled task)
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    // Cancelled on StopAsync/Dispose so background syncs stop at shutdown
    private readonly CancellationTokenSource _shutdownCts = new();

    // Read once in the constructor: reading _shutdownCts.Token after Dispose throws.
    // The token stays usable and is cancelled before the source is disposed.
    private readonly CancellationToken _shutdownToken;

    // True while a sync is running, so the plugin's own repository updates
    // don't re-trigger the debounce timer via ItemUpdated events.
    private volatile bool _isSyncing;

    // 1 when a movie was added or removed while a sync was running; the
    // automatic sync is then scheduled once the running sync releases its lock.
    private int _resyncPending;

    /// <summary>
    /// Update type used when the plugin saves a movie after changing its collection
    /// membership. Jellyfin runs its metadata savers on every save, and its movie NFO
    /// saver writes the file for <see cref="ItemUpdateType.ImageUpdate"/> and above
    /// (<see cref="ItemUpdateType.MetadataEdit"/> even when local saving is off but the
    /// NFO exists). <see cref="ItemUpdateType.MetadataImport"/> stays below that, so the
    /// user's NFO files are not rewritten; the save still updates the database and raises
    /// ItemUpdated for clients.
    /// </summary>
    internal const ItemUpdateType MovieSaveUpdateType = ItemUpdateType.MetadataImport;

    // Snapshot of the most recent sync run.
    private SyncStatusInfo _lastStatus = new();
    private readonly object _historyLock = new();
    private readonly List<SyncStatusInfo> _syncHistory = [];
    private const int MaxHistoryEntries = 10;
    private readonly List<string> _recentLogs = [];
    private readonly object _logLock = new();

    // Set names discovered by the most recent sync. Consulted by the metadata
    // provider so it only touches collections this plugin manages. Replaced
    // atomically; never mutated in place.
    private volatile HashSet<string> _managedSetNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    private void LogMessage(LogLevel level, string message)
    {
        switch (level)
        {
            case LogLevel.Error:
                _logger.LogError("{Message}", message);
                break;
            case LogLevel.Warning:
                _logger.LogWarning("{Message}", message);
                break;
            case LogLevel.Debug:
                _logger.LogDebug("{Message}", message);
                break;
            default:
                _logger.LogInformation("{Message}", message);
                break;
        }

        var timestamp = DateTime.UtcNow.ToString("HH:mm:ss");
        var prefix = level switch
        {
            LogLevel.Error => "ERR",
            LogLevel.Warning => "WRN",
            LogLevel.Debug => "DBG",
            _ => "INF"
        };
        lock (_logLock)
        {
            if (_recentLogs.Count >= 100)
            {
                _recentLogs.RemoveAt(0);
            }
            _recentLogs.Add($"[{timestamp} {prefix}] {message}");
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalMovieSetManager"/> class.
    /// </summary>
    public LocalMovieSetManager(
        ILibraryManager libraryManager,
        ICollectionManager collectionManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        MovieNfoParser movieNfoParser,
        ILogger<LocalMovieSetManager> logger,
        IActivityManager? activityManager = null)
    {
        _libraryManager = libraryManager;
        _collectionManager = collectionManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _movieNfoParser = movieNfoParser;
        _logger = logger;
        _activityManager = activityManager;

        // Read the token once: reading _shutdownCts.Token inside the callback would
        // throw ObjectDisposedException on the timer thread if the timer fires after
        // Dispose. The token stays usable and is cancelled before the source is disposed.
        _shutdownToken = _shutdownCts.Token;
        var shutdownToken = _shutdownToken;

        // Timer starts stopped (Timeout.Infinite = never fire)
        _debounceTimer = new Timer(
            _ => _ = ScanAndSyncAsync(shutdownToken),
            null,
            Timeout.Infinite,
            Timeout.Infinite);

        // The sync history is loaded in StartAsync, once the plugin (and with it the
        // history file path) is available; loading here as well read the file twice.
    }

    /// <summary>
    /// Gets a value indicating whether a sync or rebuild is currently running.
    /// </summary>
    public bool IsSyncRunning => _syncLock.CurrentCount == 0;

    /// <summary>
    /// Returns whether the given collection name matches a set discovered by
    /// the most recent sync. Used by the metadata provider to avoid touching
    /// collections this plugin does not manage.
    /// </summary>
    /// <param name="setName">Collection/set name to check.</param>
    /// <returns><c>true</c> if the name belongs to a managed set.</returns>
    public bool IsManagedSet(string setName) => _managedSetNames.Contains(setName);

    /// <summary>
    /// Returns a snapshot of the most recent sync run's status and statistics,
    /// including recent historical runs and recent execution logs.
    /// </summary>
    /// <returns>A copy of the current status.</returns>
    public SyncStatusInfo GetStatusSnapshot()
    {
        lock (_historyLock)
        {
            var snapshot = _lastStatus.Clone();
            snapshot.IsRunning = IsSyncRunning;
            snapshot.History = _syncHistory.Select(x => x.Clone()).ToList();
            lock (_logLock)
            {
                snapshot.RecentLogs = _recentLogs.ToList();
            }
            return snapshot;
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Hosted services start after all plugins are constructed, so Plugin.Instance
        // is set here and the history comes from the plugin's configuration folder.
        LoadSyncHistory();
        _libraryManager.ItemAdded += OnLibraryItemAdded;
        _libraryManager.ItemUpdated += OnLibraryItemUpdated;
        _libraryManager.ItemRemoved += OnLibraryItemRemoved;
        _logger.LogInformation("Local Movie Sets: library event listeners registered");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnLibraryItemAdded;
        _libraryManager.ItemUpdated -= OnLibraryItemUpdated;
        _libraryManager.ItemRemoved -= OnLibraryItemRemoved;
        _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);

        // Cancel any background sync started by the debounce timer
        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return Task.CompletedTask;
    }

    /// <summary>Gets a value indicating whether the automatic sync timer was started (for tests).</summary>
    internal bool AutoSyncScheduled { get; private set; }

    private void OnLibraryItemAdded(object? sender, ItemChangeEventArgs e) => OnLibraryItemChanged(e, addedOrRemoved: true);

    private void OnLibraryItemUpdated(object? sender, ItemChangeEventArgs e) => OnLibraryItemChanged(e, addedOrRemoved: false);

    private void OnLibraryItemRemoved(object? sender, ItemChangeEventArgs e) => OnLibraryItemChanged(e, addedOrRemoved: true);

    /// <summary>
    /// Called when a library item is added, updated or removed.
    /// Resets the debounce timer so a sync fires 30 seconds after the last event.
    /// While a sync runs, updates are ignored (most are the plugin's own saves of
    /// member movies). Added or removed movies cannot come from the plugin, so they
    /// are remembered and the automatic sync is scheduled when the running sync ends.
    /// </summary>
    internal void OnLibraryItemChanged(ItemChangeEventArgs e, bool addedOrRemoved)
    {
        if (e.Item is not Movie)
        {
            return;
        }

        if (Plugin.Instance?.Configuration.EnableAutoSyncOnLibraryChange == false)
        {
            return;
        }

        if (_isSyncing)
        {
            if (addedOrRemoved)
            {
                Interlocked.Exchange(ref _resyncPending, 1);
            }

            return;
        }

        ScheduleAutoSync();
    }

    private void ScheduleAutoSync()
    {
        if (_disposed || _shutdownToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            _debounceTimer.Change(TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
            AutoSyncScheduled = true;
        }
        catch (ObjectDisposedException)
        {
            // Shutdown race: the timer was disposed meanwhile.
        }
    }

    /// <summary>
    /// Main sync entry point. Acquires the sync lock, then scans all movies,
    /// groups them by set name from their NFO files, and creates/updates
    /// Jellyfin BoxSet collections to match.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0-100), used by the scheduled task.</param>
    /// <param name="waitIfRunning">
    /// <c>true</c> to wait for a running sync and then run (scheduled task / Sync Now);
    /// <c>false</c> to skip when a sync is already running (automatic sync after library changes).
    /// </param>
    /// <returns>The status of this run, or <c>null</c> when it was skipped or cancelled before it started.</returns>
    public async Task<SyncStatusInfo?> ScanAndSyncAsync(
        CancellationToken cancellationToken,
        IProgress<double>? progress = null,
        bool waitIfRunning = false)
    {
        bool acquired;
        try
        {
            if (waitIfRunning && IsSyncRunning)
            {
                _logger.LogInformation("Local Movie Sets: a sync is already running, waiting for it to finish");
            }

            acquired = await _syncLock
                .WaitAsync(waitIfRunning ? Timeout.Infinite : 0, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            // Shutdown race: the manager was disposed while a timer callback fired
            return null;
        }

        if (!acquired)
        {
            _logger.LogInformation("Local Movie Sets: sync already in progress, skipping");
            return null;
        }

        try
        {
            return await ScanAndSyncCoreAsync(cancellationToken, progress).ConfigureAwait(false);
        }
        finally
        {
            ReleaseSyncLockSafe();
        }
    }

    /// <summary>
    /// Performs the actual scan and sync. Assumes the caller holds <see cref="_syncLock"/>.
    /// Never throws: cancellation and errors are recorded on the returned status.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional progress reporter.</param>
    /// <param name="stats">Status prepared by the caller (Force Rebuild); a new one is created when omitted.</param>
    /// <returns>The status of the run.</returns>
    private async Task<SyncStatusInfo> ScanAndSyncCoreAsync(
        CancellationToken cancellationToken,
        IProgress<double>? progress = null,
        SyncStatusInfo? stats = null)
    {
        _isSyncing = true;

        stats ??= new SyncStatusInfo { LastRunStartedUtc = DateTime.UtcNow };
        stats.LastRunOutcome = SyncOutcomes.Running;
        _lastStatus = stats;

        try
        {
            var config = Plugin.Instance?.Configuration;
            if (config is null)
            {
                LogMessage(LogLevel.Error, "Plugin configuration is not available.");
                stats.LastRunOutcome = SyncOutcomes.Failed;
                stats.LastErrorMessage = "Plugin configuration is not available";
                return stats;
            }

            LogMessage(LogLevel.Information, $"Starting sync run (Mount Guard: {(config.EnableMountGuard ? "enabled" : "disabled")})");

            if (config.EnableMountGuard && !CheckMounts())
            {
                LogMessage(LogLevel.Warning, "Sync aborted due to offline or empty library paths (Mount Guard active).");
                stats.LastRunOutcome = SyncOutcomes.MountGuardAborted;
                return stats;
            }

            // The image provider only runs when it is enabled as an image
            // fetcher in the collections library options, so make sure it is.
            EnsureImageFetcherEnabled();

            // Membership comes from movie NFOs, so the sync continues. The providers
            // leave set metadata and artwork unchanged while the folder is unreachable.
            if (SetNfoParser.IsFolderUnavailable(config.SetDataFolder))
            {
                stats.SetDataFolderUnavailable = true;
                LogMessage(
                    LogLevel.Warning,
                    $"Movie Set Data Folder is not reachable: {config.SetDataFolder}. Set metadata and artwork are left unchanged until it is back.");
            }

            // ── Step 1: Query all movies ──────────────────────────────────────
            var allMovies = QueryAllMovies();
            stats.MoviesScanned = allMovies.Count;

            LogMessage(LogLevel.Information, $"Scanned {allMovies.Count} movies across movie libraries.");
            progress?.Report(5);

            // ── Step 2: Parse NFOs — group movies by set name ─────────────────
            var unreadableMovieIds = new HashSet<Guid>();
            var setGroups = BuildSetGroups(allMovies, cancellationToken, stats, unreadableMovieIds);
            stats.SetsFound = setGroups.Count;
            stats.MoviesInSets = setGroups.Values.Sum(g => g.Count);
            stats.Insights = ComputeInsights(setGroups);

            // Publish the managed set names for the metadata/image providers
            _managedSetNames = new HashSet<string>(setGroups.Keys, StringComparer.OrdinalIgnoreCase);

            LogMessage(
                LogLevel.Information,
                $"Discovered {stats.SetsFound} distinct sets across {stats.MoviesInSets} movies ({stats.NfoParseErrors} NFO errors).");
            if (stats.MissingMovieFiles > 0)
            {
                LogMessage(
                    LogLevel.Warning,
                    $"{stats.MissingMovieFiles} movie file(s) were not found (share offline, empty mount point or file moved). These movies keep their current collection.");
            }

            progress?.Report(15);

            (stats.MoviesRefreshedFromNfo, stats.MoviesUpdatedFromNfo) = await RefreshMoviesFromNewerNfosAsync(setGroups, cancellationToken)
                .ConfigureAwait(false);
            if (stats.MoviesRefreshedFromNfo > 0)
            {
                LogMessage(
                    LogLevel.Information,
                    $"Re-read {stats.MoviesRefreshedFromNfo} newer movie NFO(s), {stats.MoviesUpdatedFromNfo} with changes.");
            }

            // ── Step 3: Load existing BoxSet collections ───────────────────────
            var (existingBoxSets, existingByName, duplicateNames) = LoadExistingBoxSets();
            stats.DuplicateCollectionNames = duplicateNames;

            if (duplicateNames.Count > 0)
            {
                LogMessage(
                    LogLevel.Warning,
                    $"Duplicate collections share the same name in Jellyfin: {string.Join(", ", duplicateNames)}");
            }

            // Movies with an unreadable NFO stay where they are. Done after the NFO
            // refresh so Jellyfin does not re-read a file that is being written.
            var keptMovies = KeepUnreadableMembers(setGroups, existingByName, unreadableMovieIds);
            if (keptMovies.Count > 0)
            {
                _managedSetNames = new HashSet<string>(setGroups.Keys, StringComparer.OrdinalIgnoreCase);
                LogMessage(
                    LogLevel.Warning,
                    $"Kept {keptMovies.Count} movie(s) in their current collection because their NFO could not be read or their file was not found: {string.Join(", ", keptMovies.Select(m => m.Name))}");
            }

            // ── Step 4: Create or update collections ───────────────────────────
            var processedSets = 0;
            foreach (var (setName, movies) in setGroups)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (existingByName.TryGetValue(setName, out var existingBoxSet))
                {
                    // Existing collections are always kept in sync, even below the
                    // minimum, so they don't freeze in a stale state.
                    var updated = await UpdateExistingCollectionAsync(existingBoxSet, movies, setName, config, cancellationToken)
                        .ConfigureAwait(false);
                    if (updated is null)
                    {
                        RecordCollectionFailure(stats, "update", setName);
                    }
                    else if (updated.Value)
                    {
                        stats.CollectionsUpdated++;
                        LogMessage(LogLevel.Information, $"Updated BoxSet '{setName}' ({movies.Count} movies).");
                    }
                }
                else
                {
                    var minimumMovies = Math.Max(1, config.MinimumMovies);
                    if (movies.Count < minimumMovies)
                    {
                        LogMessage(
                            LogLevel.Debug,
                            $"Skipping BoxSet '{setName}': {movies.Count} movies < minimum {config.MinimumMovies}.");
                        processedSets++;
                        continue;
                    }

                    var created = await CreateNewCollectionAsync(setName, movies, config, cancellationToken)
                        .ConfigureAwait(false);
                    if (created)
                    {
                        stats.CollectionsCreated++;
                        LogMessage(LogLevel.Information, $"Created BoxSet '{setName}' ({movies.Count} movies).");
                    }
                    else
                    {
                        RecordCollectionFailure(stats, "create", setName);
                    }
                }

                processedSets++;
                if (setGroups.Count > 0)
                {
                    progress?.Report(15 + (70.0 * processedSets / setGroups.Count));
                }
            }

            // ── Step 5: Optionally remove orphaned collections ─────────────────
            if (config.DeleteOrphanedSets)
            {
                stats.CollectionsDeleted = await DeleteOrphanedSetsAsync(existingBoxSets, setGroups, config.MaxOrphanDeletionPercent, stats, cancellationToken)
                    .ConfigureAwait(false);
                if (stats.CollectionsDeleted > 0)
                {
                    LogMessage(LogLevel.Information, $"Deleted {stats.CollectionsDeleted} orphaned collections.");
                }
            }

            progress?.Report(90);

            // ── Step 6: One-time cleanup of legacy sort titles ──────────────────
            if (!config.LegacySortTitleCleanupCompleted)
            {
                await CleanupLegacySortTitlesAsync(allMovies, cancellationToken).ConfigureAwait(false);

                config.LegacySortTitleCleanupCompleted = true;
                Plugin.Instance?.SaveConfiguration();
            }

            stats.LastRunOutcome = SyncOutcomes.Success;
            progress?.Report(100);
            LogMessage(
                stats.CollectionFailures > 0 ? LogLevel.Warning : LogLevel.Information,
                $"Sync completed {(stats.CollectionFailures > 0 ? $"with {stats.CollectionFailures} failed collection(s)" : "successfully")} (Created: {stats.CollectionsCreated}, Updated: {stats.CollectionsUpdated}, Deleted: {stats.CollectionsDeleted}).");
        }
        catch (OperationCanceledException)
        {
            stats.LastRunOutcome = SyncOutcomes.Cancelled;
            LogMessage(LogLevel.Warning, "Sync was cancelled.");
        }
        catch (Exception ex)
        {
            stats.LastRunOutcome = SyncOutcomes.Failed;
            stats.LastErrorMessage = ex.Message;
            LogMessage(LogLevel.Error, $"Sync failed with error: {ex.Message}");
        }
        finally
        {
            _isSyncing = false;
            CompleteRun(stats);
        }

        return stats;
    }

    /// <summary>
    /// Counts a collection that could not be created, updated or deleted and names it in the
    /// sync log. The sync continues with the other collections; the exception is in the server log.
    /// </summary>
    private void RecordCollectionFailure(SyncStatusInfo stats, string action, string setName)
    {
        stats.CollectionFailures++;
        LogMessage(LogLevel.Warning, $"Could not {action} collection '{setName}'. See the server log for the error.");
    }

    /// <summary>
    /// Marks a run as finished and records it in the sync history and the activity log.
    /// </summary>
    private void CompleteRun(SyncStatusInfo stats)
    {
        stats.LastRunCompletedUtc = DateTime.UtcNow;
        RecordSyncHistory(stats);
        _ = LogServerActivityAsync(stats);
    }

    /// <summary>
    /// Logs sync changes and problems to the Jellyfin Server Activity Log feed if <see cref="IActivityManager"/> is available.
    /// A successful sync that changed nothing and found no problem creates no entry; a Force Rebuild always does.
    /// </summary>
    internal async Task LogServerActivityAsync(SyncStatusInfo stats)
    {
        if (_activityManager == null)
        {
            return;
        }

        try
        {
            var duration = stats.DurationSeconds.HasValue
                ? $"{stats.DurationSeconds.Value:F1}s"
                : "N/A";

            string name;
            string overview;
            LogLevel severity;

            var label = stats.RunKind switch
            {
                SyncRunKinds.ForceRebuild => "Force Rebuild",
                SyncRunKinds.ForceRebuildAll => "Force Rebuild (all collections)",
                _ => "Sync"
            };
            var isRebuild = stats.RunKind is SyncRunKinds.ForceRebuild or SyncRunKinds.ForceRebuildAll;

            switch (stats.LastRunOutcome)
            {
                case SyncOutcomes.Success:
                    name = $"Local Movie Sets {label} Succeeded";
                    overview = isRebuild
                        ? $"Deleted {stats.RebuildDeleted} collection(s), then synced {stats.SetsFound} collections (+{stats.CollectionsCreated} / ~{stats.CollectionsUpdated} / -{stats.CollectionsDeleted}) from {stats.MoviesScanned} movies in {duration}."
                        : $"Synced {stats.SetsFound} collections (+{stats.CollectionsCreated} / ~{stats.CollectionsUpdated} / -{stats.CollectionsDeleted}) from {stats.MoviesScanned} movies in {duration}.";
                    if (stats.MoviesRefreshedFromNfo > 0)
                    {
                        overview += $" Re-read {stats.MoviesRefreshedFromNfo} newer movie NFO(s), {stats.MoviesUpdatedFromNfo} with changes.";
                    }
                    severity = LogLevel.Information;
                    if (stats.RebuildDeleteFailures > 0)
                    {
                        overview += $" {stats.RebuildDeleteFailures} collection(s) could not be deleted; the sync updated them instead.";
                        severity = LogLevel.Warning;
                    }
                    if (stats.OrphanDeletionBlocked)
                    {
                        overview += " Orphan cleanup was skipped because it would exceed the safety limit.";
                        severity = LogLevel.Warning;
                    }
                    if (stats.SetDataFolderUnavailable)
                    {
                        overview += " The Movie Set Data Folder was not reachable; set metadata and artwork were left unchanged.";
                        severity = LogLevel.Warning;
                    }
                    if (stats.CollectionFailures > 0)
                    {
                        overview += $" {stats.CollectionFailures} collection(s) could not be created, updated or deleted; see the server log.";
                        severity = LogLevel.Warning;
                    }
                    if (stats.NfoParseErrors > 0)
                    {
                        overview += $" {stats.NfoParseErrors} movie NFO(s) could not be read.";
                        severity = LogLevel.Warning;
                    }
                    if (stats.MissingMovieFiles > 0)
                    {
                        overview += $" {stats.MissingMovieFiles} movie file(s) were not found.";
                        severity = LogLevel.Warning;
                    }

                    // The dashboard shows only the title, so it names what changed.
                    var changes = SummarizeChanges(stats);
                    if (severity == LogLevel.Warning)
                    {
                        name = $"Local Movie Sets {label} Completed with Warnings";
                        if (changes.Length > 0)
                        {
                            name += $": {changes}";
                        }
                    }
                    else if (changes.Length > 0)
                    {
                        name = $"Local Movie Sets {label}: {changes}";
                    }
                    else if (!isRebuild)
                    {
                        return;
                    }
                    break;

                case SyncOutcomes.MountGuardAborted:
                    name = $"Local Movie Sets {label} Aborted";
                    overview = $"{label} was aborted because library mounts or paths were offline or empty (Mount Guard active).";
                    if (isRebuild && stats.RebuildDeleted == 0)
                    {
                        overview += " No collections were deleted.";
                    }
                    severity = LogLevel.Warning;
                    break;

                case SyncOutcomes.Cancelled:
                    name = $"Local Movie Sets {label} Cancelled";
                    overview = $"{label} was cancelled.";
                    severity = LogLevel.Warning;
                    break;

                case SyncOutcomes.Failed:
                default:
                    name = $"Local Movie Sets {label} Failed";
                    overview = string.IsNullOrWhiteSpace(stats.LastErrorMessage)
                        ? $"{label} failed with an unexpected error."
                        : $"{label} failed: {stats.LastErrorMessage}";
                    if (isRebuild && stats.RebuildDeleted > 0)
                    {
                        overview += $" {stats.RebuildDeleted} collection(s) had already been deleted; run Sync Now to recreate them.";
                    }
                    severity = LogLevel.Error;
                    break;
            }

            var entry = new ActivityLog(
                name,
                "LocalMovieSets",
                Guid.Empty)
            {
                Overview = overview,
                ShortOverview = overview,
                LogSeverity = severity,
                DateCreated = DateTime.UtcNow
            };

            await _activityManager.CreateAsync(entry).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create activity log entry");
        }
    }

    /// <summary>
    /// Lists what a run changed for the activity log title, e.g. "2 created, 1 updated".
    /// The first three numbers are collections; empty when nothing changed.
    /// </summary>
    private static string SummarizeChanges(SyncStatusInfo stats)
    {
        var deleted = stats.RebuildDeleted + stats.CollectionsDeleted;
        var parts = new List<string>();
        if (stats.CollectionsCreated > 0)
        {
            parts.Add($"{stats.CollectionsCreated} created");
        }

        if (stats.CollectionsUpdated > 0)
        {
            parts.Add($"{stats.CollectionsUpdated} updated");
        }

        if (deleted > 0)
        {
            parts.Add($"{deleted} deleted");
        }

        if (stats.MoviesUpdatedFromNfo > 0)
        {
            parts.Add($"{stats.MoviesUpdatedFromNfo} {(stats.MoviesUpdatedFromNfo == 1 ? "movie" : "movies")} changed");
        }

        return string.Join(", ", parts);
    }

    /// <summary>
    /// Computes interesting highlights and metrics across discovered movie set groups.
    /// </summary>
    internal static CollectionInsightsInfo ComputeInsights(IReadOnlyDictionary<string, List<Movie>> setGroups)
    {
        var insights = new CollectionInsightsInfo();

        if (setGroups == null || setGroups.Count == 0)
        {
            return insights;
        }

        var totalMoviesInSets = setGroups.Values.Sum(g => g.Count);
        insights.AverageMoviesPerSet = Math.Round((double)totalMoviesInSets / setGroups.Count, 1);

        // 1. Largest Collection
        var largest = setGroups
            .OrderByDescending(g => g.Value.Count)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (largest.Value != null)
        {
            insights.LargestCollectionName = largest.Key;
            insights.LargestCollectionMovieCount = largest.Value.Count;
        }

        // 2. Oldest Franchise (by earliest movie release year)
        var oldest = setGroups
            .Select(g =>
            {
                var minYear = g.Value
                    .Where(m => m.ProductionYear.HasValue && m.ProductionYear.Value > 1880)
                    .Select(m => m.ProductionYear!.Value)
                    .DefaultIfEmpty(int.MaxValue)
                    .Min();
                return new { Name = g.Key, Year = minYear };
            })
            .Where(x => x.Year < int.MaxValue)
            .OrderBy(x => x.Year)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (oldest != null)
        {
            insights.OldestFranchiseName = oldest.Name;
            insights.OldestFranchiseYear = oldest.Year;
        }

        // 3. Newest Franchise (by latest movie release year)
        var newest = setGroups
            .Select(g =>
            {
                var maxYear = g.Value
                    .Where(m => m.ProductionYear.HasValue)
                    .Select(m => m.ProductionYear!.Value)
                    .DefaultIfEmpty(0)
                    .Max();
                return new { Name = g.Key, Year = maxYear };
            })
            .Where(x => x.Year > 0)
            .OrderByDescending(x => x.Year)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (newest != null)
        {
            insights.NewestFranchiseName = newest.Name;
            insights.NewestFranchiseYear = newest.Year;
        }

        // 4. Top Rated Collection (prefer sets with at least 2 member movies)
        var candidateGroupsForRating = setGroups.Where(g => g.Value.Count >= 2).ToList();
        if (candidateGroupsForRating.Count == 0)
        {
            candidateGroupsForRating = setGroups.ToList();
        }

        var topRated = candidateGroupsForRating
            .Select(g =>
            {
                var ratedMovies = g.Value.Where(m => m.CommunityRating.HasValue).ToList();
                if (ratedMovies.Count == 0)
                {
                    return new { Name = g.Key, AvgRating = (float?)null };
                }
                var avg = (float)Math.Round(ratedMovies.Average(m => m.CommunityRating!.Value), 1);
                return new { Name = g.Key, AvgRating = (float?)avg };
            })
            .Where(x => x.AvgRating.HasValue)
            .OrderByDescending(x => x.AvgRating!.Value)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (topRated != null)
        {
            insights.TopRatedCollectionName = topRated.Name;
            insights.TopRatedAverageRating = topRated.AvgRating;
        }

        return insights;
    }

    /// <summary>
    /// Queries all non-virtual movies from every movie library.
    /// </summary>
    private List<Movie> QueryAllMovies()
    {
        return _libraryManager
            .GetItemsResult(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie],
                IsVirtualItem = false
            })
            .Items
            .OfType<Movie>()
            .ToList();
    }

    /// <summary>
    /// Re-reads member movies whose NFO is newer than the stored library item.
    /// Jellyfin's own NFO reader does the parse. Images are not replaced, and the
    /// refresh mode leaves remote metadata providers out unless Jellyfin itself
    /// already considers the movie file changed.
    /// </summary>
    /// <returns>
    /// How many movie NFOs were re-read, and how many of those changed the stored
    /// movie (Jellyfin saves the movie, which moves <c>DateLastSaved</c>, only when
    /// the NFO brought new values).
    /// </returns>
    private async Task<(int Reread, int Updated)> RefreshMoviesFromNewerNfosAsync(
        Dictionary<string, List<Movie>> setGroups,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<Guid>();
        var refreshed = 0;
        var updated = 0;
        var directoryService = new DirectoryService(_fileSystem);

        foreach (var movies in setGroups.Values)
        {
            foreach (var movie in movies)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!seen.Add(movie.Id) || string.IsNullOrWhiteSpace(movie.Path))
                {
                    continue;
                }

                var nfoPath = MovieNfoParser.FindExistingNfoPath(movie.Path);
                var librarySaved = MovieNfoRefresh.LibrarySavedUtc(movie.DateLastSaved, movie.DateLastRefreshed, movie.DateModified);
                if (!MovieNfoRefresh.ShouldRefresh(nfoPath, librarySaved))
                {
                    continue;
                }

                try
                {
                    // Default mode plus a changed local NFO runs the local NFO provider
                    // and replaces stored fields. Remote providers stay out of that path.
                    // ValidationOnly for images keeps existing movie artwork.
                    var options = new MetadataRefreshOptions(directoryService)
                    {
                        MetadataRefreshMode = MetadataRefreshMode.Default,
                        ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                        ReplaceAllMetadata = false,
                        ReplaceAllImages = false,
                        EnableRemoteContentProbe = false,
                        IsAutomated = true
                    };

                    var savedBefore = movie.DateLastSaved;
                    await _providerManager.RefreshFullItem(movie, options, cancellationToken).ConfigureAwait(false);
                    refreshed++;
                    if (movie.DateLastSaved != savedBefore)
                    {
                        updated++;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to refresh movie '{MovieName}' from NFO", movie.Name);
                }
            }
        }

        return (refreshed, updated);
    }

    /// <summary>
    /// Parses each movie's NFO and groups movies by set name (case-insensitive).
    /// </summary>
    /// <param name="allMovies">Movies to scan.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="stats">Optional stats object; NFO parse errors are counted on it.</param>
    /// <param name="unreadableMovieIds">Optional set that receives the IDs of movies whose NFO could not be read.</param>
    private Dictionary<string, List<Movie>> BuildSetGroups(
        List<Movie> allMovies,
        CancellationToken cancellationToken,
        SyncStatusInfo? stats = null,
        ISet<Guid>? unreadableMovieIds = null)
    {
        var setGroups = new Dictionary<string, List<Movie>>(StringComparer.OrdinalIgnoreCase);

        foreach (var movie in allMovies)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(movie.Path))
                continue;

            var outcome = _movieNfoParser.ParseNfo(movie.Path);
            if (outcome.HadError)
            {
                if (stats != null)
                {
                    stats.NfoParseErrors++;
                }

                unreadableMovieIds?.Add(movie.Id);
            }
            else if (outcome.Membership is null && IsMovieFileMissing(movie.Path))
            {
                // No NFO because the file itself is gone (share offline, empty mount
                // point below a library root, file being moved): not "not in a set".
                if (stats != null)
                {
                    stats.MissingMovieFiles++;
                }

                unreadableMovieIds?.Add(movie.Id);
            }

            if (outcome.Membership is null)
                continue;

            if (!setGroups.TryGetValue(outcome.Membership.SetName, out var group))
            {
                group = [];
                setGroups[outcome.Membership.SetName] = group;
            }

            group.Add(movie);
        }

        return setGroups;
    }

    /// <summary>
    /// Returns whether neither a file nor a folder (DVD/Blu-ray structure) exists at the movie's path.
    /// </summary>
    internal static bool IsMovieFileMissing(string moviePath)
    {
        try
        {
            return !File.Exists(moviePath) && !Directory.Exists(moviePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Keeps movies whose NFO could not be read (for example while a media manager
    /// is writing it) in the managed collection they currently belong to, so a
    /// temporary read error neither removes them nor makes their collection look
    /// orphaned. Managed means owned by the plugin or named like a set of this run.
    /// </summary>
    /// <returns>The movies that were kept, for logging.</returns>
    private List<Movie> KeepUnreadableMembers(
        Dictionary<string, List<Movie>> setGroups,
        Dictionary<string, BoxSet> existingByName,
        ISet<Guid> unreadableMovieIds)
    {
        if (unreadableMovieIds.Count == 0)
        {
            return [];
        }

        var managedCollections = existingByName.Values
            .Where(b => CollectionOwnership.IsOwned(b) || setGroups.ContainsKey(b.Name))
            .Select(b => (b.Name, (IReadOnlyList<Movie>)GetBoxSetMovies(b)))
            .ToList();

        return MergeUnreadableMembers(setGroups, managedCollections, unreadableMovieIds);
    }

    /// <summary>
    /// Adds each current member of a managed collection whose NFO could not be read
    /// to that collection's set group, unless it is already there.
    /// </summary>
    /// <param name="setGroups">Set groups built from readable NFOs; changed in place.</param>
    /// <param name="managedCollections">Managed collections with their current member movies.</param>
    /// <param name="unreadableMovieIds">IDs of movies whose NFO could not be read.</param>
    /// <returns>The movies that were added.</returns>
    internal static List<Movie> MergeUnreadableMembers(
        Dictionary<string, List<Movie>> setGroups,
        IEnumerable<(string Name, IReadOnlyList<Movie> Members)> managedCollections,
        ISet<Guid> unreadableMovieIds)
    {
        var kept = new List<Movie>();

        foreach (var (name, members) in managedCollections)
        {
            foreach (var movie in members)
            {
                if (!unreadableMovieIds.Contains(movie.Id))
                {
                    continue;
                }

                if (!setGroups.TryGetValue(name, out var group))
                {
                    group = [];
                    setGroups[name] = group;
                }

                if (group.All(m => m.Id != movie.Id))
                {
                    group.Add(movie);
                    kept.Add(movie);
                }
            }
        }

        return kept;
    }

    /// <summary>
    /// Loads all BoxSet collections and builds a name lookup. Jellyfin can contain
    /// multiple collections with the same name (e.g. leftovers from other plugins);
    /// only one of each name is managed (the one carrying this plugin's ownership
    /// marker, if any), and duplicates are reported.
    /// </summary>
    private (List<BoxSet> All, Dictionary<string, BoxSet> ByName, List<string> DuplicateNames) LoadExistingBoxSets()
    {
        var existingBoxSets = _libraryManager
            .GetItemsResult(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.BoxSet]
            })
            .Items
            .OfType<BoxSet>()
            .ToList();

        var groups = existingBoxSets
            .GroupBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var existingByName = groups
            .ToDictionary(
                g => g.Key,
                g => PickManagedDuplicate(g),
                StringComparer.OrdinalIgnoreCase);

        var duplicateNames = groups
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        return (existingBoxSets, existingByName, duplicateNames);
    }

    /// <summary>
    /// Picks the collection the plugin manages among collections with the same name:
    /// the one with the ownership marker, then the oldest, then by ID, so the choice
    /// does not depend on the order Jellyfin returns them in.
    /// </summary>
    internal static BoxSet PickManagedDuplicate(IEnumerable<BoxSet> sameName)
    {
        return sameName
            .OrderByDescending(b => CollectionOwnership.IsOwned(b))
            .ThenBy(b => b.DateCreated)
            .ThenBy(b => b.Id)
            .First();
    }

    /// <summary>
    /// Returns the member movies of a box set.
    /// In Jellyfin 12, collection children are stored in the relational LinkedChildren table,
    /// so boxSet.GetLinkedChildren() may return empty if not yet loaded in-memory.
    /// This method falls back to querying the library manager by descendant ID.
    /// </summary>
    public List<Movie> GetBoxSetMovies(BoxSet boxSet)
    {
        var movies = boxSet.GetLinkedChildren().OfType<Movie>().ToList();
        if (movies.Count > 0)
        {
            return movies;
        }

        return _libraryManager
            .GetItemsResult(new InternalItemsQuery
            {
                DescendantOfId = boxSet.Id,
                IncludeItemTypes = [BaseItemKind.Movie],
                IsVirtualItem = false
            })
            .Items
            .OfType<Movie>()
            .ToList();
    }

    /// <summary>
    /// Computes the membership difference between a collection's current linked
    /// movies and the target movie list.
    /// </summary>
    private (Guid[] ToAdd, Guid[] ToRemove, List<Movie> ExistingMovies) ComputeMembershipDiff(
        BoxSet boxSet,
        List<Movie> targetMovies)
    {
        var existingMovieItems = GetBoxSetMovies(boxSet);

        var existingMovieIds = existingMovieItems
            .Select(c => c.Id)
            .ToHashSet();

        var targetMovieIds = targetMovies
            .Select(m => m.Id)
            .ToHashSet();

        var toAdd = targetMovies
            .Where(m => !existingMovieIds.Contains(m.Id))
            .Select(m => m.Id)
            .ToArray();

        var toRemove = existingMovieIds
            .Where(id => !targetMovieIds.Contains(id))
            .ToArray();

        return (toAdd, toRemove, existingMovieItems);
    }

    /// <summary>
    /// Read-only dry run: computes what the next sync would do under the
    /// currently saved settings, without modifying anything.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The preview result.</returns>
    public SyncPreviewResult Preview(CancellationToken cancellationToken)
    {
        var result = new SyncPreviewResult();

        if (IsSyncRunning)
        {
            result.SyncRunning = true;
            return result;
        }

        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            result.ErrorMessage = "Plugin configuration is not available.";
            return result;
        }

        if (config.EnableMountGuard && !CheckMounts())
        {
            result.MountGuardBlocked = true;
            return result;
        }

        result.SetDataFolderUnavailable = SetNfoParser.IsFolderUnavailable(config.SetDataFolder);

        var allMovies = QueryAllMovies();
        var unreadableMovieIds = new HashSet<Guid>();
        var setGroups = BuildSetGroups(allMovies, cancellationToken, unreadableMovieIds: unreadableMovieIds);
        var (existingBoxSets, existingByName, _) = LoadExistingBoxSets();
        KeepUnreadableMembers(setGroups, existingByName, unreadableMovieIds);
        var minimumMovies = Math.Max(1, config.MinimumMovies);

        result.ScannedMoviesCount = allMovies.Count;
        result.TotalSetsCount = setGroups.Count;

        var allMovieFolders = _libraryManager.GetVirtualFolders()
            .Where(vf => vf.CollectionType == MediaBrowser.Model.Entities.CollectionTypeOptions.movies ||
                         string.Equals(vf.CollectionType?.ToString(), "movies", StringComparison.OrdinalIgnoreCase))
            .ToList();
        result.ScannedLibrariesCount = Math.Max(1, allMovieFolders.Count);

        foreach (var (setName, movies) in setGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (existingByName.TryGetValue(setName, out var boxSet))
            {
                var sortedMovies = SortMovies(movies);
                var (toAdd, toRemove, existingMovieItems) = ComputeMembershipDiff(boxSet, sortedMovies);

                if (toAdd.Length == 0 && toRemove.Length == 0)
                {
                    result.UnchangedCount++;
                    result.UnchangedSets.Add(new PreviewSetInfo
                    {
                        Name = setName,
                        MovieCount = movies.Count
                    });
                }
                else
                {
                    var addedSet = toAdd.ToHashSet();
                    var removedSet = toRemove.ToHashSet();

                    var addedTitles = sortedMovies
                        .Where(m => addedSet.Contains(m.Id))
                        .Select(m => m.Name + (m.ProductionYear.HasValue ? $" ({m.ProductionYear.Value})" : ""))
                        .ToList();

                    var removedTitles = existingMovieItems
                        .Where(m => removedSet.Contains(m.Id))
                        .Select(m => m.Name + (m.ProductionYear.HasValue ? $" ({m.ProductionYear.Value})" : ""))
                        .ToList();

                    result.ToUpdate.Add(new PreviewUpdateInfo
                    {
                        Name = setName,
                        MoviesToAdd = toAdd.Length,
                        MoviesToRemove = toRemove.Length,
                        AddedMovieTitles = addedTitles,
                        RemovedMovieTitles = removedTitles
                    });
                }
            }
            else if (movies.Count >= minimumMovies)
            {
                result.ToCreate.Add(new PreviewSetInfo { Name = setName, MovieCount = movies.Count });
            }
            else
            {
                result.BelowMinimum.Add(new PreviewSetInfo { Name = setName, MovieCount = movies.Count });
            }
        }

        result.UnchangedSets.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        cancellationToken.ThrowIfCancellationRequested();

        var orphanPlan = OrphanPlanner.Plan(
            existingBoxSets,
            b => b.Name,
            b => CollectionOwnership.IsOwned(b),
            setGroups.Keys,
            config.MaxOrphanDeletionPercent);

        foreach (var boxSet in orphanPlan.Unowned)
        {
            result.ProtectedOrphans.Add(new PreviewProtectedInfo
            {
                Name = boxSet.Name,
                Reason = "Not created by this plugin"
            });
        }

        foreach (var boxSet in orphanPlan.ToDelete)
        {
            if (!config.DeleteOrphanedSets)
            {
                result.ProtectedOrphans.Add(new PreviewProtectedInfo
                {
                    Name = boxSet.Name,
                    Reason = "Orphan deletion is disabled"
                });
            }
            else if (orphanPlan.LimitBlocked)
            {
                result.ProtectedOrphans.Add(new PreviewProtectedInfo
                {
                    Name = boxSet.Name,
                    Reason = $"Safety limit: more than {config.MaxOrphanDeletionPercent}% of plugin collections"
                });
            }
            else
            {
                result.ToDelete.Add(boxSet.Name);
            }
        }

        result.OrphanLimitBlocked = config.DeleteOrphanedSets && orphanPlan.LimitBlocked;

        return result;
    }

    /// <summary>
    /// Releases the sync lock, tolerating the shutdown race where the semaphore
    /// has already been disposed while a background sync was still running.
    /// </summary>
    private void ReleaseSyncLockSafe()
    {
        try
        {
            _syncLock.Release();
        }
        catch (ObjectDisposedException)
        {
        }

        // Movies added or removed while the sync ran: run the automatic sync again.
        if (Interlocked.Exchange(ref _resyncPending, 0) == 1)
        {
            _logger.LogInformation("Local Movie Sets: movies were added or removed during the sync; scheduling another sync");
            ScheduleAutoSync();
        }
    }

    /// <summary>
    /// Ensures the plugin's dynamic image provider is enabled as a BoxSet image
    /// fetcher in every collections library. Jellyfin only runs an
    /// <c>IDynamicImageProvider</c> when the library's per-type
    /// <c>ImageFetchers</c> list contains its name; a library configured with an
    /// empty list (e.g. after disabling TMDb/Fanart images for collections)
    /// silently disables this plugin's artwork too. Runs once per sync and only
    /// writes when a change is needed.
    /// </summary>
    private void EnsureImageFetcherEnabled()
    {
        try
        {
            // Library folders are children of the *user* root folder
            // (root/default), not the aggregate root folder.
            foreach (var libraryFolder in _libraryManager.GetUserRootFolder().Children.OfType<CollectionFolder>())
            {
                if (libraryFolder.CollectionType != CollectionType.boxsets)
                {
                    continue;
                }

                var options = libraryFolder.GetLibraryOptions();
                var typeOptions = options.TypeOptions?
                    .FirstOrDefault(t => string.Equals(t.Type, nameof(BoxSet), StringComparison.OrdinalIgnoreCase));

                // No per-type override: Jellyfin falls back to the server-wide
                // metadata options, where fetchers are enabled unless explicitly
                // disabled. Nothing to do.
                if (typeOptions is null)
                {
                    continue;
                }

                var fetchers = typeOptions.ImageFetchers ?? [];
                if (fetchers.Contains(BoxSetImageProvider.ProviderName, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                typeOptions.ImageFetchers = [.. fetchers, BoxSetImageProvider.ProviderName];

                // Put the plugin first so local set artwork wins over remote
                // fetchers should the user (re-)enable those later.
                var order = typeOptions.ImageFetcherOrder ?? [];
                if (!order.Contains(BoxSetImageProvider.ProviderName, StringComparer.OrdinalIgnoreCase))
                {
                    typeOptions.ImageFetcherOrder = [BoxSetImageProvider.ProviderName, .. order];
                }

                libraryFolder.UpdateLibraryOptions(options);
                _logger.LogInformation(
                    "Local Movie Sets: enabled '{Provider}' as a BoxSet image fetcher for library '{Library}'",
                    BoxSetImageProvider.ProviderName,
                    libraryFolder.Name);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Local Movie Sets: could not verify/enable the image fetcher in library options");
        }
    }

    /// <summary>
    /// Checks configured movie library paths to verify they are online and not empty.
    /// Used by Mount Guard to prevent collection corruption due to offline network mounts.
    /// </summary>
    private bool CheckMounts()
    {
        // The sync reads movies from every library, so check every library that can
        // hold movies: movie libraries and mixed ones (type "mixed" or no type).
        var movieLibraries = _libraryManager.GetVirtualFolders()
            .Where(f => f.CollectionType is null
                or MediaBrowser.Model.Entities.CollectionTypeOptions.movies
                or MediaBrowser.Model.Entities.CollectionTypeOptions.mixed);

        foreach (var library in movieLibraries)
        {
            if (library.Locations == null) continue;
            foreach (var path in library.Locations)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;

                if (!Directory.Exists(path))
                {
                    _logger.LogWarning("Mount Guard: Library path '{Path}' is offline or missing. Sync aborted to protect collections.", path);
                    return false;
                }

                try
                {
                    if (!Directory.EnumerateFileSystemEntries(path).Any())
                    {
                        _logger.LogWarning("Mount Guard: Library path '{Path}' is empty. Sync aborted to protect collections.", path);
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Mount Guard: Library path '{Path}' is inaccessible. Sync aborted to protect collections.", path);
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Deletes the collections this plugin owns (or, with <paramref name="deleteAll"/>,
    /// every BoxSet collection in Jellyfin) and triggers a clean scan and sync.
    /// The sync lock is held across both phases so no other sync can interleave.
    /// </summary>
    /// <param name="deleteAll">
    /// <c>true</c> to delete every collection, including manual ones and those from other sources.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when a sync is already running or the mount guard blocks the rebuild.
    /// </exception>
    public async Task ForceRebuildAsync(bool deleteAll, CancellationToken cancellationToken)
    {
        if (!await _syncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Sync is already in progress. Please wait for it to complete.");
        }

        // Status for the whole rebuild (delete phase + sync), so every outcome,
        // including an abort before the sync starts, reaches the sync history
        // and the activity log.
        var stats = new SyncStatusInfo
        {
            LastRunStartedUtc = DateTime.UtcNow,
            LastRunOutcome = SyncOutcomes.Running,
            RunKind = deleteAll ? SyncRunKinds.ForceRebuildAll : SyncRunKinds.ForceRebuild
        };

        try
        {
            _isSyncing = true;
            _lastStatus = stats;

            LogMessage(
                LogLevel.Information,
                $"Starting Force Rebuild ({(deleteAll ? "all collections" : "plugin collections only")}).");

            var config = Plugin.Instance?.Configuration;
            if (config != null && config.EnableMountGuard)
            {
                if (!CheckMounts())
                {
                    LogMessage(LogLevel.Warning, "Force Rebuild aborted due to offline or empty library paths (Mount Guard active). No collections were deleted.");
                    stats.LastRunOutcome = SyncOutcomes.MountGuardAborted;
                    CompleteRun(stats);
                    throw new InvalidOperationException("Force rebuild aborted because one or more library paths are offline/empty.");
                }
            }

            var existingBoxSets = _libraryManager
                .GetItemsResult(new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.BoxSet]
                })
                .Items
                .OfType<BoxSet>()
                .Where(b => deleteAll || CollectionOwnership.IsOwned(b))
                .ToList();

            _logger.LogInformation("Local Movie Sets: deleting {Count} existing collection(s)", existingBoxSets.Count);

            foreach (var boxSet in existingBoxSets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    // Delete the on-disk "[boxset]" folder too. It only contains
                    // Jellyfin-managed artwork and collection.xml (never media), and
                    // leaving it behind causes stale-folder collisions when a
                    // collection with the same name is recreated right after.
                    _libraryManager.DeleteItem(boxSet, new DeleteOptions
                    {
                        DeleteFileLocation = true
                    });
                    stats.RebuildDeleted++;
                }
                catch (Exception ex)
                {
                    stats.RebuildDeleteFailures++;
                    _logger.LogError(ex, "Failed to delete collection '{SetName}' during rebuild", boxSet.Name);
                }
            }

            if (stats.RebuildDeleteFailures > 0)
            {
                LogMessage(
                    LogLevel.Warning,
                    $"Force Rebuild could not delete {stats.RebuildDeleteFailures} collection(s); the sync updates them instead.");
            }

            LogMessage(LogLevel.Information, $"Force Rebuild deleted {stats.RebuildDeleted} collection(s), starting fresh sync.");

            // Fresh scan and sync while still holding the lock, so the debounce
            // timer or scheduled task can't steal it between the two phases.
            // The sync records the final outcome of the rebuild.
            await ScanAndSyncCoreAsync(cancellationToken, null, stats).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stats.LastRunOutcome == SyncOutcomes.Running)
        {
            stats.LastRunOutcome = SyncOutcomes.Cancelled;
            LogMessage(LogLevel.Warning, "Force Rebuild was cancelled.");
            CompleteRun(stats);
            throw;
        }
        catch (Exception ex) when (stats.LastRunOutcome == SyncOutcomes.Running)
        {
            // Failure before the sync phase started (e.g. querying collections).
            stats.LastRunOutcome = SyncOutcomes.Failed;
            stats.LastErrorMessage = ex.Message;
            LogMessage(LogLevel.Error, $"Force Rebuild failed: {ex.Message}");
            CompleteRun(stats);
            throw;
        }
        finally
        {
            _isSyncing = false;
            ReleaseSyncLockSafe();
        }
    }

    private async Task UpdateRepositoryWithRetryAsync(
        BaseItem item,
        ItemUpdateType updateType,
        CancellationToken cancellationToken,
        int maxRetries = 3,
        int delayMs = 250)
    {
        for (int i = 0; i < maxRetries; i++)
        {
            try
            {
                await item.UpdateToRepositoryAsync(updateType, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "File lock encountered while updating repository for '{ItemName}'. Retrying {Attempt}/{MaxRetries} after {Delay}ms...", item.Name, i + 1, maxRetries, delayMs);
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
        await item.UpdateToRepositoryAsync(updateType, cancellationToken).ConfigureAwait(false);
    }

    private async Task AddToCollectionWithRetryAsync(
        Guid collectionId,
        IReadOnlyCollection<Guid> itemIds,
        CancellationToken cancellationToken,
        int maxRetries = 3,
        int delayMs = 250)
    {
        for (int i = 0; i < maxRetries; i++)
        {
            try
            {
                await _collectionManager.AddToCollectionAsync(collectionId, itemIds).ConfigureAwait(false);
                return;
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "File lock encountered during AddToCollectionAsync. Retrying {Attempt}/{MaxRetries} after {Delay}ms...", i + 1, maxRetries, delayMs);
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
        await _collectionManager.AddToCollectionAsync(collectionId, itemIds).ConfigureAwait(false);
    }

    private async Task RemoveFromCollectionWithRetryAsync(
        Guid collectionId,
        IReadOnlyCollection<Guid> itemIds,
        CancellationToken cancellationToken,
        int maxRetries = 3,
        int delayMs = 250)
    {
        for (int i = 0; i < maxRetries; i++)
        {
            try
            {
                await _collectionManager.RemoveFromCollectionAsync(collectionId, itemIds).ConfigureAwait(false);
                return;
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "File lock encountered during RemoveFromCollectionAsync. Retrying {Attempt}/{MaxRetries} after {Delay}ms...", i + 1, maxRetries, delayMs);
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
        await _collectionManager.RemoveFromCollectionAsync(collectionId, itemIds).ConfigureAwait(false);
    }

    // ─── Private helpers ──────────────────────────────────────────────────────

    /// <summary>
    /// Queues a full metadata + image refresh for a collection. The plugin's
    /// <c>BoxSetMetadataProvider</c> and <c>BoxSetImageProvider</c> run inside
    /// that refresh, so all metadata and artwork writes happen in Jellyfin's
    /// serialized pipeline instead of racing it.
    /// </summary>
    /// <param name="collectionId">The BoxSet item id.</param>
    /// <param name="replaceAllImages">
    /// When <c>true</c>, existing images are replaced from the set folder;
    /// when <c>false</c>, only missing images are filled in.
    /// </param>
    private void QueueCollectionRefresh(Guid collectionId, bool replaceAllImages)
    {
        var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
        {
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = MetadataRefreshMode.FullRefresh,
            ReplaceAllImages = replaceAllImages
        };

        _providerManager.QueueRefresh(collectionId, options, RefreshPriority.High);
    }

    private async Task<bool> CreateNewCollectionAsync(
        string setName,
        List<Movie> movies,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Creating new collection '{SetName}' with {Count} movie(s)",
            setName, movies.Count);

        try
        {
            var sortedMovies = SortMovies(movies);

            var collection = await _collectionManager.CreateCollectionAsync(new CollectionCreationOptions
            {
                Name = setName,
                ItemIdList = sortedMovies.Select(m => m.Id.ToString()).ToArray()
            }).ConfigureAwait(false);

            if (collection is null)
            {
                _logger.LogWarning("CreateCollectionAsync returned null for '{SetName}'", setName);
                return false;
            }

            // Save the members so clients get an ItemUpdated notification and refresh their grouping.
            // MovieSaveUpdateType keeps Jellyfin from rewriting the movie NFO files.
            foreach (var movie in sortedMovies)
            {
                try
                {
                    await UpdateRepositoryWithRetryAsync(movie, MovieSaveUpdateType, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to update movie '{MovieName}' after adding to new collection", movie.Name);
                }
            }

            // Metadata and artwork are applied by the plugin's providers inside
            // Jellyfin's refresh pipeline, where all item writes are serialized.
            // Nothing is saved directly here anymore.
            QueueCollectionRefresh(collection.Id, replaceAllImages: true);

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A cancelled sync is not a failed collection.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create collection '{SetName}'", setName);
            return false;
        }
    }

    /// <summary>
    /// Brings an existing collection's members in line with its set and queues its refresh.
    /// </summary>
    /// <returns><c>true</c> when members changed, <c>false</c> when nothing changed, <c>null</c> when it failed.</returns>
    private async Task<bool?> UpdateExistingCollectionAsync(
        BoxSet boxSet,
        List<Movie> movies,
        string setName,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Updating existing collection '{SetName}' with {Count} movie(s)",
            setName, movies.Count);

        try
        {
            var sortedMovies = SortMovies(movies);

            var (newMovieIds, movieIdsToRemove, existingMovieItems) = ComputeMembershipDiff(boxSet, sortedMovies);

            if (newMovieIds.Length > 0)
            {
                _logger.LogInformation(
                    "Adding {Count} new movie(s) to collection '{SetName}'",
                    newMovieIds.Length, setName);

                await AddToCollectionWithRetryAsync(boxSet.Id, newMovieIds, cancellationToken)
                    .ConfigureAwait(false);

                // Save the new members so clients refresh their grouping (no NFO write, see MovieSaveUpdateType).
                var newMovieItems = sortedMovies.Where(m => newMovieIds.Contains(m.Id)).ToList();
                foreach (var movie in newMovieItems)
                {
                    try
                    {
                        await UpdateRepositoryWithRetryAsync(movie, MovieSaveUpdateType, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to update movie '{MovieName}' after adding to collection", movie.Name);
                    }
                }
            }

            if (movieIdsToRemove.Length > 0)
            {
                _logger.LogInformation(
                    "Removing {Count} orphaned movie(s) from collection '{SetName}'",
                    movieIdsToRemove.Length, setName);

                await RemoveFromCollectionWithRetryAsync(boxSet.Id, movieIdsToRemove, cancellationToken)
                    .ConfigureAwait(false);

                // Save the removed movies so clients show them outside the collection (no NFO write).
                var removedMovieItems = existingMovieItems.Where(m => movieIdsToRemove.Contains(m.Id)).ToList();
                foreach (var movie in removedMovieItems)
                {
                    try
                    {
                        await UpdateRepositoryWithRetryAsync(movie, MovieSaveUpdateType, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to update movie '{MovieName}' after removing from collection", movie.Name);
                    }
                }
            }

            // Metadata (NFO fields, display order, aggregation) and artwork are
            // applied by the plugin's providers inside the queued refresh. The
            // refresh is queued on every sync so set NFO edits propagate; images
            // are only replaced when the user opted in via UpdateExistingArtwork
            // (missing images are always filled in).
            QueueCollectionRefresh(boxSet.Id, replaceAllImages: config.UpdateExistingArtwork);

            return newMovieIds.Length > 0 || movieIdsToRemove.Length > 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A cancelled sync is not a failed collection.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update collection '{SetName}'", setName);
            return null;
        }
    }

    /// <summary>
    /// Orders movies chronologically (then by sort name) for a stable linking
    /// and preview order. The order shown in Jellyfin comes from the collection's
    /// display order (release date or sort name), not from this list.
    /// </summary>
    private static List<Movie> SortMovies(List<Movie> movies)
    {
        return movies
            .OrderBy(m => m.PremiereDate ?? DateTime.MaxValue)
            .ThenBy(m => m.SortName)
            .ToList();
    }

    /// <summary>
    /// Sets the display order of every collection this plugin owns and saves it.
    /// Used by the "Apply to all plugin collections" button; collections that are
    /// not owned by the plugin are left unchanged.
    /// </summary>
    /// <param name="sortBy">"PremiereDate" or "SortName".</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of collections whose display order changed.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a sync is running.</exception>
    public async Task<int> ApplySortOrderToOwnedCollectionsAsync(string sortBy, CancellationToken cancellationToken)
    {
        if (!await _syncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("A sync is running. Try again when it has finished.");
        }

        try
        {
            var displayOrder = BoxSetMetadataProvider.MapSortByToJellyfin(sortBy);
            var owned = _libraryManager
                .GetItemsResult(new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.BoxSet]
                })
                .Items
                .OfType<BoxSet>()
                .Where(b => CollectionOwnership.IsOwned(b))
                .ToList();

            var changed = 0;
            foreach (var boxSet in owned)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(boxSet.DisplayOrder, displayOrder, StringComparison.Ordinal))
                {
                    continue;
                }

                boxSet.DisplayOrder = displayOrder;
                await UpdateRepositoryWithRetryAsync(boxSet, ItemUpdateType.MetadataEdit, cancellationToken)
                    .ConfigureAwait(false);
                changed++;
            }

            LogMessage(
                LogLevel.Information,
                $"Applied display order '{displayOrder}' to {changed} of {owned.Count} plugin collection(s).");
            return changed;
        }
        finally
        {
            ReleaseSyncLockSafe();
        }
    }

    /// <summary>
    /// Deletes collections this plugin owns whose set no longer appears in any
    /// movie NFO. Collections without the ownership marker are never deleted.
    /// Nothing is deleted when the deletion would exceed the configured limit.
    /// </summary>
    /// <returns>The number of collections deleted.</returns>
    private Task<int> DeleteOrphanedSetsAsync(
        List<BoxSet> existingBoxSets,
        Dictionary<string, List<Movie>> activeSetGroups,
        int maxPercent,
        SyncStatusInfo stats,
        CancellationToken cancellationToken)
    {
        var plan = OrphanPlanner.Plan(
            existingBoxSets,
            b => b.Name,
            b => CollectionOwnership.IsOwned(b),
            activeSetGroups.Keys,
            maxPercent);

        if (plan.LimitBlocked)
        {
            stats.OrphanDeletionBlocked = true;
            LogMessage(
                LogLevel.Warning,
                $"Orphan cleanup skipped: it would delete {plan.ToDelete.Count} of {plan.OwnedCount} plugin collections, more than the {maxPercent}% limit. Check that all movie NFOs are readable, or raise the limit.");
            return Task.FromResult(0);
        }

        var deletedCount = 0;

        foreach (var boxSet in plan.ToDelete)
        {
            cancellationToken.ThrowIfCancellationRequested();

            _logger.LogInformation("Deleting orphaned collection '{SetName}'", boxSet.Name);

            try
            {
                // Remove the on-disk "[boxset]" folder as well so orphaned
                // collections don't leave stale folders behind (matches the
                // behavior of deleting a collection through the Jellyfin UI).
                _libraryManager.DeleteItem(boxSet, new DeleteOptions
                {
                    DeleteFileLocation = true
                });
                deletedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete orphaned collection '{SetName}'", boxSet.Name);
                RecordCollectionFailure(stats, "delete orphaned", boxSet.Name);
            }
        }

        return Task.FromResult(deletedCount);
    }

    /// <summary>
    /// One-time cleanup of movie sort titles written by old plugin versions.
    /// Runs only until <see cref="PluginConfiguration.LegacySortTitleCleanupCompleted"/> is set.
    /// </summary>
    private async Task CleanupLegacySortTitlesAsync(List<Movie> allMovies, CancellationToken cancellationToken)
    {
        foreach (var movie in allMovies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsLegacyPluginSortName(movie.SortName, movie.Name))
            {
                _logger.LogInformation("Reverting legacy sort title for '{MovieName}'", movie.Name);

                // Clear the forced sort name so Jellyfin recomputes the default,
                // instead of persisting an empty sort title.
                movie.ForcedSortName = null;
                try
                {
                    await UpdateRepositoryWithRetryAsync(movie, MovieSaveUpdateType, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to revert legacy sort title for '{MovieName}'", movie.Name);
                }
            }
        }
    }

    private static bool IsLegacyPluginSortName(string sortName, string movieName)
    {
        if (string.IsNullOrWhiteSpace(sortName) || string.IsNullOrWhiteSpace(movieName))
            return false;

        var suffix = " - " + movieName;
        if (!sortName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return false;

        var prefix = sortName.Substring(0, sortName.Length - suffix.Length).Trim();
        if (prefix.Length < 3)
            return false;

        var lastSpaceIndex = prefix.LastIndexOf(' ');
        if (lastSpaceIndex <= 0)
            return false;

        var indexStr = prefix.Substring(lastSpaceIndex + 1);
        return indexStr.Length == 2 && int.TryParse(indexStr, out _);
    }

    private string GetHistoryFilePath()
    {
        // 1. Primary choice: beside the plugin's configuration XML in Jellyfin's configurations directory.
        // This folder is guaranteed to exist and is always writable by the jellyfin daemon user.
        try
        {
            var configPath = Plugin.Instance?.ConfigurationFilePath;
            if (!string.IsNullOrWhiteSpace(configPath))
            {
                var configDir = Path.GetDirectoryName(configPath);
                if (!string.IsNullOrWhiteSpace(configDir) && Directory.Exists(configDir))
                {
                    return Path.Combine(configDir, "Jellyfin.Plugin.LocalMovieSets.history.json");
                }
            }
        }
        catch
        {
            // Fall through to secondary options if configuration folder lookup fails
        }

        // 2. Secondary choice: Plugin DataFolderPath
        try
        {
            var dataDir = Plugin.Instance?.DataFolderPath;
            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                Directory.CreateDirectory(dataDir);
                return Path.Combine(dataDir, "sync_history.json");
            }
        }
        catch
        {
            // Fall through
        }

        // 3. Fallback: OS ApplicationData folder
        var appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "jellyfin", "data", "LocalMovieSets");
        Directory.CreateDirectory(appDataDir);
        return Path.Combine(appDataDir, "sync_history.json");
    }

    private void LoadSyncHistory()
    {
        try
        {
            var filePath = GetHistoryFilePath();
            if (!File.Exists(filePath))
            {
                // Fallback: check if legacy history file in DataFolderPath exists
                try
                {
                    var dataDir = Plugin.Instance?.DataFolderPath;
                    if (!string.IsNullOrWhiteSpace(dataDir))
                    {
                        var legacyPath = Path.Combine(dataDir, "sync_history.json");
                        if (File.Exists(legacyPath))
                        {
                            filePath = legacyPath;
                        }
                        else
                        {
                            return;
                        }
                    }
                    else
                    {
                        return;
                    }
                }
                catch
                {
                    return;
                }
            }

            var json = File.ReadAllText(filePath);
            var items = System.Text.Json.JsonSerializer.Deserialize<List<SyncStatusInfo>>(json);
            if (items is { Count: > 0 })
            {
                lock (_historyLock)
                {
                    _syncHistory.Clear();
                    _syncHistory.AddRange(items.Take(MaxHistoryEntries));
                    _lastStatus = _syncHistory[0].Clone();
                    _lastStatus.History = _syncHistory.Select(x => x.Clone()).ToList();

                    if (_lastStatus.RecentLogs is { Count: > 0 })
                    {
                        lock (_logLock)
                        {
                            _recentLogs.Clear();
                            _recentLogs.AddRange(_lastStatus.RecentLogs);
                        }
                    }
                }
                _logger.LogInformation("Local Movie Sets: restored sync history with {Count} entries from disk ({FilePath})", _syncHistory.Count, filePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Local Movie Sets: failed to load sync history from disk");
        }
    }

    private void RecordSyncHistory(SyncStatusInfo run)
    {
        try
        {
            lock (_historyLock)
            {
                var entry = run.Clone();
                entry.History = Array.Empty<SyncStatusInfo>(); // Don't nest history inside history entries
                lock (_logLock)
                {
                    entry.RecentLogs = _recentLogs.ToList(); // Persist recent logs alongside metrics
                }

                _syncHistory.Insert(0, entry);
                while (_syncHistory.Count > MaxHistoryEntries)
                {
                    _syncHistory.RemoveAt(_syncHistory.Count - 1);
                }

                _lastStatus.History = _syncHistory.Select(x => x.Clone()).ToList();

                var filePath = GetHistoryFilePath();
                var json = System.Text.Json.JsonSerializer.Serialize(_syncHistory, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(filePath, json);
                _logger.LogInformation("Local Movie Sets: persisted sync history to {FilePath}", filePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Local Movie Sets: failed to persist sync history to disk");
        }
    }

    /// <summary>
    /// Clears the sync history and deletes the persisted file.
    /// </summary>
    public void ClearSyncHistory()
    {
        lock (_historyLock)
        {
            _syncHistory.Clear();
            _lastStatus.History = Array.Empty<SyncStatusInfo>();

            try
            {
                var filePath = GetHistoryFilePath();
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }

                var dataDir = Plugin.Instance?.DataFolderPath;
                if (!string.IsNullOrWhiteSpace(dataDir))
                {
                    var legacyPath = Path.Combine(dataDir, "sync_history.json");
                    if (File.Exists(legacyPath))
                    {
                        File.Delete(legacyPath);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Local Movie Sets: failed to delete sync history file");
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases managed resources.</summary>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        if (disposing)
        {
            _debounceTimer.Dispose();

            try
            {
                _shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _shutdownCts.Dispose();
            _syncLock.Dispose();
        }

        _disposed = true;
    }
}
