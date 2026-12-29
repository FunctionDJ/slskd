// <copyright file="WishlistTests.cs" company="JP Dillingham">
//           ▄▄▄▄     ▄▄▄▄     ▄▄▄▄
//     ▄▄▄▄▄▄█  █▄▄▄▄▄█  █▄▄▄▄▄█  █
//     █__ --█  █__ --█    ◄█  -  █
//     █▄▄▄▄▄█▄▄█▄▄▄▄▄█▄▄█▄▄█▄▄▄▄▄█
//   ┍━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━ ━━━━ ━  ━┉   ┉     ┉
//   │ Copyright (c) JP Dillingham.
//   │
//   │ This program is free software: you can redistribute it and/or modify
//   │ it under the terms of the GNU Affero General Public License as published
//   │ by the Free Software Foundation, version 3.
//   │
//   │ This program is distributed in the hope that it will be useful,
//   │ but WITHOUT ANY WARRANTY; without even the implied warranty of
//   │ MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//   │ GNU Affero General Public License for more details.
//   │
//   │ You should have received a copy of the GNU Affero General Public License
//   │ along with this program.  If not, see https://www.gnu.org/licenses/.
//   │
//   │ This program is distributed with Additional Terms pursuant to Section 7
//   │ of the AGPLv3.  See the LICENSE file in the root directory of this
//   │ project for the complete terms and conditions.
//   │
//   │ https://slskd.org
//   │
//   ├╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌ ╌ ╌╌╌╌ ╌
//   │ SPDX-FileCopyrightText: JP Dillingham
//   │ SPDX-License-Identifier: AGPL-3.0-only
//   ╰───────────────────────────────────────────╶──── ─ ─── ─  ── ──┈  ┈
// </copyright>

namespace slskd.Tests.Unit.Search;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using slskd.Migrations;
using slskd.Search;
using slskd.Search.API;
using Soulseek;
using Xunit;

public class WishlistTests : IDisposable
{
    private readonly SqliteConnection connection = new($"Data Source={Guid.NewGuid()};Mode=Memory;Cache=Shared");
    private readonly Mock<ISoulseekClient> client = new();
    private readonly Mock<TimeProvider> clock = new();
    private readonly SearchService service;
    private readonly DateTimeOffset start = DateTimeOffset.UtcNow.AddDays(-1);

    public WishlistTests()
    {
        connection.Open();
        var options = new DbContextOptionsBuilder<SearchDbContext>().UseSqlite(connection).Options;
        using var context = new SearchDbContext(options);
        context.Database.EnsureCreated();
        var factory = new Mock<IDbContextFactory<SearchDbContext>>();
        factory.Setup(f => f.CreateDbContext()).Returns(() => new SearchDbContext(options));
        var hub = new Mock<IHubContext<SearchHub>>();
        hub.Setup(h => h.Clients.All).Returns(Mock.Of<IClientProxy>());
        clock.Setup(c => c.GetUtcNow()).Returns(start);
        client.SetupGet(c => c.State).Returns(SoulseekClientStates.Connected | SoulseekClientStates.LoggedIn);
        client.SetupGet(c => c.ServerInfo).Returns(new ServerInfo(wishlistInterval: 60));
        service = new SearchService(hub.Object, null, client.Object, factory.Object, clock.Object);
    }

    public void Dispose() => connection.Dispose();

    [Fact]
    public async Task ChecksOnePhrasePerIntervalAndKeepsMatchesAcrossEmptySearches()
    {
        await service.CheckWishlistAsync();
        var first = await service.AddToWishlistAsync(Guid.NewGuid(), "first");
        clock.Setup(c => c.GetUtcNow()).Returns(start.AddSeconds(1));
        await service.AddToWishlistAsync(Guid.NewGuid(), "second");

        var queries = new List<string>();
        client.Setup(c => c.SearchAsync(It.IsAny<SearchQuery>(), It.Is<SearchScope>(s => s.Type == SearchScopeType.Wishlist), null, It.IsAny<SearchOptions>(), null))
            .ReturnsAsync((SearchQuery query, SearchScope scope, int? token, SearchOptions options, System.Threading.CancellationToken? cancellation) =>
            {
                queries.Add(query.SearchText);
                var search = new Soulseek.Search(query, scope, 1, SearchStates.Completed | SearchStates.TimedOut, 0, 0, 0);
                var response = new SearchResponse("peer", 1, true, 1, 0, [new Soulseek.File(1, "first.flac", 10, "flac", [])]);
                IReadOnlyCollection<SearchResponse> results = queries.Count == 1 ? [response, response] : [];
                return (search, results);
            });

        await service.CheckWishlistAsync();
        await service.CheckWishlistAsync();
        clock.Setup(c => c.GetUtcNow()).Returns(start.AddSeconds(61));
        await service.CheckWishlistAsync();
        clock.Setup(c => c.GetUtcNow()).Returns(start.AddSeconds(121));
        await service.CheckWishlistAsync();

        Assert.Equal(["first", "second", "first"], queries);
        Assert.Equal(0, await service.PruneAsync(60));
        var saved = await service.FindAsync(s => s.Id == first.Id, includeResponses: true);
        Assert.Equal(1, saved.FileCount);
        Assert.Equal("peer", Assert.Single(saved.Responses).Username);
        await service.DeleteAsync(saved);
        Assert.True(Assert.Single(await service.ListAsync()).IsWishlist);
    }

