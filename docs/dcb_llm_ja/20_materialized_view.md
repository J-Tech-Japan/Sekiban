# マテリアライズドビュー基礎

> **ナビゲーション**
> - [コアコンセプト](01_core_concepts.md)
> - [はじめに](02_getting_started.md)
> - [コマンド・イベント・タグ・プロジェクター](03_aggregate_command_events.md)
> - [マルチプロジェクション](04_multiple_aggregate_projector.md)
> - [クエリ](05_query.md)
> - [コマンドワークフロー](06_workflow.md)
> - [シリアライゼーションとドメイン型登録](07_json_orleans_serialization.md)
> - [API実装](08_api_implementation.md)
> - [クライアントUI (Blazor)](09_client_api_blazor.md)
> - [Orleans構成](10_orleans_setup.md)
> - [ストレージプロバイダー](11_storage_providers.md)
> - [テスト](12_unit_testing.md)
> - [よくある問題と解決策](13_common_issues.md)
> - [ResultBox](14_result_box.md)
> - [バリューオブジェクト](15_value_object.md)
> - [デプロイガイド](16_deployment.md)
> - [コールドイベントとキャッチアップ](19_cold_events.md)
> - [マテリアライズドビュー基礎](20_materialized_view.md) (現在位置)
> - [Unsafe Window マテリアライズドビュー](21_unsafe_window_materialized_view.md)
> - [外部値](25_external_values.md)

マテリアライズドビューは、DCB のイベントストリームから更新されるデータベース上のリードモデルです。Orleans の
メモリ状態だけに依存するのではなく、順序付けられたイベントを SQL テーブルへ反映し、そのテーブルを直接
クエリできるようにします。

## 何のために使うのか

マルチプロジェクションが DCB の標準的な読み取りモデルですが、次のような要件ではマテリアライズドビューが
向いています。

- 大きな一覧に対する SQL のページング・絞り込み・並び替え
- ダッシュボードや BI ツールなど、外部からのテーブル参照
- イベントストアとは別に最適化したインデックスを持つ読み取り用テーブル
- Grain の非アクティブ化とは独立して保持される DB リードモデル

アプリケーション内部だけで完結するならマルチプロジェクション、DB として公開したいならマテリアライズドビュー、
という使い分けが基本です。

## ランタイム構成

現在の実装は、共通 core と provider package に分かれています。

- `Sekiban.Dcb.MaterializedView`
  共通契約。`IMaterializedViewProjector`、`IMvInitContext`、`IMvApplyContext`、`MvRegistryEntry`、
  キャッチアップワーカーなどを含みます。
- `Sekiban.Dcb.MaterializedView.Postgres`
  PostgreSQL 向けのテーブル登録、レジストリ保存、イベント適用、行アクセス実装です。
- `Sekiban.Dcb.MaterializedView.SqlServer`
  SQL Server 向け classic MV 実装です。
- `Sekiban.Dcb.MaterializedView.MySql`
  MySQL 向け classic MV 実装です。
- `Sekiban.Dcb.MaterializedView.Sqlite`
  SQLite 向け classic MV 実装です。
- `Sekiban.Dcb.MaterializedView.Orleans`
  Orleans Grain による起動、状態確認、`IMvOrleansQueryAccessor` を提供します。

イベントの正本はあくまで DCB のイベントストアであり、マテリアライズドビューはその下流投影です。

イベントソースとマテリアライズドビューの書き込み先は独立した依存関係です。イベントソースには PostgreSQL、
Cosmos DB、DynamoDB、SQLite などの `IEventStore` 実装を使い、マテリアライズドビュー側は別の DB 接続・別の
provider をターゲットとして使えます。

## 全体の流れ

1. DCB のコマンドがイベントストアへイベントを書き込む
2. マテリアライズドビュー runtime がイベントストアから順序付きイベントを読む
3. プロジェクターがイベントを SQL 文へ変換する
4. レジストリが現在位置とアクティブバージョンを保持する
5. Orleans が stream 配信、バッファ、refresh を制御する
6. アプリケーションが DB テーブルをクエリする

つまり、整合性の中心は SQL テーブルではなく、順序付きイベント適用です。

## パッシブなプロジェクション状態

classic マテリアライズドビューの進捗は、既存の G24 `IProjectionStatusReader` と
`ISerializedProjectionStatusReader` から読み取れます。MV 専用 reader や target DB 側の status table は追加されません。
publisher はイベントソース provider（PostgreSQL、Cosmos DB、DynamoDB、SQLite）が提供する既存 status store へ書き込みます。

```mermaid
flowchart LR
    R[通常の MV 処理で既に観測した G26 truth] --> C[メモリ上の runtime snapshot]
    W[Hosted worker または開始済み Orleans grain] -->|専用 best-effort heartbeat| C
    C --> P[G24 source-side status store]
    P --> T[IProjectionStatusReader]
    P --> S[ISerializedProjectionStatusReader V1]
    T -. grain を呼ばない passive read .-> C[呼び出し元]
    S -. grain を呼ばない passive read .-> C
```

filter に使う正確な `ProjectorName` と `ProjectorVersion` は
`MvProjectionStatusIdentity.Create(viewName, viewVersion)` で取得します。この identity は記号や Unicode を含む名前でも
安定かつ衝突しません。worker / grain は、あらかじめ検証済みの正確な ServiceId をそのまま使用します。

写像は fail-closed です。

| G26 truth / lifecycle | G24 phase | `IsCaughtUp` の資格 |
| --- | --- | --- |
| `Unknown` | `unknown` | 常に不可 |
| Known + `Initializing` | `starting` | 常に不可 |
| Known + `CatchingUp` | `catchingUp` | 常に不可 |
| Known-zero/nonzero + `Ready` | `caughtUp` | G24 の freshness、remaining count、fault、conflict 条件もすべて満たす場合のみ |
| Known-zero/nonzero + `Active` | `active` | 同じ G24 条件をすべて満たす場合のみ |
| Known + `Retired` | `stopped` | 常に不可 |
| `Faulted` | `faulted` | 常に不可 |

Known-zero は `SortableUniqueId.MinValue` を保持し、`Unknown` には変換されません。publication は event apply、stream、query、
reader の hot path では実行されません。Hosted worker は catch-up cycle 後に publish し、Orleans は
`EnsureStartedAsync` の後でのみ専用 publisher timer を開始します。そのため status read は MV grain を activate しません。
書き込みは best-effort かつ独立 timeout 付きで、失敗診断は secret-free な固定メッセージです。publication の失敗はイベント適用や
query を停止させません。heartbeat が使うのは runtime がキャッシュした authoritative snapshot だけです。heartbeat と 2 種類の
G24 reader は、いずれもマテリアライズドビューの target DB を resolve、open、query しません。

## 登録方法

Orleans ホストでの基本的な登録例です。

