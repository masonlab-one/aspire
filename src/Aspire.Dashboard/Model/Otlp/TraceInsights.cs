// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model;

namespace Aspire.Dashboard.Model.Otlp;

/// <summary>
/// A query that runs several times in one trace, a likely N+1 pattern.
/// </summary>
/// <param name="Resource">The resource that sent the query.</param>
/// <param name="QueryText">The query text, from <c>db.query.text</c> or <c>db.statement</c>.</param>
/// <param name="Count">How many database calls in the trace sent this query.</param>
public sealed record RepeatedQuery(OtlpResource Resource, string QueryText, int Count);

/// <summary>
/// A summary of one trace: database calls, errors and repeated queries.
/// </summary>
public sealed class TraceInsights
{
    /// <summary>
    /// The number of times the same query must run in one trace before it is reported as repeated.
    /// </summary>
    public const int RepeatedQueryThreshold = 5;

    public required int DatabaseCallCount { get; init; }

    /// <summary>
    /// The sum of the durations of the database calls. Calls that run in parallel are each counted in full.
    /// </summary>
    public required TimeSpan DatabaseCallDuration { get; init; }

    public required int ErrorSpanCount { get; init; }
    public required int ExceptionEventCount { get; init; }

    /// <summary>
    /// Queries that ran at least <see cref="RepeatedQueryThreshold"/> times, most frequent first.
    /// </summary>
    public required IReadOnlyList<RepeatedQuery> RepeatedQueries { get; init; }

    public static TraceInsights Create(OtlpTrace trace, int repeatedQueryThreshold = RepeatedQueryThreshold)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(repeatedQueryThreshold, 2);

        var databaseCallCount = 0;
        var databaseCallDuration = TimeSpan.Zero;
        var errorSpanCount = 0;
        var exceptionEventCount = 0;
        var queryCounts = new Dictionary<(OtlpResource Resource, string QueryText), int>();

        foreach (var span in trace.Spans)
        {
            if (span.Status == OtlpSpanStatusCode.Error)
            {
                errorSpanCount++;
            }

            foreach (var spanEvent in span.Events)
            {
                if (spanEvent.Name == ExceptionEventName)
                {
                    exceptionEventCount++;
                }
            }

            // A client library can wrap a driver that also reports a database span, for example
            // an ORM span with an ADO.NET span under it. Count only the outermost one, so one call is counted once.
            if (!IsDatabaseSpan(span) || span.GetParentSpan() is { } parent && IsDatabaseSpan(parent))
            {
                continue;
            }

            databaseCallCount++;
            if (span.EndTime > span.StartTime)
            {
                databaseCallDuration += span.Duration;
            }

            if (GetQueryText(span) is { } queryText)
            {
                var key = (span.Source.Resource, queryText);
                queryCounts[key] = queryCounts.GetValueOrDefault(key) + 1;
            }
        }

        var repeatedQueries = queryCounts
            .Where(q => q.Value >= repeatedQueryThreshold)
            .OrderByDescending(q => q.Value)
            .ThenBy(q => q.Key.QueryText, StringComparer.Ordinal)
            .Select(q => new RepeatedQuery(q.Key.Resource, q.Key.QueryText, q.Value))
            .ToList();

        return new TraceInsights
        {
            DatabaseCallCount = databaseCallCount,
            DatabaseCallDuration = databaseCallDuration,
            ErrorSpanCount = errorSpanCount,
            ExceptionEventCount = exceptionEventCount,
            RepeatedQueries = repeatedQueries
        };
    }

    // https://opentelemetry.io/docs/specs/semconv/exceptions/exceptions-spans/
    private const string ExceptionEventName = "exception";

    // https://opentelemetry.io/docs/specs/semconv/database/database-spans/
    private static bool IsDatabaseSpan(OtlpSpan span) =>
        !string.IsNullOrEmpty(span.Attributes.GetValue("db.system.name")) ||
        !string.IsNullOrEmpty(span.Attributes.GetValue("db.system"));

    private static string? GetQueryText(OtlpSpan span)
    {
        var queryText = span.Attributes.GetValue("db.query.text");
        if (string.IsNullOrWhiteSpace(queryText))
        {
            // Deprecated attribute, still sent by older instrumentation.
            queryText = span.Attributes.GetValue("db.statement");
        }

        return string.IsNullOrWhiteSpace(queryText) ? null : queryText.Trim();
    }
}
