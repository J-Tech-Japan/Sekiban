# 外部値（External Values）

> **ナビゲーション**
> - [コアコンセプト](01_core_concepts.md)
> - [マルチプロジェクション](04_multiple_aggregate_projector.md)
> - [マテリアライズドビュー基礎](20_materialized_view.md)
> - [Unsafe Window マテリアライズドビュー（英語）](../dcb_llm/21_unsafe_window_materialized_view.md)
> - [外部値](25_external_values.md) (現在位置)

## 外部値で解決できること

配達時の注意事項には個人情報が含まれることがあります。本文は削除できるストアに保存し、イベントには
内容を推測できない ID で参照先だけを記録します。外部値を削除すれば、イベント履歴を書き換えずに、
以後の読み取りで本文を取得できなくなります。暗号学的消去（crypto shredding）では鍵を破棄します。
どちらの場合も、投影済みの本文を消すには削除イベントが必要です。

## 基本概念と契約

`ExternalValueRef` は空でない 2 つの文字列の組です。イベントのペイロードは、必要な参照をすべて
`IReferencesExternalValues.GetExternalValueRefs()` で宣言します。ここでは 1 件の注意事項を扱います。

```csharp
using System.Collections.Generic;
using System.Text.Json;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;

var reference = new ExternalValueRef(ProviderName: "notes", Id: "n-42");
var json = JsonSerializer.Serialize(reference);
var restored = JsonSerializer.Deserialize<ExternalValueRef>(json);

public record NoteSet(ExternalValueRef Note) : IEventPayload, IReferencesExternalValues
{
    public IEnumerable<ExternalValueRef> GetExternalValueRefs() => [Note];
}

public record NoteDeleted : IEventPayload;
```

`ProviderName` でストアを識別します。プロバイダーの `GetAsync(string id, CancellationToken cancellationToken)`
の戻り値は `ValueTask<ExternalValue>` です。文字列には `ExternalValue.Present(utf8Text)`、
`ReadOnlyMemory<byte>` には `ExternalValue.Present(bytes)` を使います。空のバイト列も有効な値なので、
`Bytes` を読む前に `IsPresent` を確認します。`ExternalValue.Absent` は削除済みか存在しないことを確認できた場合に限ります。

`IExternalValueProvider` の契約は次のとおりです。

> Values under an id are immutable. Return Absent only for confirmed deletion or nonexistence
> established by a strongly consistent read or tombstone. All other failures, including store outages, timeouts and eventual
> consistency misses, must throw ExternalValueUnavailableException. Providers own caching and batching.

同じ ID の値は不変です。強整合性のある読み取りかトゥームストーンで削除または不存在を確認したときだけ
`Absent` を返します。ストアの障害、タイムアウト、結果整合性による読み取り漏れなど、それ以外の失敗は
`ExternalValueUnavailableException` で通知します。キャッシュと一括取得はプロバイダーの責任です。

`GetManyAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken)` にも取得結果の規約があります。

> Fetches distinct ids concurrently and returns every id. Overrides may batch requests.
> An id missing from an overridden result is treated by callers as Unavailable, never Absent.

既定の実装は ID の重複を除いて並行取得します。独自に一括取得する場合も、確認済みの欠損は明示的に
`Absent` として返します。結果に ID がなければ取得不能（Unavailable）と扱われます。失敗時は
`new ExternalValueUnavailableException(reference, innerException)` をスローします。削除時はキャッシュも失効させます。

### 暗号学的消去

`ExternalValueCrypto.Encrypt(keyId, key, plaintext)` は 32 バイトの鍵で AES-256-GCM 暗号化を行い、
`EncryptedExternalValue(KeyId, Nonce, Ciphertext, Tag)` を返します。暗号文をイベントに格納する場合は
`ExternalValueCrypto.KeyRef(keyProviderName, value)` を参照に加えます。プロジェクターで
`ExternalValueCrypto.TryDecrypt(accessor, keyProviderName, value, out var plaintext)` を呼ぶと、
鍵が存在しない場合は出力が空になり、`false` が返ります。認証失敗時は例外になります。
暗号化と復号には AES-GCM のサポートが必要で、ブラウザーの WASM 環境では利用できません。

## 書き込み側の責任

Sekiban が提供するのは読み取りの契約です。書き込み用のストアはアプリケーションで用意します。

