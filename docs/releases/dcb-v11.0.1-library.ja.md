# Sekiban DCB 11.0.1

- バージョン: `11.0.1`。DCB 11 系の最初の正式版です。DCB ライブラリは 26 パッケージです。
- 対象は **net10.0 と net11.0** です（net9.0 は対象外です。net9.0 のプロジェクトは 10.24.x を使ってください）。C# 15 と .NET 11 SDK `11.0.100` でビルドしています。net10.0 で使う場合、.NET 11 SDK は不要です。11.0.1 は、.NET 10 のアプリケーションでも 10.x 系に代わるものです。
- **ResultBox を使うのは WithResult の表面だけになりました。** 10.25.x の公開 API に対する破壊的変更を含みます。11.0.1 に対して再コンパイルし、移行ガイド `docs/dcb_llm_ja/24_migrating_to_11.md`（英語版は `docs/dcb_llm/24_migrating_to_11.md`）を読んでください。
- DCB のイベントデータの移行は不要です。イベント、タグ、スナップショット、永続化された Orleans の grain 状態は変わっていません。Orleans のクラスターは全体の再起動が必要です（後述）。
- 依存パッケージはすべて正式版です。10.25.1 の修正はすべて含んでいます。

## ResultBox は WithResult の表面だけに

`ResultBoxes` に依存するのは `Sekiban.Dcb.WithResult`、`Sekiban.Dcb.WithResult.Model`、`Sekiban.Dcb.Orleans.WithResult`、`Sekiban.Dcb.WithResult.Testing` だけです。Core、Core.Model、Core.Testing、すべてのストレージプロバイダー、Orleans.Core、MaterializedView、WithoutResult 系のパッケージは例外ベースになりました。変換は次の 4 つのルールに従っています。

1. 失敗は、これまでと同じ型・同じメッセージの例外になります。
2. 想定内の結果は値で返します（`null`・`false`・空文字列・空の状態）。イベントやスナップショットが見つからない場合などです。
3. キャンセルは引き続き `OperationCanceledException` です。
4. 契約は形だけが変わります。`ResultBox<T>` が `T` になり、名前と引数はそのままです。

10.25.0 に対する意図的な API の破壊的変更は、すべて `dcb/src/` の各パッケージの `CompatibilitySuppressions.xml` に記録しています。

## 影響を受ける方

- **WithResult を使っている方。** 書くための API は変わりません。コマンドハンドラー、プロジェクター、クエリ、`ICommandContext`、`ISekibanExecutor` は、これまでどおり `ResultBox` を返します。Orleans では、失敗の箱に平坦化された `Exception("[TypeName] message")` ではなく元の例外型が入るようになることがあります。たとえば `ICommandContext.TagExistsAsync` や `GetTagLatestSortableUniqueIdAsync` がタグの grain の中で失敗した場合（`InvalidOperationException("Actor not initialized")` など）です。呼び出しの失敗（タイムアウト、通信エラー）とイベントストアの失敗は、この経路では 10.x と同じです。予約の失敗は引き続き "Failed to reserve tags: ..." にまとめられ、中のタグごとの文言から接頭辞が消えることがあります。ソースの変更が届く場合もあります。`SortableUniqueId.Parse` は値を返して失敗時に `ArgumentException` を送出し、`ToTypedResult<T>()` は値を返し、`ConsistencyTag.SortableUniqueId` は null 許容になり、`ICommandContext` は `ICoreCommandContext` を継承しなくなりました。コアの契約を直接呼ぶコードは値を受け取ります。
- **WithoutResult を使っている方。** `GeneralSekibanExecutor` のシリアライズ済みメンバー（`GetSerializableTagStateAsync`、`CommitSerializableEventsAsync`、`CommitSerializableEventsWithExpectedTagPositionsAsync`、`CommitSerializableEventConditionallyAsync`）と、`OrleansDcbExecutor` の最初の 3 つは、`Task<ResultBox<T>>` ではなく `Task<T>` を返します。`SimpleMultiProjectorTypes.RegisterProjectorWithCustomSerialization<T>()` は `bool` を返し、失敗すると元の例外を送出します。WithoutResult は `ResultBoxes` を推移的に持ち込まなくなったので、使っている場合は自分で参照してください。失敗の型と、`Sekiban.Boundary.Operation` / `Sekiban.Boundary.Target` のデータキーは変わりません。
- **独自ストレージプロバイダー・`IEventStore` を実装している方。** すべてのストレージ契約が値を返し、失敗を送出します。対象は `IEventStore`、`IMultiProjectionStateStore`、`IProjectionStatusStore`、`IGenerationAwareCheckpointStore`、`IConditionalEventStore`、`IExpectedTagPositionEventStore`、ストリーミングのストア、コールドストレージの契約、`IDurableSubscriptionStore` です。見つからない読み取り（`ReadSerializableEventAsync`、`GetLatestForVersionAsync`、`GetLatestAnyVersionAsync`、`IColdObjectStorage.GetAsync`）は `null` を、存在しないものの削除は `false` を返し、`ReadCheckpointSlotAsync` は `CheckpointSlot.Absent` を返します。
- **独自の `I*Types` を実装している方。** `ICoreMultiProjectorTypes`、`IStreamingMultiProjectorTypes`、`ITagProjectorTypes`、`ITagStatePayloadTypes`、`ICoreQueryTypes` と、静的なコア契約（`ICoreMultiProjector<T>.Project`、`ICoreMultiProjectionQuery.HandleQuery`、`ICoreMultiProjectionListQuery.HandleFilter` / `HandleSort`、`ICoreCommandContext`）は値を返します。登録されていない名前は送出になります。
- **Orleans クラスター。** クラスター全体の再起動が必要です。grain インターフェイス（`IMultiProjectionGrain` と、メンバー `TryGetLatestSortableUniqueIdAsync` が増えた `ITagConsistentGrain`）が変わったため、10.x と 11 の silo やクライアントは同じクラスターで動きません。永続化された grain 状態、スナップショット、イベントは変わっていません。独自の `IProjectionActorHost` は値を返します。
- **例外の転送。** Sekiban の衝突・in-doubt・キー再利用・タグヘッド検証の例外に Orleans のコンバーターを追加し、以前箱を返していた grain メンバーは、Orleans がシリアライズできる失敗をそのまま送り、呼び出し側は失敗したタスクを受け取ります。コーデックがあるところでは `[TypeName]` の接頭辞は付かなくなりました（`SekibanProjectionFaultException` は 10.x でもそのまま届いていました）。コーデックのない型や、Sekiban のコンバーターがなく `Data` に単純でない値を持つ例外は、これまでどおり `Exception("[TypeName] message")` として届きます。5 つの Sekiban のコンバーター対象の型は、`Data` の中身にかかわらずコンバーター経由で届きます。キャンセルは `OperationCanceledException` のままです。
- **クエリ。** `IQueryCommon` だけを実装し、`ResultBox` を返す静的な `HandleQuery` を持つクエリはサポートされなくなりました。実装すべきインターフェイスを示す `InvalidOperationException` で失敗します。値型を出力するリストクエリが、コア契約経由で動くようになりました。
- **MaterializedView。** protected な `MvExecutorBase.CompleteCatchUpAsync` のオーバーロードは `IEnumerable<SerializableEvent>` を受け取ります。読み取りに失敗したときの `Exception` を受け取るオーバーロードを追加しました。

