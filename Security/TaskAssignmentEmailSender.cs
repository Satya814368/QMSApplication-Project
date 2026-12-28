using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Options;
using QMSApplication.Models;

namespace QMSApplication.Security;

public sealed class TaskAssignmentEmailSender(IOptionsMonitor<RegistrationEmailOptions> options, ILogger<TaskAssignmentEmailSender> logger)
{
    public async Task<string> SendAsync(MDEntity record, IEnumerable<(long UserId, string Language, string Target)> assignments, IEnumerable<PortalUser> users, PortalUser actor)
    {
        int sent = 0, failed = 0;
        foreach (var group in assignments.Distinct().GroupBy(x => x.UserId))
        {
            try
            {
                var user = users.SingleOrDefault(x => x.Id == group.Key && x.IsActive && x.IsApproved);
                var o = options.CurrentValue;
                if (user == null || !MailAddress.TryCreate(user.Email, out var recipient) || !o.Enabled || o.DemoMode || string.IsNullOrWhiteSpace(o.Host))
                    throw new InvalidOperationException("Recipient or live SMTP is unavailable.");
                using var message = new MailMessage();
                message.From = new MailAddress(o.FromAddress, o.FromName);
                message.To.Add(recipient);
                message.Subject = $"PMT Dashboard - Task assignment {record.RecordID}";
                var details = string.Join("\n", group.GroupBy(x => x.Language).Select(g => $"{g.Key}: {string.Join(", ", g.Select(x => x.Target))}"));
                message.Body = $"Dear {user.FullName},\n\nA task has been assigned to you.\nRecord ID: {record.RecordID}\nMilestone: {record.MilestoneName}\nDeliverable: {record.DeliverableName}\nDepartment: {record.DepartmentName}\nAssigned by: {actor.FullName} ({actor.Role})\nTarget date: {record.DeliverableTargetDate:dd-MMM-yyyy}\n\nAssigned targets by language:\n{details}\n\nPlease open PMT Dashboard and navigate to My Tasks.\n\nRegards,\nPMT Dashboard\ni-ray IT Solutions\n\nThis is an automated email.";
                using var client = new SmtpClient(o.Host, o.Port) { EnableSsl = true, UseDefaultCredentials = false, DeliveryMethod = SmtpDeliveryMethod.Network };
                if (!string.IsNullOrEmpty(o.Username)) client.Credentials = new NetworkCredential(o.Username, o.Password);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await client.SendMailAsync(message, timeout.Token);
                sent++;
            }
            catch (Exception ex)
            {
                failed++;
                logger.LogWarning("Task assignment email failed for record {RecordId}, user {UserId}: {ErrorType}", record.RecordID, group.Key, ex.GetType().Name);
            }
        }
        return sent + failed == 0 ? "" : $" Assignment emails: {sent} accepted by SMTP, {failed} failed or unavailable.";
    }
}
