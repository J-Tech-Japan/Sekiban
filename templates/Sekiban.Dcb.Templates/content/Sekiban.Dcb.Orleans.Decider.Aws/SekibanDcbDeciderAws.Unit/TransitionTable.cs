using NUnit.Framework;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Tags;
using System.Text.Json;

namespace SekibanDcbDeciderAws.Unit;

/// <summary>
///     Reads <c>formal/transitions.json</c>, which is generated from the Lean models.
/// </summary>
internal static class TransitionTable
{
    public static JsonElement Root { get; } = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "transitions.json"))).RootElement;

    public static IEnumerable<string> NamesIn(JsonElement json) => json.EnumerateObject().Select(entry => entry.Name);

    /// <summary>Every combination of a state and a command in a section.</summary>
    public static IEnumerable<TestCaseData> CommandCells(string section) =>
        from state in Root.GetProperty(section).EnumerateObject()
        from command in state.Value.GetProperty("results").EnumerateObject()
        select new TestCaseData(state.Name, command.Name);

    /// <summary>Applies every event to every state and compares the next state.</summary>
    public static void AssertEvents(
        string section,
        IReadOnlyList<ITagStatePayload> states,
        IReadOnlyList<IEventPayload> events,
        Func<ITagStatePayload, string> stateName,
        Func<IEventPayload, string> eventName,
        Func<ITagStatePayload, Event, ITagStatePayload> project)
    {
        var table = Root.GetProperty(section);
        Assert.That(NamesIn(table), Is.EquivalentTo(states.Select(stateName)));
        Assert.Multiple(() =>
        {
            foreach (var state in states)
            {
                var row = table.GetProperty(stateName(state));
                Assert.That(NamesIn(row), Is.EquivalentTo(events.Select(eventName)));
                foreach (var payload in events)
                {
                    var next = project(state, Wrap(payload));
                    var expected = row.GetProperty(eventName(payload)).GetString();
                    if (expected is null)
                    {
                        Assert.That(next, Is.SameAs(state), $"{stateName(state)} ignores {eventName(payload)}");
                    }
                    else
                    {
                        Assert.That(stateName(next), Is.EqualTo(expected), $"{stateName(state)} + {eventName(payload)}");
                        Assert.That(next, Is.Not.EqualTo(state), $"{stateName(state)} must apply {eventName(payload)}");
                    }
                }
            }
        });
    }

    public static void AssertCovers(IEnumerable<Type> types, IEnumerable<object> samples) =>
        Assert.That(samples.Select(sample => sample.GetType()).Distinct(), Is.EquivalentTo(types));

    public static void AssertSurvivesJson(IEnumerable<ITagStatePayload> states, JsonSerializerOptions options)
    {
        foreach (var state in states)
        {
            var json = JsonSerializer.Serialize(state, state.GetType(), options);
            var restored = JsonSerializer.Deserialize(json, state.GetType(), options);
            Assert.That(JsonSerializer.Serialize(restored, state.GetType(), options), Is.EqualTo(json));
        }
    }

    public static IEnumerable<Type> EventTypesNextTo(Type sample) =>
        sample.Assembly.GetTypes().Where(type => type.Namespace == sample.Namespace
            && type.IsAssignableTo(typeof(IEventPayload)));

    /// <summary>
    ///     For every state and every event of a section: the shortest events that lead to the state, and then the event.
    ///     Each history gets its own events, so they can all go into one store.
    /// </summary>
    public static List<History> Histories(string section, Func<Dictionary<string, IEventPayload>> newEvents)
    {
        var table = Root.GetProperty(section);
        var paths = new Dictionary<string, string[]> { ["Empty"] = [] };
        var open = new Queue<string>(["Empty"]);
        while (open.TryDequeue(out var state))
        {
            foreach (var entry in table.GetProperty(state).EnumerateObject())
            {
                if (entry.Value.GetString() is { } next && paths.TryAdd(next, [.. paths[state], entry.Name]))
                {
                    open.Enqueue(next);
                }
            }
        }

        Assert.That(paths.Keys, Is.EquivalentTo(NamesIn(table)), "every state can be reached");
        return (from state in paths
            from entry in table.GetProperty(state.Key).EnumerateObject()
            let events = newEvents()
            select new History(
                [.. state.Value.Append(entry.Name).Select(name => events[name])],
                entry.Value.GetString() ?? state.Key)).ToList();
    }

    public static ITagStatePayload Fold(
        IEnumerable<IEventPayload> events, Func<ITagStatePayload, Event, ITagStatePayload> project) =>
        events.Aggregate((ITagStatePayload)new EmptyTagStatePayload(), (state, payload) => project(state, Wrap(payload)));

    private static Event Wrap(IEventPayload payload) =>
        new(payload, SortableUniqueId.GenerateNew(), payload.GetType().Name, Guid.CreateVersion7(),
            new EventMetadata("test", "test", "test"), []);
}

/// <param name="Events">Events in their order.</param>
/// <param name="Next">The state after them.</param>
internal sealed record History(IReadOnlyList<IEventPayload> Events, string Next);
