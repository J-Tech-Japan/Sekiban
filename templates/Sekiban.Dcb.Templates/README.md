# Sekiban DCB Templates

Sekiban DCB (Dynamic Consistency Boundary) 向けの .NET Aspire + Orleans スターターテンプレートです。

生成されるプロジェクトはすべて **.NET 11.0 (C# 15)** / **Aspire 17** / **Sekiban.Dcb 11.3.0** です。.NET 11 SDK が必要です。公開済みのテンプレート 11.2.1 は .NET 10 のプロジェクトを生成します。

## インストール

```bash
dotnet new install Sekiban.Dcb.Templates
```

## テンプレート一覧

| ショート名 | 結果モデル | イベントストア | スナップショット | クラウド |
|---|---|---|---|---|
| `sekiban-dcb-orleans` | WithResult (`ResultBox`) | Cosmos DB / Postgres / SQLite | Azure Blob | Azure |
| `sekiban-dcb-orleans-withoutresult` | WithoutResult (例外ベース) | Cosmos DB / Postgres / SQLite | Azure Blob | Azure |
| `sekiban-dcb-orleans-aws` | WithoutResult (例外ベース) | DynamoDB | Amazon S3 | AWS |
| `sekiban-dcb-decider` | WithoutResult (Decider パターン) | Cosmos DB / Postgres / SQLite | Azure Blob | Azure |
| `sekiban-dcb-decider-aws` | WithoutResult (Decider パターン) | DynamoDB | Amazon S3 | AWS |

Azure のテンプレートは、既定でイベントと Grain を Cosmos DB（サーバーレス）に保存し、ストリームに Event Hubs を使います。AppHost の `appsettings.json` の `Stack` で、イベントストアを PostgreSQL、Grain を Azure Storage、ストリームを Queue Storage に変更できます。ローカル実行ではエミュレーターを使い、ストリームはメモリー上で動きます。

Azure のテンプレートは、マテリアライズドビューのデータベースを `--ViewDatabase` で選べます。生成されたプロジェクトには、選んだほうのコードだけが入ります。後から切り替える設定はありません。ビューはイベントから作り直せるので、データベースを空のものに替えても、API がイベントから組み立て直します。

| `--ViewDatabase` | ローカル実行 | Azure |
|---|---|---|
| `sqlserver` (既定) | SQL Server のコンテナー | Azure SQL Database（既定のサイズは `Basic`。`AzureDeployment:SqlDatabaseSize` で `S0`、`S1`、`S2` に変更できます） |
| `postgres` | PostgreSQL のコンテナー | Azure Database for PostgreSQL |

SQL Server のイメージは x64 用だけです。Apple シリコンの Mac では、Docker Desktop の設定で Rosetta による x86_64/amd64 のエミュレーションを有効にしてください。

すべてのテンプレートがマテリアライズドビューを使い、画面の一覧を既定でビューから読みます（天気の画面だけはメモリー上のプロジェクションから読みます）。Decider 以外の 3 つのテンプレートでは、受講生・教室・受講登録の画面で、メモリー上のプロジェクションに切り替えられます。コマンドの結果は、通常 1〜2 秒で一覧に現れます。待ち時間は API の設定 `MaterializedView:SafeWindowMs`（既定は 1000）で決まります。AWS のテンプレートはビューを PostgreSQL に置き、デプロイ先では Orleans と同じ RDS インスタンスに専用のデータベースを作ります。

名前の一覧は、どちらのデータベースでも文字コード順に並びます（大文字、小文字、かな、漢字の順）。基本多言語面の外にある文字（「𠮷」など）と、全角英数字・半角カナとの前後だけは、2 つのデータベースで異なります。

イベントストアの種類にかかわらず、ビューのデータベースが必要です。Decider の 2 つのテンプレートは、部屋・予約・承認・利用者の一覧もビューから読みます。この 2 つにログイン機能はなく、操作する利用者を画面で選びます。公開する前に、ログインを追加するか、接続元を制限してください。

AWS テンプレートは DynamoDB のみをサポートし、既定も DynamoDB です。

Azure テンプレートは `aspire deploy` でデプロイします。すべてを Container Apps に置く形と、API を App Service に置き画面を Container Apps に置く形を選べます。手順は生成されたプロジェクトの README にあります。

```bash
dotnet new sekiban-dcb-orleans -n YourProjectName
```

どのテンプレートも、画面のアプリケーションを `--Frontend` で選べます。機能は同じで、どちらもブラウザーは画面のサーバーだけを呼び、API はそのサーバーが呼びます (BFF)。

| `--Frontend` | 画面 |
|---|---|
| `react` (既定) | React (Next.js) |
| `blazor` | Blazor Server |

```bash
dotnet new sekiban-dcb-orleans -n YourProjectName --Frontend blazor
```

11.2.1 までの `sekiban-dcb-orleans`、`sekiban-dcb-orleans-withoutresult`、`sekiban-dcb-orleans-aws` は、常に Blazor の画面を生成しました。同じものが必要なときは `--Frontend blazor` を指定してください。React の画面には Node.js 20 以降と npm が必要です。

プロジェクト名には、`Program` などの C# の型名を使用しないでください。

各テンプレートに共通して含まれるもの:

- Orleans クラスタ + .NET Aspire AppHost
- API Service / 画面 (React か Blazor を選択) / ServiceDefaults
- ドメインモデルとマルチプロジェクション、マテリアライズドビュー
- ユニットテストプロジェクト (`--IncludeTests false` で除外可能)

## Cosmos DB を使う場合

生成されるプロジェクトは **`CosmosWriteFailurePolicy.RollForward`** を明示的に選択します。新規デプロイにはこれが適切なポリシーです。ライブラリの既定値が `Compatible` のままなのは、既存デプロイの挙動をパッケージ更新だけで変えないためであり、テンプレートが生成するのは新規デプロイだからです。

ただし **RollForward はクラッシュウィンドウを閉じません**。Cosmos はイベントとタグ行を2段階で書き込むため、クラッシュするとイベントだけが永続化され、タグ行が欠落することがあります(all-events 読み取りからは見えるが、タグ検索からは見えない)。これを閉じられるのは修復パスだけです。

修復サービスとスイープは **どちらも opt-in** で、生成コードには**コメントとしてのみ**記載しています(テンプレートが生成したというだけで、あなたのコンテナーのスキャンを勝手に始めるべきではないため)。

詳細は [ストレージプロバイダーの整合性契約](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm_ja/11_storage_providers.md#整合性契約) と [トラブルシューティング](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm_ja/13_common_issues.md) を参照してください。

## 本番ガード (10.4.0 以降、既定で有効)

生成される ApiService は、Sekiban の登録の後に **`AddSekibanDcbProductionGuard()`** を呼びます。起動時にコンテナーが**実際に構築したもの**(エグゼキューターと両ストア)を解決して自己申告を問い合わせ、Production 環境では次の場合にホストの起動を拒否します。

- エグゼキューターがインプロセス(テスト用)、またはランタイムを申告しない → **常に拒否。オーバーライドはありません。**
- ストアが `Volatile`、または耐久性を申告しない(`Unknown`)→ 既定で拒否。**`Volatile` のみ**、ストレージ専用の `AllowVolatileStorageInProduction` で運用者が明示的に許可できます(`Unknown` は許可できません)。

**Development の挙動は変わりません。** Production 以外では検証を行わず、起動バナー(環境、エグゼキューターのランタイム、ストアのプロバイダーと耐久性、有効なオーバーライド)を出力するだけです。ローカル実行はこれまでどおり動きます。

詳細: [ストレージプロバイダーと本番ガード](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm_ja/11_storage_providers.md)

## ローカル開発 / ユニットテスト

生成されるプロジェクトはローカルでも **Orleans**(単一サイロ、localhost クラスタリング)で動きます。インメモリエグゼキューターはユニットテスト専用です。

`*.Unit` プロジェクトだけが `Sekiban.Dcb.Core.Testing` と、ファサードに対応する `Sekiban.Dcb.WithResult.Testing` / `Sekiban.Dcb.WithoutResult.Testing` を参照し、`InMemoryDcbExecutorForTesting` と `InMemoryEventStore`(名前空間 `Sekiban.Dcb.Testing`)を使います。**ランタイムプロジェクトからは参照しないでください** — この 2 つは自分が `TestingInProcess` / `Volatile` であることを申告するため、本番ホストで解決されれば上のガードが起動を拒否します。

分類(実環境 / ローカル開発 / ユニットテスト)と、CLI / Worker / Web それぞれの localhost 構成は [localhost Orleans ガイド](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm_ja/22_localhost_orleans.md) を参照してください。

## 生成後の手順

```bash
dotnet restore
dotnet run --project YourProjectName.AppHost
```

## Secrets 設定 (Postgres パスワード例)

```json
{
  "Parameters:postgres-password": "your_strong_password"
}
```

## 参照

- Sekiban リポジトリ: <https://github.com/J-Tech-Japan/Sekiban>
- .NET Aspire: <https://learn.microsoft.com/dotnet/aspire>
- Orleans: <https://learn.microsoft.com/dotnet/orleans>
