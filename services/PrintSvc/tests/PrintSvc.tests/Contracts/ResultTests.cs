using System.Text.Json;
using Stand.Contracts;

namespace PrintSvc.tests.Contracts;

public class ResultTests
{
    private static readonly Guid TestJobId = new("12345678-1234-1234-1234-123456789abc");

    [Fact]
    public void Result_Serializes_NewSchema()
    {
        var result = new PrintStatusMessage
        {
            JobId = TestJobId,
            Status = PrintStatusValues.Error,
            Printed = 0,
            Total = 2,
            Error = "download failed"
        };

        string json = JsonSerializer.Serialize(result, ContractJsonOptions.Default);

        Assert.Contains("\"jobId\":", json);
        Assert.Contains("\"status\":\"error\"", json);
        Assert.Contains("\"printed\":0", json);
        Assert.Contains("\"total\":2", json);
        Assert.Contains("\"error\":\"download failed\"", json);
    }
}
