# Sekiban DCB 11.1.0

- バージョン `11.1.0` では DCB ライブラリ 26 パッケージをリリースします。
- 対象は **net10.0 と net11.0** です。.NET 11 SDK `11.0.101` でビルドしています。
- DCB のイベントデータの移行は不要です。
- **11.0.1 からの更新では Orleans クラスター全体の再起動は不要です。** 既存の grain のシグネチャに変更はありません。`MultiProjectionGrainState` のシリアライズ対象に `CheckpointRevision` を追加しました。ローリング更新中に旧 silo が書き込むと、チェックポイントが変更後に元の値に戻ったことを検出できない場合があります。また、旧 silo が `CheckpointRevision` を持たない状態を書き込むとガードが安全側に倒れ、更新が終わるまで新しい silo の後続の書き込みが拒否されることがあります。

## 外部値（削除できる個人データ）

個人データはイベントログの外に保存します。イベントには個人情報を含まない `ExternalValueRef`（プロバイダー名と ID）を記録し、`IReferencesExternalValues` で参照を宣言します。保存と削除はアプリケーションが担当します。`ExternalValueCrypto` を使うと、`KeyId` で識別する別管理の鍵で AES-256-GCM 暗号化ができます。

- `AddSekibanDcbExternalValueProvider` で `IExternalValueProvider` またはデリゲートを登録します。同じ ID の値は変更できません。保存済みのバイト列には `Present` を返します。強い整合性のある読み取りか削除記録で削除済みまたは存在しないことを確認できた場合に限り、`Absent` を返します。
- タイムアウトや障害で結果が確定しない場合は `ExternalValueUnavailableException` を送出します。`GetManyAsync` の結果に要求した ID が欠けている場合も取得不能（Unavailable）として扱います。
- 値を保存してから参照元のイベントを追記します。**削除時は削除イベントを追記してから値を消してください。** 両イベントには同じ整合性タグを使います。値がまだ取得できても、削除イベントで派生データまで消します。後続イベントの適用条件に外部値を使わないでください。

### マルチプロジェクションとスナップショット

`ICoreMultiProjectorWithExternalValues<T>` または WithResult・WithoutResult の `IMultiProjectorWithExternalValues<T>` を実装し、`RegisterProjectorWithExternalValues` で登録します。ランタイムはバッチごとに各プロバイダーから一括取得します。引数が 6 つの `Project` では、宣言済みの値を `IExternalValueAccessor` 経由で同期的に読みます。

- プロバイダーのレジストリを用意してください。外部値を使うプロジェクターでは、独自シリアライズ、二重状態の自己管理、入力の変更、同期 API の `CreateAccumulator` は使えません。Orleans の再読み込みでは保存済みイベントだけを再生するため、`AddEventsAsync` には永続化済みのイベントを渡してください。
- 取得不能になると、イベントの適用とスナップショットの書き込みが止まります。インメモリホストはアクターを破棄して再生し、`MultiProjectionStateBuilder` は構築に失敗します。独自ホストではアクターを入れ替えて復元または再生してください。
- Orleans は間隔を延ばしながら再試行し、最新の永続化済みスナップショットを復元して保存済みイベントに追いつきます。その間、クエリにはスナップショット時点の状態が返ることがあります。チェックポイントに削除記録があれば直ちに全件再構築します。同じ位置のスナップショットの読み込みや復元に 3 回連続で失敗した場合も同様です。プロバイダーの障害だけでは回数に含めません。
- 古いスナップショットには平文が残り得ます。削除を反映した現行版を永続化し、読み書きと構築を停止します。`SnapshotPruner` で一覧を確認し、廃止したプロジェクターのバージョンと未参照の BLOB を削除できます。コンテナーを共有する全ストアを対象に、まず `DryRun = true` で確認してください。Azure は条件付き削除に対応し、S3 は ETag を無視します。
- Core.Testing の `InMemoryExternalValueProvider` と `ExternalValueDeletionEquivalence` で、値がある場合と最初からない場合で、削除イベントまで再生した結果が一致することを検証できます。

### マテリアライズドビュー

