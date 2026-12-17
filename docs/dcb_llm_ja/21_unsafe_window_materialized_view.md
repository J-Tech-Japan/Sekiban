# Unsafe Window マテリアライズドビュー

> **ナビゲーション**
> - [マテリアライズドビュー基礎](20_materialized_view.md)
> - [コアコンセプト](01_core_concepts.md)
> - [マルチプロジェクション](04_multiple_aggregate_projector.md)
> - [外部値](25_external_values.md)

## 仕組み

1 イベントの更新対象が最大 1 行で、タグによるリプレイでその行を復元できる場合に使います。キャッチアップの結果は `_unsafe` に反映され、`SafeWindow` の経過後にキーごとのイベントを順にリプレイして `_safe` に昇格します。通常のクエリには `_current_live`、論理削除の調査には `_current` を使います。複数テーブルや複数行の更新には[通常のビュー](20_materialized_view.md)を参照してください。

## プロジェクターの契約

`IUnsafeWindowMvProjector<TRow>` を実装します。`ViewName` と `ViewVersion` で保存先を識別し、`SafeWindow` で昇格までの待ち時間を指定します。

- `Schema` には `UnsafeWindowMvSchema` を使い、業務列ごとに `UnsafeWindowMvColumn`（列名、SQL 型、値の取得関数）を指定します。`TRow` には引数なしの public コンストラクターと、列名に対応する書き込み可能な公開プロパティを用意します。例えば `forecast_id` は `ForecastId` に対応します。
- `GetProjectionKey(Event ev)` は行を読み込む前にペイロードからキーを取り出します。対象外なら `null` を返します。
- `Apply(TRow? current, Event ev)` はストリームとリプレイの両方で 1 件ずつ決定的に状態を更新し、`UnsafeWindowMvApplyOutcome` を返します。結果に含めたキーが抽出したキーと異なると `InvalidOperationException` が発生します。
- `TagsForProjectionKey(string projectionKey)` は対象キーに影響する全イベントを取得できるタグを返します。

### キーの正規化

プロジェクターでキーの表記を統一してください。結果の検証と共有タグのリプレイでは正規化せずに序数比較します。データベースの照合順序で等しいキーは、序数比較でも一致する必要があります。消去後もキーは残るため、個人情報を含まない識別子を使ってください。

## 登録

```csharp
builder.Services.AddSekibanDcbUnsafeWindowMv<WeatherForecastUnsafeWindowMvV1, WeatherForecastUnsafeRow>(
    builder.Configuration,
    connectionStringName: "DcbMaterializedViewPostgres");
```

上記は[天気予報のサンプル](../../dcb/internalUsages/Dcb.Domain.WithoutResult/MaterializedViews/WeatherForecastUnsafeWindowMvV1.cs)を PostgreSQL に登録する例です。安全期間は 2 秒です。地名だけを変更するイベントからも予報 ID を取得するため、部分更新の前に現在行を読み込めます。他の拡張メソッドは `AddSekibanDcbUnsafeWindowMvMySql`、`AddSekibanDcbUnsafeWindowMvSqlServer`、`AddSekibanDcbUnsafeWindowMvSqlite` です。`IEventStore` と `IEventTypes` は DI に登録します。

### 複数ビューの登録

プロジェクター型ごとに登録します。行型が同じでも、ビューごとにキー付きサービス（名前解決、初期化、キャッチアップ、昇格）と専用の処理ループが用意されます。同じプロバイダーに同じプロジェクター型を重複登録すると最初の設定が採用され、ホストサービスの生成時に Warning が記録されます。

初期化後、キャッチアップ（既定 256 イベント）、昇格（既定 32 キー）の順に繰り返します。処理件数があればすぐ次の周回に進み、0 件なら `idleDelay`（既定 1 秒）待ちます。停止時のキャンセルを除き、ループが例外を受け取ると必ず待機します。初期化失敗を含む通常のエラーは Error として記録し、`idleDelay` 待ちます。Unavailable の場合は後述の再試行間隔を使います。

## 物理スキーマ（自動生成される DDL）

名前解決時に `sekiban_uwmv_{view}_v{n}` から `{prefix}` を作り、長い名前は短縮します。初期化時に業務列を検証し、新設の 2 テーブルについてもメタデータ列を参照できることを確認します。

