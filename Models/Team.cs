using System.ComponentModel.DataAnnotations;

namespace QMSApplication.Models;

public class ApplicationAuditEvent
{
    public long Id { get; set; }
    public DateTime TimestampUtc { get; set; }
    [MaxLength(100)] public string Username { get; set; } = "";
    [MaxLength(80)] public string Action { get; set; } = "";
    public string DetailsJson { get; set; } = "";
}
