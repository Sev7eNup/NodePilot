using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using NodePilot.Api.Dtos;
using NodePilot.Core.Audit;
using NodePilot.Core.Models;
using NodePilot.Data;
using NodePilot.Api.Export;

namespace NodePilot.Api.Controllers;

/// <summary>
/// Read-only query endpoint for the compliance audit log. Admin-only, because the log records
/// user actions for accountability. No endpoint deletes entries.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = "Admin")]
[EnableRateLimiting("audit")]
public class AuditController : ControllerBase
{
    private const int ExportPageSize = 1000;

    // Upper bound on page size so a large `take` value cannot overload the database.
    // Callers reach further back with the `since`/`until` filters.
    private const int MaxTake = 500;

    private readonly NodePilotDbContext _db;
    private readonly IAuditWriter _audit;

    public AuditController(NodePilotDbContext db, IAuditWriter audit)
    {
        _db = db;
        _audit = audit;
    }

    /// <summary>
    /// Returns audit entries newest-first. All filters are optional and combined with AND.
    /// Cursor pagination uses <paramref name="afterTs"/> plus <paramref name="afterId"/>: pass
    /// the response's <c>nextCursor</c> back verbatim to fetch the next page. Pinning both
    /// timestamp and id keeps rows that share a timestamp in a deterministic order.
    /// </summary>
    /// <param name="action">Exact action code (e.g. <c>WORKFLOW_UPDATED</c>).
    /// Case-sensitive.</param>
    /// <param name="resourceType">Exact resource label (<c>Workflow</c>, <c>Machine</c>,
    /// ...).</param>
    /// <param name="resourceId">Exact resource id.</param>
    /// <param name="userId">Exact actor id.</param>
    /// <param name="ipAddress">Exact remote IP address as a string.</param>
    /// <param name="since">Only entries with Timestamp &gt;= since. A UTC offset is honoured; a
    /// value without one is read as UTC.</param>
    /// <param name="until">Only entries with Timestamp &lt; until. Same offset rule as
    /// <paramref name="since"/>.</param>
    /// <param name="afterTs">Cursor: Timestamp of the last row from the previous page.</param>
    /// <param name="afterId">Cursor: Id of the last row from the previous page. Required when
    /// afterTs is set.</param>
    /// <param name="take">Page size (default 100, max 500).</param>
    /// <param name="ct">Cancellation token forwarded to the EF query.</param>
    [HttpGet]
    public async Task<ActionResult<AuditPageResponse>> GetAll(
        [FromQuery] string? action,
        [FromQuery] string? resourceType,
        [FromQuery] Guid? resourceId,
        [FromQuery] Guid? userId,
        [FromQuery] string? ipAddress,
        [FromQuery] DateTime? since,
        [FromQuery] DateTime? until,
        [FromQuery] DateTime? afterTs,
        [FromQuery] Guid? afterId,
        [FromQuery] int take = 100,
        CancellationToken ct = default)
    {
        take = Math.Clamp(take, 1, MaxTake);
        since = AsUtcInstant(since);
        until = AsUtcInstant(until);

        var query = _db.AuditLog.AsNoTracking().AsQueryable();
        if (!string.IsNullOrEmpty(action))       query = query.Where(a => a.Action == action);
        if (!string.IsNullOrEmpty(resourceType)) query = query.Where(a => a.ResourceType == resourceType);
        if (resourceId.HasValue)                 query = query.Where(a => a.ResourceId == resourceId);
        if (userId.HasValue)                     query = query.Where(a => a.UserId == userId);
        if (!string.IsNullOrEmpty(ipAddress))    query = query.Where(a => a.IpAddress == ipAddress);
        if (since.HasValue)                      query = query.Where(a => a.Timestamp >= since.Value);
        if (until.HasValue)                      query = query.Where(a => a.Timestamp < until.Value);

        // Cursor: "give me rows strictly older than (afterTs, afterId)". The Id half is what
        // disambiguates rows that share a timestamp — without it the next page would skip or
        // double-count entries that landed in the same millisecond. afterId alone is invalid:
        // ids don't have an inherent order across the table, only within a timestamp tie.
        if (afterTs.HasValue && afterId.HasValue)
        {
            var ts = afterTs.Value;
            var id = afterId.Value;
            query = query.Where(a => a.Timestamp < ts || (a.Timestamp == ts && a.Id.CompareTo(id) < 0));
        }

        // Probe one row beyond `take` so we can tell "this page is exactly full AND nothing
        // remains" apart from "full page AND more rows behind it". Setting the cursor based
        // on rows.Count == take alone produces a phantom Load-More on the exact-full last
        // page that returns zero rows.
        var rows = await query
            .OrderByDescending(a => a.Timestamp)
            .ThenByDescending(a => a.Id)
            .Take(take + 1)
            .Select(a => new AuditEntryResponse(
                a.Id, a.Timestamp, a.UserId, a.Username, a.Action,
                a.ResourceType, a.ResourceId, a.Details, a.IpAddress))
            .ToListAsync(ct);

        AuditCursor? nextCursor = null;
        if (rows.Count > take)
        {
            // Drop the probe row before returning so the client only sees `take` results,
            // and pin the cursor to the last returned row (not the probe — that would
            // skip the probe row on the next request).
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = new AuditCursor(last.Timestamp, last.Id);
        }

        return Ok(new AuditPageResponse(rows, nextCursor));
    }

