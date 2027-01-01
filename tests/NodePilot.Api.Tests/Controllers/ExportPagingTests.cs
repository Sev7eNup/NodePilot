using System.Data.Common;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Api.Controllers;
using NodePilot.Api.Diagnostics;
using NodePilot.Api.Tests.TestSupport;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.TestCommons;
using Xunit;

namespace NodePilot.Api.Tests.Controllers;

/// <summary>
/// The audit and support exports read bounded pages, because a retrying execution strategy buffers
/// a whole query result. Paging must still deliver every row once, newest first.
/// </summary>
public sealed class ExportPagingTests
{
    private const int RowCount = 2_300;

    // Seven rows share each timestamp, so both page boundaries fall between equal timestamps.
    private static DateTime TimestampOf(int i) => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i / 7);

    [Fact]
    public async Task AuditExport_MoreRowsThanOnePage_WritesEveryRowOnceInOrder()
    {
        await AssertPagedExportAsync(
            db => db.AuditLog.AddRange(Enumerable.Range(0, RowCount).Select(i => new AuditLogEntry
            {
                Id = Guid.NewGuid(), Timestamp = TimestampOf(i), Action = "X",
            })),
            db => db.AuditLog.OrderByDescending(a => a.Timestamp).ThenByDescending(a => a.Id).Select(a => a.Id),
            async (db, context, audit) =>
            {
                var controller = new AuditController(db, audit) { ControllerContext = context };
                await controller.ExportStream("csv", null, null, null, null, null, null, null, CancellationToken.None);
            });
    }

    [Fact]
    public async Task SupportEventExport_MoreRowsThanOnePage_WritesEveryRowOnceInOrder()
    {
        await AssertPagedExportAsync(
            db => db.SupportEvents.AddRange(Enumerable.Range(0, RowCount).Select(i => new SupportEvent
            {
                Id = Guid.NewGuid(), Timestamp = TimestampOf(i), EventType = "X", Message = "m",
            })),
            db => db.SupportEvents.OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id).Select(e => e.Id),
            async (db, context, audit) =>
            {
                var controller = new DiagnosticsController(
                    new NoLogFiles(), db, NullLogger<DiagnosticsController>.Instance, audit) { ControllerContext = context };
                await controller.ExportEvents("csv", ct: CancellationToken.None);
            });
    }

    private static async Task AssertPagedExportAsync(
        Action<NodePilotDbContext> seed,
        Func<NodePilotDbContext, IQueryable<Guid>> expectedIds,
        Func<NodePilotDbContext, ControllerContext, CapturingAuditWriter, Task> export)
    {
        var (connection, seedDb) = TestDbFactory.CreateWithConnection();
        await using var connectionLifetime = connection;
        await using var seedLifetime = seedDb;
        seed(seedDb);
        await seedDb.SaveChangesAsync();
        var expected = await expectedIds(seedDb).ToListAsync();

        var queries = new QueryRecorder();
        await using var db = new NodePilotDbContext(new DbContextOptionsBuilder<NodePilotDbContext>()
            .UseSqlite(connection).AddInterceptors(queries).Options);
        var body = new MemoryStream();
        var http = new DefaultHttpContext();
        http.Response.Body = body;
        var audit = new CapturingAuditWriter();

        await export(db, new ControllerContext { HttpContext = http }, audit);

        Encoding.UTF8.GetString(body.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(line => Guid.Parse(line[..36]))
            .Should().Equal(expected);
        queries.Commands.Should().HaveCount(3, "2,300 rows are three pages of at most 1,000");
        queries.Commands.Should().OnlyContain(sql => sql.Contains("LIMIT"), "an unbounded query is buffered in full");
        audit.Calls.Should().ContainSingle().Which.Details.Should().Contain($"\"exported\":{RowCount}");
    }

    private sealed class QueryRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class NoLogFiles : ISupportLogFileResolver
    {
        public string Directory => "";
        public string FileSearchPattern => "*.log";
        public IReadOnlyList<string> GetCurrentDayFiles() => [];
        public IReadOnlyList<string> GetFilesForDate(DateOnly date) => [];
    }
}
