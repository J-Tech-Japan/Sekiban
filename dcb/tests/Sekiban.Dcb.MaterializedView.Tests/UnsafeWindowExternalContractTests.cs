using Dcb.Domain.WithoutResult.MaterializedViews;
using Dcb.Domain.WithoutResult.Weather;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Domains;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.MaterializedView.MySql;
using Sekiban.Dcb.MaterializedView.Postgres;
using Sekiban.Dcb.MaterializedView.Sqlite;
using Sekiban.Dcb.MaterializedView.SqlServer;
using Sekiban.Dcb.Tags;
using Xunit;
using Row = Dcb.Domain.WithoutResult.MaterializedViews.WeatherForecastUnsafeRow;

namespace Sekiban.Dcb.MaterializedView.Tests;

public sealed class UnsafeWindowExternalContractTests
{
    private sealed class View : IUnsafeWindowMvExternalValueProjector<Row>
    {
        public string ViewName => "Contract";
        public int ViewVersion => 1;
        public TimeSpan SafeWindow => TimeSpan.Zero;
        public UnsafeWindowMvSchema Schema => new WeatherForecastUnsafeWindowMvV1().Schema;
        public string GetProjectionKey(Event ev) => "key";
        public IReadOnlyList<ITag> TagsForProjectionKey(string key) => [];
        public UnsafeWindowMvApplyOutcome Apply(Row? row, Event ev, IExternalValueAccessor values) =>
            new UnsafeWindowMvApplyOutcome.Delete("key");
    }

    [Fact]
    public async Task DefaultFilterAndApplyRequirePrefetchAndRejectDelete()
    {
        IUnsafeWindowMvExternalValueProjector<Row> view = new View();
        var ev = new Event(new WeatherForecastDeleted(Guid.NewGuid()), SortableUniqueId.GenerateNew(),
            nameof(WeatherForecastDeleted), Guid.NewGuid(), new EventMetadata("test", "test", "test"), []);
        Assert.True(view.UsesExternalValue(new("vault", "key")));
        Assert.Throws<InvalidOperationException>(() => ((IUnsafeWindowMvProjector<Row>)view).Apply(null, ev));
        var prepared = await MvExternalValues.PrepareAsync([ev], view.ViewName, view.UsesExternalValue, null, default);
        Assert.Empty(prepared);
        var tables = new WindowTables("safe", "pending", "tombstone", "checkpoint", WindowDialect.Sqlite, _ => WindowFailure.Fatal);
        var processor = new WindowProcessor<Row, SqliteConnection>(tables, view);
        var error = Assert.Throws<InvalidOperationException>(() => processor.Apply("key", null, ev, MvExternalValues.Empty));
        Assert.Contains("Erase", error.Message);
    }

