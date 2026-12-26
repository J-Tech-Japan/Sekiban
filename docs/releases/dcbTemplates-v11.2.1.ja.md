# DCB テンプレート 11.2.1

Sekiban DCB のスターターテンプレート 5 種から生成したプロジェクトは、DCB 11.2.1 のパッケージを参照します。Orleans は 10.4.2 のままです。
対象フレームワークは net10.0 で、Aspire 17 で動作します。
この文書では、テンプレート 11.2.0 からの変更を説明します。

## 取り込んだライブラリの変更

DCB 11.2.1 は主に不具合の修正です。テンプレートから生成したプロジェクトに関係が深いのは次の修正です。

- **冪等な追記のあとのタグの状態。** ユニークキーを使った追記のあとに、キャッシュ済みのタグの状態が古いバージョンのまま残ることがなくなりました。
- **Orleans で呼び出しのないマテリアライズドビュー。** 呼び出しがないビューも、イベントの適用を続けます。これまでは Orleans に回収されることがありました。
- **DynamoDB と SQLite。** プロジェクションの状態の日時を、ローカル時刻ではなく UTC で返します。

すべての変更と更新時の確認項目は、[DCB 11.2.1 のライブラリリリースノート](https://github.com/J-Tech-Japan/Sekiban/blob/main/docs/releases/dcb-v11.2.1-library.ja.md)をご覧ください。

## テンプレートの変更

### Decider テンプレート（`sekiban-dcb-decider`、`sekiban-dcb-decider-aws`）

- **コマンドの検証。** 履修登録と会議室のコマンドハンドラーは、現在の状態を読み込み、型による switch で状態を絞り込み、
  その状態でイベントの decider の `Validate` を呼んでから、イベントを作ります。
  想定外の状態は `CommandRejectedException` で拒否し、API は HTTP 400 を返します。この書き方は README で説明しています。
- **予約。** 無効になっている会議室への下書きとクイック予約を拒否します。
  選んだ備品の確認と保存の方法も、この 2 つでそろえました。
- **地点名。** 天気予報の地点名を現在と同じ名前に変更すると、イベントを書かずに成功します。この判定に例外メッセージを使わなくなりました。
- **月間の上限。** `ActiveRequestCount` を `RequestsCountedTowardLimit` に改名しました。ルールは変わらず、キャンセルした予約も数えます。
- **削除したもの。** `/api/weatherforecast/generic` の 4 つのルートとその 2 つのクエリ、コマンド `StartApprovalFlow`、`ExpireReservation`、`UpdateReservationDetails`、
  そして `CreateAndHoldReservationWorkflow` です。テンプレートの画面では使っていませんでした。

### その他のテンプレート

- **競合時の 409**（`sekiban-dcb-orleans-withoutresult`、`sekiban-dcb-orleans-aws`）。
  タグの競合に負けたコマンドには、Decider テンプレートと同じく HTTP 409 を返します。
- **気温**（`sekiban-dcb-orleans`）。作成リクエストの `temperatureC` は、単純な整数になりました。
  -50 から 50 の範囲外の値は HTTP 400 で拒否します。これまでは範囲の端の値に直していました。

### 5 種すべて

- **削除したもの。** 使われていなかったコマンド `UpdateWeatherForecast` と、そのイベント `WeatherForecastUpdated` です。
  使われていなかったタグ `StudentCodeTag` と `YearlyStudentsTag` も、含まれていた 4 種から削除しました。

## 既存プロジェクトの更新手順

テンプレートのパッケージを更新しても、生成済みのプロジェクトは変わりません。

1. `SekibanDcbTemplateVersion.props` の `SekibanDcbVersion` を `11.2.1` に上げ、ライブラリリリースノートの更新時の確認項目に沿って確認します。
2. テンプレートの変更の取り込みは任意です。必要なものを、新たに生成したプロジェクトから移植してください。
3. **イベントストアにすでに保存されているイベントの型は、すべて残してください。** アプリケーションが `WeatherForecastUpdated`、`ReservationDetailsUpdated`、`ReservationExpiredCommitted` を書き込んでいた場合は、
   その型、登録、プロジェクションのコードを削除しないでください。

## 検証

テンプレートの CI では、パッケージの作成とインストール、プロジェクトの生成、復元、ビルド、テストを行います。
このリリースのテンプレートファイルと公開済みの DCB 11.2.1 のパッケージを使った、5 種すべてのローカル検証も通りました。

- 5 種すべてのテンプレートからプロジェクトを生成して起動し、API、CLI、Blazor の各ページ、プロジェクションの状態確認と再構築のエンドポイントを確認しました。
- AWS 以外の 3 種は、Orleans のストリームに Azure Queue を使う構成と、SQLite のイベントストアを使う構成でも確認しました。
- `sekiban-dcb-decider` では Next.js のメニューにある各ページを開き、ブラウザーで予約の作成とキャンセルを行いました。
- 再起動後のデータの保持は AWS 以外の 3 種で、S3 へのオフロードは AWS の 2 種で確認しました。
  AWS のテンプレートは、設計上ローカルの再起動でデータを保持しません。
