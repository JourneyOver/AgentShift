// AgentShift - compare TV episode order between TVDB and TMDB
// Copyright (C) 2026 stark23x
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentShift.Core.Models;
using AgentShift.Core.Settings;
using AgentShift.Core.Tmdb;

namespace AgentShift.Core.Servers;

/// <summary>Reads TV libraries from Plex Media Server over its HTTP API.</summary>
public sealed partial class PlexConnector : IMediaServerConnector, IPlexOrderingAvailability
{
    private const string Label = "the Plex server";
    private const string CloudLabel = "Plex's metadata service";
    private static readonly Uri CloudBase = new("https://metadata.provider.plex.tv/");

    private readonly HttpClient _http;
    private readonly HttpClient _cloud;
    private readonly SemaphoreSlim _cloudGate = new(2, 2);
    private volatile bool _cloudUnavailable;
    private string? _cloudError;

    public ServerType Type => ServerType.Plex;

    public PlexConnector(ServerProfile profile, string token, string clientId, HttpMessageHandler? testHandler = null)
    {
        _http = HttpFactory.Create(profile.BuildBaseUri(), profile.AllowInvalidCertificate, null, testHandler);
        _cloud = HttpFactory.Create(CloudBase, false, TimeSpan.FromSeconds(10), testHandler);
        AddPlexHeaders(_http, token, clientId);
        AddPlexHeaders(_cloud, token, clientId);
    }

    private static void AddPlexHeaders(HttpClient http, string token, string clientId)
    {
        http.DefaultRequestHeaders.Add("X-Plex-Token", token);
        http.DefaultRequestHeaders.Add("X-Plex-Client-Identifier", clientId);
        http.DefaultRequestHeaders.Add("X-Plex-Product", AppInfo.Name);
        http.DefaultRequestHeaders.Add("X-Plex-Version", AppInfo.Version);
    }

    public async Task<ServerIdentity> TestAsync(CancellationToken ct = default)
    {
        using var doc = await Get("", ct);
        var mc = Container(doc);
        return new ServerIdentity(mc.Str("friendlyName") ?? "Plex Media Server", mc.Str("version") ?? "");
    }

    public async Task<IReadOnlyList<MediaLibrary>> GetTvLibrariesAsync(CancellationToken ct = default)
    {
        using var doc = await Get("library/sections", ct);
        var list = new List<MediaLibrary>();
        foreach (var d in Container(doc).Arr("Directory"))
        {
            if (d.Str("type") != "show") continue;
            var key = d.Str("key")!;
            var agent = d.Str("agent") ?? "";
            var (kind, label) = (OrderingKind.Unknown, (string?)null);

            if (IsLegacyTvdb(agent)) (kind, label) = (OrderingKind.Tvdb, "TheTVDB (legacy agent)");
            else if (IsLegacyTmdb(agent)) (kind, label) = (OrderingKind.Tmdb, "The Movie Database (legacy agent)");
            else if (agent == "tv.plex.agents.series")
            {
                var value = await TryGetLibraryOrdering(key, ct);
                (kind, label, _) = DescribeOrdering(value, OrderingKind.Tmdb, "The Movie Database (Aired)");
            }
            else (kind, label) = (OrderingKind.Other, AgentName(agent));

            list.Add(new MediaLibrary(key, d.Str("title") ?? key, AgentName(agent), kind, label));
        }
        return list;
    }

