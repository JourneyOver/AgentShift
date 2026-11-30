// AgentShift - compare TV episode order between TVDB and TMDB
// Copyright (C) 2026 stark23x
// SPDX-License-Identifier: GPL-3.0-or-later

using AgentShift.Core.Models;
using AgentShift.Core.Tmdb;

namespace AgentShift.Core.Servers;

/// <summary>Whether a suggested TMDB episode group can actually be selected in Plex.</summary>
public enum PlexOrderingAvailability
{
    /// <summary>The check could not be completed: no Plex metadata id, an error, or an unreadable reply.</summary>
    Unknown,

    /// <summary>The server's own show preferences list the group, so it can be selected now.</summary>
    Available,

    /// <summary>Plex's metadata service knows the group, but this server's show menu does not list it yet.</summary>
    KnownButNotAvailable,

    /// <summary>Plex's metadata service does not list the group for this show.</summary>
    NotKnown,
}

public sealed record PlexOrderingCheck(PlexOrderingAvailability Availability, string Detail)
{
    public static PlexOrderingCheck Unknown(string detail) => new(PlexOrderingAvailability.Unknown, detail);
}

/// <summary>
/// A server that can say whether a TMDB episode group is offered for one of its shows. Plex implements it;
/// the other connectors do not, because their episode-order model is different.
/// </summary>
public interface IPlexOrderingAvailability
{
    Task<PlexOrderingCheck> CheckEpisodeOrderingAsync(ShowInfo show, TmdbEpisodeGroupInfo group, CancellationToken ct = default);
}
