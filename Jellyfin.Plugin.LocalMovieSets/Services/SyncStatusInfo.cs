using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.LocalMovieSets.Services;

/// <summary>
/// Well-known values for <see cref="SyncStatusInfo.LastRunOutcome"/>.
/// Kept as strings so the API payload is unambiguous for the config page.
/// </summary>
public static class SyncOutcomes
{
    /// <summary>No sync has run since the server started.</summary>
    public const string NeverRan = "NeverRan";

    /// <summary>A sync is currently running.</summary>
    public const string Running = "Running";

    /// <summary>The last sync completed successfully.</summary>
    public const string Success = "Success";

    /// <summary>The last sync failed with an error.</summary>
    public const string Failed = "Failed";

    /// <summary>The last sync was cancelled.</summary>
    public const string Cancelled = "Cancelled";

    /// <summary>The last sync was aborted by the Mount Guard.</summary>
    public const string MountGuardAborted = "MountGuardAborted";
}

/// <summary>
/// Well-known values for <see cref="SyncStatusInfo.RunKind"/>.
/// </summary>
public static class SyncRunKinds
{
    /// <summary>A normal sync (automatic, scheduled, or Sync Now).</summary>
    public const string Sync = "Sync";

    /// <summary>Force Rebuild of the plugin's own collections.</summary>
    public const string ForceRebuild = "ForceRebuild";

    /// <summary>Force Rebuild that deleted every collection in Jellyfin.</summary>
    public const string ForceRebuildAll = "ForceRebuildAll";
}

/// <summary>
/// Statistics and outcome of the most recent sync run.
/// Kept in the sync history, which is saved to disk and reloaded when the server starts.
/// </summary>
public class SyncStatusInfo
{
    /// <summary>Gets or sets a value indicating whether a sync is currently running.</summary>
    public bool IsRunning { get; set; }

    /// <summary>Gets or sets when the last run started (UTC).</summary>
    public DateTime? LastRunStartedUtc { get; set; }

    /// <summary>Gets or sets when the last run completed (UTC).</summary>
    public DateTime? LastRunCompletedUtc { get; set; }

    /// <summary>Gets or sets the outcome of the last run. See <see cref="SyncOutcomes"/>.</summary>
    public string LastRunOutcome { get; set; } = SyncOutcomes.NeverRan;

    /// <summary>Gets or sets what kind of run this was. See <see cref="SyncRunKinds"/>.</summary>
    public string RunKind { get; set; } = SyncRunKinds.Sync;

    /// <summary>Gets or sets how many collections a Force Rebuild deleted before syncing.</summary>
    public int RebuildDeleted { get; set; }

    /// <summary>Gets or sets how many collections a Force Rebuild could not delete.</summary>
    public int RebuildDeleteFailures { get; set; }

    /// <summary>Gets or sets the number of movies queried from the library.</summary>
    public int MoviesScanned { get; set; }

    /// <summary>Gets or sets the number of movies that belong to a set.</summary>
    public int MoviesInSets { get; set; }

    /// <summary>Gets or sets the number of distinct sets found in NFOs.</summary>
    public int SetsFound { get; set; }

    /// <summary>Gets or sets the number of collections created.</summary>
    public int CollectionsCreated { get; set; }

    /// <summary>Gets or sets the number of collections whose membership or settings changed.</summary>
    public int CollectionsUpdated { get; set; }

    /// <summary>Gets or sets the number of orphaned collections deleted.</summary>
    public int CollectionsDeleted { get; set; }

    /// <summary>Gets or sets the number of collections that could not be created, updated or deleted.</summary>
    public int CollectionFailures { get; set; }

    /// <summary>Gets or sets the number of NFO files that could not be parsed.</summary>
    public int NfoParseErrors { get; set; }

    /// <summary>
    /// Gets or sets the number of movies whose file or folder was not found (share
    /// offline, mount point empty, file moved). They keep their current collection.
    /// </summary>
    public int MissingMovieFiles { get; set; }

    /// <summary>Gets or sets how many set movies were refreshed because their NFO was newer.</summary>
    public int MoviesRefreshedFromNfo { get; set; }

    /// <summary>Gets or sets how many of the re-read movie NFOs brought changes that Jellyfin saved.</summary>
    public int MoviesUpdatedFromNfo { get; set; }

    /// <summary>Gets or sets a value indicating whether the orphan cleanup was skipped by the safety limit.</summary>
    public bool OrphanDeletionBlocked { get; set; }

    /// <summary>Gets or sets a value indicating whether the configured Movie Set Data Folder was not reachable.</summary>
    public bool SetDataFolderUnavailable { get; set; }

    /// <summary>Gets or sets the collection names that occur more than once in Jellyfin.</summary>
    public IReadOnlyList<string> DuplicateCollectionNames { get; set; } = Array.Empty<string>();

    /// <summary>Gets or sets the error message of the last failed run, if any.</summary>
    public string? LastErrorMessage { get; set; }

    private double? _durationSeconds;

    /// <summary>Gets or sets the duration of the run in seconds.</summary>
    public double? DurationSeconds
    {
        get => _durationSeconds ?? (LastRunStartedUtc.HasValue && LastRunCompletedUtc.HasValue
            ? Math.Max(0, Math.Round((LastRunCompletedUtc.Value - LastRunStartedUtc.Value).TotalSeconds, 1))
            : null);
        set => _durationSeconds = value;
    }