1. 参照するイベントを**追加する前に**値または鍵を保存します。値を変更するときは新しい ID を発行します。
2. 同じ対象の同じ世代を参照するイベントと削除イベントには、共通の整合性タグを付けます。
   削除済みの世代への新たな参照は拒否します。
3. **先に削除イベントを追加します。** コミット後に値または対象の鍵を削除します。
   途中で停止しても処理を再開できるよう、削除は冪等にし、完了まで再試行します。再試行では、削除イベントに
   記録した元の `KeyId`（または対象の世代）だけを消します。「対象の鍵をすべて」消すと、再試行までに
   新しい世代の鍵が作られていた場合に、その鍵まで消してしまいます。
4. 世代が変われば ID と鍵を新しくします。各 `KeyId` が指す鍵は不変です。同じ対象でも削除済みの ID は再利用しません。

## プロバイダーの登録

プロバイダーごとにどちらかのオーバーロードを使います。ここではアプリケーション側にストアの読み取りメソッドと、
別の名前で `IExternalValueProvider` を実装する `KeyProvider` クラスがあるとします。

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.ExternalValues;

services.AddSekibanDcbExternalValueProvider(providerName: "notes", getAsync: store.GetAsync);
services.AddSekibanDcbExternalValueProvider<KeyProvider>();
```

デリゲートの型は `Func<string, CancellationToken, ValueTask<ExternalValue>>` です。同じ名前でデリゲートを
二重に登録すると、登録時に `InvalidOperationException` が発生します。ジェネリック版にはこの時点での
重複チェックはありません。どちらもシングルトンとして登録されます。既定の `IExternalValueProviderRegistry`
は構築時に名前を序数比較し、重複を拒否します。`ProviderNames` で名前を列挙でき、
`TryGet(providerName, out provider)` で取得できます。`Get(providerName)` は未登録なら `KeyNotFoundException` をスローします。

アクターを直接生成する場合は、構成済みのサービスプロバイダーからレジストリを取得します。

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.ExternalValues;

var options = new GeneralMultiProjectionActorOptions
{
    ExternalValueProviders = serviceProvider.GetRequiredService<IExternalValueProviderRegistry>()
};
var actor = new GeneralMultiProjectionActor(domainTypes, NoteState.MultiProjectorName, options);
```

外部値を使うアクターにレジストリを渡さないと `InvalidOperationException` が発生します。
Orleans のネイティブホストファクトリは、このようなプロジェクターの設定が未指定なら DI から補います。
通常のマテリアライズドビューと Unsafe Window 版のホストも DI から取得します。投影を実行するすべてのホストで登録してください。

## マルチプロジェクション

### プロジェクターの実装と登録

`IExternalValueProjector` はマーカーです。`IMultiProjectorWithExternalValues<T>` を実装し、
引数が 6 個の `Project` を使います。引数が 5 個の経路は使えません。次の WithoutResult の例は
`T` を返します。WithResult では `ResultBox<T>` を返し、`ICoreMultiProjectorWithExternalValues<T>` を介してコアから呼び出せます。

```csharp
using System.Collections.Generic;
using Sekiban.Dcb;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Tags;

public record NoteState : IMultiProjectorWithExternalValues<NoteState>
{
    public string? Text { get; init; }
    public static string MultiProjectorName => "NoteState";
    public static string MultiProjectorVersion => "1";
    public static NoteState GenerateInitialPayload() => new();

    public static NoteState Project(NoteState payload, Event ev, List<ITag> tags,
        DcbDomainTypes domainTypes, SortableUniqueId safeWindowThreshold,
        IExternalValueAccessor externalValues) => ev.Payload switch
    {
        NoteSet e => new() { Text = externalValues.GetString(e.Note) },
        NoteDeleted => new(),
        _ => payload
    };
}
```

`DcbDomainTypes` の `multiProjectorTypes` に渡す `SimpleMultiProjectorTypes` に登録します。
プロジェクターには公開の引数なしコンストラクターが必要です。通常の `RegisterProjector` では外部値を使う
プロジェクターを登録できません。`ICustomSerializedProjector` との併用も拒否されます。

```csharp
using Sekiban.Dcb.Domains;

var projectors = new SimpleMultiProjectorTypes();
projectors.RegisterProjectorWithExternalValues<NoteState>();
```

### 事前取得と削除後の状態の同値性

