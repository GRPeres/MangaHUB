using MangaHub.Core.Services;

namespace MangaHub.Core.Tests;

public sealed class SharedCatalogTasteTests
{
    [Fact]
    public void InterestsRequireDistinctReadersAndCapAvidReadersAtOneSignalPerGenre()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        ReaderTasteSignal[] signals =
        [
            new(first, ["Mystery", "Romance", "Fantasy"], "done", 5),
            new(first, ["Fantasy", "Fantasy"], "done", 5),
            new(first, ["Mystery"], "done", 5),
            new(second, ["Mystery", "romance", "Fantasy"], "done", null),
            new(third, ["Fantasy"], "done", 2),
            new(third, ["Romance"], "done", 5)
        ];
        Assert.Equal("Romance", Assert.Single(SharedCatalogTaste.Interests(signals)));
    }

    [Fact]
    public void LanguageNeedsThreeAccountsNotThreeMentions()
    {
        Assert.Equal("en", Assert.Single(SharedCatalogTaste.Languages(["en,en,pt-br", "en,pt-br", "en,es"])));
        Assert.Empty(SharedCatalogTaste.Languages(["en,pt-br", "en,pt-br"]));
    }

    [Fact]
    public void InterleavingReservesSpaceForEachInterestAndSkipsDuplicates()
    {
        IReadOnlyList<string>[] pools = [["A", "B", "D"], ["a", "C"], ["E", "F"]];
        Assert.Equal(new[] { "A", "C", "E", "B", "F" }, SharedCatalogTaste.Interleave(pools, key => key, 5));
    }
}
