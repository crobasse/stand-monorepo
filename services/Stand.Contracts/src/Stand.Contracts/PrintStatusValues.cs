namespace Stand.Contracts;

/// <summary>
/// Canonical wire-format status strings shared across RabbitMQ messages, REST responses, and SSE events.
/// </summary>
public static class PrintStatusValues
{
    public const string Queued = "queued";
    public const string Printing = "printing";
    public const string Requeued = "requeued";
    public const string Done = "done";
    public const string Error = "error";
    public const string Archived = "archived";
}
