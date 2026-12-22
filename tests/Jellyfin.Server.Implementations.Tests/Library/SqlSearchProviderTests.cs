using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Server.Implementations.Data;
using Emby.Server.Implementations.Library.Search;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions;
using Jellyfin.Server.Implementations.Item;
using Jellyfin.Server.Implementations.Tests.Item;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;
using BaseItemKind = Jellyfin.Data.Enums.BaseItemKind;

namespace Jellyfin.Server.Implementations.Tests.Library;

/// <summary>
/// Covers what <see cref="SqlSearchProvider"/> returns for a version group merged across two
/// libraries: the primary represents the group wherever it is visible, and the version stands in
/// for it for a user who cannot open the library the primary lives in.
/// </summary>
public sealed class SqlSearchProviderTests : SqliteDbTestFixture
{
    private static readonly Guid _movieLibraryId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid _movie4KLibraryId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid _primaryId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly Guid _versionId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    // A movie nested one folder below the library, so only its AncestorIds rows reach the library.
    private static readonly Guid _franchiseFolderId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
    private static readonly Guid _nestedMovieId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

    private readonly QueryPlanRecorder _recorder;
    private readonly SqlSearchProvider _provider;
    private readonly Mock<ILibraryManager> _libraryManager = new();
    private readonly User _user = new("test", "auth-provider", "reset-provider");

    public SqlSearchProviderTests()
        : this(new QueryPlanRecorder())
    {
    }

    private SqlSearchProviderTests(QueryPlanRecorder recorder)
        : base(recorder)
    {
        _recorder = recorder;
        var itemTypeLookup = new ItemTypeLookup();
        var movieTypeName = itemTypeLookup.BaseItemKindNames[BaseItemKind.Movie]!;
        var folderTypeName = itemTypeLookup.BaseItemKindNames[BaseItemKind.Folder]!;

        using (var context = CreateDbContext())
        {
            context.Users.Add(_user);
            context.BaseItems.Add(CreateLibrary(_movieLibraryId, folderTypeName, "Movies", "/movies"));
            context.BaseItems.Add(CreateLibrary(_movie4KLibraryId, folderTypeName, "Movies-4K", "/movies-4k"));
            context.BaseItems.Add(CreateMovie(_primaryId, movieTypeName, _movie4KLibraryId, null));
            context.BaseItems.Add(CreateMovie(_versionId, movieTypeName, _movieLibraryId, _primaryId));
            context.BaseItems.Add(CreateLibrary(_franchiseFolderId, folderTypeName, "Franchise", "/movies/franchise"));
            var nestedMovie = CreateMovie(_nestedMovieId, movieTypeName, _movieLibraryId, null);
            nestedMovie.Name = "Moana";
            nestedMovie.CleanName = "moana";
            nestedMovie.SortName = "Moana";
            nestedMovie.ParentId = _franchiseFolderId;
            context.BaseItems.Add(nestedMovie);
            context.AncestorIds.Add(new AncestorId { ItemId = _nestedMovieId, ParentItemId = _franchiseFolderId, Item = null!, ParentItem = null! });
            context.AncestorIds.Add(new AncestorId { ItemId = _nestedMovieId, ParentItemId = _movieLibraryId, Item = null!, ParentItem = null! });
            context.SaveChanges();
        }

        var userManager = new Mock<IUserManager>();
        userManager.Setup(u => u.GetUserById(_user.Id)).Returns(_user);

        var serverConfigurationManager = new Mock<IServerConfigurationManager>();
        serverConfigurationManager.Setup(scm => scm.Configuration)
            .Returns(new ServerConfiguration());

        _provider = new SqlSearchProvider(
            CreateDbContextFactory(),
            itemTypeLookup,
            _libraryManager.Object,
            userManager.Object,
            CreateBaseItemRepository(itemTypeLookup),
            serverConfigurationManager.Object);
    }

    [Fact]
    public async Task SearchAsync_UserWithoutThePrimarysLibrary_FindsTheVersion()
    {
        RestrictUserTo(_movieLibraryId);

        var hits = await SearchAsync().ConfigureAwait(true);

        Assert.Equal([_versionId], hits);
    }

    [Fact]
    public async Task SearchAsync_UserWithBothLibraries_FindsThePrimaryOnce()
    {
        RestrictUserTo(_movieLibraryId, _movie4KLibraryId);

        var hits = await SearchAsync().ConfigureAwait(true);

        Assert.Equal([_primaryId], hits);
    }

    [Fact]
    public async Task SearchAsync_WithParent_FindsItemsNestedBelowIt()
    {
        RestrictUserTo(_movieLibraryId);

        Assert.Equal([_nestedMovieId], await SearchAsync("moana", _movieLibraryId).ConfigureAwait(true));
        Assert.Equal([_nestedMovieId], await SearchAsync("moana", _franchiseFolderId).ConfigureAwait(true));
        Assert.Empty(await SearchAsync("moana", _movie4KLibraryId).ConfigureAwait(true));
    }