アクターはバッチ内のイベントの重複を除いて並べ替え、参照を重複なく集めます。すべてのプロバイダー名を
確認してから、イベント適用前にプロバイダーごとに `GetManyAsync` を呼びます。未登録の名前は構成エラーです。
同じバッチで取得済みでも、イベント自身が宣言した参照だけを読み取れます。`IExternalValueAccessor.Get(reference)`
は入出力を伴わない同期処理です。未宣言の参照には `InvalidOperationException` が発生します。
値が存在しない場合、`GetString(reference)` は null、`GetJson<T>(reference)` は `T` の既定値を返します。
トリミングや Native AOT を使う場合は第 2 引数に `JsonTypeInfo<T>` を渡します。

同じ入力からは同じ投影結果が得られるようにします。対象の識別や振り分けには、イベントに記録した個人情報を含まない ID を使います。
リプレイでは常に値の欠損を考慮します。削除イベントを受けたら、まだ値が読めても本文と派生データを消します。
**削除後の状態の同値性**とは、削除対象の値が最初から存在しない場合と、値が読める場合とで、
削除イベントまでリプレイした結果が一致することです。たとえば本文の文字数を累計しているなら、その集計も補正します。

**値で後続イベントの扱いを変えてはいけません。** 外部値は、保存・表示・絞り込み・並べ替えに使う項目だけに
使います。たとえば「メモがあるときだけ状態変更を反映する」のように、後続イベントの効果が値の有無で変わると、
削除後のリプレイ結果が元の履歴と一致せず、削除後の状態の同値性が崩れます。

### 取得不能時の復旧

事前取得に失敗すると、アクターはバッチの適用前に `ExternalValueUnavailableException` をスローし、
失敗を記憶して以降の適用とスナップショットの永続化を止めます。既存の状態が読めても古い可能性があります。
独自ホストではアクターを作り直して復元またはリプレイします。インメモリ実行環境では、再読み込みが必要な
アクターを次の取得時にキャッシュから外し、イベントストアからリプレイします。

Orleans の `Sekiban.Dcb.Orleans.Grains.MultiProjectionGrain` は適用処理を直列化し、キャッチアップを
中断して再読み込みを予約します。対象バージョンの最新の永続スナップショットから新しいホストに復元し、
イベントストアから追いつきます。スナップショットがなければ空の状態から始めます。
**同じ位置のスナップショットを開く処理または復元に 3 回連続で失敗**すると、全件再構築に切り替えます。
位置が変わると回数はリセットされます。プロバイダーの障害が 3 回続いただけではこの条件に該当しません。永続チェックポイントのスロットが
削除済み（tombstone）であれば、すぐに全件再構築に切り替えます。

**セーフウィンドウ**の範囲はコミットの遅延と時計のずれを考慮して決めます。復元で処理済み ID がクリアされた後も、
永続スナップショットの位置以前に属するイベントは反映済みとみなされます。実際に境界より前の位置に遅れて
コミットされたイベントは保証の対象外です。取り込むには別途再構築が必要です。

## スナップショットと削除

削除前のスナップショットには平文が残ることがあります。現行の状態に削除が反映されたことを確認し、
削除後のスナップショットを永続化します。旧バージョンを削除しても現行版は残ります。
`SnapshotPruner` はメンテナンス中に書き込み、読み取り、ビルドを停止して使います。

```csharp
using Sekiban.Dcb.Snapshots;

var inventory = await SnapshotPruner.ListSnapshotsAsync(store);
```

1. 各ストアの一覧を確認します。`Undecodable` の項目があれば原因を解消してから進みます。
2. プロジェクター名と現行バージョンの対応表を `SnapshotPruner.DeleteRetiredProjectorVersionsAsync(store, currentVersions)`
   に渡します。表にある名前について現行版以外を削除します。
3. `SnapshotBlobPruneRequest` を作り、`SnapshotPruner.DeleteUnreferencedBlobsAsync(request)` を呼びます。
   `Stores` にはコンテナーを共有する全ストアをサービス ID ごとに、書き込み時の JSON 設定とともに含めます。
   `Accessor` に `IBlobStorageSnapshotMaintenance` の実装を渡し、`KnownProjectorNames`、正の `GracePeriod`、
   `WritersStopped = true` を指定します。初回は必ず `DryRun = true` を明示します（既定値は false）。