- 通常のビューでは `IMvExternalValueProjector` を実装します。ネイティブホストが接続を開く前に先読みするので、`IMvExternalValueContext.Values` から同期的に読み取れます。`Providers` を直接呼ぶとロック中に実行されます。
- Unsafe Window ビューでは `IUnsafeWindowMvExternalValueProjector<TRow>` を実装します。ストリーム処理は書き込みトランザクションの前に先読みし、データベースの再試行時も値を再利用します。昇格と再構築ではキーのロック中に取得し、再試行のたびに読み直します。どちらのビューでも `UsesExternalValue` で参照を絞れます。

詳しくは[第25章 外部値](../dcb_llm_ja/25_external_values.md)、[第20章 通常のビュー](../dcb_llm_ja/20_materialized_view.md)、[第21章 Unsafe Window ビュー](../dcb_llm_ja/21_unsafe_window_materialized_view.md)を参照してください。

## Unsafe Window マテリアライズドビューの物理削除 `Erase`

`UnsafeWindowMvApplyOutcome.Erase(key)` は `_safe` と `_unsafe` の両方から該当キーの行を物理削除します。論理削除の `Delete` では業務列が残ります。4 種類のプロバイダーすべてで、初期化時に次の 2 テーブルを自動作成します。

- `{prefix}_tombstone` はキー、位置、削除回数、削除時刻を保持し、業務列を持ちません。その位置までのイベントは無視し、その後のイベントで空の状態から行を作り直せます。順序が前後して届いた削除は、次に昇格時刻を迎えたときに反映します。
- `{prefix}_checkpoint` は最後の業務行を削除した後もストリームの位置を保持します。

**`Erase` を使う前に、そのビューを実行する全ホストを更新してください。`Erase` 実行後のロールバックはサポートされません。** 旧ホストは削除記録を無視します。キーには個人情報を含めず、表記を統一してください。ランタイムは正規化せずに序数比較するため、データベースの照合順序で等しいキーは序数比較でも一致する必要があります。

## 通常のマテリアライズドビューの旧バージョンの廃止

バージョンを切り替え、全ホストで旧版の登録を外します。データベースを共有する全ホストを更新し、組み込みのエグゼキューター、適用時にロックするレジストリストア、トランザクションを維持する SQL を使ってください。`VerifyAndExecute` では `Enforced` が必要です。

`MvOptions.EnableVersionRetirement = true` に設定し（既定は無効）、`IMvVersionRetirement.RetireAsync(viewName, viewVersion, expectedActiveVersion)` を呼ぶか、`IMvVersionRetirementGrain` を使います。再試行時も現行版が指定した期待値と一致する必要があります。廃止すると、そのサービスで対象の非アクティブな版は恒久的に `Retired` になります。

**廃止してもテーブルは残ります。** 手動で削除する場合は[第20章](../dcb_llm_ja/20_materialized_view.md)の手順に従い、発行済みのクエリコンテキストを使う処理も含めて読み取りを停止し、レジストリの廃止記録は残してください。

## 修正

- **`MultiProjectionGrain`（#1467 A・B、#1451 を解決）。** ETag の競合後はロック中に状態を再取得し、失敗した場合は次の書き込み前に読み直します。チェックポイント以外の条件付き書き込みは最大 3 回試みます。復元後の再配信で `EventsProcessed` が二重に加算される問題も修正しました。外部スナップショットの無効化と並行する保存や削除記録の書き込みとの競合は未解決です（#1467 C）。
- **`InMemoryEventStore`（#1466）。** `ReadAllEventsAsync`、`ReadEventsByTagAsync`、`ReadTagsAsync` はロック中に結果をコピーします。並行して書き込みがあっても、取得済みの結果が変わったり列挙が中断したりしません。
- **Unsafe Window ビュー。** 同じプロバイダーと行型を共有しても、ビューごとに専用のワーカー、処理ループ、プロジェクターを使います。キャッチアップ成功後に昇格が失敗すると待機せず再試行し続ける問題も修正しました。

## 動作の変更

### マルチプロジェクション

