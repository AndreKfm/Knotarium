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
using Knotarium.Features.Execution;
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

        var localSeven = new DateTimeOffset(2026, 12, 24, 7, 0, 0, TimeSpan.FromHours(1));
        Assert.Equal(1, await ExecuteAsync("UPDATE Schedules SET NextFireAtUtc = $p0", LegacyBinary(localSeven)));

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

    [Fact]
    public async Task Slot_claimed_before_the_upgrade_does_not_run_again_after_it()
    {
        // An earlier version ran the 07:00 New York slot (12:00 UTC) at 07:00 UTC, five hours early.
        var workflowId = await SyncAsync("America/New_York", new FixedTimeProvider(Utc("2026-12-24T06:30:00Z")));
        var slot = new DateTimeOffset(2026, 12, 24, 7, 0, 0, TimeSpan.FromHours(-5));
        await SeedClaimAsync(LegacyBinary(slot));

        await using (var context = CreateContext())
        {
            Assert.Equal(1, await StartupInitializer.NormalizeScheduleTimestampsAsync(context));
        }

        // Saving the workflow after the upgrade computes the same slot again.
        await SyncAsync("America/New_York", new FixedTimeProvider(Utc("2026-12-24T08:00:00Z")), workflowId);

        await using (var context = CreateContext())
        {
            var now = new FixedTimeProvider(Utc("2026-12-24T12:00:05Z"));
            await new ScheduleEvaluationService(
                new DbScheduleStore(context),
                new WorkflowEnqueueService(
                    context,
                    new WorkflowExecutionQueue(),
                    new ActiveWorkflowVersionService(context, now),
                    now,
                    NullLogger<WorkflowEnqueueService>.Instance),
                now,
                NullLogger<ScheduleEvaluationService>.Instance).EvaluateActiveSchedulesAsync();
        }

        await using var verification = CreateContext();
        Assert.Equal(slot, Assert.Single(await verification.ScheduleFires.ToListAsync()).PlannedFireAtUtc);
        Assert.Equal(Utc("2026-12-25T12:00:00Z"), (await verification.Schedules.SingleAsync()).NextFireAtUtc);
    }

    [Fact]
    public async Task Repair_keeps_every_claim_when_two_rows_stand_for_the_same_slot()
    {
        await SyncAsync("America/New_York", new FixedTimeProvider(Utc("2026-12-24T06:30:00Z")));
        var slot = new DateTimeOffset(2026, 12, 24, 7, 0, 0, TimeSpan.FromHours(-5));
        await SeedClaimAsync(LegacyBinary(slot));
        await SeedClaimAsync(LegacyBinary(slot.ToUniversalTime()));

        await using (var context = CreateContext())
        {
            await StartupInitializer.NormalizeScheduleTimestampsAsync(context);
        }

        await using var verification = CreateContext();
        var claims = await verification.ScheduleFires.ToListAsync();
        Assert.Equal(2, claims.Count);
        Assert.All(claims, claim => Assert.Equal(slot, claim.PlannedFireAtUtc));
        Assert.Single(claims, claim => claim.PlannedFireAtUtc.Offset == TimeSpan.Zero);
    }

    /// <summary>What 1.0.1 and earlier stored: local clock ticks plus the offset in minutes.</summary>
    private static long LegacyBinary(DateTimeOffset value)
        => ((value.Ticks / 1000) << 11) | ((long)value.Offset.TotalMinutes & 0x7FF);

    private async Task SeedClaimAsync(long plannedFireAt)
    {
        await using var context = CreateContext();
        var fire = new ScheduleFire
        {
            Id = Guid.NewGuid(),
            ScheduleId = (await context.Schedules.SingleAsync()).Id,
            PlannedFireAtUtc = DateTimeOffset.UnixEpoch,
            FiredAtUtc = Utc("2026-12-24T07:00:05Z"),
            Status = ScheduleFireStatus.ExecutionCreated,
        };
        context.ScheduleFires.Add(fire);
        await context.SaveChangesAsync();
        Assert.Equal(1, await ExecuteAsync(
            "UPDATE ScheduleFires SET PlannedFireAtUtc = $p0 WHERE PlannedFireAtUtc = $p1",
            plannedFireAt,
            LegacyBinary(DateTimeOffset.UnixEpoch)));
    }

    private async Task<int> ExecuteAsync(string sql, params long[] values)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < values.Length; i++)
        {
            command.Parameters.AddWithValue($"$p{i}", values[i]);
        }

        return await command.ExecuteNonQueryAsync();
    }

    private async Task<WorkflowDefinitionId> SyncAsync(string timeZoneId, TimeProvider time, WorkflowDefinitionId? workflowId = null)
    {
        var workflow = new WorkflowDefinition(
            workflowId ?? WorkflowDefinitionId.New(),
            "daily",
            [new NodeDefinition(new NodeId("schedule"), "scheduler", new Dictionary<string, object>
            {
                ["cronExpression"] = "0 7 * * *",
                ["timezoneId"] = timeZoneId,
            })],
            []);

        await using var context = CreateContext();
        await new WorkflowScheduleSynchronizer(context, time).SyncAsync(workflow);
        return workflow.Id;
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