    public async Task<IReadOnlyList<ShowInfo>> GetShowsAsync(MediaLibrary library, CancellationToken ct = default)
    {
        using var doc = await Get($"library/sections/{library.Id}/all?type=2&includeGuids=1", ct);
        var shows = new List<ShowInfo>();
        foreach (var m in Container(doc).Arr("Metadata"))
        {
            var guid = m.Str("guid") ?? "";
            int? tmdb = null, tvdb = null;
            string? imdb = null;
            foreach (var g in m.Arr("Guid"))
                ReadGuid(g.Str("id"), ref tmdb, ref tvdb, ref imdb);
            ReadLegacyGuid(guid, ref tmdb, ref tvdb);

            var show = new ShowInfo
            {
                Id = m.Str("ratingKey")!,
                Title = m.Str("title") ?? "(untitled)",
                Year = m.Int("year"),
                LibraryId = library.Id,
                LibraryName = library.Name,
                TmdbId = tmdb,
                TvdbId = tvdb,
                ImdbId = imdb,
                OrderingKind = library.DefaultOrderingKind,
                OrderingLabel = library.DefaultOrderingLabel ?? "Library default",
            };

            // The show's Plex metadata id is needed for the cloud ordering check.
            var plexGuid = m.Str("guid");
            if (plexGuid is null || !plexGuid.StartsWith("plex://show/", StringComparison.Ordinal))
                plexGuid = m.Arr("Guid").Select(g => g.Str("id"))
                    .FirstOrDefault(id => id?.StartsWith("plex://show/", StringComparison.Ordinal) == true);
            if (plexGuid?.StartsWith("plex://show/", StringComparison.Ordinal) == true)
                show.PlexGuid = plexGuid;

            // A show-level "showOrdering" attribute (present in the list when set) overrides the library default.
            var own = m.Str("showOrdering");
            if (!string.IsNullOrEmpty(own))
            {
                var (kind, label, groupId) = DescribeOrdering(own, library.DefaultOrderingKind, show.OrderingLabel);
                show.OrderingKind = kind;
                show.OrderingLabel = label;
                show.OrderingGroupId = groupId;
            }
            shows.Add(show);
        }

        return shows;
    }

    public async Task<IReadOnlyList<EpisodeInfo>> GetEpisodesAsync(ShowInfo show, CancellationToken ct = default)
    {
        using var doc = await Get($"library/metadata/{show.Id}/allLeaves?includeGuids=1", ct);
        var eps = new List<EpisodeInfo>();
        var fileCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var raw = new List<(JsonElement M, string? File)>();

        foreach (var m in Container(doc).Arr("Metadata"))
        {
            string? file = null;
            foreach (var media in m.Arr("Media"))
            {
                foreach (var part in media.Arr("Part")) { file = part.Str("file"); break; }
                if (file != null) break;
            }
            if (file != null) fileCounts[file] = fileCounts.GetValueOrDefault(file) + 1;
            raw.Add((m, file));
        }

        foreach (var (m, file) in raw)
        {
            int? tmdb = null, tvdb = null;
            string? imdb = null;
            foreach (var g in m.Arr("Guid")) ReadGuid(g.Str("id"), ref tmdb, ref tvdb, ref imdb);

            var season = m.Int("parentIndex");
            var number = m.Int("index");
            if (season is null || number is null) continue; // unnumbered items (date-based or broken) can't be compared

            eps.Add(new EpisodeInfo
            {
                Id = m.Str("ratingKey")!,
                Season = season.Value,
                Episode = number.Value,
                Title = m.Str("title") ?? "",
                AirDate = m.Date("originallyAvailableAt"),
                TmdbEpisodeId = tmdb,
                TvdbEpisodeId = tvdb,
                FilePath = file,
                IsPartOfMultiEpisodeFile = file != null && fileCounts[file] > 1,
            });
        }
        return eps.OrderBy(e => e.Season).ThenBy(e => e.Episode).ToList();
    }

    // ---- helpers -------------------------------------------------------------------------

    private async Task<string?> TryGetLibraryOrdering(string sectionKey, CancellationToken ct)
    {
        try
        {
            using var doc = await Get($"library/sections/{sectionKey}/prefs", ct);
            foreach (var s in Container(doc).Arr("Setting"))
                if (s.Str("id") == "showOrdering") return s.Str("value") is { Length: > 0 } v ? v : s.Str("default");
        }
        catch (ServerException) { /* older servers: fall back to the agent default */ }
        return null;
    }

