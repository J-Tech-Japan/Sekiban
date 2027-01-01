# DCB テンプレート 11.3.0

Sekiban DCB のスターターテンプレート 5 種は、DCB 11.3.0 のパッケージを参照する **.NET 11** のプロジェクトを生成するようになりました。Orleans は 10.4.2、Aspire は 17 のままです。
この文書では、テンプレート 11.2.1 からの変更を説明します。既定の構成がいくつか変わったため、新しく生成したプロジェクトは以前のものと形が違います。
すでに生成したプロジェクトは変わりません。

## 新しいプロジェクトの違い

| | テンプレート 11.2.1 | テンプレート 11.3.0 |
|---|---|---|
| 対象フレームワーク | net10.0 | net11.0 と C# 15。.NET 11 SDK が必要 |
| `sekiban-dcb-orleans`、`-orleans-withoutresult`、`-orleans-aws` の画面 | Blazor | **React**（Next.js）。`--Frontend blazor` で Blazor |
| Decider テンプレート 2 種の画面 | Blazor と React の両方 | どちらか一方。既定は React、`--Frontend blazor` で Blazor |
| Azure 用テンプレートのイベントと grain | PostgreSQL と Azure Storage | **Cosmos DB** |
| Azure 用テンプレートの stream | Azure Queue Storage | **Event Hubs** |
| Azure 用テンプレートのマテリアライズドビュー | PostgreSQL | **SQL Server**。`--ViewDatabase postgres` で PostgreSQL |
| Decider テンプレート 2 種のログイン | サンプルのログイン | **ログインなし** |
| Azure へのデプロイ | 手書きの Bicep ファイル | `aspire deploy` |

Azure 用は `sekiban-dcb-orleans`、`sekiban-dcb-orleans-withoutresult`、`sekiban-dcb-decider` の 3 種です。
AWS 用は `sekiban-dcb-orleans-aws` と `sekiban-dcb-decider-aws` の 2 種で、イベントを DynamoDB に、ビューを PostgreSQL に保存します。

## 取り込んだライブラリの変更

- **マテリアライズドビューは stream に従って動きます。** 待機中のビューがイベントストアを読む間隔は、約 5 秒ごとから 60 秒ごとになりました。
  読み取りごとに課金されるストアの費用が下がります。
- **読み取りの失敗。** イベントストアを読めないとき、multi-projection grain がキャッチアップを完了しなくなりました。

すべての変更は、[DCB 11.3.0 のライブラリリリースノート](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.3.0-library.ja.md)をご覧ください。

## テンプレートの変更

### 5 種すべて

- **画面の選択。** `--Frontend react`（既定）か `--Frontend blazor` を指定します。機能はどちらも同じで、生成したプロジェクトには選んだほうだけが入ります。
  ブラウザーは画面のサーバーだけを呼び、そのサーバーが API を呼びます。そのため、API から CORS の設定を外しました。React には Node.js 20 以降が必要です。
- **状態の型が `closed`。** 状態を 1 つ書き忘れた `switch` は、ビルドが通りません。
- **マテリアライズドビューの一覧。** 生徒、クラス、履修登録の画面は、マテリアライズドビューを先に読みます。
  ビューを最初に構築している間、一覧は HTTP 503 と `Retry-After` を返します。
- **GitHub Actions からのデプロイ。** `.github/workflows/deploy.yml` を手動で起動します。クラウドの鍵は GitHub に保存しません。準備の手順は README にあります。

### Azure 用テンプレート

- **`aspire deploy`。** アプリケーションをローカルで起動する AppHost が、Azure のリソースも定義します。構成は `AzureDeployment:Shape` で選びます。
  すべてを Container Apps に置く `aca`（既定）と、API を App Service に、画面を Container Apps に置く `appservice-api`（プランは B1、B2、P0v3）があります。
- **サービスの選択。** AppHost の `appsettings.json` にある `Stack` で、イベントは Cosmos DB か PostgreSQL、grain は Cosmos DB か Azure Storage、
  stream は Event Hubs か Azure Queue Storage を選べます。

### Decider テンプレート

- **状態機械。** 予約、承認依頼、利用者を、明示的な状態機械として書きました。Lean のモデルがその性質を証明し、C# のテストが実行する表を生成します。
  Lean が必要なのは、モデルを変更するときだけです。
