// AgentShift - compare TV episode order between TVDB and TMDB
// Copyright (C) 2026 stark23x
// SPDX-License-Identifier: GPL-3.0-or-later

using AgentShift.Core.Models;
using AgentShift.Core.Servers;
using AgentShift.Core.Tmdb;

namespace AgentShift.Core.Comparison;

public enum EpisodeChange
{
    None,
    TitleOnly,
    Renumbered,
    MovedToSpecials,
    MovedFromSpecials,
    MergedOnTmdb,
    SplitOnTmdb,
    NotOnTmdb,
    Uncertain,
}

public enum ShowStatus
{
    NoChanges,
    TitlesOnly,
    Changes,
    NeedsReview,
    AlreadyTmdb,
    NotOnTmdb,
    Error,
}

public sealed class EpisodeResult
{
    public required EpisodeInfo Current { get; init; }

    /// <summary>The TMDB episode that has the same season and episode number as the file today.</summary>
    public TmdbEpisode? SlotEpisode { get; init; }

    /// <summary>The TMDB episode this file actually is.</summary>
    public TmdbEpisode? Match { get; set; }

    /// <summary>For splits: the other TMDB episodes this file also contains.</summary>
    public List<TmdbEpisode> ExtraMatches { get; } = new();

    public string MatchMethod { get; set; } = "";
    public double MatchScore { get; set; }
    public EpisodeChange Change { get; set; }
    public string Note { get; set; } = "";

    /// <summary>
    /// Where the matched TMDB episodes sit in the order being compared against, when that order is an
    /// episode group. Null means TMDB's default order.
    /// </summary>
    public IReadOnlyDictionary<int, (int Season, int Episode)>? OrderPositions { get; init; }

    // Display helpers (used by the grid and the CSV export).
    public string CurrentCode => Current.Code;
    public string CurrentTitle => Current.Title;
    public string SlotTitle => SlotEpisode?.Name ?? "(no episode at this number)";
    public string NewCode => Match is null
        ? "—"
        : string.Join(" + ", new[] { Match }.Concat(ExtraMatches).Select(e => CodeOf(e)));
    public string NewTitle => Match is null
        ? ""
        : ExtraMatches.Count == 0 ? Match.Name : string.Join(" / ", new[] { Match }.Concat(ExtraMatches).Select(e => e.Name));
    public string ChangeText => Describe(Change);
    public bool IsChanged => Change is not (EpisodeChange.None or EpisodeChange.TitleOnly);
    public string FileName => Current.FilePath is { } p ? Path.GetFileName(p.Replace('\\', '/')) : "";

    private string CodeOf(TmdbEpisode e)
    {
        var (season, episode) = OrderPositions is not null && OrderPositions.TryGetValue(e.Id, out var p)
            ? p
            : (e.Season, e.Episode);
        return FormatCode(season, episode);
    }

    public static string FormatCode(int season, int episode) => $"S{season:00}E{episode:00}";

    public static string Describe(EpisodeChange c) => c switch
    {
        EpisodeChange.None => "No change",
        EpisodeChange.TitleOnly => "Title differs",
        EpisodeChange.Renumbered => "Different number",
        EpisodeChange.MovedToSpecials => "Becomes a special",
        EpisodeChange.MovedFromSpecials => "Special becomes regular",
        EpisodeChange.MergedOnTmdb => "Combined on TMDB",
        EpisodeChange.SplitOnTmdb => "Split on TMDB",
        EpisodeChange.NotOnTmdb => "Not on TMDB",
        EpisodeChange.Uncertain => "Check by hand",
        _ => c.ToString(),
    };
}

public sealed class ShowResult
{
    public required ShowInfo Show { get; init; }
    public ShowStatus Status { get; set; }
    public int? TmdbId { get; set; }
    public string? TmdbName { get; set; }
    public List<EpisodeResult> Episodes { get; } = new();
    public List<string> Notes { get; } = new();
    public string Summary { get; set; } = "";

    /// <summary>A TMDB episode group that would keep the current numbering, if one exists.</summary>
    public TmdbEpisodeGroupInfo? MatchingGroup { get; set; }
    public double MatchingGroupScore { get; set; }

