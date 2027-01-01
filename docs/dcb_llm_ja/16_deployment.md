# デプロイガイド - DCB 本番運用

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
> - [デプロイガイド](16_deployment.md) (現在位置)

DCB を本番運用する際のポイントをまとめます。DCB は Azure と AWS の両方のクラウドプラットフォームで運用できます。

## プラットフォーム比較

| コンポーネント | Azure | AWS |
|--------------|-------|-----|
| コンテナホスティング | Container Apps / App Service | ECS Fargate |
| イベントストア | Postgres / Cosmos DB | DynamoDB |
| Orleans クラスタリング | Azure Table / Cosmos DB | RDS PostgreSQL (ADO.NET) |
| Orleans ストリーム | Event Hubs / Azure Queue | メモリー |
| スナップショット | Azure Blob Storage | Amazon S3 |
| CDN | テンプレートではなし | CloudFront |

## 事前チェックリスト

- ✅ イベントストアの準備 (Postgres/Cosmos/DynamoDB)
- ✅ シークレット管理 (接続文字列、資格情報)
- ✅ すべてのサービスで同じ `DcbDomainTypes` を使用
- ✅ ログ/メトリクス/トレーシング (Aspire + OTLP) の設定

---

## Azure デプロイ

この節と次の節は、**11.2.1 より後**の DCB テンプレートについての説明です。それ以前のテンプレートには別のデプロイ用ファイルが
入っています。コマンドと設定の一覧は生成されたプロジェクトの README にあります。ここでは、選び方、費用、運用で起きることを
説明します。

Azure テンプレートは `aspire deploy` でデプロイします。生成されたプロジェクトの AppHost が Azure のリソースも定義します
（`AzureDeployment.cs`）。既定では、イベントと Grain はサーバーレスの Cosmos DB に入り、ストリームは Event Hubs を通り、
マテリアライズドビューは Azure SQL Database に入ります。前の 2 つは、AppHost の設定の `Stack` で PostgreSQL、Azure Storage、
Queue Storage に変更できます。`--ViewDatabase postgres` で生成したプロジェクトでは、ビューを PostgreSQL に置きます。

### API を動かす場所を選ぶ

画面は常に Container Apps で動き、利用者向けの公開の入口は画面だけです。Orleans のサイロを含む API の置き場所は
`AzureDeployment:Shape` で決めます。

