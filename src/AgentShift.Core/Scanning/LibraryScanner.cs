// AgentShift - compare TV episode order between TVDB and TMDB
// Copyright (C) 2026 stark23x
// SPDX-License-Identifier: GPL-3.0-or-later

using AgentShift.Core.Comparison;
using AgentShift.Core.Models;
using AgentShift.Core.Servers;
using AgentShift.Core.Tmdb;

namespace AgentShift.Core.Scanning;

public sealed class ScanOptions
{
    public bool CompareShowsAlreadyOnTmdb { get; init; }
    public bool UseEpisodeLinks { get; init; } = true;
    public bool CheckEpisodeGroups { get; init; } = true;

    /// <summary>Shows scanned at the same time.</summary>
    public int Parallelism { get; init; } = 4;
}

public sealed record ScanProgress(int Done, int Total, string Message);

/// <summary>Runs the whole scan: list shows, fetch TMDB data, compare. Read-only on both sides.</summary>
public sealed class LibraryScanner
{
    private readonly IMediaServerConnector _server;
    private readonly TmdbClient _tmdb;
    private readonly ScanOptions _options;

    public LibraryScanner(IMediaServerConnector server, TmdbClient tmdb, ScanOptions options)
    {
        _server = server;
        _tmdb = tmdb;
        _options = options;
    }

