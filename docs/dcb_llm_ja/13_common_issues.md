# よくある問題と解決策 - DCB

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
> - [よくある問題と解決策](13_common_issues.md) (現在位置)
> - [ResultBox](14_result_box.md)
> - [バリューオブジェクト](15_value_object.md)
> - [デプロイガイド](16_deployment.md)

## Failed to Reserve Tags

**症状**: `InvalidOperationException` "Failed to reserve tags"。

**原因**:
- 別コマンドが先に同じタグを書き込み、バージョンが更新された。
- 予約が残ったまま (長時間実行、アクター再起動など)。

**対処**:
- 読み取り後にリトライする場合は `ConsistencyTag.FromTagWithSortableUniqueId` を使用。
- `TagConsistentActorOptions.CancellationWindowSeconds` を調整。
- 予約メトリクスをログに出してボトルネックを特定。

## 型未登録エラー

**症状**: "Event type not registered" 等。

**対処**: `DomainType.GetDomainTypes()` にイベント/タグ/プロジェクター/クエリを登録しているか確認。

## 投影が更新されない

**症状**: `waitForSortableUniqueId` がタイムアウト、古いデータが返る。

**原因**: Orleans ストリーム切断、プロジェクションバージョン不一致。

**対処**: Orleans ダッシュボードで例外を確認し、必要ならサイロを再起動。バージョン文字列の整合性をチェック。

## Postgres 起動時の失敗

**原因**: テーブル未作成、権限不足。

**対処**: `Sekiban.Dcb.Postgres.MigrationHost` を実行。接続文字列と権限を確認。

### 起動はしたのに `relation "dcb_events" does not exist` になる

**症状**: `AddSekibanDcbPostgresWithAspire(connectionName)` を使うアプリケーションが正常に起動するのに、書き込みがすべて失敗する。データベースには別のテーブルがあり、`dcb_projection_statuses` だけのことが多い。再起動しても直らない。

**原因**: 11.2.1 までの初期化処理は、テーブルが 1 つもないデータベースにだけイベント用のテーブルを作っていた。hosted service、マテリアライズドビュー、アプリケーション自身などが先にテーブルを作ると、何も作られない。以降のバージョンでは、イベント用のテーブルが 1 つもなければ作成する。

**対処**:
- バージョンを上げて、アプリケーションを再起動する。
- 11.2.1 以前では、マイグレーションを 1 回実行する（`Sekiban.Dcb.Postgres.MigrationHost`、または `app.Run()` の前に `await app.MigrateSekibanDcbDatabaseAsync()`）。

テーブルをマイグレーションで管理する場合は、最初の起動より前に実行する。型引数を取るオーバーロードと `AddSekibanDcbPostgres` には初期化処理がなく、常にマイグレーションが必要になる。イベントストアのテーブルか `__EFMigrationsHistory` が 1 つでもあれば、初期化処理は何も変更しない。

## Cosmos RU 超過

**症状**: 429 (Request rate too large)。

**対処**: RU を増やす、`waitForSortableUniqueId` の利用頻度を減らす。

## Cosmos でイベントがタグスコープ読み取りに現れない

**症状**: `ReadAllEventsAsync` ではイベントが返るのに、`ReadEventsByTagAsync` では返らない。`TagExistsAsync` は false、タグプロジェクターも認識せず、(`GeneralTagConsistentActor` の楽観的並行性制御のベースラインにも使われる)`GetLatestTagAsync` が、書き込んだばかりのイベントより古い値を返す。

