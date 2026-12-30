using System.Net.ServerSentEvents;
using System.Text.Json;

namespace SekibanDcbOrleans.Web;

/// <summary>Follows an event stream of the API, so that an open page shows the changes of others.</summary>
public sealed class EventStreamClient(HttpClient httpClient, ILogger<EventStreamClient> logger)
{
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(15);

    /// <summary>Runs until <paramref name="cancellationToken" /> is cancelled, and connects again when the stream ends.</summary>
    /// <param name="topic"><c>reservations</c> or <c>approvals</c></param>
    /// <param name="onChange">Gets the <c>sortableUniqueId</c> of a change.</param>
    /// <param name="cancellationToken">Closes the stream.</param>
    public async Task FollowAsync(string topic, Func<string, Task> onChange, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                logger.LogInformation("Event stream {Topic} opens", topic);
                await using var stream = await httpClient.GetStreamAsync($"/api/stream/{topic}", cancellationToken);
                delay = TimeSpan.FromSeconds(1);
                await foreach (var item in SseParser.Create(stream).EnumerateAsync(cancellationToken))
                {
                    if (JsonSerializer.Deserialize<Change>(item.Data, JsonSerializerOptions.Web)?.SortableUniqueId is { } id)
                    {
                        await onChange(id);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                logger.LogWarning("Event stream {Topic} failed: {Message}", topic, exception.Message);
            }

            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            delay = delay * 2 < MaxDelay ? delay * 2 : MaxDelay;
        }

        logger.LogInformation("Event stream {Topic} is closed", topic);
    }

    private sealed record Change(string? SortableUniqueId);
}