    /// <summary>
    /// Every group that keeps the current numbering exactly. More than one can tie when their layouts
    /// coincide, which lets the caller prefer a group the server actually offers.
    /// </summary>
    public List<TmdbEpisodeGroupInfo> FullyMatchingGroups { get; } = new();

    /// <summary>
    /// True when no existing group keeps the numbering, but a new one could: every file is its own TMDB
    /// episode and any numbering holes can be filled from episodes TMDB has.
    /// </summary>
    public bool CustomGroupPossible { get; set; }

    public int EpisodeCount => Episodes.Count;
    public int ChangedCount => Episodes.Count(e => e.IsChanged);
    public int TitleOnlyCount => Episodes.Count(e => e.Change == EpisodeChange.TitleOnly);

    // Display helpers.
    public string Title => Show.DisplayTitle;
    public string Library => Show.LibraryName;
    public string Ordering => Show.OrderingLabel;
    public string StatusText => Status switch
    {
        ShowStatus.NoChanges => "No changes",
        ShowStatus.TitlesOnly => "Titles only",
        ShowStatus.Changes => "Changes",
        ShowStatus.NeedsReview => "Check by hand",
        ShowStatus.AlreadyTmdb => "Already on TMDB",
        ShowStatus.NotOnTmdb => "Not found on TMDB",
        ShowStatus.Error => "Error",
        _ => Status.ToString(),
    };

    /// <summary>0 = fine, 1 = minor, 2 = review, 3 = changes / problems.</summary>
    public int Severity => Status switch
    {
        ShowStatus.NoChanges or ShowStatus.AlreadyTmdb => 0,
        ShowStatus.TitlesOnly => 1,
        ShowStatus.NeedsReview => 2,
        _ => 3,
    };

    public string Suggestion => MatchingGroup is not null
        ? $"TMDB episode group \"{MatchingGroup.Name}\" keeps {MatchingGroupScore:P0} of your numbering"
        : CustomGroupPossible
            ? "No existing TMDB episode group matches, but a new one could"
            : "";

    /// <summary>
    /// The episode group to switch to, or empty when there is nothing better. When none exists but one
    /// could be made, says so rather than naming a group.
    /// </summary>
    public string SuggestedGroup => MatchingGroup?.Name ??
                                    (CustomGroupPossible ? "Could create a new group" : "");

    /// <summary>
    /// The same comparison measured with <see cref="MatchingGroup"/> as the baseline, so the app can show
    /// what would remain if the suggested group were chosen. Null when no group is suggested.
    /// </summary>
    public ShowResult? SuggestedOrder { get; set; }

    /// <summary>What the normal comparison is measured against, for the order toggle's label.</summary>
    public string CurrentOrderLabel => Show.OrderingGroupId is null
        ? "default TMDB order"
        : $"current order \"{Show.OrderingLabel}\"";

    public bool HasSuggestedOrder => SuggestedOrder is not null;

    /// <summary>Whether Plex can select the suggested group, with the reason when it cannot.</summary>
    public PlexOrderingCheck? PlexOrdering { get; set; }

    public bool HasPlexOrdering => PlexOrdering is not null;

    public string PlexOrderingText => PlexOrdering?.Availability switch
    {
        PlexOrderingAvailability.Available => $"Available in Plex now: \"{MatchingGroup?.Name}\"",
        PlexOrderingAvailability.KnownButNotAvailable =>
            $"Plex knows \"{MatchingGroup?.Name}\", but this server does not list it yet",
        PlexOrderingAvailability.NotKnown => $"Plex does not list \"{MatchingGroup?.Name}\"",
        PlexOrderingAvailability.Unknown => "Plex availability could not be checked",
        _ => "",
    };

    public string PlexOrderingShort => PlexOrdering?.Availability switch
    {
        PlexOrderingAvailability.Available => "Available now",
        PlexOrderingAvailability.KnownButNotAvailable => "Known, not listed",
        PlexOrderingAvailability.NotKnown => "Not listed",
        PlexOrderingAvailability.Unknown => "Unknown",
        _ => "",
    };

    public string PlexOrderingDetail => PlexOrdering?.Detail ?? "";

    public string NotesText => string.Join(Environment.NewLine, Notes);
    public string TmdbUrl => TmdbId is { } id ? $"https://www.themoviedb.org/tv/{id}" : "";
}