    /// <summary>
    /// Streaming bulk export — for compliance auditors who want "all activity in date range"
    /// as a single download. Unlike <see cref="GetAll"/> there's no <c>take</c> cap; the
    /// endpoint streams rows directly from the DB cursor to the response body so even a
    /// 500k-row pull doesn't materialize in memory. <paramref name="since"/>/<paramref
    /// name="until"/>
    /// are the only paging mechanism — operators are expected to use a date range, not a
    /// "fetch everything ever" call.
    /// <para>
    /// Two formats: <c>csv</c> (one row per line, RFC4180-style escaping; Details JSON is
    /// embedded as a single CSV field) and <c>ndjson</c> (one JSON object per line, ideal
    /// for piping into <c>jq</c> or SIEM ingestion pipelines).
    /// </para>
    /// </summary>
    [HttpGet("export")]
    public async Task ExportStream(
        [FromQuery] string format = "csv",
        [FromQuery] string? action = null,
        [FromQuery] string? resourceType = null,
        [FromQuery] Guid? resourceId = null,
        [FromQuery] Guid? userId = null,
        [FromQuery] string? ipAddress = null,
        [FromQuery] DateTime? since = null,
        [FromQuery] DateTime? until = null,
        CancellationToken ct = default)
    {
        var isNdjson = string.Equals(format, "ndjson", StringComparison.OrdinalIgnoreCase);
        if (!isNdjson && !string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsync($"Unsupported format '{format}'. Use 'csv' or 'ndjson'.", ct);
            return;
        }

        since = AsUtcInstant(since);
        until = AsUtcInstant(until);

        var query = _db.AuditLog.AsNoTracking().AsQueryable();
        if (!string.IsNullOrEmpty(action))       query = query.Where(a => a.Action == action);
        if (!string.IsNullOrEmpty(resourceType)) query = query.Where(a => a.ResourceType == resourceType);
        if (resourceId.HasValue)                 query = query.Where(a => a.ResourceId == resourceId);
        if (userId.HasValue)                     query = query.Where(a => a.UserId == userId);
        if (!string.IsNullOrEmpty(ipAddress))    query = query.Where(a => a.IpAddress == ipAddress);
        if (since.HasValue)                      query = query.Where(a => a.Timestamp >= since.Value);
        if (until.HasValue)                      query = query.Where(a => a.Timestamp < until.Value);

        var ts = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var filename = $"nodepilot-audit-{ts}.{(isNdjson ? "ndjson" : "csv")}";
        Response.ContentType = isNdjson ? "application/x-ndjson" : "text/csv; charset=utf-8";
        Response.Headers.ContentDisposition = $"attachment; filename=\"{filename}\"";

        await using var writer = new StreamWriter(Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        if (!isNdjson)
        {
            await writer.WriteLineAsync("Id,Timestamp,UserId,Username,Action,ResourceType,ResourceId,IpAddress,Details");
        }

        // Periodic flushes keep the client connection alive on slow links.
        var batch = 0;
        await foreach (var row in ReadPagesAsync(query, ct))
        {
            if (isNdjson)
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    id = row.Id,
                    timestamp = row.Timestamp,
                    userId = row.UserId,
                    username = row.Username,
                    action = row.Action,
                    resourceType = row.ResourceType,
                    resourceId = row.ResourceId,
                    ipAddress = row.IpAddress,
                    details = row.Details,
                }));
            }
            else
            {
                var sb = new StringBuilder(256);
                sb.Append(row.Id).Append(',')
                  .Append(row.Timestamp.ToString("O")).Append(',')
                  .Append(row.UserId?.ToString() ?? "").Append(',');
                CsvWriter.Field(sb, row.Username); sb.Append(',');
                CsvWriter.Field(sb, row.Action); sb.Append(',');
                CsvWriter.Field(sb, row.ResourceType); sb.Append(',');
                sb.Append(row.ResourceId?.ToString() ?? "").Append(',');
                CsvWriter.Field(sb, row.IpAddress); sb.Append(',');
                CsvWriter.Field(sb, row.Details);
                await writer.WriteLineAsync(sb);
            }

            if (++batch % 500 == 0)
            {
                await writer.FlushAsync(ct);
            }
        }

        await writer.FlushAsync(ct);
        await _audit.LogAsync(
            AuditActions.AuditLogExported,
            "AuditLog",
            null,
            AuditDetails.Json(
                ("format", isNdjson ? "ndjson" : "csv"),
                ("action", action),
                ("resourceType", resourceType),
                ("resourceId", resourceId),
                ("userId", userId),
                ("ipAddress", ipAddress),
                ("since", since),
                ("until", until),
                ("exported", batch)),
            ct);
    }

    // Audit timestamps are stored in UTC. A value with an offset is converted to that instant;
    // one without an offset carries no zone and is taken as UTC.
    private static DateTime? AsUtcInstant(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Utc } utc => utc,
        { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
        { } unspecified => DateTime.SpecifyKind(unspecified, DateTimeKind.Utc),
    };

    /// <summary>
    /// Reads the filtered rows newest first, one page at a time. The retrying execution strategies
    /// buffer a whole query result in memory, so an unpaged query would load the full export.
    /// </summary>
    private static async IAsyncEnumerable<AuditLogEntry> ReadPagesAsync(
        IQueryable<AuditLogEntry> filtered, [EnumeratorCancellation] CancellationToken ct)
    {
        var next = filtered;
        while (true)
        {
            var page = await next.OrderByDescending(a => a.Timestamp).ThenByDescending(a => a.Id)
                .Take(ExportPageSize).ToListAsync(ct);
            foreach (var row in page) yield return row;
            if (page.Count < ExportPageSize) yield break;

            var (ts, id) = (page[^1].Timestamp, page[^1].Id);
            next = filtered.Where(a => a.Timestamp <= ts
                && (a.Timestamp < ts || a.Id.CompareTo(id) < 0));
        }
    }
}