| | `aca`（既定） | `appservice-api` |
|---|---|---|
| API | Container Apps | App Service。既定は `B1` |
| 更新 | 止まらない | Basic プランでは約 30 秒止まる |
| 台数を増やす | Container Apps の[既定の HTTP ルール](https://learn.microsoft.com/azure/container-apps/scale-app)で 1〜10 台 | `AzureDeployment.cs` を編集する。Basic プランは[最大 3 台](https://learn.microsoft.com/azure/azure-resource-manager/management/azure-subscription-service-limits#azure-app-service-limits)、自動スケールなし |
| 向いている場合 | 更新中も使えるようにしたい | プランの安さを優先したい |

App Service で止めずに更新するには[デプロイスロット](https://learn.microsoft.com/azure/app-service/deploy-staging-slots)を使います。スロットには Standard 以上のプランが必要で、テンプレートでは
構成していません。

### 手順

1. .NET 11 SDK、Docker、Azure CLI、Aspire CLI 17.0.2 をインストールします。アカウントには Owner、または Contributor と
   User Access Administrator のロールが必要です。
2. サブスクリプションを選びます。`az login` の後に `az account set --subscription <名前か ID>` を実行します。
3. 画面を開ける人の IP 範囲を、AppHost の `appsettings.json` に書きます（`AzureDeployment:AllowedIpRanges`）。テンプレートには
   ログインがないため、この一覧が空の間はデプロイされません。
4. AppHost のフォルダーで `aspire deploy` を実行します。サブスクリプション、リージョン、リソースグループを聞かれます。
   アプリを削除するとグループ全体が消えるので、新しいリソースグループを使ってください。
5. 表示された画面のアドレスを開きます。マテリアライズドビューの最初の作成が終わるまで、一覧は 503 と `Retry-After` を返します。
6. Decider テンプレートのみ：まだ誰も登録されていません。「Users」の画面で最初の管理者を登録し、「Acting as」でその利用者を
   選びます。

新しいバージョンをデプロイするには、もう一度 `aspire deploy` を実行します。手元のコンピューターから `aspire deploy` を実行した試験デプロイでは、最初のデプロイに 11〜14 分、更新に約 2 分かかりました。

GitHub からデプロイする場合は、生成されたプロジェクトの `.github/workflows/deploy.yml` を手動で起動します。クラウドの鍵を保存せずに
ログインします。準備の手順は README の「Deploy from GitHub Actions」にあります。

2027-01-01 に West US 3 で、Decider テンプレート（React、既定の `Stack`、構成 `aca`）を使ってこの workflow を 2 回実行しました。
「Deploy」のステップは、最初が 11 分 46 秒、更新が 3 分 24 秒でした。ID に付ける権限は README のとおり、アプリのリソースグループだけに
対するもので足りました。更新中に読み取りと書き込みを 0.5 秒ごとに 1 件ずつ送りました。読み取り 1175 件と書き込み 1175 件に失敗はなく、
書き込んだデータは更新後にすべて残っていました。*構成 `appservice-api`、`Stack` の他の値、他のテンプレート、AWS では、この workflow を
実行していません。*

### 費用

West US 3 での 1 か月（730 時間）のおよその金額です。単位は米ドル、税抜きです。既定の設定で各 1 台とし、2026-12-31 に
[Azure Retail Prices API](https://learn.microsoft.com/rest/api/cost-management/retail-prices/azure-retail-prices) の単価から
計算しました。

| | `aca` | `appservice-api` |
|---|---|---|
| API | 39 | 12（`B1`） |
| 画面（1 か月ずっと待機 〜 ずっと稼働） | 12〜39 | 12〜39 |
| Container Apps のネットワークのロードバランサーと公開アドレス 2 個 | 26 | 26 |
| Event Hubs Basic | 11 | 11 |
| Azure SQL `Basic` | 5 | 5 |
| プライベートエンドポイント（2 個または 3 個） | 15 | 22 |
| コンテナーレジストリ（1 個または 2 個） | 5 | 10 |
| Cosmos DB（利用者なし） | 1 | 1 |
| **合計** | **約 115〜140** | **約 100〜125** |

- 含まないもの：Cosmos DB への要求とその保存量（100 万 RU ごと、1 GB ごとに 0.25）、無料の 5 GB を超えるログ、ストレージの
  操作、通信量。Container Apps の毎月の無料分は差し引いていません。
- これは計算値で、請求額ではありません。最初の数日の後に、サブスクリプションのコスト分析を確認してください。
- Container Apps の API には、安い待機料金が適用されません。利用者がいなくても約 0.02 vCPU を使い、
  [条件は 0.01 未満](https://learn.microsoft.com/azure/container-apps/billing)だからです。
- PostgreSQL サーバー（`B1ms`、32 GB）は約 16 です。`--ViewDatabase postgres` では Azure SQL の代わりになります。`EventStore` を
  `postgres` にしてビューを Azure SQL に置くと、両方の料金と、プライベートエンドポイント 1 個分が増えます。

### 運用で起きること

2026-12-31 に West US 3 で、Decider テンプレート（React、既定の `Stack`、ライブラリ 11.3.0）を使って測りました。要求はリージョンの
外から送りました。`Stack` の他の選択肢、Blazor の画面、他の 2 つのテンプレート、1 日を超える運転は、Azure では試していません。

- **新しい利用者が一覧に出るまで**：1.6〜1.7 秒（中央値）。2 台構成で 4 並列の書き込みでは 1.5〜2.2 秒。
- **更新**：`aca` では、更新中の読み書き 648 回で失敗は 0 回でした。`B1` の `appservice-api` では、2 台構成でも約 30 秒間、応答が
  ありませんでした。
- **App Service の再起動**：2 台構成で 4 回再起動し、一覧の読み取り 860 回中 5 回が 500 になりました。書き込みは 859 回中 0 回です。
  抜けていく台の返事を待っていた読み取りが失敗します（`SiloUnavailableException`）。読み直せば成功し、データは失われません。
- **`B1` のメモリー**：約 80% を使います。足りない場合は `B2` か `P0v3` にします。
- **Azure SQL `Basic`**：1 秒に書き込み 2 回と一覧 2 回で約 60% の負荷です。それ以上では `S0` 以上にします。
- **利用者がいないときの Cosmos DB**：1 台で毎分約 119 RU、2 台で約 155 RU。

ログはデプロイした環境の Log Analytics ワークスペースにあります。形ごとの検索文は README にあります。新しい行が見えるまで数分
かかります。

### デプロイがうまくいかないとき

- **403 になる、別のサブスクリプションに向かう**：Azure CLI に複数のアカウントがあると、Aspire は既定のサブスクリプションの
  アカウントを使います。先に `az account set` を実行します。
- **Aspire が質問しない、前の場所にデプロイする**：回答は環境名ごとに手元のマシンに保存され、次回も使われます。アプリをもう 1 つ
  作る場合は、別の名前（`aspire deploy --environment <名前>`）と別のリソースグループを使います。`--clear-cache` は生成済みの PostgreSQL のパスワードも
  忘れるので、PostgreSQL を使わないアプリか、新しくデプロイするアプリだけで使ってください。
- **Container Apps 環境を作れない**：[環境の数](https://learn.microsoft.com/azure/container-apps/quotas)には上限があり、サブスクリプションによってはとても小さい場合があります。
  どれかを削除するか、ポータルで上限の引き上げを申請します。
- **App Service で設定が効かない**：Linux の App Service では、[設定名のドット](https://learn.microsoft.com/azure/app-service/configure-common#configure-app-settings)が `_` に変わります。
  `Logging__LogLevel__Orleans` のように、ドットのない名前を使います。

### 削除

`aspire destroy` は、イベントも含めてリソースグループ全体を削除します。**`--environment <名前>` を付けてデプロイした場合は、ここでも
同じ名前を付けてください。** 付けないと、既定の名前 `Production` のアプリが対象になります。確定する前に、表示される一覧を読んでください。終わったら、
グループが消えたことをポータルで確認します。GitHub Actions 用の ID は別のグループにあります。削除コマンドは README にあります。

### デプロイの定義を自分で書く場合

- **Orleans クラスタ**: 複数サイロをロードバランサ配下に配置 (App Service, AKS)
- **イベントストア**: Azure Database for PostgreSQL / Cosmos DB
- **ストリーム**: Event Hubs（チェックポイントは Azure Table）または Queue Storage
- **Azure Storage**: Blob (スナップショット)。Cosmos DB と Event Hubs を使わない場合は Table (クラスタリング)、Queue (ストリーム)、Blob (Grain 状態) も
- **Redis**（任意）: API の応答のキャッシュや、Blazor Server を大きな規模で動かすときのセッション状態

---

## AWS デプロイ

*現在の AWS の構成は、`cdk synth` と手元の代替環境で確認しました。AWS アカウントにはまだデプロイしていません。*

AWS の 2 つのテンプレートは、`infrastructure` フォルダーの CDK プロジェクトでデプロイします。

- **ECS Fargate**: Orleans のサイロを含む API と、画面（ARM）
- **CloudFront + ALB**: 入口
- **DynamoDB**: イベント。テーブルはアプリが作成
- **RDS PostgreSQL**: Orleans のクラスタリングとリマインダー。専用のデータベースにマテリアライズドビュー
- **Amazon S3**: スナップショット
- **Amazon SQS**: キューは作られますが、使われません。ストリームと Grain の状態はメモリーにあり、再起動で失われます。イベントは
  失われません

### 手順

管理者としてログインした AWS CLI、buildx 付きの Docker、Node.js 22 以降、`jq` が必要です。

```bash
cd infrastructure
cp config/dev.sample.json config/dev.json
bash scripts/deploy.sh dev
```

最後のコマンドの前に、`config/dev.json` にリージョンを書きます。Decider テンプレートでは、アプリを使える人の IP 範囲
（`access.allowedCidrs`）も書きます。スクリプトは、アカウントを CDK 用に準備し、イメージのリポジトリを作り、イメージをビルドして
デプロイします。最後にアドレスを表示します。新しいバージョンをデプロイするときも、同じコマンドを実行します。Decider テンプレートでは、「Users」の画面で最初の管理者を登録します。

**Decider ではないテンプレート（`sekiban-dcb-orleans-aws`）には、この一覧がありません。アドレスを知っている人は誰でもアプリを
使えます。** 短い試用を超えて使う場合は、先にログインか接続元の制限を加えてください。

ログは CloudWatch のロググループ `/ecs/<名前>-api-dev` と `/ecs/<名前>-web-dev` にあり、1 週間保存されます。

GitHub Actions 用の workflow もあります。準備の手順は `infrastructure/README.md` にあります。

### 費用

東京での 1 か月（730 時間）のおよその金額です。単位は米ドル、税抜きです。`config/dev.sample.json` の設定で、2026-12-31 に
[AWS の価格表](https://docs.aws.amazon.com/awsaccountbilling/latest/aboutv2/price-changes.html)の単価から計算しました。

| | |
|---|---|
| API（1〜2 タスク） | 18〜36 |
| 画面（1〜2 タスク） | 9〜18 |
| NAT ゲートウェイとそのアドレス | 49 |
| RDS PostgreSQL `db.t4g.micro`、20 GB | 21 |
| ロードバランサー | 18 |
| **合計** | **約 115〜142** |

含まないもの：DynamoDB の要求と保存量、CloudFront、S3、ロードバランサーの処理量、ログ、NAT ゲートウェイの通信量（1 GB ごとに
0.062）、`sekiban-dcb-orleans-aws` でのロードバランサーの公開アドレス 2 個（7）。

### 削除

`npx cdk destroy -c env=dev -c imageTag=none` でスタックを削除します。イメージのリポジトリと DynamoDB のテーブルはスタックの外で
作られるため残ります。自分で削除してください。`prod` では、データベースとスナップショットのバケットも残ります。

### AWS 固有の注意点

- DynamoDB テーブルはアプリ起動時に自動作成されます
- RDS PostgreSQL の Orleans スキーマは `OrleansSchemaInitializer` が自動作成します
- このリポジトリの見本 `dcb/internalUsages/DcbOrleansDynamoDB.Infrastructure` は、テンプレートと似た構造です

## 可観測性

- OpenTelemetry エクスポーターを設定 (Azure Monitor, Grafana Tempo 等)
- `ExecutionResult` をログ出力し、予約失敗率や処理時間を監視
- `/health` エンドポイントを readiness/liveness チェックに利用
- Event Hubs の consumer lag、Azure Queue の長さ、Cosmos RU のメトリクスを監視

## スケーリング

- Orleans: 水平スケール。ホットなタグがあればタグ設計を見直す。
- Postgres: コネクションプールとリードレプリカを活用。
- Cosmos: 自動スケール RU とパーティション最適化。
- Blazor/API: Orleans とは別でスケールさせる。

## デプロイ戦略

1. **Blue/Green**: 新クラスタを起動し、投影が追いついたら切替。
2. **ローリングアップグレード**: Orleans は段階的再起動が可能。ただしドメイン型やスキーマは全ノードで一致させる。
3. **ゼロダウンタイムマイグレーション**: スキーマ変更は加法的に行い、プロジェクター変更時は再構築を想定。

## 障害対策

- Postgres: PITR を有効化し定期バックアップ。
- Cosmos: Continuous Backup または自動フェールオーバー。
- スナップショット: Blob Storage の冗長設定を確認し、紛失時はイベント再生で復元。
- 予約スタック: 手動でキャンセルするスクリプトやドキュメントを用意。

## 自動化

- CI/CD で `dotnet publish` もしくはコンテナビルド。
- インフラは Bicep/Terraform など IaC で管理。
- GitHub Actions/Azure DevOps で AppHost・API・Web を個別デプロイ。

## デプロイ後の確認

- サンプルコマンドを実行し、`waitForSortableUniqueId` 付きクエリが最新データを返すか確認。
- Orleans ダッシュボードでアクティベーション数やキュー遅延をチェック。
- イベントストアのメトリクス (遅延、スループット) を監視。

DCB を安定運用するには、予約衝突・プロジェクション遅延・ストレージ負荷を継続的に観測し、タグ設計と
インフラ容量を調整することが重要です。

## Orleans 10.4.2 依存関係の移行

`Sekiban.Dcb.Orleans.*` を使う DCB ホストは、直接参照する `Microsoft.Orleans.*` を 10.4.2 に揃え、
クラスタ全体を同時にアップグレードしてください。DCB の権威ファイルはソース、内部利用プロジェクト、テスト、
5 種類の生成テンプレートを同じバージョンで管理します。Orleans 10.4.2 のホスト/ランタイムパッケージは `net8.0` と `net10.0` の
アセットグループだけを公開します。net9 は net8 グループ（適用される `Microsoft.Extensions.*` の下限は 8.0.x、例:
`Microsoft.Extensions.Hosting` 8.0.1）を解決し、net10 は net10 グループ（下限 10.0.5）を解決します。`Polly` 8.6.4 と
`Polly.Extensions` 8.6.5 は両グループの通常の推移依存です。旧 Orleans/10.4.2 が混在するローリングクラスタは検証済みサポートとはみなしません。

以下の PostgreSQL スキーマ更新は保存状態とリマインダーを保持します。この変更は、Azure Queue を
巻き戻し可能にはせず、#1185 subscriber-recovery は含みません。Pure と Samples はこの DCB 更新の対象外です。

> **10.4.2 更新:** クラスタ全体を同時に更新し、Orleans の異なるバージョンを混在させないでください。AWS テンプレートの PostgreSQL スクリプトを更新しました。[デプロイ時の更新手順](16_deployment.md#orleans-1042-postgresql-upgrade)を参照してください。Orleans 10.4.0 でリクエスト遅延の計器と grain メトリクスのディメンションが変わったため、ダッシュボードとアラートを更新してください。

<a id="orleans-1042-postgresql-upgrade"></a>

### Orleans 10.4.2 PostgreSQL 更新手順

新規 AWS テンプレート DB と DynamoDB 内部ホストには v10.4.2 の PostgreSQL スクリプトを使用します。Main と Reminders は変更なし、Clustering はメンバーシップの同時実行制御と停止 silo の削除を更新し、Persistence は `timestamptz` / `now()` と `DeleteStorageKey` を使用します。

`OrleansSchemaInitializer` は既存の正常な DB を更新しません。確認するのは `orleansquery` と `CleanupDefunctSiloEntriesKey` の存在だけです。この判定を変更しないでください。再初期化を強制すると grain 状態とリマインダーのテーブルが削除されます。バックアップを取得してクラスタの全ノードを停止し、テーブルを削除せずトランザクション内で次を適用してください。

1. 配布する `PostgreSQL-Clustering.sql` から `update_i_am_alive_time`、`insert_membership`、`update_membership` の関数定義だけを取り出し、`CREATE FUNCTION` を `CREATE OR REPLACE FUNCTION` にして実行します。変更のない `insert_membership_version` はそのままにします。
2. `UPDATE OrleansQuery SET QueryText = ... WHERE QueryKey = 'CleanupDefunctSiloEntriesKey'` で既存行を更新します。クエリ文字列全体は更新済みスクリプトから取得してください。新しい条件は古い `IAmAliveTime` と `StartTime`、空の `SuspectTimes`、停止状態 (`6`) です。`CleanupDefunctSiloEntryKey` がなければスクリプトの該当 `INSERT` を実行し、既存ならクエリ文字列を更新します。
3. 任意で、旧値を UTC と解釈してストレージの日時列を揃えます。

   ```sql
   ALTER TABLE OrleansStorage
     ALTER COLUMN modifiedon TYPE timestamptz
     USING modifiedon AT TIME ZONE 'UTC';
   ```

   更新済み Persistence スクリプトの `CREATE OR REPLACE FUNCTION writetostorage` を実行します。旧 timestamp 列を維持する場合は、`now()` の変換が一貫するよう DB セッションを UTC にしてください。`DeleteStorageKey` がなければ該当行も追加できます。クエリを登録するだけでは既存状態は削除されません。テーブル作成スクリプト全体の再実行は避けてください。
4. コミット後、全ノードを 10.4.2 で同時に起動します。[10.4.2 のクエリ読み込み](https://github.com/dotnet/orleans/blob/v10.4.2/src/AdoNet/Shared/Storage/DbStoredQueries.cs)は `CleanupDefunctSiloEntryKey` を任意として扱い、[既存の一括削除クエリにフォールバック](https://github.com/dotnet/orleans/blob/v10.4.2/src/AdoNet/Shared/Storage/RelationalOrleansQueries.cs)します。旧スキーマでも起動できますが、明示的に更新するまで新しい削除動作は適用されません。

Orleans 10.4.0 は `orleans-app-requests-latency-bucket`、`-count`、`-sum` を小数ミリ秒単位の `orleans-app-requests-latency` ヒストグラムへ変更しました。OpenTelemetry View の境界とダッシュボード・アラートを更新してください。`orleans-grains` の `type` ラベルは正規の `grain_type` に変わり、activation ライフサイクルのメトリクスにも `grain_type` が追加されました。[10.4.0 更新情報](https://github.com/dotnet/orleans/releases/tag/v10.4.0)を参照してください。
