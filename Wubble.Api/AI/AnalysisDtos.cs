namespace Wubble.Api.AI;

public sealed record AnalysisPeriod(DateTimeOffset From, DateTimeOffset To);
public sealed record RunStatistics(int TotalRuns, int SuccessfulRuns, int FailedRuns, int InternalErrors,
    double? SuccessRatePercent, int DurationMeasurements, double? AverageDurationMs,
    double? MinDurationMs, double? MaxDurationMs);
public sealed record CheckAnalysis(Guid CheckId, string Name, string CurrentState, DateTimeOffset? LastCheckedAt,
    int ExpectedStatusCode, bool HasBodyCondition, int TimeoutSeconds,
    RunStatistics Statistics, int OverlappingIncidents, int IncidentsOpenedInPeriod);
public sealed record FailureGroup(Guid CheckId, string Outcome, int? HttpStatus, string? ErrorCode, int Count);
public sealed record CheckStatisticsReport(AnalysisPeriod Period, IReadOnlyList<CheckAnalysis> Checks,
    IReadOnlyList<FailureGroup> FailureGroups, int TotalFailureGroups, bool FailureGroupsTruncated);
public sealed record MonitorSummaryReport(string Name, string? Description, DateTimeOffset CurrentStatesAsOf,
    int CheckCount, RunStatistics Statistics, int OverlappingIncidents, int IncidentsOpenedInPeriod,
    CheckStatisticsReport Details);
public sealed record IncidentAnalysis(Guid CheckId, string CheckName, DateTimeOffset OpenedAt,
    DateTimeOffset? ClosedAt, double ObservedDurationSeconds, double DurationWithinPeriodSeconds,
    bool DurationClippedToPeriod, string Reason, string CurrentState);
public sealed record IncidentsReport(AnalysisPeriod Period, DateTimeOffset ObservedAt, int TotalCount,
    int OpenedInPeriod, bool Truncated, IReadOnlyList<IncidentAnalysis> Items);
public sealed record CheckResultAnalysis(DateTimeOffset StartedAt, string Outcome, int? HttpStatus,
    double DurationMs, string? ErrorCode, string? ErrorMessage);
public sealed record CheckResultsReport(AnalysisPeriod Period, Guid CheckId, string CheckName,
    int TotalCount, bool Truncated, IReadOnlyList<CheckResultAnalysis> Items);
public sealed record PerformanceReport(Guid CheckId, string CheckName, AnalysisPeriod CurrentPeriod,
    AnalysisPeriod PreviousPeriod, RunStatistics Current, RunStatistics Previous,
    double? ChangeMs, double? ChangePercent, double? FailureRateChangePercentagePoints, bool InsufficientData);
