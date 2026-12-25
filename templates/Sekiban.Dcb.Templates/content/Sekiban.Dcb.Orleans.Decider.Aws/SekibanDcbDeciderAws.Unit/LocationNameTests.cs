using Dcb.EventSource;
using Dcb.EventSource.Weather;
using NUnit.Framework;
using Sekiban.Dcb;
using Sekiban.Dcb.Testing;

namespace SekibanDcbDeciderAws.Unit;

public class LocationNameTests
{
    [Test]
    public async Task UnchangedName_WritesNothingAndRejectsDeletedForecast()
    {
        var domain = DomainType.GetDomainTypes();
        ISekibanExecutor executor = new InMemoryDcbExecutorForTesting(domain, new InMemoryEventStore(domain.EventTypes));
        var id = Guid.CreateVersion7();
        await executor.ExecuteAsync(new CreateWeatherForecast
        {
            ForecastId = id, Location = "Tokyo", Date = DateOnly.FromDateTime(DateTime.UtcNow)
        });
        var rename = new ChangeLocationName { ForecastId = id, NewLocationName = "Tokyo" };
        Assert.That((await executor.ExecuteAsync(rename)).Events, Is.Empty);
        await executor.ExecuteAsync(new DeleteWeatherForecast { ForecastId = id });
        Assert.ThrowsAsync<ApplicationException>(() => executor.ExecuteAsync(rename));
    }
}
