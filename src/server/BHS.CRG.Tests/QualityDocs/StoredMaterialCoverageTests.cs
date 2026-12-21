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