    /// <summary>
    /// Turns Plex's showOrdering value into a kind and label. Empty means "library default". A TMDB episode
    /// group returns its id too, so the scanner can look the group up and use its real name.
    /// </summary>
    internal static (OrderingKind Kind, string Label, string? GroupId) DescribeOrdering(string? value,
        OrderingKind fallbackKind, string fallbackLabel)
    {
        if (string.IsNullOrWhiteSpace(value)) return (fallbackKind, fallbackLabel, null);
        if (TryGetEpisodeGroupId(value, out var groupId))
            return (OrderingKind.Tmdb, "The Movie Database (episode group)", groupId);

        var (kind, label) = value switch
        {
            "tmdbAiring" => (OrderingKind.Tmdb, "The Movie Database (Aired)"),
            "aired" or "tvdbAiring" => (OrderingKind.Tvdb, "TheTVDB (Aired)"),
            "tvdbDvd" => (OrderingKind.Tvdb, "TheTVDB (DVD)"),
            "tvdbAbsolute" => (OrderingKind.Tvdb, "TheTVDB (Absolute)"),
            "dvd" => (OrderingKind.Tvdb, "TheTVDB (DVD)"),
            "absolute" => (OrderingKind.Tvdb, "TheTVDB (Absolute)"),
            _ when value.StartsWith("tvdb", StringComparison.OrdinalIgnoreCase) => (OrderingKind.Tvdb, "TheTVDB (" + Pretty(value[4..]) + ")"),
            _ when value.StartsWith("tmdb", StringComparison.OrdinalIgnoreCase) => (OrderingKind.Tmdb, "The Movie Database (" + Pretty(value[4..]) + ")"),
            _ => (OrderingKind.Unknown, value),
        };
        return (kind, label, null);
    }

    /// <summary>
    /// Plex writes an alternate TMDB order as "tmdbGroup-&lt;group id&gt;"; some builds use the bare id.
    /// A TMDB episode group id is a 24-character hex string (a Mongo object id).
    /// </summary>
    internal static bool TryGetEpisodeGroupId(string? value, out string groupId)
    {
        groupId = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        var v = value.Trim();

        if (v.StartsWith("tmdb", StringComparison.OrdinalIgnoreCase))
        {
            var rest = v[4..];
            if (rest.StartsWith("group", StringComparison.OrdinalIgnoreCase))
            {
                var id = rest[5..].TrimStart(' ', '-', '_', ':');
                if (id.Length > 0)
                {
                    groupId = id;
                    return true;
                }
            }
        }

        // A bare group id, which Plex-compatible providers may use directly as the order's id.
        if (v.Length is >= 16 and <= 32 && v.All(char.IsAsciiHexDigit))
        {
            groupId = v;
            return true;
        }
        return false;
    }

    private static string Pretty(string s) => s.Length == 0 ? "Default" : char.ToUpperInvariant(s[0]) + s[1..];

    internal static void ReadGuid(string? id, ref int? tmdb, ref int? tvdb, ref string? imdb)
    {
        if (string.IsNullOrEmpty(id)) return;
        if (id.StartsWith("tmdb://", StringComparison.Ordinal)) tmdb ??= Json.ParseInt(id[7..]);
        else if (id.StartsWith("tvdb://", StringComparison.Ordinal)) tvdb ??= Json.ParseInt(id[7..]);
        else if (id.StartsWith("imdb://", StringComparison.Ordinal)) imdb ??= id[7..];
    }

    internal static void ReadLegacyGuid(string guid, ref int? tmdb, ref int? tvdb)
    {
        var m = LegacyGuid().Match(guid);
        if (!m.Success) return;
        var id = Json.ParseInt(m.Groups["id"].Value);
        switch (m.Groups["agent"].Value)
        {
            case "thetvdb": tvdb ??= id; break;
            case "themoviedb": tmdb ??= id; break;
            case "hama" when m.Groups["src"].Value == "tvdb": tvdb ??= id; break;
        }
    }