    public async Task ScanAsync(IEnumerable<MediaLibrary> libraries, Action<ShowResult> onResult,
        IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var shows = new List<ShowInfo>();
        foreach (var lib in libraries)
        {
            progress?.Report(new ScanProgress(0, 0, $"Reading shows in \"{lib.Name}\"…"));
            shows.AddRange(await _server.GetShowsAsync(lib, ct));
        }

        var done = 0;
        progress?.Report(new ScanProgress(0, shows.Count, $"Found {shows.Count} shows."));
        using var gate = new SemaphoreSlim(Math.Max(1, _options.Parallelism));
        var tasks = shows.Select(async show =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var r = await ScanShowAsync(show, ct);
                onResult(r);
            }
            finally
            {
                gate.Release();
                var n = Interlocked.Increment(ref done);
                progress?.Report(new ScanProgress(n, shows.Count, $"Checked {show.DisplayTitle}"));
            }
        });
        await Task.WhenAll(tasks);
    }

    public async Task<ShowResult> ScanShowAsync(ShowInfo show, CancellationToken ct)
    {
        try
        {
            // A show on a TMDB episode group is not on TMDB's default order, so it still needs comparing.
            if (show.OrderingKind == OrderingKind.Tmdb && show.OrderingGroupId is null && !_options.CompareShowsAlreadyOnTmdb)
                return new ShowResult
                {
                    Show = show,
                    Status = ShowStatus.AlreadyTmdb,
                    TmdbId = show.TmdbId,
                    Summary = "Already follows TMDB order, so switching changes nothing.",
                };

            var tmdbId = await ResolveTmdbIdAsync(show, ct);
            if (tmdbId is null)
                return new ShowResult
                {
                    Show = show,
                    Status = ShowStatus.NotOnTmdb,
                    Summary = "Couldn't find this show on TMDB from its TVDB or IMDb id.",
                };
            show.TmdbId = tmdbId;

            var episodesTask = _server.GetEpisodesAsync(show, ct);
            var tmdbTask = _tmdb.GetShowWithEpisodesAsync(tmdbId.Value, ct);
            var episodes = await episodesTask;
            var tmdbShow = await tmdbTask;
            if (tmdbShow is null)
                return new ShowResult
                {
                    Show = show,
                    Status = ShowStatus.NotOnTmdb,
                    TmdbId = tmdbId,
                    Summary = $"TMDB id {tmdbId} no longer exists on TMDB.",
                };

            // A show already reordered to a TMDB episode group must be compared against that group,
            // otherwise episodes correctly placed in the group look like changes.
            var currentGroupId = show.OrderingGroupId;
            var currentGroupInfo = currentGroupId is null
                ? null
                : tmdbShow.EpisodeGroups.FirstOrDefault(g =>
                    string.Equals(g.Id, currentGroupId, StringComparison.OrdinalIgnoreCase));

            TmdbEpisodeGroup? currentGroup = null;
            if (currentGroupId is not null)
            {
                var info = currentGroupInfo ?? new TmdbEpisodeGroupInfo(currentGroupId, "", 0, 0, 0);
                currentGroup = await _tmdb.GetEpisodeGroupAsync(info, ct);
            }

            if (currentGroupId is not null)
                show.OrderingLabel = (currentGroup?.Info ?? currentGroupInfo) is { } named
                    ? $"The Movie Database ({GroupName(named)})"
                    : "The Movie Database (episode group)";

            var result = ShowComparer.Compare(show, episodes, tmdbShow, currentGroup: currentGroup);

            // Second pass with TVDB links on TMDB episodes, only for shows that still have loose ends.
            if (_options.UseEpisodeLinks && NeedsLinks(result, episodes))
            {
                await _tmdb.LoadEpisodeTvdbIdsAsync(tmdbId.Value, tmdbShow.Episodes, ct);
                result = ShowComparer.Compare(show, episodes, tmdbShow, currentGroup: currentGroup);
            }

            var plexAvailability = _server as IPlexOrderingAvailability;
            PlexOrderingCheck? plexCheck = null;
            if (_options.CheckEpisodeGroups && result.Status is ShowStatus.Changes or ShowStatus.NeedsReview)
            {
                // Every group has to be read: there is no useful order to the list, and a show can have
                // dozens (anime especially). Fetch them together; TmdbClient limits how many run at once.
                // A show with no groups still needs the pass, to say whether one could be created.
                var candidates = tmdbShow.EpisodeGroups
                    .Where(g => !string.Equals(g.Id, currentGroupId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var loaded = await Task.WhenAll(candidates.Select(g => _tmdb.GetEpisodeGroupAsync(g, ct)));
                var groups = loaded.OfType<TmdbEpisodeGroup>().ToList();
                result = ShowComparer.Compare(show, episodes, tmdbShow, groups, currentGroup);

                // Several groups can keep the numbering exactly. Prefer one the server's Episode ordering
                // menu actually lists: naming a group it cannot offer would make the suggestion unusable.
                // Accuracy is never traded for availability, so only exact matches are considered.
                if (result.MatchingGroup is { } suggestion && plexAvailability is not null)
                {
                    plexCheck = await plexAvailability.CheckEpisodeOrderingAsync(show, suggestion, ct);
                    if (plexCheck.Availability is not PlexOrderingAvailability.Available)
                    {
                        foreach (var candidate in result.FullyMatchingGroups)
                        {
                            if (string.Equals(candidate.Id, suggestion.Id, StringComparison.OrdinalIgnoreCase)) continue;
                            if (!groups.Any(g => string.Equals(g.Info.Id, candidate.Id, StringComparison.OrdinalIgnoreCase)))
                                continue;

                            var check = await plexAvailability.CheckEpisodeOrderingAsync(show, candidate, ct);
                            if (check.Availability is not PlexOrderingAvailability.Available) continue;

                            // Compare again with the listed group first, so the suggestion, its note and
                            // the preview all describe the group that can actually be selected.
                            groups = groups
                                .OrderBy(g => string.Equals(g.Info.Id, candidate.Id, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                                .ToList();
                            result = ShowComparer.Compare(show, episodes, tmdbShow, groups, currentGroup);
                            plexCheck = check;
                            break;
                        }
                    }
                }

                // The suggestion's percentage says how much it would keep; comparing against the group
                // itself shows exactly what would still change, which matters when it is below 100%.
                if (result.MatchingGroup is { } suggested && groups.Count > 0)
                {
                    var suggestedGroup = groups.FirstOrDefault(g =>
                        string.Equals(g.Info.Id, suggested.Id, StringComparison.OrdinalIgnoreCase));
                    if (suggestedGroup is not null)
                        result.SuggestedOrder = ShowComparer.Compare(show, episodes, tmdbShow, currentGroup: suggestedGroup);
                }
            }

            // Plex is the only server where the suggestion can be selected directly, so ask it whether
            // this group is actually offered for the show. Failures leave it unknown, never "unavailable".
            if (result.MatchingGroup is { } availableGroup && plexAvailability is not null)
                result.PlexOrdering = plexCheck ?? await plexAvailability.CheckEpisodeOrderingAsync(show, availableGroup, ct);

            if (currentGroup is not null)
                result.Notes.Insert(0, $"Changes are measured against your current TMDB episode group " +
                                       $"\"{GroupName(currentGroup.Info)}\".");
            else if (currentGroupId is not null)
                result.Notes.Insert(0, "Couldn't load this show's current TMDB episode group, so changes are " +
                                       "measured against TMDB's default order.");

            if (show.OrderingKind == OrderingKind.Tmdb && show.OrderingGroupId is null)
                result.Notes.Insert(0, "This show already follows TMDB order; it was compared because you asked for all shows.");
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ShowResult { Show = show, Status = ShowStatus.Error, Summary = ex.Message };
        }
    }

    private static string GroupName(TmdbEpisodeGroupInfo g) =>
        !string.IsNullOrWhiteSpace(g.Name) ? g.Name
        : g.TypeName == "Other" ? "episode group"
        : $"{g.TypeName} order";

    private static bool NeedsLinks(ShowResult r, IReadOnlyList<EpisodeInfo> episodes) =>
        episodes.Any(e => e.TvdbEpisodeId != null) &&
        r.Episodes.Any(e => e.Match is null || e.MatchMethod is "Air date only" or "Number (placeholder title)" ||
                            (e.IsChanged && e.MatchMethod != "TMDB link"));

    private async Task<int?> ResolveTmdbIdAsync(ShowInfo show, CancellationToken ct)
    {
        if (show.TmdbId is { } id) return id;
        if (show.TvdbId is { } tvdb && await _tmdb.FindShowByTvdbIdAsync(tvdb, ct) is { } viaTvdb) return viaTvdb;
        if (!string.IsNullOrEmpty(show.ImdbId) && await _tmdb.FindShowByImdbIdAsync(show.ImdbId, ct) is { } viaImdb) return viaImdb;
        return null;
    }
}
