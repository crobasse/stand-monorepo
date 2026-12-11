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

    [Theory]
    [InlineData(4, 0, 0, false, PrinterStateKind.Busy)]
    [InlineData(5, 0, 0, false, PrinterStateKind.Busy)]
    [InlineData(3, 10, 0, false, PrinterStateKind.Busy)]
    [InlineData(3, 13, 0, false, PrinterStateKind.Busy)]
    [InlineData(3, 17, 0, false, PrinterStateKind.Busy)]
    [InlineData(3, 3, 2, false, PrinterStateKind.Idle)]
    [InlineData(3, 3, 3, false, PrinterStateKind.Idle)] // Low Paper warning is not fatal
    [InlineData(3, 3, 0, false, PrinterStateKind.Idle)] // Unknown error state is not fatal
    [InlineData(3, 3, 4, false, PrinterStateKind.Faulted)] // No Paper
    [InlineData(3, 3, 8, false, PrinterStateKind.Faulted)] // Jammed
    [InlineData(7, 0, 0, false, PrinterStateKind.Faulted)] // Offline
    [InlineData(3, 3, 0, true, PrinterStateKind.Faulted)] // WorkOffline
    public void EvaluatePrinter_ClassifiesBusyIdleAndFaultStates(
        ushort printerStatus,
        ushort extendedPrinterStatus,
        ushort detectedErrorState,
        bool workOffline,
        PrinterStateKind expectedKind)
    {
        PrinterStateEvaluation eval = SpoolerStatusEvaluator.EvaluatePrinter(
            printerStatus, extendedPrinterStatus, detectedErrorState, workOffline);

        Assert.Equal(expectedKind, eval.Kind);
    }

    [Fact]
    public void PrinterNameResolver_UsesConfiguredPrinterWhenProvided()
    {
        string? resolved = PrinterNameResolver.Resolve(
            "Microsoft Print to PDF",
            "Frontier-S DX100",
            defaultPrinterIsValid: true,
            ["Microsoft Print to PDF", "Frontier-S DX100"]);

        Assert.Equal("Microsoft Print to PDF", resolved);
    }

    [Fact]
    public void PrinterNameResolver_SkipsVirtualPrintersWhenRunningAsLocalSystem()
    {
        string? resolved = PrinterNameResolver.Resolve(
            "",
            "Microsoft Print to PDF",
            defaultPrinterIsValid: true,
            ["Fax", "Microsoft Print to PDF", "Microsoft XPS Document Writer", "FUJIFILM Frontier-S DX100"]);

        Assert.Equal("FUJIFILM Frontier-S DX100", resolved);
    }

    [Fact]
    public void PrinterNameResolver_PicksPhysicalPrinterWhenNoDefaultIsSet()
    {
        string? resolved = PrinterNameResolver.Resolve(
            null,
            null,
            defaultPrinterIsValid: false,
            ["Microsoft Print to PDF", "FUJIFILM Frontier-S DX100"]);

        Assert.Equal("FUJIFILM Frontier-S DX100", resolved);
    }
}