- **`DualStateProjectionWrapper` を使う全プロジェクターに安全ウィンドウの規則が適用されます。** 復元または圧縮後は、安全が確定した最新位置（ソート可能 ID とイベント ID の組）以前のイベントを受信時も昇格時も重複として扱います。復元した位置のイベント ID が `Guid.Empty` ならソート可能 ID だけで判定します。スキップしたイベントは適用もバッファリングもせず、適用件数もバージョンも進めません。新規構築時の動作は変わりません。
- この場合、ラッパーは再構築を要求しません。**実際に境界より前のイベントが遅れてコミットされた場合は、明示的な再構築が必要です。** コミットの遅延と時計のずれを見込んでウィンドウ幅を設定してください。
- ガードによる拒否、永続化された障害、再読み込みの停止によりチェックポイントを書けなかった場合は、保存失敗として扱い、キャッチアップを完了しません。管理者によるリセットではコミット済みの状態全体を比較します。メタデータだけの変更でも古い状態に基づくリセットは拒否され、grain が非アクティブになることがあります。

### 通常のビュー

- `RegisterAsync` と従来の `SetActiveAsync` は初期化ロックを取得します。PostgreSQL と SQL Server では呼び出し側のトランザクションに `READ COMMITTED` が必要で、終了までロックを保持します。MySQL ではサーバー全体のロックを最大 60 秒待ち、ライブラリの初期化処理以外では呼び出し側のトランザクションを拒否します。ライブラリのライフサイクル処理は SQLite を除き `READ COMMITTED` を明示します。
- レジストリの識別子が列長を超えるか末尾に空白があると `ArgumentException` が発生します。`RegisterAsync` と `UpdateStatusAsync` は `MvStatus.Retired` の指定を拒否します。廃止済みの版を登録したり `IMvExecutor.VerifyInitializationAsync` で検証したりすると `MvVersionRetiredException` が発生します（以前の検証は結果を返していました）。新しい列挙値として `MvRetirementOutcome`（`CommitUnknown` を含む）と `MvCatchUpOutcome.Retired = 9` が加わります。網羅的な switch を確認してください。
- ワーカーは廃止済みの登録を処理対象から外します。`GetStatusAsync` は `PollInterval` ごとに最大 1 回レジストリを確認します。追加した `MaterializedViewGrainStatus.Status` は旧 silo から受信すると 0 になります。Orleans のクエリは grain 起動後に現行版と世代を再確認し、最大 3 回やり直します。

### Unsafe Window ビュー

- 初期化時にチェックポイントがなければ、従来の safe・unsafe 両テーブルの最大位置を初期値にします。キャッチアップ時は行が消失した場合のみ再設定します。対象外や `NoChange` のイベントも含め、コミット済みのストリームバッチだけが位置を進めます。昇格では進みません。読み取り済みの位置より前に遅れてコミットされたイベントは見落とすことがあります。
- 昇格時は期限を迎えた候補を行ロックなしで選び、キーごとにロックの取得を試み、取得後に再確認します。チェックポイントより先の行は保留し、ストリームで更新や削除があっても `_needs_rebuild` を維持します。
- 再生はチェックポイントの位置までです。通常の昇格は safe の位置と削除位置のうち新しい方の直後から、再構築は削除位置の直後（削除記録がなければ先頭）から空の状態で始めます。共有タグの別キーを除外するため、新規再生時と行バージョンが異なることがあります。
- ストリーム処理と昇格では PostgreSQL は `READ COMMITTED`、MySQL は `REPEATABLE READ` を明示します。MySQL と SQL Server は safe のキー型と照合順序を削除記録に引き継ぎ、unsafe または削除記録のキー定義が一致しないと初期化に失敗します。PostgreSQL と SQLite では手動で確認してください。
- 同一プロバイダーで `TProjector` を重複登録すると最初の登録を採用し、警告を記録します。キーなしの別名も残ります。処理の一部がコミット済みでも、ホストのループは**どの例外の後も** `idleDelay` 以上待機し、取得不能時の再試行間隔が長ければそちらを使います。
- 外部値を使う場合、先読みを伴わないストリームの `ApplyEventAsync` の直接呼び出しはできません。ストリーム適用時も再生時も `Delete` は拒否されます。削除イベント自体で `Erase` または個人データを除いた `Upsert` を返してください。

