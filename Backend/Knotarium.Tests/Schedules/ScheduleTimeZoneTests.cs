// Copyright 2026 Andre Kaufmann
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Knotarium.Api.Services;
using Knotarium.Core.Contracts;
using Knotarium.Core.Domain;
using Knotarium.Features.Schedules;
using Knotarium.Infrastructure.Persistence;
using Xunit;

namespace Knotarium.Tests.Schedules;

/// <summary>
/// Schedules outside UTC, through the real synchronizer, store and SQLite column. The cron library returns
/// occurrences carrying the zone's own offset; the stored form must still compare correctly with "now" in UTC.
/// </summary>
public sealed class ScheduleTimeZoneTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public ScheduleTimeZoneTests()
    {
        _connection.Open();
        using var context = CreateContext();
        context.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    [Theory]
    [InlineData("UTC", "2026-12-24T00:30:00Z", "2026-12-24T07:00:00Z")]
    [InlineData("Europe/Berlin", "2026-12-24T00:30:00Z", "2026-12-24T06:00:00Z")]
    [InlineData("Europe/Berlin", "2026-07-01T00:30:00Z", "2026-07-01T05:00:00Z")]
    [InlineData("America/New_York", "2026-12-24T06:30:00Z", "2026-12-24T12:00:00Z")]
    [InlineData("Asia/Kolkata", "2026-12-24T00:30:00Z", "2026-12-24T01:30:00Z")]
    public async Task Daily_schedule_fires_at_seven_local_time_and_not_before(string timeZoneId, string savedAt, string expectedFire)
    {
        var expected = Utc(expectedFire);
        var time = new FixedTimeProvider(Utc(savedAt));
        await SyncAsync(timeZoneId, time);

        // Every quarter hour until just before the slot: nothing may fire early.
        for (var at = Utc(savedAt); at < expected; at = at.AddMinutes(15))
        {
            Assert.Empty(await EvaluateAsync(at));
        }

        var fired = Assert.Single(await EvaluateAsync(expected.AddSeconds(5)));
        Assert.Equal(expected, fired);
    }

    [Fact]
    public async Task Startup_repairs_schedules_stored_with_a_local_offset_by_earlier_versions()
    {
        await SyncAsync("Europe/Berlin", new FixedTimeProvider(Utc("2026-12-24T00:30:00Z")));

        // What 1.0.1 and earlier wrote for 07:00 in Berlin: local clock ticks plus a 60-minute offset.
        var localSeven = new DateTimeOffset(2026, 12, 24, 7, 0, 0, TimeSpan.FromHours(1));
        await using (var command = _connection.CreateCommand())
        {
            command.CommandText = "UPDATE Schedules SET NextFireAtUtc = $value";
            command.Parameters.AddWithValue("$value", ((localSeven.Ticks / 1000) << 11) | 60);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var due = Utc("2026-12-24T06:00:05Z");
        Assert.Empty(await EvaluateAsync(due));   // the legacy row is missed ...

        await using (var context = CreateContext())
        {
            Assert.Equal(1, await StartupInitializer.NormalizeScheduleTimestampsAsync(context));
        }
        await using (var context = CreateContext())
        {
            Assert.Equal(0, await StartupInitializer.NormalizeScheduleTimestampsAsync(context));
        }

        Assert.Equal(localSeven, Assert.Single(await EvaluateAsync(due)));   // ... and fires once repaired.
    }

    private async Task SyncAsync(string timeZoneId, TimeProvider time)
    {
        var workflow = new WorkflowDefinition(
            WorkflowDefinitionId.New(),
            "daily",
            [new NodeDefinition(new NodeId("schedule"), "scheduler", new Dictionary<string, object>
            {
                ["cronExpression"] = "0 7 * * *",
                ["timezoneId"] = timeZoneId,
            })],
            []);

        await using var context = CreateContext();
        await new WorkflowScheduleSynchronizer(context, time).SyncAsync(workflow);
    }

    /// <summary>Evaluates once at <paramref name="now"/> and returns the slots that were claimed.</summary>
    private async Task<List<DateTimeOffset>> EvaluateAsync(DateTimeOffset now)
    {
        var enqueue = new RecordingEnqueueService();
        await using var context = CreateContext();
        await new ScheduleEvaluationService(
            new DbScheduleStore(context),
            enqueue,
            new FixedTimeProvider(now),
            NullLogger<ScheduleEvaluationService>.Instance).EvaluateActiveSchedulesAsync();
        return enqueue.Planned;
    }

    private AppDbContext CreateContext()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);

    private static DateTimeOffset Utc(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class RecordingEnqueueService : IWorkflowEnqueueService
    {
        public List<DateTimeOffset> Planned { get; } = [];

        public Task<ScheduleEnqueueResult> ClaimAndEnqueueScheduleAsync(
            Guid scheduleId,
            DateTimeOffset plannedFireAtUtc,
            DateTimeOffset nextFireAtUtc,
            CancellationToken cancellationToken = default)
        {
            Planned.Add(plannedFireAtUtc);
            return Task.FromResult(ScheduleEnqueueResult.Enqueued);
        }
    }
}