    [Fact]
    public async Task SearchAsync_WithParent_SeeksDescendantsByParent()
    {
        RestrictUserTo(_movieLibraryId);
        _recorder.Commands.Clear();

        await SearchAsync("moana", _franchiseFolderId).ConfigureAwait(true);

        var query = Assert.Single(_recorder.Commands, c => c.Sql.Contains("\"AncestorIds\"", StringComparison.Ordinal));
        // The ParentId alternative keeps BaseItems as the driver; the descendants become a list built once, not a per-row probe.
        var plan = Explain(query);
        Assert.Contains(plan, line => line.Contains("COVERING INDEX IX_AncestorIds_ParentItemId_ItemId (ParentItemId=?)", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, line => line.Contains("sqlite_autoindex_AncestorIds_1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Tony Hawk's Pro Skater 2", "Tony Hawk 2", true)]
    [InlineData("Tony Hawk’s Pro Skater 2", "Tony Hawks 2", true)]
    [InlineData("Tony Hawk's Pro Skater 2", "Tony Hawk’s 2", true)]
    [InlineData("Tony Hawk’s Pro Skater 20", "Tony Hawk 2", false)]
    [InlineData("Spider’s Web", "Spiders Web", true)]
    [InlineData("Baldur’s Gate: Enhanced Edition", "Baldurs Gate", true)]
    [InlineData("O'Brien", "Obrien", true)]
    [InlineData("Obrien", "O’Brien", true)]
    [InlineData("The Hawks: A Documentary", "Hawk Documentary", true)]
    [InlineData("Tony Hawks Pro Skater 2", "Tony Hawk 2", true)]
    [InlineData("Tony Hawk Pro Skater 2", "Tony Hawks 2", true)]
    [InlineData("Tony Hawks Pro Skater 20", "Tony Hawk 2", false)]
    [InlineData("Tony Hawk Pro Skater 2", "Tony Hakw 2", true)]
    [InlineData("Tony Hawk Pro Skater 2", "Tony Hawq 2", true)]
    [InlineData("Tony Hawk Pro Skater 2", "Tonu Hakw 2", false)]
    [InlineData("Spider-Man: Homecoming", "Spider Homecomign", true)]
    [InlineData("The Fog", "Dog", false)]
    public async Task Search_FallbackMatchesTitleWords(string title, string search, bool expected)
    {
        var lookup = new ItemTypeLookup();
        var id = Guid.NewGuid();
        using (var context = CreateDbContext())
        {
            var item = CreateMovie(id, lookup.BaseItemKindNames[BaseItemKind.Movie]!, _movieLibraryId, null);
            item.Name = title;
            item.CleanName = title.GetCleanValue();
            item.SortName = title;
            context.BaseItems.Add(item);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        }

        RestrictUserTo(_movieLibraryId);
        var suggestions = await SearchAsync(search).ConfigureAwait(true);
        var items = CreateBaseItemRepository(lookup).GetItemList(new InternalItemsQuery
        {
            ParentId = _movieLibraryId,
            SearchTerm = search
        });

        Assert.Equal(expected, suggestions.Contains(id));
        Assert.Equal(expected, items.Select(x => x.Id).Contains(id));
    }

    [Fact]
    public async Task SearchAsync_RanksExistingMatchesAboveFuzzyMatches()
    {
        var lookup = new ItemTypeLookup();
        var movieType = lookup.BaseItemKindNames[BaseItemKind.Movie]!;
        var exactId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var fuzzyId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        using (var context = CreateDbContext())
        {
            var exact = CreateMovie(exactId, movieType, _movieLibraryId, null);
            exact.Name = "A Film About a Hawkish Detective";
            exact.CleanName = exact.Name.GetCleanValue();
            exact.SortName = exact.Name;

            var fuzzy = CreateMovie(fuzzyId, movieType, _movieLibraryId, null);
            fuzzy.Name = "The Hakw";
            fuzzy.CleanName = fuzzy.Name.GetCleanValue();
            fuzzy.SortName = fuzzy.Name;

            context.BaseItems.AddRange(exact, fuzzy);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        }

        RestrictUserTo(_movieLibraryId);

        Assert.Equal([exactId, fuzzyId], await SearchAsync("Hawk").ConfigureAwait(true));
    }

    private void RestrictUserTo(params Guid[] libraryIds)
    {
        _libraryManager
            .Setup(l => l.ConfigureUserAccess(It.IsAny<InternalItemsQuery>(), It.IsAny<User>()))
            .Callback<InternalItemsQuery, User>((query, _) => query.TopParentIds = libraryIds);
    }

    private async Task<List<Guid>> SearchAsync(string searchTerm = "coco", Guid? parentId = null)
    {
        var results = await _provider.SearchAsync(
            new SearchProviderQuery { SearchTerm = searchTerm, UserId = _user.Id, ParentId = parentId, Limit = 10 },
            CancellationToken.None).ConfigureAwait(false);

        return results.Select(r => r.ItemId).ToList();
    }

    private static BaseItemEntity CreateLibrary(Guid id, string typeName, string name, string path)
        => new()
        {
            Id = id,
            Type = typeName,
            Name = name,
            Path = path,
            IsFolder = true
        };

    private static BaseItemEntity CreateMovie(Guid id, string typeName, Guid libraryId, Guid? primaryVersionId)
        => new()
        {
            Id = id,
            Type = typeName,
            Name = "Coco",
            CleanName = "coco",
            SortName = "Coco",
            MediaType = "Video",
            IsMovie = true,
            IsFolder = false,
            IsVirtualItem = false,
            ParentId = libraryId,
            TopParentId = libraryId,
            PresentationUniqueKey = (primaryVersionId ?? id).ToString("N"),
            PrimaryVersionId = primaryVersionId
        };

    private string[] Explain(RecordedCommand query)
    {
        using var context = CreateDbContext();
        return QueryPlanRecorder.Explain(context, query);
    }
}