| オブジェクト | 列または抽出条件 |
|---|---|
| `{prefix}_safe` | 業務列、`_projection_key`（主キー）、`_is_deleted`、`_last_sortable_unique_id`、`_last_event_version`、`_last_applied_at`、`_safe_confirmed_at` |
| `{prefix}_unsafe` | `_safe` の `_safe_confirmed_at` を `_unsafe_since`、`_safe_due_at`、`_needs_rebuild` に置き換えた構成 |
| `{prefix}_tombstone` | `_projection_key`（主キー）、`_last_sortable_unique_id`（消去境界）、`_last_event_version`（消去回数）、`_erased_at` |
| `{prefix}_checkpoint` | `_id`（主キー、1）、`_last_sortable_unique_id`、`_updated_at` |
| `{prefix}_current` | キーごとに `_unsafe` を優先し、なければ `_safe` を参照 |
| `{prefix}_current_live` | `_current` から論理削除済みの行を除外 |

## 再開位置

キャッチアップは `{prefix}_checkpoint` から再開します。初期化時に行がなければ、従来の `_safe` と `_unsafe` を合わせた `MAX(_last_sortable_unique_id)`（空なら空文字列）を初期値として一度だけ登録します。キャッチアップ時も行が欠落していれば再登録します。過去の読み飛ばしは復元できません。

位置を進めるのはコミットされたストリームバッチだけです。対象外や `NoChange` も含めて末尾まで単調に進み、昇格で進んだり行の消去で戻ったりしません。読み取り済みの位置より前のイベントがすべてコミット済みとは限らず、後からコミットされたイベントは読み飛ばされることがあります。安全期間を超えた遅延には `ViewVersion` を上げて最初から再構築してください。

## ストリーム適用の流れ

1. キーが `null` なら処理を省きます。キーロックの下で、**順序の逆転を調べる前に**消去境界以前のイベントを除外します。
2. `_unsafe` に行があればその位置、なければ `_safe` の位置と比較します。同じか古ければ `_unsafe` に `_needs_rebuild` を立てます。必要なら先に `_safe` の行を複製します。後続の更新でもフラグは残ります。
3. それ以外は現在行または `null` を `Apply` に渡します。`NoChange` では行を変更しません。`Upsert` は `_unsafe` に書き込み、行のバージョンを進め、`SafeWindow` に基づいて `_safe_due_at` を設定します。

## 昇格とリプレイ

期限が来た `_unsafe` の行のうちチェックポイント以下のものだけを期限順に選び、ロック取得後に再確認します。位置がチェックポイントを超えている場合やチェックポイントが未確定の場合は昇格を見送ります。昇格処理 1 回分が 1 トランザクションです。

- 通常は `_safe` の位置と消去境界のうち新しい方の直後から再開します。`_safe` の行は境界より新しい場合だけ使います。`_needs_rebuild` が立っていれば空の状態から、消去境界の直後（境界がなければ先頭）から再構築します。
- どちらもチェックポイントを含む位置までが対象です。タグごとの取得結果をまとめ、イベント ID で重複を除き、Sortable Unique ID 順に並べ、共有タグに含まれる別キーのイベントを除外します。リプレイでは `NoChange` も行のバージョンに数えます。結果を保存し、`_unsafe` の行を削除します。

### キー単位の直列化

| プロバイダー | ストリーム適用と昇格のロック |
|---|---|
| PostgreSQL | `READ COMMITTED` を明示し、キーのハッシュでトランザクション単位のアドバイザリロックを取得します。昇格では取得できないキーを飛ばします。その後 `FOR UPDATE` で読み取ります。 |
| SQL Server | `UPDLOCK, HOLDLOCK, ROWLOCK` を使います。昇格では消去境界の読み取りに限り `LOCK_TIMEOUT 0` を設定し、元に戻します。競合時にそのキーを飛ばすには `XACT_ABORT OFF`（SqlClient の既定）が必要です。 |
| MySQL | `REPEATABLE READ` を明示し、`FOR UPDATE` を使います。昇格では消去境界と `_unsafe` の読み取りに `NOWAIT` を付けて競合キーを飛ばし、チェックポイントは `FOR SHARE` で読みます。デッドロックやロック待ちのタイムアウトでは処理全体を中止し、回数を限って再試行します。 |
| SQLite | データベースの書き込みロックにより、異なるキーへの書き込みも直列化されます。 |

## 論理削除と再作成

