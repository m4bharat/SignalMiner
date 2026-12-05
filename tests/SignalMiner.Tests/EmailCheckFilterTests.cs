using Microsoft.EntityFrameworkCore;
using Npgsql;
using SignalMiner.Application;
using SignalMiner.Domain;
using SignalMiner.Infrastructure;
using Xunit;

namespace SignalMiner.Tests;

public sealed class EmailCheckFilterTests
{
    [SafetyDatabaseFact]
    public async Task CheckFilterMatchesLabelsCountsAndOtherFilters()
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
            Lead Lead(string? email, string status = "not_checked", bool verified = false) =>
                new() { PublicEmail = email, EmailVerificationStatus = status, IsEmailVerified = verified };
            var invalid = Lead("invalid@example.com", "invalid");
            invalid.OutreachEvents.Add(new OutreachEvent { Type = OutreachEventType.ManualEmailSent });
            var groups = new Dictionary<EmailCheckStatus, Lead[]>
            {
                [EmailCheckStatus.Verified] = [Lead("verified@example.com", "valid", true)],
                [EmailCheckStatus.Invalid] = [invalid],
                [EmailCheckStatus.CouldNotVerify] = [Lead("unknown@example.com", "unknown"), Lead("catchall@example.com", "catch-all"), Lead("unavailable@example.com", "unavailable")],
                [EmailCheckStatus.Blocked] = [Lead("blocked@example.com", "do_not_mail")],
                [EmailCheckStatus.NotChecked] = [Lead("new@example.com"), Lead("legacy@example.com", "")],
                [EmailCheckStatus.NoEmail] = [Lead(null), Lead("   "), Lead(null, "valid", true)]
            };
            db.Leads.AddRange(groups.Values.SelectMany(group => group));
            await db.SaveChangesAsync();
            var repository = new LeadRepository(db);
            var request = new LeadSearchRequest(null, null, null, null, null, null, null, null, null, PageSize: 100);
            foreach (var (status, expected) in groups)
            {
                var result = await repository.SearchAsync(request with { EmailCheck = status }, default);
                Assert.Equal(expected.Length, result.Total);
                Assert.Equal(expected.Select(lead => lead.Id).Order(), result.Items.Select(lead => lead.Id).Order());
                Assert.All(result.Items, lead => Assert.Equal(status, LeadEmailCheck.From(lead)));
            }
            Assert.Equal(11, (await repository.SearchAsync(request, default)).Total);
            Assert.Equal(3, (await repository.SearchAsync(request with { EmailCheck = EmailCheckStatus.NoEmail, HasEmail = false }, default)).Total);
            var page = await repository.SearchAsync(request with { EmailCheck = EmailCheckStatus.CouldNotVerify, Page = 2, PageSize = 1 }, default);
            Assert.Equal(3, page.Total); Assert.Single(page.Items);
            var combined = await repository.SearchAsync(request with { EmailCheck = EmailCheckStatus.Invalid, EmailSendStatus = EmailSendStatus.Sent }, default);
            Assert.Equal(invalid.Id, Assert.Single(combined.Items).Id);
        }
        finally
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(schema, @"^safety_test_[a-f0-9]{32}$")) throw new InvalidOperationException();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin); await drop.ExecuteNonQueryAsync();
        }
    }
}
