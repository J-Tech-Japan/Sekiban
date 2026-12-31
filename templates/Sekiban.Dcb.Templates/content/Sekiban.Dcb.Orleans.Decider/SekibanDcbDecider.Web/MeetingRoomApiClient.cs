using System.Net;
using Polly;

namespace SekibanDcbOrleans.Web;

/// <summary>Rooms, reservations, approvals and users. Commands carry the acting user.</summary>
public sealed class MeetingRoomApiClient(HttpClient httpClient, ActingUser actingUser)
{
    private const int AllItems = 1000;

    public Task<RoomItem[]> GetRoomsAsync(string? waitFor = null) => GetAsync<RoomItem>("/api/rooms", waitFor);

    public Task<ReservationItem[]> GetReservationsAsync(Guid? roomId = null, string? waitFor = null) =>
        GetAsync<ReservationItem>(roomId is { } id ? $"/api/reservations/by-room/{id}" : "/api/reservations", waitFor);

    public Task<ApprovalItem[]> GetApprovalsAsync(bool pendingOnly, string? waitFor = null) =>
        GetAsync<ApprovalItem>("/api/approvals", waitFor, $"&pendingOnly={(pendingOnly ? "true" : "false")}");

    public Task<UserItem[]> GetUsersAsync(bool activeOnly = false, string? waitFor = null) =>
        GetAsync<UserItem>("/api/users", waitFor, $"&activeOnly={(activeOnly ? "true" : "false")}");

    public Task<string?> CreateRoomAsync(string name, int capacity, string location, IReadOnlyList<string> equipment, bool requiresApproval) =>
        SendAsync(HttpMethod.Post, "/api/rooms", new { roomId = Guid.CreateVersion7(), name, capacity, location, equipment, requiresApproval });

    public Task<string?> UpdateRoomAsync(Guid roomId, string name, int capacity, string location, IReadOnlyList<string> equipment, bool requiresApproval) =>
        SendAsync(HttpMethod.Put, $"/api/rooms/{roomId}", new { name, capacity, location, equipment, requiresApproval });

    public Task<string?> ReserveAsync(
        Guid roomId,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        string purpose,
        IReadOnlyCollection<string> selectedEquipment,
        string? approvalRequestComment) =>
        SendAsync(HttpMethod.Post, "/api/reservations/quick", new
        {
            roomId,
            startTime = startTime.UtcDateTime,
            endTime = endTime.UtcDateTime,
            purpose,
            selectedEquipment,
            approvalRequestComment
        });

    public Task<string?> ConfirmAsync(ReservationItem reservation) =>
        SendAsync(HttpMethod.Post, $"/api/reservations/{reservation.ReservationId}/confirm", new { reservation.RoomId });

    public Task<string?> CancelAsync(ReservationItem reservation, string reason) =>
        SendAsync(HttpMethod.Post, $"/api/reservations/{reservation.ReservationId}/cancel", new { reservation.RoomId, reason });

    public Task<string?> RescheduleAsync(ReservationItem reservation, DateTimeOffset startTime, DateTimeOffset endTime) =>
        SendAsync(
            HttpMethod.Post,
            $"/api/reservations/{reservation.ReservationId}/reschedule",
            new { startTime = startTime.UtcDateTime, endTime = endTime.UtcDateTime });

    public Task<string?> DecideAsync(Guid approvalRequestId, bool approve, string? comment) =>
        SendAsync(
            HttpMethod.Post,
            $"/api/approvals/{approvalRequestId}/decision",
            new { decision = approve ? "Approved" : "Rejected", comment = string.IsNullOrWhiteSpace(comment) ? null : comment });

    public Task<string?> RegisterUserAsync(string displayName, string email, string? department, bool isAdmin) =>
        SendAsync(
            HttpMethod.Post,
            "/api/users",
            new { displayName, email, department = string.IsNullOrWhiteSpace(department) ? null : department, isAdmin });

    public Task<string?> UpdateMonthlyLimitAsync(Guid userId, int monthlyReservationLimit) =>
        SendAsync(HttpMethod.Post, $"/api/users/{userId}/monthly-limit", new { monthlyReservationLimit });

    /// <summary>The API has this route only in Development.</summary>
    public async Task<TestDataResult> GenerateTestDataAsync(int timeZoneOffsetMinutes)
    {
        using var response = await SendCoreAsync(
            HttpMethod.Post, $"/api/test-data/generate?timeZoneOffsetMinutes={timeZoneOffsetMinutes}", null);
        return (await response.Content.ReadFromJsonAsync<TestDataResult>())!;
    }

    private async Task<T[]> GetAsync<T>(string path, string? waitFor, string query = "")
    {
        var wait = waitFor is null ? "" : $"&waitForSortableUniqueId={Uri.EscapeDataString(waitFor)}";
        using var response = await SendCoreAsync(HttpMethod.Get, $"{path}?pageNumber=1&pageSize={AllItems}{wait}{query}", null);
        return await response.Content.ReadFromJsonAsync<T[]>() ?? [];
    }

    /// <returns>The <c>sortableUniqueId</c> of the change. A list read with it contains the change.</returns>
    private async Task<string?> SendAsync(HttpMethod method, string path, object body)
    {
        using var response = await SendCoreAsync(method, path, body);
        return (await response.Content.ReadFromJsonAsync<Written>())?.SortableUniqueId;
    }

    private async Task<HttpResponseMessage> SendCoreAsync(HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        actingUser.AddTo(request);
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request);
        }
        catch (ExecutionRejectedException)
        {
            // The timeout or the circuit breaker of AddStandardResilienceHandler. A command may have been executed.
            throw new ApiException("The API did not answer in time. Reload the page to see the current data.");
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            throw new ApiException(response.StatusCode == HttpStatusCode.Conflict
                ? "This was changed by someone else. Reload and try again."
                : await ApiErrorReader.ReadAsync(response));
        }
    }

    private sealed record Written(string? SortableUniqueId);
}

/// <summary>The API refused a request. The message is made for the page.</summary>
public sealed class ApiException(string message) : Exception(message);