`UnsafeWindowMvApplyOutcome.Delete` は既存行の業務列を保持して `NOT NULL` 制約を満たしたまま、`_unsafe` で `_is_deleted` を立てます。元の行がなければストリーム適用では書き込みません。昇格後も論理削除行は `_safe` に残り得ます。後続の `Upsert` でフラグが解除されます。個人情報の消去には使えません。

### Erase と Delete の違い

`UnsafeWindowMvApplyOutcome.Erase` は両テーブルから対象行を物理削除し、業務列を持たない `{prefix}_tombstone` に消去境界を記録します。ストリーム、昇格、再構築のいずれでも境界以前のイベントを無視し、それより新しいイベントで空の状態から再作成できます。例えば位置 12 の行が見えているときに位置 10 の消去が届くと、順序の逆転を検出して再構築を予約します。実際の消去は期限到来後の昇格時で、10 より後のイベントから新しい状態を作れます。

MVCC の旧版、WAL、バイナリログ、バックアップにはコピーが残り得ます。イベントストアの元のペイロードも残ります。暗号鍵の破棄や[外部値](25_external_values.md)の利用を別途検討してください。

## アップグレードとローリングデプロイ

**`Erase` の使用前に対象ビューを実行する全ホストを更新してください。** 旧ランタイムは消去境界を無視するため、使用後のロールバックはサポートされません。

- SQL Server と MySQL では `_safe` のキーの型と照合順序を消去境界テーブルに、位置列の定義を新設の両テーブルに引き継ぎます。`_unsafe` または `_tombstone` のキー定義が `_safe` と異なると初期化に失敗します。チェックポイントの主キーは整数の `_id` です。
- PostgreSQL と SQLite のプロジェクションキーは `TEXT` で、データベース既定の照合順序を使います。初期化時に同様の比較は行わないため、既存の定義は運用側で確認してください。

## 外部値

`IUnsafeWindowMvExternalValueProjector<TRow>` と `Apply(TRow? current, Event ev, IExternalValueAccessor values)` を実装します。`UsesExternalValue(ExternalValueRef reference)` は既定ですべての参照を受け入れます。`values.Get(reference)` で同期的に読み取ります。未宣言または除外した参照には `InvalidOperationException` が発生します。

**登録**　ホストサービスは DI から `IExternalValueProviderRegistry` を取得します。レジストリがなければ起動に失敗します。プロバイダーの未登録は実行時の構成エラーで、失敗のたびに Error を記録し、`idleDelay` 待って再試行します。

- **ストリーム**　キーが `null` でない全イベントについて書き込みトランザクションの前に先読みし、データベース処理の再試行でも再利用します。後で順序や消去境界の判定により除外されるイベントでもバッチが止まることがあります。
- **昇格**　書き込みトランザクション内でキーロックを保持したまま、絞り込んだリプレイ対象の値を先読みします。再試行時は読み直します。SQLite ではこの間もデータベースの書き込みロックを保持します。`_needs_rebuild` による全件リプレイは消去境界があればそこまでさかのぼるため、読み取り量が最大になります。

**Unavailable**　明示的な `ExternalValue.Absent` は有効な結果です。要求した ID が結果に含まれない場合は Unavailable です。1 件でも欠落し続けるとビュー全体の昇格が止まり得ます。ストリームの先読み失敗は書き込み前に起きます。昇格失敗時はその回の昇格全体をロールバックし、コミット済みのキャッチアップは維持します。失敗した処理でチェックポイントは進みません。

ループは Warning を記録し、このビューのキャッチアップと昇格の両方を遅らせます。1 秒から倍増して最大 60 秒となる値と `idleDelay` の長い方を毎回使うため、設定によっては待ち時間が 60 秒を超えることがあります。周回が成功すると待ち時間の増加はリセットされます。

**削除**　先に削除イベントを追加し、その後で値を削除します。値だけを消しても既存行は変わりません。値が残っていてもイベント自体で `Erase` または機密情報を除去した `Upsert` を返してください。削除の条件を `Absent` に依存させてはいけません。読み取りの間に値が変わり得るため、リプレイ時の `Absent` の扱いも定義します。

このプロジェクターがストリーム適用または昇格時のリプレイ（再構築を含む）で `Delete` を返すと、`InvalidOperationException("Delete retains business columns. Use Erase for external-value views.")` が発生します。対象のバッチまたはその回の昇格全体をロールバックし、ループは Error を記録して `idleDelay` 待ってから再試行します。
