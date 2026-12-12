// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Tests.Shared.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Aspire.Dashboard.Tests.Model;

public sealed class TraceInsightsTests
{
    private static readonly DateTime s_start = new(2001, 1, 1, 1, 1, 1, DateTimeKind.Utc);

    private readonly OtlpContext _context = new() { Logger = NullLogger.Instance, Options = new() };

    [Fact]
    public void Create_NoDatabaseSpans_ReturnsZeroCounts()
    {
        var (trace, app, scope) = CreateTrace();
        trace.AddSpan(TelemetryTestHelpers.CreateOtlpSpan(app, trace, scope, spanId: "1", parentSpanId: null, startDate: s_start, endDate: s_start.AddMilliseconds(10)));

        var insights = TraceInsights.Create(trace);

        Assert.Equal(0, insights.DatabaseCallCount);
        Assert.Equal(TimeSpan.Zero, insights.DatabaseCallDuration);
        Assert.Equal(0, insights.ErrorSpanCount);
        Assert.Equal(0, insights.ExceptionEventCount);
        Assert.Empty(insights.RepeatedQueries);
    }

    [Fact]
    public void Create_DatabaseSpans_CountsCallsAndSumsDuration()
    {
        var (trace, app, scope) = CreateTrace();
        trace.AddSpan(TelemetryTestHelpers.CreateOtlpSpan(app, trace, scope, spanId: "1", parentSpanId: null, startDate: s_start, endDate: s_start.AddMilliseconds(100)));
        trace.AddSpan(CreateDbSpan(trace, app, scope, "2", "1", "SELECT 1", durationMs: 10, systemAttribute: "db.system.name"));
        trace.AddSpan(CreateDbSpan(trace, app, scope, "3", "1", "SELECT 2", durationMs: 20, systemAttribute: "db.system"));

        var insights = TraceInsights.Create(trace);

        Assert.Equal(2, insights.DatabaseCallCount);
        Assert.Equal(TimeSpan.FromMilliseconds(30), insights.DatabaseCallDuration);
    }

    [Fact]
    public void Create_NestedDatabaseSpans_CountsOuterSpanOnly()
    {
        var (trace, app, scope) = CreateTrace();
        trace.AddSpan(TelemetryTestHelpers.CreateOtlpSpan(app, trace, scope, spanId: "1", parentSpanId: null, startDate: s_start, endDate: s_start.AddMilliseconds(100)));
        trace.AddSpan(CreateDbSpan(trace, app, scope, "2", "1", "SELECT 1", durationMs: 20));
        trace.AddSpan(CreateDbSpan(trace, app, scope, "3", "2", "SELECT 1", durationMs: 15));

        var insights = TraceInsights.Create(trace);

        Assert.Equal(1, insights.DatabaseCallCount);
        Assert.Equal(TimeSpan.FromMilliseconds(20), insights.DatabaseCallDuration);
    }

    [Fact]
    public void Create_SameQueryAtThreshold_ReportsRepeatedQuery()
    {
        var (trace, app, scope) = CreateTrace();
        trace.AddSpan(TelemetryTestHelpers.CreateOtlpSpan(app, trace, scope, spanId: "1", parentSpanId: null, startDate: s_start, endDate: s_start.AddMilliseconds(100)));
        for (var i = 0; i < TraceInsights.RepeatedQueryThreshold; i++)
        {
            trace.AddSpan(CreateDbSpan(trace, app, scope, $"q{i}", "1", "SELECT * FROM orders WHERE id = @id", durationMs: 1, offsetMs: i));
        }
        trace.AddSpan(CreateDbSpan(trace, app, scope, "other", "1", "SELECT * FROM customers", durationMs: 1));

        var insights = TraceInsights.Create(trace);

        var repeated = Assert.Single(insights.RepeatedQueries);
        Assert.Equal("SELECT * FROM orders WHERE id = @id", repeated.QueryText);
        Assert.Equal(TraceInsights.RepeatedQueryThreshold, repeated.Count);
        Assert.Same(app, repeated.Resource);
    }

    [Fact]
    public void Create_SameQueryBelowThreshold_DoesNotReportRepeatedQuery()
    {
        var (trace, app, scope) = CreateTrace();
        trace.AddSpan(TelemetryTestHelpers.CreateOtlpSpan(app, trace, scope, spanId: "1", parentSpanId: null, startDate: s_start, endDate: s_start.AddMilliseconds(100)));
        for (var i = 0; i < TraceInsights.RepeatedQueryThreshold - 1; i++)
        {
            trace.AddSpan(CreateDbSpan(trace, app, scope, $"q{i}", "1", "SELECT 1", durationMs: 1, offsetMs: i));
        }

        var insights = TraceInsights.Create(trace);

        Assert.Empty(insights.RepeatedQueries);
    }