    [Fact]
    public void ExistingConstructorCallsStillBind()
    {
        var view = new View();
        var types = new SimpleEventTypes();
        var store = new Testing.InMemoryEventStore(types);
        var log = NullLogger.Instance;

        var postgres = new UnsafeWindowMvSchemaResolver(view.ViewName, 1, view.Schema);
        _ = new UnsafeWindowMvCatchUpWorker<Row>(postgres, view, store, types, "test", log);
        _ = new UnsafeWindowMvCatchUpWorker<Row>(postgres, view, store, types, "test", log, 12);
        _ = new UnsafeWindowMvCatchUpWorker<Row>(postgres, view, store, types, "test", log, default);
        _ = new UnsafeWindowMvCatchUpWorker<Row>(postgres, view, store, types, "test", logger: null!, batchSize: 2);
        _ = new UnsafeWindowMvCatchUpWorker<Row>(postgres, view, store, types, "test", log, 2, null);
        _ = new UnsafeWindowMvPromoter<Row>(postgres, view, store, types, "test", log);
        _ = new UnsafeWindowMvPromoter<Row>(postgres, view, store, types, "test", log, 12);
        _ = new UnsafeWindowMvPromoter<Row>(postgres, view, store, types, "test", log, default);
        _ = new UnsafeWindowMvPromoter<Row>(postgres, view, store, types, "test", logger: null!, batchSize: 2);
        _ = new UnsafeWindowMvPromoter<Row>(postgres, view, store, types, "test", log, 2, null);

        var sqlite = new UnsafeWindowMvSqliteSchemaResolver(view.ViewName, 1, view.Schema);
        _ = new UnsafeWindowMvSqliteCatchUpWorker<Row>(sqlite, view, store, types, "test", log);
        _ = new UnsafeWindowMvSqliteCatchUpWorker<Row>(sqlite, view, store, types, "test", log, 12);
        _ = new UnsafeWindowMvSqliteCatchUpWorker<Row>(sqlite, view, store, types, "test", log, default);
        _ = new UnsafeWindowMvSqliteCatchUpWorker<Row>(sqlite, view, store, types, "test", logger: null!, batchSize: 2);
        _ = new UnsafeWindowMvSqliteCatchUpWorker<Row>(sqlite, view, store, types, "test", log, 2, null);
        _ = new UnsafeWindowMvSqlitePromoter<Row>(sqlite, view, store, types, "test", log);
        _ = new UnsafeWindowMvSqlitePromoter<Row>(sqlite, view, store, types, "test", log, 12);
        _ = new UnsafeWindowMvSqlitePromoter<Row>(sqlite, view, store, types, "test", log, default);
        _ = new UnsafeWindowMvSqlitePromoter<Row>(sqlite, view, store, types, "test", logger: null!, batchSize: 2);
        _ = new UnsafeWindowMvSqlitePromoter<Row>(sqlite, view, store, types, "test", log, 2, null);

        var mysql = new UnsafeWindowMvMySqlSchemaResolver(view.ViewName, 1, view.Schema);
        _ = new UnsafeWindowMvMySqlCatchUpWorker<Row>(mysql, view, store, types, "test", log);
        _ = new UnsafeWindowMvMySqlCatchUpWorker<Row>(mysql, view, store, types, "test", log, 12);
        _ = new UnsafeWindowMvMySqlCatchUpWorker<Row>(mysql, view, store, types, "test", log, default);
        _ = new UnsafeWindowMvMySqlCatchUpWorker<Row>(mysql, view, store, types, "test", logger: null!, batchSize: 2);
        _ = new UnsafeWindowMvMySqlCatchUpWorker<Row>(mysql, view, store, types, "test", log, 2, null);
        _ = new UnsafeWindowMvMySqlPromoter<Row>(mysql, view, store, types, "test", log);
        _ = new UnsafeWindowMvMySqlPromoter<Row>(mysql, view, store, types, "test", log, 12);
        _ = new UnsafeWindowMvMySqlPromoter<Row>(mysql, view, store, types, "test", log, default);
        _ = new UnsafeWindowMvMySqlPromoter<Row>(mysql, view, store, types, "test", logger: null!, batchSize: 2);
        _ = new UnsafeWindowMvMySqlPromoter<Row>(mysql, view, store, types, "test", log, 2, null);

        var sqlserver = new UnsafeWindowMvSqlServerSchemaResolver(view.ViewName, 1, view.Schema);
        _ = new UnsafeWindowMvSqlServerCatchUpWorker<Row>(sqlserver, view, store, types, "test", log);
        _ = new UnsafeWindowMvSqlServerCatchUpWorker<Row>(sqlserver, view, store, types, "test", log, 12);
        _ = new UnsafeWindowMvSqlServerCatchUpWorker<Row>(sqlserver, view, store, types, "test", log, default);
        _ = new UnsafeWindowMvSqlServerCatchUpWorker<Row>(sqlserver, view, store, types, "test", logger: null!, batchSize: 2);
        _ = new UnsafeWindowMvSqlServerCatchUpWorker<Row>(sqlserver, view, store, types, "test", log, 2, null);
        _ = new UnsafeWindowMvSqlServerPromoter<Row>(sqlserver, view, store, types, "test", log);
        _ = new UnsafeWindowMvSqlServerPromoter<Row>(sqlserver, view, store, types, "test", log, 12);
        _ = new UnsafeWindowMvSqlServerPromoter<Row>(sqlserver, view, store, types, "test", log, default);
        _ = new UnsafeWindowMvSqlServerPromoter<Row>(sqlserver, view, store, types, "test", logger: null!, batchSize: 2);
        _ = new UnsafeWindowMvSqlServerPromoter<Row>(sqlserver, view, store, types, "test", log, 2, null);
    }
}
