using System.Text.Json;

namespace Stand.Contracts;

/// <summary>
/// Canonical JSON serialization options for inter-service broker messages.
/// </summary>
public static class ContractJsonOptions
{
    public static JsonSerializerOptions Default { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
}