    [GeneratedRegex(@"^com\.plexapp\.agents\.(?<agent>thetvdb|themoviedb|hama)://(?:(?<src>[a-z]+)\d*-)?(?<id>\d+)")]
    private static partial Regex LegacyGuid();

    private static bool IsLegacyTvdb(string agent) => agent == "com.plexapp.agents.thetvdb";
    private static bool IsLegacyTmdb(string agent) => agent == "com.plexapp.agents.themoviedb";

    private static string AgentName(string agent) => agent switch
    {
        "tv.plex.agents.series" => "Plex Series",
        "com.plexapp.agents.thetvdb" => "TheTVDB (legacy)",
        "com.plexapp.agents.themoviedb" => "The Movie Database (legacy)",
        "com.plexapp.agents.hama" => "HAMA",
        "tv.plex.agents.none" => "Personal Media",
        "" => "Unknown",
        _ => agent,
    };

    /// <summary>
    /// Checks whether Plex offers a suggested TMDB episode group for this show: first the server's own
    /// Episode ordering menu, then Plex's metadata service. Read-only on both sides.
    /// </summary>
    public async Task<PlexOrderingCheck> CheckEpisodeOrderingAsync(ShowInfo show, TmdbEpisodeGroupInfo group,
        CancellationToken ct = default)
    {
        var local = await TryGetLocalOrderingOptionsAsync(show, ct);
        if (local is not null && MatchesOrdering(local.Current, group.Id))
            return new PlexOrderingCheck(PlexOrderingAvailability.Available,
                $"This server already uses \"{group.Name}\" for {show.DisplayTitle}.");
        if (local is not null && local.Options.Any(o => MatchesOrdering(o.Value, group.Id)))
            return new PlexOrderingCheck(PlexOrderingAvailability.Available,
                $"This server lists \"{group.Name}\" in the show's Episode ordering menu.");

        var cloudId = CloudRatingKey(show);
        if (cloudId is null)
            return PlexOrderingCheck.Unknown(
                "This show has no Plex metadata id, so Plex's cloud ordering list could not be checked.");

        if (_cloudUnavailable)
            return PlexOrderingCheck.Unknown(
                "Plex's metadata service could not be reached earlier in this scan: " + (_cloudError ?? "unknown error"));

        IReadOnlyList<CloudSeasonType>? cloud;
        try
        {
            cloud = await GetCloudSeasonTypesAsync(cloudId, ct);
        }
        catch (ServerException ex)
        {
            if (ex.StatusCode is null or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _cloudUnavailable = true;
                _cloudError = ex.Message;
            }
            return PlexOrderingCheck.Unknown("Couldn't check Plex's metadata service: " + ex.Message);
        }

        if (cloud is null)
            return PlexOrderingCheck.Unknown("Plex's metadata service did not return an ordering list for this show.");

        if (cloud.Any(s => MatchesOrdering(s.Id, group.Id)))
            return local is null
                ? PlexOrderingCheck.Unknown(
                    $"Plex's metadata service knows \"{group.Name}\", but this server's ordering menu could not be read.")
                : new PlexOrderingCheck(PlexOrderingAvailability.KnownButNotAvailable,
                    $"Plex's metadata service knows \"{group.Name}\" for {show.DisplayTitle}, but this server does not list " +
                    "it for the show yet. Refresh the show's metadata, and make sure the server version supports TMDB episode groups.");

        return local is null
            ? PlexOrderingCheck.Unknown(
                $"Plex's metadata service does not list \"{group.Name}\", and this server's ordering menu could not be read.")
            : new PlexOrderingCheck(PlexOrderingAvailability.NotKnown,
                $"Plex's metadata service does not list \"{group.Name}\" for {show.DisplayTitle}. The group exists on TMDB, " +
                "but Plex has not picked it up.");
    }

