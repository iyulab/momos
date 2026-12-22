using Momos.Worker.Analysis;

namespace Momos.Worker.Tests.Analysis;

public class AnalysisOptionsTests
{
    [Fact]
    public void TheDefaultBudgets_FitInsideTheTotal()
    {
        var o = new AnalysisOptions();
        Assert.True(o.MaxOverviewTokens + o.MaxChapters * o.MaxChapterTokens <= o.MaxTotalTokens);
    }

    [Fact]
    public void TheDefaults_AreValid() => Assert.True(AnalysisOptions.IsValid(new AnalysisOptions()));
}
