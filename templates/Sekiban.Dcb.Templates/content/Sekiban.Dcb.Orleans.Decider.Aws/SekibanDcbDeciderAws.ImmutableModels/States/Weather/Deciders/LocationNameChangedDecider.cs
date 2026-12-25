using Dcb.ImmutableModels.Events.Weather;
namespace Dcb.ImmutableModels.States.Weather.Deciders;

/// <summary>
///     Decider for LocationNameChanged event
/// </summary>
public static class LocationNameChangedDecider
{
    /// <summary>
    ///     Validate preconditions for applying LocationNameChanged event
    /// </summary>
    /// <param name="state">Current state</param>
    /// <exception cref="ApplicationException">When forecast is deleted</exception>
    public static void Validate(this WeatherForecastState state)
    {
        if (state.IsDeleted)
        {
            throw new ApplicationException(
                $"Cannot change location name for weather forecast {state.ForecastId} because it has been deleted");
        }
    }

    /// <summary>
    ///     Apply LocationNameChanged event to existing state
    /// </summary>
    public static WeatherForecastState Evolve(this WeatherForecastState state, LocationNameChanged changed) =>
        state with { Location = changed.NewLocationName };
}