    /// <summary>Gets or sets recent historical sync runs (newest first).</summary>
    public IReadOnlyList<SyncStatusInfo> History { get; set; } = Array.Empty<SyncStatusInfo>();

    /// <summary>Gets or sets recent log messages from sync executions.</summary>
    public IReadOnlyList<string> RecentLogs { get; set; } = Array.Empty<string>();

    /// <summary>Gets or sets highlights and interesting statistics across managed collections.</summary>
    public CollectionInsightsInfo? Insights { get; set; }

    /// <summary>Creates a shallow copy of this snapshot.</summary>
    /// <returns>A copy safe to hand out to API consumers.</returns>
    public SyncStatusInfo Clone()
    {
        var copy = (SyncStatusInfo)MemberwiseClone();
        copy.History = new List<SyncStatusInfo>(History);
        copy.RecentLogs = new List<string>(RecentLogs);
        return copy;
    }
}

/// <summary>
/// Interesting insights and highlights across managed movie sets in the library.
/// </summary>
public class CollectionInsightsInfo
{
    /// <summary>The collection with the most movies (e.g. "James Bond Collection").</summary>
    public string? LargestCollectionName { get; set; }

    /// <summary>Movie count of the largest collection.</summary>
    public int LargestCollectionMovieCount { get; set; }

    /// <summary>The collection with the oldest movie release.</summary>
    public string? OldestFranchiseName { get; set; }

    /// <summary>Release year of the oldest movie in the oldest franchise.</summary>
    public int? OldestFranchiseYear { get; set; }

    /// <summary>The collection with the newest / most recent movie release.</summary>
    public string? NewestFranchiseName { get; set; }

    /// <summary>Release year of the newest movie in the newest franchise.</summary>
    public int? NewestFranchiseYear { get; set; }

    /// <summary>The collection with the highest average community rating.</summary>
    public string? TopRatedCollectionName { get; set; }

    /// <summary>Average community rating of the top rated collection.</summary>
    public float? TopRatedAverageRating { get; set; }

    /// <summary>Average member movies per collection.</summary>
    public double AverageMoviesPerSet { get; set; }
}

/// <summary>
/// A set that would be created or skipped by a sync, as reported by the preview.
/// </summary>
public class PreviewSetInfo
{
    /// <summary>Gets or sets the set name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the number of library movies in the set.</summary>
    public int MovieCount { get; set; }
}

/// <summary>
/// An existing collection whose membership would change, as reported by the preview.
/// </summary>
public class PreviewUpdateInfo
{
    /// <summary>Gets or sets the collection name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the number of movies that would be added.</summary>
    public int MoviesToAdd { get; set; }

    /// <summary>Gets or sets the number of movies that would be removed.</summary>
    public int MoviesToRemove { get; set; }

    /// <summary>Gets or sets the titles of movies that would be added.</summary>
    public List<string> AddedMovieTitles { get; set; } = [];

    /// <summary>Gets or sets the titles of movies that would be removed.</summary>
    public List<string> RemovedMovieTitles { get; set; } = [];
}

/// <summary>
/// An orphaned collection that would be kept, with the reason it is protected.
/// </summary>
public class PreviewProtectedInfo
{
    /// <summary>Gets or sets the collection name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets why the collection would not be deleted.</summary>
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// Result of a read-only dry run showing what the next sync would do
/// under the currently saved plugin settings.
/// </summary>
public class SyncPreviewResult
{
    /// <summary>Gets or sets a value indicating whether a sync was running (preview not computed).</summary>
    public bool SyncRunning { get; set; }

    /// <summary>Gets or sets a value indicating whether the Mount Guard blocked the preview.</summary>
    public bool MountGuardBlocked { get; set; }

    /// <summary>Gets or sets an error message when the preview could not be computed.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Gets or sets the total number of movies scanned across libraries.</summary>
    public int ScannedMoviesCount { get; set; }

    /// <summary>Gets or sets the total number of distinct movie sets identified in the library.</summary>
    public int TotalSetsCount { get; set; }

    /// <summary>Gets or sets the number of libraries scanned.</summary>
    public int ScannedLibrariesCount { get; set; }

    /// <summary>Gets or sets the collections that would be created.</summary>
    public List<PreviewSetInfo> ToCreate { get; set; } = [];

    /// <summary>Gets or sets the sets skipped because they are below the movie minimum.</summary>
    public List<PreviewSetInfo> BelowMinimum { get; set; } = [];

    /// <summary>Gets or sets the existing collections whose membership would change.</summary>
    public List<PreviewUpdateInfo> ToUpdate { get; set; } = [];

    /// <summary>Gets or sets the number of existing collections with no membership changes.</summary>
    public int UnchangedCount { get; set; }

    /// <summary>Gets or sets the list of existing collections that are completely unchanged and up to date.</summary>
    public List<PreviewSetInfo> UnchangedSets { get; set; } = [];

    /// <summary>Gets or sets the orphaned collections that would be deleted.</summary>
    public List<string> ToDelete { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether the safety limit would block the orphan cleanup.</summary>
    public bool OrphanLimitBlocked { get; set; }

    /// <summary>Gets or sets a value indicating whether the configured Movie Set Data Folder is not reachable.</summary>
    public bool SetDataFolderUnavailable { get; set; }

    /// <summary>Gets or sets the orphaned collections that would be kept, with reasons.</summary>
    public List<PreviewProtectedInfo> ProtectedOrphans { get; set; } = [];
}