### ビューで外部値を取得できない場合

- 取得不能は失敗回数に含めず、ビューごとに再試行します。間隔は 1 秒から倍増し、60 秒で打ち止めになりますが、通常の grain では `PollInterval`、Unsafe Window では `idleDelay` が下限です。Unsafe Window ではキャッチアップと昇格の両方を待機させます。失敗した処理の行やチェックポイントの変更はコミットされません。Unsafe Window の昇格では、キーのロックと書き込みトランザクションを保持したまま値を読みます（SQLite ではデータベースの書き込みロック）。取得できない ID が 1 つ残り続けると、解消するまでそのビュー全体の昇格が止まります。
- 通常のビューの `CatchUpOnceAsync` は例外を呼び出し元に伝えます。Orleans では `MvCatchUpOutcome.ExternalValueUnavailable` を返し、`RefreshAsync` は最初の取得不能で終了します。未登録のプロバイダーを指定すると grain ではそのビューが停止し、ホストのワーカーでは失敗回数の上限でワーカー全体が停止することがあります。
- 外部値を使う Unsafe Window ビューは `IExternalValueProviderRegistry` がないと起動に失敗します。未登録のプロバイダー名は実行時エラーとなり、`idleDelay` を挟んで試行のたびに記録されます。

## 依存パッケージ

- セキュリティ更新として、.NET と同時にリリースされる Microsoft.Extensions 系、EF Core、Microsoft.Data.Sqlite を net10.0 では `10.0.16`、net11.0 では `11.0.1` に更新しました。Microsoft.AspNetCore.Http、Http.Abstractions、WebUtilities は `2.3.15` です。
- Npgsql と Npgsql.EntityFrameworkCore.PostgreSQL は net10.0 で `10.0.4` に更新し、net11.0 では `11.0.0` のままです。Orleans は両方とも `10.4.2` のままです。
- **Microsoft.Data.SqlClient `8.0.0`** で Entra ID 認証を使うには `Microsoft.Data.SqlClient.Extensions.Azure` が必要です。既定値が `MultiSubnetFailover=true`、`UseOverallConnectTimeoutForPoolWait=true` になりました。セキュリティ対策として SQL Server のビュー用プロバイダーは両対象で Microsoft.Bcl.Cryptography `10.0.16` を直接参照します。
- **MySqlConnector `3.0.0`** では `VARBINARY(16)` の Binary16 GUID の扱い、プール接続でのデータベースの再選択、XA の分離レベル、`GetSchema` の列型が変わり、試験的な OpenTelemetry 規約が削除されました。
- **DuckDB.NET.Data.Full `2.0.1`** ではコールドセグメントとオブジェクトデータベースを `storage_compatibility_version=v1.4.0` で書き込みます。どちらも DuckDB 1.4.4 で読み取れます。
- **AWS SDK 4.1** では AWSSDK.DynamoDBv2 と AWSSDK.Extensions.NETCore.Setup が `4.1.0.7`、AWSSDK.S3 が `4.1.4.3` です。net10.0 でも AWSSDK.Core `4.1.3.1` を通じて System.IO.Hashing `11.0.0` に推移的に依存します。
- Azure.Storage.Blobs `12.30.2` では Apache.Arrow への依存が増えます。Azure.Storage.Queues は `12.28.2`、Microsoft.Azure.Cosmos は `3.65.0`（3.62 からシンクライアントモードが既定で有効）、Dapper は `2.1.100`、Microsoft.Sbom.Targets は `4.1.13` に更新しました。

## 更新時のチェックリスト

1. DCB の参照を `11.1.0` にそろえ、ドライバーの直接参照、認証、NuGet のソースマッピングを確認してください。
2. 安全ウィンドウ、キーの表記、呼び出し側のトランザクションを見直し、ビューを初期化して新しいテーブルを確認してください。
3. 廃止機能の有効化や `Erase` の使用前に、関係する全ホストの更新を完了してください。スナップショットを整理する前に、削除と再生をテストしてください。
