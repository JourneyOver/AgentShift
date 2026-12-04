// AgentShift - compare TV episode order between TVDB and TMDB
// Copyright (C) 2026 stark23x
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using System.Text;
using AgentShift.Core.Models;
using AgentShift.Core.Scanning;
using AgentShift.Core.Comparison;
using AgentShift.Core.Servers;
using AgentShift.Core.Settings;
using AgentShift.Core.Tmdb;
using Xunit;

namespace AgentShift.Core.Tests;

/// <summary>Answers requests from a table of path prefix → JSON, and records what was asked.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly List<(string Prefix, string Json)> _routes = new();
    public List<HttpRequestMessage> Requests { get; } = new();

    public FakeHandler On(string pathAndQueryPrefix, string json)
    {
        _routes.Add((pathAndQueryPrefix, json));
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        var pq = request.RequestUri!.PathAndQuery;
        foreach (var (prefix, json) in _routes.OrderByDescending(r => r.Prefix.Length))
            if (pq.StartsWith(prefix, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
    }
}

public class ConnectorTests
{
    private static readonly ServerProfile PlexProfile = new() { Type = ServerType.Plex, Host = "192.168.1.201", Port = 32400 };

    private const string PlexSections = """
        {"MediaContainer":{"Directory":[
          {"key":"2","type":"show","title":"TV Shows","agent":"tv.plex.agents.series"},
          {"key":"3","type":"movie","title":"Movies","agent":"tv.plex.agents.movie"},
          {"key":"4","type":"show","title":"Old TV","agent":"com.plexapp.agents.thetvdb"}]}}
        """;

    [Fact]
    public async Task Plex_lists_tv_libraries_with_their_ordering()
    {
        var h = new FakeHandler()
            .On("/library/sections/2/prefs", """{"MediaContainer":{"Setting":[{"id":"showOrdering","value":"aired","default":"tmdbAiring"}]}}""")
            .On("/library/sections", PlexSections);
        using var plex = new PlexConnector(PlexProfile, "tok", "cid", h);

        var libs = await plex.GetTvLibrariesAsync();

        Assert.Equal(2, libs.Count);
        Assert.Equal(OrderingKind.Tvdb, libs[0].DefaultOrderingKind);
        Assert.Equal("TheTVDB (Aired)", libs[0].DefaultOrderingLabel);
        Assert.Equal(OrderingKind.Tvdb, libs[1].DefaultOrderingKind);
        Assert.Contains(h.Requests, r => r.Headers.GetValues("X-Plex-Token").Single() == "tok");
    }

    [Fact]
    public async Task Plex_reads_shows_show_ordering_and_episodes()
    {
        var h = new FakeHandler()
            .On("/library/sections/2/all", """
                {"MediaContainer":{"Metadata":[
                  {"ratingKey":"100","title":"Lost","year":2004,"guid":"plex://show/abc","showOrdering":"tvdbDvd",
                   "Guid":[{"id":"imdb://tt0411008"},{"id":"tmdb://4607"},{"id":"tvdb://73739"}]}]}}
                """)
            .On("/library/metadata/100/allLeaves", """
                {"MediaContainer":{"Metadata":[
                  {"ratingKey":"201","parentIndex":1,"index":1,"title":"Pilot (1)","originallyAvailableAt":"2004-09-22",
                   "Guid":[{"id":"tmdb://330678"},{"id":"tvdb://127131"}],
                   "Media":[{"Part":[{"file":"/tv/Lost/S01E01-E02.mkv"}]}]},
                  {"ratingKey":"202","parentIndex":1,"index":2,"title":"Pilot (2)","originallyAvailableAt":"2004-09-22",
                   "Media":[{"Part":[{"file":"/tv/Lost/S01E01-E02.mkv"}]}]},
                  {"ratingKey":"203","parentIndex":null,"index":5,"title":"No season"}]}}
                """);
        using var plex = new PlexConnector(PlexProfile, "tok", "cid", h);
        var lib = new MediaLibrary("2", "TV Shows", "Plex Series", OrderingKind.Tmdb, "The Movie Database (Aired)");

        var shows = await plex.GetShowsAsync(lib);
        var show = Assert.Single(shows);
        Assert.Equal(4607, show.TmdbId);
        Assert.Equal(73739, show.TvdbId);
        Assert.Equal("plex://show/abc", show.PlexGuid);
        Assert.Equal(OrderingKind.Tvdb, show.OrderingKind);
        Assert.Equal("TheTVDB (DVD)", show.OrderingLabel);

        var eps = await plex.GetEpisodesAsync(show);
        Assert.Equal(2, eps.Count);
        Assert.Equal(330678, eps[0].TmdbEpisodeId);
        Assert.Equal(new DateOnly(2004, 9, 22), eps[0].AirDate);
        Assert.True(eps[0].IsPartOfMultiEpisodeFile);
    }

    [Fact]
    public async Task Plex_reads_a_tmdb_episode_group_ordering()
    {
        var h = new FakeHandler()
            .On("/library/sections/2/all", """
                {"MediaContainer":{"Metadata":[
                  {"ratingKey":"100","title":"Lost","year":2004,"showOrdering":"tmdbGroup-6685b6f6feec89abe",
                   "Guid":[{"id":"tmdb://4607"}]}]}}
                """);
        using var plex = new PlexConnector(PlexProfile, "tok", "cid", h);
        var lib = new MediaLibrary("2", "TV Shows", "Plex Series", OrderingKind.Tmdb, "The Movie Database (Aired)");

        var show = Assert.Single(await plex.GetShowsAsync(lib));

        Assert.Equal(OrderingKind.Tmdb, show.OrderingKind);
        Assert.Equal("6685b6f6feec89abe", show.OrderingGroupId);
        Assert.Equal("The Movie Database (episode group)", show.OrderingLabel);
    }

    [Fact]
    public async Task Scan_uses_the_shows_current_episode_group_and_names_it()
    {
        var plex = new FakeHandler()
            .On("/library/sections/2/all", """
                {"MediaContainer":{"Metadata":[
                  {"ratingKey":"100","title":"Reordered Show","year":2020,"showOrdering":"tmdbGroup-dvdGroup",
                   "Guid":[{"id":"tmdb://9000"}]}]}}
                """)
            .On("/library/metadata/100/allLeaves", """
                {"MediaContainer":{"Metadata":[
                  {"ratingKey":"1","parentIndex":1,"index":1,"title":"Departure","originallyAvailableAt":"2020-01-08"},
                  {"ratingKey":"2","parentIndex":1,"index":2,"title":"Arrival","originallyAvailableAt":"2020-01-01"}]}}
                """);
        var tmdb = new FakeHandler()
            .On("/3/tv/9000/season/1", """
                {"episodes":[
                  {"id":1,"season_number":1,"episode_number":1,"name":"Arrival","air_date":"2020-01-01"},
                  {"id":2,"season_number":1,"episode_number":2,"name":"Departure","air_date":"2020-01-08"}]}
                """)
            .On("/3/tv/episode_group/dvdGroup", """
                {"id":"dvdGroup","name":"DVD Order","type":3,"groups":[
                  {"id":"g1","name":"Season 1","order":1,"episodes":[{"id":2,"order":0},{"id":1,"order":1}]}]}
                """)
            .On("/3/tv/9000?", """
                {"id":9000,"name":"Reordered Show","first_air_date":"2020-01-01","seasons":[{"season_number":1}],
                 "episode_groups":{"results":[
                   {"id":"dvdGroup","name":"DVD Order","type":3,"episode_count":2,"group_count":1}]}}
                """);

        using var server = new PlexConnector(PlexProfile, "tok", "cid", plex);
        using var client = new TmdbClient("0123456789abcdef0123456789abcdef", "en-US", tmdb);
        var lib = new MediaLibrary("2", "TV Shows", "Plex Series", OrderingKind.Tmdb, "The Movie Database (Aired)");
        var show = Assert.Single(await server.GetShowsAsync(lib));

        var r = await new LibraryScanner(server, client, new ScanOptions()).ScanShowAsync(show, CancellationToken.None);

        Assert.Equal("The Movie Database (DVD Order)", show.OrderingLabel);
        Assert.Equal(ShowStatus.NoChanges, r.Status);
        Assert.Equal(0, r.ChangedCount);
        Assert.Contains(r.Notes, n => n.Contains("Changes are measured against your current TMDB episode group"));
        Assert.Contains(tmdb.Requests, q => q.RequestUri!.AbsolutePath.Contains("episode_group/dvdGroup"));
    }

    [Fact]
    public async Task Scan_checks_every_episode_group_even_past_the_first_dozen()
    {
        // Twelve groups that keep TMDB's default order, then the one that matches the library.
        var groupList = new StringBuilder();
        for (var i = 1; i <= 13; i++)
        {
            if (i > 1) groupList.Append(',');
            groupList.Append(i == 13
                ? """{"id":"g13","name":"Fitting Order","type":3,"episode_count":2,"group_count":1}"""
                : $$"""{"id":"g{{i}}","name":"Group {{i}}","type":3,"episode_count":2,"group_count":1}""");
        }

        var plex = new FakeHandler()
            .On("/library/metadata/100/allLeaves", """
                {"MediaContainer":{"Metadata":[
                  {"ratingKey":"1","parentIndex":1,"index":1,"title":"Beta"},
                  {"ratingKey":"2","parentIndex":1,"index":2,"title":"Alpha"}]}}
                """)
            .On("/library/metadata/100?includePreferences=1", """
                {"MediaContainer":{"Metadata":[{"ratingKey":"100","type":"show","Preferences":{"Setting":[
                  {"id":"showOrdering","value":"","enumValues":"tmdbGroup-g13:Fitting Order"}]}}]}}
                """);
        var tmdb = new FakeHandler()
            .On("/3/find/555", """{"tv_results":[{"id":9001}]}""")
            .On("/3/tv/9001/season/1", """
                {"episodes":[
                  {"id":1,"season_number":1,"episode_number":1,"name":"Alpha"},
                  {"id":2,"season_number":1,"episode_number":2,"name":"Beta"}]}
                """)
            .On("/3/tv/9001?", """
                {"id":9001,"name":"Many Groups","first_air_date":"2020-01-01","seasons":[{"season_number":1}],
                 "episode_groups":{"results":[GROUPS]}}
                """.Replace("GROUPS", groupList.ToString()));
        for (var i = 1; i <= 12; i++)
            tmdb.On($"/3/tv/episode_group/g{i}", """
                {"id":"g","name":"Group","type":3,"groups":[
                  {"id":"s1","name":"Season 1","order":1,"episodes":[{"id":1,"order":0},{"id":2,"order":1}]}]}
                """);
        tmdb.On("/3/tv/episode_group/g13", """
            {"id":"g13","name":"Fitting Order","type":3,"groups":[
              {"id":"s1","name":"Season 1","order":1,"episodes":[{"id":2,"order":0},{"id":1,"order":1}]}]}
            """);

        using var server = new PlexConnector(PlexProfile, "tok", "cid", plex);
        using var client = new TmdbClient("0123456789abcdef0123456789abcdef", "en-US", tmdb);
        var show = new ShowInfo
        {
            Id = "100", Title = "Many Groups", Year = 2020, LibraryId = "2", LibraryName = "TV Shows",
            TvdbId = 555, OrderingKind = OrderingKind.Tvdb, OrderingLabel = "TheTVDB (Aired)",
        };

        var r = await new LibraryScanner(server, client, new ScanOptions()).ScanShowAsync(show, CancellationToken.None);

        Assert.Equal(ShowStatus.Changes, r.Status);
        Assert.NotNull(r.MatchingGroup);
        Assert.Equal("g13", r.MatchingGroup!.Id);
        Assert.Equal("Fitting Order", r.MatchingGroup.Name);
        Assert.Equal(13, tmdb.Requests.Count(q => q.RequestUri!.AbsolutePath.Contains("/tv/episode_group/")));

        // The suggested group is also compared, so the app can show what would remain after switching.
        Assert.NotNull(r.SuggestedOrder);
        Assert.True(r.HasSuggestedOrder);
        Assert.Equal(ShowStatus.NoChanges, r.SuggestedOrder!.Status);
        Assert.Equal(0, r.SuggestedOrder.ChangedCount);

        // The scan also records whether Plex offers that group for the show.
        Assert.NotNull(r.PlexOrdering);
        Assert.Equal(PlexOrderingAvailability.Available, r.PlexOrdering!.Availability);
    }

    [Fact]
    public async Task Scan_prefers_a_fully_matching_group_that_plex_lists()
    {
        // Both groups restore the library order, but only the second is in the server's ordering menu.
        var plex = new FakeHandler()
            .On("/library/metadata/100/allLeaves", """
                {"MediaContainer":{"Metadata":[
                  {"ratingKey":"1","parentIndex":1,"index":1,"title":"Departure"},
                  {"ratingKey":"2","parentIndex":1,"index":2,"title":"Arrival"}]}}
                """)
            .On("/library/metadata/100?includePreferences=1", """
                {"MediaContainer":{"Metadata":[{"ratingKey":"100","type":"show","Preferences":{"Setting":[
                  {"id":"showOrdering","value":"","enumValues":" :Library default|tmdbGroup-listed:Listed Order"}]}}]}}
                """);
        var tmdb = new FakeHandler()
            .On("/3/find/555", """{"tv_results":[{"id":9010}]}""")
            .On("/3/tv/9010/season/1", """
                {"episodes":[
                  {"id":1,"season_number":1,"episode_number":1,"name":"Arrival"},
                  {"id":2,"season_number":1,"episode_number":2,"name":"Departure"}]}
                """)
            .On("/3/tv/9010?", """
                {"id":9010,"name":"Two Orders","first_air_date":"2020-01-01","seasons":[{"season_number":1}],
                 "episode_groups":{"results":[
                   {"id":"unlisted","name":"Unlisted Order","type":3,"episode_count":2,"group_count":1},
                   {"id":"listed","name":"Listed Order","type":3,"episode_count":2,"group_count":1}]}}
                """)
            .On("/3/tv/episode_group/unlisted", """
                {"id":"unlisted","name":"Unlisted Order","type":3,"groups":[
                  {"id":"s1","name":"Season 1","order":1,"episodes":[{"id":2,"order":0},{"id":1,"order":1}]}]}
                """)
            .On("/3/tv/episode_group/listed", """
                {"id":"listed","name":"Listed Order","type":3,"groups":[
                  {"id":"s1","name":"Season 1","order":1,"episodes":[{"id":2,"order":0},{"id":1,"order":1}]}]}
                """);

        using var server = new PlexConnector(PlexProfile, "tok", "cid", plex);
        using var client = new TmdbClient("0123456789abcdef0123456789abcdef", "en-US", tmdb);
        var show = new ShowInfo
        {
            Id = "100", Title = "Two Orders", Year = 2020, LibraryId = "2", LibraryName = "TV Shows",
            TvdbId = 555, OrderingKind = OrderingKind.Tvdb, OrderingLabel = "TheTVDB (Aired)",
        };

        var r = await new LibraryScanner(server, client, new ScanOptions()).ScanShowAsync(show, CancellationToken.None);

        Assert.Equal(ShowStatus.Changes, r.Status);
        Assert.Equal("listed", r.MatchingGroup!.Id);
        Assert.Equal("Listed Order", r.SuggestedGroup);
        Assert.Equal(PlexOrderingAvailability.Available, r.PlexOrdering!.Availability);
        Assert.NotNull(r.SuggestedOrder);
        Assert.Equal(0, r.SuggestedOrder!.ChangedCount);
        Assert.Contains(r.Notes, n => n.Contains("Listed Order"));
    }

    [Fact]
    public async Task Scan_previews_a_suggested_group_below_100_percent()
    {
        // Library order is E2, E1, E3..E10; TMDB's default is E1..E10.
        var names = new[] { "Arrival", "Departure", "The Long Night", "Homecoming", "Eclipse", "The Storm", "New World", "Falling Star", "Quiet Place", "Aftermath" };
        var leaves = string.Join(",", new[] { 2, 1, 3, 4, 5, 6, 7, 8, 9, 10 }
            .Select((n, i) => $$"""{"ratingKey":"{{n}}","parentIndex":1,"index":{{i + 1}},"title":"{{names[n - 1]}}"}"""));
        var plex = new FakeHandler()
            .On("/library/metadata/100/allLeaves", "{\"MediaContainer\":{\"Metadata\":[" + leaves + "]}}");

        var season = string.Join(",", Enumerable.Range(1, 10)
            .Select(i => $$"""{"id":{{i}},"season_number":1,"episode_number":{{i}},"name":"{{names[i - 1]}}"}"""));
        // The group fixes the swap but moves E10 to slot 11, so 9 of 10 episodes keep their number.
        var groupEpisodes = string.Join(",", new[] { 2, 1, 3, 4, 5, 6, 7, 8, 9 }
            .Select((id, i) => $$"""{"id":{{id}},"order":{{i}}}""")
            .Append("""{"id":10,"order":10}"""));
        var tmdb = new FakeHandler()
            .On("/3/find/555", """{"tv_results":[{"id":9003}]}""")
            .On("/3/tv/9003/season/1", $$"""{"episodes":[{{season}}]}""")
            .On("/3/tv/9003?", """
                {"id":9003,"name":"Near Group","first_air_date":"2020-01-01","seasons":[{"season_number":1}],
                 "episode_groups":{"results":[{"id":"near","name":"Near Order","type":3,"episode_count":10,"group_count":1}]}}
                """)
            .On("/3/tv/episode_group/near", $$"""
                {"id":"near","name":"Near Order","type":3,"groups":[
                  {"id":"s1","name":"Season 1","order":1,"episodes":[{{groupEpisodes}}]}]}
                """);

        using var server = new PlexConnector(PlexProfile, "tok", "cid", plex);
        using var client = new TmdbClient("0123456789abcdef0123456789abcdef", "en-US", tmdb);
        var show = new ShowInfo
        {
            Id = "100", Title = "Near Group", Year = 2020, LibraryId = "2", LibraryName = "TV Shows",
            TvdbId = 555, OrderingKind = OrderingKind.Tvdb, OrderingLabel = "TheTVDB (Aired)",
        };

        var r = await new LibraryScanner(server, client, new ScanOptions()).ScanShowAsync(show, CancellationToken.None);

        Assert.Equal(ShowStatus.Changes, r.Status);
        Assert.Equal("Near Order", r.SuggestedGroup);
        Assert.NotNull(r.SuggestedOrder);
        Assert.Equal(1, r.SuggestedOrder!.ChangedCount);
        var moved = Assert.Single(r.SuggestedOrder.Episodes, e => e.IsChanged);
        Assert.Equal("S01E11", moved.NewCode);
    }

    [Fact]
    public async Task Plex_ordering_check_uses_the_servers_own_ordering_menu()
    {
        var h = new FakeHandler()
            .On("/library/metadata/100?includePreferences=1", """
                {"MediaContainer":{"Metadata":[{"ratingKey":"100","type":"show","Preferences":{"Setting":[
                  {"id":"showOrdering","value":"","enumValues":" :Library default|tmdbAiring:The Movie Database (Aired)|tmdbGroup-abc:Fitting Order"}]}}]}}
                """);
        using var plex = new PlexConnector(PlexProfile, "tok", "cid", h);
        var show = new ShowInfo
        {
            Id = "100", Title = "X", LibraryId = "2", LibraryName = "TV",
            PlexGuid = "plex://show/cloud100",
        };
        var group = new TmdbEpisodeGroupInfo("abc", "Fitting Order", 3, 2, 1);

        var r = await plex.CheckEpisodeOrderingAsync(show, group);

        Assert.Equal(PlexOrderingAvailability.Available, r.Availability);
        Assert.Contains("Fitting Order", r.Detail);
        Assert.DoesNotContain(h.Requests, q => q.RequestUri!.Host == "metadata.provider.plex.tv");
    }

    [Fact]
    public async Task Plex_ordering_check_falls_back_to_the_metadata_service()
    {
        var h = new FakeHandler()
            .On("/library/metadata/100?includePreferences=1", """
                {"MediaContainer":{"Metadata":[{"ratingKey":"100","type":"show","Setting":[
                  {"id":"showOrdering","value":"tmdbAiring","enumValues":":Library default|tmdbAiring:The Movie Database (Aired)"}]}]}}
                """)
            .On("/library/metadata/cloud100", """
                {"MediaContainer":{"Metadata":[{"ratingKey":"cloud100","type":"show","SeasonType":[
                  {"id":"tmdbGroup-abc","source":"tmdb","tag":"DVD","title":"The Movie Database (Fitting Order)"}]}]}}
                """);
        using var plex = new PlexConnector(PlexProfile, "tok", "cid", h);
        var show = new ShowInfo
        {
            Id = "100", Title = "X", LibraryId = "2", LibraryName = "TV",
            PlexGuid = "plex://show/cloud100",
        };
        var group = new TmdbEpisodeGroupInfo("abc", "Fitting Order", 3, 2, 1);

        var r = await plex.CheckEpisodeOrderingAsync(show, group);

        Assert.Equal(PlexOrderingAvailability.KnownButNotAvailable, r.Availability);
        Assert.Contains("does not list it for the show yet", r.Detail);
        Assert.Contains(h.Requests, q => q.RequestUri!.Host == "metadata.provider.plex.tv");
    }

    [Fact]
    public async Task Plex_ordering_check_reports_when_plex_does_not_list_the_group()
    {
        var h = new FakeHandler()
            .On("/library/metadata/100?includePreferences=1", """
                {"MediaContainer":{"Metadata":[{"ratingKey":"100","type":"show","Setting":[
                  {"id":"showOrdering","value":"tmdbAiring","enumValues":":Library default|tmdbAiring:The Movie Database (Aired)"}]}]}}
                """)
            .On("/library/metadata/cloud100", """
                {"MediaContainer":{"Metadata":[{"ratingKey":"cloud100","type":"show","SeasonType":[
                  {"id":"tmdbAiring","source":"tmdb","tag":"Aired","title":"The Movie Database (Aired)"}]}]}}
                """);
        using var plex = new PlexConnector(PlexProfile, "tok", "cid", h);
        var show = new ShowInfo
        {
            Id = "100", Title = "X", LibraryId = "2", LibraryName = "TV",
            PlexGuid = "plex://show/cloud100",
        };
        var group = new TmdbEpisodeGroupInfo("abc", "Fitting Order", 3, 2, 1);

        var r = await plex.CheckEpisodeOrderingAsync(show, group);

        Assert.Equal(PlexOrderingAvailability.NotKnown, r.Availability);
        Assert.Contains("does not list", r.Detail);
    }

    [Fact]
    public async Task Plex_ordering_check_stays_unknown_when_the_metadata_service_fails()
    {
        var h = new FakeHandler()
            .On("/library/metadata/100?includePreferences=1", """
                {"MediaContainer":{"Metadata":[{"ratingKey":"100","type":"show","Setting":[
                  {"id":"showOrdering","value":"tmdbAiring","enumValues":":Library default|tmdbAiring:The Movie Database (Aired)"}]}]}}
                """);
        using var plex = new PlexConnector(PlexProfile, "tok", "cid", h);
        var show = new ShowInfo
        {
            Id = "100", Title = "X", LibraryId = "2", LibraryName = "TV",
            PlexGuid = "plex://show/cloud100",
        };
        var group = new TmdbEpisodeGroupInfo("abc", "Fitting Order", 3, 2, 1);

        var r = await plex.CheckEpisodeOrderingAsync(show, group);

        Assert.Equal(PlexOrderingAvailability.Unknown, r.Availability);
        Assert.Contains("Couldn't check Plex's metadata service", r.Detail);
    }

    [Fact]
    public async Task Scan_says_a_new_group_could_match_when_the_show_has_no_groups()
    {
        var plex = new FakeHandler()
            .On("/library/metadata/100/allLeaves", """
                {"MediaContainer":{"Metadata":[
                  {"ratingKey":"1","parentIndex":1,"index":1,"title":"Beta"},
                  {"ratingKey":"2","parentIndex":1,"index":2,"title":"Alpha"}]}}
                """);
        var tmdb = new FakeHandler()
            .On("/3/find/555", """{"tv_results":[{"id":9002}]}""")
            .On("/3/tv/9002/season/1", """
                {"episodes":[
                  {"id":1,"season_number":1,"episode_number":1,"name":"Alpha"},
                  {"id":2,"season_number":1,"episode_number":2,"name":"Beta"}]}
                """)
            .On("/3/tv/9002?", """
                {"id":9002,"name":"No Groups Yet","first_air_date":"2020-01-01","seasons":[{"season_number":1}],
                 "episode_groups":{"results":[]}}
                """);

        using var server = new PlexConnector(PlexProfile, "tok", "cid", plex);
        using var client = new TmdbClient("0123456789abcdef0123456789abcdef", "en-US", tmdb);
        var show = new ShowInfo
        {
            Id = "100", Title = "No Groups Yet", Year = 2020, LibraryId = "2", LibraryName = "TV Shows",
            TvdbId = 555, OrderingKind = OrderingKind.Tvdb, OrderingLabel = "TheTVDB (Aired)",
        };

        var r = await new LibraryScanner(server, client, new ScanOptions()).ScanShowAsync(show, CancellationToken.None);

        Assert.True(r.CustomGroupPossible);
        Assert.Equal("Could create a new group", r.SuggestedGroup);
        Assert.Contains(r.Notes, n => n.Contains("new one could"));
        Assert.DoesNotContain(tmdb.Requests, q => q.RequestUri!.AbsolutePath.Contains("/tv/episode_group/"));
    }

    [Fact]
    public async Task Jellyfin_reads_libraries_shows_and_expands_multi_episode_files()
    {
        var profile = new ServerProfile { Type = ServerType.Jellyfin, Host = "jf", Port = 8096, UserId = "u1" };
        var h = new FakeHandler()
            .On("/Library/VirtualFolders", """
                [{"Name":"Shows","ItemId":"lib1","CollectionType":"tvshows",
                  "LibraryOptions":{"TypeOptions":[{"Type":"Series","MetadataFetchers":["TheTVDB","TheMovieDb"],
                                                    "MetadataFetcherOrder":["TheTVDB","TheMovieDb"]}]}},
                 {"Name":"Films","ItemId":"lib2","CollectionType":"movies"}]
                """)
            .On("/Items?ParentId=lib1", """
                {"Items":[{"Id":"s1","Name":"Bluey","ProductionYear":2018,"ProviderIds":{"Tvdb":"353546","Tmdb":"82728"}}]}
                """)
            .On("/Shows/s1/Episodes", """
                {"Items":[
                  {"Id":"e1","Name":"Magic Xylophone / Hospital","ParentIndexNumber":1,"IndexNumber":1,"IndexNumberEnd":2,
                   "PremiereDate":"2018-10-01T00:00:00.0000000Z","Path":"/tv/Bluey/S01E01-E02.mkv"},
                  {"Id":"e3","Name":"Missing one","ParentIndexNumber":1,"IndexNumber":3,"LocationType":"Virtual"}]}
                """);
        using var jf = new EmbyFamilyConnector(profile, "key", "cid", h);

        var libs = await jf.GetTvLibrariesAsync();
        var lib = Assert.Single(libs);
        Assert.Equal(OrderingKind.Tvdb, lib.DefaultOrderingKind);

        var show = Assert.Single(await jf.GetShowsAsync(lib));
        Assert.Equal(82728, show.TmdbId);

        var eps = await jf.GetEpisodesAsync(show);
        Assert.Equal(2, eps.Count);
        Assert.Equal(new[] { 1, 2 }, eps.Select(e => e.Episode));
        Assert.All(eps, e => Assert.True(e.IsPartOfMultiEpisodeFile));
        Assert.All(h.Requests, r => Assert.Contains("Token=\"key\"", r.Headers.GetValues("Authorization").Single()));
        Assert.Contains(h.Requests, r => r.RequestUri!.Query.Contains("UserId=u1"));
    }

    [Fact]
    public async Task Full_scan_end_to_end_with_fake_servers()
    {
        var plex = new FakeHandler()
            .On("/library/sections/2/all", """
                {"MediaContainer":{"Metadata":[{"ratingKey":"100","title":"Split Show","year":2020,"Guid":[{"id":"tvdb://555"}]}]}}
                """)
            .On("/library/metadata/100/allLeaves", """
                {"MediaContainer":{"Metadata":[
                  {"ratingKey":"1","parentIndex":1,"index":1,"title":"Arrival","originallyAvailableAt":"2020-01-01"},
                  {"ratingKey":"2","parentIndex":2,"index":1,"title":"Departure","originallyAvailableAt":"2020-01-08"}]}}
                """);
        var tmdb = new FakeHandler()
            .On("/3/find/555", """{"tv_results":[{"id":9000}]}""")
            .On("/3/tv/9000/season/1", """
                {"episodes":[{"id":1,"season_number":1,"episode_number":1,"name":"Arrival","air_date":"2020-01-01"},
                             {"id":2,"season_number":1,"episode_number":2,"name":"Departure","air_date":"2020-01-08"}]}
                """)
            .On("/3/tv/9000?", """{"id":9000,"name":"Split Show","first_air_date":"2020-01-01","seasons":[{"season_number":1}],"episode_groups":{"results":[]}}""");

        using var server = new PlexConnector(PlexProfile, "tok", "cid", plex);
        using var client = new TmdbClient("0123456789abcdef0123456789abcdef", "en-US", tmdb);
        var scanner = new LibraryScanner(server, client, new ScanOptions());
        var lib = new MediaLibrary("2", "TV Shows", "Plex Series", OrderingKind.Tvdb, "TheTVDB (Aired)");

        var results = new List<ShowResult>();
        await scanner.ScanAsync(new[] { lib }, r => { lock (results) results.Add(r); }, null, CancellationToken.None);

        var r = Assert.Single(results);
        Assert.Equal(ShowStatus.Changes, r.Status);
        Assert.Equal("S01E02", r.Episodes[1].NewCode);
        Assert.Contains(tmdb.Requests, q => q.RequestUri!.Query.Contains("api_key=0123456789abcdef"));
    }

    [Fact]
    public async Task Shows_already_on_tmdb_are_skipped_by_default()
    {
        using var server = new PlexConnector(PlexProfile, "tok", "cid", new FakeHandler());
        using var client = new TmdbClient("k", "en-US", new FakeHandler());
        var scanner = new LibraryScanner(server, client, new ScanOptions());
        var show = new ShowInfo { Id = "1", Title = "X", LibraryId = "2", LibraryName = "TV", OrderingKind = OrderingKind.Tmdb };

        var r = await scanner.ScanShowAsync(show, CancellationToken.None);

        Assert.Equal(ShowStatus.AlreadyTmdb, r.Status);
    }
}
