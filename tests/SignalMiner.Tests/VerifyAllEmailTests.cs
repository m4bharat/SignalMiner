using Microsoft.EntityFrameworkCore;
using Npgsql;
using SignalMiner.Application;
using SignalMiner.Domain;
using SignalMiner.Infrastructure;
using Xunit;

namespace SignalMiner.Tests;

public sealed class VerifyAllEmailTests
{
    [SafetyDatabaseFact]
    public async Task VerificationOnlyPersistsOutcomesWithoutSendingOrChangingOutreach()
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
            var valid = new Lead { PublicEmail = " VALID@example.com ", ContactStatus = ContactStatus.Replied };
            valid.OutreachEvents.Add(new OutreachEvent { Type = OutreachEventType.ManualEmailSent, Body = "Prior send" });
            var invalid = new Lead { PublicEmail = "invalid@example.com" };
            var unknown = new Lead { PublicEmail = "unknown@example.com" };
            var offline = new Lead { PublicEmail = "offline@example.com", IsEmailVerified = true, EmailVerificationStatus = "valid" };
            var syntax = new Lead { PublicEmail = "bad@@example.com" };
            var changed = new Lead { PublicEmail = "changed@example.com" };
            db.Leads.AddRange(valid, invalid, unknown, offline, syntax, changed, new Lead(), new Lead { PublicEmail = "   " });
            db.Leads.AddRange(Enumerable.Range(0, 105).Select(i => new Lead { PublicEmail = $"page{i}@example.com" }));
            await db.SaveChangesAsync();
            var verifier = new CallbackVerifier(async (email, token) =>
            {
                if (email == "offline@example.com") throw new ManualEmailException("Unavailable", 503);
                if (email == "changed@example.com")
                    await db.Leads.Where(lead => lead.Id == changed.Id).ExecuteUpdateAsync(set => set.SetProperty(lead => lead.PublicEmail, "new@example.com"), token);
                return email.StartsWith("invalid") ? new("invalid", "mailbox_not_found") :
                    email.StartsWith("unknown") ? new("unknown", "smtp_greeting_rejected") : new("valid", "mailbox_accepted");
            });
            var service = new LeadEmailVerificationService(db, verifier);
            var targets = await service.GetTargetsAsync(default);
            Assert.Equal(111, targets.Count); // all pages, no blank addresses
            Assert.Contains(targets, target => target.LeadId == valid.Id && target.Email == valid.PublicEmail);
            var good = await service.VerifyAsync(valid.Id, valid.PublicEmail!, default);
            Assert.True(good.Lead.IsEmailVerified);
            Assert.Equal("valid", good.Lead.EmailVerificationStatus);
            Assert.NotNull(good.Lead.EmailVerificationCheckedAt);
            Assert.Equal(ContactStatus.Replied, good.Lead.ContactStatus);
            Assert.Equal(OutreachEventType.ManualEmailSent, Assert.Single(good.Lead.OutreachEvents).Type);
            Assert.Contains("valid@example.com", verifier.Calls);
            var bad = await service.VerifyAsync(invalid.Id, invalid.PublicEmail!, default);
            Assert.False(bad.Lead.IsEmailVerified); Assert.Equal("invalid", bad.Lead.EmailVerificationStatus);
            var uncertain = await service.VerifyAsync(unknown.Id, unknown.PublicEmail!, default);
            Assert.False(uncertain.Lead.IsEmailVerified); Assert.Equal("unknown", uncertain.Lead.EmailVerificationStatus);
            var malformed = await service.VerifyAsync(syntax.Id, syntax.PublicEmail!, default);
            Assert.Equal("invalid", malformed.Lead.EmailVerificationStatus);
            Assert.DoesNotContain(syntax.PublicEmail!, verifier.Calls);
            var unavailable = await service.VerifyAsync(offline.Id, offline.PublicEmail!, default);
            Assert.True(unavailable.ServiceUnavailable);
            Assert.False(unavailable.Lead.IsEmailVerified); Assert.Equal("unavailable", unavailable.Lead.EmailVerificationStatus);
            var mismatch = await Assert.ThrowsAsync<ManualEmailException>(() => service.VerifyAsync(valid.Id, "other@example.com", default));
            Assert.Equal(409, mismatch.StatusCode); Assert.DoesNotContain("other@example.com", verifier.Calls);
            var race = await Assert.ThrowsAsync<ManualEmailException>(() => service.VerifyAsync(changed.Id, changed.PublicEmail!, default));
            Assert.Equal(409, race.StatusCode);
            var unchangedResult = await db.Leads.AsNoTracking().SingleAsync(lead => lead.Id == changed.Id);
            Assert.Equal("new@example.com", unchangedResult.PublicEmail);
            Assert.Equal("not_checked", unchangedResult.EmailVerificationStatus);
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.VerifyAsync(unknown.Id, unknown.PublicEmail!, cancelled.Token));
            Assert.Equal(0, await db.EmailSubmissions.CountAsync());
            Assert.Equal(1, await db.OutreachEvents.CountAsync());
            Assert.Equal(ContactStatus.NotContacted, (await db.Leads.AsNoTracking().SingleAsync(lead => lead.Id == invalid.Id)).ContactStatus);
        }
        finally
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(schema, @"^safety_test_[a-f0-9]{32}$")) throw new InvalidOperationException();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin); await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class CallbackVerifier(Func<string, CancellationToken, Task<EmailVerificationResult>> check) : IEmailVerifier
    {
        public List<string> Calls { get; } = [];
        public Task<EmailVerificationResult> VerifyAsync(string email, CancellationToken token) { Calls.Add(email); return check(email, token); }
    }
}
