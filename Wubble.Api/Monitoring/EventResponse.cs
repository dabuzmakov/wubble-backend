namespace Wubble.Api.Monitoring;

public sealed record EventResponse(
    Guid IncidentId,
    Guid MonitorId,
    string MonitorName,
    Guid CheckId,
    string CheckName,
    string Type,
    string Reason,
    DateTimeOffset OccurredAt
);