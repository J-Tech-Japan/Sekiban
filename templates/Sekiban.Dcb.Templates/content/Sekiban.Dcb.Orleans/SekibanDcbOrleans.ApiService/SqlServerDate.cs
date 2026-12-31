using System.Data;
using Dapper;

namespace SekibanDcbOrleans.ApiService;

/// <summary>Lets Dapper read a DATE column as <see cref="DateOnly" />. The driver returns it as a DateTime.</summary>
public sealed class SqlServerDate : SqlMapper.TypeHandler<DateOnly>
{
    public override DateOnly Parse(object value) => DateOnly.FromDateTime((DateTime)value);

    public override void SetValue(IDbDataParameter parameter, DateOnly value)
    {
        parameter.DbType = DbType.Date;
        parameter.Value = value;
    }
}
