using PrintSvc.Printer;

namespace PrintSvc.tests.Printer;

public class SpoolerStatusEvaluatorTests
{
    [Fact]
    public void EscapeWqlString_EscapesBackslashesAndQuotes()
    {
        string escaped = SpoolerStatusEvaluator.EscapeWqlString(@"foo'bar\baz");

        Assert.Equal(@"foo\'bar\\baz", escaped);
    }

    [Theory]
    [InlineData(SpoolerStatusEvaluator.StatusPaperOut, "out of paper")]
    [InlineData(SpoolerStatusEvaluator.StatusOffline, "offline")]
    [InlineData(SpoolerStatusEvaluator.StatusUserIntervention, "user intervention")]
    [InlineData(SpoolerStatusEvaluator.StatusBlocked, "blocked")]
    [InlineData(SpoolerStatusEvaluator.StatusError, "error")]
    [InlineData(SpoolerStatusEvaluator.StatusDeleted, "deleted")]
    public void Evaluate_DetectsFaultStatusMaskFlags(uint mask, string expectedReasonFragment)
    {
        SpoolerJobEvaluation eval = SpoolerStatusEvaluator.Evaluate(null, mask);

        Assert.Equal(SpoolerJobKind.Faulted, eval.Kind);
        Assert.NotNull(eval.Reason);
        Assert.Contains(expectedReasonFragment, eval.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Evaluate_DetectsDeletingFlag()
    {
        SpoolerJobEvaluation eval = SpoolerStatusEvaluator.Evaluate(null, SpoolerStatusEvaluator.StatusDeleting);

        Assert.Equal(SpoolerJobKind.Deleting, eval.Kind);
    }

    [Theory]
    [InlineData("Paper Out", SpoolerJobKind.Faulted)]
    [InlineData("Offline", SpoolerJobKind.Faulted)]
    [InlineData("Error - Printing", SpoolerJobKind.Faulted)]
    [InlineData("Deleting", SpoolerJobKind.Deleting)]
    [InlineData("Printing", SpoolerJobKind.Running)]
    [InlineData(null, SpoolerJobKind.Running)]
    public void Evaluate_FallsBackToJobStatusTextWhenMaskIsZero(string? jobStatus, SpoolerJobKind expectedKind)
    {
        SpoolerJobEvaluation eval = SpoolerStatusEvaluator.Evaluate(jobStatus, 0);

        Assert.Equal(expectedKind, eval.Kind);
    }
}