    [Fact]
    public async Task RejectsDuplicateAndEmptyQueries()
    {
        await service.AddToWishlistAsync(Guid.NewGuid(), " rare  album ");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddToWishlistAsync(Guid.NewGuid(), "RARE album"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddToWishlistAsync(Guid.NewGuid(), "-excluded"));
    }

    [Fact]
    public async Task DeletingAnEntryDuringASearchDoesNotRestoreIt()
    {
        var pending = new TaskCompletionSource<(Soulseek.Search, IReadOnlyCollection<SearchResponse>)>();
        client.Setup(c => c.SearchAsync(It.IsAny<SearchQuery>(), It.IsAny<SearchScope>(), null, It.IsAny<SearchOptions>(), null))
            .Returns(pending.Task);
        var wish = await service.AddToWishlistAsync(Guid.NewGuid(), "rare album");
        var check = service.CheckWishlistAsync();
        Assert.False(check.IsCompleted);
        await service.DeleteAsync(wish);
        pending.SetException(new TimeoutException());
        await check;
        Assert.Empty(await service.ListAsync());
    }

    [Fact]
    public async Task RetriesAfterAFailedSearch()
    {
        await service.AddToWishlistAsync(Guid.NewGuid(), "rare album");
        var completed = new Soulseek.Search(SearchQuery.FromText("rare album"), SearchScope.Wishlist, 1, SearchStates.Completed | SearchStates.TimedOut, 0, 0, 0);
        client.SetupSequence(c => c.SearchAsync(It.IsAny<SearchQuery>(), It.IsAny<SearchScope>(), null, It.IsAny<SearchOptions>(), null))
            .ThrowsAsync(new TimeoutException())
            .ReturnsAsync((completed, Array.Empty<SearchResponse>()));

        await service.CheckWishlistAsync();
        Assert.True(Assert.Single(await service.ListAsync()).State.HasFlag(SearchStates.Errored));
        clock.Setup(c => c.GetUtcNow()).Returns(start.AddMinutes(1));
        await service.CheckWishlistAsync();
        Assert.Equal(completed.State, Assert.Single(await service.ListAsync()).State);
    }

    [Fact]
    public async Task WaitsForLoginAndAPositiveInterval()
    {
        await service.AddToWishlistAsync(Guid.NewGuid(), "rare album");
        client.SetupGet(c => c.State).Returns(SoulseekClientStates.Disconnected);
        await service.CheckWishlistAsync();
        client.SetupGet(c => c.State).Returns(SoulseekClientStates.LoggedIn);
        client.SetupGet(c => c.ServerInfo).Returns(new ServerInfo(wishlistInterval: 0));
        await service.CheckWishlistAsync();
        Assert.Null(Assert.Single(await service.ListAsync()).EndedAt);
    }

    [Fact]
    public void MigrationPreservesExistingSearches()
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            ALTER TABLE Searches DROP COLUMN IsWishlist;
            INSERT INTO Searches (Id, FileCount, LockedFileCount, ResponseCount, ResponsesJson, SearchText, StartedAt, State, Token)
            VALUES ('id', 0, 0, 0, '[]', 'phrase', '2026-01-01', 0, 0);
            """;
        command.ExecuteNonQuery();
        var migration = new Z2026_12_29_WishlistMigration(new ConnectionStringDictionary(new() { [Database.Search] = connection.ConnectionString }));
        migration.Apply();
        Assert.False(migration.NeedsToBeApplied());
        command.CommandText = "SELECT IsWishlist FROM Searches WHERE SearchText = 'phrase'";
        Assert.Equal(0L, command.ExecuteScalar());
    }
}