- **予約の時間変更。** コマンド、API、ダイアログを追加しました。仮押さえは開始時刻を過ぎると確定できず、確定した予約は終了時刻を過ぎるとキャンセルできません。
- **ログインなし。** 誰として操作するかを「Acting as」で選びます。**これは何も保護しません。** 本番で使う前に、自分のログインを追加するか、アクセスできる人を制限してください。
- **利用者。** コマンド `DeactivateUser` と `ReactivateUser` を追加しました。API と画面はありません。無効にした利用者は、管理者であっても予約できません。
- **一覧。** 会議室、予約、承認、利用者の一覧は、すべてマテリアライズドビューから読みます。
- **カレンダー。** ほかの予約を表示する `+N` ボタンを、押せるように直しました。
- **削除したもの。** ログインとその権限のイベント・コマンド、外部 ID のイベント、備品の貸し出しの型です。会議室の備品名は残っています。

### AWS 用テンプレート

- **CDK のデプロイ。** これまでパッケージに入っていなかった CDK アプリケーションの起動ファイルが、生成したプロジェクトに入るようになりました。
  `deploy.sh` は、実行するたびに新しいイメージを起動します。これまでは、2 回目のデプロイでも古いイメージのままでした。
- **RDS の保存データの暗号化。** デプロイ済みのスタックに当てる前に、「既存プロジェクト」を読んでください。
- **ビュー。** `sekiban-dcb-orleans-aws` は、マテリアライズドビューを常に動かします。Orleans 用の PostgreSQL に保存します。
- **アクセスできる人。** `sekiban-dcb-decider-aws` のスタックは、`access.allowedCidrs` のアドレスだけを通します。`sekiban-dcb-orleans-aws` のスタックには、この制限がありません。

Azure と AWS へのデプロイ手順、費用の目安、運用で起きることは、[デプロイの説明](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/dcb_llm_ja/16_deployment.md)にあります。

## 既存プロジェクト

テンプレートのパッケージを更新しても、生成済みのプロジェクトは変わりません。

1. 新しいライブラリを使うには、`SekibanDcbTemplateVersion.props` の `SekibanDcbVersion` を `11.3.0` に上げ、ライブラリリリースノートを読んでください。ライブラリは net10.0 と net11.0 に対応しているので、テンプレートのほかの変更は不要です。
2. テンプレートの変更の取り込みは任意です。必要なものを、新たに生成したプロジェクトから移植してください。
3. **イベントストアにすでに保存されているイベントの型は、すべて残してください。** Decider テンプレートからは、`UserAccessGranted`、`UserAccessDeactivated`、`UserAccessReactivated`、`UserRoleGranted`、`UserRoleRevoked`、
   `ExternalIdentityLinked`、`ExternalIdentityUnlinked` と、備品のイベントを削除しました。アプリケーションがこれらを書き込んでいた場合は、その型、登録、プロジェクションのコードを削除しないでください。
4. **別の保存先は空から始まります。** `Stack:EventStore` やビューのデータベースを変えても、データは移りません。
   ビューだけを空の新しいデータベースに変えた場合、ビューはイベントから作り直されます。
   `Stack:EventStore` を変えた場合、イベントはコピーされず、保存済みの grain とビューは古いイベントに対応したまま残ります。必要なデータを保全したうえで、grain とビューの保存先も空にして始めてください。
5. **Azure。** `aspire deploy` は自分のリソースを新しく作ります。以前の `infrastructure` のファイルで作ったリソースは引き継ぎません。
6. **AWS。** RDS を暗号化せずにデプロイしたスタックでは、**RDS が空の新しいインスタンスに置き換わります。** ログインがあったころの Decider のスタックでは、`dev` にあるログイン用の RDS が、アカウントごと削除されます。
   先に `infrastructure/README.md` を読んでください。

## 検証

テンプレートの CI では、パッケージの作成とインストール、プロジェクトの生成、復元、ビルド、テストに加えて、`aspire publish` が書き出すファイルと CDK アプリケーションの出力を確認します。

- **ローカルでの起動。** 5 種すべてを、React と Blazor の両方の画面で生成し、ビルドとテストのあと、macOS の Aspire で起動しました。
  API、コマンドラインのクライアント、画面の機能を一通り操作しました。Azure 用の 3 種は、ローカルのエミュレーターを使う 2 通りのサービスの組み合わせ
  （イベントと grain が Cosmos DB の構成と、PostgreSQL、Azure Storage、Queue Storage の構成）で確認し、再起動のあともデータとビューが残っていました。
  Event Hubs のエミュレーターを使ったのは `sekiban-dcb-orleans` だけです。
- **Azure。** React と既定のサービスを使う `sekiban-dcb-decider` を、2 つの構成で West US 3 にデプロイしました。GitHub Actions からは `aca` の構成で 2 回デプロイし、更新中の読み書きに失敗はありませんでした。
  ほかの Azure 用テンプレートと、ほかの選択肢は、Azure にデプロイしていません。
- **AWS。** **実際の AWS アカウントへのデプロイは行っていません。** CI で、CDK アプリケーションがテンプレートを出力できることを確認しています。
