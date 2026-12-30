using System.Globalization;
using Microsoft.JSInterop;

namespace SekibanDcbOrleans.Web;

/// <summary>The time zone of the browser. The pages run on the server, whose zone is another one.</summary>
public sealed class BrowserTime(IJSRuntime js)
{
    private TimeZoneInfo? zone;

    /// <summary>Needs the browser, so call it from an interactive component before the first use.</summary>
    public async Task InitializeAsync()
    {
        try
        {
            zone ??= TimeZoneInfo.FindSystemTimeZoneById(
                await js.InvokeAsync<string>("eval", "Intl.DateTimeFormat().resolvedOptions().timeZone"));
        }
        catch (Exception exception) when (exception is JSDisconnectedException or TimeZoneNotFoundException)
        {
            // The browser is gone, or this server does not know its time zone.
            zone = TimeZoneInfo.Utc;
        }
    }

    private TimeZoneInfo Zone => zone ?? throw new InvalidOperationException("Call InitializeAsync first.");

    public DateTime Now => ToLocal(DateTimeOffset.UtcNow);

    /// <summary>What <c>Date.getTimezoneOffset()</c> returns in the browser.</summary>
    public int OffsetMinutes => -(int)Zone.GetUtcOffset(DateTimeOffset.UtcNow).TotalMinutes;

    public DateTime ToLocal(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, Zone).DateTime;

    public DateTimeOffset ToUtc(DateOnly date, TimeOnly time)
    {
        var local = date.ToDateTime(time);
        return new DateTimeOffset(local, Zone.GetUtcOffset(local)).ToUniversalTime();
    }

    public string Time(DateTimeOffset time) => ToLocal(time).ToString("HH:mm", CultureInfo.InvariantCulture);

    public string DateAndTime(DateTimeOffset time) => ToLocal(time).ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
}