```csharp
builder.Services.AddSekibanDcbMaterializedView(options =>
{
    options.BatchSize = 100;
    options.PollInterval = TimeSpan.FromSeconds(1);
});

builder.Services.AddMaterializedView<WeatherForecastMvV1>();

builder.Services.AddSekibanDcbMaterializedViewPostgres(
    builder.Configuration,
    connectionStringName: "DcbMaterializedViewPostgres",
    registerHostedWorker: false);

builder.Services.AddSekibanDcbMaterializedViewOrleans();
```

出典: `internalUsages/DcbOrleans.WithoutResult.ApiService/Program.cs`

役割は次の通りです。

- `AddSekibanDcbMaterializedView`
  共通オプション登録
- `AddMaterializedView<TView>`
  1 つのプロジェクター登録
- `AddSekibanDcbMaterializedViewPostgres`
  PostgreSQL 向けレジストリと executor の登録
- `AddSekibanDcbMaterializedViewSqlServer` / `AddSekibanDcbMaterializedViewMySql` / `AddSekibanDcbMaterializedViewSqlite`
  各 DB 向けの classic MV runtime 登録
- `AddSekibanDcbMaterializedViewOrleans`
  Orleans 側の起動と query accessor の登録

provider ごとの登録例:

```csharp
builder.Services.AddSekibanDcbMaterializedViewSqlServer(configuration, "DcbMaterializedViewSqlServer");
builder.Services.AddSekibanDcbMaterializedViewMySql(configuration, "DcbMaterializedViewMySql");
builder.Services.AddSekibanDcbMaterializedViewSqlite(configuration, "DcbMaterializedViewSqlite");
```

### ServiceId 単位のイベントソース

各マテリアライズドビューの catch-up worker は、空でない 1 つの ServiceId に固定します。1 プロセスで複数
サービスを動かす場合は provider の自動 worker を無効にし、サービスごとに immutable な worker を 1 つ登録します。

```csharp
builder.Services.AddSekibanDcbMaterializedView();
builder.Services.AddMaterializedView<WeatherForecastMvV1>();

// イベントソースと MV のターゲットは別 backend / 別 connection にできます。
builder.Services.AddSekibanDcbPostgres(sourceConnectionString);
builder.Services.AddSekibanDcbMaterializedViewPostgres(
    targetConnectionString,
    registerHostedWorker: false);

builder.Services.AddSekibanDcbMaterializedViewWorkerForService("orders");
builder.Services.AddSekibanDcbMaterializedViewWorkerForService("billing");
```

標準の PostgreSQL、Cosmos DB、DynamoDB、SQLite のイベントストア登録は `IEventStoreFactory` を提供します。
4 種類の classic MV target executor はイベントを読む前に `CreateForService(serviceId)` を解決するため、同じ
source backend を共有するサービス同士でもイベントが混ざりません。独自のイベントソースは、互換性のために
残されている `IEventStore` を受け取る executor コンストラクターを使えますが、ServiceId は明示してください。

Orleans の Grain key にも同じ ServiceId を含めます。`MvGrainKey.Build("orders", "WeatherForecast", 1)` で key を
作成すると、Grain は stream の準備や store アクセスより前にその ServiceId を検証し、executor へそのまま渡します。

単一サービスの旧構成で literal の `default` を使う場合だけ、明示的に opt-in します。

```csharp
builder.Services.AddSekibanDcbMaterializedView(options =>
{
    options.ServiceId = DefaultServiceIdProvider.DefaultServiceId;
    options.AllowDefaultServiceId = true;
});
```

通常の multi-service 登録で暗黙の `default` に依存しないでください。ServiceId が未指定、空白、default、または
呼び出し元と不一致の場合は、MV の infrastructure やイベントストアへの I/O より前に拒否されます。

