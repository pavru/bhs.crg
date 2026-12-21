using static BHS.CRG.Application.QualityDocs.SuggestLinksFromHistoryHandler;

namespace BHS.CRG.Tests.QualityDocs;

public class StoredMaterialCoverageTests
{
    [Fact]
    public void BoundsCoverageSearchAcrossIndependentCardConflicts()
    {
        const int slots = 16;
        var alternatives = Enumerable.Range(0, slots * 2).Select(index => $"слово{index}").ToArray();
        var coverage = new CompatibleDocumentCoverage(alternatives.ToHashSet(), articles: 0);
        for (var index = 0; index < alternatives.Length; index++)
            coverage.Add(new Dictionary<int, Guid> { [index / 2] = Guid.NewGuid() }, [alternatives[index]], index);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = coverage.BestCoverage();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(new CoverageScore(slots, 0), result);
        Assert.InRange(allocated, 0, 8 * 1024 * 1024);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BoundsCoverageSearchWhenConflictPairsShareWords(bool shareWordBetweenPairs)
    {
        const int pairs = 8;
        const string shared = "общее";
        var words = Enumerable.Range(0, pairs * 4).Select(index => $"слово{index}").ToArray();
        var terms = words.ToHashSet();
        if (shareWordBetweenPairs) terms.Add(shared);
        var coverage = new CompatibleDocumentCoverage(terms, articles: 0);
        int[][] wordPositions = [[0, 1], [2, 3], [0, 2], [1, 3]];

        for (var index = 0; index < words.Length; index++)
        {
            var rowInPair = index % 4;
            var covered = wordPositions[rowInPair].Select(position => words[index / 4 * 4 + position]).ToHashSet();
            if (shareWordBetweenPairs && rowInPair == 0) covered.Add(shared);
            coverage.Add(new Dictionary<int, Guid> { [index / 2] = Guid.NewGuid() }, covered, index);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = coverage.BestCoverage();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(new CoverageScore(3 * pairs + (shareWordBetweenPairs ? 1 : 0), 0), result);
        Assert.InRange(allocated, 0, 8 * 1024 * 1024);
    }

    [Theory]
    [InlineData(true, 8)]
    [InlineData(false, 240)]
    public void BoundsCoverageSearchWhenAdjacentPairsShareWords(bool guaranteed, int allocationLimitMiB)
    {
        const int pairs = 12;
        var words = Enumerable.Range(0, pairs * 4).Select(index => $"слово{index}").ToArray();
        var shared = Enumerable.Range(0, pairs - 1).Select(index => $"связь{index}").ToArray();
        var coverage = new CompatibleDocumentCoverage(words.Concat(shared).ToHashSet(), articles: 0);
        int[][] wordPositions = [[0, 1], [2, 3], [0, 2], [1, 3]];

        for (var index = 0; index < words.Length; index++)
        {
            var pair = index / 4;
            var row = index % 4;
            var covered = wordPositions[row].Select(position => words[4 * pair + position]).ToHashSet();
            if (row == 0 || guaranteed && row == 1)
            {
                if (pair > 0) covered.Add(shared[pair - 1]);
                if (pair < shared.Length) covered.Add(shared[pair]);
            }
            coverage.Add(new Dictionary<int, Guid> { [index / 2] = Guid.NewGuid() }, covered, index);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = coverage.BestCoverage();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(new CoverageScore(3 * pairs + shared.Length, 0), result);
        Assert.InRange(allocated, 0, allocationLimitMiB * 1024L * 1024);
    }

    [Fact]
    public void DoesNotCountAWordThatRequiresAnotherConflictingCardAsGuaranteed()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var fourth = Guid.NewGuid();
        var coverage = new CompatibleDocumentCoverage(["общий", "медь", "синий", "гибкий", "экран", "монтаж", "круглый"], articles: 0);
        coverage.Add(new Dictionary<int, Guid> { [0] = first }, ["общий"], 9);
        coverage.Add(new Dictionary<int, Guid> { [0] = second, [1] = third }, ["общий"], 6);
        coverage.Add(new Dictionary<int, Guid> { [0] = second }, ["медь", "синий"], 1);
        coverage.Add(new Dictionary<int, Guid> { [1] = fourth }, ["гибкий", "экран", "монтаж"], 3);
        coverage.Add(new Dictionary<int, Guid> { [1] = third }, ["круглый"], 0);

        Assert.Equal(new CoverageScore(5, 1), coverage.BestCoverage());
    }

    [Fact]
    public void CountsWordsAcrossConflictsAndUnconditionalRowsOnce()
    {
        var coverage = new CompatibleDocumentCoverage(["общий", "синий", "медный", "гибкий"], articles: 0);
        coverage.Add(new Dictionary<int, Guid> { [0] = Guid.NewGuid() }, ["общий", "гибкий"], 0);
        coverage.Add(new Dictionary<int, Guid> { [1] = Guid.NewGuid() }, ["общий"], 1);
        coverage.Add(new Dictionary<int, Guid> { [1] = Guid.NewGuid() }, ["медный", "гибкий"], 2);
        coverage.Add(new Dictionary<int, Guid> { [0] = Guid.NewGuid() }, ["синий"], 3);
        coverage.Add(new Dictionary<int, Guid> { [2] = Guid.NewGuid() }, ["гибкий"], 7);

        Assert.Equal(new CoverageScore(3, 0), coverage.BestCoverage());
        Assert.Equal(new CoverageScore(3, 2), coverage.BestCoverage(new Dictionary<string, int> { ["общий"] = 1 }));
    }

    [Fact]
    public void FindsBestCompatibleCoverageAfterDirectWordsAreCounted()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var fourth = Guid.NewGuid();
        var coverage = new CompatibleDocumentCoverage(["кабель", "медный", "гибкий", "синий", "провод"], articles: 0);
        coverage.Add(new Dictionary<int, Guid> { [0] = first }, ["кабель"], 0);
        coverage.Add(new Dictionary<int, Guid> { [0] = second }, ["медный"], 4);
        coverage.Add(new Dictionary<int, Guid> { [1] = third }, ["гибкий"], 6);
        coverage.Add(new Dictionary<int, Guid> { [1] = fourth }, ["синий"], 2);
        coverage.Add(new Dictionary<int, Guid> { [0] = first, [1] = third }, ["синий"], 3);
        coverage.Add(new Dictionary<int, Guid>(), ["провод"], 9);

        Assert.Equal(new CoverageScore(4, 0), coverage.BestCoverage());
        Assert.Equal(new CoverageScore(3, 4), coverage.BestCoverage(
            new Dictionary<string, int> { ["кабель"] = 1, ["синий"] = 1 }));
    }
}
