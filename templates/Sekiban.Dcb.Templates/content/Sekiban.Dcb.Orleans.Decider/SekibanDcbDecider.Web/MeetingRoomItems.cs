namespace SekibanDcbOrleans.Web;

public sealed record RoomItem(
    Guid RoomId,
    string Name,
    int Capacity,
    string Location,
    string[] Equipment,
    bool RequiresApproval,
    bool IsActive);

public sealed record ReservationItem(
    Guid ReservationId,
    Guid RoomId,
    Guid OrganizerId,
    string? OrganizerName,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    string Purpose,
    string[] SelectedEquipment,
    string Status,
    bool RequiresApproval,
    Guid? ApprovalRequestId,
    string? ApprovalRequestComment,
    string? ApprovalDecisionComment)
{
    public string Organizer => string.IsNullOrWhiteSpace(OrganizerName) ? $"User {OrganizerId.ToString()[..8]}" : OrganizerName;

    /// <summary>Cancelled and rejected reservations do not occupy the room.</summary>
    public bool OccupiesRoom => Status is not ("Cancelled" or "Rejected");

    public bool IsPending => Status is "Held" or "Draft";

    // What the API accepts at this time. The API checks it again.
    public bool CanCancel(DateTimeOffset now) => OccupiesRoom && !(Status == "Confirmed" && EndTime <= now);

    public bool CanReschedule(DateTimeOffset now) => Status == "Confirmed" && !RequiresApproval && StartTime > now;
}

public sealed record ApprovalItem(
    Guid ApprovalRequestId,
    Guid ReservationId,
    Guid RoomId,
    string? RoomName,
    Guid RequesterId,
    string? RequestComment,
    Guid? OrganizerId,
    string? OrganizerName,
    string? Purpose,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime,
    Guid[] ApproverIds,
    DateTimeOffset RequestedAt,
    string Status,
    DateTimeOffset? DecidedAt,
    string? DecisionComment);

public sealed record UserItem(
    Guid UserId,
    string DisplayName,
    string Email,
    string? Department,
    bool IsAdmin,
    bool IsActive,
    int MonthlyReservationLimit);

public sealed record TestDataResult(int RoomsCreated, int ReservationsCreated);
