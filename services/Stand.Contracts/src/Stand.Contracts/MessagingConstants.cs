namespace Stand.Contracts;

/// <summary>
/// Shared RabbitMQ exchange, queue, and routing key names used across Photo Stand services.
/// </summary>
public static class MessagingConstants
{
    public const string ExchangeName = "photostand";
    public const string DeadLetterExchangeName = "photostand.dlx";

    public const string PrintJobsQueue = "print.jobs";
    public const string PrintJobsRoutingKey = "print.jobs";

    public const string PrintStatusQueue = "print.status";
    public const string PrintStatusRoutingKey = "print.status";

    public const string PrintStatusDeadLetterQueue = "print.status.dlq";
    public const string PrintStatusDeadLetterRoutingKey = "print.status.dlq";
}
