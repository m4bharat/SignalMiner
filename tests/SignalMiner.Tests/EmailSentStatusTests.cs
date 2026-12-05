using Microsoft.EntityFrameworkCore;
using Npgsql;
using SignalMiner.Api.Dtos;
using SignalMiner.Application;
using SignalMiner.Domain;
using SignalMiner.Infrastructure;
using Xunit;

namespace SignalMiner.Tests;

public sealed class EmailSentStatusTests
{
    [Theory]
    [InlineData(ContactStatus.Contacted, OutreachEventType.Note, false)]
    [InlineData(ContactStatus.NotContacted, OutreachEventType.ManualEmailPrepared, false)]
    [InlineData(ContactStatus.Replied, OutreachEventType.ManualEmailSent, true)]
    public void SentStatusDependsOnNonTestSubmissionHistory(ContactStatus contactStatus, OutreachEventType eventType, bool sent)
    {
        var lead = new Lead { ContactStatus = contactStatus };
        lead.OutreachEvents.Add(new OutreachEvent { Type = eventType });
        Assert.Equal(sent, LeadDto.From(lead).HasSentEmail);
    }

    [Theory]
    [InlineData("not_checked", false, false, false, EmailSendStatus.NotSent)]
    [InlineData("invalid", false, true, false, EmailSendStatus.InvalidEmail)]
    [InlineData("unknown", false, false, false, EmailSendStatus.Failed)]
    [InlineData("catch-all", false, false, false, EmailSendStatus.Failed)]
    [InlineData("unavailable", false, false, false, EmailSendStatus.Failed)]
    [InlineData("valid", true, true, false, EmailSendStatus.Failed)]
    [InlineData("valid", true, false, false, EmailSendStatus.NotSent)]
    [InlineData("invalid", false, true, true, EmailSendStatus.Sent)]
    public void FourStatusesKeepUnknownSeparateFromInvalid(string verification, bool verified, bool failed, bool sent, EmailSendStatus expected)
    {
        var lead = new Lead { EmailVerificationStatus = verification, IsEmailVerified = verified };
        if (failed) lead.OutreachEvents.Add(new OutreachEvent { Type = OutreachEventType.ManualEmailFailed, Body = "Failure details" });
        if (sent) lead.OutreachEvents.Add(new OutreachEvent { Type = OutreachEventType.ManualEmailSent });
        var dto = LeadDto.From(lead);
        Assert.Equal(expected, dto.EmailSendStatus);
        if (failed) Assert.Contains(dto.EmailLogs, log => log.Kind == "Failed" && log.Log == "Failure details" && !log.IsTest);
    }

    [SafetyDatabaseFact]
    public async Task FilterUsesSubmissionHistoryBeforeCountingAndPaging()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SIGNALMINER_TEST_DB"));
        var schema = "safety_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            connection.SearchPath = schema;
            await using var db = new SignalMinerDbContext(new DbContextOptionsBuilder<SignalMinerDbContext>().UseNpgsql(connection.ConnectionString).Options);
            await db.Database.MigrateAsync();
            var sent = new Lead { DisplayName = "Sent and replied", ContactStatus = ContactStatus.Replied };
            sent.OutreachEvents.Add(new OutreachEvent { Type = OutreachEventType.ManualEmailSent });
            sent.OutreachEvents.Add(new OutreachEvent { Type = OutreachEventType.ManualEmailFailed });
            sent.OutreachEvents.Add(new OutreachEvent { Type = OutreachEventType.ManualEmailSent });
            var testOnly = new Lead { DisplayName = "Test only" };
            testOnly.OutreachEvents.Add(new OutreachEvent { Type = OutreachEventType.ManualEmailPrepared });
            var manuallyContacted = new Lead { DisplayName = "Manually contacted", ContactStatus = ContactStatus.Contacted };
            var uncertain = new Lead { DisplayName = "Uncertain attempt" };
            uncertain.OutreachEvents.Add(new OutreachEvent { Type = OutreachEventType.Note,
                Body = "Email submission failed or is uncertain; no automatic retry. Previous failure" });
            var invalid = new Lead { DisplayName = "Invalid address", EmailVerificationStatus = "invalid" };
            invalid.OutreachEvents.Add(new OutreachEvent { Type = OutreachEventType.ManualEmailFailed });
            var unknown = new Lead { DisplayName = "Unknown verification", EmailVerificationStatus = "unknown" };
            var failed = new Lead { DisplayName = "SMTP failed", EmailVerificationStatus = "valid", IsEmailVerified = true };
            failed.OutreachEvents.Add(new OutreachEvent { Type = OutreachEventType.ManualEmailFailed });
            db.Leads.AddRange(sent, testOnly, manuallyContacted, uncertain, invalid, unknown, failed);
            db.EmailSubmissions.Add(new EmailSubmission { LeadId = uncertain.Id, Status = EmailSubmissionStatus.Uncertain });
            await db.SaveChangesAsync();
            var repository = new LeadRepository(db);
            var request = new LeadSearchRequest(null, null, null, null, null, null, null, null, null,
                PageSize: 1, SortBy: "name", HasSentEmail: true);
            var sentResult = await repository.SearchAsync(request, default);
            Assert.Equal(1, sentResult.Total);
            Assert.Equal(sent.Id, Assert.Single(sentResult.Items).Id);
            Assert.True(LeadDto.From(sentResult.Items[0]).HasSentEmail);
            var notSentResult = await repository.SearchAsync(request with { HasSentEmail = false, Page = 2 }, default);
            Assert.Equal(6, notSentResult.Total);
            Assert.Equal(manuallyContacted.Id, Assert.Single(notSentResult.Items).Id);
            Assert.False(LeadDto.From(notSentResult.Items[0]).HasSentEmail);
            Assert.Equal(7, (await repository.SearchAsync(request with { HasSentEmail = null }, default)).Total);
            foreach (var status in Enum.GetValues<EmailSendStatus>())
            {
                var filtered = await repository.SearchAsync(request with { HasSentEmail = null, EmailSendStatus = status, PageSize = 10 }, default);
                Assert.Equal(status switch { EmailSendStatus.Sent => 1, EmailSendStatus.InvalidEmail => 1, EmailSendStatus.Failed => 3, _ => 2 }, filtered.Total);
                Assert.All(filtered.Items, lead => Assert.Equal(status, LeadDto.From(lead).EmailSendStatus));
            }
            var failedPage = await repository.SearchAsync(request with { HasSentEmail = null, EmailSendStatus = EmailSendStatus.Failed, Page = 2 }, default);
            Assert.Equal(3, failedPage.Total);
            Assert.Single(failedPage.Items);
            Assert.Equal(EmailSendStatus.Failed, LeadDto.From(failedPage.Items[0]).EmailSendStatus);
        }
        finally
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(schema, @"^safety_test_[a-f0-9]{32}$")) throw new InvalidOperationException();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin); await drop.ExecuteNonQueryAsync();
        }
    }
}
