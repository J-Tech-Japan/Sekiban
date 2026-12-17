# DCB テンプレート 11.1.0

Sekiban DCB 11.1.0 用のスターターテンプレート 5 種です。生成したプロジェクトは次の構成です。

- 11.1.0 のパッケージと Orleans 10.4.2 を参照する
- net10.0 を対象にする
- Aspire 17 で動く

この文書では、テンプレート 11.0.1 からの変更を説明します。

## 取り込んだライブラリの変更

- **11.1.0 で入った機能**（詳しくはライブラリ 11.1.0 のリリースノートを参照）:
  - 外部値（イベントが参照する、削除できる個人データ）
  - unsafe-window マテリアライズドビューの物理削除 `Erase`
  - classic マテリアライズドビューの旧バージョンの退役
  - いくつかの不具合修正
- **テンプレートの既定では有効にしていません。** どれもアプリ側の準備が要るオプトインの機能だからです。各テンプレートの README から、次の文書へリンクしています。
  - `docs/dcb_llm/25_external_values.md`
  - `20_materialized_view.md`
  - `21_unsafe_window_materialized_view.md`

## テンプレートの変更

- **Aspire 17 への移行:** Aspire のパッケージを `17.0.2` に、`CommunityToolkit.Aspire.Hosting.PostgreSQL.Extensions` を `17.0.0` にしました。
  - AppHost は、Aspire 17 が推奨する形にしました。`Microsoft.NET.Sdk` を使い、`Aspire.Hosting.AppHost` と `Aspire.Hosting.Dotnet` を明示的に参照し、`AddProject<T>` の代わりに `AddDotnetProject(name, path)` を使います。
  - リソース名、ポート、参照、起動順は変わりません。Decider は `http` の起動プロファイルを引き続き使います。
  - 生成したアプリは、Aspire の警告も非推奨 API の警告も出さずにビルドできます。
- **その他のパッケージ:**
  - `Microsoft.Extensions.ServiceDiscovery` と `Microsoft.Extensions.Http.Resilience` を `11.1.0` にしました。
  - ASP.NET Core のパッケージ（OpenApi、JwtBearer、Identity.EntityFrameworkCore）を `10.0.16` にしました。
  - `OpenTelemetry.Extensions.Hosting` と OTLP エクスポーターを `1.22.0` にしました。AspNetCore・Http・Runtime の計測パッケージは、最新の安定版の `1.21.0` にしました。
- **Decider / Decider.Aws の WebNext:**
  - 未ログインのダッシュボードが会議室と予約の一覧を取りに行き、500 になっていた問題を直しました。
  - 有効なセッションの無い呼び出しは、500 ではなく tRPC の `UNAUTHORIZED` を返すようにしました。
- **検証手順書**（`templates/Sekiban.Dcb.Templates/verification`、パッケージには含まれません）: DCP とダッシュボードを Aspire CLI（`aspire setup`）から取得するように変えました。

## 既知の問題

- **作ったばかりの Decider アプリの初回表示:** ログイン後に初めてダッシュボードを開いたとき、会議室と予約の一覧の取得が 1 回だけ失敗することがあります。多くのプロジェクションが同時に起動するためで、もう一度読み込むと表示されます。テンプレートの変更ではなく、ライブラリ側の挙動です。別途調査しています。
- **AWS テンプレートを LocalStack で使う場合:** DynamoDB のクライアントは、AppHost の `AWS__Region` ではなく、手元の AWS 設定の region を使います。アプリは正しく動きます。LocalStack の中を確認するときは、その region のテーブルを見てください。

## 既存のプロジェクト

テンプレートのパッケージを更新しても、生成済みのプロジェクトは変わりません。11.1.0 に上げる手順は次のとおりです。

1. `Sekiban.Dcb.*` の参照を 11.1.0 に上げます。
2. Aspire 17 にする場合は、Aspire のパッケージを更新します。そのうえで、新しく生成したプロジェクトと同じように AppHost を書き換えます。
   - `Microsoft.NET.Sdk` に切り替える
   - `Aspire.Hosting.AppHost` と `Aspire.Hosting.Dotnet` を参照する
   - `AddDotnetProject` を使う