これは [issue #1046](https://github.com/J-Tech-Japan/Sekiban/issues/1046) で報告された症状です。この現象は Cosmos だけで起こります。Postgres はイベント行とタグ行を単一トランザクションで書くため、原理的に発生しません。

### まず: 遅延なのか、残骸なのか

最初の数秒間は見分けがつきませんが、必要な対応はまったく異なります。

- **一時的な遅延** — 書き込みがまだ進行中であるか、アカウントの整合性レベルによって読み手が古いレプリカを見ている。**待って読み直してください。** 自然に追いつくなら、何も問題はありません。
- **永続的な残骸** — タグ行がそもそも書かれていない。Cosmos の書き込みは2段階(イベント → タグ行)なので、その間にクラッシュするとイベントだけが永続化され、タグ行が存在しない状態になります。**いくら待っても直りません。**

イベントが書かれてから数分経ってもタグ読み取りに現れないなら、それは残骸です。

### 次に: テレメトリを確認する

`Sekiban.Dcb.CosmosDb` メーターは、書き込みが実際に失敗したかどうかを教えてくれます。

- `sekiban.dcb.cosmos.tag_write.failures` / `.retry_outcomes{outcome=exhausted}` — タグ書き込みが諦めた。構造化ログと `CosmosTagWriteExhaustedException` が該当イベントIDを通知します。
- `sekiban.dcb.cosmos.event_write.partial_failures` — 複数イベント書き込みで一部だけが着地した。

ただし **クラッシュはプロセス内に痕跡を残しません**。したがって **メトリクスが空でも、tags コンテナーが健全だとは限りません**。dry run で確認してください。

### 対処: タグインデックスを修復する

`tags` コンテナーは **派生可能なインデックス** です(すべてのイベントドキュメントが完全な `tags` 配列を保持しています)。したがって欠けた行はイベントから再構築できます。修復サービスを登録し、**必ず dry run から始めてください**。

```csharp
services.AddSekibanDcbCosmosDb(configuration);
services.AddSekibanDcbCosmosDbTagRepair();   // opt-in。AddSekibanDcbCosmosDb だけでは登録されない

var repair = await factory.CreateAsync(serviceId);

// 書き込む前に必ず確認する。DryRun が既定値。
var report = await repair.RepairAsync(new CosmosTagRepairOptions
{
    DryRun = true,
    ToSortableUniqueIdInclusive = lastSettledSortableUniqueId,  // 上限を固定する
});
```

**`ToSortableUniqueIdInclusive` には、確定済みと分かっているイベントを指定してください。** 指定しないとスキャンが末尾まで走り、稼働中のトラフィックと競合します。それらは書き込みパス自身が処理するものです。修復はクラッシュの残骸のためのものであり、いま書き込まれつつあるイベントのためのものではありません。

レポートを読んだ上で、`DryRun = false` で修復します。分類が、いま何を見ているのかを教えてくれます。

| 分類 | 意味 | 修復は書き込む? |
|---|---|---|
| `Missing` | この (イベント, タグ) を索引する行が存在しない。 | **はい — 書き込むのはこれだけ。** |
| `Present` | 導出された行が存在し、イベントと一致している。 | いいえ |
| `LegacyPresent` | 決定論的ID方式より前の行が索引している。**正常に機能します**。移行は任意。 | いいえ |
| `Duplicate` | 複数のレガシー行が索引している。 | いいえ — 報告のみ |
| `Corrupt` | 行は存在するがイベントと矛盾している。 | **いいえ — 決して上書きしません。** 何かする前に調査してください。 |
| `Overflow` | 1キーあたりの上限を超える行数。 | いいえ — `MaxRowsPerKey` を上げて再確認 |

`Corrupt` や `Duplicate` は、修復サービスが勝手に解決するものではありません。これは意図的な設計です。

### 防げる再発は防ぐ

`WriteFailurePolicy = CosmosWriteFailurePolicy.RollForward` を設定してください。

```csharp
services.AddSekibanDcbCosmosDb(
    configuration,
    options => options.WriteFailurePolicy = CosmosWriteFailurePolicy.RollForward);
```

既定値は `Compatible` で、タグ書き込みをリトライせず、(現在は非推奨の)`TryRollbackOnFailure` を通じて **書き込み済みのイベントを削除します**。マルチプロジェクションが既に読み取っているかもしれないイベントをです。`RollForward` は代わりにタグ書き込みをリトライし、イベントを削除することは決してありません。

**重要な注意点**: `RollForward` が効くのは、プロセスが生き残ってリトライできる場合だけです。**クラッシュはプロセス内の失敗ではありません**。したがって、どのポリシーでも防げない残骸が残ります。この窓を閉じられるのは修復パスだけです。[opt-in のスイープ](11_storage_providers.md)は直近のウィンドウに対して修復を自動実行できますが、あくまで *最終的な* 修復です。タグ読み取りをガードせず、スイープが到達するまで窓は開いたままです。

この窓を一切許容できないワークロード(とりわけ金銭に関わるもの)では、**Postgres プロバイダーを使用してください**。ここで述べたギャップはいずれも存在しません。

**参照**: [整合性契約](11_storage_providers.md#整合性契約) — プロバイダーごとの完全な保証、修復サービス、スイープ、そしてそれらが **保証しないこと**。

## WithoutResult: 失敗が素の `NullReferenceException` として届く / そもそも届かない

**症状**: `Sekiban.Dcb.WithoutResult` の API(`ISekibanExecutor`、`ICommandContext`、Orleans エグゼキューター)を呼ぶと、メッセージも呼び出し元の情報もない `NullReferenceException` が飛ぶ。あるいはさらに悪いケースとして、**例外がまったく飛ばず、明らかに誤った答えが返る**(存在するタグに対して `TagExistsAsync` が `false`、値型のクエリが `0`)。

**経緯**: [issue #1045](https://github.com/J-Tech-Japan/Sekiban/issues/1045) は `CosmosDbEventStore.WriteEventsAsync` からの `NullReferenceException` として報告されましたが、原因は **2 つあり、Sekiban 側の欠陥はそのうち片方だけ**でした。

- **報告者側の原因 — stale な状態であり、Sekiban の欠陥ではない**: 当該の staging 環境はイベント/プロジェクターのバージョニング規律なしに頻繁に再デプロイされており、古いプロジェクション状態が蓄積した結果、読み取りが null を返すようになっていました。対象ストアを作り直すと解消し、バージョニングを正しく運用している本番環境では発生していません。同様の症状が出たら、まずプロジェクターのバージョニングを確認してください。
- **Sekiban 側の原因 — 診断上の欠陥**: その null が `UnwrapBox()` を通じてメッセージのない素の `NullReferenceException` として表面化したため、環境の問題がライブラリのバグにしか見えず、原因特定に不必要な時間がかかりました。**修正したのはこちら側の半分です。**

**さらに、その修正作業中に見つかった第 3 の問題**(誰も報告していなかったもの): 同じ `UnwrapBox()` が、**値型の境界で失敗を黙って握りつぶしていました**。これは報告者の stale 状態とは無関係な、Sekiban 自身の正しさの欠陥です。以下で説明します。

**原因(10.x の経緯)**: 10.x の WithoutResult パッケージは `ResultBox` ネイティブなコアに対するファサードでした。内部ではすべての操作が `ResultBox<T>` を返し、境界で箱を開けていました。10.3.0 より前、この「開ける」処理は `UnwrapBox()` であり、その挙動は `T` の種類に依存していました。

| 箱の状態(10.3.0 より前の 10.x) | 呼び出し側が受け取っていたもの |
|---|---|
| 失敗、`T` が参照型 (例: `TagState`) | 保持していた例外を再スロー — 正しい |
| 失敗、`T` が**値型** (例: `bool`、`int`) | `default` — **失敗が黙って握りつぶされる** |
| 箱そのものが `null`(内部パスが `null` を返した) | メッセージも操作名もない `NullReferenceException` |

issue #1045 が踏んだのは 3 行目です。2 行目は誰も踏んでいませんでしたが、より深刻でした。メッセージが不親切なのではなく、**答えが変わってしまう**からです。`ICommandContext.TagExistsAsync` は `bool` を返すため、イベントストアに到達できなかった場合でも `false` が返り、「そのタグは存在しない」と区別がつきません。これをガード条件にしているコマンドハンドラーは、実際には存在するエンティティを新規作成してしまいます。

**10.3.0 で修正されました**。すべての箱を単一のガード付きポリシーで開けるようにしました(保持している失敗を、参照型・値型の境界を問わずそのまま再スロー)。

**11.0 以降**は WithoutResult の表面より下に箱はありません。コアが例外をスローし、WithoutResult のすべての境界はコアの呼び出しを単一のポリシーで実行します。

- **失敗はそのまま再スローされます** — 同一の例外インスタンス、同一の型、同一のスタック。参照型・値型の境界を問いません。既存の `catch (SekibanValidationException)` や `catch (OperationCanceledException)` はそのまま動作し、キャンセルは元の `CancellationToken` を保持します。
- **境界の情報は例外をラップせずに例外へ記録します**: `ex.Data["Sekiban.Boundary.Operation"]`(例: `ICommandContext.TagExistsAsync`)と `ex.Data["Sekiban.Boundary.Target"]`(例: タグ、コマンド型)。例外の型は変わりません。
- **再スローすべき失敗が存在しない場合**(呼び出しが null の `Task` や null の結果を返した場合)は、素の `NullReferenceException` ではなく、操作名を含む `SekibanBoundaryException`(名前空間 `Sekiban.Dcb.Boundaries`)が飛びます。これは内部パスが返してはならないものを返したことを意味します。メッセージを添えて Issue を立ててください。

**`SekibanBoundaryException` を受け取ったら**: これはドメインエラーではなく、リトライする対象もありません。Sekiban 内部が結果を返さなかったことを示します。メッセージ(`Operation` / `Target` プロパティを含む)を添えて報告してください。

## ホストが起動を拒否する: 「Production requires a distributed runtime」

**症状**: `AddSekibanDcbProductionGuard()` を有効にしたら、起動時に `SekibanDcbProductionGuardException` が発生する。

**これはガードが正しく機能している状態です。** ガードはエグゼキューターを解決して「何者か」を問い合わせ、その答えが分散ランタイムではありませんでした。つまり、インプロセス(テスト用)エグゼキューター、あるいは自分が何かを申告しないエグゼキューターが、ガードから見て Production の環境に登録されています。インプロセスのアクターにはクラスタ協調がなく、**複数ホストは互いのタグ予約を見られません**。DCB が守るべき不変条件が守られないということです。**これを許可するオーバーライドはありません。**

**対処**: 分散ランタイムのエグゼキューターを使ってください。もしこれが「Production という名前が付いただけ」のローカル環境なら、名前を変えるか、単一サイロの localhost Orleans ホストを使ってください(本物の分散ランタイムであり、インストール不要です)。[localhost Orleans](22_localhost_orleans.md) を参照。

## 起動バナーがストレージを Volatile と表示する

テスト以外の環境では、それはデータ損失です。[ストレージプロバイダー](11_storage_providers.md#耐久性ディスクリプタと本番ガード)を参照してください。

## 行に値があるのにイベントの値が null で返る (#1074)

**症状**: クエリが空を返す、または投影が populated に見えない。保存済みイベントを確認すると JSON には明らかに値が入っているのに、デシリアライズされたペイロードのプロパティが全て null / 0 / 既定値。読み取り時に例外は発生していない。

**原因**: 保存済みペイロードのプロパティ名が、読み取り側がバインドする際のケーシングと一致していません。Sekiban は camelCase で、大文字小文字を区別して読み書きします。PascalCase で書かれたペイロード(例: プロデューサーがドメインのオプションではなく素の `JsonSerializer.Serialize(x)` でシリアライズした場合)は、メンバー名(`StudentId`)が宣言済みメンバー(`studentId`)にバインドしません。System.Text.Json は大文字小文字を区別してバインドするため、一致しなかったメンバーを既定値のまま残し、成功として報告します。プロデューサー側のデータバグが、読み取り側では全 null のインスタンスになり、原因を指すものが何もありません。

**10.4.0 で修正されました**(SEK-G13): 既定でこの形に対して**明確に失敗する**ようになりました。トップレベルのメンバーがバインドせず、かつケーシングを除いて宣言済み名と一致する場合、`SekibanEventPayloadBindingException` を投げます。イベント型・CLR 型・問題の JSON 名・期待される名前・ペイロード位置を示し、**ペイロードの値は決して含めません**。本当に未知のメンバー(新しいライターの追加フィールド)は引き続き無視されるので前方互換性は保たれ、正しい camelCase の行には一切影響しません。チェックは契約上トップレベルのみで、ネストしたオブジェクトには再帰しません。

**対処**:

1. **プロデューサーを直す。** 素の `JsonSerializer.Serialize` ではなく、ドメインのオプション(camelCase)を通してシリアライズしてください。これが本当の修正です。例外は実在のデータバグを指しています。
2. **移行中に既存の誤ケーシング行を読む**には、ドメイン型を構築する際にデシリアライズポリシーを選びます:

   ```csharp
   var domainTypes = DcbDomainTypesExtensions.Simple(
       configure,
       deserializationPolicy: EventPayloadDeserializationPolicy.CaseInsensitiveLegacy);
   ```

   `CaseInsensitiveLegacy` はトップレベルのメンバーを、ケーシングに関わらず宣言済みの対応先へバインドします。これは移行の補助であって修正ではありません。保存済みデータを書き換えず、ネストしたケーシングには何もしません。

### 4 つのポリシー

| ポリシー | トップレベルのケース不一致 | 未知フィールド | 用途 |
|---|---|---|---|
| `FailOnCaseMismatch`(既定) | 例外 | 無視 | 新規システム。#1074 を捕捉 |
| `CompatibleCaseSensitive` | null にバインド(G13 以前) | 無視 | 旧来の沈黙から移行する間の一時的な逃げ道 |
| `StrictUnmapped` | 例外 | 例外 | 完全一致でないペイロードを一切受け付けない場合 |
| `CaseInsensitiveLegacy` | バインド(トップレベル) | 無視 | 移行中にレガシーの誤ケーシング行を読む |

識別子など必ず存在すべきメンバーは、C# の `required` または `[JsonRequired]` で宣言してください。必須メンバーの欠落は同じ記述的な例外で失敗します。これが存在を強制する唯一の安全な方法です(一律の null チェックは、正当な既定値まで拒否してしまいます)。

## クエリが空を返すが、イベントは存在し durable である (#1075)

**症状**: リストクエリが 0 件を返す、または投影が未 populated に見えるのに、イベントはストアに明らかに存在する。例外もエラーもなく、ただ「データがない」。#1074 と併発しがち — fold できないペイロードがまさにこの沈黙を生みます。

**原因**: 投影がイベントの 1 つを適用できず(fold が throw した、あるいはペイロードがデシリアライズできなかった)、その失敗が握りつぶされていました。投影は poison イベントで前進を止め、それまでに構築できたもの(多くの場合は空)を**成功した**空の結果として提示しました。「durable なイベントは存在するが投影できない」が「データがない」に化け、これは気づくのが最も高くつく種類の失敗です。

**10.4.0 で修正されました**(SEK-G14)。イベントを fold できない投影は **fault** し、fault は空を返す代わりにコンテキスト付きでクエリを失敗させます。

- インメモリのリプレイはもう握りつぶしません。読み取り失敗も fold 失敗も、エグゼキューター通常の `ResultBox`/例外境界からエラーとして表面化します。
- Orleans のマルチプロジェクションは**確定 fault**(イベント id・型・プロジェクター・位置)を記録し、未解決の間はすべてのクエリ面(state・スカラー・list)がそのコンテキストで失敗します。fault は永続化されるため、再アクティベートされた grain は最初のクエリに答える前に fault を再確立し、一瞬でも空を報告しません。
- **通常のキャッチアップ遅延は fault ではありません。** 単に遅れているだけの投影はクエリに答えます。イベントで**クラッシュした**投影だけが失敗させます。

### fault と lag の契約

| 状況 | クエリの挙動 |
|---|---|
| 健全・追いついている | 成功 |
| 健全・まだキャッチアップ中(遅延) | 成功(部分/現在の状態) |
| **fault**(イベントを fold できなかった) | **fault コンテキスト付きで失敗** — イベント id・型・プロジェクター・位置。ペイロードの値は含めない |

**投影 fault でクエリが失敗したときの対処**:

1. メッセージがイベント・プロジェクター・位置を示します。そのイベントを特定してください。
2. ケーシング/デシリアライズの問題なら #1074 です。プロデューサーを直すか、移行中は `CaseInsensitiveLegacy` デシリアライズポリシーで読んでください。
3. プロジェクターの fold ロジックが原因なら、プロジェクターを直してください。
4. 原因を解消したら、下記の運用者リセットで**投影を再構築**してください。fault は、同じ位置を正常にリプレイする決定的な再構築でのみクリアされます。無関係な後続イベントではクリアされません。poison がまだ残っていれば、再構築は同じイベントで再び fault します。

poison イベントのスキップ/隔離は**意図的に既定ではありません**。適用できないイベントを投影が黙ってスキップするのは、同じ種類の沈黙への逆戻りです。将来、明示的な opt-in ポリシーとして提供される可能性があります。

### 運用者リセット: `ResetProjectionFaultAsync`(管理面・運用者専用)

永続化された投影 fault のクリアは、グレインの管理インターフェース(`IMultiProjectionGrain`、`GetStatusAsync` と同じ面)における**運用者専用**の操作です。**自動的には決して呼ばれず**、`ISekibanExecutor` にも公開されません。アプリケーション/クエリのコードからは起動できません。

- **まず commit 済みトークンを読む**: **アップグレード済みの serving silo** で、リセット前に `TryGetProjectionFaultAsync()` を呼びます。成功した `ProjectionFaultReadResult` の `HasFault = true` なら `Fault` にプロジェクター名・イベント id・イベント型・位置・メッセージ・初回観測 UTC が入り、そのプロジェクター名・イベント id・位置をそのまま `ResetProjectionFaultAsync` に渡します。`HasFault = false` かつ `Fault = null` は **commit 済み descriptor が無い**ことだけを意味します。トークンを合成せず、失敗クエリ/`Exception.Data` の調査を通常の復旧手順にしないでください（既存 annotation との互換性は残りますが、canonical な運用 API ではありません）。
- **それ以外の read outcome は「fault なし」にしない**: default interface body は implementer 互換性のための guard に過ぎず、直接呼ばれる旧 fake には明示的な unsupported を返します。旧 serving silo に新 RPC を生やす fallback ではありません。silo を先にアップグレードしてください。読み取りの失敗（11 ではタスクの失敗、10.x では `ResultBox` の error）は committed-state read failure の場合もあります。fault descriptor 書き込みが一時的に失敗している間は、通常クエリは fail-closed のままですが、この read は正しく「*commit 済み* fault なし」と報告します。live だけの識別情報でリセットせず、耐久書き込みを待つ/再試行してください。
- **永続 descriptor が権威**: トークンは単一ライター gate 内で現在の*永続* fault と照合されます。古いトークン・並行書き込みで変わった descriptor・プロジェクター不一致・fault 不在は通常のエラーで拒否され、**書き込みも fault クリアも行われません**。同一トークンのレースは高々1回だけ commit します。
- **派生状態を再構築**: 正しいトークンは descriptor **と**派生チェックポイントを耐久的にクリアし、投影は catch-up で**先頭から再構築**されます。権威イベントは一切削除されません(グレインの派生スナップショット/チェックポイントのみ)。first-query barrier により、再構築が head に到達する前に「健全」応答が漏れることはありません。
- **クリアは獲得するもの**: 耐久的クリアが commit された後にのみライブアクター fault がクリアされ、新規アクティベーションが要求されます。poison が依然として fold できなければ、再構築時に per-event 境界が fault を**再確立・再永続化**します — リセットはスキップや隔離をしません。恒久的なクリアは同じ位置が正常にリプレイされたときにのみ起こります。
- **re-raise を識別する**: 初回 fold の元例外は実際の stack と既存4つの `Exception.Data` annotation を保ち、re-raise marker は付きません。耐久状態から再構築された fault は `SekibanProjectionFaultException` であり、`IsReRaise` と `Sekiban.Projection.IsReRaise` が true、メッセージには記録済み位置で **previously faulted** したことと **first observed** UTC が入ります。初回観測 fault は元 stack を持つ専用 log event、後続 re-raise は別 event id なので、検索で混同しません。
- **version 変更では旧 fault を scope 外にする**: catch-up・reset・query・この admin read より前に、activation は commit 済み projector version と実行中 version を比較します。不一致なら、fault の5フィールドだけをクリアする awaited metadata write を1回行ってから、旧 fault を復元せず続行します。その書き込みが失敗すれば activation は何も提供する前に失敗し、インメモリだけの「fault なし」応答を公開しません。一致 version は従来どおり復元され fail-closed のままです。
- **部分失敗の意味論(2つのストア)**: リセットは2つの派生ストア — グレイン状態(descriptor)と外部スナップショットストア — を、単一ライター gate 内で「トークン検証 → 外部スナップショット無効化 → descriptor の耐久的クリア」の順に操作します。単一の原子的トランザクションでは**ありません**:
  - **外部無効化が失敗**した場合、descriptor クリアはスキップされ、descriptor・ライブ fault・外部スナップショットはすべて保持されます(何も変わらない)。ストア回復後に同じトークンで再試行してください。
  - 外部無効化が**成功したが descriptor クリアが失敗**した場合、外部スナップショットは既に消えていますが descriptor とライブ fault は保持され、全クエリは拒否のまま(fail-closed)です。これは整合的です: 後続の rebuild がスナップショットを再生成し、保持された descriptor が再試行まで projection を拒否状態に保ちます。削除されて未再生成のスナップショットは無害です(派生専用であり、権威イベントは決して削除されません)。
  - **進行中の upsert が delete と競合することはありません**: **すべての**外部スナップショット変更が1つのアクティベーションローカル coordinator を通ります — 3つの upsert パス（通常 persist・streaming persist・version rewrite）**とすべての delete**、すなわち公開 admin API の `DeleteExternalStateAsync` とリセット自身の invalidation を含みます。ストアへの直接バイパスは残っていません。そのため delete は park 中/進行中の upsert 完了を待ってから削除し、delete と並行して upsert が走ることはありません。さらに coordinator は **live または committed の fault 存在時に upsert を拒否**するため、faulted な projection は派生状態を永続化せず、stale upsert がリセットの削除対象を再生成することもありません。catch-up は interleaving のグレインタイマー上で走るため、この順序を保証するのは非リエントランシではなくこの coordinator です。(耐久的な epoch/tombstone は、現行モデルにはない multi-writer や cross-silo の永続化でのみ必要になります。)
  - fault による拒否は **暗黙の成功ではなく明示的な失敗**です: ブロックされた upsert は、成功値 `false` ではなく、安定した `ExternalPersistenceBlockedByFaultException` を保持する失敗した試行として報告されます（10.x では `ResultBox.Error`）。これは重要で、成功フラグだけを見る呼び出し側が拒否を「保存完了」と誤認しないためです — 通常 persist と streaming persist は拒否後に「保存済み」を報告せず永続化メタデータも進めず、version rewrite は `updated = false` を維持し projector-version の書き込みを一切行いません。

## 条件付き（ユニークキー）追記: in-doubt・キー再利用・Cosmos タグ修復ゲート

これは任意の SEK-G15/G16 `IConditionalEventStore.AppendIfUniqueAsync` コントラクト（[ストレージプロバイダー](11_storage_providers.md) 参照）に関するものです。無条件書き込みパスには影響しません。

**症状と各アウトカムの意味**:
- `ConditionalAppendInDoubtException` を伴う `ResultBox.Error`（WithoutResult では同じ例外が送出）。追記を確定した結果に解決**できなかった**状態。これは**リトライ可能**（`IsRetryable == true`）であり、第5の成功／衝突ステータスではありません。
- `KeyReuseConflictException`。冪等キーが既に**異なる**操作でクレームされています（永続化されたフィンガープリントが異なる）。一時障害ではなくプログラミングエラーです。
- `DynamoConditionalAppendLimitException`。DynamoDB `TransactWriteItems` の制限超過（100 アイテム = 1 イベント + 100 タグ超、またはタグ文字列重複によるアイテムキー重複）。**あらゆるネットワーク呼び出しの前**に送出。恒久的でリトライ不可。
- `ConditionalAppendCommittedStateCorruptionException`。同一操作のリトライが、イベントと**不一致**の既存コミット済みインデックス／タグ行を検出。これは**リトライ不可**（`IsRetryable == false`）で、行は決して上書きされません。調査してください。ループでリトライしないこと。
- `ConditionNotSupportedException`。解決されたストアが要求された書き込み条件を強制できない。無条件書き込みへ降格せず、ストア呼び出し前にフェイルクローズ。

**原因と対処**:
- **読み戻せる勝者のない衝突後、またはキャンセル／タイムアウト後の in-doubt**（`ReasonCode` は `winner-unreadable-after-conflict` / `ambiguous-after-write`）: ストアがクレーム衝突を示した（または耐久コミットの可能性がある後にキャンセルされた）が、検証のためのコミット済み勝者を読み戻せなかった。**リトライ**してください — 勝者がコミットすればリトライは `AlreadyCommittedSameOperation` に収束します。耐久コミット後のキャンセル／タイムアウトは、まず権威的な読み取り＋フィンガープリント（Cosmos ではコミット済み状態ゲートも）で可能なら `AlreadyCommittedSameOperation` に解決し、それ以外の場合のみ in-doubt として表出します。
- **コミット済み状態を検証できなかった in-doubt**（`ReasonCode` は `committed-state-unverified`）: これは **Cosmos 固有**です。Cosmos はイベントドキュメントとタグ行を別フェーズで書くため、イベント作成後のクラッシュはタグスコープ可視性が未回復のコミット済みイベントを残します。同一操作のリトライは、`AlreadyCommittedSameOperation` を返す**前**に**欠損**タグ行を冪等に修復します。修復が一時的になお失敗すれば（タグストアがまだ障害中）結果は in-doubt であり、タグ行欠損中に偽の `AlreadyCommitted` を返すことはありません。**対処**: リトライ。継続する場合は Cosmos のタグ修復／スイープ（[ストレージプロバイダー](11_storage_providers.md) 参照）を実行してください。
- **リトライ不可なコミット済み状態の corruption**（`ConditionalAppendCommittedStateCorruptionException`）: 同一操作のリトライが、決定論的識別子の下に既存するがイベントと**不一致**のタグ行（厳密な内容不一致）を検出。欠損行と異なり、不一致行は整合性違反であり、上書きされず、リトライでは解消しません。**対処**: 競合行がその識別子を占有した経緯（想定外の外部ライター、失敗したマイグレーション）を調査してください。ループでリトライしないこと。
- **想定外のキー再利用衝突**: 同じ冪等キーで異なるペイロード／タグが送信されました。キーは呼び出し側ではなく*操作*を表す必要があります。操作の同一性から導いた安定キー（例: マイグレーション名）を使い、全ホストで同一のイベントを構築してください。
- **DynamoDB の制限エラー**: タグ数を ≤99（1 イベント + 99 タグ = 100 アイテム上限）に減らし、タグ文字列を重複排除してください。条件付き追記は契約上シングルイベントです。
- **シークレットセーフ**: これらの例外はいずれも生の冪等キーやペイロードを持ちません — 不透明なフィンガープリント、プロバイダ名、ServiceId、*導出* EventId（corruption では導出行IDハッシュも）のみです。リクエストからキーを復元するようなログを追加しないでください。

### 書き込み後の失敗タクソノミー（それぞれの対処）

失敗が耐久コミットに対していつ起きたかで対処が変わります。以下は別物であり、すべての書き込み後エラーをリトライ可能／成功として扱わないでください:

- **(a) コミット前ロールバック（既知のプレコミット失敗）** — コミット**前**に失敗（またはキャンセル）し、耐久クレームは存在しない。**元の**プロバイダ／キャンセル／トランスポート例外そのもの（元の `OperationCanceledException` と `CancellationToken` を保持）として表出し、型付き `AmbiguousAfterWrite` にはならない（それはプロバイダ宣言のコミット後曖昧専用）。**対処**: リトライ（キーをクレームして収束）。*証明*: SQLite / Postgres の「コミット前キャンセル」テスト（実DB）— 耐久物なし、元のキャンセルが表出、リトライで append。
- **(b) 耐久コミット後の応答喪失（トランスポートまたはキャンセル）** — トランザクション／イベント＋行が耐久コミットした後に応答喪失。プロバイダは内部のコミット後曖昧マーカーを送出し（生のトランスポート例外は決して表出しない）、共有オーケストレーターが**同一呼び出し内**で、**境界付き**・呼び出し側非依存の検証バジェット下で権威的に解決（勝者読み取り＋フィンガープリント、Cosmos ではコミット済み状態ゲート）。元の勝者レシートで `AlreadyCommittedSameOperation` を返す。**対処**: 多くは不要（同一呼び出しが既に勝者レシートを返す）。*証明*: Postgres（実DB）・SQLite（実DB）・Cosmos マルチタグ（インメモリダブル上の本番フォールトシーム）のコミット後テスト。いずれも同一呼び出しでの AlreadyCommitted と厳密な勝者レシート一致をアサート。
- **(c) 境界付き検証が完了できない** — 同一呼び出しの権威的検証が独立バジェットを超過（ハング／障害中プロバイダ）、または読める勝者がいない。元の原因とその正確な `CancellationToken` を保持した型付きリトライ可能 `ConditionalAppendInDoubtException`（`AmbiguousAfterWrite`）として表出。呼び出し側のキャンセルが検証をキャンセルすることはない。**対処**: リトライ（勝者が読める／コミットされれば収束）。*証明*: 共有オーケストレーターに対する境界付き検証ユニットテスト（バジェット内の読み戻し→AlreadyCommitted、バジェット超過のハング→即座に型付き `AmbiguousAfterWrite`）。
- **(d) 勝者を解決できない衝突** — クレーム衝突を解決できない（勝者を読めない、またはコミット済み状態を検証できない）。閉じた `Reason` を持つ型付きリトライ可能 `ConditionalAppendInDoubtException` として表出。**対処**: リトライ（勝者が読める／コミットされれば収束）。*証明*: Cosmos の裸409-勝者なし・修復失敗テスト、DynamoDB の裸衝突-勝者なしテスト。

プロバイダテストの忠実度: Postgres は実コンテナ（Testcontainers）、SQLite は実一時ファイルDB、Cosmos はインメモリ忠実ダブル上の本番フォールトシーム、DynamoDB はスレッドセーフ fake。「実プロバイダ」の主張は Postgres/SQLite のみに当てはまります。

## JSON シリアライズ例外

**対処**: イベントペイロードの変更は後方互換にする。`EventMetadata.EventType` をログに出し問題のイベントを特定。

## Azure Queue ストリームの欠損

**症状**: 投影が追いつかない。

**対処**: キューの存在・権限を確認。`BatchContainerBatchSize` や `GetQueueMsgsTimerPeriod` を調整。ローカルでは Azurite 設定を確認。

## Dapr 連携

DCB の Dapr 版は未提供です。`Sekiban.Pure.Dapr` は古いランタイム向けであり、DCB では Orleans をご利用ください。

## Serialized-Commit ワイヤ契約の互換性 (SEK-G17)

**症状**: バージョン混在デプロイで serialized-commit ワイヤ契約が「壊れている」と報告される、あるいは構造的におかしい
リクエストに対しエンドポイントが null 参照の 500 を返す。

**原因**:
- 公式契約 (`eventCandidates` + base64 `payload` + `eventPayloadName` + **イベント単位の `tags`** + `consistencyTags`) は
  dcb-v10.2.2 → 10.6.0 で変わっていません。#1087/#1088 は、報告された破損を、同じルートで公開され本契約を写したものと
  誤説明された別の下流形状 (`events` / `payloadJson` / per-commit-`tags`) に起因すると特定しました。
- フレームワーク契約には従来、バージョン識別子・固定プロパティ名・正規仕様・ゴールデンワイヤテストがなかったため、
  誤った互換性主張を機械的に失敗させる対象が存在しませんでした。

**対処**:
- `07_json_orleans_serialization.md` の正規仕様 (「Serialized Commit ワイヤ契約」) を正とし、互換性主張は必ずゴールデン
  ベクタ (`SerializedCommitWireGoldenTests`) を通過させます。
- 命名を「直す」ために positional DTO へシリアライズ属性を追加しないでください。代わりに契約所有の
  `SerializedCommitWireContract` / `SerializedCommitWireJsonContext` で固定します。属性は fresh-options 利用者の
  PascalCase 出力を変えてしまいます。
- 明示的なバージョンと型付きエラーが必要なら `ISerializedCommitAcceptor` / `SerializedCommitAcceptor` 経由で受理します。
  未知の `version` は `UnsupportedSerializedCommitEnvelopeVersionException`、不正形状は `MalformedSerializedCommitException`
  で、いずれも副作用の前に fail closed となり、null 参照の 500 になりません。
- イベント単位のタグをコミット単位へ縮約する下流アダプタは、コミット内の全イベントが同一タグ集合を共有する場合のみ
  許され、それ以外は明示的に拒否しなければなりません。

## マルチプロジェクションのインスタンス間乖離 / チェックポイントのずれ (SEK-G18)

**症状**: スケールアウト構成(共有イベントストア上の 2 台以上)で、同一クエリに対し 2 インスタンスが
競合 create エンティティに異なる値を返し続け収束しないのに `IsSafeState=true` を報告する。あるいは
新規イベントゼロの独立ホスト再起動をまたいで、永続チェックポイントの position/`EventsProcessed` が変化する。

**原因**:
- served(unsafe)状態がイベントを到着順に畳み込み、グローバル順の safe 状態と再構成されていなかった
  (#1092)。そのため最初に到着したものが恒久的に勝ち、`IsSafeState` はタイムスタンプ比較で付与された
  (未再構成ペイロードに対する虚偽)。
- チェックポイント復元時、キャッチアップ開始位置がレコードの `LastSortableUniqueId` からではなく
  再推論され、反映済みイベントを再度畳み込んだ(#1086)。
- 永続化される `EventsProcessed` が served の総数(safe + まだ unsafe)だったのに対し、レコードの位置は
  safe 位置。復元時にこの総数をカウンタの初期値とし、safe 位置からの排他的キャッチアップが
  まだ unsafe のイベントを再加算して**二重計上**していた。さらにクラスタ間の staleness ガードが
  safe 同士ではなく total 同士を比較していた(#1086 / #2)。

**対処**(フレームワーク SEK-G18 — アップグレード以外の対応は不要):
- served 状態は昇格のたびに `safe + 順序付き残バッファ` として再導出されます。`IsSafeState=true` は
  served が safe と同一であることを意味します。圧縮ベースライン上でグローバル順から外れた safe 昇格は
  権威ストアからの完全な順序付き再構築を発動し、クエリは再構築バリアを待つか fail-closed します
  (古い値で success は返しません)。
- 復元後のキャッチアップはレコードの `LastSortableUniqueId` を排他的に読み取って開始します。
- 永続化される `EventsProcessed` は safe チェックポイントのカウント(永続化した safe 位置で safe 状態に
  反映済みのイベント数)となり、その位置と対で保存されます。よって復元 + 排他的キャッチアップは
  まだ unsafe のイベントをちょうど一度だけ再加算し(二重計上なし)、クラスタ間の staleness ガードは
  safe 同士で比較します。旧来の総数で書かれたレガシーレコードは自身の safe カウント以上なので、比較は
  最悪でも保守的にスキップ寄りになるだけで、stale 上書きは起きません。(排他的な after-position 境界は
  全プロバイダ経路で**実行可能ベクタ**により固定——in-memory + SQLite はコアテスト、実 Postgres は CI の
  Testcontainers、Cosmos・DynamoDB・Hybrid は各実ストアの本番読み取り構築を忠実なシームで駆動し、
  `> since` が `>= since` に退行すれば失敗します。)
- アプリのプロジェクタは create アームを真の first-event-wins(`if (state.Contains(id)) return state;`)
  で実装し、グローバルに最も早いイベントが権威となるようにしてください。

### クラスタ間・共有ストア収束 — G20（10.8.0)で解消済み

**これは SEK-G18 の残余であり、SEK-G20 で解消されました。** 2つ以上の*独立した*クラスタが 1 つの外部
チェックポイント行(`dcb_multi_projection_states`、`serviceId/projectorName/projectorVersion` がキー)を
共有し、一方が retrograde な完全再構築を行ったとき、まだ古いチェックポイントを保持する別クラスタが、
retrograde イベントを観測する前にその行を——retrograde 後の**より後方(later)の safe 位置**で——再 upsert
(再汚染)し得ました。これは**恒久的な false-safe** でした:再汚染された later 位置を fresh な活性化が復元
すると、排他的 after-position キャッチアップがその位置の *後* から始まり、**欠落した earlier イベントを
恒久的にスキップ**し、権威イベントを欠いた状態に `IsSafeState=true` を報告し続け、自己修復しませんでした。

**G20 での解消方法** — 共有チェックポイント行への 2 層 CAS
([ストレージプロバイダー → generation-aware checkpoint CAS](11_storage_providers.md#sek-g20-generation-aware-checkpoint-cas) 参照):
- すべての product チェックポイント永続化は**期待トークン CAS**。stale writer(別クラスタが tombstone する
  前に park していた peer)は `ConditionRejected` となり、**行を再汚染しません**——これが中核の修正です。
- 無効化は delete ではなく耐久的な **generation bump + tombstone**。ローカル再構築の前に他クラスタへ可視。
  従前のペイロードは tombstone 下に保持されます。
- fresh な活性化はペイロード束縛の**前**に制御面(generation / 正確なトークン / lifecycle)を読み、tombstone
  なら完全な順序付き再生を強制し、正確な tombstone トークンで rebuilt-commit(同一行 1 CAS)します。勝者は
  ちょうど 1、敗者は refetch。
- 非対応ストア(capability 未実装の独自 `IMultiProjectionStateStore`)は retrograde 無効化時に黙って再構築せず、
  G14 fault パスへ**フェイルクローズ**します。

既存のチェックポイント行は generation 0 / revision 0 / Active として読まれます——プロバイダごとの加算スキーマ
アップグレード(実 pre-G20 DB で検証)で、イベント/ペイロードの移行はありません。**mixed-version の注意**:
SQLite ではレガシーの `INSERT OR REPLACE` upsert が制御列をリセットするため、pre-G20 の WRITER が tombstone を
消し得ます——全 writer が 10.8.0 にアップグレードされて初めて保護が完成します。完全な修正のリリースゲートは
G18 + G19 + G20 です。

## 単一活性化内での重複初回書き込み — G19 (10.8.0) で解決

**症状**。同じ整合性タグへの2つの作成コマンドが単一クラスタで両方成功し（非オーバーラップな予約）、アプリは
「このIDは既に存在する」というコマンドエラーに依存できず、すべての作成プロジェクターが重複許容を強いられていました。

**原因**。タグの初回書き込み予約が、期待バージョンと現在バージョンの*両方*が非空の場合にのみ比較していました。空の
期待バージョン（初回書き込み）はチェックをスキップしたため、既にコミット済み状態を持つタグへの2つ目の初回書き込みが
通過していました。

**G19 による単一活性化内の競合の解決**。予約はアクターロック内・catch-up 後に行われ、空の期待バージョンは「タグが空であることを期待する」
を意味します。そのため、2つ目の非オーバーラップな初回書き込みは既存の失敗の経路で**衝突**します
（WithResult では `ResultBox.Error`、WithoutResult では送出される例外。新しい公開例外型なし）。その後 SEK-G30 は、未観測タグ（`null`、Unspecified: 比較なしで予約）と、正常に空を観測した
タグ（`""`、AssertEmpty）を区別しました。非空バージョンは引き続き ExactMatch です。
[3状態の予約セマンティクス](03_aggregate_command_events.md#3状態の予約セマンティクス-sek-g19--sek-g30-10110)参照。

<a id="fast-and-strict-tag-consistency"></a>

### fast と strict のタグ整合性を選ぶ

予約は1つの `TagConsistentGrain` 活性化内の書き込みを直列化します。Orleans の既定ディレクトリは結果整合で、
公式文書は、クラスタが不安定な時には時折重複活性化を許容すると説明しています。
Microsoft はまず既定ディレクトリを使うことを推奨しています。発生確率は公開されていません。
`AddDistributedGrainDirectory()` は Orleans 10.0 から利用できるオプトインのプレビュー機能です。
公式文書は、クラスタが不安定な時でも重複した Grain の活性化を防ぐと説明しています。
[Orleans grain directory](https://learn.microsoft.com/en-us/dotnet/orleans/host/grain-directory)を参照してください。

分断などで誤って死亡判定されたサイロも、メンバーシップテーブルから自身の状態を読むまでは動作を続けます。
公式文書によると、状態を認識してから自身のプロセスを終了します。
[Cluster management in Orleans](https://learn.microsoft.com/en-us/dotnet/orleans/implementation/cluster-management)参照。
ここから、強整合ディレクトリは競合する書き込みの確率を下げますが、そのサイロで既に実行中のコマンドを
取り消せないと推論できます。Sekiban の予約ロックとキャッシュ済み先頭は活性化ごとに独立しているため、
両方が同じ先頭で予約して追記し得ます。独立したクラスタの予約も協調しません。

- **Fast:** Orleans を信頼し、導出するストレージフェンスを `Off` にします。デプロイ、スケール変更、クラッシュ、
  長い停止、分断などのメンバーシップ変動時には、まれに古い状態からの書き込みを受け入れ得ます。
  ドメインで補償できる場合に選んでください。
- **Strict:** PostgreSQL の `DeriveFromReservations` を使います。文書化された境界内で古い状態からの書き込みを
  拒否します。enablement epoch の準備と全 writer のプロトコル遵守が必要です。未読の出力タグと非整合性タグは
  フェンスされません。外部の副作用を exactly-once にしたり、誤りが起きないと保証したりするものではありません。

Orleans の両 facade は `IConditionalCommandExecutor` を明示的に実装し、型付き `ExecuteAsync` でコマンドごとの
`TagConsistencyFence` を選べます。null は global mode を継承し、`Off` / `DeriveFromReservations` は上書きします。
serialized commit と `ExecuteCommandAsync` は global mode に従います。インターフェースの検出は execution options の受付を
示しますが、`ConditionalAppend` は必ず `ConditionNotSupportedException` で拒否されます。ユニークキー追記は store-level API
を使ってください。strict を選ぶ例（[詳細](11_storage_providers.md#derived-fence-tagconsistencyfenceoptions)）:

```csharp
if (executor is IConditionalCommandExecutor conditional)
{
    await conditional.ExecuteAsync(command, new CommandExecutionOptions
    {
        TagConsistencyFence = TagConsistencyFenceMode.DeriveFromReservations
    }, cancellationToken);
}
```

| Provider | Fast / 通常の書き込み | ストレージの保護と Orleans からの到達経路 |
|---|---|---|
| PostgreSQL | 予約。canonical head の維持も実行 | 永続的な複数タグの expected-position CAS と derived fence。Orleans は global 設定と型付きコマンドごとの選択に対応 |
| Cosmos DB | 予約 | expected-position fence はなく、導入の予定もない。create-once 操作用の単一イベントのユニークキー追記は別途 General executor または store を使う。Orleans executor のオプションでは使えない |
| DynamoDB | 予約 | 単一イベントのユニークキー追記。expected-position fence は非対応。Orleans の execution options はユニークキー条件を必ず拒否 |
| SQLite | 予約 | 単一イベントのユニークキー追記。expected-position fence は非対応。Orleans の execution options はユニークキー条件を必ず拒否 |
| InMemory | 予約。状態は揮発性 | 通常の `InMemoryEventStore` は条件付き追記に非対応。テスト用 `InMemoryConditionalEventStore` の claim はインスタンス内かつ揮発的 |

Cosmos DB に expected-position fence はなく、導入の予定もありません。strict なワークロードには PostgreSQL を使ってください。
Cosmos のイベントとタグは別コンテナにあり、両方にまたがるトランザクションがありません。
create-once 操作には単一イベントのユニークキー追記を使えます。

ここでのコストはコード上の操作であり、性能の実測ではありません。PostgreSQL は fence が Off でも head の
挿入、ロック、照合・修復、更新を行います。derived fence は別の head トランザクションではなく、epoch の
存在確認クエリと比較・検証を追加します。[derived fence のコストと境界](11_storage_providers.md#derived-fence-tagconsistencyfenceoptions)を参照してください。
永続化された重複イベントのプロジェクション収束は、作成の一意性を保証しません。

**動作変更**: 10.8.0 から、同じ活性化が処理する競合した AssertEmpty の作成では、一方が整合性エラーになります。
G18 + G19 + G20 のリリースゲートは、収束、単一活性化内の初回書き込み検査、チェックポイント CAS を対象とし、
通常のコマンド書き込みにストレージのフェンスを追加したものではありません。

## 正しいクラスタ間更新が空のアクターキャッシュに対して拒否される — 10.8.2 で解決 (SEK-G22)

**症状**。コマンドのタグ状態 fold は別クラスタの永続書き込みを参照しているのに、予約が
non-empty-expected/empty-current 衝突で失敗します。再試行やアクター再活性化では同じコマンドが成功する場合があります。

**原因**。タグ整合性アクターはリモートコミット前にタグを空として正常にキャッシュしていました。その活性化には通知が
届かない一方、コマンドの fold は独立して共有ストアの新しい状態を読み取っていました。

**修正**。この stale-empty 形だけが、予約ロック内で `GetLatestTagAsync` による権威再確認を1回行います。一致なら成功、
空のまま・別バージョン・読み取り失敗なら fail-closed です。成功した結果は完全一致判定より先にすべてキャッシュへ採用
されるため、後続の expect-empty 予約が G19 を再び破ることはありません。通常パスと期待バージョンが空のパスには追加
読み取りがありません。

**境界**。これは誤拒否の解消であり、クラスタ間一意性の追加ではありません。クラスタ間一意性には G15/G16 の条件付き
追加を使用してください。10.8.2 で公開 API・スキーマ・既定値の変更や移行要件はありません。

## Cold な初回クエリが SafeWindow 全体を待つ — 10.8.1 で解決 (SEK-G21)

**症状**。書き込み直後、cold な multi-projection activation への初回クエリが、自身の catch-up log では
`CurrentPosition == TargetPosition == head` なのに、ほぼ `SafeWindow` 全体にわたり fail-closed になり得ました。

**原因**。初回クエリ barrier は正しく safe/restored チェックポイントから開始していましたが、完了判定にも
safe 位置を使っていました。そのため SafeWindow 内のイベントは graduation まで reached と判定されませんでした。

**修正**。G14 poison を再読するため START は safe/restored チェックポイントのままです。REACHED はその in-call
read 自身が返した権威 cursor のみを使い、共有 timer 進捗を証拠にしません。cold な state・snapshot・scalar・list
クエリは、自身の catch-up が固定 head に到達すれば最新の `IsSafeState=false` 結果を返せます。真の short read と
read failure は引き続き fail-closed かつ retryable で、poison fault、G18 rebuild、G20 tombstone/CAS、公開 API、
schema、SafeWindow 設定は変更しません。

## イベントの `ExecutedUser` が "GeneralSekibanExecutor" のまま — SEK-G23 で解決

**症状**。ストア内のすべてのイベントで `ExecutedUser = "GeneralSekibanExecutor"` になっており、API が知っている呼び出し元のIDが反映されません。

**原因**。コマンド経路は、明示的に提供しない限り HTTP コンテキストや呼び出し元の識別子にアクセスできません。

**修正**。`IExecutedUserProvider` を実装して DI に登録してください。コマンド経路はコマンドごとに 1 回だけ評価し、そのコマンドが生成するすべてのイベントの `EventMetadata.ExecutedUser` に書き込みます。プロバイダーが未登録、または `null`/空文字を返した場合は、従来の既定値である `"GeneralSekibanExecutor"` にフォールバックします。シリアライズ/WASM コミット経路は常に `"SerializedSekibanExecutor"` を使用します。

```csharp
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IExecutedUserProvider>(sp =>
    new HttpContextExecutedUserProvider(sp.GetRequiredService<IHttpContextAccessor>()));
```

> **ライフタイムの指針。** executor はプロバイダーをキャプチャします。scoped または transient のプロバイダーを使う場合は、executor も scoped または transient で登録してください。アンビエント HTTP コンテキスト方式ではプロバイダーが singleton なので、executor も singleton にできます。

プロバイダーはすべての実行ファサードのコンストラクタで省略可能な引数なので、既存の呼び出し元に変更は不要です。

## ホスト時刻の巻き戻り後にイベントが見えなくなる — 10.13.0 で解決 (SEK-G31)

**症状**。イベントのコミットは成功したのに、`> checkpoint` で増分読み取りする projection がそのイベントを取得できません。
writer の UTC 時刻が、最後に永続化された `SortableUniqueId` の tick prefix より前へ戻ると発生し得ます。

**修正**。すべての本番 executor 書き込み経路は、DI singleton の単調増加 generator を共有します。正規化済み service id
ごとの最初のイベント生成操作より前に、その service の永続 head を読み、論理 tick floor を原子的に seed します。
割り当ては `max(TimeProvider.GetUtcNow().UtcTicks, previous + 1)` を使用し、既存の fresh Guid 由来 suffix と30桁 wire format
を維持します。head 読み取り失敗は予約・割り当て・書き込みより前に retryable な型付きエラーとなり、wall-clock へ
fallback しません。

**保証境界**。これは store-aware な Sekiban executor 経由の書き込みを、単一プロセス内および再起動をまたいで保護します。
分散 sequencer ではありません。異なるホスト間で想定する最大 clock skew に合わせて projection の `SafeWindow` を設定して
ください。`IEventStore` へ直接書き込み、独自に id を作る呼び出し元は、この順序保証を自身で負います。

**WSL2**。時刻が繰り返し飛ぶ場合は Hyper-V と `systemd-timesyncd` の競合を確認してください。WSL を更新し、Windows 側で
`wsl --shutdown` を実行して distribution を再起動し、意図した時刻同期方式だけが有効であることを確認します。単調増加
allocator は同一ホストの巻き戻りによるイベント欠落を防ぎますが、継続的な clock drift の是正は運用上必要です。

**10.13.0 リリースノート**。DCB executor が生成する `SortableUniqueId` はホスト時刻の巻き戻り下でも単調増加し、再起動後は
service ごとの store head から lazy seed されます。従来の公開 constructor と static signature、30桁 format、random suffix
semantics は互換のままです。

## verify-only の materialized-view 起動と SQL policy — dcb-v10.14.0 (SEK-G32)

`MvInitializationMode.VerifyOnly` は BYO database 用の明示的な経路です。version 付きの宣言的 schema contract と事前に
用意した registry binding を read-only provider inspector で検証します。infrastructure ensure、projector 初期化、fallback DDL、
registry row の自動 seed は行いません。4 provider の inspector は catalog read を使い、SQLite verifier は read-only metadata 経路で
通常の session PRAGMA を実行しません。SQL Server は `MvOptions.SqlServerInspectionConnectionString` に独立した最小権限の
inspection principal を要求します。DML/DDL の write permission を持たず、`VIEW DEFINITION` など契約に必要な非書込み
metadata visibility を確立できない場合は、catalog read 前に `UnsupportedProviderCapability` の型付き failure を返します。
standalone instance の強制能力として `ApplicationIntent=ReadOnly` は使いません。

`MvSqlStatementPolicyMode.Enforced` は opt-in です。initialization/apply batch の全件を provider 実行前に preflight し、rows・single-row・
scalar query port も gate します。projector への raw connection / transaction 公開を止めますが、`Legacy` は互換既定値のままです。
policy の未登録・throw・invalid・deny は typed safe reason 付きで fail-closed し、cancellation は cancellation のままです。hosted worker
は verification を retry し、schema ensure へ fallback しません。

## strict な SortableUniqueId 待機 — dcb-v10.15.0 (SEK-G33)

`IWaitForSortableUniqueId` は従来どおり fail-open の契約です。Orleans の WithResult / WithoutResult の single-query と
list-query は adaptive policy で待機し、timeout 後も query を実行します。InMemory は従来の no-wait 挙動を維持します。
cancellation は timeout や query result に変換されません。

fail-closed の freshness が必要な query は、memberless marker を実装します。

```csharp
public sealed record FreshStudentQuery(string? WaitForSortableUniqueId, string StudentId)
    : IStrictWaitForSortableUniqueId;
```

strict wait は Orleans の4経路と strict な InMemory query で同じ policy を使います。timeout は query の serialization / execution
より前に `SortableUniqueIdWaitTimeoutException` として返り、target、選択された timeout、monotonic elapsed time、best-effort の
projection 最終位置を含みます。diagnostic の head 読み取りが利用できなくても timeout は隠されません。probe の failure と
`OperationCanceledException` はそのまま伝播します。

adaptive timing の境界は従来仕様を維持します。target が5秒より古ければ timeout は5秒、ちょうど5秒、未来、または parse 不能なら
30秒です。probe 間隔は最大200msです。strict marker は member を持たないため、JSON / Orleans wire に新しい property を追加しません
（G17 negative wire shape）。

wait metric の label は bounded な `surface`、`mode`、`outcome` だけで、target ID は dimension に出しません。受入テストは
`TimeProvider` と delay seam を注入するため、5秒・30秒・200ms の timing を real sleep なしで決定的に検証できます。さらに、公開された
10.14.0 package に対してコンパイル済みの2つの consumer を current binary に差し替えて再コンパイルなしで実行し、公開 constructor と
wire compatibility の境界を確認します。

## materialized-view の verified execution と正直な拒否 — dcb-v10.15.0 (SEK-G34)

`VerifyOnly` は observation-only mode になり、command の結果も正直になります。event apply、catch-up（empty batch を含む）、
checkpoint capture、lifecycle promotion、public refresh は secret-free な型付き
`MvTransitionNotAllowedException` で拒否されます。activation と forced reverse は
`MvActivationFailureReason.TransitionNotAllowed` を返します。この mode の zero result は、もっともらしい成功値ではありません。

schema を別に provision し worker を実行したい host は、追加された
`MvInitializationMode.VerifyAndExecute = 2` を使用します。既存の schema と registry binding を verify し、DDL / ensure / seed は
行いません。明示的な non-allow-all の `MvSqlStatementPolicyMode.Enforced` policy がある場合だけ projector と lifecycle の DML を
許可します。最初の DML / registry command より前に event batch 全体を authorize します。実 PostgreSQL の DDL-denied-role proof は
allow、reject、checkpoint/active-pointer の atomicity、および authorization 後の実行がないことを確認します。

**移行メモ。** 既存の `CreateOrEnsure`、公開 CLR signature、enum value 0/1 は互換のままです。意図的に事前プロビジョニング済みの
execution host だけを `VerifyAndExecute` へ移し、Enforced policy と DDL ではなく DML を付与した runtime role を設定してください。
10.14.1 で build した binary consumer と additions-only の public API 比較も CI で実行します。

## projection-status heartbeat は行消失と rolling version をまたいで継続する — dcb-v10.16.0 (SEK-G35)

projection-status heartbeat の書き込みは activation に固定した writer identity を保持します。rolling deployment 中に
actor host を再作成しても、既存 activation が元の projector version から新しく登録された version へ移ることはありません。
新しい version が書き始める意図的な境界は次の activation です。

すべての provider は fail-closed な expected-sequence CAS を維持します。dcb-v10.10.0 以降の PostgreSQL と SQLite では
update 経路が到達不能でしたが、現在は到達可能な guarded update 経路を使うため、`expectedSequence > 0` で行がない場合は、
無条件 insert にはならず拒否されます。producer はその conflict の後に local fence を rebase し、後続の scheduled operation で
通常の sequence-zero create 経路を使います。この release より前の Cosmos DB は、live activation の内部で snapshot 由来の
committed-version metadata が変化すると別の document identity を導出することがあり、expected-sequence update が常に absent 行を
指して heartbeat が凍結していました。activation に固定した physical document identity と conditional replacement がこの失敗を
防ぎます。旧 version や別 cluster の行は診断情報であり、garbage collection の対象ではありません。自動削除は行いません。

serialized V1 status envelope と公開 CLR constructor の互換性は維持されます。追加された V2 status protocol は
expected と observed projector version の診断に opt-in する経路で、V1 golden payload を変更せずに `Current`、
`VersionMismatch`、`StaleOrOrphan` を返します。

## projection-status 行が commit 済みタイムスタンプと version-match 軸を公開する — dcb-v10.17.0 (SEK-G36)

受動 reader は正確な行の `RecordedAtUtc` と独立した `VersionMatch` observation を返すようになりました。V1 JSON、15 parameter
の `ProjectionStatusSnapshot` constructor / deconstructor、5 parameter の V2 wrapper constructor / deconstructor は互換性を
維持します。V2 wrapper が新しい timestamp と `Unknown` / `Match` / `Mismatch` 軸を保持し、入れ子の snapshot は V1 形状のままです。

`VersionDisposition` は意図的に既存の freshness-first 挙動を維持します。stale な行は引き続き `StaleOrOrphan` です。
`VersionMatch` は equality を独立して返すため、stale equal 行と stale unequal 行を consumer が区別できます。`IsFresh` は
recent な commit 済み timestamp と live な optional lease の両方を引き続き必要とします。stale mismatch は orphan candidate であって
削除の authorization ではありません。dcb は selection、folding、retention、cleanup policy を実行しません。

### Catch-up 中のターン長警告 (#1253 item 6)

**原因。** catch-up batch の適用と、それに続く場合のスナップショットのシリアライズは、grain turn 内で同期処理を行います。大きな batch や state はその activation を長く占有する可能性があります。Orleans が計測するのは個々の同期 scheduler-task の実行であり、非同期 batch の総経過時間ではありません（I/O の await により複数の turn に分かれる場合があります）。警告自体は activation が占有されていたことを示し、正しさの失敗ではありません。長い turn の実行中、その activation への呼び出しは待たされます。

**しきい値。** 警告の原因が catch-up 処理だと診断した後、Orleans の `SchedulingOptions.TurnWarningLengthThreshold` を必要な分だけ引き上げてください。Orleans 10.4.2 の既定値は **1 秒**です。silo のサービス設定での例:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Orleans.Configuration;

services.Configure<SchedulingOptions>(options =>
    options.TurnWarningLengthThreshold = TimeSpan.FromSeconds(3));
```

この設定は silo 全体に適用されます。引き上げると、他のすべての grain についても、新しいしきい値未満の長い turn の警告を抑制し、そのしきい値で数える long-turn metric の観測数も減らします。

[10.4.2 の SchedulingOptions](https://github.com/dotnet/orleans/blob/v10.4.2/src/Orleans.Runtime/Configuration/Options/SchedulingOptions.cs)でもこの既定値は同じで、[scheduler logger の登録](https://github.com/dotnet/orleans/blob/v10.4.2/src/Orleans.Runtime/Catalog/GrainTypeSharedContext.cs)も引き続き `WorkItemGroup` です。

**ログフィルタという代替策。** `Orleans.Runtime.Scheduler.WorkItemGroup` をフィルタします。例:

```csharp
using Microsoft.Extensions.Logging;

logging.AddFilter("Orleans.Runtime.Scheduler.WorkItemGroup", LogLevel.Error);
```

これは、Orleans 10.4.2 でこの警告を出す scheduler logger のカテゴリです。カテゴリフィルタも同様に広くすべての grain に適用され、そのカテゴリの他の scheduler warning も抑制します。しきい値の引き上げもログフィルタも、catch-up や呼び出しを速くしません。

**batch サイズとクエリ。** 別の調整手段は、設定可能な二つの batch サイズ、`GeneralMultiProjectionActorOptions.CatchUpBatchSize`（既定 **500**）と `ColdEventStoreOptions.ColdCatchUpBatchSize`（既定 **100,000**）を下げることです。cold read 後の要求 batch サイズは、少なくとも設定された cold サイズです（通常サイズと cold サイズの最大値）。streaming path は固定 **4096** 件の chunk（`StreamingCatchUpApplyChunkSize`）で適用し、これは設定できません。設定可能な batch を小さくすると batch ごとの同期処理を減らせる場合がありますが、スナップショットのシリアライズは依然として高コストになり得ます。クエリ側は[Catch-up 中の初回クエリが timeout する場合](#catch-up-中の初回クエリが-timeout-する場合-sek-g90-1253-item-5)を参照してください。正の `FirstQueryCatchUpMaxWaitMs` は初回クエリの gate wait を制限しますが、activation と request queuing は含まず、総応答時間の保証ではありません。

### Catch-up 中の初回クエリが timeout する場合 (SEK-G90; #1253 item 5)

`GeneralMultiProjectionActorOptions.FirstQueryCatchUpMaxWaitMs` の既定値は `0` です。
0 以下では従来の blocking barrier を維持します。正の値（例: `1000`）で、
クエリ受付後の gate 待機を N ms に制限します。
`ProjectorPersistenceOverrides[projectorName].FirstQueryCatchUpMaxWaitMs` は nullable override です。
null は全体設定を継承し、0 以下は当該 projector の blocking 動作を復元します。
N は Orleans `ResponseTimeout` と HTTP/client timeout より十分短く設定してください。
activation と request queue の時間は含まれず、応答全体の上限ではありません。

この設定を有効にすると、activation 後の初回クエリは activation の background catch-up を共有し、
その実行が完了してから gate が settle します。既定では catch-up interval（1 秒）ごとに
`MaxConsecutiveEmptyBatches`（5）回の空 batch を確認して完了します。このため短い tail でも
settle まで約 5 秒かかる場合があり、既定の in-call path ではミリ秒で完了します。
N はこの遅延を考慮して設定してください（例: 上記 timeout の範囲内で 10 秒以上）。
N が小さい場合は初回に「catching up」応答が返ることを想定してください。この遅延の短縮は後続課題です。

対象は durable rebuild marker が pending でない activation の generic arm のみです。
snapshot restore 失敗後に host を再作成してから行う activation generic arm も対象です。
checkpoint tombstone は SEK-G85、durable marker は SEK-G18 の動作を維持します。
checkpoint mutation、operator reset/rebuild、activation 中の host recreation の re-arm は
blocking のままです。re-arm は現在の bounded episode を終了します。他の arm への拡張は後続課題です。

クエリは activation の進行中 timer catch-up を共有し、必要なら incremental restart
(`forceFull: false`) と background gate settlement を開始します。対象クエリの中で
full replay は実行しません。timer は interleave しますが、全体の同時実行制限で batch が
skip される可能性があるため N 内の進捗は保証されません。gate が完了すれば成功し、
未完了なら state/snapshot は失敗し（11 ではどの呼び出し側でも grain 呼び出しが失敗します。10.x では
`ResultBox.Error` でした）、scalar/list は `InvalidOperationException` を送出します。
メッセージは `MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix`
(`Projection catch-up is in progress:`) で始まり、現在位置・target 位置・処理イベント数を含みます。
background 完了後のクエリは成功します。待機中に検出した live projection fault も SEK-G14 が優先します。
fail-closed クエリは `LastError` を変更しませんが、実際の background failure は従来どおり更新します。

`GetStatusAsync` の `FirstQueryCatchUpPending`、`CatchUpTargetPosition`（初回 batch 前は null 可）、
`LastBackgroundCatchUpError`（message と UTC timestamp）で状態を確認できます。
background error は episode generation に限定され、settle が成功した後も次の arm まで status に残る場合があります。
catching-up メッセージにも含まれるので障害を把握できます。
追加 status constructor 引数には既定値があります。
`MultiProjectionQueryFailClosedMessages.RebuildPendingPrefix` (`Projection rebuild is pending:`) は
SEK-G18 と SEK-G85 共通です。後者は `checkpoint tombstone` で区別できます。

SEK-G21 の authoritative start position 契約は維持します。background settle の head read は
クエリ到着前の場合があり、成功時には通常の projection lag semantics が適用されます。
受付時点の freshness は保証されません。既存の 30 秒 `waitForCatchUp` helper は変更しません。

定数は grain が生成するメッセージの先頭を表します。transport の wrapper（Orleans がシリアライズできない例外に
11 でも使う `[TypeName] message` の形など）が文字列を前置することがあるため、host は
`Contains(prefix, StringComparison.Ordinal)` で判定します。
catch-up が非アクティブで initiation と settlement が進行中でなければ、poll は共有 background
Ensure を直ちに開始します。Refresh 済みの host は timer の空 batch 閾値を待たずに N 内で
settle できます。クエリ内で Ensure を inline 実行することはありません。

ASP.NET Core host の 503 と Retry-After マッピング例（error の取得元は query surface に合わせます）:

```csharp
using Sekiban.Dcb.Orleans.Grains;

// Map a thrown exception, or ResultBox.GetException() on the WithResult facade.
static IResult MapProjectionError(Exception error, HttpResponse response)
{
    if (error.Message.Contains(MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix,
            StringComparison.Ordinal) ||
        error.Message.Contains(MultiProjectionQueryFailClosedMessages.RebuildPendingPrefix,
            StringComparison.Ordinal))
    {
        response.Headers["Retry-After"] = "2";
        return Results.Problem(statusCode: 503, detail: error.Message);
    }
    return Results.Problem(statusCode: 500);
}
```

### Projector version 変更後の snapshot 不在 (SEK-G93; #1253 item 7)

Activation 時に現在の projector version の external snapshot が見つからず、
`LastGoodSafeVersion > 0` の場合、保存済み grain state の `ProjectorVersion` に応じてログを分類します。
以前の version が空白でなく現在の version と異なる場合（アップグレード・ロールバックの両方）は、
想定された再構築です。**Information**、event **1029** (`VersionChangeRebuildFromEvents`) で記録します。

```text
No snapshot for {ProjectorName} v{CurrentVersion} yet (previous committed version {PreviousVersion}); resetting the integrity guard and rebuilding from events.
```

同じ version、または以前の version が不明（null・空文字・空白）の場合は、従来の **Warning** を
文言変更なしで記録します。snapshot が見つからない原因を調査してください。

```text
Resetting integrity guard: LastGoodSafeVersion was {LastGood} but external snapshot is missing. This allows catch-up to rebuild and persist a new snapshot. {ProjectorName}
```

どちらも同じ write で `LastGoodSafeVersion`、`LastGoodPayloadBytes`、`LastGoodOriginalSizeBytes`、
`LastGoodEventsProcessed` をゼロにリセットし、catch-up によるイベントからの再構築を可能にします。
リセットの write が commit されず、その後の write で保存済み projector version が更新された場合にも、
同じ version の Warning が出ることがあります。この分類は Warning 側に倒す方針です。
[#1253](https://github.com/J-Tech-Japan/Sekiban/issues/1253) item 7 を参照してください。

### store-ahead チェックで恒久的に tombstone のままになる checkpoint (SEK-G97)

**10.24.2 以降。** この checkpoint は次の activation で自動的に回復し、手作業は不要です。
Activation は整合性の watermark をリセットし、新しい host で replay して、最初の persist で
再構築した checkpoint を保存します。保持されたイベント数が replay 可能なイベント総数を超えていても
回復します。Catch-up 完了まではクエリは fail-closed のままです。その後の activation は Active な
checkpoint を全 replay なしで restore します。

**10.24.2 より前の症状。** Catch-up 完了後も Warning **1030** (`DurableRebuildObligationNotSaved`) と
`GetStatusAsync().LastError` に
`External store has newer safe state (X) than local (Y)` が残ります。Checkpoint slot は
`Tombstoned` のままで、activation のたびに全イベントを replay します。Fail-closed の
catch-up gate が解除されればクエリ結果は正しいものの、再構築した checkpoint を保存できません。
永続 slot の lifecycle は multi-projection state store で確認してください。Gate 解除後の
Grain status からは永続 slot の lifecycle を確認できません。

**一時的な差か、恒久的な差か。** 新規書き込みを止め、設定した `SafeWindow` と既知の clock skew
より長く待ち、catch-up と保存の再試行を完了させます。Status の読み取りだけでは catch-up は進みません。
Fail-closed クエリ (`GetStateAsync(canGetUnsafeState: false, waitForCatchUp: false)`) で進行を促します。
より多くのイベントが safe になり Y が X に届けば checkpoint は回復できます。Clock skew、peer の
小さい SafeWindow、到達可能な legacy count による差は一時的です。Y が replay 可能なイベントの
総数で止まり、それでも X > Y なら、待つだけでは回復しません。

**考えられる原因。** Projection store を残したまま event store をリセット・復元した場合や、
legacy checkpoint の `EventsProcessed` が過大な場合です。Tombstone 化は payload と count を保持し、
10.24.2 より前では store-ahead の整合性チェックが再構築した safe count と比較し続けます。
Orleans に保持された `LastGoodSafeVersion` によって、1030 や store-ahead エラーより先に
`Integrity guard blocked persist` (1021) で保存が止まる場合もあります。10.24.2 以降は、新しい
activation が tombstone の checkpoint を replay する前に、その watermark もリセットします。

**10.24.2 より前のバージョンでの対象 checkpoint の復旧。** **ServiceId、projector name、projector version** を特定します。
Service scope も checkpoint の識別情報の一部です。

1. Multi-projection state table/container の対象 checkpoint 行・document を **provider レベル**で
   削除します。PostgreSQL と Cosmos DB では、その service、projector name、version の checkpoint
   だけを lifecycle/generation metadata ごと削除します。イベントは削除しません。
   Checkpoint payload が blob storage に offload されている（行に `OffloadKey` がある）場合、行を削除しても
   blob は削除されず、キーも行と一緒に失われます。削除前に `OffloadKey` を記録し、他の checkpoint
   から参照されていないことを確認したうえで、blob の保持方針に従って片付けてください。
   `IBlobStorageSnapshotAccessor` には削除 API がなく、PostgreSQL/Cosmos の `DeleteAsync` も blob の
   cleanup は運用側に委ねています。
2. 直ちに `RequestDeactivationAsync` で grain を deactivate し、次のリクエストを新しい activation で
   処理させます。Host の再起動も activation を置き換える方法です。
   Provider 削除直後の deactivation 中に古い token の保存が拒否されるのは想定内で、
   ログに保存失敗として現れる場合があります。
3. 上記の fail-closed オプションでクエリを実行し、catch-up 完了を待ちます。正しいクエリ結果と、
   再構築したイベント数を持つ **Active** checkpoint を provider store で確認します。さらに一度
   deactivate/reactivate すると、全 replay なしでその checkpoint を restore できます。

`DeleteExternalStateAsync` は手順 1 の provider 削除ではありません。対応 store では Active 行を
削除せず tombstone 化し、すでに tombstone の行は既存の tombstone を保持します（generation は変わりません）。
10.24.2 より前では、この stuck 状態の解消にはなりません。

End-to-end の契約は
[`PermanentlyTombstonedCheckpointRunbookTests`](../../dcb/tests/Sekiban.Dcb.Orleans.Tests/PermanentlyTombstonedCheckpointRunbookTests.cs)
にあります。Safe な replay 可能イベント 50 件に対して retained count を 100 とし、
`DeleteExternalStateAsync` 後も同じ tombstone が保持されることを確認します。最初の新しい activation は
正しいクエリ結果を返し、50 件の Active checkpoint を保存します。Warning 1030 と store-ahead エラーは
ありません。その後の activation では全 replay なしで restore することを確認します。
In-memory provider を使い、provider 削除や host 全体の再起動はこのテストでは実行しません。

## プロセス間の clock skew (SEK-G116)

以前は遅い時計のプロセスが速い writer のイベントを観測しても、その観測位置より小さい ID で commit
できました。タグ先頭が変わらず、キャッシュしたタグ state が新しいイベントを含まないため、重複 activation
なしでも後続コマンドで更新が失われる場合がありました。

executor は **すべての予約が成功した後**、最初の ID 割り当て前に generator を seed します。
typed command と serialized commit の各 ID は、出力イベントに付けた整合性タグの予約済み位置を超えます。
予約失敗時には観測位置由来の seed を行いません。既存のサービスごとの起動時 seed は予約前のままです。
typed unique-key (`ConditionalAppend`) 経路は handler の追跡対象 state 読み取りすべての最終位置を超える
ID を割り当てますが、予約は追加しません。

予約する経路では、読んでも出力イベントに付けなかったタグ、非整合性タグ、複数タグ書き込みの未観測タグは
対象外です。`GetTagLatestSortableUniqueIdAsync` または store から直接読んだ先頭は typed unique-key 経路でも
追跡されません。この先頭を使う呼び出し側は自ら generator を seed するか割り当てた位置を検査し、
イベント ID がその先頭を超えることを確かめる必要があります。serialized unique-key commit、他クラスタや旧バージョンの writer、
保存済みの逆転イベントも対象外です。逆転イベントを含まないキャッシュ済み activation はこの変更では回復しません。
導出 PostgreSQL フェンスは有効タグに残る逆転をエラーにする backstop です。

ID は generator の壁時計以上の **論理時刻** を表し、壁時計にどれだけ先行するかの上限は保証しません。
store に実在する遠い未来の位置は、**再起動なしで**それを観測するすべてのプロセスの下限になります。
`Seed` は下限を下げないため、時計を修正してもその下限は残ります。論理 ticks が `DateTime.MaxValue` に達すると
割り当ては失敗します。ID が壁時計より先にある間、multi-projection の safe-window ロジックはそのイベントを
unsafe window に保持し、cold-event export は壁時計が追いつくまで待ちます。generator は分散 sequencer ではありません。
想定する clock skew を覆う `SafeWindow` を設定し、時計のずれを修正してください。この変更は大きな jump の cap や
warning を追加しません。保存済み逆転イベントに対応するキャッシュの妥当性キー変更と、未観測書き込みについて
予約 actor の最新位置から下限を上げる対応は follow-up です。

> **10.4.2 更新:** クラスタ全体を同時に更新し、Orleans の異なるバージョンを混在させないでください。AWS テンプレートの PostgreSQL スクリプトを更新しました。[デプロイ時の更新手順](16_deployment.md#orleans-1042-postgresql-upgrade)を参照してください。Orleans 10.4.0 でリクエスト遅延の計器と grain メトリクスのディメンションが変わったため、ダッシュボードとアラートを更新してください。

## マルチプロジェクションにコミット済みイベントが反映されない

後続イベントだけが反映されている場合は、[配信状況を確認し、再構築が必要か判断してください](11_storage_providers.md#orleans-ストリームのイベント欠落)。
