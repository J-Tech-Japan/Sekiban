using System.Data;
using System.Text.Json;
using Dapper;

namespace SekibanDcbDecider.ApiService.Views;

/// <summary>How Dapper reads the columns of the views that SQL Server has no type of its own for.</summary>
public static class SqlServerTypes
{
    public static void Register()
    {
        SqlMapper.AddTypeHandler(new UtcTime());
        SqlMapper.AddTypeHandler(new JsonList<string>());
        SqlMapper.AddTypeHandler(new JsonList<Guid>());
    }

    /// <summary>The views store UTC times, but a DATETIME2 column does not say so.</summary>
    private sealed class UtcTime : SqlMapper.TypeHandler<DateTime>
    {
        public override DateTime Parse(object value) => DateTime.SpecifyKind((DateTime)value, DateTimeKind.Utc);

        public override void SetValue(IDbDataParameter parameter, DateTime value)
        {
            parameter.DbType = DbType.DateTime2;
            parameter.Value = value;
        }
    }

    /// <summary>A list is stored as JSON text.</summary>
    private sealed class JsonList<T> : SqlMapper.TypeHandler<IReadOnlyList<T>>
    {
        public override IReadOnlyList<T> Parse(object value) => JsonSerializer.Deserialize<T[]>((string)value)!;

        public override void SetValue(IDbDataParameter parameter, IReadOnlyList<T>? value) =>
            parameter.Value = JsonSerializer.Serialize(value);
    }
}