    private async Task<LocalOrderingOptions?> TryGetLocalOrderingOptionsAsync(ShowInfo show, CancellationToken ct)
    {
        try
        {
            using var doc = await Get($"library/metadata/{show.Id}?includePreferences=1", ct);
            var metadata = Container(doc).Arr("Metadata").FirstOrDefault();
            if (metadata.ValueKind != JsonValueKind.Object) return null;

            var settings = metadata.Prop("Preferences") is { ValueKind: JsonValueKind.Object } prefs
                ? prefs.Arr("Setting").ToList()
                : metadata.Arr("Setting").ToList();
            var setting = settings.FirstOrDefault(s =>
                string.Equals(s.Str("id"), "showOrdering", StringComparison.OrdinalIgnoreCase));
            if (setting.ValueKind != JsonValueKind.Object) return null;

            return new LocalOrderingOptions(
                setting.Str("value") ?? "",
                ParseEnumValues(setting.Str("enumValues")));
        }
        catch (ServerException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<CloudSeasonType>?> GetCloudSeasonTypesAsync(string cloudId, CancellationToken ct)
    {
        using var doc = await GetCloudJsonAsync($"library/metadata/{Uri.EscapeDataString(cloudId)}", ct);
        var metadata = CloudContainer(doc).Arr("Metadata").FirstOrDefault();
        if (metadata.ValueKind != JsonValueKind.Object) return null;

        return metadata.Arr("SeasonType")
            .Select(s => new CloudSeasonType(s.Str("id") ?? "", s.Str("title") ?? s.Str("tag") ?? "", s.Str("source") ?? ""))
            .Where(s => s.Id.Length > 0)
            .ToList();
    }

    private async Task<JsonDocument> GetCloudJsonAsync(string url, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await _cloudGate.WaitAsync(ct);
            try
            {
                return await HttpFactory.GetJsonAsync(_cloud, url, CloudLabel, ct);
            }
            catch (ServerException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests && attempt < 3)
            {
                // Plex's cloud provider rate limits; back off and try again.
            }
            finally
            {
                _cloudGate.Release();
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt)), ct);
        }
    }

    private static IReadOnlyList<OrderingOption> ParseEnumValues(string? values)
    {
        var list = new List<OrderingOption>();
        if (string.IsNullOrWhiteSpace(values)) return list;

        foreach (var part in values.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = part.IndexOf(':');
            var value = colon < 0 ? part : part[..colon];
            var label = colon < 0 ? part : part[(colon + 1)..];
            if (!string.IsNullOrWhiteSpace(value))
                list.Add(new OrderingOption(value.Trim(), label.Trim()));
        }
        return list;
    }

    private static bool MatchesOrdering(string? value, string groupId)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (string.Equals(value, groupId, StringComparison.OrdinalIgnoreCase)) return true;
        return TryGetEpisodeGroupId(value, out var id) &&
               string.Equals(id, groupId, StringComparison.OrdinalIgnoreCase);
    }

    private static string? CloudRatingKey(ShowInfo show)
    {
        const string prefix = "plex://show/";
        if (show.PlexGuid is not { } guid || !guid.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var id = guid[prefix.Length..].Trim('/');
        return id.Length == 0 ? null : id;
    }

    private sealed record LocalOrderingOptions(string Current, IReadOnlyList<OrderingOption> Options);
    private sealed record OrderingOption(string Value, string Label);
    private sealed record CloudSeasonType(string Id, string Title, string Source);

    private Task<JsonDocument> Get(string url, CancellationToken ct) => HttpFactory.GetJsonAsync(_http, url, Label, ct);

    private static JsonElement Container(JsonDocument doc) =>
        doc.RootElement.Prop("MediaContainer") ?? throw new ServerException("The Plex server sent an unexpected reply.");

    private static JsonElement CloudContainer(JsonDocument doc) =>
        doc.RootElement.Prop("MediaContainer") ?? throw new ServerException("Plex's metadata service sent an unexpected reply.");

    public void Dispose()
    {
        _cloud.Dispose();
        _http.Dispose();
        _cloudGate.Dispose();
    }
}
