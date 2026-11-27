using System.ComponentModel.DataAnnotations;

namespace PrintSvc.Settings;

public class BrokerSettings
{
    [Required]
    public string Host { get; set; } = string.Empty;

    [Range(1, 65535)]
    public int Port { get; set; } = 5672;

    [Required]
    public string Username { get; set; } = string.Empty;

    [Required]
    public string Password { get; set; } = string.Empty;

    public string Exchange { get; set; } = "photostand";

    [Required]
    public string JobsQueue { get; set; } = "print.jobs";

    [Required]
    public string ResultsQueue { get; set; } = "print.status";

    [Range(1, 100)]
    public ushort PrefetchCount { get; set; } = 1;
}
