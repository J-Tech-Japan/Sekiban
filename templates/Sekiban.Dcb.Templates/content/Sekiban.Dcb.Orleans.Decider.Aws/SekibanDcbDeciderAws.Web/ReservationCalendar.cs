using System.Globalization;

namespace SekibanDcbOrleans.Web;

/// <summary>Where a reservation stands next to others at the same time.</summary>
public readonly record struct CalendarPlace(int Column, int Columns);

/// <summary>Places the reservations of one calendar column (a day, or a room on a day).</summary>
public sealed class ReservationCalendar
{
    public const int MaxVisible = 2;
    private const int SlotHeight = 60;
    private readonly Dictionary<Guid, CalendarPlace> places = [];
    private readonly List<(ReservationItem Item, DateTime Start, DateTime End)> items;

    public static IReadOnlyList<TimeOnly> Slots { get; } = [.. Enumerable.Range(8, 13).Select(hour => new TimeOnly(hour, 0))];

    public ReservationCalendar(IEnumerable<ReservationItem> reservations, DateOnly day, BrowserTime time)
    {
        items = [.. reservations
            .Where(item => item.OccupiesRoom)
            .Select(item => (Item: item, Start: time.ToLocal(item.StartTime), End: time.ToLocal(item.EndTime)))
            .Where(entry => DateOnly.FromDateTime(entry.Start) == day)
            .OrderBy(entry => entry.Start)];

        // Reservations that overlap, directly or through others, share the width of the column.
        List<(Guid Id, int Column)> group = [];
        List<DateTime> columnEnds = [];
        foreach (var (item, start, end) in items)
        {
            if (columnEnds.Count > 0 && start >= columnEnds.Max())
            {
                CloseGroup();
            }

            var column = columnEnds.FindIndex(columnEnd => columnEnd <= start);
            if (column < 0)
            {
                column = columnEnds.Count;
                columnEnds.Add(end);
            }
            else
            {
                columnEnds[column] = end;
            }

            group.Add((item.ReservationId, column));
        }

        CloseGroup();

        void CloseGroup()
        {
            foreach (var (id, column) in group)
            {
                places[id] = new CalendarPlace(column, columnEnds.Count);
            }

            group.Clear();
            columnEnds.Clear();
        }
    }

    /// <summary>All reservations that touch the hour of the slot.</summary>
    public IReadOnlyList<ReservationItem> At(TimeOnly slot) =>
        [.. items.Where(entry => entry.Start.TimeOfDay < slot.ToTimeSpan() + TimeSpan.FromHours(1)
            && entry.Start.TimeOfDay + (entry.End - entry.Start) > slot.ToTimeSpan()).Select(entry => entry.Item)];

    /// <summary>The reservations drawn in the slot: those that start there and have a place.</summary>
    public IEnumerable<(ReservationItem Item, string Style)> Blocks(TimeOnly slot)
    {
        foreach (var (item, start, end) in items)
        {
            var place = places[item.ReservationId];
            if (start.Hour != slot.Hour || place.Column >= MaxVisible)
            {
                continue;
            }

            var columns = Math.Min(place.Columns, MaxVisible);
            var height = Math.Max(32, (end - start).TotalMinutes / 60 * SlotHeight - 4);
            yield return (item, string.Create(
                CultureInfo.InvariantCulture,
                $"top:{start.Minute}px;height:{height:0}px;left:calc({100.0 * place.Column / columns:0.##}% + 2px);width:calc({100.0 / columns:0.##}% - 4px)"));
        }
    }

    /// <summary>How many reservations of the slot have no place.</summary>
    public int Hidden(TimeOnly slot) => At(slot).Count(item => places[item.ReservationId].Column >= MaxVisible);
}