プロジェクターは引き続き SQL を直接返します。複数 provider で 1 つの projector を使いたい場合は、
`ctx.DatabaseType` を見て SQL 方言を切り替えてください。Azure のテンプレートには、同じプロジェクターの
SQL Server 版と PostgreSQL 版があります。`--ViewDatabase sqlserver` と `--ViewDatabase postgres` で生成したプロジェクトを見比べてください。
Unsafe Window MV にも 4 つのデータベースそれぞれの登録メソッドがあります（[登録](21_unsafe_window_materialized_view.md#登録)）。

## プロジェクターの書き方

マテリアライズドビューのプロジェクターは `IMaterializedViewProjector` を実装します。

```csharp
public sealed class WeatherForecastMvV1 : IMaterializedViewProjector
{
    public string ViewName => "WeatherForecast";
    public int ViewVersion => 1;

    public MvTable Forecasts { get; private set; } = default!;

    public async Task InitializeAsync(IMvInitContext ctx, CancellationToken cancellationToken = default)
    {
        Forecasts = ctx.RegisterTable("forecasts");
        await ctx.ExecuteAsync($"""
            CREATE TABLE IF NOT EXISTS {Forecasts.PhysicalName} (
                forecast_id UUID PRIMARY KEY,
                location TEXT NOT NULL,
                forecast_date DATE NOT NULL,
                temperature_c INT NOT NULL,
                summary TEXT NULL,
                is_deleted BOOLEAN NOT NULL DEFAULT FALSE,
                _last_sortable_unique_id TEXT NOT NULL,
                _last_applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """, cancellationToken: cancellationToken);
    }

    public Task<IReadOnlyList<MvSqlStatement>> ApplyToViewAsync(
        Event ev,
        IMvApplyContext ctx,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MvSqlStatement>>([]);
}
```

出典: `internalUsages/Dcb.Domain.WithoutResult/MaterializedViews/WeatherForecastMvV1.cs`

責務は 2 つです。

- `InitializeAsync`
  論理テーブル登録と `CREATE TABLE` / `CREATE INDEX` 発行
- `ApplyToViewAsync`
  1 イベントを 1 個以上の SQL 文へ変換

## SQL パラメーターと nullable 値

`MvParamConverter` は、パラメーターが存在しない場合と、存在するパラメーターの値が null の場合を区別します。
`new { Summary = nullableSummary }` のような匿名オブジェクトの null 値は、`ValueJson` を持たない
`MvParamKind.Null` としてシリアライズされ、その後 Dapper 境界で CLR の `null` に戻ります。これにより、Dapper
と選択した provider は、対象列または SQL 式から SQL `NULL` の型を推論できます。

```csharp
return new MvSqlStatement(
    $"UPDATE {Forecasts.PhysicalName} SET summary = @Summary WHERE forecast_id = @ForecastId",
    new { ForecastId = forecastId, Summary = nullableSummary });
```

application の projector パラメーターから `DBNull.Value` を渡さないでください。明示的な `DBNull` 入力は未対応です。
パラメーター object を渡さなければパラメーターは送信されず、null でない値は従来の CLR / wire kind を維持します。
null の `ValueJson` を持つ非 `Null` kind は SQL `NULL` として扱わず、これまでどおりエラーにします。

wire contract が提供するのは型なしの SQL `NULL` であり、型付き null の拡張ではありません。nullable text と、provider が
型を推論できる query 形状はサポート対象です。UUID、timestamp、binary などの非 text 形状は provider / query の
characterization です。必要なら SQL の明示的な cast など型コンテキストを追加し、結果を実測してください。
multi-provider 回帰テストでは、返された `MvSqlStatement` を `NativeMvApplyHost` / `MvExecutor` 経由で実行し、cast query と
uncast statement の両方を測定します。対応できる場合は一致する行を seed して nullable update 後に読み戻すため、永続化された
SQL `NULL` を確認できます。PostgreSQL は
`SELECT CAST(@UuidValue AS uuid), CAST(@TimestampValue AS timestamptz), CAST(@BytesValue AS bytea)` と
`UPDATE ... SET uuid_probe = @UuidValue, timestamp_probe = @TimestampValue, bytes_probe = @BytesValue`、SQL Server は
`SELECT CAST(@IntValue AS int), CAST(@BytesValue AS varbinary(max))` と
`UPDATE ... SET int_probe = @IntValue, bytes_probe = @BytesValue` を使います。current SQL Server 2022 fixture では、uncast
`varbinary(max)` statement は provider-limited となり、次の exact な
`Microsoft.Data.SqlClient.SqlException` を測定しました: `Implicit conversion from data type nvarchar to varbinary(max) is not allowed. Use the CONVERT function to run this query.`
この provider exception は catch-up boundary の後、event transaction の外側で保持します。column assignment を持つ uncast `UPDATE`
は query とは別に列の型コンテキストを測定します。PostgreSQL の `SELECT @P` は current PostgreSQL 16.15 fixture では
SQL `NULL` を返しましたが、型なしで portable ではないため、nullable text の列バインドが成功するからといって動作を仮定してはいけません。

## 事前プロビジョニングしたスキーマとホスト所有 SQL ポリシー

初期化の既定値は、従来互換の `CreateOrEnsure` です。deployment migration などで DB オブジェクトを管理する
ホストは `VerifyOnly` を選択できます。

```csharp
builder.Services.AddSekibanDcbMaterializedView(options =>
{
    options.InitializationMode = MvInitializationMode.VerifyOnly;
    options.SqlStatementPolicy = MyHostSqlPolicy.Instance;
});
```

verify-only は projector の初期化経路へ入る前に、宣言的な contract から binding と必要 schema を導出します。
provider の専用 `IMvReadOnlyMvInspector` で catalog と registry を読むだけであり、
`IMvApplyHost.InitializeAsync`、`EnsureInfrastructureAsync`、通常の書込み接続、registration、transaction、commit
は fallback になりません。したがって deployment 側で framework の registry 2 テーブル、projector table、registry
binding row まで用意します。binding の不足や不一致は型付きエラーで停止し、自動 seed は行いません。zero-DDL の保証は
Sekiban が所有する接続の境界に限られ、任意の user/projector code はこのプロセス境界の外です。

VerifyOnly は schema gate 成功後も隔離されたままです。target checkpoint の capture、空履歴の catch-up、public refresh、
event apply は mutating command なので、public boundary で secret-free な型付き
`MvTransitionNotAllowedException` として拒否されます。activation と forced reverse は
`MvActivationFailureReason.TransitionNotAllowed` を返します。observation は正当な read のままです。registry の mutating API
へ到達せず、成功後の fallback write もありません。
executor と Orleans Grain は、この mode では通常の projector 初期化、subscription、refresh timer、書込み用 registry 接続を開始しません。
専用 inspector 自身が read-only 経路を選びます。SQLite は `Mode=ReadOnly`、PostgreSQL は
`default_transaction_read_only=on`、MySQL は read-only transaction session を使用します。SQL Server は専用の
inspection principal を使用し、standalone instance で `ApplicationIntent=ReadOnly` を強制能力として扱いません。
`MvOptions.SqlServerInspectionConnectionString` に独立した最小権限の inspection principal（例えば DML/DDL 権限を
持たない `db_datareader` 相当の database user と、`VIEW DEFINITION` など契約に必要な非書込み metadata 権限）を
設定します。この capability が未設定または確立できない場合、catalog inspection 前に
`UnsupportedProviderCapability` の型付き failure で停止します。registry entry、active pointer、catalog metadata は inspector
経由だけで読み取り、provider の catalog allowlist は read-only です。SQLite の metadata は書込みを伴う PRAGMA ではなく
table-valued PRAGMA catalog function を使い、取得可能な declared length、precision/scale、generated expression を導出します。

### VerifyAndExecute（事前プロビジョニング済み実行）

`VerifyAndExecute = 2` は、schema deployment を host が所有しつつ、事前に用意した database に対して通常の
materialized-view lifecycle を実行する mode です。`VerifyOnly` と同じ declarative schema verification を行いますが、
infrastructure の ensure、DDL、registry binding の seed は行いません。projector DML、checkpoint/status 更新、
active-pointer CAS は明示的な Enforced policy がある場合だけ許可されます。

```csharp
builder.Services.AddSekibanDcbMaterializedView(options =>
{
    options.InitializationMode = MvInitializationMode.VerifyAndExecute;
    options.SqlStatementPolicyMode = MvSqlStatementPolicyMode.Enforced;
    options.SqlStatementPolicy = MyHostSqlPolicy.Instance;
});
```

policy の未設定、`Legacy` policy mode、互換 allow-all policy は、store/source/connection/projector より前に型付き
`MvVerifiedExecutionConfigurationException` になります。未知の numeric mode も作業前に fail-closed です。

| Mode | schema verify | ensure / DDL / registry seed | projector DML | lifecycle DML |
| --- | --- | --- | --- | --- |
| `CreateOrEnsure` (0) | なし | 可 | 可 | 可 |
| `VerifyOnly` (1) | あり | 不可 | 型付き拒否 | 型付き拒否 |
| `VerifyAndExecute` (2) | あり | 不可 | `Enforced` + 明示 policy 時のみ可 | `Enforced` + 明示 policy 時のみ可 |

PostgreSQL では object を owner/migration role で provision し、runtime role には必要な DML と catalog visibility
だけを grant します。schema の CREATE と object ownership は grant しません。通常は schema の `USAGE` と、MV および
framework registry table への `SELECT` / `INSERT` / `UPDATE` / `DELETE`（必要なら sequence usage）だけを付与し、
`CREATE` / `ALTER` / `DROP` は拒否します。integration proof は実際にこの DDL-denied role を使い、3 つの DDL verb の
negative control も確認します。evidence には connection string、password、SQL value などの secret を出力しません。

mode 2 は最初の projector DML / registry command より前に apply batch 全体を collect して authorize します。policy deny の
場合は view row、registry checkpoint/status、active pointer が変わりません。将来の実装が authorization より先に実行すると、
この deny test は red になります。

state を読む projector には、whole-batch の追加境界があります。重複と current-position の filter 後に 2 件以上となる
`VerifyAndExecute` batch では、`QueryRowsAsync`、`QuerySingleOrDefaultAsync`、`ExecuteScalarJsonAsync` と typed row-mapper
 extension が型付き `MvStateReadingBatchNotSupportedException` で拒否されます。この exception は観測した
 `EventCount` を持ち、provider query は実行されません。projector が exception を catch して fallback statement を返しても
 attempt は latch され、executor は policy authorization、projector DML、registry checkpoint mutation の前に再 throw します。
single-event の state read と、query-free projector の multi-event fold は引き続き利用できます。executor は batch の分割、retry、
別 projector 経路への暗黙の fallback を行いません。

Orleans catch-up boundary ではこの条件を permanent unsupported として扱い、安定した error code
`state-reading-batch-not-supported`、安全な診断文、event count を返します。grain は `CatchUpHalted` を可視化して停止し、
last error を保持します。synthetic completion や replay は生成しません。

caller は catch-up の `BatchSize = 1` を設定でき、明示的な 1 event の direct call も引き続き利用できます。
`BatchSize` は executor 全体に適用される `MvOptions` の設定であるため、`1` では event を順番に 1 件ずつ fold し、
event ごとに transaction を行う性能との trade-off があります。この guard が対象にするのは framework の query port
経由の read であり、custom user code が行う任意の external effect や external service の read まで検出・制御するものではありません。

verify-only に対応する projector は、format version `1` の追加された `MvSchemaContract` /
`IMvSchemaRequirementsProvider` 契約で target schema を宣言します。

```csharp
public IReadOnlyList<MvSchemaTableRequirement> GetSchemaRequirements(
    MvDbType databaseType,
    IMvTableBindings tables) =>
[
    new(
        "forecasts",
        tables.GetPhysicalName("forecasts"),
        [
            new("forecast_id", MvSchemaTypeFamily.Guid, false),
            new("location", MvSchemaTypeFamily.String, false),
            new("forecast_date", MvSchemaTypeFamily.DateTime, false),
            new("temperature_c", MvSchemaTypeFamily.Integer, false),
            new("summary", MvSchemaTypeFamily.String, true)
        ],
        ["forecast_id"])
];
```

verifier は mismatch を deterministic な順序で全件報告します。type、nullability、primary key に加えて、正規化した
default、必要な index（列順と unique 性）、generated column の意味と式、文字列サイズ、numeric の precision / scale も contract で表現できます。
provider-neutral な検証は PostgreSQL、MySQL、SQL Server、SQLite の native metadata へそれぞれ変換して実行されます。
table / column の不足、type・nullability・key・metadata の不一致、schema contract
不足、metadata capability 非対応は、型付き `MvInitializationException` と `MvInitializationFailureReason` になります。
これらは event read、view write、registry mutation、catch-up、activation より前に発生します。そのため schema contract
を実装していない host も verify-only では fail-closed になります。

互換性の proof には公開済み `10.14.1` package を参照して restore / build した binary consumer を含めています。
branch の assembly を出力先へ差し替えた後、再コンパイルなしで実行します。詳細は
[`Sekiban.Dcb.MaterializedView.BinaryConsumer`](../../dcb/tests/Sekiban.Dcb.MaterializedView.BinaryConsumer/README.md) を参照してください。

projector が返すすべての initialization / apply SQL 文は、provider 実行前に host 所有の
`IMvSqlStatementPolicy` へ渡されます。`MvSqlStatementContext` には正確な service id、view name / version、
`Initialization` または `Apply` phase、正確な `ProjectorInitialize` / `ProjectorApply` / `ProjectorQuery` origin、
provider の `DatabaseType`、logical / physical table binding、SQL text、parameter metadata が含まれます。
policy は optional な rule id を付けて `MvSqlPolicyDecision.Allow(ruleId)` または `Reject(reason, ruleId)` を返せます。

```csharp
public sealed class MyHostSqlPolicy : IMvSqlStatementPolicy
{
    public static MyHostSqlPolicy Instance { get; } = new();

    public ValueTask<MvSqlPolicyDecision> EvaluateAsync(
        MvSqlStatementContext context,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(
            context.Phase == MvSqlStatementPhase.Initialization
                ? MvSqlPolicyDecision.Reject("Initialization SQL is migration-owned.")
                : MvSqlPolicyDecision.Allow());
}
```

拒否は型付き `MvSqlPolicyRejectedException` になります。safe failure には service / view / version、phase、正確な origin、
provider、rule id、statement index / batch size、SQL fingerprint が含まれますが、SQL や parameter value はコピーされません。
initialization の拒否は `EnsureInfrastructureAsync` や provider command より前に起きます。apply の拒否は projector SQL や
registry checkpoint を commit する前に event transaction を rollback します。
`Legacy` mode では既存の raw `Connection` / `Transaction` access を source-compatible に維持します。SQL 境界を強制する
host は `Enforced` mode を選びます。

```csharp
options.SqlStatementPolicyMode = MvSqlStatementPolicyMode.Enforced;
```

Enforced mode は `QueryRowsAsync`、`QuerySingleOrDefaultAsync`、`ExecuteScalarJsonAsync` の provider port の前で policy を
評価し、raw connection / transaction を projector に公開しません。initialization / apply batch は最初の SQL を実行する前に
全 statement を preflight します。`VerifyAndExecute` では event batch 全体の all-or-nothing boundary も追加されます。policy の未登録、fault、invalid decision、deny は typed reason 付きで fail-closed し、
cancellation は `OperationCanceledException` のままです。runtime は SQL の先頭 keyword で判断しないため、mutating CTE、comment、
multi-statement text の許可可否は host の allowlist が決めます。

hosted worker も同じ中央 initialization gate を使います。verify-only では verification failure を faulted status として公開し、
retry interval 後に再試行します。verification 成功後は mutating catch-up lifecycle に入らず停止します。ensure mode へ fallback しません。

キャッチアップ中に連続失敗回数が `MaxConsecutiveFailuresBeforeStop` に達すると、ホストのワーカーはそのビューだけを停止します。
`NotSupportedException` の場合は直ちにそのビューを停止します。ホストを再起動するまで停止は続きます。
他のビューは同じサイクル内で処理を続け、ワーカーは次のハートビートで停止したビューの `Faulted` 状態を公開します。
停止したビューが 1 つ以上あり、実行中のビューがなくなるとワーカーは終了します。退役したビューは登録から除外し、停止数には含めません。

### dcb-v10.15.0 migration note

以前に zero work で成功したように見えた `VerifyOnly` の command call は、型付き failure になります。事前プロビジョニング済み
worker を実行したい host は、意図的に `VerifyAndExecute` へ移行し、Enforced の non-allow-all policy と DML 限定の
database role を設定してください。既存の `CreateOrEnsure`、CLR method signature、enum value 0/1 は変更しません。

package の既定値は `CreateOrEnsure`、`Legacy`、`MvAllowAllSqlStatementPolicy` のままであり、新しい境界を選ばない既存 caller の
動作を維持します。

## 順序保証と冪等性

リプレイやイベントの再配信に備える追加の防御として、プロジェクター SQL の冪等性を維持してください。同じ Orleans
クラスタ内にも適用されます（[Grain ディレクトリと重複活性化](10_orleans_setup.md#grain-ディレクトリと重複活性化)参照）。下記の
2種類の行を区別してください。

- **最新値で上書きする行**（最新イベントの状態を表す行）: 古いイベントの再配信が新しい状態を上書きしないよう、
  下記の `_last_sortable_unique_id` ガードを使ってください。同じイベントの再実行に対してだけ冪等な upsert では
  不十分です。
- **加算・集計型の行**（カウンタ、合計、追記リスト）: 最新の sortable ID のガードだけでは、重複活性化が順不同で
  適用したときに古いイベントの加算が欠落します。同じトランザクション内で適用済みイベント ID を台帳テーブルに
  記録して記録済みのイベントをスキップするか、`count = count + 1` のような加算ではなく元の行から集計を再計算して
  ください。

catch-up のトランザクションは、対象行の SQL より先にレジストリ行を `logical_table` 順にロックします。
PostgreSQL / MySQL は `FOR UPDATE`、SQL Server は `UPDLOCK, HOLDLOCK`、SQLite は activation と同じ
no-op UPDATE の write fence 後に読み取ります。activation の `ORDER BY view_version, logical_table` と整合する順序です
（SQLite は service/view 全体を fence します）。projector SQL と checkpoint 更新は同じトランザクションで実行します。

ロック中の位置とバッチの開始位置を、共通の正規化で比較します。Unknown / LegacyNull は null、KnownZero は
`SortableUniqueId.MinValue`、それ以外は最初の non-null の既知位置です。最初の empty-batch 更新も、空バッチの判断に
使った元のレジストリ snapshot にこの helper を適用して期待値を作ります。新しい logical table が Unknown で、
他の行が KnownZero の場合にも更新が一度で収束します。

Mode 2 (`VerifyAndExecute`) の敗者はバッチ全体を rollback し、適用件数 0 の `MvCatchUpOutcome.Superseded` を返します。
Mode 1 (`CreateOrEnsure`) は各イベントで、自分が直前に commit した位置を期待値にします。途中で競合した場合は
commit 済みの件数と最後の ID を `Progressed` として報告します。最初の commit 前の競合は `Superseded` です。
Superseded は failure counter と stall budget を消費しません。同じ正規化済み開始位置で 3 回連続すると、
`apply-superseded-without-progress` の retryable failure に昇格します。位置の変化または競合以外の結果で回数を
reset します。hosted worker は Superseded 後も通常の poll interval を待ちます。

`MvApplySource.Stream` は位置比較と Superseded 処理のみを省略します。レジストリ行を対象行より先にロックする順序は
同じですが、stream payload の重複には冪等 SQL が必要です。Orleans grain の stream は catch-up を起こす hint のみです。
stale active generation の拒否は別の follow-up です。
`IMvRegistryStore.SupportsApplyLocking` の既定値は false で、4 つの組み込み provider では true です。
ロック非対応の store は executor ごとに 1 回警告を出し、ロックによるガードなしで適用します。この場合、
並行 applier がイベントを二重適用する可能性があります。ガードを維持するため、`LockEntriesForApplyAsync` を
実装し、`SupportsApplyLocking = true` を返すことを推奨します。decorator は `SupportsApplyLocking` と
`LockEntriesForApplyAsync` の両方を必ず転送してください。転送しないとガードを暗黙に失います。
既存の protected executor signature は維持します。protected `CompleteCatchUpAsync` path は snapshot の
`OriginalEntries` と比較します。手動で構築した snapshot では、その checkpoint を期待値にします。
テーブル binding 用の実際のレジストリ行は、常に期待値とは別に読み取ります。

マテリアライズドビューはリプレイ可能である必要があります。基本パターンは次の通りです。

- 各行に `_last_sortable_unique_id` を持つ
- 受信イベントの sortable id が新しいときだけ更新する
- 順序の正本は event store とする

例:

```sql
UPDATE some_table
SET value = @Value,
    _last_sortable_unique_id = @SortableUniqueId
WHERE id = @Id
  AND _last_sortable_unique_id < @SortableUniqueId;
```

これにより、catch-up と stream 適用が最終的に同じ状態へ収束できます。

### classic Orleans の通知駆動 catch-up（SEK-G57）

classic Orleans mode 1 では、stream payload は inline 適用の入力ではなく、durable receipt と wake-up hint です。grain は
bounded な scalar hint 状態だけを記録し、その後 service-scoped event store を sortable id の厳密な昇順で読み、1 回につき
高々 `BatchSize` batch を適用します。single-flight guard は重複する catch-up を防ぎます。正当な zero-row catch-up は必要な
場合に boundary を進めますが、durable read を次の batch まで止めません。public な caller-sequenced
`ApplySerializableEventsAsync` の境界と direct stream の zero-row semantics は変更しません。

catch-up は progress、empty、unsafe-window、no-progress、failed-read、retryable-failure、permanent unsupported の outcome を
明示します。新しい hint に対する empty/unsafe observation は event が `SafeWindowMs` 内にある間は defer されます。safe-eligible
で成功した empty/unsafe observation だけが `CatchUpStallThreshold` の budget を消費し、failed read と retryable failure は budget
を pause し、診断用 hint は保持します。retryable failure は `MaxConsecutiveFailuresBeforeStop` で bounded に再試行し、permanent または
exhausted failure は `CatchUpHalted` として停止します。このとき error、hint sortable id、観測時刻を保持し、Active や completed の
lifecycle を捏造しません。halt 後の再試行境界は明示的な `RefreshAsync` または fresh activation です。hint の再入場は lifecycle-settlement
flag を設定せず、activation と `RefreshAsync` が settlement boundary のままです。

G58 はこの通知駆動 baseline に、通知なしの定期 idle polling と settled epoch の invalidation を追加します。
historical repair、cursor rewind、generation の自動切り替えは行わず、明示的な運用操作として扱います。

### classic Orleans の idle recovery と settled epoch（SEK-G58）

実行中のビューはアイドル時もキャッチアップタイマーによってアクティブな状態を維持します。
回収前にタイマーが作動するように、`PollInterval` を Orleans の回収までの時間（collection age）より短く設定してください。
停止中、退役済み、または検証専用（verify-only）のビューは回収されることがあります。

settlement 後も、新しい stream 通知なしで耐久 event store を定期的に確認します（idle probe）。ビューは stream の通知で更新され、
idle probe は通知が失われたイベントを見つけるためだけのものです。間隔は `MvOptions.IdleProbeInterval`（既定 60 秒）で、
`max(PollInterval, max(0, SafeWindowMs))` より短くはなりません。pending hint または処理中の work がある間は `PollInterval` を使うので、
通知が届いたイベントの反映の速さは変わりません。safe window 内のイベントを見つけた probe の次は、この短いほうの間隔で確認します。
11.2.1 までは常に短いほうの間隔（既定で 5 秒）でした。

- probe はビューごとに event store を 1 回読みます。読み取りごとに課金される store（Cosmos DB、DynamoDB）では、
  間隔が短いと、誰も使っていない間も費用がかかります。
- 間隔を長くすると、通知が失われたイベントの反映が遅れます。ほかの場所で行われた active version、generation、target の変更にも、
  idle の grain は次の probe、通知、または `RefreshAsync` で気づきます。
- `IdleProbeInterval = TimeSpan.Zero` にすると 11.2.1 と同じ間隔になります。
- この設定を使うのは Orleans の grain だけです。hosted worker は通知を受けないので、`PollInterval` ごとに読みます。
- unsafe-window のビューも通知を受けず、idle 中は 1 秒ごとに読みます。読み取りごとに課金される store では、
  登録時（`AddSekibanDcbUnsafeWindowMvSqlServer` など）の `idleDelay` を長くしてください。その分、新しいイベントの反映は遅くなります。

`SafeWindowMs` の既定値は 5000 のままです。probe は絶対的な latency を保証しません。
各 tick は G57 の `BatchSize` 上限、scalar hint 状態、single-flight guard、process semaphore を維持します。
failed read、unsafe-window 待ち、permanent failure、再試行上限到達は既存の異なる outcome と halt 診断を維持し、
idle probe が成功した completion を捏造することはありません。

settled epoch は正確な serving version、active generation、registry の current/target checkpoint truth と lifecycle state
を含みます。duplicate hint と変更のない idle observation は settled epoch を再利用します。epoch の変更または明示的な
`RefreshAsync` は再び guarded settlement を必要とし、G57 の registry/pointer lock、eligibility、failure、supersession
の検査を維持します。

回復テストでは、適用前の durable receipt と、restart 前に適用が commit 済みの場合を区別します。新しい activation は
追加通知なしで未適用の durable event を発見でき、commit 済みの event は再適用しません。この保証は 1 view 1 writer と
visible safe prefix を前提とし、distributed exactly-once を保証しません。receipt metadata と CatchUp 適用の provenance は
区別します。public apply API、hosted worker、他の materialized-view mode の既存契約は維持します。

## レジストリで管理するもの

ランタイムは logical table ごとに次の運用情報を保持します。

- service id
- view name / active version
- logical table 名と物理 table 名
- current position / last sortable unique id
- 適用済みイベント数
- stream 側 / catch-up 側の最終適用 sortable id

`MvRegistryEntry.CurrentCheckpointTruth` と `TargetCheckpointTruth` がチェックポイントの正本です。それぞれは明示的な
`Known` / `Unknown` 状態と provenance（適用したイベント、権威的な空履歴など）を持ちます。known zero は
`SortableUniqueId.MinValue` で表し、unknown とは別の状態です。nullable の `CurrentPosition` / `TargetPosition` は
ソース互換性と legacy 行の表示のために残っていますが、それだけで readiness や順序を判定することはありません。

4 つの relational provider はチェックポイント列を追加して正本を保存し、既存の registry 行を失わずに migration
します。legacy の null は `Unknown(LegacyNull)` として復号されます。シリアライズされた truth が不正なら型付きの
`MvCheckpointMalformedException` を返し、どちらかが unknown または malformed の比較・readiness 判定は fail closed
になります。

用途は次の通りです。

- 現在有効な物理テーブルの解決
- 運用向け status 表示
- catch-up 中か ready か active かの判断

### 権威的な activation（SEK-G27）

MV の初期化が成功したことや active 行が存在しないことだけでは、version を active にしません。activation の境界で
まず event store の head を `Known` target として取得し、`MvCheckpointProvenanceKind.AuthoritativeTargetCapture` の
provenance を付けます。その後、candidate は service/view/version の identity、`Ready` lifecycle、`Known` の current と
target、legacy ではない provenance、current が取得済み target 以上であることを満たす必要があります。Unknown、malformed、
stale、behind、faulted、unsafe な candidate は型付き拒否となり、active pointer を変更しません。G24 の sampled status や
event count は診断情報に過ぎず、cutover の証拠には使いません。

4 つの relational registry store は `TryActivateAsync` を提供します。この操作は provider の 1 transaction 内で、期待する
active version と単調増加する generation、さらに candidate の checkpoint snapshot 全体を比較します。競合または superseded
された試行は型付き conflict を返し、以前の pointer を保持します。初回 activation も同じ capture、eligibility、
compare-and-switch 経路を通るため、active 行がないことは許可ではなく、比較対象の一つに過ぎません。

### 並行 generation、切替、rollback（SEK-G29）

`IMvGenerationCoordinator` は、厳密な 1 つの `(service, view)` ごとに generation の準備と切替を調停します。N+1 の
準備には既存の version 別 apply engine を使い、active な N を clear したり checkpoint を共有したり停止したりしません。
通常の forward / reverse は `SwitchAsync` だけを使い、SEK-G27 の権威的 eligibility と provider の atomic な
active-version/generation compare-and-switch を通ります。失敗、stale、競合した要求では active pointer は変わりません。
以前の generation と物理 table は診断と、eligible な通常 reverse のために保持されます。

通常 read の `MvOrleansQueryAccessor.GetAsync` は操作開始時に active pointer を 1 回解決し、その version の entries と
Orleans grain を返します。明示的な version 診断だけは別名の `GetPinnedAsync` を使います。`GetAsync` に渡す projector の
version で通常の active routing を上書きすることはできません。

break-glass rollback は別 API の `ForceReverseAsync` です。reverse 専用で、免除できるのは checkpoint の freshness/truth
だけです。保持した version は厳密な service/view/version identity で存在し、安全な `Ready` lifecycle である必要があり、
期待する active version と generation は引き続き atomic に fence されます。forced switch は `switch_kind=forced`、operator
が指定した reason、timestamp を永続化します。この metadata は lifecycle publication seam から既存の G24 typed / V1
serialized observation へ push され、read 時に MV target database を open/query しません。通常 API に forced-forward の
flag や mode はありません。

### Active version の refresh と status の atomic restore（SEK-G57）

すでに serving 中の version は、refresh や restart 後に event を再適用している間も `Active` のままです。
runtime は serving version に対して一般的な `CatchingUp` downgrade を永続化せず、同じ version が active pointer に
なっている競合時にも provider の status update が downgrade しないよう guard します。serving ではない candidate は
従来通り `CatchingUp`、`Ready` を経由でき、通常の cutover、fault、retire の lifecycle は維持されます。G24 の
publication は、この target registry lifecycle ルールから独立しています。

追加された `IMvRegistryStore.TryRestoreActiveStatusAsync` は、active pointer や generation を変更せずに serving
version の status だけを修復する境界です。request は正確な service/view/version、active generation、完全な table 数、
logical/physical table identity、許可する lifecycle status、current checkpoint truth の最小値、権威的な target truth
を固定します。1 つの provider transaction 内で registry の完全な行集合を deterministic な順序で lock してから active
pointer を lock します。その後、pointer generation、target truth の完全一致、Known かつ non-legacy で request より
後退せず target 以上である current truth を検証します。`CatchingUp` と `Ready` の行だけを `Active` にし、既存の
`Active` 行と checkpoint、position、count、wire field はすべて保持します。行不足、fault、unknown、target の再取得、
後退、identity/generation の不一致は rollback して拒否し、完了を捏造しません。古い custom store は追加された既定の
`NotSupportedException` となり、runtime は serving lifecycle を保持して `Ready` write へ fallback しません。

4 provider は native な serialization boundary を使います。PostgreSQL と MySQL は順序付き `FOR UPDATE` row lock、
SQL Server は `UPDLOCK, HOLDLOCK`、SQLite は row-level lock がないため ordered registry write fence を使います。
local transaction の deadlock、serialization、SQLite の busy/locked は、新しい connection と新しい read boundary で
request の有限 bound まで retry し、上限到達時は型付き retryable result を返します。caller-owned transaction では
savepoint を作り、reject、cancellation、provider failure ではそこへ rollback します。`VerifyOnly` はこの lifecycle
mutation を呼びません。

### 明示的な historical recovery（SEK-G58）

durable read は現在の cursor より厳密に後の、昇順で最小の有限 prefix を読みます。cursor 以下で後から visible になった
イベントは自動的に検出・修復しません。SUID は distributed commit sequence ではありません。

historical correction では candidate projector/version を register し、`PrepareGenerationAsync` を実行します。candidate の
内容と checkpoint を durable event と比較し、eligibility を検証してから、別途認可された `SwitchAsync` を使います。
candidate の準備だけでは serving pointer は動かず、serving generation を直接修復しません。N+1 の acceptance test は、
serving pointer、checkpoint、破損状態を維持したまま candidate の内容が正しくなることを確認します。
cursor rewind、table の delete/reset、version の自動選択は追加しません。

## apply 時の own-table binding

native apply host は、各 apply context に加法的な `IMvApplyTableBindings` capability を公開します。これは host
が所有する logical-to-physical binding の、呼び出し単位で不変な snapshot です。第二の table 登録 API ではなく、
`IMvTableBindings`、`IMvApplyContext`、既存の constructor は変更しません。projector が自分の physical name を必要と
する場合は optional capability を調べ、binding がない場合は SQL を出力する前に失敗できます。

```csharp
if (ctx is not IMvApplyTableBindings ownTables ||
    !ownTables.TryGetPhysicalName("orders", out var ordersTable))
{
    throw new InvalidOperationException("The required own-table binding 'orders' is unavailable.");
}

var sameTable = ownTables.OwnTables["orders"]; // key がなければ KeyNotFoundException
```

host は projector code の前に snapshot を取得するため、後から行われる登録は実行中の apply を変更せず、並行する
apply 同士も alias を共有しません。したがって、別の projector instance が provision した binding に対して、新しい
projector instance は `InitializeAsync` を呼ばずに `VerifyAndExecute` を実行できます。ただし executor は先に検証を行い、
configured な enforced SQL policy を要求します。`VerifyOnly` は projector apply を呼ばず実行を拒否するため、この
capability による write も行いません。

この capability を採用するには projector code が apply-time binding を読むよう更新しますが、保存済みデータの migration
は必要ありません。SQL statement policy は宣言した table contract を検査できますが、custom projector code 内の任意の
query SQL が安全になることを保証する機能ではありません。host は利用する policy を選択し、引き続き検証してください。

## テーブルのクエリ方法

物理テーブル名をアプリ側で決め打ちしないでください。`IMvOrleansQueryAccessor` を使って解決します。

```csharp
var context = await mvQueryAccessor.GetAsync(projector);
var forecastEntry = context.GetRequiredTable("forecasts");

await using var connection = new NpgsqlConnection(context.ConnectionString);
await connection.OpenAsync();

var rows = await connection.QueryAsync<WeatherForecastMvRow>(
    $"SELECT * FROM {forecastEntry.PhysicalTable} WHERE is_deleted = FALSE");
```

query context から取得できるもの:

- `DatabaseType`
- `ConnectionString`
- `Entries`
- `Grain`

`Grain` は status 確認や、ある `SortableUniqueId` が受信済みかどうかの待機にも使えます。

## 通常のビューで外部値を使う

`IMvExternalValueProjector` を実装します。`UsesExternalValue(ExternalValueRef reference)` は既定で宣言された参照をすべて受け入れます。必要な参照だけを選ぶには、このメソッドをオーバーライドします。ネイティブホストは適用用の接続を開く前に、整列済みのバッチ全体の外部値を先読みします。最初の読み取りに先立って必要なプロバイダーをすべて解決します。未登録のプロバイダーは構成エラーです。

`IMvExternalValueContext` の `Values.Get(reference)` で同期的に読み取ります。未宣言の参照やフィルターで除外した参照には `InvalidOperationException` が発生します。省略可能な `Providers` レジストリ経由で直接呼び出すと、入出力の間もトランザクションとレジストリのロックを保持します。

先読みや直接呼び出しで `ExternalValueUnavailableException` が発生すると、ホストのワーカーと Orleans の `MaterializedViewGrain` は失敗回数に加算せず、ビューごとに再試行します。待ち時間は 1 秒から倍増し、上限は 60 秒です。Grain はその値と `MvOptions.PollInterval`（既定は 1 秒）の長い方を使うため、設定によっては 60 秒を超えます。

削除イベントには `DELETE` または `UPDATE` の SQL を返します。`Enforced` では該当する文を SQL ポリシーで許可してください。削除の順序とリプレイについては[外部値](25_external_values.md)を参照してください。

## 旧バージョンを廃止する

廃止はサービスごとに通常のビューの特定バージョンに対して行い、取り消せません。Unsafe Window 版とステータスのハートビートはこの API の対象外です。

1. 別のバージョンに切り替え、**すべてのホスト**から旧プロジェクターの登録を外します。
2. データベースを共有する全ホストを更新し、組み込みの実行器と適用時にロックを取るストアを使います。ロックに対応しない旧デコレーターでは処理中の DML が実行されることがあります。適用とクエリのすべての文でトランザクションを維持し、暗黙にコミットする MySQL の DDL は避けてください。
3. `MvOptions.EnableVersionRetirement` を `true` にします（既定は `false`）。廃止時にプロジェクターの SQL は実行されませんが、`VerifyAndExecute` では `Enforced` が必要です。

`IMvVersionRetirement.RetireAsync(viewName, viewVersion, expectedActiveVersion, serviceId, cancellationToken)` を呼びます。末尾の 2 引数は省略できます。Orleans では `MvGenerationCoordinatorGrainKey.Build(serviceId, viewName)` をキーに `IMvVersionRetirementGrain.RetireAsync(viewVersion, expectedActiveVersion)` を呼びます。必須の `expectedActiveVersion` で並行する切り替えを検出します。廃止済みの行でも毎回照合します。

| `MvRetirementOutcome`（`MvRetirementResult.Outcome`） | 意味と対応 |
|---|---|
| `Retired` | 廃止完了または廃止済み。物理テーブルは残ります。 |
| `RejectedNotEnabled` | 廃止機能が無効です。有効化の前に前提条件を確認します。 |
| `NotSupported` | ホスト、実行器、ストアの対応状況を確認します。 |
| `RejectedActiveVersion` | 対象が使用中です。先に切り替えます。 |
| `RejectedActiveMismatch` | 想定と異なるため、現在のバージョンを再取得します。 |
| `RejectedNoActiveVersion` | アクティブなバージョンがありません。 |
| `NotFound` | 登録行がありません。対象の指定を確認します。 |
| `Aborted` | コミット前に中止されました。再試行します。 |
| `CommitUnknown` | コミットの応答を確認できません。レジストリの状態を調べるか、現在のアクティブバージョンで再試行します。成功していても古い想定値では拒否されます。 |

`Retired` の行があると再作成、適用、切り戻し、クエリコンテキストの新規発行が拒否されます（`MvVersionRetiredException`）。発行の可否はクエリの最終検証で決まり、発行済みのコンテキストは引き続き使えます。ストリームの受信記録、位置、ターゲットのチェックポイントにより、ステータス以外の列は更新されることがあります。

## 廃止したバージョンのテーブルを手動で削除する

運用方針によりテーブル削除 API はありません。運用担当者の責任で次の手順を手動で実施してください。

1. テーブルを使う全サービスで対象バージョンが `Retired` であることを確認します。
2. 発行済みのコンテキストを使う処理も含め、読み取りを停止します。
3. 他のサービス、レジストリ、スキーマ、ビュー、外部キー、権限からの参照を確認し、依存関係を解消します。
4. 廃止したバージョン専用の物理テーブルだけを削除します。
5. **レジストリの廃止済み行は残します。** 削除すると再作成が可能になります。

## マルチプロジェクションとの違い

| 観点 | マルチプロジェクション | マテリアライズドビュー |
| --- | --- | --- |
| 保存先 | Orleans Grain 状態 | SQL テーブル |
| 読み取り経路 | `ISekibanExecutor.QueryAsync` | SQL / Dapper / DB アクセス |
| 向いている用途 | アプリ内部の読み取りモデル | 一覧、レポート、外部参照 |
| 最新性制御 | `WaitForSortableUniqueId` | Grain status + SQL 読み取り |
| スキーマ管理 | 投影 payload | 明示的な table DDL |

両者は排他的ではなく、同じサービスで併用できます。

## 現在のスコープ

現時点の実装範囲:

- DB backend: PostgreSQL、SQL Server、MySQL、SQLite
- 実行ホスト: Orleans
- イベントの正本: ServiceId 単位で解決する既存の DCB event store

サンプル実装 `internalUsages/DcbOrleans.WithoutResult.ApiService` では、

- イベントストアは Postgres
- マテリアライズドビュー用テーブルも別 Postgres 接続で管理
- Orleans が status、buffering、refresh を制御

という構成になっています。

## 実務上の指針

- 最初は 1 projector / 1 logical table から始める
- 行スキーマは明示的かつ単純に保つ
- `_last_sortable_unique_id` は必ず持つ
- 公開するクエリ形に合わせて index を張る
- テーブル定義や投影ロジック変更時は `ViewVersion` を上げる
- 正本は event store であり、マテリアライズドビューは再構築可能にしておく

<!-- sek-g44:mv-production-guidance -->
## DCB template の本番既定値

DCB template は `MvOptions.InitializationMode` を意図的に設定しません。library の既定値は
`CreateOrEnsure` であり、template 固有の mode や test seam を追加せず、新しく生成した application を
初回起動で利用できる状態にします。ただし、これは本番の schema 変更が自動で安全になるという意味ではありません。
`VerifyOnly` が必要な operator は、target schema を事前に provision し、初回起動の利便性を手放すことを
受け入れた上で明示的に選択してください。この運用上の選択は template の既定値を変えるのではなく、application の
deployment policy に置きます。

すべての DCB テンプレートは常にマテリアライズドビューを動かし、画面の一覧をビューから読みます。天気の画面だけは
メモリー上のプロジェクションから読みます。Decider 以外のテンプレートでは、画面の切り替えで同じ一覧をメモリー上の
プロジェクションから読むこともできます。

テンプレートは `PollInterval` を 200 ミリ秒、`SafeWindowMs` を 1000 にしています（API の設定
`MaterializedView:SafeWindowMs`。ライブラリの既定値は 5000）。そのため、コマンドの結果は通常 1〜2 秒で一覧に現れます。
値を小さくすると速くなりますが、許容できる遅れも小さくなります。別のインスタンスがこの時間より遅れてコミットした
イベントは、ビューを作り直すまで一覧に現れないことがあります。

## 関連資料

- [マルチプロジェクション](04_multiple_aggregate_projector.md)
- [クエリ](05_query.md)
- [ストレージプロバイダー](11_storage_providers.md)
- `internalUsages/Dcb.Domain.WithoutResult/MaterializedViews/WeatherForecastMvV1.cs`
- `internalUsages/DcbOrleans.WithoutResult.ApiService/Program.cs`

## キャッチアップでのコールド履歴

イベントストアと `IEventStoreFactory` は `AddSekibanDcbColdEventHybridRead()` より前に登録してください。このメソッドは singleton に加えて最後の factory 登録を装飾するため、classic MV キャッチアップ、durable subscription、サービス別 projection キャッチアップもコールドセグメントからホット末尾へ読み進めます。grain の factory 分岐は、設定に応じて hybrid のコールド用バッチサイズとセグメント境界 snapshot を使います。コールドデータがあるのは exporter のあるサービスだけで、その他は manifest がないためホットを読みます。

MV は引き続き `MvOptions.BatchSize` を使います。連続したリスト読み取りはサービスごとに一つの不変な保持セグメントを共有し、open とパースの繰り返しを減らします。stream 経路は利用しません。メモリは holder あたり最大一つのパース済みセグメントです（既定 100,000 イベント、export は `SegmentMaxBytes` で制限され、パース後のオブジェクトの追加コストがあります）。前の cursor、充填時の cursor からの再試行、別セグメント、別サービスはミスになり、異なるセグメントを交互に読むと毎回全体をパースする場合があります。idle の内容は短い固定 timeout 後の次のリスト読み取りで初めて解放されるため、放棄された consumer の参照はそれまで残ります。[正確なヒット条件と制限](19_cold_events.md#リスト読み取りの保持セグメント)を参照してください。

hybrid read は安全境界で分割したコールド範囲とホット末尾を連結し、重複除去や結果のソートを行いません。segment の open・パース失敗は元の cursor からの完全なホット読み取りへフォールバックし、何も保持しません。充填では末尾までパースするため、要求バッチより後の壊れた行でもフォールバックします。失敗した読み取りで MV checkpoint は進みません。manifest のストレージ読み取り失敗は manifest なしですが、デシリアライズ失敗は MV と subscription でも例外となります。ホットイベントは削除しません。manifest の欠落範囲や、パースに成功した短いセグメントは検出しません。