変更されたシグネチャと、形以外の動作の変更は、すべて移行ガイドにまとめています。

## 依存パッケージ

- **net10.0** の依存バージョンは、`ResultBoxes`（後述）を除いて DCB 10.25.x と同じです。
- **net11.0** は .NET 11.0.0 の正式版パッケージを使います。.NET と同じ版で出る `Microsoft.Extensions.*`、`Microsoft.Data.Sqlite`、Entity Framework Core（`Microsoft.EntityFrameworkCore`、`.Relational`）、`Npgsql`、`Npgsql.EntityFrameworkCore.PostgreSQL` は `11.0.0` です。net11.0 のプロジェクトで `Microsoft.Data.Sqlite`、Entity Framework Core、`Npgsql`、`Npgsql.EntityFrameworkCore.PostgreSQL` を 10.x のまま直接参照している場合は 11.0.0 以降に上げてください。そのままだと NuGet がパッケージのダウングレード（NU1605）を報告します。
- `Microsoft.Orleans.*` はどちらの対象でも 10.4.2 です（Orleans には .NET 11 向けのリリースがまだなく、net11.0 では net10.0 向けのアセットを使います）。Orleans 10.4.2 への更新の注意点は、10.24.0 のリリースノートを参照してください。
- `ResultBoxes` `0.4.1` に依存するのは、WithResult 系の 4 パッケージだけです（10.25.x は 0.4.0 でした。0.4.1 は net11.0 向けのビルドを追加したもので、API は同じです）。10.x の Orleans テンプレートで作ったプロジェクトのように `ResultBoxes` 0.4.0 を直接参照している場合は、0.4.1 に上げてください。そのままだと NuGet が NU1605 を報告します。

## 10.25.0 からの場合

11.0.1 には 10.25.1 の修正が入っています。10.25.1 を飛ばした場合、そのうち 2 つは対応が必要なことがあります。

- **SQL Server のマテリアライズドビュー。** 日付・時刻の列には `DateTime` の値を `DATETIME2` として渡すようになりました。すでに `DATETIME2`、`DATETIMEOFFSET`、`TIME` の列に書かれた行は、ビューを再構築するまで以前の約 3 ms の丸めが残ります。
- **イベント配信の統計。** 独自の `IMultiProjectionEventStatistics` の実装が再び呼ばれるようになりました。キャッチアップが grain のスケジューラーの外から呼ぶことがあるため、スレッドセーフにしてください。渡される `Event` のペイロードは仮のもので、意味があるのは `Id`、`EventType`、`SortableUniqueIdValue`、`Tags`、`EventMetadata` だけです。

すべての修正は 10.25.1 のリリースノートを参照してください。

## 11.0.1 のプレビューからの更新

- 11.0.1-preview02 から: それ以降、API の変更もデータの移行もありません。変わったのは上の依存パッケージだけです（net11.0 で Entity Framework Core と Npgsql EF Core が `11.0.0-rc.3` から 11.0.0 正式版に、`Npgsql` が 10.0.3 から 11.0.0 に、`ResultBoxes` が 0.4.1 に）。
- 11.0.1-preview01 から: 11.0.1 には 11.0.1-preview02 の修正（10.25.1 と同じ内容、上記参照）も入っています。

## 10.x 系について

11.0.1 以降、開発は 11 系で続けます。10.x 系は緊急の修正だけを行います。

## テンプレート

5 つの DCB テンプレートは `Sekiban.Dcb` `11.0.1`（各テンプレートの `SekibanDcbTemplateVersion.props` の `SekibanDcbVersion`）と `Microsoft.Orleans` 10.4.2 を参照し、生成されるプロジェクトは net10.0 を対象とします。WithoutResult と Decider のテンプレートは `ResultBox` を使わず、`ResultBoxes` も参照しません。Orleans（WithResult）テンプレートは `ResultBoxes` 0.4.1 を参照します。テンプレートはこのライブラリの後に、`dcbTemplates-v11.0.1` として別にリリースします。