    [Fact]
    public void Create_SameQueryFromDifferentResources_CountedSeparately()
    {
        var (trace, app1, scope) = CreateTrace();
        var app2 = new OtlpResource("app2", "instance", uninstrumentedPeer: false, _context);
        trace.AddSpan(TelemetryTestHelpers.CreateOtlpSpan(app1, trace, scope, spanId: "1", parentSpanId: null, startDate: s_start, endDate: s_start.AddMilliseconds(100)));
        for (var i = 0; i < 3; i++)
        {
            trace.AddSpan(CreateDbSpan(trace, app1, scope, $"a{i}", "1", "SELECT 1", durationMs: 1, offsetMs: i));
            trace.AddSpan(CreateDbSpan(trace, app2, scope, $"b{i}", "1", "SELECT 1", durationMs: 1, offsetMs: i));
        }

        var insights = TraceInsights.Create(trace);

        Assert.Empty(insights.RepeatedQueries);
    }

    [Fact]
    public void Create_DeprecatedStatementAttribute_UsedForQueryText()
    {
        var (trace, app, scope) = CreateTrace();
        trace.AddSpan(TelemetryTestHelpers.CreateOtlpSpan(app, trace, scope, spanId: "1", parentSpanId: null, startDate: s_start, endDate: s_start.AddMilliseconds(100)));
        for (var i = 0; i < 2; i++)
        {
            trace.AddSpan(TelemetryTestHelpers.CreateOtlpSpan(app, trace, scope, spanId: $"q{i}", parentSpanId: "1", startDate: s_start.AddMilliseconds(i), endDate: s_start.AddMilliseconds(i + 1),
                attributes: [new("db.system", "postgresql"), new("db.statement", "SELECT 1")]));
        }

        var insights = TraceInsights.Create(trace, repeatedQueryThreshold: 2);

        var repeated = Assert.Single(insights.RepeatedQueries);
        Assert.Equal("SELECT 1", repeated.QueryText);
        Assert.Equal(2, repeated.Count);
    }

    [Fact]
    public void Create_ErrorsAndExceptions_Counted()
    {
        var (trace, app, scope) = CreateTrace();
        var root = TelemetryTestHelpers.CreateOtlpSpan(app, trace, scope, spanId: "1", parentSpanId: null, startDate: s_start, endDate: s_start.AddMilliseconds(100), statusCode: OtlpSpanStatusCode.Error);
        root.Events.Add(new OtlpSpanEvent(root) { InternalId = Guid.NewGuid(), Name = "exception", Time = s_start, Attributes = [] });
        root.Events.Add(new OtlpSpanEvent(root) { InternalId = Guid.NewGuid(), Name = "exception", Time = s_start, Attributes = [] });
        root.Events.Add(new OtlpSpanEvent(root) { InternalId = Guid.NewGuid(), Name = "other", Time = s_start, Attributes = [] });
        trace.AddSpan(root);
        trace.AddSpan(TelemetryTestHelpers.CreateOtlpSpan(app, trace, scope, spanId: "2", parentSpanId: "1", startDate: s_start, endDate: s_start.AddMilliseconds(10), statusCode: OtlpSpanStatusCode.Error));
        trace.AddSpan(TelemetryTestHelpers.CreateOtlpSpan(app, trace, scope, spanId: "3", parentSpanId: "1", startDate: s_start, endDate: s_start.AddMilliseconds(10), statusCode: OtlpSpanStatusCode.Ok));

        var insights = TraceInsights.Create(trace);

        Assert.Equal(2, insights.ErrorSpanCount);
        Assert.Equal(2, insights.ExceptionEventCount);
    }

    private (OtlpTrace Trace, OtlpResource Resource, OtlpScope Scope) CreateTrace()
    {
        var app = new OtlpResource("app1", "instance", uninstrumentedPeer: false, _context);
        var trace = new OtlpTrace(new byte[] { 1, 2, 3 }, DateTime.MinValue);
        var scope = TelemetryTestHelpers.CreateOtlpScope(_context);
        return (trace, app, scope);
    }

    private static OtlpSpan CreateDbSpan(OtlpTrace trace, OtlpResource app, OtlpScope scope, string spanId, string parentSpanId, string query, int durationMs, int offsetMs = 0, string systemAttribute = "db.system.name")
    {
        var start = s_start.AddMilliseconds(offsetMs);
        return TelemetryTestHelpers.CreateOtlpSpan(app, trace, scope, spanId: spanId, parentSpanId: parentSpanId, startDate: start, endDate: start.AddMilliseconds(durationMs),
            attributes: [new(systemAttribute, "postgresql"), new("db.query.text", query)], kind: OtlpSpanKind.Client);
    }
}