4. `Candidates` を確認してから `DryRun = false` で再実行します。参照を再確認し、一覧取得時の ETag を
   `DeleteAsync` に渡します。Azure は If-Match を適用しますが、S3 は無視します。`Outcome`、`DeletedKeys`、
   `MissingKeys` を確認し、参照先の欠損を復旧してから運用を再開します。他ノードのキャッシュと
   ストレージが保持する過去のバージョンは別途削除します。

## テスト

`Sekiban.Dcb.Core.Testing` と架空のデータを使います。プロバイダーとリプレイの検証ヘルパーの名前空間は
`Sekiban.Dcb.Testing` です。ヘルパーにはプロバイダーとは別に値の辞書を渡します。

```csharp
using System.Collections.Generic;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.Testing;

var provider = new InMemoryExternalValueProvider("notes");
var value = ExternalValue.Present("Leave at gate");
provider.Set(reference.Id, value);
var present = await provider.GetAsync(reference.Id, default);
provider.Delete(reference.Id);
var absent = await provider.GetAsync(reference.Id, default);
var reads = provider.ReadCount; // 2
provider.SetUnavailable(true);

ExternalValueDeletionEquivalence.AssertEquivalent<NoteState>(
    events, deletionEvent, [reference],
    new Dictionary<ExternalValueRef, ExternalValue> { [reference] = value },
    domainTypes, NoteState.GenerateInitialPayload, NoteState.Project);
```

`SetUnavailable(false)` に戻すまで、プロバイダーの読み取りは例外になります。
`events` に削除前の履歴を渡し、削除イベントは別に渡します。ヘルパーは両方のリプレイの末尾に削除イベントを
加え、正規化した JSON を比較します。2 回目は削除イベント自身も含めて、削除対象の参照を最初から
`Absent` として扱います。テスト値の指定漏れは取得不能になります。例では WithoutResult 用に
デリゲートを渡しています。コアのインターフェースを実装している場合は両方とも省略できます。

## マテリアライズドビュー

以下のインターフェースはどちらも `Sekiban.Dcb.MaterializedView` にあります。既定では宣言された参照を
すべて受け入れます。必要なものに絞るには `UsesExternalValue` をオーバーライドします。

- [通常のビュー](20_materialized_view.md) では `IMvExternalValueProjector` を実装すると、適用用の接続を開く前に
  値を取得します。ネイティブの適用処理では `IMvExternalValueContext.Values` を読み、削除イベントに応じて
  データを削除するか個人情報を取り除く SQL を発行します。
- [Unsafe Window 版（英語）](../dcb_llm/21_unsafe_window_materialized_view.md) では
  `IUnsafeWindowMvExternalValueProjector<TRow>` を実装します。値がまだ読めても、削除イベントに対して
  `UnsafeWindowMvApplyOutcome.Erase` か、個人情報を除いた `Upsert` を返します。
  業務列が残るため、外部値を使う場合は **`Delete` を使えません**。`Erase` は実データの行を削除し、
  トゥームストーンを残します。キーに個人情報を含めず、導入前に全ホストを更新してください。
  トゥームストーンを無視する旧版へのロールバックはサポートされません。

## 制約と運用

- プロバイダーにタイムアウトを設定します。Orleans の再読み込みとビューの再試行の待ち時間は 1 秒から倍増し、
  上限は 60 秒です。Unsafe Window 版はアイドル時の待ち時間を、Orleans の `MaterializedViewGrain` は `PollInterval` を下限として適用します。復元や取得不能の警告を
  監視してください。例外に ID が含まれることがあるため、ID やログには個人情報を含めません。
- 独自のアクターホストでは、保持中の値を解放するためにバッファー内のイベントの昇格と履歴の圧縮が必要です。
- 外部値を使うマルチプロジェクターでは、`IDualStateAccessor`、`ISafeAndUnsafeStateAccessor<>`、
  `IMutatesProjectionInput` を実装したペイロードは使えません。アクターが `NotSupportedException` で拒否します。
- [Unsafe Window 版の昇格処理（英語）](../dcb_llm/21_unsafe_window_materialized_view.md) は書き込みトランザクション内で
  キーをロックしたまま値を読みます。SQLite ではデータベースの書き込みロックを保持します。
- 外部値を削除しても、イベントに埋め込んだデータ、バックアップ、データベースのログや古い行バージョンは残ります。
  それぞれの保持期間と削除手順を別途定めてください。
